using System;
using System.IO;
using System.Text;
using RevRenderBus;
using SharpDX.Direct3D11;
using VRageMath;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Guarded pixel-only additive orbital atmosphere polish (Transparent/Atmosphere/AtmosphereGBuffer.hlsl).
    /// Reuses RevRenderEngine's existing PS b7 slot strictly across BeforeAtmosphere(150)..AfterAtmosphere(1)
    /// so /rre off and /rre planetlight off toggle live with exact vanilla pass-through and zero new bus slots.
    /// </summary>
    public static class OrbitalAtmospherePatch
    {
        public const string PatchId = "RevRenderEngine.OrbitalAtmosphere";
        public const string BindPassId = "RevRenderEngine.BindOrbitalAtmo";
        public const string UnbindPassId = "RevRenderEngine.UnbindOrbitalAtmo";
        public const string Marker = "REV_RENDER_ENGINE_ORBITAL_ATMO_PATCH";
        public const string TargetRelPath = "Transparent/Atmosphere/AtmosphereGBuffer.hlsl";
        const string HeaderAnchor = "void __pixel_shader(";
        const string CallAnchor = "output = ComputeAtmosphere(input.V, input.position, frame_.Light.directionalLightVec, input.depth, input.native_depth, PASS_COUNT);";
        const string CallPatch = "output.rgb = RevApplyOrbitalAtmospherePolish(output.rgb, GetPlanetCenter(), RadiusAtmosphere, RadiusGround, PlanetScaleFactor, input.position, input.V, frame_.Light.directionalLightVec, IsDepthForeground(input.native_depth));";

        public static string PatchAtmosphereSource(string source, string hlsliBody)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(hlsliBody) ||
                hlsliBody.IndexOf("RevApplyOrbitalAtmospherePolish", StringComparison.Ordinal) < 0)
                return null;
            if (source.IndexOf(Marker, StringComparison.Ordinal) >= 0)
                return source;

            int headerAt = source.IndexOf(HeaderAnchor, StringComparison.Ordinal);
            if (headerAt < 0 || source.IndexOf(HeaderAnchor, headerAt + HeaderAnchor.Length, StringComparison.Ordinal) >= 0)
                return null;

            int callAt = source.IndexOf(CallAnchor, headerAt, StringComparison.Ordinal);
            if (callAt < 0 || source.IndexOf(CallAnchor, callAt + CallAnchor.Length, StringComparison.Ordinal) >= 0)
                return null;

            var sb = new StringBuilder(source.Length + hlsliBody.Length + 256);
            sb.Append(source, 0, headerAt);
            sb.AppendLine("// " + Marker);
            sb.AppendLine(hlsliBody);
            sb.AppendLine();
            sb.Append(source, headerAt, (callAt + CallAnchor.Length) - headerAt);
            sb.AppendLine();
            sb.Append("    ");
            sb.Append(CallPatch);
            sb.Append(source, callAt + CallAnchor.Length, source.Length - (callAt + CallAnchor.Length));
            return sb.ToString();
        }

        public static bool Register(string shaderDir, Action<string> log)
        {
            try
            {
                string path = Path.Combine(shaderDir, "OrbitalAtmospherePatch.hlsli");
                if (!File.Exists(path)) return false;
                string body = File.ReadAllText(path, Encoding.UTF8);
                bool ok = RenderBus.RegisterGuardedShaderPatch(PatchId, RenderEngineSlotMap.BusOwner, 44,
                    ShaderStageFilter.Pixel, TargetRelPath, (rel, src) => PatchAtmosphereSource(src, body),
                    "b6f470e1bc8076098865b7fb19cc6c6efd60d48aea20e409e6e33b0d806e1915");
                if (!ok && log != null)
                    log("OrbitalAtmospherePatch skipped (RevRenderBus guarded shader patch unavailable or SHA-256 mismatch).");
                return ok;
            }
            catch (Exception ex)
            {
                if (log != null) log("OrbitalAtmospherePatch registration failed: " + ex.Message);
                return false;
            }
        }

        public static void BindBeforeAtmosphere(StageContext sc, SharedRenderResources res, RenderEngineConfig cfg)
        {
            DxDeviceContext ctx = sc.DeviceContext;
            if (ctx == null || res == null || cfg == null)
                return;

            if (res.OrbitalAtmoCb == null)
            {
                var dev = RenderEngineHooks.GetDevice();
                if (dev == null || !res.EnsureDevice(dev) || res.OrbitalAtmoCb == null)
                    return;
            }

            bool active = cfg.Enabled && cfg.EnablePlanetLightingRealism && cfg.EnableOrbitalAtmospherePolish;
            var cb = new Vector4(active ? 1.0f : 0.0f, 0.0f, 0.0f, 0.0f);
            SharedRenderResources.UploadDynamicCb(ctx, res.OrbitalAtmoCb, ref cb);
            ctx.PixelShader.SetConstantBuffer(RenderEngineSlotMap.SlotLightExtCb, res.OrbitalAtmoCb);
        }

        public static void UnbindAfterAtmosphere(StageContext sc)
        {
            DxDeviceContext ctx = sc.DeviceContext;
            if (ctx == null)
                return;
            ctx.PixelShader.SetConstantBuffer(RenderEngineSlotMap.SlotLightExtCb, null);
            RenderEngineHooks.ResyncLightingPixelBindings(sc.RenderContext);
        }
    }
}
