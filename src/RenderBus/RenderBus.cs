using System;
using System.Collections.Generic;
using System.Reflection;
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
    /// Lightweight, Harmony-free client facade for Space Engineers 1 plugins consuming the
    /// standalone Rev RenderBus plugin (declared via Pulsar &lt;DependencyIds&gt;).
    /// Attaches strictly via AppDomain.CurrentDomain ("Rev.RenderBus/1") using pure BCL+SharpDX
    /// delegates; zero Harmony patches, zero file I/O.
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

        public static bool Ready { get { return _attached; } }
        public static bool IsHost { get { return _isLocalHost; } }
        public static string HostAssembly { get { return _hostAssembly; } }

        static Render11Handles _localHandles;
        public static Render11Handles Handles
        {
            get
            {
                if (_localHandles != null) return _localHandles;
#if !RENDERBUS_NO_GAME
                _localHandles = Render11Handles.Resolve(n => HarmonyLib.AccessTools.TypeByName(n));
#endif
                return _localHandles;
            }
        }

        /// <summary>
        /// Attaches to the standalone Rev RenderBus host in the AppDomain. If Rev RenderBus is already
        /// loaded by Pulsar but its IPlugin.Init has not yet executed, triggers its idempotent bootstrap
        /// method so init order is always deterministic.
        /// </summary>
        public static bool Init(string callerName, Action<string> log = null)
        {
            if (_attached) return true;
            lock (AppDomain.CurrentDomain)
            {
                if (_attached) return true;
                var existing = AppDomain.CurrentDomain.GetData(RenderBusWire.AppDomainKey) as Dictionary<string, object>;
                if (existing == null)
                {
                    TryBootstrapLoadedHost(callerName, log);
                    existing = AppDomain.CurrentDomain.GetData(RenderBusWire.AppDomainKey) as Dictionary<string, object>;
                }
                if (existing != null)
                {
                    AttachToWire(existing, false);
                    if (log != null) log("RevRenderBus: '" + callerName + "' attached to host (" + _hostAssembly + ")");
                    return _attached;
                }

                if (log != null) log("RevRenderBus: host not found in AppDomain — ensure 'Rev RenderBus' plugin is enabled in Pulsar.");
                return false;
            }
        }

        static void TryBootstrapLoadedHost(string callerName, Action<string> log)
        {
#if !RENDERBUS_NO_GAME
            try
            {
                var selfAsm = typeof(RenderBus).Assembly;
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    var asm = assemblies[i];
                    if (asm == null || ReferenceEquals(asm, selfAsm)) continue;
                    Type busType = null;
                    try { busType = asm.GetType("RevRenderBus.RenderBus", false); }
                    catch { continue; }
                    if (busType == null) continue;
                    // Only invoke a real host assembly (one that ships RevRenderBus.RenderBusHost).
                    Type hostType = null;
                    try { hostType = asm.GetType("RevRenderBus.RenderBusHost", false); }
                    catch { }
                    if (hostType == null) continue;

                    MethodInfo m = busType.GetMethod("EnsureHostInstalled", BindingFlags.Public | BindingFlags.Static,
                        null, new Type[] { typeof(string), typeof(Action<string>) }, null)
                        ?? busType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static,
                        null, new Type[] { typeof(string), typeof(Action<string>) }, null);
                    if (m != null)
                    {
                        m.Invoke(null, new object[] { callerName, log });
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                if (log != null) log("RevRenderBus: host bootstrap probe failed: " + ex.Message);
            }
#endif
        }

        internal static bool AttachToWire(Dictionary<string, object> wire, bool isLocalHost)
        {
            if (wire == null) return false;
            object verObj;
            if (!wire.TryGetValue("version", out verObj) || !(verObj is int) || (int)verObj != RenderBusWire.Version)
                return false;

            _hostAssembly = wire.ContainsKey("hostAssembly") ? wire["hostAssembly"] as string : "unknown";
            object scObj;
            _wireStageCount = wire.TryGetValue("stageCount", out scObj) && scObj is int ? (int)scObj : RenderBusWire.StageCount;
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

            object sharedObj;
            _getFrameGen = wire.TryGetValue("getFrameGen", out sharedObj) ? sharedObj as Func<long> : null;
            _getFrameGenBoxed = wire.TryGetValue("getFrameGenBoxed", out sharedObj) ? sharedObj as Func<object> : null;
            _publishSharedResource = wire.TryGetValue("publishSharedResource", out sharedObj) ? sharedObj as Action<string, string, object[]> : null;
            _revokeSharedResource = wire.TryGetValue("revokeSharedResource", out sharedObj) ? sharedObj as Action<string, string> : null;
            _tryAcquireSharedResource = wire.TryGetValue("tryAcquireSharedResource", out sharedObj) ? sharedObj as Func<string, long, object[]> : null;
            _sharedResourceStatus = wire.TryGetValue("sharedResourceStatus", out sharedObj) ? sharedObj as Func<string> : null;

            _isLocalHost = isLocalHost;
            _attached = true;
            return true;
        }

        internal static void DetachLocalFacade()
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
        }

        internal static void ResetForTests() => DetachLocalFacade();

        // ------------------------------------------------------------------ Slots

        public static bool TryReserveSlot(string owner, SlotStage stage, SlotKind kind, int slot, string purpose, out string conflict, bool allowEngineSlot = false)
        {
            EnsureAttached();
            conflict = _reserveSlot(owner, (int)stage, (int)kind, slot, purpose, allowEngineSlot);
            return conflict == null;
        }

        public static void ReserveSlot(string owner, SlotStage stage, SlotKind kind, int slot, string purpose, bool allowEngineSlot = false)
        {
            string conflict;
            if (!TryReserveSlot(owner, stage, kind, slot, purpose, out conflict, allowEngineSlot))
                throw new InvalidOperationException(conflict);
        }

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
            _registerPass(id, owner, (int)stage, order, (int)needs, maxFaults, rawCb);
        }

        public static bool UnregisterPass(string id) => _attached && _unregisterPass(id);

        // ------------------------------------------------------------------ Composable shader patches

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

        public static bool UnregisterShaderPatch(string id) => _attached && _unregisterShaderPatch(id);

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
        }

        public static bool IsStageHooked(RenderStage stage)
        {
            if (!_attached) return false;
            int stageInt = (int)stage;
            if (stageInt < 0 || stageInt >= RenderBusWire.StageCount || stageInt >= _wireStageCount) return false;
            return _isStageHooked(stageInt);
        }

        public static DxDevice GetDevice() => _attached ? _getDevice() as DxDevice : null;
        public static bool IsMsaa() => _attached && _isMsaa();
        public static string Status() => _attached ? _status() : "RevRenderBus: not initialized";

        // ------------------------------------------------------------------ Shared resources

        public static long CurrentFrameGen
        {
            get
            {
                var f = _getFrameGen;
                return _attached && f != null ? f() : 0L;
            }
        }

        public static bool SupportsSharedResources
        {
            get
            {
                return _attached && _publishSharedResource != null && _revokeSharedResource != null && _tryAcquireSharedResource != null;
            }
        }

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
