// RevRenderEngine - LightDir.hlsl Bent Normal, Multi-Bounce AO & Specular Micro-Occlusion Extension
// + Wave 4C: dual-cascade cloud shadows on the direct sun (PS t102) and hangar outdoor-sky specular kill (PS t103).
// Injected non-destructively into GameContent/Shaders/Lighting/LightDir.hlsl via RevRenderBus (order 40).
// Uses exclusively reserved slots: PS b7 (lighting-scoped, unbound after MyLightsRendering.Render), PS t99, PS s8,
// plus transiently bound PS t102 (RevaleWeather/CloudShadowCascade) and PS t103 (RevaleWeather/RoomMask).
// PS b12/b13/s12 belong to HopelessWater (PUL-66) and PS b8..b11/t65..t98/s9..s11 to RevaleWeather.

cbuffer RevRenderEngineLightCB : register(b7)
{
    // float4 BentParams
    float RevBentNormalStrength;
    float RevSpecOcclusionStrength;
    float RevMultiBounceStrength;
    float RevLightDebugMode;

    // RevaleWeather CloudShadowCascadeMath layout (24 floats), rebased to this frame's camera by the CPU
    float4 RevCSNear;      // (originRelXY, halfSpan 2400, texel 37.5)
    float4 RevCSFar;       // (originRelXY, halfSpan 24000, texel 375)
    float4 RevCSSun;       // (sunDir.xyz, rBase)
    float4 RevCSBasisE1;   // (e1.xyz, enableFlag)
    float4 RevCSBasisE2;   // (e2.xyz, horizonFade)
    float4 RevCSPlanetCtr; // (planetCenterCamRel.xyz, camAltAboveBase)

    // float4 HangarParams: x = roomGridCount, y = hangarSpecFloor, z = cloudShadowStrength, w = roomLightIsolationEnabled
    float4 RevHangarParams;

    // BT-1B: x = occluderCount (0..4), y = sunAngularRadiusRad, z = eclipseStrength (0..1), w = 0
    float4 RevEclipseParams;
    float4 RevEclipseSphere0; // (centerCamRel.xyz, avgRadius)
    float4 RevEclipseSphere1;
    float4 RevEclipseSphere2;
    float4 RevEclipseSphere3;
    float4 RevEclipseAtmo;    // per-occluder max(0, atmoRadius / avgRadius - 1); 0 = airless
    float4 RevPlanetLightSphere; // (center camera-relative, average ground radius)
    float4 RevPlanetLightParams; // (night floor, cool tint, atmo radius, orbital direct sun scale)
};

void RevComputePlanetLightingMod(float3 posCamRel, float pixelDepth, float roomMask, float3 sunDir,
    out float outNightW, out float outAmbScale, out float outCoolMix, out float outOrbitSunScale)
{
    outNightW = 0.0f;
    outAmbScale = 1.0f;
    outCoolMix = 0.0f;
    outOrbitSunScale = 1.0f;
    if (RevPlanetLightSphere.w <= 100.0f)
        return;
    float3 rel = posCamRel - RevPlanetLightSphere.xyz;
    float r = sqrt(max(dot(rel, rel), 1.0f));
    float3 up = rel / r;
    float atmoR = max(RevPlanetLightParams.z, RevPlanetLightSphere.w * 1.08f);
    float onPlanetBand = (1.0f - smoothstep(atmoR * 0.92f, atmoR * 1.15f, r)) * (1.0f - saturate(roomMask));
    float sunElev = dot(up, sunDir);
    outNightW = smoothstep(0.06f, -0.14f, sunElev) * onPlanetBand;
    outAmbScale = lerp(1.0f, saturate(RevPlanetLightParams.x), outNightW);
    outCoolMix = saturate(RevPlanetLightParams.y) * outNightW;
    float camDist = sqrt(max(dot(RevPlanetLightSphere.xyz, RevPlanetLightSphere.xyz), 1.0f));
    float orbitCamW = smoothstep(atmoR, atmoR * 1.45f, camDist);
    float farPlanetPixel = smoothstep(2000.0f, 8000.0f, pixelDepth) * onPlanetBand;
    outOrbitSunScale = lerp(1.0f, clamp(RevPlanetLightParams.w, 0.40f, 1.0f), orbitCamW * farPlanetPixel);
}

