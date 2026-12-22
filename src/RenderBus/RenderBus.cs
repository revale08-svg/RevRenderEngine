using System;
using System.Collections.Generic;
#if !RENDERBUS_NO_GAME
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#else
using DxDevice = System.Object;
using DxDeviceContext = System.Object;
#endif

namespace RevRenderBus
{
    /// <summary>
    /// Public facade for Space Engineers 1 plugins using the shared VRage.Render11 draw-path bus.
    /// Safe to use from a standalone RevRenderBus.dll, from a combined package DLL, or compiled
    /// directly into multiple independent plugin DLLs: the first caller installs the single Harmony
    /// host into AppDomain.CurrentDomain ("Rev.RenderBus/1") and every other caller attaches
    /// via zero-reflection BCL+SharpDX delegates.
    /// </summary>
    public static class RenderBus
    {
        static bool _attached;
        static bool _isLocalHost;
        static string _hostAssembly;
        static int _wireStageCount;
        static Action<string, string, int, int, string, Func<string, string, string>, string, bool> _guarded;
        static Func<string, string, string, bool> _include;
        static Func<string, string> _open;
        static Action<string, string, string> _record;
        static Func<int, string> _dump;
        static Action<string, Action<int, int>, Action> _lifetime;
        static Action<string, string, bool> _demand;
        static Func<string, bool> _needed, _claim;
        static Action<string> _release;
        static Action<object, object> _notify;
        static Func<string> _upscaleOwner;
        static Func<string, object> _buffer;

        static void BindExtensions(Dictionary<string, object> wire)
        {
            T Optional<T>(string key) where T : class
                => wire != null && wire.TryGetValue(key, out var value) ? value as T : null;

            _guarded = Optional<Action<string, string, int, int, string, Func<string, string, string>, string, bool>>("registerGuardedShaderPatch");
            _include = Optional<Func<string, string, string, bool>>("registerIncludeOverlay");
            _open = Optional<Func<string, string>>("tryOpenIncludeOverlay");
            _record = Optional<Action<string, string, string>>("recordBreadcrumb");
            _dump = Optional<Func<int, string>>("dumpTrace");
            _lifetime = Optional<Action<string, Action<int, int>, Action>>("registerLifetime");
            _demand = Optional<Action<string, string, bool>>("setConsumerDemand");
            _needed = Optional<Func<string, bool>>("hasConsumerDemand");
            _claim = Optional<Func<string, bool>>("claimUpscale");
            _release = Optional<Action<string>>("releaseUpscale");
            _notify = Optional<Action<object, object>>("notifyUpscaleComplete");
            _upscaleOwner = Optional<Func<string>>("getUpscaleOwner");
            _buffer = Optional<Func<string, object>>("tryGetAnomalyBuffer");
        }

        static Func<string, int, int, int, string, bool, string> _reserveSlot;
        static Action<string, object> _unbindOwned;
        static Action<string, string, int, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>> _registerPass;
        static Func<string, bool> _unregisterPass;
        static Action<string, string, int, int, string, Func<string, string, string>> _registerShaderPatch;
        static Func<string, bool> _unregisterShaderPatch;
        static Action<string> _unregisterOwner;
        static Func<string, object, int, string, bool, object[]> _compileShader;
        static Func<int, bool> _isStageHooked;
        static Func<string> _status;
        static Func<object> _getDevice;
        static Func<bool> _isMsaa;
        static Func<long> _getFrameGen;
        static Func<object> _getFrameGenBoxed;
        static Action<string, string, object[]> _publishSharedResource;
        static Action<string, string> _revokeSharedResource;
        static Func<string, long, object[]> _tryAcquireSharedResource;
        static Func<string> _sharedResourceStatus;

        // Upgrade add-on delegates when attaching to a legacy host (v0.1.0 StageCount==7 or v0.2.0 StageCount==8)
        static Action<string, string, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>> _registerBeforeLighting;
        static Func<string, bool> _unregisterBeforeLightingPass;
        static Action<string> _unregisterBeforeLightingOwner;
        static Func<bool> _beforeLightingHooked;
        static Func<string> _beforeLightingStatus;

        static int _upgradeMinStage = RenderBusWire.StageCount;
        static Action<string, string, int, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>> _registerUpgradePass;
        static Func<string, bool> _unregisterUpgradePass;
        static Action<string> _unregisterUpgradeOwner;
        static Func<int, bool> _upgradeStageHooked;
        static Func<string> _upgradeStatus;

        static PassScheduler _upgradeScheduler;
        static bool[] _upgradeHooked;
        static Action<string> _upgradeLog;

        /// <summary>Test seam overriding the compute CS b0 resync invoked by legacy-host shims.</summary>
        internal static Action<object, DxDeviceContext> LegacyComputeResyncOverrideForTests { get; set; }

