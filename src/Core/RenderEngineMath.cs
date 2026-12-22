using System;
using VRageMath;

namespace Revale.RenderEngine
{
    public struct XeGtaoQualityParams
    {
        public uint SliceCount;
        public uint StepsPerSlice;
        public float RadiusPixelsCap;
    }

    public struct Cmaa2QualityParams
    {
        public uint MaxSearchSteps;
        public float LocalContrastAdapt;
    }

    public struct EnvProbeQualityParams
    {
        public uint SampleCount;
    }

    public struct SscsQualityParams
    {
        public uint Steps;
        public float RangeMultiplier;
    }

    public struct SsgiQualityParams
    {
        public uint SliceCount;
        public uint StepsPerSlice;
        public float RadiusPixelsCap;
    }

    public struct SsrQualityParams
    {
        public uint MaxSteps;
        public uint BinarySteps;
        public float MaxDistanceMultiplier;
    }

    /// <summary>
    /// Pure C# math helpers shared by live rendering passes and offline unit/WARP tests.
    /// Zero DX11 or VRage.Render11 dependencies.
    /// </summary>
    public static class RenderEngineMath
    {
        public const float SkyLinearDepth = 65000.0f;
        public const float MaxLinearDepth = 60000.0f;
        public const float MinNativeDepth = 1e-11f;

        /// <summary>
        /// Exact linear depth matching SE 1.211 Math.hlsli linearize_depth(depth, proj33, proj43)
        /// for VRage's right-handed complementary infinite perspective matrix (M33=0, M43=nearPlane).
        /// </summary>
        public static float LinearizeDepth(float nativeDepth, float proj33, float proj43)
        {
            if (nativeDepth <= MinNativeDepth)
                return SkyLinearDepth;

            float denom = nativeDepth + proj33;
            if (Math.Abs(denom) < 1e-12f)
                return SkyLinearDepth;

            float z = Math.Abs(proj43) / Math.Abs(denom);
            if (float.IsNaN(z) || float.IsInfinity(z) || z > MaxLinearDepth)
                return SkyLinearDepth;
            return z;
        }

        /// <summary>
        /// Computes dispatch threadgroup count ceil(dim / groupSize).
        /// </summary>
        public static int DispatchGroups(int dim, int groupSize)
        {
            if (dim <= 0) return 0;
            return (dim + groupSize - 1) / groupSize;
        }

        /// <summary>
        /// Encodes a unit 3D vector into [0, 1]^2 using octahedral mapping (Cigolle et al. 2014).
        /// Matches PackOctahedral in XeGtao.hlsl / BentNormalLightDir.hlsli bit-for-bit.
        /// </summary>
        public static Vector2 PackOctahedral(Vector3 n)
        {
            float len = n.Length();
            if (len < 1e-6f)
                return new Vector2(0.5f, 0.5f);
            n /= len;

            float l1 = Math.Abs(n.X) + Math.Abs(n.Y) + Math.Abs(n.Z);
            float ox = n.X / l1;
            float oy = n.Y / l1;

            if (n.Z < 0.0f)
            {
                float oldX = ox;
                float oldY = oy;
                ox = (1.0f - Math.Abs(oldY)) * (oldX >= 0.0f ? 1.0f : -1.0f);
                oy = (1.0f - Math.Abs(oldX)) * (oldY >= 0.0f ? 1.0f : -1.0f);
            }

            return new Vector2(ox * 0.5f + 0.5f, oy * 0.5f + 0.5f);
        }

        /// <summary>
        /// Decodes an octahedral [0, 1]^2 pair back to a unit 3D vector.
        /// </summary>
        public static Vector3 UnpackOctahedral(Vector2 enc)
        {
            float fx = enc.X * 2.0f - 1.0f;
            float fy = enc.Y * 2.0f - 1.0f;
            float fz = 1.0f - Math.Abs(fx) - Math.Abs(fy);

            if (fz < 0.0f)
            {
                float oldX = fx;
                float oldY = fy;
                fx = (1.0f - Math.Abs(oldY)) * (oldX >= 0.0f ? 1.0f : -1.0f);
                fy = (1.0f - Math.Abs(oldX)) * (oldY >= 0.0f ? 1.0f : -1.0f);
            }

            var v = new Vector3(fx, fy, fz);
            float len = v.Length();
            return len > 1e-6f ? (v / len) : Vector3.UnitZ;
        }

