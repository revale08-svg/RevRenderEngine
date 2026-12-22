// RevRenderEngine - Wave 4F BT-4: half-res emissive radiance + emitter depth prep (cs_5_0)
// Reduces each 2x2 full-res block of SE 1.211 GBuffer to one half-res emitter texel.
//   OutEmissiveHalf: .rgb = soft-clamped emissive radiance averaged across foreground pixels in the 2x2 block
//                    .a   = exact emitter linear depth (peak-emissive texel) when the block emits, else SkyLinearDepth
// Thin 1-px emissive strips (LCD/neon) keep their own depth via the peak-luma texel.
// Registers: b0 SsgiEmissivePrepCB, t0 GBuffer0, t1 GBuffer2, t2 DepthPyramid, u0 OutEmissiveHalf.

cbuffer SsgiEmissivePrepCB : register(b0)
{
    uint FullWidth;
    uint FullHeight;
    uint HalfWidth;
    uint HalfHeight;

    float BloomEmissiveness;
    float FireflyClampLuma;
    float SkyLinearDepth;
    float Pad0;
};

Texture2D<float4> GBuffer0Tex : register(t0);
Texture2D<float4> GBuffer2Tex : register(t1);
Texture2D<float2> DepthPyramidTex : register(t2);

RWTexture2D<float4> OutEmissiveHalf : register(u0);

// Soft luma knee at 75% of the clamp; asymptotically approaches maxLuma.
float3 SoftClampLuma(float3 c, float maxLuma)
{
    float luma = dot(c, float3(0.2126f, 0.7152f, 0.0722f));
    float knee = maxLuma * 0.75f;
    if (maxLuma > 1e-4f && luma > knee)
    {
        float range = max(maxLuma - knee, 1e-5f);
        float newLuma = knee + range * (1.0f - exp(-(luma - knee) / range));
        c *= newLuma / max(luma, 1e-6f);
    }
    return c;
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= HalfWidth || dtid.y >= HalfHeight)
        return;

    uint2 maxFull = uint2(FullWidth - 1u, FullHeight - 1u);

    float3 sumE = float3(0.0f, 0.0f, 0.0f);
    float count = 0.0f;

    float peakLuma = 0.0f;
    float peakZ = SkyLinearDepth;

    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        uint2 px = min(dtid.xy * 2u + uint2(i & 1u, i >> 1u), maxFull);
        float z = DepthPyramidTex.Load(int3(int2(px), 0)).r;
        if (z >= SkyLinearDepth * 0.98f || z <= 1e-4f)
            continue;

        float4 gb0 = GBuffer0Tex.Load(int3(int2(px), 0));
        float4 gb2 = GBuffer2Tex.Load(int3(int2(px), 0));

        float metalness = saturate(gb2.r);
        float emissive = max(gb2.b, 0.0f);
        float3 albedo = gb0.rgb * (1.0f - metalness);
        float3 e = max(albedo * (emissive * BloomEmissiveness), 0.0f);
        if (!all(isfinite(e)))
            e = float3(0.0f, 0.0f, 0.0f);

        sumE += e;
        count += 1.0f;

        float luma = dot(e, float3(0.2126f, 0.7152f, 0.0722f));
        if (luma > peakLuma)
        {
            peakLuma = luma;
            peakZ = z;
        }
    }

    if (count < 0.5f)
    {
        OutEmissiveHalf[dtid.xy] = float4(0.0f, 0.0f, 0.0f, SkyLinearDepth);
        return;
    }

    bool hasEmissive = peakLuma > 1e-5f;

    float3 avgE = SoftClampLuma(sumE / count, FireflyClampLuma);
    if (!all(isfinite(avgE)))
        avgE = float3(0.0f, 0.0f, 0.0f);

    OutEmissiveHalf[dtid.xy] = float4(avgE, hasEmissive ? peakZ : SkyLinearDepth);
}
