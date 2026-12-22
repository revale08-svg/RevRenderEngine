using System;
using System.Threading;
using RevRenderBus;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using VRageMath;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using DxPrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology;

namespace Revale.RenderEngine
{
    public static class IndirectLightPass
    {
        // Trace tuning: metres for geometry thickness/room reach, normalized UV for the screen edge fade.
        const float SsgiThicknessMeters = 0.30f;
        const float SsgiFalloffPower = 2.0f;
        const float SsgiFireflyClampLuma = 8.0f;
        const float SsrThicknessBase = 0.12f;
        const float SsrBorderFade = 0.06f;
        const float SsrFireflyClampLuma = 12.0f;
        const float SsrIndoorLeakMaxDist = 6.0f;

        static long _ssgiFrames;
        static long _ssrFrames;
        static long _frameCounter;
        static int _faulted;
        static volatile string _status = "idle";
        static volatile string _lastFault;

        public static long SsgiFrames { get { return Interlocked.Read(ref _ssgiFrames); } }
        public static long SsrFrames { get { return Interlocked.Read(ref _ssrFrames); } }
        public static bool Faulted { get { return Volatile.Read(ref _faulted) != 0; } }
        public static string Status { get { return _status; } }
        public static string LastFault { get { return _lastFault; } }

        public static void ResetFault()
        {
            _lastFault = null;
            _status = "idle";
            Interlocked.Exchange(ref _faulted, 0);
        }

        public static void ResetFaultsAndCounters(bool resetCounters)
        {
            ResetFault();
            if (resetCounters)
            {
                Interlocked.Exchange(ref _ssgiFrames, 0L);
                Interlocked.Exchange(ref _ssrFrames, 0L);
                Interlocked.Exchange(ref _frameCounter, 0L);
            }
        }

        public static void OnSessionUnload()
        {
            // SharedRenderResources owns the GPU lifetime; unload can arrive on the game thread.
            Interlocked.Exchange(ref _frameCounter, 0L);
            ResetFault();
        }

