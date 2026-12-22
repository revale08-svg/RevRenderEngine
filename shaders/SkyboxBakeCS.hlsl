// RevRenderEngine Track D v3 - world-locked next-generation HDR astrophotography cubemap bake (cs_5_0).
// Main: 2048^2 R11G11B10F true-HDR Milky Way, backlit molecular dust, multispectral nebulae and deep-sky galaxies.
// Indirect: independent 128^2 soft-clamped companion for stable EnvProbe lighting without fireflies.
// Highlights are sparse 1.8..4.5 linear with a hard finite 6.0 ceiling; the deep-space median remains ink-black.
// PUL-61: no pow(), guarded atan2, finite output and explicit format-safe clamps.

cbuffer SkyboxBakeCB : register(b0)
{
    uint Resolution;
    uint FaceId;
    uint Indirect;
    uint DitherSeed;

    float3 GalPole;   float CoreLuma;
    float3 GalCenter; float DiskLuma;
    float3 GalAnti;   float FloorLuma;
    float3 EclipticPole; float NebulaLuma;
};

// float4 declaration stores cleanly into both R11G11B10_Float and R16G16B16A16_Float typed UAVs.
RWTexture2DArray<float4> OutFace : register(u0);

static const float kPi = 3.14159265358979323846f;
static const float kTwoPi = 6.28318530717958647692f;
static const float kDeg = 0.01745329251994f;

static const float kMicroStarPeak = 0.55f;
static const float kIndirectMicroFlux = 0.00045f;

static const float3 kCubeAxis[6] =
{
    float3(1.0f, 0.0f, 0.0f), float3(-1.0f, 0.0f, 0.0f),
    float3(0.0f, 1.0f, 0.0f), float3(0.0f, -1.0f, 0.0f),
    float3(0.0f, 0.0f, 1.0f), float3(0.0f, 0.0f, -1.0f)
};

// Exact match to Math.hlsli cubemap_face_onb (same as EnvProbePrefilterCS.hlsl)
float3x3 CubemapFaceOnb(uint faceId)
{
    float3 up = float3(0.0f, 1.0f, 0.0f);
    if (faceId == 2u) up = float3(0.0f, 0.0f, -1.0f);
    if (faceId == 3u) up = float3(0.0f, 0.0f, 1.0f);
    float3 axis = kCubeAxis[min(faceId, 5u)];
    float3 right = cross(up, axis);
    return float3x3(right, up, axis);
}

// ------------------------------------------------------------------------------------------------------------------
// hashing + C2 quintic gradient noise (no blocky value noise, no Voronoi cell webs)
// ------------------------------------------------------------------------------------------------------------------
uint Hash3(int3 p, uint seed)
{
    uint h = seed ^ 0x9E3779B9u;
    h ^= (uint)p.x * 0x85EBCA6Bu; h = (h << 13) | (h >> 19); h *= 0xC2B2AE35u;
    h ^= (uint)p.y * 0x27D4EB2Fu; h = (h << 13) | (h >> 19); h *= 0x165667B1u;
    h ^= (uint)p.z * 0x85EBCA77u; h = (h << 13) | (h >> 19); h *= 0x9E3779B1u;
    h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15;
    return h;
}

uint Rehash(uint h)
{
    h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
    return h;
}

float Hash01(int3 p, uint seed) { return (Hash3(p, seed) >> 8) * (1.0f / 16777216.0f); }
float U8(uint h, uint shift) { return float((h >> shift) & 255u) * (1.0f / 255.0f); }

float3 GradVec(int3 p, uint seed)
{
    uint h = Hash3(p, seed);
    return float3(U8(h, 0u), U8(h, 8u), U8(h, 16u)) * 2.0f - 1.0f;
}

float GradNoise(float3 x, uint seed)
{
    float3 i = floor(x);
    float3 f = x - i;
    float3 u = f * f * f * (f * (f * 6.0f - 15.0f) + 10.0f);
    int3 ip = int3(i);
    float n000 = dot(GradVec(ip, seed), f);
    float n100 = dot(GradVec(ip + int3(1, 0, 0), seed), f - float3(1, 0, 0));
    float n010 = dot(GradVec(ip + int3(0, 1, 0), seed), f - float3(0, 1, 0));
    float n110 = dot(GradVec(ip + int3(1, 1, 0), seed), f - float3(1, 1, 0));
    float n001 = dot(GradVec(ip + int3(0, 0, 1), seed), f - float3(0, 0, 1));
    float n101 = dot(GradVec(ip + int3(1, 0, 1), seed), f - float3(1, 0, 1));
    float n011 = dot(GradVec(ip + int3(0, 1, 1), seed), f - float3(0, 1, 1));
    float n111 = dot(GradVec(ip + int3(1, 1, 1), seed), f - float3(1, 1, 1));
    float v = lerp(lerp(lerp(n000, n100, u.x), lerp(n010, n110, u.x), u.y),
                   lerp(lerp(n001, n101, u.x), lerp(n011, n111, u.x), u.y), u.z);
    return clamp(v * 1.25f, -1.0f, 1.0f);
}

// Rotated octave matrix prevents axis-aligned noise streaks across cube faces.
static const float3x3 kOctRot = float3x3(
     0.80f,  0.60f,  0.00f,
    -0.48f,  0.64f,  0.60f,
     0.36f, -0.48f,  0.80f
);

float OctaveFade(float cyclesPerRad, float texelRad)
{
    return saturate((0.48f - cyclesPerRad * texelRad) * 4.5f);
}

