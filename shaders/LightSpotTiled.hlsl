// RevRenderEngine - Route 4C: fullscreen additive tiled spotlights (vs_5_0 / ps_5_0)
// Standalone (zero GameContent includes). GBuffer decode matches SE 1.211 Gbuffer.hlsli.
// NEVER clip() inside the per-light loop (that would drop the whole pixel).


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

cbuffer LightSpotTiledCb : register(b0)
{
    matrix InvViewProjT;
    uint ScreenWidth;
    uint ScreenHeight;
    uint TilesX;
    uint TilesY;
    uint MaxSpotsPerTile;
    uint RoomGridCount;
    float RoomLightEnabled;
    float AoSpotLight;
    float4 EyeOffsetInWorld;
};

Texture2D<float4> GBuffer0Tex : register(t0);
Texture2D<float4> GBuffer1Tex : register(t1);
Texture2D<float4> GBuffer2Tex : register(t2);
Texture2D<float> NativeDepthTex : register(t3);
StructuredBuffer<RevSpotLightGpu> SpotLights : register(t4);
StructuredBuffer<uint> TileIndices : register(t5);
Texture2D<float4> ReflectorMaskTex : register(t6);
StructuredBuffer<float4> RoomMaskBuf : register(t7);
SamplerState LinearClampSampler : register(s0);

#define TILE_SIZE 16
#define M_PI 3.14159265358979323846
#define DIELECTRIC_F0 0.04f

RevSpotLightGpu LoadSpot(uint i)
{
    return SpotLights[i];
}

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

float3 ReconstructPosCamRel(float2 uv, float nativeDepth)
{
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
    float4 h = mul(float4(ndc, nativeDepth, 1.0f), InvViewProjT);
    float invW = (abs(h.w) > 1e-8f) ? (1.0f / h.w) : 0.0f;
    return h.xyz * invW;
}

float3x3 RecoverViewToWorld()
{
    // Near-plane (complementary native Z = 1) is parallel to view XY: recover camera axes from InvViewProj.
    float4 cH = mul(float4(0.0f, 0.0f, 1.0f, 1.0f), InvViewProjT);
    float4 rH = mul(float4(0.05f, 0.0f, 1.0f, 1.0f), InvViewProjT);
    float4 uH = mul(float4(0.0f, 0.05f, 1.0f, 1.0f), InvViewProjT);
    float3 c = cH.xyz / max(abs(cH.w), 1e-8f);
    float3 right = rH.xyz / max(abs(rH.w), 1e-8f) - c;
    float3 up = uH.xyz / max(abs(uH.w), 1e-8f) - c;
    right = normalize(right);
    up = normalize(up - right * dot(up, right));
    float3 back = normalize(cross(right, up));
    return float3x3(right, up, back);
}

float2 GetAttenuation(float distance, float range, float fallOff)
{
    float d = distance / max(range, 1e-4f);
    float dq = d * d;
    float dq1 = 1.0f - dq * dq;
    float attenuationHard = dq1 * dq1 * dq1;
    float attenuationDiffuse = 1.0f / (1.0f + fallOff * dq);
    return float2(attenuationHard, attenuationDiffuse);
}

float3 FresnelSchlick(float cosTheta, float3 f0, float fresnelStrength)
{
    float f = saturate(1.0f - cosTheta);
    float f2 = f * f;
    f *= f2 * f2;
    return lerp(f0, float3(1.0f, 1.0f, 1.0f), f * fresnelStrength);
}

float3 SpecularPhong(float ln, float nh, float vn, float vh, float3 f0, float gloss)
{
    gloss = min(gloss, 0.995f);
    float specExp = -10.0f / log2(gloss * 0.968f + 0.03f);
    specExp *= specExp;
    float phongNormalize = (specExp + 4.0f) / (8.0f * M_PI);
    float phong = phongNormalize * pow(max(nh, 1e-6f), specExp);
    float horizon = 1.0f - ln;
    horizon *= horizon;
    horizon *= horizon;
    phong = phong - phong * horizon;
    float3 fres = FresnelSchlick(vn, f0, gloss * gloss);
    return min(fres * phong, 100.0f);
}

float3 DiffuseLambert(float3 albedo)
{
    return albedo / M_PI;
}

float3 MaterialRadiance(float3 albedo, float3 f0, float gloss, float3 N, float3 L, float3 V, float3 H, float dFactor)
{
    float ln = saturate(dot(L, N));
    float vn = saturate(dot(V, N));
    float nh = saturate(dot(N, H));
    float vh = saturate(dot(V, H));
    float3 diffuseLight = DiffuseLambert(albedo) * dFactor;
    float3 specularLight = SpecularPhong(ln, nh, vn, vh, f0, gloss);
    return (diffuseLight + specularLight) * ln;
}

