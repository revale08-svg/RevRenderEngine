using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;
using VRageMath;

namespace Revale.RenderEngine
{
    public struct AdaptiveCsmProbeReport
    {
        public bool AllTargetsFound;
        public int CompiledDelegateCount;
        public int ExpectedDelegateCount;
        public string MissingSummary;
    }

    public static class AdaptiveCsmHooks
    {
        const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const int DelegateCount = 10;

        readonly struct CascadeSample
        {
            public readonly Vector3D Position;
            public readonly Vector3 Light;
            public readonly long Frame;

            public CascadeSample(Vector3D position, Vector3 light, long frame)
            {
                Position = position;
                Light = light;
                Frame = frame;
            }
        }

        sealed class Targets
        {
            public MethodInfo PrepareQueries;
            public MethodInfo InitCascadeTextures;
            public Func<bool[]> GetFrozen;
            public Func<bool> MustUpdateEveryFrame;
            public Func<object, int> GetCount;
            public Func<object, bool> CanCache;
            public Func<Vector3D> GetCameraPosition;
            public Func<Matrix> GetCameraOrientation;
            public Func<Matrix> GetProjection;
            public Func<Vector3> GetSun;
            public Func<long> GetFrame;
            public Func<object, int, CascadeSample> ReadCascade;
        }

        static readonly object InstallGate = new object();
        static readonly object StateGate = new object();
        static readonly AdaptiveCsmPolicy Policy = new AdaptiveCsmPolicy();
        static readonly MethodInfo PreparePrefixMethod = typeof(AdaptiveCsmHooks).GetMethod(nameof(PreparePrefix), Static);
        static readonly MethodInfo PrepareFinalizerMethod = typeof(AdaptiveCsmHooks).GetMethod(nameof(PrepareFinalizer), Static);
        static readonly MethodInfo InitPrefixMethod = typeof(AdaptiveCsmHooks).GetMethod(nameof(InitPrefix), Static);

        // InstallGate serializes patch registration; StateGate protects the active bindings and ownership.
        static Harmony _patchOwner;
        static Targets _patched;
        static Targets _active;
        static Func<bool> _isEnabled;
        static Action<string> _log;
        static volatile string _lastFault;

        static bool[] _lastFrozenArray;
        static bool _ownedFreeze2;
        static bool _ownedFreeze3;
        static object _cascadeOwner;
        static int _cascadeCount;
        static long _lastFrame;
        static CascadeSample _sample2;
        static CascadeSample _sample3;

        public static bool IsInstalled { get { lock (StateGate) return _active != null; } }
        public static string LastFault { get { return _lastFault; } }

        public static AdaptiveCsmProbeReport ProbeTargets(Func<string, Type> render11TypeLookup)
        {
            return BindTargets(render11TypeLookup, out _);
        }

        public static bool Install(Harmony harmony, Func<bool> isEnabled, Action<string> log)
        // isEnabled runs on the render thread; supply a nonblocking config read, not a lifecycle callback.
        {
            if (harmony == null || isEnabled == null || Sync.IsDedicated || MySandboxGame.IsDedicated)
                return false;

            string failure;
            lock (InstallGate)
            {
                if (IsInstalled) return true;
                if (_patched != null) return false; // A failed unpatch must be retried before installing.

                Targets targets;
                AdaptiveCsmProbeReport probe = BindTargets(name => AccessTools.TypeByName(name), out targets);
                if (probe.AllTargetsFound)
                {
                    _patchOwner = harmony;
                    _patched = targets;
                    try
                    {
                        harmony.Patch(targets.InitCascadeTextures, prefix: new HarmonyMethod(InitPrefixMethod));
                        harmony.Patch(targets.PrepareQueries, prefix: new HarmonyMethod(PreparePrefixMethod),
                            finalizer: new HarmonyMethod(PrepareFinalizerMethod));
                        lock (StateGate)
                        {
                            _isEnabled = isEnabled;
                            _log = log;
                            _lastFault = null;
                            _active = targets;
                        }
                        return true;
                    }
                    catch (Exception ex)
                    {
                        failure = "Adaptive CSM install: " + ex.Message;
                        Exception rollback = RemovePatches(harmony);
                        if (rollback != null) failure += "; rollback: " + rollback.Message;
                    }
                }
                else
                {
                    failure = "Adaptive CSM targets: " + probe.MissingSummary;
                }
                _lastFault = failure;
            }
            WriteLog(log, failure);
            return false;
        }

