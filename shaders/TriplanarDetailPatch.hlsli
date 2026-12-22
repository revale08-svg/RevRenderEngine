// RevRenderEngine Route 5B - TriplanarSampling.hlsli detail patch (RevRenderBus order 45, pixel stage).
// Injected in TWO parts by TriplanarDetailPatch.PatchTriplanarSamplingSource, split at the wrapper-marker line:
//   PART 1 (helpers) -> inserted immediately BEFORE "struct SlicesInfo" (after vanilla SampleTriplanarGrad).
//   PART 2 (fused)   -> replaces SampleTriplanarDistance..SampleTriplanarBranched immediately BEFORE
//                       "float3x3 TriplanarTangentSpace(".
// Runtime gate: TilingSetup._padding1 (b6, existing field, zero new slots). _padding1 <= 0.5 => every path
// executes bit-exact vanilla sampling & linear tier blending (0.000000 diff).
// Key Dual-Win fusion: stochastic tile setup & blend branch are computed ONCE per axis for (cm, ng, ext)
// together (3x less ALU/branching than separate per-channel calls), and macro breakup runs ONCE at the end
// of SampleTriplanarBranched (8x less IR than inside SampleTriplanar).
// No new CB / SRV / sampler: only TextureSampler + the existing texture arrays are used.

// ---------------------------------------------------------------------------------------------------------
// PART 1: compact branchless helpers
// ---------------------------------------------------------------------------------------------------------
#ifdef LQ
static const float REV_NEARFAR_BLEND = 0.15f;
#elif defined(MQ)
static const float REV_NEARFAR_BLEND = 0.30f;
#else
static const float REV_NEARFAR_BLEND = 0.45f;
#endif

// Wrap-safe 5-op Dave Hoskins hash13 in [0, 1).
float RevHash3(float3 p)
{
    float3 p3 = frac((p + 19.19f) * 0.1031f);
    p3 += dot(p3, p3.zyx + 31.32f);
    return frac((p3.x + p3.y) * p3.z);
}

// Smooth 3D value noise in [0, 1).
float RevValueNoise3D(float3 p)
{
    float3 c = floor(p);
    float3 f = p - c;
    float3 u = f * f * (3.0f - 2.0f * f);
    float n000 = RevHash3(c);
    float n100 = RevHash3(c + float3(1.0f, 0.0f, 0.0f));
    float n010 = RevHash3(c + float3(0.0f, 1.0f, 0.0f));
    float n110 = RevHash3(c + float3(1.0f, 1.0f, 0.0f));
    float n001 = RevHash3(c + float3(0.0f, 0.0f, 1.0f));
    float n101 = RevHash3(c + float3(1.0f, 0.0f, 1.0f));
    float n011 = RevHash3(c + float3(0.0f, 1.0f, 1.0f));
    float n111 = RevHash3(c + float3(1.0f, 1.0f, 1.0f));
    float x0 = lerp(lerp(n000, n100, u.x), lerp(n010, n110, u.x), u.y);
    float x1 = lerp(lerp(n001, n101, u.x), lerp(n011, n111, u.x), u.y);
    return lerp(x0, x1, u.z);
}

// Analytical 3D value noise value (.x in [0, 1)) + smooth exact partial derivatives (.yzw). Zero texture fetches.
float4 RevValueNoise3DGrad(float3 p)
{
    float3 c = floor(p);
    float3 f = p - c;
    float3 u = f * f * (3.0f - 2.0f * f);
    float3 du = 6.0f * f * (1.0f - f);
    float a  = RevHash3(c);
    float b  = RevHash3(c + float3(1.0f, 0.0f, 0.0f));
    float cc = RevHash3(c + float3(0.0f, 1.0f, 0.0f));
    float d  = RevHash3(c + float3(1.0f, 1.0f, 0.0f));
    float e  = RevHash3(c + float3(0.0f, 0.0f, 1.0f));
    float f1 = RevHash3(c + float3(1.0f, 0.0f, 1.0f));
    float g  = RevHash3(c + float3(0.0f, 1.0f, 1.0f));
    float h  = RevHash3(c + float3(1.0f, 1.0f, 1.0f));
    float k0 = a;
    float k1 = b - a;
    float k2 = cc - a;
    float k3 = e - a;
    float k4 = a - b - cc + d;
    float k5 = a - cc - e + g;
    float k6 = a - b - e + f1;
    float k7 = -a + b + cc - d + e - f1 - g + h;
    float val = k0 + k1 * u.x + k2 * u.y + k3 * u.z
              + k4 * u.x * u.y + k5 * u.y * u.z + k6 * u.z * u.x
              + k7 * u.x * u.y * u.z;
    float gx = du.x * (k1 + k4 * u.y + k6 * u.z + k7 * u.y * u.z);
    float gy = du.y * (k2 + k5 * u.z + k4 * u.x + k7 * u.z * u.x);
    float gz = du.z * (k3 + k6 * u.x + k5 * u.y + k7 * u.x * u.y);
    return float4(val, gx, gy, gz);
}

