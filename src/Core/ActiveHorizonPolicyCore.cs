using System;
using System.Globalization;

namespace Revale.RenderEngine
{
    public enum VramPressureLevel { Nominal = 0, Tight = 1, Critical = 2 }

    public struct VramBudgetPlan
    {
        public ulong OsBudgetBytes, AllocatableBytes, RenderTargetBytes, GeneratedTextureBytes;
        public ulong MeshReserveBytes, PluginReserveBytes, VoxelPoolBytes, StreamingPoolBytes;
        public ulong RawKeenStreamingPoolBytes;
    }

    public struct VramGovernorDecision
    {
        public VramPressureLevel Level;
        public double LocalUsageRatio;
        public ulong TargetStreamingPoolBytes;
        public bool ShouldTrimDevice;
    }

    public struct ActiveHorizonSliceCaps
    {
        public int CmSlices, NgSlices, ExtSlices;
    }

    public struct VramTelemetrySnapshot
    {
        public bool DxgiQueryOk;
        public ulong LocalUsageBytes, LocalBudgetBytes, NonLocalUsageBytes, NonLocalBudgetBytes;
        public ulong VoxelPoolBytes, StreamingPoolBytes;
        public VramPressureLevel PressureLevel;
        public long BudgetOvercommitsFixed, StagingShrinks, StagingBytesReclaimed;
        public long VoxelHighArrayBytes, VoxelLowArrayBytes, FoliageArrayBytes, OtherArrayBytes;
        public int TotalFileArrays, LoadedTiles, StreamedTiles, TotalSwapsPerformed;
        public int CloudLayerCount, CloudPinnedCount, CloudUnpinnedCount;
        public int AtmosphereCount, AtmosphereResidentLuts;
        public long AtmosphereDrawsCulled;
        public int ActivePlanetCount, TotalPlanetCount, DeferredFoliageSpecs, ResidentFoliageArrays;
        public int DdsCanonicalDuplicatesCollapsed;
        public long DdsCanonicalEstimatedBytesSaved;
        public bool MaterialCapPatchRegistered;
    }

    /// <summary>Game-independent policy; byte floors deliberately retain Keen's minimum pools.</summary>
    public static class ActiveHorizonPolicyCore
    {
        public const int DefaultMaxCmSlices = 72;
        public const int DefaultMaxNgSlices = 72;
        public const int DefaultMaxExtSlices = 40;
        public const int MinCapSlices = 32;
        public const int MaxCapSlices = 256;
        public const float DefaultVoxelHorizonRadiusMult = 3.5f;
        public const double DefaultVoxelHorizonMinAltitudeM = 120000.0;
        public const float DefaultCloudPinEnterMult = 10.0f;
        public const float DefaultCloudPinExitMult = 12.0f;
        public const float DefaultClipmapHibernateMult = 4.0f;
        public const double DefaultClipmapHibernateMoveThresholdM = 1000.0;
        public const int DefaultClipmapHibernateFrameInterval = 60;
        public const ulong DefaultPluginReserveBytes = 384UL * 1024UL * 1024UL;
        public const int DefaultStagingShrinkMinBytes = 32 * 1024 * 1024;
        public const int DefaultStagingShrinkTargetBytes = 16 * 1024 * 1024;
        public const double DefaultStagingIdleSeconds = 30.0;
        const ulong MiB = 1024UL * 1024UL;

