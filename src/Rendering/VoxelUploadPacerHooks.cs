using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;
using VRageRender.Voxels;

namespace Revale.RenderEngine
{
    public static class VoxelUploadPacerHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        static readonly object InstallLock = new object();
        static readonly MethodInfo Gate = typeof(VoxelUploadPacerHooks).GetMethod(nameof(CanDequeueNext));
        static MethodInfo _updateQueued, _processUpdates;
        static Func<object, bool> _isUnloaded, _hasLoadedListeners, _isFade;
        static Func<object, int> _queueCount;
        static Action<string> _log;
        static string _lastFault;
        static volatile bool _enabled;
        static float _budgetMs = VoxelUploadPolicyCore.DefaultBudgetMs;
        static int _maxCells = VoxelUploadPolicyCore.DefaultMaxCellsPerFrame;
        static bool _rewriteApplied;
        static long _totalCells, _slicedFrames;
        static double _peakMs;
        static int _maxQueue, _lastFrameCells;
        [ThreadStatic] static bool _inUpdateQueued;
        [ThreadStatic] static bool _frameSliced;
        [ThreadStatic] static int _frameCells;
        [ThreadStatic] static int _clipmapCells;
        [ThreadStatic] static long _frameStartTicks;

        public static bool IsInstalled { get; private set; }
        public static string LastFault { get { return Volatile.Read(ref _lastFault); } }
        public static void ResetFault() { if (IsInstalled) Volatile.Write(ref _lastFault, null); }

        public static void SetEnabled(bool enabled) { _enabled = enabled; }
        public static void SetConfig(bool enabled, float budgetMs, int maxCellsPerFrame)
        {
            Volatile.Write(ref _budgetMs, budgetMs);
            Volatile.Write(ref _maxCells, maxCellsPerFrame);
            _enabled = enabled;
        }

        public static VoxelUploadTelemetry GetTelemetry()
        {
            return new VoxelUploadTelemetry
            {
                TotalCellsUploaded = Interlocked.Read(ref _totalCells),
                SlicedFrames = Interlocked.Read(ref _slicedFrames),
                PeakSliceMs = Volatile.Read(ref _peakMs),
                MaxDeferredQueueDepth = Volatile.Read(ref _maxQueue),
                LastFrameCells = Volatile.Read(ref _lastFrameCells)
            };
        }

        public static void ProbeTargets(Assembly render11, Assembly vrageGame)
        {
            Type actorType = render11.GetType("VRage.Render11.GeometryStage.Voxel.MyRenderVoxelActor", true);
            Type clipmapType = vrageGame.GetType("VRage.Voxels.Clipmap.MyVoxelClipmap", true);
            MethodInfo update = actorType.GetMethod("UpdateQueued", All, null, Type.EmptyTypes, null);
            MethodInfo process = clipmapType.GetMethod("ProcessUpdates", All, null, Type.EmptyTypes, null);
            if (update == null || !update.IsStatic || update.ReturnType != typeof(void)
                || process == null || process.IsStatic || process.ReturnType != typeof(void))
                throw new MissingMethodException("Voxel upload targets changed");

            var obj = Expression.Parameter(typeof(object), "clipmap");
            var clipmap = Expression.Convert(obj, clipmapType);
            var queue = Expression.Field(clipmap, "m_cellRenderUpdates");
            var loaded = Expression.Field(clipmap, "m_loaded");
            var actor = Expression.Property(clipmap, "Actor");
            var unloaded = Expression.Lambda<Func<object, bool>>(Expression.Property(clipmap, "IsUnloaded"), obj).Compile();
            var listeners = Expression.Lambda<Func<object, bool>>(
                Expression.NotEqual(loaded, Expression.Constant(null, loaded.Type)), obj).Compile();
            var fade = Expression.Lambda<Func<object, bool>>(Expression.AndAlso(
                Expression.NotEqual(actor, Expression.Constant(null, actor.Type)),
                Expression.Equal(Expression.Property(actor, "TransitionMode"),
                    Expression.Constant(MyVoxelActorTransitionMode.Fade))), obj).Compile();
            var count = Expression.Lambda<Func<object, int>>(Expression.Property(queue, "Count"), obj).Compile();
            int matches;
            RewriteProcessUpdatesIl(PatchProcessor.GetOriginalInstructions(process), Gate, out matches);
            if (matches != 1) throw new InvalidOperationException("ProcessUpdates dequeue IL mismatch: " + matches);
            _updateQueued = update;
            _processUpdates = process;
            _isUnloaded = unloaded;
            _hasLoadedListeners = listeners;
            _isFade = fade;
            _queueCount = count;
        }

