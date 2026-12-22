// RevRenderEngine - CMAA2 Pass 2: Z/L/U Shape Classification & Span Tracing (cs_5_0)
// Classifies conservative sub-pixel anti-aliasing blends along detected staircase spans
// while rejecting 1-pixel UI/LCD/text grids so fine text and crisp 90-degree corners stay sharp.

cbuffer Cmaa2CB : register(b0)
{
    uint Width;
    uint Height;
    float InvWidth;
    float InvHeight;

    float EdgeThreshold;
    float LocalContrastAdapt;
    uint MaxSearchSteps;
    float DebugMode;
};

Texture2D<uint> EdgesTex : register(t0);
RWTexture2D<unorm float4> OutBlendMeta : register(u0);
// OutBlendMeta layout (R8G8B8A8_UNorm):
//   .r = blendOffsetX encoded as (dx * 0.5 + 0.5) where dx in {-1, 0, +1}
//   .g = blendOffsetY encoded as (dy * 0.5 + 0.5) where dy in {-1, 0, +1}
//   .b = blendWeight in [0, 0.5]
//   .a = shapeKind (0 = none, 0.5 = L/simple edge, 1.0 = Z-shape staircase)

uint LoadEdge(int2 xy)
{
    if (xy.x < 0 || xy.y < 0 || xy.x >= int(Width) || xy.y >= int(Height))
        return 0u;
    return EdgesTex.Load(int3(xy, 0));
}

