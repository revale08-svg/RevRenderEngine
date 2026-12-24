using System;
using System.Globalization;
using System.IO;
using System.Text;
using VRage.FileSystem;

namespace Revale.RenderEngine
{
    public enum RenderQualityPreset
    {
        Low = 0,
        Balanced = 1,
        High = 2,
    }

    public enum EngineDebugOverlayMode
    {
        Off = 0,
        Ao = 1,
        BentNormal = 2,
        Edges = 3,
        DepthMip = 4,
        Ssgi = 5,
        Ssr = 6,
    }

    /// <summary>Track D baked HDR skybox: Auto yields to Workshop skybox mods (3-check policy), On forces, Off disables.</summary>
    public enum SkyboxMode
    {
        Auto = 0,
        On = 1,
        Off = 2,
    }

    /// <summary>
    /// Persistent v1 configuration for RevRenderEngine (client-only).
    /// Simple key=value format resilient to partial/corrupt files and easy to edit by hand.
    /// </summary>
    public sealed class RenderEngineConfig
    {
        public const int CurrentVersion = 1;

        public int Version = CurrentVersion;
        public bool Enabled = true;
        public RenderQualityPreset Quality = RenderQualityPreset.Balanced;

        public bool EnableAo = true;
        public bool EnableBentNormals = true;
        public bool EnableAntiAliasing = true;
        public bool EnableEnvProbe = true;
        public bool EnablePriorityLcd = true;
        public bool EnableAdaptiveCsm = true;
        public bool EnableEyeAdaptationClamp = true;
        public float EyeAdaptationFilterMaxPct = EyeAdaptationPolicyCore.DefaultFilterMaxPct;
        public bool EnableTerrainDetailSmooth = true;
        public bool EnableVoxelUploadPacer = true;
        public float VoxelUploadBudgetMs = VoxelUploadPolicyCore.DefaultBudgetMs;
        public int VoxelUploadMaxCellsPerFrame = VoxelUploadPolicyCore.DefaultMaxCellsPerFrame;
        public bool EnableVoxelFadeTune = true;
        public bool EnableSscs = true;
        public bool EnableTaau = true;
        public bool EnableMotionVectors = true;
        public bool EnableReactiveMask = true;
        public bool EnableLitMips;
        public bool EnableShadowLod = true;
        public bool EnableSsgi = true;
        public bool EnableSsr = true;
        public int TaauScalePct = 80;
        public float TaauSharpness = 0.30f;
        public SkyboxMode SkyboxMode = SkyboxMode.Auto;
        public bool EnableCloudShadows = true;
        public bool EnableHangarSpecKill = true;
        public float HangarSpecFloor = 0.18f;
        public bool EnableRoomLightIsolation = true;
        public bool EnablePlanetaryEclipses = true;
        public bool EnablePlanetLightingRealism = true;
        public float PlanetNightAmbientFloor = 0.18f;
        public float PlanetNightCoolTint = 0.55f;
        public float PlanetOrbitalSunScale = 0.72f;
        public bool EnableOrbitalAtmospherePolish = true;
        public bool EnableTiledSpotlights = true;
        public int MinTiledSpotlightsPerBucket = 4;
        public bool EnableActiveHorizonVram = true;
        public bool EnableVramBudgetGovernor = true;
        public bool EnableVoxelMaterialCap255 = true;
        public int ActiveHorizonMaxCmSlices = ActiveHorizonPolicyCore.DefaultMaxCmSlices;
        public int ActiveHorizonMaxNgSlices = ActiveHorizonPolicyCore.DefaultMaxNgSlices;
        public int ActiveHorizonMaxExtSlices = ActiveHorizonPolicyCore.DefaultMaxExtSlices;