        public static void ExecuteOnResolver(object rc, SharedRenderResources res, EngineGpuTimer timer, RenderEngineConfig cfg, Action<string> log)
        {
            if (cfg == null || res == null || !cfg.Enabled || rc == null || !RenderEngineHooks.SessionLoaded)
            {
                _status = cfg == null || !cfg.Enabled ? "off" : (Faulted ? "fault" : "idle");
                return;
            }
            if (Faulted)
            {
                _status = "fault";
                return;
            }

            bool touchedCompute = false;
            bool touchedGraphics = false;
            long generation = res.CurrentFrameGeneration;
            try
            {
                bool msaa = RenderEngineHooks.IsMsaaActive();
                if (msaa || (Wave4Render11.StereoEnabled != null && Wave4Render11.StereoEnabled()))
                {
                    _status = msaa ? "msaa-skip" : "stereo-skip";
                    return;
                }

                bool runSsgi = cfg.EnableSsgi && (timer == null || !timer.IsTripped(EnginePassId.Ssgi));
                bool runSsr = cfg.EnableSsr && (timer == null || !timer.IsTripped(EnginePassId.Ssr));
                if (!runSsgi && !runSsr)
                {
                    _status = "off";
                    return;
                }

                _status = "idle";
                DxDeviceContext ctx = RenderEngineHooks.GetDeviceContextOf(rc);
                DxDevice device = RenderEngineHooks.GetDevice();
                if (ctx == null || device == null)
                    return;
                if (Wave4Render11.GBuffer0Srv == null || Wave4Render11.GBuffer2Srv == null || Wave4Render11.LBufferSrv == null
                    || Wave4Render11.LBufferRtv == null || Wave4Render11.InvViewAt0 == null || Wave4Render11.BloomEmissiveness == null)
                {
                    _status = "no-reflection";
                    return;
                }

                Vector2I size = RenderEngineHooks.GetInternalResolution();
                if (!res.HasOpaqueDepthPyramidForFrame(generation, size.X, size.Y))
                {
                    _status = "no-opaque-depth";
                    return;
                }

                Matrix proj = RenderEngineHooks.GetProjection();
                if (!(Math.Abs(proj.M11) > 1e-6f) || !(Math.Abs(proj.M22) > 1e-6f))
                {
                    _status = "invalid-projection";
                    return;
                }

                object gbuffer = RenderEngineHooks.GetGBufferMain();
                if (gbuffer == null) return;
                ShaderResourceView gb0 = Wave4Render11.GBuffer0Srv(gbuffer);
                ShaderResourceView gb1 = RenderEngineHooks.GetGBuffer1SrvOf(gbuffer);
                ShaderResourceView gb2 = Wave4Render11.GBuffer2Srv(gbuffer);
                ShaderResourceView lbufSrv = Wave4Render11.LBufferSrv(gbuffer);
                RenderTargetView lbufRtv = Wave4Render11.LBufferRtv(gbuffer);
                if (!IsLive(gb0) || !IsLive(gb1) || !IsLive(gb2) || !IsLive(lbufSrv) || !IsLive(lbufRtv))
                    return;

                if (!res.EnsureIndirectTargets(device, size.X, size.Y, runSsgi, runSsr)
                    || !res.HasOpaqueDepthPyramidForFrame(generation, size.X, size.Y))
                    return;

                ShaderResourceView depth = res.DepthPyramidSrv;
                ShaderResourceView ao = res.DenoisedAoSrv;
                if (!res.HasValidBentNormalsThisFrame || !IsLive(ao)) ao = res.FallbackWhiteAoSrv;
                float roomGridCount = 0f;
                ShaderResourceView room = runSsr ? AcquireRoomMask(device, out roomGridCount) : null;
                Matrix invViewAt0 = runSsr ? Wave4Render11.InvViewAt0() : default(Matrix);
                float bloomEmissiveness = runSsgi ? Wave4Render11.BloomEmissiveness() : 0f;
                uint frameIndex = TaauHooks.IsActiveThisFrame(cfg, timer)
                    ? (uint)(((Interlocked.Increment(ref _frameCounter) - 1L) & 63L) + 1L)
                    : 0u;
                if (!RenderEngineHooks.SessionLoaded || res.CurrentFrameGeneration != generation)
                    return;

                // Update Keen's OM cache first. The raw path also unbinds hardware, including when used by WARP.
                RenderEngineHooks.UnbindRenderTargets(rc);
                DrawRawPipeline(ctx, res, gb0, gb1, gb2, lbufSrv, lbufRtv, depth, ao, room, size.X, size.Y,
                    ref proj, ref invViewAt0, cfg, bloomEmissiveness, roomGridCount, frameIndex,
                    runSsgi, runSsr, timer, out touchedCompute, out touchedGraphics);

                if (runSsgi) Interlocked.Increment(ref _ssgiFrames);
                if (runSsr) Interlocked.Increment(ref _ssrFrames);
                if (RenderEngineHooks.SessionLoaded && res.CurrentFrameGeneration == generation)
                    _status = "on";
            }
            catch (Exception ex)
            {
                if (RenderEngineHooks.SessionLoaded && res.CurrentFrameGeneration == generation
                    && Interlocked.Exchange(ref _faulted, 1) == 0)
                {
                    _lastFault = ex.Message;
                    _status = "fault";
                    if (log != null) log("IndirectLightPass fault (disabled until /rre reset): " + ex);
                }
            }
            finally
            {
                if (touchedCompute) RenderEngineHooks.ResyncWave4FComputeState(rc);
                if (touchedGraphics) RenderEngineHooks.ResyncWave4FGraphicsState(rc);
            }
        }

        static bool IsLive(DeviceChild view)
        {
            return view != null && !view.IsDisposed && view.NativePointer != IntPtr.Zero;
        }