// Signed multi-octave rotated gradient FBM ~[-1, 1] with smooth Nyquist fade.
float FbmS(float3 x, uint maxOct, uint seed, float texelRad, float baseFreq, float gain)
{
    float a = 0.5f;
    float s = 0.0f;
    float norm = 0.0f;
    float f = baseFreq;
    [loop]
    for (uint i = 0u; i < maxOct; i++)
    {
        float fade = OctaveFade(f, texelRad);
        if (fade <= 0.0f)
            break;
        s += a * fade * GradNoise(x, seed + i * 101u);
        norm += a * fade;
        x = mul(x, kOctRot) * 2.04f + 13.73f;
        f *= 2.04f;
        a *= gain;
    }
    return s / max(norm, 0.25f);
}

// Soft wispy turbulent billow FBM ~[0, 1] (organic cloud wisps, zero cellular webs).
float BillowFbm(float3 x, uint maxOct, uint seed, float texelRad, float baseFreq)
{
    float a = 0.5f;
    float s = 0.0f;
    float norm = 0.0f;
    float f = baseFreq;
    [loop]
    for (uint i = 0u; i < maxOct; i++)
    {
        float fade = OctaveFade(f, texelRad);
        if (fade <= 0.0f)
            break;
        float n = 0.5f + 0.5f * GradNoise(x, seed + i * 73u);
        s += a * fade * n;
        norm += a * fade;
        x = mul(x, kOctRot) * 2.07f + 7.19f;
        f *= 2.07f;
        a *= 0.54f;
    }
    return saturate(s / max(norm, 0.25f));
}

// Gentle wispy turbulence ~[0, 1] for faint filament texture inside dust clouds & nebulae.
float WispFbm(float3 x, uint maxOct, uint seed, float texelRad, float baseFreq)
{
    float a = 0.5f;
    float s = 0.0f;
    float norm = 0.0f;
    float f = baseFreq;
    [loop]
    for (uint i = 0u; i < maxOct; i++)
    {
        float fade = OctaveFade(f, texelRad);
        if (fade <= 0.0f)
            break;
        float r = 1.0f - abs(GradNoise(x, seed + i * 57u));
        s += a * fade * (r * r);
        norm += a * fade;
        x = mul(x, kOctRot) * 2.11f + 5.31f;
        f *= 2.11f;
        a *= 0.52f;
    }
    return saturate(s / max(norm, 0.25f));
}

float Gs(float x, float s)
{
    float t = x / s;
    return exp(-0.5f * t * t);
}

float AngDiff(float a) { return a - kTwoPi * floor(a * (1.0f / kTwoPi) + 0.5f); }

float3 GalDir(float lDeg, float bDeg)
{
    float l = lDeg * kDeg;
    float b = bDeg * kDeg;
    return GalCenter * (cos(b) * cos(l)) + GalAnti * (cos(b) * sin(l)) + GalPole * sin(b);
}

float BlobWiden(inout float sigma2, float texelRad)
{
    float s0 = sigma2;
    float t = 0.5f * texelRad;
    sigma2 = s0 + t * t;
    return s0 / sigma2;
}

void LocalFrame(float3 n, out float3 e, out float3 u)
{
    e = normalize(cross(GalPole, n));
    u = cross(n, e);
}

// ------------------------------------------------------------------------------------------------------------------
// Multispectral emission/reflection complexes embedded along the galactic plane.
// kind 0 = H-alpha/O-III/dust, 1 = sapphire reflection, 2 = Rho Ophiuchi amber/sapphire molecular complex.
// ------------------------------------------------------------------------------------------------------------------
static const float4 kNeb[10] =
{
    float4(6.0f, -1.6f, 2.40f, 1.15f),     // Lagoon / Sagittarius H-II complex
    float4(8.5f, -0.4f, 1.35f, 0.85f),     // Trifid sapphire+rose knot
    float4(16.9f, 0.8f, 1.75f, 0.95f),     // Eagle / Pillars complex
    float4(82.0f, 0.4f, 4.20f, 1.15f),     // Cygnus / North America emission wall
    float4(-72.4f, -0.8f, 3.80f, 1.35f),   // Carina grand nebula complex
    float4(-153.7f, -2.1f, 2.20f, 0.85f),  // Rosette
    float4(-151.0f, -19.4f, 3.20f, 1.25f), // Orion / Barnard emission cloud
    float4(166.5f, -23.5f, 1.65f, 0.95f),  // Pleiades sapphire reflection veil
    float4(-6.5f, 15.5f, 3.80f, 1.15f),    // Rho Ophiuchi / Antares golden+blue cloud
    float4(-81.5f, -1.5f, 2.40f, 0.90f)    // Carina-Vela companion wisps
};
static const float kNebKind[10] = { 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 2.0f, 0.0f };

