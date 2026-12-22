// RevRenderEngine - Guarded Additive Orbital Atmosphere Polish (PS b7, stage-scoped BeforeAtmosphere..AfterAtmosphere)
// Calms Keen's additive orbital nadir blue wash while preserving ground skies (bit-identical inside atmosphere)
// and crisp glowing limb rims from orbit. Live-toggleable via RevOrbitalAtmoParams.x (0 = exact vanilla pass-through).
cbuffer RevOrbitalAtmoCB : register(b7)
{
    float4 RevOrbitalAtmoParams; // x = enabled (0/1), yzw = reserved
};

float3 RevApplyOrbitalAtmospherePolish(
    float3 rgb,
    float3 planetCtr,
    float radiusAtmo,
    float radiusGround,
    float planetScale,
    float3 pos,
    float3 viewV,
    float3 lightVec,
    bool isForeground)
{
    if (RevOrbitalAtmoParams.x <= 0.5f)
        return rgb;

    float revCamDist = length(planetCtr);
    float revOrbitStart = max(radiusAtmo, radiusGround * 1.05f);
    float revOrbitW = smoothstep(revOrbitStart, revOrbitStart * 1.50f, revCamDist);
    if (revOrbitW <= 0.001f)
        return rgb;

    if (isForeground)
    {
        // AtmosphereCommon uses the camera as origin: rayEnd = position / PlanetScaleFactor.
        float3 revSurfRel = pos / max(planetScale, 1e-5f) - planetCtr;
        float revSurfLen = length(revSurfRel);
        if (revSurfLen > 1e-4f)
        {
            float3 revSurfUp = revSurfRel / revSurfLen;
            float revMuView = saturate(dot(revSurfUp, normalize(viewV)));
            float revMuSun = saturate(dot(revSurfUp, -normalize(lightVec)));
            float revDiscCenter = pow(revMuView, 0.75f);
            float revSunFace = smoothstep(-0.05f, 0.45f, revMuSun);
            float revDiscScale = lerp(0.80f, 0.28f, revDiscCenter * (0.55f + 0.45f * revSunFace));
            rgb *= lerp(1.0f, revDiscScale, revOrbitW);
        }
    }

    rgb = rgb / (1.0f + max(rgb, float3(0.0f, 0.0f, 0.0f)) * (0.14f * revOrbitW));
    return rgb;
}
