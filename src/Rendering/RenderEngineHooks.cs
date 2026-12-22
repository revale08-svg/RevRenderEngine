using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using RevRenderBus;
using SharpDX.Direct3D11;
using VRageMath;
using DxDevice = SharpDX.Direct3D11.Device;
using DxPrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    public struct Render11HookProbeReport
    {
        public bool AllCoreTargetsFound;
        public int CompiledDelegateCount;
        public int ExpectedDelegateCount;
        public string MissingSummary;
    }

    /// <summary>
    /// Zero-allocation Expression-compiled Harmony hooks on SE 1.211 VRage.Render11:
    ///   1. MyRender11.DrawGameScene (Prefix + Finalizer): render-thread deferred cleanup, frame generation, immediate GPU timer brackets
    ///   2. MyHBAO.Run (Prefix): Compute 5-mip LDS Depth Pyramid + XeGTAO + Bent Normals + Bilateral Denoise
    ///   3. MyFXAA.Run (Prefix): Compute CMAA2 anti-aliasing + format-safe Copy PS
    ///   4. MyEnvProbeProcessing.Prefilter &amp; Blend (Prefixes): 64-sample Compute GGX + zero-alloc 6-face Compute blend
    /// Every hook degrades immediately to vanilla Keen code on toggle, MSAA, GPU budget cutoff, or fault.
    /// </summary>
    public static class RenderEngineHooks
    {
        public const string HarmonyId = "rev.renderengine.m1";
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        static readonly object _installLock = new object();
        static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installed = new List<KeyValuePair<MethodBase, MethodInfo>>();

        static SharedRenderResources _resources;
        static EngineGpuTimer _timer;
        static volatile RenderEngineConfig _config = RenderEngineConfig.CreateDefault();
        static Action<string> _log;

        // Live telemetry counters (Interlocked, DBG-05 compliant)
        static long _aoFrames;
        static long _cmaa2Frames;
        static long _probePrefilters;
        static long _probeBlends;

        // Fault isolation flags (first error logs once and falls back to vanilla cleanly)
        static int _aoFaulted;
        static int _cmaa2Faulted;
        static int _probeFaulted;
        static volatile string _lastFault;

        // Compiled zero-allocation Expression delegates for VRage.Render11
        static bool _reflectionReady;
        static Func<DxDevice> _getDevice;
        static Func<object> _getImmediateRc;
        static Func<bool> _getMsaa;
        static Func<Matrix> _getProjection;
        static Func<object, DxDeviceContext> _getRcDeviceContext;
        static Func<object, Resource> _getResource;
        static Func<object, Vector2I> _getResourceSize;
        static Func<object, RenderTargetView> _getRtv;
        static Func<object, ShaderResourceView> _getSrv;
        static Func<object, ShaderResourceView> _getGBufferResolvedDepthSrv;
        static Func<object, ShaderResourceView> _getGBuffer1Srv;
        static Func<object> _getGBufferMain;
        static Func<Vector2I> _getResolutionI;
        static Action<object> _rcSetRtvNull;
        static Action<object> _invalidateComputeStage;
        static Action<object> _invalidateGraphicsStateForCmaa2;
        static Action<object> _invalidateGraphicsStateForStarfield;
        static Action<object> _invalidateLightingPixelBindings;
        static Action<object> _invalidateSkyboxBakeCompute;
        static Action<object> _invalidateWave4FComputeState;
        static Action<object> _invalidateWave4FGraphicsState;

        public static bool IsInstalled { get; private set; }
        public static long AoFrames { get { return Interlocked.Read(ref _aoFrames); } }
        public static long Cmaa2Frames { get { return Interlocked.Read(ref _cmaa2Frames); } }
        public static long ProbePrefilters { get { return Interlocked.Read(ref _probePrefilters); } }
        public static long ProbeBlends { get { return Interlocked.Read(ref _probeBlends); } }
        public static string LastFault { get { return _lastFault; } }
        public static bool AoHealthy { get { return _aoFaulted == 0 && (_timer == null || !_timer.IsTripped(EnginePassId.DepthAndAo)); } }

        public static bool IsMsaaActive()
        {
            return _getMsaa != null && _getMsaa();
        }

        public static void SetConfig(RenderEngineConfig cfg)
        {
            if (cfg != null) _config = cfg;
        }

        // ---- Wave 4C accessors (compiled delegates stay private; these are the only supported entry points) ----
        public static RenderEngineConfig CurrentConfig { get { return _config; } }
        public static SharedRenderResources Resources { get { return _resources; } }
        public static EngineGpuTimer Timer { get { return _timer; } }
        /// <summary>True while a world session is loaded (Plugin.Update); gates the RoomMaskDemand publication.</summary>
        public static volatile bool SessionLoaded;
        public static Wave4ProbeReport Wave4Report;
        public static DxDevice GetDevice() { return _getDevice != null ? _getDevice() : null; }
        public static DxDeviceContext GetDeviceContextOf(object rc) { return rc != null && _getRcDeviceContext != null ? _getRcDeviceContext(rc) : null; }
        public static RenderTargetView GetRtvOf(object rtvBindable) { return rtvBindable != null && _getRtv != null ? _getRtv(rtvBindable) : null; }
        public static Vector2I GetInternalResolution() { return _getResolutionI != null ? _getResolutionI() : new Vector2I(0, 0); }
        internal static Vector2I GetResourceSizeOf(object resource) => resource != null && _getResourceSize != null
            ? _getResourceSize(resource) : default(Vector2I);
        public static void ResyncComputeState(object rc) { if (rc != null && _invalidateComputeStage != null) InvalidateComputeStage(rc); }
        public static object GetGBufferMain() { return _getGBufferMain != null ? _getGBufferMain() : null; }
        public static ShaderResourceView GetGBuffer1SrvOf(object gbuffer) { return gbuffer != null && _getGBuffer1Srv != null ? _getGBuffer1Srv(gbuffer) : null; }
        public static Matrix GetProjection() { return _getProjection != null ? _getProjection() : Matrix.Identity; }
        internal static void UnbindRenderTargets(object rc) { _rcSetRtvNull(rc); }

        public static void ResyncWave4FComputeState(object rc)
        {
            if (rc == null || _invalidateWave4FComputeState == null) return;
            try { _invalidateWave4FComputeState(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
        }

        public static void ResyncWave4FGraphicsState(object rc)
        {
            if (rc == null || _invalidateWave4FGraphicsState == null) return;
            try { _rcSetRtvNull(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
            try { _invalidateWave4FGraphicsState(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
        }

        /// <summary>PUL-75: after StarfieldPass — VS/PS b7, shaders, blend/depth/raster (SRV slots 103-105 are outside Keen's 32-entry SRV cache; never CMAA2 resync).</summary>
        public static void ResyncStarfieldGraphicsState(object rc)
        {
            if (rc == null || _invalidateGraphicsStateForStarfield == null) return;
            try { _rcSetRtvNull(rc); } catch (Exception ex) { LogResyncFault(ex); }
            try { _invalidateGraphicsStateForStarfield(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
        }
        /// <summary>PUL-75: after lighting — PS b7 + s8 only (t99/t102/t103 are outside Keen's 32-entry SRV cache; never VS slots).</summary>
        public static void ResyncLightingPixelBindings(object rc)
        {
            if (rc == null || _invalidateLightingPixelBindings == null) return;
            try { _invalidateLightingPixelBindings(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
        }
        /// <summary>PUL-75: after skybox bake — CS shader, b0, uav0 only.</summary>
        public static void ResyncSkyboxBakeCompute(object rc)
        {
            if (rc == null || _invalidateSkyboxBakeCompute == null) return;
            try { _invalidateSkyboxBakeCompute(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
        }
        /// <summary>Surgical resync (VS/PS shader fields, m_state RTV/blend/depth/raster/viewport/topology) after a raw D3D11 graphics draw plus SetRtvNull.</summary>
        public static void ResyncGraphicsState(object rc)
        {
            if (rc == null || _invalidateGraphicsStateForCmaa2 == null) return;
            try { _rcSetRtvNull(rc); } catch (Exception ex) { LogResyncFault(ex); }
            InvalidateGraphicsStateForCmaa2(rc);
        }

        public static void ResetFaultsAndCounters(bool resetCounters = false)
        {
            Interlocked.Exchange(ref _aoFaulted, 0);
            Interlocked.Exchange(ref _cmaa2Faulted, 0);
            Interlocked.Exchange(ref _probeFaulted, 0);
            _lastFault = null;
            if (resetCounters)
            {
                Interlocked.Exchange(ref _aoFrames, 0);
                Interlocked.Exchange(ref _cmaa2Frames, 0);
                Interlocked.Exchange(ref _probePrefilters, 0);
                Interlocked.Exchange(ref _probeBlends, 0);
            }
        }

        /// <summary>
        /// Offline &amp; runtime reflection verification gate against a real VRage.Render11.dll assembly.
        /// </summary>
        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            var missing = new List<string>();
            Type render11 = Lookup(typeLookup, "VRageRender.MyRender11", missing);
            Type hbao = Lookup(typeLookup, "VRageRender.MyHBAO", missing);
            Type fxaa = Lookup(typeLookup, "VRageRender.MyFXAA", missing);
            Type envProc = Lookup(typeLookup, "VRage.Render11.LightingStage.EnvironmentProbe.MyEnvProbeProcessing", missing);
            Type rcType = Lookup(typeLookup, "VRage.Render11.RenderContext.MyRenderContext", missing);
            Type gbufType = Lookup(typeLookup, "VRage.Render11.Resources.MyGBuffer", missing);
            Type resType = Lookup(typeLookup, "VRage.Render11.Resources.IResource", missing);
            Type rtvType = Lookup(typeLookup, "VRage.Render11.Resources.IRtvBindable", missing);
            Type srvType = Lookup(typeLookup, "VRage.Render11.Resources.ISrvBindable", missing);
            Type lightsType = Lookup(typeLookup, "VRage.Render11.LightingStage.MyLightsRendering", missing);

            MethodInfo drawGameScene = render11 == null ? null : render11.GetMethods(All).FirstOrDefault(m => m.Name == "DrawGameScene" && m.GetParameters().Length == 2);
            MethodInfo hbaoRun = hbao == null ? null : hbao.GetMethods(All).FirstOrDefault(m => m.Name == "Run" && m.GetParameters().Length == 4);
            MethodInfo fxaaRun = fxaa == null ? null : fxaa.GetMethods(All).FirstOrDefault(m => m.Name == "Run" && m.GetParameters().Length == 3);
            MethodInfo envPrefilter = envProc == null ? null : envProc.GetMethods(All).FirstOrDefault(m => m.Name == "Prefilter" && m.GetParameters().Length == 5);
            MethodInfo envBlend = envProc == null ? null : envProc.GetMethods(All).FirstOrDefault(m => m.Name == "Blend" && m.GetParameters().Length == 7);
            MethodInfo lightsRender = lightsType == null ? null : lightsType.GetMethods(All).FirstOrDefault(m => m.Name == "Render" && m.IsStatic && m.GetParameters().Length == 4);

            if (drawGameScene == null) missing.Add("MyRender11.DrawGameScene(2)");
            if (hbaoRun == null) missing.Add("MyHBAO.Run(4)");
            if (fxaaRun == null) missing.Add("MyFXAA.Run(3)");
            if (envPrefilter == null) missing.Add("MyEnvProbeProcessing.Prefilter(5)");
            if (envBlend == null) missing.Add("MyEnvProbeProcessing.Blend(7)");
            if (lightsRender == null) missing.Add("MyLightsRendering.Render(4)");

            int compiled = 0;
            const int expected = 21;
            if (missing.Count == 0)
            {
                if (CompileDelegates(render11, rcType, gbufType, resType, rtvType, srvType, out compiled, missing))
                    _reflectionReady = true;
            }

            return new Render11HookProbeReport
            {
                AllCoreTargetsFound = missing.Count == 0 && compiled == expected,
                CompiledDelegateCount = compiled,
                ExpectedDelegateCount = expected,
                MissingSummary = missing.Count == 0 ? "none" : string.Join(", ", missing.ToArray()),
            };
        }

        public static bool Install(Harmony harmony, SharedRenderResources resources, EngineGpuTimer timer, RenderEngineConfig cfg, Action<string> log)
        {
            lock (_installLock)
            {
                _resources = resources;
                _timer = timer;
                _config = cfg ?? RenderEngineConfig.CreateDefault();
                _log = log;
                ResetFaultsAndCounters(resetCounters: true);

                if (harmony == null || resources == null)
                    return false;
                if (IsInstalled)
                    return true;

                Render11HookProbeReport probe = ProbeRender11(n => AccessTools.TypeByName(n));
                if (!probe.AllCoreTargetsFound)
                {
                    _lastFault = "Missing Render11 targets: " + probe.MissingSummary;
                    if (_log != null) _log("RenderEngineHooks install ABORTED: " + _lastFault);
                    return false;
                }

                Type render11 = AccessTools.TypeByName("VRageRender.MyRender11");
                Type hbao = AccessTools.TypeByName("VRageRender.MyHBAO");
                Type fxaa = AccessTools.TypeByName("VRageRender.MyFXAA");
                Type envProc = AccessTools.TypeByName("VRage.Render11.LightingStage.EnvironmentProbe.MyEnvProbeProcessing");

                MethodInfo drawGameScene = render11.GetMethods(All).First(m => m.Name == "DrawGameScene" && m.GetParameters().Length == 2);
                MethodInfo hbaoRun = hbao.GetMethods(All).First(m => m.Name == "Run" && m.GetParameters().Length == 4);
                MethodInfo fxaaRun = fxaa.GetMethods(All).First(m => m.Name == "Run" && m.GetParameters().Length == 3);
                MethodInfo envPrefilter = envProc.GetMethods(All).First(m => m.Name == "Prefilter" && m.GetParameters().Length == 5);
                MethodInfo envBlend = envProc.GetMethods(All).First(m => m.Name == "Blend" && m.GetParameters().Length == 7);
                Type lightsType = AccessTools.TypeByName("VRage.Render11.LightingStage.MyLightsRendering");
                MethodInfo lightsRender = lightsType.GetMethods(All).First(m => m.Name == "Render" && m.IsStatic && m.GetParameters().Length == 4);

                PatchOne(harmony, drawGameScene, nameof(DrawGameScenePrefix), nameof(DrawGameSceneFinalizer));
                PatchOne(harmony, hbaoRun, nameof(HbaoRunPrefix), null);
                PatchOne(harmony, fxaaRun, nameof(FxaaRunPrefix), null);
                PatchOne(harmony, envPrefilter, nameof(EnvPrefilterPrefix), null);
                PatchOne(harmony, envBlend, nameof(EnvBlendPrefix), null);
                PatchOne(harmony, lightsRender, nameof(LightsRenderPrefix), nameof(LightsRenderFinalizer));

                IsInstalled = _installed.Count >= 8;
                try { Wave4Report = Wave4Render11.Probe(n => AccessTools.TypeByName(n)); }
                catch (Exception ex) { Wave4Report = new Wave4ProbeReport { MissingSummary = ex.Message, Expected = Wave4Render11.ExpectedTargets }; }
                if (_log != null) _log("Wave4 reflection: " + Wave4Report.Compiled + "/" + Wave4Report.Expected + " (" + Wave4Report.MissingSummary + ")");
                if (_log != null) _log("RenderEngineHooks installed (" + _installed.Count + " hooks, " + probe.CompiledDelegateCount + "/" + probe.ExpectedDelegateCount + " delegates)");
                return IsInstalled;
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (_installLock)
            {
                if (harmony != null)
                {
                    for (int i = 0; i < _installed.Count; i++)
                    {
                        try { harmony.Unpatch(_installed[i].Key, _installed[i].Value); }
                        catch { }
                    }
                }
                _installed.Clear();
                IsInstalled = false;
                _resources = null;
                _timer = null;
            }
        }

        static void PatchOne(Harmony h, MethodBase target, string prefixName, string finalizerName)
        {
            const BindingFlags SN = BindingFlags.Static | BindingFlags.NonPublic;
            MethodInfo pre = prefixName != null ? typeof(RenderEngineHooks).GetMethod(prefixName, SN) : null;
            MethodInfo fin = finalizerName != null ? typeof(RenderEngineHooks).GetMethod(finalizerName, SN) : null;
            h.Patch(target, prefix: pre != null ? new HarmonyMethod(pre) : null, finalizer: fin != null ? new HarmonyMethod(fin) : null);
            if (pre != null) _installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, pre));
            if (fin != null) _installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, fin));
        }

        // ==================== Harmony Callbacks (Zero-Alloc Hot Paths) ====================

        static void DrawGameScenePrefix(object __0)
        {
            try
            {
                // Render thread, before MyRenderScheduler starts workers: safe point to dispose retired/unloaded views.
                if (_resources != null)
                {
                    RenderEngineConfig cfg = _config;
                    EngineGpuTimer timer = _timer;
                    _resources.DrainDeferredCleanupOnRenderThread(
                        keepSsgi: cfg.Enabled && cfg.EnableSsgi && (timer == null || !timer.IsTripped(EnginePassId.Ssgi)),
                        keepSsr: cfg.Enabled && cfg.EnableSsr && (timer == null || !timer.IsTripped(EnginePassId.Ssr)));
                    _resources.AdvanceFrameGeneration();
                }
                if (_reflectionReady)
                {
                    DxDevice dev = _getDevice();
                    object immRc = _getImmediateRc();
                    DxDeviceContext immCtx = immRc != null ? _getRcDeviceContext(immRc) : null;
                    if (_timer != null && _config.Enabled && dev != null && immCtx != null)
                    {
                        _timer.EnsureInitialized(dev);
                        _timer.BeginFrameImmediate(immCtx);
                    }
                    // v0.3.1 graduated shadow-caster LOD: zero-alloc fast path; drains live /rre toggle changes on the render thread.
                    ShadowLodHooks.ReconcileOnRenderThread();
                    // v0.8.0 Active-Horizon GPU virtualization + 1 Hz DXGI budget governor (RT1, outside mesh batch Commit, before MyRenderScheduler).
                    try { VramBudgetGovernorHooks.OnRenderThreadTick(); } catch { }
                    try { ActiveHorizonVramHooks.OnRenderThreadTick(); } catch { }
                    // Route 2b TAAU: manages internal scale (or restores native when disabled), injects 5 consistent
                    // jittered matrices, and guards offscreen screenshot targets (__0 != Backbuffer).
                    TaauHooks.OnDrawGameSceneBegin(_config, _resources, _timer, __0);
                    SkyboxHooks.OnFrameBegin(_config, _resources, immRc, immCtx);
                }
            }
            catch { }
        }

        /// <summary>Finalizer: always restores TAAU jittered matrices and closes the immediate-context timer bracket, even if DrawGameScene throws; exception passes through unchanged.</summary>
        static Exception DrawGameSceneFinalizer(Exception __exception)
        {
            try
            {
                TaauHooks.OnDrawGameSceneEnd();
            }
            catch { }
            try
            {
                if (_reflectionReady && _timer != null)
                {
                    object immRc = _getImmediateRc();
                    DxDeviceContext immCtx = immRc != null ? _getRcDeviceContext(immRc) : null;
                    if (immCtx != null)
                        _timer.EndFrameImmediate(immCtx);
                }
            }
            catch { }
            return __exception;
        }

        /// <summary>
        /// Runs on MyGBufferResolver's deferred RC right after AO and strictly BEFORE water/transparents:
        /// guarantees the hoisted opaque depth pyramid exists when TAAU is active even if both SSCS and XeGTAO were skipped.
        /// Single-boolean fast-path when SSCS or XeGTAO already built the pyramid this frame.
        /// </summary>
        static void LightsRenderPrefix(object __0)
        {
            RenderEngineConfig cfg = _config;
            if (!_reflectionReady || _resources == null || cfg == null || !cfg.Enabled || _getMsaa())
                return;

            bool needPyramid = cfg.EnableAo || cfg.EnableSscs || cfg.EnableSsgi || cfg.EnableSsr
                || TaauHooks.IsActiveThisFrame(cfg, _timer) || RenderBus.SupportsSharedResources;
            if (!needPyramid)
                return;

            Vector2I size = _getResolutionI();
            if (size.X <= 0 || size.Y <= 0)
                return;
            if (_resources.HasOpaqueDepthPyramidForFrame(_resources.CurrentFrameGeneration, size.X, size.Y))
                return;

            bool touchedCompute = false;
            try
            {
                DxDevice dev = _getDevice();
                DxDeviceContext ctx = _getRcDeviceContext(__0);
                object gb = _getGBufferMain();
                ShaderResourceView depthSrv = gb != null ? _getGBufferResolvedDepthSrv(gb) : null;
                if (dev == null || ctx == null || depthSrv == null)
                    return;

                Matrix proj = _getProjection();
                _rcSetRtvNull(__0);
                bool builtNow;
                if (DepthPyramidPass.EnsureBuilt(dev, ctx, _resources, depthSrv, size.X, size.Y, ref proj, out builtNow, out touchedCompute))
                { }
            }
            catch { }
            finally
            {
                if (touchedCompute) InvalidateComputeStage(__0);
            }
        }

        /// <summary>
        /// Always releases the LightDir bindings on the lighting context. On success, records indirect light in
        /// the resolver's command list, before the scheduler executes the transparent command list.
        /// The original lighting exception passes through unchanged.
        /// </summary>
        static Exception LightsRenderFinalizer(object __0, Exception __exception)
        {
            try
            {
                if (BentNormalLightPatch.ConsumeBoundFlagOnCurrentThread() && _reflectionReady)
                    BentNormalLightPatch.UnbindAfterLighting(__0);
            }
            catch { }

            SharedRenderResources resources = _resources;
            if (__exception == null && _reflectionReady && resources != null)
            {
                try { IndirectLightPass.ExecuteOnResolver(__0, resources, _timer, _config, _log); }
                catch { }
            }
            return __exception;
        }

        static bool HbaoRunPrefix(object __0, object __1, object __2)
        {
            RenderEngineConfig cfg = _config;
            if (!cfg.Enabled || !cfg.EnableAo || !_reflectionReady || _resources == null || _aoFaulted != 0)
                return true;
            if (_timer != null && _timer.IsTripped(EnginePassId.DepthAndAo))
                return true;
            if (_getMsaa())
                return true;

            bool touchedCompute = false;
            try
            {
                DxDevice dev = _getDevice();
                DxDeviceContext ctx = _getRcDeviceContext(__0);
                Resource dstRes = _getResource(__1);
                Vector2I size = _getResourceSize(__1);
                ShaderResourceView depthSrv = _getGBufferResolvedDepthSrv(__2);
                ShaderResourceView gb1Srv = _getGBuffer1Srv(__2);
                Matrix proj = _getProjection();

                if (dev == null || ctx == null || dstRes == null || depthSrv == null || gb1Srv == null || size.X <= 0 || size.Y <= 0)
                    return true;

                _rcSetRtvNull(__0);
                RenderBus.RecordBreadcrumb(RenderEngineSlotMap.BusOwner, "AO", "XeGTAO");
                bool ok = XeGtaoPass.Execute(dev, ctx, _resources, depthSrv, gb1Srv, dstRes, size.X, size.Y, ref proj, cfg, out touchedCompute, _timer);
                if (!ok)
                    return true;

                Interlocked.Increment(ref _aoFrames);
                return false;
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _aoFaulted, 1) == 0)
                {
                    _lastFault = "XeGTAO: " + ex.Message;
                    if (_log != null) _log("XeGTAO fault -> falling back to vanilla MyHBAO: " + ex);
                }
                return true;
            }
            finally
            {
                if (touchedCompute) InvalidateComputeStage(__0);
            }
        }

        /// <summary>
        /// Keen's MyRenderContext caches CS/VS/PS bindings and skips redundant Set calls. Our passes mutate the raw
        /// D3D11 context, so the cache must be resynced or the next lighting pass dispatches with CB0 = null (TDR hang).
        /// </summary>
        static void InvalidateComputeStage(object rc)
        {
            try { _invalidateComputeStage(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
        }

        static void InvalidateGraphicsStateForCmaa2(object rc)
        {
            try { _invalidateGraphicsStateForCmaa2(rc); }
            catch (Exception ex) { LogResyncFault(ex); }
        }

        static void LogResyncFault(Exception ex)
        {
            if (_log != null) _log("MyRenderContext cache resync fault: " + ex.Message);
        }

        static bool FxaaRunPrefix(object __0, object __1, object __2)
        {
            RenderEngineConfig cfg = _config;
            if (!cfg.Enabled || !_reflectionReady || _resources == null)
                return true;
            if (_getMsaa())
                return true;

            // Route 2b mutual exclusion: when TAAU is active this frame, skip both vanilla FXAA and CMAA2 so
            // TAAU receives crisp un-blurred pixels, copying src -> dst because DrawGameScene swaps to fxaaTex.
            if (TaauHooks.IsActiveThisFrame(cfg, _timer))
            {
                try
                {
                    DxDeviceContext ctx = _getRcDeviceContext(__0);
                    Resource dstRes = _getResource(__1);
                    Resource srcRes = _getResource(__2);
                    Vector2I dstSize = _getResourceSize(__1);
                    Vector2I srcSize = _getResourceSize(__2);
                    if (ctx != null && dstRes != null && srcRes != null && dstSize.X == srcSize.X && dstSize.Y == srcSize.Y)
                    {
                        _rcSetRtvNull(__0);
                        if (srcRes.NativePointer != dstRes.NativePointer)
                            ctx.CopyResource(srcRes, dstRes);
                        return false;
                    }
                }
                catch { }
                return true;
            }

            if (!cfg.EnableAntiAliasing || _cmaa2Faulted != 0)
                return true;
            if (_timer != null && _timer.IsTripped(EnginePassId.Cmaa2))
                return true;

            bool touchedCompute = false;
            bool touchedGraphics = false;
            try
            {
                DxDevice dev = _getDevice();
                DxDeviceContext ctx = _getRcDeviceContext(__0);
                RenderTargetView dstRtv = _getRtv(__1);
                Vector2I size = _getResourceSize(__1);
                ShaderResourceView srcSrv = _getSrv(__2);

                if (dev == null || ctx == null || dstRtv == null || srcSrv == null || size.X <= 0 || size.Y <= 0)
                    return true;

                _rcSetRtvNull(__0);
                bool ok = Cmaa2Pass.Execute(dev, ctx, _resources, srcSrv, dstRtv, size.X, size.Y, cfg, out touchedCompute, out touchedGraphics, _timer);
                if (!ok)
                    return true;

                Interlocked.Increment(ref _cmaa2Frames);
                return false;
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _cmaa2Faulted, 1) == 0)
                {
                    _lastFault = "CMAA2: " + ex.Message;
                    if (_log != null) _log("CMAA2 fault -> falling back to vanilla MyFXAA: " + ex);
                }
                return true;
            }
            finally
            {
                if (touchedCompute) InvalidateComputeStage(__0);
                if (touchedGraphics) InvalidateGraphicsStateForCmaa2(__0);
            }
        }

        static bool EnvPrefilterPrefix(object __0, int __1, int __2, object __3, object __4)
        {
            RenderEngineConfig cfg = _config;
            if (!cfg.Enabled || !cfg.EnableEnvProbe || !_reflectionReady || _resources == null || _probeFaulted != 0)
                return true;
            if (_timer != null && _timer.IsTripped(EnginePassId.EnvProbe))
                return true;

            bool touchedCompute = false;
            try
            {
                DxDevice dev = _getDevice();
                DxDeviceContext ctx = _getRcDeviceContext(__0);
                var probeTex = _getResource(__3) as Texture2D;
                ShaderResourceView probeSrv = _getSrv(__3);
                var prefTex = _getResource(__4) as Texture2D;

                if (dev == null || ctx == null || probeTex == null || probeSrv == null || prefTex == null)
                    return true;

                _rcSetRtvNull(__0);
                bool ok = EnvProbeComputePass.PrefilterFace(dev, ctx, _resources, __1, __2, probeTex, probeSrv, prefTex, cfg, out touchedCompute, _timer);
                if (!ok)
                    return true;

                Interlocked.Increment(ref _probePrefilters);
                return false;
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _probeFaulted, 1) == 0)
                {
                    _lastFault = "EnvProbePrefilter: " + ex.Message;
                    if (_log != null) _log("EnvProbe Prefilter fault -> falling back to vanilla: " + ex);
                }
                return true;
            }
            finally
            {
                if (touchedCompute) InvalidateComputeStage(__0);
            }
        }

        static bool EnvBlendPrefix(object __0, bool __1, object __2, object __3, object __4, float __5, float __6)
        {
            RenderEngineConfig cfg = _config;
            if (!cfg.Enabled || !cfg.EnableEnvProbe || !_reflectionReady || _resources == null || _probeFaulted != 0)
                return true;
            if (_timer != null && _timer.IsTripped(EnginePassId.EnvProbe))
                return true;

            bool touchedCompute = false;
            try
            {
                DxDevice dev = _getDevice();
                DxDeviceContext ctx = _getRcDeviceContext(__0);
                var dstTex = _getResource(__2) as Texture2D;
                var src0Tex = _getResource(__3) as Texture2D;
                var src1Tex = __4 != null ? (_getResource(__4) as Texture2D) : null;

                if (dev == null || ctx == null || dstTex == null || src0Tex == null)
                    return true;

                // Mirror MyEnvProbeProcessing.Blend line 137 before mutating RTV state
                if (__1 && __6 >= 1.0f)
                {
                    Interlocked.Increment(ref _probeBlends);
                    return false;
                }

                _rcSetRtvNull(__0);
                bool ok = EnvProbeComputePass.BlendCubemap(dev, ctx, _resources, __1, dstTex, src0Tex, src1Tex, __5, __6, out touchedCompute, _timer);
                if (!ok)
                    return true;

                Interlocked.Increment(ref _probeBlends);
                return false;
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _probeFaulted, 1) == 0)
                {
                    _lastFault = "EnvProbeBlend: " + ex.Message;
                    if (_log != null) _log("EnvProbe Blend fault -> falling back to vanilla: " + ex);
                }
                return true;
            }
            finally
            {
                if (touchedCompute) InvalidateComputeStage(__0);
            }
        }

        // ==================== Expression Delegate Compilation ====================

        static Type Lookup(Func<string, Type> fn, string name, List<string> missing)
        {
            Type t = fn(name);
            if (t == null) missing.Add("type " + name);
            return t;
        }

        static bool CompileDelegates(
            Type render11, Type rcType, Type gbufType, Type resType, Type rtvType, Type srvType,
            out int compiled, List<string> missing)
        {
            compiled = 0;

            // 1. MyRender11.DeviceInstance -> SharpDX.Direct3D11.Device
            PropertyInfo devProp = render11.GetProperty("DeviceInstance", All);
            if (devProp != null)
            {
                _getDevice = Expression.Lambda<Func<DxDevice>>(Expression.Convert(Expression.Property(null, devProp), typeof(DxDevice))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.DeviceInstance");

            // 2. MyRender11.RC -> object
            PropertyInfo rcProp = render11.GetProperty("RC", All);
            if (rcProp != null)
            {
                _getImmediateRc = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Property(null, rcProp), typeof(object))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.RC");

            // 3. MyRender11.MultisamplingEnabled -> bool
            PropertyInfo msaaProp = render11.GetProperty("MultisamplingEnabled", All);
            if (msaaProp != null)
            {
                _getMsaa = Expression.Lambda<Func<bool>>(Expression.Property(null, msaaProp)).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.MultisamplingEnabled");

            // 4. MyRender11.Environment.Matrices.Projection -> Matrix
            PropertyInfo envProp = render11.GetProperty("Environment", All);
            FieldInfo envField = envProp == null ? render11.GetField("Environment", All) : null;
            MemberExpression envExpr = envProp != null ? Expression.Property(null, envProp) : (envField != null ? Expression.Field(null, envField) : null);
            Type envType = envProp != null ? envProp.PropertyType : (envField != null ? envField.FieldType : null);
            MemberInfo matsMember = envType == null ? null : (MemberInfo)envType.GetField("Matrices", All) ?? envType.GetProperty("Matrices", All);
            Type matsType = matsMember is FieldInfo mf ? mf.FieldType : (matsMember is PropertyInfo mp ? mp.PropertyType : null);
            MemberInfo projMember = matsType == null ? null : (MemberInfo)matsType.GetField("Projection", All) ?? matsType.GetProperty("Projection", All);
            if (envExpr != null && matsMember != null && projMember != null)
            {
                Expression matsExpr = Expression.MakeMemberAccess(envExpr, matsMember);
                Expression projExpr = Expression.MakeMemberAccess(matsExpr, projMember);
                _getProjection = Expression.Lambda<Func<Matrix>>(Expression.Convert(projExpr, typeof(Matrix))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.Environment.Matrices.Projection");

            // 5. MyRenderContext.DeviceContext -> SharpDX.Direct3D11.DeviceContext
            PropertyInfo rcCtxProp = rcType.GetProperty("DeviceContext", All);
            if (rcCtxProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "rc");
                _getRcDeviceContext = Expression.Lambda<Func<object, DxDeviceContext>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, rcType), rcCtxProp), typeof(DxDeviceContext)), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.DeviceContext");

            // 6. IResource.Resource -> SharpDX.Direct3D11.Resource
            PropertyInfo resProp = resType.GetProperty("Resource", All);
            if (resProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "r");
                _getResource = Expression.Lambda<Func<object, Resource>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, resType), resProp), typeof(Resource)), p).Compile();
                compiled++;
            }
            else missing.Add("IResource.Resource");

            // 7. IResource.Size -> Vector2I
            PropertyInfo sizeProp = resType.GetProperty("Size", All);
            if (sizeProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "r");
                _getResourceSize = Expression.Lambda<Func<object, Vector2I>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, resType), sizeProp), typeof(Vector2I)), p).Compile();
                compiled++;
            }
            else missing.Add("IResource.Size");

            // 8. IRtvBindable.Rtv -> RenderTargetView
            PropertyInfo rtvProp = rtvType.GetProperty("Rtv", All);
            if (rtvProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "r");
                _getRtv = Expression.Lambda<Func<object, RenderTargetView>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, rtvType), rtvProp), typeof(RenderTargetView)), p).Compile();
                compiled++;
            }
            else missing.Add("IRtvBindable.Rtv");

            // 9. ISrvBindable.Srv -> ShaderResourceView
            PropertyInfo srvProp = srvType.GetProperty("Srv", All);
            if (srvProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "s");
                _getSrv = Expression.Lambda<Func<object, ShaderResourceView>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, srvType), srvProp), typeof(ShaderResourceView)), p).Compile();
                compiled++;
            }
            else missing.Add("ISrvBindable.Srv");

            // 10. MyGBuffer.ResolvedDepthStencil.SrvDepth.Srv -> ShaderResourceView
            PropertyInfo rdsProp = FindProperty(gbufType, "ResolvedDepthStencil");
            PropertyInfo srvDepthProp = rdsProp == null ? null : FindProperty(rdsProp.PropertyType, "SrvDepth");
            PropertyInfo rawDepthSrvProp = srvDepthProp == null ? null : FindProperty(srvDepthProp.PropertyType, "Srv");
            if (rdsProp != null && srvDepthProp != null && rawDepthSrvProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "gb");
                Expression sd = Expression.Property(Expression.Property(Expression.Convert(p, gbufType), rdsProp), srvDepthProp);
                Expression e = Expression.Property(Expression.Convert(sd, rawDepthSrvProp.DeclaringType), rawDepthSrvProp);
                _getGBufferResolvedDepthSrv = Expression.Lambda<Func<object, ShaderResourceView>>(Expression.Convert(e, typeof(ShaderResourceView)), p).Compile();
                compiled++;
            }
            else missing.Add("MyGBuffer.ResolvedDepthStencil.SrvDepth.Srv");

            // 11. MyGBuffer.GBuffer1.Srv -> ShaderResourceView (IRtvTexture inherits Srv from ISrvBindable)
            PropertyInfo gb1Prop = FindProperty(gbufType, "GBuffer1");
            PropertyInfo gb1SrvProp = gb1Prop == null ? null : FindProperty(gb1Prop.PropertyType, "Srv");
            if (gb1Prop != null && gb1SrvProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "gb");
                Expression g1 = Expression.Property(Expression.Convert(p, gbufType), gb1Prop);
                Expression e = Expression.Property(Expression.Convert(g1, gb1SrvProp.DeclaringType), gb1SrvProp);
                _getGBuffer1Srv = Expression.Lambda<Func<object, ShaderResourceView>>(Expression.Convert(e, typeof(ShaderResourceView)), p).Compile();
                compiled++;
            }
            else missing.Add("MyGBuffer.GBuffer1.Srv");

            // 12-14. Keen shadow-cache resync (MyRenderContext managed state only; hardware bindings untouched except SetRtvNull)
            CompileStateResyncDelegates(rcType, ref compiled, missing);

            // 15. MyGBuffer.Main -> object (for LightsRenderPrefix opaque pyramid fallback)
            PropertyInfo gbMainProp = gbufType.GetProperty("Main", All);
            FieldInfo gbMainField = gbMainProp == null ? gbufType.GetField("Main", All) : null;
            if (gbMainProp != null || gbMainField != null)
            {
                Expression e = gbMainProp != null ? Expression.Property(null, gbMainProp) : Expression.Field(null, gbMainField);
                _getGBufferMain = Expression.Lambda<Func<object>>(Expression.Convert(e, typeof(object))).Compile();
                compiled++;
            }
            else missing.Add("MyGBuffer.Main");

            // 16. MyRender11.ResolutionI -> Vector2I
            PropertyInfo resIProp = render11.GetProperty("ResolutionI", All);
            if (resIProp != null && resIProp.PropertyType == typeof(Vector2I))
            {
                _getResolutionI = Expression.Lambda<Func<Vector2I>>(Expression.Property(null, resIProp)).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.ResolutionI");

            return missing.Count == 0;
        }

        static readonly MethodInfo ArrayClear = typeof(Array).GetMethod("Clear", new[] { typeof(Array), typeof(int), typeof(int) });

        static Expression ClearArrayField(Expression arrayField)
        {
            return Expression.Call(ArrayClear, Expression.Convert(arrayField, typeof(Array)), Expression.Constant(0), Expression.ArrayLength(arrayField));
        }

        static Expression NullSlot(Expression arrayField, int index)
        {
            return Expression.Assign(
                Expression.ArrayAccess(arrayField, Expression.Constant(index)),
                Expression.Default(arrayField.Type.GetElementType()));
        }

        /// <summary>Finds a field declared on <paramref name="type"/> or any base class (private base fields are invisible to GetField on the derived type).</summary>
        static FieldInfo FindField(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, All | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        /// <summary>
        /// Compiles MyRenderContext resync delegates using members from the SE 1.211 decompile:
        /// MyRenderContext.SetRtvNull(), .ComputeShader/.VertexShader/.PixelShader (MyComputeStage/MyVertexStage/MyPixelStage),
        /// MyCommonStage/MyComputeStage/MyVertexStage/MyPixelStage private fields (walked via base types) and MyRenderContext.m_state fields.
        /// </summary>
        static void CompileStateResyncDelegates(Type rcType, ref int compiled, List<string> missing)
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "rc");

            // 12. MyRenderContext.SetRtvNull() -> m_state.SetTarget(null): unbinds RTV/DSV on D3D11 AND the managed cache
            MethodInfo setRtvNull = rcType.GetMethod("SetRtvNull", All);
            if (setRtvNull != null)
            {
                _rcSetRtvNull = Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(p, rcType), setRtvNull), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.SetRtvNull");

            // 13. Surgical CS cache resync: null ONLY the managed fields our compute passes also nulled on D3D11 hardware
            //     (never ClearState(): it would wipe Keen's cached CS s1..s3 used by MyToneMapping).
            PropertyInfo csProp = rcType.GetProperty("ComputeShader", All);
            Type csType = csProp == null ? null : csProp.PropertyType;
            FieldInfo csShader = FindField(csType, "m_computeShader");
            FieldInfo csCbs = FindField(csType, "m_constantBuffers");
            FieldInfo csSamplers = FindField(csType, "m_samplers");
            FieldInfo csSrvs = FindField(csType, "m_srvs");
            FieldInfo csUavs = FindField(csType, "m_uavs");
            if (csProp != null && csShader != null && csCbs != null && csSamplers != null && csSrvs != null && csUavs != null)
            {
                ParameterExpression stage = Expression.Variable(csType, "cs");
                var csBody = new List<Expression>
                {
                    Expression.Assign(stage, Expression.Property(Expression.Convert(p, rcType), csProp)),
                    Expression.Assign(Expression.Field(stage, csShader), Expression.Default(csShader.FieldType)),
                    NullSlot(Expression.Field(stage, csCbs), 0),
                    NullSlot(Expression.Field(stage, csSamplers), 0),
                    NullSlot(Expression.Field(stage, csSrvs), 0),
                    NullSlot(Expression.Field(stage, csSrvs), 1),
                    NullSlot(Expression.Field(stage, csSrvs), 2),
                    NullSlot(Expression.Field(stage, csSrvs), 3),
                    ClearArrayField(Expression.Field(stage, csUavs)),
                };
                _invalidateComputeStage = Expression.Lambda<Action<object>>(Expression.Block(new[] { stage }, csBody), p).Compile();
                compiled++;

                // Wave 4F additionally relinquishes s1 and t4..t7.
                csBody.Add(NullSlot(Expression.Field(stage, csSamplers), 1));
                for (int i = 4; i < 8; i++)
                    csBody.Add(NullSlot(Expression.Field(stage, csSrvs), i));
                _invalidateWave4FComputeState = Expression.Lambda<Action<object>>(Expression.Block(new[] { stage }, csBody), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.ComputeShader.m_computeShader/m_constantBuffers/m_samplers/m_srvs/m_uavs");

            // 14. Surgical VS/PS + m_state resync of exactly what Cmaa2Pass mutated and restored in its finally
            PropertyInfo vsProp = rcType.GetProperty("VertexShader", All);
            PropertyInfo psProp = rcType.GetProperty("PixelShader", All);
            FieldInfo vsShader = FindField(vsProp == null ? null : vsProp.PropertyType, "m_vertexShader");
            FieldInfo psShader = FindField(psProp == null ? null : psProp.PropertyType, "m_pixelShader");
            FieldInfo psSrvs = FindField(psProp == null ? null : psProp.PropertyType, "m_srvs");
            FieldInfo stateField = rcType.GetField("m_state", All);
            Type stateType = stateField == null ? null : stateField.FieldType;

            string[] resetNames =
            {
                "m_inputLayout", "m_blendState", "m_depthStencilState", "m_stencilRef",
                "m_rtvsCount", "m_dsv", "m_rasterizerState", "m_viewport",
            };
            var resetFields = new List<FieldInfo>(resetNames.Length);
            FieldInfo topologyField = FindField(stateType, "m_primitiveTopology");
            FieldInfo rtvsField = FindField(stateType, "m_rtvs");
            bool stateOk = vsShader != null && psShader != null && psSrvs != null && stateType != null && rtvsField != null && topologyField != null
                && topologyField.FieldType == typeof(DxPrimitiveTopology);
            for (int i = 0; i < resetNames.Length; i++)
            {
                FieldInfo f = FindField(stateType, resetNames[i]);
                if (f == null) stateOk = false;
                else resetFields.Add(f);
            }

            if (stateOk)
            {
                ParameterExpression rc = Expression.Variable(rcType, "rcT");
                ParameterExpression st = Expression.Variable(stateType, "st");
                var body = new List<Expression>(resetFields.Count + 8)
                {
                    Expression.Assign(rc, Expression.Convert(p, rcType)),
                    Expression.Assign(Expression.Field(Expression.Property(rc, vsProp), vsShader), Expression.Default(vsShader.FieldType)),
                    Expression.Assign(Expression.Field(Expression.Property(rc, psProp), psShader), Expression.Default(psShader.FieldType)),
                    NullSlot(Expression.Field(Expression.Property(rc, psProp), psSrvs), 0),
                    Expression.Assign(st, Expression.Field(rc, stateField)),
                    Expression.Assign(Expression.Field(st, topologyField), Expression.Constant(DxPrimitiveTopology.TriangleList, topologyField.FieldType)),
                };
                for (int i = 0; i < resetFields.Count; i++)
                    body.Add(Expression.Assign(Expression.Field(st, resetFields[i]), Expression.Default(resetFields[i].FieldType)));
                body.Add(ClearArrayField(Expression.Field(st, rtvsField)));

                _invalidateGraphicsStateForCmaa2 = Expression.Lambda<Action<object>>(
                    Expression.Block(new[] { rc, st }, body), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.VertexShader/PixelShader fields + m_state fields");

            // 15. StarfieldPass graphics resync (VS/PS b7 + shaders + m_state)
            Type vsType = vsProp == null ? null : vsProp.PropertyType;
            Type psType = psProp == null ? null : psProp.PropertyType;
            FieldInfo vsCbs = FindField(vsType, "m_constantBuffers");
            FieldInfo psCbs = FindField(psType, "m_constantBuffers");
            // (SRV slots >= 32 are not cached by MyCommonStage.m_srvs[32]; only b7 + shaders + m_state need resync.)
            if (stateOk && vsCbs != null && psCbs != null)
            {
                ParameterExpression rc = Expression.Variable(rcType, "rcS");
                ParameterExpression st = Expression.Variable(stateType, "stS");
                Expression vs = Expression.Property(rc, vsProp);
                Expression ps = Expression.Property(rc, psProp);
                var body = new List<Expression>
                {
                    Expression.Assign(rc, Expression.Convert(p, rcType)),
                    Expression.Assign(Expression.Field(vs, vsShader), Expression.Default(vsShader.FieldType)),
                    Expression.Assign(Expression.Field(ps, psShader), Expression.Default(psShader.FieldType)),
                    NullSlot(Expression.Field(vs, vsCbs), RenderEngineSlotMap.SlotStarfieldCb),
                    NullSlot(Expression.Field(ps, psCbs), RenderEngineSlotMap.SlotStarfieldCb),
                    // VS t103/t105 and PS t104 are >= MyCommonStage.m_srvs.Length (32): never cached by Keen, nothing to resync.
                    Expression.Assign(st, Expression.Field(rc, stateField)),
                    Expression.Assign(Expression.Field(st, topologyField), Expression.Constant(DxPrimitiveTopology.TriangleList, topologyField.FieldType)),
                };
                for (int i = 0; i < resetFields.Count; i++)
                    body.Add(Expression.Assign(Expression.Field(st, resetFields[i]), Expression.Default(resetFields[i].FieldType)));
                body.Add(ClearArrayField(Expression.Field(st, rtvsField)));
                _invalidateGraphicsStateForStarfield = Expression.Lambda<Action<object>>(Expression.Block(new[] { rc, st }, body), p).Compile();
                compiled++;
            }
            else missing.Add("Starfield graphics resync (VS/PS b7, t103-t105)");

            // 16. BentNormalLightPatch PS-only resync
            FieldInfo psSamplers = FindField(psType, "m_samplers");
            if (psCbs != null && psSamplers != null)
            {
                ParameterExpression rc = Expression.Variable(rcType, "rcL");
                Expression ps = Expression.Property(rc, psProp);
                var body = new List<Expression>
                {
                    Expression.Assign(rc, Expression.Convert(p, rcType)),
                    NullSlot(Expression.Field(ps, psCbs), RenderEngineSlotMap.SlotLightExtCb),
                    // PS t99/t102/t103 are >= MyCommonStage.m_srvs.Length (32): never cached by Keen, nothing to resync.
                    NullSlot(Expression.Field(ps, psSamplers), RenderEngineSlotMap.SlotPointClampSampler),
                };
                _invalidateLightingPixelBindings = Expression.Lambda<Action<object>>(Expression.Block(new[] { rc }, body), p).Compile();
                compiled++;
            }
            else missing.Add("Lighting PS resync (b7,t99,t102,t103,s8)");

            // 17. SkyboxPass bake compute resync (CS shader, b0, uav0 only)
            FieldInfo csUavsField = csUavs;
            if (csProp != null && csShader != null && csCbs != null && csUavsField != null)
            {
                ParameterExpression rc = Expression.Variable(rcType, "rcK");
                ParameterExpression stage = Expression.Variable(csType, "csK");
                var body = new List<Expression>
                {
                    Expression.Assign(rc, Expression.Convert(p, rcType)),
                    Expression.Assign(stage, Expression.Property(rc, csProp)),
                    Expression.Assign(Expression.Field(stage, csShader), Expression.Default(csShader.FieldType)),
                    NullSlot(Expression.Field(stage, csCbs), 0),
                    NullSlot(Expression.Field(stage, csUavsField), 0),
                };
                _invalidateSkyboxBakeCompute = Expression.Lambda<Action<object>>(Expression.Block(new[] { rc, stage }, body), p).Compile();
                compiled++;
            }
            else missing.Add("Skybox bake CS resync (shader,b0,u0)");

            // 18. Wave 4F graphics resync (VS/PS shaders, PS b0/s0-s1/t0-t7, m_state; runs on MyGBufferResolver RC)
            if (stateOk && psCbs != null && psSamplers != null)
            {
                ParameterExpression rc = Expression.Variable(rcType, "rcF");
                ParameterExpression st = Expression.Variable(stateType, "stF");
                ParameterExpression ps = Expression.Variable(psType, "psF");
                var body = new List<Expression>
                {
                    Expression.Assign(rc, Expression.Convert(p, rcType)),
                    Expression.Assign(ps, Expression.Property(rc, psProp)),
                    Expression.Assign(Expression.Field(Expression.Property(rc, vsProp), vsShader), Expression.Default(vsShader.FieldType)),
                    Expression.Assign(Expression.Field(ps, psShader), Expression.Default(psShader.FieldType)),
                    NullSlot(Expression.Field(ps, psCbs), 0),
                    NullSlot(Expression.Field(ps, psSamplers), 0),
                    NullSlot(Expression.Field(ps, psSamplers), 1),
                    Expression.Assign(st, Expression.Field(rc, stateField)),
                    Expression.Assign(Expression.Field(st, topologyField), Expression.Constant(DxPrimitiveTopology.TriangleList, topologyField.FieldType)),
                };
                for (int i = 0; i < 8; i++)
                    body.Add(NullSlot(Expression.Field(ps, psSrvs), i));
                for (int i = 0; i < resetFields.Count; i++)
                    body.Add(Expression.Assign(Expression.Field(st, resetFields[i]), Expression.Default(resetFields[i].FieldType)));
                body.Add(ClearArrayField(Expression.Field(st, rtvsField)));
                _invalidateWave4FGraphicsState = Expression.Lambda<Action<object>>(
                    Expression.Block(new[] { rc, st, ps }, body), p).Compile();
                compiled++;
            }
            else missing.Add("Wave 4F graphics resync (VS/PS shaders, PS b0,s0-s1,t0-t7, m_state)");
        }

        internal static PropertyInfo FindProperty(Type type, string name)
        {
            if (type == null) return null;
            PropertyInfo p = type.GetProperty(name, All);
            if (p != null) return p;
            if (type.IsInterface)
            {
                Type[] ifaces = type.GetInterfaces();
                for (int i = 0; i < ifaces.Length; i++)
                {
                    p = ifaces[i].GetProperty(name, All);
                    if (p != null) return p;
                }
            }
            return null;
        }
    }
}
