// RevRenderEngine - Wave 4F BT-4: half-res opaque Hi-Z screen-space reflections (cs_5_0)
// Conservative min-Z hierarchical traversal over the linear-depth pyramid (.g = min Z, .r = exact Z at mip 0),
// midpoint refinement, RoomMask indoor outdoor-leak rejection. Reads the lit scene at the full-res hit pixel.

cbuffer OpaqueSsrCB : register(b0)
{
    matrix InvViewAt0T;

    uint FullWidth;
    uint FullHeight;
    uint HalfWidth;
    uint HalfHeight;

    float InvFullWidth;
    float InvFullHeight;
    float InvHalfWidth;
    float InvHalfHeight;

    float Proj11;
    float Proj22;
    float InvProj11;
    float InvProj22;

    float Proj31;
    float Proj32;
    float SkyLinearDepth;
    float MaxDistance;

    float GlossThreshold;
    float ThicknessBase;
    float BorderFade;
    float FireflyClampLuma;

    uint MaxSteps;
    uint BinarySteps;
    uint FrameIndex;
    float RoomGridCount;

    float IndoorLeakMaxDist;
    float Intensity;
    float Pad0;
    float Pad1;
};

Texture2D<float2> DepthPyramidTex : register(t0);
Texture2D<float4> GBuffer1Tex : register(t1);
Texture2D<float4> GBuffer2Tex : register(t2);
Texture2D<float4> LitSceneTex : register(t3);
StructuredBuffer<float4> RevRoomMaskBuf : register(t7);
SamplerState PointClampSampler : register(s0);
SamplerState LinearClampSampler : register(s1);

RWTexture2D<float4> OutSsrRaw : register(u0);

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

// Valid when viewPos.z < -1e-4
float2 ProjectViewPosToUv(float3 viewPos)
{
    float z = -viewPos.z;
    float2 ndc = (viewPos.xy * float2(Proj11, Proj22)) / z - float2(Proj31, Proj32);
    return ndc * float2(0.5f, -0.5f) + float2(0.5f, 0.5f);
}

