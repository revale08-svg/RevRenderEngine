// RevRenderEngine - 64-Sample Compute GGX Environment Probe Prefilter (cs_5_0)
// Exact SE 1.211 orientation parity with GameContent/Shaders/EnvProbe/EnvPrefiltering.hlsl
// & Math.hlsli cubemap_face_onb(FaceId), upgraded from 16 to 64 Hammersley GGX samples
// in Compute with zero RTV switching and zero managed heap allocations.

cbuffer EnvProbePrefilterCB : register(b0)
{
    uint SampleCount;
    uint EnvProbeRes;
    uint MipResolution;
    uint FaceId;

    float GlossBlend;
    float RoughnessAlpha;
    float Pad0;
    float Pad1;
};

TextureCube<float4> ProbeTex : register(t0);
SamplerState LinearWrapSampler : register(s0);

RWTexture2DArray<float4> OutPrefilteredFace : register(u0);

static const float kPi = 3.14159265358979323846f;
static const float kInvPi = 0.318309886183790671538f;

static const float3 kCubeAxis[6] =
{
    float3(1.0f, 0.0f, 0.0f),
    float3(-1.0f, 0.0f, 0.0f),
    float3(0.0f, 1.0f, 0.0f),
    float3(0.0f, -1.0f, 0.0f),
    float3(0.0f, 0.0f, 1.0f),
    float3(0.0f, 0.0f, -1.0f)
};

// Exact match to GameContent/Shaders/Math/Math.hlsli cubemap_face_onb
float3x3 CubemapFaceOnb(uint faceId)
{
    float3 up = float3(0.0f, 1.0f, 0.0f);
    if (faceId == 2u) up = float3(0.0f, 0.0f, -1.0f);
    if (faceId == 3u) up = float3(0.0f, 0.0f, 1.0f);
    float3 axis = kCubeAxis[min(faceId, 5u)];
    float3 right = cross(up, axis);
    return float3x3(right, up, axis);
}

float RadicalInverse(uint bits)
{
    bits = (bits << 16u) | (bits >> 16u);
    bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
    bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
    bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
    bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
    return float(bits) * 2.3283064365386963e-10f;
}

float2 Hammersley2D(uint i, uint n)
{
    return float2(float(i) / float(n), RadicalInverse(i));
}

float DGgx(float nh, float a)
{
    float a2 = a * a;
    float nh2 = nh * nh;
    float b = nh2 * (a2 - 1.0f) + 1.0f;
    return (a2 * kInvPi) / max(b * b, 1e-7f);
}

float3 ImportanceSampleGgx(float2 xi, float a, float3 N, out float pdf)
{
    float phi = 2.0f * kPi * xi.x;
    float cosTheta = sqrt(saturate((1.0f - xi.y) / max(1.0f + (a * a - 1.0f) * xi.y, 1e-6f)));
    float sinTheta = sqrt(max(0.0f, 1.0f - cosTheta * cosTheta));
    pdf = max(DGgx(cosTheta, a), 1e-6f);

    float3 H = float3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
    float3 up = abs(N.z) < 0.9999f ? float3(0.0f, 0.0f, 1.0f) : float3(1.0f, 0.0f, 0.0f);
    float3 tanx = normalize(cross(up, N));
    float3 tany = cross(N, tanx);
    return tanx * H.x + tany * H.y + N * H.z;
}

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= MipResolution || dtid.y >= MipResolution)
        return;

    float3 N;
    if (MipResolution <= 1u)
    {
        N = float3(0.0f, 0.0f, 1.0f);
    }
    else
    {
        float2 frontPlane = 2.0f * float2(dtid.xy) / float(MipResolution - 1u) - 1.0f;
        N = normalize(float3(frontPlane, 1.0f));
    }

    N.y = -N.y;
    N = normalize(mul(N, CubemapFaceOnb(FaceId)));

    float3 V = N;
    float a = max(RoughnessAlpha, 0.002f);
    uint numSamples = max(SampleCount, 16u);
    float texelSolidAngle = (4.0f * kPi) / max(6.0f * float(EnvProbeRes) * float(EnvProbeRes), 1.0f);

    float4 acc = float4(0.0f, 0.0f, 0.0f, 0.0f);

    [loop]
    for (uint i = 0u; i < numSamples; i++)
    {
        float2 xi = Hammersley2D(i, numSamples);
        float pdf;
        float3 H = ImportanceSampleGgx(xi, a, N, pdf);
        float3 L = 2.0f * dot(V, H) * H - V;
        float nl = saturate(dot(N, L));
        if (nl > 0.0f)
        {
            float sampleSolidAngle = 1.0f / max(pdf * float(numSamples), 1e-6f);
            float lod = (GlossBlend >= 0.999f) ? 0.0f : max(0.0f, 0.5f * log2(sampleSolidAngle / texelSolidAngle));
            float3 s = ProbeTex.SampleLevel(LinearWrapSampler, L, lod).rgb;
            // Guard against NaN/Inf from rogue HDR pixels in the probe source
            if (all(isfinite(s)))
            {
                // Wave 4C: finite magnitude clamp removes GlossBlend >= 0.999 mirror fireflies from pinpoint probe texels
                acc.rgb += min(s, 64.0f) * nl;
                acc.a += nl;
            }
        }
    }

    float3 result = (acc.a > 1e-5f) ? (acc.rgb / acc.a) : ProbeTex.SampleLevel(LinearWrapSampler, N, 0.0f).rgb;
    if (!all(isfinite(result)))
        result = float3(0.0f, 0.0f, 0.0f);
    else
        result = min(result, 64.0f);
    OutPrefilteredFace[uint3(dtid.xy, FaceId)] = float4(result, 1.0f);
}