float3 NebulaeSum(float3 d, float texelRad)
{
    float3 acc = float3(0.0f, 0.0f, 0.0f);
    [loop]
    for (uint k = 0u; k < 10u; k++)
    {
        float4 nb = kNeb[k];
        float3 n0 = GalDir(nb.x, nb.y);
        float r = nb.z * kDeg;
        float c = dot(d, n0);
        float lim = 2.8f * r;
        if (c < 1.0f - 0.5f * lim * lim)
            continue;
        float ang = acos(clamp(c, -1.0f, 1.0f));
        float cyc = 2.2f / max(r, 0.004f);
        float3 q = d * cyc + float(k) * 17.3f;
        float3 qw = q + float3(
            FbmS(q * 0.75f + 2.1f, 4u, 201u + k * 13u, texelRad, cyc * 0.75f, 0.52f),
            FbmS(q * 0.75f + 5.7f, 4u, 205u + k * 13u, texelRad, cyc * 0.75f, 0.52f),
            FbmS(q * 0.75f + 9.3f, 4u, 209u + k * 13u, texelRad, cyc * 0.75f, 0.52f)) * 0.95f;
        float nn = FbmS(qw, 5u, 211u + k * 17u, texelRad, cyc, 0.55f);
        float billow = BillowFbm(qw * 1.25f + 1.9f, 5u, 217u + k * 17u, texelRad, cyc * 1.25f);
        float wisp = WispFbm(qw * 1.9f + 3.1f, 4u, 223u + k * 17u, texelRad, cyc * 1.9f);
        float rr = max(0.0f, ang / r + 0.52f * nn);
        float env = exp(-rr * rr * 1.75f) * (1.0f - smoothstep(0.65f, 2.20f, rr));
        float shape = env * (0.12f + 0.68f * billow + 0.45f * wisp);
        float hot = exp(-rr * rr * 14.0f) * smoothstep(0.55f, 0.90f, billow * 0.6f + wisp * 0.4f);

        if (kNebKind[k] < 0.5f)
        {
            // Deep-field astrophotography H-alpha crimson-rose + subtle O-III teal-cyan ionized heart + warm gold dust rim
            float cavity = smoothstep(0.32f, 0.78f, billow) * exp(-rr * rr * 2.4f);
            float3 ha = float3(0.96f, 0.16f, 0.34f) * (0.65f + 0.55f * wisp) * (1.0f - 0.55f * cavity);
            float3 oiii = float3(0.14f, 0.82f, 0.92f) * (0.85f * cavity);
            float3 ridge = float3(1.00f, 0.66f, 0.28f) * (0.45f * smoothstep(0.60f, 0.88f, wisp) * exp(-rr * rr * 3.0f));
            acc += (ha + oiii + ridge) * (NebulaLuma * nb.w * 2.65f * shape);
            acc += float3(1.00f, 0.78f, 0.72f) * (NebulaLuma * nb.w * 9.0f * hot);
        }
        else if (kNebKind[k] < 1.5f)
        {
            // Luminous sapphire-blue reflection nebulosity (Pleiades / Trifid)
            float3 reflCol = lerp(float3(0.22f, 0.48f, 1.00f), float3(0.76f, 0.90f, 1.00f), exp(-rr * rr * 3.5f) * (0.4f + 0.6f * wisp));
            acc += reflCol * (NebulaLuma * nb.w * 2.85f * shape);
        }
        else
        {
            // Rho Ophiuchi / Antares: golden-amber reflection cloud + deep cobalt halo + dark dust lanes
            float filament = smoothstep(0.50f, 0.84f, wisp);
            float3 rho = float3(1.00f, 0.58f, 0.18f) * (0.55f + 0.55f * filament) * exp(-rr * rr * 1.4f)
                + float3(0.24f, 0.48f, 1.00f) * (0.35f + 0.65f * saturate(-nn))
                + float3(0.92f, 0.22f, 0.36f) * (0.30f * smoothstep(0.45f, 0.80f, billow));
            float darkThread = 1.0f - 0.72f * smoothstep(0.62f, 0.86f, WispFbm(qw * 2.5f, 4u, 397u, texelRad, cyc * 2.5f));
            acc += rho * (NebulaLuma * nb.w * 2.40f * shape * darkThread);
            acc += float3(1.00f, 0.82f, 0.46f) * (NebulaLuma * 6.5f * hot);
        }
    }
    return acc;
}

float3 CygnusLoop(float3 d, float texelRad)
{
    // Organic broken East + West Veil supernova shockwave arcs (NGC 6992 / NGC 6960 — never a closed geometric oval!)
    float3 n = GalDir(74.0f, -8.5f);
    float c = dot(d, n);
    if (c < 0.980f)
        return float3(0.0f, 0.0f, 0.0f);
    float3 e, u;
    LocalFrame(n, e, u);
    float x = dot(d, e) / c;
    float y = dot(d, u) / c;
    float radius = sqrt(x * x + y * y);
    float phi = (abs(x) + abs(y) > 1e-7f) ? atan2(y, x) : 0.0f;

    // Two opposing broken lacy crescent arcs (east & west shock fronts), cleanly tapered to zero between them
    float eastArc = smoothstep(0.15f, 0.78f, cos(phi - 0.35f));
    float westArc = smoothstep(0.30f, 0.85f, cos(phi + 2.75f)) * 0.78f;
    float arcMask = max(eastArc, westArc);
    if (arcMask <= 1e-4f)
        return float3(0.0f, 0.0f, 0.0f);

    float w1 = FbmS(d * 24.0f + 2.3f, 5u, 421u, texelRad, 24.0f, 0.56f);
    float w2 = FbmS(d * 62.0f + w1 * 1.4f, 4u, 427u, texelRad, 62.0f, 0.55f);
    float rWarp = 0.014f * w1 + 0.0055f * w2;
    float d0 = abs(radius - (0.062f + rWarp)) / (0.0095f + 0.005f * abs(w1));
    float d1 = abs(radius - (0.068f - 0.75f * rWarp)) / (0.0085f + 0.004f * abs(w2));
    float band0 = exp(-d0 * d0 * 2.2f);
    float band1 = exp(-d1 * d1 * 2.4f);

    // Wispy braided filaments inside the shockwave sheets (organic turbulence, zero wireframe rings)
    float wispA = WispFbm(d * 58.0f + float3(w1, w2, w1 - w2) * 1.6f, 5u, 431u, texelRad, 58.0f);
    float wispB = WispFbm(d * 96.0f - float3(w2, w1, w1 + w2) * 1.2f, 4u, 439u, texelRad, 96.0f);
    float f0 = band0 * smoothstep(0.28f, 0.85f, wispA) * (0.45f + 0.55f * wispB);
    float f1 = band1 * smoothstep(0.32f, 0.88f, wispB) * (0.45f + 0.55f * wispA);
    float3 col = float3(0.14f, 0.86f, 0.96f) * (f0 * 1.10f)
               + float3(0.98f, 0.20f, 0.36f) * (f1 * 0.95f);
    return col * (NebulaLuma * 3.1f * arcMask);
}