float3 EvalSpotPenumbraMask(float ldac, float apertureCos, float innerCos, float3 rawMask)
{
    float3 rloOut = rawMask;
    if (innerCos > 0.0f)
    {
        float safeInner = max(innerCos, apertureCos + 1e-4f);
        float ang = saturate((ldac - apertureCos) / (safeInner - apertureCos));
        ang *= ang;
        rloOut = lerp(float3(1.0f, 1.0f, 1.0f), rawMask, 0.35f) * ang;
    }
    return rloOut;
}

float3 CalcAreaLightRadiance(
    float3 albedo, float3 f0, float gloss, float3 N, float3 V,
    float3 surfaceToLight, float dist, float3 lightColor,
    float gFactor, float dFactor, float emitterRadius)
{
    float safeDist = max(dist, 1e-4f);
    float3 L = surfaceToLight / safeDist;
    if (emitterRadius <= 0.0f)
    {
        float3 H = normalize(V + L);
        return lightColor * MaterialRadiance(albedo, f0, gloss * gFactor, N, L, V, H, dFactor);
    }
    else
    {
        float rEmit = clamp(emitterRadius, 0.0f, 2.0f);
        float3 R = reflect(-V, N);
        float3 centerToRay = dot(surfaceToLight, R) * R - surfaceToLight;
        float cLen = length(centerToRay);
        float3 closestPt = surfaceToLight + centerToRay * saturate(rEmit / max(cLen, 1e-4f));
        float cpLenSq = dot(closestPt, closestPt);
        float3 Lspec = (cpLenSq > 1e-8f) ? (closestPt * rsqrt(cpLenSq)) : L;
        float3 vhSum = V + Lspec;
        float vhLenSq = dot(vhSum, vhSum);
        float3 Hspec = (vhLenSq > 1e-8f) ? (vhSum * rsqrt(vhLenSq)) : N;

        float baseGloss = saturate(gloss * gFactor);
        float baseRough = 1.0f - baseGloss;
        float alpha = baseRough * baseRough;
        float alphaPrime = clamp(alpha + rEmit / (2.0f * max(safeDist, 0.15f)), 0.002f, 0.99f);
        float specGloss = 1.0f - sqrt(alphaPrime);

        float ndotl = dot(L, N);
        float ln = saturate(ndotl);
        float wrapRange = rEmit * 4.0f;
        if (safeDist < wrapRange && rEmit > 1e-4f)
        {
            float prox = saturate(1.0f - safeDist / wrapRange);
            float wrap = prox * 0.25f;
            float lnWrap = saturate((ndotl + wrap) / (1.0f + wrap));
            ln = max(ln, lerp(ln, lnWrap, 0.5f));
        }

        float vn = saturate(dot(V, N));
        float lnSpec = saturate(dot(Lspec, N));
        float nhSpec = saturate(dot(N, Hspec));
        float vhSpec = saturate(dot(V, Hspec));
        float3 diffuse = DiffuseLambert(albedo) * dFactor * ln;
        float3 specular = SpecularPhong(lnSpec, nhSpec, vn, vhSpec, f0, specGloss) * lnSpec;
        return lightColor * (diffuse + specular);
    }
}

float RevLookupRoomCellIdInGrid(int g, int cx, int cy, int cz)
{
    static const int HeaderSize = 7;
    static const int CellsOffset = 1 + 16 * HeaderSize;
    int hBase = 1 + g * HeaderSize;
    float4 minV = RoomMaskBuf[hBase + 4];
    float4 maxV = RoomMaskBuf[hBase + 5];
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
        float4 cell = RoomMaskBuf[CellsOffset + start + mid];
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

float RevSampleRoomId(float3 posCamRel, float3 normalW, float normalOff)
{
    if (RoomGridCount == 0u)
        return 0.0f;
    int gridCount = min((int)RoomGridCount, 16);
    if (gridCount <= 0)
        return 0.0f;

    float3 testPos = posCamRel + normalW * normalOff;
    static const int HeaderSize = 7;
    [loop]
    for (int g = 0; g < gridCount; g++)
    {
        int hBase = 1 + g * HeaderSize;
        float4 h6 = RoomMaskBuf[hBase + 6];
        float3 bd = testPos - h6.xyz;
        if (dot(bd, bd) > h6.w)
            continue;
        float4 h0 = RoomMaskBuf[hBase + 0];
        float3 ax = RoomMaskBuf[hBase + 1].xyz;
        float3 ay = RoomMaskBuf[hBase + 2].xyz;
        float3 az = RoomMaskBuf[hBase + 3].xyz;
        float3 rel = testPos - h0.xyz;
        float invS = h0.w;
        int cx = (int)floor(dot(rel, ax) * invS + 0.5f);
        int cy = (int)floor(dot(rel, ay) * invS + 0.5f);
        int cz = (int)floor(dot(rel, az) * invS + 0.5f);
        float id = RevLookupRoomCellIdInGrid(g, cx, cy, cz);
        if (id >= 0.0f)
            return id;
    }
    return 0.0f;
}

struct VsOut
{
    float4 Pos : SV_Position;
};

VsOut VSMain(uint vid : SV_VertexID)
{
    VsOut o;
    float2 uv = float2((vid << 1u) & 2u, vid & 2u);
    o.Pos = float4(uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f), 0.0f, 1.0f);
    return o;
}

