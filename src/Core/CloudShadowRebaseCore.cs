using System;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Pure helpers for consuming RevaleWeather's 1-frame-lagged "RevaleWeather/CloudShadowCascade" metadata in LightDir.hlsl.
    /// The 24 floats were produced against camera c(N-1); the lighting pass at frame N shades camera-relative positions
    /// against c(N). With dc = c(N) - c(N-1) computed in DOUBLE precision, a stationary world point p satisfies
    /// (p - c(N-1)) = posCamRel(N) + dc, so the producer-frame constants are rebased into the frame-N camera frame:
    ///   CSPlanetCtr.xyz -= dc          (planet centre, camera-relative)
    ///   CSNear.xy      -= (dc.e1, dc.e2)
    ///   CSFar.xy       -= (dc.e1, dc.e2)
    /// which makes a 325 m/s flight cast shadows with 0 m lag instead of ~3.6 m at 90 fps.
    /// </summary>
    public static class CloudShadowRebaseCore
    {
        public const int MetaFloatCount = 24;

        public static bool IsValidMeta(float[] meta)
        {
            if (meta == null || meta.Length < MetaFloatCount) return false;
            for (int i = 0; i < MetaFloatCount; i++)
                if (float.IsNaN(meta[i]) || float.IsInfinity(meta[i])) return false;
            return true;
        }

        /// <summary>Copies the six float4s (CSNear..CSPlanetCtr) from the producer metadata into the lighting CB.</summary>
        public static bool FillFromMeta(float[] meta, ref LightExtCbData cb)
        {
            if (!IsValidMeta(meta)) return false;
            cb.CSNear = new Vector4(meta[0], meta[1], meta[2], meta[3]);
            cb.CSFar = new Vector4(meta[4], meta[5], meta[6], meta[7]);
            cb.CSSun = new Vector4(meta[8], meta[9], meta[10], meta[11]);
            cb.CSBasisE1 = new Vector4(meta[12], meta[13], meta[14], meta[15]);
            cb.CSBasisE2 = new Vector4(meta[16], meta[17], meta[18], meta[19]);
            cb.CSPlanetCtr = new Vector4(meta[20], meta[21], meta[22], meta[23]);
            return true;
        }

        /// <summary>Resets the cloud-shadow constants to the exact T = 1.0 fallback (CSBasisE1.w = 0).</summary>
        public static void Clear(ref LightExtCbData cb)
        {
            cb.CSNear = cb.CSFar = cb.CSSun = cb.CSBasisE1 = cb.CSBasisE2 = cb.CSPlanetCtr = Vector4.Zero;
            cb.CloudShadowStrength = 0f;
        }

        public static void Rebase(ref LightExtCbData cb, Vector3D dCam)
        {
            double e1 = dCam.X * cb.CSBasisE1.X + dCam.Y * cb.CSBasisE1.Y + dCam.Z * cb.CSBasisE1.Z;
            double e2 = dCam.X * cb.CSBasisE2.X + dCam.Y * cb.CSBasisE2.Y + dCam.Z * cb.CSBasisE2.Z;
            cb.CSPlanetCtr.X = (float)(cb.CSPlanetCtr.X - dCam.X);
            cb.CSPlanetCtr.Y = (float)(cb.CSPlanetCtr.Y - dCam.Y);
            cb.CSPlanetCtr.Z = (float)(cb.CSPlanetCtr.Z - dCam.Z);
            cb.CSNear.X = (float)(cb.CSNear.X - e1);
            cb.CSNear.Y = (float)(cb.CSNear.Y - e2);
            cb.CSFar.X = (float)(cb.CSFar.X - e1);
            cb.CSFar.Y = (float)(cb.CSFar.Y - e2);
        }

        /// <summary>
        /// CPU mirror of RevSampleCloudShadowDual's projection (curved cloud-shell hit -> tangent-plane metres -> cascade [-1,1] coords).
        /// </summary>
        public static void Project(ref LightExtCbData cb, Vector3 posCamRel, out Vector2 nearPos, out Vector2 farPos)
        {
            Vector3 radial = posCamRel - new Vector3(cb.CSPlanetCtr.X, cb.CSPlanetCtr.Y, cb.CSPlanetCtr.Z);
            float radius = (float)Math.Sqrt(Math.Max(Vector3.Dot(radial, radial), 1.0f));
            Vector3 sun = new Vector3(cb.CSSun.X, cb.CSSun.Y, cb.CSSun.Z);
            float sunCos = Math.Max(Vector3.Dot(sun, radial / radius), 0.14f);
            Vector3 pHit = posCamRel + sun * Math.Max(0.0f, (cb.CSSun.W - radius) / sunCos);
            float u = pHit.X * cb.CSBasisE1.X + pHit.Y * cb.CSBasisE1.Y + pHit.Z * cb.CSBasisE1.Z;
            float v = pHit.X * cb.CSBasisE2.X + pHit.Y * cb.CSBasisE2.Y + pHit.Z * cb.CSBasisE2.Z;
            nearPos = new Vector2((u - cb.CSNear.X) / cb.CSNear.Z, (v - cb.CSNear.Y) / cb.CSNear.Z);
            farPos = new Vector2((u - cb.CSFar.X) / cb.CSFar.Z, (v - cb.CSFar.Y) / cb.CSFar.Z);
        }
    }

    /// <summary>
    /// Render-thread-only history of the camera position per bus frame generation so a lagged shared resource can be
    /// rebased against the camera it was produced for.
    /// </summary>
    public sealed class CloudShadowCameraTracker
    {
        long _curGen = -1;
        long _prevGen = -1;
        Vector3D _cur;
        Vector3D _prev;

        public void Observe(long frameGen, Vector3D cameraPosition)
        {
            if (frameGen != _curGen)
            {
                _prevGen = _curGen;
                _prev = _cur;
                _curGen = frameGen;
            }
            _cur = cameraPosition;
        }

        /// <summary>
        /// Delta (current - producer camera) for a bag stamped <paramref name="bagGen"/>; zero for same-frame bags.
        /// False when the bag predates the single remembered previous frame (caller must fall back to T = 1.0).
        /// </summary>
        public bool TryGetDelta(long bagGen, out Vector3D dCam)
        {
            dCam = default(Vector3D);
            if (_curGen < 0) return false;
            if (bagGen == _curGen) return true;
            if (_prevGen >= 0 && bagGen == _prevGen)
            {
                dCam = _cur - _prev;
                return true;
            }
            return false;
        }

        public void Reset()
        {
            _curGen = -1;
            _prevGen = -1;
        }
    }
}
