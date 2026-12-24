using System;
using System.Globalization;
using System.Text;

namespace Revale.RenderEngine
{
    public struct EngineStatusSnapshot
    {
        public bool HooksInstalled;
        public bool BusAttached;
        public bool LightPatchRegistered;
        public bool MsaaActive;
        public float AoAvgMs;
        public float Cmaa2AvgMs;
        public float EnvProbeAvgMs;
        public float SscsAvgMs;
        public float TaauAvgMs;
        public float SsgiAvgMs;
        public float SsrAvgMs;
        public bool AoTripped;
        public bool Cmaa2Tripped;
        public bool EnvProbeTripped;
        public bool SscsTripped;
        public bool TaauTripped;
        public bool SsgiTripped;
        public bool SsrTripped;
        public long AoFrames;
        public long Cmaa2Frames;
        public long EnvProbePrefilters;
        public long EnvProbeBlends;
        public long SsgiFrames;
        public long SsrFrames;
        public bool LcdHooksInstalled;
        public long LcdReorderedPasses;
        public long LcdPromotedItems;
        public long LcdStarvationBoosts;
        public int LcdTrackedScreens;
        public string LcdLastFault;
        public bool CsmHooksInstalled;
        public long CsmC2Frozen;
        public long CsmC2Refreshed;
        public long CsmC3Frozen;
        public long CsmC3Refreshed;
        public string CsmLastFault;
        public bool AdaptHooksInstalled;
        public float AdaptBlend;
        public long AdaptClampApplies;
        public float AdaptLastOriginalMax;
        public float AdaptLastAppliedMax;
        public string AdaptLastFault;
        public bool TerrainHooksInstalled;
        public int TerrainTunedCount;
        public string TerrainLastFault;
        public bool TriplanarPatchRegistered;
        public bool VoxelPacerHooksInstalled;
        public long VoxelPacerCells;
        public long VoxelPacerSlicedFrames;
        public double VoxelPacerPeakMs;
        public int VoxelPacerMaxQueue;
        public string VoxelPacerLastFault;
        public bool VoxelFadeHooksInstalled;
        public long VoxelFadeAdjusted;
        public int VoxelFadeTargetMs;
        public string VoxelFadeLastFault;
        public bool SscsHooksInstalled;
        public long SscsFramesReplaced;
        public long SscsPyramidReuses;
        public long SscsSkippedQualityOrBlur;
        public string SscsLastFault;
        public bool TaauHooksInstalled;
        public long TaauFramesResolved;
        public long TaauHistoryResets;
        public long TaauMainSpriteFixes;
        public long TaauLodCoeffFixes;
        public int TaauNativeWidth;
        public int TaauNativeHeight;
        public int TaauInternalWidth;
        public int TaauInternalHeight;
        public float TaauAppliedMipBias;
        public string TaauLastFault;
        public bool ShadowLodHooksInstalled;
        public bool ShadowLodApplied;
        public long ShadowLodApplies;
        public string ShadowLodShiftsSummary;
        public string ShadowLodLastFault;
        public string AlphaFixState;
        public string AlphaFixLastFault;
        public string NormalArrayFixState;
        public long NormalArrayFixArrays;
        public long NormalArrayFixSlices;
        public string NormalArrayFixLastFault;
        public string LastFault;
        public string SkyboxStatus;
        public string StarfieldStatus;
        public string CloudShadowStatus;
        public string MeteorStatus;
        public string IndirectStatus;
        public string IndirectLastFault;
        public bool EnableRoomLightIsolation;
        public bool RoomLightsInstalled;
        public int TaggedLightCount;
        public bool EnablePlanetaryEclipses;
        public int EclipsePlanetCount;
        public bool EnableTiledSpotlights;
        public bool TiledSpotsInstalled;
        public int TiledSpotCount;
        public int TiledSpotFallbackCount;
        public int TiledSpotBuckets;
        public bool ActiveHorizonHooksInstalled;
        public string ActiveHorizonSummary;
        public string ActiveHorizonLastFault;
        public bool VramGovHooksInstalled;
        public string VramGovState;
        public string VramGovLastFault;
        public bool MaterialCap255Registered;
    }

    /// <summary>
    /// Pure chat command parser for /rre (RevRenderEngine live A/B toggles & diagnostics).
    /// Compiled in both offline unit tests and the live Pulsar plugin.
    /// </summary>
    public static class RenderEngineChatCommands
    {
        public static bool TryHandle(
            string rawMessage,
            RenderEngineConfig config,
            Func<EngineStatusSnapshot> getStatus,
            Action saveConfig,
            Action resetCutoffs,
            out string reply)
        {
            return TryHandle(rawMessage, config, getStatus, saveConfig, resetCutoffs, null, null, null, null, out reply);
        }

        /// <summary>onLeonidStart receives the requested duration in seconds (null = random 180..300 s) and returns the chat reply.</summary>
        public static bool TryHandle(
            string rawMessage,
            RenderEngineConfig config,
            Func<EngineStatusSnapshot> getStatus,
            Action saveConfig,
            Action resetCutoffs,
            Func<bool> isAdmin,
            Func<float?, string> onLeonidStart,
            Func<string> onLeonidStop,
            Func<string> onLeonidStatus,
            out string reply)
        {
            return TryHandle(rawMessage, config, getStatus, saveConfig, resetCutoffs, isAdmin, onLeonidStart, onLeonidStop, onLeonidStatus, null, out reply);
        }