float4 PSMain(VsOut input) : SV_Target0
{
    int2 maxPx = int2(int(ScreenWidth) - 1, int(ScreenHeight) - 1);
    int2 px = clamp(int2(input.Pos.xy), int2(0, 0), maxPx);
    float nativeDepth = NativeDepthTex.Load(int3(px, 0));
    if (nativeDepth <= 0.0f || nativeDepth >= 1.0f)
        discard;

    float2 uv = (float2(px) + 0.5f) / float2(float(ScreenWidth), float(ScreenHeight));
    float3 posCamRel = ReconstructPosCamRel(uv, nativeDepth);
    float4 gb0 = GBuffer0Tex.Load(int3(px, 0));
    float4 gb1 = GBuffer1Tex.Load(int3(px, 0));
    float4 gb2 = GBuffer2Tex.Load(int3(px, 0));

    float metalness = saturate(gb2.r);
    float gloss = saturate(gb2.g);
    float3 albedo = gb0.rgb * (1.0f - metalness);
    float3 f0 = lerp(float3(DIELECTRIC_F0, DIELECTRIC_F0, DIELECTRIC_F0), gb0.rgb, metalness);
    float aoRaw = max(gb1.b, 0.01f);
    float ao = saturate(1.0f - (1.0f - aoRaw) * AoSpotLight);

    float3x3 viewToWorld = RecoverViewToWorld();
    float3 nView = UnpackSeViewNormal(gb1.xy);
    float3 N = normalize(mul(nView, viewToWorld));
    float3 V = normalize(-posCamRel);

    float pixelRoomId = 0.0f;
    if (RoomLightEnabled > 0.5f && RoomGridCount > 0u)
        pixelRoomId = RevSampleRoomId(posCamRel, N, 0.25f);

    uint tileX = min(uint(px.x) / TILE_SIZE, TilesX - 1u);
    uint tileY = min(uint(px.y) / TILE_SIZE, TilesY - 1u);
    uint tileIndex = tileY * TilesX + tileX;
    uint tilesNum = TilesX * TilesY;
    uint maxPer = max(MaxSpotsPerTile, 1u);
    uint nLights = min(TileIndices[tileIndex], maxPer);

    float3 acc = float3(0.0f, 0.0f, 0.0f);
    bool hasCookieTex = EyeOffsetInWorld.w > 0.5f;

    [loop]
    for (uint i = 0u; i < nLights; i++)
    {
        uint li = TileIndices[tilesNum + tileIndex * maxPer + i];
        RevSpotLightGpu spot = LoadSpot(li);

        float lightRoomId = spot.Flags.x;
        if (RoomLightEnabled > 0.5f && pixelRoomId > 0.5f && lightRoomId > 0.5f && abs(pixelRoomId - lightRoomId) > 0.5f)
            continue;

        float3 surfaceToLight = spot.PosRange.xyz - posCamRel;
        float distance = length(surfaceToLight);
        float range = spot.PosRange.w;
        if (distance >= range || distance < 1e-5f)
            continue;

        float3 L = surfaceToLight / distance;
        float ldac = -dot(L, spot.DirAperture.xyz);
        if (ldac <= spot.DirAperture.w)
            continue;

        float2 attenuation = GetAttenuation(distance, range, spot.ColorFalloff.w);

        float3 mask3;
        if (hasCookieTex)
        {
            float4 smPos = mul(float4(posCamRel - EyeOffsetInWorld.xyz, 1.0f),
                float4x4(spot.ShadowMatT0, spot.ShadowMatT1, spot.ShadowMatT2, spot.ShadowMatT3));
            float invW = (abs(smPos.w) > 1e-8f) ? (1.0f / smPos.w) : 0.0f;
            float2 suv = smPos.xy * invW;
            float m = ReflectorMaskTex.SampleLevel(LinearClampSampler, suv, 0.0f).r;
            mask3 = m.xxx;
        }
        else
        {
            float t = saturate((ldac - spot.DirAperture.w) / max(1e-4f, 1.0f - spot.DirAperture.w));
            mask3 = (t * t).xxx;
        }

        mask3 = EvalSpotPenumbraMask(ldac, spot.DirAperture.w, spot.Params.z, mask3);
        float3 lightFactor = attenuation.x * ao * mask3;
        if (dot(lightFactor, lightFactor) < 1e-8f)
            continue;

        float3 radiance = CalcAreaLightRadiance(
            albedo, f0, gloss, N, V, surfaceToLight, distance, spot.ColorFalloff.rgb,
            spot.Params.x, spot.Params.y * attenuation.y, spot.Params.w);
        acc += lightFactor * radiance;
    }

    return float4(acc, 0.0f);
}