        static readonly RenderStage[] LegacyComputeResyncStages = new RenderStage[]
        {
            RenderStage.BeforeLighting,
            RenderStage.BeforeAtmosphere,
            RenderStage.AfterAtmosphere,
            RenderStage.BeforeBillboards,
            RenderStage.AfterBillboards,
            RenderStage.AfterTransparent,
        };

        static readonly Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action> LegacyComputeResyncRawCb = InvokeLegacyComputeResync;

        public static bool Ready { get { return _attached; } }
        public static bool IsHost { get { return _isLocalHost; } }
        public static string HostAssembly { get { return _hostAssembly; } }

        /// <summary>
        /// Direct VRage.Render11 reflection helper table (resolved on demand in this assembly so
        /// every plugin can use Handles.SetRtv / SetShaders / SetFrameConstants without duplicating reflection).
        /// </summary>
        static Render11Handles _localHandles;
        public static Render11Handles Handles
        {
            get
            {
                if (_localHandles != null) return _localHandles;
                var host = RenderBusHost.Active;
                if (host != null && host.Handles != null)
                {
                    _localHandles = host.Handles;
                    return _localHandles;
                }
#if !RENDERBUS_NO_GAME
                _localHandles = Render11Handles.Resolve(n => HarmonyLib.AccessTools.TypeByName(n));
#endif
                return _localHandles;
            }
        }

        /// <summary>
        /// Attaches to an existing RevRenderBus host in the AppDomain, or bootstraps one if this
        /// plugin is the first to initialize. Safe to call multiple times.
        /// </summary>
        public static bool Init(string callerName, Action<string> log = null)
            => Init(callerName, log, out _);

        internal static bool Init(string callerName, Action<string> log, out RenderBusHost ownedHost)
        {
            ownedHost = null;
            if (_attached) return true;
            lock (AppDomain.CurrentDomain)
            {
                if (_attached) return true;
                var existing = AppDomain.CurrentDomain.GetData(RenderBusWire.AppDomainKey) as Dictionary<string, object>;
                if (existing != null)
                {
                    _upgradeLog = log;
                    AttachToWire(existing, false);
                    if (log != null) log("RevRenderBus: '" + callerName + "' attached to existing host (" + _hostAssembly + ")");
                    return _attached;
                }

#if !RENDERBUS_NO_GAME
                var host = RenderBusHost.CreateAndInstall(log);
                if (host.Fault != null) return false;
                try
                {
                    _localHandles = host.Handles;
                    if (AttachToWire(host.PublishWire(), true))
                    {
                        ownedHost = host;
                        return true;
                    }
                }
                finally
                {
                    if (ownedHost == null) host.Dispose();
                }
                return false;
#else
                return false;
#endif
            }
        }

        /// <summary>Attaches this facade to an explicit wire dictionary (used by offline tests and custom hosts).</summary>
        internal static bool AttachToWire(Dictionary<string, object> wire, bool isLocalHost)
        {
            if (wire == null) return false;
            object verObj;
            if (!wire.TryGetValue("version", out verObj) || !(verObj is int) || (int)verObj != RenderBusWire.Version)
                return false;

            _hostAssembly = wire.ContainsKey("hostAssembly") ? wire["hostAssembly"] as string : "unknown";
            object scObj;
            _wireStageCount = wire.TryGetValue("stageCount", out scObj) && scObj is int ? (int)scObj : 7;
            BindExtensions(wire);
            _reserveSlot = (Func<string, int, int, int, string, bool, string>)wire["reserveSlot"];
            _unbindOwned = (Action<string, object>)wire["unbindOwned"];
            _registerPass = (Action<string, string, int, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>>)wire["registerPass"];
            _unregisterPass = (Func<string, bool>)wire["unregisterPass"];
            _registerShaderPatch = (Action<string, string, int, int, string, Func<string, string, string>>)wire["registerShaderPatch"];
            _unregisterShaderPatch = (Func<string, bool>)wire["unregisterShaderPatch"];
            _unregisterOwner = (Action<string>)wire["unregisterOwner"];
            _compileShader = (Func<string, object, int, string, bool, object[]>)wire["compileShader"];
            _isStageHooked = (Func<int, bool>)wire["isStageHooked"];
            _status = (Func<string>)wire["status"];
            _getDevice = (Func<object>)wire["getDevice"];
            _isMsaa = (Func<bool>)wire["isMsaa"];

            // v0.3.2 shared-resource keys are optional: a v0.3.1 host simply leaves them null (SupportsSharedResources == false).
            object sharedObj;
            _getFrameGen = wire.TryGetValue("getFrameGen", out sharedObj) ? sharedObj as Func<long> : null;
            _getFrameGenBoxed = wire.TryGetValue("getFrameGenBoxed", out sharedObj) ? sharedObj as Func<object> : null;
            _publishSharedResource = wire.TryGetValue("publishSharedResource", out sharedObj) ? sharedObj as Action<string, string, object[]> : null;
            _revokeSharedResource = wire.TryGetValue("revokeSharedResource", out sharedObj) ? sharedObj as Action<string, string> : null;
            _tryAcquireSharedResource = wire.TryGetValue("tryAcquireSharedResource", out sharedObj) ? sharedObj as Func<string, long, object[]> : null;
            _sharedResourceStatus = wire.TryGetValue("sharedResourceStatus", out sharedObj) ? sharedObj as Func<string> : null;

            _registerBeforeLighting = null;
            _unregisterBeforeLightingPass = null;
            _unregisterBeforeLightingOwner = null;
            _beforeLightingHooked = null;
            _beforeLightingStatus = null;
            _upgradeMinStage = RenderBusWire.StageCount;
            _registerUpgradePass = null;
            _unregisterUpgradePass = null;
            _unregisterUpgradeOwner = null;
            _upgradeStageHooked = null;
            _upgradeStatus = null;

            bool installedLocalUpgrade = false;
            if (_wireStageCount < RenderBusWire.StageCount)
                installedLocalUpgrade = AttachOrInstallStageUpgrades(wire);

            _isLocalHost = isLocalHost;
            _attached = true;

            if (!isLocalHost && !wire.ContainsKey("computeCb0Resync") && !wire.ContainsKey("computeCb0ResyncInstalled"))
                InstallLegacyComputeResyncShims(wire, installedLocalUpgrade);

            return true;
        }

