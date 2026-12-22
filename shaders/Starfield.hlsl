// RevRenderEngine Track D v3 - living analytic Planck starfield and upper-atmosphere meteor pass.
// One DrawInstanced call: 36,000 catalogue stars plus 64 procedural meteor slots (8 sporadic shooting stars + 56 Leonid storm slots). Vacuum is bit-stable; weather and time use b7 only.
// PUL-61: no pow(), exp()/exp2() only, every output finite.

cbuffer StarfieldCB : register(b7)
{
    float4x4 CubeToClipT;
    float4x4 CubeToWorldT;

    float InternalWidth;
    float InternalHeight;
    float InvInternalWidth;
    float InvInternalHeight;

    float SunElevRad;
    float AtmoStrength;
    float DensityFactor;
    float HasExposure;

    float3 PlanetUp;
    float StarGain;

    float PeakCap;
    float SigmaFloorPx;
    float SigmaPhysPx;
    float StarCount;

    float TimeSeconds;
    float WeatherClear;
    float LeonidIntensity;
    float LeonidSeed;
};

struct StarGpu
{
    uint DirOct;
    uint FluxMag;
    uint ColorPacked;
    uint Seed;
};

StructuredBuffer<StarGpu> Stars : register(t103);
Texture2D<float> OpaqueDepthTex : register(t104);
Texture2D<float2> ExposureTex : register(t105);

static const float kTwoPi = 6.28318530717958647692f;
static const float kStarColorScale = 4.0f;
static const float kSrgbCode8Linear = 0.0025f;
static const float kLog2Ten04 = 1.32192809489f;

struct VSOut
{
    float4 pos : SV_Position;
    float2 localPx : TEXCOORD0;
    nointerpolation float3 peakRgb : TEXCOORD1;
    nointerpolation float invTwoSigma2 : TEXCOORD2;
    nointerpolation float glint : TEXCOORD3;
    nointerpolation float meteor : TEXCOORD4;
};

VSOut CulledVertex()
{
    VSOut o;
    o.pos = float4(0.0f, 0.0f, 2.0f, 1.0f);
    o.localPx = float2(0.0f, 0.0f);
    o.peakRgb = float3(0.0f, 0.0f, 0.0f);
    o.invTwoSigma2 = 0.0f;
    o.glint = 0.0f;
    o.meteor = 0.0f;
    return o;
}

uint Hash1(uint x)
{
    x ^= x >> 16; x *= 0x7FEB352Du; x ^= x >> 15; x *= 0x846CA68Bu; x ^= x >> 16;
    return x;
}

float Hash01u(uint x)
{
    return float(Hash1(x) >> 8) * (1.0f / 16777216.0f);
}

float3 UnpackOct(uint packed)
{
    float2 e = float2(packed & 0xFFFFu, packed >> 16) * (1.0f / 65535.0f);
    float2 f = e * 2.0f - 1.0f;
    float3 n = float3(f.x, f.y, 1.0f - abs(f.x) - abs(f.y));
    if (n.z < 0.0f)
    {
        float2 s = float2(n.x >= 0.0f ? 1.0f : -1.0f, n.y >= 0.0f ? 1.0f : -1.0f);
        n.xy = (1.0f - abs(n.yx)) * s;
    }
    return normalize(n);
}

float3 UnpackColor(uint c)
{
    return float3(float(c & 2047u) * (1.0f / 2047.0f),
                  float((c >> 11) & 2047u) * (1.0f / 2047.0f),
                  float((c >> 22) & 1023u) * (1.0f / 1023.0f)) * kStarColorScale;
}

