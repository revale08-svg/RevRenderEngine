// R16F reactive mask: moving-actor coverage, plus a real luma delta only when previous color is bound.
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

Texture2D<float4> CurrentColor : register(t110);
Texture2D<float4> PrevColor : register(t111);
Texture2D<float> DepthTex : register(t112);
StructuredBuffer<ActorGpu> Actors : register(t113);
RWTexture2D<float> MaskOut : register(u0);

float Luma(float3 rgb)
{
    return dot(rgb, float3(0.2126f, 0.7152f, 0.0722f));
}

bool InsideMoving(float3 P)
{
    uint n = min(ActorCount, 64u);
    [loop]
    for (uint i = 0; i < n; i++)
    {
        ActorGpu a = Actors[i];
        float3 motion = a.CurrCenter - a.PrevCenter;
        if (dot(motion, motion) <= 1e-8f)
            continue;
        float3 d = P - a.CurrCenter;
        float r = max(a.Radius, 0.05f);
        if (dot(d, d) <= r * r)
            return true;
    }
    return false;
}

float3 Reconstruct(float2 uv, float depth)
{
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
    float4 h = mul(float4(ndc, depth, 1.0f), CurrInvViewProj);
    return h.xyz / max(h.w, 1e-6f);
}

[numthreads(8, 8, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Size.x || id.y >= (uint)Size.y)
        return;
    int2 px = int2(id.xy);
    float mask = 0.0f;
    float3 cur = CurrentColor.Load(int3(px, 0)).rgb;
    if (HasPrevColor != 0)
    {
        float y = Luma(cur);
        float prevY = Luma(PrevColor.Load(int3(px, 0)).rgb);
        if (abs(y - prevY) >= LumaChange)
            mask = max(mask, 0.85f);
    }
    float depth = DepthTex.Load(int3(px, 0));
    if (ActorCount > 0 && depth > 1e-5f)
    {
        float2 uv = (float2(px) + 0.5f) * InvSize - JitterPx * InvInternalSize;
        float3 P = Reconstruct(uv, depth);
        if (InsideMoving(P))
            mask = 1.0f;
    }
    MaskOut[id.xy] = saturate(mask);
}
