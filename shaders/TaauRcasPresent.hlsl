// RevRenderEngine - Route 2b: AMD FidelityFX RCAS sharpen + format-safe present (vs_5_0 / ps_5_0)
// Reads the freshly resolved native history, sharpens, optionally sRGB-encodes, writes Keen's backbuffer RTV.
// The sharpened result is never written back into history.

cbuffer TaauRcasCB : register(b1)
{
    uint NativeWidth;
    uint NativeHeight;
    float InvNativeWidth;
    float InvNativeHeight;

    float Sharpness;
    float EncodeSrgb;
    float DebugMode;
    float Pad0;
};

Texture2D<float4> ResolvedHistoryTex : register(t0);

struct VsOut
{
    float4 Pos : SV_Position;
};

VsOut VSMain(uint vid : SV_VertexID)
{
    VsOut o;
    float2 uv = float2((vid << 1u) & 2u, vid & 2u);
    o.Pos = float4(uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f), 0.0f, 1.0f);
    return o;
}

float3 LinearToSrgb(float3 c)
{
    c = saturate(c);
    float3 lo = c * 12.92f;
    float3 hi = 1.055f * pow(c, 1.0f / 2.4f) - 0.055f;
    return lerp(hi, lo, step(c, 0.0031308f));
}

float3 LoadClamped(int2 p, int2 maxP)
{
    return max(ResolvedHistoryTex.Load(int3(clamp(p, int2(0, 0), maxP), 0)).rgb, 0.0f);
}

float4 PSMain(VsOut input) : SV_Target0
{
    int2 maxP = int2(NativeWidth - 1u, NativeHeight - 1u);
    int2 p = int2(input.Pos.xy);

    float3 cLin = saturate(LoadClamped(p, maxP));
    float3 nLin = saturate(LoadClamped(p + int2(0, -1), maxP));
    float3 sLin = saturate(LoadClamped(p + int2(0, 1), maxP));
    float3 eLin = saturate(LoadClamped(p + int2(1, 0), maxP));
    float3 wLin = saturate(LoadClamped(p + int2(-1, 0), maxP));

    // Perceptual-domain AMD FidelityFX RCAS (sqrt approximates gamma 2.0 so dark shadows sharpen evenly alongside highlights).
    float3 c = sqrt(cLin);
    float3 n = sqrt(nLin);
    float3 s = sqrt(sLin);
    float3 e = sqrt(eLin);
    float3 w = sqrt(wLin);

    float3 min5 = min(min(min(n, s), min(e, w)), c);
    float3 max5 = max(max(max(n, s), max(e, w)), c);

    // Exact AMD FsrRcasF anti-ringing lobe including center pixel c.
    float3 hitMin = min5 / max(4.0f * max5, 1e-5f);
    float3 hitMax = (1.0f - max5) / max(4.0f - 4.0f * min5, 1e-5f);
    float3 lobe3 = -min(hitMin, hitMax);
    float lobe = max(lobe3.r, max(lobe3.g, lobe3.b));
    lobe = clamp(lobe, -0.1875f, 0.0f) * Sharpness;

    float3 sharpPerc = saturate((c + lobe * (n + s + e + w)) / (1.0f + 4.0f * lobe));
    // Dark silhouettes: sharpen luminance, not channels independently. A positive
    // common scale preserves hue and cannot turn a cyan sole into a red fringe.
    float centerLuma = dot(c, float3(0.25f, 0.5f, 0.25f));
    float neighborsLuma = dot(n + s + e + w, float3(0.25f, 0.5f, 0.25f));
    float sharpLuma = max((centerLuma + lobe * neighborsLuma) / (1.0f + 4.0f * lobe), 0.0f);
    float3 sharpLumaPerc = saturate(c * (sharpLuma / max(centerLuma, 1e-6f)));
    float lumaW = 1.0f - smoothstep(0.06f, 0.16f, min(cLin.r, min(cLin.g, cLin.b)));
    sharpPerc = lerp(sharpPerc, sharpLumaPerc, lumaW);
    // Preserve the center hue's channel ordering after the smooth blend. This
    // branchless fallback removes one-UNorm rainbow rims at neutral/cyan edges.
    float orderMismatch = 0.0f;
    orderMismatch = max(orderMismatch, step(0.0f, c.g - c.r) * step(0.0f, sharpPerc.r - sharpPerc.g));
    orderMismatch = max(orderMismatch, step(0.0f, c.r - c.g) * step(0.0f, sharpPerc.g - sharpPerc.r));
    orderMismatch = max(orderMismatch, step(0.0f, c.b - c.g) * step(0.0f, sharpPerc.g - sharpPerc.b));
    orderMismatch = max(orderMismatch, step(0.0f, c.g - c.b) * step(0.0f, sharpPerc.b - sharpPerc.g));
    orderMismatch = max(orderMismatch, step(0.0f, c.b - c.r) * step(0.0f, sharpPerc.r - sharpPerc.b));
    orderMismatch = max(orderMismatch, step(0.0f, c.r - c.b) * step(0.0f, sharpPerc.b - sharpPerc.r));
    sharpPerc = lerp(sharpPerc, sharpLumaPerc, saturate(orderMismatch));
    float3 rgb = sharpPerc * sharpPerc;
    if (EncodeSrgb > 0.5f)
        rgb = LinearToSrgb(rgb);
    return float4(rgb, 1.0f);
}
