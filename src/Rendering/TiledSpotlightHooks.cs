using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using VRageMath;
using VRageRender.Messages;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    public static class TiledSpotlightHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        const string ResourceNs = "VRage.Render11.Resources.";

        static readonly object InstallLock = new object();
        static readonly MethodInfo PrefixMethod = typeof(TiledSpotlightHooks).GetMethod(nameof(RenderSpotlightsPrefix), All);

        static volatile Installation _active;
        static volatile Func<RenderEngineConfig> _configProvider;
        static volatile TiledSpotlightPass _pass;
        static int _lastUsedTiled;
        static int _lastTiledCount;
        static int _lastFallbackCount;
        static int _lastBucketCount;
        static string _lastFault;

        static readonly TiledSpotlightKey[] KeysScratch = new TiledSpotlightKey[256];
        static readonly long[] UniqueCookieScratch = new long[256];
        static readonly int[] UniqueCountScratch = new int[256];
        static readonly int[] UniqueEligibleScratch = new int[256];
        static readonly int[] Tier1IndicesScratch = new int[TiledSpotlightPolicyCore.MaxTiledSpotlights];
        static readonly TiledSpotlightBucket[] BucketsScratch = new TiledSpotlightBucket[32];
        static readonly int[] Tier2IndicesScratch = new int[256];
        static readonly SpotLightGpu[] GpuScratch = new SpotLightGpu[TiledSpotlightPolicyCore.MaxTiledSpotlights];
        static readonly long[] CookiePtrByTier1 = new long[TiledSpotlightPolicyCore.MaxTiledSpotlights];
        static readonly ShaderResourceView[] CookieSrvByTier1 = new ShaderResourceView[TiledSpotlightPolicyCore.MaxTiledSpotlights];
        static readonly List<object> VisibleListScratch = new List<object>(128);

        [ThreadStatic]
        static bool _inTier2Reentry;

        public static bool IsInstalled { get { return _active != null; } }
        public static bool LastFrameUsedTiled { get { return Volatile.Read(ref _lastUsedTiled) != 0; } }
        public static int LastFrameTiledCount { get { return Volatile.Read(ref _lastTiledCount); } }
        public static int LastFrameFallbackCount { get { return Volatile.Read(ref _lastFallbackCount); } }
        public static int LastFrameBucketCount { get { return Volatile.Read(ref _lastBucketCount); } }

        public static bool Install(Harmony harmony, Func<RenderEngineConfig> configProvider, SharedRenderResources shared, string shaderDir, Action<string> log)
        {
            if (harmony == null || configProvider == null || shared == null)
                return false;
            lock (InstallLock)
            {
                if (_active != null)
                    return true;

                _configProvider = configProvider;
                try
                {
                    Bindings bindings = BindRender11(AccessTools.TypeByName, log);
                    if (bindings.RenderSpotlights == null || !bindings.IsComplete())
                    {
                        ReportFault("Missing Render11 targets for tiled spotlights", log);
                        return false;
                    }

                    var pass = new TiledSpotlightPass(shaderDir, log);
                    DxDevice dev = bindings.Device();
                    if (dev != null && !pass.EnsureReady(dev, shared))
                        ReportFault("TiledSpotlightPass init failed: " + (pass.InitError ?? "unknown"), log);

                    harmony.Patch(bindings.RenderSpotlights,
                        prefix: new HarmonyMethod(PrefixMethod));

                    _pass = pass;
                    _active = new Installation(bindings, shared, log);
                    return true;
                }
                catch (Exception ex)
                {
                    ReportFault(ex.Message, log);
                    return false;
                }
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                Installation inst = _active;
                _active = null;
                _configProvider = null;
                if (harmony != null && inst != null && inst.Bindings.RenderSpotlights != null)
                {
                    try
                    {
                        harmony.Unpatch(inst.Bindings.RenderSpotlights, PrefixMethod);
                    }
                    catch (Exception ex)
                    {
                        ReportFault(ex.Message, inst.Log);
                    }
                }

                if (_pass != null)
                {
                    _pass.ResetResources();
                    _pass = null;
                }
            }
        }

        public static bool ProbeBindings(Func<string, Type> lookup, out string missing)
        {
            Bindings b = BindRender11(lookup, null);
            return b.CheckComplete(out missing);
        }

        public static void ResetResources()
        {
            TiledSpotlightPass pass = _pass;
            if (pass != null)
                pass.ResetResources();
        }

        static bool RenderSpotlightsPrefix(object __0, object __1)
        {
            if (_inTier2Reentry)
                return true;

            Volatile.Write(ref _lastUsedTiled, 0);
            Volatile.Write(ref _lastTiledCount, 0);
            Volatile.Write(ref _lastFallbackCount, 0);
            Volatile.Write(ref _lastBucketCount, 0);

            Installation inst = _active;
            Func<RenderEngineConfig> cfgProvider = _configProvider;
            TiledSpotlightPass pass = _pass;
            if (inst == null || cfgProvider == null || pass == null || !RenderEngineHooks.IsInstalled)
                return true;

            RenderEngineConfig cfg = cfgProvider();
            if (cfg == null || !cfg.Enabled || !cfg.EnableTiledSpotlights)
                return true;

            Bindings b = inst.Bindings;
            bool touchedGpu = false;
            try
            {
                if (b.Msaa() || b.Stereo())
                    return true;

                object gb = b.GBufferMain();
                if (gb == null || b.GBufferSamples(gb) > 1)
                    return true;

                EngineGpuTimer timer = RenderEngineHooks.Timer;
                if (timer != null && timer.IsTripped(EnginePassId.TiledSpotlights))
                    return true;

                IEnumerable visible = __1 as IEnumerable;
                if (visible == null)
                    return true;

                VisibleListScratch.Clear();
                foreach (object light in visible)
                {
                    if (light == null)
                        continue;
                    UpdateRenderLightData data = b.GetData(light);
                    if (!data.SpotLightOn)
                        continue;
                    VisibleListScratch.Add(light);
                }

                int keyCount = VisibleListScratch.Count;
                if (keyCount == 0)
                    return true;
                if (keyCount > KeysScratch.Length)
                    return true;

                for (int i = 0; i < keyCount; i++)
                {
                    object light = VisibleListScratch[i];
                    UpdateRenderLightData data = b.GetData(light);
                    long cookiePtr = b.CookiePtr(light);
                    bool liveShadow = false;
                    if (data.CastShadows)
                    {
                        object shadow = b.GetShadowMap(light);
                        liveShadow = shadow != null;
                    }

                    KeysScratch[i] = new TiledSpotlightKey
                    {
                        SourceIndex = i,
                        CookiePtr = cookiePtr,
                        CastShadowsWithLiveMap = liveShadow,
                    };
                }

                int minBucket = cfg.MinTiledSpotlightsPerBucket;
                if (!TiledSpotlightPolicyCore.TryPartition(
                    KeysScratch, keyCount, minBucket, TiledSpotlightPolicyCore.MaxTiledSpotlights,
                    UniqueCookieScratch, UniqueCountScratch, UniqueEligibleScratch,
                    Tier1IndicesScratch, BucketsScratch, Tier2IndicesScratch,
                    out int bucketCount, out int totalTier1, out int tier2Count))
                    return true;

                Volatile.Write(ref _lastFallbackCount, tier2Count);
                Volatile.Write(ref _lastBucketCount, bucketCount);

                if (totalTier1 == 0 || bucketCount == 0)
                    return true;

                DxDevice dev = b.Device();
                DxDeviceContext ctx = b.Context(__0);
                if (dev == null || ctx == null)
                    return true;

                if (!pass.EnsureReady(dev, inst.Shared))
                    return true;
                if (!pass.IsReady)
                    return true;

                Vector2I res = b.Resolution();
                int width = res.X;
                int height = res.Y;
                if (width <= 0 || height <= 0)
                    return true;

                ShaderResourceView gb0 = b.GBuffer0Srv(gb);
                ShaderResourceView gb1 = b.GBuffer1Srv(gb);
                ShaderResourceView gb2 = b.GBuffer2Srv(gb);
                ShaderResourceView depth = b.DepthSrv(gb);
                RenderTargetView lbuf = b.LBufferRtv(gb);
                if (gb0 == null || gb1 == null || gb2 == null || depth == null || lbuf == null)
                    return true;

                Matrix viewAt0 = b.ViewAt0();
                Matrix proj = b.Projection();
                Matrix invProj = b.InvProjection();
                Matrix invViewProj = b.InvViewProjectionAt0();
                float nearPlane = Math.Abs(proj.M43);
                if (float.IsNaN(nearPlane) || float.IsInfinity(nearPlane) || nearPlane <= 1e-5f)
                    nearPlane = 0.05f;
                float aoSpot = b.AoSpotLight != null ? b.AoSpotLight() : 1f;

                for (int t = 0; t < totalTier1; t++)
                {
                    int src = Tier1IndicesScratch[t];
                    object light = VisibleListScratch[src];
                    uint ownerId = b.OwnerId(light);
                    SpotFillResult fill = b.PackSpot(light, ownerId);
                    GpuScratch[t] = fill.Gpu;
                    CookiePtrByTier1[t] = fill.CookiePtr;
                    CookieSrvByTier1[t] = fill.CookieSrv;
                }

                touchedGpu = true;
                bool rendered = pass.RenderBuckets(
                    dev, ctx, inst.Shared, timer, cfg, lbuf, gb0, gb1, gb2, depth, width, height,
                    ref viewAt0, ref invProj, ref invViewProj, Vector3.Zero, nearPlane, aoSpot,
                    GpuScratch, totalTier1, BucketsScratch, bucketCount,
                    tier1Index =>
                    {
                        if (tier1Index < 0 || tier1Index >= totalTier1)
                            return null;
                        return CookieSrvByTier1[tier1Index];
                    });

                RestoreRender11LightingState(__0, b, inst.Log);
                touchedGpu = false;

                if (!rendered)
                    return true;

                Volatile.Write(ref _lastUsedTiled, 1);
                Volatile.Write(ref _lastTiledCount, totalTier1);

                if (tier2Count > 0)
                {
                    IList tier2Typed = b.Tier2List;
                    tier2Typed.Clear();
                    for (int i = 0; i < tier2Count; i++)
                    {
                        int src = Tier2IndicesScratch[i];
                        if (src >= 0 && src < VisibleListScratch.Count)
                            tier2Typed.Add(VisibleListScratch[src]);
                    }
                    _inTier2Reentry = true;
                    try
                    {
                        b.InvokeRenderSpotlights(__0, tier2Typed);
                    }
                    finally
                    {
                        _inTier2Reentry = false;
                        tier2Typed.Clear();
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                if (touchedGpu)
                    RestoreRender11LightingState(__0, b, inst.Log);
                ReportFault(ex.Message, inst.Log);
                return true;
            }
        }

        static void RestoreRender11LightingState(object rc, Bindings b, Action<string> log)
        {
            try
            {
                RenderEngineHooks.ResyncComputeState(rc);
                RenderEngineHooks.ResyncWave4FGraphicsState(rc);
                b.RestoreLightingRenderState(rc);
            }
            catch (Exception ex)
            {
                ReportFault("lighting state restore: " + ex.Message, log);
            }
        }

        static void ReportFault(string detail, Action<string> log)
        {
            Volatile.Write(ref _lastUsedTiled, 0);
            if (Interlocked.CompareExchange(ref _lastFault, detail, null) != null)
                return;
            try { if (log != null) log("TiledSpotlights -> vanilla: " + detail); }
            catch { }
        }

        struct SpotFillResult
        {
            public SpotLightGpu Gpu;
            public ShaderResourceView CookieSrv;
            public long CookiePtr;

            public SpotFillResult(SpotLightGpu gpu, ShaderResourceView cookieSrv, long cookiePtr)
            {
                Gpu = gpu;
                CookieSrv = cookieSrv;
                CookiePtr = cookiePtr;
            }
        }

        sealed class Installation
        {
            public readonly Bindings Bindings;
            public readonly SharedRenderResources Shared;
            public readonly Action<string> Log;

            public Installation(Bindings bindings, SharedRenderResources shared, Action<string> log)
            {
                Bindings = bindings;
                Shared = shared;
                Log = log;
            }
        }

        sealed class Bindings
        {
            public MethodInfo RenderSpotlights;
            public Func<DxDevice> Device;
            public Func<bool> Msaa;
            public Func<bool> Stereo;
            public Func<object> GBufferMain;
            public Func<object, int> GBufferSamples;
            public Func<object, ShaderResourceView> GBuffer0Srv;
            public Func<object, ShaderResourceView> GBuffer1Srv;
            public Func<object, ShaderResourceView> GBuffer2Srv;
            public Func<object, ShaderResourceView> DepthSrv;
            public Func<object, RenderTargetView> LBufferRtv;
            public Func<Vector2I> Resolution;
            public Func<Matrix> ViewAt0;
            public Func<Matrix> Projection;
            public Func<Matrix> InvProjection;
            public Func<Matrix> InvViewProjectionAt0;
            public Func<object, DxDeviceContext> Context;
            public Func<object, UpdateRenderLightData> GetData;
            public Func<object, object> GetShadowMap;
            public Func<object, long> CookiePtr;
            public Func<object, uint> OwnerId;
            public Func<object, uint, SpotFillResult> PackSpot;
            public IList Tier2List;
            public Func<float> AoSpotLight;
            public Action<object> RestoreLightingRenderState;
            public Action<object, object> InvokeRenderSpotlights;

            public bool IsComplete()
            {
                string unused;
                return CheckComplete(out unused);
            }

            public bool CheckComplete(out string missing)
            {
                missing = null;
                if (RenderSpotlights == null) { missing = "RenderSpotlights"; return false; }
                if (Device == null) { missing = "Device"; return false; }
                if (Msaa == null) { missing = "Msaa"; return false; }
                if (Stereo == null) { missing = "Stereo"; return false; }
                if (GBufferMain == null) { missing = "GBufferMain"; return false; }
                if (GBufferSamples == null) { missing = "GBufferSamples"; return false; }
                if (GBuffer0Srv == null) { missing = "GBuffer0Srv"; return false; }
                if (GBuffer1Srv == null) { missing = "GBuffer1Srv"; return false; }
                if (GBuffer2Srv == null) { missing = "GBuffer2Srv"; return false; }
                if (DepthSrv == null) { missing = "DepthSrv"; return false; }
                if (LBufferRtv == null) { missing = "LBufferRtv"; return false; }
                if (Resolution == null) { missing = "Resolution"; return false; }
                if (ViewAt0 == null) { missing = "ViewAt0"; return false; }
                if (Projection == null) { missing = "Projection"; return false; }
                if (InvProjection == null) { missing = "InvProjection"; return false; }
                if (InvViewProjectionAt0 == null) { missing = "InvViewProjectionAt0"; return false; }
                if (Context == null) { missing = "Context"; return false; }
                if (GetData == null) { missing = "GetData"; return false; }
                if (GetShadowMap == null) { missing = "GetShadowMap"; return false; }
                if (CookiePtr == null) { missing = "CookiePtr"; return false; }
                if (OwnerId == null) { missing = "OwnerId"; return false; }
                if (PackSpot == null) { missing = "PackSpot"; return false; }
                if (Tier2List == null) { missing = "Tier2List"; return false; }
                if (AoSpotLight == null) { missing = "AoSpotLight"; return false; }
                if (RestoreLightingRenderState == null) { missing = "RestoreLightingRenderState"; return false; }
                if (InvokeRenderSpotlights == null) { missing = "InvokeRenderSpotlights"; return false; }
                return true;
            }
        }

        static Bindings BindRender11(Func<string, Type> lookup, Action<string> log)
        {
            var b = new Bindings();
            Type lightsRendering = lookup("VRage.Render11.LightingStage.MyLightsRendering");
            Type render11 = lookup("VRageRender.MyRender11");
            Type stereo = lookup("VRageRender.MyStereoRender");
            Type common = lookup("VRageRender.MyCommon");
            Type rc = lookup("VRage.Render11.RenderContext.MyRenderContext");
            Type gbuffer = lookup(ResourceNs + "MyGBuffer");
            Type blendMgr = lookup(ResourceNs + "MyBlendStateManager");
            Type depthMgr = lookup(ResourceNs + "MyDepthStencilStateManager");
            Type samplerMgr = lookup(ResourceNs + "MySamplerStateManager");
            Type gbufFilter = lookup("VRage.Render11.RenderContext.MyGBufferSrvFilter");
            Type lightComp = lookup("VRage.Render11.Scene.Components.MyLightComponent");
            Type managers = lookup("VRage.Render11.Common.MyManagers");
            Type shadows = lookup("VRageRender.MyShadows");
            Type srvBindable = lookup(ResourceNs + "ISrvBindable");
            Type spotConst = lookup("VRage.Render11.LightingStage.SpotlightConstants");

            if (lightsRendering != null)
            {
                foreach (MethodInfo mi in lightsRendering.GetMethods(All))
                {
                    if (mi.Name == "RenderSpotlights" && mi.GetParameters().Length == 2)
                    {
                        b.RenderSpotlights = mi;
                        break;
                    }
                }
            }

            b.Device = CompileStatic<DxDevice>(render11, "DeviceInstance");
            b.Msaa = CompileStatic<bool>(render11, "MultisamplingEnabled");
            b.Stereo = CompileStatic<bool>(stereo, "Enable");
            b.GBufferMain = CompileStaticField(gbuffer, "Main");
            b.GBufferSamples = CompileInstance<int>(gbuffer, "SamplesCount");
            b.GBuffer0Srv = CompileGBufferSrv(gbuffer, "GBuffer0");
            b.GBuffer1Srv = CompileGBufferSrv(gbuffer, "GBuffer1");
            b.GBuffer2Srv = CompileGBufferSrv(gbuffer, "GBuffer2");
            b.DepthSrv = CompileDepthSrv(gbuffer);
            b.LBufferRtv = CompileGBufferRtv(gbuffer, "LBuffer");
            b.Resolution = CompileStatic<Vector2I>(render11, "ResolutionI");
            b.ViewAt0 = CompileStatic<Matrix>(render11, "Environment", "Matrices", "ViewAt0");
            b.Projection = CompileStatic<Matrix>(render11, "Environment", "Matrices", "Projection");
            b.InvProjection = CompileStatic<Matrix>(render11, "Environment", "Matrices", "InvProjection");
            b.InvViewProjectionAt0 = CompileStatic<Matrix>(render11, "Environment", "Matrices", "InvViewProjectionAt0");
            b.AoSpotLight = CompileStatic<float>(render11, "Environment", "Data", "EnvironmentLight", "AOSpotLight");
            b.Context = CompileGetter<DxDeviceContext>(rc, "DeviceContext");
            b.GetData = CompileGetter<UpdateRenderLightData>(lightComp, "Data");
            b.GetShadowMap = CompileShadowMap(shadows, managers, lightComp);
            b.CookiePtr = CompileCookiePtr(lightComp, srvBindable);
            b.OwnerId = CompileOwnerId(lightComp);
            b.PackSpot = CompilePackSpot(lightComp, spotConst, srvBindable);
            b.RestoreLightingRenderState = CompileRestoreLightingState(rc, common, gbuffer, gbufFilter, blendMgr, depthMgr, samplerMgr);
            b.InvokeRenderSpotlights = CompileInvokeRenderSpotlights(b.RenderSpotlights);
            if (lightComp != null)
            {
                try { b.Tier2List = Activator.CreateInstance(typeof(List<>).MakeGenericType(lightComp), 128) as IList; }
                catch { b.Tier2List = null; }
            }

            if (b.RenderSpotlights == null && log != null)
                log("TiledSpotlightHooks: RenderSpotlights not found");
            return b;
        }

        static Action<object, object> CompileInvokeRenderSpotlights(MethodInfo renderSpotlights)
        {
            if (renderSpotlights == null)
                return null;
            try
            {
                ParameterInfo[] ps = renderSpotlights.GetParameters();
                if (ps.Length != 2)
                    return null;
                ParameterExpression pRc = Expression.Parameter(typeof(object), "rc");
                ParameterExpression pLights = Expression.Parameter(typeof(object), "lights");
                Expression call = Expression.Call(
                    renderSpotlights,
                    Expression.Convert(pRc, ps[0].ParameterType),
                    Expression.Convert(pLights, ps[1].ParameterType));
                return Expression.Lambda<Action<object, object>>(call, pRc, pLights).Compile();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Restores the exact lighting-stage bindings that MyLightsRendering.Render() established before RenderSpotlights()
        /// and assumes remain bound for RenderDirectionalEnvironmentLight() (PS/CS b0 FrameConstants, GBuffer t0..t4,
        /// StandardSamplers s0..s5, BlendAdditive, IgnoreDepthStencil, TriangleList, null rasterizer, null RTV).
        /// Calling through Keen's MyRenderContext updates BOTH hardware and Keen's managed state cache together.
        /// </summary>
        static Action<object> CompileRestoreLightingState(
            Type rcType, Type commonType, Type gbufferType, Type gbufFilterType,
            Type blendMgrType, Type depthMgrType, Type samplerMgrType)
        {
            if (rcType == null || commonType == null || gbufferType == null || gbufFilterType == null
                || blendMgrType == null || depthMgrType == null || samplerMgrType == null)
                return null;
            try
            {
                PropertyInfo frameConstProp = FindProperty(commonType, "FrameConstants");
                FieldInfo gbMainField = gbufferType.GetField("Main", All);
                FieldInfo blendAddField = blendMgrType.GetField("BlendAdditive", All);
                FieldInfo ignoreDepthField = depthMgrType.GetField("IgnoreDepthStencil", All);
                FieldInfo stdSamplersField = samplerMgrType.GetField("StandardSamplers", All);

                PropertyInfo csProp = FindProperty(rcType, "ComputeShader");
                PropertyInfo psProp = FindProperty(rcType, "PixelShader");
                MethodInfo setTopo = rcType.GetMethod("SetPrimitiveTopology", All, null, new[] { typeof(PrimitiveTopology) }, null);
                MethodInfo setBlend = rcType.GetMethod("SetBlendState", All, null, new[] { blendAddField.FieldType, typeof(RawColor4?) }, null);
                MethodInfo setDepth = rcType.GetMethod("SetDepthStencilState", All, null, new[] { ignoreDepthField.FieldType, typeof(int) }, null);
                MethodInfo setRast = rcType.GetMethod("SetRasterizerState", All);
                MethodInfo setRtvNull = rcType.GetMethod("SetRtvNull", All, null, Type.EmptyTypes, null);

                MethodInfo csSetCb = csProp.PropertyType.GetMethod("SetConstantBuffer", All, null, new[] { typeof(int), frameConstProp.PropertyType }, null);
                MethodInfo psSetCb = psProp.PropertyType.GetMethod("SetConstantBuffer", All, null, new[] { typeof(int), frameConstProp.PropertyType }, null);
                MethodInfo psSetSrvs = psProp.PropertyType.GetMethod("SetSrvs", All, null, new[] { typeof(int), gbufferType, gbufFilterType }, null);
                MethodInfo psSetSamplers = psProp.PropertyType.GetMethod("SetSamplers", All, null, new[] { typeof(int), stdSamplersField.FieldType }, null);

                if (frameConstProp == null || gbMainField == null || blendAddField == null || ignoreDepthField == null || stdSamplersField == null
                    || csProp == null || psProp == null || setTopo == null || setBlend == null || setDepth == null
                    || setRast == null || setRtvNull == null || csSetCb == null || psSetCb == null || psSetSrvs == null || psSetSamplers == null)
                    return null;

                object filterAll = Enum.Parse(gbufFilterType, "ALL");
                Type rastType = setRast.GetParameters()[0].ParameterType;

                ParameterExpression pRc = Expression.Parameter(typeof(object), "rc");
                ParameterExpression rcVar = Expression.Variable(rcType, "c");
                Expression frameConst = Expression.Property(null, frameConstProp);
                Expression gbMain = Expression.Field(null, gbMainField);

                Expression body = Expression.Block(new[] { rcVar },
                    Expression.Assign(rcVar, Expression.Convert(pRc, rcType)),
                    Expression.Call(rcVar, setTopo, Expression.Constant(PrimitiveTopology.TriangleList)),
                    Expression.Call(Expression.Property(rcVar, csProp), csSetCb, Expression.Constant(0), frameConst),
                    Expression.Call(Expression.Property(rcVar, psProp), psSetCb, Expression.Constant(0), frameConst),
                    Expression.Call(Expression.Property(rcVar, psProp), psSetSrvs, Expression.Constant(0), gbMain, Expression.Constant(filterAll, gbufFilterType)),
                    Expression.Call(rcVar, setBlend, Expression.Field(null, blendAddField), Expression.Constant(null, typeof(RawColor4?))),
                    Expression.Call(rcVar, setDepth, Expression.Field(null, ignoreDepthField), Expression.Constant(0)),
                    Expression.Call(Expression.Property(rcVar, psProp), psSetSamplers, Expression.Constant(0), Expression.Field(null, stdSamplersField)),
                    Expression.Call(rcVar, setRast, Expression.Constant(null, rastType)),
                    Expression.Call(rcVar, setRtvNull));

                return Expression.Lambda<Action<object>>(body, pRc).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, object> CompileShadowMap(Type shadows, Type managers, Type lightComp)
        {
            if (shadows == null || managers == null || lightComp == null)
                return null;
            try
            {
                FieldInfo shadowsField = managers.GetField("Shadows", All);
                MethodInfo getMap = shadows.GetMethod("GetShadowMap", All, null, new[] { lightComp }, null);
                if (shadowsField == null || getMap == null)
                    return null;
                ParameterExpression light = Expression.Parameter(typeof(object));
                Expression call = Expression.Call(Expression.Field(null, shadowsField), getMap, Expression.Convert(light, lightComp));
                return Expression.Lambda<Func<object, object>>(Expression.Convert(call, typeof(object)), light).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, long> CompileCookiePtr(Type lightComp, Type srvBindable)
        {
            if (lightComp == null || srvBindable == null)
                return null;
            try
            {
                FieldInfo texField = lightComp.GetField("m_reflectorTexture", All);
                PropertyInfo texture = texField == null ? null : texField.FieldType.GetProperty("Texture", All);
                PropertyInfo srvProp = srvBindable.GetProperty("Srv", All);
                PropertyInfo native = srvProp == null ? null : srvProp.PropertyType.GetProperty("NativePointer", All);
                if (texField == null || texture == null || srvProp == null || native == null)
                    return null;
                ParameterExpression light = Expression.Parameter(typeof(object));
                ParameterExpression texVar = Expression.Variable(srvBindable, "tex");
                ParameterExpression srvVar = Expression.Variable(typeof(ShaderResourceView), "srv");
                Expression comp = Expression.Convert(light, lightComp);
                Expression pin = Expression.Field(comp, texField);
                Expression assignTex = Expression.Assign(texVar, Expression.Convert(Expression.Property(pin, texture), srvBindable));
                Expression assignSrv = Expression.Assign(srvVar,
                    Expression.Condition(
                        Expression.NotEqual(texVar, Expression.Constant(null, srvBindable)),
                        Expression.Convert(Expression.Property(texVar, srvProp), typeof(ShaderResourceView)),
                        Expression.Constant(null, typeof(ShaderResourceView))));
                Expression ptr = Expression.Condition(
                    Expression.NotEqual(srvVar, Expression.Constant(null, typeof(ShaderResourceView))),
                    Expression.Convert(Expression.Property(srvVar, native), typeof(long)),
                    Expression.Constant(0L));
                Expression body = Expression.Block(new[] { texVar, srvVar }, assignTex, assignSrv, ptr);
                return Expression.Lambda<Func<object, long>>(body, light).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, uint> CompileOwnerId(Type lightComp)
        {
            if (lightComp == null)
                return null;
            try
            {
                PropertyInfo owner = FindProperty(lightComp, "Owner");
                PropertyInfo id = owner == null ? null : FindProperty(owner.PropertyType, "ID");
                if (owner == null || id == null)
                    return null;
                ParameterExpression light = Expression.Parameter(typeof(object));
                Expression ownerExpr = Expression.Property(Expression.Convert(light, lightComp), owner);
                Expression idExpr = Expression.Property(ownerExpr, id);
                return Expression.Lambda<Func<object, uint>>(Expression.Convert(idExpr, typeof(uint)), light).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, uint, SpotFillResult> CompilePackSpot(Type lightComp, Type spotConst, Type srvBindable)
        {
            if (lightComp == null || spotConst == null || srvBindable == null)
                return null;
            try
            {
                MethodInfo write = lightComp.GetMethod("WriteSpotlightConstants", All, null, new[] { spotConst.MakeByRefType() }, null);
                if (write == null)
                    return null;

                FieldInfo shadowField = spotConst.GetField("ShadowMatrix", All);
                FieldInfo spotField = spotConst.GetField("Spotlight", All);
                Type spotLayout = spotField.FieldType;
                FieldInfo lightField = spotLayout.GetField("Light", All);
                FieldInfo dirField = spotLayout.GetField("Direction", All);
                FieldInfo apertureField = spotLayout.GetField("ApertureCos", All);
                Type lightLayout = lightField.FieldType;
                FieldInfo posField = lightLayout.GetField("Position", All);
                FieldInfo rangeField = lightLayout.GetField("Range", All);
                FieldInfo colorField = lightLayout.GetField("Color", All);
                FieldInfo falloffField = lightLayout.GetField("Falloff", All);
                FieldInfo glossField = lightLayout.GetField("GlossFactor", All);
                FieldInfo diffField = lightLayout.GetField("DiffuseFactor", All);
                FieldInfo padField = lightLayout.GetField("_pad", All);

                PropertyInfo srvProp = srvBindable.GetProperty("Srv", All);
                PropertyInfo nativeProp = typeof(ShaderResourceView).GetProperty("NativePointer", All);
                if (shadowField == null || spotField == null || lightField == null || dirField == null
                    || apertureField == null || posField == null || rangeField == null || colorField == null
                    || falloffField == null || glossField == null || diffField == null || padField == null
                    || srvProp == null || nativeProp == null)
                    return null;

                ParameterExpression lightP = Expression.Parameter(typeof(object));
                ParameterExpression idP = Expression.Parameter(typeof(uint));
                ParameterExpression dataVar = Expression.Variable(spotConst, "data");
                ParameterExpression bindVar = Expression.Variable(srvBindable, "bind");
                ParameterExpression srvVar = Expression.Variable(typeof(ShaderResourceView), "srv");
                ParameterExpression ptrVar = Expression.Variable(typeof(long), "ptr");
                ParameterExpression resultVar = Expression.Variable(typeof(SpotFillResult), "result");

                Expression callWrite = Expression.Assign(bindVar,
                    Expression.Convert(Expression.Call(Expression.Convert(lightP, lightComp), write, dataVar), srvBindable));
                Expression assignSrv = Expression.Assign(srvVar,
                    Expression.Condition(
                        Expression.NotEqual(bindVar, Expression.Constant(null, srvBindable)),
                        Expression.Convert(Expression.Property(bindVar, srvProp), typeof(ShaderResourceView)),
                        Expression.Constant(null, typeof(ShaderResourceView))));
                Expression assignPtr = Expression.Assign(ptrVar,
                    Expression.Condition(
                        Expression.NotEqual(srvVar, Expression.Constant(null, typeof(ShaderResourceView))),
                        Expression.Convert(Expression.Property(srvVar, nativeProp), typeof(long)),
                        Expression.Constant(0L)));

                Expression spotExpr = Expression.Field(dataVar, spotField);
                Expression lightExpr = Expression.Field(spotExpr, lightField);
                Expression padExpr = Expression.Field(lightExpr, padField);
                Expression posExpr = Expression.Field(lightExpr, posField);
                Expression dirExpr = Expression.Field(spotExpr, dirField);
                Expression colorExpr = Expression.Field(lightExpr, colorField);
                ConstructorInfo vec4Ctor = typeof(Vector4).GetConstructor(new[] { typeof(float), typeof(float), typeof(float), typeof(float) });
                MethodInfo transpose = typeof(Matrix).GetMethod(nameof(Matrix.Transpose), All, null, new[] { typeof(Matrix) }, null);

                Expression hasCookie = Expression.Condition(
                    Expression.NotEqual(srvVar, Expression.Constant(null, typeof(ShaderResourceView))),
                    Expression.Constant(1f),
                    Expression.Constant(0f));

                Expression gpuInit = Expression.MemberInit(Expression.New(typeof(SpotLightGpu)),
                    Expression.Bind(typeof(SpotLightGpu).GetField(nameof(SpotLightGpu.PosRange)),
                        Expression.New(vec4Ctor,
                            Expression.Field(posExpr, "X"), Expression.Field(posExpr, "Y"), Expression.Field(posExpr, "Z"),
                            Expression.Field(lightExpr, rangeField))),
                    Expression.Bind(typeof(SpotLightGpu).GetField(nameof(SpotLightGpu.DirAperture)),
                        Expression.New(vec4Ctor,
                            Expression.Field(dirExpr, "X"), Expression.Field(dirExpr, "Y"), Expression.Field(dirExpr, "Z"),
                            Expression.Field(spotExpr, apertureField))),
                    Expression.Bind(typeof(SpotLightGpu).GetField(nameof(SpotLightGpu.ColorFalloff)),
                        Expression.New(vec4Ctor,
                            Expression.Field(colorExpr, "X"), Expression.Field(colorExpr, "Y"), Expression.Field(colorExpr, "Z"),
                            Expression.Field(lightExpr, falloffField))),
                    Expression.Bind(typeof(SpotLightGpu).GetField(nameof(SpotLightGpu.Params)),
                        Expression.New(vec4Ctor,
                            Expression.Field(lightExpr, glossField), Expression.Field(lightExpr, diffField),
                            Expression.Field(padExpr, "X"), Expression.Field(padExpr, "Y"))),
                    Expression.Bind(typeof(SpotLightGpu).GetField(nameof(SpotLightGpu.Flags)),
                        Expression.New(vec4Ctor,
                            Expression.Call(typeof(EclipseAndRoomLightHooks), nameof(EclipseAndRoomLightHooks.TryGetLightRoomId), null, idP),
                            hasCookie, Expression.Constant(0f), Expression.Constant(0f))),
                    Expression.Bind(typeof(SpotLightGpu).GetField(nameof(SpotLightGpu.ShadowMatT)),
                        Expression.Call(transpose, Expression.Field(dataVar, shadowField))));

                Expression assignResult = Expression.Assign(resultVar, Expression.MemberInit(Expression.New(typeof(SpotFillResult)),
                    Expression.Bind(typeof(SpotFillResult).GetField(nameof(SpotFillResult.Gpu)), gpuInit),
                    Expression.Bind(typeof(SpotFillResult).GetField(nameof(SpotFillResult.CookieSrv)), srvVar),
                    Expression.Bind(typeof(SpotFillResult).GetField(nameof(SpotFillResult.CookiePtr)), ptrVar)));

                Expression body = Expression.Block(new[] { dataVar, bindVar, srvVar, ptrVar, resultVar },
                    Expression.Assign(dataVar, Expression.Default(spotConst)),
                    callWrite,
                    assignSrv,
                    assignPtr,
                    assignResult,
                    resultVar);

                return Expression.Lambda<Func<object, uint, SpotFillResult>>(body, lightP, idP).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<T> CompileStatic<T>(Type type, params string[] path)
        {
            if (type == null || path == null || path.Length == 0)
                return null;
            try
            {
                Expression expr = ReadMember(null, type, path[0]);
                for (int i = 1; i < path.Length; i++)
                    expr = ReadMember(expr, expr.Type, path[i]);
                return Expression.Lambda<Func<T>>(Expression.Convert(expr, typeof(T))).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object> CompileStaticField(Type type, string fieldName)
        {
            if (type == null)
                return null;
            try
            {
                FieldInfo f = type.GetField(fieldName, All);
                if (f == null)
                    return null;
                return Expression.Lambda<Func<object>>(Expression.Convert(Expression.Field(null, f), typeof(object))).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, T> CompileInstance<T>(Type type, string member)
        {
            if (type == null)
                return null;
            try
            {
                ParameterExpression p = Expression.Parameter(typeof(object));
                Expression val = ReadMember(Expression.Convert(p, type), type, member);
                return Expression.Lambda<Func<object, T>>(Expression.Convert(val, typeof(T)), p).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, T> CompileGetter<T>(Type type, string prop)
        {
            if (type == null)
                return null;
            try
            {
                ParameterExpression p = Expression.Parameter(typeof(object));
                PropertyInfo pi = type.GetProperty(prop, All);
                if (pi == null)
                    return null;
                Expression val = Expression.Property(Expression.Convert(p, type), pi);
                return Expression.Lambda<Func<object, T>>(Expression.Convert(val, typeof(T)), p).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, ShaderResourceView> CompileGBufferSrv(Type gbuffer, string texName)
        {
            if (gbuffer == null)
                return null;
            try
            {
                PropertyInfo tex = FindProperty(gbuffer, texName);
                PropertyInfo srv = tex == null ? null : FindProperty(tex.PropertyType, "Srv");
                if (tex == null || srv == null)
                    return null;
                ParameterExpression gb = Expression.Parameter(typeof(object));
                var texVar = Expression.Variable(tex.PropertyType, "tex");
                Expression getTex = Expression.Assign(texVar, Expression.Property(Expression.Convert(gb, gbuffer), tex));
                Expression srvExpr = Expression.Property(texVar, srv);
                Expression body = Expression.Block(new[] { texVar },
                    getTex,
                    Expression.Condition(Expression.Equal(texVar, Expression.Constant(null, texVar.Type)),
                        Expression.Constant(null, typeof(ShaderResourceView)),
                        Expression.Convert(srvExpr, typeof(ShaderResourceView))));
                return Expression.Lambda<Func<object, ShaderResourceView>>(body, gb).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, RenderTargetView> CompileGBufferRtv(Type gbuffer, string texName)
        {
            if (gbuffer == null)
                return null;
            try
            {
                PropertyInfo tex = FindProperty(gbuffer, texName);
                PropertyInfo rtv = tex == null ? null : FindProperty(tex.PropertyType, "Rtv");
                if (tex == null || rtv == null)
                    return null;
                ParameterExpression gb = Expression.Parameter(typeof(object));
                var texVar = Expression.Variable(tex.PropertyType, "tex");
                Expression getTex = Expression.Assign(texVar, Expression.Property(Expression.Convert(gb, gbuffer), tex));
                Expression rtvExpr = Expression.Property(texVar, rtv);
                Expression body = Expression.Block(new[] { texVar },
                    getTex,
                    Expression.Condition(Expression.Equal(texVar, Expression.Constant(null, texVar.Type)),
                        Expression.Constant(null, typeof(RenderTargetView)),
                        Expression.Convert(rtvExpr, typeof(RenderTargetView))));
                return Expression.Lambda<Func<object, RenderTargetView>>(body, gb).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, ShaderResourceView> CompileDepthSrv(Type gbuffer)
        {
            if (gbuffer == null)
                return null;
            try
            {
                PropertyInfo rds = FindProperty(gbuffer, "ResolvedDepthStencil");
                PropertyInfo srvDepth = rds == null ? null : FindProperty(rds.PropertyType, "SrvDepth");
                PropertyInfo srv = srvDepth == null ? null : FindProperty(srvDepth.PropertyType, "Srv");
                if (rds == null || srvDepth == null || srv == null)
                    return null;
                ParameterExpression gb = Expression.Parameter(typeof(object));
                Expression sd = Expression.Property(Expression.Property(Expression.Convert(gb, gbuffer), rds), srvDepth);
                Expression e = Expression.Property(sd, srv);
                return Expression.Lambda<Func<object, ShaderResourceView>>(Expression.Convert(e, typeof(ShaderResourceView)), gb).Compile();
            }
            catch
            {
                return null;
            }
        }

        static PropertyInfo FindProperty(Type type, string name)
        {
            if (type == null) return null;
            PropertyInfo p = type.GetProperty(name, All);
            if (p != null) return p;
            if (type.IsInterface)
            {
                Type[] ifaces = type.GetInterfaces();
                for (int i = 0; i < ifaces.Length; i++)
                {
                    p = ifaces[i].GetProperty(name, All);
                    if (p != null) return p;
                }
            }
            return null;
        }

        static Expression ReadMember(Expression instance, Type type, string name)
        {
            PropertyInfo p = FindProperty(type, name);
            if (p != null && (instance != null || p.GetGetMethod(true).IsStatic))
                return Expression.Property(instance, p);
            FieldInfo f = type.GetField(name, All);
            if (f != null)
                return Expression.Field(instance, f);
            throw new MissingMemberException(type.Name, name);
        }
    }
}