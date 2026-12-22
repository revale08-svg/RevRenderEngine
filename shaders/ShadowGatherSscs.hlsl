// Route 4B: fused cascaded shadow gather and foreground screen-space contact shadows (cs_5_0).
cbuffer ShadowGatherSscsCB : register(b0)
{
    matrix InvViewAt0T;
    matrix ViewAt0T;

    uint Width;
    uint Height;
    float InvWidth;
    float InvHeight;

    float Proj11;
    float Proj22;
    float InvProj11;
    float InvProj22;

    float Proj31;
    float Proj32;
    float Proj33;
    float Proj43;

    float SunDirWorldX;
    float SunDirWorldY;
    float SunDirWorldZ;
    float SscsMaxDistance;

    float SunDirViewX;
    float SunDirViewY;
    float SunDirViewZ;
    float SscsRayLength;

    float SscsThickness;
    float SkyLinearDepth;
    uint SscsSteps;
    uint FrameIndex;

    float EnableSscsFlag;
    float DebugMode;
    float Pad0;
    float Pad1;
};

// Keen Csm.hlsli CsmConstants, including the unused array entries.
struct CsmConstants
{
    matrix CascadeMatrix[8];
    matrix CascadeMatrixExtruded[8];
    float4 SplitDist[2];
    float4 CascadeScale[8];
    float ResolutionInv;
    float ZBias;
    int CascadeCount;
    uint ValidCascades;
};

cbuffer CSM : register(b1)
{
    CsmConstants csm_;
};

Texture2D<float> NativeDepthTex : register(t0);
Texture2D<float2> DepthPyramidTex : register(t1);
Texture2DArray<float> CascadeShadowMap : register(t2);
Texture2D<float4> GBuffer1Tex : register(t3);
SamplerState PointClampSampler : register(s0);
SamplerComparisonState ShadowCmpSampler : register(s1);
RWTexture2D<unorm float> OutShadowMask : register(u0);

// Both halves span all quadrants, so a 4+4 blend does not skew the filter centroid.
static const float2 Poisson[8] =
{
    float2( 0.130697, -0.209628), float2(-0.419485,  0.632050),
    float2(-0.682884, -0.637443), float2( 0.769794,  0.568801),
    float2(-0.234209, -0.557516), float2( 0.333877,  0.807633),
    float2(-0.834613,  0.383171), float2( 0.678688, -0.447710)
};

float InterleavedGradientNoise(uint2 pixel)
{
    float2 p = float2(pixel) + 5.588238f * float(FrameIndex & 63u);
    return frac(52.9829189f * frac(dot(p, float2(0.06711056f, 0.00583715f))));
}

float3 ToShadow(float3 worldPos, matrix transform)
{
    float4 p = mul(float4(worldPos, 1.0f), transform);
    return p.xyz / p.w;
}

bool InCascade(float3 p)
{
    return all(p >= 0.0f) && all(p <= 1.0f);
}

bool ValidCascade(int index)
{
    return (csm_.ValidCascades & (1u << uint(index))) != 0u;
}

float CompareShadow(int index, float3 pos)
{
    return CascadeShadowMap.SampleCmpLevelZero(ShadowCmpSampler, float3(pos.xy, index), pos.z);
}

float SamplePoisson(int index, float3 pos, float2 rotation, uint first, uint end)
{
    float2 maxScale = (index == 0) ? float2(1.5f, 1.5f) : float2(2.0f, 2.0f);
    float2 radius = max(csm_.ResolutionInv * min(csm_.CascadeScale[index].xy, maxScale), csm_.ResolutionInv);
    float sum = 0.0f;
    [loop] for (uint i = first; i < end; ++i)
    {
        float2 p = Poisson[i];
        float2 offset = float2(dot(p, float2(rotation.x, -rotation.y)), dot(p, rotation.yx));
        sum += CompareShadow(index, float3(pos.xy + radius * offset, pos.z));
    }
    return sum;
}