        static ShaderResourceView AcquireRoomMask(DxDevice device, out float roomGridCount)
        {
            roomGridCount = 0f;
            if (!RenderBus.SupportsSharedResources) return null;

            long frame = RenderBus.CurrentFrameGen;
            object[] bag = RenderBus.TryAcquireSharedResource(SharedResourceKeys.RoomMask, frame);
            if (bag == null || (long)bag[SharedResourceBag.IdxFrameGen] != frame
                || (IntPtr)bag[SharedResourceBag.IdxDevicePtr] != device.NativePointer)
                return null;

            var srv = bag[SharedResourceBag.IdxSrvObject] as ShaderResourceView;
            var meta = bag[SharedResourceBag.IdxMetadata] as float[];
            if (!IsLive(srv) || meta == null || meta.Length < 4 || !(meta[2] > 0.5f)
                || !(meta[0] >= 1f && meta[0] <= 16f))
                return null;
            roomGridCount = meta[0];
            return srv;
        }

        /// <summary>Runs the production dispatch/draw sequence without Render11 or the bus. The caller owns the input views.</summary>
        public static bool DrawRawPipeline(DxDeviceContext ctx, SharedRenderResources res,
            ShaderResourceView gb0, ShaderResourceView gb1, ShaderResourceView gb2, ShaderResourceView lbufSrv, RenderTargetView lbufRtv,
            ShaderResourceView depthPyramidSrv, ShaderResourceView aoSrv, ShaderResourceView roomMaskSrv, int width, int height,
            ref Matrix proj, ref Matrix invViewAt0, RenderEngineConfig cfg, float bloomEmissiveness, float roomGridCount, uint frameIndex)
        {
            if (ctx == null || res == null || cfg == null || !cfg.Enabled
                || !(Math.Abs(proj.M11) > 1e-6f) || !(Math.Abs(proj.M22) > 1e-6f)
                || !IsLive(gb0) || !IsLive(gb1) || !IsLive(gb2) || !IsLive(lbufSrv) || !IsLive(lbufRtv) || !IsLive(depthPyramidSrv))
                return false;

            bool runSsgi = cfg.EnableSsgi;
            bool runSsr = cfg.EnableSsr;
            if (!runSsgi && !runSsr)
                return false;

            // SharpDX can cache (and release) this device on the DeviceContext. Borrow it, do not dispose it.
            if (!res.EnsureIndirectTargets(ctx.Device, width, height, runSsgi, runSsr))
                return false;

            DrawRawPipeline(ctx, res, gb0, gb1, gb2, lbufSrv, lbufRtv, depthPyramidSrv,
                IsLive(aoSrv) ? aoSrv : res.FallbackWhiteAoSrv, roomMaskSrv, width, height,
                ref proj, ref invViewAt0, cfg, bloomEmissiveness, roomGridCount, frameIndex,
                runSsgi, runSsr, null, out _, out _);
            return true;
        }

