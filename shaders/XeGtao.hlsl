// RevRenderEngine - Ground-Truth Ambient Occlusion + Analytic Bent Normals (XeGTAO, cs_5_0)
// Based on Jimenez et al. (2016) "Practical Real-Time Strategies for Accurate Indirect Occlusion".
// Reads 5-mip linear depth pyramid (t0) and SE 1.211 GBuffer1 spheremap view normals (t1).
// Outputs raw AO (u0, R8_UNorm) and octahedral view-space Bent Normals + confidence (u1, R8G8B8A8_UNorm).

cbuffer XeGtaoCB : register(b0)
{
    uint Width;
    uint Height;
    float InvWidth;
    float InvHeight;

    float InvProj11;
    float InvProj22;
    float EffectRadius;
    float FalloffRange;

    float Strength;
    float ThinOccluderComp;
    float SampleDistributionPower;
    float SkyLinearDepth;

    uint SliceCount;
    uint StepsPerSlice;
    float RadiusPixelsCap;
    float DebugMode;

    float Proj31;
    float Proj32;
    float Pad0;
    float Pad1;
};

Texture2D<float2> DepthPyramid : register(t0);
Texture2D<float4> GBuffer1Tex : register(t1);
SamplerState PointClampSampler : register(s0);

RWTexture2D<unorm float> OutRawAo : register(u0);
RWTexture2D<unorm float4> OutRawBentNormal : register(u1);

static const float kPi = 3.14159265359f;
static const float kHalfPi = 1.57079632679f;

// Exact SE 1.211 VertexTransformations.hlsli unpack_normals2 (Aras Spheremap Transform)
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

// Reconstruct right-handed view-space position (camera at origin looking down -Z)
float3 ReconstructViewPos(float2 uv, float linearDepth)
{
    float vx = ((uv.x * 2.0f - 1.0f) + Proj31) * InvProj11 * linearDepth;
    float vy = ((1.0f - uv.y * 2.0f) + Proj32) * InvProj22 * linearDepth;
    return float3(vx, vy, -linearDepth);
}

// Fast accurate acos approximation (Jimenez / Lagarde)
float FastAcos(float x)
{
    float ax = abs(clamp(x, -1.0f, 1.0f));
    float res = -0.156583f * ax + kHalfPi;
    res *= sqrt(max(0.0f, 1.0f - ax));
    return (x >= 0.0f) ? res : (kPi - res);
}

// Octahedral packing matching RenderEngineMath.PackOctahedral & BentNormalLightDir.hlsli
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
        float2 signNotZero = float2(oct.x >= 0.0f ? 1.0f : -1.0f, oct.y >= 0.0f ? 1.0f : -1.0f);
        oct = (1.0f - abs(oct.yx)) * signNotZero;
    }
    return oct * 0.5f + 0.5f;
}

// Deterministic 4x4 spatial interleaved noise (Jimenez 2016) — zero temporal flicker
float2 SpatialNoise4x4(uint2 pix)
{
    float angle = (1.0f / 16.0f) * ((((pix.x + pix.y) & 3u) << 2u) + (pix.x & 3u));
    float stepOff = 0.25f * float((pix.y - pix.x) & 3u);
    return float2(angle, stepOff);
}

