// RevRenderEngine - BT-1A zero-bleed sealed-room interior point lights.
// Injected non-destructively into GameContent/Shaders/Lighting/LightPoint.hlsl via RevRenderBus (order 60, after RevaleWeather LightOptics 50).
// Reads PS b7 (RevRenderEngineLightCB, bound for the whole MyLightsRendering.Render pass by BentNormalLightPatch.BindBeforeLighting) and
// PS t103 (RevaleWeather/RoomMask borrow). The b7 layout MUST stay byte-identical to LightExtCbData (256 B = 16 float4s).

cbuffer RevRenderEngineLightCB : register(b7)
{
    float4 RevBentParams;      // [0]
    float4 RevCSNear;          // [1..6] cloud shadow cascade (unused here)
    float4 RevCSFar;
    float4 RevCSSun;
    float4 RevCSBasisE1;
    float4 RevCSBasisE2;
    float4 RevCSPlanetCtr;
    float4 RevHangarParams;    // [7] x = roomGridCount, y = hangarSpecFloor, z = cloudShadowStrength, w = roomLightIsolationEnabled
    float4 RevEclipseParams;   // [8..13] eclipse (unused here)
    float4 RevEclipseSphere0;
    float4 RevEclipseSphere1;
    float4 RevEclipseSphere2;
    float4 RevEclipseSphere3;
    float4 RevEclipseAtmo;
    float4 RevPlanetLightSphere; // [14] unused here
    float4 RevPlanetLightParams; // [15] unused here
};

StructuredBuffer<float4> RevRoomMaskBuf : register(t103);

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

// Exact sealed-room id of a pixel (RoomMask cell.w). 0.0 = exterior / open doorway / no hit / Weather absent / legacy buffer.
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