VSOut MeteorVertex(uint meteorId, float2 corner)
{
    // Smooth environment gate: vacuum, daylight and overcast fade the meteors to exactly zero without a visible pop.
    float atmoVis = smoothstep(0.20f, 0.45f, AtmoStrength);
    float weatherVis = smoothstep(0.20f, 0.55f, WeatherClear);
    float nightVis = 1.0f - smoothstep(-0.14f, 0.00f, SunElevRad);
    float envVis = atmoVis * weatherVis * nightVis;
    if (envVis <= 1e-4f)
        return CulledVertex();

    float3 up = normalize(PlanetUp);
    float3 reference = abs(up.y) < 0.90f ? float3(0.0f, 1.0f, 0.0f) : float3(1.0f, 0.0f, 0.0f);
    float3 east = normalize(cross(reference, up));
    float3 north = cross(up, east);
    float resScale = max(0.5f, InternalHeight / 1080.0f);

    float3 d = float3(0.0f, 0.0f, 1.0f);
    float3 dAhead = d;
    float lifeEnv = 0.0f;
    float halfLength = 0.0f;
    float halfWidth = 1.0f;
    float tailScale = 0.0f;
    float tint = 0.0f;
    float kind = 1.0f;
    float3 dStart = d;
    bool isTrain = false;
    float3 headRgb = float3(0.0f, 0.0f, 0.0f);

    if (meteorId < 8u)
    {
        // Sporadic shooting stars: two staggered channels, each fires one of four slots per 18 s cycle.
        uint chan = meteorId & 1u;
        const float cycleSeconds = 18.0f;
        float tChan = TimeSeconds + float(chan) * 9.0f;
        uint eventId = (uint)floor(tChan / cycleSeconds);
        if (meteorId != chan + 2u * (eventId % 4u))
            return CulledVertex();
        float age = tChan - float(eventId) * cycleSeconds;
        uint h = Hash1(eventId * 2654435761u ^ (chan * 40503u) ^ 0x4D455445u);
        float duration = 1.8f + 1.4f * Hash01u(h);
        if (age >= duration)
            return CulledVertex();
        float phase = saturate(age / duration);

        // Upper-sky entry point and a grazing great-circle heading (lateral first, sloping gently toward the horizon).
        float elev0 = 0.28f + 0.92f * Hash01u(h + 31u);
        float az0 = kTwoPi * Hash01u(h + 17u);
        float3 d0 = normalize(up * sin(elev0) + (east * cos(az0) + north * sin(az0)) * cos(elev0));
        float3 right0 = cross(d0, up);
        float rl = length(right0);
        right0 = rl > 1e-4f ? right0 / rl : east;
        float3 down0 = normalize(cross(d0, right0));   // d0 x right0 points toward the horizon along the meridian
        float lateral = Hash01u(h + 89u) < 0.5f ? 1.0f : -1.0f;
        float dip = 0.10f + 0.60f * Hash01u(h + 97u);
        float3 tang = normalize(right0 * (lateral * cos(dip)) + down0 * sin(dip));

        float arcAngle = 0.52f + 0.40f * Hash01u(h + 47u);
        float arcPhase = phase * (1.16f - 0.16f * phase);
        float theta = arcAngle * arcPhase;
        d = normalize(d0 * cos(theta) + tang * sin(theta));
        dAhead = normalize(d0 * cos(theta + 0.015f) + tang * sin(theta + 0.015f));
        float horizonFade = smoothstep(-0.02f, 0.08f, dot(d, up));

        float fadeIn = smoothstep(0.0f, 0.14f, phase);
        float fadeOut = 1.0f - smoothstep(0.54f, 1.0f, phase);
        float flare = 1.0f;
        if (Hash01u(h + 61u) > 0.72f)
        {
            float fx = (phase - 0.62f) * 14.0f;
            flare = 1.0f + 0.65f * exp(-fx * fx);
        }
        lifeEnv = fadeIn * fadeOut * flare * horizonFade * envVis;
        halfLength = (62.0f + 46.0f * Hash01u(h + 71u)) * resScale * (0.35f + 0.65f * fadeIn) * (0.18f + 0.82f * fadeOut);
        halfWidth = (1.15f + 0.45f * Hash01u(h + 83u)) * max(0.85f, resScale * 0.95f);
        tint = 0.35f * Hash01u(h + 101u);
        kind = 1.0f;
        headRgb = lerp(float3(8.0f, 8.4f, 7.0f), float3(5.5f, 9.0f, 7.5f), tint) * lifeEnv;
        tailScale = lifeEnv;
    }
    else
    {
        // Leonid storm: radial great-circle flights away from a true celestial radiant, 56 hashed slots ramped by storm intensity.
        if (LeonidIntensity <= 1e-4f)
            return CulledVertex();
        uint leoSlot = meteorId - 8u;
        float slotRank = Hash01u(leoSlot * 2654435761u + 13u);
        float slotFade = saturate((LeonidIntensity - slotRank * 0.92f) / 0.08f);
        if (slotFade <= 1e-4f)
            return CulledVertex();

        // Single radiant ~35.5 deg above the horizon: origin point and the outward 360 deg fan are both in a normal upward view.
        float radAz = LeonidSeed;
        const float radElev = 0.62f;
        float3 radiant = normalize(up * sin(radElev) + (east * cos(radAz) + north * sin(radAz)) * cos(radElev));
        float3 radU = normalize(cross(radiant, up));
        float3 radV = cross(radiant, radU);

        float cycleSec = 2.5f + 3.3f * Hash01u(leoSlot * 97u + 11u);
        float phaseOff = Hash01u(leoSlot * 131u + 29u) * cycleSec;
        float tSlot = TimeSeconds + phaseOff;
        uint eventId = (uint)floor(tSlot / cycleSec);
        float age = tSlot - float(eventId) * cycleSec;
        uint h = Hash1(eventId * 73856093u ^ (leoSlot * 19349663u) ^ 0x4C454F4Eu);

        // Organic comet-filament flurries: slow multi-harmonic wave, slots grouped into 7 loosely phase-locked clusters (0.60..1.0).
        float grp = float(leoSlot % 7u);
        float wave = 0.80f + 0.20f * sin(TimeSeconds * 0.31f + LeonidSeed + grp * 0.35f) * cos(TimeSeconds * 0.17f - 0.8f + grp * 0.22f);

        // Fuzzy-logic Leonid kinematics (Sugeno centroid defuzzification over continuous membership sets).
        float psi = kTwoPi * Hash01u(h + 17u);
        float3 radOut = radU * cos(psi) + radV * sin(psi);

        // Radiant distance in three continuous perspective zones: near head-on 20% (0.05..0.30), classic 55% (0.30..1.10), earthgrazer 25% (1.10..1.95).
        float zRoll = Hash01u(h + 31u);
        float alpha0 = zRoll < 0.20f ? (0.05f + 1.25f * zRoll)
                     : (zRoll < 0.75f ? (0.30f + 1.4545455f * (zRoll - 0.20f)) : (1.10f + 3.4f * (zRoll - 0.75f)));
        float nearW = 1.0f - smoothstep(0.26f, 0.38f, alpha0);
        float outerW = smoothstep(1.0f, 1.3f, alpha0);
        float foreshort = max(0.18f, sin(min(alpha0 + 0.18f, 1.5707963f)));

        float vRoll = Hash01u(h + 53u);
        float mRoll = Hash01u(h + 5u);
        float muSlow   = saturate(1.0f - vRoll * 2.5f);
        float muNom    = saturate(1.0f - abs(vRoll - 0.50f) * 2.6f);
        float muHyper  = saturate((vRoll - 0.52f) * 2.15f) * (0.45f + 0.55f * foreshort);
        float muBolide = smoothstep(0.76f, 0.96f, mRoll);

        float muSum = max(muSlow + muNom + muHyper + muBolide * 0.90f, 1e-4f);
        float wSlow = muSlow / muSum;
        float wNom = muNom / muSum;
        float wHyper = muHyper / muSum;
        float wBolide = (muBolide * 0.90f) / muSum;

        float baseArc = (wSlow * 0.52f + wNom * 0.62f + wHyper * 0.86f + wBolide * 0.92f)
                      * (0.76f + 0.48f * Hash01u(h + 47u));
        float arcAngle = foreshort * baseArc * lerp(1.0f, 0.85f, outerW);
        float angSpeed = (wSlow * 0.24f + wNom * 0.54f + wHyper * 1.48f + wBolide * 0.30f)
                       * (0.45f + 0.70f * foreshort) * (0.85f + 0.30f * Hash01u(h + 7u)) * (1.0f + 0.9f * nearW);
        float flightDur = min(clamp(arcAngle / max(angSpeed, 0.08f), 0.28f, lerp(3.60f, 0.65f, nearW)), cycleSec * 0.65f);

        // Persistent train: ~45% of Leonids + all bolides; flight + train strictly <= 0.95 cycle so nothing pops on eventId rollover.
        float trainChance = smoothstep(0.42f, 0.92f, mRoll);
        float trainWant = trainChance * (1.4f + 1.6f * Hash01u(h + 211u) + 0.8f * muBolide);
        float trainDur = min(trainWant, cycleSec * 0.95f - flightDur);
        if (trainDur < 0.2f)
            trainDur = 0.0f;
        if (age >= flightDur + trainDur)
            return CulledVertex();

        isTrain = age >= flightDur;
        float phase = isTrain ? 1.0f : saturate(age / flightDur);
        float trainPhase = isTrain ? saturate((age - flightDur) / max(trainDur, 1e-4f)) : 0.0f;

        float arcPhase = phase * (1.14f - 0.14f * phase);
        float alpha = alpha0 + arcAngle * arcPhase;
        d = normalize(radiant * cos(alpha) + radOut * sin(alpha));
        dAhead = normalize(radiant * cos(alpha + 0.015f) + radOut * sin(alpha + 0.015f));
        dStart = normalize(radiant * cos(alpha0) + radOut * sin(alpha0));
        float horizonFade = smoothstep(-0.02f, 0.08f, dot(d, up));

        float fadeInEnd = lerp(0.13f, 0.06f, wHyper);
        float fadeOutStart = lerp(0.52f, 0.42f, wHyper);
        float fadeIn = smoothstep(0.0f, fadeInEnd, phase);
        float fadeOut = 1.0f - smoothstep(fadeOutStart, 1.0f, phase);
        float tx = (phase - 0.72f) * 9.0f;
        float terminal = muBolide * 0.95f * exp(-tx * tx);
        lifeEnv = fadeIn * fadeOut * (1.0f + terminal) * horizonFade * envVis * slotFade * wave;

        float speedStreak = wSlow * 0.82f + wNom * 1.02f + wHyper * 1.42f + wBolide * 1.32f;
        float apparent = clamp(sin(alpha) * 1.25f, 0.12f, 1.0f);   // perspective foreshortening: head-on near-radiant streaks are stubby
        float lenBase = (46.0f + 54.0f * Hash01u(h + 71u)) * speedStreak * apparent * resScale;
        halfLength = lenBase * (0.35f + 0.65f * fadeIn) * (0.18f + 0.82f * fadeOut);
        float widthScale = wSlow * 0.96f + wNom * 1.00f + wHyper * 0.80f + wBolide * 1.55f;
        halfWidth = (1.05f + 0.40f * Hash01u(h + 83u)) * widthScale * max(0.85f, resScale * 0.95f);
        tint = saturate(wHyper * 0.25f + wNom * (0.55f + 0.25f * Hash01u(h + 101u)) + wSlow * 0.65f + wBolide * 1.05f);
        kind = 2.0f;
        float nearBoost = 1.0f + 0.45f * nearW;
        headRgb = lerp(float3(5.4f, 9.2f, 11.4f), float3(1.8f, 10.5f, 7.2f), tint) * ((1.0f + 0.65f * muBolide + 0.18f * wHyper) * nearBoost * lifeEnv * 1.6f);
        tailScale = lifeEnv * (1.0f + 0.55f * muBolide) * 1.6f;

        if (isTrain)
        {
            // Afterglow: anchored at burnout, no head; (1-tp)^3 fade without pow(); tint carries trainPhase to PSMain (kind 3).
            float omt = 1.0f - trainPhase;
            float trainIn = smoothstep(0.0f, 0.08f, trainPhase);
            tailScale = 0.58f * (0.70f + 0.30f * muBolide) * omt * omt * omt * trainIn * horizonFade * envVis * slotFade * wave;
            lifeEnv = tailScale;
            halfLength = lenBase * 0.8f;
            halfWidth = halfWidth * 1.3f * (1.0f + 1.45f * trainPhase);
            tint = trainPhase;
            kind = 3.0f;
            headRgb = float3(0.0f, 0.0f, 0.0f);
        }
    }

    if (lifeEnv <= 1e-4f || halfLength <= 1e-3f)
        return CulledVertex();
    float4 clip = mul(float4(d, 1.0f), CubeToClipT);
    float4 clipAhead = mul(float4(dAhead, 1.0f), CubeToClipT);
    if (clip.w <= 1e-5f || clipAhead.w <= 1e-5f)
        return CulledVertex();
    float2 ndc = clip.xy / clip.w;
    float2 ndcAhead = clipAhead.xy / clipAhead.w;
    if (abs(ndc.x) > 1.55f || abs(ndc.y) > 1.55f)
        return CulledVertex();

    float2 velocityPx = (ndcAhead - ndc) * float2(0.5f * InternalWidth, -0.5f * InternalHeight);
    float velocityLen = length(velocityPx);
    if (velocityLen < 0.01f)
        return CulledVertex();
    float2 axis = velocityPx / velocityLen;
    float2 side = float2(-axis.y, axis.x);
    if (kind > 2.5f)
    {
        // Persistent train spans the burnt path back toward the radiant: length from projected flight start to burnout end.
        float4 clipStart = mul(float4(dStart, 1.0f), CubeToClipT);
        if (clipStart.w > 1e-5f)
        {
            float2 pathPx = (clipStart.xy / clipStart.w - ndc) * float2(0.5f * InternalWidth, 0.5f * InternalHeight);
            halfLength = max(halfLength, 0.45f * min(length(pathPx), 900.0f * resScale));
        }
    }
    float tailLen = 2.0f * halfLength;
    float frontPad = 0.06f * tailLen;
    float alongPx = (corner.x < 0.0f) ? -tailLen : frontPad;
    float2 offPx = axis * alongPx + side * (corner.y * halfWidth);

    VSOut o;
    o.pos = float4(ndc.x + offPx.x * 2.0f * InvInternalWidth, ndc.y - offPx.y * 2.0f * InvInternalHeight, 0.0f, 1.0f);
    o.localPx = float2((corner.x < 0.0f) ? 0.0f : 1.06f, corner.y);
    o.peakRgb = headRgb;
    o.invTwoSigma2 = tailScale;
    o.glint = saturate(tint);
    o.meteor = kind;
    return o;
}