        public static VramBudgetPlan ComputeSafeMemoryBudgets(ulong osBudgetBytes, ulong totalPhysicalRamBytes,
            int backBufferWidth, int backBufferHeight, bool isNonArcIntel, ulong pluginReserveBytes, ulong activeVoxelCapBytes)
        {
            ulong allocatable = FloorBytes(osBudgetBytes * 0.9);
            if (isNonArcIntel) allocatable /= 2;
            ulong generated = Math.Min(totalPhysicalRamBytes / 32, allocatable / 8);
            double pixels = (double)Math.Max(0, backBufferWidth) * Math.Max(0, backBufferHeight);
            ulong rt = FloorBytes((167772160.0 + 95.0 * pixels) * 1.25);
            ulong mesh = Math.Min(1610612736UL, FloorBytes(allocatable * 0.15));
            ulong rem = SubtractOrZero(SubtractOrZero(SubtractOrZero(SubtractOrZero(allocatable, rt), generated), mesh), pluginReserveBytes);
            ulong voxel = Math.Min(FloorBytes(rem * 0.4), totalPhysicalRamBytes / 10);
            if (activeVoxelCapBytes > 0) voxel = Math.Min(voxel, activeVoxelCapBytes);
            voxel = Math.Max(256UL * MiB, voxel);
            // The reported live Bin64 variant used raw OS budget and omitted generated/plugin reserves.
            ulong rawRem = SubtractOrZero(SubtractOrZero(osBudgetBytes, rt), mesh);
            ulong rawVoxel = Math.Min(FloorBytes(rawRem * 0.4), totalPhysicalRamBytes / 10);
            return new VramBudgetPlan
            {
                OsBudgetBytes = osBudgetBytes, AllocatableBytes = allocatable,
                RenderTargetBytes = rt, GeneratedTextureBytes = generated,
                MeshReserveBytes = mesh, PluginReserveBytes = pluginReserveBytes,
                VoxelPoolBytes = voxel,
                StreamingPoolBytes = Math.Max(512UL * MiB, Math.Min(SubtractOrZero(rem, voxel), totalPhysicalRamBytes / 2)),
                RawKeenStreamingPoolBytes = Math.Max(512UL * MiB, Math.Min(SubtractOrZero(rawRem, rawVoxel), totalPhysicalRamBytes / 2))
            };
        }

        public static ActiveHorizonSliceCaps ApplyActiveHorizonSliceCaps(int keenCm, int keenNg, int keenExt,
            int maxCm, int maxNg, int maxExt, bool enabled)
        {
            return new ActiveHorizonSliceCaps
            {
                CmSlices = ApplyCap(keenCm, maxCm, enabled),
                NgSlices = ApplyCap(keenNg, maxNg, enabled),
                ExtSlices = ApplyCap(keenExt, maxExt, enabled)
            };
        }

        static int ClampCap(int cap) { return Math.Max(MinCapSlices, Math.Min(MaxCapSlices, cap)); }
        static int ApplyCap(int keen, int cap, bool enabled) { return Math.Max(1, enabled ? Math.Min(keen, ClampCap(cap)) : keen); }
        static ulong SubtractOrZero(ulong value, ulong reserve) { return value > reserve ? value - reserve : 0UL; }
        static ulong FloorBytes(double bytes) { return bytes >= ulong.MaxValue ? ulong.MaxValue : bytes > 0 ? (ulong)bytes : 0UL; }

        public static ulong EstimateVoxelPoolCapBytes(int maxCm, int maxNg, int maxExt, int voxelTextureQuality)
        {
            // MyTextureArrayStreamingBudget.GetAvailableVoxelMaterialSlices fixed low-array allowance.
            ulong slice = voxelTextureQuality == 0 ? 349526UL : voxelTextureQuality == 1 ? 1398102UL : 5592406UL;
            ulong fixedBytes = voxelTextureQuality == 0 ? 15345664UL : voxelTextureQuality == 1 ? 61702144UL : 240098304UL;
            ulong bytes = (ulong)(ClampCap(maxCm) + ClampCap(maxNg) + ClampCap(maxExt)) * slice + fixedBytes;
            return bytes + (bytes + 9UL) / 10UL;
        }

        public static bool IsWithinVoxelActiveHorizon(double distanceFromCenterM, double planetRadiusM, float radiusMult, double minAltitudeM)
        {
            return planetRadiusM <= 0 || distanceFromCenterM <= Math.Max(planetRadiusM * radiusMult, planetRadiusM + minAltitudeM);
        }

        public static bool ShouldPinCloudLayer(bool currentlyPinned, double distanceFromCenterM, double layerRadiusM)
        {
            if (layerRadiusM <= 0.0) return true;
            double mult = currentlyPinned ? DefaultCloudPinExitMult : DefaultCloudPinEnterMult;
            return distanceFromCenterM <= layerRadiusM * mult;
        }

        public static bool ShouldCullAtmosphereDraw(double distanceFromCenterM, double atmosphereRadiusM, double forwardDot, bool isInsideAtmosphere)
        {
            if (isInsideAtmosphere || distanceFromCenterM <= atmosphereRadiusM * 3.0) return false;
            return forwardDot < -atmosphereRadiusM * 1.15 || atmosphereRadiusM / Math.Max(1.0, distanceFromCenterM) < 0.0008;
        }