float3 GrandSpiral(float3 d, float texelRad)
{
    // Graceful inclined grand-design spiral galaxy (M51/Whirlpool scale) with smooth outer halo fade (zero clipped disc edge!)
    float3 n = GalDir(-61.0f, 52.0f);
    float c = dot(d, n);
    if (c < 0.985f)
        return float3(0.0f, 0.0f, 0.0f);
    float3 e, u;
    LocalFrame(n, e, u);
    float x = dot(d, e) / c;
    float y = dot(d, u) / c;
    const float a = 0.036f;
    const float cosI = 0.68f;
    float xr = x * 0.866f + y * 0.500f;
    float yr = -x * 0.500f + y * 0.866f;
    float X = xr / a;
    float Y = yr / (a * cosI);
    float R = sqrt(X * X + Y * Y);
    if (R > 1.70f)
        return float3(0.0f, 0.0f, 0.0f);
    float edgeFade = 1.0f - smoothstep(0.85f, 1.65f, R);
    float phi = (abs(X) + abs(Y) > 1e-6f) ? atan2(Y, X) : 0.0f;
    float warp = FbmS(float3(X, Y, 0.7f) * 3.8f, 4u, 449u, texelRad * 16.0f, 3.8f, 0.54f);
    float clump = BillowFbm(float3(X, Y, 1.1f) * 10.0f + warp * 0.8f, 4u, 457u, texelRad * 16.0f, 10.0f);
    float phase = 2.0f * (phi - 2.9f * log(R + 0.055f)) + 0.85f * warp;
    float arm = saturate(0.5f + 0.5f * cos(phase));
    arm = arm * arm * (0.45f + 0.90f * clump);
    float dust = saturate(0.5f + 0.5f * cos(phase - 0.85f + 0.35f * warp));
    float dustT = exp(-1.15f * dust * dust * smoothstep(0.20f, 0.45f, R));
    float disk = exp(-R * 2.15f) * (0.14f + 1.05f * arm) * dustT;
    float bulge = exp(-R * 5.2f) * 0.45f + exp(-R * R * 38.0f);
    float knots = smoothstep(0.70f, 0.90f, clump) * arm * smoothstep(0.22f, 0.52f, R);
    return (float3(0.48f, 0.74f, 1.00f) * (0.42f * disk)
          + float3(1.00f, 0.88f, 0.66f) * (1.25f * bulge)
          + float3(1.00f, 0.22f, 0.42f) * (0.55f * knots * disk)) * edgeFade;
}

