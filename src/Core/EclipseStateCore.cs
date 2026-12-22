using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>Immutable game-thread snapshot of one planet/moon (Render Thread 1 never touches MyPlanet).</summary>
    public struct PlanetSphereInput
    {
        public long EntityId;
        public Vector3D CenterWorld;
        public float AverageRadius;
        public float AtmosphereRadius;
        public bool HasAtmosphere;
    }

    /// <summary>One selected sun-aligned occluder sphere (max 4 per frame).</summary>
    public struct EclipseOccluder
    {
        public Vector3D CenterWorld;
        public float AverageRadius;
        /// <summary>max(0, atmoRadius / avgRadius - 1) for atmospheric bodies, 0 for airless moons.</summary>
        public float AtmoRatio;
    }

    /// <summary>CPU twin result: Transmittance = Rec.709 luminance of the per-channel factor, Tint* = the per-channel factor itself.</summary>
    public struct EclipseEvalResult
    {
        public float Transmittance;
        public float TintR;
        public float TintG;
        public float TintB;
    }

    /// <summary>
    /// Pure game-free BT-1B analytical planetary eclipse math. EvaluateAtPoint is the exact CPU twin of HLSL RevEvalPlanetaryEclipse
    /// in BentNormalLightDir.hlsli (self-skip, smooth penumbra 1 - smoothstep(R - rSun, R + rSun, b), amber limb tint on atmospheres only).
    /// </summary>
    public static class EclipseStateCore
    {
        public const float DefaultSunAngularRadiusRad = 0.0093f;
        public const float SelfEclipseSkipScale = 1.05f;
        public const float MinValidRadius = 100.0f;
        public const int MaxOccluders = 4;
        public const float AtmoTintThreshold = 0.005f;
        /// <summary>Fraction of sunlight that survives full umbra behind an atmospheric body (refracted limb light).</summary>
        public const float AtmoUmbraFloor = 0.12f;
        public const float AmberR = 1.0f;
        public const float AmberG = 0.34f;
        public const float AmberB = 0.12f;
        [ThreadStatic] static double[] _keysScratch;
        const double CandidateWidthScale = 4.0;
        const float MinPenumbraMeters = 1.0f;

        /// <summary>
        /// Picks up to 4 planets whose shadow cone (including a 4x penumbra margin) can reach the camera, sorted by (b - R) / proj ascending.
        /// sunDirWorld = unit direction from the camera TOWARD the sun. Returns the count written to dest4.
        /// </summary>
        public static int SelectOccluders(IReadOnlyList<PlanetSphereInput> planets, Vector3D cameraPos, Vector3D sunDirWorld, EclipseOccluder[] dest4)
        {
            if (planets == null || dest4 == null || dest4.Length < MaxOccluders)
                return 0;

            double sunLenSq = sunDirWorld.X * sunDirWorld.X + sunDirWorld.Y * sunDirWorld.Y + sunDirWorld.Z * sunDirWorld.Z;
            if (!(sunLenSq > 1e-12) || double.IsInfinity(sunLenSq))
                return 0;
            double inv = 1.0 / Math.Sqrt(sunLenSq);
            double sx = sunDirWorld.X * inv, sy = sunDirWorld.Y * inv, sz = sunDirWorld.Z * inv;
            double sunAng = DefaultSunAngularRadiusRad;

            int count = 0;
            double[] keys = _keysScratch ?? (_keysScratch = new double[MaxOccluders]);
            for (int i = 0; i < planets.Count; i++)
            {
                PlanetSphereInput p = planets[i];
                float r = p.AverageRadius;
                if (float.IsNaN(r) || float.IsInfinity(r) || r <= MinValidRadius)
                    continue;

                double rx = p.CenterWorld.X - cameraPos.X;
                double ry = p.CenterWorld.Y - cameraPos.Y;
                double rz = p.CenterWorld.Z - cameraPos.Z;
                double distSq = rx * rx + ry * ry + rz * rz;
                if (double.IsNaN(distSq) || double.IsInfinity(distSq))
                    continue;
                double dist = Math.Sqrt(distSq);
                if (dist < r * (double)SelfEclipseSkipScale)
                    continue;

                double proj = rx * sx + ry * sy + rz * sz;
                if (proj <= 0.0)
                    continue;

                double b = Math.Sqrt(Math.Max(distSq - proj * proj, 0.0));
                double gap = b - r;
                if (gap > proj * sunAng * CandidateWidthScale)
                    continue;

                double key = gap / proj;
                int slot = count < MaxOccluders ? count : MaxOccluders - 1;
                if (count == MaxOccluders && key >= keys[MaxOccluders - 1])
                    continue;
                while (slot > 0 && keys[slot - 1] > key)
                {
                    keys[slot] = keys[slot - 1];
                    dest4[slot] = dest4[slot - 1];
                    slot--;
                }

                keys[slot] = key;
                dest4[slot].CenterWorld = p.CenterWorld;
                dest4[slot].AverageRadius = r;
                float atmo = 0.0f;
                if (p.HasAtmosphere && p.AtmosphereRadius > r)
                    atmo = Math.Max(0.0f, p.AtmosphereRadius / r - 1.0f);
                dest4[slot].AtmoRatio = atmo;
                if (count < MaxOccluders)
                    count++;
            }

            return count;
        }

        /// <summary>Subtracts cameraPos in double precision, then casts to float. Zero count clears all eclipse fields (shader early-out).</summary>
        public static void PackIntoLightCb(EclipseOccluder[] occluders, int count, Vector3D cameraPos, float sunAngRad, float strength, ref LightExtCbData cb)
        {
            cb.EclipseParams = Vector4.Zero;
            cb.EclipseSphere0 = Vector4.Zero;
            cb.EclipseSphere1 = Vector4.Zero;
            cb.EclipseSphere2 = Vector4.Zero;
            cb.EclipseSphere3 = Vector4.Zero;
            cb.EclipseAtmo = Vector4.Zero;

            if (occluders == null || count <= 0 || strength <= 0.0f)
                return;
            if (count > MaxOccluders) count = MaxOccluders;
            if (count > occluders.Length) count = occluders.Length;

            float a0 = 0, a1 = 0, a2 = 0, a3 = 0;
            for (int i = 0; i < count; i++)
            {
                EclipseOccluder o = occluders[i];
                var v = new Vector4(
                    (float)(o.CenterWorld.X - cameraPos.X),
                    (float)(o.CenterWorld.Y - cameraPos.Y),
                    (float)(o.CenterWorld.Z - cameraPos.Z),
                    o.AverageRadius);
                switch (i)
                {
                    case 0: cb.EclipseSphere0 = v; a0 = o.AtmoRatio; break;
                    case 1: cb.EclipseSphere1 = v; a1 = o.AtmoRatio; break;
                    case 2: cb.EclipseSphere2 = v; a2 = o.AtmoRatio; break;
                    default: cb.EclipseSphere3 = v; a3 = o.AtmoRatio; break;
                }
            }

            cb.EclipseAtmo = new Vector4(a0, a1, a2, a3);
            cb.EclipseParams = new Vector4((float)count, sunAngRad, Math.Min(strength, 1.0f), 0.0f);
        }

        /// <summary>
        /// CPU twin of HLSL RevEvalPlanetaryEclipse. sunDirWorld = unit direction from the point TOWARD the sun.
        /// Per-channel factor per occluder: occ = 1 - smoothstep(R - rSun, R + rSun, b);
        /// airless: (1 - occ); atmospheric: lerp(1, amber, saturate(2 occ)) * (1 - occ (1 - floor)).
        /// </summary>
        public static EclipseEvalResult EvaluateAtPoint(EclipseOccluder[] occluders, int count, Vector3D pointWorld, Vector3D sunDirWorld, float sunAngRad)
        {
            float cr = 1.0f, cg = 1.0f, cb = 1.0f;
            if (occluders != null && count > 0)
            {
                if (count > MaxOccluders) count = MaxOccluders;
                if (count > occluders.Length) count = occluders.Length;
                double sl = Math.Sqrt(sunDirWorld.X * sunDirWorld.X + sunDirWorld.Y * sunDirWorld.Y + sunDirWorld.Z * sunDirWorld.Z);
                if (sl > 1e-9)
                {
                    float sx = (float)(sunDirWorld.X / sl), sy = (float)(sunDirWorld.Y / sl), sz = (float)(sunDirWorld.Z / sl);
                    for (int i = 0; i < count; i++)
                    {
                        EclipseOccluder o = occluders[i];
                        float r = o.AverageRadius;
                        float cx = (float)(o.CenterWorld.X - pointWorld.X);
                        float cy = (float)(o.CenterWorld.Y - pointWorld.Y);
                        float cz = (float)(o.CenterWorld.Z - pointWorld.Z);
                        float cc = cx * cx + cy * cy + cz * cz;
                        if (cc < r * r * 1.1025f)
                            continue;
                        float proj = cx * sx + cy * sy + cz * sz;
                        if (proj <= 0.0f)
                            continue;
                        float px = cx - sx * proj, py = cy - sy * proj, pz = cz - sz * proj;
                        float b = (float)Math.Sqrt(Math.Max(px * px + py * py + pz * pz, 0.0f));
                        float rSun = Math.Max(proj * sunAngRad, MinPenumbraMeters);
                        float occ = 1.0f - SmoothStep(r - rSun, r + rSun, b);
                        if (occ <= 0.0f)
                            continue;

                        if (o.AtmoRatio > AtmoTintThreshold)
                        {
                            float k = Saturate(2.0f * occ);
                            float s = 1.0f - occ * (1.0f - AtmoUmbraFloor);
                            cr *= (1.0f + (AmberR - 1.0f) * k) * s;
                            cg *= (1.0f + (AmberG - 1.0f) * k) * s;
                            cb *= (1.0f + (AmberB - 1.0f) * k) * s;
                        }
                        else
                        {
                            float s = 1.0f - occ;
                            cr *= s; cg *= s; cb *= s;
                        }
                    }
                }
            }

            return new EclipseEvalResult
            {
                Transmittance = 0.2126f * cr + 0.7152f * cg + 0.0722f * cb,
                TintR = cr,
                TintG = cg,
                TintB = cb,
            };
        }

        static float Saturate(float v) { return v < 0.0f ? 0.0f : (v > 1.0f ? 1.0f : v); }

        static float SmoothStep(float e0, float e1, float x)
        {
            float t = Saturate((x - e0) / (e1 - e0));
            return t * t * (3.0f - 2.0f * t);
        }
    }
}
