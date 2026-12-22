// RevRenderEngine - Route 2b: Native-HUD Motion-Vector TAAU Resolve (cs_5_0)
// Dispatched at NATIVE resolution; reads the jittered internal-resolution scene, reprojects the native-resolution
// history analytically (camera-relative At0 matrices), clips it against a 3x3 YCoCg variance box and writes the
// new native history. Sharpening / backbuffer encode live in TaauRcasPresent.hlsl and never feed back into history.
//
// Jitter contract (RenderEngineMath.ComputeProjectionJitterNdc, Frame.hlsli:211-213):
//   M31 = -2*jx/W, M32 = +2*jy/H  =>  a scene point at unjittered UV u lands in CurrentColorTex at u + (jx/W, jy/H).
//   Native pixel center nativeUv therefore reads the internal image at nativeUv + jitterUv.

cbuffer TaauResolveCB : register(b1)
{
    float4x4 CurrInvViewProjAt0UnjitT; // uploaded with Matrix.Transpose => row-vector mul(v, m)
    float4x4 PrevViewProjAt0UnjitT;

    float CameraDeltaX;                // currCameraPos - prevCameraPos (world units)
    float CameraDeltaY;
    float CameraDeltaZ;
    float ResetHistory;

    uint InternalWidth;
    uint InternalHeight;
    uint NativeWidth;
    uint NativeHeight;

    float InvInternalWidth;
    float InvInternalHeight;
    float InvNativeWidth;
    float InvNativeHeight;

    float JitterPxX;                   // internal pixels, +x right, +y down
    float JitterPxY;
    float Proj33;
    float Proj43;

    float SkyLinearDepth;
    float HasOpaqueDepthRef;
    float InputIsLinear;
    float DebugMode;
    float4 CurCharBaseRadius;
    float4 CurCharAxisHeight;
    float4 PrevCharBaseRadius;
    float4 PrevCharAxisHeight;
    float4 CharMoveDelta;
    float HasVelocityBuffer;
    float HasReactiveMask;
    float VelocityDirection;
    float Pad0;
};

Texture2D<float4> CurrentColorTex       : register(t0); // internal res
Texture2D<float4> HistoryColorTex       : register(t1); // native linear RGB; .a: 0=sky, +depth=world, -depth=local character
Texture2D<float>  CurrentDepthTex       : register(t2); // internal res, reversed-Z native depth (post water/transparent)
Texture2D<float2> OpaqueDepthPyramidTex : register(t3); // internal res, opaque linear depth in .r (mip 0)
Texture2D<float2> VelocityTex           : register(t107); // Signed unjittered delta in internal pixels.
Texture2D<float> ReactiveMaskTex        : register(t108);

SamplerState LinearClampSampler : register(s6);
SamplerState PointClampSampler  : register(s7);

RWTexture2D<float4> OutHistoryTex : register(u0);       // native res, R16G16B16A16_Float

// SE 1.211 reversed-Z (near 0.05 m): the sky clear is exactly 0.0; a planet seen from 500 km writes 0.05/5e5 = 1e-7, from 1000 km 5e-8.
// 1e-11 keeps planets out to ~5,000,000 km classified as geometry while still catching the exact-zero clear.
static const float kMinDepth = 1e-11f;
static const float kSkyDepth = 1e-5f;

float3 SrgbToLinear(float3 c)
{
    float3 lo = c / 12.92f;
    float3 hi = pow(max((c + 0.055f) / 1.055f, 0.0f), 2.4f);
    return lerp(hi, lo, step(c, 0.04045f));
}

float3 DecodeInput(float3 c)
{
    c = max(c, 0.0f);
    return (InputIsLinear >= 0.5f) ? c : SrgbToLinear(c);
}

float3 RgbToYCoCg(float3 c)
{
    return float3(0.25f * c.r + 0.5f * c.g + 0.25f * c.b,
                  0.5f * c.r - 0.5f * c.b,
                  -0.25f * c.r + 0.5f * c.g - 0.25f * c.b);
}

