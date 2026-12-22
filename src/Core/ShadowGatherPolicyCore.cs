namespace Revale.RenderEngine
{
    public static class ShadowGatherPolicyCore
    {
        public static bool ShouldReplaceGatherArray(bool enabled, bool enableSscs, bool isMsaa, bool isStereo,
            bool isAnsel, int shadowGpuQuality, bool enableShadowBlur, int cascadesCount)
        {
            return enabled && enableSscs && !isMsaa && !isStereo && !isAnsel
                && shadowGpuQuality >= 2 && enableShadowBlur && cascadesCount >= 1 && cascadesCount <= 7;
        }
    }

    public struct SscsMetrics
    {
        public long FramesReplaced;
        public long PyramidReuses;
        public long SkippedQualityOrBlur;
        public string LastFault;
    }
}
