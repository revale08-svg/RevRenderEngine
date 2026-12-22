// RevRenderEngine - Wave 4F BT-4: half-res 1-bounce emissive SSILVB (cs_5_0)
// Therrien, Levesque & Gilet (2023) "Screen Space Indirect Lighting with Visibility Bitmask":
// one 32-bit visibility bitmask per slice covering [nAngle - pi/2, nAngle + pi/2]; only newly covered bits of each
// foreground sample (front/back thickness interval) receive emissive irradiance, so occluded emitters contribute nothing.

cbuffer SsgiSsilvbCB : register(b0)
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

    float EffectRadius;
    float ThicknessMeters;
    float RadiusPixelsCap;
    float SkyLinearDepth;

    uint SliceCount;
    uint StepsPerSlice;
    uint FrameIndex;
    float Intensity;

    float FireflyClampLuma;
    float FalloffPower;
    float Pad0;
    float Pad1;
};

Texture2D<float2> DepthPyramidTex : register(t0);
Texture2D<float4> GBuffer1Tex : register(t1);
Texture2D<float4> EmissiveHalfTex : register(t2);

RWTexture2D<float3> OutSsgiRaw : register(u0);

static const float kPi = 3.14159265359f;
static const float kHalfPi = 1.57079632679f;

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

float FastAcos(float x)
{
    float ax = abs(clamp(x, -1.0f, 1.0f));
    float res = -0.156583f * ax + kHalfPi;
    res *= sqrt(max(0.0f, 1.0f - ax));
    return (x >= 0.0f) ? res : (kPi - res);
}

