using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SharpDX.Direct3D11;
using VRage.FileSystem;
using VRageMath;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Track D skybox integration. Swaps PS t10 (SKYBOX_SLOT) to the baked HDR cube while MyLightsRendering.RenderDirectionalEnvironmentLight
    /// draws, and to the 128^2 indirect cube while MyEnvProbeProcessing.RunForwardPostprocess draws. Verified against the SE 1.211 decompile:
    /// both methods bind t10 with PixelShader.SetSrv(10, ...) and then call MyScreenPass.RunFullscreenPixelFreq / DrawFullscreenQuad, so the swap
    /// happens in a thread-scoped prefix on those two draw entry points. The finalizers always unbind t10 on the exact RC and null Keen's managed
    /// PixelShader m_srvs[10] entry (PUL-75). SkyboxMode Auto yields (0 hooks active) when a Workshop skybox mod is detected.
    /// </summary>
    public static class SkyboxHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        public const int SkyboxSlot = 10;

        [ThreadStatic] static int _swapMode;   // 0 none, 1 directional env light (main cube), 2 forward postprocess (indirect cube)
        [ThreadStatic] static bool _swapped;
        [ThreadStatic] static object _swapRc;
        [ThreadStatic] static object _origT10Bindable;

        static readonly object Sync = new object();
        static readonly System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<MethodBase, MethodInfo>> Installed =
            new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<MethodBase, MethodInfo>>();

        static SkyboxPass _pass;
        static Action<string> _log;
        static volatile bool _policyActive;
        static volatile bool _active;
        static volatile string _status = "idle";
        static int _faulted;
        static string _lastPath;
        static Quaternion _lastOrientation;
        static SkyboxMode _lastMode = (SkyboxMode)(-1);
        static long _lastLength = -2;
        static long _swaps;

        public static bool IsInstalled { get; private set; }
        /// <summary>True when the policy lets RevRenderEngine own the sky (Auto not yielded, or On). Used by the Starfield pass.</summary>
        public static bool PolicyActive { get { return _policyActive; } }
        /// <summary>True when the baked cubes are ready and swapped in.</summary>
        public static bool Active { get { return _active; } }
        public static string Status { get { return _status; } }
        public static long Swaps { get { return System.Threading.Interlocked.Read(ref _swaps); } }
        public static string LastFault { get; private set; }

        public static Wave4ProbeReport Report;

        public static bool Install(Harmony harmony, Action<string> log)
        {
            lock (Sync)
            {
                _log = log;
                if (IsInstalled) return true;
                Type lights = AccessTools.TypeByName("VRage.Render11.LightingStage.MyLightsRendering");
                Type env = AccessTools.TypeByName("VRage.Render11.LightingStage.EnvironmentProbe.MyEnvProbeProcessing");
                Type screen = AccessTools.TypeByName("VRageRender.MyScreenPass");
                if (lights == null || env == null || screen == null) throw new MissingMemberException("MyLightsRendering / MyEnvProbeProcessing / MyScreenPass");

                MethodInfo dirEnv = lights.GetMethods(All).First(m => m.Name == "RenderDirectionalEnvironmentLight" && m.IsStatic && m.GetParameters().Length == 3);
                MethodInfo fwd = env.GetMethods(All).First(m => m.Name == "RunForwardPostprocess" && m.IsStatic && m.GetParameters().Length == 5);
                MethodInfo pixelFreq = screen.GetMethods(All).First(m => m.Name == "RunFullscreenPixelFreq" && m.IsStatic && m.GetParameters().Length == 2);
                MethodInfo quad = screen.GetMethods(All).First(m => m.Name == "DrawFullscreenQuad" && m.IsStatic);

                Patch(harmony, dirEnv, nameof(DirEnvPrefix), nameof(SwapFinalizer));
                Patch(harmony, fwd, nameof(ForwardPrefix), nameof(SwapFinalizer));
                Patch(harmony, pixelFreq, nameof(DrawPrefix), null);
                Patch(harmony, quad, nameof(DrawPrefix), null);
                IsInstalled = true;
                if (_log != null) _log("SkyboxHooks installed (4 hooks: RenderDirectionalEnvironmentLight, RunForwardPostprocess, MyScreenPass.RunFullscreenPixelFreq/DrawFullscreenQuad)");
                return true;
            }
        }

        static void Patch(Harmony h, MethodBase target, string prefix, string finalizer)
        {
            const BindingFlags SN = BindingFlags.Static | BindingFlags.NonPublic;
            MethodInfo pre = prefix == null ? null : typeof(SkyboxHooks).GetMethod(prefix, SN);
            MethodInfo fin = finalizer == null ? null : typeof(SkyboxHooks).GetMethod(finalizer, SN);
            h.Patch(target, prefix: pre == null ? null : new HarmonyMethod(pre), finalizer: fin == null ? null : new HarmonyMethod(fin));
            if (pre != null) Installed.Add(new System.Collections.Generic.KeyValuePair<MethodBase, MethodInfo>(target, pre));
            if (fin != null) Installed.Add(new System.Collections.Generic.KeyValuePair<MethodBase, MethodInfo>(target, fin));
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (Sync)
            {
                _active = false;
                if (harmony != null)
                    for (int i = 0; i < Installed.Count; i++)
                    {
                        try { harmony.Unpatch(Installed[i].Key, Installed[i].Value); } catch { }
                    }
                Installed.Clear();
                IsInstalled = false;
                if (_pass != null) { _pass.Dispose(); _pass = null; }
            }
        }

        public static void InvalidatePolicyCache()
        {
            _lastPath = null;
            _lastMode = (SkyboxMode)(-1);
            _lastOrientation = default(Quaternion);
            _lastLength = -2;
        }

        public static void OnSessionUnload(SharedRenderResources res)
        {
            _active = false;
            _policyActive = false;
            InvalidatePolicyCache();
            SkyboxPass pass = _pass;
            _pass = null;
            if (pass != null)
            {
                if (res != null) res.QueueDeferredDispose(pass);
                else pass.Dispose();
            }
        }

        public static void ResetFault()
        {
            System.Threading.Interlocked.Exchange(ref _faulted, 0);
            LastFault = null;
        }

        public static void RestartBake()
        {
            if (_pass != null) _pass.RestartBake();
            _active = false;
        }

        /// <summary>
        /// Render thread, DrawGameScene prefix (before render workers start): evaluates the yield policy (logged once per change),
        /// (re)creates the cubes and bakes one face per frame on the immediate context.
        /// </summary>
        public static void OnFrameBegin(RenderEngineConfig cfg, SharedRenderResources res, object immRc, DxDeviceContext immCtx)
        {
            if (!IsInstalled || cfg == null || res == null) return;
            if (!cfg.Enabled || cfg.SkyboxMode == SkyboxMode.Off)
            {
                _policyActive = false;
                _active = false;
                _status = "off";
                InvalidatePolicyCache();
                return;
            }
            if (System.Threading.Volatile.Read(ref _faulted) != 0)
                return;

            bool touchedCompute = false;
            try
            {
                if (Wave4Render11.SkyboxPath == null || Wave4Render11.SkyboxOrientation == null)
                {
                    _policyActive = false;
                    _active = false;
                    _status = "no-reflection";
                    return;
                }

                string path = Wave4Render11.SkyboxPath();
                Quaternion orientation = Wave4Render11.SkyboxOrientation();
                if (_lastMode != cfg.SkyboxMode || !string.Equals(path, _lastPath, StringComparison.Ordinal) || orientation != _lastOrientation)
                {
                    _lastMode = cfg.SkyboxMode;
                    _lastPath = path;
                    _lastOrientation = orientation;
                    _lastLength = ResolveFileLength(path);
                    SkyboxDecision d = SkyboxPolicyCore.Evaluate(cfg.SkyboxMode, path, orientation, _lastLength);
                    _policyActive = d.Active;
                    if (_log != null)
                        _log("Skybox policy (" + cfg.SkyboxMode + "): " + d.Describe() + " [path=" + path + ", length=" + _lastLength + "]");
                }

                if (!_policyActive)
                {
                    _active = false;
                    _status = "yield";
                    return;
                }

                if (!RenderEngineHooks.SessionLoaded || RenderEngineHooks.IsMsaaActive())
                {
                    _active = false;
                    _status = RenderEngineHooks.IsMsaaActive() ? "msaa-skip" : "no-session";
                    return;
                }

                var device = RenderEngineHooks.GetDevice();
                if (device == null || !res.EnsureDevice(device)) return;
                if (_pass == null) _pass = new SkyboxPass();
                _pass.EnsureResources(device, SkyboxPass.ResolutionForQuality(cfg.Quality));
                if (!_pass.Ready)
                {
                    _active = false;
                    _status = "baking";
                    if (immCtx != null)
                        _pass.BakeNextFace(immCtx, res, out touchedCompute);
                }
                if (_pass.Ready)
                {
                    _active = true;
                    _status = "baked";
                }
            }
            catch (Exception ex)
            {
                _active = false;
                _policyActive = false;
                if (System.Threading.Interlocked.Exchange(ref _faulted, 1) == 0)
                {
                    LastFault = ex.Message;
                    _status = "fault";
                    if (_log != null) _log("Skybox fault -> vanilla skybox restored: " + ex);
                }
            }
            finally
            {
                if (touchedCompute) RenderEngineHooks.ResyncSkyboxBakeCompute(immRc);
            }
        }

        static long ResolveFileLength(string path)
        {
            if (string.IsNullOrEmpty(path)) return -1;
            try
            {
                using (var stream = MyFileSystem.OpenRead(MyFileSystem.ContentPath, path))
                {
                    if (stream != null) return stream.Length;
                }
            }
            catch { }
            try
            {
                using (var stream = MyFileSystem.OpenRead(path))
                {
                    if (stream != null) return stream.Length;
                }
            }
            catch { }
            try
            {
                string full = Path.IsPathRooted(path) ? path : Path.Combine(MyFileSystem.ContentPath, path);
                if (File.Exists(full)) return new FileInfo(full).Length;
            }
            catch { }
            return -1;
        }

        // ==================== Harmony callbacks (thread-scoped swap of PS t10) ====================

        static void DirEnvPrefix(object __0)
        {
            _swapMode = _active ? 1 : 0;
            _swapRc = __0;
            _swapped = false;
        }

        static void ForwardPrefix(object __0)
        {
            _swapMode = _active ? 2 : 0;
            _swapRc = __0;
            _swapped = false;
        }

        static void DrawPrefix(object __0)
        {
            if (_swapMode == 0 || _swapped || !ReferenceEquals(__0, _swapRc)) return;
            if (Wave4Render11.NullPixelSrvCache == null || Wave4Render11.GetPixelSrvCache == null || Wave4Render11.SetPixelSrvCache == null)
                return;
            try
            {
                SkyboxPass pass = _pass;
                if (pass == null || !pass.Ready) return;
                ShaderResourceView srv = _swapMode == 1 ? pass.MainSrv : pass.IndirectSrv;
                DxDeviceContext ctx = RenderEngineHooks.GetDeviceContextOf(__0);
                if (srv == null || srv.IsDisposed || srv.NativePointer == IntPtr.Zero || ctx == null) return;
                _origT10Bindable = Wave4Render11.GetPixelSrvCache(__0, SkyboxSlot);
                ctx.PixelShader.SetShaderResource(SkyboxSlot, srv);
                _swapped = true;
                System.Threading.Interlocked.Increment(ref _swaps);
            }
            catch { _swapMode = 0; _origT10Bindable = null; }
        }

        /// <summary>Always restores PS t10 (hardware + Keen's managed cache) on the exact RC; exception passes through unchanged.</summary>
        static Exception SwapFinalizer(object __0, Exception __exception)
        {
            try
            {
                if (_swapped)
                {
                    DxDeviceContext ctx = RenderEngineHooks.GetDeviceContextOf(__0);
                    ShaderResourceView restoreSrv = ResolveSrv(_origT10Bindable);
                    bool restoredValid = restoreSrv != null && !restoreSrv.IsDisposed && restoreSrv.NativePointer != IntPtr.Zero;
                    if (ctx != null)
                        ctx.PixelShader.SetShaderResource(SkyboxSlot, restoredValid ? restoreSrv : null);
                    if (Wave4Render11.SetPixelSrvCache != null)
                        Wave4Render11.SetPixelSrvCache(__0, SkyboxSlot, restoredValid ? _origT10Bindable : null);
                    else if (Wave4Render11.NullPixelSrvCache != null)
                        Wave4Render11.NullPixelSrvCache(__0, SkyboxSlot);
                }
            }
            catch { }
            _origT10Bindable = null;
            _swapped = false;
            _swapMode = 0;
            _swapRc = null;
            return __exception;
        }

        static ShaderResourceView ResolveSrv(object bindable)
        {
            if (bindable == null) return null;
            var direct = bindable as ShaderResourceView;
            if (direct != null) return direct;
            try
            {
                PropertyInfo p = bindable.GetType().GetProperty("Srv", All);
                if (p != null) return p.GetValue(bindable, null) as ShaderResourceView;
            }
            catch { }
            return null;
        }
    }
}
