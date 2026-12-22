using System;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRageMath;

namespace Revale.RenderEngine
{
    public static class EyeAdaptationPolicyHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        static readonly double ClockScale = 1d / Stopwatch.Frequency;
        static readonly MethodInfo Prefix = typeof(EyeAdaptationPolicyHooks).GetMethod(nameof(RunPrefix), All);
        static readonly MethodInfo Finalizer = typeof(EyeAdaptationPolicyHooks).GetMethod(nameof(RunFinalizer), All);

        sealed class Accessors
        {
            public MethodInfo Run;
            public Func<float> GetMin, GetMax, GetSky;
            public Action<float> SetMax, SetSky;
        }

        struct Scope
        {
            public Accessors Fields;
            public EyeAdaptationScopeState State;
        }

        static Accessors _fields;
        static Func<bool> _enabled;
        static Func<float> _target;
        static Action<string> _log;
        static EnclosureSampler _sampler;
        static string _fault;
        static double _transition;
        static long _applies;
        static float _lastOriginal, _lastApplied;

        public static bool IsInstalled => Volatile.Read(ref _fields) != null;
        public static string LastFault => Volatile.Read(ref _fault);
        public static float Blend
        {
            get
            {
                double transition = Volatile.Read(ref _transition);
                return transition == 0 ? 0 : EyeAdaptationContext.Blend(transition, Now);
            }
        }
        public static long Applies => Interlocked.Read(ref _applies);
        public static float LastOriginalMax => Volatile.Read(ref _lastOriginal);
        public static float LastAppliedMax => Volatile.Read(ref _lastApplied);
        static double Now => Stopwatch.GetTimestamp() * ClockScale;