        /// <summary>
        /// Jimenez et al. (2016) multi-bounce colored ambient occlusion approximation.
        /// </summary>
        public static Vector3 GtaoMultiBounce(float visibility, Vector3 albedo)
        {
            float v = MathHelper.Clamp(visibility, 0.0f, 1.0f);
            Vector3 a = 2.0404f * albedo - new Vector3(0.3324f);
            Vector3 b = -4.7951f * albedo + new Vector3(0.6417f);
            Vector3 c = 2.7552f * albedo + new Vector3(0.6903f);
            return Vector3.Clamp(v * (v * (v * a + b) + c), Vector3.Zero, Vector3.One);
        }

        /// <summary>
        /// Lagarde / Frostbite (2014) Eq. 66 specular micro-occlusion from NdotV, diffuse AO, and linear roughness (GGX alpha = r^2).
        /// </summary>
        public static float ComputeSpecularOcclusion(float ndotv, float ao, float linearRoughness)
        {
            float nv = MathHelper.Clamp(ndotv, 0.0f, 1.0f);
            float v = MathHelper.Clamp(ao, 0.0f, 1.0f);
            float r = MathHelper.Clamp(linearRoughness, 0.02f, 1.0f);
            float alpha = r * r;
            float exp = (float)Math.Pow(2.0, -16.0 * alpha - 1.0);
            float occ = (float)Math.Pow(Math.Max(nv + v, 0.0f), exp) - 1.0f + v;
            return MathHelper.Clamp(occ, 0.0f, 1.0f);
        }

        /// <summary>
        /// Matches SE 1.211 Lighting/Utils.hlsli remap_gloss(g) = (1 - g)^2.
        /// </summary>
        public static float RemapGlossToAlpha(float gloss)
        {
            float r = 1.0f - MathHelper.Clamp(gloss, 0.0f, 1.0f);
            return Math.Max(r * r, 0.002f);
        }

        public static XeGtaoQualityParams GetXeGtaoParams(RenderQualityPreset quality)
        {
            switch (quality)
            {
                case RenderQualityPreset.Low:
                    return new XeGtaoQualityParams { SliceCount = 2, StepsPerSlice = 2, RadiusPixelsCap = 96.0f };
                case RenderQualityPreset.High:
                    return new XeGtaoQualityParams { SliceCount = 4, StepsPerSlice = 3, RadiusPixelsCap = 192.0f };
                default:
                    return new XeGtaoQualityParams { SliceCount = 3, StepsPerSlice = 3, RadiusPixelsCap = 144.0f };
            }
        }

        public static Cmaa2QualityParams GetCmaa2Params(RenderQualityPreset quality)
        {
            switch (quality)
            {
                case RenderQualityPreset.Low:
                    return new Cmaa2QualityParams { MaxSearchSteps = 12, LocalContrastAdapt = 0.16f };
                case RenderQualityPreset.High:
                    return new Cmaa2QualityParams { MaxSearchSteps = 32, LocalContrastAdapt = 0.10f };
                default:
                    return new Cmaa2QualityParams { MaxSearchSteps = 20, LocalContrastAdapt = 0.12f };
            }
        }

        public static EnvProbeQualityParams GetEnvProbeParams(RenderQualityPreset quality)
        {
            switch (quality)
            {
                case RenderQualityPreset.Low:
                    return new EnvProbeQualityParams { SampleCount = 32 };
                default:
                    return new EnvProbeQualityParams { SampleCount = 64 };
            }
        }

        public static SscsQualityParams GetSscsParams(RenderQualityPreset quality)
        {
            switch (quality)
            {
                case RenderQualityPreset.Low:
                    return new SscsQualityParams { Steps = 4, RangeMultiplier = 0.50f };
                case RenderQualityPreset.High:
                    return new SscsQualityParams { Steps = 6, RangeMultiplier = 0.75f };
                default:
                    return new SscsQualityParams { Steps = 6, RangeMultiplier = 0.65f };
            }
        }

        public static int ComputeHalfRes(int full)
        {
            return full <= 0 ? 0 : (full + 1) >> 1;
        }

