using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRageMath;

namespace Revale.RenderEngine
{
    public struct OffscreenLcdProbeReport
    {
        public bool AllTargetsFound;
        public int CompiledDelegateCount;
        public int ExpectedDelegateCount;
        public string MissingSummary;
    }

    /// <summary>
    /// Route 9B: visibility-sorted priority scheduler for SE 1.211 offscreen LCD rendering.
    ///   Game thread:   Prefix MyRenderComponentScreenAreas.RenderSpritesToTexture -> records LcdScreenMeta per offscreen texture name.
    ///   Render thread: Prefix MyOffscreenRenderer.Render -> permutes m_toSubmitSortedList in place so Keen's own
    ///                  `while (Count &gt; 0 &amp;&amp; m_toConsume.Count &lt; 5) SubmitWork(list[0])` loop consumes the most valuable LCDs first.
    ///                  Postfix MyOffscreenRenderer.Render -> retires enqueue timestamps for submitted entries so continuous
    ///                  foreground refills receive fresh timestamps and cannot starve background LCDs.
    /// Nothing is dropped, disposed or skipped; m_toConsume is only read (Count). Render-thread code never touches
    /// MySession / MyEntities. Keen's StateChangeOnce worker (Add/Remove) is joined before full-draw calls Render(),
    /// providing the serialization boundary this prefix/postfix pair relies on.
    /// </summary>
    public static class OffscreenLcdSchedulerHooks
    {
        /// <summary>Keen's cap: `m_toConsume.Count &lt; 5` in MyOffscreenRenderer.Render().</summary>
        public const int KeenMaxInFlight = 5;
        const int PruneEveryWrites = 256;
        const int MaxTrackedScreens = 2048;
        const long MetaMaxAgeTicks = 600;
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        const string OffscreenRendererType = "VRage.Render11.Render.MyOffscreenRenderer";
        const string Render11Type = "VRageRender.MyRender11";
        const string ScreenAreasType = "Sandbox.Game.Components.MyRenderComponentScreenAreas";

        sealed class RenderDelegates
        {
            public Func<IList> GetToSubmit;
            public Func<int> GetToConsumeCount;
            public Func<object, string> GetItemName;
            public Func<Vector3D> GetCameraPosition;
            public Func<Vector3D, bool> IsInFrustum;
        }

        sealed class GameDelegates
        {
            public Func<object, int> GetAreaCount;
            public Func<object, int, string> GetOffscreenName;
            public Func<object, object> GetEntity;
        }

        static readonly object _installLock = new object();
        static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installed = new List<KeyValuePair<MethodBase, MethodInfo>>();

        static volatile Func<bool> _isEnabled;
        static Action<string> _log;
        static volatile RenderDelegates _render;
        static volatile GameDelegates _game;
        static volatile string _lastFault;
        static volatile bool _isInstalled;

        // Written by the game thread, read by the render thread.
        static readonly ConcurrentDictionary<string, LcdScreenMeta> _meta =
            new ConcurrentDictionary<string, LcdScreenMeta>(StringComparer.Ordinal);
        static int _metaWrites;
        static int _latestGameTick;

        // Game-thread-only cache of the locally controlled block/grid (refreshed once per gameplay tick).
        static int _ctrlTick = -1;
        static MyCubeBlock _ctrlBlock;
        static MyCubeGrid _ctrlGrid;
        static bool _ctrlIsCockpit;

        // Render-thread-owned state.
        static readonly Dictionary<string, long> _enqueue = new Dictionary<string, long>(StringComparer.Ordinal);
        static readonly HashSet<string> _present = new HashSet<string>(StringComparer.Ordinal);
        static readonly List<string> _stale = new List<string>();
        static long _renderFrame;
        static LcdPriorityScore[] _scores = new LcdPriorityScore[16];
        static int[] _order = new int[16];
        static object[] _snapshot = new object[16];
        static string[] _names = new string[16];
        static int _renderResetRequested;

