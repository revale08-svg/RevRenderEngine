// Mip 0 converts the HDR input; each subsequent dispatch reads only the preceding mip.
Texture2D<float4> Source : register(t106);
RWTexture2D<float4> Destination : register(u0);

[numthreads(8, 8, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint2 src, dst;
    Source.GetDimensions(src.x, src.y);
    Destination.GetDimensions(dst.x, dst.y);
    if (any(id.xy >= dst)) return;

    // Partition odd extents too; floor-sized mip levels must not drop the last row/column.
    uint2 lo = id.xy * src / dst;
    uint2 hi = (id.xy + 1u) * src / dst;
    float4 sum = 0;
    for (uint y = lo.y; y < hi.y; ++y)
        for (uint x = lo.x; x < hi.x; ++x)
            sum += Source.Load(int3(x, y, 0));
    Destination[id.xy] = sum / ((hi.x - lo.x) * (hi.y - lo.y));
}
