using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Reserved RevRenderBus shader register slots and 16-byte-aligned GPU constant buffers
    /// shared across offline unit tests, WARP gates, and the live Pulsar plugin.
    /// Disjoint from HopelessWater/Waters (PS b12, b13, s12; PUL-66) and RevaleWeather (PS b8..b11, t65..t98, s9..s11).
    /// PS b7 intentionally shares an engine CB slot: unused by LightDir/LightPoint/LightSpot and the lighting resolver passes.
    /// </summary>
    public static class RenderEngineSlotMap
    {
        public const string BusOwner = "RevRenderEngine";

        public const int SlotLightExtCb = 7;        // PS b7  (LightDir.hlsl extension CB; lighting-scoped, unbound after MyLightsRendering.Render)
        public const int SlotBentNormalSrv = 99;    // PS t99 (R8G8B8A8_UNorm bent normal + confidence)
        public const int SlotPointClampSampler = 8; // PS s8  (Point clamp sampler)

        // Wave 4C
        public const int SlotCloudShadowSrv = 102;  // PS t102 (RevaleWeather/CloudShadowCascade; bus-owned transport slot, bound transiently by LightDir)
        public const int SlotRoomMaskSrv = 103;     // PS t103 (RevaleWeather/RoomMask borrow inside LightDir)
        public const int SlotStarBufferSrv = 103;   // VS t103 (Starfield StructuredBuffer<StarGpu>; never concurrent with the LightDir borrow)
        public const int SlotStarDepthSrv = 104;    // PS t104 (Starfield opaque depth copy; Keen's TransmittanceLut is NOT sampled: its parameterisation needs per-planet constants)
        public const int SlotEyeExposureSrv = 105;  // VS t105 (prev-frame MyEyeAdaptation.GetExposure(), 1x1 R32G32_Float)
        public const int SlotStarfieldCb = 7;       // VS/PS b7 (scoped Starfield CB; never concurrent with the lighting-scoped LightExt CB)
        public const int SlotTaauVelocity = 107; // Raw compute bindings above Keen's SRV cache.
        public const int SlotTaauReactive = 108;
    }

    /// <summary>b0 for DepthPyramid.hlsl (32 bytes = 2 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DepthPyramidCbData
    {
        public uint FullWidth;
        public uint FullHeight;
        public float Proj33;
        public float Proj43;

        public float SkyLinearDepth;
        public float MaxLinearDepth;
        public float Pad0;
        public float Pad1;
    }

    /// <summary>b0 for XeGtao.hlsl (80 bytes = 5 float4s, includes TAAU M31/M32 projection offsets).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct XeGtaoCbData
    {
        public uint Width;
        public uint Height;
        public float InvWidth;
        public float InvHeight;

        public float InvProj11;
        public float InvProj22;
        public float EffectRadius;
        public float FalloffRange;

        public float Strength;
        public float ThinOccluderComp;
        public float SampleDistributionPower;
        public float SkyLinearDepth;

        public uint SliceCount;
        public uint StepsPerSlice;
        public float RadiusPixelsCap;
        public float DebugMode;

        public float Proj31;
        public float Proj32;
        public float Pad0;
        public float Pad1;
    }

    /// <summary>b0 for XeGtaoDenoise.hlsl (32 bytes = 2 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct XeGtaoDenoiseCbData
    {
        public uint Width;
        public uint Height;
        public float InvWidth;
        public float InvHeight;

        public float DepthEdgeSensitivity;
        public float NormalEdgePower;
        public float SkyLinearDepth;
        public float DebugMode;
    }

    /// <summary>
    /// PS b7 for BentNormalLightDir.hlsli / RoomIsolatedLightPoint.hlsli (256 bytes = 16 float4s).
    /// Zeroed struct disables cloud, room and eclipse; planet lighting additionally needs its identity parameters.
    /// PlanetLightingCore.PackIntoLightCb sets the identity even when the feature is disabled.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LightExtCbData
    {
        // [0] float4 BentParams
        public float BentNormalStrength;
        public float SpecOcclusionStrength;
        public float MultiBounceStrength;
        public float DebugMode;

        // [1..6] RevaleWeather CloudShadowCascadeMath layout (24 floats), one-to-one.
        public Vector4 CSNear;      // (originRelXY, 2400, 37.5)
        public Vector4 CSFar;       // (originRelXY, 24000, 375)
        public Vector4 CSSun;       // (sunDir.xyz, rBase)
        public Vector4 CSBasisE1;   // (e1.xyz, enableFlag)
        public Vector4 CSBasisE2;   // (e2.xyz, horizonFade)
        public Vector4 CSPlanetCtr; // (planetCenterCamRel.xyz, camAltAboveBase)

        // [7] float4 HangarParams
        public float RoomGridCount;
        public float HangarSpecFloor;
        public float CloudShadowStrength;
        public float RoomLightIsolationEnabled; // 0 = disabled, 1 = enabled

        // [8] x = occluderCount (0..4), y = sunAngularRadiusRad, z = eclipseStrength (0..1), w = 0
        public Vector4 EclipseParams;

        // [9..12] xyz = occluder center camera-relative (m), w = average radius (m)
        public Vector4 EclipseSphere0;
        public Vector4 EclipseSphere1;
        public Vector4 EclipseSphere2;
        public Vector4 EclipseSphere3;

        // [13] per-occluder atmoRatio = max(0, atmoRadius / avgRadius - 1); 0 for airless bodies
        public Vector4 EclipseAtmo;
        public Vector4 PlanetLightSphere;
        public Vector4 PlanetLightParams;
    }

    /// <summary>Route 4C: one tiled spotlight (144 bytes = 9 float4s). StructuredBuffer element.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SpotLightGpu
    {
        public Vector4 PosRange;      // xyz camera-relative position, w range
        public Vector4 DirAperture;   // xyz unit direction, w apertureCos
        public Vector4 ColorFalloff;  // rgb color, w fallOff
        public Vector4 Params;        // x glossFactor, y diffuseFactor, z innerCos (_pad2), w emitterRadius (_pad3)
        public Vector4 Flags;         // x roomId, y hasCookie, z unused, w unused
        public Matrix ShadowMatT;     // transposed worldAt0-to-cookie projection matrix
    }

    /// <summary>Route 4C: PrepareSpotLights.hlsl b0 (160 bytes = 10 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PrepareSpotLightsCbData
    {
        public Matrix ViewAt0T;
        public Matrix InvProjT;
        public uint ScreenWidth, ScreenHeight, TilesX, TilesY;
        public uint SpotCount, MaxSpotsPerTile;
        public float NearPlane, SkyLinearDepth;
    }

    /// <summary>Route 4C: LightSpotTiled.hlsl b0 (112 bytes = 7 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LightSpotTiledCbData
    {
        public Matrix InvViewProjT;
        public uint ScreenWidth, ScreenHeight, TilesX, TilesY;
        public uint MaxSpotsPerTile, RoomGridCount;
        public float RoomLightEnabled, AoSpotLight;
        public Vector4 EyeOffsetInWorld; // xyz = eye_offset_in_world, w = hasCookieTex (0 or 1)
    }

    /// <summary>
    /// b7 (scoped VS+PS) for Starfield.hlsl (208 bytes = 13 float4s). Matrices uploaded transposed (row-vector mul(v, m)).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StarfieldCbData
    {
        public Matrix CubeToClipT;   // transpose(ViewAt0 * ProjectionForSkybox) (jittered); no skybox rotation
        public Matrix CubeToWorldT;  // transpose(R_skybox) (rotation only); HLSL reads it as R, so mul(v, m) = v * R

        public float InternalWidth;
        public float InternalHeight;
        public float InvInternalWidth;
        public float InvInternalHeight;

        public float SunElevRad;     // NightSkyState.sunElevRad
        public float AtmoStrength;   // 0 = deep space (no extinction, no twilight limit), 1 = full atmosphere
        public float DensityFactor;  // exp(-h / H) at the camera (1 at the surface)
        public float HasExposure;    // 1 when t105 holds a valid prev-frame exposure

        public float PlanetUpX;
        public float PlanetUpY;
        public float PlanetUpZ;
        public float StarGain;       // linear radiance per unit flux (magnitude 0)

        public float PeakCap;        // StarfieldPass.ComputePeakCap(BloomLumaThreshold) before the 1 / exp2(G_prev) division
        public float SigmaFloorPx;   // 0.55 internal px
        public float SigmaPhysPx;    // physical PSF sigma in internal px (the floor normally wins)
        public float StarCount;

        public float TimeSeconds;    // elapsed game time wrapped to [0, 86400)
        public float WeatherClear;   // RevaleWeather.SkyState/1 clear fraction, or 1 when unavailable/stale
        public float LeonidIntensity; // 0..1 Leonid storm intensity, 0 when inactive
        public float LeonidSeed;      // radiant azimuth in radians [0, 2*PI)
    }

    /// <summary>b0 for SkyboxBakeCS.hlsl (80 bytes = 5 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SkyboxBakeCbData
    {
        public uint Resolution;
        public uint FaceId;
        public uint Indirect;        // 1 = coarse smeared probe variant (no pinpoint flux)
        public uint DitherSeed;

        public float PoleX, PoleY, PoleZ, CoreLuma;
        public float CenterX, CenterY, CenterZ, DiskLuma;
        public float AntiX, AntiY, AntiZ, FloorLuma;
        public float EclipticX, EclipticY, EclipticZ, NebulaLuma;
    }

    /// <summary>b0 for Cmaa2Edges/Candidates/Apply/Present (32 bytes = 2 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Cmaa2CbData
    {
        public uint Width;
        public uint Height;
        public float InvWidth;
        public float InvHeight;

        public float EdgeThreshold;
        public float LocalContrastAdapt;
        public uint MaxSearchSteps;
        public float DebugMode;
    }

    /// <summary>b0 for EnvProbePrefilterCS.hlsl (32 bytes = 2 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EnvProbePrefilterCbData
    {
        public uint SampleCount;
        public uint EnvProbeRes;
        public uint MipResolution;
        public uint FaceId;

        public float GlossBlend;
        public float RoughnessAlpha;
        public float Pad0;
        public float Pad1;
    }

    /// <summary>b0 for EnvProbeBlendCS.hlsl (32 bytes = 2 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EnvProbeBlendCbData
    {
        public uint MipResolution;
        public uint UseFactor;
        public float Factor;
        public float BlendStrength;

        public uint MipLevel;
        public uint FaceCount;
        public float Pad0;
        public float Pad1;
    }

    /// <summary>
    /// b0 for ShadowGatherSscs.hlsl (240 bytes = 15 float4s; Route 4B 8-tap IGN PCF + 6-step SSCS).
    /// Matrices are uploaded transposed (Matrix.Transpose) to match Keen Frame.hlsli / HLSL mul(v, m) convention.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ShadowGatherSscsCbData
    {
        public Matrix InvViewAt0T;
        public Matrix ViewAt0T;

        public uint Width;
        public uint Height;
        public float InvWidth;
        public float InvHeight;

        public float Proj11;
        public float Proj22;
        public float InvProj11;
        public float InvProj22;

        public float Proj31;
        public float Proj32;
        public float Proj33;
        public float Proj43;

        public float SunDirWorldX;
        public float SunDirWorldY;
        public float SunDirWorldZ;
        public float SscsMaxDistance;

        public float SunDirViewX;
        public float SunDirViewY;
        public float SunDirViewZ;
        public float SscsRayLength;

        public float SscsThickness;
        public float SkyLinearDepth;
        public uint SscsSteps;
        public uint FrameIndex;

        public float EnableSscsFlag;
        public float DebugMode;
        public float Pad0;
        public float Pad1;
    }

    /// <summary>
    /// b1 for TaauResolve.hlsl (304 bytes = 19 float4s: 2 matrices + 5 scalar rows + 5 character float4s + the velocity/reactive tail at offset 288).
    /// Matrices are uploaded transposed (Matrix.Transpose) to match HLSL mul(v, m) convention.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TaauResolveCbData
    {
        public Matrix CurrInvViewProjAt0UnjitT;
        public Matrix PrevViewProjAt0UnjitT;

        public float CameraDeltaX;
        public float CameraDeltaY;
        public float CameraDeltaZ;
        public float ResetHistory;

        public uint InternalWidth;
        public uint InternalHeight;
        public uint NativeWidth;
        public uint NativeHeight;

        public float InvInternalWidth;
        public float InvInternalHeight;
        public float InvNativeWidth;
        public float InvNativeHeight;

        public float JitterPxX;
        public float JitterPxY;
        public float Proj33;
        public float Proj43;

        public float SkyLinearDepth;
        public float HasOpaqueDepthRef;
        public float InputIsLinear;
        public float DebugMode;
        public Vector4 CurCharBaseRadius;
        public Vector4 CurCharAxisHeight;
        public Vector4 PrevCharBaseRadius;
        public Vector4 PrevCharAxisHeight;
        public Vector4 CharMoveDelta;
        public float HasVelocityBuffer;
        public float HasReactiveMask;
        public float VelocityDirection;
        public float Pad0;
    }

    /// <summary>b0 for TaauRcasPresent.hlsl (32 bytes = 2 float4s; AMD RCAS sharpening + format-safe present).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TaauRcasCbData
    {
        public uint NativeWidth;
        public uint NativeHeight;
        public float InvNativeWidth;
        public float InvNativeHeight;

        public float Sharpness;
        public float EncodeSrgb;
        public float DebugMode;
        public float Pad0;
    }

    /// <summary>b0 for SsgiEmissivePrep.hlsl (32 bytes = 2 float4s; half-res emissive downsample).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SsgiEmissivePrepCbData
    {
        public uint FullWidth;
        public uint FullHeight;
        public uint HalfWidth;
        public uint HalfHeight;

        public float BloomEmissiveness;
        public float FireflyClampLuma;
        public float SkyLinearDepth;
        public float Pad0;
    }

    /// <summary>b0 for SsgiSsilvb.hlsl (96 bytes = 6 float4s; 32-bit SSILVB visibility).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SsgiSsilvbCbData
    {
        public uint FullWidth;
        public uint FullHeight;
        public uint HalfWidth;
        public uint HalfHeight;

        public float InvFullWidth;
        public float InvFullHeight;
        public float InvHalfWidth;
        public float InvHalfHeight;

        public float InvProj11;
        public float InvProj22;
        public float Proj31;
        public float Proj32;

        public float EffectRadius;
        public float ThicknessMeters;
        public float RadiusPixelsCap;
        public float SkyLinearDepth;

        public uint SliceCount;
        public uint StepsPerSlice;
        public uint FrameIndex;
        public float Intensity;

        public float FireflyClampLuma;
        public float FalloffPower;
        public float Pad0;
        public float Pad1;
    }

    /// <summary>b0 for OpaqueHiZSsr.hlsl (176 bytes = 11 float4s; half-res opaque Hi-Z SSR).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OpaqueSsrCbData
    {
        public Matrix InvViewAt0T;

        public uint FullWidth;
        public uint FullHeight;
        public uint HalfWidth;
        public uint HalfHeight;

        public float InvFullWidth;
        public float InvFullHeight;
        public float InvHalfWidth;
        public float InvHalfHeight;

        public float Proj11;
        public float Proj22;
        public float InvProj11;
        public float InvProj22;

        public float Proj31;
        public float Proj32;
        public float SkyLinearDepth;
        public float MaxDistance;

        public float GlossThreshold;
        public float ThicknessBase;
        public float BorderFade;
        public float FireflyClampLuma;

        public uint MaxSteps;
        public uint BinarySteps;
        public uint FrameIndex;
        public float RoomGridCount;

        public float IndoorLeakMaxDist;
        public float Intensity;
        public float Pad0;
        public float Pad1;
    }

    /// <summary>b0 for IndirectDenoiseComposite.hlsl (80 bytes = 5 float4s; SSGI+SSR bilateral denoise and composite).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IndirectCompositeCbData
    {
        public uint FullWidth;
        public uint FullHeight;
        public uint HalfWidth;
        public uint HalfHeight;

        public float InvFullWidth;
        public float InvFullHeight;
        public float InvHalfWidth;
        public float InvHalfHeight;

        public float InvProj11;
        public float InvProj22;
        public float Proj31;
        public float Proj32;

        public float SsgiWeight;
        public float SsrWeight;
        public float SkyLinearDepth;
        public float DebugMode;

        public float SsrGlossThreshold;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }
}
