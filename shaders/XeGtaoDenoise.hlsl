// RevRenderEngine - Edge-Aware Bilateral Spatial Denoiser for XeGTAO & Bent Normals (cs_5_0)
// 3x3 cross-bilateral filter using relative depth & normal edge-stopping weights.
// Preserves sharp 90-degree block corners and eliminates foreground/sky halo bleed.

cbuffer XeGtaoDenoiseCB : register(b0)
{
    uint Width;
    uint Height;
    float InvWidth;
    float InvHeight;

    float DepthEdgeSensitivity;
    float NormalEdgePower;
    float SkyLinearDepth;
    float DebugMode;
};

Texture2D<float> RawAoTex : register(t0);
Texture2D<float4> RawBentNormalTex : register(t1);
Texture2D<float2> DepthMip0Tex : register(t2);
Texture2D<float4> GBuffer1Tex : register(t3);

RWTexture2D<unorm float> OutAo : register(u0);
RWTexture2D<unorm float4> OutBentNormal : register(u1);

float3 UnpackSeViewNormal(float2 enc)
{
    float2 fenc = enc * 4.0f - 2.0f;
    float f = dot(fenc, fenc);
    float g = sqrt(max(1.0f - f * 0.25f, 0.0f));
    return normalize(float3(fenc * g, 1.0f - f * 0.5f));
}

float3 UnpackOctahedral(float2 enc)
{
    float2 f = enc * 2.0f - 1.0f;
    float3 n = float3(f.x, f.y, 1.0f - abs(f.x) - abs(f.y));
    if (n.z < 0.0f)
    {
        float2 s = float2(n.x >= 0.0f ? 1.0f : -1.0f, n.y >= 0.0f ? 1.0f : -1.0f);
        n.xy = (1.0f - abs(n.yx)) * s;
    }
    return normalize(n);
}

float2 PackOctahedral(float3 n)
{
    float len = length(n);
    if (len < 1e-6f)
        return float2(0.5f, 0.5f);
    n /= len;
    float l1 = abs(n.x) + abs(n.y) + abs(n.z);
    float2 oct = n.xy / max(l1, 1e-6f);
    if (n.z < 0.0f)
    {
        float2 s = float2(oct.x >= 0.0f ? 1.0f : -1.0f, oct.y >= 0.0f ? 1.0f : -1.0f);
        oct = (1.0f - abs(oct.yx)) * s;
    }
    return oct * 0.5f + 0.5f;
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Width || dtid.y >= Height)
        return;

    int2 center = int2(dtid.xy);
    float centerZ = DepthMip0Tex.Load(int3(center, 0)).r;
    float centerAo = RawAoTex.Load(int3(center, 0));
    float4 centerBentPacked = RawBentNormalTex.Load(int3(center, 0));

    if (centerZ >= SkyLinearDepth * 0.98f || centerBentPacked.a < 0.5f)
    {
        OutAo[dtid.xy] = 1.0f;
        OutBentNormal[dtid.xy] = float4(0.5f, 0.5f, 1.0f, 0.0f);
        return;
    }

    float3 centerN = UnpackSeViewNormal(GBuffer1Tex.Load(int3(center, 0)).xy);
    float3 centerBent = UnpackOctahedral(centerBentPacked.xy);

    float aoAcc = centerAo * 2.0f;
    float3 bentAcc = centerBent * 2.0f;
    float confAcc = centerBentPacked.b * 2.0f;
    float wSum = 2.0f;

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0)
                continue;

            int2 sp = clamp(center + int2(dx, dy), int2(0, 0), int2(int(Width) - 1, int(Height) - 1));
            float sz = DepthMip0Tex.Load(int3(sp, 0)).r;
            if (sz >= SkyLinearDepth * 0.98f)
                continue;

            float relDepth = abs(sz - centerZ) / max(centerZ * 0.025f, 0.025f);
            float wDepth = exp(-relDepth * DepthEdgeSensitivity);
            if (wDepth < 0.01f)
                continue;

            float3 sn = UnpackSeViewNormal(GBuffer1Tex.Load(int3(sp, 0)).xy);
            float wNorm = pow(saturate(dot(centerN, sn)), NormalEdgePower);
            float wSpatial = (dx == 0 || dy == 0) ? 1.0f : 0.65f;
            float w = wDepth * wNorm * wSpatial;

            float4 sbPacked = RawBentNormalTex.Load(int3(sp, 0));
            if (sbPacked.a < 0.5f)
                continue;

            aoAcc += RawAoTex.Load(int3(sp, 0)) * w;
            bentAcc += UnpackOctahedral(sbPacked.xy) * w;
            confAcc += sbPacked.b * w;
            wSum += w;
        }
    }

    float finalAo = saturate(aoAcc / max(wSum, 1e-4f));
    float3 finalBent = (length(bentAcc) > 1e-5f) ? normalize(bentAcc) : centerBent;
    float finalConf = saturate(confAcc / max(wSum, 1e-4f));

    OutAo[dtid.xy] = finalAo;
    OutBentNormal[dtid.xy] = float4(PackOctahedral(finalBent), finalConf, 1.0f);
}