float GatherCascades(float3 worldPos, float noise)
{
    int count = csm_.CascadeCount;
    if (count <= 0 || count > 7)
        return 1.0f;

    float distanceToCamera = length(worldPos);
    // Match Keen's split lookup and initial preference for the preceding cascade.
    // Split entry [count] is the far bound of the last active cascade.
    if (distanceToCamera >= csm_.SplitDist[count >> 2][count & 3])
        return 1.0f;
    int splitIndex = 0;
    [unroll] for (int i = 1; i < 7; ++i)
    {
        if (i < count && distanceToCamera >= csm_.SplitDist[i >> 2][i & 3])
            splitIndex = i;
    }

    int index = max(0, splitIndex - 1);
    float3 pos = 0.0f;
    [loop] for (; index < count; ++index)
    {
        if (!ValidCascade(index))
            continue;
        pos = ToShadow(worldPos, csm_.CascadeMatrix[index]);
        if (InCascade(pos))
            break;
    }
    if (index >= count)
        return 1.0f;

    // Keen's higher-cascade preference: refine only when the extruded volume
    // contains the point and the higher-resolution comparison is fully shadowed.
    int higher = index - 1;
    if (higher >= 0)
    {
        if (ValidCascade(higher) && InCascade(ToShadow(worldPos, csm_.CascadeMatrixExtruded[higher])))
        {
            float3 refined = saturate(ToShadow(worldPos, csm_.CascadeMatrix[higher]));
            if (CompareShadow(higher, refined) == 0.0f)
            {
                index = higher;
                pos = refined;
            }
        }
    }

    float2 rotation;
    sincos(noise * 6.28318530718f, rotation.y, rotation.x);
    float2 uvEdge = min(pos.xy, 1.0f - pos.xy);
    float edge = min(min(uvEdge.x, uvEdge.y), (1.0f - pos.z) * 6250.0f * pow(0.2f, float(index)));
    float vis;
    int farther = index + 1;
    if (edge < 0.1f && farther < count)
    {
        float3 farPos = ToShadow(worldPos, csm_.CascadeMatrix[farther]);
        if (ValidCascade(farther) && InCascade(farPos))
        {
            float nearVis = 0.25f * SamplePoisson(index, pos, rotation, 0u, 4u);
            float farVis = 0.25f * SamplePoisson(farther, farPos, rotation, 4u, 8u);
            vis = lerp(farVis, nearVis, smoothstep(0.0f, 0.1f, edge));
            return saturate(vis);
        }
    }
    vis = 0.125f * SamplePoisson(index, pos, rotation, 0u, 8u);
    return saturate(vis);
}

float3 UnpackViewNormal(float2 encoded)
{
    float2 fenc = encoded * 4.0f - 2.0f;
    float f = dot(fenc, fenc);
    return normalize(float3(fenc * sqrt(max(1.0f - f * 0.25f, 0.0f)), 1.0f - f * 0.5f));
}

float LoadLinearZ(int2 px)
{
    float hw = NativeDepthTex.Load(int3(px, 0));
    if (hw <= 1e-7f)
        return SkyLinearDepth;
    float z = abs(Proj43) / max(abs(hw + Proj33), 1e-7f);
    return (z > SkyLinearDepth * 0.98f) ? SkyLinearDepth : z;
}

float3 ReconstructViewPosFromPx(int2 px, float linearZ)
{
    float2 uv = (float2(px) + 0.5f) * float2(InvWidth, InvHeight);
    float2 ndc = uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f);
    float2 xy = (ndc + float2(Proj31, Proj32)) * float2(InvProj11, InvProj22) * linearZ;
    return float3(xy, -linearZ);
}

float3 ReconstructGeoViewNormal(int2 px, float3 centerPos, float centerZ, float3 fallbackNormal)
{
    int2 maxPx = int2(int(Width) - 1, int(Height) - 1);
    int2 pxL = clamp(px + int2(-1, 0), int2(0, 0), maxPx);
    int2 pxR = clamp(px + int2(1, 0), int2(0, 0), maxPx);
    int2 pxU = clamp(px + int2(0, -1), int2(0, 0), maxPx);
    int2 pxD = clamp(px + int2(0, 1), int2(0, 0), maxPx);
    float zL = LoadLinearZ(pxL);
    float zR = LoadLinearZ(pxR);
    float zU = LoadLinearZ(pxU);
    float zD = LoadLinearZ(pxD);

    float skyZ = SkyLinearDepth * 0.98f;
    bool vL = (px.x > 0) && (zL < skyZ);
    bool vR = (px.x < maxPx.x) && (zR < skyZ);
    bool vU = (px.y > 0) && (zU < skyZ);
    bool vD = (px.y < maxPx.y) && (zD < skyZ);

    float3 dPdx = 0.0f;
    float3 dPdy = 0.0f;
    float bestX = 1e30f;
    float bestY = 1e30f;
    if (vR)
    {
        bestX = abs(zR - centerZ);
        dPdx = ReconstructViewPosFromPx(pxR, zR) - centerPos;
    }
    if (vL && abs(zL - centerZ) < bestX)
    {
        bestX = abs(zL - centerZ);
        dPdx = centerPos - ReconstructViewPosFromPx(pxL, zL);
    }
    if (vD)
    {
        bestY = abs(zD - centerZ);
        dPdy = ReconstructViewPosFromPx(pxD, zD) - centerPos;
    }
    if (vU && abs(zU - centerZ) < bestY)
    {
        bestY = abs(zU - centerZ);
        dPdy = centerPos - ReconstructViewPosFromPx(pxU, zU);
    }
    if (bestX >= 1e30f || bestY >= 1e30f)
        return fallbackNormal;

    // UV +Y is down: dPdx ~ (+dx,0,0), dPdy ~ (0,-dy,0), so cross(dPdy, dPdx) ~ +Z (toward camera).
    // Normalize tangents first so the collinearity guard stays scale-invariant from near plane to far range.
    float lenX2 = dot(dPdx, dPdx);
    float lenY2 = dot(dPdy, dPdy);
    if (lenX2 < 1e-14f || lenY2 < 1e-14f)
        return fallbackNormal;
    float3 n = cross(dPdy * rsqrt(lenY2), dPdx * rsqrt(lenX2));
    if (dot(n, n) < 1e-6f)
        return fallbackNormal;
    n = normalize(n);
    if (dot(n, -centerPos) < 0.0f)
        n = -n;
    return n;
}