VSOut VSMain(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    static const float2 kCorner[6] =
    {
        float2(-1.0f, -1.0f), float2(1.0f, -1.0f), float2(-1.0f, 1.0f),
        float2(-1.0f, 1.0f), float2(1.0f, -1.0f), float2(1.0f, 1.0f)
    };
    float2 corner = kCorner[vid % 6u];
    uint catalogueCount = (uint)StarCount;
    if (iid >= catalogueCount)
        return MeteorVertex(iid - catalogueCount, corner);

    StarGpu s = Stars[iid];
    float3 dCat = UnpackOct(s.DirOct);
    float3 dCube = float3(dCat.x, dCat.y, -dCat.z);
    float3 dSky = mul(float4(dCube, 0.0f), CubeToWorldT).xyz;
    float4 clip = mul(float4(dSky, 1.0f), CubeToClipT);
    if (clip.w <= 1e-5f)
        return CulledVertex();
    float2 ndc = clip.xy / clip.w;
    if (abs(ndc.x) > 1.2f || abs(ndc.y) > 1.2f)
        return CulledVertex();

    float flux = f16tof32(s.FluxMag & 0xFFFFu);
    float mag = f16tof32(s.FluxMag >> 16);
    float3 color = UnpackColor(s.ColorPacked);
    float3 T = float3(1.0f, 1.0f, 1.0f);
    float magFactor = 1.0f;
    float tw = 0.0f;
    float airmass = 1.0f;
    if (AtmoStrength > 0.01f)
    {
        float mu = max(dot(dSky, PlanetUp), -0.2f);
        const float X = 755.0f;
        airmass = sqrt(X * X * mu * mu + 2.0f * X + 1.0f) - X * mu;
        float3 tau = float3(0.050f, 0.100f, 0.215f) * max(DensityFactor, 0.0f);
        T = lerp(float3(1.0f, 1.0f, 1.0f), exp(-tau * airmass), saturate(AtmoStrength));
        tw = smoothstep(-0.31415926536f, -0.01745329252f, SunElevRad);
        float mlim = lerp(6.5f, lerp(6.5f, -3.0f, tw), saturate(AtmoStrength));
        float dayKill = smoothstep(-0.06f, 0.04f, SunElevRad) * saturate(AtmoStrength);
        magFactor = exp2(min(kLog2Ten04 * (mlim - mag), 0.0f)) * (1.0f - dayKill);
    }

    float scintillation = 1.0f;
    if (AtmoStrength > 0.01f)
    {
        float horizon = saturate((airmass - 1.0f) * 0.075f);
        float amp = 0.24f * saturate(AtmoStrength) * horizon;
        float seedPhase = float(s.Seed >> 8) * (kTwoPi / 16777216.0f);
        float p1 = TimeSeconds * (7.0f + 4.0f * Hash01u(s.Seed)) + seedPhase;
        float p2 = TimeSeconds * (11.0f + 5.0f * Hash01u(s.Seed + 97u)) + seedPhase * 1.73f;
        scintillation = max(0.55f, 1.0f + amp * (0.72f * sin(p1) + 0.28f * sin(p2)));
        float chroma = amp * 0.16f * sin(p2 + 1.57079632679f);
        color *= float3(1.0f + chroma, 1.0f, 1.0f - chroma);
    }

    float sigma = max(SigmaFloorPx, max(SigmaPhysPx, 0.05f));
    float energy = flux * StarGain * magFactor * scintillation;
    float3 peak = color * T * (energy / (kTwoPi * sigma * sigma));
    float expScale = 1.0f;
    if (HasExposure > 0.5f)
    {
        float g = ExposureTex.Load(int3(0, 0, 0)).g;
        expScale = exp2(clamp(isfinite(g) ? g : 0.0f, -16.0f, 16.0f));
    }
    float lumaPeak = dot(peak, float3(0.2126f, 0.7152f, 0.0722f));
    if (!(lumaPeak > 1e-9f))
        return CulledVertex();
    float capPeak = PeakCap / expScale;
    if (lumaPeak > capPeak)
    {
        peak *= capPeak / lumaPeak;
        lumaPeak = capPeak;
    }
    float displayPeak = lumaPeak * expScale;
    if (displayPeak < kSrgbCode8Linear)
    {
        float keep = float(s.Seed >> 8) * (1.0f / 16777216.0f);
        if (keep > displayPeak / kSrgbCode8Linear)
            return CulledVertex();
        peak *= kSrgbCode8Linear / displayPeak;
    }

    float glint = (1.0f - smoothstep(-1.0f, 1.9f, mag)) * 0.24f * (1.0f - saturate(AtmoStrength) * tw);
    float ext = (glint > 0.0f) ? max(3.5f * sigma, 15.0f) : 3.5f * sigma;
    float2 offPx = corner * ext;
    VSOut o;
    o.pos = float4(ndc.x + offPx.x * 2.0f * InvInternalWidth, ndc.y - offPx.y * 2.0f * InvInternalHeight, 0.0f, 1.0f);
    o.localPx = offPx;
    o.peakRgb = peak;
    o.invTwoSigma2 = 1.0f / (2.0f * sigma * sigma);
    o.glint = glint;
    o.meteor = 0.0f;
    return o;
}

