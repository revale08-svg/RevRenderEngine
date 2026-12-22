// RevRenderEngine - Route 4C: 16x16 tiled spotlight cull (cs_5_0)
// Standalone (zero GameContent includes). One group == one tile.
// NativeDepth min/max linear-Z in LDS (works even when DepthPyramid is off).
// Bounding-sphere-of-cone vs 4 tile frustum planes + [minZ, maxZ] slab.

struct RevSpotLightGpu
{
    float4 PosRange;
    float4 DirAperture;
    float4 ColorFalloff;
    float4 Params;
    float4 Flags;
    float4 ShadowMatT0;
    float4 ShadowMatT1;
    float4 ShadowMatT2;
    float4 ShadowMatT3;
};

cbuffer PrepareSpotCb : register(b0)
{
    matrix ViewAt0T;
    matrix InvProjT;
    uint ScreenWidth;
    uint ScreenHeight;
    uint TilesX;
    uint TilesY;
    uint SpotCount;
    uint MaxSpotsPerTile;
    float NearPlane;
    float SkyLinearDepth;
};

Texture2D<float> NativeDepthTex : register(t0);
StructuredBuffer<RevSpotLightGpu> SpotLights : register(t1);
RWStructuredBuffer<uint> TileIndices : register(u0);

#define TILE_SIZE 16
#define COS_45 0.70710678f

groupshared uint sMinZBits;
groupshared uint sMaxZBits;
groupshared uint sTileNumLights;
groupshared uint sHasFg;

RevSpotLightGpu LoadSpot(uint i)
{
    return SpotLights[i];
}

float LinearizeNative(float nativeDepth)
{
    // SE 1.211 complementary infinite RH: M33=0, M43=near. Matches RenderEngineMath.LinearizeDepth.
    if (nativeDepth <= 1e-11f || nativeDepth >= 1.0f)
        return SkyLinearDepth;
    float z = abs(NearPlane) / max(nativeDepth, 1e-11f);
    if (z > SkyLinearDepth || z != z)
        return SkyLinearDepth;
    return z;
}

float3 ViewFromNdc(float2 ndc, float nativeZ)
{
    float4 h = mul(float4(ndc.x, ndc.y, nativeZ, 1.0f), InvProjT);
    float invW = (abs(h.w) > 1e-8f) ? (1.0f / h.w) : 0.0f;
    return h.xyz * invW;
}

float4 MakePlane(float3 a, float3 b)
{
    float3 n = cross(a, b);
    float len = length(n);
    if (len < 1e-8f)
        return float4(0.0f, 0.0f, -1.0f, 0.0f);
    return float4(n / len, 0.0f);
}

void ConeSphereView(float3 apexV, float3 dirV, float range, float apertureCos, out float3 center, out float radius)
{
    float c = apertureCos;
    if (c < COS_45)
    {
        center = apexV + dirV * (range * c);
        radius = range * sqrt(max(0.0f, 1.0f - c * c));
    }
    else
    {
        float r = range / max(2.0f * c, 1e-6f);
        center = apexV + dirV * r;
        radius = r;
    }
}