        static void InvokeLegacyComputeResync(
            object rc, object ctxObj, object payload, object depth, object lbuf, bool msaa,
            Func<object> getScene, Func<object> getDepth, Action unbindDepth)
        {
            var hook = LegacyComputeResyncOverrideForTests;
            if (hook != null)
            {
                hook(rc, ctxObj as DxDeviceContext);
                return;
            }
            var h = Handles;
            if (h != null) h.ResyncComputeFrameConstants(rc, ctxObj as DxDeviceContext);
        }

        static void InstallLegacyComputeResyncShims(Dictionary<string, object> wire, bool installedLocalUpgrade)
        {
            wire["computeCb0ResyncInstalled"] = true;
#if !RENDERBUS_NO_GAME
            // Pre-resolve handles & compile hot-path delegates on attach (never on Frame-1 worker threads).
            var prewarm = Handles;
            if (prewarm != null) prewarm.CompileComputeResyncDelegates();
#endif
            bool upgradeHasResync = installedLocalUpgrade || wire.ContainsKey("upgradeComputeCb0Resync");
            int installed = 0;
            for (int i = 0; i < LegacyComputeResyncStages.Length; i++)
            {
                RenderStage stage = LegacyComputeResyncStages[i];
                int stageInt = (int)stage;
                string passId = "RevRenderBus.ComputeCb0Resync." + stage;
                if (stageInt < _wireStageCount)
                {
                    _registerPass(passId, "RevRenderBus.Upgrade", stageInt, int.MaxValue, (int)PassNeeds.None, 3, LegacyComputeResyncRawCb);
                    installed++;
                }
                else if (stage == RenderStage.BeforeLighting && _wireStageCount <= 7 && _registerBeforeLighting != null)
                {
                    _registerBeforeLighting(passId, "RevRenderBus.Upgrade", int.MaxValue, (int)PassNeeds.None, 3, LegacyComputeResyncRawCb);
                    installed++;
                }
                else if (stageInt >= _upgradeMinStage && _registerUpgradePass != null && !upgradeHasResync)
                {
                    _registerUpgradePass(passId, "RevRenderBus.Upgrade", stageInt, int.MaxValue, (int)PassNeeds.None, 3, LegacyComputeResyncRawCb);
                    installed++;
                }
            }
            if (_upgradeLog != null)
                _upgradeLog("RevRenderBus: attached legacy-host CS b0 resync shim on " + installed + " stage(s) (host=" + _hostAssembly + ")");
        }

        static void AdoptBeforeLightingUpgrade(Dictionary<string, object> wire, object regObj)
        {
            _registerBeforeLighting = (Action<string, string, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>>)regObj;
            object tmp;
            _unregisterBeforeLightingPass = wire.TryGetValue("unregisterBeforeLightingPass", out tmp) ? tmp as Func<string, bool> : null;
            _unregisterBeforeLightingOwner = wire.TryGetValue("unregisterBeforeLightingOwner", out tmp) ? tmp as Action<string> : null;
            _beforeLightingHooked = wire.TryGetValue("beforeLightingHooked", out tmp) ? tmp as Func<bool> : null;
            _beforeLightingStatus = wire.TryGetValue("beforeLightingStatus", out tmp) ? tmp as Func<string> : null;
        }

