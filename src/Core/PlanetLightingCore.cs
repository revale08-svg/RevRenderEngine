using System;
using System.Collections.Generic;
using System.Threading;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>Camera-relative planet lighting data, read only from the game-thread planet snapshot.</summary>
    public static class PlanetLightingCore
    {
        public static bool ShouldSnapshotPlanets(RenderEngineConfig cfg)
        {
            return cfg != null && Volatile.Read(ref cfg.Enabled)
                && (Volatile.Read(ref cfg.EnablePlanetaryEclipses) || Volatile.Read(ref cfg.EnablePlanetLightingRealism));
        }

        public static bool SelectNearestPlanet(IReadOnlyList<PlanetSphereInput> planets, Vector3D cameraPos, out PlanetSphereInput nearest)
        {
            nearest = default(PlanetSphereInput);
            if (planets == null) return false;
            double best = double.MaxValue;
            bool found = false;
            for (int i = 0; i < planets.Count; i++)
            {
                PlanetSphereInput p = planets[i];
                if (!(p.AverageRadius > 100f) || float.IsInfinity(p.AverageRadius) ||
                    float.IsNaN(p.AtmosphereRadius) || float.IsInfinity(p.AtmosphereRadius)) continue;
                double atmo = Math.Max(p.AtmosphereRadius, p.AverageRadius);
                double dx = p.CenterWorld.X - cameraPos.X;
                double dy = p.CenterWorld.Y - cameraPos.Y;
                double dz = p.CenterWorld.Z - cameraPos.Z;
                double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                double gap = dist - atmo;
                if (double.IsNaN(gap) || double.IsInfinity(gap) ||
                    gap > Math.Max(atmo * 10.0, p.AverageRadius * 14.0) || gap >= best) continue;
                best = gap;
                nearest = p;
                found = true;
            }
            return found;
        }

        public static void PackIntoLightCb(IReadOnlyList<PlanetSphereInput> planets, Vector3D cameraPos,
            RenderEngineConfig cfg, ref LightExtCbData cb)
        {
            cb.PlanetLightSphere = Vector4.Zero;
            cb.PlanetLightParams = new Vector4(1f, 0f, 0f, 1f);
            PlanetSphereInput p;
            if (cfg == null || !cfg.Enabled || !cfg.EnablePlanetLightingRealism ||
                !SelectNearestPlanet(planets, cameraPos, out p)) return;
            cb.PlanetLightSphere = new Vector4((float)(p.CenterWorld.X - cameraPos.X),
                (float)(p.CenterWorld.Y - cameraPos.Y), (float)(p.CenterWorld.Z - cameraPos.Z), p.AverageRadius);
            cb.PlanetLightParams = new Vector4(cfg.PlanetNightAmbientFloor, cfg.PlanetNightCoolTint,
                Math.Max(p.AtmosphereRadius, p.AverageRadius * 1.08f), cfg.PlanetOrbitalSunScale);
        }
    }
}