        static int _gameFaulted;
        static int _renderFaulted;

        static long _renderPasses;
        static long _reorderedPasses;
        static long _itemsEvaluated;
        static long _promotedItems;
        static long _starvationBoosts;
        static int _lastQueueDepth;

        public static bool IsInstalled { get { return _isInstalled; } }
        public static string LastFault { get { return _lastFault; } }

        public static LcdQueueMetrics GetMetrics()
        {
            return new LcdQueueMetrics
            {
                RenderPasses = Interlocked.Read(ref _renderPasses),
                ReorderedPasses = Interlocked.Read(ref _reorderedPasses),
                ItemsEvaluated = Interlocked.Read(ref _itemsEvaluated),
                PromotedItems = Interlocked.Read(ref _promotedItems),
                StarvationBoosts = Interlocked.Read(ref _starvationBoosts),
                TrackedScreens = _meta.Count,
                LastQueueDepth = Volatile.Read(ref _lastQueueDepth),
            };
        }

        public static void ResetFaultsAndCounters(bool resetCounters = false)
        {
            Interlocked.Exchange(ref _gameFaulted, 0);
            Interlocked.Exchange(ref _renderFaulted, 0);
            _lastFault = null;
            if (resetCounters)
            {
                Interlocked.Exchange(ref _renderPasses, 0);
                Interlocked.Exchange(ref _reorderedPasses, 0);
                Interlocked.Exchange(ref _itemsEvaluated, 0);
                Interlocked.Exchange(ref _promotedItems, 0);
                Interlocked.Exchange(ref _starvationBoosts, 0);
                Interlocked.Exchange(ref _lastQueueDepth, 0);
            }
        }

        /// <summary>Drops all per-session state. Safe from the game thread; render-thread state is cleared lazily by the render hook.</summary>
        public static void OnSessionUnload()
        {
            _meta.Clear();
            Interlocked.Exchange(ref _metaWrites, 0);
            Volatile.Write(ref _latestGameTick, 0);
            Interlocked.Exchange(ref _renderResetRequested, 1);
            _ctrlTick = -1;
            _ctrlBlock = null;
            _ctrlGrid = null;
            _ctrlIsCockpit = false;
        }

        // ==================== Probe / Install ====================

        /// <summary>
        /// Offline-callable gate: resolves every Harmony target and compiles every Expression delegate against real assemblies.
        /// Does not touch hook state.
        /// </summary>
        public static OffscreenLcdProbeReport ProbeTargets(Func<string, Type> render11TypeLookup, Func<string, Type> sandboxGameTypeLookup)
        {
            var missing = new List<string>();
            RenderDelegates r;
            GameDelegates g;
            MethodInfo renderMethod, spritesMethod;
            int compiled;
            Build(render11TypeLookup, sandboxGameTypeLookup, missing, out r, out g, out renderMethod, out spritesMethod, out compiled);
            return new OffscreenLcdProbeReport
            {
                AllTargetsFound = missing.Count == 0 && compiled == ExpectedDelegates,
                CompiledDelegateCount = compiled,
                ExpectedDelegateCount = ExpectedDelegates,
                MissingSummary = missing.Count == 0 ? "none" : string.Join(", ", missing.ToArray()),
            };
        }

        const int ExpectedDelegates = 8;