        public static bool ShouldHibernateFarClipmap(double distanceFromCenterM, double planetRadiusM, double cameraMoveSinceLastUpdateM, int framesSinceLastUpdate)
        {
            return planetRadiusM > 0 && distanceFromCenterM > planetRadiusM * DefaultClipmapHibernateMult
                && cameraMoveSinceLastUpdateM < DefaultClipmapHibernateMoveThresholdM
                && framesSinceLastUpdate < DefaultClipmapHibernateFrameInterval;
        }

        public static VramGovernorDecision EvaluateDxgiPressure(VramPressureLevel previousLevel, ulong localUsage,
            ulong localBudget, ulong nonLocalUsage, ulong baselineStreamingPool, ulong currentStreamingPool,
            bool nonLocalSpillSensitive = true)
        {
            double ratio = localBudget == 0 ? 0.0 : (double)localUsage / localBudget;
            bool spillCritical = nonLocalSpillSensitive && nonLocalUsage >= 256UL * MiB;
            bool spillHold = nonLocalSpillSensitive && nonLocalUsage >= 128UL * MiB;
            VramPressureLevel level;
            if (ratio >= 0.90 || spillCritical
                || (previousLevel == VramPressureLevel.Critical && (ratio >= 0.84 || spillHold)))
                level = VramPressureLevel.Critical;
            else if (ratio >= 0.82 || (previousLevel != VramPressureLevel.Nominal && ratio >= 0.75))
                level = VramPressureLevel.Tight;
            else level = VramPressureLevel.Nominal;

            ulong floor = Math.Min(baselineStreamingPool, 512UL * MiB);
            ulong target;
            if (level == VramPressureLevel.Critical) target = Math.Max(floor, FloorBytes(baselineStreamingPool * 0.45));
            else if (level == VramPressureLevel.Tight) target = Math.Max(floor, FloorBytes(baselineStreamingPool * 0.72));
            else if (currentStreamingPool >= baselineStreamingPool) target = baselineStreamingPool;
            else
            {
                ulong gap = baselineStreamingPool - currentStreamingPool;
                target = currentStreamingPool + Math.Min(gap, Math.Max(64UL * MiB, gap / 8));
            }
            return new VramGovernorDecision { Level = level, LocalUsageRatio = ratio, TargetStreamingPoolBytes = target,
                ShouldTrimDevice = level == VramPressureLevel.Critical };
        }

        public static string FormatVramReport(VramTelemetrySnapshot s)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "VRAM DXGI={0} {1}/{2} MiB nonlocal={3}/{4} MiB pressure={5} | pools voxel={6} streaming={7} MiB fixes={8} | arrays={9} high/low/foliage/other={10}/{11}/{12}/{13} MiB | tiles={14}/{15} swaps={16} | staging shrinks={17} reclaimed={18} MiB | clouds={19} pinned={20} unpinned={21} | atmospheres={22} LUTs={23} culled={24} | planets={25}/{26} foliage deferred={27} resident={28} | DDS duplicates={29} saved={30} MiB | material255={31}",
                s.DxgiQueryOk ? "ok" : "unavailable", s.LocalUsageBytes / MiB, s.LocalBudgetBytes / MiB,
                s.NonLocalUsageBytes / MiB, s.NonLocalBudgetBytes / MiB, s.PressureLevel,
                s.VoxelPoolBytes / MiB, s.StreamingPoolBytes / MiB, s.BudgetOvercommitsFixed,
                s.TotalFileArrays, s.VoxelHighArrayBytes / (long)MiB, s.VoxelLowArrayBytes / (long)MiB,
                s.FoliageArrayBytes / (long)MiB, s.OtherArrayBytes / (long)MiB, s.LoadedTiles, s.StreamedTiles,
                s.TotalSwapsPerformed, s.StagingShrinks, s.StagingBytesReclaimed / (long)MiB,
                s.CloudLayerCount, s.CloudPinnedCount, s.CloudUnpinnedCount, s.AtmosphereCount,
                s.AtmosphereResidentLuts, s.AtmosphereDrawsCulled, s.ActivePlanetCount, s.TotalPlanetCount,
                s.DeferredFoliageSpecs, s.ResidentFoliageArrays, s.DdsCanonicalDuplicatesCollapsed,
                s.DdsCanonicalEstimatedBytesSaved / (long)MiB, s.MaterialCapPatchRegistered ? "registered" : "off");
        }
    }
}