        public static SsgiQualityParams GetSsgiParams(RenderQualityPreset quality)
        {
            switch (quality)
            {
                case RenderQualityPreset.Low:
                    return new SsgiQualityParams { SliceCount = 2, StepsPerSlice = 4, RadiusPixelsCap = 72.0f };
                case RenderQualityPreset.High:
                    return new SsgiQualityParams { SliceCount = 4, StepsPerSlice = 6, RadiusPixelsCap = 144.0f };
                default:
                    return new SsgiQualityParams { SliceCount = 3, StepsPerSlice = 5, RadiusPixelsCap = 104.0f };
            }
        }

        public static SsrQualityParams GetSsrParams(RenderQualityPreset quality)
        {
            switch (quality)
            {
                case RenderQualityPreset.Low:
                    return new SsrQualityParams { MaxSteps = 16, BinarySteps = 2, MaxDistanceMultiplier = 0.65f };
                case RenderQualityPreset.High:
                    return new SsrQualityParams { MaxSteps = 32, BinarySteps = 4, MaxDistanceMultiplier = 1.00f };
                default:
                    return new SsrQualityParams { MaxSteps = 24, BinarySteps = 3, MaxDistanceMultiplier = 0.85f };
            }
        }

        /// <summary>
        /// 32-bit SSILVB angular sector bitmask over the hemisphere [normalAngle - pi/2, normalAngle + pi/2].
        /// Clamps [thetaLow, thetaHigh] to that interval, maps the normalized [0, 1] span onto 32 sectors [a, b],
        /// and returns a contiguous mask without C# uint shift wrap (width 0 / width &gt;= 32 special-cased).
        /// </summary>
        public static uint ComputeSsilvbSectorMask(float thetaLow, float thetaHigh, float normalAngle)
        {
            const float HalfPi = (float)(Math.PI * 0.5);
            const float Pi = (float)Math.PI;
            float hemLow = normalAngle - HalfPi;
            float hemHigh = normalAngle + HalfPi;

            float lo = thetaLow < hemLow ? hemLow : thetaLow;
            float hi = thetaHigh > hemHigh ? hemHigh : thetaHigh;
            if (!(hi > lo))
                return 0u;

            float t0 = (lo - hemLow) / Pi;
            float t1 = (hi - hemLow) / Pi;
            if (t0 < 0.0f) t0 = 0.0f;
            else if (t0 > 1.0f) t0 = 1.0f;
            if (t1 < 0.0f) t1 = 0.0f;
            else if (t1 > 1.0f) t1 = 1.0f;

            int a = (int)Math.Floor(t0 * 32.0);
            int b = (int)Math.Ceiling(t1 * 32.0);
            if (a < 0) a = 0;
            if (b > 32) b = 32;
            int width = b - a;
            if (width <= 0)
                return 0u;
            if (width >= 32)
                return 0xFFFFFFFFu;
            return ((1u << width) - 1u) << a;
        }

        /// <summary>Exact 32-bit population count for SSILVB visibility accumulation tests.</summary>
        public static int CountBits32(uint v)
        {
            v = v - ((v >> 1) & 0x55555555u);
            v = (v & 0x33333333u) + ((v >> 2) & 0x33333333u);
            v = (v + (v >> 4)) & 0x0F0F0F0Fu;
            return (int)((v * 0x01010101u) >> 24);
        }

        /// <summary>
        /// Lagarde roughness-aware Schlick Fresnel: F0 + (max(gloss, F0) - F0) * (1 - NdotV)^5.
        /// </summary>
        public static Vector3 EvaluateSchlickFresnelRoughness(float ndotv, Vector3 f0, float gloss)
        {
            float nv = MathHelper.Clamp(ndotv, 0.0f, 1.0f);
            float g = MathHelper.Clamp(gloss, 0.0f, 1.0f);
            float om = 1.0f - nv;
            float om2 = om * om;
            float om5 = om2 * om2 * om;
            Vector3 maxF = Vector3.Max(new Vector3(g), f0);
            return f0 + (maxF - f0) * om5;
        }

        /// <summary>
        /// Radical inverse in base b for Halton (2, 3) low-discrepancy sub-pixel jitter.
        /// </summary>
        public static float Halton(uint index, uint baseVal)
        {
            if (baseVal < 2u) return 0f;
            float f = 1f;
            float r = 0f;
            uint i = index;
            while (i > 0u)
            {
                f /= baseVal;
                r += f * (i % baseVal);
                i /= baseVal;
            }
            return r;
        }

