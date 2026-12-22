using System;
using SharpDX.Direct3D11;
using VRageMath;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    public static class ShadowGatherSscsPass
    {
        /// <param name="sunDirWorld">World-space direction from the surface toward the sun.</param>
        public static bool Execute(DxDevice device, DxDeviceContext ctx, SharedRenderResources res,
            ShaderResourceView nativeDepthSrv, ShaderResourceView gbuffer1Srv, ShaderResourceView cascadeArraySrv,
            DxBuffer cascadeCb, UnorderedAccessView dstShadowMaskUav, int width, int height,
            ref Matrix viewAt0, ref Matrix invViewAt0, ref Matrix projection, Vector3 sunDirWorld,
            uint frameIndex, RenderEngineConfig config, out bool touchedCompute, out bool pyramidBuiltNow,
            EngineGpuTimer timer = null)
        {
            touchedCompute = false;
            pyramidBuiltNow = false;
            if (device == null || ctx == null || res == null || nativeDepthSrv == null || gbuffer1Srv == null
                || cascadeArraySrv == null || cascadeCb == null || dstShadowMaskUav == null || config == null
                || width <= 0 || height <= 0 || !(Math.Abs(projection.M11) > 1e-6f)
                || !(Math.Abs(projection.M22) > 1e-6f))
                return false;

            var cs = ctx.ComputeShader;
            int timerSlot = timer != null ? timer.BeginLayer(ctx, EnginePassId.ShadowSscs) : -1;
            bool pyramidReady = false;
            try
            {
                pyramidReady = DepthPyramidPass.EnsureBuilt(device, ctx, res, nativeDepthSrv, width, height,
                    ref projection, out pyramidBuiltNow, out touchedCompute);
                if (!pyramidReady)
                    return false;

                Vector3 sunDirWorldNorm = sunDirWorld.LengthSquared() > 1e-8f ? Vector3.Normalize(sunDirWorld) : Vector3.UnitY;
                Vector3 sunDirViewRaw = Vector3.TransformNormal(sunDirWorldNorm, viewAt0);
                Vector3 sunDirView = sunDirViewRaw.LengthSquared() > 1e-8f ? Vector3.Normalize(sunDirViewRaw) : Vector3.UnitZ;
                SscsQualityParams quality = RenderEngineMath.GetSscsParams(config.Quality);
                var cb = new ShadowGatherSscsCbData
                {
                    InvViewAt0T = Matrix.Transpose(invViewAt0),
                    ViewAt0T = Matrix.Transpose(viewAt0),
                    Width = (uint)width,
                    Height = (uint)height,
                    InvWidth = 1f / width,
                    InvHeight = 1f / height,
                    Proj11 = projection.M11,
                    Proj22 = projection.M22,
                    InvProj11 = 1f / projection.M11,
                    InvProj22 = 1f / projection.M22,
                    Proj31 = projection.M31,
                    Proj32 = projection.M32,
                    Proj33 = projection.M33,
                    Proj43 = projection.M43,
                    SunDirWorldX = sunDirWorldNorm.X,
                    SunDirWorldY = sunDirWorldNorm.Y,
                    SunDirWorldZ = sunDirWorldNorm.Z,
                    SunDirViewX = sunDirView.X,
                    SunDirViewY = sunDirView.Y,
                    SunDirViewZ = sunDirView.Z,
                    SscsMaxDistance = config.SscsMaxDistance * quality.RangeMultiplier,
                    SscsRayLength = config.SscsRayLength,
                    SscsThickness = config.SscsThickness,
                    SkyLinearDepth = RenderEngineMath.SkyLinearDepth,
                    SscsSteps = quality.Steps,
                    FrameIndex = frameIndex,
                    EnableSscsFlag = config.EnableSscs ? 1f : 0f,
                    DebugMode = (float)config.DebugMode,
                };
                SharedRenderResources.UploadDynamicCb(ctx, res.ShadowGatherSscsCb, ref cb);

                touchedCompute = true;
                cs.Set(res.ShadowGatherSscsCs);
                cs.SetConstantBuffer(0, res.ShadowGatherSscsCb);
                cs.SetConstantBuffer(1, cascadeCb);
                cs.SetShaderResource(0, nativeDepthSrv);
                cs.SetShaderResource(1, res.DepthPyramidSrv);
                cs.SetShaderResource(2, cascadeArraySrv);
                cs.SetShaderResource(3, gbuffer1Srv);
                cs.SetSampler(0, res.PointClampSampler);
                cs.SetSampler(1, res.ShadowCmpSampler);
                cs.SetUnorderedAccessView(0, dstShadowMaskUav);
                ctx.Dispatch(RenderEngineMath.DispatchGroups(width, 8), RenderEngineMath.DispatchGroups(height, 8), 1);
                return true;
            }
            finally
            {
                try
                {
                    if (touchedCompute)
                    {
                        cs.Set(null);
                        for (int slot = 0; slot < 2; ++slot)
                        {
                            cs.SetConstantBuffer(slot, null);
                            cs.SetSampler(slot, null);
                        }
                        for (int slot = 0; slot < 4; ++slot)
                            cs.SetShaderResource(slot, null);
                        cs.SetUnorderedAccessView(0, null);
                        // On reuse no pyramid dispatch cleared the remaining hardware UAVs.
                        // Null them here to match the hook's identical managed-cache footprint.
                        if (pyramidReady && !pyramidBuiltNow)
                        {
                            for (int slot = 1; slot < SharedRenderResources.DepthPyramidMips; ++slot)
                                cs.SetUnorderedAccessView(slot, null);
                        }
                    }
                }
                finally
                {
                    if (timer != null && timerSlot >= 0)
                        timer.EndLayer(ctx, EnginePassId.ShadowSscs, timerSlot);
                }
            }
        }
    }
}
