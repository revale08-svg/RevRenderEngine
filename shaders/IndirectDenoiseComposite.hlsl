// RevRenderEngine - Wave 4F BT-4: joint-bilateral indirect denoise (cs_5_0) + full-res composite (vs_5_0 / ps_5_0)
// One shared register map for all entry points (no conflicts):
//   t0 SsgiTex (R11G11B10, raw in CSDenoise / denoised in PSComposite)   t1 SsrTex (RGBA16F, raw / denoised)
//   t2 DepthPyramidTex   t3 GBuffer0   t4 GBuffer1 (exact receiver normal)   t5 GBuffer2 (exact metalness/gloss)
//   t6 DenoisedAoTex   s0 PointClamp  s1 LinearClamp   u0 OutDenoisedSsgi (R11G11B10)  u1 OutDenoisedSsr (RGBA16F)

cbuffer IndirectCompositeCB : register(b0)
{
    uint FullWidth;
    uint FullHeight;
    uint HalfWidth;
    uint HalfHeight;

    float InvFullWidth;
    float InvFullHeight;
    float InvHalfWidth;
    float InvHalfHeight;

    float InvProj11;
    float InvProj22;
    float Proj31;
    float Proj32;

    float SsgiWeight;
    float SsrWeight;
    float SkyLinearDepth;
    float DebugMode;

    float SsrGlossThreshold;
    float Pad0;
    float Pad1;
    float Pad2;
};

Texture2D<float3> SsgiTex : register(t0);
Texture2D<float4> SsrTex : register(t1);
Texture2D<float2> DepthPyramidTex : register(t2);
Texture2D<float4> GBuffer0Tex : register(t3);
Texture2D<float4> GBuffer1Tex : register(t4);
Texture2D<float4> GBuffer2Tex : register(t5);
Texture2D<float> DenoisedAoTex : register(t6);
SamplerState PointClampSampler : register(s0);
SamplerState LinearClampSampler : register(s1);

RWTexture2D<float3> OutDenoisedSsgi : register(u0);
RWTexture2D<float4> OutDenoisedSsr : register(u1);

float3 UnpackSeViewNormal(float2 enc)
{
    float2 fenc = enc * 4.0f - 2.0f;
    float f = dot(fenc, fenc);
    float g = sqrt(max(1.0f - f * 0.25f, 0.0f));
    float3 n;
    n.xy = fenc * g;
    n.z = 1.0f - f * 0.5f;
    return normalize(n);
}

float3 ReconstructViewPos(float2 uv, float linearZ)
{
    float vx = ((uv.x * 2.0f - 1.0f) + Proj31) * InvProj11 * linearZ;
    float vy = ((1.0f - uv.y * 2.0f) + Proj32) * InvProj22 * linearZ;
    return float3(vx, vy, -linearZ);
}

float3 SanitizeRgb(float3 c)
{
    return all(isfinite(c)) ? clamp(c, 0.0f, 1e4f) : float3(0.0f, 0.0f, 0.0f);
}

// pow(saturate(d), 8) without pow()
float Pow8(float d)
{
    float d2 = d * d;
    float d4 = d2 * d2;
    return d4 * d4;
}

float DepthEdgeWeight(float zC, float zN)
{
    return exp(-abs(zN - zC) / (0.045f * zC + 0.025f));
}

bool IsFg(float z)
{
    return z < SkyLinearDepth * 0.98f && z > 1e-4f;
}