        public static void Uninstall(Harmony harmony)
        {
            Action<string> log;
            string failure;
            lock (InstallGate)
            {
                lock (StateGate)
                {
                    ClearLocked();
                    _active = null;
                    _isEnabled = null;
                    log = _log;
                    _log = null;
                }
                Exception error = RemovePatches(_patchOwner ?? harmony);
                failure = error == null ? null : "Adaptive CSM uninstall: " + error.Message;
                if (failure != null) _lastFault = failure;
            }
            WriteLog(log, failure);
        }

        static Exception RemovePatches(Harmony harmony)
        {
            if (_patched == null) return null;
            Exception failure = null;
            TryUnpatch(harmony, _patched.PrepareQueries, PrepareFinalizerMethod, ref failure);
            TryUnpatch(harmony, _patched.PrepareQueries, PreparePrefixMethod, ref failure);
            TryUnpatch(harmony, _patched.InitCascadeTextures, InitPrefixMethod, ref failure);
            if (failure == null)
            {
                _patched = null;
                _patchOwner = null;
            }
            return failure;
        }

        static void TryUnpatch(Harmony harmony, MethodInfo target, MethodInfo patch, ref Exception failure)
        {
            try { harmony.Unpatch(target, patch); }
            catch (Exception ex) { if (failure == null) failure = ex; }
        }

        public static void OnSessionUnload() { ClearFreezeFlags(); }

        public static void ClearFreezeFlags()
        {
            lock (StateGate) ClearLocked();
        }

        public static void ResetFaultsAndCounters(bool resetCounters = false)
        {
            lock (StateGate)
            {
                ClearLocked();
                _lastFault = null;
                if (resetCounters) Policy.ResetCounters();
            }
        }

        public static CsmMetrics GetMetrics() { return Policy.GetMetrics(); }

        static void ClearLocked()
        {
            ReleaseOwnedFlags(force: true);
            _cascadeOwner = null;
            _sample2 = _sample3 = default;
            Policy.Reset();
        }

        static void ReleaseOwnedFlags(bool force)
        {
            // Ownership is set only after a write to this exact, length-checked array.
            if (_ownedFreeze2) _lastFrozenArray[2] = false;
            if (_ownedFreeze3) _lastFrozenArray[3] = false;
            if (force && (_ownedFreeze2 || _ownedFreeze3)) Policy.RecordForceClear();
            _ownedFreeze2 = _ownedFreeze3 = false;
            _lastFrozenArray = null;
        }

        static void InitPrefix()
        {
            // Both textures are cleared here, including same-instance, same-count device resets.
            ClearFreezeFlags();
        }

        // SE 1.211: the only Render11 read of ShadowCascadeFrozen is in PrepareQueries.
        // The skip branch queues no shadow draw and copies the slice on the first skipped
        // frame after a draw. Keen's constant buffers rebase the cached projection, and
        // rendering/gather/lighting use those buffers and textures, not the freeze flags.
        // Set the bits before the branch and restore them in a finalizer, including on throws.
        // Hold StateGate for that scope so lifecycle callers cannot race with Keen's flag read.
        static void PreparePrefix(object __instance, out bool __state)
        {
            __state = false;
            bool entered = false;
            Action<string> log = null;
            string failure = null;
            try
            {
                Monitor.Enter(StateGate, ref entered);
                Targets targets = _active;
                if (targets == null || _lastFault != null) return;
                if (!_isEnabled() || targets.MustUpdateEveryFrame() || !targets.CanCache(__instance))
                {
                    if (_cascadeOwner != null) ClearLocked();
                    return;
                }

                int count = targets.GetCount(__instance);
                bool[] frozen = targets.GetFrozen();
                if (count < 4 || frozen == null || frozen.Length < count)
                {
                    if (_cascadeOwner != null) ClearLocked();
                    return;
                }

                long frame = targets.GetFrame();
                if (!ReferenceEquals(_cascadeOwner, __instance) || _cascadeCount != count || frame != _lastFrame + 1)
                {
                    ClearLocked();
                    _cascadeOwner = __instance;
                    _cascadeCount = count;
                }
                _lastFrame = frame;
                _lastFrozenArray = frozen;

                Matrix camera = targets.GetCameraOrientation();
                Matrix proj = targets.GetProjection();
                var input = new CsmFrameInput
                {
                    Enabled = true,
                    UpdateCascadesEveryFrame = false,
                    CascadeCount = count,
                    CameraPosition = targets.GetCameraPosition(),
                    CameraForward = camera.Forward,
                    CameraUp = camera.Up,
                    SunDirection = targets.GetSun(),
                    ProjectionM11 = proj.M11,
                    ProjectionM22 = proj.M22,
                    HasCascade2State = !frozen[2] && _sample2.Frame != 0,
                    Cascade2UpdatePosition = _sample2.Position,
                    Cascade2LightDirection = _sample2.Light,
                    HasCascade3State = !frozen[3] && _sample3.Frame != 0,
                    Cascade3UpdatePosition = _sample3.Position,
                    Cascade3LightDirection = _sample3.Light,
                };
                Policy.Evaluate(ref input, out bool freeze2, out bool freeze3);
                if (freeze2 && !frozen[2]) frozen[2] = _ownedFreeze2 = true;
                if (freeze3 && !frozen[3]) frozen[3] = _ownedFreeze3 = true;
                __state = true;
            }
            catch (Exception ex)
            {
                log = _log;
                failure = FaultLocked(ex);
            }
            finally
            {
                if (entered && !__state) Monitor.Exit(StateGate);
            }
            WriteLog(log, failure);
        }

