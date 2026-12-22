using System;
using SharpDX.Direct3D11;
using VRageMath;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Executes the 3-pass Compute pipeline replacing Keen's 22-pass pixel-shader MyHBAO.Run:
    ///   1. DepthPyramid.hlsl  (5-mip LDS linear depth pyramid)
    ///   2. XeGtao.hlsl        (Ground-Truth AO + analytic view-space Bent Normals)
    ///   3. XeGtaoDenoise.hlsl (Edge-aware bilateral spatial denoise)
    ///   4. GPU CopyResource   (Denoised R8_UNorm AO -> Keen's dst target; zero RTV switches)
    /// Works identically on deferred contexts (live SE MyGBufferResolver) and immediate contexts (WARP gate).
    /// </summary>
    public static class XeGtaoPass
    {
        public static bool Execute(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            ShaderResourceView nativeDepthSrv,
            ShaderResourceView gbuffer1Srv,
            Resource dstAoResource,
            int width,
            int height,
            ref Matrix projection,
            RenderEngineConfig config,
            EngineGpuTimer timer = null)
        {
            bool touchedCompute;
            return Execute(device, ctx, res, nativeDepthSrv, gbuffer1Srv, dstAoResource, width, height, ref projection, config, out touchedCompute, timer);
        }

        public static bool Execute(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            ShaderResourceView nativeDepthSrv,
            ShaderResourceView gbuffer1Srv,
            Resource dstAoResource,
            int width,
            int height,
            ref Matrix projection,
            RenderEngineConfig config,
            out bool touchedCompute,
            EngineGpuTimer timer = null)
        {
            touchedCompute = false;
            if (device == null || ctx == null || res == null || nativeDepthSrv == null || gbuffer1Srv == null || config == null)
                return false;

            long startGen = res.CurrentFrameGeneration;
            int timerSlot = timer != null ? timer.BeginLayer(ctx, EnginePassId.DepthAndAo) : -1;
            var cs = ctx.ComputeShader;

            try
            {
                ctx.OutputMerger.ResetTargets();
                if (!DepthPyramidPass.EnsureBuilt(device, ctx, res, nativeDepthSrv, width, height,
                    ref projection, out bool builtNow, out touchedCompute))
                    return false;
                if (!builtNow)
                    ShadowGatherSscsHooks.RecordPyramidReuse();
                touchedCompute = true;

                // ---- Pass 2: Compute XeGTAO + Bent Normals ----
                XeGtaoQualityParams q = RenderEngineMath.GetXeGtaoParams(config.Quality);
                float invP11 = Math.Abs(projection.M11) > 1e-6f ? (1.0f / Math.Abs(projection.M11)) : 1.0f;
                float invP22 = Math.Abs(projection.M22) > 1e-6f ? (1.0f / Math.Abs(projection.M22)) : 1.0f;

                var aoCb = new XeGtaoCbData
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    InvWidth = 1.0f / width,
                    InvHeight = 1.0f / height,
                    InvProj11 = invP11,
                    InvProj22 = invP22,
                    EffectRadius = config.AoRadiusMeters,
                    FalloffRange = 0.62f,
                    Strength = config.AoStrength,
                    ThinOccluderComp = 0.35f,
                    SampleDistributionPower = 1.65f,
                    SkyLinearDepth = RenderEngineMath.SkyLinearDepth,
                    SliceCount = q.SliceCount,
                    StepsPerSlice = q.StepsPerSlice,
                    RadiusPixelsCap = q.RadiusPixelsCap,
                    DebugMode = (float)config.DebugMode,
                    Proj31 = projection.M31,
                    Proj32 = projection.M32,
                };
                SharedRenderResources.UploadDynamicCb(ctx, res.XeGtaoCb, ref aoCb);

                cs.Set(res.XeGtaoCs);
                cs.SetConstantBuffer(0, res.XeGtaoCb);
                cs.SetShaderResource(0, res.DepthPyramidSrv);
                cs.SetShaderResource(1, gbuffer1Srv);
                cs.SetSampler(0, res.PointClampSampler);
                cs.SetUnorderedAccessView(0, res.RawAoUav);
                cs.SetUnorderedAccessView(1, res.RawBentUav);

                int gx = RenderEngineMath.DispatchGroups(width, 8);
                int gy = RenderEngineMath.DispatchGroups(height, 8);
                ctx.Dispatch(gx, gy, 1);

                cs.SetUnorderedAccessView(0, null);
                cs.SetUnorderedAccessView(1, null);
                cs.SetShaderResource(0, null);
                cs.SetShaderResource(1, null);

                // ---- Pass 3: Edge-Aware Spatial Bilateral Denoise ----
                var denCb = new XeGtaoDenoiseCbData
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    InvWidth = 1.0f / width,
                    InvHeight = 1.0f / height,
                    DepthEdgeSensitivity = 2.4f,
                    NormalEdgePower = 6.0f,
                    SkyLinearDepth = RenderEngineMath.SkyLinearDepth,
                    DebugMode = (float)config.DebugMode,
                };
                SharedRenderResources.UploadDynamicCb(ctx, res.XeGtaoDenoiseCb, ref denCb);

                cs.Set(res.XeGtaoDenoiseCs);
                cs.SetConstantBuffer(0, res.XeGtaoDenoiseCb);
                cs.SetShaderResource(0, res.RawAoSrv);
                cs.SetShaderResource(1, res.RawBentSrv);
                cs.SetShaderResource(2, res.DepthPyramidSrv);
                cs.SetShaderResource(3, gbuffer1Srv);
                cs.SetUnorderedAccessView(0, res.DenoisedAoUav);
                cs.SetUnorderedAccessView(1, res.DenoisedBentUav);

                ctx.Dispatch(gx, gy, 1);

                // ---- Pass 4: Copy final R8_UNorm AO straight into Keen's borrowed RTV texture ----
                cs.SetUnorderedAccessView(0, null);
                cs.SetUnorderedAccessView(1, null);
                if (dstAoResource != null && dstAoResource.NativePointer != res.DenoisedAoTex.NativePointer)
                    ctx.CopyResource(res.DenoisedAoTex, dstAoResource);

                res.MarkBentNormalsValidForGeneration(startGen);
                return true;
            }
            finally
            {
                try
                {
                    if (touchedCompute)
                    {
                        cs.Set(null);
                        cs.SetConstantBuffer(0, null);
                        cs.SetSampler(0, null);
                        for (int i = 0; i < 4; i++)
                            cs.SetShaderResource(i, null);
                        for (int i = 0; i < SharedRenderResources.DepthPyramidMips; i++)
                            cs.SetUnorderedAccessView(i, null);
                    }
                }
                finally
                {
                    if (timer != null && timerSlot >= 0)
                        timer.EndLayer(ctx, EnginePassId.DepthAndAo, timerSlot);
                }
            }
        }
    }
}