float3 RevApplyPlanetNightTint(float3 ambRgb, float ambScale, float coolMix)
{
    float3 scaled = ambRgb * ambScale;
    float luma = dot(scaled, float3(0.2126f, 0.7152f, 0.0722f));
    return lerp(scaled, luma * float3(0.74f, 0.86f, 1.16f), coolMix);
}

// Pillar 2: Daytime Rayleigh sky-hemisphere ambient bounce for outdoor shadowed planetary slopes.
// Strictly 0 when disabled / deep space / sealed interiors / night, and weighted toward back-lit faces
// so shadowed mountains receive cool atmospheric sky fill and reveal analytical rock micro-normals.
float3 RevComputeDaySkyBounce(float3 posCamRel, float3 normalW, float3 sunDir, float3 albedo, float roomMask)
{
    if (RevPlanetLightSphere.w <= 100.0f || roomMask >= 0.99f)
        return float3(0.0f, 0.0f, 0.0f);
    float3 rel = posCamRel - RevPlanetLightSphere.xyz;
    float r = sqrt(max(dot(rel, rel), 1.0f));
    float3 up = rel / r;
    float atmoR = max(RevPlanetLightParams.z, RevPlanetLightSphere.w * 1.08f);
    float onPlanetBand = (1.0f - smoothstep(atmoR * 0.92f, atmoR * 1.15f, r)) * (1.0f - saturate(roomMask));
    float sunElev = dot(up, sunDir);
    float dayW = smoothstep(0.02f, 0.28f, sunElev) * onPlanetBand;
    if (dayW <= 1e-4f)
        return float3(0.0f, 0.0f, 0.0f);
    float skyVis = saturate(0.42f + 0.58f * dot(normalW, up));
    float shadowFace = smoothstep(0.40f, -0.35f, dot(normalW, sunDir));
    float3 skyBounceCol = float3(0.18f, 0.30f, 0.54f);
    return albedo * skyBounceCol * (skyVis * (0.20f + 0.80f * shadowFace) * dayW);
}

Texture2D<float4> RevBentNormalTex : register(t99);
SamplerState RevPointClampSampler : register(s8);
Texture2DArray<float> RevCloudShadowCascadeTex : register(t102);
StructuredBuffer<float4> RevRoomMaskBuf : register(t103);

float3 RevUnpackOctahedral(float2 enc)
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

// Jimenez (2016) Multi-Bounce colored AO
float3 RevGtaoMultiBounce(float visibility, float3 albedo)
{
    float3 a = 2.0404f * albedo - 0.3324f;
    float3 b = -4.7951f * albedo + 0.6417f;
    float3 c = 2.7552f * albedo + 0.6903f;
    return saturate(visibility * (visibility * (visibility * a + b) + c));
}

// Lagarde / Frostbite (2014) Eq. 66 Specular Micro-Occlusion using GGX alpha = roughness^2
// (kills glowing sky reflections inside enclosed hangars while keeping matte surfaces at diffuse AO)
float RevComputeSpecularOcclusion(float ndotv, float ao, float linearRoughness)
{
    float r = clamp(linearRoughness, 0.02f, 1.0f);
    float alpha = r * r;
    return saturate(pow(max(ndotv + ao, 0.0f), exp2(-16.0f * alpha - 1.0f)) - 1.0f + ao);
}