// Zero-mean (-1..+1), two octaves at 1/42 m and 1/137 m. Zero texture fetches.
float RevMacroNoise3D(float3 p)
{
    float n0 = RevValueNoise3D(p * (1.0f / 42.0f));
    float n1 = RevValueNoise3D(p * (1.0f / 137.0f) + 17.31f);
    return (n0 * 0.65f + n1 * 0.35f) * 2.0f - 1.0f;
}


// Fused per-axis sampler for (ColorMetal, NormalGloss, Ext): ONE Keen RandomTexture fetch (64x64 MipLevels=1)
// shared by all three channels (vanilla fetches it once per channel). On Route 5B, pixels outside the blend zone
// (f <= 0.25 or f >= 0.75 => w <= 0.002 or w >= 0.998, ~50% of pixels across all tiers) skip the second tile sample.
// No UV/normal rotation: vanilla's sin() tile offset only.
#if !defined(LQ) && !defined(MQ)
void RevSampleAxisTriple(
    bool route5b, bool sampleCm, TextureSet textureSet,
    int sliceCm, int sliceNg, int sliceExt,
    float2 uv, float2 ddx, float2 ddy, float tilingScale,
    out float4 outCm, out float4 outNg, out float4 outExt)
{
    float k = RandomTexture.SampleGrad(TextureSampler, uv * tilingScale, ddx * tilingScale, ddy * tilingScale);

    float l = k * 8.0f;
    float i = floor(l);
    float f = frac(l);
    float w = route5b ? smoothstep(0.25f, 0.75f, f) : smoothstep(0.2f, 0.8f, f);

    float i0 = (route5b && w >= 0.998f) ? (i + 1.0f) : i;
    float2 uv0 = uv + 0.4f * sin(float2(3.0f, 7.0f) * i0);

    outCm = float4(0, 0, 0, 0);
    if (sampleCm)
    {
        outCm = textureSet.ColorMetal.SampleGrad(TextureSampler, float3(uv0, sliceCm), ddx, ddy);
    }
    outNg = textureSet.NormalGloss.SampleGrad(TextureSampler, float3(uv0, sliceNg), ddx, ddy);
#ifdef TRIPLANAR_ADD
    outExt = textureSet.Ext.SampleGrad(TextureSampler, float3(uv0, sliceExt), ddx, ddy);
#else
    outExt = float4(1, 0, 0, 0);
#endif

    [branch]
    if (!route5b || (w > 0.002f && w < 0.998f))
    {
        float2 uv1 = uv + 0.4f * sin(float2(3.0f, 7.0f) * (i + 1.0f));

        if (sampleCm)
        {
            float4 cmB = textureSet.ColorMetal.SampleGrad(TextureSampler, float3(uv1, sliceCm), ddx, ddy);
            outCm = lerp(outCm, cmB, w);
        }
        float4 ngB = textureSet.NormalGloss.SampleGrad(TextureSampler, float3(uv1, sliceNg), ddx, ddy);
        outNg = lerp(outNg, ngB, w);
#ifdef TRIPLANAR_ADD
        float4 extB = textureSet.Ext.SampleGrad(TextureSampler, float3(uv1, sliceExt), ddx, ddy);
        outExt = lerp(outExt, extB, w);
#endif
    }
}
#else
void RevSampleAxisTriple(
    bool route5b, bool sampleCm, TextureSet textureSet,
    int sliceCm, int sliceNg, int sliceExt,
    float2 uv, float2 ddx, float2 ddy, float tilingScale,
    out float4 outCm, out float4 outNg, out float4 outExt)
{
    outCm = float4(0, 0, 0, 0);
    if (sampleCm)
    {
        outCm = textureSet.ColorMetal.SampleGrad(TextureSampler, float3(uv, sliceCm), ddx, ddy);
    }
    outNg = textureSet.NormalGloss.SampleGrad(TextureSampler, float3(uv, sliceNg), ddx, ddy);
#ifdef TRIPLANAR_ADD
    outExt = textureSet.Ext.SampleGrad(TextureSampler, float3(uv, sliceExt), ddx, ddy);
#else
    outExt = float4(1, 0, 0, 0);
#endif
}
#endif

