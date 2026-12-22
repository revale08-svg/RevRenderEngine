using TilingSetup = VRage.MyRenderVoxelMaterialData.TilingSetup;

namespace Revale.RenderEngine
{
    public struct TerrainDetailScope
    {
        TilingSetup _simple;
        TilingSetup _standard;

        public static bool TryEnter(ref TilingSetup simple, ref TilingSetup standard, out TerrainDetailScope original)
        {
            original = new TerrainDetailScope { _simple = simple, _standard = standard };
            bool tuned = TerrainDetailPolicyCore.TrySmooth(ref simple);
            return TerrainDetailPolicyCore.TrySmooth(ref standard) || tuned;
        }

        public void Restore(out TilingSetup simple, out TilingSetup standard)
        {
            simple = _simple;
            standard = _standard;
        }
    }

    public static class TerrainDetailPolicyCore
    {
        /// <summary>
        /// Value written to TilingSetup._padding1 (GPU b6, otherwise unused in SE 1.211). TriplanarDetailPatch enables
        /// Route 5B shader paths when it is greater than 0.5; vanilla authors 0.
        /// </summary>
        public const float Route5BEnabledFlag = 1.0f;

        /// <summary>
        /// Route 5B is shader-side: authored distances and scales are never modified, only the _padding1 gate flips.
        /// Returns false when the gate is already set.
        /// </summary>
        public static bool TrySmooth(ref TilingSetup setup)
        {
            if (setup._padding1 == Route5BEnabledFlag) return false;
            setup._padding1 = Route5BEnabledFlag;
            return true;
        }
    }
}
