using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;
using SharpDX.DXGI;
using VRage;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender.Messages;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Active-Horizon GPU virtualization hooks (Track 1B). All Render11 types are internal, so every target is resolved by
    /// reflection and every per-frame accessor is an Expression-compiled delegate (zero allocation on hot paths).
    /// Each feature installs independently (fault isolated); every callback is try/catch wrapped and fails open to vanilla.
    ///  1 DDS content-hash canonicalization (MyVoxelMaterials.Set prefix)
    ///  2 O(1) voxel High-pool slice caps (GetVoxelMaterialsSlicesBudget postfix + one live pool reload)
    ///  3 Cloud layer pin governor (MyCloudRenderer Create/Remove/Update)
    ///  4 On-demand shared foliage arrays (MyVoxelMaterials.Set prefix/postfix + OnDeviceEnd prefix + MyFoliageRenderingPass.RecordCommands prefix)
    ///  5 Atmosphere lazy LUTs (RT1-allocated) + distance/frustum draw cull + far-planet clipmap MoveUpdate throttle
    /// Foliage deferral is applied around MyVoxelMaterials.Set (not UpdateFoliage) because UpdateFoliage takes a
    /// `ref MyVoxelMaterial` (internal struct) which a Harmony patch cannot name.
    /// </summary>
    public static class ActiveHorizonVramHooks
    {
        public const string HarmonyId = "rev.renderengine.activehorizon";

        public sealed class HookConfig
        {
            public bool DdsDedupe = true;
            public bool HighPoolCap = true;
            public bool CloudPinGovernor = true;
            public bool FoliageOnDemand = true;
            public bool AtmosphereLazyLut = true;
            public bool AtmosphereCull = true;
            public bool ClipmapHibernate = true;
            public int MaxCmSlices = ActiveHorizonPolicyCore.DefaultMaxCmSlices;
            public int MaxNgSlices = ActiveHorizonPolicyCore.DefaultMaxNgSlices;
            public int MaxExtSlices = ActiveHorizonPolicyCore.DefaultMaxExtSlices;
            public float HorizonRadiusMult = ActiveHorizonPolicyCore.DefaultVoxelHorizonRadiusMult;
            public double HorizonMinAltitudeM = ActiveHorizonPolicyCore.DefaultVoxelHorizonMinAltitudeM;
        }

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        const int MaxFaults = 8;
        const double SweepSeconds = 5.0;
        const double FoliageIdleSeconds = 20.0;
        const double LutIdleSeconds = 30.0;
        const double CloudPeriodSeconds = 0.25;

        delegate bool AtmoInfoFn(uint id, out Vector3D center, out double radius);

        sealed class RefComparer : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object x, object y) { return ReferenceEquals(x, y); }
            int IEqualityComparer<object>.GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
        }

        sealed class Targets
        {
            public Type Render11, VoxelMaterials, Budget, VoxelActor, CloudRenderer, CloudLayer, Pin, AtmoRenderer, Atmo, Luts;
            public Type FoliagePass, Managers, GlobalRes, FileArrMgr, RwMgr, TexMgr, MatFoliage, MatFoliageData, FileTexEnum, Patterns;
            public Type IFileArray, IUav, IAsyncTex;
            public MethodInfo Set, OnDeviceEnd, FeedGpu, GetBudget, CreateCloud, RemoveCloud, CloudUpdate, CreateAtmo, RemoveAtmo;
            public MethodInfo RenderGBuffer, RenderOne, AllocateLuts, RecordCommands, EnqueueUpdate, ClipmapUpdate;
            public MethodInfo GlobalQuality, TexQuality, FileArrDispose, FileArrInit, RwDisposeUav;
            public FieldInfo Table, ActorParts, ActorForceImmediate, ActorFirstFrame, CloudLayers, AtmoDict, AtmoLuts;
            public FieldInfo RenderEnv, MgrFileArr, MgrRw, MgrGlobal, MgrTex;
            public FieldInfo ResCm;
            public FieldInfo PinTexture;
        }

        sealed class Resolver
        {
            readonly Func<string, Type> _look;
            readonly List<string> _missing;
            Dictionary<string, Type> _byName;

            public Resolver(Func<string, Type> look, List<string> missing)
            {
                _look = look;
                _missing = missing;
            }

            public Type Type(string full)
            {
                Type t = null;
                try { if (_look != null) t = _look(full); } catch { }
                if (t == null)
                {
                    EnsureIndex();
                    if (_byName != null)
                        _byName.TryGetValue(full.Substring(full.LastIndexOf('.') + 1), out t);
                }
                if (t == null) _missing.Add(full);
                return t;
            }

            void EnsureIndex()
            {
                if (_byName != null) return;
                _byName = new Dictionary<string, Type>();
                Type anchor = null;
                try { if (_look != null) anchor = _look("VRageRender.MyRender11"); } catch { }
                if (anchor == null) return;
                Type[] types;
                try { types = anchor.Assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                foreach (Type t in types)
                {
                    if (t != null && !t.IsNested && !_byName.ContainsKey(t.Name))
                        _byName[t.Name] = t;
                }
            }

            public MethodInfo Method(Type t, string name, string label)
            {
                if (t == null) return null;
                MethodInfo m = null;
                try { m = t.GetMethod(name, All); } catch (AmbiguousMatchException) { }
                if (m == null) _missing.Add(label ?? (t.Name + "." + name));
                return m;
            }

            public FieldInfo Field(Type t, string name)
            {
                if (t == null) return null;
                FieldInfo f = t.GetField(name, All);
                if (f == null) _missing.Add(t.Name + "." + name);
                return f;
            }
        }

        sealed class FoliageSpec
        {
            public int Index;
            public object Boxed;
            public float Density;
            public object FoliageType;
            public Vector2 Scale;
            public float ScaleVar;
            public uint TexturesNum;
            public string[] Color;
            public string[] Normal;
            public string Key;
            public SharedEntry Entry;
        }

        sealed class SharedEntry
        {
            public string Key;
            public object ColorArr;
            public object NormalArr;
            public long LastUsed;
            public readonly List<object> Boxeds = new List<object>(4);
        }

        sealed class CloudState
        {
            public Vector3D Center;
            public double Radius;
            public bool Pinned = true;
            public object ColorTex;
            public object AlphaTex;
        }

        sealed class ClipState
        {
            public bool Initialized;
            public Vector3D LastCam;
            public int Frames;
        }

        static readonly object InstallLock = new object();
        static readonly object FoliageLock = new object();
        static readonly object CloudLock = new object();
        static readonly object LutLock = new object();
        static readonly DdsContentCanonicalizer Canon = new DdsContentCanonicalizer();
        static readonly List<KeyValuePair<MethodBase, MethodInfo>> Patched = new List<KeyValuePair<MethodBase, MethodInfo>>();

        static volatile HookConfig _cfg = new HookConfig();
        static volatile Action<string> _log;
        static volatile bool _installed;
        static volatile bool _uninstalling;
        static volatile bool _faulted;
        static volatile string _lastFault;
        static volatile string _state = "off";
        static int _faultCount;
        static Targets _t;
        static Harmony _harmony;

        static volatile bool _dedupeReady, _budgetReady, _cloudReady, _foliageReady, _atmoReady, _atmoCullReady, _clipReady;

        // shared compiled accessors
        static Func<Vector3D> _camPos;
        static Action<Action> _enqueue;
        static Action _feedGpu;

        // high pool
        static Func<int> _getCmMin;
        static Action _reloadPool;
        static int _appliedCap = -1;
        static int _appliedCmCap, _appliedNgCap, _appliedExtCap;
        static long _nextReloadCheck;

        // planet actor center accessor (shared by clipmap + telemetry)
        static Func<object, Vector3D> _actorCenter;

        // clouds
        static IDictionary _cloudDict;
        static FieldInfo _fColorHandle, _fAlphaHandle, _fColorTex, _fAlphaTex;
        static MethodInfo _pinDispose, _pinTextureGetter;
        static ConstructorInfo _pinCtor;
        static Func<object, bool> _isTexLoaded;
        static readonly Dictionary<uint, CloudState> Clouds = new Dictionary<uint, CloudState>();
        static readonly List<uint> CloudKeys = new List<uint>(8);
        static long _nextCloudPass;
        static long _cloudUnpins, _cloudRepins;
        static int _cloudTotal, _cloudPinned, _cloudUnpinned;

        // foliage
        static Func<int, object> _getFoliage;
        static Func<object, object> _getColorArr, _getNormalArr;
        static Action<object, object> _setColorArr, _setNormalArr;
        static Func<string, string[], bool, object> _initArray;
        static Action<object> _disposeArray;
        static Type _boxedType;
        static FieldInfo _fTableFoliage;
        static readonly Dictionary<object, FoliageSpec> Specs = new Dictionary<object, FoliageSpec>(new RefComparer());
        static readonly Dictionary<string, SharedEntry> Shared = new Dictionary<string, SharedEntry>(StringComparer.Ordinal);
        static readonly List<FoliageSpec> Pending = new List<FoliageSpec>();
        static readonly HashSet<FoliageSpec> PendingMaterialize = new HashSet<FoliageSpec>();
        static readonly List<FoliageSpec> MaterializeBatch = new List<FoliageSpec>();
        static readonly List<SharedEntry> SweepScratch = new List<SharedEntry>();
        static readonly List<WeakReference> TrackedPlanets = new List<WeakReference>(48);
        static readonly object PlanetLock = new object();
        static int _activePlanetCount;
        static int _totalPlanetCount;

        // atmosphere
        static Action<uint> _allocLut, _freeLut;
        static AtmoInfoFn _atmoInfo;
        static Func<int> _atmoCount;
        static readonly Dictionary<uint, long> LutLastUse = new Dictionary<uint, long>();
        static readonly HashSet<uint> LutFreed = new HashSet<uint>();
        static readonly HashSet<uint> PendingLutAlloc = new HashSet<uint>();
        static readonly List<uint> LutAllocBatch = new List<uint>(8);
        static readonly List<uint> IdScratch = new List<uint>(8);
        static int _lutFreedCount;
        static long _atmoCulled;
        [ThreadStatic] static bool _inGBuffer;

        // clipmap
        static Func<object, int> _actorPartsCount;
        static Func<object, bool> _actorForceImmediate;
        static Func<bool> _actorFirstFrame;
        static readonly ConditionalWeakTable<MyVoxelClipmap, ClipState> ClipStates = new ConditionalWeakTable<MyVoxelClipmap, ClipState>();
        static long _clipSkipped;

        static long _nextSweep;

        public static bool IsInstalled { get { return _installed; } }
        public static string LastFault { get { return _lastFault; } }

        // ---------------------------------------------------------------- config / status

        public static void SetConfig(HookConfig cfg)
        {
            if (cfg != null) _cfg = cfg;
        }

        public static void ResetFault()
        {
            _faulted = false;
            _lastFault = null;
            Interlocked.Exchange(ref _faultCount, 0);
            if (_installed) _state = "active";
        }

        public static string GetStatusSummary()
        {
            int specsCount;
            int sharedArrays;
            lock (FoliageLock)
            {
                specsCount = Specs.Count;
                sharedArrays = Shared.Count * 2;
            }
            return "ActiveHorizonVram[" + _state + (_faulted ? ",FAULTED" : "") + "] dds=" + Canon.DuplicatesCollapsed + "/" + (Canon.EstimatedBytesSaved >> 20) + "MB"
                + " cap=" + _appliedCap
                + " cloud(pinned=" + Volatile.Read(ref _cloudPinned) + ",unpinned=" + Volatile.Read(ref _cloudUnpinned) + ")"
                + " foliage(specs=" + specsCount + ",arrays=" + sharedArrays + ")"
                + " atmoCulled=" + Interlocked.Read(ref _atmoCulled) + " lutsFreed=" + Volatile.Read(ref _lutFreedCount)
                + " clipSkipped=" + Interlocked.Read(ref _clipSkipped)
                + (_lastFault != null ? " lastFault=" + _lastFault : "");
        }

        public static void FillTelemetry(ref VramTelemetrySnapshot snap)
        {
            snap.CloudLayerCount = Volatile.Read(ref _cloudTotal);
            snap.CloudPinnedCount = Volatile.Read(ref _cloudPinned);
            snap.CloudUnpinnedCount = Volatile.Read(ref _cloudUnpinned);
            int atmo = 0;
            try { if (_atmoCount != null) atmo = _atmoCount(); } catch { }
            snap.AtmosphereCount = atmo;
            snap.AtmosphereResidentLuts = Math.Max(0, atmo - Volatile.Read(ref _lutFreedCount));
            snap.AtmosphereDrawsCulled = Interlocked.Read(ref _atmoCulled);
            snap.ActivePlanetCount = Volatile.Read(ref _activePlanetCount);
            snap.TotalPlanetCount = Volatile.Read(ref _totalPlanetCount);
            lock (FoliageLock)
            {
                snap.DeferredFoliageSpecs = Specs.Count;
                snap.ResidentFoliageArrays = Shared.Count * 2;
            }
            snap.DdsCanonicalDuplicatesCollapsed = (int)Canon.DuplicatesCollapsed;
            snap.DdsCanonicalEstimatedBytesSaved = Canon.EstimatedBytesSaved;
        }

        static void PublishCloudCounters()
        {
            int pinned = 0;
            int unpinned = 0;
            foreach (KeyValuePair<uint, CloudState> kv in Clouds)
            {
                if (kv.Value.Pinned) pinned++;
                else unpinned++;
            }
            Volatile.Write(ref _cloudTotal, Clouds.Count);
            Volatile.Write(ref _cloudPinned, pinned);
            Volatile.Write(ref _cloudUnpinned, unpinned);
        }

        // ---------------------------------------------------------------- probe / resolve

        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            var missing = new List<string>();
            Resolve(typeLookup, missing);
            return new Render11HookProbeReport
            {
                AllCoreTargetsFound = missing.Count == 0,
                CompiledDelegateCount = 0,
                ExpectedDelegateCount = 0,
                MissingSummary = missing.Count == 0 ? "none" : string.Join(", ", missing.ToArray()),
            };
        }

        static Targets Resolve(Func<string, Type> look, List<string> missing)
        {
            var r = new Resolver(look, missing);
            var t = new Targets();
            t.Render11 = r.Type("VRageRender.MyRender11");
            t.VoxelMaterials = r.Type("VRageRender.MyVoxelMaterials");
            t.Budget = r.Type("VRage.Render11.Resources.Textures.MyTextureArrayStreamingBudget");
            t.VoxelActor = r.Type("VRage.Render11.GeometryStage.Voxel.MyRenderVoxelActor");
            t.CloudRenderer = r.Type("VRageRender.MyCloudRenderer");
            t.CloudLayer = r.Type("VRageRender.MyCloudLayer");
            t.Pin = r.Type("VRage.Render11.Resources.Textures.MyStreamedTexturePin");
            t.AtmoRenderer = r.Type("VRageRender.MyAtmosphereRenderer");
            t.Atmo = r.Type("VRageRender.MyAtmosphere");
            t.Luts = r.Type("VRageRender.AtmosphereLuts");
            t.FoliagePass = r.Type("VRageRender.MyFoliageRenderingPass");
            t.Managers = r.Type("VRage.Render11.Common.MyManagers");
            t.GlobalRes = r.Type("VRage.Render11.Resources.MyGlobalResources");
            t.FileArrMgr = r.Type("VRage.Render11.Resources.MyFileArrayTextureManager");
            t.RwMgr = r.Type("VRage.Render11.Resources.MyRwTextureManager");
            t.TexMgr = r.Type("VRage.Render11.Resources.Textures.MyTextureStreamingManager");
            t.MatFoliage = r.Type("VRageRender.MaterialFoliage");
            t.MatFoliageData = r.Type("VRageRender.MaterialFoliageData");
            t.FileTexEnum = r.Type("VRage.Render11.Resources.MyFileTextureEnum");
            t.Patterns = r.Type("VRage.Render11.Resources.MyGeneratedTexturePatterns");
            t.IFileArray = r.Type("VRage.Render11.Resources.IFileArrayTexture");
            t.IUav = r.Type("VRage.Render11.Resources.IUavTexture");
            t.IAsyncTex = r.Type("VRage.Render11.Resources.IAsyncTexture");

            t.Set = r.Method(t.VoxelMaterials, "Set", "MyVoxelMaterials.Set(MyRenderVoxelMaterialData[],bool)");
            t.OnDeviceEnd = r.Method(t.VoxelMaterials, "OnDeviceEnd", "MyVoxelMaterials.OnDeviceEnd()");
            t.FeedGpu = r.Method(t.VoxelMaterials, "FeedGPU", null);
            t.Table = r.Field(t.VoxelMaterials, "Table");
            t.GetBudget = r.Method(t.Budget, "GetVoxelMaterialsSlicesBudget", null);
            t.ActorParts = r.Field(t.VoxelActor, "m_parts");
            t.ActorForceImmediate = r.Field(t.VoxelActor, "m_forceImmediate");
            t.ActorFirstFrame = r.Field(t.VoxelActor, "m_firstFrame");
            if (t.VoxelActor != null)
            {
                if (t.VoxelActor.GetProperty("SpherizeCenter", All) == null) missing.Add("MyRenderVoxelActor.SpherizeCenter");
            }
            t.CreateCloud = r.Method(t.CloudRenderer, "CreateCloudLayer", null);
            t.RemoveCloud = r.Method(t.CloudRenderer, "RemoveCloud", null);
            t.CloudUpdate = r.Method(t.CloudRenderer, "Update", null);
            t.CloudLayers = r.Field(t.CloudRenderer, "m_cloudLayers");
            t.PinTexture = r.Field(t.Pin, "m_texture");
            if (t.CloudLayer != null)
            {
                r.Field(t.CloudLayer, "ColorTextureHandle");
                r.Field(t.CloudLayer, "AlphaTextureHandle");
                r.Field(t.CloudLayer, "ColorTexture");
                r.Field(t.CloudLayer, "AlphaTexture");
            }
            if (t.Pin != null && t.Pin.GetMethod("Dispose", All) == null) missing.Add("MyStreamedTexturePin.Dispose");
            t.CreateAtmo = r.Method(t.AtmoRenderer, "CreateAtmosphere", null);
            t.RemoveAtmo = r.Method(t.AtmoRenderer, "RemoveAtmosphere", null);
            t.RenderGBuffer = r.Method(t.AtmoRenderer, "RenderGBuffer", null);
            t.RenderOne = r.Method(t.AtmoRenderer, "RenderOne", null);
            t.AllocateLuts = r.Method(t.AtmoRenderer, "AllocateLuts", null);
            t.AtmoDict = r.Field(t.AtmoRenderer, "m_atmospheres");
            t.AtmoLuts = r.Field(t.AtmoRenderer, "AtmosphereLUT");
            if (t.Luts != null) r.Field(t.Luts, "TransmittanceLut");
            if (t.Atmo != null)
            {
                r.Field(t.Atmo, "WorldMatrix");
                r.Field(t.Atmo, "AtmosphereRadius");
                r.Field(t.Atmo, "PlanetScaleFactor");
                r.Field(t.Atmo, "LutsPrecomputed");
            }
            if (t.FoliagePass != null)
            {
                foreach (MethodInfo m in t.FoliagePass.GetMethods(All | BindingFlags.DeclaredOnly))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (m.Name == "RecordCommands" && ps.Length == 4 && ps[3].ParameterType == typeof(int))
                    {
                        t.RecordCommands = m;
                        break;
                    }
                }
                if (t.RecordCommands == null) missing.Add("MyFoliageRenderingPass.RecordCommands(4)");
            }
            t.EnqueueUpdate = r.Method(t.Render11, "EnqueueUpdate", null);
            t.RenderEnv = r.Field(t.Render11, "Environment");
            t.MgrFileArr = r.Field(t.Managers, "FileArrayTextures");
            t.MgrRw = r.Field(t.Managers, "RwTextures");
            t.MgrGlobal = r.Field(t.Managers, "GlobalResources");
            t.MgrTex = r.Field(t.Managers, "Textures");
            t.GlobalQuality = r.Method(t.GlobalRes, "OnTextureQualityChanged", null);
            t.TexQuality = r.Method(t.TexMgr, "OnTextureQualityChanged", null);
            t.ResCm = r.Field(t.GlobalRes, "FileArrayTextureVoxelCM");
            t.FileArrDispose = r.Method(t.FileArrMgr, "DisposeTex", null);
            t.FileArrInit = r.Method(t.FileArrMgr, "InitFromFilesAsync", null);
            if (t.RwMgr != null && t.IUav != null)
            {
                foreach (MethodInfo m in t.RwMgr.GetMethods(All))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (m.Name == "DisposeTex" && ps.Length == 1 && ps[0].ParameterType.IsByRef && ps[0].ParameterType.GetElementType() == t.IUav)
                        t.RwDisposeUav = m;
                }
                if (t.RwDisposeUav == null) missing.Add("MyRwTextureManager.DisposeTex(ref IUavTexture)");
            }
            try { t.ClipmapUpdate = typeof(MyVoxelClipmap).GetMethod("MoveUpdate", All); }
            catch (AmbiguousMatchException) { }
            if (t.ClipmapUpdate == null) missing.Add("MyVoxelClipmap.MoveUpdate");
            return t;
        }

        // ---------------------------------------------------------------- install / uninstall

        public static bool Install(Harmony harmony, Action<string> log)
        {
            if (harmony == null) return false;
            lock (InstallLock)
            {
                _log = log;
                if (_installed) return true;
                try
                {
                    if (Sync.IsDedicated || MySandboxGame.IsDedicated)
                    {
                        _state = "dedicated-skip";
                        return false;
                    }
                }
                catch
                {
                    _state = "dedicated-check-failed";
                    return false;
                }

                _uninstalling = false;
                _faulted = false;
                _lastFault = null;
                Interlocked.Exchange(ref _faultCount, 0);
                _appliedCap = -1;
                var missing = new List<string>();
                Targets t = Resolve(n => AccessTools.TypeByName(n), missing);
                _harmony = harmony;
                _t = t;

                try { BuildShared(t); }
                catch (Exception ex)
                {
                    Fault("shared delegates", ex);
                    _state = "fault";
                    return false;
                }

                int ok = 0;
                ok += Feature("dds", () => InstallDds(t)) ? 1 : 0;
                ok += Feature("highpool", () => InstallBudget(t)) ? 1 : 0;
                ok += Feature("cloud", () => InstallCloud(t)) ? 1 : 0;
                ok += Feature("foliage", () => InstallFoliage(t)) ? 1 : 0;
                ok += Feature("atmosphere", () => InstallAtmosphere(t)) ? 1 : 0;
                ok += Feature("clipmap", () => InstallClipmap(t)) ? 1 : 0;
                _installed = ok > 0;
                _state = _installed ? "active" : "off";
                SafeLog("ActiveHorizonVram installed " + ok + "/6 features" + (missing.Count != 0 ? "; missing: " + string.Join(", ", missing.ToArray()) : ""));
                return _installed;
            }
        }

        static bool Feature(string name, Func<bool> install)
        {
            try { return install(); }
            catch (Exception ex)
            {
                SafeLog("ActiveHorizonVram feature '" + name + "' unavailable: " + ex.Message);
                return false;
            }
        }

        static void Patch(MethodBase target, string prefix, string postfix, string finalizer)
        {
            Type me = typeof(ActiveHorizonVramHooks);
            MethodInfo pre = prefix == null ? null : me.GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo post = postfix == null ? null : me.GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo fin = finalizer == null ? null : me.GetMethod(finalizer, BindingFlags.Static | BindingFlags.NonPublic);
            _harmony.Patch(target,
                pre == null ? null : new HarmonyMethod(pre),
                post == null ? null : new HarmonyMethod(post),
                null,
                fin == null ? null : new HarmonyMethod(fin));
            if (pre != null) Patched.Add(new KeyValuePair<MethodBase, MethodInfo>(target, pre));
            if (post != null) Patched.Add(new KeyValuePair<MethodBase, MethodInfo>(target, post));
            if (fin != null) Patched.Add(new KeyValuePair<MethodBase, MethodInfo>(target, fin));
        }

        static bool Has(params object[] needed)
        {
            for (int i = 0; i < needed.Length; i++)
                if (needed[i] == null) return false;
            return true;
        }

        static bool InstallDds(Targets t)
        {
            if (!Has(t.Set)) return false;
            if (!_setPatched) PatchSet(t);
            _dedupeReady = true;
            return true;
        }

        static bool _setPatched;

        static void PatchSet(Targets t)
        {
            Patch(t.Set, "SetPrefix", "SetPostfix", null);
            _setPatched = true;
        }

        static bool InstallBudget(Targets t)
        {
            if (!Has(t.GetBudget, t.MgrGlobal, t.ResCm, t.GlobalQuality, t.TexQuality, t.MgrTex, t.EnqueueUpdate)) return false;
            Type iDyn = t.ResCm.FieldType;
            PropertyInfo minSlices = iDyn.GetProperty("MinSlices");
            if (minSlices == null) return false;
            Expression field = Expression.Field(null, t.ResCm);
            _getCmMin = Expression.Lambda<Func<int>>(Expression.Condition(
                Expression.Equal(field, Expression.Constant(null, iDyn)),
                Expression.Constant(-1),
                Expression.Property(field, minSlices))).Compile();
            Expression gr = Expression.Field(null, t.MgrGlobal);
            Expression tm = Expression.Field(null, t.MgrTex);
            _reloadPool = Expression.Lambda<Action>(Expression.Block(
                Expression.Call(gr, t.GlobalQuality),
                Expression.Call(tm, t.TexQuality))).Compile();
            Patch(t.GetBudget, null, "BudgetPostfix", null);
            _budgetReady = true;
            return true;
        }

        static bool InstallCloud(Targets t)
        {
            if (!Has(t.CreateCloud, t.RemoveCloud, t.CloudUpdate, t.CloudLayers, t.PinTexture, t.CloudLayer, t.Pin, t.IAsyncTex)) return false;
            _cloudDict = t.CloudLayers.GetValue(null) as IDictionary;
            _fColorHandle = t.CloudLayer.GetField("ColorTextureHandle", All);
            _fAlphaHandle = t.CloudLayer.GetField("AlphaTextureHandle", All);
            _fColorTex = t.CloudLayer.GetField("ColorTexture", All);
            _fAlphaTex = t.CloudLayer.GetField("AlphaTexture", All);
            _pinDispose = t.Pin.GetMethod("Dispose", All);
            _pinTextureGetter = t.Pin.GetProperty("Texture", All) == null ? null : t.Pin.GetProperty("Texture", All).GetGetMethod(true);
            _pinCtor = t.Pin.GetConstructor(new[] { t.PinTexture.FieldType });
            PropertyInfo isLoadedProp = t.IAsyncTex.GetProperty("IsLoaded", All);
            if (!Has(_cloudDict, _fColorHandle, _fAlphaHandle, _fColorTex, _fAlphaTex, _pinDispose, _pinCtor, _camPos, isLoadedProp)) return false;
            ParameterExpression obj = Expression.Parameter(typeof(object), "tex");
            _isTexLoaded = Expression.Lambda<Func<object, bool>>(
                Expression.Condition(
                    Expression.TypeIs(obj, t.IAsyncTex),
                    Expression.Property(Expression.Convert(obj, t.IAsyncTex), isLoadedProp),
                    Expression.Constant(true)),
                obj).Compile();
            Patch(t.CreateCloud, null, "CreateCloudPostfix", null);
            Patch(t.RemoveCloud, "RemoveCloudPrefix", null, null);
            Patch(t.CloudUpdate, null, "CloudUpdatePostfix", null);
            _cloudReady = true;
            return true;
        }

        static bool InstallFoliage(Targets t)
        {
            if (!Has(t.RecordCommands, t.OnDeviceEnd, t.Table, t.MatFoliage, t.MatFoliageData, t.IFileArray, t.MgrFileArr, t.FileArrDispose, t.FileArrInit,
                     t.FileTexEnum, t.Patterns, t.FeedGpu, _enqueue)) return false;
            _boxedType = typeof(Boxed<>).MakeGenericType(t.MatFoliage);
            Type vm = t.Table.FieldType.GetElementType();
            _fTableFoliage = vm.GetField("Foliage", All);
            if (_fTableFoliage == null) return false;

            ParameterExpression idx = Expression.Parameter(typeof(int), "i");
            ParameterExpression tbl = Expression.Variable(t.Table.FieldType, "tbl");
            _getFoliage = Expression.Lambda<Func<int, object>>(Expression.Block(new[] { tbl },
                Expression.Assign(tbl, Expression.Field(null, t.Table)),
                Expression.Condition(
                    Expression.AndAlso(
                        Expression.NotEqual(tbl, Expression.Constant(null, t.Table.FieldType)),
                        Expression.AndAlso(Expression.GreaterThanOrEqual(idx, Expression.Constant(0)), Expression.LessThan(idx, Expression.ArrayLength(tbl)))),
                    Expression.Convert(Expression.Field(Expression.ArrayAccess(tbl, idx), _fTableFoliage), typeof(object)),
                    Expression.Constant(null, typeof(object)))), idx).Compile();

            ParameterExpression b = Expression.Parameter(typeof(object), "b");
            ParameterExpression v = Expression.Parameter(typeof(object), "v");
            Expression bv = Expression.Field(Expression.Convert(b, _boxedType), "BoxedValue");
            Expression colF = Expression.Field(bv, "ColorTextureArray");
            Expression norF = Expression.Field(bv, "NormalTextureArray");
            _getColorArr = Expression.Lambda<Func<object, object>>(Expression.Convert(colF, typeof(object)), b).Compile();
            _getNormalArr = Expression.Lambda<Func<object, object>>(Expression.Convert(norF, typeof(object)), b).Compile();
            _setColorArr = Expression.Lambda<Action<object, object>>(Expression.Assign(colF, Expression.Convert(v, t.IFileArray)), b, v).Compile();
            _setNormalArr = Expression.Lambda<Action<object, object>>(Expression.Assign(norF, Expression.Convert(v, t.IFileArray)), b, v).Compile();

            ParameterExpression name = Expression.Parameter(typeof(string), "n");
            ParameterExpression files = Expression.Parameter(typeof(string[]), "f");
            ParameterExpression isNormal = Expression.Parameter(typeof(bool), "nm");
            Expression mgr = Expression.Field(null, t.MgrFileArr);
            Expression callC = Expression.Call(mgr, t.FileArrInit, name, files,
                Expression.Constant(Enum.Parse(t.FileTexEnum, "COLOR_METAL"), t.FileTexEnum),
                Expression.Field(null, t.Patterns.GetField("ColorMetal_BC7_SRgb")),
                Expression.Constant(Format.BC7_UNorm_SRgb), Expression.Constant(0));
            Expression callN = Expression.Call(mgr, t.FileArrInit, name, files,
                Expression.Constant(Enum.Parse(t.FileTexEnum, "NORMALMAP_GLOSS"), t.FileTexEnum),
                Expression.Field(null, t.Patterns.GetField("NormalGloss_BC7")),
                Expression.Constant(Format.BC7_UNorm), Expression.Constant(0));
            _initArray = Expression.Lambda<Func<string, string[], bool, object>>(
                Expression.Condition(isNormal, Expression.Convert(callN, typeof(object)), Expression.Convert(callC, typeof(object))),
                name, files, isNormal).Compile();

            ParameterExpression tex = Expression.Parameter(typeof(object), "t");
            ParameterExpression tmp = Expression.Variable(t.IFileArray, "tmp");
            _disposeArray = Expression.Lambda<Action<object>>(Expression.Block(new[] { tmp },
                Expression.Assign(tmp, Expression.Convert(tex, t.IFileArray)),
                Expression.Call(Expression.Field(null, t.MgrFileArr), t.FileArrDispose, tmp, Expression.Constant(true))), tex).Compile();

            _feedGpu = (Action)Delegate.CreateDelegate(typeof(Action), t.FeedGpu);
            if (!_setPatched) PatchSet(t);
            Patch(t.OnDeviceEnd, "OnDeviceEndPrefix", null, null);
            Patch(t.RecordCommands, "RecordCommandsPrefix", null, null);
            _foliageReady = true;
            return true;
        }

        static bool InstallAtmosphere(Targets t)
        {
            if (!Has(t.CreateAtmo, t.RemoveAtmo, t.RenderGBuffer, t.RenderOne, t.AllocateLuts, t.AtmoDict, t.AtmoLuts, t.Luts, t.Atmo,
                     t.RwDisposeUav, t.MgrRw, t.IUav)) return false;
            Expression lutDict = Expression.Field(null, t.AtmoLuts);
            Expression atmDict = Expression.Field(null, t.AtmoDict);
            ParameterExpression id = Expression.Parameter(typeof(uint), "id");
            ParameterExpression luts = Expression.Variable(t.Luts, "luts");
            ParameterExpression atm = Expression.Variable(t.Atmo, "atm");
            ParameterExpression tex = Expression.Variable(t.IUav, "tex");
            Expression lutTex = Expression.Field(luts, "TransmittanceLut");

            _freeLut = Expression.Lambda<Action<uint>>(Expression.Block(new[] { luts, tex },
                Expression.IfThen(Expression.Call(lutDict, "TryGetValue", null, id, luts),
                    Expression.Block(
                        Expression.Assign(tex, lutTex),
                        Expression.Call(Expression.Field(null, t.MgrRw), t.RwDisposeUav, tex),
                        Expression.Assign(lutTex, Expression.Constant(null, t.IUav)),
                        Expression.Assign(Expression.Property(lutDict, "Item", id), luts)))), id).Compile();

            _allocLut = Expression.Lambda<Action<uint>>(Expression.Block(new[] { luts, atm },
                Expression.IfThen(Expression.Call(lutDict, "TryGetValue", null, id, luts),
                    Expression.Block(
                        Expression.Call(null, t.AllocateLuts, luts),
                        Expression.Assign(Expression.Property(lutDict, "Item", id), luts))),
                Expression.IfThen(Expression.Call(atmDict, "TryGetValue", null, id, atm),
                    Expression.Block(
                        Expression.Assign(Expression.Field(atm, "LutsPrecomputed"), Expression.Constant(false)),
                        Expression.Assign(Expression.Property(atmDict, "Item", id), atm)))), id).Compile();

            ParameterExpression cOut = Expression.Parameter(typeof(Vector3D).MakeByRefType(), "center");
            ParameterExpression rOut = Expression.Parameter(typeof(double).MakeByRefType(), "radius");
            _atmoInfo = Expression.Lambda<AtmoInfoFn>(Expression.Block(new[] { atm },
                Expression.Condition(
                    Expression.Call(atmDict, "TryGetValue", null, id, atm),
                    Expression.Block(
                        Expression.Assign(cOut, Expression.Property(Expression.Field(atm, "WorldMatrix"), "Translation")),
                        Expression.Assign(rOut, Expression.Convert(Expression.Multiply(
                            Expression.Field(atm, "AtmosphereRadius"), Expression.Field(atm, "PlanetScaleFactor")), typeof(double))),
                        Expression.Constant(true)),
                    Expression.Block(
                        Expression.Assign(cOut, Expression.Default(typeof(Vector3D))),
                        Expression.Assign(rOut, Expression.Constant(0.0)),
                        Expression.Constant(false)))), id, cOut, rOut).Compile();

            PropertyInfo count = t.AtmoRenderer.GetProperty("Count", All);
            if (count != null)
                _atmoCount = Expression.Lambda<Func<int>>(Expression.Property(null, count)).Compile();

            Patch(t.CreateAtmo, null, "CreateAtmospherePostfix", null);
            Patch(t.RemoveAtmo, "RemoveAtmospherePrefix", null, null);
            Patch(t.RenderOne, "RenderOnePrefix", null, null);
            Patch(t.RenderGBuffer, "GBufferPrefix", null, "GBufferFinalizer");
            _atmoReady = true;
            _atmoCullReady = true;
            return true;
        }

        static bool InstallClipmap(Targets t)
        {
            if (!Has(t.ClipmapUpdate, t.VoxelActor, t.ActorParts, t.ActorForceImmediate, t.ActorFirstFrame)) return false;
            ParameterExpression o = Expression.Parameter(typeof(object), "o");
            Expression a = Expression.Convert(o, t.VoxelActor);
            if (_actorCenter == null)
            {
                // SE 1.211 MyVoxelCellComponent.cs:346-347: MyRenderVoxelActor.SpherizeCenter is already world-space;
                // SpherizeCenterWorld double-transforms by Owner.WorldMatrix and shifts planet centers away from camera.
                PropertyInfo centerProp = t.VoxelActor.GetProperty("SpherizeCenter", All);
                if (centerProp == null) return false;
                _actorCenter = Expression.Lambda<Func<object, Vector3D>>(Expression.Property(a, centerProp), o).Compile();
            }
            _actorPartsCount = Expression.Lambda<Func<object, int>>(
                Expression.Property(Expression.Field(a, t.ActorParts), "Count"), o).Compile();
            _actorForceImmediate = Expression.Lambda<Func<object, bool>>(Expression.Field(a, t.ActorForceImmediate), o).Compile();
            _actorFirstFrame = Expression.Lambda<Func<bool>>(Expression.Field(null, t.ActorFirstFrame)).Compile();
            Patch(t.ClipmapUpdate, "ClipmapUpdatePrefix", null, null);
            _clipReady = true;
            return true;
        }

        static void BuildShared(Targets t)
        {
            if (t.EnqueueUpdate != null)
                _enqueue = (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), t.EnqueueUpdate);
            if (t.RenderEnv != null)
            {
                Expression env = Expression.Field(null, t.RenderEnv);
                _camPos = Expression.Lambda<Func<Vector3D>>(
                    Expression.Field(Expression.Field(env, "Matrices"), "CameraPosition")).Compile();
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                if (!_installed && Patched.Count == 0) return;
                _uninstalling = true;
                Harmony h = harmony ?? _harmony;
                Action<Action> enqueue = _enqueue;
                bool deviceAlive = false;
                try
                {
                    var dev = RenderEngineHooks.GetDevice();
                    deviceAlive = dev != null && !dev.IsDisposed;
                }
                catch { }

                // If DX11 is still alive (mid-session unload), restore ALL deferred clouds/foliage/LUTs/high-pool on RT1 FIRST
                // while safety prefixes remain installed, then unpatch and clear on RT1 after restoration completes.
                if (deviceAlive && enqueue != null)
                {
                    try
                    {
                        enqueue(() =>
                        {
                            RestoreVanillaOnRenderThread();
                            FinishUnpatchAndClear(h);
                        });
                        return;
                    }
                    catch { }
                }

                // Process exit / disposed device: no DX11 restoration possible, unpatch and clear immediately.
                FinishUnpatchAndClear(h);
            }
        }

        static void RestoreVanillaOnRenderThread()
        {
            try
            {
                if (_cloudReady)
                {
                    lock (CloudLock)
                    {
                        foreach (KeyValuePair<uint, CloudState> kv in new List<KeyValuePair<uint, CloudState>>(Clouds))
                            if (!kv.Value.Pinned) Repin(kv.Key, kv.Value);
                    }
                }
                if (_foliageReady && _initArray != null)
                {
                    lock (FoliageLock)
                    {
                        var specs = new List<FoliageSpec>(Specs.Values);
                        for (int i = 0; i < specs.Count; i++)
                        {
                            FoliageSpec s = specs[i];
                            if (s.Boxed == null) continue;
                            if (s.Entry != null)
                            {
                                s.Entry.Boxeds.Remove(s.Boxed);
                                s.Entry = null;
                                _setColorArr(s.Boxed, null);
                                _setNormalArr(s.Boxed, null);
                            }
                            if (_getColorArr(s.Boxed) == null || _getNormalArr(s.Boxed) == null)
                            {
                                object c = _initArray("MyVoxelMaterial1.FoliageColorTextureArray", s.Color, false);
                                object n = _initArray("MyVoxelMaterial1.FoliageNormalTextureArray", s.Normal, true);
                                _setColorArr(s.Boxed, c);
                                _setNormalArr(s.Boxed, n);
                            }
                        }
                        foreach (SharedEntry e in new List<SharedEntry>(Shared.Values))
                            DisposeSharedLocked(e);
                    }
                }
                if (_atmoReady && _allocLut != null)
                {
                    List<uint> freed;
                    lock (LutLock)
                    {
                        freed = new List<uint>(LutFreed);
                        LutFreed.Clear();
                        PendingLutAlloc.Clear();
                        Volatile.Write(ref _lutFreedCount, 0);
                    }
                    for (int i = 0; i < freed.Count; i++)
                        _allocLut(freed[i]);
                }
                if (_budgetReady && _appliedCap == 1 && _reloadPool != null)
                {
                    _cfg = new HookConfig { HighPoolCap = false };
                    _reloadPool();
                    _appliedCap = 0;
                }
            }
            catch { }
        }

        static void FinishUnpatchAndClear(Harmony h)
        {
            lock (InstallLock)
            {
                _dedupeReady = _budgetReady = _cloudReady = _foliageReady = _atmoReady = _atmoCullReady = _clipReady = false;
                if (h != null)
                {
                    foreach (KeyValuePair<MethodBase, MethodInfo> kv in Patched)
                    {
                        try { h.Unpatch(kv.Key, kv.Value); } catch { }
                    }
                }
                Patched.Clear();
                _setPatched = false;
                _installed = false;
                _uninstalling = false;
                _harmony = null;
                _t = null;
                lock (CloudLock)
                {
                    Clouds.Clear();
                    Volatile.Write(ref _cloudTotal, 0);
                    Volatile.Write(ref _cloudPinned, 0);
                    Volatile.Write(ref _cloudUnpinned, 0);
                }
                lock (FoliageLock)
                {
                    Specs.Clear();
                    Shared.Clear();
                    Pending.Clear();
                    PendingMaterialize.Clear();
                }
                lock (PlanetLock)
                {
                    TrackedPlanets.Clear();
                    _activePlanetCount = 0;
                    _totalPlanetCount = 0;
                }
                lock (LutLock)
                {
                    LutLastUse.Clear();
                    LutFreed.Clear();
                    PendingLutAlloc.Clear();
                    Volatile.Write(ref _lutFreedCount, 0);
                }
                Canon.Flush();
                _state = "off";
                _log = null;
            }
        }

        // ---------------------------------------------------------------- render-thread tick / session

        public static void OnRenderThreadTick()
        {
            if (!_installed || _uninstalling) return;
            try
            {
                long now = Stopwatch.GetTimestamp();
                // Drain deferred foliage array creations and lazy atmosphere LUT allocations strictly on RT1
                // BEFORE MyRenderScheduler dispatches FoliageRenderer / GBufferResolver / TransparentRendering workers!
                if (_foliageReady)
                    DrainPendingFoliageMaterialize(now);
                if (_atmoReady)
                    DrainPendingLutAlloc(now);
                if (now >= _nextReloadCheck)
                {
                    _nextReloadCheck = now + Stopwatch.Frequency;
                    CheckHighPoolReload();
                    RefreshPlanetCounts();
                }
                if (now >= _nextSweep)
                {
                    _nextSweep = now + (long)(SweepSeconds * Stopwatch.Frequency);
                    if (_foliageReady) SweepFoliage(now);
                    if (_atmoReady) SweepLuts(now);
                    Canon.Flush();
                }
            }
            catch (Exception ex) { Fault("tick", ex); }
        }

        public static void OnSessionUnload()
        {
            Canon.Flush();
            Canon.ResetSession();
            lock (PlanetLock)
            {
                TrackedPlanets.Clear();
                _activePlanetCount = 0;
                _totalPlanetCount = 0;
            }
            // Enqueue DX11/RT1-owned state cleanup onto RT1 instead of mutating DX11 managers from the game thread.
            if (_enqueue != null)
            {
                try { _enqueue(OnSessionUnloadRenderThread); }
                catch (Exception ex) { Fault("session unload enqueue", ex); }
            }
        }

        static void OnSessionUnloadRenderThread()
        {
            try
            {
                lock (CloudLock)
                {
                    Clouds.Clear();
                    Volatile.Write(ref _cloudTotal, 0);
                    Volatile.Write(ref _cloudPinned, 0);
                    Volatile.Write(ref _cloudUnpinned, 0);
                }
                lock (FoliageLock)
                {
                    Pending.Clear();
                    PendingMaterialize.Clear();
                    if (_foliageReady)
                    {
                        // Dispose shared GPU arrays while keeping Specs entries (with s.Entry = null) until next Set()
                        // so any late unloading-screen FoliageRenderer draw safely skips instead of binding null SRVs.
                        foreach (SharedEntry e in new List<SharedEntry>(Shared.Values))
                            DisposeSharedLocked(e);
                    }
                }
                lock (LutLock)
                {
                    LutLastUse.Clear();
                    LutFreed.Clear();
                    PendingLutAlloc.Clear();
                    Volatile.Write(ref _lutFreedCount, 0);
                }
                _appliedCap = -1;
            }
            catch (Exception ex) { Fault("session unload RT1", ex); }
        }

        static void RefreshPlanetCounts()
        {
            if (_camPos == null || _actorCenter == null) return;
            Vector3D cam = _camPos();
            HookConfig c = _cfg;
            int total = 0;
            int active = 0;
            lock (PlanetLock)
            {
                for (int i = TrackedPlanets.Count - 1; i >= 0; i--)
                {
                    MyVoxelClipmap cm = TrackedPlanets[i].Target as MyVoxelClipmap;
                    if (cm == null)
                    {
                        TrackedPlanets.RemoveAt(i);
                        continue;
                    }
                    object actor = cm.Actor;
                    float? sr = cm.SpherizeRadius;
                    if (actor == null || !sr.HasValue || sr.Value <= 0f || actor.GetType() != _t.VoxelActor)
                        continue;
                    total++;
                    double dist = (cam - _actorCenter(actor)).Length();
                    if (ActiveHorizonPolicyCore.IsWithinVoxelActiveHorizon(dist, sr.Value, c.HorizonRadiusMult, c.HorizonMinAltitudeM))
                        active++;
                }
            }
            Volatile.Write(ref _totalPlanetCount, total);
            Volatile.Write(ref _activePlanetCount, active);
        }

        static void CheckHighPoolReload()
        {
            if (!_budgetReady || _getCmMin == null) return;
            HookConfig c = _cfg;
            bool want = c.HighPoolCap && !_faulted;
            int wantState = want ? 1 : 0;
            bool capsChanged = want && (_appliedCmCap != c.MaxCmSlices || _appliedNgCap != c.MaxNgSlices || _appliedExtCap != c.MaxExtSlices);
            if (_appliedCap == wantState && !capsChanged) return;
            int cm = _getCmMin();
            if (cm < 0) return; // arrays not created yet; the budget postfix will apply at creation
            if (!capsChanged && (want ? cm <= c.MaxCmSlices : _appliedCap == -1))
            {
                _appliedCap = wantState;
                _appliedCmCap = c.MaxCmSlices;
                _appliedNgCap = c.MaxNgSlices;
                _appliedExtCap = c.MaxExtSlices;
                return;
            }
            _appliedCap = wantState;
            _appliedCmCap = c.MaxCmSlices;
            _appliedNgCap = c.MaxNgSlices;
            _appliedExtCap = c.MaxExtSlices;
            _enqueue(_reloadPool);
        }

        // ---------------------------------------------------------------- 1/5 voxel material Set hooks

        static string CanonPath(string p)
        {
            bool dup;
            long saved;
            return Canon.Canonicalize(p, out dup, out saved);
        }

        static void SetPrefix(VRage.MyRenderVoxelMaterialData[] list, bool update)
        {
            if (_faulted || list == null) return;
            try
            {
                HookConfig c = _cfg;
                if (c.DdsDedupe && _dedupeReady)
                {
                    var allPaths = new List<string>(list.Length * 6);
                    for (int i = 0; i < list.Length; i++)
                    {
                        VRage.MyRenderVoxelMaterialData.TextureSet[] sets = list[i].TextureSets;
                        if (sets == null) continue;
                        for (int k = 0; k < sets.Length; k++)
                        {
                            VRage.MyRenderVoxelMaterialData.TextureSet ts = sets[k];
                            allPaths.Add(ts.ColorMetalXZnY);
                            allPaths.Add(ts.ColorMetalY);
                            allPaths.Add(ts.NormalGlossXZnY);
                            allPaths.Add(ts.NormalGlossY);
                            allPaths.Add(ts.ExtXZnY);
                            allPaths.Add(ts.ExtY);
                        }
                    }
                    Canon.PrepareSizeBuckets(allPaths);
                    for (int i = 0; i < list.Length; i++)
                    {
                        VRage.MyRenderVoxelMaterialData.TextureSet[] sets = list[i].TextureSets;
                        if (sets == null) continue;
                        for (int k = 0; k < sets.Length; k++)
                        {
                            VRage.MyRenderVoxelMaterialData.TextureSet ts = sets[k];
                            ts.ColorMetalXZnY = CanonPath(ts.ColorMetalXZnY);
                            ts.ColorMetalY = CanonPath(ts.ColorMetalY);
                            ts.NormalGlossXZnY = CanonPath(ts.NormalGlossXZnY);
                            ts.NormalGlossY = CanonPath(ts.NormalGlossY);
                            ts.ExtXZnY = CanonPath(ts.ExtXZnY);
                            ts.ExtY = CanonPath(ts.ExtY);
                            sets[k] = ts;
                        }
                    }
                }
                if (_foliageReady)
                {
                    lock (FoliageLock)
                    {
                        Pending.Clear();
                        bool defer = c.FoliageOnDemand && !update;
                        for (int i = 0; i < list.Length; i++)
                        {
                            int matIdx = update ? list[i].Index : i;
                            object old = _getFoliage(matIdx);
                            FoliageSpec oldSpec;
                            if (old != null && Specs.TryGetValue(old, out oldSpec))
                                DetachSpecLocked(oldSpec);
                            // Vanilla MyVoxelMaterials.Set passes Table[i] (not Table[num]) to UpdateFoliage on update=true; guard both slots.
                            if (update && matIdx != i)
                            {
                                object oldByI = _getFoliage(i);
                                if (oldByI != null && Specs.TryGetValue(oldByI, out oldSpec))
                                    DetachSpecLocked(oldSpec);
                            }
                            if (!defer || !list[i].Foliage.HasValue) continue;
                            VRage.MyRenderFoliageData f = list[i].Foliage.Value;
                            if (f.Entries == null || f.Entries.Length == 0) continue;
                            Pending.Add(BuildSpec(matIdx, f));
                            list[i].Foliage = null;
                        }
                    }
                }
            }
            catch (Exception ex) { Fault("Set.prefix", ex); }
        }

        static FoliageSpec BuildSpec(int index, VRage.MyRenderFoliageData f)
        {
            int n = f.Entries.Length;
            var s = new FoliageSpec
            {
                Index = index,
                Density = f.Density,
                FoliageType = f.Type,
                Scale = f.Entries[0].Size,
                ScaleVar = f.Entries[0].SizeVariation,
                TexturesNum = (uint)n,
                Color = new string[n],
                Normal = new string[n],
            };
            var key = new System.Text.StringBuilder(n * 64);
            for (int i = 0; i < n; i++)
            {
                s.Color[i] = f.Entries[i].ColorAlphaTexture;
                s.Normal[i] = f.Entries[i].NormalGlossTexture;
                key.Append(CanonPath(s.Color[i])).Append(';');
            }
            key.Append('|');
            for (int i = 0; i < n; i++)
                key.Append(CanonPath(s.Normal[i])).Append(';');
            s.Key = key.ToString();
            return s;
        }

        static void SetPostfix(VRage.MyRenderVoxelMaterialData[] list, bool update)
        {
            lock (FoliageLock)
            {
                if (Pending.Count == 0) return;
                try
                {
                    Targets t = _t;
                    Array table = (Array)t.Table.GetValue(null);
                    for (int p = 0; p < Pending.Count; p++)
                    {
                        FoliageSpec s = Pending[p];
                        if (table == null || s.Index >= table.Length) continue;
                        object data = Activator.CreateInstance(t.MatFoliageData);
                        t.MatFoliageData.GetField("Scale", All).SetValue(data, s.Scale);
                        t.MatFoliageData.GetField("ScaleVar", All).SetValue(data, s.ScaleVar);
                        t.MatFoliageData.GetField("TexturesNum", All).SetValue(data, s.TexturesNum);
                        object mf = Activator.CreateInstance(t.MatFoliage);
                        t.MatFoliage.GetField("Type", All).SetValue(mf, s.FoliageType);
                        t.MatFoliage.GetField("Density", All).SetValue(mf, s.Density);
                        t.MatFoliage.GetField("Data", All).SetValue(mf, data);
                        object boxed = Activator.CreateInstance(_boxedType, mf);
                        object elem = table.GetValue(s.Index);
                        _fTableFoliage.SetValue(elem, boxed);
                        table.SetValue(elem, s.Index);
                        s.Boxed = boxed;
                        Specs[boxed] = s;
                    }
                    Pending.Clear();
                    _enqueue(_feedGpu);
                }
                catch (Exception ex)
                {
                    Pending.Clear();
                    Fault("Set.postfix", ex);
                }
            }
        }

        static void OnDeviceEndPrefix()
        {
            // Dispose all aliased shared foliage arrays and null their BoxedValue fields BEFORE Keen's OnDeviceEnd
            // loops over Table[i] calling ClearFoliage (prevents pooled MyFileArrayTexture double-deallocate on Alt+Enter/reset).
            try
            {
                lock (FoliageLock)
                {
                    Pending.Clear();
                    PendingMaterialize.Clear();
                    foreach (SharedEntry e in new List<SharedEntry>(Shared.Values))
                        DisposeSharedLocked(e);
                    Specs.Clear();
                }
            }
            catch (Exception ex) { Fault("OnDeviceEnd.prefix", ex); }
        }

        static void DetachSpecLocked(FoliageSpec s)
        {
            PendingMaterialize.Remove(s);
            if (s.Boxed != null)
            {
                _setColorArr(s.Boxed, null);
                _setNormalArr(s.Boxed, null);
                if (s.Entry != null) s.Entry.Boxeds.Remove(s.Boxed);
                Specs.Remove(s.Boxed);
            }
            s.Entry = null;
        }

        /// <summary>
        /// Runs on MyRenderScheduler's FoliageRenderer worker thread! NEVER allocate DX11 resources here.
        /// If a deferred material is not yet materialized, queue it for RT1 creation on the next DrawGameScene prefix and skip this 1 draw frame cleanly.
        /// </summary>
        static bool RecordCommandsPrefix(object stream, int voxelMatId)
        {
            if (stream == null) return true;
            try
            {
                lock (FoliageLock)
                {
                    if (Specs.Count == 0) return true;
                    object boxed = _getFoliage(voxelMatId);
                    if (boxed == null) return false;
                    FoliageSpec s;
                    if (!Specs.TryGetValue(boxed, out s)) return true;
                    SharedEntry e = s.Entry;
                    if (e != null && _getColorArr(boxed) != null && _getNormalArr(boxed) != null)
                    {
                        e.LastUsed = Stopwatch.GetTimestamp();
                        return true;
                    }
                    if (!_faulted)
                        PendingMaterialize.Add(s);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Fault("RecordCommands.prefix", ex);
                // Only fail closed if deferred specs exist that could have null ColorTextureArray.
                lock (FoliageLock)
                    return Specs.Count == 0;
            }
        }

        static void DrainPendingFoliageMaterialize(long now)
        {
            MaterializeBatch.Clear();
            lock (FoliageLock)
            {
                if (PendingMaterialize.Count == 0) return;
                foreach (FoliageSpec s in PendingMaterialize)
                    MaterializeBatch.Add(s);
                PendingMaterialize.Clear();
            }

            // Perform all DX11 InitFromFilesAsync strictly on RT1 (outside MyRenderScheduler worker execution).
            for (int i = 0; i < MaterializeBatch.Count; i++)
            {
                FoliageSpec s = MaterializeBatch[i];
                if (s.Boxed == null) continue;
                SharedEntry e;
                bool needCreate = false;
                lock (FoliageLock)
                {
                    if (!Specs.ContainsKey(s.Boxed)) continue;
                    if (!Shared.TryGetValue(s.Key, out e))
                        needCreate = true;
                }
                if (needCreate)
                {
                    object c = _initArray("MyVoxelMaterial1.FoliageColorTextureArray", s.Color, false);
                    object n = _initArray("MyVoxelMaterial1.FoliageNormalTextureArray", s.Normal, true);
                    if (c == null || n == null)
                    {
                        if (c != null) _disposeArray(c);
                        if (n != null) _disposeArray(n);
                        continue;
                    }
                    e = new SharedEntry { Key = s.Key, ColorArr = c, NormalArr = n, LastUsed = now };
                    lock (FoliageLock)
                    {
                        SharedEntry existing;
                        if (Shared.TryGetValue(s.Key, out existing))
                        {
                            _disposeArray(c);
                            _disposeArray(n);
                            e = existing;
                        }
                        else
                        {
                            Shared[s.Key] = e;
                        }
                    }
                }
                lock (FoliageLock)
                {
                    if (!Specs.ContainsKey(s.Boxed)) continue;
                    if (s.Entry == null)
                    {
                        s.Entry = e;
                        e.Boxeds.Add(s.Boxed);
                    }
                    _setColorArr(s.Boxed, e.ColorArr);
                    _setNormalArr(s.Boxed, e.NormalArr);
                    e.LastUsed = now;
                }
            }
            MaterializeBatch.Clear();
        }

        static void DisposeShared(SharedEntry e)
        {
            lock (FoliageLock)
            {
                DisposeSharedLocked(e);
            }
        }

        static void DisposeSharedLocked(SharedEntry e)
        {
            for (int i = 0; i < e.Boxeds.Count; i++)
            {
                object b = e.Boxeds[i];
                _setColorArr(b, null);
                _setNormalArr(b, null);
                FoliageSpec s;
                if (Specs.TryGetValue(b, out s) && ReferenceEquals(s.Entry, e)) s.Entry = null;
            }
            e.Boxeds.Clear();
            if (e.ColorArr != null) _disposeArray(e.ColorArr);
            if (e.NormalArr != null) _disposeArray(e.NormalArr);
            e.ColorArr = null;
            e.NormalArr = null;
            Shared.Remove(e.Key);
        }

        static void SweepFoliage(long now)
        {
            if (_faulted || !_cfg.FoliageOnDemand) return;
            long idle = (long)(FoliageIdleSeconds * Stopwatch.Frequency);
            lock (FoliageLock)
            {
                if (Shared.Count == 0) return;
                SweepScratch.Clear();
                foreach (KeyValuePair<string, SharedEntry> kv in Shared)
                    if (now - kv.Value.LastUsed > idle) SweepScratch.Add(kv.Value);
                for (int i = 0; i < SweepScratch.Count; i++)
                    DisposeSharedLocked(SweepScratch[i]);
                SweepScratch.Clear();
            }
        }

        // ---------------------------------------------------------------- 2 high pool

        static void BudgetPostfix(ref int cmSlices, ref int ngSlices, ref int extSlices)
        {
            if (_faulted) return;
            try
            {
                HookConfig c = _cfg;
                ActiveHorizonSliceCaps caps = ActiveHorizonPolicyCore.ApplyActiveHorizonSliceCaps(
                    cmSlices, ngSlices, extSlices, c.MaxCmSlices, c.MaxNgSlices, c.MaxExtSlices, c.HighPoolCap);
                cmSlices = caps.CmSlices;
                ngSlices = caps.NgSlices;
                extSlices = caps.ExtSlices;
            }
            catch (Exception ex) { Fault("budget.postfix", ex); }
        }

        // ---------------------------------------------------------------- 4 clouds

        static List<uint> SnapshotKeysLocked(Dictionary<uint, CloudState> d)
        {
            CloudKeys.Clear();
            foreach (KeyValuePair<uint, CloudState> kv in d) CloudKeys.Add(kv.Key);
            return CloudKeys;
        }

        static void CreateCloudPostfix(ref MyCloudLayerSettingsRender settings)
        {
            if (_faulted || _uninstalling) return;
            try
            {
                lock (CloudLock)
                {
                    Clouds[settings.ID] = new CloudState
                    {
                        Center = settings.CenterPoint,
                        Radius = Math.Max(settings.Altitude, settings.MaxPlanetHillRadius),
                        Pinned = true,
                    };
                    PublishCloudCounters();
                }
            }
            catch (Exception ex) { Fault("CreateCloudLayer.postfix", ex); }
        }

        static void RemoveCloudPrefix(uint ID, bool fadeOut)
        {
            if (fadeOut) return;
            lock (CloudLock)
            {
                if (Clouds.Remove(ID))
                    PublishCloudCounters();
            }
        }

        static void CloudUpdatePostfix()
        {
            if (_faulted || _uninstalling) return;
            try
            {
                long now = Stopwatch.GetTimestamp();
                if (now < _nextCloudPass) return;
                _nextCloudPass = now + (long)(CloudPeriodSeconds * Stopwatch.Frequency);
                bool gov = _cfg.CloudPinGovernor;
                Vector3D cam = _camPos();
                lock (CloudLock)
                {
                    if (Clouds.Count == 0) return;
                    List<uint> keys = SnapshotKeysLocked(Clouds);
                    bool changed = false;
                    for (int i = 0; i < keys.Count; i++)
                    {
                        CloudState s = Clouds[keys[i]];
                        bool want = true;
                        if (gov)
                            want = ActiveHorizonPolicyCore.ShouldPinCloudLayer(s.Pinned, (s.Center - cam).Length(), s.Radius);
                        if (s.Pinned && !want) { if (Unpin(keys[i], s)) changed = true; }
                        else if (!s.Pinned && want) { Repin(keys[i], s); changed = true; }
                    }
                    if (changed) PublishCloudCounters();
                }
            }
            catch (Exception ex) { Fault("Cloud.Update.postfix", ex); }
        }

        static bool Unpin(uint id, CloudState s)
        {
            object key = id;
            if (!_cloudDict.Contains(key)) return false;
            object layer = _cloudDict[key];
            // Wait until both cloud textures finish their initial async load so Keen's low-mip cache is populated before unpinning.
            if (_isTexLoaded != null)
            {
                object colTexObj = _fColorTex.GetValue(layer);
                object alpTexObj = _fAlphaTex.GetValue(layer);
                if ((colTexObj != null && !_isTexLoaded(colTexObj)) || (alpTexObj != null && !_isTexLoaded(alpTexObj)))
                    return false;
            }
            object cp = _fColorHandle.GetValue(layer);
            object ap = _fAlphaHandle.GetValue(layer);
            object ct = _t.PinTexture.GetValue(cp);
            object at = _t.PinTexture.GetValue(ap);
            if (ct == null && at == null) return false;
            s.ColorTex = ct;
            s.AlphaTex = at;
            _pinDispose.Invoke(cp, null);
            _pinDispose.Invoke(ap, null);
            object empty = Activator.CreateInstance(_t.Pin);
            _fColorHandle.SetValue(layer, empty);
            _fAlphaHandle.SetValue(layer, empty);
            _cloudDict[key] = layer;
            s.Pinned = false;
            Interlocked.Increment(ref _cloudUnpins);
            return true;
        }

        static void Repin(uint id, CloudState s)
        {
            object key = id;
            if (!_cloudDict.Contains(key)) { s.Pinned = true; return; }
            if (s.ColorTex == null && s.AlphaTex == null) { s.Pinned = true; return; }
            object layer = _cloudDict[key];
            if (s.ColorTex != null)
            {
                object pin = _pinCtor.Invoke(new[] { s.ColorTex });
                _fColorHandle.SetValue(layer, pin);
                if (_pinTextureGetter != null) _fColorTex.SetValue(layer, _pinTextureGetter.Invoke(pin, null));
            }
            if (s.AlphaTex != null)
            {
                object pin = _pinCtor.Invoke(new[] { s.AlphaTex });
                _fAlphaHandle.SetValue(layer, pin);
                if (_pinTextureGetter != null) _fAlphaTex.SetValue(layer, _pinTextureGetter.Invoke(pin, null));
            }
            _cloudDict[key] = layer;
            s.ColorTex = null;
            s.AlphaTex = null;
            s.Pinned = true;
            Interlocked.Increment(ref _cloudRepins);
        }

        // ---------------------------------------------------------------- 6 atmosphere (strictly RT1-allocated LUTs; worker-safe RenderOnePrefix)

        static void CreateAtmospherePostfix(uint ID)
        {
            if (_faulted || _uninstalling || !_cfg.AtmosphereLazyLut) return;
            try
            {
                _freeLut(ID);
                lock (LutLock)
                {
                    LutFreed.Add(ID);
                    PendingLutAlloc.Remove(ID);
                    Volatile.Write(ref _lutFreedCount, LutFreed.Count);
                }
            }
            catch (Exception ex) { Fault("CreateAtmosphere.postfix", ex); }
        }

        static void RemoveAtmospherePrefix(uint ID, bool fadeOut)
        {
            if (fadeOut) return;
            lock (LutLock)
            {
                LutFreed.Remove(ID);
                PendingLutAlloc.Remove(ID);
                Volatile.Write(ref _lutFreedCount, LutFreed.Count);
                LutLastUse.Remove(ID);
            }
        }

        static void GBufferPrefix() { _inGBuffer = true; }

        static void GBufferFinalizer() { _inGBuffer = false; }

        /// <summary>
        /// Runs on parallel MyRenderScheduler worker threads (MyGBufferResolver.DoWork + MyTransparentRendering.DoWork)!
        /// NEVER calls AllocateLuts / CreateUav or mutates m_atmospheres off RT1.
        /// Even if _faulted, checks LutFreed under LutLock so vanilla RenderOne NEVER draws with a null TransmittanceLut.
        /// </summary>
        static bool RenderOnePrefix(Vector3D cameraPosition, ref Matrix viewProj, uint atmosphereId)
        {
            if (!_atmoReady) return true;
            try
            {
                if (!_faulted && !_uninstalling && _inGBuffer && _cfg.AtmosphereCull && _atmoCullReady)
                {
                    Vector3D center;
                    double radius;
                    if (_atmoInfo(atmosphereId, out center, out radius))
                    {
                        Vector3D dir = center - cameraPosition;
                        double dist = dir.Length();
                        Vector3D fwd = new Vector3D(viewProj.M14, viewProj.M24, viewProj.M34);
                        double fl = fwd.Length();
                        // Signed projection in METERS along camera unit forward (matches ShouldCullAtmosphereDraw).
                        double forwardProjM = (fl > 1e-12) ? Vector3D.Dot(dir, fwd) / fl : dist;
                        if (ActiveHorizonPolicyCore.ShouldCullAtmosphereDraw(dist, radius, forwardProjM, dist < radius))
                        {
                            Interlocked.Increment(ref _atmoCulled);
                            return false;
                        }
                    }
                }

                long now = Stopwatch.GetTimestamp();
                lock (LutLock)
                {
                    LutLastUse[atmosphereId] = now;
                    if (LutFreed.Contains(atmosphereId))
                    {
                        // Queue for RT1 allocation before next frame's workers; skip this single draw frame cleanly.
                        PendingLutAlloc.Add(atmosphereId);
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Fault("RenderOne.prefix", ex);
                lock (LutLock)
                {
                    if (LutFreed.Contains(atmosphereId))
                    {
                        PendingLutAlloc.Add(atmosphereId);
                        return false;
                    }
                }
            }
            return true;
        }

        static void DrainPendingLutAlloc(long now)
        {
            LutAllocBatch.Clear();
            lock (LutLock)
            {
                if (PendingLutAlloc.Count == 0) return;
                foreach (uint id in PendingLutAlloc)
                    LutAllocBatch.Add(id);
                PendingLutAlloc.Clear();
            }
            // Strictly on RT1 (DrawGameScenePrefix, before MyRenderScheduler launches workers).
            for (int i = 0; i < LutAllocBatch.Count; i++)
            {
                uint id = LutAllocBatch[i];
                _allocLut(id);
                lock (LutLock)
                {
                    LutFreed.Remove(id);
                    LutLastUse[id] = now;
                    Volatile.Write(ref _lutFreedCount, LutFreed.Count);
                }
            }
            LutAllocBatch.Clear();
        }

        static void SweepLuts(long now)
        {
            if (_faulted || !_cfg.AtmosphereLazyLut) return;
            long idle = (long)(LutIdleSeconds * Stopwatch.Frequency);
            IdScratch.Clear();
            lock (LutLock)
            {
                if (LutLastUse.Count == 0) return;
                foreach (KeyValuePair<uint, long> kv in LutLastUse)
                    if (now - kv.Value > idle && !LutFreed.Contains(kv.Key) && !PendingLutAlloc.Contains(kv.Key))
                        IdScratch.Add(kv.Key);
            }
            for (int i = 0; i < IdScratch.Count; i++)
            {
                uint id = IdScratch[i];
                _freeLut(id);
                lock (LutLock)
                {
                    LutFreed.Add(id);
                    Volatile.Write(ref _lutFreedCount, LutFreed.Count);
                }
            }
            IdScratch.Clear();
        }

        // ---------------------------------------------------------------- 6 clipmap throttle (MoveUpdate only: preserves ProcessUpdates/invalidates/m_loaded)

        static bool ClipmapUpdatePrefix(MyVoxelClipmap __instance, ref MatrixD view, ref bool __result)
        {
            if (_faulted || !_clipReady || !_cfg.ClipmapHibernate) return true;
            try
            {
                object actor = __instance.Actor;
                float? sr = __instance.SpherizeRadius;
                if (actor == null || !sr.HasValue || actor.GetType() != _t.VoxelActor) return true;
                ClipState st = ClipStates.GetOrCreateValue(__instance);
                Vector3D cam = view.Translation;
                st.Frames++;
                if (!st.Initialized || _actorFirstFrame() || _actorForceImmediate(actor) || _actorPartsCount(actor) == 0)
                {
                    if (!st.Initialized)
                    {
                        lock (PlanetLock)
                            TrackedPlanets.Add(new WeakReference(__instance));
                    }
                    st.Initialized = true;
                    st.LastCam = cam;
                    st.Frames = 0;
                    return true;
                }
                double dist = (cam - _actorCenter(actor)).Length();
                double moved = (cam - st.LastCam).Length();
                if (ActiveHorizonPolicyCore.ShouldHibernateFarClipmap(dist, sr.Value, moved, st.Frames))
                {
                    Interlocked.Increment(ref _clipSkipped);
                    __result = false;
                    return false;
                }
                st.LastCam = cam;
                st.Frames = 0;
                return true;
            }
            catch (Exception ex)
            {
                Fault("Clipmap.MoveUpdate.prefix", ex);
                return true;
            }
        }

        // ---------------------------------------------------------------- faults / log

        static void Fault(string where, Exception ex)
        {
            _lastFault = where + ": " + ex.GetType().Name + ": " + ex.Message;
            if (Interlocked.Increment(ref _faultCount) <= 3)
                SafeLog("ActiveHorizonVram fault " + _lastFault);
            if (_faultCount >= MaxFaults)
            {
                _faulted = true;
                _state = "fault";
            }
        }

        static void SafeLog(string message)
        {
            try
            {
                Action<string> log = _log;
                if (log != null) log(message);
            }
            catch
            {
            }
        }
    }
}
