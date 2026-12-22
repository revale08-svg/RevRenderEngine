// Native standalone object/bone velocity. Pixel-space, current-to-previous.
// Pixels that are not on a moving actor write Sentinel so TaauResolve keeps analytic camera+capsule reprojection.
cbuffer NativeTemporalCb : register(b2)
{
    float4x4 CurrInvViewProj;
    float4x4 PrevViewProj;
    float2 InvSize;
    float2 Size;
    uint ActorCount;
    float Sentinel;
    float EmissiveLuma;
    float LumaChange;
    float DepthEdge;
    uint HasPrevColor;
    float2 JitterPx;
    float2 InvInternalSize;
    float2 Pad;
};

struct ActorGpu
{
    float3 PrevCenter;
    float Radius;
    float3 CurrCenter;
    float Kind;
};

StructuredBuffer<ActorGpu> Actors : register(t110);
Texture2D<float> DepthTex : register(t111);
RWTexture2D<float2> VelocityOut : register(u0);

float3 Reconstruct(float2 uv, float depth)
{
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
    float4 h = mul(float4(ndc, depth, 1.0f), CurrInvViewProj);
    return h.xyz / max(h.w, 1e-6f);
}

float2 ProjectPrev(float3 prevP)
{
    float4 clip = mul(float4(prevP, 1.0f), PrevViewProj);
    float invW = 1.0f / max(clip.w, 1e-6f);
    return float2(clip.x * invW * 0.5f + 0.5f, 0.5f - clip.y * invW * 0.5f);
}

[numthreads(8, 8, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Size.x || id.y >= (uint)Size.y)
        return;
    float2 jitterUv = JitterPx * InvInternalSize;
    float2 uv = (float2(id.xy) + 0.5f) * InvSize - jitterUv;
    float depth = DepthTex.Load(int3(id.xy, 0));
    float2 mv = float2(Sentinel, Sentinel);
    if (depth > 1e-5f && ActorCount > 0)
    {
        float3 P = Reconstruct(uv, depth);
        float bestR = 1e9f;
        int best = -1;
        uint n = min(ActorCount, 64u);
        [loop]
        for (uint i = 0; i < n; i++)
        {
            ActorGpu a = Actors[i];
            float3 d = P - a.CurrCenter;
            float r = max(a.Radius, 0.05f);
            if (dot(d, d) <= r * r && r < bestR)
            {
                bestR = r;
                best = (int)i;
            }
        }
        if (best >= 0)
        {
            ActorGpu a = Actors[best];
            float3 motion = a.CurrCenter - a.PrevCenter;
            if (dot(motion, motion) > 1e-8f)
            {
                float3 prevP = a.PrevCenter + (P - a.CurrCenter);
                float2 prevUv = ProjectPrev(prevP);
                float2 delta = (prevUv - uv) * Size;
                if (delta.x == delta.x && delta.y == delta.y && all(abs(delta) <= Size))
                    mv = delta;
            }
        }
    }
    VelocityOut[id.xy] = mv;
}