[numthreads(8, 8, 1)]
void CSDenoise(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= HalfWidth || dtid.y >= HalfHeight)
        return;

    int2 halfMax = int2(int(HalfWidth) - 1, int(HalfHeight) - 1);
    int2 fullMax = int2(int(FullWidth) - 1, int(FullHeight) - 1);
    int2 hp = int2(dtid.xy);

    bool doSsgi = SsgiWeight > 0.0f;
    bool doSsr = SsrWeight > 0.0f;

    int2 fp = min(hp * 2, fullMax);
    float zC = DepthPyramidTex.Load(int3(fp, 0)).r;

    if (!IsFg(zC) || (!doSsgi && !doSsr))
    {
        if (doSsgi)
            OutDenoisedSsgi[dtid.xy] = float3(0.0f, 0.0f, 0.0f);
        if (doSsr)
            OutDenoisedSsr[dtid.xy] = float4(0.0f, 0.0f, 0.0f, 0.0f);
        return;
    }

    float3 rawSsgi = doSsgi ? SsgiTex.Load(int3(hp, 0)) : float3(0.0f, 0.0f, 0.0f);
    float4 rawSsr = doSsr ? SsrTex.Load(int3(hp, 0)) : float4(0.0f, 0.0f, 0.0f, 0.0f);

    float3 nC = UnpackSeViewNormal(GBuffer1Tex.Load(int3(fp, 0)).xy);
    float gC = saturate(GBuffer2Tex.Load(int3(fp, 0)).g);

    // Matte receivers carry no SSR: skip the SSR gather entirely
    bool ssrReceiver = doSsr && (gC > SsrGlossThreshold);

    float3 ssgiAcc = float3(0.0f, 0.0f, 0.0f);
    float wGiSum = 0.0f;
    float3 ssrRgb = float3(0.0f, 0.0f, 0.0f);
    float ssrWc = 0.0f;
    float wSsrSum = 0.0f;

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 np = clamp(hp + int2(dx, dy), int2(0, 0), halfMax);
            int2 nfp = min(np * 2, fullMax);
            float zN = DepthPyramidTex.Load(int3(nfp, 0)).r;
            if (!IsFg(zN))
                continue;

            float3 nN = UnpackSeViewNormal(GBuffer1Tex.Load(int3(nfp, 0)).xy);
            float spatial = (dx == 0 ? 2.0f : 1.0f) * (dy == 0 ? 2.0f : 1.0f);
            float wGi = spatial * DepthEdgeWeight(zC, zN) * Pow8(saturate(dot(nC, nN)));

            if (doSsgi)
            {
                ssgiAcc += SsgiTex.Load(int3(np, 0)) * wGi;
                wGiSum += wGi;
            }
            if (ssrReceiver)
            {
                float gN = saturate(GBuffer2Tex.Load(int3(nfp, 0)).g);
                float wSsr = (gN > SsrGlossThreshold) ? (wGi * exp(-abs(gC - gN) * 12.0f)) : 0.0f;
                float4 r = SsrTex.Load(int3(np, 0));
                float wc = wSsr * r.a;
                ssrRgb += r.rgb * wc;
                ssrWc += wc;
                wSsrSum += wSsr;
            }
        }
    }

    float3 outSsgi = rawSsgi;
    float4 outSsr = rawSsr;
    if (doSsgi && wGiSum > 1e-6f)
        outSsgi = ssgiAcc / wGiSum;
    if (doSsr)
    {
        if (!ssrReceiver)
            outSsr = float4(0.0f, 0.0f, 0.0f, 0.0f);
        else if (wSsrSum > 1e-6f)
            outSsr = float4(ssrRgb / max(ssrWc, 1e-6f), ssrWc / wSsrSum);
    }

    if (doSsgi)
        OutDenoisedSsgi[dtid.xy] = outSsgi;
    if (doSsr)
        OutDenoisedSsr[dtid.xy] = outSsr;
}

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