        static void DrawRawPipeline(DxDeviceContext ctx, SharedRenderResources res,
            ShaderResourceView gb0, ShaderResourceView gb1, ShaderResourceView gb2, ShaderResourceView lbufSrv, RenderTargetView lbufRtv,
            ShaderResourceView depthPyramidSrv, ShaderResourceView aoSrv, ShaderResourceView roomMaskSrv, int width, int height,
            ref Matrix proj, ref Matrix invViewAt0, RenderEngineConfig cfg, float bloomEmissiveness, float roomGridCount, uint frameIndex,
            bool runSsgi, bool runSsr, EngineGpuTimer timer, out bool touchedCompute, out bool touchedGraphics)
        {
            touchedCompute = false;
            touchedGraphics = false;
            int halfW = res.HalfWidth, halfH = res.HalfHeight;
            int gx = RenderEngineMath.DispatchGroups(halfW, 8), gy = RenderEngineMath.DispatchGroups(halfH, 8);
            EngineDebugOverlayMode debugMode = cfg.DebugMode;
            bool debug = (debugMode == EngineDebugOverlayMode.Ssgi && runSsgi) || (debugMode == EngineDebugOverlayMode.Ssr && runSsr);
            var composite = new IndirectCompositeCbData
            {
                FullWidth = (uint)width, FullHeight = (uint)height,
                HalfWidth = (uint)halfW, HalfHeight = (uint)halfH,
                InvFullWidth = 1f / width, InvFullHeight = 1f / height,
                InvHalfWidth = 1f / halfW, InvHalfHeight = 1f / halfH,
                InvProj11 = 1f / proj.M11, InvProj22 = 1f / proj.M22,
                Proj31 = proj.M31, Proj32 = proj.M32,
                SsgiWeight = runSsgi ? 1f : 0f,
                SsrWeight = runSsr ? 1f : 0f,
                SkyLinearDepth = RenderEngineMath.SkyLinearDepth,
                DebugMode = debug ? (float)debugMode : 0f,
                SsrGlossThreshold = cfg.SsrGlossThreshold,
            };

            // Read the lit opaque LBuffer in compute, then write it in composite. Transparent consumers run later.
            ctx.OutputMerger.ResetTargets();
            ComputeShaderStage cs = ctx.ComputeShader;
            EnginePassId measured = runSsgi ? EnginePassId.Ssgi : EnginePassId.Ssr;
            int slot = timer != null ? timer.BeginLayer(ctx, measured) : -1;
            try
            {
                touchedCompute = true;
                try
                {
                    if (runSsgi)
                    {
                        DispatchEmissivePrep(ctx, res, gb0, gb2, depthPyramidSrv, ref composite, bloomEmissiveness, gx, gy);
                        cs.SetUnorderedAccessView(0, null); // Prep output becomes a trace input.
                        DispatchSsgi(ctx, res, depthPyramidSrv, gb1, cfg, ref composite, frameIndex, gx, gy);
                    }

                    if (runSsr)
                    {
                        // With both effects active, SSR owns the shared denoise and composite time.
                        if (runSsgi)
                        {
                            if (slot >= 0) timer.EndLayer(ctx, measured, slot);
                            slot = -1;
                            measured = EnginePassId.Ssr;
                            slot = timer != null ? timer.BeginLayer(ctx, measured) : -1;
                        }
                        DispatchSsr(ctx, res, gb1, gb2, lbufSrv, depthPyramidSrv, roomMaskSrv, cfg, ref proj,
                            ref invViewAt0, ref composite, roomGridCount, frameIndex, gx, gy);
                    }

                    cs.SetUnorderedAccessView(0, null); // Trace outputs become denoise inputs.
                    SharedRenderResources.UploadDynamicCb(ctx, res.IndirectCompositeCb, ref composite);
                    cs.Set(res.IndirectDenoiseCs);
                    cs.SetConstantBuffer(0, res.IndirectCompositeCb);
                    cs.SetShaderResource(0, runSsgi ? res.SsgiRawSrv : res.FallbackBlackSsgiSrv);
                    cs.SetShaderResource(1, runSsr ? res.SsrRawSrv : res.FallbackBlackSsrSrv);
                    cs.SetShaderResource(2, depthPyramidSrv);
                    cs.SetShaderResource(4, gb1);
                    cs.SetShaderResource(5, gb2);
                    cs.SetUnorderedAccessView(0, runSsgi ? res.SsgiDenoisedUav : null);
                    cs.SetUnorderedAccessView(1, runSsr ? res.SsrDenoisedUav : null);
                    ctx.Dispatch(gx, gy, 1);
                }
                finally
                {
                    UnbindCompute(cs); // Release the LBuffer SRV and denoised UAVs before binding the composite.
                }

                touchedGraphics = true;
                DrawComposite(ctx, res, lbufRtv, depthPyramidSrv, gb0, gb1, gb2, aoSrv, width, height, debug, runSsgi, runSsr);
            }
            finally
            {
                if (slot >= 0) timer.EndLayer(ctx, measured, slot);
            }
        }

        static void DispatchEmissivePrep(DxDeviceContext ctx, SharedRenderResources res, ShaderResourceView gb0,
            ShaderResourceView gb2, ShaderResourceView depth, ref IndirectCompositeCbData common, float bloomEmissiveness, int gx, int gy)
        {
            var prep = new SsgiEmissivePrepCbData
            {
                FullWidth = common.FullWidth, FullHeight = common.FullHeight,
                HalfWidth = common.HalfWidth, HalfHeight = common.HalfHeight,
                BloomEmissiveness = bloomEmissiveness,
                FireflyClampLuma = SsgiFireflyClampLuma, SkyLinearDepth = common.SkyLinearDepth,
            };
            SharedRenderResources.UploadDynamicCb(ctx, res.SsgiEmissivePrepCb, ref prep);
            ComputeShaderStage cs = ctx.ComputeShader;
            cs.Set(res.SsgiEmissivePrepCs);
            cs.SetConstantBuffer(0, res.SsgiEmissivePrepCb);
            cs.SetShaderResource(0, gb0);
            cs.SetShaderResource(1, gb2);
            cs.SetShaderResource(2, depth);
            cs.SetUnorderedAccessView(0, res.SsgiEmissiveHalfUav);
            ctx.Dispatch(gx, gy, 1);
        }