// Mirrors SampleTriplanarDistance tier selection (scale before the 1/scale inversion, unclamped texture index).
void RevResolveTierScaleIndex(TilingSetup tiling, float baseScale, float dist, out float outScale, out int outTexIdx)
{
    float scale = baseScale;
    int textureIndex = 0;
    if (tiling.distance_and_scale_far.y > 0 && dist >= tiling.distance_and_scale_far.y)
    {
        scale = tiling.distance_and_scale_far.x;
        textureIndex = (int)tiling.distance_and_scale_far.z;
    }

    if (tiling.distance_and_scale_far2.y > 0 && dist >= tiling.distance_and_scale_far2.y)
    {
        scale = tiling.distance_and_scale_far2.x;
        textureIndex = (int)tiling.distance_and_scale_far2.z;
    }

    if (tiling.distance_and_scale_far3.y > 0 && dist >= tiling.distance_and_scale_far3.y)
    {
        scale = tiling.distance_and_scale_far3.x;
        textureIndex = (int)tiling.distance_and_scale_far3.z;
    }
    outScale = scale;
    outTexIdx = textureIndex;
}
// @@REV_WRAPPER@@
// ---------------------------------------------------------------------------------------------------------
// PART 2: Fused SampleTriplanarDistance + SampleTriplanar + SampleTriplanarBranchedMip/Branched
// ---------------------------------------------------------------------------------------------------------
TriplanarOutput SampleTriplanarDistance(TriplanarMaterialConstants material, TextureSet textureSet, TriplanarInterface triplanarInput,
    uniform int forcedAxis, float scale, float distance, float3 offset)
{
    TilingSetup tiling = TILING_TYPE(material);
    bool route5b = (tiling._padding1 > 0.5f);

    float resolvedScale;
    int textureIndex;
    RevResolveTierScaleIndex(tiling, scale, distance, resolvedScale, textureIndex);
    float invScale = 1.0f / resolvedScale;
    int textureIndexClamp = min(2, textureIndex);
    SlicesNum slices = GetSlices(material, textureIndexClamp);

    float3 texcoords = (triplanarInput.texcoords + offset) * invScale;
    TriplanarOutput output;
    output.cm = float4(material.color_far3.xyz, 0);
    output.ng = float4(0.5, 0.5, 1, 0);
    output.ext = float4(1, 0, 0, 0);
    output.ctr = 0;

    bool sampleCm = (textureIndex < 3);
#ifdef TRIPLANAR_FAR_PLAIN
    [branch]
    if (sampleCm)
    {
#endif
        uint perAxisCtr = (sampleCm ? 1u : 0u) + 1u;
#ifdef TRIPLANAR_ADD
        perAxisCtr += 1u;
#endif
        float4 cmRes = float4(0, 0, 0, 0);
        float4 ngRes = float4(0.5, 0.5, 1, 0);
        float4 extRes = float4(1, 0, 0, 0);
        uint activeAxes = 0;

        if (forcedAxis == 0)
        {
            RevSampleAxisTriple(route5b, sampleCm, textureSet,
                slices.sliceColorMetalXZnY, slices.sliceNormalGlossXZnY, slices.sliceExtXZnY,
                texcoords.zy, triplanarInput.ddxTexcoords[0] * invScale, triplanarInput.ddyTexcoords[0] * invScale, tiling.TilingScale,
                cmRes, ngRes, extRes);
            activeAxes = 1u;
        }
        else if (forcedAxis == 1)
        {
            RevSampleAxisTriple(route5b, sampleCm, textureSet,
                slices.sliceColorMetalY, slices.sliceNormalGlossY, slices.sliceExtY,
                texcoords.xz, triplanarInput.ddxTexcoords[1] * invScale, triplanarInput.ddyTexcoords[1] * invScale, tiling.TilingScale,
                cmRes, ngRes, extRes);
            activeAxes = 1u;
        }
        else if (forcedAxis == 2)
        {
            RevSampleAxisTriple(route5b, sampleCm, textureSet,
                slices.sliceColorMetalXZnY, slices.sliceNormalGlossXZnY, slices.sliceExtXZnY,
                texcoords.xy, triplanarInput.ddxTexcoords[2] * invScale, triplanarInput.ddyTexcoords[2] * invScale, tiling.TilingScale,
                cmRes, ngRes, extRes);
            activeAxes = 1u;
        }
        else
        {
            float4 accCm = float4(0, 0, 0, 0);
            float4 accNg = float4(0, 0, 0, 0);
            float4 accExt = float4(0, 0, 0, 0);
            float wSum = 0.0f;

            [branch]
            if (!route5b || triplanarInput.weights.x > 0.001f)
            {
                float4 axCm, axNg, axExt;
                RevSampleAxisTriple(route5b, sampleCm, textureSet,
                    slices.sliceColorMetalXZnY, slices.sliceNormalGlossXZnY, slices.sliceExtXZnY,
                    texcoords.zy, triplanarInput.ddxTexcoords[0] * invScale, triplanarInput.ddyTexcoords[0] * invScale, tiling.TilingScale,
                    axCm, axNg, axExt);
                accCm += axCm * triplanarInput.weights.x;
                accNg += axNg * triplanarInput.weights.x;
                accExt += axExt * triplanarInput.weights.x;
                wSum += triplanarInput.weights.x;
                activeAxes += 1u;
            }
            [branch]
            if (!route5b || triplanarInput.weights.y > 0.001f)
            {
                float4 axCm, axNg, axExt;
                RevSampleAxisTriple(route5b, sampleCm, textureSet,
                    slices.sliceColorMetalY, slices.sliceNormalGlossY, slices.sliceExtY,
                    texcoords.xz, triplanarInput.ddxTexcoords[1] * invScale, triplanarInput.ddyTexcoords[1] * invScale, tiling.TilingScale,
                    axCm, axNg, axExt);
                accCm += axCm * triplanarInput.weights.y;
                accNg += axNg * triplanarInput.weights.y;
                accExt += axExt * triplanarInput.weights.y;
                wSum += triplanarInput.weights.y;
                activeAxes += 1u;
            }
            [branch]
            if (!route5b || triplanarInput.weights.z > 0.001f)
            {
                float4 axCm, axNg, axExt;
                RevSampleAxisTriple(route5b, sampleCm, textureSet,
                    slices.sliceColorMetalXZnY, slices.sliceNormalGlossXZnY, slices.sliceExtXZnY,
                    texcoords.xy, triplanarInput.ddxTexcoords[2] * invScale, triplanarInput.ddyTexcoords[2] * invScale, tiling.TilingScale,
                    axCm, axNg, axExt);
                accCm += axCm * triplanarInput.weights.z;
                accNg += axNg * triplanarInput.weights.z;
                accExt += axExt * triplanarInput.weights.z;
                wSum += triplanarInput.weights.z;
                activeAxes += 1u;
            }

            if (route5b)
            {
                float invW = 1.0f / max(wSum, 1e-6f);
                bool ok = (wSum > 0.0f);
                cmRes = ok ? (accCm * invW) : float4(0, 0, 0, 0);
                ngRes = ok ? (accNg * invW) : float4(0.5f, 0.5f, 1.0f, 0.0f);
                extRes = ok ? (accExt * invW) : float4(1.0f, 0.0f, 0.0f, 0.0f);
            }
            else
            {
                cmRes = accCm;
                ngRes = accNg;
                extRes = accExt;
            }
        }

        if (sampleCm)
        {
            output.cm = saturate(cmRes);
#ifdef TRIPLANAR_DIRT
            [branch]
            if (tiling.extension_detail_scale > 0)
            {
                uint dirtCtr;
                float3 dirtCoords = triplanarInput.texcoords * tiling.extension_detail_scale;
                float4 highPass = SampleTriplanarGrad(textureSet.Ext, slices.sliceExtXZnY, slices.sliceExtY,
                    dirtCoords, triplanarInput, tiling.extension_detail_scale, tiling.TilingScale, forcedAxis, dirtCtr);
                output.cm.xyz *= highPass.zzz;
                output.ctr += dirtCtr;
            }
#endif
#ifdef DEBUG
#if DEBUG_TEX_COORDS
            output.cm.rgb = texcoords;
#endif
#endif
        }
        output.ng = ngRes;
#ifdef TRIPLANAR_ADD
        output.ext = extRes;
#endif
        output.ctr += activeAxes * perAxisCtr;
#ifdef TRIPLANAR_FAR_PLAIN
    }
#endif
    return output;
}

