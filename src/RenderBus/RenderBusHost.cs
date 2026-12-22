using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
#if !RENDERBUS_NO_GAME
using HarmonyLib;
using VRage.Utils;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#else
using DxDeviceContext = System.Object;
#endif

namespace RevRenderBus
{
    /// <summary>
    /// Singleton host that owns the single set of Harmony patches on VRage.Render11 and publishes
    /// the BCL+SharpDX wire dictionary to AppDomain.CurrentDomain ("Rev.RenderBus/1").
    /// </summary>
    internal sealed class RenderBusHost : PassScheduler.IStageOps
    {
        const string HarmonyId = "rev.renderengine.embedded.renderbus";
        const BindingFlags SN = BindingFlags.Static | BindingFlags.NonPublic;

        internal static volatile RenderBusHost Active;

#if !RENDERBUS_NO_GAME
        Harmony _harmony;
        Dictionary<string, object> _publishedWire;
#endif

        internal readonly Render11Handles Handles;
        internal readonly SlotRegistry Slots;
        internal readonly ShaderPatcher Patcher;
        internal readonly PassScheduler Scheduler;
        internal readonly bool[] StageHooked = new bool[RenderBusWire.StageCount];
        internal bool CompilerHooked = false;
        internal string Fault = null;
        internal readonly SharedResourceRegistry SharedResources;

        // Monotonic render-frame counter: advanced once per rendered frame (AfterTransparent, or BeforeLighting of the
        // next frame if AfterTransparent never ran). Only publishers using the object[] wire need a box.
        long _frameGen = 1;
        object _boxedFrameGen = (object)1L;
        readonly object _frameStampLock = new object();
        int _frameEnteredLighting;

        /// <summary>Test seam replacing the native ID3D11Device pointer used to validate shared-resource acquires.</summary>
        internal Func<IntPtr> DevicePtrOverrideForTests { get; set; }

        readonly Action<string> _log;
        readonly string _logFile;
        readonly object _logLock = new object();