void RevComputeBentAmbientTerms(
    float2 screenPos,
    float3 geomNormalW,
    float3 viewDirW,
    float3 albedo,
    float gloss,
    float indirectAoScalar,
    out float3 outDiffuseNormalW,
    out float3 outDiffuseAoRgb,
    out float outSpecAo)
{
    outDiffuseNormalW = geomNormalW;
    outDiffuseAoRgb = float3(indirectAoScalar, indirectAoScalar, indirectAoScalar);
    outSpecAo = indirectAoScalar;

    [branch]
    if (RevBentNormalStrength <= 0.0001f && RevSpecOcclusionStrength <= 0.0001f && RevMultiBounceStrength <= 0.0001f)
        return;

    float4 bentPacked = RevBentNormalTex.Load(int3(uint2(screenPos), 0));
    if (bentPacked.a < 0.5f)
        return;

    if (RevBentNormalStrength > 0.0001f)
    {
        float3 bentView = RevUnpackOctahedral(bentPacked.xy);
        float3 bentWorld = normalize(view_to_world(bentView));
        float blendW = saturate(RevBentNormalStrength * bentPacked.b);
        float3 blended = lerp(geomNormalW, bentWorld, blendW);
        if (dot(blended, blended) > 1e-5f)
            outDiffuseNormalW = normalize(blended);
    }

    if (RevMultiBounceStrength > 0.0001f)
    {
        float3 mb = RevGtaoMultiBounce(indirectAoScalar, albedo);
        outDiffuseAoRgb = lerp(outDiffuseAoRgb, mb, saturate(RevMultiBounceStrength));
    }

    if (RevSpecOcclusionStrength > 0.0001f)
    {
        float nv = saturate(dot(geomNormalW, viewDirW));
        float roughness = 1.0f - saturate(gloss);
        float specOcc = RevComputeSpecularOcclusion(nv, indirectAoScalar, roughness);
        outSpecAo = lerp(indirectAoScalar, specOcc, saturate(RevSpecOcclusionStrength));
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Wave 4C: dual-cascade cloud shadows (RevaleWeather/CloudShadowCascade, 128x128x2 R16_Float Texture2DArray).
// Same curved cloud-shell projection as RevaleWeather AtmosphericFog.hlsl SampleCloudShadowDual. The cascade is read with
// four exact texel Loads and a manual bilinear (clamp-to-edge) so no sampler slot is needed. Exactly 1.0 when the
// producer flag is off / the SRV is unbound (the CPU zeroes the constants), or when the strength is ~0.
// ---------------------------------------------------------------------------------------------------------------
float RevCloudLoadBilinear(float2 uv01, int slice)
{
    float2 p = uv01 * 128.0f - 0.5f;
    float2 fp = floor(p);
    float2 f = p - fp;
    int2 i0 = clamp(int2(fp), int2(0, 0), int2(127, 127));
    int2 i1 = clamp(int2(fp) + int2(1, 1), int2(0, 0), int2(127, 127));
    float t00 = RevCloudShadowCascadeTex.Load(int4(i0.x, i0.y, slice, 0));
    float t10 = RevCloudShadowCascadeTex.Load(int4(i1.x, i0.y, slice, 0));
    float t01 = RevCloudShadowCascadeTex.Load(int4(i0.x, i1.y, slice, 0));
    float t11 = RevCloudShadowCascadeTex.Load(int4(i1.x, i1.y, slice, 0));
    return lerp(lerp(t00, t10, f.x), lerp(t01, t11, f.x), f.y);
}

float RevSampleCloudShadowDual(float3 posCamRel)
{
    float strength = RevHangarParams.z;
    if (RevCSBasisE1.w <= 0.5f || RevCSBasisE2.w <= 1e-4f || strength <= 0.001f)
        return 1.0f;

    float3 radial = posCamRel - RevCSPlanetCtr.xyz;
    float radius = sqrt(max(dot(radial, radial), 1.0f));
    float sunCos = max(dot(RevCSSun.xyz, radial / radius), 0.14f);
    float3 pHit = posCamRel + RevCSSun.xyz * max(0.0f, (RevCSSun.w - radius) / sunCos);
    float2 uvMeters = float2(dot(pHit, RevCSBasisE1.xyz), dot(pHit, RevCSBasisE2.xyz));
    float2 nearPos = (uvMeters - RevCSNear.xy) / RevCSNear.z;
    float2 farPos = (uvMeters - RevCSFar.xy) / RevCSFar.z;
    float nearEdge = max(abs(nearPos.x), abs(nearPos.y));
    float farEdge = max(abs(farPos.x), abs(farPos.y));
    float farMix = smoothstep(0.72f, 0.92f, nearEdge);

    float nearT = 1.0f;
    if (farMix < 1.0f)
        nearT = RevCloudLoadBilinear(nearPos * 0.5f + 0.5f, 0);
    float farT = 1.0f;
    if (farMix > 0.0f && farEdge < 1.0f)
    {
        farT = RevCloudLoadBilinear(farPos * 0.5f + 0.5f, 1);
        farT = lerp(farT, 1.0f, smoothstep(0.88f, 1.0f, farEdge));
    }
    float t = saturate(lerp(nearT, farT, farMix));
    if (!(t >= 0.0f && t <= 1.0f))
        t = 1.0f;
    return lerp(1.0f, t, saturate(strength));
}

// ---------------------------------------------------------------------------------------------------------------
// Wave 4C: airtight RoomMask lookup (RevaleWeather/RoomMask, StructuredBuffer<float4>), mirrors
// WeatherCommon.hlsli LookupRoomCellInGrid / SampleRoomMask layout exactly (7-float4 grid headers, sorted cell list).
// ---------------------------------------------------------------------------------------------------------------
// Returns the RoomMask cell.w room id (>= 0) on a binary-search hit, -1 on a miss.
float RevLookupRoomCellIdInGrid(int g, int cx, int cy, int cz)
{
    static const int HeaderSize = 7;
    static const int CellsOffset = 1 + 16 * HeaderSize;

    int hBase = 1 + g * HeaderSize;
    float4 minV = RevRoomMaskBuf[hBase + 4];
    float4 maxV = RevRoomMaskBuf[hBase + 5];
    if (cx < (int)minV.x || cx > (int)maxV.x ||
        cy < (int)minV.y || cy > (int)maxV.y ||
        cz < (int)minV.z || cz > (int)maxV.z)
        return -1.0f;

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
            return max(cell.w, 0.0f);

        bool less = (cx < mx) || (cx == mx && (cy < my || (cy == my && cz < mz)));
        if (less) hi = mid - 1;
        else lo = mid + 1;
    }
    return -1.0f;
}

bool RevLookupRoomCellInGrid(int g, int cx, int cy, int cz)
{
    return RevLookupRoomCellIdInGrid(g, cx, cy, cz) >= 0.0f;
}

float RevSampleRoomMask(float3 posCamRel, float3 normalW, float normalOff)
{
    if (RevHangarParams.x < 0.5f)
        return 0.0f;
    int gridCount = min((int)(RevHangarParams.x + 0.5f), 16);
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

        int cx = (int)floor(dot(rel, ax) * invS + 0.5);
        int cy = (int)floor(dot(rel, ay) * invS + 0.5);
        int cz = (int)floor(dot(rel, az) * invS + 0.5);

        if (RevLookupRoomCellInGrid(g, cx, cy, cz))
            return 1.0f;
    }
    return 0.0f;
}

