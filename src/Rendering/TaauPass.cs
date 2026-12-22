using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using VRageMath;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using DxPrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Route 2b: native-resolution TAAU resolve (compute, writes history) followed by an RCAS present PS into Keen's backbuffer RTV.
    /// </summary>
    public static class TaauPass
    {
        public static bool Execute(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources res,
            ShaderResourceView currentColorSrv,
            ShaderResourceView currentDepthSrv,
            ShaderResourceView opaqueDepthPyramidSrv,
            bool hasOpaqueDepthRef,
            RenderTargetView backbufferRtv,
            int internalW,
            int internalH,
            int nativeW,
            int nativeH,
            ref Matrix currInvViewProjAt0Unjit,
            ref Matrix prevViewProjAt0Unjit,
            Vector3 cameraDelta,
            Vector2 jitterPx,
            float proj33,
            float proj43,
            bool resetHistory,
            bool inputIsLinear,
            bool encodeSrgb,
            RenderEngineConfig config,
            out bool touchedCompute,
            out bool touchedGraphics,
            EngineGpuTimer timer = null,
            TaauCharacterFrame character = default(TaauCharacterFrame),
            ShaderResourceView velocity = null,
            ShaderResourceView reactiveMask = null,
            float velocityDirection = 1f)
        {
            touchedCompute = false;
            touchedGraphics = false;

            if (device == null || ctx == null || res == null || currentColorSrv == null || currentDepthSrv == null
                || backbufferRtv == null || config == null)
                return false;
            if (internalW <= 0 || internalH <= 0 || nativeW <= 0 || nativeH <= 0)
                return false;
            if (!res.EnsureTaauTargets(device, nativeW, nativeH))
                return false;
            if (res.TaauResolveCs == null || res.TaauRcasPresentVs == null || res.TaauRcasPresentPs == null)
                return false;

            ShaderResourceView prevSrv;
            UnorderedAccessView nextUav;
            ShaderResourceView nextSrv;
            res.GetTaauHistoryPair(out prevSrv, out nextUav, out nextSrv);
            if (prevSrv == null || nextUav == null || nextSrv == null)
                return false;

            bool reset = resetHistory || !res.TaauHistoryValid;
            bool useOpaque = hasOpaqueDepthRef && opaqueDepthPyramidSrv != null;

            int timerSlot = timer != null ? timer.BeginLayer(ctx, EnginePassId.TaauRcas) : -1;
            var cs = ctx.ComputeShader;
            touchedCompute = true;

            try
            {
                ctx.OutputMerger.ResetTargets();

                var cb = new TaauResolveCbData
                {
                    CurrInvViewProjAt0UnjitT = Matrix.Transpose(currInvViewProjAt0Unjit),
                    PrevViewProjAt0UnjitT = Matrix.Transpose(prevViewProjAt0Unjit),
                    CameraDeltaX = cameraDelta.X,
                    CameraDeltaY = cameraDelta.Y,
                    CameraDeltaZ = cameraDelta.Z,
                    ResetHistory = reset ? 1.0f : 0.0f,
                    InternalWidth = (uint)internalW,
                    InternalHeight = (uint)internalH,
                    NativeWidth = (uint)nativeW,
                    NativeHeight = (uint)nativeH,
                    InvInternalWidth = 1.0f / internalW,
                    InvInternalHeight = 1.0f / internalH,
                    InvNativeWidth = 1.0f / nativeW,
                    InvNativeHeight = 1.0f / nativeH,
                    JitterPxX = jitterPx.X,
                    JitterPxY = jitterPx.Y,
                    Proj33 = proj33,
                    Proj43 = proj43,
                    SkyLinearDepth = RenderEngineMath.SkyLinearDepth,
                    HasOpaqueDepthRef = useOpaque ? 1.0f : 0.0f,
                    InputIsLinear = inputIsLinear ? 1.0f : 0.0f,
                    DebugMode = (float)config.DebugMode,
                    CurCharBaseRadius = character.CurCharBaseRadius,
                    CurCharAxisHeight = character.CurCharAxisHeight,
                    PrevCharBaseRadius = character.PrevCharBaseRadius,
                    PrevCharAxisHeight = character.PrevCharAxisHeight,
                    CharMoveDelta = reset ? Vector4.Zero : character.CharMoveDelta,
                    HasVelocityBuffer = velocity != null ? 1f : 0f,
                    HasReactiveMask = reactiveMask != null ? 1f : 0f,
                    VelocityDirection = velocityDirection,
                };
                SharedRenderResources.UploadDynamicCb(ctx, res.TaauResolveCb, ref cb);

                var rcas = new TaauRcasCbData
                {
                    NativeWidth = (uint)nativeW,
                    NativeHeight = (uint)nativeH,
                    InvNativeWidth = 1.0f / nativeW,
                    InvNativeHeight = 1.0f / nativeH,
                    Sharpness = config.TaauSharpness,
                    EncodeSrgb = encodeSrgb ? 1.0f : 0.0f,
                    DebugMode = (float)config.DebugMode,
                    Pad0 = 0.0f,
                };
                SharedRenderResources.UploadDynamicCb(ctx, res.TaauRcasCb, ref rcas);

                // ---- Pass 1: temporal resolve at native resolution (b1 + s6/s7 leaves Keen b0 & StandardSamplers s0..s5 untouched) ----
                cs.Set(res.TaauResolveCs);
                cs.SetConstantBuffer(1, res.TaauResolveCb);
                cs.SetSampler(6, res.LinearClampSampler);
                cs.SetSampler(7, res.PointClampSampler);
                cs.SetShaderResource(0, currentColorSrv);
                cs.SetShaderResource(1, prevSrv);
                cs.SetShaderResource(2, currentDepthSrv);
                cs.SetShaderResource(3, useOpaque ? opaqueDepthPyramidSrv : res.FallbackDepthSrv);
                if (velocity != null) cs.SetShaderResource(RenderEngineSlotMap.SlotTaauVelocity, velocity);
                if (reactiveMask != null) cs.SetShaderResource(RenderEngineSlotMap.SlotTaauReactive, reactiveMask);
                cs.SetUnorderedAccessView(0, nextUav);
                ctx.Dispatch(RenderEngineMath.DispatchGroups(nativeW, 8), RenderEngineMath.DispatchGroups(nativeH, 8), 1);

                // Unbind every CS slot before the history UAV resource is read as a PS SRV.
                cs.SetUnorderedAccessView(0, null);
                cs.Set(null);
                cs.SetConstantBuffer(1, null);
                cs.SetSampler(6, null);
                cs.SetSampler(7, null);
                for (int i = 0; i < 4; i++)
                    cs.SetShaderResource(i, null);

                // ---- Pass 2: RCAS present at native resolution (b1 only, no PS sampler -> zero clobber on b0/s0..s5) ----
                touchedGraphics = true;
                ctx.OutputMerger.SetTargets((DepthStencilView)null, backbufferRtv);
                ctx.OutputMerger.SetBlendState(res.OpaqueBlendState, new RawColor4(0f, 0f, 0f, 0f), -1);
                ctx.OutputMerger.SetDepthStencilState(res.IgnoreDepthState, 0);
                ctx.Rasterizer.SetViewport(new RawViewportF { X = 0f, Y = 0f, Width = nativeW, Height = nativeH, MinDepth = 0f, MaxDepth = 1f });
                ctx.Rasterizer.State = res.NoCullRaster;
                ctx.InputAssembler.InputLayout = null;
                ctx.InputAssembler.PrimitiveTopology = DxPrimitiveTopology.TriangleList;
                ctx.VertexShader.Set(res.TaauRcasPresentVs);
                ctx.PixelShader.Set(res.TaauRcasPresentPs);
                ctx.PixelShader.SetConstantBuffer(1, res.TaauRcasCb);
                ctx.PixelShader.SetShaderResource(0, nextSrv);
                ctx.Draw(3, 0);

                res.SwapTaauHistory();
                return true;
            }
            finally
            {
                try
                {
                    // Must match TaauHooks resync delegates exactly (b1/s6..s7/t0..t3/u0 and PS b1/t0; never touches b0 or s0..s5).
                    cs.Set(null);
                    cs.SetConstantBuffer(1, null);
                    cs.SetSampler(6, null);
                    cs.SetSampler(7, null);
                    for (int i = 0; i < 4; i++)
                        cs.SetShaderResource(i, null);
                    if (velocity != null) cs.SetShaderResource(RenderEngineSlotMap.SlotTaauVelocity, null);
                    if (reactiveMask != null) cs.SetShaderResource(RenderEngineSlotMap.SlotTaauReactive, null);
                    cs.SetUnorderedAccessView(0, null);

                    if (touchedGraphics)
                    {
                        ctx.PixelShader.SetShaderResource(0, null);
                        ctx.PixelShader.SetConstantBuffer(1, null);
                        ctx.VertexShader.Set(null);
                        ctx.PixelShader.Set(null);
                        ctx.OutputMerger.ResetTargets();
                        ctx.OutputMerger.SetBlendState(null);
                        ctx.OutputMerger.SetDepthStencilState(null, 0);
                        ctx.Rasterizer.State = null;
                        ctx.InputAssembler.InputLayout = null;
                        ctx.InputAssembler.PrimitiveTopology = DxPrimitiveTopology.TriangleList;
                    }
                }
                finally
                {
                    if (timer != null && timerSlot >= 0)
                        timer.EndLayer(ctx, EnginePassId.TaauRcas, timerSlot);
                }
            }
        }
    }
}
