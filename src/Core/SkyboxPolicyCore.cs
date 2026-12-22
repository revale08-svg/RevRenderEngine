using System;
using VRageMath;

namespace Revale.RenderEngine
{
    public enum SkyboxYieldReason
    {
        None = 0,
        ModeOff = 1,
        NonVanillaPath = 2,
        OrientationDiffers = 3,
        FileLengthDiffers = 4,
    }

    public struct SkyboxDecision
    {
        public bool Active;
        public SkyboxYieldReason Reason;

        public string Describe()
        {
            switch (Reason)
            {
                case SkyboxYieldReason.None: return Active ? "active" : "inactive";
                case SkyboxYieldReason.ModeOff: return "yield (SkyboxMode=Off)";
                case SkyboxYieldReason.NonVanillaPath: return "yield (skybox path is not a vanilla BackgroundCube)";
                case SkyboxYieldReason.OrientationDiffers: return "yield (SkyboxOrientation differs from vanilla)";
                case SkyboxYieldReason.FileLengthDiffers: return "yield (skybox file length differs from vanilla)";
                default: return "yield";
            }
        }
    }

    /// <summary>
    /// SkyboxMode Auto/On/Off policy including the three-check Workshop mod yield. Pure; the caller supplies
    /// Environment.Data.Skybox, Environment.Data.SkyboxOrientation and the resolved file length (-1 when unreadable).
    /// </summary>
    public static class SkyboxPolicyCore
    {
        public const string VanillaDirectory = "textures/backgroundcube/final/";

        public static readonly string[] VanillaFiles =
        {
            "backgroundcube.dds",
            "backgroundcube_scaryface.dds",
            "backgroundcube_christmas.dds",
        };

        // Environment.sbc:472 EnvironmentOrientation Yaw/Pitch/Roll. MyOrientation.ToQuaternion() feeds the raw
        // attribute values straight into Quaternion.CreateFromYawPitchRoll (decompiled VRage.MyOrientation), so the same call is mirrored here.
        public const float VanillaYaw = 60.3955536f;
        public const float VanillaPitch = -61.1861954f;
        public const float VanillaRoll = 90.90578f;
        public const float OrientationTolerance = 1e-3f;

        /// <summary>
        /// Length of the three vanilla BackgroundCube*.dds files as shipped in SE 1.211 (measured on GameContent: 134,218,036 B =
        /// 128 MiB of texel data + 308 B DDS headers). The design note quoted the bare 134,217,728 B payload, which no shipped file matches.
        /// </summary>
        public const long VanillaFileLength = 134218036L;

        public static Quaternion VanillaOrientation()
        {
            return Quaternion.CreateFromYawPitchRoll(VanillaYaw, VanillaPitch, VanillaRoll);
        }

        public static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            string p = path.Trim().Replace('\\', '/').ToLowerInvariant();
            while (p.StartsWith("./", StringComparison.Ordinal)) p = p.Substring(2);
            return p.TrimStart('/');
        }

        /// <summary>True only for the exact content-relative vanilla paths (absolute / overlay paths never match).</summary>
        public static bool IsVanillaPath(string path)
        {
            string p = NormalizePath(path);
            if (!p.StartsWith(VanillaDirectory, StringComparison.Ordinal)) return false;
            string file = p.Substring(VanillaDirectory.Length);
            for (int i = 0; i < VanillaFiles.Length; i++)
                if (string.Equals(file, VanillaFiles[i], StringComparison.Ordinal)) return true;
            return false;
        }

        public static bool IsVanillaOrientation(Quaternion q)
        {
            Quaternion v = VanillaOrientation();
            // q and -q are the same rotation.
            float dot = q.X * v.X + q.Y * v.Y + q.Z * v.Z + q.W * v.W;
            float s = dot < 0.0f ? -1.0f : 1.0f;
            return Math.Abs(q.X - s * v.X) <= OrientationTolerance
                && Math.Abs(q.Y - s * v.Y) <= OrientationTolerance
                && Math.Abs(q.Z - s * v.Z) <= OrientationTolerance
                && Math.Abs(q.W - s * v.W) <= OrientationTolerance;
        }

        /// <param name="fileLength">Resolved on-disk length, or a negative value when unreadable (check 3 is then skipped).</param>
        public static SkyboxDecision Evaluate(SkyboxMode mode, string skyboxPath, Quaternion orientation, long fileLength)
        {
            switch (mode)
            {
                case SkyboxMode.Off:
                    return new SkyboxDecision { Active = false, Reason = SkyboxYieldReason.ModeOff };
                case SkyboxMode.On:
                    return new SkyboxDecision { Active = true, Reason = SkyboxYieldReason.None };
            }

            if (!IsVanillaPath(skyboxPath))
                return new SkyboxDecision { Active = false, Reason = SkyboxYieldReason.NonVanillaPath };
            if (!IsVanillaOrientation(orientation))
                return new SkyboxDecision { Active = false, Reason = SkyboxYieldReason.OrientationDiffers };
            if (fileLength >= 0 && fileLength != VanillaFileLength)
                return new SkyboxDecision { Active = false, Reason = SkyboxYieldReason.FileLengthDiffers };
            return new SkyboxDecision { Active = true, Reason = SkyboxYieldReason.None };
        }
    }
}
