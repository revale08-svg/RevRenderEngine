using System;
using RevRenderBus;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Scoped pixel-shader patch expanding VoxelMaterials[MAX_VOXEL_MATERIALS] from vanilla 128 to 255 strictly on
    /// TriplanarSingle/Pixel.hlsl and TriplanarMulti/Pixel.hlsl (the ONLY two engine shaders referencing MAX_VOXEL_MATERIALS).
    /// Avoids intercepting Common.hlsli across 110 unrelated shaders and eliminates cold-compile overhead.
    /// 255 * 240 B = 61,200 B &lt; 65,536 B DX11 CB limit; matches SE 1.211 MyVoxelMaterialsConstantBuffer.MAX_ENTRIES = 256 (ID 255 is sentinel).
    /// </summary>
    public static class VoxelMaterialCapPatch
    {
        public const string PatchIdSingle = "RevRenderEngine.VoxelMaterialCap255.Single";
        public const string PatchIdMulti = "RevRenderEngine.VoxelMaterialCap255.Multi";
        public const string TargetSingleRelPath = "Geometry/Materials/TriplanarSingle/Pixel.hlsl";
        public const string TargetMultiRelPath = "Geometry/Materials/TriplanarMulti/Pixel.hlsl";
        public const string Marker = "REV_RENDER_ENGINE_VOXEL_MAT_CAP_255";
        const string Anchor = "TriplanarMaterialConstants VoxelMaterials[MAX_VOXEL_MATERIALS];";
        const string Replacement = "TriplanarMaterialConstants VoxelMaterials[255]; // REV_RENDER_ENGINE_VOXEL_MAT_CAP_255 (255*240B=61200B < 64KiB DX11 CB; matches MyVoxelMaterialsConstantBuffer[256])";
        static volatile bool _registered;

        public static bool IsRegistered { get { return _registered; } }
        public static void MarkUnregistered() { _registered = false; }

        /// <summary>Returns patched pixel shader source, returns source unchanged if already patched (idempotent), or null fail-closed if anchor missing.</summary>
        public static string PatchVoxelMaterialPixelSource(string source)
        {
            if (string.IsNullOrEmpty(source)) return null;
            if (source.IndexOf(Marker, StringComparison.Ordinal) >= 0) return source;
            int anchor = source.IndexOf(Anchor, StringComparison.Ordinal);
            if (anchor < 0 || source.IndexOf(Anchor, anchor + Anchor.Length, StringComparison.Ordinal) >= 0) return null;
            int lineStart = source.LastIndexOf('\n', anchor);
            for (int i = lineStart + 1; i < anchor; i++)
                if (source[i] != ' ' && source[i] != '\t' && source[i] != '\r') return null;
            return source.Substring(0, anchor) + Replacement + source.Substring(anchor + Anchor.Length);
        }

        public static bool Register(Action<string> log)
        {
            if (_registered) return true;
            try
            {
                if (RenderBus.RegisterGuardedShaderPatch(PatchIdSingle, RenderEngineSlotMap.BusOwner, 42,
                    ShaderStageFilter.Pixel, TargetSingleRelPath, (rel, src) => PatchVoxelMaterialPixelSource(src),
                    "de2a02674385c1d83e7eeb40de3b309489dbda37dfcc2a337976ebf2efb40d40"))
                {
                    RenderBus.RegisterGuardedShaderPatch(PatchIdMulti, RenderEngineSlotMap.BusOwner, 42,
                        ShaderStageFilter.Pixel, TargetMultiRelPath, (rel, src) => PatchVoxelMaterialPixelSource(src),
                        "a835f8a7cf4647921a221159df32068c1eb0b068a9382a59d9a28c6b0b117eb2");
                    _registered = true;
                    return true;
                }
                RenderBus.RegisterShaderPatch(
                    id: PatchIdSingle,
                    owner: RenderEngineSlotMap.BusOwner,
                    order: 42,
                    stages: ShaderStageFilter.Pixel,
                    targetRelPath: TargetSingleRelPath,
                    transform: (rel, src) => PatchVoxelMaterialPixelSource(src));
                RenderBus.RegisterShaderPatch(
                    id: PatchIdMulti,
                    owner: RenderEngineSlotMap.BusOwner,
                    order: 42,
                    stages: ShaderStageFilter.Pixel,
                    targetRelPath: TargetMultiRelPath,
                    transform: (rel, src) => PatchVoxelMaterialPixelSource(src));
                _registered = true;
                return true;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    try { log("VoxelMaterialCapPatch registration failed: " + ex.Message); } catch { }
                }
                return false;
            }
        }
    }
}
