using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;

namespace Revale.RenderEngine
{
    public static class VoxelFadeHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        static readonly object InstallLock = new object();
        static MethodInfo _add;
        static Type _voxelCellType;
        static Func<bool> _isEnabled, _isTaauActive;
        static Action<string> _log;
        static string _lastFault;
        static volatile bool _enabled;
        static long _adjustedTransitions;
        static int _targetMs = VoxelFadePolicyCore.VanillaVoxelFadeMs;

        public static bool IsInstalled { get; private set; }
        public static string LastFault { get { return Volatile.Read(ref _lastFault); } }
        public static void ResetFault() { if (IsInstalled) Volatile.Write(ref _lastFault, null); }
        public static long AdjustedTransitions { get { return Interlocked.Read(ref _adjustedTransitions); } }
        public static int TargetMs
        {
            get
            {
                Func<bool> isEn = _isEnabled;
                Func<bool> isTaau = _isTaauActive;
                if (_enabled && LastFault == null && isEn != null && isTaau != null)
                {
                    try
                    {
                        return VoxelFadePolicyCore.ComputeTransitionMs(
                            VoxelFadePolicyCore.VanillaVoxelFadeMs, isEn(), isTaau());
                    }
                    catch { }
                }
                return Volatile.Read(ref _targetMs);
            }
        }
        public static void SetEnabled(bool enabled)
        {
            _enabled = enabled;
            if (!enabled) Volatile.Write(ref _targetMs, VoxelFadePolicyCore.VanillaVoxelFadeMs);
        }

        public static void ProbeTargets(Assembly render11)
        {
            Type transition = render11.GetType("VRage.Render11.GeometryStage.Geometry.MyAlphaTransition", true);
            Type proxy = render11.GetType("VRageRender.IMyAlphaTransitionProxy", true);
            Type direction = typeof(VRage.Render.MyAlphaTransitionDirection);
            Type cell = render11.GetType("VRageRender.MyVoxelCellComponent", true);
            MethodInfo add = transition.GetMethod("Add", All, null,
                new[] { proxy, typeof(int), direction, typeof(Action<uint>), typeof(bool), typeof(bool) }, null);
            if (add == null || !add.IsStatic || add.ReturnType != typeof(void)
                || add.GetParameters()[0].Name != "proxy" || add.GetParameters()[1].Name != "transitionTime"
                || !proxy.IsAssignableFrom(cell))
                throw new MissingMethodException("MyAlphaTransition.Add six-parameter voxel target changed");
            _add = add;
            _voxelCellType = cell;
        }

        public static bool Install(Harmony harmony, Func<bool> isEnabled, Func<bool> isTaauActive, Action<string> log)
        {
            lock (InstallLock)
            {
                if (harmony == null || Sync.IsDedicated || MySandboxGame.IsDedicated) return false;
                if (IsInstalled) return true;
                _log = log;
                _lastFault = null;
                try
                {
                    if (isEnabled == null || isTaauActive == null) throw new ArgumentNullException(nameof(isEnabled));
                    ProbeTargets(AccessTools.TypeByName("VRage.Render11.GeometryStage.Geometry.MyAlphaTransition").Assembly);
                    _isEnabled = isEnabled;
                    _isTaauActive = isTaauActive;
                    harmony.Patch(_add, prefix: new HarmonyMethod(typeof(VoxelFadeHooks).GetMethod(nameof(Prefix), All)));
                    _enabled = true;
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

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                SetEnabled(false);
                if (harmony != null && _add != null)
                {
                    try { harmony.Unpatch(_add, typeof(VoxelFadeHooks).GetMethod(nameof(Prefix), All)); }
                    catch (Exception ex) { Fault(ex.Message); }
                }
                IsInstalled = false;
            }
        }

        static void Prefix(object proxy, ref int transitionTime)
        {
            if (proxy == null || !ReferenceEquals(proxy.GetType(), _voxelCellType)) return;
            if (!_enabled || LastFault != null) return;
            try
            {
                bool enabled = _isEnabled();
                bool taau = _isTaauActive();
                Volatile.Write(ref _targetMs, VoxelFadePolicyCore.ComputeTransitionMs(
                    VoxelFadePolicyCore.VanillaVoxelFadeMs, enabled, taau));
                int tuned = VoxelFadePolicyCore.ComputeTransitionMs(transitionTime, enabled, taau);
                if (tuned == transitionTime) return;
                transitionTime = tuned;
                Interlocked.Increment(ref _adjustedTransitions);
            }
            catch (Exception ex) { Fault(ex.Message); }
        }

        static void Fault(string message)
        {
            if (Interlocked.CompareExchange(ref _lastFault, message, null) != null) return;
            SetEnabled(false);
            try { if (_log != null) _log("VoxelFade fault: " + message); } catch { }
        }
    }
}