        static void PrepareFinalizer(object __instance, bool __state, Exception __exception)
        {
            if (!__state) return;
            Action<string> log = null;
            string failure = null;
            try
            {
                if (__exception != null)
                {
                    log = _log;
                    failure = FaultLocked(__exception);
                }
                else if (_cascadeOwner != null)
                {
                    // UpdatePosition and LightDirection can change without a query. Capture
                    // the state tied to the last emitted draw, not a later light-direction update.
                    bool missed2 = !_ownedFreeze2 && !CaptureRefresh(__instance, 2, out _sample2);
                    bool missed3 = !_ownedFreeze3 && !CaptureRefresh(__instance, 3, out _sample3);
                    if (missed2 || missed3) Policy.RejectRefreshes(missed2, missed3);
                }
            }
            catch (Exception ex)
            {
                log = _log;
                failure = FaultLocked(ex);
            }
            finally
            {
                ReleaseOwnedFlags(force: false);
                Monitor.Exit(StateGate);
            }
            // Void finalizer: never swallow or replace an exception from Keen.
            WriteLog(log, failure);
        }

        static bool CaptureRefresh(object cascades, int index, out CascadeSample sample)
        {
            sample = _active.ReadCascade(cascades, index);
            if (sample.Frame != 0 && sample.Frame == _lastFrame) return true;
            sample = default;
            return false;
        }

        static string FaultLocked(Exception ex)
        {
            ClearLocked();
            if (_lastFault != null) return null;
            return _lastFault = "Adaptive CSM fault; falling back to vanilla: " + ex.Message;
        }

        static void WriteLog(Action<string> log, string message)
        {
            if (message == null || log == null) return;
            try { log(message); }
            catch { /* A user-supplied logger must not abort Keen's render loop. */ }
        }