// Compute conservative trapezoidal area blend weight along a Z-shape span of length L at step index idx
float ComputeZShapeBlend(float distToCorner, float spanLen, bool inverted)
{
    float total = max(spanLen, 1.0f);
    float t = (distToCorner + 0.5f) / total;
    // Crossing happens at midpoint of the Z-shape staircase; pixels on the crossing half blend smoothly up to 0.5
    if (inverted)
        return saturate(0.5f - t);
    return saturate(t - 0.5f);
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Width || dtid.y >= Height)
        return;

    int2 p = int2(dtid.xy);
    uint e = LoadEdge(p);
    if (e == 0u)
    {
        OutBlendMeta[dtid.xy] = float4(0.5f, 0.5f, 0.0f, 0.0f);
        return;
    }

    bool hasR = (e & 1u) != 0u;
    bool hasB = (e & 2u) != 0u;
    bool hasL = (e & 4u) != 0u;
    bool hasT = (e & 8u) != 0u;

    // 1-pixel isolated feature / dense UI text / checkerboard guard:
    // If edges box in this pixel on 3+ sides or both horizontal AND both vertical opposing pairs,
    // keep the pixel razor sharp (never blur 1px cockpit/LCD text or thin antenna crossbars).
    int edgeCount = (hasR ? 1 : 0) + (hasB ? 1 : 0) + (hasL ? 1 : 0) + (hasT ? 1 : 0);
    if (edgeCount >= 3 || (hasL && hasR && (hasT || hasB)) || (hasT && hasB && (hasL || hasR)))
    {
        OutBlendMeta[dtid.xy] = float4(0.5f, 0.5f, 0.0f, 0.0f);
        return;
    }

    uint maxSteps = max(MaxSearchSteps, 4u);
    float bestWeight = 0.0f;
    float2 bestDir = float2(0.0f, 0.0f);
    float bestKind = 0.0f;

    // 1. Horizontal edge tracing (Top edge bit 8 or Bottom edge bit 2)
    //    Blends vertically (+Y for bottom edge, -Y for top edge) along a sloped staircase span.
    if (hasT ^ hasB)
    {
        uint hBit = hasB ? 2u : 8u;
        int perpSign = hasB ? 1 : -1;

        uint negLen = 0u;
        bool negUp = false;
        bool negDown = false;
        [loop]
        for (uint i = 1u; i <= maxSteps; i++)
        {
            uint ne = LoadEdge(p - int2(int(i), 0));
            if ((ne & hBit) == 0u)
                break;
            negLen = i;
            if ((ne & 4u) != 0u) // Left vertical turn at span end
            {
                negUp = (LoadEdge(p - int2(int(i), 1)) & 4u) != 0u || !hasB;
                negDown = (LoadEdge(p - int2(int(i), -1)) & 4u) != 0u || hasB;
                break;
            }
        }
        // Check step-end vertical turn immediately outside the span
        uint endNeg = LoadEdge(p - int2(int(negLen) + 1, 0));
        uint endNegPerp = LoadEdge(p + int2(-(int(negLen) + 1), perpSign));
        if ((endNeg & 1u) != 0u) negUp = true;
        if ((endNegPerp & 1u) != 0u) negDown = true;

        uint posLen = 0u;
        bool posUp = false;
        bool posDown = false;
        [loop]
        for (uint j = 1u; j <= maxSteps; j++)
        {
            uint pe = LoadEdge(p + int2(int(j), 0));
            if ((pe & hBit) == 0u)
                break;
            posLen = j;
            if ((pe & 1u) != 0u) // Right vertical turn at span end
            {
                posUp = (LoadEdge(p + int2(int(j), -1)) & 1u) != 0u || !hasB;
                posDown = (LoadEdge(p + int2(int(j), 1)) & 1u) != 0u || hasB;
                break;
            }
        }
        uint endPos = LoadEdge(p + int2(int(posLen) + 1, 0));
        uint endPosPerp = LoadEdge(p + int2(int(posLen) + 1, perpSign));
        if ((endPos & 4u) != 0u) posUp = true;
        if ((endPosPerp & 4u) != 0u) posDown = true;

        // Also check self L-corner turns
        if (hasL && negLen == 0u) negUp = true;
        if (hasR && posLen == 0u) posUp = true;

        // Guard against smoothing long 90-degree axis-aligned box/HUD corners:
        // If a perpendicular turn at a span end continues straight for >= 2 pixels, it is a true right-angle rectangle edge, not a diagonal bevel.
        bool negIsRectCorner = negDown && ((LoadEdge(p + int2(-(int(negLen) + 1), perpSign * 2)) & 1u) != 0u);
        bool posIsRectCorner = posDown && ((LoadEdge(p + int2(int(posLen) + 1, perpSign * 2)) & 4u) != 0u);

        float spanLen = float(negLen + posLen + 1u);
        bool zNegToPos = negDown && posUp && !negUp;
        bool zPosToNeg = posDown && negUp && !posUp;
        bool symmetricL = (negLen == 0u && hasL) || (posLen == 0u && hasR);

        if (zNegToPos || zPosToNeg)
        {
            // True Z-shape diagonal staircase: compute exact conservative trapezoidal coverage
            float dist = zPosToNeg ? float(negLen) : float(posLen);
            float w = ComputeZShapeBlend(dist, spanLen, true);
            if (w > bestWeight)
            {
                bestWeight = w;
                bestDir = float2(0.0f, float(perpSign));
                bestKind = 1.0f;
            }
        }
        else if ((negDown ^ posDown) && spanLen >= 2.0f && spanLen <= 5.0f && !(negDown ? negIsRectCorner : posIsRectCorner))
        {
            // Short asymmetric bevel (never triggered on long 90-degree box/HUD borders)
            float dist = negDown ? float(negLen) : float(posLen);
            float w = saturate(0.40f - (dist + 0.5f) / max(spanLen * 1.25f, 1.0f));
            if (w > bestWeight)
            {
                bestWeight = w;
                bestDir = float2(0.0f, float(perpSign));
                bestKind = 0.5f;
            }
        }
        else if (symmetricL && (negLen + posLen) >= 1u && (negLen + posLen) <= 2u)
        {
            float w = 0.25f;
            if (w > bestWeight)
            {
                bestWeight = w;
                bestDir = float2(0.0f, float(perpSign));
                bestKind = 0.5f;
            }
        }
    }

    // 2. Vertical edge tracing (Left edge bit 4 or Right edge bit 1)
    //    Blends horizontally (+X for right edge, -X for left edge) along a sloped staircase span.
    if (hasL ^ hasR)
    {
        uint vBit = hasR ? 1u : 4u;
        int perpSign = hasR ? 1 : -1;

        uint negLen = 0u;
        bool negSideA = false;
        bool negSideB = false;
        [loop]
        for (uint i = 1u; i <= maxSteps; i++)
        {
            uint ne = LoadEdge(p - int2(0, int(i)));
            if ((ne & vBit) == 0u)
                break;
            negLen = i;
            if ((ne & 8u) != 0u)
            {
                negSideA = true;
                break;
            }
        }
        uint endNeg = LoadEdge(p - int2(0, int(negLen) + 1));
        uint endNegPerp = LoadEdge(p + int2(perpSign, -(int(negLen) + 1)));
        if ((endNeg & 2u) != 0u) negSideA = true;
        if ((endNegPerp & 2u) != 0u) negSideB = true;

        uint posLen = 0u;
        bool posSideA = false;
        bool posSideB = false;
        [loop]
        for (uint j = 1u; j <= maxSteps; j++)
        {
            uint pe = LoadEdge(p + int2(0, int(j)));
            if ((pe & vBit) == 0u)
                break;
            posLen = j;
            if ((pe & 2u) != 0u)
            {
                posSideA = true;
                break;
            }
        }
        uint endPos = LoadEdge(p + int2(0, int(posLen) + 1));
        uint endPosPerp = LoadEdge(p + int2(perpSign, int(posLen) + 1));
        if ((endPos & 8u) != 0u) posSideA = true;
        if ((endPosPerp & 8u) != 0u) posSideB = true;

        if (hasT && negLen == 0u) negSideA = true;
        if (hasB && posLen == 0u) posSideA = true;

        bool negIsRectCorner = negSideB && ((LoadEdge(p + int2(perpSign * 2, -(int(negLen) + 1))) & 2u) != 0u);
        bool posIsRectCorner = posSideB && ((LoadEdge(p + int2(perpSign * 2, int(posLen) + 1)) & 8u) != 0u);

        float spanLen = float(negLen + posLen + 1u);
        bool zNegToPos = negSideB && posSideA && !negSideA;
        bool zPosToNeg = posSideB && negSideA && !posSideA;
        bool symmetricL = (negLen == 0u && hasT) || (posLen == 0u && hasB);

        if (zNegToPos || zPosToNeg)
        {
            float dist = zPosToNeg ? float(negLen) : float(posLen);
            float w = ComputeZShapeBlend(dist, spanLen, true);
            if (w > bestWeight)
            {
                bestWeight = w;
                bestDir = float2(float(perpSign), 0.0f);
                bestKind = 1.0f;
            }
        }
        else if ((negSideB ^ posSideB) && spanLen >= 2.0f && spanLen <= 5.0f && !(negSideB ? negIsRectCorner : posIsRectCorner))
        {
            float dist = negSideB ? float(negLen) : float(posLen);
            float w = saturate(0.40f - (dist + 0.5f) / max(spanLen * 1.25f, 1.0f));
            if (w > bestWeight)
            {
                bestWeight = w;
                bestDir = float2(float(perpSign), 0.0f);
                bestKind = 0.5f;
            }
        }
        else if (symmetricL && (negLen + posLen) >= 1u && (negLen + posLen) <= 2u)
        {
            float w = 0.25f;
            if (w > bestWeight)
            {
                bestWeight = w;
                bestDir = float2(float(perpSign), 0.0f);
                bestKind = 0.5f;
            }
        }
    }

    OutBlendMeta[dtid.xy] = float4(bestDir * 0.5f + 0.5f, saturate(bestWeight), bestKind);
}
