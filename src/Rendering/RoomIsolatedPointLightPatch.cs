using System;
using System.IO;
using System.Text;
using RevRenderBus;

namespace Revale.RenderEngine
{
    /// <summary>
    /// BT-1A non-destructive RevRenderBus shader patch for GameContent/Shaders/Lighting/LightPoint.hlsl (order 60, strictly after
    /// RevaleWeather LightOptics order 50). Evaluates the pixel's sealed-room id once, then skips point lights tagged (PointLight._pad.Y)
    /// with a different sealed-room id. Culls nothing when pixel id = 0, light tag = 0, Weather is absent, or isolation is off.
    /// </summary>
    public static class RoomIsolatedPointLightPatch
    {
        public const string PatchId = "RevRenderEngine.RoomIsolatedPointLight";
        public const string Marker = "REV_RENDER_ENGINE_ROOM_POINT_LIGHT_PATCH";
        public const int Order = 60;

        const string ShaderEntry = "void __pixel_shader(";
        const string AccAnchor = "float3 acc = 0;";
        const string LightAnchorPrefix = "PointLightData light = LightList[";

        const string PixelRoomIdLine =
            "float revPixelRoomId = (RevHangarParams.w > 0.5f && RevHangarParams.x > 0.5f) ? RevSampleRoomId(input.position - get_camera_position(), input.N, 0.25f) : 0.0f;";
        const string CullLines =
            "if (revPixelRoomId > 0.5f && light._pad2 > 0.5f && abs(revPixelRoomId - light._pad2) > 0.5f)\n\t\t\tcontinue;";

        /// <summary>
        /// Pure string transform. Returns null if already patched or if any anchor is missing (safe fallback to vanilla / Weather-only shader).
        /// </summary>
        public static string PatchLightPointSource(string source, string hlsliCode)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(hlsliCode))
                return null;
            if (source.IndexOf(Marker, StringComparison.Ordinal) >= 0)
                return null;

            int entryIdx = source.IndexOf(ShaderEntry, StringComparison.Ordinal);
            if (entryIdx < 0)
                return null;
            int accIdx = source.IndexOf(AccAnchor, entryIdx, StringComparison.Ordinal);
            if (accIdx < 0)
                return null;
            int accEnd = accIdx + AccAnchor.Length;
            int lightIdx = source.IndexOf(LightAnchorPrefix, accEnd, StringComparison.Ordinal);
            if (lightIdx < 0)
                return null;
            int lightEnd = source.IndexOf(';', lightIdx);
            if (lightEnd < 0)
                return null;
            lightEnd++;

            var sb = new StringBuilder(source.Length + hlsliCode.Length + 640);
            sb.Append(source, 0, entryIdx);
            sb.Append("// ").AppendLine(Marker);
            sb.AppendLine(hlsliCode);
            sb.AppendLine();
            sb.Append(source, entryIdx, accEnd - entryIdx);
            sb.Append("\n\t").Append(PixelRoomIdLine);
            sb.Append(source, accEnd, lightEnd - accEnd);
            sb.Append("\n\t\t").Append(CullLines);
            sb.Append(source, lightEnd, source.Length - lightEnd);
            return sb.ToString();
        }

        public static bool Register(string shaderDir, Action<string> log)
        {
            string hlsliPath = Path.Combine(shaderDir, "RoomIsolatedLightPoint.hlsli");
            if (!File.Exists(hlsliPath))
            {
                if (log != null) log("RoomIsolatedPointLightPatch skipped: missing " + hlsliPath);
                return false;
            }

            string hlsliBody = File.ReadAllText(hlsliPath, Encoding.UTF8);
            if (RenderBus.RegisterGuardedShaderPatch(PatchId, RenderEngineSlotMap.BusOwner, Order,
                ShaderStageFilter.Pixel, "Lighting/LightPoint.hlsl",
                (rel, src) => PatchLightPointSource(src, hlsliBody),
                "aea593a30665153eff2fb484acf412ff601f62a0484a54bb2ac789f1c01278f6"))
                return true;
            RenderBus.RegisterShaderPatch(
                id: PatchId,
                owner: RenderEngineSlotMap.BusOwner,
                order: Order,
                stages: ShaderStageFilter.Pixel,
                targetRelPath: "Lighting/LightPoint.hlsl",
                transform: (rel, src) => PatchLightPointSource(src, hlsliBody));
            return true;
        }
    }
}
