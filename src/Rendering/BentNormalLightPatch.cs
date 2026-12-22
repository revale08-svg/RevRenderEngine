using System;
using System.IO;
using System.Text;
using System.Threading;
using RevRenderBus;
using SharpDX.Direct3D11;
using VRageMath;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Non-destructive RevRenderBus shader patch for GameContent/Shaders/Lighting/LightDir.hlsl (order 40).
    /// Upgrades AmbientDiffuse with octahedral view-space Bent Normals, Jimenez multi-bounce colored AO and Lagarde/Jimenez
    /// specular micro-occlusion, and (Wave 4C) multiplies ONLY the direct sun by the dual-cascade cloud shadow (PS t102) and
    /// ONLY AmbientSpecular by the hangar outdoor-sky attenuation (PS t103 RoomMask). Bit-identical vanilla pass-through when disabled.
    /// </summary>
    public static class BentNormalLightPatch
    {
        public const string PatchId = "RevRenderEngine.BentNormalLightDir";
        [ThreadStatic] static bool _boundOnThisThread;
        public const string Marker = "REV_RENDER_ENGINE_BENT_NORMAL_PATCH";
        const string TargetAmbientDiffuse = "shaded += AmbientDiffuse(input.albedo, input.N, ambientFarFactor) * frame_.Light.ambientDiffuseFactor * indirectAO;";
        const string TargetAmbientSpecular = "shaded += AmbientSpecular(input.f0, input.gloss, input.N, input.V, ambientFarFactor) * frame_.Light.ambientSpecularFactor * indirectAO;";
        const string TargetMainSun = "shaded += MainDirectionalLight(input) * shadow * lightAO;";
        const string TargetSunDisc = "GetSunColor(-frame_.Light.directionalLightVec, input.V, frame_.Light.SunDiscColor * frame_.Light.directionalLightColor * frame_.Light.SunDiscIntensity, frame_.Light.SunDiscInnerDot, frame_.Light.SunDiscOuterDot)";

        static readonly CloudShadowCameraTracker Tracker = new CloudShadowCameraTracker();
        static long _cloudBinds;
        static long _roomBinds;
        static volatile string _cloudStatus = "idle";

        public static long CloudBinds { get { return Interlocked.Read(ref _cloudBinds); } }
        public static long RoomBinds { get { return Interlocked.Read(ref _roomBinds); } }
        public static string CloudStatus { get { return _cloudStatus; } }

        /// <summary>
        /// Pure string transform verified offline in unit &amp; WARP shader gates.
        /// Returns null if already patched or if anchor lines are not found (safe fallback to vanilla).
        /// </summary>
        public static string PatchLightDirSource(string source, string hlsliCode)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(hlsliCode))
                return null;
            if (source.IndexOf(Marker, StringComparison.Ordinal) >= 0)
                return null;

            int diffIdx = source.IndexOf(TargetAmbientDiffuse, StringComparison.Ordinal);
            int specIdx = source.IndexOf(TargetAmbientSpecular, StringComparison.Ordinal);
            if (diffIdx < 0 || specIdx < 0)
                return null;
            int blockEnd = specIdx + TargetAmbientSpecular.Length;
            int sunIdx = source.IndexOf(TargetMainSun, blockEnd, StringComparison.Ordinal);
            if (sunIdx < 0)
                return null;

            string anchorInclude = "Texture2D<float> ShadowsMainView";
            int incIdx = source.IndexOf(anchorInclude, StringComparison.Ordinal);
            if (incIdx < 0)
                return null;

            var sb = new StringBuilder(source.Length + hlsliCode.Length + 2048);
            sb.Append(source, 0, incIdx);
            sb.AppendLine("// " + Marker);
            sb.AppendLine(hlsliCode);
            sb.AppendLine();
            sb.Append(source, incIdx, diffIdx - incIdx);

            // Replace both ambient lines cleanly (preserving exact vanilla expressions when disabled)
            sb.AppendLine("        float3 revDiffNormalW = input.N;");
            sb.AppendLine("        float3 revDiffAoRgb = float3(indirectAO, indirectAO, indirectAO);");
            sb.AppendLine("        float revSpecAo = indirectAO;");
            sb.AppendLine("        RevComputeBentAmbientTerms(vertex.position.xy, input.N, input.V, input.albedo, input.gloss, indirectAO, revDiffNormalW, revDiffAoRgb, revSpecAo);");
            sb.AppendLine("        float3 revPosCamRel = input.position - get_camera_position();");
            sb.AppendLine("        float revRoomMask = RevSampleRoomMask(revPosCamRel, input.N, 0.35f);");
            sb.AppendLine("        float revIndoorAtten = lerp(1.0f, RevHangarParams.y, revRoomMask);");
            sb.AppendLine("        float revCloudT = lerp(RevSampleCloudShadowDual(revPosCamRel), 1.0f, revRoomMask);");
            sb.AppendLine("        float revNightW, revAmbScale, revCoolMix, revOrbitSunScale;");
            sb.AppendLine("        RevComputePlanetLightingMod(revPosCamRel, input.depth, revRoomMask, -frame_.Light.directionalLightVec, revNightW, revAmbScale, revCoolMix, revOrbitSunScale);");
            sb.AppendLine("        shaded += (RevApplyPlanetNightTint(AmbientDiffuse(input.albedo, revDiffNormalW, ambientFarFactor), revAmbScale, revCoolMix) + RevComputeDaySkyBounce(revPosCamRel, revDiffNormalW, -frame_.Light.directionalLightVec, input.albedo, revRoomMask)) * frame_.Light.ambientDiffuseFactor * revDiffAoRgb;");
            sb.AppendLine("        shaded += RevApplyPlanetNightTint(AmbientSpecular(input.f0, input.gloss, input.N, input.V, ambientFarFactor), revAmbScale, revCoolMix) * frame_.Light.ambientSpecularFactor * revSpecAo * revIndoorAtten;");
            sb.AppendLine("        if (RevLightDebugMode > 0.5f && RevLightDebugMode < 1.5f) { output = float3(input.ao, input.ao, input.ao); return; }");
            sb.AppendLine("        if (RevLightDebugMode > 1.5f && RevLightDebugMode < 2.5f) { output = saturate(revDiffNormalW * 0.5f + 0.5f); return; }");
            sb.AppendLine("        if (RevLightDebugMode > 3.5f && RevLightDebugMode < 4.5f) { float dv = saturate(1.0f - input.depth / 80.0f); output = float3(dv, dv, dv); return; }");

            sb.Append(source, blockEnd, sunIdx - blockEnd);
            // Direct sun ONLY: ambient, emissive, point/spot lights and interiors are never touched.
            sb.Append("shaded += MainDirectionalLight(input) * shadow * lightAO * revCloudT * revOrbitSunScale * RevEvalPlanetaryEclipse(revPosCamRel, -frame_.Light.directionalLightVec);");
            int tailStart = sunIdx + TargetMainSun.Length;
            // Sun disc (sky branch): optional anchor; vanilla stays untouched when it is absent.
            int discIdx = source.IndexOf(TargetSunDisc, tailStart, StringComparison.Ordinal);
            if (discIdx >= 0)
            {
                sb.Append(source, tailStart, discIdx - tailStart);
                sb.Append(TargetSunDisc);
                sb.Append(" * RevEvalEclipseSky(input.V, -frame_.Light.directionalLightVec)");
                tailStart = discIdx + TargetSunDisc.Length;
            }
            sb.Append(source, tailStart, source.Length - tailStart);
            return sb.ToString();
        }

        public static bool Register(string shaderDir, Action<string> log)
        {
            string hlsliPath = Path.Combine(shaderDir, "BentNormalLightDir.hlsli");
            if (!File.Exists(hlsliPath))
            {
                if (log != null) log("BentNormalLightPatch skipped: missing " + hlsliPath);
                return false;
            }

            string hlsliBody = File.ReadAllText(hlsliPath, Encoding.UTF8);
            if (RenderBus.RegisterGuardedShaderPatch(PatchId, RenderEngineSlotMap.BusOwner, 40,
                ShaderStageFilter.Pixel, "Lighting/LightDir.hlsl",
                (rel, src) => PatchLightDirSource(src, hlsliBody),
                "7e3ad29428e124f4e9d615ce77e9137bcee5825ea880fabd39ad1a3b9c1de6c0"))
                return true;
            RenderBus.RegisterShaderPatch(
                id: PatchId,
                owner: RenderEngineSlotMap.BusOwner,
                order: 40,
                stages: ShaderStageFilter.Pixel,
                targetRelPath: "Lighting/LightDir.hlsl",
                transform: (rel, src) => PatchLightDirSource(src, hlsliBody));
            return true;
        }

        /// <summary>
        /// Bound on RenderStage.BeforeLighting (order 90, after RevaleWeather Coating 10 &amp; Spotlights 20).
        /// </summary>
        public static void BindBeforeLighting(StageContext sc, SharedRenderResources res, RenderEngineConfig cfg, bool aoHealthy)
        {
            DxDeviceContext ctx = sc.DeviceContext;
            if (ctx == null || res == null || !res.ShadersReady || cfg == null)
                return;

            bool active = cfg.Enabled && cfg.EnableAo && cfg.EnableBentNormals && aoHealthy && res.HasValidBentNormalsThisFrame && !sc.Msaa;
            bool debugActive = cfg.Enabled && cfg.EnableAo && aoHealthy && !sc.Msaa &&
                (cfg.DebugMode == EngineDebugOverlayMode.Ao || cfg.DebugMode == EngineDebugOverlayMode.BentNormal || cfg.DebugMode == EngineDebugOverlayMode.DepthMip);

            var cb = new LightExtCbData
            {
                BentNormalStrength = active ? cfg.BentNormalStrength : 0.0f,
                SpecOcclusionStrength = active ? cfg.SpecOcclusionStrength : 0.0f,
                MultiBounceStrength = active ? cfg.MultiBounceStrength : 0.0f,
                DebugMode = debugActive ? (float)cfg.DebugMode : 0.0f,
                HangarSpecFloor = (cfg.Enabled && cfg.EnableHangarSpecKill) ? cfg.HangarSpecFloor : 1.0f,
                RoomLightIsolationEnabled = (cfg.Enabled && cfg.EnableRoomLightIsolation) ? 1.0f : 0.0f,
            };
            PackEclipseAndPlanetLighting(cfg, ref cb);
            _boundOnThisThread = true;

            ShaderResourceView cloudSrv = null;
            ShaderResourceView roomSrv = null;
            try
            {
                AcquireWave4(ctx, cfg, ref cb, out cloudSrv, out roomSrv);
            }
            catch (Exception)
            {
                CloudShadowRebaseCore.Clear(ref cb);
                cb.RoomGridCount = 0.0f;
                cloudSrv = null;
                roomSrv = null;
                _cloudStatus = "fault";
            }

            SharedRenderResources.UploadDynamicCb(ctx, res.LightExtCb, ref cb);
            ShaderResourceView bentSrv = active ? res.GetDenoisedBentSrv() : null;
            ctx.PixelShader.SetConstantBuffer(RenderEngineSlotMap.SlotLightExtCb, res.LightExtCb);
            ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotBentNormalSrv, bentSrv ?? res.FallbackBentSrv);
            ctx.PixelShader.SetSampler(RenderEngineSlotMap.SlotPointClampSampler, res.PointClampSampler);
            ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotCloudShadowSrv, cloudSrv);
            ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotRoomMaskSrv, roomSrv);
        }

        [ThreadStatic] static System.Collections.Generic.List<PlanetSphereInput> _planetScratch;
        [ThreadStatic] static EclipseOccluder[] _occluderScratch;

        /// <summary>
        /// BT-1B: selects up to 4 sun-aligned occluders from the immutable game-thread planet snapshot, packs them camera-relative (double
        /// subtraction) into b7 and publishes / revokes "RevRenderEngine/EclipseState". Fail-open: any fault leaves the eclipse fields zeroed.
        /// </summary>
        static void PackEclipseAndPlanetLighting(RenderEngineConfig cfg, ref LightExtCbData cb)
        {
            int count = 0;
            PlanetLightingCore.PackIntoLightCb(null, Vector3D.Zero, cfg, ref cb);
            try
            {
                if (cfg.Enabled && (cfg.EnablePlanetaryEclipses || cfg.EnablePlanetLightingRealism) && Wave4Render11.CameraPosition != null)
                {
                    var planets = _planetScratch ?? (_planetScratch = new System.Collections.Generic.List<PlanetSphereInput>(48));
                    if (EclipseAndRoomLightHooks.CopySnapshot(planets) > 0)
                    {
                        Vector3D cam = Wave4Render11.CameraPosition();
                        PlanetLightingCore.PackIntoLightCb(planets, cam, cfg, ref cb);
                        if (cfg.EnablePlanetaryEclipses && Wave4Render11.SunLightDirection != null)
                        {
                            var occ = _occluderScratch ?? (_occluderScratch = new EclipseOccluder[EclipseStateCore.MaxOccluders]);
                            Vector3 fromSun = Wave4Render11.SunLightDirection();
                            var toSun = new Vector3D(-fromSun.X, -fromSun.Y, -fromSun.Z);
                            count = EclipseStateCore.SelectOccluders(planets, cam, toSun, occ);
                            if (count > 0)
                            {
                                EclipseStateCore.PackIntoLightCb(occ, count, cam, EclipseStateCore.DefaultSunAngularRadiusRad, 1.0f, ref cb);
                                EclipseEvalResult res = EclipseStateCore.EvaluateAtPoint(occ, count, cam, toSun, EclipseStateCore.DefaultSunAngularRadiusRad);
                                SharedBusPublisher.PublishEclipseState(ref res);
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                count = 0;
                cb.EclipseParams = Vector4.Zero;
                PlanetLightingCore.PackIntoLightCb(null, Vector3D.Zero, cfg, ref cb);
            }
            if (count <= 0)
                SharedBusPublisher.RevokeEclipseState();
        }

        /// <summary>
        /// Wave 4C bus acquisition: lagged CloudShadowCascade (rebased in double precision to this frame's camera) and same-frame RoomMask.
        /// Also publishes / revokes "RevRenderEngine/RoomMaskDemand" once per frame.
        /// </summary>
        static void AcquireWave4(DxDeviceContext ctx, RenderEngineConfig cfg, ref LightExtCbData cb, out ShaderResourceView cloudSrv, out ShaderResourceView roomSrv)
        {
            cloudSrv = null;
            roomSrv = null;

            bool needRoomMaskDemand = cfg.Enabled && (cfg.EnableCloudShadows || cfg.EnableHangarSpecKill || cfg.EnableSsr || cfg.EnableRoomLightIsolation);
            bool needLightDirRoomMask = cfg.Enabled && (cfg.EnableCloudShadows || cfg.EnableHangarSpecKill || cfg.EnableRoomLightIsolation);
            if (needRoomMaskDemand && RenderEngineHooks.SessionLoaded) SharedBusPublisher.PublishRoomMaskDemand();
            else SharedBusPublisher.RevokeRoomMaskDemand();

            if (!RenderBus.SupportsSharedResources)
            {
                _cloudStatus = "no-bus";
                return;
            }

            long cur = RenderBus.CurrentFrameGen;
            var device = RenderEngineHooks.GetDevice();
            IntPtr devicePtr = device != null ? device.NativePointer : IntPtr.Zero;

            if (Wave4Render11.CameraPosition != null)
                Tracker.Observe(cur, Wave4Render11.CameraPosition());

            if (cfg.Enabled && cfg.EnableCloudShadows && devicePtr != IntPtr.Zero)
            {
                object[] bag = RenderBus.TryAcquireSharedResource(SharedResourceKeys.CloudShadowCascade, Math.Max(0L, cur - 1L));
                var srv = bag == null ? null : bag[SharedResourceBag.IdxSrvObject] as ShaderResourceView;
                var meta = bag == null ? null : bag[SharedResourceBag.IdxMetadata] as float[];
                Vector3D dCam;
                if (bag != null && srv != null && !srv.IsDisposed && srv.NativePointer != IntPtr.Zero
                    && (IntPtr)bag[SharedResourceBag.IdxDevicePtr] == devicePtr
                    && meta != null && meta.Length >= CloudShadowRebaseCore.MetaFloatCount
                    && Tracker.TryGetDelta((long)bag[SharedResourceBag.IdxFrameGen], out dCam)
                    && CloudShadowRebaseCore.FillFromMeta(meta, ref cb))
                {
                    if ((long)bag[SharedResourceBag.IdxFrameGen] < cur)
                        CloudShadowRebaseCore.Rebase(ref cb, dCam);
                    cb.CloudShadowStrength = 1.0f;
                    cloudSrv = srv;
                    Interlocked.Increment(ref _cloudBinds);
                    _cloudStatus = "bound";
                }
                else
                {
                    CloudShadowRebaseCore.Clear(ref cb);
                    _cloudStatus = bag == null ? "no-producer" : "stale";
                }
            }
            else
            {
                _cloudStatus = "off";
            }

            if (needLightDirRoomMask && devicePtr != IntPtr.Zero)
            {
                object[] bag = RenderBus.TryAcquireSharedResource(SharedResourceKeys.RoomMask, cur);
                var srv = bag == null ? null : bag[SharedResourceBag.IdxSrvObject] as ShaderResourceView;
                var meta = bag == null ? null : bag[SharedResourceBag.IdxMetadata] as float[];
                if (bag != null && srv != null && !srv.IsDisposed && srv.NativePointer != IntPtr.Zero
                    && (IntPtr)bag[SharedResourceBag.IdxDevicePtr] == devicePtr
                    && meta != null && meta.Length >= 4 && meta[2] > 0.5f)
                {
                    cb.RoomGridCount = meta[0];
                    roomSrv = srv;
                    Interlocked.Increment(ref _roomBinds);
                }
            }
        }

        /// <summary>
        /// Unbinds every slot owned by RevRenderEngine (PS b7, t99, t103, s8) plus the bus-owned transport t102 on the EXACT
        /// deferred context that ran lighting. Invoked from the MyLightsRendering.Render finalizer (same context as BindBeforeLighting).
        /// </summary>
        public static void UnbindAfterLighting(object rc)
        {
            if (rc == null) return;
            DxDeviceContext ctx = RenderEngineHooks.GetDeviceContextOf(rc);
            if (ctx == null) return;
            ctx.PixelShader.SetConstantBuffer(RenderEngineSlotMap.SlotLightExtCb, null);
            ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotBentNormalSrv, null);
            ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotCloudShadowSrv, null);
            ctx.PixelShader.SetShaderResource(RenderEngineSlotMap.SlotRoomMaskSrv, null);
            ctx.PixelShader.SetSampler(RenderEngineSlotMap.SlotPointClampSampler, null);
            RenderEngineHooks.ResyncLightingPixelBindings(rc);
        }

        /// <summary>Drops this thread-agnostic cloud camera-delta tracker state (session unload).</summary>
        public static void ResetCloudTracker() { Tracker.Reset(); }

        /// <summary>Reads and clears this thread's bind flag (set by BindBeforeLighting, even on a partial bind).</summary>
        public static bool ConsumeBoundFlagOnCurrentThread()
        {
            bool was = _boundOnThisThread;
            _boundOnThisThread = false;
            return was;
        }
    }
}
