using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Lights;
using Sandbox.Game.World;
using VRage.Collections;
using VRage.Game.Entity;
using VRage.Game.Utils;
using VRage.Generics;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Game-thread feeders for BT-1A / BT-1B.
    ///  * Planet snapshot (BT-1B): UpdateGameThread (~10 Hz from Plugin.Update) copies MyPlanets.GetPlanets() into an immutable
    ///    lock-swapped double buffer; Render Thread 1 reads ONLY CopySnapshot and never touches MyPlanet.
    ///  * Point-light RoomId tagger (BT-1A): a 4 Hz scan of lighting blocks within 180 m resolves each MyLight's sealed-room id through
    ///    RevaleWeather's AppDomain delegate "RevaleWeather/RoomIdLookup/1" (Func&lt;long gridId, int x, int y, int z, int roomId&gt;) into
    ///    _lightRoomIds (renderObjectId -> roomId). A Priority.Last Prefix on MyRenderProxy.UpdateRenderLight (after RevaleWeather's
    ///    default-priority Prefix wrote _pad.X, before the message is enqueued) writes ONLY data.PointLight._pad.Y. When a light's room
    ///    id changes (door sealed / opened) the light is re-pushed once via MyLight.MarkPositionDirty + UpdateLight.
    /// </summary>
    public static class EclipseAndRoomLightHooks
    {
        public const string HarmonyId = "rev.renderengine.roomlights";
        public const string RoomIdLookupKey = "RevaleWeather/RoomIdLookup/1";

        const int MaxPlanets = 128;
        const double LightScanRadiusMeters = 180.0;
        static readonly long LightScanIntervalTicks = Stopwatch.Frequency / 4;

        static readonly object InstallLock = new object();
        static readonly object SnapLock = new object();
        static readonly MethodInfo PrefixMethod = typeof(EclipseAndRoomLightHooks).GetMethod(nameof(UpdateRenderLightPrefix), BindingFlags.Static | BindingFlags.NonPublic);

        // ---- planet snapshot (BT-1B) ----
        static PlanetSphereInput[] _front = new PlanetSphereInput[MaxPlanets];
        static PlanetSphereInput[] _back = new PlanetSphereInput[MaxPlanets];
        static int _frontCount;

        // ---- light tagger (BT-1A) ----
        static readonly ConcurrentDictionary<uint, float> _lightRoomIds = new ConcurrentDictionary<uint, float>();
        static readonly Dictionary<uint, int> _seenGen = new Dictionary<uint, int>(); // game thread only
        static readonly Dictionary<uint, WeakReference<MyLight>> _taggedLights = new Dictionary<uint, WeakReference<MyLight>>(); // game thread only
        static readonly List<uint> _staleScratch = new List<uint>(16);                // game thread only
        static readonly List<MyEntity> _entityScratch = new List<MyEntity>(32);        // game thread only
        static readonly List<MyCubeGrid> _gridScratch = new List<MyCubeGrid>(32);      // game thread only
        static readonly List<MyLight> _activeLightsScratch = new List<MyLight>(256);   // game thread only
        static int _scanGen;
        static long _nextScanTicks;
        static int _tagCount;
        static long _pushCount;
        static long _prefixFaults;

        static volatile Func<bool> _roomEnabled;
        static volatile Func<bool> _eclipseEnabled;
        static volatile Action<string> _log;
        static volatile bool _roomActive;
        static volatile bool _prefixInstalled;
        static Func<MyLightingBlock, MyLightingLogic> _getLogic;
        static Func<MyObjectsPool<MyLight>> _getLightsPool;
        static MethodBase _patchedTarget;

        public static bool PrefixInstalled { get { return _prefixInstalled; } }
        public static int TaggedLightCount { get { return Volatile.Read(ref _tagCount); } }
        public static long PushCount { get { return Interlocked.Read(ref _pushCount); } }
        public static long PrefixFaults { get { return Interlocked.Read(ref _prefixFaults); } }
        public static int SnapshotPlanetCount { get { lock (SnapLock) { return _frontCount; } } }

        /// <summary>
        /// Registers the feature switches (always, so the planet snapshot works even if the light Prefix cannot be installed) and installs
        /// the Priority.Last UpdateRenderLight Prefix. Returns false only when the Prefix is unavailable (eclipses still work).
        /// </summary>
        public static bool Install(Harmony harmony, Func<bool> roomIsolationEnabled, Func<bool> eclipseEnabled, Action<string> log)
        {
            if (harmony == null || roomIsolationEnabled == null || eclipseEnabled == null)
                return false;
            lock (InstallLock)
            {
                _roomEnabled = roomIsolationEnabled;
                _eclipseEnabled = eclipseEnabled;
                _log = log;
                if (_prefixInstalled)
                    return true;
                try
                {
                    FieldInfo field = typeof(MyLightingBlock).GetField("m_lightingLogic", BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo target = typeof(MyRenderProxy).GetMethod("UpdateRenderLight", BindingFlags.Public | BindingFlags.Static);
                    if (field == null || target == null || PrefixMethod == null)
                    {
                        Report(log, "RoomLightHooks: missing target (m_lightingLogic=" + (field != null) + ", UpdateRenderLight=" + (target != null) + ")");
                        return false;
                    }

                    ParameterExpression p = Expression.Parameter(typeof(MyLightingBlock), "b");
                    _getLogic = Expression.Lambda<Func<MyLightingBlock, MyLightingLogic>>(Expression.Field(p, field), p).Compile();

                    // Optional fail-soft accessor for Sandbox.Game.Lights.MyLights.m_preallocatedLights so
                    // unparented world-space mod/script lights (e.g. non-MyLightingBlock blocks) also get BT-1A room isolation.
                    FieldInfo poolField = typeof(MyLights).GetField("m_preallocatedLights", BindingFlags.NonPublic | BindingFlags.Static);
                    if (poolField != null && poolField.FieldType == typeof(MyObjectsPool<MyLight>))
                    {
                        _getLightsPool = Expression.Lambda<Func<MyObjectsPool<MyLight>>>(Expression.Field(null, poolField)).Compile();
                    }
                    else
                    {
                        _getLightsPool = null;
                    }

                    harmony.Patch(target, prefix: new HarmonyMethod(PrefixMethod) { priority = Priority.Last });
                    _patchedTarget = target;
                    _prefixInstalled = true;
                    return true;
                }
                catch (Exception ex)
                {
                    Report(log, "RoomLightHooks install failed: " + ex.Message);
                    _prefixInstalled = false;
                    return false;
                }
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                _prefixInstalled = false;
                _roomActive = false;
                try
                {
                    if (harmony != null && _patchedTarget != null)
                        harmony.Unpatch(_patchedTarget, PrefixMethod);
                }
                catch (Exception ex)
                {
                    Report(_log, "RoomLightHooks uninstall: " + ex.Message);
                }

                _patchedTarget = null;
                _getLightsPool = null;
                _roomEnabled = null;
                _eclipseEnabled = null;
                Reset();
            }
        }

        /// <summary>Session unload: drops the planet snapshot and every light tag (no re-push; the world is going away).</summary>
        public static void Reset()
        {
            lock (SnapLock) { _frontCount = 0; }
            ClearTags(pushZeroToGpu: false);
        }

        /// <summary>Thread-safe lookup of a light's sealed-room id (0 = untagged / exterior) for BT-1A and Route 4C.</summary>
        public static float TryGetLightRoomId(uint renderId)
        {
            if (!_roomActive || renderId == uint.MaxValue)
                return 0f;
            float id;
            return _lightRoomIds.TryGetValue(renderId, out id) ? id : 0f;
        }

        /// <summary>Render-thread-safe copy of the immutable snapshot into a caller-owned reusable list (zero allocation after warm-up).</summary>
        public static int CopySnapshot(List<PlanetSphereInput> dest)
        {
            if (dest == null)
                return 0;
            dest.Clear();
            lock (SnapLock)
            {
                PlanetSphereInput[] src = _front;
                int n = _frontCount;
                for (int i = 0; i < n; i++)
                    dest.Add(src[i]);
                return n;
            }
        }

        /// <summary>Game thread (~10 Hz from Plugin.Update). Never throws.</summary>
        public static void UpdateGameThread()
        {
            try
            {
                if (MySession.Static == null)
                {
                    Reset();
                    _roomActive = false;
                    return;
                }

                Func<bool> eclipse = _eclipseEnabled;
                if (eclipse != null && eclipse())
                    SnapshotPlanets();
                else
                    lock (SnapLock) { _frontCount = 0; }

                Func<bool> room = _roomEnabled;
                bool roomOn = room != null && _prefixInstalled && room();
                _roomActive = roomOn;
                if (!roomOn)
                {
                    ClearTags(pushZeroToGpu: true);
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                if (now < _nextScanTicks)
                    return;
                _nextScanTicks = now + LightScanIntervalTicks;
                ScanLights();
            }
            catch (Exception ex)
            {
                Report(_log, "RoomLightHooks.UpdateGameThread: " + ex.Message);
            }
        }

        static void SnapshotPlanets()
        {
            List<MyPlanet> planets = MyPlanets.GetPlanets();
            int n = 0;
            PlanetSphereInput[] back = _back;
            if (planets != null)
            {
                for (int i = 0; i < planets.Count && n < MaxPlanets; i++)
                {
                    MyPlanet planet = planets[i];
                    if (planet == null || planet.Closed || planet.MarkedForClose || planet.PositionComp == null)
                        continue;
                    back[n].EntityId = planet.EntityId;
                    back[n].CenterWorld = planet.PositionComp.WorldMatrixRef.Translation;
                    back[n].AverageRadius = planet.AverageRadius;
                    back[n].AtmosphereRadius = planet.AtmosphereRadius;
                    back[n].HasAtmosphere = planet.HasAtmosphere;
                    n++;
                }
            }

            lock (SnapLock)
            {
                _back = _front;
                _front = back;
                _frontCount = n;
            }
        }

        static void ScanLights()
        {
            var lookup = AppDomain.CurrentDomain.GetData(RoomIdLookupKey) as Func<long, int, int, int, int>;
            Func<MyLightingBlock, MyLightingLogic> getLogic = _getLogic;
            MyCamera camera = MySector.MainCamera;
            if (lookup == null || getLogic == null || camera == null)
            {
                ClearTags(pushZeroToGpu: true);
                return;
            }

            int gen = ++_scanGen;
            var sphere = new BoundingSphereD(camera.Position, LightScanRadiusMeters);
            _entityScratch.Clear();
            _gridScratch.Clear();
            MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, _entityScratch, MyEntityQueryType.Both);

            for (int e = 0; e < _entityScratch.Count; e++)
            {
                MyCubeGrid grid = _entityScratch[e] as MyCubeGrid;
                if (grid == null || grid.Closed || grid.MarkedForClose || !grid.InScene)
                    continue;
                _gridScratch.Add(grid);

                long gridId = grid.EntityId;
                ListReader<MyCubeBlock> fat = grid.GetFatBlocks();
                for (int b = 0; b < fat.Count; b++)
                {
                    MyLightingBlock block = fat[b] as MyLightingBlock;
                    if (block == null || block.Closed || block.MarkedForClose)
                        continue;
                    MyLightingLogic logic = getLogic(block);
                    if (logic == null)
                        continue;

                    List<MyLight> lights = logic.Lights;
                    for (int l = 0; l < lights.Count; l++)
                    {
                        MyLight light = lights[l];
                        if (light == null || light.RenderObjectID == uint.MaxValue)
                            continue;

                        Vector3D pos = light.Position + (Vector3D)light.ReflectorDirection * light.PointLightOffset;
                        Vector3I cell = (light.ParentID != uint.MaxValue)
                            ? Vector3I.Round(pos * grid.GridSizeR)
                            : grid.WorldToGridInteger(pos);
                        int room = lookup(gridId, cell.X, cell.Y, cell.Z);
                        if (room <= 0)
                        {
                            Vector3I blockCell = block.Position;
                            room = lookup(gridId, blockCell.X, blockCell.Y, blockCell.Z);
                        }

                        ApplyTag(light, RoomLightPolicyCore.EncodeRoomIdToPadY(room), gen);
                    }
                }
            }

            _entityScratch.Clear();

            // Pass 2 (v0.9.3): tag unparented world-space MyLights (custom/mod script lights, e.g. MySoundBlock-based fixtures)
            // whose world position falls inside any nearby sealed room (including small-grid fixtures parked inside large-grid hangars).
            ScanWorldSpaceScriptLights(lookup, gen);
            _gridScratch.Clear();

            // Lights that left the scan radius / were removed: drop their tag and re-push GPU _pad.Y = 0 via RemoveTag.
            _staleScratch.Clear();
            foreach (KeyValuePair<uint, int> kv in _seenGen)
                if (kv.Value != gen)
                    _staleScratch.Add(kv.Key);
            for (int i = 0; i < _staleScratch.Count; i++)
                RemoveTag(_staleScratch[i]);
            _staleScratch.Clear();
        }

        static void ScanWorldSpaceScriptLights(Func<long, int, int, int, int> lookup, int gen)
        {
            Func<MyObjectsPool<MyLight>> getPool = _getLightsPool;
            if (getPool == null || _gridScratch.Count == 0)
                return;

            MyObjectsPool<MyLight> pool = getPool();
            if (pool == null)
                return;

            _activeLightsScratch.Clear();
            using (pool.ActiveLock.Acquire())
            {
                foreach (MyLight light in pool.ActiveWithoutLock)
                {
                    if (light != null && light.RenderObjectID != uint.MaxValue && light.ParentID == uint.MaxValue
                        && (light.LightOn || light.ReflectorOn))
                    {
                        _activeLightsScratch.Add(light);
                    }
                }
            }

            int gridCount = _gridScratch.Count;
            int lightCount = _activeLightsScratch.Count;
            for (int i = 0; i < lightCount; i++)
            {
                MyLight light = _activeLightsScratch[i];
                uint id = light.RenderObjectID;
                if (id == uint.MaxValue)
                    continue;
                int seen;
                if (_seenGen.TryGetValue(id, out seen) && seen == gen)
                    continue;

                Vector3D primaryPos;
                Vector3D fallbackPos;
                bool hasFallback;
                RoomLightPolicyCore.ComputeWorldLightSamplePositions(
                    light.Position,
                    light.ReflectorDirection,
                    light.PointLightOffset,
                    light.ReflectorOn,
                    out primaryPos,
                    out fallbackPos,
                    out hasFallback);

                int room = 0;
                for (int g = 0; g < gridCount; g++)
                {
                    MyCubeGrid grid = _gridScratch[g];
                    if (grid.PositionComp == null)
                        continue;

                    BoundingBoxD aabb = grid.PositionComp.WorldAABB;
                    bool inPrimary = aabb.Contains(primaryPos) != ContainmentType.Disjoint;
                    bool inFallback = hasFallback && aabb.Contains(fallbackPos) != ContainmentType.Disjoint;
                    if (!inPrimary && !inFallback)
                        continue;

                    long gridId = grid.EntityId;
                    if (inPrimary)
                    {
                        Vector3I cell = grid.WorldToGridInteger(primaryPos);
                        room = lookup(gridId, cell.X, cell.Y, cell.Z);
                    }
                    if (room <= 0 && inFallback)
                    {
                        Vector3I cell = grid.WorldToGridInteger(fallbackPos);
                        room = lookup(gridId, cell.X, cell.Y, cell.Z);
                    }
                    if (room > 0)
                        break;
                }

                if (room > 0)
                {
                    ApplyTag(light, RoomLightPolicyCore.EncodeRoomIdToPadY(room), gen);
                }
            }

            _activeLightsScratch.Clear();
        }

        static void ApplyTag(MyLight light, float newValue, int gen)
        {
            uint id = light.RenderObjectID;
            if (id == uint.MaxValue)
                return;
            float oldValue;
            if (!_lightRoomIds.TryGetValue(id, out oldValue))
                oldValue = 0f;

            if (newValue > 0f)
            {
                _seenGen[id] = gen;
                WeakHandleCache.Assign(_taggedLights, id, light); // re-arms the existing handle: no per-scan WeakReference allocation
            }
            else
            {
                _seenGen.Remove(id);
                _taggedLights.Remove(id);
            }

            if (newValue == oldValue)
                return;

            if (newValue > 0f)
            {
                if (_lightRoomIds.TryAdd(id, newValue) == false)
                    _lightRoomIds[id] = newValue;
            }
            else
            {
                float ignored;
                _lightRoomIds.TryRemove(id, out ignored);
            }

            Volatile.Write(ref _tagCount, _lightRoomIds.Count);

            // Push the changed tag now; otherwise a static light would keep its old _pad.Y until Keen next dirties it.
            light.MarkPositionDirty();
            light.UpdateLight();
            Interlocked.Increment(ref _pushCount);
        }

        static void RemoveTag(uint id)
        {
            float ignored;
            _lightRoomIds.TryRemove(id, out ignored);
            _seenGen.Remove(id);
            WeakReference<MyLight> weak;
            if (_taggedLights.TryGetValue(id, out weak))
            {
                _taggedLights.Remove(id);
                MyLight light;
                if (MySession.Static != null && weak != null && weak.TryGetTarget(out light)
                    && light != null && light.RenderObjectID == id && light.RenderObjectID != uint.MaxValue)
                {
                    try
                    {
                        light.MarkPositionDirty();
                        light.UpdateLight();
                        Interlocked.Increment(ref _pushCount);
                    }
                    catch { }
                }
            }
            Volatile.Write(ref _tagCount, _lightRoomIds.Count);
        }

        static void ClearTags(bool pushZeroToGpu)
        {
            if (Volatile.Read(ref _tagCount) == 0 && _seenGen.Count == 0 && _taggedLights.Count == 0)
                return;
            _lightRoomIds.Clear();
            _seenGen.Clear();
            Volatile.Write(ref _tagCount, 0);

            if (pushZeroToGpu && MySession.Static != null && _taggedLights.Count > 0)
            {
                foreach (KeyValuePair<uint, WeakReference<MyLight>> kv in _taggedLights)
                {
                    MyLight light;
                    if (kv.Value != null && kv.Value.TryGetTarget(out light)
                        && light != null && light.RenderObjectID == kv.Key && light.RenderObjectID != uint.MaxValue)
                    {
                        try
                        {
                            light.MarkPositionDirty();
                            light.UpdateLight();
                            Interlocked.Increment(ref _pushCount);
                        }
                        catch { }
                    }
                }
            }
            _taggedLights.Clear();
        }

        // Runs after RevaleWeather's default-priority Prefix (which writes _pad.X) and before UpdateRenderLight enqueues `data`.
        [HarmonyPriority(Priority.Last)]
        static void UpdateRenderLightPrefix(ref UpdateRenderLightData data)
        {
            if (!_roomActive || Volatile.Read(ref _tagCount) == 0 || !data.PointLightOn)
                return;
            try
            {
                float roomId;
                if (_lightRoomIds.TryGetValue(data.ID, out roomId))
                    data.PointLight._pad.Y = roomId; // _pad.X (RevaleWeather emitterRadius) and SpotLight are never touched
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _prefixFaults);
            }
        }

        static void Report(Action<string> log, string message)
        {
            if (log == null)
                return;
            try { log(message); }
            catch (Exception) { }
        }
    }
}
