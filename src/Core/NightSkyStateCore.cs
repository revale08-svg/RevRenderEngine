using System;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Scalar payload of "RevRenderEngine/NightSkyState" (8 floats):
    /// moonDir.xyz, moonIllum, sunElevRad, skyMeanLuma, skyboxActive, expHint.
    /// </summary>
    public struct NightSkyState
    {
        public const int FloatCount = 8;

        public Vector3 MoonDir;
        public float MoonIllum;     // illuminated fraction 0 (new) .. 1 (full)
        public float SunElevRad;    // elevation of the sun above the local horizon, [-pi/2, pi/2]
        public float SkyMeanLuma;   // relative mean sky luminance, 1 = clear daylight sky, ~0.002 = moonless night
        public float SkyboxActive;  // 1 when the baked HDR skybox owns t10
        public float ExpHint;       // previous-frame adapted log2 exposure (0 when unknown)

        public void WriteTo(float[] meta)
        {
            meta[0] = MoonDir.X; meta[1] = MoonDir.Y; meta[2] = MoonDir.Z;
            meta[3] = MoonIllum; meta[4] = SunElevRad; meta[5] = SkyMeanLuma;
            meta[6] = SkyboxActive; meta[7] = ExpHint;
        }
    }

    /// <summary>
    /// One coherent moon / twilight law shared by the Starfield (limiting magnitude), RevaleTidewright (underwater moon-shafts)
    /// and RevaleWeather (night cloud rim). Pure, deterministic, allocation-free.
    /// </summary>
    public static class NightSkyStateCore
    {
        public const double SynodicMonthDays = 29.530588853;
        public const float DaySkyLuma = 1.0f;
        public const float MoonlessNightLuma = 0.002f;
        public const float FullMoonNightLumaGain = 0.012f;

        static readonly float AstronomicalDarkRad = MathHelper.ToRadians(-18.0f);
        static readonly float SunsetRad = MathHelper.ToRadians(-1.0f);
        static readonly float DuskFloorRad = MathHelper.ToRadians(-18.0f);

        public static float SmoothStep(float e0, float e1, float x)
        {
            float t = Math.Min(1.0f, Math.Max(0.0f, (x - e0) / (e1 - e0)));
            return t * t * (3.0f - 2.0f * t);
        }

        /// <summary>
        /// m_lim(h) = lerp(6.5, -3.0, smoothstep(-18 deg, -1 deg, h)): faint stars vanish through twilight, 1st-magnitude stars last.
        /// </summary>
        public static float LimitingMagnitude(float sunElevRad)
        {
            float t = SmoothStep(AstronomicalDarkRad, SunsetRad, sunElevRad);
            return 6.5f + (-3.0f - 6.5f) * t;
        }

        public static NightSkyState Compute(Vector3 towardSun, Vector3 planetUp, bool hasPlanet, double gameDays, bool skyboxActive, float expHintLog2)
        {
            Vector3 sun = SafeNormal(towardSun, Vector3.Up);
            Vector3 up = hasPlanet ? SafeNormal(planetUp, Vector3.Up) : Vector3.Up;

            float sunSin = Math.Max(-1.0f, Math.Min(1.0f, Vector3.Dot(sun, up)));
            float sunElev = hasPlanet ? (float)Math.Asin(sunSin) : (float)(Math.PI * 0.5);

            // Deterministic moon: it orbits in the plane spanned by the sun direction and local up; new moon at phase 0
            // (moon on the sun), full moon at phase 0.5 (opposite the sun). Illuminated fraction = (1 - cos(elongation)) / 2.
            double frac = gameDays / SynodicMonthDays;
            frac -= Math.Floor(frac);
            float elong = (float)(frac * 2.0 * Math.PI);
            Vector3 axis = Vector3.Cross(sun, up);
            if (axis.LengthSquared() < 1e-6f)
                axis = Vector3.Cross(sun, Vector3.Right);
            axis = Vector3.Normalize(axis);
            Vector3 moon = RotateAbout(sun, axis, elong);
            moon = SafeNormal(moon, -sun);
            float illum = 0.5f * (1.0f - (float)Math.Cos(elong));

            float dayW = SmoothStep(DuskFloorRad, 0.0f, sunElev);
            float moonUp = Math.Max(0.0f, Math.Min(1.0f, Vector3.Dot(moon, up)));
            float night = MoonlessNightLuma + FullMoonNightLumaGain * illum * moonUp;
            float luma = night + (DaySkyLuma - night) * dayW;

            return new NightSkyState
            {
                MoonDir = moon,
                MoonIllum = illum,
                SunElevRad = sunElev,
                SkyMeanLuma = luma,
                SkyboxActive = skyboxActive ? 1.0f : 0.0f,
                ExpHint = float.IsNaN(expHintLog2) || float.IsInfinity(expHintLog2) ? 0.0f : Math.Max(-16.0f, Math.Min(16.0f, expHintLog2)),
            };
        }

        static Vector3 RotateAbout(Vector3 v, Vector3 unitAxis, float angle)
        {
            float c = (float)Math.Cos(angle);
            float s = (float)Math.Sin(angle);
            return v * c + Vector3.Cross(unitAxis, v) * s + unitAxis * (Vector3.Dot(unitAxis, v) * (1.0f - c));
        }

        static Vector3 SafeNormal(Vector3 v, Vector3 fallback)
        {
            float l2 = v.LengthSquared();
            if (float.IsNaN(l2) || float.IsInfinity(l2) || l2 < 1e-12f) return fallback;
            return v / (float)Math.Sqrt(l2);
        }
    }
}
