// RevRenderEngine - CMAA2 Pass 4: Format-Safe Fullscreen Copy to SE Destination RTV (vs_5_0 / ps_5_0)
// Bridges FL11.0-safe R8G8B8A8_UNorm UAV output cleanly into Keen's MyFXAA destination RTV (B8G8R8A8 or R8G8B8A8).

Texture2D<float4> Cmaa2ColorTex : register(t0);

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
    float3 rgb = Cmaa2ColorTex.Load(int3(uint2(input.Pos.xy), 0)).rgb;
    return float4(rgb, 1.0f);
}