float3 YCoCgToRgb(float3 c)
{
    return float3(c.x + c.y - c.z, c.x + c.z, c.x - c.y - c.z);
}

float LinearizeDepth(float d)
{
    if (d <= kMinDepth)
        return SkyLinearDepth;
    float z = abs(Proj43) / max(abs(d + Proj33), 1e-12f);
    // Same 60 km cap as DepthPyramid.hlsl (RenderEngineMath.MaxLinearDepth): post-water depth and OpaqueDepthPyramidTex agree, so
    // orbital planets map to SkyLinearDepth on both sides and never trip the reactive (postZ < opaqueZ) test.
    return (z > 60000.0f) ? SkyLinearDepth : z;
}
float EncodeHistoryDepthCode(float hwDepth, bool isSkyPixel)
{
    if (isSkyPixel) return 0.0f;
    if (hwDepth <= kMinDepth) return 0.15f; // reactive solid (water/transparent) over sky depth
    float linZ = max(LinearizeDepth(hwDepth), 0.0f);
    return saturate(0.15f + 0.85f * log2(1.0f + min(linZ, 16384.0f)) / 14.0f);
}

// worldH.w = d / near for reversed-Z, so a 1e-12 guard still resolves planets at ~5e10 m (the old 1e-6 guard clamped everything past 50,000 km).
float3 DehomogenizeWorld(float4 worldH)
{
    return worldH.xyz / max(abs(worldH.w), 1e-12f) * ((worldH.w < 0.0f) ? -1.0f : 1.0f);
}

float DistToCapsule(float3 p, float3 a, float3 axis, float h, float r)
{
    float t = clamp(dot(p - a, axis), 0.0f, h);
    return length(p - (a + axis * t)) - r;
}

// Inspect unfiltered footprint codes: signed alpha must NEVER be interpolated
// before classification (world + character can otherwise cancel into "sky").
bool HistoryClassMismatch(float2 uv, bool character)
{
    if (CurCharBaseRadius.w <= 0.01f && PrevCharBaseRadius.w <= 0.01f)
        return false;
    float4 codes = HistoryColorTex.GatherAlpha(PointClampSampler, uv);
    return character ? any(codes >= -0.05f) : any(codes < -0.05f);
}

float3 ClipToAabb(float3 center, float3 extents, float3 p)
{
    float3 v = p - center;
    float3 a = abs(v / extents);
    float m = max(a.x, max(a.y, a.z));
    return (m > 1.0f) ? (center + v / m) : p;
}