        static Type FindLoadedType(string name)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var type = assembly.GetType(name, false);
                    if (type != null) return type;
                }
                catch (Exception) { /* A partially loaded optional plugin must not prevent startup. */ }
            }
            return null;
        }

        internal void RegisterLifetime(string owner, Action<int, int> onResolutionChanged, Action onDeviceEnd)
            => _owners.RegisterLifetime(owner, onResolutionChanged, onDeviceEnd);

        internal void ResolutionChanged()
        {
            try { Handles?.WithViewportResolution?.Invoke(_resize); }
            catch (Exception ex) { Log("Viewport callback failed: " + ex.Message); }
        }

        internal void DeviceEnding()
        {
            try
            {
                Log(_trace.DumpTrace(64));
                _owners.Dispatch(true, 0, 0);
            }
            catch (Exception ex) { Log("Device teardown failed: " + ex.Message); }
        }

        readonly RenderTrace _trace;
        readonly OwnerRegistry _owners;
        readonly UpscaleHandshake _upscale;
        readonly AnomalyInteropBridge _bridge;
        readonly Action<int, int> _resize;

        internal RenderBusHost(Render11Handles handles, string workFolder, Action<string> extraLog, Func<string, Type> lookup = null)
        {
            Handles = handles;
            _log = extraLog;
            if (!string.IsNullOrEmpty(workFolder))
            {
                try
                {
                    Directory.CreateDirectory(workFolder);
                    _logFile = Path.Combine(workFolder, "RevRenderBus.log");
                    File.WriteAllText(_logFile, "");
                }
                catch { _logFile = null; }
            }
            string shaderDir = string.IsNullOrEmpty(workFolder)
                ? Path.Combine(Path.GetTempPath(), "RevRenderBus", "Shaders")
                : Path.Combine(workFolder, "Shaders");

            Slots = new SlotRegistry(Log);
            _bridge = new AnomalyInteropBridge(lookup ?? FindLoadedType, Log);
            _owners = new OwnerRegistry(_bridge, Log);
            _upscale = new UpscaleHandshake(_bridge, Log);
            _trace = new RenderTrace(() => CurrentFrameGen);
            _resize = (width, height) => _owners.Dispatch(false, width, height);
            Patcher = new ShaderPatcher(shaderDir, Log, _bridge);
            Scheduler = new PassScheduler(Log, _trace);
            SharedResources = new SharedResourceRegistry(Log);
        }

        internal long CurrentFrameGen { get { return Volatile.Read(ref _frameGen); } }
        internal object CurrentFrameGenBoxed
        {
            get
            {
                var cached = Volatile.Read(ref _boxedFrameGen);
                if ((long)cached == CurrentFrameGen) return cached;

                lock (_frameStampLock)
                {
                    long current = CurrentFrameGen;
                    if ((long)_boxedFrameGen != current)
                        Volatile.Write(ref _boxedFrameGen, (object)current);
                    return _boxedFrameGen;
                }
            }
        }

        internal long AdvanceFrameGen() => Interlocked.Increment(ref _frameGen);

        /// <summary>
        /// Called at the top of every BeforeLighting hook (before the subscriber early-return). If the previous frame never
        /// reached AfterTransparent, that frame is closed here so the counter still advances exactly once per frame.
        /// </summary>
        internal void NoteBeforeLighting()
        {
            if (Interlocked.Exchange(ref _frameEnteredLighting, 1) != 0) AdvanceFrameGen();
        }

        /// <summary>Called from a finally block in the AfterTransparent hook, whether or not it has subscribers.</summary>
        internal void NoteAfterTransparent()
        {
            Interlocked.Exchange(ref _frameEnteredLighting, 0);
            AdvanceFrameGen();
        }

        internal IntPtr GetCurrentDevicePtr()
        {
            var overrideFn = DevicePtrOverrideForTests;
            if (overrideFn != null) return overrideFn();
            return Handles != null ? Handles.GetDeviceNativePointer() : IntPtr.Zero;
        }

        /// <summary>Reserves the Wave 4 shared transport registers (PS t100..t102, PS s13) under RevRenderBus.Shared.</summary>
        internal void ReserveSharedTransportSlots()
        {
            string o = SharedResourceKeys.SharedOwner;
            Slots.TryReserve(o, SlotStage.Pixel, SlotKind.Srv, SharedResourceKeys.SlotSkyCloudOcta, "SkyCloudOcta transport", false);
            Slots.TryReserve(o, SlotStage.Pixel, SlotKind.Srv, SharedResourceKeys.SlotOpaqueDepthPyramid, "OpaqueDepthPyramid transport", false);
            Slots.TryReserve(o, SlotStage.Pixel, SlotKind.Srv, SharedResourceKeys.SlotCloudShadowCascade, "CloudShadowCascade transport", false);
            Slots.TryReserve(o, SlotStage.Pixel, SlotKind.Sampler, SharedResourceKeys.SlotSharedClampSampler, "shared clamp sampler", false);
        }

        internal void Log(string msg)
        {
            if (_log != null) { try { _log(msg); } catch { } }
#if !RENDERBUS_NO_GAME
            try { MyLog.Default.WriteLineAndConsole("[RevRenderBus] " + msg); } catch { }
#endif
            if (_logFile != null)
            {
                lock (_logLock)
                {
                    try { File.AppendAllText(_logFile, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine); }
                    catch { }
                }
            }
        }