        /// <summary>
        /// Recommended TAAU Halton sequence length: ceil(8 / scale^2), clamped to [8, 16].
        /// Matches AMD FSR / Unreal TAAU upscaling phase coverage rule.
        /// </summary>
        public static uint ComputeTaauJitterPeriod(int scalePct)
        {
            int clamped = scalePct < 75 ? 75 : (scalePct > 100 ? 100 : scalePct);
            double s = clamped / 100.0;
            int period = (int)Math.Ceiling(8.0 / (s * s));
            if (period < 8) period = 8;
            if (period > 16) period = 16;
            return (uint)period;
        }

        /// <summary>
        /// Centered Halton (2, 3) sub-pixel jitter in internal pixel space [-0.5, +0.5).
        /// Uses 1-based Halton index so frame 0 is non-zero and well distributed.
        /// </summary>
        public static Vector2 ComputeHalton23JitterPixels(uint frameIndex, int scalePct)
        {
            uint period = ComputeTaauJitterPeriod(scalePct);
            uint sampleIdx = (frameIndex % period) + 1u;
            float jx = Halton(sampleIdx, 2u) - 0.5f;
            float jy = Halton(sampleIdx, 3u) - 0.5f;
            return new Vector2(jx, jy);
        }

        /// <summary>
        /// Converts sub-pixel jitter (+x right, +y down in internal pixels) into SE 1.211 projection matrix
        /// M31/M32 offsets. Verified against Frame.hlsli compute_screen_ray and VRage Matrix.CreatePerspectiveFovRhInfiniteComplementary:
        /// ndc.x = x*M11/(-z) - M31 => shifting screen +jx px (+2*jx/W in NDC) sets M31 = -2*jx/W;
        /// ndc.y = y*M22/(-z) - M32 => shifting screen +jy px (-2*jy/H in NDC) sets M32 = +2*jy/H.
        /// </summary>
        public static Vector2 ComputeProjectionJitterNdc(Vector2 jitterPx, int internalWidth, int internalHeight)
        {
            if (internalWidth <= 0 || internalHeight <= 0)
                return Vector2.Zero;
            float m31 = (-2.0f * jitterPx.X) / internalWidth;
            float m32 = (2.0f * jitterPx.Y) / internalHeight;
            return new Vector2(m31, m32);
        }

        /// <summary>
        /// Relative texture mip LOD bias for internal upscaling: log2(internalScale).
        /// Returns 0 at 100% scale, ~-0.234 at 85%, ~-0.322 at 80%, ~-0.415 at 75%.
        /// </summary>
        public static float ComputeTaauMipLodBias(int scalePct)
        {
            if (scalePct >= 100) return 0f;
            int clamped = scalePct < 75 ? 75 : scalePct;
            return (float)(Math.Log(clamped / 100.0) / Math.Log(2.0));
        }

        /// <summary>
        /// Computes even-aligned internal scene resolution from native swap-chain dimensions.
        /// Guarantees >= 320x180 and <= native dimensions; returns exact native at 100%.
        /// </summary>
        public static Vector2I ComputeInternalResolution(int nativeWidth, int nativeHeight, int scalePct)
        {
            if (nativeWidth <= 0 || nativeHeight <= 0)
                return new Vector2I(Math.Max(nativeWidth, 0), Math.Max(nativeHeight, 0));
            if (scalePct >= 100)
                return new Vector2I(nativeWidth, nativeHeight);

            int clamped = scalePct < 75 ? 75 : scalePct;
            int w = (int)Math.Round(nativeWidth * (clamped / 100.0));
            int h = (int)Math.Round(nativeHeight * (clamped / 100.0));
            w = (w + 1) & ~1;
            h = (h + 1) & ~1;
            int minW = Math.Min(320, nativeWidth);
            int minH = Math.Min(180, nativeHeight);
            if (w < minW) w = minW;
            if (h < minH) h = minH;
            if (w > nativeWidth) w = nativeWidth;
            if (h > nativeHeight) h = nativeHeight;
            return new Vector2I(w, h);
        }
    }
}