        public static bool TryHandle(
            string rawMessage,
            RenderEngineConfig config,
            Func<EngineStatusSnapshot> getStatus,
            Action saveConfig,
            Action resetCutoffs,
            Func<bool> isAdmin,
            Func<float?, string> onLeonidStart,
            Func<string> onLeonidStop,
            Func<string> onLeonidStatus,
            Func<string> onVramStatus,
            out string reply)
        {
            reply = null;
            if (string.IsNullOrWhiteSpace(rawMessage) || config == null)
                return false;

            string trimmed = rawMessage.Trim();
            string[] parts = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return false;
            string head = parts[0];
            if (!head.Equals("/rre", StringComparison.OrdinalIgnoreCase) && !head.Equals("/renderengine", StringComparison.OrdinalIgnoreCase))
                return false;
            if (parts.Length <= 1 || parts[1].Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                reply = "RevRenderEngine (/rre): status | vram | on | off | planetlight [on|off|atmo <on|off>|floor <0.05..1>|cool <0..1>|orbitsun <0.40..1>] | toggle <ao|bent|aa|probe|lcd|csm|adapt|terrain|voxelpacer|voxelfade|sscs|taau|litmips|shadowlod|skybox|cloudshadow|hangarspec|ssgi|ssr|rooms|eclipse|tiledspots|activehorizon|vramgov|matcap|all> [on|off] | skybox <auto|on|off> | taau <scale 75..100 | sharp 0..0.85> | quality <low|balanced|high> | debug <off|ao|bent|edges|depth|ssgi|ssr> | leonids [start [3..5]|stop|status] (admin) | reset";
                reply += " | toggle velocity [on|off] | toggle reactivemask [on|off]";
                return true;
            }

            string cmd = parts[1].ToLowerInvariant();

            if (cmd == "vram")
            {
                reply = onVramStatus != null ? onVramStatus() : "RevRenderEngine VRAM telemetry unavailable.";
                return true;
            }

            if (cmd == "status")
            {
                EngineStatusSnapshot st = getStatus != null ? getStatus() : default(EngineStatusSnapshot);
                string lcdState = !string.IsNullOrEmpty(st.LcdLastFault) ? "fault"
                    : (!st.LcdHooksInstalled ? "nohook"
                    : (config.Enabled && config.EnablePriorityLcd ? "on" : "off"));
                string csmState = !string.IsNullOrEmpty(st.CsmLastFault) ? "fault"
                    : (!st.CsmHooksInstalled ? "nohook"
                    : (config.Enabled && config.EnableAdaptiveCsm ? "on" : "off"));
                float blend = st.AdaptBlend;
                float outdoorMax = config.EyeAdaptationFilterMaxPct;
                float contextMax = outdoorMax + (EyeAdaptationPolicyCore.MaxFilterMaxPct - outdoorMax) * blend;
                float contextSky = EyeAdaptationPolicyCore.OutdoorSkyboxFactor
                    + (EyeAdaptationPolicyCore.EnclosedSkyboxFactor - EyeAdaptationPolicyCore.OutdoorSkyboxFactor) * blend;
                string adaptToken = !string.IsNullOrEmpty(st.AdaptLastFault) ? "Adapt:fault"
                    : (!st.AdaptHooksInstalled ? "Adapt:nohook"
                    : (config.Enabled && config.EnableEyeAdaptationClamp
                        ? string.Format(CultureInfo.InvariantCulture, "Adapt:on({0},max={1:0.##}%,sky={2:0.00})",
                            blend <= 0 ? "out" : blend >= 1 ? "cave" : "transition", contextMax, contextSky)
                        : "Adapt:off"));
                string terrainToken = !string.IsNullOrEmpty(st.TerrainLastFault) ? "Terrain:fault"
                    : (!st.TerrainHooksInstalled ? "Terrain:nohook"
                    : (config.Enabled && config.EnableTerrainDetailSmooth
                        ? string.Format(CultureInfo.InvariantCulture, "Terrain:on(tuned={0},patch={1})", st.TerrainTunedCount, st.TriplanarPatchRegistered ? "on" : "off")
                        : "Terrain:off"));
                string sscsState = !string.IsNullOrEmpty(st.SscsLastFault) ? "fault"
                    : (!st.SscsHooksInstalled ? "nohook"
                    : (config.Enabled && config.EnableSscs ? "on" : "off"));
                string taauState = !string.IsNullOrEmpty(st.TaauLastFault) ? "fault"
                    : (!st.TaauHooksInstalled ? "nohook"
                    : (config.Enabled && config.EnableTaau ? "on" : "off"));
                string shadowLodState = !string.IsNullOrEmpty(st.ShadowLodLastFault) ? "fault"
                    : (!st.ShadowLodHooksInstalled ? "nohook"
                    : (config.Enabled && config.EnableShadowLod ? "on" : "off"));
                string shadowLodSummary = string.IsNullOrEmpty(st.ShadowLodShiftsSummary) ? "vanilla" : st.ShadowLodShiftsSummary;
                string alphaFixState = !string.IsNullOrEmpty(st.AlphaFixLastFault) ? "fault"
                    : (string.IsNullOrEmpty(st.AlphaFixState) ? "off" : st.AlphaFixState);
                string normalArrayFixToken = !string.IsNullOrEmpty(st.NormalArrayFixLastFault) ? "fault"
                    : (string.IsNullOrEmpty(st.NormalArrayFixState) ? "off"
                    : (st.NormalArrayFixState == "active"
                        ? string.Format(CultureInfo.InvariantCulture, "active(norm={0},copy={1})", st.NormalArrayFixArrays, st.NormalArrayFixSlices)
                        : st.NormalArrayFixState));
                var sb = new StringBuilder(960);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "[RevRenderEngine v0.9.4] {0} | Q={1} | AO:{2}({3:0.00}ms{4}) Bent:{5} | AA:{6}({7:0.00}ms{8}) | Probe:{9}({10:0.00}ms{11}) | LCD:{12}(reord={13},prom={14},boost={15},trk={16}) | CSM:{17}(C2={18}/{19},C3={20}/{21}) | Debug={22}",
                    config.Enabled ? "ON" : "OFF",
                    config.Quality,
                    config.EnableAo ? "on" : "off", st.AoAvgMs, st.AoTripped ? " CUTOFF" : "",
                    config.EnableBentNormals ? "on" : "off",
                    config.EnableAntiAliasing ? "on" : "off", st.Cmaa2AvgMs, st.Cmaa2Tripped ? " CUTOFF" : "",
                    config.EnableEnvProbe ? "on" : "off", st.EnvProbeAvgMs, st.EnvProbeTripped ? " CUTOFF" : "",
                    lcdState, st.LcdReorderedPasses, st.LcdPromotedItems, st.LcdStarvationBoosts, st.LcdTrackedScreens,
                    csmState, st.CsmC2Frozen, st.CsmC2Frozen + st.CsmC2Refreshed, st.CsmC3Frozen, st.CsmC3Frozen + st.CsmC3Refreshed,
                    config.DebugMode);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | SSCS:{0}({1:0.00}ms{2},rep={3},pyrReuse={4},skip={5})",
                    sscsState, st.SscsAvgMs, st.SscsTripped ? " CUTOFF" : "",
                    st.SscsFramesReplaced, st.SscsPyramidReuses, st.SscsSkippedQualityOrBlur);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | ShadowLOD:{0}({1},app={2})",
                    shadowLodState, shadowLodSummary, st.ShadowLodApplies);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | TAAU:{0}({1:0.00}ms{2},{3}%,sharp={4:0.00},int={5}x{6}->nat={7}x{8},hud={9},lod={10},rst={11},bias={12:0.00})",
                    taauState, st.TaauAvgMs, st.TaauTripped ? " CUTOFF" : "",
                    config.TaauScalePct, config.TaauSharpness,
                    st.TaauInternalWidth, st.TaauInternalHeight, st.TaauNativeWidth, st.TaauNativeHeight,
                    st.TaauMainSpriteFixes, st.TaauLodCoeffFixes, st.TaauHistoryResets, st.TaauAppliedMipBias);
                sb.Append(" | Velocity:").Append(config.EnableMotionVectors ? "auto" : "off")
                    .Append(" ReactiveMask:").Append(config.EnableReactiveMask ? "auto" : "off");
                sb.Append(" | LitMips:").Append(config.Enabled && config.EnableLitMips ? "forced" : config.Enabled ? "on-demand" : "off");
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | SSGI:{0}({1:0.00}ms{2},f={3}) | SSR:{4}({5:0.00}ms{6},f={7})",
                    config.EnableSsgi ? "on" : "off", st.SsgiAvgMs, st.SsgiTripped ? " CUTOFF" : "", st.SsgiFrames,
                    config.EnableSsr ? "on" : "off", st.SsrAvgMs, st.SsrTripped ? " CUTOFF" : "", st.SsrFrames);
                if (!string.IsNullOrEmpty(st.IndirectStatus))
                    sb.Append(" | Indirect:").Append(st.IndirectStatus);
                sb.Append(" | ").Append(adaptToken);
                if (adaptToken.StartsWith("Adapt:on(", StringComparison.Ordinal))
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture, " scoped={0}", st.AdaptClampApplies);
                    if (st.AdaptClampApplies > 0)
                        sb.AppendFormat(CultureInfo.InvariantCulture, " last={0:0.##}->{1:0.##}", st.AdaptLastOriginalMax, st.AdaptLastAppliedMax);
                }
                sb.Append(" | ").Append(terrainToken);
                sb.Append(" | AlphaFix:").Append(alphaFixState);
                sb.Append(" | NormalArrayFix:").Append(normalArrayFixToken);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | VoxelPacer:{0}(cells={1},slices={2},peak={3:0.00}ms,queue={4}) | VoxelFade:{5}(adjusted={6},target={7}ms)",
                    !string.IsNullOrEmpty(st.VoxelPacerLastFault) ? "fault" : !st.VoxelPacerHooksInstalled ? "nohook"
                        : config.Enabled && config.EnableVoxelUploadPacer ? "on" : "off",
                    st.VoxelPacerCells, st.VoxelPacerSlicedFrames, st.VoxelPacerPeakMs, st.VoxelPacerMaxQueue,
                    !string.IsNullOrEmpty(st.VoxelFadeLastFault) ? "fault" : !st.VoxelFadeHooksInstalled ? "nohook"
                        : config.Enabled && config.EnableVoxelFadeTune ? "on" : "off",
                    st.VoxelFadeAdjusted, st.VoxelFadeTargetMs);
                if (!string.IsNullOrEmpty(st.VoxelPacerLastFault)) sb.Append(" | VoxelPacerFault=").Append(st.VoxelPacerLastFault);
                if (!string.IsNullOrEmpty(st.VoxelFadeLastFault)) sb.Append(" | VoxelFadeFault=").Append(st.VoxelFadeLastFault);
                sb.Append(" | Skybox:").Append(config.SkyboxMode).Append("(").Append(string.IsNullOrEmpty(st.SkyboxStatus) ? "n/a" : st.SkyboxStatus).Append(")");
                sb.Append(" | Stars:").Append(string.IsNullOrEmpty(st.StarfieldStatus) ? "n/a" : st.StarfieldStatus);
                sb.Append(" | Meteors:").Append(string.IsNullOrEmpty(st.MeteorStatus) ? "sporadic" : st.MeteorStatus);
                sb.Append(" | CloudShadow:").Append(config.EnableCloudShadows ? "on" : "off")
                    .Append(" HangarSpec:").Append(config.EnableHangarSpecKill ? "on" : "off")
                    .AppendFormat(CultureInfo.InvariantCulture, "(floor={0:0.00},{1})", config.HangarSpecFloor, string.IsNullOrEmpty(st.CloudShadowStatus) ? "n/a" : st.CloudShadowStatus);
                string roomsState = !st.RoomLightsInstalled ? "nohook" : (config.Enabled && config.EnableRoomLightIsolation ? "on" : "off");
                string tiledState = !st.TiledSpotsInstalled ? "nohook" : (config.Enabled && config.EnableTiledSpotlights ? "on" : "off");
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | Rooms:{0}(tagged={1}) | Eclipse:{2}(planets={3}) | TiledSpots:{4}(tiled={5},fallback={6},buckets={7})",
                    roomsState, st.TaggedLightCount,
                    config.Enabled && config.EnablePlanetaryEclipses ? "on" : "off", st.EclipsePlanetCount,
                    tiledState, st.TiledSpotCount, st.TiledSpotFallbackCount, st.TiledSpotBuckets);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | PlanetLight:{0}(floor={1:0.##},cool={2:0.##},orbitsun={3:0.##},atmo={4})",
                    config.Enabled && config.EnablePlanetLightingRealism ? "on" : "off",
                    config.PlanetNightAmbientFloor, config.PlanetNightCoolTint, config.PlanetOrbitalSunScale,
                    config.Enabled && config.EnablePlanetLightingRealism && config.EnableOrbitalAtmospherePolish ? "on" : "off");
                string ahState = !string.IsNullOrEmpty(st.ActiveHorizonLastFault) ? "fault"
                    : (!st.ActiveHorizonHooksInstalled ? "nohook"
                    : (config.Enabled && config.EnableActiveHorizonVram ? "on" : "off"));
                string vgState = !string.IsNullOrEmpty(st.VramGovLastFault) ? "fault"
                    : (!st.VramGovHooksInstalled ? "nohook"
                    : (config.Enabled && config.EnableVramBudgetGovernor ? "on" : "off"));
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | ActiveHorizon:{0}(caps={1}/{2}/{3}) | VramGov:{4}({5}) | MatCap255:{6}",
                    ahState, config.ActiveHorizonMaxCmSlices, config.ActiveHorizonMaxNgSlices, config.ActiveHorizonMaxExtSlices,
                    vgState, string.IsNullOrEmpty(st.VramGovState) ? "off" : st.VramGovState,
                    st.MaterialCap255Registered ? "on" : "off");
                if (!string.IsNullOrEmpty(st.ActiveHorizonLastFault))
                    sb.Append(" | ActiveHorizonFault=").Append(st.ActiveHorizonLastFault);
                if (!string.IsNullOrEmpty(st.VramGovLastFault))
                    sb.Append(" | VramGovFault=").Append(st.VramGovLastFault);
                if (st.MsaaActive)
                    sb.Append(" | MSAA=ON(bypass)");
                if (!string.IsNullOrEmpty(st.LastFault))
                    sb.Append(" | Fault=").Append(st.LastFault);
                if (!string.IsNullOrEmpty(st.LcdLastFault))
                    sb.Append(" | LcdFault=").Append(st.LcdLastFault);
                if (!string.IsNullOrEmpty(st.CsmLastFault))
                    sb.Append(" | CsmFault=").Append(st.CsmLastFault);
                if (!string.IsNullOrEmpty(st.AdaptLastFault))
                    sb.Append(" | AdaptFault=").Append(st.AdaptLastFault);
                if (!string.IsNullOrEmpty(st.TerrainLastFault))
                    sb.Append(" | TerrainFault=").Append(st.TerrainLastFault);
                if (!string.IsNullOrEmpty(st.SscsLastFault))
                    sb.Append(" | SscsFault=").Append(st.SscsLastFault);
                if (!string.IsNullOrEmpty(st.ShadowLodLastFault))
                    sb.Append(" | ShadowLodFault=").Append(st.ShadowLodLastFault);
                if (!string.IsNullOrEmpty(st.AlphaFixLastFault))
                    sb.Append(" | AlphaFixFault=").Append(st.AlphaFixLastFault);
                if (!string.IsNullOrEmpty(st.NormalArrayFixLastFault))
                    sb.Append(" | NormalArrayFixFault=").Append(st.NormalArrayFixLastFault);
                if (!string.IsNullOrEmpty(st.TaauLastFault))
                    sb.Append(" | TaauFault=").Append(st.TaauLastFault);
                if (!string.IsNullOrEmpty(st.IndirectLastFault))
                    sb.Append(" | IndirectFault=").Append(st.IndirectLastFault);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    " | Calls(AO={0}, AA={1}, ProbeP={2}, ProbeB={3}, SSCS={4}, TAAU={5})",
                    st.AoFrames, st.Cmaa2Frames, st.EnvProbePrefilters, st.EnvProbeBlends, st.SscsFramesReplaced, st.TaauFramesResolved);
                reply = sb.ToString();
                return true;
            }

            if (cmd == "planetlight")
            {
                const string usage = "Usage: /rre planetlight [on|off|atmo <on|off>|floor <0.05..1>|cool <0..1>|orbitsun <0.40..1>]";
                if (parts.Length == 2)
                {
                    reply = string.Format(CultureInfo.InvariantCulture, "PlanetLight:{0} floor={1:0.##} cool={2:0.##} orbitsun={3:0.##} atmo={4}",
                        config.Enabled && config.EnablePlanetLightingRealism ? "on" : "off",
                        config.PlanetNightAmbientFloor, config.PlanetNightCoolTint, config.PlanetOrbitalSunScale,
                        config.Enabled && config.EnablePlanetLightingRealism && config.EnableOrbitalAtmospherePolish ? "on" : "off");
                    return true;
                }
                string sub = parts[2].ToLowerInvariant();
                if (parts.Length == 3 && (sub == "on" || sub == "off"))
                    config.EnablePlanetLightingRealism = sub == "on";
                else if (parts.Length == 4 && sub == "atmo")
                {
                    string arg = parts[3].ToLowerInvariant();
                    if (arg != "on" && arg != "off")
                    {
                        reply = usage;
                        return true;
                    }
                    config.EnableOrbitalAtmospherePolish = arg == "on";
                }
                else if (parts.Length == 4 && (sub == "floor" || sub == "cool" || sub == "orbitsun"))
                {
                    float value;
                    float min = sub == "floor" ? 0.05f : sub == "orbitsun" ? 0.40f : 0f;
                    if (!float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
                        float.IsNaN(value) || float.IsInfinity(value) || value < min || value > 1f)
                    {
                        reply = usage;
                        return true;
                    }
                    if (sub == "floor") config.PlanetNightAmbientFloor = value;
                    else if (sub == "cool") config.PlanetNightCoolTint = value;
                    else config.PlanetOrbitalSunScale = value;
                }
                else
                {
                    reply = usage;
                    return true;
                }
                if (saveConfig != null) saveConfig();
                reply = string.Format(CultureInfo.InvariantCulture,
                    "RevRenderEngine planet lighting updated (live): {0} floor={1:0.##} cool={2:0.##} orbitsun={3:0.##} atmo={4}.",
                    config.Enabled && config.EnablePlanetLightingRealism ? "on" : "off",
                    config.PlanetNightAmbientFloor, config.PlanetNightCoolTint, config.PlanetOrbitalSunScale,
                    config.Enabled && config.EnablePlanetLightingRealism && config.EnableOrbitalAtmospherePolish ? "on" : "off");
                return true;
            }
            if (cmd == "on")
            {
                config.Enabled = true;
                if (resetCutoffs != null) resetCutoffs();
                if (saveConfig != null) saveConfig();
                reply = "RevRenderEngine enabled (safety cutoffs reset).";
                return true;
            }

            if (cmd == "off")
            {
                config.Enabled = false;
                if (resetCutoffs != null) resetCutoffs();
                if (saveConfig != null) saveConfig();
                reply = "RevRenderEngine disabled (falls back immediately).";
                return true;
            }

            if (cmd == "reset")
            {
                RenderEngineConfig def = RenderEngineConfig.CreateDefault();
                config.Enabled = def.Enabled;
                config.Quality = def.Quality;
                config.EnableAo = def.EnableAo;
                config.EnableBentNormals = def.EnableBentNormals;
                config.EnableAntiAliasing = def.EnableAntiAliasing;
                config.EnableEnvProbe = def.EnableEnvProbe;
                config.EnablePriorityLcd = def.EnablePriorityLcd;
                config.EnableAdaptiveCsm = def.EnableAdaptiveCsm;
                config.EnableEyeAdaptationClamp = def.EnableEyeAdaptationClamp;
                config.EyeAdaptationFilterMaxPct = def.EyeAdaptationFilterMaxPct;
                config.EnableTerrainDetailSmooth = def.EnableTerrainDetailSmooth;
                config.EnableVoxelUploadPacer = def.EnableVoxelUploadPacer;
                config.VoxelUploadBudgetMs = def.VoxelUploadBudgetMs;
                config.VoxelUploadMaxCellsPerFrame = def.VoxelUploadMaxCellsPerFrame;
                config.EnableVoxelFadeTune = def.EnableVoxelFadeTune;
                config.EnableSscs = def.EnableSscs;
                config.EnableTaau = def.EnableTaau;
                config.EnableMotionVectors = def.EnableMotionVectors;
                config.EnableReactiveMask = def.EnableReactiveMask;
                config.EnableLitMips = def.EnableLitMips;
                config.EnableShadowLod = def.EnableShadowLod;
                config.EnableSsgi = def.EnableSsgi;
                config.EnableSsr = def.EnableSsr;
                config.TaauScalePct = def.TaauScalePct;
                config.TaauSharpness = def.TaauSharpness;
                config.SkyboxMode = def.SkyboxMode;
                config.EnableCloudShadows = def.EnableCloudShadows;
                config.EnableHangarSpecKill = def.EnableHangarSpecKill;
                config.EnableRoomLightIsolation = def.EnableRoomLightIsolation;
                config.EnablePlanetaryEclipses = def.EnablePlanetaryEclipses;
                config.EnablePlanetLightingRealism = def.EnablePlanetLightingRealism;
                config.PlanetNightAmbientFloor = def.PlanetNightAmbientFloor;
                config.PlanetNightCoolTint = def.PlanetNightCoolTint;
                config.PlanetOrbitalSunScale = def.PlanetOrbitalSunScale;
                config.EnableOrbitalAtmospherePolish = def.EnableOrbitalAtmospherePolish;
                config.EnableTiledSpotlights = def.EnableTiledSpotlights;
                config.MinTiledSpotlightsPerBucket = def.MinTiledSpotlightsPerBucket;
                config.EnableActiveHorizonVram = def.EnableActiveHorizonVram;
                config.EnableVramBudgetGovernor = def.EnableVramBudgetGovernor;
                config.EnableVoxelMaterialCap255 = def.EnableVoxelMaterialCap255;
                config.ActiveHorizonMaxCmSlices = def.ActiveHorizonMaxCmSlices;
                config.ActiveHorizonMaxNgSlices = def.ActiveHorizonMaxNgSlices;
                config.ActiveHorizonMaxExtSlices = def.ActiveHorizonMaxExtSlices;
                config.HangarSpecFloor = def.HangarSpecFloor;
                config.AoRadiusMeters = def.AoRadiusMeters;
                config.AoStrength = def.AoStrength;
                config.BentNormalStrength = def.BentNormalStrength;
                config.SpecOcclusionStrength = def.SpecOcclusionStrength;
                config.MultiBounceStrength = def.MultiBounceStrength;
                config.Cmaa2EdgeThreshold = def.Cmaa2EdgeThreshold;
                config.SscsMaxDistance = def.SscsMaxDistance;
                config.SscsRayLength = def.SscsRayLength;
                config.SscsThickness = def.SscsThickness;
                config.SsgiIntensity = def.SsgiIntensity;
                config.SsgiRadiusMeters = def.SsgiRadiusMeters;
                config.SsrIntensity = def.SsrIntensity;
                config.SsrGlossThreshold = def.SsrGlossThreshold;
                config.SsrMaxDistance = def.SsrMaxDistance;
                config.DebugMode = EngineDebugOverlayMode.Off;
                if (resetCutoffs != null) resetCutoffs();
                if (saveConfig != null) saveConfig();
                reply = "RevRenderEngine reset to Balanced defaults and safety cutoffs cleared.";
                return true;
            }

            if (cmd == "leonids" || cmd == "leonid" || cmd == "meteorstorm" || cmd == "meteors")
            {
                if (isAdmin == null || !isAdmin())
                {
                    reply = "RevRenderEngine: /rre leonids is reserved for Admins.";
                    return true;
                }
                string sub = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "start";
                const string LeonidUsage = "Usage: /rre leonids [start [3..5] | <3..5> | stop | off | status] (minutes)";
                if (sub == "stop" || sub == "off")
                {
                    reply = onLeonidStop != null ? onLeonidStop() : "Leonid control unavailable.";
                    return true;
                }
                if (sub == "status")
                {
                    var lsb = new StringBuilder(384);
                    lsb.Append(onLeonidStatus != null ? onLeonidStatus() : "Leonids: unavailable");
                    int year = DateTime.Now.Year;
                    LeonidDateEntry[] dates = LeonidScheduleCore.GetScheduledDatesForYear(year);
                    lsb.Append(" | ").Append(year.ToString(CultureInfo.InvariantCulture)).Append(" schedule: ");
                    for (int i = 0; i < dates.Length; i++)
                    {
                        if (i > 0) lsb.Append(", ");
                        lsb.Append(LeonidScheduleCore.FormatDateKey(dates[i].Date)).Append(" (").Append(dates[i].Label)
                            .Append(", ").Append(dates[i].DurationSeconds.ToString(CultureInfo.InvariantCulture)).Append("s)");
                    }
                    lsb.Append(" | LastAuto=").Append(string.IsNullOrEmpty(config.LastAutoLeonidDate) ? "never" : config.LastAutoLeonidDate);
                    reply = lsb.ToString();
                    return true;
                }

                string minutesToken = null;
                if (sub == "start")
                {
                    if (parts.Length >= 4) minutesToken = parts[3];
                }
                else
                {
                    minutesToken = parts[2];
                }
                float? durationSec = null;
                if (minutesToken != null)
                {
                    float minutes;
                    if (!float.TryParse(minutesToken, NumberStyles.Float, CultureInfo.InvariantCulture, out minutes)
                        || float.IsNaN(minutes) || !(3.0f <= minutes && minutes <= 5.0f))
                    {
                        reply = LeonidUsage;
                        return true;
                    }
                    durationSec = minutes * 60.0f;
                }
                reply = onLeonidStart != null ? onLeonidStart(durationSec) : "Leonid control unavailable.";
                return true;
            }

            if (cmd == "skybox")
            {
                SkyboxMode parsedMode;
                if (parts.Length >= 3 && Enum.TryParse(parts[2], true, out parsedMode) && (int)parsedMode >= 0 && (int)parsedMode <= 2)
                {
                    config.SkyboxMode = parsedMode;
                    if (saveConfig != null) saveConfig();
                    reply = "RevRenderEngine skybox mode = " + parsedMode + (parsedMode == SkyboxMode.Auto ? " (yields to Workshop skybox mods)." : parsedMode == SkyboxMode.On ? " (forced over any skybox)." : " (vanilla/modded skybox untouched).");
                }
                else
                {
                    reply = "Usage: /rre skybox <auto|on|off> (current: " + config.SkyboxMode + ")";
                }
                return true;
            }

            if (cmd == "taau")
            {
                if (parts.Length < 4)
                {
                    reply = "Usage: /rre taau scale <75..100> | /rre taau sharp <0.0..0.85>";
                    return true;
                }
                string sub = parts[2].ToLowerInvariant();
                if (sub == "scale")
                {
                    int pct;
                    if (int.TryParse(parts[3].TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out pct) && pct >= 75 && pct <= 100)
                    {
                        config.TaauScalePct = pct;
                        config.Clamp();
                        if (resetCutoffs != null) resetCutoffs();
                        if (saveConfig != null) saveConfig();
                        reply = string.Format(CultureInfo.InvariantCulture,
                            "RevRenderEngine TAAU internal scale set to {0}% (mip bias {1:0.###}).",
                            config.TaauScalePct, RenderEngineMath.ComputeTaauMipLodBias(config.TaauScalePct));
                    }
                    else
                    {
                        reply = "Invalid TAAU scale. Use an integer percentage 75..100 (e.g. /rre taau scale 80).";
                    }
                    return true;
                }
                if (sub == "sharp" || sub == "sharpness" || sub == "rcas")
                {
                    float sharp;
                    if (float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out sharp) && !float.IsNaN(sharp) && !float.IsInfinity(sharp) && sharp >= 0f && sharp <= 0.85f)
                    {
                        config.TaauSharpness = sharp;
                        config.Clamp();
                        if (saveConfig != null) saveConfig();
                        reply = string.Format(CultureInfo.InvariantCulture,
                            "RevRenderEngine RCAS sharpness set to {0:0.###}.", config.TaauSharpness);
                    }
                    else
                    {
                        reply = "Invalid RCAS sharpness. Use 0.0..0.85 (e.g. /rre taau sharp 0.30).";
                    }
                    return true;
                }
                reply = "Usage: /rre taau scale <75..100> | /rre taau sharp <0.0..0.85>";
                return true;
            }

            if (cmd == "quality" && parts.Length >= 3)
            {
                RenderQualityPreset parsed;
                if (Enum.TryParse(parts[2], true, out parsed))
                {
                    config.Quality = parsed;
                    if (resetCutoffs != null) resetCutoffs();
                    if (saveConfig != null) saveConfig();
                    reply = "RevRenderEngine quality set to " + parsed + ".";
                }
                else
                {
                    reply = "Unknown quality preset. Use: low | balanced | high";
                }
                return true;
            }

            if (cmd == "debug" && parts.Length >= 3)
            {
                string mode = parts[2].ToLowerInvariant();
                if (mode == "off" || mode == "none" || mode == "0") config.DebugMode = EngineDebugOverlayMode.Off;
                else if (mode == "ao" || mode == "1") config.DebugMode = EngineDebugOverlayMode.Ao;
                else if (mode == "bent" || mode == "bentnormal" || mode == "2") config.DebugMode = EngineDebugOverlayMode.BentNormal;
                else if (mode == "edges" || mode == "aa" || mode == "3") config.DebugMode = EngineDebugOverlayMode.Edges;
                else if (mode == "depth" || mode == "depthmip" || mode == "4") config.DebugMode = EngineDebugOverlayMode.DepthMip;
                else if (mode == "ssgi" || mode == "ssilvb" || mode == "gi" || mode == "5") config.DebugMode = EngineDebugOverlayMode.Ssgi;
                else if (mode == "ssr" || mode == "6") config.DebugMode = EngineDebugOverlayMode.Ssr;
                else
                {
                    reply = "Unknown debug mode. Use: off | ao | bent | edges | depth | ssgi | ssr";
                    return true;
                }
                if (saveConfig != null) saveConfig();
                reply = "RevRenderEngine debug overlay = " + config.DebugMode + ".";
                return true;
            }

            if (cmd == "toggle" && parts.Length >= 3)
            {
                string target = parts[2].ToLowerInvariant();
                bool? explicitVal = null;
                if (parts.Length >= 4)
                {
                    string v = parts[3].ToLowerInvariant();
                    if (v == "on" || v == "1" || v == "true") explicitVal = true;
                    else if (v == "off" || v == "0" || v == "false") explicitVal = false;
                }

                switch (target)
                {
                    case "ao":
                    case "gtao":
                        config.EnableAo = explicitVal.HasValue ? explicitVal.Value : !config.EnableAo;
                        reply = "RevRenderEngine XeGTAO = " + (config.EnableAo ? "ON" : "OFF");
                        break;
                    case "bent":
                    case "bentnormals":
                        config.EnableBentNormals = explicitVal.HasValue ? explicitVal.Value : !config.EnableBentNormals;
                        reply = "RevRenderEngine Bent Normals + SpecOcc = " + (config.EnableBentNormals ? "ON" : "OFF");
                        break;
                    case "aa":
                    case "cmaa2":
                        config.EnableAntiAliasing = explicitVal.HasValue ? explicitVal.Value : !config.EnableAntiAliasing;
                        reply = "RevRenderEngine CMAA2 = " + (config.EnableAntiAliasing ? "ON" : "OFF");
                        break;
                    case "probe":
                    case "envprobe":
                    case "ggx":
                        config.EnableEnvProbe = explicitVal.HasValue ? explicitVal.Value : !config.EnableEnvProbe;
                        reply = "RevRenderEngine Compute GGX EnvProbe = " + (config.EnableEnvProbe ? "ON" : "OFF");
                        break;
                    case "lcd":
                    case "offscreen":
                        config.EnablePriorityLcd = explicitVal.HasValue ? explicitVal.Value : !config.EnablePriorityLcd;
                        reply = "RevRenderEngine Priority Offscreen LCD Scheduler = " + (config.EnablePriorityLcd ? "ON" : "OFF");
                        break;
                    case "csm":
                    case "shadows":
                        config.EnableAdaptiveCsm = explicitVal.HasValue ? explicitVal.Value : !config.EnableAdaptiveCsm;
                        reply = "RevRenderEngine Adaptive CSM Cascade 2/3 Caching = " + (config.EnableAdaptiveCsm ? "ON" : "OFF");
                        break;
                    case "adapt":
                    case "eye":
                    case "exposure":
                        config.EnableEyeAdaptationClamp = explicitVal.HasValue ? explicitVal.Value : !config.EnableEyeAdaptationClamp;
                        reply = "RevRenderEngine Context-Aware Eye Adaptation = " + (config.EnableEyeAdaptationClamp ? "ON" : "OFF");
                        break;
                    case "terrain":
                        config.EnableTerrainDetailSmooth = explicitVal.HasValue ? explicitVal.Value : !config.EnableTerrainDetailSmooth;
                        reply = "RevRenderEngine Route 5B Terrain Triplanar + Smooth LOD = " + (config.EnableTerrainDetailSmooth ? "ON" : "OFF")
                            + " (applied live to planetary materials; ores/asteroids untouched).";
                        break;
                    case "voxelpacer":
                    case "pacer":
                    case "voxelupload":
                        config.EnableVoxelUploadPacer = explicitVal.HasValue ? explicitVal.Value : !config.EnableVoxelUploadPacer;
                        reply = "RevRenderEngine Thread-1 Voxel Upload Pacer = " + (config.EnableVoxelUploadPacer ? "ON" : "OFF");
                        break;
                    case "voxelfade":
                    case "fade":
                        config.EnableVoxelFadeTune = explicitVal.HasValue ? explicitVal.Value : !config.EnableVoxelFadeTune;
                        reply = "RevRenderEngine TAAU-Aware Voxel LOD Fade = " + (config.EnableVoxelFadeTune ? "ON" : "OFF");
                        break;
                    case "sscs":
                    case "contact":
                    case "shadowgather":
                        config.EnableSscs = explicitVal.HasValue ? explicitVal.Value : !config.EnableSscs;
                        reply = "RevRenderEngine Route 4B IGN PCF + SSCS = " + (config.EnableSscs ? "ON" : "OFF");
                        break;
                    case "taau":
                    case "upscale":
                    case "rcas":
                        config.EnableTaau = explicitVal.HasValue ? explicitVal.Value : !config.EnableTaau;
                        reply = "RevRenderEngine Route 2b Native-HUD TAAU + RCAS = " + (config.EnableTaau ? "ON" : "OFF");
                        break;
                    case "velocity":
                        config.EnableMotionVectors = explicitVal ?? !config.EnableMotionVectors;
                        reply = "RevRenderEngine velocity input = " + (config.EnableMotionVectors ? "AUTO" : "OFF");
                        break;
                    case "reactivemask":
                        config.EnableReactiveMask = explicitVal ?? !config.EnableReactiveMask;
                        reply = "RevRenderEngine reactive mask input = " + (config.EnableReactiveMask ? "AUTO" : "OFF");
                        break;
                    case "litmips":
                        config.EnableLitMips = explicitVal ?? !config.EnableLitMips;
                        reply = "RevRenderEngine LitMips = " + (config.EnableLitMips ? "forced ON" : "on demand");
                        break;
                    case "shadowlod":
                    case "shadowlods":
                    case "slod":
                        config.EnableShadowLod = explicitVal.HasValue ? explicitVal.Value : !config.EnableShadowLod;
                        reply = "RevRenderEngine Graduated Shadow-Caster LOD = " + (config.EnableShadowLod ? "ON" : "OFF");
                        break;
                    case "skybox":
                    case "stars":
                    case "milkyway":
                        config.SkyboxMode = explicitVal.HasValue
                            ? (explicitVal.Value ? SkyboxMode.Auto : SkyboxMode.Off)
                            : (config.SkyboxMode == SkyboxMode.Off ? SkyboxMode.Auto : SkyboxMode.Off);
                        reply = "RevRenderEngine HDR skybox + Planck starfield = " + (config.SkyboxMode == SkyboxMode.Off ? "OFF" : "ON (" + config.SkyboxMode + ")");
                        break;
                    case "cloudshadow":
                    case "cloudshadows":
                    case "cloud":
                        config.EnableCloudShadows = explicitVal.HasValue ? explicitVal.Value : !config.EnableCloudShadows;
                        reply = "RevRenderEngine LightDir cloud shadows = " + (config.EnableCloudShadows ? "ON" : "OFF");
                        break;
                    case "hangarspec":
                    case "hangar":
                    case "roommask":
                        config.EnableHangarSpecKill = explicitVal.HasValue ? explicitVal.Value : !config.EnableHangarSpecKill;
                        reply = "RevRenderEngine hangar outdoor-sky specular kill = " + (config.EnableHangarSpecKill ? "ON" : "OFF");
                        break;
                    case "ssgi":
                    case "ssilvb":
                    case "gi":
                        config.EnableSsgi = explicitVal.HasValue ? explicitVal.Value : !config.EnableSsgi;
                        reply = "RevRenderEngine SSGI SSILVB = " + (config.EnableSsgi ? "ON" : "OFF");
                        break;
                    case "ssr":
                    case "reflections":
                        config.EnableSsr = explicitVal.HasValue ? explicitVal.Value : !config.EnableSsr;
                        reply = "RevRenderEngine Opaque Hi-Z SSR = " + (config.EnableSsr ? "ON" : "OFF");
                        break;
                    case "rooms":
                    case "roomlights":
                    case "roomlight":
                        config.EnableRoomLightIsolation = explicitVal.HasValue ? explicitVal.Value : !config.EnableRoomLightIsolation;
                        reply = "RevRenderEngine BT-1A sealed-room light isolation = " + (config.EnableRoomLightIsolation ? "ON" : "OFF");
                        break;
                    case "eclipse":
                    case "eclipses":
                        config.EnablePlanetaryEclipses = explicitVal.HasValue ? explicitVal.Value : !config.EnablePlanetaryEclipses;
                        reply = "RevRenderEngine BT-1B planetary eclipses = " + (config.EnablePlanetaryEclipses ? "ON" : "OFF");
                        break;
                    case "tiledspots":
                    case "tiledspot":
                    case "spots":
                    case "spotlights":
                        config.EnableTiledSpotlights = explicitVal.HasValue ? explicitVal.Value : !config.EnableTiledSpotlights;
                        reply = "RevRenderEngine Route 4C tiled spotlights = " + (config.EnableTiledSpotlights ? "ON" : "OFF");
                        break;
                    case "activehorizon":
                    case "horizon":
                        config.EnableActiveHorizonVram = explicitVal.HasValue ? explicitVal.Value : !config.EnableActiveHorizonVram;
                        reply = "RevRenderEngine Active-Horizon GPU Virtualization = " + (config.EnableActiveHorizonVram ? "ON" : "OFF");
                        break;
                    case "vramgov":
                    case "budget":
                    case "governor":
                        config.EnableVramBudgetGovernor = explicitVal.HasValue ? explicitVal.Value : !config.EnableVramBudgetGovernor;
                        reply = "RevRenderEngine DXGI VRAM Budget Governor = " + (config.EnableVramBudgetGovernor ? "ON" : "OFF");
                        break;
                    case "matcap":
                    case "mat255":
                        config.EnableVoxelMaterialCap255 = explicitVal.HasValue ? explicitVal.Value : !config.EnableVoxelMaterialCap255;
                        reply = "RevRenderEngine MAX_VOXEL_MATERIALS=255 shader patch = " + (config.EnableVoxelMaterialCap255 ? "ON" : "OFF") + " (takes effect on next startup/shader compile).";
                        break;
                    case "all":
                        bool next = explicitVal.HasValue ? explicitVal.Value : !config.Enabled;
                        config.Enabled = next;
                        config.EnableAo = next;
                        config.EnableBentNormals = next;
                        config.EnableAntiAliasing = next;
                        config.EnableEnvProbe = next;
                        config.EnablePriorityLcd = next;
                        config.EnableAdaptiveCsm = next;
                        config.EnableEyeAdaptationClamp = next;
                        config.EnableTerrainDetailSmooth = next;
                        config.EnableVoxelUploadPacer = next;
                        config.EnableVoxelFadeTune = next;
                        config.EnableSscs = next;
                        config.EnableTaau = next;
                        config.EnableCloudShadows = next;
                        config.EnableHangarSpecKill = next;
                        config.SkyboxMode = next ? SkyboxMode.Auto : SkyboxMode.Off;
                        config.EnableShadowLod = next;
                        config.EnableSsgi = next;
                        config.EnableSsr = next;
                        config.EnableRoomLightIsolation = next;
                        config.EnablePlanetaryEclipses = next;
                        config.EnablePlanetLightingRealism = next;
                        config.EnableOrbitalAtmospherePolish = next;
                        config.EnableTiledSpotlights = next;
                        config.EnableActiveHorizonVram = next;
                        config.EnableVramBudgetGovernor = next;
                        reply = "RevRenderEngine all modules = " + (next ? "ON" : "OFF");
                        break;
                    default:
                        reply = "Unknown module. Use: ao | bent | aa | probe | lcd | csm | adapt | terrain | voxelpacer (pacer/voxelupload) | voxelfade (fade) | sscs | taau | litmips | shadowlod | skybox | cloudshadow | hangarspec | ssgi | ssr | rooms | eclipse | tiledspots | activehorizon | vramgov | matcap | all";
                        return true;
                }

                if (resetCutoffs != null) resetCutoffs();
                if (saveConfig != null) saveConfig();
                return true;
            }

            reply = "Unknown /rre subcommand. Type /rre help";
            return true;
        }
    }
}