void SampleTriplanar(TriplanarMaterialConstants material, TextureSet textureSet, TriplanarInterface triplanarInput,
    out TriplanarOutput output, uniform int forcedAxis = -1)
{
    float distance = triplanarInput.d;
    TilingSetup tiling = TILING_TYPE(material);
    bool route5b = (tiling._padding1 > 0.5f);
    float4 materialSettings = tiling.distance_and_scale * TILING_MULTIPLIER;
    int materialLod;
    float4 das = GetNearestDistanceAndScale(distance, materialSettings, materialLod);
    float distanceNear = das.x;
    float distanceFar = das.y;

    float nearFarLen = route5b ? REV_NEARFAR_BLEND : NEARFAR_TRANSITION_LENGTH;
    float t = saturate(((distance - distanceNear) / max(distanceFar - distanceNear, 1e-5f) - (1.0f - nearFarLen)) / nearFarLen);
    float scaleWeight = route5b ? (t * t * t * (t * (t * 6.0f - 15.0f) + 10.0f)) : t;

    float3 offset = 0;
    float3 offsetFar = 0;
#ifdef USE_VOXEL_DATA
    float pixelizationMultiplier = step(materialSettings.y, distance);
    offset = pixelizationMultiplier * object_.voxel_offset;
    offsetFar = object_.voxel_offset;
#endif

    bool collapsed = false;
    if (route5b)
    {
        float scaleNear;
        float scaleFar;
        int texIdxNear;
        int texIdxFar;
        RevResolveTierScaleIndex(tiling, das.z, distanceNear, scaleNear, texIdxNear);
        RevResolveTierScaleIndex(tiling, das.w, distanceFar, scaleFar, texIdxFar);
        // Far1/Far2/Far3 overrides make near and far resolve to the identical tile: one sample instead of two.
        collapsed = (texIdxNear == texIdxFar) && (abs(scaleNear - scaleFar) <= 1e-5f) && all(offset == offsetFar);
    }

    bool nearOnly = (scaleWeight <= 0.005f) || collapsed;
    bool farOnly = !nearOnly && (scaleWeight >= 0.995f);

    output = SampleTriplanarDistance(material, textureSet, triplanarInput, forcedAxis,
        farOnly ? das.w : das.z, farOnly ? distanceFar : distanceNear, farOnly ? offsetFar : offset);

    [branch]
    if (!nearOnly && !farOnly)
    {
        TriplanarOutput farOutput = SampleTriplanarDistance(material, textureSet, triplanarInput, forcedAxis, das.w, distanceFar, offsetFar);
        output.ext = lerp(output.ext, farOutput.ext, scaleWeight);
        output.cm = lerp(output.cm, farOutput.cm, scaleWeight);
        output.ng = lerp(output.ng, farOutput.ng, scaleWeight);
        output.ctr = output.ctr + farOutput.ctr;
    }

    if (frame_.Voxels.DebugVoxelLod == 2.0f)
    {
        float3 debugColor = DEBUG_COLORS[clamp(materialLod, 0, 15)] - .2;
        output.cm = float4(debugColor, 0);
    }
}