#if !RENDERBUS_NO_GAME
        internal static RenderBusHost CreateAndInstall(Action<string> extraLog)
        {
            string folder = Path.Combine(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers"),
                "RevRenderBus");
            var handles = Render11Handles.Resolve(n => AccessTools.TypeByName(n));
            var host = new RenderBusHost(handles, folder, extraLog);

            if (!handles.CoreReady)
            {
                host.Fault = "missing VRage.Render11 core members: " + string.Join(", ", handles.MissingCore.ToArray());
                host.Log("OFF -- " + host.Fault);
                return host;
            }

            host.ReserveSharedTransportSlots();
            handles.CompileComputeResyncDelegates();

            var harmony = host._harmony = new Harmony(HarmonyId);
            Active = host;

            host.TryPatch(harmony, handles.CreateScreenResources, null, "ResolutionPostfix", "CreateScreenResources");
            host.TryPatch(harmony, handles.OnDeviceReset, null, "ResolutionPostfix", "OnDeviceReset");
            host.TryPatch(harmony, handles.OnDeviceEnd, "DeviceEndPrefix", null, "OnDeviceEnd");
            host.CompilerHooked = host.TryPatch(harmony, handles.Compile5, "CompilePrefix", null, "MyShaderCompiler.Compile(5)");
            host.StageHooked[(int)RenderStage.RenderThreadTick] = host.TryPatch(harmony, handles.ProcessMessageInternal, "ProcessMessagePrefix", null, "RenderThreadTick");
            host.StageHooked[(int)RenderStage.MeshPassBegin] = host.TryPatch(harmony, handles.RenderingPassBegin, null, "MeshPassBeginPostfix", "MeshPassBegin");

            bool atmoHook = host.TryPatch(harmony, handles.AtmosphereRenderGBuffer, "BeforeAtmospherePrefix", "AfterAtmospherePostfix", "Atmosphere");
            host.StageHooked[(int)RenderStage.BeforeAtmosphere] = atmoHook;
            host.StageHooked[(int)RenderStage.AfterAtmosphere] = atmoHook;

            bool bbHook = host.TryPatch(harmony, handles.BillboardRenderStandard, "BeforeBillboardsPrefix", "AfterBillboardsPostfix", "Billboards");
            host.StageHooked[(int)RenderStage.BeforeBillboards] = bbHook;
            host.StageHooked[(int)RenderStage.AfterBillboards] = bbHook;

            bool tpHook = host.TryPatch(harmony, handles.TransparentProxyRecord, "TransparentProxyPrefix", "TransparentProxyPostfix", "TransparentProxyRecord");
            host.StageHooked[(int)RenderStage.TransparentProxyRecord] = tpHook;
            host.StageHooked[(int)RenderStage.TransparentProxyAfter] = tpHook;

            host.StageHooked[(int)RenderStage.BeforeLighting] = host.TryPatch(harmony, handles.LightsRenderingRender, "BeforeLightingPrefix", null, "BeforeLighting");

            bool glassModelHook = host.TryPatch(harmony, handles.TransparentModelRendererRender, "BeforeTransparentGlassPrefix", null, "BeforeTransparentGlass.Model");
            bool glassInstHook = host.TryPatch(harmony, handles.GeometryRendererRenderTransparent, "BeforeTransparentGlassPrefix", null, "BeforeTransparentGlass.Instanced");
            host.StageHooked[(int)RenderStage.BeforeTransparentGlass] = glassModelHook || glassInstHook;

            host.StageHooked[(int)RenderStage.AfterTransparent] = host.TryPatch(harmony, handles.ToneMappingRun, "AfterTransparentPrefix", null, "AfterTransparent");

            host.Log("installed (host assembly=" + typeof(RenderBusHost).Assembly.GetName().Name + ", compiler=" + host.CompilerHooked
                + ", optionalMissing=" + handles.MissingOptional.Count + ")");
            return host;
        }

        internal Dictionary<string, object> PublishWire()
        {
            _publishedWire = BuildWire();
            AppDomain.CurrentDomain.SetData(RenderBusWire.AppDomainKey, _publishedWire);
            return _publishedWire;
        }

        internal void Dispose()
        {
            // Serialize against Init in other plugin assemblies as well as this facade.
            lock (AppDomain.CurrentDomain)
            {
                if (_harmony == null) return;
                bool wasActive = ReferenceEquals(Active, this);
                if (wasActive) Active = null;
                try
                {
                    _harmony.UnpatchAll(HarmonyId);
                }
                finally
                {
                    _harmony = null;
                    if (_publishedWire != null && ReferenceEquals(AppDomain.CurrentDomain.GetData(RenderBusWire.AppDomainKey), _publishedWire))
                        AppDomain.CurrentDomain.SetData(RenderBusWire.AppDomainKey, null);
                    _publishedWire = null;
                    if (wasActive) RenderBus.DetachLocalHost();
                }
            }
        }

        bool TryPatch(Harmony h, MethodInfo target, string prefixName, string postfixName, string label)
        {
            return PatchTarget(h, typeof(RenderBusHost), target, prefixName, postfixName, label, Log);
        }

        internal static bool PatchTarget(
            Harmony h,
            Type patchType,
            MethodInfo target,
            string prefixName,
            string postfixName,
            string label,
            Action<string> log)
        {
            if (target == null)
            {
                if (log != null) log("stage '" + label + "' unavailable (target method not resolved)");
                return false;
            }
            try
            {
                var pre = prefixName != null ? new HarmonyMethod(patchType.GetMethod(prefixName, SN)) : null;
                var post = postfixName != null ? new HarmonyMethod(patchType.GetMethod(postfixName, SN)) : null;
                h.Patch(target, prefix: pre, postfix: post);
                var info = Harmony.GetPatchInfo(target);
                bool ok = info != null
                    && (prefixName == null || info.Prefixes.Count > 0)
                    && (postfixName == null || info.Postfixes.Count > 0);
                if (!ok && log != null) log("stage '" + label + "' patch did not attach");
                return ok;
            }
            catch (Exception ex)
            {
                if (log != null) log("stage '" + label + "' patch FAILED: " + ex.Message);
                return false;
            }
        }

        internal static void DispatchGBufferStage(
            PassScheduler sched,
            Render11Handles handles,
            PassScheduler.IStageOps ops,
            RenderStage stage,
            object rc,
            object payload,
            object fallbackLBuffer = null)
        {
            if (sched == null || handles == null || !sched.HasSubscribers(stage)) return;
            object gb = handles.GetGBufferMain();
            object depth = handles.GetLiveDepth(gb);
            object lbuffer = handles.GetLiveLBuffer(gb) ?? fallbackLBuffer;
            var ctx = handles.GetDeviceContext(rc);
            sched.Dispatch(stage, rc, ctx, payload, depth, lbuffer, handles.IsMsaa(), ops);
        }

        // ------------------------------------------------------------------ Harmony entry points

        static void ResolutionPostfix() => Active?.ResolutionChanged();
        static void DeviceEndPrefix() => Active?.DeviceEnding();

        static bool CompilePrefix(string filepath, object macros, object profile, string sourceDescriptor, bool invalidateCache, ref byte[] __result)
        {
            var host = Active;
            if (host == null || host.Fault != null) return true;
            byte[] bytes;
            try
            {
                if (!host.Patcher.TryIntercept(filepath, macros, profile, sourceDescriptor, invalidateCache,
                    host.Handles.Compile11Safe, out bytes)) return true;
                __result = bytes;
                return false;
            }
            catch (Exception ex) { host.Log("Shader interception yielded: " + ex.Message); }
            return true;
        }

        static void ProcessMessagePrefix(object __0)
        {
            var host = Active;
            if (host == null || !host.Scheduler.HasSubscribers(RenderStage.RenderThreadTick)) return;
            if (host.Handles != null && host.Handles.IsDeferringStateChanges()) return;
            host.Scheduler.Dispatch(RenderStage.RenderThreadTick, null, null, __0, null, null, false, host);
        }

        static void MeshPassBeginPostfix(object __instance)
        {
            var host = Active;
            if (host == null || !host.Scheduler.HasSubscribers(RenderStage.MeshPassBegin)) return;
            object rc = host.Handles.RenderingPassGetRC != null ? host.Handles.RenderingPassGetRC.Invoke(__instance, null) : null;
            var ctx = host.Handles.GetDeviceContext(rc);
            host.Scheduler.Dispatch(RenderStage.MeshPassBegin, rc, ctx, __instance, null, null, host.Handles.IsMsaa(), host);
        }

        void DispatchWithGBuffer(RenderStage stage, object rc, object payload, object fallbackLBuffer = null)
        {
            DispatchGBufferStage(Scheduler, Handles, this, stage, rc, payload, fallbackLBuffer);
        }

        static void BeforeAtmospherePrefix(object __0)
        {
            var host = Active;
            if (host == null || !host.Scheduler.HasSubscribers(RenderStage.BeforeAtmosphere)) return;
            host.DispatchWithGBuffer(RenderStage.BeforeAtmosphere, __0, null);
        }

        static void AfterAtmospherePostfix(object __0)
        {
            var host = Active;
            if (host == null || !host.Scheduler.HasSubscribers(RenderStage.AfterAtmosphere)) return;
            host.DispatchWithGBuffer(RenderStage.AfterAtmosphere, __0, null);
        }

        static void BeforeBillboardsPrefix(object __0, object __1)
        {
            var host = Active;
            if (host == null) return;
            if (!host.Scheduler.HasSubscribers(RenderStage.BeforeBillboards) && !host.Scheduler.HasSubscribers(RenderStage.AfterBillboards)) return;
            host.DispatchWithGBuffer(RenderStage.BeforeBillboards, __0, __1);
        }

        static void AfterBillboardsPostfix(object __0, object __1)
        {
            var host = Active;
            if (host == null) return;
            try
            {
                if (host.Scheduler.HasSubscribers(RenderStage.AfterBillboards))
                    host.DispatchWithGBuffer(RenderStage.AfterBillboards, __0, __1);
            }
            finally
            {
                host.Scheduler.EndBillboards(host);
            }
        }

        static void TransparentProxyPrefix(object __instance, object __0)
        {
            var host = Active;
            if (host == null || !host.Scheduler.HasSubscribers(RenderStage.TransparentProxyRecord)) return;
            object rc = host.Handles.RenderingPassGetRC != null ? host.Handles.RenderingPassGetRC.Invoke(__instance, null) : null;
            host.DispatchWithGBuffer(RenderStage.TransparentProxyRecord, rc, __0);
        }

        static void TransparentProxyPostfix(object __instance, object __0)
        {
            var host = Active;
            if (host == null || !host.Scheduler.HasSubscribers(RenderStage.TransparentProxyAfter)) return;
            object rc = host.Handles.RenderingPassGetRC != null ? host.Handles.RenderingPassGetRC.Invoke(__instance, null) : null;
            var ctx = host.Handles.GetDeviceContext(rc);
            host.Scheduler.Dispatch(RenderStage.TransparentProxyAfter, rc, ctx, __0, null, null, host.Handles.IsMsaa(), host);
        }

        static void BeforeLightingPrefix(object __0, object __1)
        {
            var host = Active;
            if (host == null) return;
            // Frame bookkeeping runs before the subscriber early-return so the counter advances even with no subscribers.
            host.NoteBeforeLighting();
            if (!host.Scheduler.HasSubscribers(RenderStage.BeforeLighting)) return;
            host.DispatchWithGBuffer(RenderStage.BeforeLighting, __0, __1);
        }

        static void BeforeTransparentGlassPrefix(object __0)
        {
            var host = Active;
            if (host == null || !host.Scheduler.HasSubscribers(RenderStage.BeforeTransparentGlass)) return;
            host.DispatchWithGBuffer(RenderStage.BeforeTransparentGlass, __0, null);
        }

        static void AfterTransparentPrefix(object __0)
        {
            var host = Active;
            if (host == null) return;
            try
            {
                if (host.Scheduler.HasSubscribers(RenderStage.AfterTransparent))
                {
                    object rc = host.Handles.GetImmediateRC();
                    host.DispatchWithGBuffer(RenderStage.AfterTransparent, rc, __0, __0);
                }
            }
            finally
            {
                host.NoteAfterTransparent();
            }
        }
