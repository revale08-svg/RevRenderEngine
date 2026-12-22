// RevRenderEngine - Zero-Alloc 6-Face Compute Environment Probe Blend/Copy (cs_5_0)
// Replaces MyEnvProbeProcessing.Blend (which allocated new ISrvBindable[6/12] per mip and switched 6-MRT RTVs).
// Dispatches all 6 cubemap faces in a single Dispatch(ceil(W/8), ceil(H/8), 6) call per mip.

cbuffer EnvProbeBlendCB : register(b0)
{
    uint MipResolution;
    uint UseFactor;
    float Factor;
    float BlendStrength;

    uint MipLevel;
    uint FaceCount;
    float Pad0;
    float Pad1;
};

Texture2DArray<float4> SrcATex : register(t0);
Texture2DArray<float4> SrcBTex : register(t1);
Texture2DArray<float4> PrevDstTex : register(t2);

RWTexture2DArray<float4> OutDstMip : register(u0);

[numthreads(8, 8, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= MipResolution || dtid.y >= MipResolution || dtid.z >= FaceCount)
        return;

    int4 loadCoord = int4(int(dtid.x), int(dtid.y), int(dtid.z), int(MipLevel));
    float4 a = SrcATex.Load(loadCoord);

    float4 result;
    if (UseFactor != 0u)
    {
        float4 b = SrcBTex.Load(loadCoord);
        result = lerp(a, b, saturate(Factor));
    }
    else
    {
        float4 prev = PrevDstTex.Load(loadCoord);
        result = lerp(prev, a, saturate(BlendStrength));
    }

    OutDstMip[uint3(dtid.xy, dtid.z)] = result;
}
