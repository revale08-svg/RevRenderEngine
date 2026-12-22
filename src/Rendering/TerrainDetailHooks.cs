using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Game.Multiplayer;
using VRage;
using Tiling = VRage.MyRenderVoxelMaterialData.TilingSetup;

namespace Revale.RenderEngine
{
    public static class TerrainDetailHooks
    {
        const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const int MaterialLimit = 256; // MyVoxelMaterialsConstantBuffer.MAX_ENTRIES, byte definition indices.
        static readonly MethodInfo GatherPatch = typeof(TerrainDetailHooks).GetMethod(nameof(GatherPrefix), Static);
        static readonly MethodInfo SetPatch = typeof(TerrainDetailHooks).GetMethod(nameof(SetPrefix), Static);

        sealed class Bindings
        {
            public MethodInfo Gather, Set;
            public Type Material;
            public Func<Array> GetTable;
            public Func<HashSet<int>> GetDirty;
            public Func<Array, int, Tiling> ReadSimple, ReadStandard;
            public Action<Array, int, Tiling, Tiling> Write;
            public Action<Action> EnqueueUpdate;
        }

        struct Original
        {
            public int Index;
            public TerrainDetailScope Scope;
        }

        static Bindings _bindings;
        static Action<string> _log;
        static string _fault;
        static int _enabled, _tuned;
        static bool[] _planetary;

        // Owned by Keen's serialized material Set/Gather path, including deferred state updates.
        static readonly Original[] Originals = new Original[MaterialLimit];
        static int _originalCount;
        static Array _appliedTable;
        static bool[] _appliedMask;

        public static bool IsInstalled => Volatile.Read(ref _bindings) != null;
        public static string LastFault => Volatile.Read(ref _fault);
        public static int TunedCount => Volatile.Read(ref _tuned);

        public static bool Install(Harmony harmony, Action<string> log)
        {
            if (Sync.IsDedicated || MySandboxGame.IsDedicated) return false;
            if (IsInstalled) return true;
            _log = log;
            Bindings bindings = null;
            try
            {
                bindings = Bind(AccessTools.TypeByName);
                harmony.Patch(bindings.Set, prefix: new HarmonyMethod(SetPatch));
                harmony.Patch(bindings.Gather, prefix: new HarmonyMethod(GatherPatch));
                Volatile.Write(ref _bindings, bindings);
                return true;
            }
            catch (Exception ex)
            {
                Fault(ex);
                if (bindings != null) Remove(harmony, bindings);
                return false;
            }
        }

        public static void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled ? 1 : 0);

        public static void StartSession()
        {
            if (!IsInstalled) return;
            try
            {
                var definitions = MyDefinitionManager.Static;
                if (definitions == null) return;
                var mask = new bool[MaterialLimit];
                foreach (var material in definitions.GetVoxelMaterialDefinitions())
                    mask[material.Index] = !material.SpawnsInAsteroids && !material.IsRare;
                Volatile.Write(ref _planetary, mask);
            }
            catch (Exception ex) { Fault(ex); }
        }

        public static void EndSession() => Volatile.Write(ref _planetary, null);

        public static void ResetFault()
        {
            if (IsInstalled) Volatile.Write(ref _fault, null);
        }

        public static void Uninstall(Harmony harmony)
        {
            var bindings = Volatile.Read(ref _bindings);
            if (bindings == null) return;
            SetEnabled(false);
            EndSession();
            try
            {
                // ProcessUpdates runs after any deferred state worker has finished. Never mutate
                // a renderer material table directly from the game thread during Dispose.
                bindings.EnqueueUpdate(() =>
                {
                    Volatile.Write(ref _bindings, null);
                    try { Restore(bindings, bindings.GetTable()); }
                    catch (Exception ex) { Fault(ex); }
                    Remove(harmony, bindings);
                });
            }
            catch (Exception ex) { Fault(ex); }
        }

        static void Remove(Harmony harmony, Bindings bindings)
        {
            try { harmony.Unpatch(bindings.Gather, GatherPatch); }
            catch (Exception ex) { Fault(ex); }
            try { harmony.Unpatch(bindings.Set, SetPatch); }
            catch (Exception ex) { Fault(ex); }
        }