        static bool AttachOrInstallStageUpgrades(Dictionary<string, object> wire)
        {
            object upRegObj;
            if (wire.TryGetValue("upgradeRegisterPass", out upRegObj) && upRegObj != null)
            {
                object msObj, tmp;
                int existingMinStage = wire.TryGetValue("upgradeMinStage", out msObj) && msObj is int ? (int)msObj : _wireStageCount;
                _upgradeMinStage = existingMinStage;
                _registerUpgradePass = (Action<string, string, int, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>>)upRegObj;
                _unregisterUpgradePass = wire.TryGetValue("upgradeUnregisterPass", out tmp) ? tmp as Func<string, bool> : null;
                _unregisterUpgradeOwner = wire.TryGetValue("upgradeUnregisterOwner", out tmp) ? tmp as Action<string> : null;
                _upgradeStageHooked = wire.TryGetValue("upgradeIsStageHooked", out tmp) ? tmp as Func<int, bool> : null;
                _upgradeStatus = wire.TryGetValue("upgradeStatus", out tmp) ? tmp as Func<string> : null;

                object reg7;
                if (_wireStageCount <= 7 && existingMinStage > 7 && wire.TryGetValue("registerBeforeLighting", out reg7) && reg7 != null)
                    AdoptBeforeLightingUpgrade(wire, reg7);
                return false;
            }

            int minStage = _wireStageCount;
            object regObj;
            if (_wireStageCount <= 7 && wire.TryGetValue("registerBeforeLighting", out regObj) && regObj != null)
            {
                // A legacy v0.2.0 client already installed stage 7 (BeforeLighting); adopt it and upgrade only stages 8+.
                AdoptBeforeLightingUpgrade(wire, regObj);
                minStage = 8;
            }
            if (minStage < 0) minStage = 0;
            _upgradeMinStage = minStage;

            var sched = new PassScheduler(_upgradeLog);
            var hooked = new bool[RenderBusWire.StageCount];
            _upgradeScheduler = sched;
            _upgradeHooked = hooked;

#if !RENDERBUS_NO_GAME
            try
            {
                var h = Handles;
                if (h != null)
                {
                    var harmony = new HarmonyLib.Harmony("rev.renderbus.upgrade");
                    Action<string> upLog = _upgradeLog != null ? (Action<string>)(m => _upgradeLog("RevRenderBus: upgrade " + m)) : null;
                    if (minStage <= (int)RenderStage.BeforeLighting)
                        hooked[(int)RenderStage.BeforeLighting] = RenderBusHost.PatchTarget(harmony, typeof(RenderBus), h.LightsRenderingRender, "UpgradedBeforeLightingPrefix", null, "BeforeLighting", upLog);
                    if (minStage <= (int)RenderStage.AfterAtmosphere)
                        hooked[(int)RenderStage.AfterAtmosphere] = RenderBusHost.PatchTarget(harmony, typeof(RenderBus), h.AtmosphereRenderGBuffer, null, "UpgradedAfterAtmospherePostfix", "AfterAtmosphere", upLog);
                    if (minStage <= (int)RenderStage.BeforeTransparentGlass)
                    {
                        bool btg1 = RenderBusHost.PatchTarget(harmony, typeof(RenderBus), h.TransparentModelRendererRender, "UpgradedBeforeTransparentGlassPrefix", null, "BeforeTransparentGlass.Model", upLog);
                        bool btg2 = RenderBusHost.PatchTarget(harmony, typeof(RenderBus), h.GeometryRendererRenderTransparent, "UpgradedBeforeTransparentGlassPrefix", null, "BeforeTransparentGlass.Instanced", upLog);
                        hooked[(int)RenderStage.BeforeTransparentGlass] = btg1 || btg2;
                    }
                    if (minStage <= (int)RenderStage.AfterTransparent)
                        hooked[(int)RenderStage.AfterTransparent] = RenderBusHost.PatchTarget(harmony, typeof(RenderBus), h.ToneMappingRun, "UpgradedAfterTransparentPrefix", null, "AfterTransparent", upLog);
                }
            }
            catch (Exception ex)
            {
                if (_upgradeLog != null)
                    _upgradeLog("RevRenderBus: stage upgrade hooks FAILED: " + ex.Message);
            }
#else
            for (int s = minStage; s < RenderBusWire.StageCount; s++)
                hooked[s] = true;
#endif

            Action<string, string, int, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>> regUpgrade =
                (id, owner, stage, order, needs, maxFaults, rawCb) =>
                {
                    sched.Register(id, owner, (RenderStage)stage, order, (PassNeeds)needs,
                        sc => rawCb(sc.RenderContext, sc.DeviceContext, sc.Payload, sc.DepthStencil, sc.LBuffer, sc.Msaa,
                            sc.GetSceneCopyDelegate, sc.GetDepthCopyDelegate, sc.UnbindDepthDelegate),
                        maxFaults);
                };
            _registerUpgradePass = regUpgrade;
            _unregisterUpgradePass = id => sched.Unregister(id);
            _unregisterUpgradeOwner = owner => sched.UnregisterOwner(owner);
            _upgradeStageHooked = stageInt => stageInt >= minStage && stageInt < hooked.Length && hooked[stageInt];
            _upgradeStatus = () =>
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("\n[upgraded stages:");
                for (int s = minStage; s < RenderBusWire.StageCount; s++)
                    sb.Append(' ').Append((RenderStage)s).Append('=').Append(hooked[s] ? "on" : "off");
                sb.Append("] ").Append(sched.Describe());
                return sb.ToString();
            };

