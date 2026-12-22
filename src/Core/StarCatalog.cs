using System;
using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>16-byte immutable star record uploaded as StructuredBuffer&lt;StarGpu&gt; (Starfield.hlsl, VS t103).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StarGpu
    {
        public uint DirOct;        // octahedral direction in skybox-cube space, two 16-bit UNORM
        public uint FluxMag;       // half2: low = linear flux (10^(-0.4 m)), high = apparent magnitude
        public uint ColorPacked;   // R11G11B10 UNORM, channel = value / ColorScale (linear sRGB, Y = 1)
        public uint Seed;          // low 8 bits = Planck LUT index, rest = per-star hash (faint-star density culling)
    }

    /// <summary>Orthonormal galactic frame in skybox-cube space; shared by the star catalogue and SkyboxBakeCS.hlsl.</summary>
    public static class GalacticFrame
    {
        public static readonly Vector3 Pole;     // galactic north pole
        public static readonly Vector3 Center;   // direction of the galactic centre (l = 0, b = 0)
        public static readonly Vector3 Anti;     // l = +90 deg
        public static readonly Vector3 EclipticPole;

        static GalacticFrame()
        {
            Pole = Vector3.Normalize(new Vector3(0.31f, 0.83f, -0.46f));
            Vector3 c = new Vector3(0.64f, -0.18f, 0.75f);
            c -= Pole * Vector3.Dot(c, Pole);
            Center = Vector3.Normalize(c);
            Anti = Vector3.Cross(Pole, Center);
            EclipticPole = Vector3.Normalize(Pole * 0.5f + Anti * 0.2f + Center * -0.84f);
        }
    }

    /// <summary>
    /// Deterministic hero-star catalogue (36000 stars, m_V -1.5..7.8; 58% Milky Way, 6% named clusters, 36% isotropic) plus a 64-entry blackbody colour LUT
    /// (2,500..40,000 K, linear sRGB, Y = 1). Pure, allocation only at build time, no negative pow (PUL-61).
    /// </summary>
    public static class StarCatalog
    {
        public const int StarCount = 36000;
        public const int LutSize = 64;
        public const float MinTempK = 2500.0f;
        public const float MaxTempK = 40000.0f;
        public const float MinMagnitude = -1.5f;
        public const float MaxMagnitude = 7.8f;
        public const float ColorScale = 4.0f;
        const uint CatalogSeed = 0x5EED1E55u;

        static float[] _lut;
        static StarGpu[] _stars;
        static readonly object Sync = new object();

        /// <summary>64 x (r, g, b) normalised to Y = 1, all channels &gt;= 0.</summary>
        public static float[] GetPlanckLut()
        {
            lock (Sync)
            {
                if (_lut == null) _lut = BuildPlanckLut();
                return _lut;
            }
        }

        public static StarGpu[] GetStars()
        {
            lock (Sync)
            {
                if (_stars == null) _stars = Build();
                return _stars;
            }
        }

        public static float TemperatureForLutIndex(int index)
        {
            float t = Math.Max(0, Math.Min(LutSize - 1, index)) / (float)(LutSize - 1);
            return (float)Math.Exp(Math.Log(MinTempK) + t * (Math.Log(MaxTempK) - Math.Log(MinTempK)));
        }

        public static float[] BuildPlanckLut()
        {
            var lut = new float[LutSize * 3];
            for (int i = 0; i < LutSize; i++)
            {
                double r, g, b;
                BlackbodyLinearSrgb(TemperatureForLutIndex(i), out r, out g, out b);
                lut[i * 3] = (float)r;
                lut[i * 3 + 1] = (float)g;
                lut[i * 3 + 2] = (float)b;
            }
            return lut;
        }

        // Wyman, Sloan & Shirley (2013) multi-lobe fit of the CIE 1931 colour matching functions.
        static double CieX(double l)
        {
            double t1 = (l - 442.0) * (l < 442.0 ? 0.0624 : 0.0374);
            double t2 = (l - 599.8) * (l < 599.8 ? 0.0264 : 0.0323);
            double t3 = (l - 501.1) * (l < 501.1 ? 0.0490 : 0.0382);
            return 0.362 * Math.Exp(-0.5 * t1 * t1) + 1.056 * Math.Exp(-0.5 * t2 * t2) - 0.065 * Math.Exp(-0.5 * t3 * t3);
        }

        static double CieY(double l)
        {
            double t1 = (l - 568.8) * (l < 568.8 ? 0.0213 : 0.0247);
            double t2 = (l - 530.9) * (l < 530.9 ? 0.0613 : 0.0322);
            return 0.821 * Math.Exp(-0.5 * t1 * t1) + 0.286 * Math.Exp(-0.5 * t2 * t2);
        }

        static double CieZ(double l)
        {
            double t1 = (l - 437.0) * (l < 437.0 ? 0.0845 : 0.0278);
            double t2 = (l - 459.0) * (l < 459.0 ? 0.0385 : 0.0725);
            return 1.217 * Math.Exp(-0.5 * t1 * t1) + 0.681 * Math.Exp(-0.5 * t2 * t2);
        }

        /// <summary>Planck spectrum integrated against the CIE CMFs, mapped to linear sRGB, out-of-gamut clipped, renormalised to Y = 1.</summary>
        public static void BlackbodyLinearSrgb(double kelvin, out double r, out double g, out double b)
        {
            const double c2 = 1.4388e-2; // m K
            double x = 0, y = 0, z = 0;
            for (int nm = 380; nm <= 780; nm += 5)
            {
                double lm = nm * 1e-9;
                double expo = c2 / (lm * kelvin);
                double spec = 1.0 / (lm * lm * lm * lm * lm * (Math.Exp(Math.Min(expo, 700.0)) - 1.0));
                x += spec * CieX(nm);
                y += spec * CieY(nm);
                z += spec * CieZ(nm);
            }
            double rr = 3.2406 * x - 1.5372 * y - 0.4986 * z;
            double gg = -0.9689 * x + 1.8758 * y + 0.0415 * z;
            double bb = 0.0557 * x - 0.2040 * y + 1.0570 * z;
            rr = Math.Max(rr, 0.0); gg = Math.Max(gg, 0.0); bb = Math.Max(bb, 0.0);
            double lum = 0.2126 * rr + 0.7152 * gg + 0.0722 * bb;
            if (lum <= 1e-30) { r = g = b = 1.0; return; }
            r = rr / lum; g = gg / lum; b = bb / lum;
        }

        public static void SampleLut(float[] lut, float kelvin, out float r, out float g, out float b, out int nearestIndex)
        {
            float t = (float)((Math.Log(Math.Max(MinTempK, Math.Min(MaxTempK, kelvin))) - Math.Log(MinTempK)) / (Math.Log(MaxTempK) - Math.Log(MinTempK)));
            float f = t * (LutSize - 1);
            int i0 = Math.Min(LutSize - 2, (int)Math.Floor(f));
            float w = f - i0;
            r = lut[i0 * 3] + (lut[(i0 + 1) * 3] - lut[i0 * 3]) * w;
            g = lut[i0 * 3 + 1] + (lut[(i0 + 1) * 3 + 1] - lut[i0 * 3 + 1]) * w;
            b = lut[i0 * 3 + 2] + (lut[(i0 + 1) * 3 + 2] - lut[i0 * 3 + 2]) * w;
            nearestIndex = Math.Min(LutSize - 1, (int)(f + 0.5f));
        }

        public static float FluxFromMagnitude(float magnitude)
        {
            return (float)Math.Exp(-0.4 * Math.Log(10.0) * magnitude);
        }

        // Named naked-eye clusters: galactic l, b, one-sigma radius (deg), mean B-V.
        static readonly double[] Clusters =
        {
            166.6, -23.5, 0.72, -0.12, // Pleiades (M45): sapphire reflection-cluster stars
            309.1,  15.0, 0.52,  0.82, // Omega Centauri: dense warm globular core
            305.9, -44.9, 0.42,  0.92, // 47 Tucanae: compact golden globular core
            135.0,  -3.7, 0.48,  0.02, // Perseus Double Cluster
            303.2,   2.5, 0.28,  0.18, // Jewel Box (NGC 4755)
        };
        const double DiskFraction = 0.58;
        const double ClusterFraction = 0.06;
        const double ColorSaturation = 1.60;

        /// <summary>Raises chroma around the neutral axis, clips to the gamut, renormalises to Y = 1 (sapphire O/B, golden G, amber K/M read vividly).</summary>
        static void BoostSaturation(ref float r, ref float g, ref float b)
        {
            float rr = Math.Max(0.0f, 1.0f + (float)ColorSaturation * (r - 1.0f));
            float gg = Math.Max(0.0f, 1.0f + (float)ColorSaturation * (g - 1.0f));
            float bb = Math.Max(0.0f, 1.0f + (float)ColorSaturation * (b - 1.0f));
            float lum = 0.2126f * rr + 0.7152f * gg + 0.0722f * bb;
            if (lum <= 1e-6f) return;
            r = rr / lum; g = gg / lum; b = bb / lum;
        }

        public static StarGpu[] Build()
        {
            float[] lut = GetPlanckLut();
            var stars = new StarGpu[StarCount];
            uint rng = CatalogSeed;

            // Number density ~ 10^(0.42 m): ~80 stars brighter than m 1.8, ~1500 brighter than m 4.5, the bulk near the limit.
            double dMin = Math.Pow(10.0, 0.42 * MinMagnitude);
            double dMax = Math.Pow(10.0, 0.42 * MaxMagnitude);
            Vector3 pole = GalacticFrame.Pole, center = GalacticFrame.Center, anti = GalacticFrame.Anti;
            const double deg = Math.PI / 180.0;

            for (int i = 0; i < StarCount; i++)
            {
                double u = Next01(ref rng);
                float mag = (float)(Math.Log10(dMin + u * (dMax - dMin)) / 0.42);
                mag = Math.Max(MinMagnitude, Math.Min(MaxMagnitude, mag));

                // 58% Milky Way disk/bulge, 6% authentic compact clusters, 36% isotropic deep field.
                double pick = Next01(ref rng);
                double b, l;
                int cluster = -1;
                Vector3 dir;
                if (pick < DiskFraction)
                {
                    b = Gauss(ref rng) * 10.0 * deg;
                    l = Next01(ref rng) < 0.35 ? Gauss(ref rng) * 40.0 * deg : (Next01(ref rng) * 2.0 - 1.0) * Math.PI;
                    double cb = Math.Cos(b);
                    dir = center * (float)(cb * Math.Cos(l)) + anti * (float)(cb * Math.Sin(l)) + pole * (float)Math.Sin(b);
                }
                else if (pick < DiskFraction + ClusterFraction)
                {
                    cluster = Math.Min(Clusters.Length / 4 - 1, (int)(Next01(ref rng) * (Clusters.Length / 4)));
                    double b0 = Clusters[cluster * 4 + 1] * deg;
                    double radius = Clusters[cluster * 4 + 2] * deg;
                    double radial = (cluster == 1 || cluster == 2) ? Math.Abs(Gauss(ref rng)) * 0.42 : Math.Abs(Gauss(ref rng));
                    double angle = Next01(ref rng) * 2.0 * Math.PI;
                    double dl = Math.Cos(angle) * radial * radius / Math.Max(Math.Cos(b0), 0.2);
                    double db = Math.Sin(angle) * radial * radius;
                    if (cluster == 3)
                        dl += (Next01(ref rng) < 0.5 ? -0.42 : 0.42) * deg / Math.Max(Math.Cos(b0), 0.2);
                    l = Clusters[cluster * 4] * deg + dl;
                    b = b0 + db;
                    double cb = Math.Cos(b);
                    dir = center * (float)(cb * Math.Cos(l)) + anti * (float)(cb * Math.Sin(l)) + pole * (float)Math.Sin(b);
                }
                else
                {
                    double z = Next01(ref rng) * 2.0 - 1.0;
                    double phi = Next01(ref rng) * 2.0 * Math.PI;
                    double rr = Math.Sqrt(Math.Max(0.0, 1.0 - z * z));
                    dir = new Vector3((float)(rr * Math.Cos(phi)), (float)z, (float)(rr * Math.Sin(phi)));
                }
                dir = Vector3.Normalize(dir);

                // Colour index by spectral class (O/B 18%, A 16%, F/G 28%, K 20%, M 18%) -> Ballesteros (2012) temperature; clusters keep their own mean.
                double bv;
                double cls = Next01(ref rng);
                double within = Next01(ref rng);
                if (cluster >= 0) bv = Clusters[cluster * 4 + 3] + 0.12 * Gauss(ref rng);
                else if (cls < 0.18) bv = -0.28 + 0.33 * within;
                else if (cls < 0.34) bv = 0.05 + 0.25 * within;
                else if (cls < 0.62) bv = 0.35 + 0.45 * within;
                else if (cls < 0.82) bv = 0.85 + 0.50 * within;
                else bv = 1.40 + 0.60 * within;
                bv = Math.Max(-0.30, Math.Min(2.10, bv));
                double tK = 4600.0 * (1.0 / (0.92 * bv + 1.7) + 1.0 / (0.92 * bv + 0.62));
                float r0, g0, b0c;
                int lutIdx;
                SampleLut(lut, (float)tK, out r0, out g0, out b0c, out lutIdx);
                BoostSaturation(ref r0, ref g0, ref b0c);

                uint seed = (Hash(ref rng) & 0xFFFFFF00u) | (uint)lutIdx;
                stars[i] = new StarGpu
                {
                    DirOct = PackDirection(dir),
                    FluxMag = FloatToHalfBits(FluxFromMagnitude(mag)) | (FloatToHalfBits(mag) << 16),
                    ColorPacked = PackColorR11G11B10(r0, g0, b0c),
                    Seed = seed,
                };
            }
            return stars;
        }

        public static uint PackDirection(Vector3 dir)
        {
            Vector2 e = RenderEngineMath.PackOctahedral(dir);
            uint x = (uint)Math.Round(Math.Max(0.0f, Math.Min(1.0f, e.X)) * 65535.0f);
            uint y = (uint)Math.Round(Math.Max(0.0f, Math.Min(1.0f, e.Y)) * 65535.0f);
            return x | (y << 16);
        }

        public static Vector3 UnpackDirection(uint packed)
        {
            return RenderEngineMath.UnpackOctahedral(new Vector2((packed & 0xFFFFu) / 65535.0f, (packed >> 16) / 65535.0f));
        }

        public static uint PackColorR11G11B10(float r, float g, float b)
        {
            uint ur = (uint)Math.Round(Math.Max(0.0f, Math.Min(1.0f, r / ColorScale)) * 2047.0f);
            uint ug = (uint)Math.Round(Math.Max(0.0f, Math.Min(1.0f, g / ColorScale)) * 2047.0f);
            uint ub = (uint)Math.Round(Math.Max(0.0f, Math.Min(1.0f, b / ColorScale)) * 1023.0f);
            return ur | (ug << 11) | (ub << 22);
        }

        public static void UnpackColorR11G11B10(uint packed, out float r, out float g, out float b)
        {
            r = (packed & 2047u) / 2047.0f * ColorScale;
            g = ((packed >> 11) & 2047u) / 2047.0f * ColorScale;
            b = ((packed >> 22) & 1023u) / 1023.0f * ColorScale;
        }

        public static float HalfBitsToFloat(uint bits)
        {
            uint sign = (bits >> 15) & 1u;
            int exp = (int)((bits >> 10) & 0x1Fu);
            uint man = bits & 0x3FFu;
            float v;
            if (exp == 0) v = man * (1.0f / 1024.0f) * (1.0f / 16384.0f);
            else if (exp == 31) v = man == 0 ? float.PositiveInfinity : float.NaN;
            else v = (1.0f + man / 1024.0f) * (float)Math.Pow(2.0, exp - 15);
            return sign != 0 ? -v : v;
        }

        public static uint FloatToHalfBits(float value)
        {
            if (float.IsNaN(value)) return 0x7E00u;
            uint sign = value < 0.0f || (value == 0.0f && 1.0f / value < 0.0f) ? 0x8000u : 0u;
            double a = Math.Abs((double)value);
            if (double.IsInfinity(a) || a >= 65520.0) return sign | 0x7C00u;
            if (a < 6.103515625e-5)
            {
                // subnormal half: man = round(a / 2^-24)
                return sign | (uint)Math.Round(a * 16777216.0);
            }
            int e = (int)Math.Floor(Math.Log(a, 2.0));
            double m = a / Math.Pow(2.0, e); // [1, 2)
            if (m >= 2.0) { m *= 0.5; e++; }
            if (m < 1.0) { m *= 2.0; e--; }
            uint man = (uint)Math.Round((m - 1.0) * 1024.0);
            if (man == 1024u) { man = 0; e++; }
            int he = e + 15;
            if (he >= 31) return sign | 0x7C00u;
            return sign | ((uint)he << 10) | man;
        }

        // ---- deterministic PRNG (xorshift32 + integer hash); identical on every machine ----
        static uint Hash(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            uint x = state * 0x9E3779B1u;
            x ^= x >> 15;
            x *= 0x85EBCA6Bu;
            x ^= x >> 13;
            return x;
        }

        static double Next01(ref uint state)
        {
            return (Hash(ref state) >> 8) * (1.0 / 16777216.0);
        }

        static double Gauss(ref uint state)
        {
            double u1 = Math.Max(Next01(ref state), 1e-9);
            double u2 = Next01(ref state);
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }
    }
}
