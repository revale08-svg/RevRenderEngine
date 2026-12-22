using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;
using VRage.Render.Scene;
using VRageRender;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Graduated off-frustum shadow-caster LOD. Postfixes MyGeometryRenderer.SetLoddingSetting (after Keen filled
    /// m_loddingSetting) and MyRender11.UpdateRenderSettings, then lowers only m_loddingSetting[cascade].LodShift.
    /// LodShiftVisible / MinLod are never touched; vanilla values are snapshotted and restored on disable/unload.
    /// </summary>
    public static class ShadowLodHooks
    {
        public const string HarmonyId = "rev.renderengine.shadowlod";

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        const int ExpectedDelegateCount = 3;
        const int Slots = ShadowLodPolicyCore.CascadeSlotCount;

        static readonly object InstallLock = new object();
        static readonly object StateLock = new object();
        static readonly MethodInfo SetLoddingPostfix = typeof(ShadowLodHooks).GetMethod(nameof(SetLoddingSettingPostfix), All);
        static readonly MethodInfo UpdateSettingsPostfix = typeof(ShadowLodHooks).GetMethod(nameof(UpdateRenderSettingsPostfix), All);

        // Render-thread state, guarded by StateLock; arrays preallocated so the hot path never allocates.
        static readonly MyPassLoddingSetting[] _vanilla = new MyPassLoddingSetting[Slots];
        static readonly int[] _vanillaShifts = new int[Slots];
        static readonly int[] _desired = new int[Slots];
        static readonly int[] _summaryShifts = new int[Slots];
        static readonly int[] _cascadeIds = new int[Slots];
        static bool _idsReady;
        static bool _hasVanillaSnapshot;
        static bool _applied;
        static bool _hasSummary;
        static object _lastRenderer;

        static volatile Bindings _bindings;
        static volatile Func<bool> _isEnabled;
        static volatile Action<string> _log;
        static MethodBase _patchedSetLodding;
        static MethodBase _patchedUpdateSettings;
        static int _reapplyPending;
        static string _lastFault;
        static string _summary = "vanilla";
        static long _applyCount;
        static int _lastShadowQuality = -1;
        static int _appliedFlag;

        public static bool IsInstalled { get { return _bindings != null; } }
        public static string LastFault { get { return Volatile.Read(ref _lastFault); } }

        public static void ResetFaultsAndCounters(bool resetCounters = false, bool requestReapply = true)
        {
            Interlocked.Exchange(ref _lastFault, null);
            if (resetCounters)
                Interlocked.Exchange(ref _applyCount, 0);
            if (requestReapply)
                RequestReapply();
        }

        public static ShadowLodMetrics GetMetrics()
        {
            return new ShadowLodMetrics
            {
                Applied = Volatile.Read(ref _appliedFlag) != 0,
                ApplyCount = Interlocked.Read(ref _applyCount),
                LastShadowQuality = Volatile.Read(ref _lastShadowQuality),
                ActiveShiftsSummary = Volatile.Read(ref _summary),
                LastFault = LastFault,
            };
        }

        public static void RequestReapply()
        {
            Interlocked.Exchange(ref _reapplyPending, 1);
        }

        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            return BindRender11(typeLookup, out _, out _, out _);
        }

        public static bool Install(Harmony harmony, Func<bool> isEnabled, Action<string> log)
        {
            if (harmony == null || isEnabled == null || Sync.IsDedicated || MySandboxGame.IsDedicated)
                return false;
            lock (InstallLock)
            {
                if (_bindings != null)
                    return true;

                MethodInfo setLodding = null, updateSettings = null;
                Interlocked.Exchange(ref _lastFault, null);
                try
                {
                    Render11HookProbeReport report = BindRender11(AccessTools.TypeByName, out Bindings bindings, out setLodding, out updateSettings);
                    if (!report.AllCoreTargetsFound)
                    {
                        ReportFault("Missing Render11 targets: " + report.MissingSummary, log);
                        return false;
                    }

                    lock (StateLock)
                    {
                        for (int c = 0; c < Slots; ++c)
                            _cascadeIds[c] = MyViewIds.GetShadowCascadeId(c);
                        _idsReady = true;
                        _hasVanillaSnapshot = false;
                        _applied = false;
                        _hasSummary = false;
                        _lastRenderer = null;
                    }

                    _isEnabled = isEnabled;
                    _log = log;
                    harmony.Patch(setLodding, postfix: new HarmonyMethod(SetLoddingPostfix));
                    _patchedSetLodding = setLodding;
                    harmony.Patch(updateSettings, postfix: new HarmonyMethod(UpdateSettingsPostfix));
                    _patchedUpdateSettings = updateSettings;
                    _bindings = bindings;
                    // First DrawGameScene reconciles even if SetLoddingSetting already ran before Install.
                    RequestReapply();
                    return true;
                }
                catch (Exception ex)
                {
                    ReportFault(ex.Message, log);
                    UnpatchAll(harmony);
                    _bindings = null;
                    return false;
                }
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                Action<string> log = _log;
                Bindings bindings = _bindings;
                _bindings = null;
                _isEnabled = null;
                Interlocked.Exchange(ref _reapplyPending, 0);
                UnpatchAll(harmony);
                RestoreAndReset(bindings, log);
            }
        }

        public static void OnSessionUnload()
        {
            Interlocked.Exchange(ref _reapplyPending, 0);
            RestoreAndReset(_bindings, _log);
        }

        // Render thread, called from DrawGameScenePrefix. Zero allocation unless the shifts actually change.
        public static void ReconcileOnRenderThread()
        {
            if (Interlocked.Exchange(ref _reapplyPending, 0) == 0)
                return;
            Bindings b = _bindings;
            if (b == null || LastFault != null)
                return;
            try
            {
                string message;
                Action<string> log;
                lock (StateLock)
                {
                    if (!ReferenceEquals(_bindings, b) || LastFault != null)
                        return;
                    object renderer = b.GetGeometryRenderer();
                    if (renderer == null)
                        renderer = _lastRenderer;
                    if (renderer == null)
                    {
                        RequestReapply(); // renderer not created yet
                        return;
                    }
                    if (!ReferenceEquals(renderer, _lastRenderer))
                    {
                        _lastRenderer = renderer;
                        _hasVanillaSnapshot = false;
                        _applied = false;
                    }
                    MyPassLoddingSetting[] array = b.GetLoddingArray(renderer);
                    if (!_hasVanillaSnapshot && !Snapshot(array))
                        return;
                    message = ApplyLocked(b, array);
                    log = _log;
                }
                WriteLog(log, message);
            }
            catch (Exception ex)
            {
                FaultAndRestore(b, ex.Message, _log);
            }
        }

        static void SetLoddingSettingPostfix(object __instance)
        {
            Bindings b = _bindings;
            if (b == null || __instance == null || LastFault != null)
                return;
            try
            {
                string message;
                Action<string> log;
                lock (StateLock)
                {
                    if (!ReferenceEquals(_bindings, b) || LastFault != null)
                        return;
                    MyPassLoddingSetting[] array = b.GetLoddingArray(__instance);
                    // Keen just rewrote every slot from settings: this is the fresh vanilla state.
                    _lastRenderer = __instance;
                    _applied = false;
                    _hasVanillaSnapshot = false;
                    if (!Snapshot(array))
                        return;
                    message = ApplyLocked(b, array);
                    log = _log;
                }
                WriteLog(log, message);
            }
            catch (Exception ex)
            {
                FaultAndRestore(b, ex.Message, _log);
            }
        }

        static void UpdateRenderSettingsPostfix()
        {
            Bindings b = _bindings;
            if (b == null || LastFault != null)
                return;
            try
            {
                string message;
                Action<string> log;
                lock (StateLock)
                {
                    if (!ReferenceEquals(_bindings, b) || LastFault != null)
                        return;
                    if (!_hasVanillaSnapshot || _lastRenderer == null)
                    {
                        RequestReapply();
                        return;
                    }
                    message = ApplyLocked(b, b.GetLoddingArray(_lastRenderer));
                    log = _log;
                }
                WriteLog(log, message);
            }
            catch (Exception ex)
            {
                FaultAndRestore(b, ex.Message, _log);
            }
        }

        // Caller holds StateLock.
        static bool Snapshot(MyPassLoddingSetting[] array)
        {
            if (!ArrayUsable(array))
                return false;
            for (int c = 0; c < Slots; ++c)
                _vanilla[c] = array[_cascadeIds[c]];
            _hasVanillaSnapshot = true;
            return true;
        }

        static bool ArrayUsable(MyPassLoddingSetting[] array)
        {
            if (array == null || !_idsReady)
                return false;
            for (int c = 0; c < Slots; ++c)
            {
                int id = _cascadeIds[c];
                if (id < 0 || id >= array.Length)
                    return false;
            }
            return true;
        }

        // Caller holds StateLock. Only formats a log message when the applied summary changes.
        static string ApplyLocked(Bindings b, MyPassLoddingSetting[] array)
        {
            if (!_hasVanillaSnapshot || !ArrayUsable(array))
                return null;
            MyShadowsQuality quality = b.GetShadowQuality();
            Func<bool> enabledFn = _isEnabled;
            bool enabled = enabledFn != null && enabledFn();
            bool differs = ShadowLodPolicyCore.ComputeDesiredShifts(_vanilla, enabled, quality, _desired);
            for (int c = 0; c < Slots; ++c)
                array[_cascadeIds[c]].LodShift = _desired[c];

            Volatile.Write(ref _lastShadowQuality, (int)quality);
            _applied = differs;
            Volatile.Write(ref _appliedFlag, differs ? 1 : 0);
            if (!differs)
            {
                bool wasActive = _hasSummary;
                _hasSummary = false;
                Volatile.Write(ref _summary, "vanilla");
                return wasActive ? FormatShiftChangeLocked(quality, false) : null;
            }
            Interlocked.Increment(ref _applyCount);
            bool same = _hasSummary;
            for (int c = 0; same && c < Slots; ++c)
                same = _summaryShifts[c] == _desired[c];
            if (same)
                return null;
            Array.Copy(_desired, _summaryShifts, Slots);
            _hasSummary = true;
            Volatile.Write(ref _summary, ShadowLodPolicyCore.FormatPrimaryShifts(_desired));
            return FormatShiftChangeLocked(quality, true);
        }

        // Include every slot we wrote, including slots beyond the six shown by /rre status.
        static string FormatShiftChangeLocked(MyShadowsQuality quality, bool active)
        {
            for (int c = 0; c < Slots; ++c)
                _vanillaShifts[c] = _vanilla[c].LodShift;
            string state = active ? "active: " + string.Join("/", _desired) : "-> vanilla";
            return $"ShadowLod {state} (ShadowQuality={quality}, vanilla={string.Join("/", _vanillaShifts)})";
        }

        static void FaultAndRestore(Bindings b, string detail, Action<string> log)
        {
            ReportFault(detail, log);
            Interlocked.Exchange(ref _reapplyPending, 0);
            try
            {
                lock (StateLock)
                {
                    if (b != null && _applied && _hasVanillaSnapshot && _lastRenderer != null && _idsReady)
                    {
                        MyPassLoddingSetting[] array = b.GetLoddingArray(_lastRenderer);
                        if (ArrayUsable(array))
                        {
                            for (int c = 0; c < Slots; ++c)
                                array[_cascadeIds[c]].LodShift = _vanilla[c].LodShift;
                        }
                    }
                    _applied = false;
                    _hasSummary = false;
                }
                Volatile.Write(ref _appliedFlag, 0);
                Volatile.Write(ref _summary, "vanilla");
            }
            catch { }
        }

        static void RestoreAndReset(Bindings b, Action<string> log)
        {
            try
            {
                lock (StateLock)
                {
                    if (b != null && _applied && _hasVanillaSnapshot && _lastRenderer != null && _idsReady)
                    {
                        MyPassLoddingSetting[] array = b.GetLoddingArray(_lastRenderer);
                        if (ArrayUsable(array))
                        {
                            for (int c = 0; c < Slots; ++c)
                                array[_cascadeIds[c]].LodShift = _vanilla[c].LodShift;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ReportFault("restore: " + ex.Message, log);
            }
            finally
            {
                lock (StateLock)
                {
                    _applied = false;
                    _hasVanillaSnapshot = false;
                    _hasSummary = false;
                    _lastRenderer = null;
                }
                Volatile.Write(ref _appliedFlag, 0);
                Volatile.Write(ref _lastShadowQuality, -1);
                Volatile.Write(ref _summary, "vanilla");
            }
        }

        static void UnpatchAll(Harmony harmony)
        {
            MethodBase set = _patchedSetLodding, upd = _patchedUpdateSettings;
            _patchedSetLodding = null;
            _patchedUpdateSettings = null;
            if (harmony == null)
                return;
            if (set != null)
            {
                try { harmony.Unpatch(set, SetLoddingPostfix); }
                catch (Exception ex) { ReportFault("unpatch SetLoddingSetting: " + ex.Message, _log); }
            }
            if (upd != null)
            {
                try { harmony.Unpatch(upd, UpdateSettingsPostfix); }
                catch (Exception ex) { ReportFault("unpatch UpdateRenderSettings: " + ex.Message, _log); }
            }
        }

        static void ReportFault(string detail, Action<string> log)
        {
            if (Interlocked.CompareExchange(ref _lastFault, detail, null) != null)
                return;
            WriteLog(log, "ShadowLod -> vanilla: " + detail);
        }

        static void WriteLog(Action<string> log, string message)
        {
            if (log == null || message == null)
                return;
            // A logger failure must never prevent vanilla fallback or abort Keen's render loop.
            try { log(message); }
            catch { }
        }

        sealed class Bindings
        {
            public Func<object> GetGeometryRenderer;
            public Func<object, MyPassLoddingSetting[]> GetLoddingArray;
            public Func<MyShadowsQuality> GetShadowQuality;
        }

        static Render11HookProbeReport BindRender11(Func<string, Type> lookup, out Bindings bindings,
            out MethodInfo setLodding, out MethodInfo updateSettings)
        {
            var missing = new List<string>();
            int compiled = 0;
            Type geometry = Find(lookup, "VRage.Render11.GeometryStage2.Rendering.MyGeometryRenderer", missing);
            Type render = Find(lookup, "VRageRender.MyRender11", missing);
            Type managers = Find(lookup, "VRage.Render11.Common.MyManagers", missing);

            setLodding = null;
            if (geometry != null)
            {
                foreach (MethodInfo m in geometry.GetMethods(All))
                {
                    if (m.Name != "SetLoddingSetting" || m.IsStatic || m.ReturnType != typeof(void))
                        continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType.IsByRef
                        && ps[0].ParameterType.GetElementType() == typeof(MyNewLoddingSettings))
                    {
                        setLodding = m;
                        break;
                    }
                }
            }
            if (setLodding == null)
                missing.Add("MyGeometryRenderer.SetLoddingSetting(ref MyNewLoddingSettings)");

            updateSettings = null;
            if (render != null)
            {
                foreach (MethodInfo m in render.GetMethods(All))
                {
                    if (m.Name != "UpdateRenderSettings" || !m.IsStatic || m.ReturnType != typeof(void))
                        continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType.Name == "MyRenderSettings")
                    {
                        updateSettings = m;
                        break;
                    }
                }
            }
            if (updateSettings == null)
                missing.Add("MyRender11.UpdateRenderSettings(MyRenderSettings)");

            var result = new Bindings();
            result.GetGeometryRenderer = Compile<Func<object>>("MyManagers.GeometryRenderer", missing, ref compiled, () =>
                Expression.Lambda<Func<object>>(ConvertResult<object>(ReadMember(null, managers, "GeometryRenderer"))).Compile());
            result.GetLoddingArray = Compile<Func<object, MyPassLoddingSetting[]>>("MyGeometryRenderer.m_loddingSetting", missing, ref compiled, () =>
            {
                ParameterExpression obj = Expression.Parameter(typeof(object));
                Expression value = ReadMember(Expression.Convert(obj, geometry), geometry, "m_loddingSetting");
                return Expression.Lambda<Func<object, MyPassLoddingSetting[]>>(ConvertResult<MyPassLoddingSetting[]>(value), obj).Compile();
            });
            result.GetShadowQuality = Compile<Func<MyShadowsQuality>>("MyRender11.Settings.User.ShadowQuality", missing, ref compiled, () =>
            {
                Expression value = ReadMember(null, render, "Settings");
                value = ReadMember(value, value.Type, "User");
                value = ReadMember(value, value.Type, "ShadowQuality");
                return Expression.Lambda<Func<MyShadowsQuality>>(ConvertResult<MyShadowsQuality>(value)).Compile();
            });

            bindings = result;
            return new Render11HookProbeReport
            {
                AllCoreTargetsFound = missing.Count == 0 && compiled == ExpectedDelegateCount,
                CompiledDelegateCount = compiled,
                ExpectedDelegateCount = ExpectedDelegateCount,
                MissingSummary = missing.Count == 0 ? "none" : string.Join(", ", missing),
            };
        }

        static Type Find(Func<string, Type> lookup, string name, List<string> missing)
        {
            Type type = lookup == null ? null : lookup(name);
            if (type == null)
                missing.Add(name);
            return type;
        }

        static T Compile<T>(string name, List<string> missing, ref int compiled, Func<T> compile) where T : class
        {
            try
            {
                T value = compile();
                ++compiled;
                return value;
            }
            catch (Exception ex)
            {
                missing.Add(name + " (" + ex.Message + ")");
                return null;
            }
        }

        static Expression ConvertResult<T>(Expression value)
        {
            Type target = typeof(T);
            if (target == value.Type)
                return value;
            if (target.IsAssignableFrom(value.Type))
                return Expression.Convert(value, target);
            throw new InvalidOperationException("Expected " + target.Name + ", got " + value.Type.Name);
        }

        static Expression ReadMember(Expression instance, Type type, string name)
        {
            if (type == null)
                throw new MissingMemberException("<missing type>", name);
            for (Type current = type; current != null; current = current.BaseType)
            {
                MemberInfo member = (MemberInfo)current.GetField(name, All | BindingFlags.DeclaredOnly)
                    ?? current.GetProperty(name, All | BindingFlags.DeclaredOnly);
                if (member != null)
                    return Expression.MakeMemberAccess(instance, member);
            }
            throw new MissingMemberException(type.FullName, name);
        }
    }
}