float4 PSComposite(VsOut input) : SV_Target0
{
    int2 fullMax = int2(int(FullWidth) - 1, int(FullHeight) - 1);
    int2 halfMax = int2(int(HalfWidth) - 1, int(HalfHeight) - 1);
    int2 px = clamp(int2(input.Pos.xy), int2(0, 0), fullMax);

    float centerZ = DepthPyramidTex.Load(int3(px, 0)).r;
    if (!IsFg(centerZ))
        return float4(0.0f, 0.0f, 0.0f, 0.0f);

    float2 uv = (float2(px) + 0.5f) * float2(InvFullWidth, InvFullHeight);
    float4 gb0 = GBuffer0Tex.Load(int3(px, 0));
    float4 gb1 = GBuffer1Tex.Load(int3(px, 0));
    float4 gb2 = GBuffer2Tex.Load(int3(px, 0));
    float ao = saturate(DenoisedAoTex.SampleLevel(PointClampSampler, uv, 0.0f));

    float metalness = saturate(gb2.r);
    float gloss = saturate(gb2.g);
    float3 viewNormal = UnpackSeViewNormal(gb1.xy);

    float3 viewPos = ReconstructViewPos(uv, centerZ);
    float3 viewVec = normalize(-viewPos);

    // 2x2 joint bilateral upsample on the exact integer half-res lattice (half texel h sits at full pixel 2h)
    float2 hf = float2(px) * 0.5f;
    float2 hBase = floor(hf);
    float2 hFrac = hf - hBase;
    int2 hp0 = int2(hBase);

    float3 ssgiAcc = float3(0.0f, 0.0f, 0.0f);
    float wGiSum = 0.0f;
    float3 ssrAccRgb = float3(0.0f, 0.0f, 0.0f);
    float ssrWc = 0.0f;
    float ssrAccConf = 0.0f;
    float wSsrSum = 0.0f;

    bool doSsgi = SsgiWeight > 0.0001f;
    bool doSsr = SsrWeight > 0.0001f && (gloss > SsrGlossThreshold);

    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        int2 off = int2(int(i & 1u), int(i >> 1u));
        int2 hp = clamp(hp0 + off, int2(0, 0), halfMax);
        float bw = ((off.x == 0) ? (1.0f - hFrac.x) : hFrac.x) * ((off.y == 0) ? (1.0f - hFrac.y) : hFrac.y);

        int2 nfp = min(hp * 2, fullMax);
        float zN = DepthPyramidTex.Load(int3(nfp, 0)).r;
        if (!IsFg(zN))
            continue;

        float3 nN = UnpackSeViewNormal(GBuffer1Tex.Load(int3(nfp, 0)).xy);
        float wGi = bw * DepthEdgeWeight(centerZ, zN) * Pow8(saturate(dot(viewNormal, nN)));

        if (doSsgi)
        {
            float3 s = SsgiTex.Load(int3(hp, 0));
            ssgiAcc += s * wGi;
            wGiSum += wGi;
        }

        if (doSsr)
        {
            float gN = saturate(GBuffer2Tex.Load(int3(nfp, 0)).g);
            float wSsr = (gN > SsrGlossThreshold) ? (wGi * exp(-abs(gloss - gN) * 12.0f)) : 0.0f;
            float4 r = SsrTex.Load(int3(hp, 0));
            float wc = wSsr * r.a;
            ssrAccRgb += r.rgb * wc;
            ssrWc += wc;
            ssrAccConf += wc;
            wSsrSum += wSsr;
        }
    }

    // No fallback to unfiltered neighbors: silhouette taps with zero weight contribute nothing
    float3 ssgiIrrad = (wGiSum > 1e-4f) ? (ssgiAcc / wGiSum) : float3(0.0f, 0.0f, 0.0f);
    float3 ssrColor = (ssrWc > 1e-5f) ? (ssrAccRgb / ssrWc) : float3(0.0f, 0.0f, 0.0f);
    float ssrConf = (wSsrSum > 1e-4f) ? (ssrAccConf / wSsrSum) : 0.0f;

    float3 albedo = gb0.rgb * (1.0f - metalness);
    float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), gb0.rgb, metalness);
    float om = 1.0f - saturate(dot(viewNormal, viewVec));
    float om2 = om * om;
    float om5 = om2 * om2 * om;
    float3 F = f0 + (max(float3(gloss, gloss, gloss), f0) - f0) * om5;

    float glossGate = smoothstep(SsrGlossThreshold, max(min(SsrGlossThreshold + 0.15f, 0.95f), SsrGlossThreshold + 1e-3f), gloss);
    float3 ssgiAdd = (SsgiWeight > 0.0001f) ? (ssgiIrrad * albedo * SsgiWeight) : float3(0.0f, 0.0f, 0.0f);
    float3 ssrAdd = (SsrWeight > 0.0001f && gloss > SsrGlossThreshold) ? (ssrColor * F * saturate(ssrConf) * glossGate * SsrWeight * lerp(0.55f, 1.0f, ao)) : float3(0.0f, 0.0f, 0.0f);

    if (DebugMode > 4.5f && DebugMode < 5.5f)
        return float4(SanitizeRgb(ssgiAdd), 1.0f);
    if (DebugMode > 5.5f && DebugMode < 6.5f)
        return float4(SanitizeRgb(ssrAdd), 1.0f);

    return float4(SanitizeRgb(ssgiAdd + ssrAdd), 0.0f);
}