float2 SpatialNoise4x4(uint2 pix)
{
    float angle = (1.0f / 16.0f) * ((((pix.x + pix.y) & 3u) << 2u) + (pix.x & 3u));
    float stepOff = 0.25f * float((pix.y - pix.x) & 3u);
    return float2(angle, stepOff);
}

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

    uint2 fullPx = min(dtid.xy * 2u, uint2(FullWidth - 1u, FullHeight - 1u));
    float centerZ = DepthPyramidTex.Load(int3(int2(fullPx), 0)).r;
    if (centerZ >= SkyLinearDepth * 0.98f || centerZ <= 1e-4f)
    {
        OutSsgiRaw[dtid.xy] = float3(0.0f, 0.0f, 0.0f);
        return;
    }

    float2 uv = (float2(fullPx) + 0.5f) * float2(InvFullWidth, InvFullHeight);
    float3 viewPos = ReconstructViewPos(uv, centerZ);
    float3 viewVec = normalize(-viewPos);
    float3 viewNormal = UnpackSeViewNormal(GBuffer1Tex.Load(int3(int2(fullPx), 0)).xy);

    // View-ward + normal bias avoids self-occlusion on grazing flat surfaces
    viewPos += viewVec * (centerZ * 0.0012f + 0.002f) + viewNormal * (centerZ * 0.0008f + 0.004f);

    float pixelScale = float(FullHeight) / max(2.0f * InvProj22 * centerZ, 1e-4f);
    float screenRadiusPx = min(EffectRadius * pixelScale, RadiusPixelsCap);
    if (screenRadiusPx < 1.35f)
    {
        OutSsgiRaw[dtid.xy] = float3(0.0f, 0.0f, 0.0f);
        return;
    }

    float2 noise = SpatialNoise4x4(dtid.xy);
    if (FrameIndex != 0u)
        noise = frac(noise + float2(0.618034f, 0.754878f) * float(FrameIndex & 63u));

    uint slices = max(SliceCount, 1u);
    uint steps = max(StepsPerSlice, 1u);
    uint depthW, depthH, depthMipCount;
    DepthPyramidTex.GetDimensions(0u, depthW, depthH, depthMipCount);
    uint maxMip = (depthMipCount > 0u) ? (depthMipCount - 1u) : 0u;

    float3 irradiance = float3(0.0f, 0.0f, 0.0f);
    float invRadius = 1.0f / max(EffectRadius, 1e-4f);
    float falloffPow = max(FalloffPower, 0.5f);

    [loop]
    for (uint s = 0u; s < slices; s++)
    {
        float phi = ((float(s) + noise.x) / float(slices)) * kPi;
        float cosPhi = cos(phi);
        float sinPhi = sin(phi);

        // UV +Y points down while view +Y points up
        float2 omegaUv = float2(cosPhi, -sinPhi) * float2(InvFullWidth, InvFullHeight);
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

        uint bitmask = 0u;

        [loop]
        for (uint stepIdx = 0u; stepIdx < steps; stepIdx++)
        {
            float stepFrac = (float(stepIdx) + 0.35f + 0.65f * noise.y) / float(steps);
            float sampleDistPx = max(1.25f, stepFrac * stepFrac * screenRadiusPx);
            uint mip = min((uint)clamp(floor(log2(sampleDistPx) - 2.0f), 0.0f, 4.0f), maxMip);
            uint mipScale = 1u << mip;
            uint2 mipDim = max(uint2(1u, 1u), uint2(FullWidth >> mip, FullHeight >> mip));
            float2 uvOffset = omegaUv * sampleDistPx;

            [loop]
            for (uint side = 0u; side < 2u; side++)
            {
                float sgn = (side == 0u) ? 1.0f : -1.0f;
                float2 suv = uv + uvOffset * sgn;
                if (suv.x < 0.0f || suv.x >= 1.0f || suv.y < 0.0f || suv.y >= 1.0f)
                    continue;

                int2 px = clamp(int2(uint2(suv * float2(FullWidth, FullHeight)) >> mip), int2(0, 0), int2(mipDim) - 1);
                float z = DepthPyramidTex.Load(int3(px, int(mip))).r;
                if (z >= SkyLinearDepth * 0.98f || z <= 1e-4f)
                    continue;

                float2 snappedUv = (float2(px) + 0.5f) * float(mipScale) * float2(InvFullWidth, InvFullHeight);
                float3 samplePos = ReconstructViewPos(snappedUv, z);
                float3 delta = samplePos - viewPos;
                float dist = length(delta);
                if (dist <= 1e-4f || dist > EffectRadius)
                    continue;

                float3 frontDir = delta / dist;

                // Thin struts/pipes let light through; thick walls block (thickness grows with distance)
                float thick = max(ThicknessMeters, dist * 0.08f);
                float3 backDelta = (samplePos - viewVec * thick) - viewPos;
                float3 backDir = backDelta / max(length(backDelta), 1e-5f);

                float thetaFront = sgn * FastAcos(dot(frontDir, viewVec));
                float thetaBack = sgn * FastAcos(dot(backDir, viewVec));
                float thetaLow = min(thetaFront, thetaBack);
                float thetaHigh = max(thetaFront, thetaBack);

                float tLow = saturate((thetaLow - nAngle + kHalfPi) / kPi);
                float tHigh = saturate((thetaHigh - nAngle + kHalfPi) / kPi);
                if (tHigh <= tLow + 1e-5f)
                    continue;
                uint firstBit = min((uint)floor(tLow * 32.0f), 31u);
                uint endBit = min((uint)ceil(tHigh * 32.0f), 32u);
                if (endBit <= firstBit)
                    continue;
                uint widthBits = endBit - firstBit;
                uint sampleMask = (widthBits >= 32u) ? 0xFFFFFFFFu : (((1u << widthBits) - 1u) << firstBit);

                uint newBits = sampleMask & (~bitmask);
                uint newCount = countbits(newBits);
                bitmask |= sampleMask;
                if (newCount == 0u)
                    continue;

                int2 fullSamplePx = clamp((px << int(mip)) + int(mipScale >> 1u), int2(0, 0), int2(int(FullWidth) - 1, int(FullHeight) - 1));
                int2 halfPx = clamp(fullSamplePx >> 1, int2(0, 0), int2(int(HalfWidth) - 1, int(HalfHeight) - 1));
                float4 emit = EmissiveHalfTex.Load(int3(halfPx, 0));
                if (max(emit.r, max(emit.g, emit.b)) <= 1e-5f)
                    continue;
                if (emit.a >= SkyLinearDepth * 0.98f || abs(emit.a - z) > max(ThicknessMeters * 2.5f, z * 0.15f))
                    continue;

                float3 emitNormal = UnpackSeViewNormal(GBuffer1Tex.Load(int3(fullSamplePx, 0)).xy);
                float ndotl = saturate(dot(viewNormal, frontDir));
                float emitFace = saturate(dot(emitNormal, -frontDir) * 0.75f + 0.25f);
                float radFade = saturate(1.0f - pow(saturate(dist * invRadius), falloffPow));
                float distAtten = 1.0f / (1.0f + dist * dist * 0.25f);

                irradiance += emit.rgb * (float(newCount) / 32.0f) * ndotl * emitFace * radFade * distAtten * 3.14159265f * projNormalLen;
            }
        }
    }

    irradiance = irradiance * (Intensity / float(slices));
    irradiance = SoftClampLuma(max(irradiance, 0.0f), FireflyClampLuma);
    if (!all(isfinite(irradiance)))
        irradiance = float3(0.0f, 0.0f, 0.0f);

    OutSsgiRaw[dtid.xy] = irradiance;
}
