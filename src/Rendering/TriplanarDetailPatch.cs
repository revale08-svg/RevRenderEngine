using System;
using System.IO;
using System.Text;
using RevRenderBus;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Non-destructive RevRenderBus shader patch for GameContent/Shaders/Geometry/TriplanarSampling.hlsli (order 45, pixel stage).
    /// Route 5B: fused RandomTexture fetch sharing (3x->1x), single-tap skip branch, zero-weight axis pruning,
    /// Far1/2/3 double-sample collapse, quintic near/far blend and zero-fetch macro tonal breakup. Gated per material by TilingSetup._padding1; bit-identical vanilla when it is &lt;= 0.5.
    /// </summary>
    public static class TriplanarDetailPatch
    {
        public const string PatchId = "RevRenderEngine.TriplanarDetail";
        public const string Marker = "REV_RENDER_ENGINE_TRIPLANAR_DETAIL_PATCH";

        const string WrapperToken = "@@REV_WRAPPER@@";
        const string AnchorWeights = "return w / dot(w, 1);";
        const string AnchorHelpers = "struct SlicesInfo";
        const string AnchorDistanceStart = "TriplanarOutput SampleTriplanarDistance(";
        const string AnchorVanillaSignature = "void SampleTriplanar(TriplanarMaterialConstants material,TextureSet textureSet, TriplanarInterface triplanarInput,";
        const string AnchorWrapper = "void SampleTriplanarBranchedMip(";
        const string AnchorTangentSpace = "float3x3 TriplanarTangentSpace(";

        const string CallColorMetal = "SampleTriplanarGrad(textureSet.ColorMetal,";
        const string CallNormalGloss = "SampleTriplanarGrad(textureSet.NormalGloss,";
        const string CallExt = "SampleTriplanarGrad(textureSet.Ext,";

        static volatile bool _registered;

        public static bool IsRegistered { get { return _registered; } private set { _registered = value; } }

        public static void MarkUnregistered() { _registered = false; }

        /// <summary>
        /// Pure string transform verified offline in unit and WARP shader gates.
        /// Returns null if input is empty, already patched, or ANY anchor is missing (fail-closed: vanilla shader is used).
        /// </summary>
        public static string PatchTriplanarSamplingSource(string source, string hlsliCode)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(hlsliCode))
                return null;
            if (source.IndexOf(Marker, StringComparison.Ordinal) >= 0)
                return null;

            int tokenIdx = hlsliCode.IndexOf(WrapperToken, StringComparison.Ordinal);
            if (tokenIdx < 0)
                return null;
            string helpers = hlsliCode.Substring(0, tokenIdx);
            string fusedBody = hlsliCode.Substring(tokenIdx + WrapperToken.Length);

            int weightsIdx = source.IndexOf(AnchorWeights, StringComparison.Ordinal);
            int helpersIdx = source.IndexOf(AnchorHelpers, StringComparison.Ordinal);
            int distStart = source.IndexOf(AnchorDistanceStart, StringComparison.Ordinal);
            if (weightsIdx < 0 || helpersIdx < 0 || distStart < 0)
                return null;
            int vanillaIdx = source.IndexOf(AnchorVanillaSignature, distStart, StringComparison.Ordinal);
            if (vanillaIdx < 0)
                return null;
            int wrapperIdx = source.IndexOf(AnchorWrapper, vanillaIdx, StringComparison.Ordinal);
            if (wrapperIdx < 0)
                return null;
            int tangentIdx = source.IndexOf(AnchorTangentSpace, wrapperIdx, StringComparison.Ordinal);
            if (tangentIdx < 0)
                return null;
            // Layout must be: weights < helpers < SampleTriplanarDistance < SampleTriplanar < BranchedMip < TriplanarTangentSpace.
            if (!(weightsIdx < helpersIdx && helpersIdx < distStart))
                return null;

            // Fail-closed check: confirm Keen's vanilla SampleTriplanarDistance still matches expected 4 Grad call sites.
            string distance = source.Substring(distStart, vanillaIdx - distStart);
            if (CountOccurrences(distance, CallColorMetal) != 1 ||
                CountOccurrences(distance, CallNormalGloss) != 1 ||
                CountOccurrences(distance, CallExt) != 2)
                return null;

            var sb = new StringBuilder(source.Length + hlsliCode.Length + 1024);

            // [0, weights): untouched; NaN-safe denominator without clamping valid TRIPLANAR_STEEP_WEIGHTS (w^16 ~ 1e-25).
            sb.Append(source, 0, weightsIdx);
            sb.Append("float revWsum = dot(w, 1); float3 revAn = abs(n); return revWsum > 0.0f ? (w / revWsum) : (revAn / max(dot(revAn, 1), 1e-6f));");
            int afterWeights = weightsIdx + AnchorWeights.Length;

            // (weights, SlicesInfo): untouched; then PART 1 helpers before SlicesInfo.
            sb.Append(source, afterWeights, helpersIdx - afterWeights);
            sb.AppendLine("// " + Marker);
            sb.AppendLine(helpers);
            sb.AppendLine();

            // [SlicesInfo, SampleTriplanarDistance): untouched; then PART 2 fused Distance..Branched body.
            sb.Append(source, helpersIdx, distStart - helpersIdx);
            sb.AppendLine(fusedBody);
            sb.AppendLine();
            sb.Append(source, tangentIdx, source.Length - tangentIdx);
            return sb.ToString();
        }

        public static bool Register(string shaderDir, Action<string> log)
        {
            string hlsliPath = Path.Combine(shaderDir, "TriplanarDetailPatch.hlsli");
            if (!File.Exists(hlsliPath))
            {
                if (log != null) log("TriplanarDetailPatch skipped: missing " + hlsliPath);
                return false;
            }

            string hlsliBody = File.ReadAllText(hlsliPath, Encoding.UTF8);
            if (RenderBus.RegisterGuardedShaderPatch(PatchId, RenderEngineSlotMap.BusOwner, 45,
                ShaderStageFilter.Pixel, "Geometry/TriplanarSampling.hlsli",
                (rel, src) => PatchTriplanarSamplingSource(src, hlsliBody),
                "7ebab2eff811483cb1148680723fde4f1e0d16ff0c1de7edf9b78ce5574f2a17"))
            {
                IsRegistered = true;
                return true;
            }
            RenderBus.RegisterShaderPatch(
                id: PatchId,
                owner: RenderEngineSlotMap.BusOwner,
                order: 45,
                stages: ShaderStageFilter.Pixel,
                targetRelPath: "Geometry/TriplanarSampling.hlsli",
                transform: (rel, src) => PatchTriplanarSamplingSource(src, hlsliBody));
            IsRegistered = true;
            return true;
        }

        static int CountOccurrences(string text, string value)
        {
            int count = 0;
            int at = 0;
            while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
            {
                count++;
                at += value.Length;
            }
            return count;
        }
    }
}