        public static bool Install(Harmony harmony, Action<string> log)
        {
            lock (InstallLock)
            {
                if (harmony == null || Sync.IsDedicated || MySandboxGame.IsDedicated) return false;
                if (IsInstalled) return true;
                _log = log;
                _lastFault = null;
                try
                {
                    ProbeTargets(AccessTools.TypeByName("VRage.Render11.GeometryStage.Voxel.MyRenderVoxelActor").Assembly,
                        AccessTools.TypeByName("VRage.Voxels.Clipmap.MyVoxelClipmap").Assembly);
                    harmony.Patch(_updateQueued, prefix: Hook(nameof(UpdateQueuedPrefix)), finalizer: Hook(nameof(UpdateQueuedFinalizer)));
                    _rewriteApplied = false;
                    harmony.Patch(_processUpdates, prefix: Hook(nameof(ProcessUpdatesPrefix)), transpiler: Hook(nameof(Transpiler)));
                    if (!_rewriteApplied) throw new InvalidOperationException("ProcessUpdates transpiler left vanilla IL intact");
                    IsInstalled = true;
                    return true;
                }
                catch (Exception ex)
                {
                    Fault(ex.Message);
                    Uninstall(harmony);
                    return false;
                }
            }
        }

        static HarmonyMethod Hook(string name) { return new HarmonyMethod(typeof(VoxelUploadPacerHooks).GetMethod(name, All)); }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                _enabled = false;
                Unpatch(harmony, _processUpdates, nameof(Transpiler));
                Unpatch(harmony, _processUpdates, nameof(ProcessUpdatesPrefix));
                Unpatch(harmony, _updateQueued, nameof(UpdateQueuedPrefix));
                Unpatch(harmony, _updateQueued, nameof(UpdateQueuedFinalizer));
                IsInstalled = false;
            }
        }

        static void Unpatch(Harmony harmony, MethodInfo target, string name)
        {
            if (harmony == null || target == null) return;
            try { harmony.Unpatch(target, typeof(VoxelUploadPacerHooks).GetMethod(name, All)); }
            catch (Exception ex) { Fault(ex.Message); }
        }

        static void UpdateQueuedPrefix()
        {
            try
            {
                _frameCells = 0;
                _clipmapCells = 0;
                _frameSliced = false;
                _frameStartTicks = Stopwatch.GetTimestamp();
                _inUpdateQueued = true;
            }
            catch (Exception ex) { _inUpdateQueued = false; Fault(ex.Message); }
        }

        // Void finalizer preserves Keen's exception while always releasing the thread-local bracket.
        static void UpdateQueuedFinalizer()
        {
            try
            {
                if (!_inUpdateQueued) return;
                double elapsed = ElapsedMs();
                double peak = Volatile.Read(ref _peakMs);
                while (elapsed > peak)
                {
                    double previous = Interlocked.CompareExchange(ref _peakMs, elapsed, peak);
                    if (previous == peak) break;
                    peak = previous;
                }
                if (_frameSliced) Interlocked.Increment(ref _slicedFrames);
                Volatile.Write(ref _lastFrameCells, _frameCells);
            }
            catch (Exception ex) { Fault(ex.Message); }
            finally { _inUpdateQueued = false; }
        }

        static void ProcessUpdatesPrefix() { _clipmapCells = 0; }
        static double ElapsedMs() { return (Stopwatch.GetTimestamp() - _frameStartTicks) * (1000.0 / Stopwatch.Frequency); }

        public static bool CanDequeueNext(object clipmapObj)
        {
            // Outside the render bracket (notably Unload) always drain without touching delegates.
            if (!_inUpdateQueued || LastFault != null) return true;
            try
            {
                int queued = _queueCount(clipmapObj);
                // Let the original TryDequeue observe empty without counting a phantom upload/slice.
                if (queued <= 0) return true;
                bool keepGoing = VoxelUploadPolicyCore.ShouldContinueDequeue(_enabled, true,
                    _isUnloaded(clipmapObj), _hasLoadedListeners(clipmapObj), _isFade(clipmapObj),
                    _clipmapCells, _frameCells, ElapsedMs(), Volatile.Read(ref _budgetMs), Volatile.Read(ref _maxCells));
                if (keepGoing)
                {
                    // ProcessUpdates is the render-thread consumer under the clipmap lock.
                    ++_clipmapCells;
                    ++_frameCells;
                    Interlocked.Increment(ref _totalCells);
                }
                else
                {
                    _frameSliced = true;
                    int max = Volatile.Read(ref _maxQueue);
                    while (queued > max)
                    {
                        int previous = Interlocked.CompareExchange(ref _maxQueue, queued, max);
                        if (previous == max) break;
                        max = previous;
                    }
                }
                return keepGoing;
            }
            catch (Exception ex) { Fault(ex.Message); return true; }
        }

        public static IEnumerable<CodeInstruction> RewriteProcessUpdatesIl(IEnumerable<CodeInstruction> instructions,
            MethodInfo canDequeueMethod, out int matchCount)
        {
            // Offline labels are symbolic. The live transpiler supplies its own emission generator below.
            var generator = new DynamicMethod("VoxelUploadProbe", typeof(void), Type.EmptyTypes).GetILGenerator();
            return Rewrite(instructions, canDequeueMethod, generator, out matchCount);
        }

        static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,
            MethodInfo canDequeueMethod, ILGenerator generator, out int matchCount)
        {
            var original = new List<CodeInstruction>(instructions);
            matchCount = 0;
            int call = -1;
            for (int i = 0; i < original.Count; ++i)
            {
                MethodInfo method = original[i].operand as MethodInfo;
                if ((original[i].opcode == OpCodes.Callvirt || original[i].opcode == OpCodes.Call)
                    && method != null && method.Name == "TryDequeue" && method.DeclaringType != null
                    && method.DeclaringType.Name.Contains("MyConcurrentQueue"))
                { ++matchCount; call = i; }
            }
            if (matchCount != 1) return original;
            matchCount = 0; // A unique name alone is insufficient: reject malformed stack/branch shapes.
            if (call < 3 || call + 2 >= original.Count || canDequeueMethod == null
                || !canDequeueMethod.IsStatic || canDequeueMethod.ReturnType != typeof(bool)) return original;
            ParameterInfo[] gateArgs = canDequeueMethod.GetParameters();
            MethodInfo dequeue = (MethodInfo)original[call].operand;
            ParameterInfo[] dequeueArgs = dequeue.GetParameters();
            int header = call - 3;
            FieldInfo field = original[header + 1].operand as FieldInfo;
            if (gateArgs.Length != 1 || gateArgs[0].ParameterType != typeof(object)
                || dequeue.IsStatic || dequeue.ReturnType != typeof(bool) || dequeueArgs.Length != 1 || !dequeueArgs[0].ParameterType.IsByRef
                || original[header].opcode != OpCodes.Ldarg_0 || original[header + 1].opcode != OpCodes.Ldfld
                || field == null || field.Name != "m_cellRenderUpdates" || field.FieldType != dequeue.DeclaringType
                || (original[header + 2].opcode != OpCodes.Ldloca && original[header + 2].opcode != OpCodes.Ldloca_S)) return original;
            CodeInstruction branch = original[call + 1];
            bool bottom = branch.opcode == OpCodes.Brtrue || branch.opcode == OpCodes.Brtrue_S;
            bool top = branch.opcode == OpCodes.Brfalse || branch.opcode == OpCodes.Brfalse_S;
            if ((!bottom && !top) || !(branch.operand is Label)) return original;
            // Never redirect a jump into the argument stack or cross an exception-region boundary.
            for (int i = header; i <= call + 2; ++i)
            {
                if (original[i].blocks.Count != 0) return original;
                if (i > header && i <= call + 1 && original[i].labels.Count != 0) return original;
            }
            Label branchTarget = (Label)branch.operand;
            int targetIndex = -1;
            var used = new HashSet<Label>();
            for (int i = 0; i < original.Count; ++i)
            {
                foreach (Label label in original[i].labels)
                {
                    used.Add(label);
                    if (label.Equals(branchTarget)) targetIndex = i;
                }
                if (original[i].operand is Label) used.Add((Label)original[i].operand);
                Label[] targets = original[i].operand as Label[];
                if (targets != null) foreach (Label label in targets) used.Add(label);
            }
            if (targetIndex < 0 || (bottom && targetIndex >= header) || (top && targetIndex <= call + 1)) return original;
            Label exit = branchTarget;
            if (bottom)
            {
                do { exit = generator.DefineLabel(); } while (used.Contains(exit));
            }
            var result = new List<CodeInstruction>(original.Count + 3);
            for (int i = 0; i < original.Count; ++i)
            {
                // Copy before moving metadata: the caller's instruction graph remains untouched.
                var instruction = new CodeInstruction(original[i]);
                // Growth can push any existing short branch out of range.
                instruction.opcode = LongBranch(instruction.opcode);
                if (i == header)
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0);
                    load.labels.AddRange(instruction.labels);
                    instruction.labels.Clear();
                    result.Add(load);
                    result.Add(new CodeInstruction(OpCodes.Call, canDequeueMethod));
                    result.Add(new CodeInstruction(OpCodes.Brfalse, exit));
                }
                if (bottom && i == call + 2) instruction.labels.Add(exit);
                result.Add(instruction);
            }
            matchCount = 1;
            return result;
        }

        static OpCode LongBranch(OpCode op)
        {
            if (op == OpCodes.Br_S) return OpCodes.Br;
            if (op == OpCodes.Brfalse_S) return OpCodes.Brfalse;
            if (op == OpCodes.Brtrue_S) return OpCodes.Brtrue;
            if (op == OpCodes.Beq_S) return OpCodes.Beq;
            if (op == OpCodes.Bge_S) return OpCodes.Bge;
            if (op == OpCodes.Bge_Un_S) return OpCodes.Bge_Un;
            if (op == OpCodes.Bgt_S) return OpCodes.Bgt;
            if (op == OpCodes.Bgt_Un_S) return OpCodes.Bgt_Un;
            if (op == OpCodes.Ble_S) return OpCodes.Ble;
            if (op == OpCodes.Ble_Un_S) return OpCodes.Ble_Un;
            if (op == OpCodes.Blt_S) return OpCodes.Blt;
            if (op == OpCodes.Blt_Un_S) return OpCodes.Blt_Un;
            if (op == OpCodes.Bne_Un_S) return OpCodes.Bne_Un;
            if (op == OpCodes.Leave_S) return OpCodes.Leave;
            return op;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var original = new List<CodeInstruction>(instructions);
            try
            {
                int matches;
                var result = Rewrite(original, Gate, generator, out matches);
                _rewriteApplied = matches == 1;
                if (!_rewriteApplied) Fault("ProcessUpdates IL mismatch; vanilla loop retained");
                return result;
            }
            catch (Exception ex) { _rewriteApplied = false; Fault(ex.Message); return original; }
        }

        static void Fault(string message)
        {
            if (Interlocked.CompareExchange(ref _lastFault, message, null) != null) return;
            _enabled = false;
            try { if (_log != null) _log("VoxelUploadPacer fault: " + message); } catch { }
        }
    }
}