// Analytic cosine-weighted visibility integral over [h1, h2] around projected normal angle n
float IntegrateArcCosine(float h1, float h2, float n)
{
    float cosN = cos(n);
    float sinN = sin(n);
    float a1 = -cos(2.0f * h1 - n) + cosN + 2.0f * h1 * sinN;
    float a2 = -cos(2.0f * h2 - n) + cosN + 2.0f * h2 * sinN;
    return 0.25f * (a1 + a2);
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Width || dtid.y >= Height)
        return;

    float centerZ = DepthPyramid.Load(int3(dtid.xy, 0)).r;
    if (centerZ >= SkyLinearDepth * 0.98f || centerZ <= 1e-4f)
    {
        OutRawAo[dtid.xy] = 1.0f;
        OutRawBentNormal[dtid.xy] = float4(0.5f, 0.5f, 1.0f, 0.0f);
        return;
    }

    float2 uv = (float2(dtid.xy) + 0.5f) * float2(InvWidth, InvHeight);
    float3 viewPos = ReconstructViewPos(uv, centerZ);
    float3 viewVec = normalize(-viewPos);

    float4 gb1 = GBuffer1Tex.Load(int3(dtid.xy, 0));
    float3 viewNormal = UnpackSeViewNormal(gb1.xy);

    // Slight camera-ward bias prevents self-occlusion on grazing flat surfaces
    viewPos += viewVec * (centerZ * 0.0012f + 0.002f);

    // Screen-space projection of world-space effect radius (pixels)
    float pixelScale = float(Height) / max(2.0f * InvProj22 * centerZ, 1e-4f);
    float screenRadiusPx = min(EffectRadius * pixelScale, RadiusPixelsCap);

    // Sub-pixel radius early out (distant geometry has negligible screen-space AO)
    if (screenRadiusPx < 1.35f)
    {
        OutRawAo[dtid.xy] = 1.0f;
        OutRawBentNormal[dtid.xy] = float4(PackOctahedral(viewNormal), 1.0f, 1.0f);
        return;
    }

    float falloffFrom = EffectRadius * (1.0f - saturate(FalloffRange));
    float falloffMul = -1.0f / max(EffectRadius - falloffFrom, 1e-4f);
    float falloffAdd = falloffFrom / max(EffectRadius - falloffFrom, 1e-4f) + 1.0f;

    float2 noise = SpatialNoise4x4(dtid.xy);
    uint slices = max(SliceCount, 1u);
    uint steps = max(StepsPerSlice, 1u);
    uint depthW, depthH, depthMipCount;
    DepthPyramid.GetDimensions(0u, depthW, depthH, depthMipCount);
    uint maxMip = (depthMipCount > 0u) ? (depthMipCount - 1u) : 0u;

    float visibilitySum = 0.0f;
    float weightSum = 0.0f;
    float3 bentNormalAcc = float3(0.0f, 0.0f, 0.0f);

    [loop]
    for (uint s = 0u; s < slices; s++)
    {
        float sliceFrac = (float(s) + noise.x) / float(slices);
        float phi = sliceFrac * kPi;
        float cosPhi = cos(phi);
        float sinPhi = sin(phi);

        // Screen-space step direction (note UV +Y points down while view +Y points up)
        float2 omegaUv = float2(cosPhi, -sinPhi) * float2(InvWidth, InvHeight);
        float3 dirVec = float3(cosPhi, sinPhi, 0.0f);

        float3 orthoDir = dirVec - dot(dirVec, viewVec) * viewVec;
        float3 axisVec = normalize(cross(orthoDir, viewVec));
        float3 projNormal = viewNormal - axisVec * dot(viewNormal, axisVec);
        float projNormalLen = length(projNormal);
        if (projNormalLen < 1e-4f)
            continue;

        float signN = sign(dot(orthoDir, projNormal));
        float cosNorm = clamp(dot(projNormal, viewVec) / projNormalLen, -1.0f, 1.0f);
        float nAngle = signN * FastAcos(cosNorm);

        float lowHorizonCos0 = cos(nAngle + kHalfPi);
        float lowHorizonCos1 = cos(nAngle - kHalfPi);
        float horizonCos0 = lowHorizonCos0;
        float horizonCos1 = lowHorizonCos1;

        [loop]
        for (uint stepIdx = 0u; stepIdx < steps; stepIdx++)
        {
            float stepFrac = (float(stepIdx) + 0.35f + 0.65f * noise.y) / float(steps);
            float sampleDistPx = max(1.25f, pow(stepFrac, SampleDistributionPower) * screenRadiusPx);
            uint mip = min((uint)clamp(floor(log2(sampleDistPx) - 2.0f), 0.0f, 4.0f), maxMip);
            uint mipScale = 1u << mip;
            uint2 mipDim = max(uint2(1u, 1u), uint2(Width >> mip, Height >> mip));
            float2 uvOffset = omegaUv * sampleDistPx;

            // Positive side (+omega): map via exact 2^mip full-res blocks to match DepthPyramid.hlsl on non-Po2 viewports.
            float2 uv0 = uv + uvOffset;
            if (uv0.x >= 0.0f && uv0.x <= 1.0f && uv0.y >= 0.0f && uv0.y <= 1.0f)
            {
                int2 px0 = clamp(int2(uint2(uv0 * float2(Width, Height)) >> mip), int2(0, 0), int2(mipDim) - 1);
                float z0 = DepthPyramid.Load(int3(px0, int(mip))).r;
                if (z0 > 1e-4f && z0 < SkyLinearDepth * 0.98f)
                {
                    float2 snappedUv0 = (float2(px0) + 0.5f) * float(mipScale) * float2(InvWidth, InvHeight);
                    float3 delta0 = ReconstructViewPos(snappedUv0, z0) - viewPos;
                    float dist0 = length(delta0);
                    float shc0 = dot(delta0, viewVec) / max(dist0, 1e-5f);
                    float falloff0 = saturate(dist0 * falloffMul + falloffAdd);
                    // Thin-occluder compensation prevents foreground ships/pipes casting dark halos onto distant background
                    float behindFactor = saturate((dist0 - EffectRadius) / max(EffectRadius * (1.0f + ThinOccluderComp), 0.01f));
                    falloff0 *= (1.0f - behindFactor);
                    float weighted0 = lerp(lowHorizonCos0, shc0, falloff0);
                    horizonCos0 = max(horizonCos0, weighted0);
                }
            }

            // Negative side (-omega)
            float2 uv1 = uv - uvOffset;
            if (uv1.x >= 0.0f && uv1.x <= 1.0f && uv1.y >= 0.0f && uv1.y <= 1.0f)
            {
                int2 px1 = clamp(int2(uint2(uv1 * float2(Width, Height)) >> mip), int2(0, 0), int2(mipDim) - 1);
                float z1 = DepthPyramid.Load(int3(px1, int(mip))).r;
                if (z1 > 1e-4f && z1 < SkyLinearDepth * 0.98f)
                {
                    float2 snappedUv1 = (float2(px1) + 0.5f) * float(mipScale) * float2(InvWidth, InvHeight);
                    float3 delta1 = ReconstructViewPos(snappedUv1, z1) - viewPos;
                    float dist1 = length(delta1);
                    float shc1 = dot(delta1, viewVec) / max(dist1, 1e-5f);
                    float falloff1 = saturate(dist1 * falloffMul + falloffAdd);
                    float behindFactor = saturate((dist1 - EffectRadius) / max(EffectRadius * (1.0f + ThinOccluderComp), 0.01f));
                    falloff1 *= (1.0f - behindFactor);
                    float weighted1 = lerp(lowHorizonCos1, shc1, falloff1);
                    horizonCos1 = max(horizonCos1, weighted1);
                }
            }
        }

        // Clamp horizon angles to surface tangent hemisphere [n - pi/2, n + pi/2]
        float h0 = clamp(-FastAcos(horizonCos1), nAngle - kHalfPi, nAngle + kHalfPi);
        float h1 = clamp(FastAcos(horizonCos0), nAngle - kHalfPi, nAngle + kHalfPi);

        float sliceVis = IntegrateArcCosine(h0, h1, nAngle);
        visibilitySum += projNormalLen * sliceVis;
        weightSum += projNormalLen;

        // Analytic unoccluded bent-normal direction within this slice (midpoint of open cone)
        float bentAngle = 0.5f * (h0 + h1);
        float3 tangentInSlice = normalize(cross(viewVec, axisVec));
        float3 sliceBent = cos(bentAngle) * viewVec + sin(bentAngle) * tangentInSlice;
        bentNormalAcc += sliceBent * (projNormalLen * max(sliceVis, 0.05f));
    }

    // Jimenez (2016) Eq. 7: average over slice count (integrates to 1.0 identically on every flat plane at any tilt)
    float ao = saturate(visibilitySum / float(slices));
    ao = pow(saturate(ao), Strength);

    float bentLen = length(bentNormalAcc);
    float3 bentNormal = (bentLen > 1e-4f) ? (bentNormalAcc / bentLen) : viewNormal;
    // Keep bent normal in the upper hemisphere of the geometric normal
    if (dot(bentNormal, viewNormal) < 0.0f)
        bentNormal = viewNormal;
    float confidence = saturate(bentLen / max(weightSum, 1e-4f));

    OutRawAo[dtid.xy] = ao;
    OutRawBentNormal[dtid.xy] = float4(PackOctahedral(bentNormal), confidence, 1.0f);
}