        // Restore before Keen updates either a subset of material IDs or the entire table.
        // The next gather will cache the newly authored values, not our previous overrides.
        static void SetPrefix()
        {
            var b = Volatile.Read(ref _bindings);
            if (b == null || _appliedTable == null) return;
            try { Restore(b, b.GetTable()); }
            catch (Exception ex) { Fault(ex); }
        }

        static void GatherPrefix()
        {
            var b = Volatile.Read(ref _bindings);
            if (b == null) return;
            var mask = Volatile.Read(ref _enabled) != 0 && LastFault == null ? Volatile.Read(ref _planetary) : null;
            if (mask == null && _appliedTable == null) return;
            try
            {
                var table = b.GetTable();
                if (ReferenceEquals(_appliedTable, table) && ReferenceEquals(_appliedMask, mask)) return;
                Restore(b, table);
                if (table == null || mask == null || table.Length == 0) return;
                _appliedTable = table;
                _appliedMask = mask;
                var dirty = b.GetDirty();
                int limit = Math.Min(table.Length, MaterialLimit);
                for (int i = 0; i < limit; i++)
                {
                    if (!mask[i]) continue;
                    Tiling simple = b.ReadSimple(table, i), standard = b.ReadStandard(table, i);
                    if (!TerrainDetailScope.TryEnter(ref simple, ref standard, out var scope)) continue;
                    dirty.Add(i);
                    Originals[_originalCount++] = new Original { Index = i, Scope = scope };
                    b.Write(table, i, simple, standard);
                }
                Volatile.Write(ref _tuned, _originalCount);
            }
            catch (Exception ex)
            {
                Fault(ex);
                try { Restore(b, b.GetTable()); }
                catch (Exception rollback) { Fault(rollback); }
            }
        }

        static void Restore(Bindings b, Array current)
        {
            if (_originalCount != 0 && ReferenceEquals(_appliedTable, current))
            {
                var dirty = b.GetDirty();
                while (_originalCount != 0)
                {
                    ref Original original = ref Originals[_originalCount - 1];
                    dirty.Add(original.Index);
                    original.Scope.Restore(out var simple, out var standard);
                    b.Write(current, original.Index, simple, standard);
                    _originalCount--;
                }
            }
            _originalCount = 0;
            _appliedTable = null;
            _appliedMask = null;
            Volatile.Write(ref _tuned, 0);
        }

        static void Fault(Exception ex)
        {
            string message = "Terrain detail: " + ex.Message;
            if (Interlocked.CompareExchange(ref _fault, message, null) != null) return;
            try { _log?.Invoke(message); }
            catch { }
        }

        static Bindings Bind(Func<string, Type> lookup)
        {
            // SE 1.211 renamed the old MyVoxelMaterials1/MyVoxelMaterial1 path. Both the
            // shared voxel CB and individual debris proxies copy these same tiling structs.
            var type = lookup("VRageRender.MyVoxelMaterials");
            var table = type.GetField("Table", Static);
            var b = new Bindings
            {
                Gather = RequireVoid(type, "OnResourcesGather", Type.EmptyTypes),
                Set = RequireVoid(type, "Set", new[] { typeof(MyRenderVoxelMaterialData[]), typeof(bool) }),
                Material = table.FieldType.GetElementType(),
                GetTable = Expression.Lambda<Func<Array>>(Expression.Convert(Expression.Field(null, table), typeof(Array))).Compile(),
                GetDirty = Expression.Lambda<Func<HashSet<int>>>(Expression.Field(null, type.GetField("m_dirtyMaterials", Static))).Compile(),
                EnqueueUpdate = (Action<Action>)RequireVoid(lookup("VRageRender.MyRender11"), "EnqueueUpdate", new[] { typeof(Action) })
                    .CreateDelegate(typeof(Action<Action>)),
            };
            var array = Expression.Parameter(typeof(Array), "table");
            var index = Expression.Parameter(typeof(int), "index");
            var element = Expression.ArrayAccess(Expression.Convert(array, table.FieldType), index);
            var simple = Expression.Field(element, "SimpleTilingSetup");
            var standard = Expression.Field(element, "StandardTilingSetup");
            var simpleValue = Expression.Parameter(typeof(Tiling), "simple");
            var standardValue = Expression.Parameter(typeof(Tiling), "standard");
            b.ReadSimple = Expression.Lambda<Func<Array, int, Tiling>>(simple, array, index).Compile();
            b.ReadStandard = Expression.Lambda<Func<Array, int, Tiling>>(standard, array, index).Compile();
            b.Write = Expression.Lambda<Action<Array, int, Tiling, Tiling>>(
                Expression.Block(Expression.Assign(simple, simpleValue), Expression.Assign(standard, standardValue)),
                array, index, simpleValue, standardValue).Compile();
            return b;
        }

