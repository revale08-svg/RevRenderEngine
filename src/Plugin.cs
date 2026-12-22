using System;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using RevRenderBus;
using Sandbox;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Plugins;
using VRage.Utils;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Pulsar client entry point for RevRenderEngine (script-light room isolation, planet lighting, native temporal inputs, Active-Horizon, and embedded RevRenderBus).
    /// Headlessly no-ops on dedicated servers (Sync.IsDedicated || MySandboxGame.IsDedicated).
    /// Attaches cleanly to RevRenderBus v0.3.3, claims disjoint slots (PS b7 lighting-scoped, t99, s8),
    /// registers LightDir bent-normal/specular-occlusion patch, and installs zero-alloc Render11 hooks
    /// (M1 XeGTAO/CMAA2/EnvProbes, priority LCDs, adaptive CSM, contextual exposure, Route 4B SSCS, graduated shadow-caster LOD, and Route 2b TAAU/RCAS).
    /// </summary>
    public sealed class Plugin : IPlugin
    {
        const string LogPrefix = "[RevRenderEngine] ";

        readonly object _logLock = new object();
        string _logPath;
        string _configPath;
        RenderEngineConfig _config;
        SharedRenderResources _resources;
        EngineGpuTimer _timer;
        LitMipsPass _litMips;
        ActorHistoryTracker _actors;
        NativeTemporalInputsPass _nativeTemporal;

        Harmony _harmony;

        bool _isDedicated;
        bool _busAttached;
        RenderBusHost _ownedBusHost;
        bool _lightPatchRegistered;
        bool _orbitalAtmoPatchRegistered;
        bool _chatHooked;
        bool _sessionUnloadingHooked;
        bool _leonidNetHooked;
        readonly Random _leonidRng = new Random();
        bool _sessionWasReady;
        string _lcdInstallFault;
        string _csmInstallFault;
        string _adaptInstallFault;
        string _sscsInstallFault;
        string _taauInstallFault;
        string _shadowLodInstallFault;
        string _alphaFixInstallFault;
        string _normalArrayFixInstallFault;
        string _skyboxInstallFault;
        string _voxelPacerInstallFault;
        string _voxelFadeInstallFault;
        string _roomLightsInstallFault;
        string _tiledSpotsInstallFault;
        string _activeHorizonInstallFault;
        string _vramGovInstallFault;
        bool _roomLightsInstalled;
        bool _tiledSpotsInstalled;
        bool _activeHorizonInstalled;
        bool _vramGovInstalled;
        bool _lastAhOn;
        int _lastAhCm;
        int _lastAhNg;
        int _lastAhExt;
        bool _ahConfigSynced;
        int _nextPhase5Tick;

        public void Init(object gameInstance)
        {
            try
            {
                _isDedicated = Sync.IsDedicated || MySandboxGame.IsDedicated;
                if (_isDedicated)
                    return;

                string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers", "RevRenderEngine");
                Directory.CreateDirectory(dataDir);
                _logPath = Path.Combine(dataDir, "RevRenderEngine.log");
                File.WriteAllText(_logPath, "");
                _configPath = RenderEngineConfig.GetDefaultPath();
                _config = RenderEngineConfig.LoadOrDefault(_configPath, Log);
                _config.Save(_configPath, Log);

                string shaderDir = ResolveShaderDirectory();
                Log("Init v" + typeof(Plugin).Assembly.GetName().Version.ToString(3) + " (shaderDir=" + shaderDir + ")");

                _resources = new SharedRenderResources(shaderDir, Log);
                _timer = new EngineGpuTimer();
                IndirectLightPass.ResetFaultsAndCounters(resetCounters: true);

                // Attach cleanly to live RevRenderBus v0.3.3 host (or bootstrap embedded)
                _busAttached = RenderBus.Init(RenderEngineSlotMap.BusOwner, Log, out var ownedHost);
                if (ownedHost != null) _ownedBusHost = ownedHost;
                if (_busAttached)
                {
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Pixel, SlotKind.Cb, RenderEngineSlotMap.SlotLightExtCb, "LightDir BentNormal/SpecOcc CB (lighting-scoped)", allowEngineSlot: true);
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Pixel, SlotKind.Srv, RenderEngineSlotMap.SlotBentNormalSrv, "XeGTAO Bent Normal SRV");
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Pixel, SlotKind.Sampler, RenderEngineSlotMap.SlotPointClampSampler, "Bent Normal Point Clamp Sampler");
                    // Wave 4C scoped slots: VS/PS b7 Starfield CB, VS+PS t103 (StarBuffer / RoomMask borrow), PS t104 (star depth), VS t105 (exposure).
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Vertex, SlotKind.Cb, RenderEngineSlotMap.SlotStarfieldCb, "Starfield CB (scoped)", allowEngineSlot: true);
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Pixel, SlotKind.Srv, RenderEngineSlotMap.SlotRoomMaskSrv, "RoomMask borrow (LightDir) / Starfield none");
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Vertex, SlotKind.Srv, RenderEngineSlotMap.SlotStarBufferSrv, "StarBuffer (Starfield, scoped)");
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Pixel, SlotKind.Srv, RenderEngineSlotMap.SlotStarDepthSrv, "Starfield opaque depth copy (scoped)");
                    RenderBus.ReserveSlot(RenderEngineSlotMap.BusOwner, SlotStage.Vertex, SlotKind.Srv, RenderEngineSlotMap.SlotEyeExposureSrv, "Starfield prev-frame exposure (scoped)");

                    _lightPatchRegistered = BentNormalLightPatch.Register(shaderDir, Log);
                    RoomIsolatedPointLightPatch.Register(shaderDir, Log);
                    TriplanarDetailPatch.Register(shaderDir, Log);
                    if (_config.EnableVoxelMaterialCap255)
                        VoxelMaterialCapPatch.Register(Log);
                    _orbitalAtmoPatchRegistered = OrbitalAtmospherePatch.Register(shaderDir, Log);
                }

                _harmony = new Harmony(RenderEngineHooks.HarmonyId);
                RenderEngineHooks.Install(_harmony, _resources, _timer, _config, Log);

                // Register the bind pass only after the unbinding LightsRender finalizer is live: never bind without a guaranteed unbind.
                if (_busAttached && RenderEngineHooks.IsInstalled)
                {
                    RenderBus.RegisterPass(
                        id: "RevRenderEngine.BindBeforeLighting",
                        owner: RenderEngineSlotMap.BusOwner,
                        stage: RenderStage.BeforeLighting,
                        order: 90,
                        needs: PassNeeds.NonMsaa,
                        callback: sc => BentNormalLightPatch.BindBeforeLighting(sc, _resources, _config, RenderEngineHooks.AoHealthy));
                    if (_orbitalAtmoPatchRegistered && RenderBus.IsStageHooked(RenderStage.BeforeAtmosphere) && RenderBus.IsStageHooked(RenderStage.AfterAtmosphere))
                    {
                        RenderBus.RegisterPass(
                            id: OrbitalAtmospherePatch.BindPassId,
                            owner: RenderEngineSlotMap.BusOwner,
                            stage: RenderStage.BeforeAtmosphere,
                            order: 150,
                            needs: PassNeeds.None,
                            callback: sc => OrbitalAtmospherePatch.BindBeforeAtmosphere(sc, _resources, _config));
                        RenderBus.RegisterPass(
                            id: OrbitalAtmospherePatch.UnbindPassId,
                            owner: RenderEngineSlotMap.BusOwner,
                            stage: RenderStage.AfterAtmosphere,
                            order: 1,
                            needs: PassNeeds.None,
                            callback: OrbitalAtmospherePatch.UnbindAfterAtmosphere);
                    }
                }
                if (_busAttached && RenderEngineHooks.IsInstalled && RenderBus.IsStageHooked(RenderStage.AfterTransparent))
                {
                    if (RenderBus.TryReserveSlot(LitMipsPass.Owner, SlotStage.Compute, SlotKind.Srv,
                        LitMipsPass.SourceSlot, "Lit scene pyramid input", out string conflict))
                    {
                        var litMips = _litMips = new LitMipsPass(shaderDir);
                        LitMipsPass.BindSession(litMips);
                        RenderBus.RegisterPass(LitMipsPass.Owner, LitMipsPass.Owner, RenderStage.AfterTransparent,
                            90, PassNeeds.None, sc => litMips.Run(sc, _config));
                        RenderBus.RegisterLifetime(LitMipsPass.Owner, (_, __) => litMips.Reset(), litMips.Reset);
                    }
                    else Log("LitMips disabled: " + conflict);
                }

                _actors = new ActorHistoryTracker();
                _nativeTemporal = new NativeTemporalInputsPass(shaderDir, _actors, Log);
                TaauHooks.AttachNativeProducer(_nativeTemporal);
                SyncActorSampling();

                bool lcdInstalled = false;
                try
                {
                    lcdInstalled = OffscreenLcdSchedulerHooks.Install(
                        _harmony,
                        () => _config != null && _config.Enabled && _config.EnablePriorityLcd,
                        Log);
                }
                catch (Exception ex)
                {
                    _lcdInstallFault = ex.Message;
                    Log("OffscreenLcdSchedulerHooks install failed (isolated): " + ex.Message);
                }

                bool csmInstalled = false;
                try
                {
                    csmInstalled = AdaptiveCsmHooks.Install(
                        _harmony,
                        () => _config != null && _config.Enabled && _config.EnableAdaptiveCsm,
                        Log);
                }
                catch (Exception ex)
                {
                    _csmInstallFault = ex.Message;
                    Log("AdaptiveCsmHooks install failed (isolated): " + ex.Message);
                }

                bool adaptInstalled = false;
                try
                {
                    adaptInstalled = EyeAdaptationPolicyHooks.Install(
                        _harmony,
                        () => Volatile.Read(ref _config.Enabled) && Volatile.Read(ref _config.EnableEyeAdaptationClamp),
                        () => Volatile.Read(ref _config.EyeAdaptationFilterMaxPct),
                        Log);
                }
                catch (Exception ex)
                {
                    _adaptInstallFault = ex.Message;
                    Log("EyeAdaptationPolicyHooks install failed (isolated): " + ex.Message);
                }

                bool terrainInstalled = TerrainDetailHooks.Install(_harmony, Log);
                TerrainDetailHooks.SetEnabled(_config.Enabled && _config.EnableTerrainDetailSmooth);

                try
                {
                    VoxelUploadPacerHooks.Install(_harmony, Log);
                }
                catch (Exception ex)
                {
                    _voxelPacerInstallFault = ex.Message;
                    Log("VoxelUploadPacerHooks install failed (isolated): " + ex.Message);
                }
                try
                {
                    // UpdateQueued precedes DrawGameScene, where TAAU's frame-active latch is set.
                    // Call TaauHooks.ShouldRun directly (compile-time checked) rather than reading the cleared latch.
                    VoxelFadeHooks.Install(_harmony,
                        () => _config != null && Volatile.Read(ref _config.Enabled) && Volatile.Read(ref _config.EnableVoxelFadeTune),
                        () => TaauHooks.IsInstalled && TaauHooks.ShouldRun(_config, _resources, _timer), Log);
                }
                catch (Exception ex)
                {
                    _voxelFadeInstallFault = ex.Message;
                    Log("VoxelFadeHooks install failed (isolated): " + ex.Message);
                }
                ApplyConfig();
                bool sscsInstalled = false;
                try
                {
                    sscsInstalled = ShadowGatherSscsHooks.Install(_harmony, _resources, _timer, _config, Log);
                }
                catch (Exception ex)
                {
                    _sscsInstallFault = ex.Message;
                    Log("ShadowGatherSscsHooks install failed (isolated): " + ex.Message);
                }

                bool taauInstalled = false;
                try
                {
                    taauInstalled = TaauHooks.Install(_harmony, _resources, _timer, _config, Log);
                }
                catch (Exception ex)
                {
                    _taauInstallFault = ex.Message;
                    Log("TaauHooks install failed (isolated): " + ex.Message);
                }

                bool skyboxInstalled = false;
                try
                {
                    skyboxInstalled = SkyboxHooks.Install(_harmony, Log);
                    if (skyboxInstalled && _busAttached && RenderEngineHooks.IsInstalled)
                        StarfieldPass.Register(Log);
                }
                catch (Exception ex)
                {
                    _skyboxInstallFault = ex.Message;
                    Log("SkyboxHooks/Starfield install failed (isolated): " + ex.Message);
                }

                try
                {
                    LeonidNetHooks.Install(_harmony, Log);
                }
                catch (Exception ex)
                {
                    Log("LeonidNetHooks install failed (isolated, fail-closed): " + ex.Message);
                }

                bool shadowLodInstalled = false;
                try
                {
                    shadowLodInstalled = ShadowLodHooks.Install(
                        _harmony,
                        () => Volatile.Read(ref _config.Enabled) && Volatile.Read(ref _config.EnableShadowLod),
                        Log);
                }
                catch (Exception ex)
                {
                    _shadowLodInstallFault = ex.Message;
                    Log("ShadowLodHooks install failed (isolated): " + ex.Message);
                }

                try
                {
                    AlphaMaskedShadowFixHooks.Install(_harmony, Log);
                }
                catch (Exception ex)
                {
                    _alphaFixInstallFault = ex.Message;
                    Log("AlphaMaskedShadowFixHooks install failed (isolated): " + ex.Message);
                }

                try
                {
                    NormalGlossArrayFixHooks.Install(_harmony, Log);
                }
                catch (Exception ex)
                {
                    _normalArrayFixInstallFault = ex.Message;
                    Log("NormalGlossArrayFixHooks install failed (isolated): " + ex.Message);
                }

                try
                {
                    _vramGovInstalled = VramBudgetGovernorHooks.Install(
                        _harmony,
                        () => _config != null && Volatile.Read(ref _config.Enabled) && Volatile.Read(ref _config.EnableVramBudgetGovernor),
                        BuildSliceCaps,
                        Log);
                }
                catch (Exception ex)
                {
                    _vramGovInstallFault = ex.Message;
                    Log("VramBudgetGovernorHooks install failed (isolated): " + ex.Message);
                }

                try
                {
                    _activeHorizonInstalled = ActiveHorizonVramHooks.Install(_harmony, Log);
                    SyncActiveHorizonConfig();
                }
                catch (Exception ex)
                {
                    _activeHorizonInstallFault = ex.Message;
                    Log("ActiveHorizonVramHooks install failed (isolated): " + ex.Message);
                }

                try
                {
                    _roomLightsInstalled = EclipseAndRoomLightHooks.Install(
                        _harmony,
                        () => Volatile.Read(ref _config.Enabled) && Volatile.Read(ref _config.EnableRoomLightIsolation),
                        () => PlanetLightingCore.ShouldSnapshotPlanets(_config),
                        Log);
                }
                catch (Exception ex)
                {
                    _roomLightsInstallFault = ex.Message;
                    Log("EclipseAndRoomLightHooks install failed (isolated): " + ex.Message);
                }

                if (RenderEngineHooks.IsInstalled)
                {
                    try
                    {
                        _tiledSpotsInstalled = TiledSpotlightHooks.Install(_harmony, () => _config, _resources, shaderDir, Log);
                    }
                    catch (Exception ex)
                    {
                        _tiledSpotsInstallFault = ex.Message;
                        Log("TiledSpotlightHooks install failed (isolated): " + ex.Message);
                    }
                }
                else
                {
                    _tiledSpotsInstallFault = "RenderEngineHooks not installed";
                }

                if (!_sessionUnloadingHooked)
                {
                    MySession.OnUnloading += OnSessionUnloading;
                    _sessionUnloadingHooked = true;
                }

                Log("Ready (bus=" + _busAttached + ", lightPatch=" + _lightPatchRegistered
                    + ", hooks=" + RenderEngineHooks.IsInstalled + ", skybox=" + skyboxInstalled
                    + ", lcd=" + lcdInstalled + ", csm=" + csmInstalled + ", adapt=" + adaptInstalled
                    + ", terrain=" + terrainInstalled + ", sscs=" + sscsInstalled + ", taau=" + taauInstalled
                    + ", triplanar=" + TriplanarDetailPatch.IsRegistered
                    + ", voxelPacer=" + VoxelUploadPacerHooks.IsInstalled + ", voxelFade=" + VoxelFadeHooks.IsInstalled
                    + ", shadowLod=" + shadowLodInstalled + ", alphaFix=" + AlphaMaskedShadowFixHooks.StateSummary
                    + ", normalArrayFix=" + NormalGlossArrayFixHooks.StateSummary
                    + ", vramGov=" + _vramGovInstalled + "(" + VramBudgetGovernorHooks.StateSummary + ")"
                    + ", activeHorizon=" + _activeHorizonInstalled + ", matCap255=" + VoxelMaterialCapPatch.IsRegistered
                    + ", roomLights=" + _roomLightsInstalled + ", roomPatch=" + RoomIsolatedPointLightPatch.PatchId + ", tiledSpots=" + _tiledSpotsInstalled + ", orbitalAtmo=" + _orbitalAtmoPatchRegistered + ")");
            }
            catch (Exception ex)
            {
                Log("Init FAILED: " + ex);
            }
        }

        public void Update()
        {
            if (_isDedicated) return;

            try
            {
                bool ready = MySession.Static != null && MySession.Static.Ready;
                TaauHooks.PublishCharacterIdentity();
                ActorHistoryHooks.PublishLocalCharacter();

                if (ready && !_sessionWasReady)
                {
                    _sessionWasReady = true;
                    RenderEngineHooks.SessionLoaded = true;
                    SkyboxHooks.InvalidatePolicyCache();
                    HookChat();
                    TerrainDetailHooks.StartSession();
                    ShadowLodHooks.RequestReapply();
                }
                else if (!ready && _sessionWasReady)
                {
                    OnSessionUnloading();
                }
                ApplyConfig();
                if (ready) EyeAdaptationPolicyHooks.SampleContext();
                if (ready)
                {
                    int nowTick = Environment.TickCount;
                    if (unchecked(nowTick - _nextPhase5Tick) >= 0)
                    {
                        _nextPhase5Tick = unchecked(nowTick + 100);
                        EclipseAndRoomLightHooks.UpdateGameThread();
                    }
                }
                if (ready) PollAutoLeonid();
            }
            catch { }
        }

        void PollAutoLeonid()
        {
            string dateKey;
            int durSec;
            if (_config == null || !StarfieldPass.ConsumePendingAutoLeonid(out dateKey, out durSec)) return;
            _config.LastAutoLeonidDate = dateKey;
            _config.Save(_configPath, Log);
            Log("Scheduled Leonid storm started for " + dateKey + " (" + durSec + "s).");
            if (MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.ShowMessage("RevRenderEngine", "A rare Leonid meteor storm is sweeping across the night sky! (" + (durSec / 60) + "m " + (durSec % 60) + "s)");
        }

        static bool IsLocalPlayerAdmin()
        {
            try
            {
                return MySession.Static != null
                    && (MySession.Static.OnlineMode == MyOnlineModeEnum.OFFLINE || MySession.Static.IsUserAdmin(Sync.MyId));
            }
            catch { return false; }
        }

        static void SendLeonidNet(bool start, float durationSec, float seed)
        {
            try
            {
                if (MyAPIGateway.Multiplayer == null || !MyAPIGateway.Multiplayer.MultiplayerActive)
                    return;
                byte[] payload = LeonidScheduleCore.EncodeNetPacket(start, durationSec, seed);
                if (Sync.IsServer)
                    MyAPIGateway.Multiplayer.SendMessageToOthers(LeonidScheduleCore.NetChannelId, payload, true);
                else
                    MyAPIGateway.Multiplayer.SendMessageToServer(LeonidScheduleCore.NetChannelId, payload, true);
            }
            catch { }
        }

        string StartLeonidAdmin(float? durationSec)
        {
            float dur = durationSec.HasValue
                ? durationSec.Value
                : LeonidScheduleCore.MinDurationSeconds + (float)_leonidRng.NextDouble() * (LeonidScheduleCore.MaxDurationSeconds - LeonidScheduleCore.MinDurationSeconds);
            float seed = (float)(_leonidRng.NextDouble() * 6.28318530717959);
            StarfieldPass.Leonids.StartManual(DateTime.UtcNow, dur, seed);
            SendLeonidNet(true, dur, seed);
            LeonidStatusSnapshot s = StarfieldPass.Leonids.GetSnapshot(DateTime.UtcNow);
            string hint = StarfieldPass.SkyHint;
            string note = hint == "clear-night" ? "" : " (visible only on a clear planetary night; current sky: " + hint + ")";
            bool mpClient = MyAPIGateway.Multiplayer != null && MyAPIGateway.Multiplayer.MultiplayerActive && !Sync.IsServer;
            string mpNote = mpClient ? " [sent to host; on DS without a server relay, applies locally]" : "";
            return "Leonid meteor storm started (" + ((int)s.TotalDurationSeconds) + "s)." + note + mpNote;
        }

        string StopLeonidAdmin()
        {
            LeonidStatusSnapshot s = StarfieldPass.Leonids.GetSnapshot(DateTime.UtcNow);
            if (!s.Active) return "No Leonid storm is active.";
            StarfieldPass.Leonids.Stop(DateTime.UtcNow);
            SendLeonidNet(false, 0f, 0f);
            return "Leonid meteor storm stopping.";
        }

        static string LeonidStatusText()
        {
            LeonidStatusSnapshot s = StarfieldPass.Leonids.GetSnapshot(DateTime.UtcNow);
            if (!s.Active) return "Leonids: idle (sky: " + StarfieldPass.SkyHint + ")";
            return "Leonids: ACTIVE" + (s.IsManual ? " (manual)" : " (scheduled)") + ", " + ((int)s.RemainingSeconds) + "s remaining of " + ((int)s.TotalDurationSeconds) + "s (sky: " + StarfieldPass.SkyHint + ")";
        }

        static string LeonidMeteorStatus()
        {
            LeonidStatusSnapshot s = StarfieldPass.Leonids.GetSnapshot(DateTime.UtcNow);
            return s.Active ? "LEONIDS(" + ((int)s.RemainingSeconds) + "s)" : "sporadic";
        }

        void OnLeonidNetMessage(ushort channel, byte[] data, ulong senderSteamId, bool fromServer)
        {
            try
            {
                if (channel != LeonidScheduleCore.NetChannelId) return;
                bool isServer = Sync.IsServer;
                bool senderIsAdmin = MySession.Static != null && MySession.Static.IsUserAdmin(senderSteamId);
                if (!LeonidNetHooks.ShouldAcceptIncoming(
                    LeonidNetHooks.IsInstalled,
                    isServer,
                    LeonidNetHooks.InServerBroadcast,
                    LeonidNetHooks.InServerReliable,
                    fromServer,
                    senderIsAdmin))
                {
                    return;
                }
                bool start;
                float dur, seed;
                if (!LeonidScheduleCore.TryDecodeNetPacket(data, out start, out dur, out seed)) return;
                if (start) StarfieldPass.Leonids.StartManual(DateTime.UtcNow, dur, seed);
                else StarfieldPass.Leonids.Stop(DateTime.UtcNow);
                // Listen Server relaying an authenticated admin client's request to all connected clients via ModMessageBroadcastReliableFromServer.
                if (isServer && MyAPIGateway.Multiplayer != null && MyAPIGateway.Multiplayer.MultiplayerActive)
                    MyAPIGateway.Multiplayer.SendMessageToOthers(LeonidScheduleCore.NetChannelId, LeonidScheduleCore.EncodeNetPacket(start, dur, seed), true);
            }
            catch { }
        }

        void OnSessionUnloading()
        {
            _sessionWasReady = false;
            VoxelUploadPacerHooks.SetEnabled(false);
            VoxelFadeHooks.SetEnabled(false);
            TaauHooks.ClearCharacterIdentity();
            RenderEngineHooks.SessionLoaded = false;
            _litMips?.RequestReset();
            // Game thread: never dispose render-thread SRVs here. The render thread drains this at its next safe point.
            if (_nativeTemporal != null) _nativeTemporal.RequestReset();
            SkyboxHooks.OnSessionUnload(_resources);
            StarfieldPass.RequestDeferredDispose(_resources);
            StarfieldPass.OnSessionUnload();
            IndirectLightPass.OnSessionUnload();
            BentNormalLightPatch.ResetCloudTracker();
            SharedBusPublisher.RevokeAll();
            UnhookChat();
            if (_resources != null) { _resources.OnSessionUnload(); }
            if (_timer != null) _timer.ResetAllCutoffs();
            RenderEngineHooks.ResetFaultsAndCounters(resetCounters: false);
            OffscreenLcdSchedulerHooks.OnSessionUnload();
            OffscreenLcdSchedulerHooks.ResetFaultsAndCounters(resetCounters: false);
            AdaptiveCsmHooks.OnSessionUnload();
            AdaptiveCsmHooks.ResetFaultsAndCounters(resetCounters: false);
            EyeAdaptationPolicyHooks.ResetContext();
            EyeAdaptationPolicyHooks.ResetFault();
            TerrainDetailHooks.EndSession();
            TerrainDetailHooks.ResetFault();
            VoxelUploadPacerHooks.ResetFault();
            VoxelFadeHooks.ResetFault();
            ShadowGatherSscsHooks.ResetFaultsAndCounters(resetCounters: false);
            ShadowLodHooks.OnSessionUnload();
            ShadowLodHooks.ResetFaultsAndCounters(resetCounters: false, requestReapply: false);
            EclipseAndRoomLightHooks.Reset();
            TaauHooks.OnSessionUnload();
            TaauHooks.ResetFaultsAndCounters(resetCounters: false);
            SkyboxHooks.ResetFault();
            StarfieldPass.ResetFault();
            ActiveHorizonVramHooks.OnSessionUnload();
            ActiveHorizonVramHooks.ResetFault();
            VramBudgetGovernorHooks.ResetFault();
        }

        public void Dispose()
        {
            if (_isDedicated) return;
            VoxelUploadPacerHooks.SetEnabled(false);
            VoxelFadeHooks.SetEnabled(false);
            VoxelUploadPacerHooks.Uninstall(_harmony);
            VoxelFadeHooks.Uninstall(_harmony);

            try
            {
                if (_sessionUnloadingHooked)
                {
                    try { MySession.OnUnloading -= OnSessionUnloading; }
                    catch { }
                    _sessionUnloadingHooked = false;
                }
                UnhookChat();
                if (_busAttached)
                {
                    RenderBus.UnregisterOwner(RenderEngineSlotMap.BusOwner);
                    TriplanarDetailPatch.MarkUnregistered();
                    VoxelMaterialCapPatch.MarkUnregistered();
                    _busAttached = false;
                    if (_litMips != null)
                    {
                        RenderBus.UnregisterOwner(LitMipsPass.Owner);
                        LitMipsPass.UnbindSession(_litMips);
                        _litMips.Dispose();
                        _litMips = null;
                    }
                }

                ActiveHorizonVramHooks.Uninstall(_harmony);
                VramBudgetGovernorHooks.Uninstall(_harmony);
                TaauHooks.Uninstall(_harmony);
                ActorHistoryHooks.Uninstall(_harmony);
                if (_nativeTemporal != null) { _nativeTemporal.Dispose(); _nativeTemporal = null; }
                EclipseAndRoomLightHooks.Uninstall(_harmony);
                TiledSpotlightHooks.Uninstall(_harmony);
                TiledSpotlightHooks.ResetResources();
                LeonidNetHooks.Uninstall(_harmony);
                SkyboxHooks.Uninstall(_harmony);
                StarfieldPass.DisposeStarBuffer();
                SharedBusPublisher.RevokeAll();
                ShadowLodHooks.Uninstall(_harmony);
                NormalGlossArrayFixHooks.Uninstall(_harmony);
                AlphaMaskedShadowFixHooks.Uninstall(_harmony);
                ShadowGatherSscsHooks.Uninstall(_harmony);
                EyeAdaptationPolicyHooks.Uninstall(_harmony);
                TerrainDetailHooks.Uninstall(_harmony);
                AdaptiveCsmHooks.Uninstall(_harmony);
                OffscreenLcdSchedulerHooks.Uninstall(_harmony);
                RenderEngineHooks.Uninstall(_harmony);
                _harmony = null;

                if (_timer != null) { _timer.Dispose(); _timer = null; }
                if (_resources != null) { _resources.Dispose(); _resources = null; }
                Log("Disposed cleanly.");
            }
            catch (Exception ex)
            {
                Log("Dispose error: " + ex.Message);
            }
            finally
            {
                var host = _ownedBusHost;
                _ownedBusHost = null;
                if (host != null)
                {
                    try { host.Dispose(); }
                    catch (Exception ex) { Log("Embedded RenderBus dispose error: " + ex.Message); }
                }
            }
        }

        void HookChat()
        {
            if (_chatHooked || MyAPIGateway.Utilities == null) return;
            MyAPIGateway.Utilities.MessageEntered += OnMessageEntered;
            _chatHooked = true;
            try
            {
                if (MyAPIGateway.Multiplayer != null && !_leonidNetHooked)
                {
                    MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(LeonidScheduleCore.NetChannelId, OnLeonidNetMessage);
                    _leonidNetHooked = true;
                }
            }
            catch (Exception ex) { Log("Leonid net handler registration failed: " + ex.Message); }
        }

        void UnhookChat()
        {
            if (_leonidNetHooked)
            {
                try
                {
                    if (MyAPIGateway.Multiplayer != null)
                        MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(LeonidScheduleCore.NetChannelId, OnLeonidNetMessage);
                }
                catch { }
                _leonidNetHooked = false;
            }
            if (!_chatHooked) return;
            try
            {
                if (MyAPIGateway.Utilities != null)
                    MyAPIGateway.Utilities.MessageEntered -= OnMessageEntered;
            }
            catch { }
            _chatHooked = false;
        }

        void SyncActorSampling()
        {
            if (_isDedicated || _harmony == null || _config == null) return;
            bool sample = _config.Enabled && (_config.EnableMotionVectors || _config.EnableReactiveMask);
            // InstallFaulted latches a failed Render11 probe: never recompile LINQ expressions or log at 60 Hz.
            if (sample && !ActorHistoryHooks.IsInstalled && !ActorHistoryHooks.InstallFaulted && _actors != null)
                ActorHistoryHooks.Install(_harmony, _actors, null, Log);
            else if (!sample && ActorHistoryHooks.IsInstalled)
                ActorHistoryHooks.Uninstall(_harmony);
        }

        void ApplyConfig()
        {
            if (_config == null) return;
            bool enabled = _sessionWasReady && Volatile.Read(ref _config.Enabled);
            VoxelUploadPacerHooks.SetConfig(enabled && Volatile.Read(ref _config.EnableVoxelUploadPacer),
                Volatile.Read(ref _config.VoxelUploadBudgetMs), Volatile.Read(ref _config.VoxelUploadMaxCellsPerFrame));
            VoxelFadeHooks.SetEnabled(enabled && Volatile.Read(ref _config.EnableVoxelFadeTune));
            SyncActiveHorizonConfig();
            SyncActorSampling();
        }

        ActiveHorizonSliceCaps BuildSliceCaps()
        {
            RenderEngineConfig c = _config;
            if (c == null)
            {
                return new ActiveHorizonSliceCaps
                {
                    CmSlices = ActiveHorizonPolicyCore.DefaultMaxCmSlices,
                    NgSlices = ActiveHorizonPolicyCore.DefaultMaxNgSlices,
                    ExtSlices = ActiveHorizonPolicyCore.DefaultMaxExtSlices,
                };
            }
            return new ActiveHorizonSliceCaps
            {
                CmSlices = Volatile.Read(ref c.ActiveHorizonMaxCmSlices),
                NgSlices = Volatile.Read(ref c.ActiveHorizonMaxNgSlices),
                ExtSlices = Volatile.Read(ref c.ActiveHorizonMaxExtSlices),
            };
        }

        void SyncActiveHorizonConfig()
        {
            RenderEngineConfig c = _config;
            if (c == null) return;
            bool ahOn = Volatile.Read(ref c.Enabled) && Volatile.Read(ref c.EnableActiveHorizonVram);
            int maxCm = Volatile.Read(ref c.ActiveHorizonMaxCmSlices);
            int maxNg = Volatile.Read(ref c.ActiveHorizonMaxNgSlices);
            int maxExt = Volatile.Read(ref c.ActiveHorizonMaxExtSlices);
            if (_ahConfigSynced && ahOn == _lastAhOn && maxCm == _lastAhCm && maxNg == _lastAhNg && maxExt == _lastAhExt)
                return;
            _ahConfigSynced = true;
            _lastAhOn = ahOn;
            _lastAhCm = maxCm;
            _lastAhNg = maxNg;
            _lastAhExt = maxExt;
            ActiveHorizonVramHooks.SetConfig(new ActiveHorizonVramHooks.HookConfig
            {
                DdsDedupe = ahOn,
                HighPoolCap = ahOn,
                CloudPinGovernor = ahOn,
                FoliageOnDemand = ahOn,
                AtmosphereLazyLut = ahOn,
                AtmosphereCull = ahOn,
                ClipmapHibernate = ahOn,
                MaxCmSlices = maxCm,
                MaxNgSlices = maxNg,
                MaxExtSlices = maxExt,
            });
        }

        string BuildVramReport()
        {
            VramTelemetrySnapshot snap = default(VramTelemetrySnapshot);
            VramBudgetGovernorHooks.CollectLiveSnapshot(ref snap);
            ActiveHorizonVramHooks.FillTelemetry(ref snap);
            snap.MaterialCapPatchRegistered = VoxelMaterialCapPatch.IsRegistered;
            return ActiveHorizonPolicyCore.FormatVramReport(snap);
        }

        void OnMessageEntered(string messageText, ref bool sendToOthers)
        {
            string reply;
            if (!RenderEngineChatCommands.TryHandle(
                messageText,
                _config,
                BuildStatusSnapshot,
                () =>
                {
                    TerrainDetailHooks.SetEnabled(_config.Enabled && _config.EnableTerrainDetailSmooth);
                    ApplyConfig();
                    if (!_config.Enabled || !_config.EnableEyeAdaptationClamp) EyeAdaptationPolicyHooks.ResetContext();
                    ShadowGatherSscsHooks.SetConfig(_config);
                    ShadowLodHooks.RequestReapply();
                    TaauHooks.SetConfig(_config);
                    if (!_config.Enabled || !_config.EnableTaau) TaauHooks.RequestNativeRestore();
                    if (!_config.Enabled)
                    {
                        SharedBusPublisher.RevokeDepthPyramid();
                        SharedBusPublisher.RevokeRoomMaskDemand();
                        SharedBusPublisher.RevokeNightSky();
                        SharedBusPublisher.RevokeEclipseState();
                    }
                    _config.Save(_configPath, Log);
                },
                () =>
                {
                    if (_timer != null) _timer.ResetAllCutoffs();
                    RenderEngineHooks.ResetFaultsAndCounters(resetCounters: false);
                    OffscreenLcdSchedulerHooks.ResetFaultsAndCounters(resetCounters: false);
                    AdaptiveCsmHooks.ResetFaultsAndCounters(resetCounters: false);
                    EyeAdaptationPolicyHooks.ResetFault();
                    TerrainDetailHooks.ResetFault();
                    VoxelUploadPacerHooks.ResetFault();
                    VoxelFadeHooks.ResetFault();
                    ShadowGatherSscsHooks.ResetFaultsAndCounters(resetCounters: false);
                    ShadowLodHooks.ResetFaultsAndCounters(resetCounters: false);
                    TaauHooks.ResetFaultsAndCounters(resetCounters: false);
                    SkyboxHooks.ResetFault();
                    StarfieldPass.ResetFault();
                    IndirectLightPass.ResetFault();
                    ActiveHorizonVramHooks.ResetFault();
                    VramBudgetGovernorHooks.ResetFault();
                    VramBudgetGovernorHooks.ReapplyBudgetsNow();
                },
                IsLocalPlayerAdmin,
                StartLeonidAdmin,
                StopLeonidAdmin,
                LeonidStatusText,
                BuildVramReport,
                out reply))
            {
                return;
            }

            sendToOthers = false;
            if (!string.IsNullOrEmpty(reply) && MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.ShowMessage("RevRenderEngine", reply);
        }

        EngineStatusSnapshot BuildStatusSnapshot()
        {
            LcdQueueMetrics lcd = OffscreenLcdSchedulerHooks.GetMetrics();
            CsmMetrics csm = AdaptiveCsmHooks.GetMetrics();
            SscsMetrics sscs = ShadowGatherSscsHooks.GetMetrics();
            ShadowLodMetrics shadowLod = ShadowLodHooks.GetMetrics();
            TaauMetrics taau = TaauHooks.GetMetrics();
            VoxelUploadTelemetry voxel = VoxelUploadPacerHooks.GetTelemetry();
            return new EngineStatusSnapshot
            {
                HooksInstalled = RenderEngineHooks.IsInstalled,
                BusAttached = _busAttached,
                LightPatchRegistered = _lightPatchRegistered,
                MsaaActive = RenderEngineHooks.IsMsaaActive(),
                AoAvgMs = _timer != null ? _timer.GetDecayedAverageMs(EnginePassId.DepthAndAo) : 0f,
                Cmaa2AvgMs = _timer != null ? _timer.GetDecayedAverageMs(EnginePassId.Cmaa2) : 0f,
                EnvProbeAvgMs = _timer != null ? _timer.GetDecayedAverageMs(EnginePassId.EnvProbe) : 0f,
                SscsAvgMs = _timer != null ? _timer.GetDecayedAverageMs(EnginePassId.ShadowSscs) : 0f,
                TaauAvgMs = _timer != null ? _timer.GetDecayedAverageMs(EnginePassId.TaauRcas) : 0f,
                SsgiAvgMs = _timer != null ? _timer.GetDecayedAverageMs(EnginePassId.Ssgi) : 0f,
                SsrAvgMs = _timer != null ? _timer.GetDecayedAverageMs(EnginePassId.Ssr) : 0f,
                AoTripped = _timer != null && _timer.IsTripped(EnginePassId.DepthAndAo),
                Cmaa2Tripped = _timer != null && _timer.IsTripped(EnginePassId.Cmaa2),
                EnvProbeTripped = _timer != null && _timer.IsTripped(EnginePassId.EnvProbe),
                SscsTripped = _timer != null && _timer.IsTripped(EnginePassId.ShadowSscs),
                TaauTripped = _timer != null && _timer.IsTripped(EnginePassId.TaauRcas),
                SsgiTripped = _timer != null && _timer.IsTripped(EnginePassId.Ssgi),
                SsrTripped = _timer != null && _timer.IsTripped(EnginePassId.Ssr),
                AoFrames = RenderEngineHooks.AoFrames,
                Cmaa2Frames = RenderEngineHooks.Cmaa2Frames,
                EnvProbePrefilters = RenderEngineHooks.ProbePrefilters,
                EnvProbeBlends = RenderEngineHooks.ProbeBlends,
                SsgiFrames = IndirectLightPass.SsgiFrames,
                SsrFrames = IndirectLightPass.SsrFrames,
                IndirectStatus = RenderEngineHooks.IsInstalled ? IndirectLightPass.Status : "nohook",
                IndirectLastFault = IndirectLightPass.LastFault,
                LcdHooksInstalled = OffscreenLcdSchedulerHooks.IsInstalled,
                LcdReorderedPasses = lcd.ReorderedPasses,
                LcdPromotedItems = lcd.PromotedItems,
                LcdStarvationBoosts = lcd.StarvationBoosts,
                LcdTrackedScreens = lcd.TrackedScreens,
                LcdLastFault = OffscreenLcdSchedulerHooks.LastFault ?? _lcdInstallFault,
                CsmHooksInstalled = AdaptiveCsmHooks.IsInstalled,
                CsmC2Frozen = csm.Cascade2Frozen,
                CsmC2Refreshed = csm.Cascade2Refreshed,
                CsmC3Frozen = csm.Cascade3Frozen,
                CsmC3Refreshed = csm.Cascade3Refreshed,
                CsmLastFault = AdaptiveCsmHooks.LastFault ?? _csmInstallFault,
                AdaptHooksInstalled = EyeAdaptationPolicyHooks.IsInstalled,
                AdaptBlend = EyeAdaptationPolicyHooks.Blend,
                AdaptClampApplies = EyeAdaptationPolicyHooks.Applies,
                AdaptLastOriginalMax = EyeAdaptationPolicyHooks.LastOriginalMax,
                AdaptLastAppliedMax = EyeAdaptationPolicyHooks.LastAppliedMax,
                AdaptLastFault = EyeAdaptationPolicyHooks.LastFault ?? _adaptInstallFault,
                TerrainHooksInstalled = TerrainDetailHooks.IsInstalled,
                TerrainTunedCount = TerrainDetailHooks.TunedCount,
                TerrainLastFault = TerrainDetailHooks.LastFault,
                TriplanarPatchRegistered = TriplanarDetailPatch.IsRegistered,
                VoxelPacerHooksInstalled = VoxelUploadPacerHooks.IsInstalled,
                VoxelPacerCells = voxel.TotalCellsUploaded,
                VoxelPacerSlicedFrames = voxel.SlicedFrames,
                VoxelPacerPeakMs = voxel.PeakSliceMs,
                VoxelPacerMaxQueue = voxel.MaxDeferredQueueDepth,
                VoxelPacerLastFault = VoxelUploadPacerHooks.LastFault ?? _voxelPacerInstallFault,
                VoxelFadeHooksInstalled = VoxelFadeHooks.IsInstalled,
                VoxelFadeAdjusted = VoxelFadeHooks.AdjustedTransitions,
                VoxelFadeTargetMs = VoxelFadeHooks.TargetMs,
                VoxelFadeLastFault = VoxelFadeHooks.LastFault ?? _voxelFadeInstallFault,
                SscsHooksInstalled = ShadowGatherSscsHooks.IsInstalled,
                SscsFramesReplaced = sscs.FramesReplaced,
                SscsPyramidReuses = sscs.PyramidReuses,
                SscsSkippedQualityOrBlur = sscs.SkippedQualityOrBlur,
                SscsLastFault = ShadowGatherSscsHooks.LastFault ?? _sscsInstallFault,
                TaauHooksInstalled = TaauHooks.IsInstalled,
                TaauFramesResolved = taau.FramesResolved,
                TaauHistoryResets = taau.HistoryResets,
                TaauMainSpriteFixes = taau.MainSpriteNativeFixes,
                TaauLodCoeffFixes = taau.LodCoeffFixes,
                TaauNativeWidth = taau.NativeWidth,
                TaauNativeHeight = taau.NativeHeight,
                TaauInternalWidth = taau.InternalWidth,
                TaauInternalHeight = taau.InternalHeight,
                TaauAppliedMipBias = taau.AppliedMipBias,
                TaauLastFault = TaauHooks.LastFault ?? _taauInstallFault,
                ShadowLodHooksInstalled = ShadowLodHooks.IsInstalled,
                ShadowLodApplied = shadowLod.Applied,
                ShadowLodApplies = shadowLod.ApplyCount,
                ShadowLodShiftsSummary = shadowLod.ActiveShiftsSummary,
                ShadowLodLastFault = ShadowLodHooks.LastFault ?? _shadowLodInstallFault,
                EnableRoomLightIsolation = _config != null && _config.EnableRoomLightIsolation,
                RoomLightsInstalled = _roomLightsInstalled && EclipseAndRoomLightHooks.PrefixInstalled && string.IsNullOrEmpty(_roomLightsInstallFault),
                TaggedLightCount = EclipseAndRoomLightHooks.TaggedLightCount,
                EnablePlanetaryEclipses = _config != null && _config.EnablePlanetaryEclipses,
                EclipsePlanetCount = EclipseAndRoomLightHooks.SnapshotPlanetCount,
                EnableTiledSpotlights = _config != null && _config.EnableTiledSpotlights,
                TiledSpotsInstalled = _tiledSpotsInstalled && TiledSpotlightHooks.IsInstalled && string.IsNullOrEmpty(_tiledSpotsInstallFault),
                TiledSpotCount = TiledSpotlightHooks.LastFrameTiledCount,
                TiledSpotFallbackCount = TiledSpotlightHooks.LastFrameFallbackCount,
                TiledSpotBuckets = TiledSpotlightHooks.LastFrameBucketCount,
                ActiveHorizonHooksInstalled = _activeHorizonInstalled && ActiveHorizonVramHooks.IsInstalled,
                ActiveHorizonSummary = ActiveHorizonVramHooks.GetStatusSummary(),
                ActiveHorizonLastFault = ActiveHorizonVramHooks.LastFault ?? _activeHorizonInstallFault,
                VramGovHooksInstalled = _vramGovInstalled && VramBudgetGovernorHooks.IsInstalled,
                VramGovState = VramBudgetGovernorHooks.StateSummary,
                VramGovLastFault = VramBudgetGovernorHooks.LastFault ?? _vramGovInstallFault,
                MaterialCap255Registered = VoxelMaterialCapPatch.IsRegistered,
                AlphaFixState = AlphaMaskedShadowFixHooks.StateSummary,
                AlphaFixLastFault = AlphaMaskedShadowFixHooks.LastFault ?? _alphaFixInstallFault,
                NormalArrayFixState = NormalGlossArrayFixHooks.StateSummary,
                NormalArrayFixArrays = NormalGlossArrayFixHooks.ArraysNormalized,
                NormalArrayFixSlices = NormalGlossArrayFixHooks.SameFamilySlicesCopied,
                NormalArrayFixLastFault = NormalGlossArrayFixHooks.LastFault ?? _normalArrayFixInstallFault,
                LastFault = RenderEngineHooks.LastFault,
                SkyboxStatus = SkyboxHooks.LastFault ?? _skyboxInstallFault ?? SkyboxHooks.Status,
                MeteorStatus = LeonidMeteorStatus(),
                StarfieldStatus = StarfieldPass.Status + "(" + StarCatalog.StarCount + " stars,frames=" + StarfieldPass.FramesDrawn + ")",
                CloudShadowStatus = BentNormalLightPatch.CloudStatus + ",cloudBinds=" + BentNormalLightPatch.CloudBinds + ",roomBinds=" + BentNormalLightPatch.RoomBinds
                    + (RenderEngineHooks.Wave4Report.AllFound ? "" : ",w4refl=" + RenderEngineHooks.Wave4Report.Compiled + "/" + RenderEngineHooks.Wave4Report.Expected),
            };
        }

        static string _pulsarShaderRoot;

        public void LoadAssets(string folder)
        {
            if (!string.IsNullOrEmpty(folder))
                _pulsarShaderRoot = folder;
        }

        static string ResolveShaderDirectory()
        {
            if (!string.IsNullOrEmpty(_pulsarShaderRoot))
            {
                string sub = Path.Combine(_pulsarShaderRoot, "shaders");
                if (Directory.Exists(sub)) return sub;
                if (Directory.Exists(_pulsarShaderRoot)) return _pulsarShaderRoot;
            }
            string loc = Assembly.GetExecutingAssembly().Location;
            string asmDir = string.IsNullOrEmpty(loc) ? "" : (Path.GetDirectoryName(loc) ?? "");
            if (!string.IsNullOrEmpty(asmDir))
            {
                string c1 = Path.Combine(asmDir, "RevRenderEngine", "shaders");
                if (Directory.Exists(c1)) return c1;
                string c2 = Path.Combine(asmDir, "shaders");
                if (Directory.Exists(c2)) return c2;
            }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string pulsarLocal = Path.Combine(appData, "Pulsar", "Legacy", "Local", "RevRenderEngine", "shaders");
            if (Directory.Exists(pulsarLocal)) return pulsarLocal;
            return !string.IsNullOrEmpty(asmDir) ? Path.Combine(asmDir, "RevRenderEngine", "shaders") : pulsarLocal;
        }

        void Log(string msg)
        {
            try { MyLog.Default.WriteLineAndConsole(LogPrefix + msg); } catch { }
            if (string.IsNullOrEmpty(_logPath)) return;
            lock (_logLock)
            {
                try { File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine); }
                catch { }
            }
        }
    }
}