void SampleTriplanarBranchedMip(TriplanarMaterialConstants material, TriplanarInterface triplanarInput,
    out TriplanarOutput output, uniform int forcedAxis = -1)
{
    [branch]
    if (material.FullQuality)
    {
        TextureSet textureSet;
        textureSet.ColorMetal = ColorMetal;
        textureSet.NormalGloss = NormalGloss;
        textureSet.Ext = Ext;
        SampleTriplanar(material, textureSet, triplanarInput, output, forcedAxis);
    }
    else
    {
        TextureSet textureSet;
        textureSet.ColorMetal = ColorMetalLow;
        textureSet.NormalGloss = NormalGlossLow;
        textureSet.Ext = ExtLow;
        SampleTriplanar(material, textureSet, triplanarInput, output, forcedAxis);
    }
}

void SampleTriplanarBranched(TriplanarMaterialConstants material, TriplanarInterface triplanarInput, out TriplanarOutput triplanarOutput)
{
    const float threshold = 0.995f;

    [branch]
    if (triplanarInput.weights.x >= threshold)
    {
        SampleTriplanarBranchedMip(material, triplanarInput, triplanarOutput, 0);
    }
    else
    {
        [branch]
        if (triplanarInput.weights.y >= threshold)
        {
            SampleTriplanarBranchedMip(material, triplanarInput, triplanarOutput, 1);
        }
        else
        {
            [branch]
            if (triplanarInput.weights.z >= threshold)
            {
                SampleTriplanarBranchedMip(material, triplanarInput, triplanarOutput, 2);
            }
            else
            {
                SampleTriplanarBranchedMip(material, triplanarInput, triplanarOutput, -1);
            }
        }
    }

    // Zero-fetch world-space macro tonal breakup + analytical micro-normal rock relief: runs ONCE here
    // (never duplicated 8x across axis/mip branches; PUL-94/PUL-97 clean).
    // Fades in over 22..110 m and fades out to exactly 0 over 1800..4000 m (bit-exact vanilla at near <22 m and orbital Far3).
    TilingSetup revMacroTiling = TILING_TYPE(material);
    if (revMacroTiling._padding1 > 0.5f && frame_.Voxels.DebugVoxelLod != 2.0f)
    {
        float macroFade = smoothstep(22.0f, 110.0f, triplanarInput.d) * (1.0f - smoothstep(1800.0f, 4000.0f, triplanarInput.d));
        [branch]
        if (macroFade > 0.0f)
        {
            float3 macroPos = triplanarInput.texcoords;
#ifdef USE_VOXEL_DATA
            macroPos += object_.voxel_offset;
#endif
            float macroN = RevMacroNoise3D(macroPos) * macroFade;
            triplanarOutput.cm.rgb = saturate(triplanarOutput.cm.rgb * (1.0f + macroN * 0.045f));

            // Analytical 3D rock-ledge (~13.5 m) & scree (~3.6 m) relief fighting vanilla mip-blur over 22..2000 m.
            float ledgeW = smoothstep(22.0f, 75.0f, triplanarInput.d) * (1.0f - smoothstep(950.0f, 2200.0f, triplanarInput.d));
            float reliefVal = 0.0f;
            [branch]
            if (ledgeW > 0.001f)
            {
                float4 nLedge = RevValueNoise3DGrad(macroPos * (1.0f / 13.5f) + 7.13f);
                float3 gW = nLedge.yzw * (0.28f * ledgeW);
                float rMix = nLedge.x;
                float fineW = smoothstep(22.0f, 55.0f, triplanarInput.d) * (1.0f - smoothstep(180.0f, 420.0f, triplanarInput.d));
#ifndef LQ
                if (fineW > 0.001f)
                {
                    float4 nFine = RevValueNoise3DGrad(macroPos * (1.0f / 3.6f) + 23.47f);
                    gW += nFine.yzw * (0.20f * fineW);
                    rMix = lerp(rMix, rMix * 0.65f + nFine.x * 0.35f, fineW);
                }
#endif
                // Project world gradient onto exact SE triplanar tangent axes (X:zy, Y:xz, Z:xy) matching FeedOutputTriplanar.
                float2 gTan = float2(gW.z, gW.y) * triplanarInput.weights.x
                            + float2(gW.x, gW.z) * triplanarInput.weights.y
                            + float2(gW.x, gW.y) * triplanarInput.weights.z;
                float3 ngS = triplanarOutput.ng.xyz * 2.0f - 1.0f;
                ngS.x -= gTan.x;
                ngS.y += gTan.y;
                ngS.z = max(ngS.z, 0.28f);
                ngS *= rsqrt(max(dot(ngS, ngS), 1e-6f));
                triplanarOutput.ng.xyz = saturate(ngS * 0.5f + 0.5f);

                reliefVal = (rMix * 2.0f - 1.0f) * ledgeW;
                triplanarOutput.ext.x = saturate(triplanarOutput.ext.x * (1.0f + reliefVal * 0.14f));
            }

            triplanarOutput.ng.w = saturate(triplanarOutput.ng.w * (1.0f - macroN * 0.035f + reliefVal * 0.08f));
        }
    }
}
