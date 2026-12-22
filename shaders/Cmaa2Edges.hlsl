// RevRenderEngine - CMAA2 Pass 1: Perceptual Edge Detection (cs_5_0)
// Operates on post-tonemap sRGB LDR frame from SE 1.211 MyToneMapping.
// Writes packed 4-bit edge mask (bit0=Right, bit1=Bottom, bit2=Left, bit3=Top) to R8_UInt.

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
RWTexture2D<uint> OutEdgesTex : register(u0);

float3 LoadSrgbClamped(int2 xy)
{
    int2 c = clamp(xy, int2(0, 0), int2(int(Width) - 1, int(Height) - 1));
    return SourceTex.Load(int3(c, 0)).rgb;
}

// Perceptual sRGB color distance (Intel CMAA2 RGB delta weighting)
float EdgeContrast(float3 a, float3 b)
{
    float3 d = abs(a - b);
    // Weighted perceptual norm catches chromatic edges (e.g. red alert on dark grey) and luma edges alike
    float lumaD = dot(d, float3(0.299f, 0.587f, 0.114f));
    float maxCh = max(d.r, max(d.g, d.b));
    return max(lumaD, maxCh * 0.75f);
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Width || dtid.y >= Height)
        return;

    int2 p = int2(dtid.xy);
    float3 cC = LoadSrgbClamped(p);
    float3 cR = LoadSrgbClamped(p + int2(1, 0));
    float3 cB = LoadSrgbClamped(p + int2(0, 1));
    float3 cL = LoadSrgbClamped(p + int2(-1, 0));
    float3 cT = LoadSrgbClamped(p + int2(0, -1));

    float eR = EdgeContrast(cC, cR);
    float eB = EdgeContrast(cC, cB);
    float eL = EdgeContrast(cC, cL);
    float eT = EdgeContrast(cC, cT);

    // Local contrast adaptation suppresses gentle gradients & film grain while preserving crisp silhouette edges
    float localMax = max(max(eR, eB), max(eL, eT));
    float adaptThresh = max(EdgeThreshold, localMax * LocalContrastAdapt);

    // Also inspect 1-step perpendicular neighbor contrast for each primary edge (Right & Bottom)
    float3 cRT = LoadSrgbClamped(p + int2(1, -1));
    float3 cRB = LoadSrgbClamped(p + int2(1, 1));
    float3 cLB = LoadSrgbClamped(p + int2(-1, 1));

    float maxNearR = max(max(eT, eB), max(EdgeContrast(cR, cRT), EdgeContrast(cR, cRB)));
    float maxNearB = max(max(eL, eR), max(EdgeContrast(cB, cLB), EdgeContrast(cB, cRB)));

    uint mask = 0u;
    if (eR > max(EdgeThreshold, maxNearR * LocalContrastAdapt)) mask |= 1u; // Right edge
    if (eB > max(EdgeThreshold, maxNearB * LocalContrastAdapt)) mask |= 2u; // Bottom edge
    if (eL > adaptThresh) mask |= 4u;                                       // Left edge
    if (eT > adaptThresh) mask |= 8u;                                       // Top edge

    OutEdgesTex[dtid.xy] = mask;
}
