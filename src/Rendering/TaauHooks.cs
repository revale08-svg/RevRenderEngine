using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using RevRenderBus;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRageMath;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using DxPrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Route 2b hooks on SE 1.211 VRage.Render11 (no compile-time Render11 reference; Expression-compiled delegates):
    ///   MyRender11.RenderMainSprites() (Prefix + Finalizer): HUD sprites always record at native ViewportResolution.
    ///   MyCommon.MoveToNextFrame (Postfix): keeps MyCommon.LODCoefficient at native resolution while TAAU downscales.
    ///   MyCopyToRT.Run (Prefix): replaces the final scene->backbuffer copy with TAAU resolve + RCAS.
    ///   MySamplerStateManager.UpdateTextureSampler (Prefix): single-ChangeDescription negative mip LOD bias while upscaling.
    ///   MyRender11.UpdateDRSScale (Prefix): Keen DRS yields while TAAU owns the internal resolution.
    ///   MyRender11.ResizeSwapchain (Postfix): captures native size and invalidates history.
    ///   MyRender11.TakeCustomSizedScreenshot (Prefix + Finalizer): keeps F4 / super-res screenshots native and uncropped.
    ///   MyLinesRenderer.Draw / MyPrimitivesRenderer.Draw (Prefix/Finalizer): avoids internal-DSV/native-Backbuffer size mismatch.
    /// RenderEngineHooks calls OnDrawGameSceneBegin/End and IsActiveThisFrame from its DrawGameScene / FXAA hooks.
    /// </summary>
    public static class TaauHooks
    {
        public const string HarmonyId = "rev.renderengine.taau";
        const string UpscaleOwner = "revrenderengine.taau";
        static bool _busLifetime;
        static bool _upscaleClaimed;
        static AnomalyTemporalInputs _anomalyInputs;
        static NativeTemporalInputsPass _native;
        static bool _anomalyVelocityLive, _anomalyReactiveLive;
        static bool _velocitySlot, _reactiveSlot, _demandVelocity, _demandReactive;
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        const int ExpectedDelegates = 36;

        const int MProj = 0;
        const int MProjSky = 1;
        const int MInvProj = 2;
        const int MViewProj = 3;
        const int MInvViewProj = 4;
        const int MViewAt0 = 5;

        static readonly object _installLock = new object();
        static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installed = new List<KeyValuePair<MethodBase, MethodInfo>>();
        static bool _mainSpritesPatched; // process-lifetime: drains the native restore after Uninstall

        static SharedRenderResources _resources;
        static EngineGpuTimer _timer;
        static volatile RenderEngineConfig _config = RenderEngineConfig.CreateDefault();
        static Action<string> _log;
        static readonly TaauPolicyCore _core = new TaauPolicyCore();

        static int _faulted;
        static volatile string _lastFault;

        // Render-thread frame state
        static volatile bool _inDrawGameScene;
        static volatile bool _frameActive;
        static volatile bool _frameResolved;
        static volatile bool _ownsResolution;
        static volatile bool _restorePending;
        static volatile bool _inCustomScreenshot;
        static volatile bool _yieldedToExternalUpscaler;
        static int _externalDrsConflictFrames;
        static int _lastSetDrsW;
        static int _lastSetDrsH;
        static int _dlssProbeState; // 0 = unknown, 1 = absent, 2 = detected
        static bool _matricesSwapped;
        static volatile int _appliedW; // non-zero only while WE hold an internal resolution
        static volatile int _appliedH;
        static volatile int _swapW;
        static volatile int _swapH;
        static volatile float _targetMipBias;
        static int _frameInternalW;
        static int _frameInternalH;
        static int _frameNativeW;
        static int _frameNativeH;
        static Vector2 _frameJitter;
        static Vector3 _frameCamDelta;
        static bool _frameReset;
        static Vector3D _frameCam;
        static Vector2I _savedViewport;
        static Vector2I _savedScreenshotRes;
        static Vector2I _savedScreenshotVp;
        static Vector2I _savedLinesRes;
        static readonly Matrix[] _saved = new Matrix[6];
        static readonly Matrix[] _work = new Matrix[6];

        // Compiled delegates
        static bool _reflectionReady;
        static Func<DxDevice> _getDevice;
        static Func<object> _getImmediateRc;
        static Func<bool> _getMsaa;
        static Func<object, DxDeviceContext> _getRcDeviceContext;
        static Func<object, RenderTargetView> _getRtv;
        static Func<object, ShaderResourceView> _getSrv;
        static Func<object, Vector2I> _getResourceSize;
        static Func<object> _getBackbuffer;
        static Func<object> _getGBufferMain;
        static Func<object, ShaderResourceView> _getDepthSrv;
        static Action<Matrix[]> _readMatrices;
        static Action<Matrix[]> _writeMatrices;
        static Func<Vector3D> _getCameraPosition;
        static Func<Vector2I> _getResolution;
        static Action<Vector2I> _setResolution;
        static Func<float> _getLodCoefficient;
        static Action<float> _setLodCoefficient;
        static Func<Vector2I> _getViewportResolution;
        static Action<Vector2I> _setViewportResolution;
        static Action<Vector2I> _setDrs;
        static Action _updateFiltering;
        static Action<object, SamplerStateDescription> _applySamplerDesc;
        static Func<int> _getAnisoFiltering;
        static Func<int> _getPrimitivesVertexCount;
        static Func<int> _getPrimitivesMeshCount;
        static Func<bool> _getStereo;
        static Func<bool> _getAnselCapture;
        static Func<bool> _getDrawScene;
        static Func<bool> _getSceneSystemsReady;
        static Func<Vector2I> _getNativeSettings;
        static Action<object> _rcSetRtvNull;
        static Action<object> _invalidateComputeStage;
        static Action<object> _invalidateGraphicsState;

        // Game thread publishes identity only; transforms are sampled from the rendered actor.
        static readonly object _characterIdentityLock = new object();
        static uint _characterRenderId = uint.MaxValue;
        static long _characterEntityId;
        static Func<uint, object> _findCharacterActor;
        static Func<object, MatrixD> _readCharacterMatrix;
        static Func<object, bool> _characterActorVisible;

        public static void ClearCharacterIdentity()
        {
            lock (_characterIdentityLock)
            {
                _characterRenderId = uint.MaxValue;
                _characterEntityId = 0;
            }
            _core.RequestHistoryReset();
        }

        public static void PublishCharacterIdentity()
        {
            uint renderId = uint.MaxValue;
            long entityId = 0;
            try
            {
                var session = Sandbox.Game.World.MySession.Static;
                var character = session == null ? null : session.LocalCharacter;
                bool live = !Sandbox.Game.Multiplayer.Sync.IsDedicated && session != null && session.Ready
                    && character != null && character.InScene && !character.Closed && !character.MarkedForClose;
                if (live && TaauPolicyCore.CharacterMaskEnabled(true,
                    character.IsInFirstPersonView || character.ForceFirstPersonCamera,
                    character.Parent != null, ReferenceEquals(session.CameraController, character)))
                {
                    // MyCharacter shadows Render with an internal typed property.
                    var render = ((VRage.Game.Entity.MyEntity)character).Render;
                    if (render != null) renderId = render.GetRenderObjectID();
                    if (renderId != uint.MaxValue) entityId = character.EntityId;
                }
            }
            catch
            {
                renderId = uint.MaxValue;
                entityId = 0;
            }
            finally
            {
                lock (_characterIdentityLock)
                {
                    _characterRenderId = renderId;
                    _characterEntityId = entityId;
                }
            }
        }

        public static void CompileCharacterDelegates(Type actorType, Type trackerType)
        {
            // WorldMatrix is ref readonly in 1.211. Explicit refresh + value getter avoids
            // boxing or unsupported by-ref expression conversions on desktop .NET 4.8.
            var id = Expression.Parameter(typeof(uint), "id");
            var obj = Expression.Parameter(typeof(object), "actor");
            var actor = Expression.Convert(obj, actorType);
            var tracker = trackerType.MakeGenericType(actorType);
            _findCharacterActor = Expression.Lambda<Func<uint, object>>(
                Expression.Convert(Expression.Call(tracker.GetMethod("FindByID", All, null,
                    new[] { typeof(uint) }, null), id), typeof(object)), id).Compile();
            _readCharacterMatrix = Expression.Lambda<Func<object, MatrixD>>(Expression.Block(
                Expression.Call(actor, actorType.GetMethod("UpdateWorldMatrix", All, null, Type.EmptyTypes, null)),
                Expression.Property(actor, "LastWorldMatrix")), obj).Compile();
            _characterActorVisible = Expression.Lambda<Func<object, bool>>(Expression.AndAlso(
                Expression.Not(Expression.Property(actor, "IsDestroyed")),
                Expression.Property(actor, "IsVisible")), obj).Compile();
        }

        static TaauCharacterFrame ReadCharacterFrame()
        {
            uint renderId;
            long entityId;
            lock (_characterIdentityLock)
            {
                renderId = _characterRenderId;
                entityId = _characterEntityId;
            }
            object actor = renderId == uint.MaxValue ? null : _findCharacterActor(renderId);
            bool visible = actor != null && _characterActorVisible(actor);
            MatrixD matrix = visible ? _readCharacterMatrix(actor) : MatrixD.Identity;
            Vector3 up = (Vector3)matrix.Up;
            // Expanded humanoid capsule: 0.95 m half-height + 0.18 m limb safety pad.
            return _core.PrepareCharacter(entityId, visible, matrix.Translation + matrix.Up * 0.95,
                up, 1.13f, 0.72f, _frameCam, _frameReset);
        }

        /// <summary>Render-frame actor translation. False when the actor is not in the rendered scene.</summary>
        public static bool TryReadActorWorld(uint renderId, out Vector3D world)
        {
            world = default(Vector3D);
            if (renderId == uint.MaxValue || _findCharacterActor == null || _readCharacterMatrix == null || _characterActorVisible == null)
                return false;
            try
            {
                object actor = _findCharacterActor(renderId);
                if (actor == null || !_characterActorVisible(actor)) return false;
                world = _readCharacterMatrix(actor).Translation;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsInstalled { get; private set; }
        public static string LastFault { get { return _lastFault; } }

        public static void SetConfig(RenderEngineConfig cfg)
        {
            if (cfg != null) _config = cfg;
        }

        public static TaauMetrics GetMetrics()
        {
            return _core.GetMetrics(_lastFault);
        }

        public static void ResetFaultsAndCounters(bool resetCounters = false)
        {
            Interlocked.Exchange(ref _faulted, 0);
            _lastFault = null;
            if (resetCounters) _core.ResetCounters();
        }

        // ==================== Probe / Install ====================

        sealed class Targets
        {
            public MethodInfo RenderMainSprites;
            public MethodInfo MoveToNextFrame;
            public MethodInfo CopyRun;
            public MethodInfo UpdateTextureSampler;
            public MethodInfo UpdateDrsScale;
            public MethodInfo ResizeSwapchain;
            public MethodInfo TakeCustomSizedScreenshot;
            public MethodInfo LinesDraw;
            public MethodInfo PrimitivesDraw;
            public MethodInfo SetDrs;
            public MethodInfo UpdateFiltering;
        }

        static Type Lookup(Func<string, Type> fn, string name, List<string> missing)
        {
            Type t = fn(name);
            if (t == null) missing.Add("type " + name);
            return t;
        }

        static MethodInfo FindStatic(Type t, string name, int paramCount, string label, List<string> missing)
        {
            MethodInfo m = t == null ? null : t.GetMethods(All).FirstOrDefault(x => x.Name == name && x.IsStatic && x.GetParameters().Length == paramCount);
            if (m == null) missing.Add(label);
            return m;
        }

        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            var missing = new List<string>();
            Type render11 = Lookup(typeLookup, "VRageRender.MyRender11", missing);
            Type commonType = Lookup(typeLookup, "VRageRender.MyCommon", missing);
            Type copyType = Lookup(typeLookup, "VRageRender.MyCopyToRT", missing);
            Type samplerMgr = Lookup(typeLookup, "VRage.Render11.Resources.MySamplerStateManager", missing);
            Type samplerState = Lookup(typeLookup, "VRage.Render11.Resources.Internal.MySamplerState", missing);
            Type rcType = Lookup(typeLookup, "VRage.Render11.RenderContext.MyRenderContext", missing);
            Type gbufType = Lookup(typeLookup, "VRage.Render11.Resources.MyGBuffer", missing);
            Type resType = Lookup(typeLookup, "VRage.Render11.Resources.IResource", missing);
            Type rtvType = Lookup(typeLookup, "VRage.Render11.Resources.IRtvBindable", missing);
            Type srvType = Lookup(typeLookup, "VRage.Render11.Resources.ISrvBindable", missing);
            Type managers = Lookup(typeLookup, "VRage.Render11.Common.MyManagers", missing);
            Type stereo = Lookup(typeLookup, "VRageRender.MyStereoRender", missing);
            Type linesType = Lookup(typeLookup, "VRageRender.MyLinesRenderer", missing);
            Type primsType = Lookup(typeLookup, "VRageRender.MyPrimitivesRenderer", missing);

            var t = new Targets();
            t.RenderMainSprites = FindStatic(render11, "RenderMainSprites", 0, "MyRender11.RenderMainSprites(0)", missing);
            t.MoveToNextFrame = FindStatic(commonType, "MoveToNextFrame", 0, "MyCommon.MoveToNextFrame(0)", missing);
            t.CopyRun = FindStatic(copyType, "Run", 5, "MyCopyToRT.Run(5)", missing);
            t.UpdateTextureSampler = FindStatic(samplerMgr, "UpdateTextureSampler", 2, "MySamplerStateManager.UpdateTextureSampler(2)", missing);
            t.UpdateDrsScale = FindStatic(render11, "UpdateDRSScale", 0, "MyRender11.UpdateDRSScale(0)", missing);
            t.ResizeSwapchain = FindStatic(render11, "ResizeSwapchain", 2, "MyRender11.ResizeSwapchain(2)", missing);
            t.TakeCustomSizedScreenshot = FindStatic(render11, "TakeCustomSizedScreenshot", 2, "MyRender11.TakeCustomSizedScreenshot(2)", missing);
            t.LinesDraw = FindStatic(linesType, "Draw", 2, "MyLinesRenderer.Draw(2)", missing);
            t.PrimitivesDraw = FindStatic(primsType, "Draw", 3, "MyPrimitivesRenderer.Draw(3)", missing);
            t.SetDrs = FindStatic(render11, "SetDRS", 1, "MyRender11.SetDRS(1)", missing);
            t.UpdateFiltering = FindStatic(samplerMgr, "UpdateFiltering", 0, "MySamplerStateManager.UpdateFiltering(0)", missing);

            int compiled = 0;
            if (missing.Count == 0)
                CompileDelegates(render11, commonType, rcType, gbufType, resType, rtvType, srvType, samplerState, managers, stereo, primsType, t, ref compiled, missing);
            if (missing.Count == 0)
            {
                try
                {
                    Assembly sceneAssembly = typeof(VRage.Render.Scene.MyActor).Assembly;
                    CompileCharacterDelegates(sceneAssembly.GetType("VRage.Render.Scene.MyActor", true),
                        sceneAssembly.GetType("VRage.Render.Scene.MyIDTracker`1", true));
                    compiled += 3;
                }
                catch (Exception ex) { missing.Add("local character actor delegates: " + ex.Message); }
            }

            bool ok = missing.Count == 0 && compiled == ExpectedDelegates;
            if (ok) _reflectionReady = true;
            return new Render11HookProbeReport
            {
                AllCoreTargetsFound = ok,
                CompiledDelegateCount = compiled,
                ExpectedDelegateCount = ExpectedDelegates,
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
                ResetFaultsAndCounters(true);

                if (harmony == null || resources == null)
                    return false;
                if (IsInstalled)
                    return true;

                Render11HookProbeReport probe = ProbeRender11(n => AccessTools.TypeByName(n));
                if (!probe.AllCoreTargetsFound)
                {
                    _lastFault = "Missing Render11 targets: " + probe.MissingSummary;
                    if (_log != null) _log("TaauHooks install ABORTED: " + _lastFault);
                    return false;
                }

                Type render11 = AccessTools.TypeByName("VRageRender.MyRender11");
                Type commonType = AccessTools.TypeByName("VRageRender.MyCommon");
                Type copyType = AccessTools.TypeByName("VRageRender.MyCopyToRT");
                Type samplerMgr = AccessTools.TypeByName("VRage.Render11.Resources.MySamplerStateManager");
                Type linesType = AccessTools.TypeByName("VRageRender.MyLinesRenderer");
                Type primsType = AccessTools.TypeByName("VRageRender.MyPrimitivesRenderer");
                var scratch = new List<string>();
                MethodInfo mainSprites = FindStatic(render11, "RenderMainSprites", 0, "x", scratch);
                MethodInfo moveToNextFrame = FindStatic(commonType, "MoveToNextFrame", 0, "MyCommon.MoveToNextFrame(0)", scratch);
                MethodInfo copyRun = FindStatic(copyType, "Run", 5, "x", scratch);
                MethodInfo updSampler = FindStatic(samplerMgr, "UpdateTextureSampler", 2, "x", scratch);
                MethodInfo updDrs = FindStatic(render11, "UpdateDRSScale", 0, "x", scratch);
                MethodInfo resize = FindStatic(render11, "ResizeSwapchain", 2, "x", scratch);
                MethodInfo screenshot = FindStatic(render11, "TakeCustomSizedScreenshot", 2, "x", scratch);
                MethodInfo linesDraw = FindStatic(linesType, "Draw", 2, "x", scratch);
                MethodInfo primsDraw = FindStatic(primsType, "Draw", 3, "x", scratch);

                if (!_mainSpritesPatched)
                {
                    PatchOne(harmony, mainSprites, nameof(RenderMainSpritesPrefix), null, nameof(RenderMainSpritesFinalizer), false);
                    _mainSpritesPatched = true;
                }
                PatchOne(harmony, moveToNextFrame, null, nameof(MoveToNextFramePostfix), null, true);
                PatchOne(harmony, copyRun, nameof(CopyToRtPrefix), null, null, true);
                PatchOne(harmony, updSampler, nameof(UpdateTextureSamplerPrefix), null, null, true);
                PatchOne(harmony, updDrs, nameof(UpdateDrsScalePrefix), null, null, true);
                PatchOne(harmony, resize, null, nameof(ResizeSwapchainPostfix), null, true);
                PatchOne(harmony, screenshot, nameof(TakeCustomSizedScreenshotPrefix), null, nameof(TakeCustomSizedScreenshotFinalizer), true);
                PatchOne(harmony, linesDraw, nameof(LinesRendererDrawPrefix), null, nameof(LinesRendererDrawFinalizer), true);
                PatchOne(harmony, primsDraw, nameof(PrimitivesRendererDrawPrefix), null, null, true);

                IsInstalled = _installed.Count >= 10;
                if (IsInstalled)
                {
                    _busLifetime = RenderBus.RegisterLifetime(RenderEngineSlotMap.BusOwner,
                        (_, __) => InvalidateScreenHistory(), OnDeviceEnd);
                    if (_busLifetime)
                        _anomalyInputs = AnomalyTemporalInputs.TryCreate(
                            AccessTools.TypeByName("ClientPlugin.Buffers.BufferCatalog")?.Assembly);
                    // t107/t108 are reserved whenever the TAAU temporal inputs exist, not only when Anomaly is present:
                    // TaauPass binds them for the native producer too.
                    string owner = RenderEngineSlotMap.BusOwner;
                    _velocitySlot = RenderBus.TryReserveSlot(owner, SlotStage.Compute, SlotKind.Srv,
                        RenderEngineSlotMap.SlotTaauVelocity, "TAAU velocity", out _);
                    _reactiveSlot = RenderBus.TryReserveSlot(owner, SlotStage.Compute, SlotKind.Srv,
                        RenderEngineSlotMap.SlotTaauReactive, "TAAU reactive mask", out _);
                }
                if (_log != null) _log("TaauHooks installed (" + _installed.Count + " tracked hooks, " + probe.CompiledDelegateCount + "/" + probe.ExpectedDelegateCount + " delegates)");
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
                ReleaseUpscale();
                if (_busLifetime)
                    RenderBus.RegisterLifetime(RenderEngineSlotMap.BusOwner, null, null);
                _busLifetime = false;
                _anomalyInputs = null;
                _native = null;
                _anomalyVelocityLive = _anomalyReactiveLive = false;
                ActorHistoryHooks.SetSampleGate(false);
                _velocitySlot = _reactiveSlot = false;
                IsInstalled = false;
                _ownsResolution = false;
                _frameActive = false;
                _core.InvalidateHistory();
                RequestNativeRestore();
                _resources = null;
                _timer = null;
            }
        }

        static void PatchOne(Harmony h, MethodBase target, string prefix, string postfix, string finalizer, bool track)
        {
            const BindingFlags SN = BindingFlags.Static | BindingFlags.NonPublic;
            MethodInfo pre = prefix != null ? typeof(TaauHooks).GetMethod(prefix, SN) : null;
            MethodInfo post = postfix != null ? typeof(TaauHooks).GetMethod(postfix, SN) : null;
            MethodInfo fin = finalizer != null ? typeof(TaauHooks).GetMethod(finalizer, SN) : null;
            h.Patch(target,
                prefix: pre != null ? new HarmonyMethod(pre) : null,
                postfix: post != null ? new HarmonyMethod(post) : null,
                finalizer: fin != null ? new HarmonyMethod(fin) : null);
            if (!track) return;
            if (pre != null) _installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, pre));
            if (post != null) _installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, post));
            if (fin != null) _installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, fin));
        }

        // ==================== Render-thread helpers (called by RenderEngineHooks) ====================

        public static bool IsActiveThisFrame(RenderEngineConfig cfg, EngineGpuTimer timer)
        {
            // Latch on _frameActive for the whole frame (already gated by ShouldRun at OnDrawGameSceneBegin)
            // so a mid-frame config toggle cannot desync FXAA/CMAA2, SSCS temporal rotation, and CopyToRT.
            return _frameActive && Volatile.Read(ref _faulted) == 0;
        }

        public static void OnSessionUnload()
        {
            _core.InvalidateHistory();
            _core.RequestHistoryReset();
            SharedRenderResources r = _resources;
            if (r != null) r.InvalidateTaauHistory();
            RequestNativeRestore();
            _anomalyVelocityLive = _anomalyReactiveLive = false;
            ActorHistoryHooks.SetSampleGate(false);
            // Game thread: defer disposal to the render thread, which may still bind these SRVs.
            if (_native != null) _native.RequestReset();
        }

        public static void AttachNativeProducer(NativeTemporalInputsPass pass)
        {
            _native = pass;
        }

        static void InvalidateScreenHistory()
        {
            _core.InvalidateHistory();
            _core.RequestHistoryReset();
            _resources?.InvalidateTaauHistory();
        }

        static void OnDeviceEnd()
        {
            ReleaseUpscale();
            InvalidateScreenHistory();
            _resources?.ReleaseTaauTargetsOnDeviceEnd();
            RequestNativeRestore();
            _anomalyVelocityLive = _anomalyReactiveLive = false;
            ActorHistoryHooks.SetSampleGate(false);
            // Render thread (device teardown): safe to free the native producer's views here.
            if (_native != null) { _native.DrainPendingReset(); _native.Reset(); }
        }

        static bool TryClaimUpscale()
        {
            if (!_busLifetime) return true; // Host predates the handshake.
            return _upscaleClaimed || (_upscaleClaimed = RenderBus.ClaimUpscale(UpscaleOwner));
        }

        static void ReleaseUpscale()
        {
            UpdateTemporalDemand(false, false);
            if (!_upscaleClaimed) return;
            _upscaleClaimed = false;
            RenderBus.ReleaseUpscale(UpscaleOwner);
        }

        static void UpdateTemporalDemand(bool velocity, bool reactive)
        {
            if (_demandVelocity != velocity)
            {
                RenderBus.SetConsumerDemand(RenderEngineSlotMap.BusOwner, AnomalyTemporalInputs.VelocityKey, velocity);
                _demandVelocity = velocity;
            }
            if (_demandReactive != reactive)
            {
                RenderBus.SetConsumerDemand(RenderEngineSlotMap.BusOwner, AnomalyTemporalInputs.ReactiveKey, reactive);
                _demandReactive = reactive;
            }
        }

        /// <summary>Any thread: the render thread restores native resolution + vanilla mip bias at its next safe point.</summary>
        public static void RequestNativeRestore()
        {
            _restorePending = true;
        }

        static bool TryGetNative(out int w, out int h)
        {
            w = _swapW;
            h = _swapH;
            if (w > 0 && h > 0) return true;
            Vector2I s = _getNativeSettings();
            w = s.X;
            h = s.Y;
            return w > 0 && h > 0;
        }

        internal static bool ShouldRun(RenderEngineConfig cfg, SharedRenderResources res, EngineGpuTimer timer)
        {
            if (!cfg.Enabled || !cfg.EnableTaau || res == null || Volatile.Read(ref _faulted) != 0)
                return false;
            if (timer != null && timer.IsTripped(EnginePassId.TaauRcas))
                return false;
            return !_getMsaa() && !_getStereo() && !_getAnselCapture();
        }

        /// <summary>Render thread, outside DrawGameScene: returns to native resolution and vanilla sampler bias if WE changed them.</summary>
        static void DrainNativeRestore()
        {
            _restorePending = false;
            ReleaseUpscale();
            _ownsResolution = false;
            int w, h;
            if (_appliedW != 0 && TryGetNative(out w, out h))
            {
                Vector2I cur = _getResolution();
                if (cur.X == _appliedW && cur.Y == _appliedH && (cur.X != w || cur.Y != h))
                    _setDrs(new Vector2I(w, h));
            }
            _appliedW = 0;
            _appliedH = 0;
            if (_targetMipBias != 0f)
            {
                _targetMipBias = 0f;
                _updateFiltering();
                _core.NoteAppliedMipBias(0f);
            }
        }

        static bool DetectExternalDlss()
        {
            int state = _dlssProbeState;
            if (state != 0) return state == 2;
            bool found = false;
            try
            {
                var selfAsm = typeof(TaauHooks).Assembly;
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length && !found; i++)
                {
                    var asm = assemblies[i];
                    if (asm == null || ReferenceEquals(asm, selfAsm)) continue;
                    try
                    {
                        if (asm.GetType("ClientPlugin.DLSS.DLSSManager", false) != null
                            || asm.GetType("ClientPlugin.DLSS.DlssManager", false) != null
                            || asm.GetType("SE_DLSS.Plugin", false) != null)
                        {
                            found = true;
                            break;
                        }
                        if (asm.GetType("ClientPlugin.Patches.DrawScenePatch", false) != null)
                        {
                            Type[] types;
                            try { types = asm.GetTypes(); }
                            catch (ReflectionTypeLoadException ex) { types = ex.Types ?? Array.Empty<Type>(); }
                            for (int k = 0; k < types.Length; k++)
                            {
                                var t = types[k];
                                if (t != null && t.FullName != null
                                    && t.FullName.IndexOf("DLSS", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    found = true;
                                    break;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            _dlssProbeState = found ? 2 : 1;
            if (found && _log != null)
                _log("TaauHooks: SE-DLSS detected; TAAU resolution scaling disabled to avoid SetDRS conflict.");
            return found;
        }

        /// <summary>
        /// Render thread, strictly BEFORE Parallel.Start(RenderMainSpritesWorker) so SetDRS/CreateScreenResources
        /// never runs concurrently with any deferred sprite worker.
        /// </summary>
        static void ReconcileResolutionBeforeSprites()
        {
            NativeTemporalInputsPass nativeDrain = _native;
            if (nativeDrain != null) nativeDrain.DrainPendingReset(); // render thread drains the game thread's teardown request
            if (_restorePending)
            {
                DrainNativeRestore();
                return;
            }
            RenderEngineConfig cfg = _config;
            SharedRenderResources res = _resources;
            EngineGpuTimer timer = _timer;
            if (cfg == null)
                return;

            int nw, nh;
            if (!TryGetNative(out nw, out nh))
                return;

            if (_inCustomScreenshot)
                return;

            Vector2I cur = _getResolution();
            if (_ownsResolution && _lastSetDrsW > 0 && _lastSetDrsH > 0)
            {
                // Detect another upscaler (e.g. SE-DLSS) overwriting SetDRS after us on consecutive frames.
                if ((cur.X != _lastSetDrsW || cur.Y != _lastSetDrsH) && (cur.X != nw || cur.Y != nh))
                {
                    _externalDrsConflictFrames++;
                    if (_externalDrsConflictFrames >= 3 && !_yieldedToExternalUpscaler)
                    {
                        _yieldedToExternalUpscaler = true;
                        if (_log != null)
                            _log("TaauHooks: detected external resolution override (" + cur.X + "x" + cur.Y + " vs TAAU " + _lastSetDrsW + "x" + _lastSetDrsH + ") for 3 consecutive frames; yielding upscale ownership.");
                    }
                }
                else
                {
                    _externalDrsConflictFrames = 0;
                }
            }

            bool sceneDrawing = _getDrawScene() && _getSceneSystemsReady();
            bool want = sceneDrawing && !_yieldedToExternalUpscaler && !DetectExternalDlss() && ShouldRun(cfg, res, timer);
            if (want)
            {
                DxDevice dev = _getDevice();
                want = dev != null && res.EnsureTaauTargets(dev, nw, nh) && res.TaauResolveCs != null;
            }
            if (want)
                want = TryClaimUpscale();
            if (want && _anomalyInputs != null)
                UpdateTemporalDemand(_velocitySlot && cfg.EnableMotionVectors, _reactiveSlot && cfg.EnableReactiveMask);
            if (!want)
            {
                _lastSetDrsW = 0;
                _lastSetDrsH = 0;
                ReleaseNativeTargets();
                if (_appliedW != 0 || _targetMipBias != 0f)
                {
                    if (_yieldedToExternalUpscaler || DetectExternalDlss())
                    {
                        // Do NOT call SetDRS back to native while another upscaler owns resolution.
                        _appliedW = 0;
                        _appliedH = 0;
                        _ownsResolution = false;
                        ReleaseUpscale();
                    }
                    else
                    {
                        DrainNativeRestore();
                    }
                }
                else
                {
                    _ownsResolution = false;
                    ReleaseUpscale();
                }
                return;
            }

            int scale = cfg.TaauScalePct;
            int iw, ih;
            TaauPolicyCore.ComputeDesiredResolution(nw, nh, scale, out iw, out ih);

            if (cur.X != iw || cur.Y != ih)
            {
                _setDrs(new Vector2I(iw, ih));
                _core.InvalidateHistory();
            }
            _lastSetDrsW = iw;
            _lastSetDrsH = ih;
            bool internalActive = iw != nw || ih != nh;
            _appliedW = internalActive ? iw : 0;
            _appliedH = internalActive ? ih : 0;

            float bias = TaauPolicyCore.ComputeDesiredMipBias(scale);
            if (bias != _targetMipBias)
            {
                _targetMipBias = bias;
                _updateFiltering();
            }
            _core.NoteAppliedMipBias(bias);
            _ownsResolution = true;
        }

        public static void OnDrawGameSceneBegin(RenderEngineConfig cfg, SharedRenderResources res, EngineGpuTimer timer, object renderTarget = null)
        {
            _inDrawGameScene = true;
            _frameActive = false;
            _frameResolved = false;
            _matricesSwapped = false;
            LitMipsPass.DrainSessionOnRenderThread();
            try
            {
                if (!_reflectionReady || cfg == null)
                    return;
                if (_inCustomScreenshot || (renderTarget != null && !ReferenceEquals(renderTarget, _getBackbuffer())))
                    return; // Custom offscreen render target (e.g. TakeCustomSizedScreenshot): leave completely unjittered and vanilla.
                int nw, nh;
                if (!TryGetNative(out nw, out nh))
                    return;

                Vector2I cur = _getResolution();
                bool want = ShouldRun(cfg, res, timer);
                if (want)
                {
                    DxDevice dev = _getDevice();
                    want = dev != null && res.EnsureTaauTargets(dev, nw, nh) && res.TaauResolveCs != null;
                }

                if (want && _busLifetime && !_upscaleClaimed)
                    want = false; // Ownership must be established before the sprite worker starts.
                int scale = cfg.TaauScalePct;
                int desiredW = nw;
                int desiredH = nh;
                if (want)
                    TaauPolicyCore.ComputeDesiredResolution(nw, nh, scale, out desiredW, out desiredH);

                // Never call SetDRS mid-DrawGameScene while RenderMainSpritesWorker is live; if resolution hasn't
                // converged yet (e.g., toggled mid-frame), defer the resize to next RenderMainSpritesPrefix!
                if (!want)
                {
                    if (_appliedW != 0 || _targetMipBias != 0f)
                        _restorePending = true;
                    _ownsResolution = false;
                    _core.InvalidateHistory();
                    ReleaseNativeTargets();
                    return;
                }
                if (cur.X != desiredW || cur.Y != desiredH)
                {
                    _core.InvalidateHistory();
                    return;
                }

                int iw = cur.X;
                int ih = cur.Y;
                _ownsResolution = true;

                _readMatrices(_saved);
                Vector3D cam = _getCameraPosition();
                Vector2 jitter;
                Vector3 camDelta;
                bool reset = _core.PrepareFrame(cam, _saved[MProj], scale, nw, nh, iw, ih, out jitter, out camDelta);

                Vector2 j = RenderEngineMath.ComputeProjectionJitterNdc(jitter, iw, ih);
                Matrix proj = _saved[MProj];
                proj.M31 += j.X;
                proj.M32 += j.Y;
                Matrix skyProj = _saved[MProjSky];
                skyProj.M31 += j.X;
                skyProj.M32 += j.Y;
                Matrix viewProj = _saved[MViewAt0] * proj;
                _work[MProj] = proj;
                _work[MProjSky] = skyProj;
                _work[MInvProj] = Matrix.Invert(proj);
                _work[MViewProj] = viewProj;
                _work[MInvViewProj] = Matrix.Invert(viewProj);
                _matricesSwapped = true;
                _writeMatrices(_work);

                _frameInternalW = iw;
                _frameInternalH = ih;
                _frameNativeW = nw;
                _frameNativeH = nh;
                _frameJitter = jitter;
                _frameCamDelta = camDelta;
                _frameReset = reset;
                _frameCam = cam;
                _frameActive = true;
            }
            catch (Exception ex)
            {
                Fault("TAAU begin", ex);
            }
        }

        public static void OnDrawGameSceneEnd()
        {
            try
            {
                if (_matricesSwapped)
                    _writeMatrices(_saved);
            }
            catch (Exception ex)
            {
                Fault("TAAU matrix restore", ex);
            }
            finally
            {
                _matricesSwapped = false;
                if (_frameActive)
                {
                    if (_frameResolved)
                        _core.CommitFrame(_frameCam, _saved[MProj], _saved[MViewProj]);
                    else
                        _core.InvalidateHistory();
                }
                bool keepSampling = _frameActive;
                _frameActive = false;
                _frameResolved = false;
                _inDrawGameScene = false;
                ActorHistoryHooks.NotifyFrame();
                if (!keepSampling)
                    ActorHistoryHooks.SetSampleGate(false);
            }
        }

        static void Fault(string stage, Exception ex)
        {
            if (Interlocked.Exchange(ref _faulted, 1) == 0)
            {
                _lastFault = stage + ": " + ex.Message;
                if (_log != null) _log("TAAU fault -> falling back to vanilla: " + ex);
            }
            _ownsResolution = false;
            _restorePending = true;
            _core.InvalidateHistory();
        }

        // ==================== Harmony callbacks ====================

        static bool RenderMainSpritesPrefix(out bool __state)
        {
            __state = false;
            try
            {
                if (!_reflectionReady)
                    return true;
                if (!_inDrawGameScene)
                    ReconcileResolutionBeforeSprites();
                if (_appliedW != 0)
                {
                    int nw, nh;
                    Vector2I vp = _getViewportResolution();
                    if (TryGetNative(out nw, out nh) && vp.X == _appliedW && vp.Y == _appliedH)
                    {
                        _savedViewport = vp;
                        _setViewportResolution(new Vector2I(nw, nh));
                        _core.NoteMainSpriteNativeFix();
                        __state = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Fault("RenderMainSprites", ex);
            }
            return true;
        }

        static Exception RenderMainSpritesFinalizer(bool __state, Exception __exception)
        {
            if (__state)
            {
                try { _setViewportResolution(_savedViewport); }
                catch { }
            }
            return __exception;
        }

        static void MoveToNextFramePostfix()
        {
            try
            {
                // Runs after sprite resolution reconciliation, before DrawGameScene sets _frameActive.
                if (!_reflectionReady || Volatile.Read(ref _faulted) != 0 || !_ownsResolution || _inCustomScreenshot)
                    return;
                int appH = _appliedH;
                if (appH <= 0)
                    return;
                int nw, nh;
                if (!TryGetNative(out nw, out nh) || nh <= 0)
                    return;
                Vector2I cur = _getResolution();
                if (cur.Y != appH || cur.Y == nh)
                    return;
                float current = _getLodCoefficient();
                float nativeCoeff = TaauPolicyCore.ComputeNativeLodCoefficient(current, cur.Y, nh);
                if (!float.IsNaN(nativeCoeff) && !float.IsInfinity(nativeCoeff) && nativeCoeff != current)
                {
                    _setLodCoefficient(nativeCoeff);
                    _core.NoteLodCoeffFix();
                }
            }
            catch (Exception ex)
            {
                Fault("TAAU LODCoefficient", ex);
            }
        }

        static bool CopyToRtPrefix(object __0, object __1, ref VRageRender.MyViewport? __3, ref bool __4)
        {
            if (!_inDrawGameScene)
                return true;
            if (!_frameActive)
            {
                if (_appliedW != 0 && _reflectionReady && ReferenceEquals(__0, _getBackbuffer()))
                {
                    int nw, nh;
                    if (TryGetNative(out nw, out nh) && (nw != _appliedW || nh != _appliedH))
                    {
                        __3 = new VRageRender.MyViewport(nw, nh);
                        __4 = true;
                    }
                }
                return true;
            }
            RenderEngineConfig cfg = _config;
            SharedRenderResources res = _resources;
            EngineGpuTimer timer = _timer;
            // Latch _frameActive for the entire frame once rendered at internal scale; only bypass if resources are missing or faulted.
            if (res == null || cfg == null || Volatile.Read(ref _faulted) != 0)
            {
                EnsureFullScreenFallbackStretch(ref __3, ref __4);
                return true;
            }

            object rc = null;
            bool touchedCompute = false;
            bool touchedGraphics = false;
            bool nativeTouchedCompute = false;
            try
            {
                if (!ReferenceEquals(__0, _getBackbuffer()))
                    return true;
                rc = _getImmediateRc();
                DxDevice dev = _getDevice();
                DxDeviceContext ctx = rc != null ? _getRcDeviceContext(rc) : null;
                RenderTargetView dstRtv = _getRtv(__0);
                ShaderResourceView colorSrv = _getSrv(__1);
                object gb = _getGBufferMain();
                ShaderResourceView depthSrv = gb != null ? _getDepthSrv(gb) : null;
                if (dev == null || ctx == null || dstRtv == null || colorSrv == null || depthSrv == null)
                {
                    EnsureFullScreenFallbackStretch(ref __3, ref __4);
                    return true;
                }

                Vector2I srcSize = _getResourceSize(__1);
                if (srcSize.X != _frameInternalW || srcSize.Y != _frameInternalH)
                {
                    EnsureFullScreenFallbackStretch(ref __3, ref __4);
                    return true;
                }

                bool hasOpaque = res.HasOpaqueDepthPyramidForFrame(res.CurrentFrameGeneration, _frameInternalW, _frameInternalH);
                Matrix currInv = _saved[MInvViewProj];
                Matrix prevVp = _core.PrevViewProjAt0Unjit;

                Format srcFmt = colorSrv.Description.Format;
                Format dstFmt = dstRtv.Description.Format;
                bool inputIsLinear = srcFmt == Format.R8G8B8A8_UNorm_SRgb || srcFmt == Format.B8G8R8A8_UNorm_SRgb
                    || srcFmt == Format.R16G16B16A16_Float || srcFmt == Format.R11G11B10_Float;
                bool encodeSrgb = dstFmt == Format.R8G8B8A8_UNorm || dstFmt == Format.B8G8R8A8_UNorm;

                ShaderResourceView velocity = null, reactiveMask = null;
                float velocityDirection = 0f;
                var anomaly = _anomalyInputs;
                if (anomaly != null)
                {
                    try
                    {
                        if (_demandVelocity) velocity = anomaly.TryReadVelocity(_frameInternalW, _frameInternalH, out velocityDirection);
                        if (_demandReactive) reactiveMask = anomaly.TryReadReactive(_frameInternalW, _frameInternalH);
                    }
                    catch (Exception) { } // Optional producer failures do not disable the base resolve.
                }
                _anomalyVelocityLive = velocity != null;
                _anomalyReactiveLive = reactiveMask != null;
                NativeTemporalInputsPass native = _native;
                if (native != null)
                {
                    try
                    {
                        bool msaa = _getMsaa();
                        bool taauLive = cfg.Enabled && cfg.EnableTaau && !msaa;
                        bool anomalyOwnsBoth = _anomalyVelocityLive && _anomalyReactiveLive;
                        if (!taauLive || anomalyOwnsBoth || (!_velocitySlot && !_reactiveSlot))
                        {
                            native.ReleaseIfAllocated();
                        }
                        else
                        {
                            Vector3D prevCam = _frameCam;
                            Vector3D storedPrev;
                            if (!_frameReset && _core.TryGetPreviousCamera(out storedPrev))
                                prevCam = storedPrev;
                            nativeTouchedCompute = native.Produce(dev, ctx, colorSrv, depthSrv, null, _frameInternalW, _frameInternalH,
                                cfg.Enabled, cfg.EnableMotionVectors, cfg.EnableReactiveMask, cfg.EnableTaau, msaa,
                                _anomalyVelocityLive, _anomalyReactiveLive, ref currInv, ref prevVp, _frameCam, prevCam, _frameJitter);
                            if (_velocitySlot && velocity == null && cfg.EnableMotionVectors && native.VelocityProducedThisFrame)
                            {
                                velocity = native.VelocitySrv;
                                if (velocity != null) velocityDirection = NativeTemporalInputsPolicy.NativeDirection;
                            }
                            if (_reactiveSlot && reactiveMask == null && cfg.EnableReactiveMask && native.ReactiveProducedThisFrame)
                                reactiveMask = native.ReactiveSrv;
                        }
                    }
                    catch (Exception)
                    {
                        nativeTouchedCompute = true;
                    }
                }
                UpdateNativeSampleGate(cfg);

                _rcSetRtvNull(rc);
                RenderBus.RecordBreadcrumb(RenderEngineSlotMap.BusOwner, "TAAU", "resolve + RCAS");
                bool ok = TaauPass.Execute(dev, ctx, res, colorSrv, depthSrv, hasOpaque ? res.DepthPyramidSrv : null, hasOpaque,
                    dstRtv, _frameInternalW, _frameInternalH, _frameNativeW, _frameNativeH,
                    ref currInv, ref prevVp, _frameCamDelta, _frameJitter, _saved[MProj].M33, _saved[MProj].M43,
                    _frameReset, inputIsLinear, encodeSrgb, cfg, out touchedCompute, out touchedGraphics, timer, ReadCharacterFrame(),
                    velocity, reactiveMask, velocityDirection);
                if (!ok)
                {
                    EnsureFullScreenFallbackStretch(ref __3, ref __4);
                    return true;
                }

                _frameResolved = true;
                return false;
            }
            catch (Exception ex)
            {
                Fault("TAAU pass", ex);
                EnsureFullScreenFallbackStretch(ref __3, ref __4);
                return true;
            }
            finally
            {
                if (rc != null)
                {
                    try
                    {
                        if (touchedCompute || nativeTouchedCompute) _invalidateComputeStage(rc);
                        if (touchedGraphics) _invalidateGraphicsState(rc);
                    }
                    catch (Exception ex)
                    {
                        if (_log != null) _log("TAAU MyRenderContext cache resync fault: " + ex.Message);
                    }
                    if (_frameResolved && _upscaleClaimed)
                        RenderBus.NotifyUpscaleComplete(rc, __0);
                }
                UpdateNativeSampleGate(_config);
            }
        }

        static void ReleaseNativeTargets()
        {
            ActorHistoryHooks.SetSampleGate(false);
            NativeTemporalInputsPass native = _native;
            if (native != null) native.ReleaseIfAllocated();
        }

        static void UpdateNativeSampleGate(RenderEngineConfig cfg)
        {
            bool msaa = _getMsaa != null && _getMsaa();
            bool needV = cfg != null && cfg.EnableMotionVectors && !_anomalyVelocityLive;
            bool needR = cfg != null && cfg.EnableReactiveMask && !_anomalyReactiveLive;
            bool slots = _velocitySlot || _reactiveSlot;
            ActorHistoryHooks.SetSampleGate(slots && NativeTemporalInputsPolicy.ShouldSampleActors(
                cfg != null && cfg.Enabled, cfg != null && cfg.EnableTaau, msaa, needV, needR));
        }

        static void EnsureFullScreenFallbackStretch(ref VRageRender.MyViewport? customViewport, ref bool shouldStretch)
        {
            if (_frameInternalW != _frameNativeW || _frameInternalH != _frameNativeH)
            {
                if (_frameNativeW > 0 && _frameNativeH > 0)
                    customViewport = new VRageRender.MyViewport(_frameNativeW, _frameNativeH);
                shouldStretch = true;
            }
        }

        /// <summary>
        /// Single ChangeDescription call when applying negative mip bias (zero leaked SamplerState objects).
        /// </summary>
        static bool UpdateTextureSamplerPrefix(object __0, TextureAddressMode __1)
        {
            float bias = _targetMipBias;
            if (bias == 0f || !_reflectionReady || __0 == null)
                return true;
            try
            {
                var desc = new SamplerStateDescription
                {
                    AddressU = __1,
                    AddressV = __1,
                    AddressW = __1,
                    MaximumLod = float.MaxValue,
                    MipLodBias = bias,
                };
                int aniso = _getAnisoFiltering();
                if (aniso == 0)
                {
                    desc.Filter = Filter.MinMagMipLinear;
                }
                else
                {
                    desc.Filter = Filter.Anisotropic;
                    switch (aniso)
                    {
                        case 1: desc.MaximumAnisotropy = 1; break;
                        case 2: desc.MaximumAnisotropy = 4; break;
                        case 3: desc.MaximumAnisotropy = 8; break;
                        case 4: desc.MaximumAnisotropy = 16; break;
                        default: desc.MaximumAnisotropy = 1; break;
                    }
                }
                _applySamplerDesc(__0, desc);
                return false;
            }
            catch (Exception ex)
            {
                Fault("TAAU mip bias", ex);
                return true;
            }
        }

        static bool TakeCustomSizedScreenshotPrefix(Vector2 __0, out bool __state)
        {
            __state = false;
            try
            {
                if (!_reflectionReady || _appliedW == 0)
                    return true;
                int nw, nh;
                if (!TryGetNative(out nw, out nh))
                    return true;
                _savedScreenshotRes = _getResolution();
                _savedScreenshotVp = _getViewportResolution();
                _inCustomScreenshot = true;
                // Temporarily present native dimensions so F4 (rescale=1) copies the full native backbuffer uncropped
                // and rescale>1 computes native * rescale cleanly without shrinking by internal scale.
                var nat = new Vector2I(nw, nh);
                _setResolution(nat);
                _setViewportResolution(nat);
                __state = true;
            }
            catch { }
            return true;
        }

        static Exception TakeCustomSizedScreenshotFinalizer(Vector2 __0, bool __state, Exception __exception)
        {
            _inCustomScreenshot = false;
            if (__state)
            {
                try
                {
                    int nw, nh;
                    bool exceedsLimit = TryGetNative(out nw, out nh) && (nw * __0.X > 16384f || nh * __0.Y > 16384f);
                    if ((__0.X > 1f || __0.Y > 1f) && !exceedsLimit)
                    {
                        // Super-res screenshot recreated screen resources at native; next RenderMainSpritesPrefix will cleanly re-apply internal scale.
                        _appliedW = 0;
                        _appliedH = 0;
                        _core.InvalidateHistory();
                    }
                    else
                    {
                        // Standard F4 screenshot (or >16384 early-return) did not recreate screen resources; restore internal fields with zero reallocation.
                        _setResolution(_savedScreenshotRes);
                        _setViewportResolution(_savedScreenshotVp);
                    }
                }
                catch { }
            }
            return __exception;
        }

        static bool LinesRendererDrawPrefix(object __0, ref bool __1, out bool __state)
        {
            __state = false;
            try
            {
                if (!_reflectionReady || _appliedW == 0 || !ReferenceEquals(__0, _getBackbuffer()))
                    return true;
                int nw, nh;
                if (!TryGetNative(out nw, out nh))
                    return true;
                // Prevent D3D11 OMSetRenderTargets size mismatch (native Backbuffer + internal DSV) and draw lines at native viewport.
                __1 = true;
                _savedLinesRes = _getResolution();
                _setResolution(new Vector2I(nw, nh));
                __state = true;
            }
            catch { }
            return true;
        }

        static Exception LinesRendererDrawFinalizer(bool __state, Exception __exception)
        {
            if (__state)
            {
                try { _setResolution(_savedLinesRes); }
                catch { }
            }
            return __exception;
        }

        static bool PrimitivesRendererDrawPrefix(object __0)
        {
            try
            {
                if (_reflectionReady && _appliedW != 0 && ReferenceEquals(__0, _getBackbuffer())
                    && _getPrimitivesVertexCount() == 0 && _getPrimitivesMeshCount() == 0)
                    return false; // Skip Keen's unconditional mismatched SetRtv(internal DSV, native Backbuffer) when no debug primitives or meshes are queued.
            }
            catch { }
            return true;
        }

        static bool UpdateDrsScalePrefix()
        {
            return !_ownsResolution;
        }

        static void ResizeSwapchainPostfix(int __0, int __1)
        {
            _swapW = __0;
            _swapH = __1;
            _appliedW = 0; // ResizeSwapchain recreated screen resources at native size
            _appliedH = 0;
            InvalidateScreenHistory();
        }

        // ==================== Expression delegate compilation ====================

        static MemberInfo StaticMember(Type type, string name)
        {
            if (type == null) return null;
            return (MemberInfo)type.GetField(name, All) ?? type.GetProperty(name, All);
        }

        static Type MemberType(MemberInfo m)
        {
            FieldInfo f = m as FieldInfo;
            if (f != null) return f.FieldType;
            PropertyInfo p = m as PropertyInfo;
            return p == null ? null : p.PropertyType;
        }

        static FieldInfo FindField(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, All | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        static PropertyInfo FindProperty(Type type, string name)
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

        static readonly MethodInfo ArrayClear = typeof(Array).GetMethod("Clear", new[] { typeof(Array), typeof(int), typeof(int) });

        /// <summary>Length-guarded so a shorter Keen cache array can never throw inside a resync.</summary>
        static Expression NullSlot(Expression arrayField, int index)
        {
            ParameterExpression arr = Expression.Variable(arrayField.Type, "arr");
            return Expression.Block(new[] { arr },
                Expression.Assign(arr, arrayField),
                Expression.IfThen(
                    Expression.AndAlso(
                        Expression.NotEqual(arr, Expression.Constant(null, arrayField.Type)),
                        Expression.GreaterThan(Expression.ArrayLength(arr), Expression.Constant(index))),
                    Expression.Assign(Expression.ArrayAccess(arr, Expression.Constant(index)), Expression.Default(arrayField.Type.GetElementType()))));
        }

        static Expression ClearArrayField(Expression arrayField)
        {
            return Expression.Call(ArrayClear, Expression.Convert(arrayField, typeof(Array)), Expression.Constant(0), Expression.ArrayLength(arrayField));
        }

        static void CompileDelegates(
            Type render11, Type commonType, Type rcType, Type gbufType, Type resType, Type rtvType, Type srvType, Type samplerStateType,
            Type managers, Type stereo, Type primsType, Targets t, ref int compiled, List<string> missing)
        {
            // 1. DeviceInstance
            MemberInfo dev = StaticMember(render11, "DeviceInstance");
            if (dev != null)
            {
                _getDevice = Expression.Lambda<Func<DxDevice>>(Expression.Convert(Expression.MakeMemberAccess(null, dev), typeof(DxDevice))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.DeviceInstance");

            // 2. RC
            MemberInfo rc = StaticMember(render11, "RC");
            if (rc != null)
            {
                _getImmediateRc = Expression.Lambda<Func<object>>(Expression.Convert(Expression.MakeMemberAccess(null, rc), typeof(object))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.RC");

            // 3. MultisamplingEnabled
            MemberInfo msaa = StaticMember(render11, "MultisamplingEnabled");
            if (msaa != null && MemberType(msaa) == typeof(bool))
            {
                _getMsaa = Expression.Lambda<Func<bool>>(Expression.MakeMemberAccess(null, msaa)).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.MultisamplingEnabled");

            // 4. MyRenderContext.DeviceContext
            PropertyInfo ctxProp = rcType.GetProperty("DeviceContext", All);
            if (ctxProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "rc");
                _getRcDeviceContext = Expression.Lambda<Func<object, DxDeviceContext>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, rcType), ctxProp), typeof(DxDeviceContext)), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.DeviceContext");

            // 5. IRtvBindable.Rtv
            PropertyInfo rtvProp = rtvType.GetProperty("Rtv", All);
            if (rtvProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "r");
                _getRtv = Expression.Lambda<Func<object, RenderTargetView>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, rtvType), rtvProp), typeof(RenderTargetView)), p).Compile();
                compiled++;
            }
            else missing.Add("IRtvBindable.Rtv");

            // 6. ISrvBindable.Srv
            PropertyInfo srvProp = srvType.GetProperty("Srv", All);
            if (srvProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "s");
                _getSrv = Expression.Lambda<Func<object, ShaderResourceView>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, srvType), srvProp), typeof(ShaderResourceView)), p).Compile();
                compiled++;
            }
            else missing.Add("ISrvBindable.Srv");

            // 7. IResource.Size
            PropertyInfo sizeProp = resType.GetProperty("Size", All);
            if (sizeProp != null && sizeProp.PropertyType == typeof(Vector2I))
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "r");
                _getResourceSize = Expression.Lambda<Func<object, Vector2I>>(Expression.Property(Expression.Convert(p, resType), sizeProp), p).Compile();
                compiled++;
            }
            else missing.Add("IResource.Size");

            // 8. MyRender11.Backbuffer
            MemberInfo bb = StaticMember(render11, "Backbuffer");
            if (bb != null)
            {
                _getBackbuffer = Expression.Lambda<Func<object>>(Expression.Convert(Expression.MakeMemberAccess(null, bb), typeof(object))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.Backbuffer");

            // 9. MyGBuffer.Main
            MemberInfo gbMain = StaticMember(gbufType, "Main");
            if (gbMain != null)
            {
                _getGBufferMain = Expression.Lambda<Func<object>>(Expression.Convert(Expression.MakeMemberAccess(null, gbMain), typeof(object))).Compile();
                compiled++;
            }
            else missing.Add("MyGBuffer.Main");

            // 10. MyGBuffer.ResolvedDepthStencil.SrvDepth.Srv
            PropertyInfo rdsProp = FindProperty(gbufType, "ResolvedDepthStencil");
            PropertyInfo srvDepthProp = rdsProp == null ? null : FindProperty(rdsProp.PropertyType, "SrvDepth");
            PropertyInfo rawSrvProp = srvDepthProp == null ? null : FindProperty(srvDepthProp.PropertyType, "Srv");
            if (rdsProp != null && srvDepthProp != null && rawSrvProp != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "gb");
                Expression sd = Expression.Property(Expression.Property(Expression.Convert(p, gbufType), rdsProp), srvDepthProp);
                Expression e = Expression.Property(Expression.Convert(sd, rawSrvProp.DeclaringType), rawSrvProp);
                _getDepthSrv = Expression.Lambda<Func<object, ShaderResourceView>>(Expression.Convert(e, typeof(ShaderResourceView)), p).Compile();
                compiled++;
            }
            else missing.Add("MyGBuffer.ResolvedDepthStencil.SrvDepth.Srv");

            // 11-13. Environment.Matrices read / write / CameraPosition
            MemberInfo env = StaticMember(render11, "Environment");
            Type envType = MemberType(env);
            MemberInfo matsMember = envType == null ? null : ((MemberInfo)envType.GetField("Matrices", All) ?? envType.GetProperty("Matrices", All));
            Type matsType = MemberType(matsMember);
            string[] names = { "Projection", "ProjectionForSkybox", "InvProjection", "ViewProjectionAt0", "InvViewProjectionAt0", "ViewAt0" };
            var fields = new FieldInfo[names.Length];
            bool matsOk = matsType != null;
            for (int i = 0; i < names.Length && matsOk; i++)
            {
                fields[i] = matsType.GetField(names[i], All);
                if (fields[i] == null || fields[i].FieldType != typeof(Matrix)) matsOk = false;
            }
            FieldInfo camField = matsType == null ? null : matsType.GetField("CameraPosition", All);
            if (matsOk)
            {
                Expression matsExpr = Expression.MakeMemberAccess(Expression.MakeMemberAccess(null, env), matsMember);
                ParameterExpression arrR = Expression.Parameter(typeof(Matrix[]), "a");
                ParameterExpression mR = Expression.Variable(matsType, "m");
                var readBody = new List<Expression> { Expression.Assign(mR, matsExpr) };
                for (int i = 0; i < names.Length; i++)
                    readBody.Add(Expression.Assign(Expression.ArrayAccess(arrR, Expression.Constant(i)), Expression.Field(mR, fields[i])));
                _readMatrices = Expression.Lambda<Action<Matrix[]>>(Expression.Block(new[] { mR }, readBody), arrR).Compile();
                compiled++;

                ParameterExpression arrW = Expression.Parameter(typeof(Matrix[]), "a");
                ParameterExpression mW = Expression.Variable(matsType, "m");
                var writeBody = new List<Expression> { Expression.Assign(mW, matsExpr) };
                for (int i = 0; i < MViewAt0; i++)
                    writeBody.Add(Expression.Assign(Expression.Field(mW, fields[i]), Expression.ArrayIndex(arrW, Expression.Constant(i))));
                _writeMatrices = Expression.Lambda<Action<Matrix[]>>(Expression.Block(new[] { mW }, writeBody), arrW).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.Environment.Matrices.(Projection..ViewAt0)");

            if (matsOk && camField != null && camField.FieldType == typeof(Vector3D))
            {
                Expression matsExpr = Expression.MakeMemberAccess(Expression.MakeMemberAccess(null, env), matsMember);
                _getCameraPosition = Expression.Lambda<Func<Vector3D>>(Expression.Field(matsExpr, camField)).Compile();
                compiled++;
            }
            else missing.Add("MyEnvironmentMatrices.CameraPosition");

            // 14-15. m_resolution get / set
            FieldInfo resField = render11.GetField("m_resolution", All);
            if (resField != null && resField.FieldType == typeof(Vector2I))
            {
                _getResolution = Expression.Lambda<Func<Vector2I>>(Expression.Field(null, resField)).Compile();
                compiled++;
                ParameterExpression rv = Expression.Parameter(typeof(Vector2I), "v");
                _setResolution = Expression.Lambda<Action<Vector2I>>(Expression.Assign(Expression.Field(null, resField), rv), rv).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.m_resolution(get/set)");

            // 15-16. ViewportResolution get / set
            PropertyInfo vpProp = render11.GetProperty("ViewportResolution", All);
            MethodInfo vpSet = vpProp == null ? null : vpProp.GetSetMethod(true);
            if (vpProp != null && vpSet != null && vpProp.PropertyType == typeof(Vector2I))
            {
                _getViewportResolution = Expression.Lambda<Func<Vector2I>>(Expression.Property(null, vpProp)).Compile();
                compiled++;
                ParameterExpression v = Expression.Parameter(typeof(Vector2I), "v");
                _setViewportResolution = Expression.Lambda<Action<Vector2I>>(Expression.Call(vpSet, v), v).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.ViewportResolution(get/set)");

            // 17. SetDRS(Vector2I)
            if (t.SetDrs.GetParameters()[0].ParameterType == typeof(Vector2I))
            {
                ParameterExpression v = Expression.Parameter(typeof(Vector2I), "v");
                _setDrs = Expression.Lambda<Action<Vector2I>>(Expression.Call(t.SetDrs, v), v).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.SetDRS(Vector2I)");

            // 18. UpdateFiltering()
            _updateFiltering = Expression.Lambda<Action>(Expression.Call(t.UpdateFiltering)).Compile();
            compiled++;

            // 20. MySamplerState.ChangeDescription(ref SamplerStateDescription)
            MethodInfo changeDesc = samplerStateType.GetMethod("ChangeDescription", All);
            if (changeDesc != null)
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "s");
                ParameterExpression d = Expression.Parameter(typeof(SamplerStateDescription), "d");
                ParameterExpression s = Expression.Variable(samplerStateType, "ss");
                ParameterExpression dLocal = Expression.Variable(typeof(SamplerStateDescription), "dl");
                var body = Expression.Block(new[] { s, dLocal },
                    Expression.Assign(s, Expression.Convert(p, samplerStateType)),
                    Expression.Assign(dLocal, d),
                    Expression.Call(s, changeDesc, dLocal));
                _applySamplerDesc = Expression.Lambda<Action<object, SamplerStateDescription>>(body, p, d).Compile();
                compiled++;
            }
            else missing.Add("MySamplerState.ChangeDescription");

            // 21. MyRender11.Settings.User.AnisotropicFiltering -> int
            MemberInfo rSettings = StaticMember(render11, "Settings");
            Type rSettingsType = MemberType(rSettings);
            MemberInfo userMember = rSettingsType == null ? null : ((MemberInfo)rSettingsType.GetField("User", All) ?? rSettingsType.GetProperty("User", All));
            Type userType = MemberType(userMember);
            MemberInfo anisoMember = userType == null ? null : ((MemberInfo)userType.GetField("AnisotropicFiltering", All) ?? userType.GetProperty("AnisotropicFiltering", All));
            if (rSettings != null && userMember != null && anisoMember != null)
            {
                Expression e = Expression.MakeMemberAccess(
                    Expression.MakeMemberAccess(Expression.MakeMemberAccess(null, rSettings), userMember), anisoMember);
                _getAnisoFiltering = Expression.Lambda<Func<int>>(Expression.Convert(e, typeof(int))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.Settings.User.AnisotropicFiltering");

            // 22. MyPrimitivesRenderer.m_vertexList.Count -> int
            FieldInfo vlistField = primsType == null ? null : primsType.GetField("m_vertexList", All);
            PropertyInfo vcountProp = vlistField == null ? null : vlistField.FieldType.GetProperty("Count", All);
            if (vlistField != null && vcountProp != null && vcountProp.PropertyType == typeof(int))
            {
                _getPrimitivesVertexCount = Expression.Lambda<Func<int>>(Expression.Property(Expression.Field(null, vlistField), vcountProp)).Compile();
                compiled++;
            }
            else missing.Add("MyPrimitivesRenderer.m_vertexList.Count");

            // 23. MyPrimitivesRenderer.MeshCount -> int
            PropertyInfo meshCountProp = primsType == null ? null : primsType.GetProperty("MeshCount", All);
            if (meshCountProp != null && meshCountProp.PropertyType == typeof(int))
            {
                _getPrimitivesMeshCount = Expression.Lambda<Func<int>>(Expression.Property(null, meshCountProp)).Compile();
                compiled++;
            }
            else missing.Add("MyPrimitivesRenderer.MeshCount");

            // 20. MyStereoRender.Enable
            MemberInfo stereoEnable = StaticMember(stereo, "Enable");
            if (stereoEnable != null && MemberType(stereoEnable) == typeof(bool))
            {
                _getStereo = Expression.Lambda<Func<bool>>(Expression.MakeMemberAccess(null, stereoEnable)).Compile();
                compiled++;
            }
            else missing.Add("MyStereoRender.Enable");

            // 21. MyManagers.Ansel.IsCaptureRunning (null-safe)
            MemberInfo ansel = StaticMember(managers, "Ansel");
            Type anselType = MemberType(ansel);
            PropertyInfo captureProp = anselType == null ? null : anselType.GetProperty("IsCaptureRunning", All);
            if (ansel != null && captureProp != null && captureProp.PropertyType == typeof(bool))
            {
                ParameterExpression a = Expression.Variable(anselType, "a");
                var body = Expression.Block(new[] { a },
                    Expression.Assign(a, Expression.MakeMemberAccess(null, ansel)),
                    Expression.Condition(Expression.ReferenceEqual(a, Expression.Constant(null, anselType)),
                        Expression.Constant(false), Expression.Property(a, captureProp)));
                _getAnselCapture = Expression.Lambda<Func<bool>>(body).Compile();
                compiled++;
            }
            else missing.Add("MyManagers.Ansel.IsCaptureRunning");

            // 22-23. MyRender11.m_drawScene & SceneSystemsReady (gate SetDRS before RenderMainSprites)
            FieldInfo drawSceneField = render11.GetField("m_drawScene", All);
            if (drawSceneField != null && drawSceneField.FieldType == typeof(bool))
            {
                _getDrawScene = Expression.Lambda<Func<bool>>(Expression.Field(null, drawSceneField)).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.m_drawScene");

            MemberInfo sceneReady = StaticMember(render11, "SceneSystemsReady");
            if (sceneReady != null && MemberType(sceneReady) == typeof(bool))
            {
                _getSceneSystemsReady = Expression.Lambda<Func<bool>>(Expression.MakeMemberAccess(null, sceneReady)).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.SceneSystemsReady");

            // 24. m_settings.BackBufferWidth / BackBufferHeight
            FieldInfo settingsField = render11.GetField("m_settings", All);
            FieldInfo bw = settingsField == null ? null : settingsField.FieldType.GetField("BackBufferWidth", All);
            FieldInfo bh = settingsField == null ? null : settingsField.FieldType.GetField("BackBufferHeight", All);
            ConstructorInfo v2iCtor = typeof(Vector2I).GetConstructor(new[] { typeof(int), typeof(int) });
            if (bw != null && bh != null && bw.FieldType == typeof(int) && bh.FieldType == typeof(int) && v2iCtor != null)
            {
                Expression settings = Expression.Field(null, settingsField);
                _getNativeSettings = Expression.Lambda<Func<Vector2I>>(
                    Expression.New(v2iCtor, Expression.Field(settings, bw), Expression.Field(settings, bh))).Compile();
                compiled++;
            }
            else missing.Add("MyRender11.m_settings.BackBufferWidth/Height");

            CompileStateResyncDelegates(rcType, ref compiled, missing);

            // 32-33. MyCommon.LODCoefficient get / set
            PropertyInfo lodProp = commonType.GetProperty("LODCoefficient", All);
            MethodInfo lodGet = lodProp == null ? null : lodProp.GetGetMethod(true);
            MethodInfo lodSet = lodProp == null ? null : lodProp.GetSetMethod(true);
            if (lodProp != null && lodProp.PropertyType == typeof(float) &&
                lodGet != null && lodGet.IsStatic && lodSet != null && lodSet.IsStatic)
            {
                _getLodCoefficient = Expression.Lambda<Func<float>>(Expression.Call(lodGet)).Compile();
                ParameterExpression v = Expression.Parameter(typeof(float), "v");
                _setLodCoefficient = Expression.Lambda<Action<float>>(Expression.Call(lodSet, v), v).Compile();
                compiled += 2;
            }
            else missing.Add("MyCommon.LODCoefficient(get/set)");
        }

        /// <summary>
        /// 29-31. MyRenderContext.SetRtvNull + surgical managed-cache resync of exactly what TaauPass nulled on D3D11:
        /// CS shader/cb1/s6-s7/t0-t3/u0; VS/PS shader, PS cb1/t0 and m_state targets/blend/depth/raster/viewport/layout/topology.
        /// </summary>
        static void CompileStateResyncDelegates(Type rcType, ref int compiled, List<string> missing)
        {
            ParameterExpression p = Expression.Parameter(typeof(object), "rc");

            MethodInfo setRtvNull = rcType.GetMethod("SetRtvNull", All);
            if (setRtvNull != null)
            {
                _rcSetRtvNull = Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(p, rcType), setRtvNull), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.SetRtvNull");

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
                var body = new List<Expression>
                {
                    Expression.Assign(stage, Expression.Property(Expression.Convert(p, rcType), csProp)),
                    Expression.Assign(Expression.Field(stage, csShader), Expression.Default(csShader.FieldType)),
                    NullSlot(Expression.Field(stage, csCbs), 1),
                    NullSlot(Expression.Field(stage, csCbs), NativeTemporalInputsPass.CbSlot), // native velocity/reactive producer
                    NullSlot(Expression.Field(stage, csSamplers), 6),
                    NullSlot(Expression.Field(stage, csSamplers), 7),
                    NullSlot(Expression.Field(stage, csSrvs), 0),
                    NullSlot(Expression.Field(stage, csSrvs), 1),
                    NullSlot(Expression.Field(stage, csSrvs), 2),
                    NullSlot(Expression.Field(stage, csSrvs), 3),
                    NullSlot(Expression.Field(stage, csUavs), 0),
                };
                _invalidateComputeStage = Expression.Lambda<Action<object>>(Expression.Block(new[] { stage }, body), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.ComputeShader.m_*");

            PropertyInfo vsProp = rcType.GetProperty("VertexShader", All);
            PropertyInfo psProp = rcType.GetProperty("PixelShader", All);
            Type psType = psProp == null ? null : psProp.PropertyType;
            FieldInfo vsShader = FindField(vsProp == null ? null : vsProp.PropertyType, "m_vertexShader");
            FieldInfo psShader = FindField(psType, "m_pixelShader");
            FieldInfo psSrvs = FindField(psType, "m_srvs");
            FieldInfo psCbs = FindField(psType, "m_constantBuffers");
            FieldInfo stateField = rcType.GetField("m_state", All);
            Type stateType = stateField == null ? null : stateField.FieldType;
            FieldInfo topologyField = FindField(stateType, "m_primitiveTopology");
            FieldInfo rtvsField = FindField(stateType, "m_rtvs");

            string[] resetNames =
            {
                "m_inputLayout", "m_blendState", "m_depthStencilState", "m_stencilRef",
                "m_rtvsCount", "m_dsv", "m_rasterizerState", "m_viewport",
            };
            var resetFields = new List<FieldInfo>(resetNames.Length);
            bool ok = vsShader != null && psShader != null && psSrvs != null && psCbs != null
                && stateType != null && rtvsField != null && topologyField != null
                && topologyField.FieldType == typeof(DxPrimitiveTopology);
            for (int i = 0; i < resetNames.Length; i++)
            {
                FieldInfo f = FindField(stateType, resetNames[i]);
                if (f == null) ok = false;
                else resetFields.Add(f);
            }

            if (ok)
            {
                ParameterExpression rc = Expression.Variable(rcType, "rcT");
                ParameterExpression st = Expression.Variable(stateType, "st");
                Expression ps = Expression.Property(rc, psProp);
                var body = new List<Expression>
                {
                    Expression.Assign(rc, Expression.Convert(p, rcType)),
                    Expression.Assign(Expression.Field(Expression.Property(rc, vsProp), vsShader), Expression.Default(vsShader.FieldType)),
                    Expression.Assign(Expression.Field(ps, psShader), Expression.Default(psShader.FieldType)),
                    NullSlot(Expression.Field(ps, psSrvs), 0),
                    NullSlot(Expression.Field(ps, psCbs), 1),
                    Expression.Assign(st, Expression.Field(rc, stateField)),
                    Expression.Assign(Expression.Field(st, topologyField), Expression.Constant(DxPrimitiveTopology.TriangleList, topologyField.FieldType)),
                };
                for (int i = 0; i < resetFields.Count; i++)
                    body.Add(Expression.Assign(Expression.Field(st, resetFields[i]), Expression.Default(resetFields[i].FieldType)));
                body.Add(ClearArrayField(Expression.Field(st, rtvsField)));
                _invalidateGraphicsState = Expression.Lambda<Action<object>>(Expression.Block(new[] { rc, st }, body), p).Compile();
                compiled++;
            }
            else missing.Add("MyRenderContext.VertexShader/PixelShader/m_state fields");
        }
    }
}