            wire["upgradeMinStage"] = minStage;
            wire["upgradeRegisterPass"] = regUpgrade;
            wire["upgradeUnregisterPass"] = _unregisterUpgradePass;
            wire["upgradeUnregisterOwner"] = _unregisterUpgradeOwner;
            wire["upgradeIsStageHooked"] = _upgradeStageHooked;
            wire["upgradeStatus"] = _upgradeStatus;
            wire["upgradeComputeCb0Resync"] = true;

            // Keep v0.2.0 BeforeLighting wire keys populated if we upgraded stage 7 so later v0.2.0 clients share this scheduler.
            if (minStage <= (int)RenderStage.BeforeLighting)
            {
                Action<string, string, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>> regBl =
                    (id, owner, order, needs, maxFaults, rawCb) =>
                        regUpgrade(id, owner, (int)RenderStage.BeforeLighting, order, needs, maxFaults, rawCb);
                Func<string, bool> unregBlPass = id => sched.Unregister(id);
                Action<string> unregBlOwner = owner => sched.UnregisterOwner(owner);
                Func<bool> blHooked = () => hooked[(int)RenderStage.BeforeLighting];
                Func<string> blStatus = () => "\n[upgraded BeforeLighting=" + (hooked[(int)RenderStage.BeforeLighting] ? "on" : "off") + "] " + sched.Describe();

                wire["registerBeforeLighting"] = regBl;
                wire["unregisterBeforeLightingPass"] = unregBlPass;
                wire["unregisterBeforeLightingOwner"] = unregBlOwner;
                wire["beforeLightingHooked"] = blHooked;
                wire["beforeLightingStatus"] = blStatus;
            }
            return true;
        }

#if !RENDERBUS_NO_GAME
        sealed class UpgradeStageOps : PassScheduler.IStageOps
        {
            readonly Render11Handles _h;
            public UpgradeStageOps(Render11Handles h) { _h = h; }
            public object BorrowSceneCopy(object rc, object lbuffer, string tag) { return _h != null ? _h.BorrowSceneCopy(rc, lbuffer, tag) : null; }
            public object BorrowDepthCopy(object rc, object depthStencil, string tag) { return _h != null ? _h.BorrowDepthCopy(rc, depthStencil, tag) : null; }
            public void ReleaseBorrowed(object borrowed) { if (_h != null) _h.ReleaseBorrowed(borrowed); }
            public void UnbindDepthFromStages(object rc, object depthStencil) { if (_h != null) _h.UnbindDepthFromStages(rc, depthStencil); }
            public void UnbindGBufferFromStages(object rc) { if (_h != null) _h.UnbindGBufferFromStages(rc, _h.GetGBufferMain()); }
            public void SetRtvNull(object rc) { if (_h != null) _h.SetRtvNull(rc); }
            public void RestoreCascadeCbOld(object rc) { if (_h != null) _h.RestoreCascadeCbOld(rc); }
            public void ResyncComputeFrameConstants(object rc, DxDeviceContext ctx) { if (_h != null) _h.ResyncComputeFrameConstants(rc, ctx); }
        }

        static UpgradeStageOps _upgradeOps;

        static void DispatchUpgrade(RenderStage stage, object rc, object payload, object fallbackLBuffer = null)
        {
            var sched = _upgradeScheduler;
            if (sched == null || !sched.HasSubscribers(stage)) return;
            var h = Handles;
            if (h == null) return;
            if (_upgradeOps == null) _upgradeOps = new UpgradeStageOps(h);
            RenderBusHost.DispatchGBufferStage(sched, h, _upgradeOps, stage, rc, payload, fallbackLBuffer);
        }

        static void UpgradedBeforeLightingPrefix(object __0, object __1)
        {
            DispatchUpgrade(RenderStage.BeforeLighting, __0, __1);
        }

