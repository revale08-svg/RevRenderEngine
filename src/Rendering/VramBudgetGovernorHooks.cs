using System;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;
using VRage;
using VRage.Collections;
using VRageRender;
using Device = SharpDX.Direct3D11.Device;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Reflection is confined to installation. Typed delegates avoid Invoke argument arrays and boxing on RT1.
    /// Tick and live collection belong on RT1, outside mesh batch Commit; other threads receive the last RT1 snapshot.
    /// </summary>
    public static class VramBudgetGovernorHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        const ulong MiB = 1024UL * 1024UL;
        const string WindowsType = "VRage.Platform.Windows.Render.MyWindowsRender";
        const string PlatformType = "VRage.Platform.Windows.Render.MyPlatformRender";
        static readonly object Gate = new object();
        static readonly MethodInfo PostfixMethod = typeof(VramBudgetGovernorHooks).GetMethod(nameof(BudgetsPostfix), All);
        static readonly MethodInfo AllocationPrefixMethod = typeof(VramBudgetGovernorHooks).GetMethod(nameof(AllocationPrefix), All);
        static Bindings _bindings;
        static Func<bool> _isEnabled;
        static Func<ActiveHorizonSliceCaps> _getCaps;
        static Action<string> _log;
        static volatile bool _installed;
        static volatile string _state = "off";
        static volatile string _lastFault;
        static ulong _baselineStreamingPool;
        static ulong _pendingVoxelPool;
        static bool _pendingRenderBudgets;
        static int _adapterOrdinal = -1;
        static bool _isNonArcIntel;
        static int _renderThreadId;
        static long _lastTick;
        static long _lastTrim;
        static bool _hasTrimmed;
        static VramPressureLevel _pressure;
        static VramTelemetrySnapshot _snapshot;
        static long _budgetOvercommitsFixed, _stagingShrinks, _stagingBytesReclaimed;
        static IdleWriter _meshWriter, _deviceWriter;
        static object _trackedMeshWriter;
        static object _trackedDeviceWriter;
        static long _meshAllocSeq;
        static long _deviceAllocSeq;

        delegate bool QueryUsage(int adapterOrdinal, out ulong localUsage, out ulong localBudget, out ulong nonLocalUsage, out ulong nonLocalBudget);
        delegate void SnapshotCollector(ref VramTelemetrySnapshot snapshot);

        struct IdleWriter
        {
            public object Writer;
            public long IdleSince;
            public long LastObservedSeq;
            public bool Idle;
        }

        sealed class Bindings
        {
            public Type WindowsRenderType, CircularWriterType;
            public MethodInfo UpdateBudgets, AllocateWriter;
            public Func<MyRenderDeviceSettings> DeviceSettings;
            public Func<MyAdapterInfo[]> Adapters;
            public Func<int, ulong, ulong> Budget;
            public QueryUsage Usage;
            public Func<object, int> AdapterOrdinal;
            public Func<object, ulong> GeneratedBudget, VoxelBudget, StreamingBudget;
            public Action<object, ulong, ulong, ulong> SetWindowsBudgets;
            public Func<ulong> LiveVoxelPool, LiveStreamingPool;
            public Action<ulong, ulong> SetLivePools;
            public Action<ulong> SetLiveStreamingPool;
            public Func<Device> Device;
            public Func<object> MeshBatch, DeviceBatch;
            public Func<object, object> WriteBuffer;
            public Func<object, bool> BatchOpen, BufferAlive;
            public Func<object, int> BufferSize, QueryCount;
            public Func<object, bool> UpdateWriter;
            public Action<object, int> Realloc;
            public SnapshotCollector Arrays, Tiles;
            public int DelegateCount;

            public T Compile<T>(Expression<T> expression) where T : Delegate
            {
                T result = expression.Compile();
                DelegateCount++;
                return result;
            }

            public Func<T> GetStatic<T>(Expression expression)
            {
                return Compile(Expression.Lambda<Func<T>>(Expression.Convert(expression, typeof(T))));
            }

            public Func<object, T> Get<T>(Type type, string name)
            {
                var obj = Expression.Parameter(typeof(object), "obj");
                return Compile(Expression.Lambda<Func<object, T>>(Expression.Convert(Member(Expression.Convert(obj, type), name), typeof(T)), obj));
            }
        }

        public static bool IsInstalled { get { return _installed; } }
        public static string StateSummary { get { return _state; } }
        public static string LastFault { get { return _lastFault; } }
        public static long BudgetOvercommitsFixed { get { return Interlocked.Read(ref _budgetOvercommitsFixed); } }
        public static long StagingShrinks { get { return Interlocked.Read(ref _stagingShrinks); } }
        public static long StagingBytesReclaimed { get { return Interlocked.Read(ref _stagingBytesReclaimed); } }

        public static void ResetFault()
        {
            lock (Gate)
            {
                _lastFault = null;
                _state = _installed ? "active" : "off";
            }
        }

        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            try
            {
                Bindings b = Resolve(typeLookup);
                return new Render11HookProbeReport { AllCoreTargetsFound = true, CompiledDelegateCount = b.DelegateCount,
                    ExpectedDelegateCount = b.DelegateCount, MissingSummary = "none" };
            }
            catch (Exception ex)
            {
                return new Render11HookProbeReport { AllCoreTargetsFound = false, CompiledDelegateCount = 0,
                    ExpectedDelegateCount = 0, MissingSummary = ex.GetBaseException().Message };
            }
        }

        public static bool Install(Harmony harmony, Func<bool> isEnabled, Func<ActiveHorizonSliceCaps> getCaps, Action<string> log)
        {
            lock (Gate)
            {
                if (harmony == null || isEnabled == null || getCaps == null || Sync.IsDedicated || MySandboxGame.IsDedicated) return false;
                if (_installed) return true;
                _log = log;
                _isEnabled = isEnabled;
                _getCaps = getCaps;
                try
                {
                    _bindings = Resolve(AccessTools.TypeByName);
                    harmony.Patch(_bindings.UpdateBudgets, postfix: new HarmonyMethod(PostfixMethod));
                    harmony.Patch(_bindings.AllocateWriter, prefix: new HarmonyMethod(AllocationPrefixMethod));
                    _installed = true;
                    _lastFault = null;
                    _state = "active";
                    // Init follows device creation. Do not wait for a resolution/quality change to fix the proxy pools.
                    ReapplyBudgetsNow();
                    return true;
                }
                catch (Exception ex)
                {
                    if (_bindings != null)
                    {
                        try { harmony.Unpatch(_bindings.UpdateBudgets, PostfixMethod); } catch { }
                        try { harmony.Unpatch(_bindings.AllocateWriter, AllocationPrefixMethod); } catch { }
                    }
                    _installed = false;
                    _bindings = null;
                    Fault("install: " + ex.GetBaseException().Message);
                    return false;
                }
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (Gate)
            {
                if (_bindings != null && harmony != null)
                {
                    try { harmony.Unpatch(_bindings.UpdateBudgets, PostfixMethod); } catch (Exception ex) { Fault("uninstall budgets: " + ex.Message); }
                    try { harmony.Unpatch(_bindings.AllocateWriter, AllocationPrefixMethod); } catch (Exception ex) { Fault("uninstall writer: " + ex.Message); }
                }
                if (_bindings != null && _baselineStreamingPool > 0 && _pressure != VramPressureLevel.Nominal)
                {
                    try
                    {
                        _bindings.SetLiveStreamingPool(_baselineStreamingPool);
                        MyRenderProxy.Settings.ResourceStreamingPool = _baselineStreamingPool;
                    }
                    catch { }
                }
                _installed = false;
                _bindings = null;
                _isEnabled = null;
                _getCaps = null;
                _log = null;
                _state = "off";
                _lastFault = null;
                _baselineStreamingPool = 0;
                _pendingVoxelPool = 0;
                _pendingRenderBudgets = false;
                _adapterOrdinal = -1;
                _isNonArcIntel = false;
                _renderThreadId = 0;
                _lastTick = _lastTrim = 0;
                _hasTrimmed = false;
                _pressure = VramPressureLevel.Nominal;
                _snapshot = default(VramTelemetrySnapshot);
                _meshWriter = _deviceWriter = default(IdleWriter);
                Volatile.Write(ref _trackedMeshWriter, null);
                Volatile.Write(ref _trackedDeviceWriter, null);
                Interlocked.Exchange(ref _meshAllocSeq, 0);
                Interlocked.Exchange(ref _deviceAllocSeq, 0);
                Interlocked.Exchange(ref _budgetOvercommitsFixed, 0);
                Interlocked.Exchange(ref _stagingShrinks, 0);
                Interlocked.Exchange(ref _stagingBytesReclaimed, 0);
            }
        }

        public static void ReapplyBudgetsNow()
        {
            lock (Gate)
            {
                try
                {
                    if (!ShouldRun()) return;
                    object render = MyVRage.Platform.Render;
                    MyRenderDeviceSettings settings = _bindings.DeviceSettings();
                    if (settings.BackBufferWidth <= 0 || settings.BackBufferHeight <= 0) return;
                    ApplyBudgets(render, settings);
                }
                catch (Exception ex) { Fault("reapply: " + ex.GetBaseException().Message); }
            }
        }

        [HarmonyPriority(Priority.Last)]
        static void BudgetsPostfix(object __instance, MyRenderDeviceSettings settings)
        {
            lock (Gate)
            {
                try
                {
                    if (ShouldRun()) ApplyBudgets(__instance, settings);
                }
                catch (Exception ex) { Fault("UpdateMemoryBudgets: " + ex.GetBaseException().Message); }
            }
        }

        // Lock-free hot-path allocation counter: avoids taking Gate on every CircularWriter.Alloc call.
        static void AllocationPrefix(object __instance)
        {
            if (!_installed || __instance == null) return;
            if (ReferenceEquals(__instance, Volatile.Read(ref _trackedMeshWriter)))
                Interlocked.Increment(ref _meshAllocSeq);
            else if (ReferenceEquals(__instance, Volatile.Read(ref _trackedDeviceWriter)))
                Interlocked.Increment(ref _deviceAllocSeq);
        }

        static bool ShouldRun()
        {
            return _installed && _bindings != null && !Sync.IsDedicated && !MySandboxGame.IsDedicated
                && _isEnabled != null && _isEnabled();
        }

        static void ApplyBudgets(object render, MyRenderDeviceSettings settings)
        {
            Bindings b = _bindings;
            if (render == null || !b.WindowsRenderType.IsInstanceOfType(render)) throw new InvalidOperationException("MyWindowsRender instance unavailable");
            int ordinal = b.AdapterOrdinal(render);
            // Initial CreateRenderDevice may leave m_adapterOrdinal at -1; m_settings is authoritative then.
            if (ordinal < 0 || ordinal != settings.AdapterOrdinal) ordinal = settings.AdapterOrdinal;
            MyAdapterInfo[] adapters = b.Adapters();
            if (ordinal < 0 || ordinal >= adapters.Length) throw new InvalidOperationException("Invalid render adapter ordinal");
            MyAdapterInfo adapter = adapters[ordinal];
            bool intel = adapter.VendorId == VendorIds.Intel && (adapter.DeviceName == null || adapter.DeviceName.IndexOf("Arc", StringComparison.Ordinal) < 0);
            ulong fallback = (ulong)((intel ? adapter.SVRAM : adapter.VRAM) * 0.9);
            ulong osBudget = b.Budget(ordinal, fallback);
            if (osBudget == 0) throw new InvalidOperationException("No usable OS/fallback video memory budget");
            ActiveHorizonSliceCaps caps = _getCaps();
            ulong cap = ActiveHorizonPolicyCore.EstimateVoxelPoolCapBytes(caps.CmSlices, caps.NgSlices, caps.ExtSlices,
                (int)MyRenderProxy.Settings.User.VoxelTextureQuality);
            VramBudgetPlan plan = ActiveHorizonPolicyCore.ComputeSafeMemoryBudgets(osBudget, MyVRage.Platform.System.GetTotalPhysicalMemory(),
                settings.BackBufferWidth, settings.BackBufferHeight, intel, ActiveHorizonPolicyCore.DefaultPluginReserveBytes, cap);
            ulong oldStreaming = b.StreamingBudget(render);
            ulong oldVoxel = b.VoxelBudget(render);
            ulong oldGenerated = b.GeneratedBudget(render);
            ulong proxyStreaming = MyRenderProxy.Settings.ResourceStreamingPool;
            ulong proxyVoxel = MyRenderProxy.Settings.VoxelTexturesStreamingPool;
            if (oldStreaming > plan.StreamingPoolBytes || oldVoxel > plan.VoxelPoolBytes
                || proxyStreaming > plan.StreamingPoolBytes || proxyVoxel > plan.VoxelPoolBytes)
                Interlocked.Increment(ref _budgetOvercommitsFixed);
            b.SetWindowsBudgets(render, plan.GeneratedTextureBytes, plan.VoxelPoolBytes, plan.StreamingPoolBytes);
            MyRenderProxy.Settings.VoxelTexturesStreamingPool = plan.VoxelPoolBytes;
            MyRenderProxy.Settings.ResourceStreamingPool = plan.StreamingPoolBytes;
            _baselineStreamingPool = plan.StreamingPoolBytes;
            _pendingVoxelPool = plan.VoxelPoolBytes;
            _adapterOrdinal = ordinal;
            _isNonArcIntel = intel;
            _pendingRenderBudgets = true;
            _pressure = VramPressureLevel.Nominal;
            _lastFault = null;
            _state = "active";
            if (_renderThreadId == Thread.CurrentThread.ManagedThreadId) ApplyPendingRenderBudgets();
            SafeLog("VRAM Keen streaming -> safe streaming: " + oldStreaming + " -> " + plan.StreamingPoolBytes
                + " bytes (delta=" + ((decimal)plan.StreamingPoolBytes - oldStreaming) + "); proxy=" + proxyStreaming
                + "; voxel=" + oldVoxel + " -> " + plan.VoxelPoolBytes + "; generated=" + oldGenerated + " -> " + plan.GeneratedTextureBytes
                + "; raw Keen comparison=" + plan.RawKeenStreamingPoolBytes);
        }

        static void ApplyPendingRenderBudgets()
        {
            if (!_pendingRenderBudgets) return;
            // Clear pending BEFORE calling so a transient throw cannot spam every 60 Hz frame.
            _pendingRenderBudgets = false;
            _bindings.SetLivePools(_pendingVoxelPool, _baselineStreamingPool);
        }

        /// <summary>RT1 only. No reflection, boxing, enumeration allocation or logging in the steady-state path.</summary>
        public static void OnRenderThreadTick()
        {
            if (!_installed || Sync.IsDedicated || MySandboxGame.IsDedicated) return;
            long now = Stopwatch.GetTimestamp();
            lock (Gate)
            {
                try
                {
                    _renderThreadId = Thread.CurrentThread.ManagedThreadId;
                    if (!ShouldRun())
                    {
                        if (_baselineStreamingPool > 0 && _pressure != VramPressureLevel.Nominal)
                        {
                            _bindings.SetLiveStreamingPool(_baselineStreamingPool);
                            MyRenderProxy.Settings.ResourceStreamingPool = _baselineStreamingPool;
                            _pressure = VramPressureLevel.Nominal;
                        }
                        _meshWriter = _deviceWriter = default(IdleWriter);
                        Volatile.Write(ref _trackedMeshWriter, null);
                        Volatile.Write(ref _trackedDeviceWriter, null);
                        return;
                    }
                    ApplyPendingRenderBudgets();
                    if (_lastTick != 0 && now - _lastTick < Stopwatch.Frequency) return;
                    _lastTick = now;
                    if (_baselineStreamingPool == 0) ReapplyBudgetsNow();
                    if (_baselineStreamingPool == 0 || _bindings.Device() == null) return;
                    RefreshUsage(ref _snapshot);
                    if (_snapshot.DxgiQueryOk && _snapshot.LocalBudgetBytes > 0)
                    {
                        ulong current = _bindings.LiveStreamingPool();
                        bool spillSensitive = !_isNonArcIntel && _snapshot.NonLocalBudgetBytes > 0;
                        VramGovernorDecision decision = ActiveHorizonPolicyCore.EvaluateDxgiPressure(_pressure,
                            _snapshot.LocalUsageBytes, _snapshot.LocalBudgetBytes, _snapshot.NonLocalUsageBytes,
                            _baselineStreamingPool, current, spillSensitive);
                        ulong target = decision.TargetStreamingPoolBytes;
                        ulong delta = target > current ? target - current : current - target;
                        if (delta > 32UL * MiB)
                        {
                            _bindings.SetLiveStreamingPool(target);
                            MyRenderProxy.Settings.ResourceStreamingPool = target;
                        }
                        bool enteringCritical = decision.ShouldTrimDevice && _pressure != VramPressureLevel.Critical;
                        _pressure = decision.Level;
                        if (enteringCritical && (!_hasTrimmed || (double)(now - _lastTrim) / Stopwatch.Frequency >= 15.0))
                        {
                            _lastTrim = now;
                            _hasTrimmed = true;
                            TrimDevice();
                        }
                    }
                    ShrinkIdleWriter(_bindings.MeshBatch(), ref _meshWriter, ref _trackedMeshWriter, ref _meshAllocSeq, now);
                    ShrinkIdleWriter(_bindings.DeviceBatch(), ref _deviceWriter, ref _trackedDeviceWriter, ref _deviceAllocSeq, now);
                    RefreshResources(ref _snapshot);
                }
                catch (Exception ex) { Fault("RT1: " + ex.GetBaseException().Message); }
            }
        }

        static void TrimDevice()
        {
            try
            {
                Device device = _bindings.Device();
                if (device == null || device.IsDisposed) return;
                using (var dxgi = device.QueryInterface<SharpDX.DXGI.Device3>()) dxgi.Trim();
            }
            catch (Exception ex) { Fault("DXGI Trim: " + ex.Message); }
        }

        static void ShrinkIdleWriter(object batch, ref IdleWriter idle, ref object trackedSlot, ref long allocSeq, long now)
        {
            Bindings b = _bindings;
            if (batch == null || b.BatchOpen(batch)) { idle = default(IdleWriter); Volatile.Write(ref trackedSlot, null); return; }
            object writer = b.WriteBuffer(batch);
            // Deprecated Windows uses BufferedWriter, not CircularWriter. Never treat it as a compatible layout.
            if (writer == null || !b.CircularWriterType.IsInstanceOfType(writer) || !b.BufferAlive(writer))
            { idle = default(IdleWriter); Volatile.Write(ref trackedSlot, null); return; }
            long seq = Interlocked.Read(ref allocSeq);
            if (!ReferenceEquals(writer, idle.Writer))
            {
                idle = new IdleWriter { Writer = writer, LastObservedSeq = seq };
                Volatile.Write(ref trackedSlot, writer);
            }
            if (seq != idle.LastObservedSeq)
            {
                idle.LastObservedSeq = seq;
                idle.Idle = false;
                return;
            }
            int size = b.BufferSize(writer);
            if (size <= ActiveHorizonPolicyCore.DefaultStagingShrinkMinBytes) { idle.Idle = false; return; }
            if (b.QueryCount(writer) != 0)
            {
                idle.Idle = false;
                // Completed queries otherwise remain queued forever when uploads stop; Update uses DoNotFlush.
                b.UpdateWriter(writer);
                return;
            }
            if (!idle.Idle) { idle.Idle = true; idle.IdleSince = now; return; }
            if ((double)(now - idle.IdleSince) / Stopwatch.Frequency < ActiveHorizonPolicyCore.DefaultStagingIdleSeconds) return;
            b.Realloc(writer, ActiveHorizonPolicyCore.DefaultStagingShrinkTargetBytes);
            idle.Idle = false;
            idle.LastObservedSeq = Interlocked.Read(ref allocSeq);
            Interlocked.Increment(ref _stagingShrinks);
            Interlocked.Add(ref _stagingBytesReclaimed, size - ActiveHorizonPolicyCore.DefaultStagingShrinkTargetBytes);
        }

        /// <summary>RT1 gets fresh engine values; other threads get the locked RT1 cache, never enumerate engine collections.</summary>
        public static void CollectLiveSnapshot(ref VramTelemetrySnapshot snap)
        {
            lock (Gate)
            {
                if (_installed && !Sync.IsDedicated && !MySandboxGame.IsDedicated && _renderThreadId == Thread.CurrentThread.ManagedThreadId)
                {
                    try { RefreshUsage(ref _snapshot); RefreshResources(ref _snapshot); }
                    catch (Exception ex) { Fault("snapshot: " + ex.GetBaseException().Message); }
                }
                // Preserve fields owned by the active-horizon/cloud/atmosphere/DDS workers.
                snap.DxgiQueryOk = _snapshot.DxgiQueryOk;
                snap.LocalUsageBytes = _snapshot.LocalUsageBytes;
                snap.LocalBudgetBytes = _snapshot.LocalBudgetBytes;
                snap.NonLocalUsageBytes = _snapshot.NonLocalUsageBytes;
                snap.NonLocalBudgetBytes = _snapshot.NonLocalBudgetBytes;
                snap.VoxelPoolBytes = _snapshot.VoxelPoolBytes;
                snap.StreamingPoolBytes = _snapshot.StreamingPoolBytes;
                snap.PressureLevel = _pressure;
                snap.BudgetOvercommitsFixed = BudgetOvercommitsFixed;
                snap.StagingShrinks = StagingShrinks;
                snap.StagingBytesReclaimed = StagingBytesReclaimed;
                snap.VoxelHighArrayBytes = _snapshot.VoxelHighArrayBytes;
                snap.VoxelLowArrayBytes = _snapshot.VoxelLowArrayBytes;
                snap.FoliageArrayBytes = _snapshot.FoliageArrayBytes;
                snap.OtherArrayBytes = _snapshot.OtherArrayBytes;
                snap.TotalFileArrays = _snapshot.TotalFileArrays;
                snap.LoadedTiles = _snapshot.LoadedTiles;
                snap.StreamedTiles = _snapshot.StreamedTiles;
                snap.TotalSwapsPerformed = _snapshot.TotalSwapsPerformed;
                snap.MaterialCapPatchRegistered = VoxelMaterialCapPatch.IsRegistered;
            }
        }

        static void RefreshUsage(ref VramTelemetrySnapshot snap)
        {
            snap.DxgiQueryOk = false;
            snap.LocalUsageBytes = snap.LocalBudgetBytes = snap.NonLocalUsageBytes = snap.NonLocalBudgetBytes = 0;
            if (_adapterOrdinal >= 0)
                snap.DxgiQueryOk = _bindings.Usage(_adapterOrdinal, out snap.LocalUsageBytes, out snap.LocalBudgetBytes,
                    out snap.NonLocalUsageBytes, out snap.NonLocalBudgetBytes);
        }

        static void RefreshResources(ref VramTelemetrySnapshot snap)
        {
            snap.VoxelPoolBytes = _bindings.LiveVoxelPool();
            snap.StreamingPoolBytes = _bindings.LiveStreamingPool();
            snap.VoxelHighArrayBytes = snap.VoxelLowArrayBytes = snap.FoliageArrayBytes = snap.OtherArrayBytes = 0;
            snap.TotalFileArrays = 0;
            _bindings.Arrays(ref snap);
            _bindings.Tiles(ref snap);
        }

        static Bindings Resolve(Func<string, Type> lookup)
        {
            if (lookup == null) throw new ArgumentNullException(nameof(lookup));
            var b = new Bindings();
            Type windows = RequireType(lookup, WindowsType);
            Type platform = RequireType(lookup, PlatformType);
            Type render = RequireType(lookup, "VRageRender.MyRender11");
            Type meshes = RequireType(lookup, "VRageRender.MyMeshes");
            Type managers = RequireType(lookup, "VRage.Render11.Common.MyManagers");
            Type writer = RequireType(lookup, "VRage.Render11.Resources.MyDeviceWriteBuffer+CircularWriter");
            b.WindowsRenderType = windows;
            b.CircularWriterType = writer;
            b.UpdateBudgets = RequireMethod(windows, "UpdateMemoryBudgets", false, typeof(void), typeof(MyRenderDeviceSettings));
            b.AllocateWriter = writer.GetMethod("Alloc", All, null, new[] { typeof(int) }, null);
            if (b.AllocateWriter == null || b.AllocateWriter.IsStatic || !b.AllocateWriter.ReturnType.IsGenericType
                || b.AllocateWriter.ReturnType.GetGenericTypeDefinition().FullName != "System.ValueTuple`4")
                throw new MissingMethodException(writer.FullName, "Alloc(int)");
            b.DeviceSettings = b.GetStatic<MyRenderDeviceSettings>(StaticMember(platform, "m_settings"));
            b.Adapters = b.Compile(Expression.Lambda<Func<MyAdapterInfo[]>>(Expression.Call(RequireMethod(platform, "GetAdaptersList", true, typeof(MyAdapterInfo[])))));
            var ordinal = Expression.Parameter(typeof(int), "ordinal");
            var fallback = Expression.Parameter(typeof(ulong), "fallback");
            b.Budget = b.Compile(Expression.Lambda<Func<int, ulong, ulong>>(Expression.Call(
                RequireMethod(platform, "GetVideoMemoryBudget", true, typeof(ulong), typeof(int), typeof(ulong)), ordinal, fallback), ordinal, fallback));
            Type u64ref = typeof(ulong).MakeByRefType();
            b.Usage = (QueryUsage)Delegate.CreateDelegate(typeof(QueryUsage), RequireMethod(platform, "TryGetVideoMemoryUsage", true,
                typeof(bool), typeof(int), u64ref, u64ref, u64ref, u64ref));
            b.DelegateCount++;
            b.AdapterOrdinal = b.Get<int>(windows, "m_adapterOrdinal");
            b.GeneratedBudget = b.Get<ulong>(windows, "m_generatedTexturesMemoryBudget");
            b.VoxelBudget = b.Get<ulong>(windows, "m_voxelTextureArraysMemoryBudget");
            b.StreamingBudget = b.Get<ulong>(windows, "m_streamedResourcesMemoryBudget");
            var instance = Expression.Parameter(typeof(object), "instance");
            var generated = Expression.Parameter(typeof(ulong), "generated");
            var voxel = Expression.Parameter(typeof(ulong), "voxel");
            var streaming = Expression.Parameter(typeof(ulong), "streaming");
            Expression win = Expression.Convert(instance, windows);
            b.SetWindowsBudgets = b.Compile(Expression.Lambda<Action<object, ulong, ulong, ulong>>(Expression.Block(
                Expression.Assign(Member(win, "m_generatedTexturesMemoryBudget"), generated),
                Expression.Assign(Member(win, "m_voxelTextureArraysMemoryBudget"), voxel),
                Expression.Assign(Member(win, "m_streamedResourcesMemoryBudget"), streaming), Expression.Empty()), instance, generated, voxel, streaming));
            Expression settings = StaticMember(render, "Settings");
            Expression voxelPool = Member(settings, "VoxelTexturesStreamingPool");
            Expression streamingPool = Member(settings, "ResourceStreamingPool");
            b.LiveVoxelPool = b.GetStatic<ulong>(voxelPool);
            b.LiveStreamingPool = b.GetStatic<ulong>(streamingPool);
            b.SetLivePools = b.Compile(Expression.Lambda<Action<ulong, ulong>>(Expression.Block(
                Expression.Assign(voxelPool, voxel), Expression.Assign(streamingPool, streaming), Expression.Empty()), voxel, streaming));
            b.SetLiveStreamingPool = b.Compile(Expression.Lambda<Action<ulong>>(Expression.Block(
                Expression.Assign(streamingPool, streaming), Expression.Empty()), streaming));
            b.Device = b.GetStatic<Device>(StaticMember(render, "DeviceInstance"));
            Expression meshBatch = StaticMember(meshes, "m_meshUpdateBatch");
            Expression deviceBatch = StaticMember(meshes, "m_deviceUpdateBatchCache");
            if (meshBatch.Type != deviceBatch.Type) throw new InvalidOperationException("Mesh batch types differ");
            b.MeshBatch = b.GetStatic<object>(meshBatch);
            b.DeviceBatch = b.GetStatic<object>(deviceBatch);
            b.WriteBuffer = b.Get<object>(meshBatch.Type, "m_writeBuffer");
            b.BatchOpen = b.Get<bool>(meshBatch.Type, "m_isOpen");
            b.BufferSize = b.Get<int>(writer, "bufferSize");
            Expression circular = Expression.Convert(instance, writer);
            b.BufferAlive = b.Compile(Expression.Lambda<Func<object, bool>>(Expression.NotEqual(
                Member(circular, "m_buffer"), Expression.Constant(null, Member(circular, "m_buffer").Type)), instance));
            b.QueryCount = b.Compile(Expression.Lambda<Func<object, int>>(Member(Member(circular, "m_queries"), "Count"), instance));
            b.UpdateWriter = b.Compile(Expression.Lambda<Func<object, bool>>(Expression.Call(circular,
                RequireMethod(writer, "Update", false, typeof(bool))), instance));
            var size = Expression.Parameter(typeof(int), "size");
            b.Realloc = b.Compile(Expression.Lambda<Action<object, int>>(Expression.Call(circular,
                RequireMethod(writer, "ReallocBuffer", false, typeof(void), typeof(int)), size), instance, size));
            Expression arrayPool = Member(StaticMember(managers, "FileArrayTextures"), "m_fileTextureArrays");
            Type arrayType = arrayPool.Type.GetGenericArguments()[0];
            MethodInfo collect = typeof(VramBudgetGovernorHooks).GetMethod(nameof(BuildArrayCollector), All).MakeGenericMethod(arrayType);
            b.Arrays = (SnapshotCollector)collect.Invoke(null, new object[] { b, arrayPool });
            b.DelegateCount++;
            Expression statistics = Member(StaticMember(managers, "Textures"), "Statistics");
            var snap = Expression.Parameter(typeof(VramTelemetrySnapshot).MakeByRefType(), "snap");
            b.Tiles = b.Compile(Expression.Lambda<SnapshotCollector>(Expression.Block(
                Expression.Assign(Expression.Field(snap, nameof(VramTelemetrySnapshot.LoadedTiles)), Member(statistics, "LoadedTiles")),
                Expression.Assign(Expression.Field(snap, nameof(VramTelemetrySnapshot.StreamedTiles)), Member(statistics, "StreamedTiles")),
                Expression.Assign(Expression.Field(snap, nameof(VramTelemetrySnapshot.TotalSwapsPerformed)), Member(statistics, "TotalSwapsPerformed")),
                Expression.Empty()), snap));
            return b;
        }

        static SnapshotCollector BuildArrayCollector<T>(Bindings b, Expression pool) where T : class
        {
            Func<HashSetReader<T>> active = b.GetStatic<HashSetReader<T>>(Member(pool, "Active"));
            var item = Expression.Parameter(typeof(T), "item");
            Func<T, string> name = b.Compile(Expression.Lambda<Func<T, string>>(Member(item, "Name"), item));
            Func<T, long> bytes = b.Compile(Expression.Lambda<Func<T, long>>(Member(item, "ByteSize"), item));
            // Concrete HashSetReader/HashSet enumerator: no IEnumerable conversion or boxed enumerator.
            return delegate(ref VramTelemetrySnapshot snap)
            {
                foreach (T texture in active())
                {
                    if (texture == null) continue;
                    string resourceName = name(texture) ?? string.Empty;
                    long byteSize = bytes(texture);
                    snap.TotalFileArrays++;
                    if (resourceName.IndexOf("FileArrayTextureVoxelCM", StringComparison.Ordinal) >= 0
                        || resourceName.IndexOf("FileArrayTextureVoxelNG", StringComparison.Ordinal) >= 0
                        || resourceName.IndexOf("FileArrayTextureVoxelExt", StringComparison.Ordinal) >= 0)
                    {
                        if (resourceName.IndexOf("Low", StringComparison.Ordinal) >= 0) snap.VoxelLowArrayBytes += byteSize;
                        else snap.VoxelHighArrayBytes += byteSize;
                    }
                    else if (resourceName.IndexOf("Foliage", StringComparison.OrdinalIgnoreCase) >= 0) snap.FoliageArrayBytes += byteSize;
                    else snap.OtherArrayBytes += byteSize;
                }
            };
        }

        static Type RequireType(Func<string, Type> lookup, string name)
        {
            return lookup(name) ?? throw new TypeLoadException(name);
        }

        static MethodInfo RequireMethod(Type type, string name, bool isStatic, Type result, params Type[] parameters)
        {
            MethodInfo method = type.GetMethod(name, All, null, parameters, null);
            if (method == null || method.IsStatic != isStatic || method.ReturnType != result)
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        static Expression StaticMember(Type type, string name)
        {
            FieldInfo field = type.GetField(name, All);
            if (field != null && field.IsStatic) return Expression.Field(null, field);
            PropertyInfo property = type.GetProperty(name, All);
            if (property != null && property.GetGetMethod(true) != null && property.GetGetMethod(true).IsStatic)
                return Expression.Property(null, property);
            throw new MissingMemberException(type.FullName, name);
        }

        static Expression Member(Expression instance, string name)
        {
            FieldInfo field = instance.Type.GetField(name, All);
            if (field != null && !field.IsStatic) return Expression.Field(instance, field);
            PropertyInfo property = instance.Type.GetProperty(name, All);
            if (property != null && property.GetGetMethod(true) != null && !property.GetGetMethod(true).IsStatic)
                return Expression.Property(instance, property);
            throw new MissingMemberException(instance.Type.FullName, name);
        }

        static void Fault(string message)
        {
            _lastFault = message;
            _state = "fault";
            SafeLog("VramBudgetGovernor: " + message);
        }

        static void SafeLog(string message)
        {
            try { if (_log != null) _log(message); } catch { }
        }
    }
}
