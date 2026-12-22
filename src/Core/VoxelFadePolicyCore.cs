using System;

namespace Revale.RenderEngine
{
    public static class VoxelFadePolicyCore
    {
        public const int VanillaVoxelFadeMs = 1000;
        public const int TaauVoxelFadeMs = 450;
        public const int StandardVoxelFadeMs = 650;

        public static int ComputeTransitionMs(int vanillaMs, bool enabled, bool taauActive)
        {
            if (!enabled || vanillaMs <= 0) return vanillaMs;
            // Clamp our target, not vanilla: an existing sub-100 ms transition must not lengthen.
            int target = Math.Max(100, taauActive ? TaauVoxelFadeMs : StandardVoxelFadeMs);
            return Math.Min(vanillaMs, target);
        }
    }
}
