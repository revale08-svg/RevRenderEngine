using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Samples moving-object translations from the Main-view UpdateMatrices postfix only.
    /// Shadow, probe, and the old cull-proxy pass are not patched: Main runs once per frame, so
    /// BeginFrame cannot double-fire and Stage-2 reads are not torn across workers.
    /// Stored positions are world-space. Camera subtraction happens later, against the TAAU cameras.
    /// </summary>
    public static class ActorHistoryHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        const int PendingCap = 64;
        const uint NoRenderId = uint.MaxValue;
        static readonly object InstallLock = new object();
        static readonly object PendingLock = new object();
        static readonly Pending[] PendingSlots = new Pending[PendingCap];
        static readonly Pending[] FlushScratch = new Pending[PendingCap];
        static int _pendingCount;
        static int _pendingSimGen;
        static MethodInfo _updateMatrices;
        static MethodInfo _doneFrame;
        static Action<object, ActorHistoryTracker> _sampleStage2;
        static Func<object, bool> _isMain;
        static Func<Vector3D> _camera;
        static Vector3D _batchCam;
        static ActorHistoryTracker _history;
        static volatile bool _sample;
        static int _frameToken;
        static int _sampledToken = -1;
        static bool _installAttempted;
        static bool _installFaulted;
        static string _installFault;

        struct Pending
        {
            public long Key;
            public int Kind;
            public Vector3D World;
            public float Radius;
            public uint RenderId;
        }

        public static bool IsInstalled { get; private set; }
        public static bool Stage2SamplerReady { get { return _sampleStage2 != null; } }
        public static bool MainViewFilterReady { get { return _isMain != null; } }
        /// <summary>True once an install was attempted and the live Render11 probe failed. Never retried.</summary>
        public static bool InstallFaulted { get { return _installFaulted; } }
        public static bool InstallAttempted { get { return _installAttempted; } }
        public static string InstallFault { get { return _installFault; } }

        public static void SetSampleGate(bool sample) { _sample = sample; }

        /// <summary>Stride so a character + tool + bones fit in <see cref="PendingCap"/> without dropping the 63-95 bone range.</summary>
        public static int BoneSampleStep(int boneCount)
        {
            if (boneCount <= 0) return 1;
            return Math.Max(1, (boneCount + 47) / 48);
        }

        public static bool IsMainCullQuery(object cullQuery)
        {
            return cullQuery != null && _isMain != null && _isMain(cullQuery);
        }

        /// <summary>Returns true once per <see cref="NotifyFrame"/> token. A second Main-view call in the same frame does not BeginFrame.</summary>
        public static bool ConsumeFrameToken()
        {
            int token = Volatile.Read(ref _frameToken);
            int seen;
            do
            {
                seen = Volatile.Read(ref _sampledToken);
                if (seen == token) return false;
            }
            while (Interlocked.CompareExchange(ref _sampledToken, token, seen) != seen);
            return true;
        }

        public static void ResetFrameTokenForTests()
        {
            _frameToken = 0;
            _sampledToken = -1;
        }

        public static string Probe(Func<string, Type> lookup)
        {
            if (lookup == null) return "lookup missing";
            Type renderer = lookup("VRage.Render11.GeometryStage2.Rendering.MyGeometryRenderer");
            Type query = lookup("VRage.Render11.Culling.MyCullQuery");
            if (renderer == null || query == null) return "type missing";
            MethodInfo matrices = Find(renderer, "UpdateMatrices", new[] { query });
            MethodInfo done = Find(renderer, "DoneFrame", Type.EmptyTypes);
            if (matrices == null || matrices.GetParameters()[0].Name != "cullQuery") return "UpdateMatrices(MyCullQuery cullQuery)";
            if (done == null || done.GetParameters().Length != 0) return "DoneFrame()";
            FieldInfo viewType = query.GetField("ViewType", All);
            Type viewEnum = lookup("VRage.Render.Scene.MyViewType");
            if (viewType == null || viewEnum == null || viewType.FieldType != viewEnum) return "MyCullQuery.ViewType";
            try { CompileStage2(lookup); }
            catch (Exception ex) { return "stage2 sampler: " + ex.GetBaseException().Message; }
            if (_camera == null) return "CameraPosition";
            if (_isMain == null) return "MyViewType.Main";
            return null;
        }

        public static bool Install(Harmony harmony, ActorHistoryTracker history, Func<string, Type> lookup, Action<string> log)
        {
            lock (InstallLock)
            {
                if (harmony == null || history == null) return false;
                if (Sync.IsDedicated || MySandboxGame.IsDedicated) return false;
                if (IsInstalled) return true;
                if (_installFaulted) return false; // one-shot: never recompile LINQ expressions or log at 60 Hz
                _installAttempted = true;
                if (lookup == null) lookup = name => AccessTools.TypeByName(name);
                string fault = Probe(lookup);
                if (fault != null)
                {
                    _installFaulted = true;
                    _installFault = fault;
                    if (log != null) log("ActorHistoryHooks not installed (latched): " + fault);
                    return false;
                }
                _history = history;
                Type query = lookup("VRage.Render11.Culling.MyCullQuery");
                _updateMatrices = Find(lookup("VRage.Render11.GeometryStage2.Rendering.MyGeometryRenderer"), "UpdateMatrices", new[] { query });
                _doneFrame = Find(lookup("VRage.Render11.GeometryStage2.Rendering.MyGeometryRenderer"), "DoneFrame", Type.EmptyTypes);
                var postfix = new HarmonyMethod(typeof(ActorHistoryHooks).GetMethod(nameof(AfterMatrices), All));
                var end = new HarmonyMethod(typeof(ActorHistoryHooks).GetMethod(nameof(AfterFrame), All));
                harmony.Patch(_updateMatrices, postfix: postfix);
                harmony.Patch(_doneFrame, postfix: end);
                IsInstalled = true;
                return true;
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                if (harmony != null)
                {
                    TryUnpatch(harmony, _updateMatrices);
                    TryUnpatch(harmony, _doneFrame);
                }
                _updateMatrices = _doneFrame = null;
                _sample = false;
                IsInstalled = false;
                lock (PendingLock) _pendingCount = 0;
            }
        }

        public static void NotifyFrame()
        {
            Interlocked.Increment(ref _frameToken);
        }

        public static void PublishLocalCharacter()
        {
            if (!_sample) return;
            try
            {
                var session = MySession.Static;
                var character = session == null ? null : session.LocalCharacter;
                if (character == null || !character.InScene || character.Closed || character.MarkedForClose)
                {
                    lock (PendingLock) _pendingCount = 0;
                    return;
                }
                long charId = character.EntityId;
                Vector3D origin = character.WorldMatrix.Translation;
                uint charRender = RenderIdOf(character);
                var item = character.LeftHandItem as MyEntity;
                bool hasTool = item != null && item.InScene && !item.Closed && !item.MarkedForClose;
                long toolId = hasTool ? item.EntityId : 0;
                Vector3D toolWorld = hasTool ? item.WorldMatrix.Translation : Vector3D.Zero;
                uint toolRender = hasTool ? RenderIdOf(item) : NoRenderId;
                Matrix[] bones = character.BoneAbsoluteTransforms;
                MatrixD world = character.WorldMatrix;
                int boneCount = bones == null ? 0 : bones.Length;
                int step = BoneSampleStep(boneCount);
                lock (PendingLock)
                {
                    int simGen = unchecked(++_pendingSimGen);
                    if (simGen == 0) simGen = unchecked(++_pendingSimGen);
                    _pendingCount = 0;
                    AddPending(ActorHistoryTracker.MakeKey(ActorHistoryTracker.KindObject, charId, 0),
                        ActorHistoryTracker.KindObject, origin, 0.55f, charRender);
                    if (hasTool)
                    {
                        AddPending(ActorHistoryTracker.MakeKey(ActorHistoryTracker.KindTool, toolId, 0),
                            ActorHistoryTracker.KindTool, toolWorld, 0.35f, toolRender);
                    }
                    for (int i = 0; i < boneCount; i += step)
                    {
                        Vector3D worldPos = Vector3D.Transform(bones[i].Translation, world);
                        AddPending(ActorHistoryTracker.MakeKey(ActorHistoryTracker.KindBone, charId, i),
                            ActorHistoryTracker.KindBone, worldPos, 0.22f, NoRenderId);
                    }
                    _pendingSimGen = simGen;
                }
            }
            catch
            {
            }
        }

        static uint RenderIdOf(MyEntity entity)
        {
            try
            {
                if (entity == null || entity.Render == null) return NoRenderId;
                uint id = entity.Render.GetRenderObjectID();
                return id == NoRenderId ? NoRenderId : id;
            }
            catch
            {
                return NoRenderId;
            }
        }
        static void AddPending(long key, int kind, Vector3D world, float radius, uint renderId)
        {
            if (_pendingCount >= PendingCap) return;
            PendingSlots[_pendingCount].Key = key;
            PendingSlots[_pendingCount].Kind = kind;
            PendingSlots[_pendingCount].World = world;
            PendingSlots[_pendingCount].Radius = radius;
            PendingSlots[_pendingCount].RenderId = renderId;
            _pendingCount++;
        }

        static void FlushPending(ActorHistoryTracker history)
        {
            // Keep the sim snapshot across sub-tick render frames. History advances only when simGen changes.
            // A live render-thread WorldMatrix replaces the sim snapshot and advances every render frame.
            int count;
            int simGen;
            lock (PendingLock)
            {
                count = _pendingCount;
                simGen = _pendingSimGen;
                for (int i = 0; i < count; i++)
                    FlushScratch[i] = PendingSlots[i];
            }
            for (int i = 0; i < count; i++)
            {
                Vector3D world = FlushScratch[i].World;
                bool retain = true;
                uint renderId = FlushScratch[i].RenderId;
                Vector3D live;
                if (renderId != NoRenderId && TaauHooks.TryReadActorWorld(renderId, out live))
                {
                    world = live;
                    retain = false;
                }
                history.RecordWorld(FlushScratch[i].Key, FlushScratch[i].Kind, world, FlushScratch[i].Radius, simGen, retain);
            }
        }

        static void AfterMatrices(object cullQuery)
        {
            try
            {
                if (!_sample || _history == null || cullQuery == null) return;
                if (_isMain == null || !_isMain(cullQuery)) return;
                bool begin = ConsumeFrameToken();
                _history.EnterBatch();
                try
                {
                    if (begin) _history.BeginFrame();
                    if (_camera != null) _batchCam = _camera();
                    FlushPending(_history);
                    if (_sampleStage2 != null) _sampleStage2(cullQuery, _history);
                }
                finally
                {
                    _history.LeaveBatch();
                }
            }
            catch
            {
            }
        }

        static void AfterFrame()
        {
            try
            {
                if (_history != null && _sample) _history.EndFrame();
            }
            catch
            {
            }
        }

        static void CompileStage2(Func<string, Type> lookup)
        {
            CompileMainView(lookup);
            Type query = lookup("VRage.Render11.Culling.MyCullQuery");
            Type results = lookup("VRage.Render11.Culling.MyCullResults");
            Type instance = lookup("VRage.Render11.GeometryStage2.Instancing.MyInstance");
            Type strategy = lookup("VRage.Render11.GeometryStage2.Instancing.MyTransformStrategy");
            FieldInfo resultsField = query.GetField("Results", All);
            FieldInfo instances = results.GetField("Instances", All);
            FieldInfo items = instances.FieldType.GetField("m_items", All);
            FieldInfo size = instances.FieldType.GetField("m_size", All);
            FieldInfo actor = instance.GetField("ActorID", All);
            FieldInfo transform = instance.GetField("TransformStrategy", All);
            FieldInfo translation = strategy.GetField("Translation", All);
            if (resultsField == null || instances == null || items == null || size == null || actor == null || transform == null || translation == null)
                throw new MissingFieldException("Actor history stage2 fields changed");

            Type render11 = lookup("VRage.Render11.GeometryStage2.Rendering.MyGeometryRenderer").Assembly.GetType("VRageRender.MyRender11");
            MemberInfo env = render11.GetField("Environment", All) ?? (MemberInfo)render11.GetProperty("Environment", All);
            Type envType = env is FieldInfo ? ((FieldInfo)env).FieldType : ((PropertyInfo)env).PropertyType;
            MemberInfo mats = envType.GetField("Matrices", All) ?? (MemberInfo)envType.GetProperty("Matrices", All);
            Type matsType = mats is FieldInfo ? ((FieldInfo)mats).FieldType : ((PropertyInfo)mats).PropertyType;
            FieldInfo cam = matsType.GetField("CameraPosition", All);
            if (cam == null || cam.FieldType != typeof(Vector3D)) throw new MissingFieldException("CameraPosition");
            Expression matsExpr = Expression.MakeMemberAccess(Expression.MakeMemberAccess(null, env), mats);
            _camera = Expression.Lambda<Func<Vector3D>>(Expression.Field(matsExpr, cam)).Compile();

            var q = Expression.Parameter(typeof(object), "query");
            var tracker = Expression.Parameter(typeof(ActorHistoryTracker), "tracker");
            var list = Expression.Field(Expression.Field(Expression.Convert(q, query), resultsField), instances);
            var count = Expression.Variable(typeof(int), "count");
            var index = Expression.Variable(typeof(int), "i");
            var array = Expression.Variable(items.FieldType, "items");
            var inst = Expression.Variable(instance, "inst");
            var loopBreak = Expression.Label("break");
            MethodInfo record = typeof(ActorHistoryHooks).GetMethod(nameof(RecordStage2), All);
            var body = Expression.Block(new[] { count, index, array, inst },
                Expression.Assign(count, Expression.Field(list, size)),
                Expression.Assign(array, Expression.Field(list, items)),
                Expression.Assign(index, Expression.Constant(0)),
                Expression.Loop(
                    Expression.IfThenElse(
                        Expression.GreaterThanOrEqual(index, count),
                        Expression.Break(loopBreak),
                        Expression.Block(
                            Expression.Assign(inst, Expression.ArrayIndex(array, index)),
                            Expression.IfThen(Expression.NotEqual(inst, Expression.Constant(null, instance)),
                                Expression.Call(record, tracker,
                                    Expression.Convert(Expression.Field(inst, actor), typeof(long)),
                                    Expression.Field(Expression.Field(inst, transform), translation))),
                            Expression.PostIncrementAssign(index))),
                    loopBreak));
            _sampleStage2 = Expression.Lambda<Action<object, ActorHistoryTracker>>(body, q, tracker).Compile();
        }

        static void CompileMainView(Func<string, Type> lookup)
        {
            Type query = lookup("VRage.Render11.Culling.MyCullQuery");
            Type viewEnum = lookup("VRage.Render.Scene.MyViewType");
            FieldInfo viewField = query == null ? null : query.GetField("ViewType", All);
            if (viewField == null || viewEnum == null || !viewEnum.IsEnum || viewField.FieldType != viewEnum)
                throw new MissingFieldException("MyCullQuery.ViewType");
            object main = Enum.Parse(viewEnum, "Main");
            if (Convert.ToInt32(main) != 1) throw new InvalidOperationException("MyViewType.Main");
            var q = Expression.Parameter(typeof(object), "query");
            Expression body = Expression.Equal(
                Expression.Field(Expression.Convert(q, query), viewField),
                Expression.Constant(main, viewField.FieldType));
            _isMain = Expression.Lambda<Func<object, bool>>(body, q).Compile();
        }

        static void RecordStage2(ActorHistoryTracker tracker, long actorId, Vector3 cameraRelative)
        {
            if (tracker == null || actorId == 0) return;
            Vector3D world = new Vector3D(
                _batchCam.X + cameraRelative.X,
                _batchCam.Y + cameraRelative.Y,
                _batchCam.Z + cameraRelative.Z);
            tracker.RecordWorld(ActorHistoryTracker.MakeKey(ActorHistoryTracker.KindObject, actorId, 0),
                ActorHistoryTracker.KindObject, world, 1.25f, 0, false);
        }

        static MethodInfo Find(Type type, string name, Type[] args)
        {
            if (type == null) return null;
            return type.GetMethod(name, All, null, args, null);
        }

        static void TryUnpatch(Harmony harmony, MethodInfo target)
        {
            if (target == null) return;
            try { harmony.Unpatch(target, HarmonyPatchType.All, harmony.Id); }
            catch { }
        }
    }
}