        static AdaptiveCsmProbeReport BindTargets(Func<string, Type> lookup, out Targets targets)
        {
            int compiled = 0;
            string missing = "none";
            targets = null;
            try
            {
                if (lookup == null) throw new ArgumentNullException(nameof(lookup));
                Type cascades = FindType(lookup, "VRageRender.MyShadowCascades");
                Type rc = FindType(lookup, "VRage.Render11.RenderContext.MyRenderContext");
                Type query = FindType(lookup, "VRageRender.MyShadowmapQuery");
                var result = new Targets
                {
                    PrepareQueries = FindVoidMethod(cascades, "PrepareQueries", rc, typeof(List<>).MakeGenericType(query)),
                    InitCascadeTextures = FindVoidMethod(cascades, "InitCascadeTextures", rc, typeof(int)),
                };

                Expression settings = ReadField(null, cascades, "Settings");
                result.GetFrozen = Compile<Func<bool[]>>(ReadProperty(settings, settings.Type, "ShadowCascadeFrozen"), ref compiled);
                Expression shadowData = ReadField(settings, settings.Type, "Data");
                result.MustUpdateEveryFrame = Compile<Func<bool>>(ReadField(shadowData, shadowData.Type, "UpdateCascadesEveryFrame"), ref compiled);

                var instance = Expression.Parameter(typeof(object), "instance");
                Expression cascade = Expression.Convert(instance, cascades);
                result.GetCount = Compile<Func<object, int>>(ReadProperty(cascade, cascades, "CascadeCount"), ref compiled, instance);

                Type render = FindType(lookup, "VRageRender.MyRender11");
                Type managers = FindType(lookup, "VRage.Render11.Common.MyManagers");
                Expression renderSettings = ReadField(null, render, "Settings");
                Expression ansel = ReadField(null, managers, "Ansel");
                Expression canCache = Expression.AndAlso(ReadProperty(cascade, cascades, "Enabled"),
                    Expression.Not(Expression.OrElse(ReadProperty(null, render, "MultisamplingEnabled"),
                        Expression.OrElse(ReadField(renderSettings, renderSettings.Type, "ShadowCameraFrozen"),
                            ReadProperty(ansel, ansel.Type, "Is360Capturing")))));
                result.CanCache = Compile<Func<object, bool>>(canCache, ref compiled, instance);

                Expression environment = ReadField(null, render, "Environment");
                Expression matrices = ReadField(environment, environment.Type, "Matrices");
                result.GetCameraPosition = Compile<Func<Vector3D>>(ReadField(matrices, matrices.Type, "CameraPosition"), ref compiled);
                result.GetCameraOrientation = Compile<Func<Matrix>>(ReadField(matrices, matrices.Type, "InvViewAt0"), ref compiled);
                result.GetProjection = Compile<Func<Matrix>>(ReadField(matrices, matrices.Type, "Projection"), ref compiled);
                Expression environmentData = ReadField(environment, environment.Type, "Data");
                Expression light = ReadField(environmentData, environmentData.Type, "EnvironmentLight");
                result.GetSun = Compile<Func<Vector3>>(ReadField(light, light.Type, "SunLightDirection"), ref compiled);
                Type common = FindType(lookup, "VRageRender.MyCommon");
                result.GetFrame = Compile<Func<long>>(ReadProperty(null, common, "FrameCounter"), ref compiled);

                var index = Expression.Parameter(typeof(int), "index");
                Expression states = ReadField(cascade, cascades, "m_cascadeStates");
                var state = Expression.Variable(states.Type.GetElementType(), "state");
                var sampleType = typeof(CascadeSample);
                var sampleConstructor = sampleType.GetConstructor(new[] { typeof(Vector3D), typeof(Vector3), typeof(long) });
                Expression sample = Expression.New(sampleConstructor,
                    ReadField(state, state.Type, "UpdatePosition"),
                    Expression.Convert(ReadField(state, state.Type, "LightDirection"), typeof(Vector3)),
                    ReadField(state, state.Type, "LastUpdateFrame"));
                Expression body = Expression.Block(new[] { state },
                    Expression.Assign(state, Expression.ArrayIndex(states, index)),
                    Expression.Condition(Expression.ReferenceEqual(state, Expression.Constant(null, state.Type)), Expression.Default(sampleType), sample));
                result.ReadCascade = Compile<Func<object, int, CascadeSample>>(body, ref compiled, instance, index);
                targets = result;
            }
            catch (Exception ex)
            {
                missing = ex.GetType().Name + ": " + ex.Message;
            }
            return new AdaptiveCsmProbeReport
            {
                AllTargetsFound = targets != null && compiled == DelegateCount,
                CompiledDelegateCount = compiled,
                ExpectedDelegateCount = DelegateCount,
                MissingSummary = missing,
            };
        }

        static T Compile<T>(Expression body, ref int compiled, params ParameterExpression[] parameters)
        {
            T result = Expression.Lambda<T>(body, parameters).Compile();
            compiled++;
            return result;
        }

        static Type FindType(Func<string, Type> lookup, string name)
        {
            return lookup(name) ?? throw new TypeLoadException(name);
        }

        static MethodInfo FindVoidMethod(Type type, string name, params Type[] parameters)
        {
            MethodInfo method = type.GetMethod(name, Instance, null, parameters, null);
            if (method == null || method.ReturnType != typeof(void)) throw new MissingMethodException(type.FullName, name);
            return method;
        }

        static Expression ReadField(Expression instance, Type type, string name)
        {
            FieldInfo field = type.GetField(name, instance == null ? Static : Instance);
            if (field == null) throw new MissingFieldException(type.FullName, name);
            return Expression.Field(instance, field);
        }

        static Expression ReadProperty(Expression instance, Type type, string name)
        {
            PropertyInfo property = type.GetProperty(name, instance == null ? Static : Instance);
            if (property == null || property.GetGetMethod(true) == null) throw new MissingMemberException(type.FullName, name);
            return Expression.Property(instance, property);
        }
    }
}