#endif

        // ------------------------------------------------------------------ PassScheduler.IStageOps

        public object BorrowSceneCopy(object rc, object lbuffer, string tag)
        {
            return Handles != null ? Handles.BorrowSceneCopy(rc, lbuffer, tag) : null;
        }

        public object BorrowDepthCopy(object rc, object depthStencil, string tag)
        {
            return Handles != null ? Handles.BorrowDepthCopy(rc, depthStencil, tag) : null;
        }

        public void ReleaseBorrowed(object borrowed)
        {
            if (Handles != null) Handles.ReleaseBorrowed(borrowed);
        }

        public void UnbindDepthFromStages(object rc, object depthStencil)
        {
            if (Handles != null) Handles.UnbindDepthFromStages(rc, depthStencil);
        }

        public void UnbindGBufferFromStages(object rc)
        {
            if (Handles != null) Handles.UnbindGBufferFromStages(rc, Handles.GetGBufferMain());
        }

        public void SetRtvNull(object rc)
        {
            if (Handles != null) Handles.SetRtvNull(rc);
        }

        public void RestoreCascadeCbOld(object rc)
        {
            if (Handles != null) Handles.RestoreCascadeCbOld(rc);
        }

        public void ResyncComputeFrameConstants(object rc, DxDeviceContext ctx)
        {
            if (Handles != null) Handles.ResyncComputeFrameConstants(rc, ctx);
        }

        // ------------------------------------------------------------------ AppDomain wire contract

        /// <summary>
        /// Builds the cross-assembly wire dictionary using ONLY BCL and SharpDX types so two
        /// independently compiled Pulsar DLLs share one live host without type-identity clashes.
        /// </summary>
        internal Dictionary<string, object> BuildWire()
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            d["version"] = RenderBusWire.Version;
            d["stageCount"] = RenderBusWire.StageCount;
            d["hostAssembly"] = typeof(RenderBusHost).Assembly.GetName().Name;

            d["reserveSlot"] = (Func<string, int, int, int, string, bool, string>)((owner, stage, kind, slot, purpose, allowEngine) =>
                Slots.TryReserve(owner, (SlotStage)stage, (SlotKind)kind, slot, purpose, allowEngine));

            d["unbindOwned"] = (Action<string, object>)((owner, ctxObj) =>
                Slots.UnbindOwned(owner, ctxObj as DxDeviceContext));

            d["registerPass"] = (Action<string, string, int, int, int, int, Action<object, object, object, object, object, bool, Func<object>, Func<object>, Action>>)(
                (id, owner, stage, order, needs, maxFaults, rawCb) =>
                {
                    Scheduler.Register(id, owner, (RenderStage)stage, order, (PassNeeds)needs,
                        sc => rawCb(sc.RenderContext, sc.DeviceContext, sc.Payload, sc.DepthStencil, sc.LBuffer, sc.Msaa,
                            sc.GetSceneCopyDelegate, sc.GetDepthCopyDelegate, sc.UnbindDepthDelegate),
                        maxFaults);
                });

            d["unregisterPass"] = (Func<string, bool>)(id => Scheduler.Unregister(id));

            d["registerShaderPatch"] = (Action<string, string, int, int, string, Func<string, string, string>>)(
                (id, owner, order, stages, targetRelPath, transform) =>
                    Patcher.Register(id, owner, order, (ShaderStageFilter)stages, targetRelPath, transform));

            d["unregisterShaderPatch"] = (Func<string, bool>)(id => Patcher.Unregister(id));

            d["unregisterOwner"] = (Action<string>)(owner =>
            {
                int p = Scheduler.UnregisterOwner(owner);
                int sh = Patcher.UnregisterOwner(owner);
                int sl = Slots.ReleaseOwner(owner);
                int sr = SharedResources.RevokeOwner(owner);
                _owners.Remove(owner);
                _upscale.ReleaseUpscale(owner);
                Log("unregistered owner '" + owner + "' (passes=" + p + ", shaderPatches=" + sh + ", slots=" + sl + ", sharedResources=" + sr + ")");
            });

            d["compileShader"] = (Func<string, object, int, string, bool, object[]>)(
                (filepath, macros, stageInt, descriptor, invalidateCache) =>
                {
                    try
                    {
                        bool safe = HlslSafetyLinter.Check(File.ReadAllText(filepath), out var diagnostic);
                        if (diagnostic != null) Log("shader " + filepath + ": " + diagnostic);
                        if (!safe) return new object[] { null, diagnostic };
                    }
                    catch (Exception ex) { return new object[] { null, ex.Message }; }
                    if (Handles == null) return new object[] { null, "Render11Handles not available" };
                    string err;
                    object profile = Handles.ResolveProfile((ShaderStageFilter)stageInt);
                    byte[] bytes = Handles.Compile11Safe(filepath, macros, profile, descriptor, invalidateCache, out err);
                    return new object[] { bytes, err };
                });

            d["isStageHooked"] = (Func<int, bool>)(stageInt =>
                stageInt >= 0 && stageInt < StageHooked.Length && StageHooked[stageInt]);

            d["status"] = (Func<string>)(() => Status());
            d["getDevice"] = (Func<object>)(() => Handles != null ? (object)Handles.GetDevice() : null);
            d["isMsaa"] = (Func<bool>)(() => Handles != null && Handles.IsMsaa());

            // v0.3.2 additions (older facades ignore unknown keys)
            d["packageVersion"] = RenderBusWire.PackageVersion;
            d["getFrameGen"] = (Func<long>)(() => CurrentFrameGen);
            d["getFrameGenBoxed"] = (Func<object>)(() => CurrentFrameGenBoxed);
            d["publishSharedResource"] = (Action<string, string, object[]>)((owner, key, bag) => SharedResources.Publish(owner, key, bag));
            d["revokeSharedResource"] = (Action<string, string>)((owner, key) => SharedResources.Revoke(owner, key));
            d["tryAcquireSharedResource"] = (Func<string, long, object[]>)((key, minGen) => SharedResources.TryAcquire(key, minGen, GetCurrentDevicePtr()));
            d["sharedResourceStatus"] = (Func<string>)(() => SharedResources.Describe());

            // v0.3.3 additions: signals that this host's PassScheduler natively resyncs CS b0 FrameConstants.
            d["computeCb0Resync"] = true;
            d["registerGuardedShaderPatch"] = (Action<string, string, int, int, string, Func<string, string, string>, string, bool>)(
                (id, owner, order, stages, path, transform, hash, allow) =>
                    Patcher.Register(id, owner, order, (ShaderStageFilter)stages, path, transform, new KeenShaderGuard(hash, allow)));
            d["registerIncludeOverlay"] = (Func<string, string, string, bool>)Patcher.RegisterIncludeOverlay;
            d["tryOpenIncludeOverlay"] = (Func<string, string>)Patcher.TryOpenIncludeOverlay;
            d["recordBreadcrumb"] = (Action<string, string, string>)_trace.RecordBreadcrumb;
            d["dumpTrace"] = (Func<int, string>)_trace.DumpTrace;
            d["registerLifetime"] = (Action<string, Action<int, int>, Action>)RegisterLifetime;
            d["setConsumerDemand"] = (Action<string, string, bool>)_owners.SetConsumerDemand;
            d["hasConsumerDemand"] = (Func<string, bool>)_owners.HasConsumerDemand;
            d["claimUpscale"] = (Func<string, bool>)_upscale.ClaimUpscale;
            d["releaseUpscale"] = (Action<string>)_upscale.ReleaseUpscale;
            d["notifyUpscaleComplete"] = (Action<object, object>)_upscale.NotifyUpscaleComplete;
            d["getUpscaleOwner"] = (Func<string>)_upscale.GetUpscaleOwner;
            d["tryGetAnomalyBuffer"] = (Func<string, object>)_bridge.Active;
            return d;
        }

        internal string Status()
        {
            var sb = new StringBuilder();
            sb.Append("RevRenderBus v").Append(RenderBusWire.Version)
              .Append(" (host=").Append(typeof(RenderBusHost).Assembly.GetName().Name)
              .Append(", compiler=").Append(CompilerHooked ? "ok" : "OFF");
            if (Fault != null) sb.Append(", FAULT=").Append(Fault);
            sb.Append(")\nstages:");
            for (int s = 0; s < RenderBusWire.StageCount; s++)
                sb.Append(' ').Append((RenderStage)s).Append('=').Append(StageHooked[s] ? "on" : "off");
            sb.Append('\n').Append(Slots.Describe());
            sb.Append('\n').Append(SharedResources.Describe());
            sb.Append('\n').Append(Scheduler.Describe());
            sb.Append('\n').Append(Patcher.Describe());
            return sb.ToString();
        }
    }
}