        static void DispatchSsgi(DxDeviceContext ctx, SharedRenderResources res, ShaderResourceView depth, ShaderResourceView gb1,
            RenderEngineConfig cfg, ref IndirectCompositeCbData common, uint frameIndex, int gx, int gy)
        {
            SsgiQualityParams quality = RenderEngineMath.GetSsgiParams(cfg.Quality);
            var cb = new SsgiSsilvbCbData
            {
                FullWidth = common.FullWidth, FullHeight = common.FullHeight,
                HalfWidth = common.HalfWidth, HalfHeight = common.HalfHeight,
                InvFullWidth = common.InvFullWidth, InvFullHeight = common.InvFullHeight,
                InvHalfWidth = common.InvHalfWidth, InvHalfHeight = common.InvHalfHeight,
                InvProj11 = common.InvProj11, InvProj22 = common.InvProj22,
                Proj31 = common.Proj31, Proj32 = common.Proj32,
                EffectRadius = cfg.SsgiRadiusMeters,
                ThicknessMeters = SsgiThicknessMeters, RadiusPixelsCap = quality.RadiusPixelsCap, SkyLinearDepth = common.SkyLinearDepth,
                SliceCount = quality.SliceCount, StepsPerSlice = quality.StepsPerSlice, FrameIndex = frameIndex, Intensity = cfg.SsgiIntensity,
                FireflyClampLuma = SsgiFireflyClampLuma, FalloffPower = SsgiFalloffPower,
            };
            SharedRenderResources.UploadDynamicCb(ctx, res.SsgiSsilvbCb, ref cb);
            ComputeShaderStage cs = ctx.ComputeShader;
            cs.Set(res.SsgiSsilvbCs);
            cs.SetConstantBuffer(0, res.SsgiSsilvbCb);
            cs.SetShaderResource(0, depth);
            cs.SetShaderResource(1, gb1);
            cs.SetShaderResource(2, res.SsgiEmissiveHalfSrv);
            cs.SetUnorderedAccessView(0, res.SsgiRawUav);
            ctx.Dispatch(gx, gy, 1);
        }

        static void DispatchSsr(DxDeviceContext ctx, SharedRenderResources res, ShaderResourceView gb1, ShaderResourceView gb2,
            ShaderResourceView lbuf, ShaderResourceView depth, ShaderResourceView room, RenderEngineConfig cfg,
            ref Matrix proj, ref Matrix invViewAt0, ref IndirectCompositeCbData common, float roomGridCount, uint frameIndex,
            int gx, int gy)
        {
            SsrQualityParams quality = RenderEngineMath.GetSsrParams(cfg.Quality);
            var cb = new OpaqueSsrCbData
            {
                InvViewAt0T = Matrix.Transpose(invViewAt0),
                FullWidth = common.FullWidth, FullHeight = common.FullHeight,
                HalfWidth = common.HalfWidth, HalfHeight = common.HalfHeight,
                InvFullWidth = common.InvFullWidth, InvFullHeight = common.InvFullHeight,
                InvHalfWidth = common.InvHalfWidth, InvHalfHeight = common.InvHalfHeight,
                Proj11 = proj.M11, Proj22 = proj.M22, InvProj11 = common.InvProj11, InvProj22 = common.InvProj22,
                Proj31 = common.Proj31, Proj32 = common.Proj32, SkyLinearDepth = common.SkyLinearDepth,
                MaxDistance = cfg.SsrMaxDistance * quality.MaxDistanceMultiplier,
                GlossThreshold = cfg.SsrGlossThreshold, ThicknessBase = SsrThicknessBase,
                BorderFade = SsrBorderFade, FireflyClampLuma = SsrFireflyClampLuma,
                MaxSteps = quality.MaxSteps, BinarySteps = quality.BinarySteps, FrameIndex = frameIndex,
                RoomGridCount = room != null ? roomGridCount : 0f,
                IndoorLeakMaxDist = SsrIndoorLeakMaxDist, Intensity = cfg.SsrIntensity,
            };
            SharedRenderResources.UploadDynamicCb(ctx, res.OpaqueSsrCb, ref cb);
            ComputeShaderStage cs = ctx.ComputeShader;
            cs.Set(res.OpaqueHiZSsrCs);
            cs.SetConstantBuffer(0, res.OpaqueSsrCb);
            cs.SetShaderResource(0, depth);
            cs.SetShaderResource(1, gb1);
            cs.SetShaderResource(2, gb2);
            cs.SetShaderResource(3, lbuf);
            cs.SetShaderResource(7, room);
            cs.SetSampler(0, res.PointClampSampler);
            cs.SetSampler(1, res.LinearClampSampler);
            cs.SetUnorderedAccessView(0, res.SsrRawUav);
            ctx.Dispatch(gx, gy, 1);
        }