        public static bool Install(Harmony harmony, Func<bool> isEnabled, Action<string> log)
        {
            lock (_installLock)
            {
                _log = log;
                _isEnabled = isEnabled;
                ResetFaultsAndCounters(resetCounters: true);
                if (harmony == null || isEnabled == null) return false;
                if (_isInstalled) return true;

                var missing = new List<string>();
                RenderDelegates r;
                GameDelegates g;
                MethodInfo renderMethod, spritesMethod;
                int compiled;
                Build(n => AccessTools.TypeByName(n), n => AccessTools.TypeByName(n), missing, out r, out g, out renderMethod, out spritesMethod, out compiled);
                if (missing.Count != 0 || compiled != ExpectedDelegates)
                {
                    _lastFault = "Missing LCD scheduler targets: " + string.Join(", ", missing.ToArray());
                    if (_log != null) _log("OffscreenLcdSchedulerHooks install ABORTED: " + _lastFault);
                    return false;
                }

                _render = r;
                _game = g;
                Interlocked.Exchange(ref _renderResetRequested, 1);
                try
                {
                    PatchOne(harmony, spritesMethod, nameof(ScreenAreasPrefix), null);
                    PatchOne(harmony, renderMethod, nameof(OffscreenRenderPrefix), nameof(OffscreenRenderPostfix));
                }
                catch (Exception ex)
                {
                    _lastFault = "Patch: " + ex.Message;
                    if (_log != null) _log("OffscreenLcdSchedulerHooks install FAILED: " + ex);
                    UnpatchAll(harmony);
                    _render = null;
                    _game = null;
                    return false;
                }

                _isInstalled = true;
                if (_log != null) _log("OffscreenLcdSchedulerHooks installed (2 targets / 3 patches, " + compiled + "/" + ExpectedDelegates + " delegates)");
                return true;
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (_installLock)
            {
                _isInstalled = false;
                _isEnabled = null;
                _log = null;
                UnpatchAll(harmony);
                _render = null;
                _game = null;
                OnSessionUnload();
            }
        }

        static void UnpatchAll(Harmony harmony)
        {
            if (harmony != null)
            {
                for (int i = 0; i < _installed.Count; i++)
                {
                    try { harmony.Unpatch(_installed[i].Key, _installed[i].Value); }
                    catch { }
                }
            }
            _installed.Clear();
        }

        static void PatchOne(Harmony h, MethodBase target, string prefixName, string postfixName)
        {
            const BindingFlags SN = BindingFlags.Static | BindingFlags.NonPublic;
            MethodInfo pre = prefixName != null ? typeof(OffscreenLcdSchedulerHooks).GetMethod(prefixName, SN) : null;
            MethodInfo post = postfixName != null ? typeof(OffscreenLcdSchedulerHooks).GetMethod(postfixName, SN) : null;
            h.Patch(target,
                prefix: pre != null ? new HarmonyMethod(pre) : null,
                postfix: post != null ? new HarmonyMethod(post) : null);
            if (pre != null) _installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, pre));
            if (post != null) _installed.Add(new KeyValuePair<MethodBase, MethodInfo>(target, post));
        }

        static bool IsActive()
        {
            Func<bool> en = _isEnabled;
            return _isInstalled && en != null && en();
        }

        static void Fault(ref int flag, string what, Exception ex)
        {
            if (Interlocked.Exchange(ref flag, 1) == 0)
            {
                _lastFault = what + ": " + ex.Message;
                Action<string> log = _log;
                if (log != null) log("LCD scheduler fault (" + what + ") -> falling back to vanilla: " + ex);
            }
        }

        // ==================== Hook 1: game thread ====================

        static void ScreenAreasPrefix(MyRenderComponentScreenAreas __instance, int area)
        {
            if (_gameFaulted != 0) return;
            try
            {
                if (!IsActive() || __instance == null) return;
                MySession session = MySession.Static;
                GameDelegates d = _game;
                if (session == null || d == null) return;

                if (area < 0 || area >= d.GetAreaCount(__instance)) return;
                string name = d.GetOffscreenName(__instance, area);
                if (string.IsNullOrEmpty(name)) return;

                MyCubeBlock block = d.GetEntity(__instance) as MyCubeBlock;
                if (block == null || block.Closed || block.MarkedForClose || block.SlimBlock == null || block.PositionComp == null) return;
                MyCubeGrid grid = block.CubeGrid;

                int tick = session.GameplayFrameCounter;
                Volatile.Write(ref _latestGameTick, tick);
                RefreshControlled(session, tick);

                _meta[name] = new LcdScreenMeta
                {
                    WorldPosition = block.PositionComp.GetPosition(),
                    IsCockpit = _ctrlIsCockpit && _ctrlBlock != null && ReferenceEquals(block, _ctrlBlock),
                    IsLocalControlledGrid = grid != null && _ctrlGrid != null && ReferenceEquals(grid, _ctrlGrid),
                    UpdatedTick = tick,
                };

                if ((Interlocked.Increment(ref _metaWrites) & (PruneEveryWrites - 1)) == 0)
                    PruneMeta(tick);
            }
            catch (Exception ex)
            {
                Fault(ref _gameFaulted, "ScreenAreas", ex);
            }
        }