float4 SampleHistoryCatmullRom(float2 uv, bool nonNegative, bool character, float nearFgCodeMax,
    out float prevCodeMin, out float prevCodeMax, out bool classMismatch)
{
    float2 texSize = float2(NativeWidth, NativeHeight);
    float2 invSize = float2(InvNativeWidth, InvNativeHeight);

    float2 samplePos = uv * texSize;
    float2 tc1 = floor(samplePos - 0.5f) + 0.5f;
    float2 f = samplePos - tc1;

    float2 w0 = f * (-0.5f + f * (1.0f - 0.5f * f));
    float2 w1 = 1.0f + f * f * (-2.5f + 1.5f * f);
    float2 w2 = f * (0.5f + f * (2.0f - 1.5f * f));
    float2 w3 = f * f * (-0.5f + 0.5f * f);

    float2 w12 = w1 + w2;
    float2 tc0 = (tc1 - 1.0f) * invSize;
    float2 tc3 = (tc1 + 2.0f) * invSize;
    float2 tc12 = (tc1 + w2 / max(w12, 1e-6f)) * invSize;

    float wTop = w12.x * w0.y;
    float wLeft = w0.x * w12.y;
    float wMid = w12.x * w12.y;
    float wRight = w3.x * w12.y;
    float wBottom = w12.x * w3.y;

    float4 s1 = HistoryColorTex.SampleLevel(LinearClampSampler, float2(tc12.x, tc0.y), 0);
    float4 s2 = HistoryColorTex.SampleLevel(LinearClampSampler, float2(tc0.x, tc12.y), 0);
    float4 s3 = HistoryColorTex.SampleLevel(LinearClampSampler, float2(tc12.x, tc12.y), 0);
    float4 s4 = HistoryColorTex.SampleLevel(LinearClampSampler, float2(tc3.x, tc12.y), 0);
    float4 s5 = HistoryColorTex.SampleLevel(LinearClampSampler, float2(tc12.x, tc3.y), 0);
    prevCodeMin = min(abs(s1.a), min(abs(s2.a), min(abs(s3.a), min(abs(s4.a), abs(s5.a)))));
    prevCodeMax = max(abs(s1.a), max(abs(s2.a), max(abs(s3.a), max(abs(s4.a), abs(s5.a)))));
    classMismatch = HistoryClassMismatch(float2(tc12.x, tc0.y), character)
        || HistoryClassMismatch(float2(tc0.x, tc12.y), character)
        || HistoryClassMismatch(float2(tc12.x, tc12.y), character)
        || HistoryClassMismatch(float2(tc3.x, tc12.y), character)
        || HistoryClassMismatch(float2(tc12.x, tc3.y), character);

    float4 sum = s1 * wTop + s2 * wLeft + s3 * wMid + s4 * wRight + s5 * wBottom;
    float4 h = sum / max(wTop + wLeft + wMid + wRight + wBottom, 1e-6f);
    // Positive bilinear reconstruction near silhouettes preserves color mixtures,
    // not merely component-wise ranges (negative lobes can invert channel ordering).
    // Also cover departing limbs outside the CURRENT 3x3 footprint: their old
    // color can still occupy a Catmull-Rom outer tap under camera translation.
    float nearHistMax = max(nearFgCodeMax, 0.36f);
    bool historyNearForeground =
        (abs(s1.a) >= 0.15f && abs(s1.a) < nearHistMax) ||
        (abs(s2.a) >= 0.15f && abs(s2.a) < nearHistMax) ||
        (abs(s3.a) >= 0.15f && abs(s3.a) < nearHistMax) ||
        (abs(s4.a) >= 0.15f && abs(s4.a) < nearHistMax) ||
        (abs(s5.a) >= 0.15f && abs(s5.a) < nearHistMax);
    if (nonNegative || historyNearForeground)
        h = s3;
    if (!all(isfinite(h)))
        h = float4(0.0f, 0.0f, 0.0f, 0.0f);
    float3 tapMin = min(s1.rgb, min(s2.rgb, min(s3.rgb, min(s4.rgb, s5.rgb))));
    float3 tapMax = max(s1.rgb, max(s2.rgb, max(s3.rgb, max(s4.rgb, s5.rgb))));
    return float4(clamp(h.rgb, max(tapMin, 0.0f), max(tapMax, 0.0f)), saturate(abs(h.a)));
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= NativeWidth || dtid.y >= NativeHeight)
        return;

    float2 invInt = float2(InvInternalWidth, InvInternalHeight);
    float2 invNat = float2(InvNativeWidth, InvNativeHeight);
    float2 intSize = float2(InternalWidth, InternalHeight);
    int2 intMax = int2(InternalWidth - 1u, InternalHeight - 1u);
    float2 jitterUv = float2(JitterPxX, JitterPxY) * invInt;

    float2 nativeUv = (float2(dtid.xy) + 0.5f) * invNat;

    // ---- Center depth & reactive mask (required for curIsSky and depth-edge sampling guard before dilation) ----
    float2 unjitteredSampleUv = clamp(nativeUv + jitterUv, 0.5f * invInt, 1.0f - 0.5f * invInt);
    int2 intPx = clamp(int2(unjitteredSampleUv * intSize), int2(0, 0), intMax);
    float centerDepth = CurrentDepthTex.Load(int3(intPx, 0));

    float reactive = 0.0f;
    if (HasOpaqueDepthRef > 0.5f)
    {
        float postZ = LinearizeDepth(centerDepth);
        float opaqueZ = OpaqueDepthPyramidTex.Load(int3(intPx, 0)).r;
        if (postZ < opaqueZ * 0.992f)
            reactive = max(reactive, 0.85f);
    }
    float depthReactive = reactive;
    bool curIsSky = centerDepth <= kMinDepth && depthReactive < 0.5f;
    float curDepthCode = EncodeHistoryDepthCode(centerDepth, curIsSky);
    float2 centerUv = (float2(intPx) + 0.5f) * invInt - jitterUv;
    float2 centerNdc = float2(centerUv.x * 2.0f - 1.0f, 1.0f - centerUv.y * 2.0f);
    float3 curWorldPos = float3(0.0f, 0.0f, 0.0f);
    bool inCurChar = false;
    if (!curIsSky && CurCharBaseRadius.w > 0.01f)
    {
        curWorldPos = DehomogenizeWorld(mul(float4(centerNdc, centerDepth, 1.0f), CurrInvViewProjAt0UnjitT));
        inCurChar = DistToCapsule(curWorldPos, CurCharBaseRadius.xyz, CurCharAxisHeight.xyz,
            CurCharAxisHeight.w, CurCharBaseRadius.w) <= 0.0f;
    }

    // ---- 3x3 depth neighborhood (shared by velocity dilation, depth-edge point-load guard, and skyStable) ----
    float bestDepth = centerDepth;
    int2 bestPx = intPx;

    int2 pE = clamp(intPx + int2(1, 0), int2(0, 0), intMax);
    int2 pW = clamp(intPx + int2(-1, 0), int2(0, 0), intMax);
    int2 pS = clamp(intPx + int2(0, 1), int2(0, 0), intMax);
    int2 pN = clamp(intPx + int2(0, -1), int2(0, 0), intMax);
    float dE = CurrentDepthTex.Load(int3(pE, 0));
    float dW = CurrentDepthTex.Load(int3(pW, 0));
    float dS = CurrentDepthTex.Load(int3(pS, 0));
    float dN = CurrentDepthTex.Load(int3(pN, 0));
    float dNE = CurrentDepthTex.Load(int3(clamp(intPx + int2(1, -1), int2(0, 0), intMax), 0));
    float dNW = CurrentDepthTex.Load(int3(clamp(intPx + int2(-1, -1), int2(0, 0), intMax), 0));
    float dSE = CurrentDepthTex.Load(int3(clamp(intPx + int2(1, 1), int2(0, 0), intMax), 0));
    float dSW = CurrentDepthTex.Load(int3(clamp(intPx + int2(-1, 1), int2(0, 0), intMax), 0));
    bool allSky3x3 = (centerDepth <= kMinDepth) && (dE <= kMinDepth) && (dW <= kMinDepth) && (dS <= kMinDepth) && (dN <= kMinDepth)
        && (dNE <= kMinDepth) && (dNW <= kMinDepth) && (dSE <= kMinDepth) && (dSW <= kMinDepth);

    // v0.7.2+: dynamic 3P foreground envelope from character camera distance.
    // When no character mask is active (1P, cockpit, Gate8 girders, W4-G2 stars),
    // nearFgLimitZ == 8 and nearEdgeLimitZ == 10; dilationGuardZ keeps an 18 m floor
    // strictly on steep cliffs (centerLinZ > closestLinZ * 1.5 + 1.0) so unmasked
    // multiplayer silhouettes do not lend foreground parallax to distant terrain.
    bool hasCharMask = (CurCharBaseRadius.w > 0.01f) || (PrevCharBaseRadius.w > 0.01f);
    float charCamDist = (CurCharBaseRadius.w > 0.01f)
        ? length(CurCharBaseRadius.xyz)
        : ((PrevCharBaseRadius.w > 0.01f) ? length(PrevCharBaseRadius.xyz) : 0.0f);
    float nearFgLimitZ = hasCharMask ? clamp(charCamDist + 3.0f, 8.0f, 24.0f) : 8.0f;
    float nearEdgeLimitZ = hasCharMask ? clamp(charCamDist + 4.0f, 10.0f, 26.0f) : 10.0f;
    float dilationGuardZ = max(nearEdgeLimitZ + 2.0f, 18.0f);
    float nearFgCodeMax = saturate(0.15f + 0.85f * log2(1.0f + nearFgLimitZ) / 14.0f);

    float centerLinZ = LinearizeDepth(centerDepth);
    float nearDepth = max(centerDepth, max(max(dE, dW), max(max(dS, dN), max(max(dNE, dNW), max(dSE, dSW)))));
    float farDepth = min(centerDepth, min(min(dE, dW), min(min(dS, dN), min(min(dNE, dNW), min(dSE, dSW)))));
    float nearLinZ = LinearizeDepth(nearDepth);
    bool nearFgEdge = nearLinZ < nearEdgeLimitZ && LinearizeDepth(farDepth) > nearLinZ * 1.25f + 0.25f;
    bool nearForeground = !curIsSky && centerLinZ < nearFgLimitZ;

    // SKY GUARD: when curIsSky, SKIP 5-cross foreground velocity dilation entirely so sky/cloud pixels
    // NEVER inherit a nearby 3P astronaut's 4 m parallax velocity.
    if (!curIsSky && !inCurChar)
    {
        if (dE > bestDepth) { bestDepth = dE; bestPx = pE; }
        if (dW > bestDepth) { bestDepth = dW; bestPx = pW; }
        if (dS > bestDepth) { bestDepth = dS; bestPx = pS; }
        if (dN > bestDepth) { bestDepth = dN; bestPx = pN; }
    }
    // Camera-only motion cannot follow animated limbs. Never lend their parallax to a distant surface.
    float closestLinZ = LinearizeDepth(bestDepth);
    if (centerLinZ < nearEdgeLimitZ || (closestLinZ < dilationGuardZ && centerLinZ > closestLinZ * 1.5f + 1.0f))
    {
        bestDepth = centerDepth;
        bestPx = intPx;
    }

    // ---- Current color at the jitter-cancelled position ----
    // On sky/cloud pixels touching any 3x3 foreground silhouette (e.g. 3P astronaut inside clouds at 80% TAAU),
    // point-load the exact sky texel so LinearClampSampler never bilinearly bleeds astronaut color into the cloud.
    bool skyAdjacentFg = curIsSky && !allSky3x3;
    float3 current = DecodeInput((skyAdjacentFg || (nearFgEdge && centerLinZ > nearEdgeLimitZ + 2.0f))
        ? CurrentColorTex.Load(int3(intPx, 0)).rgb
        : CurrentColorTex.SampleLevel(LinearClampSampler, unjitteredSampleUv, 0).rgb);

    // The selected texel was rasterized with the jittered projection: its scene point sits at (texel center - jitter).
    // Compute the dilated motion vector (reprojBestUv - unjUv) and apply it to nativeUv so static cameras sample
    // exact nativeUv with zero texel-quantization or dilation offset!
    float2 bestUv = (float2(bestPx) + 0.5f) * invInt;
    float2 unjUv = bestUv - jitterUv;
    float2 ndc = float2(unjUv.x * 2.0f - 1.0f, 1.0f - unjUv.y * 2.0f);

    // ---- Analytic camera motion (camera-relative At0 space) ----
    bool isSky = bestDepth <= kMinDepth;
    float4 worldH = mul(float4(ndc, isSky ? kSkyDepth : bestDepth, 1.0f), CurrInvViewProjAt0UnjitT);
    float3 P0 = DehomogenizeWorld(worldH);
    float3 prevWorld = isSky ? P0 : (P0 + float3(CameraDeltaX, CameraDeltaY, CameraDeltaZ)); // sky: rotation-only
    if (inCurChar)
        prevWorld = curWorldPos + float3(CameraDeltaX, CameraDeltaY, CameraDeltaZ) - CharMoveDelta.xyz;
    float4 prevClip = mul(float4(prevWorld, 1.0f), PrevViewProjAt0UnjitT);
    bool prevBehind = prevClip.w <= 1e-6f;
    float invW = prevBehind ? 0.0f : (1.0f / prevClip.w);
    float2 reprojBestUv = float2(prevClip.x * invW * 0.5f + 0.5f, 0.5f - prevClip.y * invW * 0.5f);
    float2 velocityUv = prevBehind ? float2(0.0f, 0.0f) : (reprojBestUv - unjUv);
    // Keep the existing analytic sky and post-opaque (e.g. water) reprojection.
    // Read velocity at the same depth-selected texel rather than interpolating across edges.
    bool usedVelocity = false;
    if (HasVelocityBuffer > 0.5f && !curIsSky && !isSky && depthReactive < 0.5f)
    {
        float2 mv = VelocityTex.Load(int3(bestPx, 0));
        if (all(isfinite(mv)) && all(abs(mv) <= intSize))
        {
            velocityUv = mv * invInt * VelocityDirection;
            prevBehind = false;
            usedVelocity = true;
        }
    }
    float externalReactive = 0.0f;
    if (HasReactiveMask > 0.5f)
    {
        float mask = ReactiveMaskTex.Load(int3(intPx, 0));
        if (isfinite(mask)) externalReactive = saturate(mask);
    }
    float2 prevUv = nativeUv + velocityUv;
    bool prevOutside = prevBehind || prevUv.x < 0.0f || prevUv.x > 1.0f || prevUv.y < 0.0f || prevUv.y > 1.0f;