// ------------------------------------------------------------------------------------------------------------------
// Andromeda Galaxy (M31 + M32 + M110) — organic FBM-warped spiral arms, mottled dust lanes, luminous golden halo
// ------------------------------------------------------------------------------------------------------------------
float3 Andromeda(float3 d, float texelRad)
{
    float3 m = GalDir(121.2f, -21.6f);
    float c = dot(d, m);
    if (c < 0.985f)
        return float3(0.0f, 0.0f, 0.0f);
    float3 e, u;
    LocalFrame(m, e, u);
    float x = dot(d, e) / c;
    float y = dot(d, u) / c;

    const float a = 0.092f;
    const float cosI = 0.245f;
    const float cs = 0.8192f;
    const float sn = 0.5736f;
    float xr = x * cs + y * sn;
    float yr = -x * sn + y * cs;
    float X = xr / a;
    float Y = yr / (a * cosI);
    float R = sqrt(X * X + Y * Y);

    float3 rgb = float3(0.0f, 0.0f, 0.0f);
    if (R < 1.9f)
    {
        // Domain-warp disk coordinates so spiral arms & dust lanes look organic/photographic rather than geometric rings
        float3 dp = float3(X, Y, 0.41f);
        float warp1 = FbmS(dp * 2.8f + 1.4f, 4u, 241u, texelRad * 18.0f, 2.8f, 0.55f);
        float warp2 = FbmS(dp * 6.5f + 5.2f + warp1 * 0.8f, 5u, 251u, texelRad * 18.0f, 6.5f, 0.56f);
        float fineClump = BillowFbm(dp * 12.0f + warp2 * 0.9f, 5u, 263u, texelRad * 18.0f, 12.0f);

        float ax = X + 0.08f * warp2;
        float ay = Y + 0.08f * warp1;
        float phi = (abs(ax) + abs(ay) > 1e-6f) ? atan2(ay, ax) : 0.0f;
        float lr = log(R + 0.045f);
        float phase = 2.0f * (phi - 3.6f * lr) + 1.15f * warp1 + 0.55f * warp2;
        float arm = saturate(0.5f + 0.5f * cos(phase));
        arm = arm * arm * (0.55f + 0.90f * fineClump);

        // Mottled dusty absorption lanes tucked inside the spiral arms
        float dustWave = saturate(0.5f + 0.5f * cos(phase - 1.15f + 0.45f * warp2));
        float dustMask = smoothstep(0.16f, 0.34f, R) * (1.0f - smoothstep(0.85f, 1.35f, R));
        float dustTau = (1.15f * dustWave * dustWave * (0.45f + 0.85f * fineClump)) * dustMask;
        float3 dustT = exp(-dustTau * float3(0.70f, 1.05f, 1.50f));

        // Soft elliptical outer stellar halo + bright Sersic-like golden bulge + pinpoint core
        float sigN2 = 0.0032f * 0.0032f;
        float ampN = BlobWiden(sigN2, texelRad);
        float Rrad = R * a;
        float nucleus = ampN * exp(-0.5f * Rrad * Rrad / sigN2);
        float bulge = exp(-R * 4.8f) * (0.85f + 0.30f * fineClump);
        float softHalo = exp(-R * 1.95f) * (0.70f + 0.30f * warp1);
        float disk = exp(-R * 1.85f) * (0.28f + 0.72f * arm);
        float outerBlue = exp(-0.5f * ((R - 0.72f) / 0.22f) * ((R - 0.72f) / 0.22f)) * (0.35f + 0.85f * arm);

        // Subtle pink star-forming H-II knots speckled along the arms
        float knots = smoothstep(0.68f, 0.88f, fineClump) * smoothstep(0.25f, 0.45f, R) * (1.0f - smoothstep(0.85f, 1.20f, R)) * arm;

        float3 coreCol = float3(1.00f, 0.90f, 0.72f) * (22.0f * DiskLuma * nucleus + 1.10f * DiskLuma * bulge + 0.28f * DiskLuma * softHalo);
        float3 armCol  = float3(0.96f, 0.95f, 0.91f) * (0.58f * DiskLuma * disk)
                       + float3(0.38f, 0.64f, 1.00f) * (0.70f * DiskLuma * outerBlue)
                       + float3(1.00f, 0.12f, 0.34f) * (1.20f * DiskLuma * knots);
        rgb = (coreCol + armCol) * dustT * (1.0f - smoothstep(1.30f, 1.90f, R));
    }

    // M32 (compact golden elliptical) and M110 (soft oval dwarf elliptical)
    float s32 = 0.0024f * 0.0024f;
    float a32 = BlobWiden(s32, texelRad);
    float2 p32 = float2(x - 0.0040f, y + 0.0175f);
    rgb += float3(1.00f, 0.90f, 0.72f) * (1.10f * DiskLuma * a32 * exp(-0.5f * dot(p32, p32) / s32));

    float sx = 0.0105f * 0.0105f;
    float sy = 0.0062f * 0.0062f;
    float2 p110 = float2(x + 0.0205f, y - 0.0165f);
    float2 q110 = float2(p110.x * cs + p110.y * sn, -p110.x * sn + p110.y * cs);
    float b110 = exp(-0.5f * (q110.x * q110.x / (sx + 0.25f * texelRad * texelRad) + q110.y * q110.y / (sy + 0.25f * texelRad * texelRad)));
    rgb += float3(0.95f, 0.91f, 0.84f) * (0.14f * DiskLuma * b110);
    return rgb;
}

float3 Dwarf(float3 d, float texelRad, float3 n, float2 semi, float pa, float luma, float barAmt, uint seed, float3 tint)
{
    float c = dot(d, n);
    if (c < 0.97f)
        return float3(0.0f, 0.0f, 0.0f);
    float3 e, u;
    LocalFrame(n, e, u);
    float x = dot(d, e) / c;
    float y = dot(d, u) / c;
    float cs = cos(pa), sn = sin(pa);
    float xr = x * cs + y * sn;
    float yr = -x * sn + y * cs;
    float q = (xr * xr) / (semi.x * semi.x) + (yr * yr) / (semi.y * semi.y);
    if (q > 6.5f)
        return float3(0.0f, 0.0f, 0.0f);
    float env = exp(-0.85f * q);
    float clump = BillowFbm(d * 48.0f + float(seed), 5u, seed, texelRad, 48.0f);
    float bar = barAmt * exp(-0.5f * (yr * yr) / (0.045f * semi.y * semi.y)) * exp(-0.5f * (xr * xr) / (0.55f * semi.x * semi.x));
    return tint * (luma * (env * (0.20f + 1.25f * clump * clump) + bar * (0.35f + 0.65f * clump)));
}

// ------------------------------------------------------------------------------------------------------------------
// photographic Milky Way radiance: luminous ivory-cream & silver-blue star clouds + organic billowing dark rifts
// ------------------------------------------------------------------------------------------------------------------
static const float3 kCoreIvory = float3(1.00f, 0.94f, 0.84f);
static const float3 kWarmGold  = float3(1.00f, 0.85f, 0.65f);
static const float3 kStarWhite = float3(0.93f, 0.96f, 1.00f);
static const float3 kArmBlue   = float3(0.68f, 0.80f, 1.00f);
static const float3 kOuterBlue = float3(0.46f, 0.58f, 0.88f);