float4 PSMain(VSOut i) : SV_Target0
{
    float rawDepth = OpaqueDepthTex.Load(int3(int2(i.pos.xy), 0));
    if (rawDepth > 1e-11f)
        discard;

    float3 c;
    if (i.meteor > 0.5f)
    {
        bool leonid = i.meteor > 1.5f;
        bool train = i.meteor > 2.5f;
        float s = i.localPx.x;
        float along = saturate(s);
        float ahead = max(0.0f, s - 1.0f);
        float frontMask = exp(-ahead * ahead * 1400.0f);
        float tailMask = 1.0f - smoothstep(0.99f, 1.015f, s);
        float crossFade = exp(-i.localPx.y * i.localPx.y * 3.8f);
        float headD = 1.0f - along;
        float headCore = exp(-headD * headD * 110.0f) * exp(-i.localPx.y * i.localPx.y * 6.0f) * frontMask;
        if (train)
        {
            // Persistent ionized train: no head. Soft billowing wisp, 557.7 nm emerald (glint=0) -> sodium amber (glint=1).
            float tp = i.glint;
            float wispX = i.localPx.y * i.localPx.y;
            float billow = 0.78f + 0.22f * sin(s * 11.0f + tp * 5.0f + i.localPx.y * 2.3f);
            float wisp = (0.40f + 0.60f * along) * smoothstep(0.0f, 0.14f, s) * tailMask * exp(-wispX * 1.7f) * billow;
            float3 trainCol = lerp(float3(0.22f, 2.45f, 1.55f), float3(2.40f, 1.50f, 0.32f), tp);
            c = trainCol * (wisp * i.invTwoSigma2);
        }
        else if (leonid)
        {
            // Persistent ionization trail: warm amber-gold smoke tail -> vivid 557.7 nm emerald-cyan upper wake -> white-hot core.
            float tail = along * (0.30f + 0.70f * along) * crossFade * tailMask;
            float3 tailCol = lerp(float3(2.8f, 1.55f, 0.35f), lerp(float3(0.35f, 2.85f, 2.15f), float3(0.55f, 3.25f, 2.75f), i.glint), along);
            float glow = exp(-headD * headD * 14.0f) * exp(-i.localPx.y * i.localPx.y * 2.0f) * 0.22f * frontMask;
            float3 coreWhite = float3(1.0f, 1.0f, 1.0f) * (dot(i.peakRgb, float3(0.2126f, 0.7152f, 0.0722f)) * 0.55f);
            c = tailCol * (tail * i.invTwoSigma2) + (i.peakRgb * 0.55f + coreWhite) * headCore + i.peakRgb * glow;
        }
        else
        {
            float tail = along * along * crossFade * tailMask;
            float3 tailCol = lerp(float3(2.8f, 1.25f, 0.35f), float3(0.9f, 2.4f, 1.5f), i.glint);
            c = tailCol * (tail * i.invTwoSigma2) + i.peakRgb * headCore;
        }
    }
    else
    {
        float r2 = dot(i.localPx, i.localPx);
        c = i.peakRgb * exp(-r2 * i.invTwoSigma2);
        if (i.glint > 0.0f)
        {
            float2 a = abs(i.localPx);
            float axial = exp(-a.x * 3.2f - a.y * 0.35f) + exp(-a.y * 3.2f - a.x * 0.35f);
            float diagonal = exp(-abs(a.x - a.y) * 2.7f - (a.x + a.y) * 0.30f);
            c += i.peakRgb * (i.glint * (axial + 0.32f * diagonal));
        }
    }
    if (!all(isfinite(c)))
        c = float3(0.0f, 0.0f, 0.0f);
    return float4(min(max(c, 0.0f), 64.0f), 0.0f);
}