#ifdef REV_DISABLE_SKY_STABLE
    bool skyStable = false;
#else
    bool skyStable = allSky3x3 && depthReactive < 0.5f;
#endif
    if (!skyStable)
        reactive = max(reactive, externalReactive);

    // ---- 3x3 internal neighborhood in YCoCg (Karis 1/(1+Y) weighted moments) ----
    float3 m1 = float3(0.0f, 0.0f, 0.0f);
    float3 ycMin = float3(1e9f, 1e9f, 1e9f);
    float3 ycMax = float3(-1e9f, -1e9f, -1e9f);
    float3 rgbMin = float3(1e9f, 1e9f, 1e9f);
    float3 rgbMax = float3(0.0f, 0.0f, 0.0f);
    float3 m2 = float3(0.0f, 0.0f, 0.0f);
    float sumW = 0.0f;
    [unroll]
    for (int dy = -1; dy <= 1; ++dy)
    {
        [unroll]
        for (int dx = -1; dx <= 1; ++dx)
        {
            int2 p = clamp(intPx + int2(dx, dy), int2(0, 0), intMax);
            float3 rgb = DecodeInput(CurrentColorTex.Load(int3(p, 0)).rgb);
            float3 yc = RgbToYCoCg(rgb);
            rgbMin = min(rgbMin, rgb);
            rgbMax = max(rgbMax, rgb);
            float w = 1.0f / (1.0f + yc.x);
            m1 += yc * w;
            ycMin = min(ycMin, yc);
            ycMax = max(ycMax, yc);
            m2 += yc * yc * w;
            sumW += w;
        }
    }
    float invSumW = 1.0f / max(sumW, 1e-6f);
    m1 *= invSumW;
    float3 sigma = sqrt(max(m2 * invSumW - m1 * m1, 0.0f));

    // ---- Temporal accumulation ----
    float3 resolved = current;
    if (ResetHistory <= 0.5f && !prevOutside && (!inCurChar || usedVelocity || CharMoveDelta.w > 0.5f))
    {
        float speedPx = length((prevUv - nativeUv) * float2(NativeWidth, NativeHeight));
        if (!skyStable)
            reactive = max(reactive, saturate((speedPx - 2.0f) / 16.0f) * 0.6f);

        float prevCodeMin;
        float prevCodeMax;
        bool classMismatch;
        float4 history = SampleHistoryCatmullRom(prevUv, inCurChar || nearForeground || nearFgEdge,
            inCurChar, nearFgCodeMax, prevCodeMin, prevCodeMax, classMismatch);
        bool skySolidMismatch = curIsSky ? (prevCodeMax > 0.0001f) : (prevCodeMin < 0.05f);
        // 3 -> 4 m is 0.01955 in log-depth code; reject it without disturbing
        // the smaller subpixel depth drift of stationary near geometry.
        // Also tighten when HISTORY was inside the near-foreground envelope (e.g. a 14 m
        // astronaut or 7 m limb vacating onto farther 10..20 m terrain beyond nearFgLimitZ).
        bool historyWasNearFg = (prevCodeMin >= 0.15f && prevCodeMin < nearFgCodeMax);
        float depthThreshold = (inCurChar || nearForeground || nearFgEdge || historyWasNearFg) ? 0.012f : 0.045f;
        bool solidDepthJump = (!curIsSky) && (curDepthCode < prevCodeMin - depthThreshold ||
            curDepthCode > prevCodeMax + depthThreshold || (!nearFgEdge && abs(curDepthCode - history.a) > depthThreshold));
        bool coverageReject = classMismatch || skySolidMismatch || solidDepthJump;
        if (!coverageReject)
        {
            float3 histYc = RgbToYCoCg(history.rgb);
            float lumaDiff = abs(histYc.x - m1.x) / (m1.x + 0.05f);
            if (!skyStable)
                reactive = max(reactive, saturate((lumaDiff - 0.35f) / 0.65f) * 0.5f);
            float nearChange = 0.0f;
            if (inCurChar || nearForeground || nearFgEdge)
            {
                // Subpixel jitter changes current edge coverage even on a stationary girder.
                // React to history outside the current color neighborhood, not that coverage change.
                float3 colorDelta = max(ycMin - histYc, histYc - ycMax);
                nearChange = saturate((max(colorDelta.x, max(colorDelta.y, colorDelta.z)) - 0.002f) / 0.02f);
                reactive = max(reactive, nearChange);
            }

            if (skyStable)
            {
                // v0.7.3: pure sky over pure sky — preserve real sub-pixel stars (W4-G2) while rejecting
                // moving screen-space bloom halos / jetpack flames / 1P tool glow over deep space.
                // On a static celestial sphere reprojected rotation-only, history at a real star can
                // exceed jitter-cancelled bilinear current only by sub-pixel peak attenuation and
                // never creates non-zero blue/white glow over empty black space or around distant stars.
                float3 skyRgbHi = min(rgbMax + 0.65f * (rgbMax - rgbMin), current * 8.0f) + 1e-5f;
                float3 skyRgbLo = rgbMin;
                float3 skyOut = max(max(skyRgbLo - history.rgb, history.rgb - skyRgbHi), 0.0f);
                // Also reject chroma mismatches (e.g. blue astronaut bloom passing over a white star skirt):
                // a static star preserves hue across frames so Co/Cg stays inside the 3x3 chroma span.
                float2 chromaPad = 0.65f * (ycMax.yz - ycMin.yz) + 1e-5f;
                float2 skyChromaLo = ycMin.yz - chromaPad;
                float2 skyChromaHi = ycMax.yz + chromaPad;
                float2 chromaOut = max(max(skyChromaLo - histYc.yz, histYc.yz - skyChromaHi), 0.0f);
                float skyOutMax = max(max(skyOut.r, max(skyOut.g, skyOut.b)), max(chromaOut.x, chromaOut.y));
                float skyReject = saturate((skyOutMax - 0.0004f) / 0.0036f);
                reactive = max(reactive, skyReject);

                // Clamp in RGB + chroma (eliminates the old 0.004 linear YCoCg floor that left
                // 25-frame sRGB 10..22/255 trails in space and avoids ClipToAabb pulling dark pixels
                // toward bright star neighbors).
                float3 skyClippedYc = RgbToYCoCg(clamp(history.rgb, skyRgbLo, skyRgbHi));
                skyClippedYc.yz = clamp(skyClippedYc.yz, skyChromaLo, skyChromaHi);
                histYc = RgbToYCoCg(clamp(YCoCgToRgb(skyClippedYc), skyRgbLo, skyRgbHi));
            }
            else
            {
                float gamma = lerp(1.25f, 0.65f, reactive);
                if ((nearForeground || nearFgEdge) && nearChange > 0.0f)
                    gamma = min(gamma, 0.65f);
                float3 extents = max(gamma * sigma, 0.004f);
                histYc = ClipToAabb(m1, extents, histYc);
            }

            float alpha = lerp(0.10f, 0.55f, reactive);
            if (!skyStable)
                alpha = max(alpha, externalReactive);
            if (skyStable && reactive > 0.0f)
                alpha = max(alpha, lerp(0.10f, 1.0f, reactive));
            if (!skyStable)
                alpha = saturate(alpha + saturate((speedPx - 1.0f) / 12.0f) * 0.25f);
            if ((nearForeground || nearFgEdge) && nearChange > 0.0f)
                alpha = max(alpha, lerp(0.35f, 1.0f, nearChange));
            // v0.7.3: camera-locked 1P held tools/arms (< 1.35 m) rotate with the camera rather than
            // static world space; keep them crisp during camera turns without hurting stationary AA.
            if (!hasCharMask && !curIsSky && centerLinZ < 1.35f && speedPx > 2.0f)
                alpha = max(alpha, 0.85f);
            if (inCurChar)
            {
                // Rigid translation follows the torso; limb animation and 3P spin-in-place rotation are reactive.
                if (dot(CharMoveDelta.xyz, CharMoveDelta.xyz) > 0.000004f || speedPx > 2.0f)
                    alpha = max(alpha, 0.80f);
                if (nearChange > 0.08f)
                    alpha = 1.0f;
                histYc = RgbToYCoCg(clamp(history.rgb, rgbMin, rgbMax));
            }

            float3 curYc = RgbToYCoCg(current);
            float wc = alpha / (1.0f + curYc.x);
            float wh = (1.0f - alpha) / (1.0f + max(histYc.x, 0.0f));
            // YCoCg boxes are not RGB gamut bounds; constrain every non-sky
            // inverse transform to the current 3x3 source neighborhood too.
            // On sky-adjacent silhouette pixels (curIsSky && !allSky3x3), also cap by
            // current * 8.0 + 1e-5 so foreground RGB inside the 3x3 cannot anchor bloom trails.
            float3 clippedRgb = max(YCoCgToRgb(histYc), 0.0f);
            if (!skyStable)
                clippedRgb = clamp(clippedRgb, rgbMin, rgbMax);
            if (curIsSky)
                clippedRgb = min(clippedRgb, current * 8.0f + 1e-5f);
            resolved = (current * wc + clippedRgb * wh) / max(wc + wh, 1e-6f);
        }
    }

    if (!all(isfinite(resolved)))
        resolved = current;

    OutHistoryTex[dtid.xy] = float4(max(resolved, 0.0f), inCurChar ? -curDepthCode : curDepthCode);
}
