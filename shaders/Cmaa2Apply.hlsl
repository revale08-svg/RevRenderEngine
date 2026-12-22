// RevRenderEngine - CMAA2 Pass 3: Conservative Color Apply (cs_5_0)
// Applies sub-pixel area blends in gamma-correct linear light while leaving non-edge pixels bit-identical.

cbuffer Cmaa2CB : register(b0)
{
    uint Width;
    uint Height;
    float InvWidth;
    float InvHeight;

    float EdgeThreshold;
    float LocalContrastAdapt;
    uint MaxSearchSteps;
    float DebugMode;
};

Texture2D<float4> SourceTex : register(t0);
Texture2D<float4> BlendMetaTex : register(t1);
Texture2D<uint> EdgesTex : register(t2);

RWTexture2D<unorm float4> OutColorTex : register(u0);

float3 SrgbToLinearApprox(float3 c)
{
    return c * (c * (c * 0.305306011f + 0.682171111f) + 0.012522878f);
}

float3 LinearToSrgbApprox(float3 c)
{
    c = max(c, 0.0f);
    float3 s1 = sqrt(c);
    float3 s2 = sqrt(s1);
    float3 s3 = sqrt(s2);
    return saturate(0.662002687f * s1 + 0.684122060f * s2 - 0.323583601f * s3 - 0.0225411470f * c);
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Width || dtid.y >= Height)
        return;

    int2 p = int2(dtid.xy);
    float4 src = SourceTex.Load(int3(p, 0));
    float4 meta = BlendMetaTex.Load(int3(p, 0));

    // Debug overlay mode 3 = CMAA2 edges & Z/L shape classification
    if (DebugMode > 2.5f && DebugMode < 3.5f)
    {
        uint e = EdgesTex.Load(int3(p, 0));
        if (meta.b > 0.005f)
        {
            float3 col = (meta.a > 0.75f) ? float3(0.0f, 1.0f, 0.85f) : float3(1.0f, 0.75f, 0.1f);
            OutColorTex[dtid.xy] = float4(lerp(src.rgb * 0.35f, col, saturate(meta.b * 2.0f + 0.35f)), 1.0f);
        }
        else if (e != 0u)
        {
            OutColorTex[dtid.xy] = float4(lerp(src.rgb * 0.35f, float3(0.9f, 0.2f, 0.5f), 0.65f), 1.0f);
        }
        else
        {
            OutColorTex[dtid.xy] = float4(src.rgb * 0.35f, 1.0f);
        }
        return;
    }

    float weight = meta.b;
    if (weight <= 0.002f)
    {
        // Bit-identical pass-through on flat interiors, crisp HUD/text, and sharp 90-degree corners
        OutColorTex[dtid.xy] = float4(src.rgb, 1.0f);
        return;
    }

    int2 dir = int2(round(meta.r * 2.0f - 1.0f), round(meta.g * 2.0f - 1.0f));
    int2 np = clamp(p + dir, int2(0, 0), int2(int(Width) - 1, int(Height) - 1));
    float3 neighbor = SourceTex.Load(int3(np, 0)).rgb;

    // Linear-light blend avoids dark fringes along bright-on-dark ship edges
    float3 linC = SrgbToLinearApprox(src.rgb);
    float3 linN = SrgbToLinearApprox(neighbor);
    float3 blended = LinearToSrgbApprox(lerp(linC, linN, saturate(weight)));

    OutColorTex[dtid.xy] = float4(blended, 1.0f);
}
