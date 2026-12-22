using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Executes the 4-pass Compute CMAA2 anti-aliasing pipeline replacing Keen's blurry 2011 MyFXAA.Run:
    ///   1. Cmaa2Edges.hlsl      (Perceptual sRGB edge detection + local contrast adaptation)
    ///   2. Cmaa2Candidates.hlsl (Z/L/U staircase tracing + 1-px text/UI preservation guard)
    ///   3. Cmaa2Apply.hlsl      (Linear-light conservative sub-pixel blend into R8G8B8A8_UNorm UAV)
    ///   4. Cmaa2Present.hlsl    (Format-safe fullscreen triangle PS -> Keen's destination RTV)
    /// </summary>
    public static class Cmaa2Pass
    {
        public static bool Execute(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            ShaderResourceView sourceSrv,
            RenderTargetView destinationRtv,
            int width,
            int height,
            RenderEngineConfig config,
            EngineGpuTimer timer = null)
        {
            bool touchedCompute;
            bool touchedGraphics;
            return Execute(device, ctx, res, sourceSrv, destinationRtv, width, height, config, out touchedCompute, out touchedGraphics, timer);
        }

        public static bool Execute(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            ShaderResourceView sourceSrv,
            RenderTargetView destinationRtv,
            int width,
            int height,
            RenderEngineConfig config,
            out bool touchedCompute,
            out bool touchedGraphics,
            EngineGpuTimer timer = null)
        {
            touchedCompute = false;
            touchedGraphics = false;

            if (device == null || ctx == null || res == null || sourceSrv == null || destinationRtv == null || config == null)
                return false;

            if (!res.EnsureScreenTargets(device, width, height))
                return false;

            int timerSlot = timer != null ? timer.BeginLayer(ctx, EnginePassId.Cmaa2) : -1;
            var cs = ctx.ComputeShader;
            touchedCompute = true;

            try
            {
                ctx.OutputMerger.ResetTargets();
                Cmaa2QualityParams q = RenderEngineMath.GetCmaa2Params(config.Quality);
                var cb = new Cmaa2CbData
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    InvWidth = 1.0f / width,
                    InvHeight = 1.0f / height,
                    EdgeThreshold = config.Cmaa2EdgeThreshold,
                    LocalContrastAdapt = q.LocalContrastAdapt,
                    MaxSearchSteps = q.MaxSearchSteps,
                    DebugMode = (float)config.DebugMode,
                };
                SharedRenderResources.UploadDynamicCb(ctx, res.Cmaa2Cb, ref cb);

                int gx = RenderEngineMath.DispatchGroups(width, 8);
                int gy = RenderEngineMath.DispatchGroups(height, 8);

                // ---- Pass 1: Edge detection ----
                cs.Set(res.Cmaa2EdgesCs);
                cs.SetConstantBuffer(0, res.Cmaa2Cb);
                cs.SetShaderResource(0, sourceSrv);
                cs.SetUnorderedAccessView(0, res.Cmaa2EdgesUav);
                ctx.Dispatch(gx, gy, 1);

                cs.SetUnorderedAccessView(0, null);
                cs.SetShaderResource(0, null);

                // ---- Pass 2: Z/L/U shape classification ----
                cs.Set(res.Cmaa2CandidatesCs);
                cs.SetShaderResource(0, res.Cmaa2EdgesSrv);
                cs.SetUnorderedAccessView(0, res.Cmaa2BlendMetaUav);
                ctx.Dispatch(gx, gy, 1);

                cs.SetUnorderedAccessView(0, null);
                cs.SetShaderResource(0, null);

                // ---- Pass 3: Conservative linear-light blend apply ----
                cs.Set(res.Cmaa2ApplyCs);
                cs.SetShaderResource(0, sourceSrv);
                cs.SetShaderResource(1, res.Cmaa2BlendMetaSrv);
                cs.SetShaderResource(2, res.Cmaa2EdgesSrv);
                cs.SetUnorderedAccessView(0, res.Cmaa2OutUav);
                ctx.Dispatch(gx, gy, 1);

                // Cleanly unbind all CS slots before binding Cmaa2OutSrv to PixelShader
                cs.Set(null);
                cs.SetConstantBuffer(0, null);
                cs.SetShaderResource(0, null);
                cs.SetShaderResource(1, null);
                cs.SetShaderResource(2, null);
                cs.SetUnorderedAccessView(0, null);

                // ---- Pass 4: Format-safe fullscreen blit to Keen's destination RTV ----
                touchedGraphics = true;
                ctx.OutputMerger.SetTargets((DepthStencilView)null, destinationRtv);
                ctx.OutputMerger.SetBlendState(res.OpaqueBlendState, new RawColor4(0f, 0f, 0f, 0f), -1);
                ctx.OutputMerger.SetDepthStencilState(res.IgnoreDepthState, 0);
                ctx.Rasterizer.SetViewport(0f, 0f, width, height, 0f, 1f);
                ctx.Rasterizer.State = res.NoCullRaster;
                ctx.InputAssembler.InputLayout = null;
                ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
                ctx.VertexShader.Set(res.Cmaa2PresentVs);
                ctx.PixelShader.Set(res.Cmaa2PresentPs);
                ctx.PixelShader.SetShaderResource(0, res.Cmaa2OutSrv);
                ctx.Draw(3, 0);
                return true;
            }
            finally
            {
                // Hardware must match RenderEngineHooks._invalidateComputeStage / _invalidateGraphicsStateForCmaa2 exactly
                cs.Set(null);
                cs.SetConstantBuffer(0, null);
                cs.SetSampler(0, null);
                for (int i = 0; i < 4; i++)
                    cs.SetShaderResource(i, null);
                for (int i = 0; i < 5; i++)
                    cs.SetUnorderedAccessView(i, null);

                if (touchedGraphics)
                {
                    ctx.PixelShader.SetShaderResource(0, null);
                    ctx.VertexShader.Set(null);
                    ctx.PixelShader.Set(null);
                    ctx.OutputMerger.ResetTargets();
                    ctx.OutputMerger.SetBlendState(null);
                    ctx.OutputMerger.SetDepthStencilState(null, 0);
                    ctx.Rasterizer.State = null;
                    ctx.InputAssembler.InputLayout = null;
                    ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
                }

                if (timer != null && timerSlot >= 0)
                    timer.EndLayer(ctx, EnginePassId.Cmaa2, timerSlot);
            }
        }
    }
}