        static void RefreshControlled(MySession session, int tick)
        {
            if (_ctrlTick == tick) return;
            _ctrlTick = tick;
            _ctrlBlock = null;
            _ctrlGrid = null;
            _ctrlIsCockpit = false;
            var controlled = session.ControlledEntity;
            MyCubeBlock cb = controlled == null ? null : controlled.Entity as MyCubeBlock;
            if (cb != null && !cb.Closed && !cb.MarkedForClose && cb.SlimBlock != null)
            {
                _ctrlBlock = cb;
                _ctrlGrid = cb.CubeGrid;
                _ctrlIsCockpit = cb is MyCockpit;
            }
        }

        static void PruneMeta(long now)
        {
            foreach (KeyValuePair<string, LcdScreenMeta> kv in _meta)
            {
                long t = kv.Value.UpdatedTick;
                LcdScreenMeta ignored;
                if (t > now || now - t > MetaMaxAgeTicks)
                    _meta.TryRemove(kv.Key, out ignored);
            }
            if (_meta.Count > MaxTrackedScreens)
                _meta.Clear();
        }

        // ==================== Hook 2: render thread ====================

        static void OffscreenRenderPrefix()
        {
            if (_renderFaulted != 0 || _gameFaulted != 0)
            {
                if (_enqueue.Count != 0) _enqueue.Clear();
                return;
            }
            try
            {
                if (!IsActive())
                {
                    if (_enqueue.Count != 0) _enqueue.Clear();
                    return;
                }
                RenderDelegates d = _render;
                if (d == null) return;

                if (Interlocked.Exchange(ref _renderResetRequested, 0) != 0)
                {
                    _enqueue.Clear();
                    _present.Clear();
                }

                IList list = d.GetToSubmit();
                if (list == null) return;
                int n = list.Count;
                _renderFrame++;
                Interlocked.Increment(ref _renderPasses);
                Volatile.Write(ref _lastQueueDepth, n);

                int remaining = Math.Max(0, KeenMaxInFlight - d.GetToConsumeCount());
                if (n == 0 || n <= remaining)
                {
                    // Pre-drain capacity is a lower bound: Keen drains everything this frame.
                    if (_enqueue.Count != 0) _enqueue.Clear();
                    return;
                }

                EnsureScratch(n);
                string[] names = _names;
                _present.Clear();
                for (int i = 0; i < n; i++)
                {
                    string name = d.GetItemName(list[i]) ?? string.Empty;
                    names[i] = name;
                    _present.Add(name);
                    if (!_enqueue.ContainsKey(name)) _enqueue[name] = _renderFrame;
                }
                PruneEnqueueAgainstPresent();

                if (n <= 1)
                {
                    names[0] = null;
                    return;
                }

                Vector3D cam = d.GetCameraPosition();
                int latestTick = Volatile.Read(ref _latestGameTick);
                LcdPriorityScore[] scores = _scores;
                long boosts = 0;
                for (int i = 0; i < n; i++)
                {
                    string name = names[i];
                    LcdScreenMeta meta;
                    bool hasMeta = _meta.TryGetValue(name, out meta);
                    if (hasMeta && latestTick > 0)
                    {
                        if (meta.UpdatedTick > latestTick)
                            latestTick = Volatile.Read(ref _latestGameTick);
                        if (latestTick > 0 && (meta.UpdatedTick > latestTick || latestTick - meta.UpdatedTick > MetaMaxAgeTicks))
                            hasMeta = false;
                    }
                    bool inFrustum = hasMeta && d.IsInFrustum(meta.WorldPosition);
                    long enq;
                    if (!_enqueue.TryGetValue(name, out enq)) enq = _renderFrame;
                    bool boosted;
                    scores[i] = OffscreenLcdPriorityCore.EvaluateScore(hasMeta, in meta, cam, inFrustum, _renderFrame, enq, i, out boosted);
                    if (boosted) boosts++;
                    names[i] = null;
                }

                int promoted;
                bool changed = OffscreenLcdPriorityCore.SortByScore(list, scores, _order, _snapshot, n, KeenMaxInFlight, out promoted);

                Interlocked.Add(ref _itemsEvaluated, n);
                if (boosts != 0) Interlocked.Add(ref _starvationBoosts, boosts);
                if (changed)
                {
                    Interlocked.Increment(ref _reorderedPasses);
                    if (promoted != 0) Interlocked.Add(ref _promotedItems, promoted);
                }
            }
            catch (Exception ex)
            {
                Fault(ref _renderFaulted, "OffscreenRender", ex);
            }
        }