float3 SkyRadiance(float3 d, float texelRad, out float3 dustT, out float stellarD)
{
    float sinB = clamp(dot(d, GalPole), -1.0f, 1.0f);
    float bRaw = asin(sinB);
    float gx = dot(d, GalCenter);
    float gy = dot(d, GalAnti);
    float l = (abs(gx) + abs(gy) > 1e-6f) ? atan2(gy, gx) : 0.0f;

    // Organic galactic plane S-warp
    float nWarp = FbmS(d * 2.1f + 3.7f, 3u, 7u, texelRad, 2.1f, 0.5f);
    float b = bRaw - (0.032f * sin(l + 0.6f) + 0.011f * sin(2.3f * l + 1.1f) + 0.018f * nWarp);

    // Multi-width galactic envelopes
    float coreBand   = Gs(b, 0.060f);
    float midBand    = Gs(b, 0.135f);
    float outerBand  = Gs(b, 0.275f);

    // Asymmetric Sagittarius/Scorpius central bulge + iconic bright star clouds (Scutum, Cygnus, Carina, Norma)
    float bulgeL = Gs(AngDiff(l), (l > 0.0f) ? 0.34f : 0.24f);
    float bulge  = bulgeL * Gs(b + 0.015f, 0.115f);
    float scu    = Gs(AngDiff(l - 0.44f), 0.12f) * Gs(b + 0.035f, 0.060f); // Scutum Star Cloud (bright southern lobe!)
    float sgrL   = Gs(AngDiff(l + 0.06f), 0.16f) * Gs(b + 0.055f, 0.065f); // Large Sagittarius Star Cloud (south of Great Rift!)
    float cyg    = Gs(AngDiff(l - 1.31f), 0.26f) * Gs(b - 0.020f, 0.075f);
    float car    = Gs(AngDiff(l + 1.22f), 0.24f) * Gs(b + 0.015f, 0.075f);
    float lonProf = 0.18f + 0.50f * bulgeL + 0.55f * cyg + 0.55f * car;

    // Two-stage domain-warped billowing cloud structure (fluffy organic star-cloud pillows — ZERO Voronoi cracks!)
    float3 qBase = d * 3.8f;
    float3 cloudWarp = float3(
        FbmS(qBase + 1.7f, 4u, 11u, texelRad, 3.8f, 0.52f),
        FbmS(qBase + 6.3f, 4u, 13u, texelRad, 3.8f, 0.52f),
        FbmS(qBase + 9.8f, 4u, 17u, texelRad, 3.8f, 0.52f));
    float3 qCloud = d * 6.5f + cloudWarp * 0.95f;
    float cMacro = BillowFbm(qCloud, 6u, 23u, texelRad, 6.5f);
    float cFine  = BillowFbm(d * 18.0f + cloudWarp * 1.4f, 6u, 29u, texelRad, 18.0f);
    float cGran  = FbmS(d * 42.0f + cloudWarp * 1.1f, 5u, 31u, texelRad, 42.0f, 0.58f);

    // High-contrast clumpy billowing star clouds (bright creamy-white clouds breaking through dark sky)
    float cloudShape = smoothstep(0.24f, 0.78f, cMacro * 0.65f + cFine * 0.35f);
    float cloudDetail = max(0.25f, 0.85f + 0.65f * (cFine - 0.45f) + 0.35f * cGran);
    float starCloud = (0.30f + 1.45f * cloudShape) * cloudDetail;

    float Lcore  = CoreLuma * (bulge * 0.85f + sgrL * 1.15f + scu * 0.85f) * (0.55f + 0.95f * cloudShape) * cloudDetail;
    float Lridge = DiskLuma * (coreBand * lonProf + 0.65f * (cyg + car)) * starCloud;
    float Lhalo  = DiskLuma * 0.22f * midBand * (0.25f + 0.95f * cloudShape) * (0.45f + 0.55f * bulgeL);
    float Louter = DiskLuma * 0.025f * outerBand * (0.35f + 0.65f * cMacro);

    // Photographic galactic color progression: luminous warm honey-gold core -> pearlescent starlight -> rich sapphire-indigo arms + organic H-alpha ionized wisps
    float3 coreCol  = lerp(kWarmGold, kCoreIvory, saturate(cloudShape * 0.85f + 0.25f * sgrL));
    float3 ridgeCol = lerp(float3(0.48f, 0.68f, 1.00f), kStarWhite, saturate(0.38f + 0.62f * cloudShape));
    ridgeCol = lerp(ridgeCol, kCoreIvory, saturate(0.62f * bulgeL));
    // Sweeping deep-field H-alpha crimson-rose ionized wisps & sapphire reflection dust embedded along the galactic arms
    float haWisp = smoothstep(0.46f, 0.84f, cFine * 0.55f + cMacro * 0.45f) * smoothstep(0.08f, 0.55f, cGran + 0.4f);
    float3 deepFieldGas = float3(0.92f, 0.20f, 0.38f) * (DiskLuma * 0.34f * coreBand * haWisp * (0.35f + 0.85f * (cyg + car + bulgeL)))
                        + float3(0.26f, 0.52f, 1.00f) * (DiskLuma * 0.20f * midBand * smoothstep(0.42f, 0.80f, cMacro) * (1.0f - 0.5f * bulgeL));
    float3 stellar  = coreCol * (Lcore * 1.15f) + ridgeCol * (Lridge * 1.08f) + lerp(float3(0.24f, 0.40f, 0.82f), kArmBlue, cFine) * Lhalo + kOuterBlue * Louter + deepFieldGas;

    // Stellar density proxy drives micro-star concentration along bright star clouds
    stellarD = saturate(sqrt(saturate((Lcore + Lridge + Lhalo * 1.2f) / 0.16f)));

    // ---- Sculpted molecular dust pillars: Great Rift, Pipe Nebula and Coal Sack ----
    float dustNarrow = Gs(b - 0.012f * sin(l * 2.0f + 0.4f), 0.058f);
    float dustWide   = Gs(b, 0.145f);
    float tau = 0.0f;
    float dustRim = 0.0f;
    if (dustWide > 0.004f)
    {
        // Strongest Great Rift runs from Aquila/Cygnus across Sagittarius/Scorpius (l ~ -35..+90 deg),
        // leaving the bright southern Sagittarius/Scutum star clouds blazing cleanly alongside it!
        float riftLon = 0.35f + 0.65f * smoothstep(-0.75f, 0.10f, l) * (1.0f - smoothstep(1.15f, 2.25f, l));

        // Two-stage turbulent billowing warp (makes clouds curl and feather like real molecular dust nebulae)
        float3 dWarp1 = float3(
            FbmS(d * 3.4f + 4.1f, 4u, 41u, texelRad, 3.4f, 0.52f),
            FbmS(d * 3.4f + 8.7f, 4u, 43u, texelRad, 3.4f, 0.52f),
            FbmS(d * 3.4f + 2.3f, 4u, 47u, texelRad, 3.4f, 0.52f));
        float3 dWarp2 = float3(
            FbmS(d * 7.8f + dWarp1 * 0.95f + 3.1f, 5u, 53u, texelRad, 7.8f, 0.54f),
            FbmS(d * 7.8f + dWarp1 * 0.95f + 7.5f, 5u, 59u, texelRad, 7.8f, 0.54f),
            FbmS(d * 7.8f + dWarp1 * 0.95f + 1.9f, 5u, 61u, texelRad, 7.8f, 0.54f));

        float3 qDust = d * 7.0f + dWarp1 * 0.85f + dWarp2 * 0.48f;
        float dBillow = BillowFbm(qDust, 7u, 67u, texelRad, 7.0f);
        float dFine   = BillowFbm(d * 20.0f + dWarp2 * 1.15f, 6u, 71u, texelRad, 20.0f);
        float dWisp   = WispFbm(qDust * 1.45f + 5.2f, 5u, 79u, texelRad, 10.2f);
        float dustField = dBillow * 0.62f + dFine * 0.24f + dWisp * 0.14f;
        float riftMask  = smoothstep(0.42f, 0.72f, dustField);
        float riftDeep  = smoothstep(0.54f, 0.80f, dustField);

        tau = 2.6f * dustNarrow * riftLon * riftMask
            + 3.4f * dustNarrow * riftLon * riftDeep
            + 1.35f * dustWide * smoothstep(0.50f, 0.78f, dBillow * 0.7f + dFine * 0.3f);

        float dlc = AngDiff(l + 0.995f) * cos(bRaw);
        float dbc = bRaw + 0.044f;
        float rc  = sqrt(dlc * dlc + dbc * dbc);
        tau += 3.8f * Gs(rc + 0.015f * (dFine - 0.5f), 0.038f);
        float pipe = Gs(AngDiff(l + 0.045f), 0.075f) * Gs(bRaw - 0.075f, 0.050f);
        tau += 3.2f * pipe * smoothstep(0.46f, 0.72f, dBillow);

        // Directional density gradient using the EXACT SAME noise seed (67u) reveals delicate backlit dust edges (never a flat solid blotch!)
        float3 towardCore = normalize(d + GalCenter * 0.014f - GalPole * (0.008f * sign(b + 1e-5f)));
        float towardBillow = BillowFbm(towardCore * 7.0f + dWarp1 * 0.85f + dWarp2 * 0.48f, 7u, 67u, texelRad, 7.0f);
        float towardMask = smoothstep(0.42f, 0.72f, towardBillow);
        dustRim = saturate((riftMask - towardMask) * 2.2f) * dustNarrow * riftLon;
    }

    dustT = exp(-tau * float3(0.80f, 1.12f, 1.52f));

    float3 c = stellar * dustT;
    // Delicate translucent copper-amber forward-scattered light along thin backlit dust edges (zero in pitch-black dense cores!)
    float thinEdge = saturate(dustT.r - dustT.b) * dustT.r;
    float stellarL = max(stellar.r, max(stellar.g, stellar.b));
    c += float3(1.00f, 0.52f, 0.20f) * (0.55f * dustRim * thinEdge * stellarL);
    float compactCore = Gs(AngDiff(l), 0.036f) * Gs(b + 0.014f, 0.022f) * smoothstep(0.42f, 0.82f, cFine);
    c += float3(1.00f, 0.90f, 0.68f) * (2.6f * compactCore) * dustT;

    c += NebulaeSum(d, texelRad);
    c += CygnusLoop(d, texelRad);
    c += Andromeda(d, texelRad);
    c += GrandSpiral(d, texelRad);
    c += Dwarf(d, texelRad, GalDir(-79.5f, -32.9f), float2(0.105f, 0.080f), 0.30f, 0.11f, 0.7f, 301u, float3(0.90f, 0.96f, 1.00f));
    c += Dwarf(d, texelRad, GalDir(-57.2f, -44.3f), float2(0.060f, 0.038f), 0.70f, 0.075f, 0.4f, 307u, float3(0.94f, 0.95f, 1.00f));
    {
        // Jewel-like rose/teal Tarantula Nebula inside the LMC; retain the strict forward-hemisphere guard.
        float3 n = GalDir(-79.5f, -32.9f);
        float cc = dot(d, n);
        if (cc > 0.95f)
        {
            float3 e, u;
            LocalFrame(n, e, u);
            float2 p = float2(dot(d, e), dot(d, u)) / cc - float2(-0.042f, 0.018f);
            float s2 = 0.0038f * 0.0038f;
            float amp = BlobWiden(s2, texelRad);
            float jewel = amp * exp(-0.5f * dot(p, p) / s2);
            c += (float3(1.00f, 0.12f, 0.36f) + float3(0.05f, 0.92f, 0.88f)) * (1.8f * NebulaLuma * jewel);
        }
    }

    // Ultra-low deep-space floor (p50 ~ 1/255 sRGB = velvety ink-black interstellar void!)
    float sinE = clamp(dot(d, EclipticPole), -1.0f, 1.0f);
    float be = asin(sinE);
    c += float3(0.90f, 0.94f, 1.00f) * (FloorLuma * (1.0f + 1.2f * exp(-(be * be) / (0.28f * 0.28f))));
    return c;
}