// ---------------------------------------------------------------------------------------------------------------
// BT-1A: exact sealed-room id of a pixel (RoomMask cell.w, written by RevaleWeather AirtightRoomScanner).
// 0.0 = no sealed-room cell hit (exterior / open doorway / unpressurized / Weather absent / legacy buffer with w = 0).
// ---------------------------------------------------------------------------------------------------------------
float RevSampleRoomId(float3 posCamRel, float3 normalW, float normalOff)
{
    if (RevHangarParams.x < 0.5f)
        return 0.0f;
    int gridCount = min((int)(RevHangarParams.x + 0.5f), 16);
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

        int cx = (int)floor(dot(rel, ax) * invS + 0.5);
        int cy = (int)floor(dot(rel, ay) * invS + 0.5);
        int cz = (int)floor(dot(rel, az) * invS + 0.5);

        float id = RevLookupRoomCellIdInGrid(g, cx, cy, cz);
        if (id >= 0.0f)
            return id;
    }
    return 0.0f;
}

// ---------------------------------------------------------------------------------------------------------------
// BT-1B: analytical planetary eclipses. CPU twin: EclipseStateCore.EvaluateAtPoint. Applied ONLY to the direct sun and the sun
// disc. sunDir = unit direction toward the sun. Returns float3(1,1,1) when disabled / no occluders.
// ---------------------------------------------------------------------------------------------------------------
float3 RevEclipseOccColor(float occ, float atmoRatio)
{
    if (occ <= 0.0f)
        return float3(1.0f, 1.0f, 1.0f);
    if (atmoRatio > 0.005f)
    {
        float k = saturate(2.0f * occ);
        float s = 1.0f - occ * (1.0f - 0.12f);
        return lerp(float3(1.0f, 1.0f, 1.0f), float3(1.0f, 0.34f, 0.12f), k) * s;
    }
    float t = 1.0f - occ;
    return float3(t, t, t);
}

