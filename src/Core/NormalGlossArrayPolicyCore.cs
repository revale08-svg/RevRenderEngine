using SharpDX.Direct3D11;
using SharpDX.DXGI;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Pure DXGI format normalization and same-typeless-group copy compatibility policy for Keen's
    /// MyFileArrayTexture NORMALMAP_GLOSS sRGB poisoning fix (SE 1.211).
    /// Zero game-assembly reflection dependencies so it runs cleanly in both live SE and offline tests.
    /// </summary>
    public static class NormalGlossArrayPolicyCore
    {
        /// <summary>Numeric value of VRage.Render11.Resources.MyFileTextureEnum.NORMALMAP_GLOSS.</summary>
        public const int NormalMapGlossTypeValue = 2;

        /// <summary>
        /// Converts the 7 DXGI sRGB UNorm formats supported by VRage.Render11 to their exact linear UNorm twins
        /// within the same DXGI typeless family. All other formats pass through unchanged.
        /// Mirrors VRage.Render11.Resources.MyResourceUtils.MakeLinear.
        /// </summary>
        public static Format MakeLinear(Format format)
        {
            switch (format)
            {
                case Format.R8G8B8A8_UNorm_SRgb: return Format.R8G8B8A8_UNorm;
                case Format.B8G8R8A8_UNorm_SRgb: return Format.B8G8R8A8_UNorm;
                case Format.B8G8R8X8_UNorm_SRgb: return Format.B8G8R8X8_UNorm;
                case Format.BC1_UNorm_SRgb: return Format.BC1_UNorm;
                case Format.BC2_UNorm_SRgb: return Format.BC2_UNorm;
                case Format.BC3_UNorm_SRgb: return Format.BC3_UNorm;
                case Format.BC7_UNorm_SRgb: return Format.BC7_UNorm;
                default: return format;
            }
        }

        /// <summary>
        /// Converts the 7 DXGI linear UNorm formats supported by VRage.Render11 to their sRGB twins.
        /// All other formats pass through unchanged.
        /// Mirrors VRage.Render11.Resources.MyResourceUtils.MakeSrgb.
        /// </summary>
        public static Format MakeSrgb(Format format)
        {
            switch (format)
            {
                case Format.R8G8B8A8_UNorm: return Format.R8G8B8A8_UNorm_SRgb;
                case Format.B8G8R8A8_UNorm: return Format.B8G8R8A8_UNorm_SRgb;
                case Format.B8G8R8X8_UNorm: return Format.B8G8R8X8_UNorm_SRgb;
                case Format.BC1_UNorm: return Format.BC1_UNorm_SRgb;
                case Format.BC2_UNorm: return Format.BC2_UNorm_SRgb;
                case Format.BC3_UNorm: return Format.BC3_UNorm_SRgb;
                case Format.BC7_UNorm: return Format.BC7_UNorm_SRgb;
                default: return format;
            }
        }

        /// <summary>
        /// Normalizes the resolved file-array format by texture semantic:
        /// NORMALMAP_GLOSS arrays are forced linear (preventing a single mis-authored BC7_UNorm_SRgb mod _ng.dds
        /// from poisoning all 140+ linear vanilla/mod voxel normal slices); all other arrays follow Keen's MakeSrgb.
        /// </summary>
        public static Format NormalizeArrayFormat(int textureType, Format format, out bool normalizedNormalGloss)
        {
            if (textureType == NormalMapGlossTypeValue)
            {
                Format linear = MakeLinear(format);
                normalizedNormalGloss = linear != format;
                return linear;
            }

            normalizedNormalGloss = false;
            return MakeSrgb(format);
        }

        /// <summary>
        /// True when two distinct DXGI formats are exact linear/sRGB twins in the same typeless group
        /// (legal, byte-exact D3D11 CopySubresourceRegion source/destination pair).
        /// </summary>
        public static bool IsSameTypelessSrgbPair(Format a, Format b)
        {
            if (a == Format.Unknown || b == Format.Unknown || a == b)
                return false;
            return MakeLinear(a) == MakeLinear(b);
        }

        /// <summary>
        /// Checks whether a slice Texture2D can be bitwise-copied into a file array Texture2DArray via
        /// ID3D11DeviceContext::CopySubresourceRegion. Dimensions and mip counts must match strictly;
        /// format must match either identically or as an exact linear/sRGB pair within the same DXGI typeless family.
        /// </summary>
        public static bool IsArraySliceCompatible(
            Texture2DDescription arrayDesc,
            Texture2DDescription sliceDesc,
            out bool usedSameFamilyBridge)
        {
            usedSameFamilyBridge = false;
            if (arrayDesc.Width != sliceDesc.Width
                || arrayDesc.Height != sliceDesc.Height
                || arrayDesc.MipLevels != sliceDesc.MipLevels)
            {
                return false;
            }

            if (arrayDesc.Format == sliceDesc.Format)
                return true;

            if (IsSameTypelessSrgbPair(arrayDesc.Format, sliceDesc.Format))
            {
                usedSameFamilyBridge = true;
                return true;
            }

            return false;
        }
    }
}