float InterleavedGradientNoise(uint2 pixel)
{
    float2 p = float2(pixel);
    if (FrameIndex != 0u)
        p += 5.588238f * float(FrameIndex & 63u);
    return frac(52.9829189f * frac(dot(p, float2(0.06711056f, 0.00583715f))));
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

// ---------------------------------------------------------------------------------------------------------------
// RoomMask lookup (mirrors BentNormalLightDir.hlsli RevSampleRoomMask: 7-float4 grid headers, sorted cell list)
// ---------------------------------------------------------------------------------------------------------------
bool RevLookupRoomCellInGrid(int g, int cx, int cy, int cz)
{
    static const int HeaderSize = 7;
    static const int CellsOffset = 1 + 16 * HeaderSize;

    int hBase = 1 + g * HeaderSize;
    float4 minV = RevRoomMaskBuf[hBase + 4];
    float4 maxV = RevRoomMaskBuf[hBase + 5];
    if (cx < (int)minV.x || cx > (int)maxV.x ||
        cy < (int)minV.y || cy > (int)maxV.y ||
        cz < (int)minV.z || cz > (int)maxV.z)
        return false;

    int start = (int)minV.w;
    int count = (int)maxV.w;
    int lo = 0;
    int hi = count - 1;
    [loop]
    for (int iter = 0; iter < 16; iter++)
    {
        if (lo > hi) break;
        int mid = (lo + hi) >> 1;
        float4 cell = RevRoomMaskBuf[CellsOffset + start + mid];
        int mx = (int)cell.x;
        int my = (int)cell.y;
        int mz = (int)cell.z;
        if (cx == mx && cy == my && cz == mz)
            return true;

        bool less = (cx < mx) || (cx == mx && (cy < my || (cy == my && cz < mz)));
        if (less) hi = mid - 1;
        else lo = mid + 1;
    }
    return false;
}

float RevSampleRoomMask(float3 posCamRel, float3 normalW, float normalOff)
{
    if (RoomGridCount < 0.5f)
        return 0.0f;
    int gridCount = min((int)(RoomGridCount + 0.5f), 16);
    if (gridCount <= 0)
        return 0.0f;

    float3 testPos = posCamRel + normalW * normalOff;
    static const int HeaderSize = 7;

    [loop]
    for (int g = 0; g < gridCount; g++)
    {
        int hBase = 1 + g * HeaderSize;
        float4 h6 = RevRoomMaskBuf[hBase + 6];
        float3 bd = testPos - h6.xyz;
        if (dot(bd, bd) > h6.w)
            continue;

        float4 h0 = RevRoomMaskBuf[hBase + 0];
        float3 ax = RevRoomMaskBuf[hBase + 1].xyz;
        float3 ay = RevRoomMaskBuf[hBase + 2].xyz;
        float3 az = RevRoomMaskBuf[hBase + 3].xyz;
        float3 rel = testPos - h0.xyz;
        float invS = h0.w;

        int cx = (int)floor(dot(rel, ax) * invS + 0.5f);
        int cy = (int)floor(dot(rel, ay) * invS + 0.5f);
        int cz = (int)floor(dot(rel, az) * invS + 0.5f);

        if (RevLookupRoomCellInGrid(g, cx, cy, cz))
            return 1.0f;
    }
    return 0.0f;
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= HalfWidth || dtid.y >= HalfHeight)
        return;

    float4 zero4 = float4(0.0f, 0.0f, 0.0f, 0.0f);
    int2 maxFullPx = int2(int(FullWidth) - 1, int(FullHeight) - 1);
    int2 fullPx = int2(min(dtid.xy * 2u, uint2(FullWidth - 1u, FullHeight - 1u)));

    float centerZ = DepthPyramidTex.Load(int3(fullPx, 0)).r;
    if (centerZ >= SkyLinearDepth * 0.98f || centerZ <= 1e-4f || centerZ > MaxDistance)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    float gloss = saturate(GBuffer2Tex.Load(int3(fullPx, 0)).g);
    if (gloss <= GlossThreshold)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    float2 uv = (float2(fullPx) + 0.5f) * float2(InvFullWidth, InvFullHeight);
    float3 viewPos = ReconstructViewPos(uv, centerZ);
    float3 viewVec = normalize(-viewPos);
    float3 viewNormal = UnpackSeViewNormal(GBuffer1Tex.Load(int3(fullPx, 0)).xy);

    float3 R = normalize(reflect(-viewVec, viewNormal));

    // Very subtle roughness jitter on non-mirror surfaces; temporal rotation only when FrameIndex != 0
    if (gloss < 0.94f)
    {
        float ign = InterleavedGradientNoise(uint2(fullPx));
        float ign2 = InterleavedGradientNoise(uint2(fullPx.y + 17, fullPx.x + 31));
        float3 up = (abs(viewNormal.y) < 0.99f) ? float3(0.0f, 1.0f, 0.0f) : float3(1.0f, 0.0f, 0.0f);
        float3 T = normalize(cross(viewNormal, up));
        float3 B = cross(viewNormal, T);
        float ang = ign * 6.28318530718f;
        float amt = (1.0f - gloss) * 0.2f * ign2;
        float3 Rp = normalize(R + (T * cos(ang) + B * sin(ang)) * amt);
        if (dot(Rp, viewNormal) > 0.02f)
            R = Rp;
    }

    float3 rayOrigin = viewPos + viewNormal * (0.025f + 0.004f * centerZ);

    uint depthW, depthH, depthMipCount;
    DepthPyramidTex.GetDimensions(0u, depthW, depthH, depthMipCount);
    uint maxMip = (depthMipCount > 0u) ? (depthMipCount - 1u) : 0u;

    float baseStep = max(0.08f, centerZ * 0.012f);
    float t = baseStep;
    float tPrev = 0.0f;
    uint mip = 0u;
    bool hit = false;

    [loop]
    for (uint i = 0u; i < MaxSteps; i++)
    {
        if (t > MaxDistance)
            break;

        float3 p = rayOrigin + R * t;
        float rayZ = -p.z;
        if (rayZ <= 1e-3f)
            break;

        float2 suv = ProjectViewPosToUv(p);
        if (suv.x < 0.0f || suv.x >= 1.0f || suv.y < 0.0f || suv.y >= 1.0f)
            break;

        uint mipScale = 1u << mip;
        uint2 mipDim = max(uint2(1u, 1u), uint2(FullWidth >> mip, FullHeight >> mip));
        int2 px = clamp(int2(uint2(suv * float2(FullWidth, FullHeight)) >> mip), int2(0, 0), int2(mipDim) - 1);
        float cellMinZ = DepthPyramidTex.Load(int3(px, int(mip))).g;
        float localStep = max(baseStep, rayZ * 0.032f);
        float curStep = min(localStep * float(mipScale), max(2.5f, rayZ * 0.35f));

        if (rayZ < cellMinZ)
        {
            // Ray is in front of everything in this cell: skip it and coarsen.
            // Bound the coarse step to ~1.15 mip cells of screen travel so thin reflectors are not jumped.
            float3 pProbe = p + R * localStep;
            float cellStep = curStep;
            if (-pProbe.z > 1e-3f)
            {
                float2 uvProbe = ProjectViewPosToUv(pProbe);
                float2 dPx = abs(uvProbe - suv) * float2(FullWidth, FullHeight);
                float maxDPx = max(dPx.x, dPx.y);
                if (maxDPx > 1e-3f)
                    cellStep = min(curStep, max(localStep, localStep * (float(mipScale) * 1.15f / maxDPx)));
            }
            tPrev = t;
            t += cellStep;
            mip = min(mip + 1u, maxMip);
            continue;
        }

        if (mip > 0u)
        {
            // Possible occluder inside the coarse cell: descend and inspect the interior of [tPrev, t]
            if (t - tPrev > localStep * 1.5f)
                t = max(tPrev + localStep * 0.5f, 0.5f * (tPrev + t));
            mip -= 1u;
            continue;
        }

        float cellZ = DepthPyramidTex.Load(int3(px, 0)).r;
        if (cellZ >= SkyLinearDepth * 0.98f || cellZ <= 1e-4f || rayZ < cellZ)
        {
            tPrev = t;
            t += curStep;
            continue;
        }

        float diff = rayZ - cellZ;
        float span = max(t - tPrev, curStep);
        float thick = ThicknessBase + 0.08f * rayZ + 0.75f * span;
        if (diff < thick)
        {
            hit = true;
            break;
        }

        // Ray passed behind a thin surface: keep marching
        tPrev = t;
        t += curStep;
    }

    if (!hit)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    // Midpoint refinement inside [tPrev, t]
    float tLo = tPrev;
    float tHi = t;
    [loop]
    for (uint b = 0u; b < BinarySteps; b++)
    {
        float tMid = 0.5f * (tLo + tHi);
        float3 pm = rayOrigin + R * tMid;
        float rayZm = -pm.z;
        bool behind = false;
        if (rayZm > 1e-3f)
        {
            float2 muv = ProjectViewPosToUv(pm);
            if (muv.x >= 0.0f && muv.x < 1.0f && muv.y >= 0.0f && muv.y < 1.0f)
            {
                int2 mpx = clamp(int2(uint2(muv * float2(FullWidth, FullHeight))), int2(0, 0), maxFullPx);
                float mz = DepthPyramidTex.Load(int3(mpx, 0)).r;
                behind = (mz < SkyLinearDepth * 0.98f && mz > 1e-4f && rayZm >= mz);
            }
        }
        if (behind)
            tHi = tMid;
        else
            tLo = tMid;
    }

    float3 hitPos = rayOrigin + R * tHi;
    float hitRayZ = -hitPos.z;
    if (hitRayZ <= 1e-3f)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    float2 hitUv = ProjectViewPosToUv(hitPos);
    if (hitUv.x < 0.0f || hitUv.x >= 1.0f || hitUv.y < 0.0f || hitUv.y >= 1.0f)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    int2 hitFullPx = clamp(int2(uint2(hitUv * float2(FullWidth, FullHeight))), int2(0, 0), maxFullPx);
    float hitZ = DepthPyramidTex.Load(int3(hitFullPx, 0)).r;
    if (hitZ >= SkyLinearDepth * 0.98f || hitZ <= 1e-4f)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    float hitThick = ThicknessBase + 0.06f * hitRayZ + 0.5f * baseStep;
    if (hitRayZ - hitZ > hitThick * 2.0f)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    float3 hitNormal = UnpackSeViewNormal(GBuffer1Tex.Load(int3(hitFullPx, 0)).xy);
    if (dot(hitNormal, R) > 0.45f)
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }

    float conf = 1.0f;

    // Indoor origin must not reflect distant outdoor surfaces through hull/windows
    if (RoomGridCount >= 0.5f)
    {
        float3 originWorldCamRel = mul(float4(viewPos, 1.0f), InvViewAt0T).xyz;
        float3 originNormalW = normalize(mul(float4(viewNormal, 0.0f), InvViewAt0T).xyz);
        if (RevSampleRoomMask(originWorldCamRel, originNormalW, 0.35f) > 0.5f)
        {
            float2 hitSurfUv = (float2(hitFullPx) + 0.5f) * float2(InvFullWidth, InvFullHeight);
            float3 hitSurfViewPos = ReconstructViewPos(hitSurfUv, hitZ);
            float3 hitWorldCamRel = mul(float4(hitSurfViewPos, 1.0f), InvViewAt0T).xyz;
            float3 hitNormalW = normalize(mul(float4(hitNormal, 0.0f), InvViewAt0T).xyz);
            float hitDist = length(hitSurfViewPos - viewPos);
            float leakDist = max(IndoorLeakMaxDist, 1e-3f);
            if (RevSampleRoomMask(hitWorldCamRel, hitNormalW, 0.35f) <= 0.5f && hitDist > leakDist)
                conf *= 1.0f - smoothstep(leakDist, leakDist * 2.0f, hitDist);
        }
    }

    float3 hitColor = max(LitSceneTex.Load(int3(hitFullPx, 0)).rgb, 0.0f);
    if (!all(isfinite(hitColor)))
    {
        OutSsrRaw[dtid.xy] = zero4;
        return;
    }
    hitColor = SoftClampLuma(hitColor, FireflyClampLuma) * Intensity;

    float2 edge2 = min(hitUv, 1.0f - hitUv);
    float edge = min(edge2.x, edge2.y);
    conf *= smoothstep(0.0f, max(BorderFade, 1e-4f), edge);
    conf *= smoothstep(GlossThreshold, max(min(GlossThreshold + 0.25f, 0.95f), GlossThreshold + 1e-3f), gloss);
    conf *= 1.0f - smoothstep(MaxDistance * 0.65f, max(MaxDistance, MaxDistance * 0.65f + 1e-3f), centerZ);
    // Rays heading straight back at the camera have no screen data: fade them out
    conf *= 1.0f - smoothstep(0.15f, 0.75f, dot(R, viewVec));

    if (!(conf >= 0.0f && conf <= 1e6f))
        conf = 0.0f;

    OutSsrRaw[dtid.xy] = float4(hitColor, saturate(conf));
}
