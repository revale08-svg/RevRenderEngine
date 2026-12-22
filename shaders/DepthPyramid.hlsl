// RevRenderEngine - 5-Mip LDS Linear Depth Pyramid (cs_5_0)
// Converts SE 1.211 complementary reversed-Z depth into an R16G16_Float hierarchy (R = AO, G = min-Z)
// in a single 16x16 threadgroup dispatch (each group processes a 32x32 full-res screen tile).
// Uses sky-rejecting closest-cluster weighted reduction so silhouettes against sky never create AO halos.

cbuffer DepthPyramidCB : register(b0)
{
    uint FullWidth;
    uint FullHeight;
    float Proj33;
    float Proj43;

    float SkyLinearDepth;
    float MaxLinearDepth;
    float Pad0;
    float Pad1;
};

Texture2D<float> NativeDepthTex : register(t0);

RWTexture2D<float2> OutMip0 : register(u0);
RWTexture2D<float2> OutMip1 : register(u1);
RWTexture2D<float2> OutMip2 : register(u2);
RWTexture2D<float2> OutMip3 : register(u3);
RWTexture2D<float2> OutMip4 : register(u4);

groupshared float gs_depth[16][16];
groupshared float gs_minDepth[16][16];

float LinearizeSeDepth(float nativeDepth)
{
    // Exact-zero reversed-Z sky clear; orbital planets (5e-8 at 1000 km) fall through to the MaxLinearDepth cap, which maps
    // > 60 km to SkyLinearDepth exactly like TaauResolve.hlsl LinearizeDepth.
    if (nativeDepth <= 1e-11f)
        return SkyLinearDepth;

    float denom = nativeDepth + Proj33;
    float absDenom = max(abs(denom), 1e-12f);
    float z = abs(Proj43) / absDenom;
    return (z > MaxLinearDepth) ? SkyLinearDepth : z;
}

float LoadLinearDepthClamped(uint2 xy)
{
    uint2 clamped = uint2(min(xy.x, FullWidth - 1u), min(xy.y, FullHeight - 1u));
    return LinearizeSeDepth(NativeDepthTex.Load(int3(clamped, 0)));
}

float ConservativeHalfDepth(float z)
{
    if (z >= SkyLinearDepth * 0.98f)
        return SkyLinearDepth;
    float biased = z * 0.9990234375f;
    // Below the requested normal-depth floor, one binary16 subnormal ULP keeps rounding conservative.
    return biased >= 1e-4f ? biased : min(1e-4f, max(0.0f, z - 5.96046448e-8f));
}

bool2 HasOddTail(uint2 coord, uint2 prevDim)
{
    // prevDim=1 is already covered by the clamped 2x2 footprint.
    return bool2((prevDim.x & 1u) != 0u && coord.x * 2u + 2u == prevDim.x - 1u,
                 (prevDim.y & 1u) != 0u && coord.y * 2u + 2u == prevDim.y - 1u);
}

float FoldRawTail(float z, uint2 coord, uint2 dim, uint size, bool2 tail)
{
    uint2 full = uint2(FullWidth, FullHeight);
    uint2 start = coord * size;
    uint2 end = uint2(coord.x + 1u == dim.x ? full.x : start.x + size,
                     coord.y + 1u == dim.y ? full.y : start.y + size);

    // Load only the additional columns/rows, including the corner once. A tail can
    // cross the 32x32 tile boundary, so never depend on another group's writes.
    if (tail.x)
    {
        uint endY = tail.y ? start.y + size : end.y;
        [loop] for (uint y = start.y; y < endY; ++y)
            [loop] for (uint x = start.x + size; x < end.x; ++x)
                z = min(z, LoadLinearDepthClamped(uint2(x, y)));
    }
    if (tail.y)
    {
        [loop] for (uint y = start.y + size; y < end.y; ++y)
            [loop] for (uint x = start.x; x < end.x; ++x)
                z = min(z, LoadLinearDepthClamped(uint2(x, y)));
    }
    return z;
}