        static void UnbindCompute(ComputeShaderStage cs)
        {
            for (int i = 0; i < SharedRenderResources.DepthPyramidMips; i++) cs.SetUnorderedAccessView(i, null);
            for (int i = 0; i < 8; i++) cs.SetShaderResource(i, null);
            cs.SetConstantBuffer(0, null);
            cs.SetSampler(0, null);
            cs.SetSampler(1, null);
            cs.Set(null);
        }

        static void DrawComposite(DxDeviceContext ctx, SharedRenderResources res, RenderTargetView lbuf,
            ShaderResourceView depth, ShaderResourceView gb0, ShaderResourceView gb1, ShaderResourceView gb2,
            ShaderResourceView ao, int width, int height, bool debug, bool runSsgi, bool runSsr)
        {
            PixelShaderStage ps = ctx.PixelShader;
            try
            {
                ctx.OutputMerger.SetTargets((DepthStencilView)null, lbuf);
                ctx.OutputMerger.SetBlendState(debug ? res.OpaqueBlendState : res.AdditiveBlendState, default(RawColor4), -1);
                ctx.OutputMerger.SetDepthStencilState(res.IgnoreDepthState, 0);
                ctx.Rasterizer.SetViewport(0f, 0f, width, height, 0f, 1f);
                ctx.Rasterizer.State = res.NoCullRaster;
                ctx.InputAssembler.InputLayout = null;
                ctx.InputAssembler.PrimitiveTopology = DxPrimitiveTopology.TriangleList;
                ctx.VertexShader.Set(res.IndirectCompositeVs);
                ps.Set(res.IndirectCompositePs);
                ps.SetConstantBuffer(0, res.IndirectCompositeCb);
                ps.SetShaderResource(0, runSsgi ? res.SsgiDenoisedSrv : res.FallbackBlackSsgiSrv);
                ps.SetShaderResource(1, runSsr ? res.SsrDenoisedSrv : res.FallbackBlackSsrSrv);
                ps.SetShaderResource(2, depth);
                ps.SetShaderResource(3, gb0);
                ps.SetShaderResource(4, gb1);
                ps.SetShaderResource(5, gb2);
                ps.SetShaderResource(6, ao);
                ps.SetSampler(0, res.PointClampSampler);
                ps.SetSampler(1, res.LinearClampSampler);
                ctx.Draw(3, 0);
            }
            finally
            {
                for (int i = 0; i < 8; i++) ps.SetShaderResource(i, null);
                ps.SetConstantBuffer(0, null);
                ps.SetSampler(0, null);
                ps.SetSampler(1, null);
                ctx.VertexShader.Set(null);
                ps.Set(null);
                ctx.OutputMerger.ResetTargets();
                ctx.OutputMerger.SetBlendState(null);
                ctx.OutputMerger.SetDepthStencilState(null, 0);
                ctx.Rasterizer.State = null;
                // IA is already null-layout / TriangleList, matching the managed resync.
            }
        }
    }
}
