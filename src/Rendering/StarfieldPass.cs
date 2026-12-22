using System;
using System.Diagnostics;
using System.Threading;
using RevRenderBus;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using VRageMath;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using DxPrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Analytic Planck starfield (RenderStage.BeforeAtmosphere, order 10) plus the unified "RevRenderEngine/NightSkyState" publication.
    /// Scoped bindings (VS/PS b7, VS t103, PS t104, VS t105) are always released in finally and Keen's MyRenderContext managed cache is
    /// resynced surgically (PUL-75, never ClearState()).
    /// </summary>
    public static class StarfieldPass
    {
        public const string PassId = "RevRenderEngine.Starfield";
        public const int SporadicMeteorCount = 8;
        public const int LeonidMeteorCount = 56;
        public const int MeteorCount = SporadicMeteorCount + LeonidMeteorCount;

        /// <summary>Leonid storm state machine: sampled on the render thread, controlled by admin chat / net packets on thread 1.</summary>
        public static readonly LeonidEventController Leonids = new LeonidEventController();
        static readonly object _pendingAutoLock = new object();
        static string _pendingAutoDateKey;
        static int _pendingAutoDurationSec;
        static volatile string _lastSkyHint = "unknown";

        /// <summary>"clear-night", "daytime", "overcast", "space" or "unknown" (last Execute sample).</summary>
        public static string SkyHint { get { return _lastSkyHint; } }
        public const float StarGain = 2.15f;
        /// <summary>Ceiling L_cap on the per-star peak. The applied cap is <see cref="ComputePeakCap"/> (hero stars sparkle at/just above the bloom threshold), before the VS 1/exp2(G_prev) exposure division.</summary>
        public const float StarPeakCapLinear = 2.4f;
        public const float DefaultBloomLumaThreshold = 0.16f;
        public const float MinPeakCapLinear = 0.45f;
        public const float SigmaFloorPx = 0.55f;

        /// <summary>min(L_cap, max(0.45, 1.5 * bloomThreshold)): bright stars reach 0.45 linear (2.8x Keen's 0.16 bloom threshold) instead of being flattened to 0.5 * threshold.</summary>
        public static float ComputePeakCap(float bloomLumaThreshold)
        {
            return Math.Min(StarPeakCapLinear, Math.Max(MinPeakCapLinear, 1.5f * bloomLumaThreshold));
        }
        public const float PsfRadians = 0.0004f;
        const int AtmosphereRefreshFrames = 20;
        const string WeatherSkyStateKey = "RevaleWeather.SkyState/1";
        static readonly string WeatherSkyStateLock = string.Intern(WeatherSkyStateKey);

        static DxBuffer _starBuffer;
        static ShaderResourceView _starSrv;
        static IntPtr _starDevice;
        static long _frames;
        static int _faulted;
        static volatile string _status = "idle";
        static long _drawn;
        static int _atmoCountdown;
        static AtmosphereInfo _atmo;

        public static string Status { get { return _status; } }
        public static long FramesDrawn { get { return Interlocked.Read(ref _drawn); } }
        public static bool Faulted { get { return _faulted != 0; } }

        public static void ResetFault() { Interlocked.Exchange(ref _faulted, 0); }

        public static void OnSessionUnload()
        {
            _atmoCountdown = 0;
            _atmo = default(AtmosphereInfo);
            _lastSkyHint = "unknown";
            Leonids.ResetOnSessionUnload();
            lock (_pendingAutoLock)
            {
                _pendingAutoDateKey = null;
                _pendingAutoDurationSec = 0;
            }
        }

        /// <summary>Thread 1 (Plugin.Update): fetch the scheduled-storm trigger so it can persist the date and show the chat notice. Never call from the render thread.</summary>
        public static bool ConsumePendingAutoLeonid(out string dateKey, out int durationSec)
        {
            dateKey = null;
            durationSec = 0;
            if (Volatile.Read(ref _pendingAutoDateKey) == null) return false; // lock-free per-frame fast path
            lock (_pendingAutoLock)
            {
                dateKey = _pendingAutoDateKey;
                durationSec = _pendingAutoDurationSec;
                if (dateKey == null) return false;
                _pendingAutoDateKey = null;
                _pendingAutoDurationSec = 0;
                return true;
            }
        }

        public static void Register(Action<string> log)
        {
            RenderBus.RegisterPass(
                id: PassId,
                owner: RenderEngineSlotMap.BusOwner,
                stage: RenderStage.BeforeAtmosphere,
                order: 10,
                needs: PassNeeds.NonMsaa | PassNeeds.ReadDepthCopy | PassNeeds.WriteLBuffer,
                callback: sc => Execute(sc, log));
        }

        /// <summary>Creates (or recreates for a new device) the immutable StructuredBuffer&lt;StarGpu&gt; (16 B/star).</summary>
        public static ShaderResourceView EnsureStarBuffer(DxDevice device)
        {
            if (_starSrv != null && !_starSrv.IsDisposed && _starDevice == device.NativePointer)
                return _starSrv;
            DisposeStarBuffer();
            StarGpu[] stars = StarCatalog.GetStars();
            _starBuffer = DxBuffer.Create(device, BindFlags.ShaderResource, stars, 0, ResourceUsage.Immutable, CpuAccessFlags.None,
                ResourceOptionFlags.BufferStructured, 16);
            _starSrv = new ShaderResourceView(device, _starBuffer);
            _starDevice = device.NativePointer;
            return _starSrv;
        }

        public static void DisposeStarBuffer()
        {
            if (_starSrv != null) _starSrv.Dispose();
            if (_starBuffer != null) _starBuffer.Dispose();
            _starSrv = null;
            _starBuffer = null;
            _starDevice = IntPtr.Zero;
        }

        /// <summary>Session unload: retire GPU star resources on the next render-thread frame start.</summary>
        public static void RequestDeferredDispose(SharedRenderResources res)
        {
            if (res == null) return;
            ShaderResourceView srv = _starSrv;
            DxBuffer buf = _starBuffer;
            _starSrv = null;
            _starBuffer = null;
            _starDevice = IntPtr.Zero;
            if (srv != null) res.QueueDeferredDispose(srv);
            if (buf != null) res.QueueDeferredDispose(buf);
        }

        /// <summary>
        /// Pure D3D11 draw of the starfield into <paramref name="target"/> (additive One/One, no depth test, PS depth guard at 1e-11).
        /// Used by the live pass and by the WARP gate. Releases every slot it bound before returning.
        /// </summary>
        public static void DrawRaw(DxDeviceContext ctx, SharedRenderResources res, RenderTargetView target, int width, int height,
            ShaderResourceView stars, ShaderResourceView depth, ShaderResourceView exposure, ref StarfieldCbData cb, int starCount)
        {
            cb.HasExposure = exposure != null ? 1.0f : 0.0f;
            cb.StarCount = starCount;
            SharedRenderResources.UploadDynamicCb(ctx, res.StarfieldCb, ref cb);
            try
            {
                ctx.OutputMerger.SetTargets((DepthStencilView)null, target);
                ctx.OutputMerger.SetBlendState(res.AdditiveBlendState, new RawColor4(0f, 0f, 0f, 0f), -1);
                ctx.OutputMerger.SetDepthStencilState(res.IgnoreDepthState, 0);
                ctx.Rasterizer.SetViewport(0f, 0f, width, height, 0f, 1f);
                ctx.Rasterizer.State = res.NoCullRaster;
                ctx.InputAssembler.InputLayout = null;
                ctx.InputAssembler.PrimitiveTopology = DxPrimitiveTopology.TriangleList;
                ctx.VertexShader.Set(res.StarfieldVs);
                ctx.PixelShader.Set(res.StarfieldPs);
                ctx.VertexShader.SetConstantBuffer(RenderEngineSlotMap.SlotStarfieldCb, res.StarfieldCb);
                ctx.PixelShader.SetConstantBuffer(RenderEngineSlotMap.SlotStarfieldCb, res.StarfieldCb);
                ctx.VertexShader.SetShaderResource(RenderEngineSlotMap.SlotStarBufferSrv, stars);
                ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotStarDepthSrv, depth);
                ctx.VertexShader.SetShaderResource(RenderEngineSlotMap.SlotEyeExposureSrv, exposure);
                ctx.DrawInstanced(6, starCount + MeteorCount, 0, 0);
            }
            finally
            {
                ctx.VertexShader.SetShaderResource(RenderEngineSlotMap.SlotEyeExposureSrv, null);
                ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotStarDepthSrv, null);
                ctx.VertexShader.SetShaderResource(RenderEngineSlotMap.SlotStarBufferSrv, null);
                ctx.PixelShader.SetConstantBuffer(RenderEngineSlotMap.SlotStarfieldCb, null);
                ctx.VertexShader.SetConstantBuffer(RenderEngineSlotMap.SlotStarfieldCb, null);
                ctx.VertexShader.Set(null);
                ctx.PixelShader.Set(null);
                ctx.OutputMerger.ResetTargets();
                ctx.OutputMerger.SetBlendState(null);
                ctx.OutputMerger.SetDepthStencilState(null, 0);
                ctx.Rasterizer.State = null;
                ctx.InputAssembler.InputLayout = null;
                ctx.InputAssembler.PrimitiveTopology = DxPrimitiveTopology.TriangleList;
            }
        }

        static NightSkyState ComputeNightSky(Vector3D cam, bool skyboxReady, out Vector3 up, out float atmoStrength, out float density)
        {
            if (--_atmoCountdown <= 0)
            {
                _atmo = Wave4Render11.FindAtmosphere(cam);
                _atmoCountdown = AtmosphereRefreshFrames;
            }

            Vector3 towardSun = -Wave4Render11.SunLightDirection();
            up = Vector3.Up;
            atmoStrength = 0f;
            density = 1f;
            if (_atmo.Valid)
            {
                Vector3D radial = cam - _atmo.Center;
                double dist = radial.Length();
                if (dist > 1.0)
                {
                    up = new Vector3((float)(radial.X / dist), (float)(radial.Y / dist), (float)(radial.Z / dist));
                    float thickness = Math.Max(1.0f, _atmo.AtmosphereRadius - _atmo.PlanetRadius);
                    float alt = (float)Math.Max(0.0, dist - _atmo.PlanetRadius);
                    atmoStrength = 1.0f - NightSkyStateCore.SmoothStep(0.5f * thickness, thickness, alt);
                    density = (float)Math.Exp(-alt / (0.14 * thickness));
                }
            }

            double days = 0.0;
            var session = Sandbox.Game.World.MySession.Static;
            if (session != null) days = session.ElapsedGameTime.TotalDays;
            return NightSkyStateCore.Compute(towardSun, up, atmoStrength > 0f, days, skyboxReady, 0.0f);
        }

        static float ReadWeatherClear()
        {
            try
            {
                double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                lock (WeatherSkyStateLock)
                {
                    double[] row = AppDomain.CurrentDomain.GetData(WeatherSkyStateKey) as double[];
                    if (row == null || row.Length < 4 || row[0] <= 0.0)
                        return 1.0f;
                    double age = now - row[0];
                    if (age < -0.5 || age > 2.0)
                        return 1.0f;
                    float cloudClear = 1.0f - (float)Math.Max(0.0, Math.Min(1.0, row[1]));
                    float fogClear = 1.0f - (float)Math.Max(0.0, Math.Min(1.0, row[2]));
                    return Math.Min(cloudClear, fogClear);
                }
            }
            catch
            {
                return 1.0f;
            }
        }

        static void PublishYieldedNightSky()
        {
            try
            {
                if (Wave4Render11.CameraPosition == null || Wave4Render11.SunLightDirection == null)
                {
                    SharedBusPublisher.RevokeNightSky();
                    return;
                }
                Vector3 up;
                float atmoStrength, density;
                NightSkyState sky = ComputeNightSky(Wave4Render11.CameraPosition(), false, out up, out atmoStrength, out density);
                SharedBusPublisher.PublishNightSky(ref sky);
            }
            catch (Exception)
            {
                SharedBusPublisher.RevokeNightSky();
            }
        }

        static void Execute(StageContext sc, Action<string> log)
        {
            RenderEngineConfig cfg = RenderEngineHooks.CurrentConfig;
            SharedRenderResources res = RenderEngineHooks.Resources;
            if (cfg == null || res == null || !cfg.Enabled || cfg.SkyboxMode == SkyboxMode.Off || sc.Msaa || Volatile.Read(ref _faulted) != 0)
            {
                SharedBusPublisher.RevokeNightSky();
                _status = cfg == null || !cfg.Enabled || cfg.SkyboxMode == SkyboxMode.Off ? "off" : (sc.Msaa ? "msaa-skip" : "idle");
                _lastSkyHint = sc.Msaa ? "msaa-skip" : "skybox-off";
                return;
            }
            if (!SkyboxHooks.PolicyActive)
            {
                // A Workshop skybox mod owns the sky (Auto yield): no stars/probe work, but downstream consumers keep live night-sky state (skyboxActive = 0).
                PublishYieldedNightSky();
                _status = "yield";
                _lastSkyHint = "workshop-skybox";
                return;
            }

            bool touched = false;
            DxDeviceContext ctx = sc.DeviceContext;
            try
            {
                DxDevice device = RenderEngineHooks.GetDevice();
                if (ctx == null || device == null)
                    return;
                if (Wave4Render11.CameraPosition == null || Wave4Render11.ViewAt0 == null || Wave4Render11.ProjectionForSkybox == null
                    || Wave4Render11.SkyboxOrientation == null || Wave4Render11.SunLightDirection == null)
                {
                    _status = "no-reflection";
                    return;
                }
                if (!res.EnsureDevice(device))
                    return;

                Vector3D cam = Wave4Render11.CameraPosition();
                Vector3 up;
                float atmoStrength, density;
                NightSkyState sky = ComputeNightSky(cam, SkyboxHooks.PolicyActive && SkyboxHooks.Active, out up, out atmoStrength, out density);
                SharedBusPublisher.PublishNightSky(ref sky);

                var h = RenderBus.Handles;
                if (h == null) return;
                object lbuffer = sc.LBuffer;
                RenderTargetView rtv = lbuffer == null ? null : RenderEngineHooks.GetRtvOf(lbuffer);
                object depthCopy = sc.GetDepthCopy();
                ShaderResourceView depthSrv = depthCopy == null ? null : h.GetLiveDepthRawSrv(depthCopy);
                Vector2I size = RenderEngineHooks.GetInternalResolution();
                if (rtv == null || depthSrv == null || size.X <= 0 || size.Y <= 0)
                    return;

                ShaderResourceView stars = EnsureStarBuffer(device);
                ShaderResourceView exposure = null;
                try
                {
                    if (Wave4Render11.ExposureSrv != null)
                    {
                        exposure = Wave4Render11.ExposureSrv();
                        if (exposure != null && (exposure.IsDisposed || exposure.NativePointer == IntPtr.Zero)) exposure = null;
                    }
                }
                catch { exposure = null; }

                Matrix view = Wave4Render11.ViewAt0();
                Matrix proj = Wave4Render11.ProjectionForSkybox();
                Matrix orient = Matrix.CreateFromQuaternion(Wave4Render11.SkyboxOrientation());
                Matrix viewProj = view * proj;
                float bloomTh = DefaultBloomLumaThreshold;
                if (Wave4Render11.BloomLumaThreshold != null)
                {
                    try
                    {
                        bloomTh = Wave4Render11.BloomLumaThreshold();
                        if (float.IsNaN(bloomTh) || float.IsInfinity(bloomTh) || bloomTh <= 0f)
                            bloomTh = DefaultBloomLumaThreshold;
                    }
                    catch { bloomTh = DefaultBloomLumaThreshold; }
                }
                float peakCap = ComputePeakCap(bloomTh);
                float thetaI = 2.0f / (Math.Max(Math.Abs(proj.M22), 1e-3f) * size.Y);
                double elapsedSeconds = 0.0;
                float weatherClear = ReadWeatherClear();
                bool clearNight = RenderEngineHooks.SessionLoaded && atmoStrength >= 0.45f && weatherClear >= 0.55f && sky.SunElevRad <= -0.14f;
                _lastSkyHint = !RenderEngineHooks.SessionLoaded ? "loading"
                    : (atmoStrength < 0.2f ? "space"
                    : (sky.SunElevRad > -0.05f ? "daytime"
                    : (weatherClear < 0.35f ? "overcast" : "clear-night")));
                float leonidIntensity, leonidSeed;
                bool autoTriggered;
                string triggeredKey;
                int triggeredDur;
                DateTime localNow = DateTime.Now;
                Leonids.SampleForRender(DateTime.UtcNow, localNow, clearNight, cfg.LastAutoLeonidDate,
                    out leonidIntensity, out leonidSeed, out autoTriggered, out triggeredKey, out triggeredDur);
                if (autoTriggered)
                {
                    lock (_pendingAutoLock)
                    {
                        _pendingAutoDateKey = triggeredKey;
                        _pendingAutoDurationSec = triggeredDur;
                    }
                }
                var session = Sandbox.Game.World.MySession.Static;
                if (session != null)
                    elapsedSeconds = session.ElapsedGameTime.TotalDays * 86400.0;
                // Wrap on an exact multiple of the 18 s sporadic cycle (400 * 18 = 7200 s) so float32 TimeSeconds stays <0.5 ms ULP even on long-running saves.
                elapsedSeconds -= Math.Floor(elapsedSeconds / 7200.0) * 7200.0;
                var cb = new StarfieldCbData
                {
                    CubeToClipT = Matrix.Transpose(viewProj),
                    CubeToWorldT = Matrix.Transpose(orient),
                    InternalWidth = size.X,
                    InternalHeight = size.Y,
                    InvInternalWidth = 1.0f / size.X,
                    InvInternalHeight = 1.0f / size.Y,
                    SunElevRad = sky.SunElevRad,
                    AtmoStrength = atmoStrength,
                    DensityFactor = density,
                    PlanetUpX = up.X, PlanetUpY = up.Y, PlanetUpZ = up.Z,
                    StarGain = StarGain,
                    PeakCap = peakCap,
                    SigmaFloorPx = SigmaFloorPx,
                    SigmaPhysPx = PsfRadians / thetaI,
                    TimeSeconds = (float)elapsedSeconds,
                    WeatherClear = weatherClear,
                    LeonidIntensity = leonidIntensity,
                    LeonidSeed = leonidSeed,
                };

                touched = true;
                DrawRaw(ctx, res, rtv, size.X, size.Y, stars, depthSrv, exposure, ref cb, StarCatalog.StarCount);
                Interlocked.Increment(ref _drawn);
                _frames++;
                _status = "on";
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _faulted, 1) == 0)
                {
                    _status = "fault";
                    if (log != null) log("Starfield fault (pass disabled until /rre reset): " + ex);
                }
            }
            finally
            {
                if (touched)
                    RenderEngineHooks.ResyncStarfieldGraphicsState(sc.RenderContext);
            }
        }
    }
}