float ReduceMinDepth(uint2 coord, uint2 local, uint2 prevDim, uint stride)
{
    uint2 next = local + uint2(prevDim.x > 1u ? stride : 0u, prevDim.y > 1u ? stride : 0u);
    float z = min(min(gs_minDepth[local.y][local.x], gs_minDepth[local.y][next.x]),
                  min(gs_minDepth[next.y][local.x], gs_minDepth[next.y][next.x]));
    bool2 tail = HasOddTail(coord, prevDim);
    if (any(tail))
    {
        uint2 edge = local + 2u * stride;
        if ((tail.x && edge.x >= 16u) || (tail.y && edge.y >= 16u))
            return FoldRawTail(z, coord, max(1u, prevDim >> 1u), 4u * stride, tail);
        if (tail.x)
            z = min(z, min(gs_minDepth[local.y][edge.x], gs_minDepth[next.y][edge.x]));
        if (tail.y)
            z = min(z, min(gs_minDepth[edge.y][local.x], gs_minDepth[edge.y][next.x]));
        if (all(tail))
            z = min(z, gs_minDepth[edge.y][edge.x]);
    }
    return z;
}

// XeGTAO-style sky-rejecting weighted foreground reduction:
// Ignores sky texels whenever any foreground texel exists, and weights foreground
// texels close to the nearest surface so thin silhouettes don't blur into distant background.
float FilterDepth2x2(float d0, float d1, float d2, float d3)
{
    float skyThresh = SkyLinearDepth * 0.98f;
    bool fg0 = d0 < skyThresh;
    bool fg1 = d1 < skyThresh;
    bool fg2 = d2 < skyThresh;
    bool fg3 = d3 < skyThresh;

    if (!fg0 && !fg1 && !fg2 && !fg3)
        return SkyLinearDepth;

    float minD = SkyLinearDepth;
    if (fg0) minD = min(minD, d0);
    if (fg1) minD = min(minD, d1);
    if (fg2) minD = min(minD, d2);
    if (fg3) minD = min(minD, d3);

    float span = max(minD * 0.25f, 0.25f);
    float w0 = fg0 ? saturate(1.0f - (d0 - minD) / span) * 0.85f + 0.15f : 0.0f;
    float w1 = fg1 ? saturate(1.0f - (d1 - minD) / span) * 0.85f + 0.15f : 0.0f;
    float w2 = fg2 ? saturate(1.0f - (d2 - minD) / span) * 0.85f + 0.15f : 0.0f;
    float w3 = fg3 ? saturate(1.0f - (d3 - minD) / span) * 0.85f + 0.15f : 0.0f;

    float wSum = w0 + w1 + w2 + w3;
    return (wSum > 1e-5f) ? ((d0 * w0 + d1 * w1 + d2 * w2 + d3 * w3) / wSum) : minD;
}