        static void UpgradedAfterAtmospherePostfix(object __0)
        {
            DispatchUpgrade(RenderStage.AfterAtmosphere, __0, null);
        }

        static void UpgradedBeforeTransparentGlassPrefix(object __0)
        {
            DispatchUpgrade(RenderStage.BeforeTransparentGlass, __0, null);
        }

        static void UpgradedAfterTransparentPrefix(object __0)
        {
            if (_upgradeScheduler == null || !_upgradeScheduler.HasSubscribers(RenderStage.AfterTransparent)) return;
            var h = Handles;
            if (h != null) DispatchUpgrade(RenderStage.AfterTransparent, h.GetImmediateRC(), __0, __0);
        }
#endif

        internal static bool DispatchUpgradedStageForTests(
            RenderStage stage, object rc, DxDeviceContext ctx, object depth, object lbuffer, bool msaa, PassScheduler.IStageOps ops, object payload = null)
        {
            if (_upgradeScheduler == null) return false;
            _upgradeScheduler.Dispatch(stage, rc, ctx, payload, depth, lbuffer, msaa, ops);
            return true;
        }

        internal static bool DispatchUpgradedBeforeLightingForTests(
            object rc, DxDeviceContext ctx, object depth, object lbuffer, bool msaa, PassScheduler.IStageOps ops, object payload = null)
        {
            return DispatchUpgradedStageForTests(RenderStage.BeforeLighting, rc, ctx, depth, lbuffer, msaa, ops, payload);
        }

        internal static void ResetForTests()
        {
            DetachLocalHost();
            LegacyComputeResyncOverrideForTests = null;
            RenderBusHost.Active = null;
        }

        internal static void DetachLocalHost()
        {
            _attached = false;
            _isLocalHost = false;
            _hostAssembly = null;
            _wireStageCount = 0;
            BindExtensions(null);
            _localHandles = null;
            _reserveSlot = null;
            _unbindOwned = null;
            _registerPass = null;
            _unregisterPass = null;
            _registerShaderPatch = null;
            _unregisterShaderPatch = null;
            _unregisterOwner = null;
            _compileShader = null;
            _isStageHooked = null;
            _status = null;
            _getDevice = null;
            _isMsaa = null;
            _getFrameGen = null;
            _getFrameGenBoxed = null;
            _publishSharedResource = null;
            _revokeSharedResource = null;
            _tryAcquireSharedResource = null;
            _sharedResourceStatus = null;
            _registerBeforeLighting = null;
            _unregisterBeforeLightingPass = null;
            _unregisterBeforeLightingOwner = null;
            _beforeLightingHooked = null;
            _beforeLightingStatus = null;
            _upgradeMinStage = RenderBusWire.StageCount;
            _registerUpgradePass = null;
            _unregisterUpgradePass = null;
            _unregisterUpgradeOwner = null;
            _upgradeStageHooked = null;
            _upgradeStatus = null;
            _upgradeScheduler = null;
            _upgradeHooked = null;
            _upgradeLog = null;
        }

        // ------------------------------------------------------------------ Slots

        public static bool TryReserveSlot(string owner, SlotStage stage, SlotKind kind, int slot, string purpose, out string conflict, bool allowEngineSlot = false)
        {
            EnsureAttached();
            conflict = _reserveSlot(owner, (int)stage, (int)kind, slot, purpose, allowEngineSlot);
            return conflict == null;
        }

        /// <summary>Reserves a shader register slot and throws InvalidOperationException immediately on conflict.</summary>
        public static void ReserveSlot(string owner, SlotStage stage, SlotKind kind, int slot, string purpose, bool allowEngineSlot = false)
        {
            string conflict;
            if (!TryReserveSlot(owner, stage, kind, slot, purpose, out conflict, allowEngineSlot))
                throw new InvalidOperationException(conflict);
        }

        /// <summary>Clears ONLY the D3D11 slots reserved by <paramref name="owner"/> on <paramref name="ctx"/>.</summary>
        public static void UnbindOwned(string owner, DxDeviceContext ctx)
        {
            if (!_attached) return;
            _unbindOwned(owner, ctx);
        }

        // ------------------------------------------------------------------ Passes

        public static void RegisterPass(
            string id,
            string owner,
            RenderStage stage,
            int order,
            PassNeeds needs,
            Action<StageContext> callback,
            int maxFaults = 3)
        {
            EnsureAttached();
            if (callback == null) throw new ArgumentNullException("callback");
            Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action> rawCb =
                (rc, ctxObj, payload, depth, lbuf, msaa, getScene, getDepth, unbindDepth) =>
                {
                    var sc = new StageContext(stage, rc, ctxObj as DxDeviceContext, payload, depth, lbuf, msaa, getScene, getDepth, unbindDepth);
                    callback(sc);
                };
            int stageInt = (int)stage;
            if (stageInt == (int)RenderStage.BeforeLighting && _wireStageCount <= 7 && _registerBeforeLighting != null)
            {
                _registerBeforeLighting(id, owner, order, (int)needs, maxFaults, rawCb);
                return;
            }
            if (stageInt >= _upgradeMinStage && _registerUpgradePass != null)
            {
                _registerUpgradePass(id, owner, stageInt, order, (int)needs, maxFaults, rawCb);
                return;
            }
            _registerPass(id, owner, stageInt, order, (int)needs, maxFaults, rawCb);
        }