// ------------------------------------------------------------------------------------------------------------------
// Razor-sharp 1-texel galactic micro-star tapestry (Indirect == 0 only; concentrated in Milky Way clouds, behind dust!)
// ------------------------------------------------------------------------------------------------------------------
float3 MicroStars(float3 d, float texelRad, float stellarD, float3 dustT)
{
    float3 acc = float3(0.0f, 0.0f, 0.0f);
    // Dense pinpoint galactic stardust concentrated heavily inside Milky Way star clouds; sparse in open space so
    // the 36,000 native-res Starfield.hlsl Planck sprites own open deep space without blurry cubemap dots!
    float mwWeight = stellarD * stellarD;
    [unroll]
    for (uint layer = 0u; layer < 3u; layer++)
    {
        float k     = (layer == 0u) ? 0.14f : ((layer == 1u) ? 0.26f : 0.42f);
        float baseP = (layer == 0u) ? 0.055f : ((layer == 1u) ? 0.095f : 0.14f);
        float freq  = k * float(Resolution);
        float3 p    = d * freq + float(layer) * 41.0f;
        float3 base = floor(p + 0.5f);
        // Tight concentration along the Milky Way (up to 4x denser in core clouds, very crisp & subtle in open void)
        float pr    = saturate(baseP * (0.14f + 4.2f * mwWeight + 0.85f * stellarD));
        float sigCell = max(0.38f * texelRad * freq, 0.04f); // razor-sharp ~0.4-texel pinpoint sigma!
        float inv2s2  = 0.5f / (sigCell * sigCell);
        uint seed     = 0xC001D00Du + layer * 977u;
        [unroll]
        for (int dz = 0; dz < 2; dz++)
        {
            [unroll]
            for (int dy = 0; dy < 2; dy++)
            {
                [unroll]
                for (int dx = 0; dx < 2; dx++)
                {
                    int3 cell = int3(base) + int3(dx - 1, dy - 1, dz - 1);
                    uint h = Hash3(cell, seed);
                    float ex = float(h >> 8) * (1.0f / 16777216.0f);
                    if (ex >= pr)
                        continue;
                    uint h2 = Rehash(h);
                    float3 jit = float3(U8(h2, 0u), U8(h2, 8u), U8(h2, 16u)) * 0.72f + 0.14f;
                    float3 dv = p - (float3(cell) + jit);
                    dv -= d * dot(dv, d);
                    float g = exp(-dot(dv, dv) * inv2s2);
                    if (g < 0.008f)
                        continue;
                    uint h3 = Rehash(h2);
                    float u = float(h3 >> 8) * (1.0f / 16777216.0f);
                    // Power-law sparkle: a few bright pinpoint gems, mostly dense faint galactic stardust
                    float mag = 10.8f - 4.2f * (u * u * u) + 0.35f * float(layer);
                    float peak = kMicroStarPeak * exp2(-1.3219f * (mag - 7.0f));
                    float cT = U8(h3, 0u);
                    float3 col = (cT < 0.45f)
                        ? lerp(float3(1.00f, 0.76f, 0.52f), float3(1.00f, 0.98f, 0.95f), cT / 0.45f)
                        : lerp(float3(1.00f, 0.98f, 0.95f), float3(0.70f, 0.84f, 1.00f), (cT - 0.45f) / 0.55f);
                    acc += col * (peak * g);
                }
            }
        }
    }
    return acc * dustT;
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= Resolution || dtid.y >= Resolution)
        return;

    float2 frontPlane = 2.0f * (float2(dtid.xy) + 0.5f) / float(Resolution) - 1.0f;
    float3 N = normalize(float3(frontPlane, 1.0f));
    N.y = -N.y;
    N = normalize(mul(N, CubemapFaceOnb(FaceId)));

    float L2 = 1.0f + dot(frontPlane, frontPlane);
    float texelRad = (2.0f / float(Resolution)) * 0.5f * (sqrt(1.0f + frontPlane.y * frontPlane.y) + sqrt(1.0f + frontPlane.x * frontPlane.x)) / L2;

    bool coarse = Indirect != 0u;
    float3 dustT;
    float stellarD;
    float3 c = SkyRadiance(N, texelRad, dustT, stellarD);

    if (coarse)
    {
        c += float3(0.95f, 0.97f, 1.00f) * dustT * (kIndirectMicroFlux * (0.14f + 4.2f * stellarD * stellarD + 0.85f * stellarD));
        float m = max(c.r, max(c.g, c.b));
        float ms = 0.30f * (1.0f - exp(-m / 0.30f));
        c *= ms / max(m, 1e-6f);
    }
    else
    {
        c += MicroStars(N, texelRad, stellarD, dustT);
    }

    // +-0.5 ulp dither against banding in dark gradients
    float dither = Hash01(int3(dtid.xy, (int)FaceId), DitherSeed) - 0.5f;
    c *= 1.0f + dither * (1.0f / 64.0f);

    if (!all(isfinite(c))) c = float3(0.0f, 0.0f, 0.0f);
    c = (coarse ? clamp(c, 0.0f, 0.30f) : clamp(c, 0.0f, 6.0f));
    OutFace[uint3(dtid.xy, FaceId)] = float4(c, 1.0f);
}