        static MethodInfo RequireVoid(Type type, string name, Type[] parameters)
        {
            var method = type.GetMethod(name, Static, null, parameters, null);
            if (method == null || method.ReturnType != typeof(void)) throw new MissingMethodException(type.FullName, name);
            return method;
        }

        public static void ProbeTargets(Assembly render11, Assembly game)
        {
            var b = Bind(name => render11.GetType(name, throwOnError: true));
            if (typeof(MyDefinitionManager).Assembly != game || typeof(MyDefinitionManager).GetMethod("GetVoxelMaterialDefinitions", Type.EmptyTypes) == null)
                throw new MissingMethodException("Voxel material definitions");
            var table = Array.CreateInstance(b.Material, 1);
            var simple = new Tiling { Far1Distance = 12f, Far1Scale = 50f };
            var standard = new Tiling { Far1Distance = 12f, Far1Scale = 120f };
            b.Write(table, 0, simple, standard);
            if (b.ReadSimple(table, 0).Far1Scale != 50f || b.ReadStandard(table, 0).Far1Scale != 120f)
                throw new InvalidOperationException("Voxel material delegate did not write through the table element.");

            var authored = new Tiling
            {
                InitialScale = 2f, InitialDistance = 8f, ScaleMultiplier = 3f, DistanceMultiplier = 4f,
                Far1Distance = 12f, Far1Scale = 50f, Far2Distance = 30f, Far2Scale = 90f,
                Far3Distance = 70f, Far3Scale = 200f, TilingScale = 0.5f, ExtensionDetailScale = 7f,
            };
            var smoothed = authored;
            if (!TerrainDetailPolicyCore.TrySmooth(ref smoothed) || smoothed._padding1 != TerrainDetailPolicyCore.Route5BEnabledFlag
                || TerrainDetailPolicyCore.TrySmooth(ref smoothed) || !SameAuthored(authored, smoothed))
                throw new InvalidOperationException("Route 5B gate must only set _padding1 and be idempotent.");
            b.Write(table, 0, smoothed, smoothed);
            if (b.ReadSimple(table, 0)._padding1 != TerrainDetailPolicyCore.Route5BEnabledFlag
                || b.ReadStandard(table, 0)._padding1 != TerrainDetailPolicyCore.Route5BEnabledFlag
                || !SameAuthored(authored, b.ReadSimple(table, 0)) || !SameAuthored(authored, b.ReadStandard(table, 0)))
                throw new InvalidOperationException("Route 5B _padding1 did not round-trip through the voxel material table.");
            var simpleCopy = authored;
            var standardCopy = authored;
            if (!TerrainDetailScope.TryEnter(ref simpleCopy, ref standardCopy, out var scope))
                throw new InvalidOperationException("Route 5B scope did not engage.");
            scope.Restore(out simpleCopy, out standardCopy);
            if (simpleCopy._padding1 != 0f || standardCopy._padding1 != 0f)
                throw new InvalidOperationException("Route 5B scope did not restore _padding1.");
        }

        static bool SameAuthored(Tiling a, Tiling c) =>
            a.InitialScale == c.InitialScale && a.InitialDistance == c.InitialDistance
            && a.ScaleMultiplier == c.ScaleMultiplier && a.DistanceMultiplier == c.DistanceMultiplier
            && a.Far1Distance == c.Far1Distance && a.Far1Scale == c.Far1Scale
            && a.Far2Distance == c.Far2Distance && a.Far2Scale == c.Far2Scale
            && a.Far3Distance == c.Far3Distance && a.Far3Scale == c.Far3Scale
            && a.TilingScale == c.TilingScale && a.ExtensionDetailScale == c.ExtensionDetailScale;
    }
}