        public static bool UnregisterPass(string id)
        {
            if (!_attached) return false;
            bool removed = _unregisterPass(id);
            if (_unregisterBeforeLightingPass != null && _unregisterBeforeLightingPass(id)) removed = true;
            if (_unregisterUpgradePass != null && _unregisterUpgradePass(id)) removed = true;
            return removed;
        }

        // ------------------------------------------------------------------ Composable shader patches

        /// <summary>
        /// Registers a composable HLSL transform on the single MyShaderCompiler.Compile(5) prefix.
        /// targetRelPath is relative to Content/Shaders/ (e.g. "Lighting/Fog.hlsli", "Geometry/VertexTemplateBase.hlsli",
        /// "Transparent/Billboards.hlsl") or "*" to inspect every shader reached.
        /// </summary>
        public static void RegisterShaderPatch(
            string id,
            string owner,
            int order,
            ShaderStageFilter stages,
            string targetRelPath,
            Func<string, string, string> transform)
        {
            EnsureAttached();
            _registerShaderPatch(id, owner, order, (int)stages, targetRelPath, transform);
        }

        /// <summary>Null hash logs the original file digest. Never downgrade to an unguarded legacy registration.</summary>
        public static bool RegisterGuardedShaderPatch(string id, string owner, int order, ShaderStageFilter stages,
            string targetRelPath, Func<string, string, string> transform, string expectedSha256 = null,
            bool allowUnverifiedHashOverride = false)
        {
            if (_guarded == null) return false;
            _guarded(id, owner, order, (int)stages, targetRelPath, transform, expectedSha256, allowUnverifiedHashOverride);
            return true;
        }

        public static bool RegisterIncludeOverlay(string owner, string path, string source)
            => _include?.Invoke(owner, path, source) == true;

        public static bool TryOpenIncludeOverlay(string path, out string source)
        {
            source = _open?.Invoke(path);
            return source != null;
        }

        public static void RecordBreadcrumb(string owner, string stage, string label) => _record?.Invoke(owner, stage, label);
        public static string DumpTrace(int maxEntries = 64) => _dump?.Invoke(maxEntries) ?? "";

        public static bool RegisterLifetime(string owner, Action<int, int> onResolutionChanged, Action onDeviceEnd)
        {
            if (_lifetime == null) return false;
            _lifetime(owner, onResolutionChanged, onDeviceEnd);
            return true;
        }

        public static void SetConsumerDemand(string owner, string resourceKey, bool needed) => _demand?.Invoke(owner, resourceKey, needed);
        public static bool HasConsumerDemand(string resourceKey) => _needed?.Invoke(resourceKey) == true;
        public static bool ClaimUpscale(string owner) => _claim?.Invoke(owner) == true;
        public static void ReleaseUpscale(string owner) => _release?.Invoke(owner);
        public static void NotifyUpscaleComplete(object rc, object dest) => _notify?.Invoke(rc, dest);
        public static string GetUpscaleOwner() => _upscaleOwner?.Invoke();
        public static object TryGetAnomalyBuffer(string name) => _buffer?.Invoke(name);

        public static bool UnregisterShaderPatch(string id)
        {
            return _attached && _unregisterShaderPatch(id);
        }

        /// <summary>Compiles a standalone custom .hlsl file via VRage's safe Compile(11) path (no Debugger.Break).</summary>
        public static byte[] CompileShader(string filepath, object macros, ShaderStageFilter stage, string descriptor, out string error, bool invalidateCache = false)
        {
            EnsureAttached();
            var res = _compileShader(filepath, macros, (int)stage, descriptor, invalidateCache);
            error = res != null && res.Length > 1 ? res[1] as string : "compile returned empty result";
            return res != null && res.Length > 0 ? res[0] as byte[] : null;
        }

        // ------------------------------------------------------------------ Lifecycle & diagnostics

        public static void UnregisterOwner(string owner)
        {
            if (!_attached) return;
            _unregisterOwner(owner);
            if (_unregisterBeforeLightingOwner != null) _unregisterBeforeLightingOwner(owner);
            if (_unregisterUpgradeOwner != null) _unregisterUpgradeOwner(owner);
        }