        public float AoRadiusMeters = 1.65f;
        public float AoStrength = 1.15f;
        public float BentNormalStrength = 0.70f;
        public float SpecOcclusionStrength = 0.80f;
        public float MultiBounceStrength = 0.85f;
        public float Cmaa2EdgeThreshold = 0.085f;
        public float SscsMaxDistance = 45.0f;
        public float SscsRayLength = 0.75f;
        public float SscsThickness = 0.14f;
        public float SsgiIntensity = 1.15f;
        public float SsgiRadiusMeters = 4.5f;
        public float SsrIntensity = 0.85f;
        public float SsrGlossThreshold = 0.35f;
        public float SsrMaxDistance = 120.0f;

        public EngineDebugOverlayMode DebugMode = EngineDebugOverlayMode.Off;

        /// <summary>yyyy-MM-dd of the last day the scheduled Leonid storm auto-triggered ("" = never). Preserved by /rre reset.</summary>
        public string LastAutoLeonidDate = "";

        public static RenderEngineConfig CreateDefault()
        {
            return new RenderEngineConfig();
        }

        public RenderEngineConfig Clone()
        {
            return (RenderEngineConfig)MemberwiseClone();
        }

        public void Clamp()
        {
            Version = CurrentVersion;
            if ((int)Quality < 0 || (int)Quality > 2) Quality = RenderQualityPreset.Balanced;
            if ((int)DebugMode < 0 || (int)DebugMode > 6) DebugMode = EngineDebugOverlayMode.Off;
            if ((int)SkyboxMode < 0 || (int)SkyboxMode > 2) SkyboxMode = SkyboxMode.Auto;
            VoxelUploadBudgetMs = ClampFloat(VoxelUploadBudgetMs, VoxelUploadPolicyCore.MinBudgetMs,
                VoxelUploadPolicyCore.MaxBudgetMs, VoxelUploadPolicyCore.DefaultBudgetMs);
            VoxelUploadMaxCellsPerFrame = ClampInt(VoxelUploadMaxCellsPerFrame,
                VoxelUploadPolicyCore.MinMaxCellsPerFrame, VoxelUploadPolicyCore.MaxMaxCellsPerFrame);
            HangarSpecFloor = ClampFloat(HangarSpecFloor, 0.0f, 1.0f, 0.18f);
            PlanetNightAmbientFloor = ClampFloat(PlanetNightAmbientFloor, 0.05f, 1.0f, 0.18f);
            PlanetNightCoolTint = ClampFloat(PlanetNightCoolTint, 0.0f, 1.0f, 0.55f);
            PlanetOrbitalSunScale = ClampFloat(PlanetOrbitalSunScale, 0.40f, 1.0f, 0.72f);
            AoRadiusMeters = ClampFloat(AoRadiusMeters, 0.35f, 6.0f, 1.65f);
            AoStrength = ClampFloat(AoStrength, 0.2f, 2.5f, 1.15f);
            BentNormalStrength = ClampFloat(BentNormalStrength, 0.0f, 1.0f, 0.70f);
            SpecOcclusionStrength = ClampFloat(SpecOcclusionStrength, 0.0f, 1.0f, 0.80f);
            MultiBounceStrength = ClampFloat(MultiBounceStrength, 0.0f, 1.0f, 0.85f);
            Cmaa2EdgeThreshold = ClampFloat(Cmaa2EdgeThreshold, 0.03f, 0.25f, 0.085f);
            EyeAdaptationFilterMaxPct = ClampFloat(
                EyeAdaptationFilterMaxPct,
                EyeAdaptationPolicyCore.MinFilterMaxPct,
                EyeAdaptationPolicyCore.MaxFilterMaxPct,
                EyeAdaptationPolicyCore.DefaultFilterMaxPct);
            TaauScalePct = ClampInt(TaauScalePct, 75, 100);
            TaauSharpness = ClampFloat(TaauSharpness, 0.0f, 0.85f, 0.30f);
            SscsMaxDistance = ClampFloat(SscsMaxDistance, 10.0f, 120.0f, 45.0f);
            SscsRayLength = ClampFloat(SscsRayLength, 0.15f, 3.0f, 0.75f);
            SscsThickness = ClampFloat(SscsThickness, 0.02f, 1.0f, 0.14f);
            SsgiIntensity = ClampFloat(SsgiIntensity, 0.0f, 3.0f, 1.15f);
            SsgiRadiusMeters = ClampFloat(SsgiRadiusMeters, 1.0f, 16.0f, 4.5f);
            SsrIntensity = ClampFloat(SsrIntensity, 0.0f, 2.0f, 0.85f);
            SsrGlossThreshold = ClampFloat(SsrGlossThreshold, 0.05f, 0.95f, 0.35f);
            SsrMaxDistance = ClampFloat(SsrMaxDistance, 15.0f, 400.0f, 120.0f);
            MinTiledSpotlightsPerBucket = ClampInt(MinTiledSpotlightsPerBucket, 2, 32);
            ActiveHorizonMaxCmSlices = ClampInt(ActiveHorizonMaxCmSlices, ActiveHorizonPolicyCore.MinCapSlices, ActiveHorizonPolicyCore.MaxCapSlices);
            ActiveHorizonMaxNgSlices = ClampInt(ActiveHorizonMaxNgSlices, ActiveHorizonPolicyCore.MinCapSlices, ActiveHorizonPolicyCore.MaxCapSlices);
            ActiveHorizonMaxExtSlices = ClampInt(ActiveHorizonMaxExtSlices, ActiveHorizonPolicyCore.MinCapSlices, ActiveHorizonPolicyCore.MaxCapSlices);
            DateTime parsedLeonid;
            string leonid = LastAutoLeonidDate == null ? "" : LastAutoLeonidDate.Trim();
            if (leonid.Length != 10 || !DateTime.TryParseExact(leonid, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedLeonid))
                leonid = "";
            LastAutoLeonidDate = leonid;
        }