        /// <summary>
        /// Retires enqueue timestamps for items Keen actually submitted during Render(), keeping only
        /// genuinely un-submitted backlog entries aged. Prevents continuous foreground refills from inheriting stale ages.
        /// </summary>
        static void OffscreenRenderPostfix()
        {
            if (_enqueue.Count == 0) return;
            if (_renderFaulted != 0 || _gameFaulted != 0 || !IsActive())
            {
                _enqueue.Clear();
                return;
            }
            try
            {
                RenderDelegates d = _render;
                if (d == null) return;
                IList list = d.GetToSubmit();
                if (list == null || list.Count == 0)
                {
                    _enqueue.Clear();
                    return;
                }
                _present.Clear();
                int remainingCount = list.Count;
                for (int i = 0; i < remainingCount; i++)
                {
                    string name = d.GetItemName(list[i]) ?? string.Empty;
                    _present.Add(name);
                }
                PruneEnqueueAgainstPresent();
            }
            catch (Exception ex)
            {
                _enqueue.Clear();
                Fault(ref _renderFaulted, "OffscreenRenderPostfix", ex);
            }
        }

        static void PruneEnqueueAgainstPresent()
        {
            if (_enqueue.Count == 0) return;
            if (_present.Count == 0)
            {
                _enqueue.Clear();
                return;
            }
            if (_enqueue.Count == _present.Count)
            {
                bool allMatch = true;
                foreach (KeyValuePair<string, long> kv in _enqueue)
                {
                    if (!_present.Contains(kv.Key)) { allMatch = false; break; }
                }
                if (allMatch) return;
            }
            _stale.Clear();
            foreach (KeyValuePair<string, long> kv in _enqueue)
                if (!_present.Contains(kv.Key)) _stale.Add(kv.Key);
            for (int i = 0; i < _stale.Count; i++) _enqueue.Remove(_stale[i]);
            _stale.Clear();
        }

        static void EnsureScratch(int n)
        {
            if (_scores.Length >= n) return;
            int len = _scores.Length;
            while (len < n) len *= 2;
            _scores = new LcdPriorityScore[len];
            _order = new int[len];
            _snapshot = new object[len];
            _names = new string[len];
        }

        // ==================== Reflection / Expression compilation ====================