        public static bool IsStageHooked(RenderStage stage)
        {
            if (!_attached) return false;
            int stageInt = (int)stage;
            if (stageInt < 0 || stageInt >= RenderBusWire.StageCount) return false;
            if (stageInt == (int)RenderStage.BeforeLighting && _wireStageCount <= 7 && _beforeLightingHooked != null)
                return _beforeLightingHooked();
            if (stageInt >= _upgradeMinStage && _upgradeStageHooked != null)
                return _upgradeStageHooked(stageInt);
            if (stageInt >= _wireStageCount)
                return false;
            return _isStageHooked(stageInt);
        }

        public static DxDevice GetDevice()
        {
            return _attached ? _getDevice() as DxDevice : null;
        }

        public static bool IsMsaa()
        {
            return _attached && _isMsaa();
        }

        public static string Status()
        {
            if (!_attached) return "RevRenderBus: not initialized";
            string s = _status();
            if (_wireStageCount <= 7 && _beforeLightingStatus != null)
                s += _beforeLightingStatus();
            if (_wireStageCount < RenderBusWire.StageCount && _upgradeStatus != null)
                s += _upgradeStatus();
            return s;
        }

        // ------------------------------------------------------------------ Shared resources (v0.3.2)

        /// <summary>Monotonic render-frame counter advanced by the host once per rendered frame (0 on a v0.3.1 host).</summary>
        public static long CurrentFrameGen
        {
            get
            {
                var f = _getFrameGen;
                return _attached && f != null ? f() : 0L;
            }
        }

        /// <summary>True when the attached host is v0.3.2+ and exposes the shared-resource wire keys.</summary>
        public static bool SupportsSharedResources
        {
            get
            {
                return _attached && _publishSharedResource != null && _revokeSharedResource != null && _tryAcquireSharedResource != null;
            }
        }

        /// <summary>
        /// Stamps bag[IdxFrameGen] with the host's current frame, reusing the same boxed snapshot within a frame.
        /// Returns false only when the host does not support shared resources or the bag is malformed;
        /// a foreign-owner rejection is reported in the bus log and is not observable here.
        /// </summary>
        public static bool PublishSharedResource(string owner, string key, object[] bag)
        {
            var publish = _publishSharedResource;
            if (!_attached || publish == null || bag == null || bag.Length < SharedResourceBag.Length) return false;
            var boxed = _getFrameGenBoxed;
            bag[SharedResourceBag.IdxFrameGen] = boxed != null ? boxed() : (object)CurrentFrameGen;
            publish(owner, key, bag);
            return true;
        }

        public static bool PublishSharedResourceWithGen(string owner, string key, object[] bag, long explicitFrameGen)
        {
            var publish = _publishSharedResource;
            if (!_attached || publish == null || bag == null || bag.Length < SharedResourceBag.Length) return false;
            bag[SharedResourceBag.IdxFrameGen] = explicitFrameGen;
            publish(owner, key, bag);
            return true;
        }

        public static bool RevokeSharedResource(string owner, string key)
        {
            var revoke = _revokeSharedResource;
            if (!_attached || revoke == null) return false;
            revoke(owner, key);
            return true;
        }

        /// <summary>Returns the live bag when published this frame or later (frameGen &gt;= minFrameGen) on the current device, else null.</summary>
        public static object[] TryAcquireSharedResource(string key, long minFrameGen)
        {
            var acquire = _tryAcquireSharedResource;
            return _attached && acquire != null ? acquire(key, minFrameGen) : null;
        }

        public static string SharedResourceStatus()
        {
            var status = _sharedResourceStatus;
            return _attached && status != null ? status() : "shared resources: unsupported by host";
        }

#if !RENDERBUS_NO_GAME
        /// <summary>Acquires <paramref name="key"/> and binds its SRV to PS slot <paramref name="slot"/>; bag is null on failure.</summary>
        public static bool TryBindSharedPixelSrv(DxDeviceContext ctx, int slot, string key, long minFrameGen, out object[] bag)
        {
            bag = TryAcquireSharedResource(key, minFrameGen);
            if (bag == null) return false;
            var srv = bag[SharedResourceBag.IdxSrvObject] as SharpDX.Direct3D11.ShaderResourceView;
            if (ctx == null || srv == null || srv.IsDisposed || srv.NativePointer == IntPtr.Zero)
            {
                bag = null;
                return false;
            }
            ctx.PixelShader.SetShaderResource(slot, srv);
            return true;
        }

        public static void UnbindPixelSrv(DxDeviceContext ctx, int slot)
        {
            if (ctx != null) ctx.PixelShader.SetShaderResource(slot, null);
        }
#endif

        static void EnsureAttached()
        {
            if (!_attached) throw new InvalidOperationException("RevRenderBus is not initialized; call RenderBus.Init(...) first.");
        }
    }
}