        public string Serialize()
        {
            Clamp();
            var sb = new StringBuilder(896);
            sb.AppendLine("# RevRenderEngine configuration (v1)");
            sb.AppendLine("Version=" + Version.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("Enabled=" + (Enabled ? "true" : "false"));
            sb.AppendLine("Quality=" + Quality.ToString());
            sb.AppendLine("EnableAo=" + (EnableAo ? "true" : "false"));
            sb.AppendLine("EnableBentNormals=" + (EnableBentNormals ? "true" : "false"));
            sb.AppendLine("EnableAntiAliasing=" + (EnableAntiAliasing ? "true" : "false"));
            sb.AppendLine("EnableEnvProbe=" + (EnableEnvProbe ? "true" : "false"));
            sb.AppendLine("EnablePriorityLcd=" + (EnablePriorityLcd ? "true" : "false"));
            sb.AppendLine("EnableAdaptiveCsm=" + (EnableAdaptiveCsm ? "true" : "false"));
            sb.AppendLine("EnableEyeAdaptationClamp=" + (EnableEyeAdaptationClamp ? "true" : "false"));
            sb.AppendLine("EyeAdaptationFilterMaxPct=" + EyeAdaptationFilterMaxPct.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("EnableTerrainDetailSmooth=" + (EnableTerrainDetailSmooth ? "true" : "false"));
            sb.AppendLine("EnableVoxelUploadPacer=" + (EnableVoxelUploadPacer ? "true" : "false"));
            sb.AppendLine("VoxelUploadBudgetMs=" + VoxelUploadBudgetMs.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("VoxelUploadMaxCellsPerFrame=" + VoxelUploadMaxCellsPerFrame.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("EnableVoxelFadeTune=" + (EnableVoxelFadeTune ? "true" : "false"));
            sb.AppendLine("EnableSscs=" + (EnableSscs ? "true" : "false"));
            sb.AppendLine("EnableTaau=" + (EnableTaau ? "true" : "false"));
            sb.AppendLine("EnableMotionVectors=" + (EnableMotionVectors ? "true" : "false"));
            sb.AppendLine("EnableReactiveMask=" + (EnableReactiveMask ? "true" : "false"));
            sb.AppendLine("EnableLitMips=" + (EnableLitMips ? "true" : "false"));
            sb.AppendLine("EnableShadowLod=" + (EnableShadowLod ? "true" : "false"));
            sb.AppendLine("EnableSsgi=" + (EnableSsgi ? "true" : "false"));
            sb.AppendLine("EnableSsr=" + (EnableSsr ? "true" : "false"));
            sb.AppendLine("TaauScalePct=" + TaauScalePct.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("TaauSharpness=" + TaauSharpness.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SkyboxMode=" + SkyboxMode.ToString());
            sb.AppendLine("EnableCloudShadows=" + (EnableCloudShadows ? "true" : "false"));
            sb.AppendLine("EnableHangarSpecKill=" + (EnableHangarSpecKill ? "true" : "false"));
            sb.AppendLine("HangarSpecFloor=" + HangarSpecFloor.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("EnableRoomLightIsolation=" + (EnableRoomLightIsolation ? "true" : "false"));
            sb.AppendLine("EnablePlanetaryEclipses=" + (EnablePlanetaryEclipses ? "true" : "false"));
            sb.AppendLine("EnablePlanetLightingRealism=" + (EnablePlanetLightingRealism ? "true" : "false"));
            sb.AppendLine("PlanetNightAmbientFloor=" + PlanetNightAmbientFloor.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("PlanetNightCoolTint=" + PlanetNightCoolTint.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("PlanetOrbitalSunScale=" + PlanetOrbitalSunScale.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("EnableOrbitalAtmospherePolish=" + (EnableOrbitalAtmospherePolish ? "true" : "false"));
            sb.AppendLine("EnableTiledSpotlights=" + (EnableTiledSpotlights ? "true" : "false"));
            sb.AppendLine("MinTiledSpotlightsPerBucket=" + MinTiledSpotlightsPerBucket.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("EnableActiveHorizonVram=" + (EnableActiveHorizonVram ? "true" : "false"));
            sb.AppendLine("EnableVramBudgetGovernor=" + (EnableVramBudgetGovernor ? "true" : "false"));
            sb.AppendLine("EnableVoxelMaterialCap255=" + (EnableVoxelMaterialCap255 ? "true" : "false"));
            sb.AppendLine("ActiveHorizonMaxCmSlices=" + ActiveHorizonMaxCmSlices.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("ActiveHorizonMaxNgSlices=" + ActiveHorizonMaxNgSlices.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("ActiveHorizonMaxExtSlices=" + ActiveHorizonMaxExtSlices.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("AoRadiusMeters=" + AoRadiusMeters.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("AoStrength=" + AoStrength.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("BentNormalStrength=" + BentNormalStrength.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SpecOcclusionStrength=" + SpecOcclusionStrength.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("MultiBounceStrength=" + MultiBounceStrength.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("Cmaa2EdgeThreshold=" + Cmaa2EdgeThreshold.ToString("0.####", CultureInfo.InvariantCulture));
            sb.AppendLine("SscsMaxDistance=" + SscsMaxDistance.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SscsRayLength=" + SscsRayLength.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SscsThickness=" + SscsThickness.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SsgiIntensity=" + SsgiIntensity.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SsgiRadiusMeters=" + SsgiRadiusMeters.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SsrIntensity=" + SsrIntensity.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SsrGlossThreshold=" + SsrGlossThreshold.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("SsrMaxDistance=" + SsrMaxDistance.ToString("0.###", CultureInfo.InvariantCulture));
            sb.AppendLine("DebugMode=" + DebugMode.ToString());
            sb.AppendLine("LastAutoLeonidDate=" + LastAutoLeonidDate);
            return sb.ToString();
        }

        public static RenderEngineConfig Parse(string text)
        {
            var cfg = CreateDefault();
            if (string.IsNullOrWhiteSpace(text))
                return cfg;

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0 || eq >= line.Length - 1)
                    continue;

                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                if (key.Equals("Enabled", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.Enabled);
                else if (key.Equals("EnableAo", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableAo);
                else if (key.Equals("EnableBentNormals", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableBentNormals);
                else if (key.Equals("EnableAntiAliasing", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableAntiAliasing);
                else if (key.Equals("EnableEnvProbe", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableEnvProbe);
                else if (key.Equals("EnablePriorityLcd", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnablePriorityLcd);
                else if (key.Equals("EnableAdaptiveCsm", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableAdaptiveCsm);
                else if (key.Equals("EnableEyeAdaptationClamp", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableEyeAdaptationClamp);
                else if (key.Equals("EyeAdaptationFilterMaxPct", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.EyeAdaptationFilterMaxPct);
                else if (key.Equals("EnableTerrainDetailSmooth", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableTerrainDetailSmooth);
                else if (key.Equals("EnableSscs", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableSscs);
                else if (key.Equals("EnableTaau", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableTaau);
                else if (key.Equals("EnableMotionVectors", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableMotionVectors);
                else if (key.Equals("EnableReactiveMask", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableReactiveMask);
                else if (key.Equals("EnableLitMips", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableLitMips);
                else if (key.Equals("EnableShadowLod", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableShadowLod);
                else if (key.Equals("EnableSsgi", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableSsgi);
                else if (key.Equals("EnableSsr", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableSsr);
                else if (key.Equals("EnableVoxelUploadPacer", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableVoxelUploadPacer);
                else if (key.Equals("VoxelUploadBudgetMs", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.VoxelUploadBudgetMs);
                else if (key.Equals("VoxelUploadMaxCellsPerFrame", StringComparison.OrdinalIgnoreCase)) ParseInt(val, ref cfg.VoxelUploadMaxCellsPerFrame);
                else if (key.Equals("EnableVoxelFadeTune", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableVoxelFadeTune);
                else if (key.Equals("TaauScalePct", StringComparison.OrdinalIgnoreCase)) ParseInt(val, ref cfg.TaauScalePct);
                else if (key.Equals("TaauSharpness", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.TaauSharpness);
                else if (key.Equals("SkyboxMode", StringComparison.OrdinalIgnoreCase)) ParseEnum(val, ref cfg.SkyboxMode);
                else if (key.Equals("EnableCloudShadows", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableCloudShadows);
                else if (key.Equals("EnableHangarSpecKill", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableHangarSpecKill);
                else if (key.Equals("HangarSpecFloor", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.HangarSpecFloor);
                else if (key.Equals("Quality", StringComparison.OrdinalIgnoreCase)) ParseEnum(val, ref cfg.Quality);
                else if (key.Equals("DebugMode", StringComparison.OrdinalIgnoreCase)) ParseEnum(val, ref cfg.DebugMode);
                else if (key.Equals("AoRadiusMeters", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.AoRadiusMeters);
                else if (key.Equals("AoStrength", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.AoStrength);
                else if (key.Equals("BentNormalStrength", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.BentNormalStrength);
                else if (key.Equals("SpecOcclusionStrength", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SpecOcclusionStrength);
                else if (key.Equals("MultiBounceStrength", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.MultiBounceStrength);
                else if (key.Equals("Cmaa2EdgeThreshold", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.Cmaa2EdgeThreshold);
                else if (key.Equals("SscsMaxDistance", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SscsMaxDistance);
                else if (key.Equals("SscsRayLength", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SscsRayLength);
                else if (key.Equals("SscsThickness", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SscsThickness);
                else if (key.Equals("SsgiIntensity", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SsgiIntensity);
                else if (key.Equals("SsgiRadiusMeters", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SsgiRadiusMeters);
                else if (key.Equals("SsrIntensity", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SsrIntensity);
                else if (key.Equals("SsrGlossThreshold", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SsrGlossThreshold);
                else if (key.Equals("SsrMaxDistance", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.SsrMaxDistance);
                else if (key.Equals("LastAutoLeonidDate", StringComparison.OrdinalIgnoreCase)) cfg.LastAutoLeonidDate = val;
                else if (key.Equals("EnableRoomLightIsolation", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableRoomLightIsolation);
                else if (key.Equals("EnablePlanetaryEclipses", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnablePlanetaryEclipses);
                else if (key.Equals("EnablePlanetLightingRealism", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnablePlanetLightingRealism);
                else if (key.Equals("PlanetNightAmbientFloor", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.PlanetNightAmbientFloor);
                else if (key.Equals("PlanetNightCoolTint", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.PlanetNightCoolTint);
                else if (key.Equals("PlanetOrbitalSunScale", StringComparison.OrdinalIgnoreCase)) ParseFloat(val, ref cfg.PlanetOrbitalSunScale);
                else if (key.Equals("EnableOrbitalAtmospherePolish", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableOrbitalAtmospherePolish);
                else if (key.Equals("EnableTiledSpotlights", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableTiledSpotlights);
                else if (key.Equals("MinTiledSpotlightsPerBucket", StringComparison.OrdinalIgnoreCase)) ParseInt(val, ref cfg.MinTiledSpotlightsPerBucket);
                else if (key.Equals("EnableActiveHorizonVram", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableActiveHorizonVram);
                else if (key.Equals("EnableVramBudgetGovernor", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableVramBudgetGovernor);
                else if (key.Equals("EnableVoxelMaterialCap255", StringComparison.OrdinalIgnoreCase)) ParseBool(val, ref cfg.EnableVoxelMaterialCap255);
                else if (key.Equals("ActiveHorizonMaxCmSlices", StringComparison.OrdinalIgnoreCase)) ParseInt(val, ref cfg.ActiveHorizonMaxCmSlices);
                else if (key.Equals("ActiveHorizonMaxNgSlices", StringComparison.OrdinalIgnoreCase)) ParseInt(val, ref cfg.ActiveHorizonMaxNgSlices);
                else if (key.Equals("ActiveHorizonMaxExtSlices", StringComparison.OrdinalIgnoreCase)) ParseInt(val, ref cfg.ActiveHorizonMaxExtSlices);
            }

            cfg.Clamp();
            return cfg;
        }

        public static string GetDefaultPath()
        {
            string userData = MyFileSystem.UserDataPath;
            if (string.IsNullOrEmpty(userData))
                userData = AppDomain.CurrentDomain.BaseDirectory; // offline tests ONLY
            return Path.Combine(userData, "RevRenderEngine", "RevRenderEngine.cfg");
        }

        public static RenderEngineConfig LoadOrDefault(string path, Action<string> log = null)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return Parse(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                if (log != null) log("Config load failed (" + ex.Message + "); using defaults.");
            }
            return CreateDefault();
        }

        public bool Save(string path, Action<string> log = null)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return false;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, Serialize(), Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                if (log != null) log("Config save failed: " + ex.Message);
                return false;
            }
        }

        static int ClampInt(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        static float ClampFloat(float v, float min, float max, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        static void ParseInt(string val, ref int target)
        {
            int parsed;
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                target = parsed;
        }

        static void ParseBool(string val, ref bool target)
        {
            bool parsed;
            if (bool.TryParse(val, out parsed)) target = parsed;
            else if (val == "1") target = true;
            else if (val == "0") target = false;
        }

        static void ParseFloat(string val, ref float target)
        {
            float parsed;
            if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                target = parsed;
        }

        static void ParseEnum<T>(string val, ref T target) where T : struct
        {
            T parsed;
            if (Enum.TryParse(val, true, out parsed))
                target = parsed;
        }
    }
}