        static bool Build(
            Func<string, Type> render11Lookup, Func<string, Type> sandboxLookup, List<string> missing,
            out RenderDelegates render, out GameDelegates game, out MethodInfo renderMethod, out MethodInfo spritesMethod, out int compiled)
        {
            render = null;
            game = null;
            renderMethod = null;
            spritesMethod = null;
            compiled = 0;

            Type offscreen = Lookup(render11Lookup, OffscreenRendererType, missing);
            Type render11 = Lookup(render11Lookup, Render11Type, missing);
            Type screenAreas = Lookup(sandboxLookup, ScreenAreasType, missing);

            if (offscreen != null)
            {
                renderMethod = offscreen.GetMethods(All).FirstOrDefault(m => m.Name == "Render" && m.IsStatic && m.GetParameters().Length == 0);
                if (renderMethod == null) missing.Add("MyOffscreenRenderer.Render()");
            }
            if (screenAreas != null)
            {
                spritesMethod = screenAreas.GetMethods(All).FirstOrDefault(m => m.Name == "RenderSpritesToTexture" && !m.IsStatic && m.GetParameters().Length == 6
                    && m.GetParameters()[0].ParameterType == typeof(int) && m.GetParameters()[0].Name == "area");
                if (spritesMethod == null) missing.Add("MyRenderComponentScreenAreas.RenderSpritesToTexture(int area, ...6)");
            }

            var r = new RenderDelegates();
            var g = new GameDelegates();

            if (offscreen != null)
            {
                FieldInfo submitF = offscreen.GetField("m_toSubmitSortedList", All);
                FieldInfo consumeF = offscreen.GetField("m_toConsume", All);
                Type itemType = null;
                if (submitF == null || !submitF.IsStatic || !typeof(IList).IsAssignableFrom(submitF.FieldType) || !submitF.FieldType.IsGenericType)
                    missing.Add("MyOffscreenRenderer.m_toSubmitSortedList (static List<MyData>)");
                else
                    itemType = submitF.FieldType.GetGenericArguments()[0];
                if (consumeF == null || !consumeF.IsStatic || consumeF.FieldType.GetProperty("Count") == null)
                    missing.Add("MyOffscreenRenderer.m_toConsume (static List<...>)");

                if (itemType != null)
                {
                    r.GetToSubmit = Expression.Lambda<Func<IList>>(Expression.Convert(Expression.Field(null, submitF), typeof(IList))).Compile();
                    compiled++;

                    FieldInfo msgF = itemType.GetField("Message", All);
                    FieldInfo texF = msgF == null ? null : msgF.FieldType.GetField("OffscreenTexture", All);
                    if (msgF != null && texF != null && texF.FieldType == typeof(string))
                    {
                        ParameterExpression p = Expression.Parameter(typeof(object), "item");
                        Expression body = Expression.Field(Expression.Field(Expression.Convert(p, itemType), msgF), texF);
                        r.GetItemName = Expression.Lambda<Func<object, string>>(body, p).Compile();
                        compiled++;
                    }
                    else missing.Add("MyData.Message.OffscreenTexture (string)");
                }

                if (consumeF != null && consumeF.IsStatic && consumeF.FieldType.GetProperty("Count") != null)
                {
                    r.GetToConsumeCount = Expression.Lambda<Func<int>>(
                        Expression.Property(Expression.Field(null, consumeF), consumeF.FieldType.GetProperty("Count"))).Compile();
                    compiled++;
                }
            }

            if (render11 != null)
            {
                MemberInfo envM = StaticMember(render11, "Environment");
                Type envT = MemberType(envM);
                MemberInfo matsM = envT == null ? null : InstanceMember(envT, "Matrices");
                Type matsT = MemberType(matsM);
                FieldInfo camF = matsT == null ? null : matsT.GetField("CameraPosition", All);
                FieldInfo frustumF = matsT == null ? null : matsT.GetField("ViewFrustumClippedD", All);

                if (envM != null && matsM != null && camF != null && camF.FieldType == typeof(Vector3D)
                    && frustumF != null && frustumF.FieldType == typeof(BoundingFrustumD))
                {
                    Expression mats = Expression.MakeMemberAccess(Expression.MakeMemberAccess(null, envM), matsM);
                    r.GetCameraPosition = Expression.Lambda<Func<Vector3D>>(Expression.Field(mats, camF)).Compile();
                    compiled++;

                    ParameterExpression pt = Expression.Parameter(typeof(Vector3D), "pt");
                    Expression fr = Expression.Field(mats, frustumF);
                    MethodInfo contains = typeof(BoundingFrustumD).GetMethod("Contains", new[] { typeof(Vector3D) });
                    if (contains == null || contains.ReturnType != typeof(ContainmentType))
                    {
                        missing.Add("BoundingFrustumD.Contains(Vector3D)");
                    }
                    else
                    {
                        Expression body = Expression.Condition(
                            Expression.Equal(fr, Expression.Constant(null, typeof(BoundingFrustumD))),
                            Expression.Constant(false),
                            Expression.NotEqual(Expression.Call(fr, contains, pt), Expression.Constant(ContainmentType.Disjoint)));
                        r.IsInFrustum = Expression.Lambda<Func<Vector3D, bool>>(body, pt).Compile();
                        compiled++;
                    }
                }
                else missing.Add("MyRender11.Environment.Matrices.CameraPosition/ViewFrustumClippedD");
            }

            if (screenAreas != null)
            {
                FieldInfo areasF = screenAreas.GetField("m_screenAreas", All);
                FieldInfo entityF = screenAreas.GetField("m_entity", All);
                Type areaT = null;
                if (areasF == null || areasF.IsStatic || !areasF.FieldType.IsGenericType || areasF.FieldType.GetProperty("Count") == null
                    || areasF.FieldType.GetProperty("Item") == null)
                    missing.Add("MyRenderComponentScreenAreas.m_screenAreas (List<PanelScreenArea>)");
                else
                    areaT = areasF.FieldType.GetGenericArguments()[0];

                if (areaT != null)
                {
                    ParameterExpression inst = Expression.Parameter(typeof(object), "inst");
                    Expression list = Expression.Field(Expression.Convert(inst, screenAreas), areasF);
                    g.GetAreaCount = Expression.Lambda<Func<object, int>>(
                        Expression.Property(list, areasF.FieldType.GetProperty("Count")), inst).Compile();
                    compiled++;

                    FieldInfo nameF = areaT.GetField("OffscreenTextureName", All);
                    if (nameF != null && nameF.FieldType == typeof(string))
                    {
                        ParameterExpression idx = Expression.Parameter(typeof(int), "area");
                        Expression elem = Expression.Property(list, areasF.FieldType.GetProperty("Item"), idx);
                        g.GetOffscreenName = Expression.Lambda<Func<object, int, string>>(Expression.Field(elem, nameF), inst, idx).Compile();
                        compiled++;
                    }
                    else missing.Add("PanelScreenArea.OffscreenTextureName (string)");
                }

                if (entityF != null && !entityF.IsStatic)
                {
                    ParameterExpression inst = Expression.Parameter(typeof(object), "inst");
                    g.GetEntity = Expression.Lambda<Func<object, object>>(
                        Expression.Convert(Expression.Field(Expression.Convert(inst, screenAreas), entityF), typeof(object)), inst).Compile();
                    compiled++;
                }
                else missing.Add("MyRenderComponentScreenAreas.m_entity");
            }

            render = r;
            game = g;
            return missing.Count == 0;
        }

        static Type Lookup(Func<string, Type> fn, string name, List<string> missing)
        {
            Type t = fn == null ? null : fn(name);
            if (t == null) missing.Add("type " + name);
            return t;
        }

        static MemberInfo StaticMember(Type t, string name)
        {
            return (MemberInfo)t.GetField(name, All) ?? t.GetProperty(name, All);
        }

        static MemberInfo InstanceMember(Type t, string name)
        {
            return (MemberInfo)t.GetField(name, All) ?? t.GetProperty(name, All);
        }

        static Type MemberType(MemberInfo m)
        {
            FieldInfo f = m as FieldInfo;
            if (f != null) return f.FieldType;
            PropertyInfo p = m as PropertyInfo;
            return p != null ? p.PropertyType : null;
        }
    }
}