        public static bool Install(Harmony harmony, Func<bool> enabled, Func<float> target, Action<string> log)
        {
            if (Sync.IsDedicated || MySandboxGame.IsDedicated) return false;
            if (IsInstalled) return true;
            _log = log;
            Accessors fields = null;
            try
            {
                fields = Bind(AccessTools.TypeByName);
                _sampler = new EnclosureSampler();
                _enabled = enabled;
                _target = target;
                harmony.Patch(fields.Run, prefix: new HarmonyMethod(Prefix), finalizer: new HarmonyMethod(Finalizer));
                Volatile.Write(ref _fields, fields);
                return true;
            }
            catch (Exception ex)
            {
                if (fields != null) Remove(harmony, fields.Run);
                Fault(ex);
                return false;
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            var fields = Interlocked.Exchange(ref _fields, null);
            if (fields != null) Remove(harmony, fields.Run);
            ResetContext();
            _sampler = null;
        }

        static void Remove(Harmony harmony, MethodInfo run)
        {
            try { harmony.Unpatch(run, Prefix); }
            catch (Exception ex) { Fault(ex); }
            try { harmony.Unpatch(run, Finalizer); }
            catch (Exception ex) { Fault(ex); }
        }

        public static void SampleContext()
        {
            if (!IsInstalled || LastFault != null || !_enabled()) return;
            try
            {
                if (_sampler.Sample(Now, out var transition))
                    Volatile.Write(ref _transition, transition);
            }
            catch (Exception ex) { Fault(ex); }
        }

        public static void ResetContext()
        {
            _sampler?.Reset();
            Volatile.Write(ref _transition, 0d);
        }

        public static void ResetFault()
        {
            // A missing binding cannot be repaired by a chat command.
            if (IsInstalled) Volatile.Write(ref _fault, null);
        }

        // WhitePoint and LuminanceExposure are copied earlier by MyCommon.UpdateFrameConstants
        // into constants shared with bloom and debug exposure. Leave that wider pass untouched.
        static void RunPrefix(bool createDebugHistogram, out Scope __state)
        {
            __state = default;
            if (createDebugHistogram || LastFault != null) return;
            var fields = Volatile.Read(ref _fields);
            if (fields == null) return;
            try
            {
                if (!_enabled()) return;
                float max = fields.GetMax();
                float sky = fields.GetSky();
                __state.State = EyeAdaptationPolicyCore.Enter(ref max, ref sky, fields.GetMin(), _target(), Blend, true, out _);
                if (!__state.State.Active) return;
                // Arm before either write. Harmony's invocation-local state also handles nested calls.
                __state.Fields = fields;
                fields.SetMax(max);
                fields.SetSky(sky);
                Volatile.Write(ref _lastOriginal, __state.State.OriginalFilterMax);
                Volatile.Write(ref _lastApplied, max);
                Interlocked.Increment(ref _applies);
            }
            catch (Exception ex)
            {
                Restore(ref __state);
                Fault(ex);
            }
        }

        // Do not return an Exception: the original game's exception must propagate unchanged.
        static void RunFinalizer(ref Scope __state) => Restore(ref __state);

        static void Restore(ref Scope scope)
        {
            if (scope.Fields == null) return;
            try { scope.Fields.SetMax(scope.State.OriginalFilterMax); }
            catch (Exception ex) { Fault(ex); }
            try { scope.Fields.SetSky(scope.State.OriginalSkyboxFactor); }
            catch (Exception ex) { Fault(ex); }
            scope = default;
        }

        static void Fault(Exception ex)
        {
            string message = "Eye adaptation: " + ex.Message;
            if (Interlocked.CompareExchange(ref _fault, message, null) != null) return;
            try { _log?.Invoke(message); }
            catch { }
        }

        static Accessors Bind(Func<string, Type> lookup)
        {
            var eye = lookup("VRageRender.MyEyeAdaptation");
            var renderer = lookup("VRageRender.MyRender11");
            var run = eye.GetMethod("Run", All);
            var args = run.GetParameters();
            if (!run.IsStatic || run.ReturnType != typeof(void) || args.Length != 4 ||
                args[0].ParameterType.FullName != "VRage.Render11.RenderContext.MyRenderContext" ||
                args[1].ParameterType.Name != "ISrvTexture" || args[2].Name != "createDebugHistogram" ||
                args[2].ParameterType != typeof(bool) || !args[3].IsOut ||
                args[3].ParameterType.GetElementType()?.Name != "IBorrowedRtvTexture")
                throw new MissingMethodException(eye.FullName, "Run(rc, src, createDebugHistogram, out debugHistogram)");
            return BindFields(renderer.GetField("Postprocess", All), run);
        }

        static Accessors BindFields(FieldInfo post, MethodInfo run)
        {
            var settings = Expression.Field(null, post);
            var min = Expression.Field(settings, "HistogramFilterMin");
            var max = Expression.Field(settings, "HistogramFilterMax");
            var sky = Expression.Field(settings, "HistogramSkyboxFactor");
            return new Accessors
            {
                Run = run,
                GetMin = Expression.Lambda<Func<float>>(min).Compile(),
                GetMax = Expression.Lambda<Func<float>>(max).Compile(),
                GetSky = Expression.Lambda<Func<float>>(sky).Compile(),
                SetMax = CompileSetter(max),
                SetSky = CompileSetter(sky),
            };
        }

        static Action<float> CompileSetter(MemberExpression field)
        {
            var value = Expression.Parameter(typeof(float), "value");
            return Expression.Lambda<Action<float>>(Expression.Assign(field, value), value).Compile();
        }

        public static void ProbeTargets(Assembly render11, Assembly game)
        {
            Bind(name => render11.GetType(name, throwOnError: true));
            // Real struct layout without starting MyRender11's game-host-dependent initializer.
            var proof = BindFields(typeof(StructProof).GetField(nameof(StructProof.Settings), All), null);
            StructProof.Settings = new VRageRender.MyPostprocessSettings { HistogramFilterMin = 25f };
            proof.SetMax(91f);
            proof.SetSky(0.25f);
            if (proof.GetMin() != 25f || proof.GetMax() != 91f || proof.GetSky() != 0.25f)
                throw new InvalidOperationException("Histogram accessors did not write through the static struct.");
            EnclosureSampler.Probe(game);
        }

        static class StructProof
        {
            public static VRageRender.MyPostprocessSettings Settings;
        }

        sealed class EnclosureSampler
        {
            readonly Func<MyGamePruningStructure, MyDynamicAABBTreeD> _dynamic = BindTree("m_dynamicObjectsTree");
            readonly Func<MyGamePruningStructure, MyDynamicAABBTreeD> _static = BindTree("m_staticObjectsTree");
            readonly Action<MyEntity> _visit;
            EyeAdaptationContext _context;
            Vector3D _camera;
            bool _insideRoom;
            double _nextSample;

            public EnclosureSampler() => _visit = Visit;

            public void Reset()
            {
                _context = default;
                _nextSample = 0;
            }

            public bool Sample(double now, out double transition)
            {
                transition = 0;
                if (now < _nextSample) return false;
                // Never replay missed samples after a pause or a slow simulation tick.
                _nextSample = now + 0.25;
                var camera = MySector.MainCamera;
                if (camera == null) return _context.Sample(false, now, out transition);
                _camera = camera.WorldMatrix.Translation;
                return _context.Sample(IsUnderground() || IsAirtightRoom(), now, out transition);
            }

            bool IsUnderground()
            {
                var planets = MyPlanets.GetPlanets();
                if (planets == null) return false;
                MyPlanet nearest = null;
                double best = double.PositiveInfinity;
                for (int i = 0; i < planets.Count; i++)
                {
                    var planet = planets[i];
                    if (planet == null || !planet.InScene || planet.Closed || planet.MarkedForClose || planet.Provider?.Shape == null)
                        continue;
                    double distanceSq = Vector3D.DistanceSquared(_camera, planet.WorldMatrix.Translation);
                    double radius = planet.MaximumRadius;
                    if (distanceSq <= radius * radius && distanceSq < best)
                    {
                        nearest = planet;
                        best = distanceSq;
                    }
                }
                if (nearest == null) return false;
                Vector3D position = _camera;
                var surface = nearest.GetClosestSurfacePointGlobal(ref position);
                return Math.Sqrt(best) + 1.5 < Vector3D.Distance(surface, nearest.WorldMatrix.Translation);
            }

            bool IsAirtightRoom()
            {
                var settings = MySession.Static?.Settings;
                var pruning = MyGamePruningStructure.Instance;
                if (pruning == null || settings == null || !settings.EnableOxygen || !settings.EnableOxygenPressurization)
                    return false;
                _insideRoom = false;
                var point = new BoundingSphereD(_camera, 0);
                // Keen's callback overload uses a pooled traversal stack, not a growing hit list.
                _dynamic(pruning)?.OverlapAllBoundingSphere(ref point, _visit);
                if (!_insideRoom) _static(pruning)?.OverlapAllBoundingSphere(ref point, _visit);
                return _insideRoom;
            }

            void Visit(MyEntity entity)
            {
                if (_insideRoom || !(entity is MyCubeGrid grid) || !grid.InScene || grid.Closed || grid.MarkedForClose || grid.Physics == null)
                    return;
                var gas = grid.GridSystems?.GasSystem;
                if (gas == null) return;
                var cell = grid.WorldToGridInteger(_camera);
                // Unlike GetOxygenBlock, this direct indexed lookup does not allocate a wrapper.
                var room = gas.GetOxygenRoomForCubeGridPosition(ref cell);
                _insideRoom = room != null && room.IsAirtight && !room.IsDirty && room.BlockCount > 0;
            }

            static Func<MyGamePruningStructure, MyDynamicAABBTreeD> BindTree(string name)
            {
                var instance = Expression.Parameter(typeof(MyGamePruningStructure), "instance");
                var field = typeof(MyGamePruningStructure).GetField(name, All);
                return Expression.Lambda<Func<MyGamePruningStructure, MyDynamicAABBTreeD>>(Expression.Field(instance, field), instance).Compile();
            }

            public static void Probe(Assembly game)
            {
                if (game != typeof(MyPlanets).Assembly || game != typeof(MySector).Assembly ||
                    typeof(MyPlanets).GetMethod(nameof(MyPlanets.GetPlanets), Type.EmptyTypes) == null ||
                    typeof(MyPlanet).GetMethod(nameof(MyPlanet.GetClosestSurfacePointGlobal), new[] { typeof(Vector3D).MakeByRefType() }) == null ||
                    typeof(MySector).GetProperty(nameof(MySector.MainCamera), All) == null ||
                    typeof(Sandbox.Game.GameSystems.MyGridGasSystem).GetMethod("GetOxygenRoomForCubeGridPosition", new[] { typeof(Vector3I).MakeByRefType() }) == null)
                    throw new MissingMethodException("Sandbox.Game enclosure sampler contract.");
                new EnclosureSampler(); // Compiles both live pruning-tree accessors without initializing the game.
            }
        }
    }
}
