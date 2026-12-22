using System;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Pure game-free BT-1A point-light room isolation policy. CPU twin of the HLSL cull in RoomIsolatedPointLightPatch:
    /// cull ONLY when both the pixel and the light carry a (different) sealed-room id. Open doors/windows (pixel 0),
    /// ungated lights (pad 0), Weather absent (roomGridCount 0) and disabled isolation never cull.
    /// </summary>
    public static class RoomLightPolicyCore
    {
        public const int MaxRoomId = 65535;
        public const double SpotlightBackoffMeters = 0.5;

        public static float EncodeRoomIdToPadY(int roomId)
        {
            return (roomId > 0 && roomId <= MaxRoomId) ? (float)roomId : 0f;
        }

        public static bool ShouldCullPointLight(bool enabled, int roomGridCount, int pixelRoomId, float lightPadY)
        {
            return enabled && roomGridCount > 0 && pixelRoomId > 0 && lightPadY > 0.5f && Math.Abs(pixelRoomId - lightPadY) > 0.5f;
        }

        /// <summary>
        /// Computes primary and optional pulled-back world-space room-sample positions for an unparented
        /// script/mod MyLight (e.g. non-MyLightingBlock sources using MyLights.AddLight).
        /// For surface-offset spotlights (PointLightOffset == 0), pulling 0.5 m back along -reflectorDirection
        /// catches lights placed slightly outside a block shell near a wall face.
        /// </summary>
        public static void ComputeWorldLightSamplePositions(
            Vector3D position,
            Vector3 reflectorDirection,
            float pointLightOffset,
            bool reflectorOn,
            out Vector3D primaryPos,
            out Vector3D fallbackPos,
            out bool hasFallback)
        {
            bool validOffset = !float.IsNaN(pointLightOffset) && !float.IsInfinity(pointLightOffset);
            float safeOffset = validOffset ? pointLightOffset : 0f;
            float dirLenSq = reflectorDirection.LengthSquared();
            bool validDir = dirLenSq > 1e-6f && !float.IsNaN(dirLenSq) && !float.IsInfinity(dirLenSq);
            Vector3 unitDir = validDir ? (reflectorDirection / (float)Math.Sqrt(dirLenSq)) : Vector3.Zero;

            // Match SE 1.211 MyLightComponent.cs:245,360 (offsets along normalized WorldMatrix.Forward)
            primaryPos = (validDir && safeOffset != 0f)
                ? (position + (Vector3D)unitDir * safeOffset)
                : position;

            if (reflectorOn && Math.Abs(safeOffset) < 1e-4f && validDir)
            {
                fallbackPos = position - (Vector3D)unitDir * SpotlightBackoffMeters;
                hasFallback = true;
            }
            else
            {
                fallbackPos = primaryPos;
                hasFallback = false;
            }
        }
    }
}