float ContactVisibility(int2 centerPx, float3 viewPos, float3 geoNormal, float3 sunDir, float linearZ, float noise, float grazingFade)
{
    float pixelWorld = linearZ * (2.0f * InvProj22 * InvHeight);
    // Offsets are capped so coarse targets (WARP gate) keep thin protrusions detectable.
    float3 rayOrigin = viewPos + geoNormal * min(max(0.008f, pixelWorld * 0.5f), 0.035f);
    float minProtrusion = min(max(0.025f, pixelWorld * 1.2f), 0.12f);
    uint steps = clamp(SscsSteps, 1u, 6u);
    float stride = SscsRayLength / float(steps);
    float thickness = SscsThickness * (1.0f + linearZ * 0.025f);
    float occlusion = 0.0f;
    [loop] for (uint i = 0u; i < steps; ++i)
    {
        float3 p = rayOrigin + sunDir * ((float(i) + 0.35f + noise * 0.65f) * stride);
        float rayZ = -p.z;
        if (rayZ <= 1e-4f)
            break;
        float2 ndc = p.xy * float2(Proj11, Proj22) / rayZ - float2(Proj31, Proj32);
        float2 rayUv = ndc * float2(0.5f, -0.5f) + 0.5f;
        if (any(rayUv < 0.0f) || any(rayUv >= 1.0f))
            break;

        int2 samplePx = int2(rayUv * float2(Width, Height));
        if (samplePx.x < 0 || samplePx.y < 0 || samplePx.x >= int(Width) || samplePx.y >= int(Height))
            break;
        if (samplePx.x == centerPx.x && samplePx.y == centerPx.y)
            continue;

        float sceneZ = LoadLinearZ(samplePx);
        if (sceneZ >= SkyLinearDepth * 0.98f)
            continue;

        float3 sceneViewPos = ReconstructViewPosFromPx(samplePx, sceneZ);
        float heightAbovePlane = dot(geoNormal, sceneViewPos - viewPos);
        float depthBias = max(0.010f, min(max(rayZ * 0.002f, pixelWorld * 0.35f), 0.05f));
        float separation = rayZ - sceneZ;
        if (heightAbovePlane > minProtrusion && separation > depthBias && separation < depthBias + thickness)
        {
            occlusion = 1.0f - smoothstep(depthBias + thickness * 0.45f, depthBias + thickness, separation);
            break;
        }
    }
    float distFade = 1.0f - smoothstep(0.75f * SscsMaxDistance, SscsMaxDistance, linearZ);
    return 1.0f - occlusion * grazingFade * distFade;
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Width || dtid.y >= Height)
        return;

    float hwDepth = NativeDepthTex.Load(int3(dtid.xy, 0));
    if (hwDepth <= 1e-7f)
    {
        OutShadowMask[dtid.xy] = 1.0f;
        return;
    }

    float linearZ = abs(Proj43) / max(abs(hwDepth + Proj33), 1e-7f);
    float2 uv = (float2(dtid.xy) + 0.5f) * float2(InvWidth, InvHeight);
    float2 ndc = uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f);
    float3 viewPos = float3((ndc + float2(Proj31, Proj32)) * float2(InvProj11, InvProj22), -1.0f) * linearZ;
    // CPU transposes into HLSL column-major storage; mul(row, matrix) uses the original view rotation.
    float3 worldPos = mul(viewPos, (float3x3)InvViewAt0T);
    worldPos *= 1.0f - csm_.ZBias;

    float noise = InterleavedGradientNoise(dtid.xy);
    float csmVis = GatherCascades(worldPos, noise);
    float sscsVis = 1.0f;
    [branch] if (EnableSscsFlag > 0.5f && csmVis > 0.02f && linearZ < SscsMaxDistance)
    {
        float3 sunDir = float3(SunDirViewX, SunDirViewY, SunDirViewZ);
        float3 viewNormal = UnpackViewNormal(GBuffer1Tex.Load(int3(dtid.xy, 0)).xy);
        float3 geoNormal = ReconstructGeoViewNormal(int2(dtid.xy), viewPos, linearZ, viewNormal);
        float3 viewVec = normalize(-viewPos);
        float cosV = saturate(dot(geoNormal, viewVec));
        float geoNdotL = dot(geoNormal, sunDir);
        float grazingFade = saturate((cosV - 0.14f) / 0.22f) * saturate((geoNdotL - 0.05f) / 0.15f);
        if (dot(viewNormal, sunDir) > 0.05f && grazingFade > 0.001f)
            sscsVis = ContactVisibility(int2(dtid.xy), viewPos, geoNormal, sunDir, linearZ, noise, grazingFade);
    }
    float finalVis = csmVis * sscsVis;
    OutShadowMask[dtid.xy] = finalVis;
}