[numthreads(TILE_SIZE, TILE_SIZE, 1)]
void CSMain(uint3 dispatchThreadID : SV_DispatchThreadID, uint3 groupID : SV_GroupID, uint threadIndex : SV_GroupIndex)
{
    [branch]
    if (threadIndex == 0u)
    {
        sMinZBits = asuint(SkyLinearDepth);
        sMaxZBits = 0u;
        sTileNumLights = 0u;
        sHasFg = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    [branch]
    if (dispatchThreadID.x < ScreenWidth && dispatchThreadID.y < ScreenHeight)
    {
        float nativeDepth = NativeDepthTex.Load(int3(int(dispatchThreadID.x), int(dispatchThreadID.y), 0));
        float linZ = LinearizeNative(nativeDepth);
        [branch]
        if (linZ < SkyLinearDepth * 0.98f && linZ > 1e-4f)
        {
            InterlockedMin(sMinZBits, asuint(linZ));
            InterlockedMax(sMaxZBits, asuint(linZ));
            InterlockedOr(sHasFg, 1u);
        }
    }
    GroupMemoryBarrierWithGroupSync();

    uint tileIndex = groupID.y * TilesX + groupID.x;
    uint tilesNum = TilesX * TilesY;
    uint maxPer = max(MaxSpotsPerTile, 1u);

    [branch]
    if (sHasFg == 0u)
    {
        [branch]
        if (threadIndex == 0u)
            TileIndices[tileIndex] = 0u;
        return;
    }

    float tileMinZ = asfloat(sMinZBits);
    float tileMaxZ = asfloat(sMaxZBits);

    float2 uv0 = float2(float(groupID.x * TILE_SIZE), float(groupID.y * TILE_SIZE))
        / float2(float(ScreenWidth), float(ScreenHeight));
    float2 uv1 = float2(float(min((groupID.x + 1u) * TILE_SIZE, ScreenWidth)),
                        float(min((groupID.y + 1u) * TILE_SIZE, ScreenHeight)))
        / float2(float(ScreenWidth), float(ScreenHeight));
    float2 n0 = float2(uv0.x * 2.0f - 1.0f, 1.0f - uv0.y * 2.0f);
    float2 n1 = float2(uv1.x * 2.0f - 1.0f, 1.0f - uv1.y * 2.0f);

    float3 dTL = normalize(ViewFromNdc(float2(n0.x, n0.y), 1.0f));
    float3 dTR = normalize(ViewFromNdc(float2(n1.x, n0.y), 1.0f));
    float3 dBR = normalize(ViewFromNdc(float2(n1.x, n1.y), 1.0f));
    float3 dBL = normalize(ViewFromNdc(float2(n0.x, n1.y), 1.0f));

    // Inward-pointing frustum planes in RH view space (+X right, +Y up, -Z forward): dot(n, center) > 0 inside tile
    float4 planes[4];
    planes[0] = MakePlane(dBL, dTL);
    planes[1] = MakePlane(dTR, dBR);
    planes[2] = MakePlane(dTL, dTR);
    planes[3] = MakePlane(dBR, dBL);

    uint count = SpotCount;
    [loop]
    for (uint index = threadIndex; index < count; index += (TILE_SIZE * TILE_SIZE))
    {
        RevSpotLightGpu spot = LoadSpot(index);
        float range = spot.PosRange.w;
        if (range <= 1e-4f)
            continue;

        float4 apexH = mul(float4(spot.PosRange.xyz, 1.0f), ViewAt0T);
        float3 apexV = apexH.xyz;
        float3 dirW = spot.DirAperture.xyz;
        float3 dirV = mul(float4(dirW, 0.0f), ViewAt0T).xyz;
        float dirLen = length(dirV);
        if (dirLen < 1e-6f)
            continue;
        dirV /= dirLen;

        float3 center;
        float radius;
        ConeSphereView(apexV, dirV, range, spot.DirAperture.w, center, radius);

        bool inside = true;
        [unroll]
        for (uint p = 0u; p < 4u; p++)
        {
            float d = dot(planes[p].xyz, center) + planes[p].w;
            inside = inside && (d >= -radius);
        }
        if (!inside)
            continue;

        float centerZ = -center.z;
        bool zOverlap = (centerZ + radius) >= tileMinZ && (centerZ - radius) <= tileMaxZ;
        if (!zOverlap)
            continue;

        uint listIndex;
        InterlockedAdd(sTileNumLights, 1u, listIndex);
        [branch]
        if (listIndex < maxPer)
            TileIndices[tilesNum + tileIndex * maxPer + listIndex] = index;
    }

    GroupMemoryBarrierWithGroupSync();
    [branch]
    if (threadIndex == 0u)
        TileIndices[tileIndex] = min(sTileNumLights, maxPer);
}