float3 RevEclipseOccluderPoint(float4 sph, float atmoRatio, float3 posCamRel, float3 sunDir, float sunAngRad)
{
    float R = sph.w;
    float3 cRel = sph.xyz - posCamRel;
    if (R <= 0.0f || dot(cRel, cRel) < R * R * 1.1025f)
        return float3(1.0f, 1.0f, 1.0f);
    float proj = dot(cRel, sunDir);
    if (proj <= 0.0f)
        return float3(1.0f, 1.0f, 1.0f);
    float3 perp = cRel - sunDir * proj;
    float b = sqrt(max(dot(perp, perp), 0.0f));
    float rSun = max(proj * sunAngRad, 1.0f);
    float occ = 1.0f - smoothstep(R - rSun, R + rSun, b);
    return RevEclipseOccColor(occ, atmoRatio);
}

float3 RevEvalPlanetaryEclipse(float3 posCamRel, float3 sunDir)
{
    if (RevEclipseParams.x < 0.5f || RevEclipseParams.z <= 0.001f)
        return float3(1.0f, 1.0f, 1.0f);

    int n = min((int)(RevEclipseParams.x + 0.5f), 4);
    float sunAng = RevEclipseParams.y;
    float3 c = float3(1.0f, 1.0f, 1.0f);
    if (n > 0) c *= RevEclipseOccluderPoint(RevEclipseSphere0, RevEclipseAtmo.x, posCamRel, sunDir, sunAng);
    if (n > 1) c *= RevEclipseOccluderPoint(RevEclipseSphere1, RevEclipseAtmo.y, posCamRel, sunDir, sunAng);
    if (n > 2) c *= RevEclipseOccluderPoint(RevEclipseSphere2, RevEclipseAtmo.z, posCamRel, sunDir, sunAng);
    if (n > 3) c *= RevEclipseOccluderPoint(RevEclipseSphere3, RevEclipseAtmo.w, posCamRel, sunDir, sunAng);
    return lerp(float3(1.0f, 1.0f, 1.0f), c, saturate(RevEclipseParams.z));
}

// Sun disc: per-pixel angular coverage of the disc by each occluder's limb as seen from the camera (origin).
// viewDirToSky is the vanilla input.V (sky pixel -> camera); the ray toward the sky is its negation (same convention as GetSunColor).
float3 RevEclipseSkyOne(float4 sph, float atmoRatio, float3 rayDir, float sunAngRad)
{
    float R = sph.w;
    float dist2 = dot(sph.xyz, sph.xyz);
    if (R <= 0.0f || dist2 < R * R * 1.1025f)
        return float3(1.0f, 1.0f, 1.0f);
    float invDist = rsqrt(dist2);
    float cosT = dot(rayDir, sph.xyz * invDist);
    if (cosT <= 0.0f)
        return float3(1.0f, 1.0f, 1.0f);
    float theta = acos(clamp(cosT, -1.0f, 1.0f));
    float alphaP = asin(saturate(R * invDist));
    float eps = max(sunAngRad * 0.04f, 1e-4f);
    float occ = 1.0f - smoothstep(alphaP - eps, alphaP + eps, theta);
    return RevEclipseOccColor(occ, atmoRatio);
}

float3 RevEvalEclipseSky(float3 viewDirToSky, float3 sunDir)
{
    if (RevEclipseParams.x < 0.5f || RevEclipseParams.z <= 0.001f)
        return float3(1.0f, 1.0f, 1.0f);

    float3 rayDir = -viewDirToSky;
    if (dot(rayDir, sunDir) < 0.5f)
        return float3(1.0f, 1.0f, 1.0f);

    int n = min((int)(RevEclipseParams.x + 0.5f), 4);
    float sunAng = RevEclipseParams.y;
    float3 c = float3(1.0f, 1.0f, 1.0f);
    if (n > 0) c *= RevEclipseSkyOne(RevEclipseSphere0, RevEclipseAtmo.x, rayDir, sunAng);
    if (n > 1) c *= RevEclipseSkyOne(RevEclipseSphere1, RevEclipseAtmo.y, rayDir, sunAng);
    if (n > 2) c *= RevEclipseSkyOne(RevEclipseSphere2, RevEclipseAtmo.z, rayDir, sunAng);
    if (n > 3) c *= RevEclipseSkyOne(RevEclipseSphere3, RevEclipseAtmo.w, rayDir, sunAng);
    return lerp(float3(1.0f, 1.0f, 1.0f), c, saturate(RevEclipseParams.z));
}