[numthreads(16, 16, 1)]
void CSMain(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    uint2 mip1Coord = gid.xy * 16u + gtid.xy;
    uint2 base0 = mip1Coord * 2u;

    float d00 = LoadLinearDepthClamped(base0 + uint2(0u, 0u));
    float d10 = LoadLinearDepthClamped(base0 + uint2(1u, 0u));
    float d01 = LoadLinearDepthClamped(base0 + uint2(0u, 1u));
    float d11 = LoadLinearDepthClamped(base0 + uint2(1u, 1u));

    if (base0.x < FullWidth && base0.y < FullHeight)
        OutMip0[base0] = float2(d00, ConservativeHalfDepth(d00));
    if (base0.x + 1u < FullWidth && base0.y < FullHeight)
        OutMip0[base0 + uint2(1u, 0u)] = float2(d10, ConservativeHalfDepth(d10));
    if (base0.x < FullWidth && base0.y + 1u < FullHeight)
        OutMip0[base0 + uint2(0u, 1u)] = float2(d01, ConservativeHalfDepth(d01));
    if (base0.x + 1u < FullWidth && base0.y + 1u < FullHeight)
        OutMip0[base0 + uint2(1u, 1u)] = float2(d11, ConservativeHalfDepth(d11));

    float m1 = FilterDepth2x2(d00, d10, d01, d11);
    gs_depth[gtid.y][gtid.x] = m1;

    uint w1 = max(1u, FullWidth >> 1u);
    uint h1 = max(1u, FullHeight >> 1u);
    gs_minDepth[gtid.y][gtid.x] = SkyLinearDepth;
    if (mip1Coord.x < w1 && mip1Coord.y < h1)
    {
        float z = min(min(d00, d10), min(d01, d11));
        bool2 tail = HasOddTail(mip1Coord, uint2(FullWidth, FullHeight));
        if (any(tail))
            z = FoldRawTail(z, mip1Coord, uint2(w1, h1), 2u, tail);
        gs_minDepth[gtid.y][gtid.x] = z;
        OutMip1[mip1Coord] = float2(m1, ConservativeHalfDepth(z));
    }

    GroupMemoryBarrierWithGroupSync();

    // Mip 2: 8x8 per group
    if ((gtid.x & 1u) == 0u && (gtid.y & 1u) == 0u)
    {
        float m2 = FilterDepth2x2(
            gs_depth[gtid.y][gtid.x],
            gs_depth[gtid.y][gtid.x + 1u],
            gs_depth[gtid.y + 1u][gtid.x],
            gs_depth[gtid.y + 1u][gtid.x + 1u]);
        gs_depth[gtid.y][gtid.x] = m2;

        uint2 c2 = mip1Coord >> 1u;
        uint w2 = max(1u, FullWidth >> 2u);
        uint h2 = max(1u, FullHeight >> 2u);
        if (c2.x < w2 && c2.y < h2)
        {
            float z = ReduceMinDepth(c2, gtid.xy, uint2(w1, h1), 1u);
            gs_minDepth[gtid.y][gtid.x] = z;
            OutMip2[c2] = float2(m2, ConservativeHalfDepth(z));
        }
        else
        {
            gs_minDepth[gtid.y][gtid.x] = SkyLinearDepth;
        }
    }

    GroupMemoryBarrierWithGroupSync();

    // Mip 3: 4x4 per group
    if ((gtid.x & 3u) == 0u && (gtid.y & 3u) == 0u)
    {
        float m3 = FilterDepth2x2(
            gs_depth[gtid.y][gtid.x],
            gs_depth[gtid.y][gtid.x + 2u],
            gs_depth[gtid.y + 2u][gtid.x],
            gs_depth[gtid.y + 2u][gtid.x + 2u]);
        gs_depth[gtid.y][gtid.x] = m3;

        uint2 c3 = mip1Coord >> 2u;
        uint w3 = max(1u, FullWidth >> 3u);
        uint h3 = max(1u, FullHeight >> 3u);
        if (c3.x < w3 && c3.y < h3)
        {
            float z = ReduceMinDepth(c3, gtid.xy, max(1u, uint2(FullWidth, FullHeight) >> 2u), 2u);
            gs_minDepth[gtid.y][gtid.x] = z;
            OutMip3[c3] = float2(m3, ConservativeHalfDepth(z));
        }
        else
        {
            gs_minDepth[gtid.y][gtid.x] = SkyLinearDepth;
        }
    }

    GroupMemoryBarrierWithGroupSync();

    // Mip 4: 2x2 per group
    if ((gtid.x & 7u) == 0u && (gtid.y & 7u) == 0u)
    {
        float m4 = FilterDepth2x2(
            gs_depth[gtid.y][gtid.x],
            gs_depth[gtid.y][gtid.x + 4u],
            gs_depth[gtid.y + 4u][gtid.x],
            gs_depth[gtid.y + 4u][gtid.x + 4u]);

        uint2 c4 = mip1Coord >> 3u;
        uint w4 = max(1u, FullWidth >> 4u);
        uint h4 = max(1u, FullHeight >> 4u);
        if (c4.x < w4 && c4.y < h4)
        {
            float z = ReduceMinDepth(c4, gtid.xy, max(1u, uint2(FullWidth, FullHeight) >> 3u), 4u);
            OutMip4[c4] = float2(m4, ConservativeHalfDepth(z));
        }
    }
}
