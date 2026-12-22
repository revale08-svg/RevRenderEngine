using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
#if !RENDERBUS_NO_GAME
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRageMath;
using VRageRender.Messages;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#else
using DxDevice = System.Object;
using DxDeviceContext = System.Object;
#endif

namespace RevRenderBus
{
    /// <summary>
    /// Single reflection table for VRage.Render11 internals shared across all plugins.
    /// Verified against Space Engineers 1 VRage.Render11.dll (build b4a6502f / 1.210).
    /// Also invoked offline by tests/BusGate.cs against a real Bin64 copy so game updates
    /// fail a build gate instead of crashing at runtime.
    /// </summary>
    public sealed class Render11Handles
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        // Core types
        public Type Render11Type, CompilerType, ProfileType, RenderContextType, CommonStageType, GBufferType,
                    DepthStencilType, SrvBindableType, ResourceType, BorrowedSrvType, ManagersType, CommonType,
                    ShadowsType, CascadesType, EnvironmentProbeType, BlendStatesType, DepthStatesType,
                    RasterStatesType, SamplerStatesType, RenderingPassType, AtmosphereRendererType,
                    BillboardRendererType, TransparentModelPassType, RenderableProxyType, LightsRenderingType,
                    TransparentModelRendererType, GeometryRendererType, ToneMappingType;

        // Hook targets (each stage degrades independently if missing)
        public MethodInfo ProcessMessageInternal;   // RenderThreadTick
        public MethodInfo RenderingPassBegin;       // MeshPassBegin
        public MethodInfo AtmosphereRenderGBuffer;  // BeforeAtmosphere / AfterAtmosphere
        public MethodInfo BillboardRenderStandard;  // BeforeBillboards / AfterBillboards
        public MethodInfo TransparentProxyRecord;   // TransparentProxyRecord
        public MethodInfo LightsRenderingRender;    // BeforeLighting
        public MethodInfo TransparentModelRendererRender;     // BeforeTransparentGlass (non-instanced)
        public MethodInfo GeometryRendererRenderTransparent;  // BeforeTransparentGlass (instanced)
        public MethodInfo ToneMappingRun;           // AfterTransparent
        public MethodInfo CreateScreenResources, OnDeviceReset, OnDeviceEnd;
        public Action<Action<int, int>> WithViewportResolution;
        public MethodInfo Compile5;                 // ShaderPatcher
        public MethodInfo Compile11;                // Safe compiler (no Debugger.Break)

        // Context, GBuffer, targets & pool
        public PropertyInfo DeviceInstanceProp, DeviceContextProp, ImmediateRC, DeferStateChangeBatchProp;
        public MethodInfo MultisamplingEnabledGet, RenderingPassGetRC, EnqueueUpdateMethod;
        public FieldInfo GBufferMain, GBufferRtvsField, RwTexturesPool, CommonStageSrvs, Render11Settings, SettingsUser, HqDepthField;
        public MethodInfo GBufferDepthStencil, GBuffer0, GBuffer1, GBuffer2, GBufferLBuffer, GBufferLBufferFormat, DepthDsv, DepthSrvDepth, DepthSrvStencil;
        public MethodInfo ResourceSize, SrvBindableGetSrv, BorrowedRelease, BorrowRtv, BorrowDepthStencil;

        // Cache-safe state & draw setters on MyRenderContext / stages
        public MethodInfo GetVs, GetPs, GetCs, GetAllStages, StageSetSrv, StageSetSampler, StageSetSamplers, AllSetCb;
        public MethodInfo CsSetCb;
        public FieldInfo CommonStageCbs, ComputeStageShader, ComputeStageUavs;
        public MethodInfo VsSetShader, PsSetShader, SetBlendState, SetDepthStencilState, SetRasterizerState;
        public MethodInfo SetInputLayout, SetPrimitiveTopology, DrawMethod, DrawInstancedMethod;
        public MethodInfo SetRtv1, SetRtv2, SetRtvsArray, SetRtvNullMethod, SetScreenViewportMethod, CopyResourceMethod;

        // Common engine resources & state singletons
        public MethodInfo FrameConstantsGet, ShadowsGetCascades, CascadesGetArray, CascadesGetCb, CascadesGetCbOld;
        public FieldInfo ManagersShadows, ManagersEnvProbe, ProbeCloseCubemap, ProbeFarCubemap;
        public FieldInfo BlendAdditive, BlendAlphaPremult, DepthTestReadOnly, IgnoreDepthStencil, NocullRasterizer, StandardSamplers, ShadowmapSampler;
        public MethodInfo DefaultDepthStateGet;

        public readonly List<string> MissingCore = new List<string>();
        public readonly List<string> MissingOptional = new List<string>();

        public bool CoreReady { get { return MissingCore.Count == 0; } }

        public static Render11Handles Resolve(Func<string, Type> typeLookup)
        {
            var h = new Render11Handles();
            Func<string, Type> T = n =>
            {
                var t = typeLookup(n);
                if (t == null) h.MissingCore.Add("type " + n);
                return t;
            };
            Func<string, Type> TOpt = n =>
            {
                var t = typeLookup(n);
                if (t == null) h.MissingOptional.Add("type " + n);
                return t;
            };

            h.Render11Type = T("VRageRender.MyRender11");
            h.CompilerType = T("VRageRender.MyShaderCompiler");
            h.ProfileType = T("VRageRender.MyShaderProfile");
            h.RenderContextType = T("VRage.Render11.RenderContext.MyRenderContext");
            h.CommonStageType = T("VRage.Render11.RenderContext.MyCommonStage");
            h.GBufferType = T("VRage.Render11.Resources.MyGBuffer");
            h.DepthStencilType = T("VRage.Render11.Resources.IDepthStencil");
            h.SrvBindableType = T("VRage.Render11.Resources.ISrvBindable");
            h.ResourceType = T("VRage.Render11.Resources.IResource");
            h.BorrowedSrvType = T("VRage.Render11.Resources.IBorrowedSrvTexture");
            h.ManagersType = T("VRage.Render11.Common.MyManagers");
            h.CommonType = T("VRageRender.MyCommon");
            h.ShadowsType = T("VRageRender.MyShadows");
            h.CascadesType = T("VRageRender.MyShadowCascades");
            h.EnvironmentProbeType = T("VRage.Render11.LightingStage.EnvironmentProbe.MyEnvironmentProbe");
            h.BlendStatesType = T("VRage.Render11.Resources.MyBlendStateManager");
            h.DepthStatesType = T("VRage.Render11.Resources.MyDepthStencilStateManager");
            h.RasterStatesType = T("VRage.Render11.Resources.MyRasterizerStateManager");
            h.SamplerStatesType = T("VRage.Render11.Resources.MySamplerStateManager");

            h.RenderingPassType = TOpt("VRageRender.MyRenderingPass");
            h.AtmosphereRendererType = TOpt("VRageRender.MyAtmosphereRenderer");
            h.BillboardRendererType = TOpt("VRageRender.MyBillboardRenderer");
            h.TransparentModelPassType = TOpt("VRageRender.MyTransparentModelPass");
            h.RenderableProxyType = TOpt("VRageRender.MyRenderableProxy");
            h.LightsRenderingType = TOpt("VRage.Render11.LightingStage.MyLightsRendering");
            h.TransparentModelRendererType = TOpt("VRageRender.MyTransparentModelRenderer");
            h.GeometryRendererType = TOpt("VRage.Render11.GeometryStage2.Rendering.MyGeometryRenderer");
            h.ToneMappingType = TOpt("VRageRender.MyToneMapping");

            if (h.MissingCore.Count > 0) return h;

            // Compiler
            h.Compile5 = h.CompilerType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "Compile" && m.GetParameters().Length == 5 &&
                m.GetParameters()[0].ParameterType == typeof(string) && m.ReturnType == typeof(byte[]));
            h.Compile11 = h.CompilerType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "Compile" && m.GetParameters().Length == 11 && m.ReturnType == typeof(byte[]));

            // Render11 globals
            h.DeviceInstanceProp = h.Render11Type.GetProperty("DeviceInstance", All);
            const BindingFlags device = BindingFlags.Static | BindingFlags.NonPublic;
            h.CreateScreenResources = h.Render11Type.GetMethod("CreateScreenResources", device, null, Type.EmptyTypes, null);
            h.OnDeviceReset = h.Render11Type.GetMethod("OnDeviceReset", device, null, Type.EmptyTypes, null);
            h.OnDeviceEnd = h.Render11Type.GetMethod("OnDeviceEnd", device, null, Type.EmptyTypes, null);
            var viewport = h.Render11Type.GetProperty("ViewportResolution", device);
            if (viewport != null)
            {
                try
                {
                    var size = Expression.Variable(viewport.PropertyType);
                    var notify = Expression.Parameter(typeof(Action<int, int>));
                    var body = Expression.Block(new[] { size }, Expression.Assign(size, Expression.Property(null, viewport)),
                        Expression.Invoke(notify, Expression.Field(size, "X"), Expression.Field(size, "Y")));
                    h.WithViewportResolution = Expression.Lambda<Action<Action<int, int>>>(body, notify).Compile();
                }
                catch (Exception ex) { h.MissingOptional.Add("ViewportResolution getter: " + ex.Message); }
            }
            h.ImmediateRC = h.Render11Type.GetProperty("RC", All);
            h.DeferStateChangeBatchProp = h.Render11Type.GetProperty("DeferStateChangeBatch", All);
            h.EnqueueUpdateMethod = h.Render11Type.GetMethods(All).FirstOrDefault(m =>
                m.Name == "EnqueueUpdate" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Action));
            h.MultisamplingEnabledGet = h.Render11Type.GetMethod("get_MultisamplingEnabled", All);
            h.Render11Settings = h.Render11Type.GetField("Settings", All);
            h.SettingsUser = h.Render11Settings == null ? null : h.Render11Settings.FieldType.GetField("User", All);
            h.HqDepthField = h.SettingsUser == null ? null : h.SettingsUser.FieldType.GetField("HqDepth", All);

            // RenderContext & stages
            h.DeviceContextProp = h.RenderContextType.GetProperty("DeviceContext", All);
            h.GetVs = h.RenderContextType.GetMethod("get_VertexShader", All);
            h.GetPs = h.RenderContextType.GetMethod("get_PixelShader", All);
            h.GetCs = h.RenderContextType.GetMethod("get_ComputeShader", All);
            h.CommonStageCbs = h.CommonStageType.GetField("m_constantBuffers", All);
            h.ComputeStageShader = h.GetCs == null ? null : h.GetCs.ReturnType.GetField("m_computeShader", All);
            h.ComputeStageUavs = h.GetCs == null ? null : h.GetCs.ReturnType.GetField("m_uavs", All);
            h.CsSetCb = h.GetCs == null ? null : h.GetCs.ReturnType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetConstantBuffer" && m.GetParameters().Length == 2 &&
                m.GetParameters()[0].ParameterType == typeof(int) &&
                m.GetParameters()[1].ParameterType.Name == "IConstantBuffer");
            h.GetAllStages = h.RenderContextType.GetMethod("get_AllShaderStages", All);
            h.StageSetSrv = h.CommonStageType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetSrv" && m.GetParameters().Length == 2 &&
                m.GetParameters()[0].ParameterType == typeof(int) && m.GetParameters()[1].ParameterType.Name == "ISrvBindable");
            h.StageSetSampler = h.CommonStageType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetSampler" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType.Name == "ISamplerState");
            h.StageSetSamplers = h.CommonStageType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetSamplers" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType.IsArray);
            h.CommonStageSrvs = h.CommonStageType.GetField("m_srvs", All);

            var allT = h.GetAllStages != null ? h.GetAllStages.ReturnType : null;
            h.AllSetCb = allT == null ? null : allT.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetConstantBuffer" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType.Name == "IConstantBuffer");

#if !RENDERBUS_NO_GAME
            h.VsSetShader = h.GetVs == null ? null : h.GetVs.ReturnType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "Set" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(VertexShader));
            h.PsSetShader = h.GetPs == null ? null : h.GetPs.ReturnType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "Set" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(PixelShader));
            h.SetInputLayout = h.RenderContextType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetInputLayout" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(InputLayout));
#else
            h.VsSetShader = h.GetVs == null ? null : h.GetVs.ReturnType.GetMethods(All).FirstOrDefault(m => m.Name == "Set" && m.GetParameters().Length == 1);
            h.PsSetShader = h.GetPs == null ? null : h.GetPs.ReturnType.GetMethods(All).FirstOrDefault(m => m.Name == "Set" && m.GetParameters().Length == 1);
            h.SetInputLayout = h.RenderContextType.GetMethods(All).FirstOrDefault(m => m.Name == "SetInputLayout" && m.GetParameters().Length == 1);
#endif
            h.SetBlendState = h.RenderContextType.GetMethods(All).FirstOrDefault(m => m.Name == "SetBlendState" && m.GetParameters().Length == 2);
            h.SetDepthStencilState = h.RenderContextType.GetMethods(All).FirstOrDefault(m => m.Name == "SetDepthStencilState" && m.GetParameters().Length == 2);
            h.SetRasterizerState = h.RenderContextType.GetMethods(All).FirstOrDefault(m => m.Name == "SetRasterizerState" && m.GetParameters().Length == 1);
            h.SetPrimitiveTopology = h.RenderContextType.GetMethods(All).FirstOrDefault(m => m.Name == "SetPrimitiveTopology" && m.GetParameters().Length == 1);
            h.DrawMethod = h.RenderContextType.GetMethods(All).FirstOrDefault(m => m.Name == "Draw" && m.GetParameters().Length == 2);
            h.DrawInstancedMethod = h.RenderContextType.GetMethods(All).FirstOrDefault(m => m.Name == "DrawInstanced" && m.GetParameters().Length == 4);
            h.SetRtv1 = h.RenderContextType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetRtv" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "IRtvBindable");
            h.SetRtv2 = h.RenderContextType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetRtv" && m.GetParameters().Length == 2 &&
                m.GetParameters()[0].ParameterType.Name == "IDsvBindable" && m.GetParameters()[1].ParameterType.Name == "IRtvBindable");
            h.SetRtvsArray = h.RenderContextType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "SetRtvs" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray);
            h.SetRtvNullMethod = h.RenderContextType.GetMethod("SetRtvNull", All, null, Type.EmptyTypes, null);
            h.SetScreenViewportMethod = h.RenderContextType.GetMethod("SetScreenViewport", All, null, Type.EmptyTypes, null);
            h.CopyResourceMethod = h.RenderContextType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "CopyResource" && m.GetParameters().Length == 2 &&
                m.GetParameters()[0].ParameterType.Name == "IResource" && m.GetParameters()[1].ParameterType.Name == "IResource");

            // GBuffer & texture pool
            h.GBufferMain = h.GBufferType.GetField("Main", All);
            h.GBufferRtvsField = h.GBufferType.GetField("GbufferRtvs", All);
            h.GBufferDepthStencil = h.GBufferType.GetMethod("get_DepthStencil", All);
            h.GBuffer0 = h.GBufferType.GetMethod("get_GBuffer0", All);
            h.GBuffer1 = h.GBufferType.GetMethod("get_GBuffer1", All);
            h.GBuffer2 = h.GBufferType.GetMethod("get_GBuffer2", All);
            h.GBufferLBuffer = h.GBufferType.GetMethod("get_LBuffer", All);
            h.GBufferLBufferFormat = h.GBufferType.GetMethod("get_LBufferFormat", All);
            h.DepthDsv = h.DepthStencilType.GetMethod("get_Dsv", All);
            h.DepthSrvDepth = h.DepthStencilType.GetMethod("get_SrvDepth", All);
            h.DepthSrvStencil = h.DepthStencilType.GetMethod("get_SrvStencil", All);
            h.ResourceSize = h.ResourceType.GetMethod("get_Size", All);
            h.SrvBindableGetSrv = h.SrvBindableType.GetMethod("get_Srv", All);
            h.BorrowedRelease = h.BorrowedSrvType.GetMethod("Release", All, null, Type.EmptyTypes, null);
            h.RwTexturesPool = h.ManagersType.GetField("RwTexturesPool", All);
            h.BorrowRtv = h.RwTexturesPool == null ? null : h.RwTexturesPool.FieldType.GetMethods(All).FirstOrDefault(m => m.Name == "BorrowRtv" && m.GetParameters().Length == 4);
            h.BorrowDepthStencil = h.RwTexturesPool == null ? null : h.RwTexturesPool.FieldType.GetMethods(All).FirstOrDefault(m => m.Name == "BorrowDepthStencil" && m.GetParameters().Length == 6);

            // Common engine states & shadows
            h.FrameConstantsGet = h.CommonType.GetMethod("get_FrameConstants", All);
            h.ManagersShadows = h.ManagersType.GetField("Shadows", All);
            h.ManagersEnvProbe = h.ManagersType.GetField("EnvironmentProbe", All);
            h.ProbeCloseCubemap = h.EnvironmentProbeType.GetField("CloseCubemapFinal", All);
            h.ProbeFarCubemap = h.EnvironmentProbeType.GetField("FarCubemapFinal", All);
            h.ShadowsGetCascades = h.ShadowsType.GetMethod("get_ShadowCascades", All);
            h.CascadesGetArray = h.CascadesType.GetMethod("get_CascadeShadowmapArray", All);
            h.CascadesGetCb = h.CascadesType.GetMethod("get_CascadeConstantBuffer", All);
            h.CascadesGetCbOld = h.CascadesType.GetMethod("get_CascadeConstantBufferOld", All);
            h.BlendAdditive = h.BlendStatesType.GetField("BlendAdditive", All);
            h.BlendAlphaPremult = h.BlendStatesType.GetField("BlendAlphaPremult", All);
            h.DefaultDepthStateGet = h.DepthStatesType.GetMethod("get_DefaultDepthState", All);
            h.DepthTestReadOnly = h.DepthStatesType.GetField("DepthTestReadOnly", All);
            h.IgnoreDepthStencil = h.DepthStatesType.GetField("IgnoreDepthStencil", All);
            h.NocullRasterizer = h.RasterStatesType.GetField("NocullRasterizerState", All);
            h.StandardSamplers = h.SamplerStatesType.GetField("StandardSamplers", All);
            h.ShadowmapSampler = h.SamplerStatesType.GetField("Shadowmap", All);

            // Hook targets
            h.ProcessMessageInternal = h.Render11Type.GetMethods(All).FirstOrDefault(m =>
                m.Name == "ProcessMessageInternal" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(int));
            h.RenderingPassBegin = h.RenderingPassType == null ? null : h.RenderingPassType.GetMethod("Begin", All, null, Type.EmptyTypes, null);
            h.RenderingPassGetRC = h.RenderingPassType == null ? null : h.RenderingPassType.GetMethod("get_RC", All);
            h.AtmosphereRenderGBuffer = h.AtmosphereRendererType == null ? null : h.AtmosphereRendererType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "RenderGBuffer" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == h.RenderContextType);
            h.BillboardRenderStandard = h.BillboardRendererType == null ? null : h.BillboardRendererType.GetMethods(All).FirstOrDefault(m =>
                m.Name == "RenderStandard" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == h.RenderContextType);
            h.TransparentProxyRecord = h.TransparentModelPassType == null || h.RenderableProxyType == null ? null :
                h.TransparentModelPassType.GetMethods(All).FirstOrDefault(m =>
                    m.Name == "RecordCommandsInternal" && m.DeclaringType == h.TransparentModelPassType &&
                    m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == h.RenderableProxyType);
            h.LightsRenderingRender = h.LightsRenderingType == null ? null :
                h.LightsRenderingType.GetMethods(All).FirstOrDefault(m =>
                    m.Name == "Render" && m.GetParameters().Length == 4 &&
                    m.GetParameters()[0].ParameterType == h.RenderContextType);
            h.TransparentModelRendererRender = h.TransparentModelRendererType == null ? null :
                h.TransparentModelRendererType.GetMethods(All).FirstOrDefault(m =>
                    m.Name == "Render" && m.GetParameters().Length == 2 &&
                    m.GetParameters()[0].ParameterType == h.RenderContextType);
            h.GeometryRendererRenderTransparent = h.GeometryRendererType == null ? null :
                h.GeometryRendererType.GetMethods(All).FirstOrDefault(m =>
                    m.Name == "RenderTransparent" && m.GetParameters().Length == 1 &&
                    m.GetParameters()[0].ParameterType == h.RenderContextType);
            h.ToneMappingRun = h.ToneMappingType == null ? null :
                h.ToneMappingType.GetMethods(All).FirstOrDefault(m =>
                    m.Name == "Run" && m.GetParameters().Length >= 1 &&
                    m.GetParameters()[0].ParameterType == h.SrvBindableType);

            Action<string, object, bool> check = (label, member, required) =>
            {
                if (member != null) return;
                if (required) h.MissingCore.Add(label);
                else h.MissingOptional.Add(label);
            };

            check("MyShaderCompiler.Compile(5)", h.Compile5, true);
            check("MyShaderCompiler.Compile(11)", h.Compile11, true);
            check("MyRender11.DeviceInstance", h.DeviceInstanceProp, true);
            check("MyRender11.MultisamplingEnabled", h.MultisamplingEnabledGet, true);
            check("MyRenderContext.DeviceContext", h.DeviceContextProp, true);
            check("MyRenderContext.VertexShader", h.GetVs, true);
            check("MyRenderContext.PixelShader", h.GetPs, true);
            check("MyRenderContext.AllShaderStages", h.GetAllStages, true);
            check("MyCommonStage.SetSrv(int, ISrvBindable)", h.StageSetSrv, true);
            check("MyCommonStage.m_srvs", h.CommonStageSrvs, true);
            check("MyAllShaderStages.SetConstantBuffer(int, IConstantBuffer)", h.AllSetCb, true);
            check("MyRenderContext.SetRtv(IRtvBindable)", h.SetRtv1, true);
            check("MyRenderContext.SetRtv(IDsvBindable, IRtvBindable)", h.SetRtv2, true);
            check("MyRenderContext.SetRtvNull()", h.SetRtvNullMethod, true);
            check("MyRenderContext.SetScreenViewport()", h.SetScreenViewportMethod, true);
            check("MyRenderContext.CopyResource(IResource, IResource)", h.CopyResourceMethod, true);
            check("MyGBuffer.Main", h.GBufferMain, true);
            check("MyGBuffer.DepthStencil", h.GBufferDepthStencil, true);
            check("MyGBuffer.LBuffer", h.GBufferLBuffer, true);
            check("MyGBuffer.LBufferFormat", h.GBufferLBufferFormat, true);
            check("IDepthStencil.Dsv", h.DepthDsv, true);
            check("IDepthStencil.SrvDepth", h.DepthSrvDepth, true);
            check("IDepthStencil.SrvStencil", h.DepthSrvStencil, true);
            check("IResource.Size", h.ResourceSize, true);
            check("ISrvBindable.Srv", h.SrvBindableGetSrv, true);
            check("IBorrowedSrvTexture.Release()", h.BorrowedRelease, true);
            check("MyManagers.RwTexturesPool", h.RwTexturesPool, true);
            check("RwTexturesPool.BorrowRtv(4)", h.BorrowRtv, true);
            check("RwTexturesPool.BorrowDepthStencil(6)", h.BorrowDepthStencil, true);
            check("MyRender11.Settings.User.HqDepth", h.HqDepthField, true);

            // Optional per-stage hooks & convenience state handles
            check("MyRender11.ProcessMessageInternal(2)", h.ProcessMessageInternal, false);
            check("MyRenderingPass.Begin()", h.RenderingPassBegin, false);
            check("MyRenderingPass.RC", h.RenderingPassGetRC, false);
            check("MyAtmosphereRenderer.RenderGBuffer(rc)", h.AtmosphereRenderGBuffer, false);
            check("MyBillboardRenderer.RenderStandard(rc, depthRead)", h.BillboardRenderStandard, false);
            check("MyTransparentModelPass.RecordCommandsInternal(proxy)", h.TransparentProxyRecord, false);
            check("MyLightsRendering.Render(4)", h.LightsRenderingRender, false);
            check("MyRender11.RC", h.ImmediateRC, false);
            check("MyRender11.CreateScreenResources()", h.CreateScreenResources, false);
            check("MyRender11.OnDeviceReset()", h.OnDeviceReset, false);
            check("MyRender11.OnDeviceEnd()", h.OnDeviceEnd, false);
            check("MyRender11.ViewportResolution.X/Y", h.WithViewportResolution, false);
            check("MyRender11.DeferStateChangeBatch", h.DeferStateChangeBatchProp, false);
            check("MyRender11.EnqueueUpdate(Action)", h.EnqueueUpdateMethod, false);
            check("MyTransparentModelRenderer.Render(rc, handle)", h.TransparentModelRendererRender, false);
            check("MyGeometryRenderer.RenderTransparent(rc)", h.GeometryRendererRenderTransparent, false);
            check("MyToneMapping.Run(src, ...)", h.ToneMappingRun, false);
            check("MyGBuffer.GBuffer0", h.GBuffer0, false);
            check("MyGBuffer.GBuffer1", h.GBuffer1, false);
            check("MyGBuffer.GBuffer2", h.GBuffer2, false);
            check("MyGBuffer.GbufferRtvs", h.GBufferRtvsField, false);
            check("MyRenderContext.SetRtvs(RenderTargetView[])", h.SetRtvsArray, false);
            check("MyShadowCascades.CascadeConstantBufferOld", h.CascadesGetCbOld, false);
            check("MyRenderContext.ComputeShader", h.GetCs, false);
            check("MyCommonStage.m_constantBuffers", h.CommonStageCbs, false);
            check("MyComputeStage.m_computeShader", h.ComputeStageShader, false);
            check("MyComputeStage.m_uavs", h.ComputeStageUavs, false);
            check("MyComputeStage.SetConstantBuffer(int, IConstantBuffer)", h.CsSetCb, false);

            return h;
        }

        // ------------------------------------------------------------------ runtime helpers

        // Per-thread reflection-invoke scratch arrays: MethodInfo.Invoke copies args before the call, so a
        // thread-local array can be reused; references are always nulled afterwards so nothing is retained.
        [ThreadStatic] static object[] _scratch1;
        [ThreadStatic] static object[] _scratch2;
        [ThreadStatic] static object[] _scratch4;
        [ThreadStatic] static object[] _scratch6;
        static readonly object[] SmallInts = BuildSmallInts();
        static readonly object BoxedTrue = true;
        static readonly object BoxedFalse = false;

        static object[] BuildSmallInts()
        {
            var a = new object[256];
            for (int i = 0; i < a.Length; i++) a[i] = i;
            return a;
        }

        /// <summary>Boxes small non-negative ints from a shared cache (slots, 0/1 flags) to avoid per-call boxing.</summary>
        internal static object BoxInt(int v)
        {
            return (uint)v < 256u ? SmallInts[v] : (object)v;
        }

        static object Call1(MethodInfo m, object target, object a)
        {
            var s = _scratch1;
            _scratch1 = null;
            if (s == null) s = new object[1];
            s[0] = a;
            try { return m.Invoke(target, s); }
            finally { s[0] = null; _scratch1 = s; }
        }

        static object Call2(MethodInfo m, object target, object a, object b)
        {
            var s = _scratch2;
            _scratch2 = null;
            if (s == null) s = new object[2];
            s[0] = a; s[1] = b;
            try { return m.Invoke(target, s); }
            finally { s[0] = null; s[1] = null; _scratch2 = s; }
        }

        static object Call4(MethodInfo m, object target, object a, object b, object c, object d)
        {
            var s = _scratch4;
            _scratch4 = null;
            if (s == null) s = new object[4];
            s[0] = a; s[1] = b; s[2] = c; s[3] = d;
            try { return m.Invoke(target, s); }
            finally { s[0] = null; s[1] = null; s[2] = null; s[3] = null; _scratch4 = s; }
        }

        static object Call6(MethodInfo m, object target, object a, object b, object c, object d, object e, object f)
        {
            var s = _scratch6;
            _scratch6 = null;
            if (s == null) s = new object[6];
            s[0] = a; s[1] = b; s[2] = c; s[3] = d; s[4] = e; s[5] = f;
            try { return m.Invoke(target, s); }
            finally { s[0] = null; s[1] = null; s[2] = null; s[3] = null; s[4] = null; s[5] = null; _scratch6 = s; }
        }

        /// <summary>Cached open-static getter delegate (falls back to PropertyInfo.GetValue for value-type or odd properties).</summary>
        sealed class StaticGetter
        {
            public readonly PropertyInfo Src;
            public readonly Func<object> Fn;

            public StaticGetter(PropertyInfo p)
            {
                Src = p;
                Func<object> fn = null;
                var get = p.GetGetMethod(true);
                if (get != null && get.IsStatic && get.GetParameters().Length == 0 && !p.PropertyType.IsValueType)
                {
                    try { fn = (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), get); }
                    catch (ArgumentException) { fn = null; }
                }
                Fn = fn ?? (() => p.GetValue(null, null));
            }
        }

        /// <summary>Cached static bool getter delegate so IsMsaa() never boxes on the stage-dispatch hot path.</summary>
        sealed class StaticBoolGetter
        {
            public readonly MethodInfo Src;
            public readonly Func<bool> Fn;

            public StaticBoolGetter(MethodInfo m)
            {
                Src = m;
                Func<bool> fn = null;
                if (m.IsStatic && m.GetParameters().Length == 0 && m.ReturnType == typeof(bool))
                {
                    try { fn = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), m); }
                    catch (ArgumentException) { fn = null; }
                }
                Fn = fn ?? (() => (bool)m.Invoke(null, null));
            }
        }

        StaticGetter _deviceGetter;
        StaticGetter _deferGetter;
        StaticBoolGetter _msaaGetter;

        object GetDeviceObject()
        {
            var p = DeviceInstanceProp;
            if (p == null) return null;
            var g = _deviceGetter;
            if (g == null || !ReferenceEquals(g.Src, p)) { g = new StaticGetter(p); _deviceGetter = g; }
            return g.Fn();
        }

        public DxDevice GetDevice()
        {
            return GetDeviceObject() as DxDevice;
        }

        /// <summary>Native ID3D11Device pointer used to detect device reset/recreation (IntPtr.Zero when unavailable).</summary>
        public IntPtr GetDeviceNativePointer()
        {
#if !RENDERBUS_NO_GAME
            var dev = GetDevice();
            return dev != null ? dev.NativePointer : IntPtr.Zero;
#else
            return IntPtr.Zero;
#endif
        }

        public object GetImmediateRC()
        {
            return ImmediateRC == null ? null : ImmediateRC.GetValue(null, null);
        }

        public bool IsDeferringStateChanges()
        {
            var p = DeferStateChangeBatchProp;
            if (p == null) return false;
            var g = _deferGetter;
            if (g == null || !ReferenceEquals(g.Src, p)) { g = new StaticGetter(p); _deferGetter = g; }
            return g.Fn() != null;
        }

        public bool EnqueueRenderUpdate(Action action)
        {
            if (action == null || EnqueueUpdateMethod == null) return false;
            Call1(EnqueueUpdateMethod, null, action);
            return true;
        }

        public bool IsMsaa()
        {
            var m = MultisamplingEnabledGet;
            if (m == null) return false;
            var g = _msaaGetter;
            if (g == null || !ReferenceEquals(g.Src, m)) { g = new StaticBoolGetter(m); _msaaGetter = g; }
            return g.Fn();
        }

        public DxDeviceContext GetDeviceContext(object rc)
        {
            return rc == null || DeviceContextProp == null ? null : DeviceContextProp.GetValue(rc, null) as DxDeviceContext;
        }

        public object GetGBufferMain() { return GBufferMain == null ? null : GBufferMain.GetValue(null); }
        public object GetGBuffer0(object gb) { return gb == null || GBuffer0 == null ? null : GBuffer0.Invoke(gb, null); }
        public object GetGBuffer1(object gb) { return gb == null || GBuffer1 == null ? null : GBuffer1.Invoke(gb, null); }
        public object GetGBuffer2(object gb) { return gb == null || GBuffer2 == null ? null : GBuffer2.Invoke(gb, null); }
        public object GetLiveDepth(object gb) { return gb == null || GBufferDepthStencil == null ? null : GBufferDepthStencil.Invoke(gb, null); }
        public object GetLiveLBuffer(object gb) { return gb == null || GBufferLBuffer == null ? null : GBufferLBuffer.Invoke(gb, null); }
        public object GetDepthDsv(object depth) { return depth == null || DepthDsv == null ? null : DepthDsv.Invoke(depth, null); }
        public object GetDepthSrvBindable(object depth) { return depth == null || DepthSrvDepth == null ? null : DepthSrvDepth.Invoke(depth, null); }

#if !RENDERBUS_NO_GAME
        public RenderTargetView[] GetGBufferRtvs(object gb)
        {
            return gb == null || GBufferRtvsField == null ? null : GBufferRtvsField.GetValue(gb) as RenderTargetView[];
        }

        public void SetRtvs(object rc, RenderTargetView[] rtvs)
        {
            if (rc != null && SetRtvsArray != null)
                Call1(SetRtvsArray, rc, rtvs);
        }

        public object BorrowRtvCopy(object rc, object srcRtv, Format format, string tag)
        {
            if (rc == null || srcRtv == null || RwTexturesPool == null || BorrowRtv == null || CopyResourceMethod == null)
                return null;
            object pool = RwTexturesPool.GetValue(null);
            object copy = Call4(BorrowRtv, pool, tag, format, BoxInt(1), BoxInt(0));
            Call2(CopyResourceMethod, rc, srcRtv, copy);
            return copy;
        }

        public ShaderResourceView GetRawSrv(object srvBindable)
        {
            return srvBindable == null || SrvBindableGetSrv == null ? null : SrvBindableGetSrv.Invoke(srvBindable, null) as ShaderResourceView;
        }

        public ShaderResourceView GetLiveDepthRawSrv(object depth)
        {
            return GetRawSrv(GetDepthSrvBindable(depth));
        }

        public void SetShaders(object rc, VertexShader vs, PixelShader ps)
        {
            Call1(VsSetShader, GetVs.Invoke(rc, null), vs);
            Call1(PsSetShader, GetPs.Invoke(rc, null), ps);
        }

        public void SetTopologyAndLayout(object rc, PrimitiveTopology topo, InputLayout layout)
        {
            Call1(SetInputLayout, rc, layout);
            Call1(SetPrimitiveTopology, rc, topo);
        }

        public void SetBlendAdditive(object rc) { Call2(SetBlendState, rc, BlendAdditive.GetValue(null), null); }
        public void SetBlendAlphaPremult(object rc) { Call2(SetBlendState, rc, BlendAlphaPremult.GetValue(null), null); }
        public void SetDepthDefault(object rc) { Call2(SetDepthStencilState, rc, DefaultDepthStateGet.Invoke(null, null), BoxInt(0)); }
        public void SetDepthReadOnly(object rc) { Call2(SetDepthStencilState, rc, DepthTestReadOnly.GetValue(null), BoxInt(0)); }
        public void SetDepthIgnore(object rc) { Call2(SetDepthStencilState, rc, IgnoreDepthStencil.GetValue(null), BoxInt(0)); }
        public void SetRasterNocull(object rc) { Call1(SetRasterizerState, rc, NocullRasterizer.GetValue(null)); }
#endif

        public void SetScreenViewport(object rc) { SetScreenViewportMethod.Invoke(rc, null); }
        public void SetRtv(object rc, object lbuffer) { Call1(SetRtv1, rc, lbuffer); }
        public void SetRtv(object rc, object dsv, object lbuffer) { Call2(SetRtv2, rc, dsv, lbuffer); }
        public void SetRtvNull(object rc) { SetRtvNullMethod.Invoke(rc, null); }
        public void SetFrameConstants(object rc) { Call2(AllSetCb, GetAllStages.Invoke(rc, null), BoxInt(0), FrameConstantsGet.Invoke(null, null)); }
        public void SetStandardPsSamplers(object rc) { Call2(StageSetSamplers, GetPs.Invoke(rc, null), BoxInt(0), StandardSamplers.GetValue(null)); }
        public void SetPsSrv(object rc, int slot, object srvBindable) { Call2(StageSetSrv, GetPs.Invoke(rc, null), BoxInt(slot), srvBindable); }
        public void SetVsSrv(object rc, int slot, object srvBindable) { Call2(StageSetSrv, GetVs.Invoke(rc, null), BoxInt(slot), srvBindable); }
        public void Draw(object rc, int vertexCount, int startVertex) { Call2(DrawMethod, rc, BoxInt(vertexCount), BoxInt(startVertex)); }
        public void DrawInstanced(object rc, int vertexCountPerInstance, int instanceCount, int startVertex, int startInstance)
        {
            Call4(DrawInstancedMethod, rc, BoxInt(vertexCountPerInstance), BoxInt(instanceCount), BoxInt(startVertex), BoxInt(startInstance));
        }

        public object BorrowSceneCopy(object rc, object lbuffer, string tag)
        {
            object gb = GetGBufferMain();
            object format = GBufferLBufferFormat.Invoke(gb, null);
            object pool = RwTexturesPool.GetValue(null);
            object copy = Call4(BorrowRtv, pool, tag, format, BoxInt(1), BoxInt(0));
            Call2(CopyResourceMethod, rc, lbuffer, copy);
            return copy;
        }

        public object BorrowDepthCopy(object rc, object depthStencil, string tag)
        {
            object pool = RwTexturesPool.GetValue(null);
#if !RENDERBUS_NO_GAME
            var size = (Vector2I)ResourceSize.Invoke(depthStencil, null);
            int sx = size.X, sy = size.Y;
#else
            object sizeObj = ResourceSize.Invoke(depthStencil, null);
            int sx = (int)sizeObj.GetType().GetField("X").GetValue(sizeObj);
            int sy = (int)sizeObj.GetType().GetField("Y").GetValue(sizeObj);
#endif
            bool hq = (bool)HqDepthField.GetValue(SettingsUser.GetValue(Render11Settings.GetValue(null)));
            object copy = Call6(BorrowDepthStencil, pool, tag, BoxInt(sx), BoxInt(sy), hq ? BoxedTrue : BoxedFalse, BoxInt(1), BoxInt(0));
            Call2(CopyResourceMethod, rc, depthStencil, copy);
            return copy;
        }

        public void ReleaseBorrowed(object borrowed)
        {
            if (borrowed != null && BorrowedRelease != null)
                BorrowedRelease.Invoke(borrowed, null);
        }

        /// <summary>
        /// Unbinds the live depth/stencil SRVs from VS and PS through VRage's own MyCommonStage cache
        /// before binding DepthStencil.Dsv for writing (prevents D3D11 silent unbind desyncing m_srvs).
        /// </summary>
        public void UnbindDepthFromStages(object rc, object depth)
        {
            if (rc == null || depth == null || CommonStageSrvs == null) return;
            object a = DepthSrvDepth.Invoke(depth, null);
            object b = DepthSrvStencil.Invoke(depth, null);
            object da = a == null ? null : SrvBindableGetSrv.Invoke(a, null);
            object db = b == null ? null : SrvBindableGetSrv.Invoke(b, null);
            UnreadStage(GetPs.Invoke(rc, null), da, db);
            UnreadStage(GetVs.Invoke(rc, null), da, db);
        }

        /// <summary>
        /// Unbinds GBuffer0/1/2 SRVs from VS and PS through VRage's own MyCommonStage cache
        /// before binding MyGBuffer.Main.GbufferRtvs as MRT render targets (prevents D3D11
        /// OM/PS SRV-RTV hazard and stale MyCommonStage.m_srvs cache in MyLightsRendering.Render).
        /// </summary>
        public void UnbindGBufferFromStages(object rc, object gb)
        {
            if (rc == null || gb == null || CommonStageSrvs == null || SrvBindableGetSrv == null) return;
            object g0 = GetGBuffer0(gb);
            object g1 = GetGBuffer1(gb);
            object g2 = GetGBuffer2(gb);
            object s0 = g0 == null ? null : SrvBindableGetSrv.Invoke(g0, null);
            object s1 = g1 == null ? null : SrvBindableGetSrv.Invoke(g1, null);
            object s2 = g2 == null ? null : SrvBindableGetSrv.Invoke(g2, null);
            UnreadStage3(GetPs.Invoke(rc, null), s0, s1, s2);
            UnreadStage3(GetVs.Invoke(rc, null), s0, s1, s2);
        }

        void UnreadStage3(object stage, object a, object b, object c)
        {
            var cache = CommonStageSrvs.GetValue(stage) as Array;
            if (cache == null) return;
            for (int i = 0; i < cache.Length; i++)
            {
                object cur = cache.GetValue(i);
                if (cur != null && (ReferenceEquals(cur, a) || ReferenceEquals(cur, b) || ReferenceEquals(cur, c)))
                    Call2(StageSetSrv, stage, BoxInt(i), null);
            }
        }

        void UnreadStage(object stage, object da, object db)
        {
            var cache = CommonStageSrvs.GetValue(stage) as Array;
            if (cache == null) return;
            for (int i = 0; i < cache.Length; i++)
            {
                object cur = cache.GetValue(i);
                if (cur != null && (ReferenceEquals(cur, da) || ReferenceEquals(cur, db)))
                    Call2(StageSetSrv, stage, BoxInt(i), null);
            }
        }

        int _computeResyncCompiled;
        Func<object, object> _getCsFn;
        Func<object, Array> _getCommonCbsFn;
        Func<object, Array> _getCommonSrvsFn;
        Func<object, Array> _getComputeUavsFn;
        Action<object> _clearComputeShaderFn;
        Func<object> _getFrameConstantsFn;
        Action<object, int, object> _csSetCbFn;

        /// <summary>
        /// Compiles zero-alloc delegates for <see cref="ResyncComputeFrameConstants"/> once against the resolved
        /// VRage.Render11 (or test double) reflection handles. Publishes with a release fence so concurrent
        /// render-scheduler worker threads (PUL-92) never observe half-initialized delegates on Frame 1.
        /// </summary>
        public bool CompileComputeResyncDelegates()
        {
            _getCsFn = BuildInstanceGetter(GetCs);
            _getCommonCbsFn = BuildArrayFieldGetter(CommonStageCbs);
            _getCommonSrvsFn = BuildArrayFieldGetter(CommonStageSrvs);
            _getComputeUavsFn = BuildArrayFieldGetter(ComputeStageUavs);
            _clearComputeShaderFn = BuildFieldResetter(ComputeStageShader);
            _getFrameConstantsFn = BuildStaticGetter(FrameConstantsGet);
            _csSetCbFn = BuildStageSetCb(CsSetCb);
            System.Threading.Volatile.Write(ref _computeResyncCompiled, 1);
            return _getCsFn != null && _getCommonCbsFn != null && _getCommonSrvsFn != null
                && _getComputeUavsFn != null && _clearComputeShaderFn != null
                && _getFrameConstantsFn != null && _csSetCbFn != null;
        }

        static Func<object, object> BuildInstanceGetter(MethodInfo m)
        {
            if (m == null || m.DeclaringType == null) return null;
            try
            {
                var p = Expression.Parameter(typeof(object), "o");
                return Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Call(Expression.Convert(p, m.DeclaringType), m), typeof(object)), p).Compile();
            }
            catch { return o => m.Invoke(o, null); }
        }

        static Func<object, Array> BuildArrayFieldGetter(FieldInfo f)
        {
            if (f == null || f.DeclaringType == null) return null;
            try
            {
                var p = Expression.Parameter(typeof(object), "o");
                return Expression.Lambda<Func<object, Array>>(
                    Expression.Convert(Expression.Field(Expression.Convert(p, f.DeclaringType), f), typeof(Array)), p).Compile();
            }
            catch { return o => f.GetValue(o) as Array; }
        }

        static Action<object> BuildFieldResetter(FieldInfo f)
        {
            if (f == null || f.DeclaringType == null) return null;
            try
            {
                var p = Expression.Parameter(typeof(object), "o");
                var field = Expression.Field(Expression.Convert(p, f.DeclaringType), f);
                return Expression.Lambda<Action<object>>(
                    Expression.Assign(field, Expression.Default(f.FieldType)), p).Compile();
            }
            catch { return o => f.SetValue(o, null); }
        }

        static Func<object> BuildStaticGetter(MethodInfo m)
        {
            if (m == null) return null;
            try
            {
                return Expression.Lambda<Func<object>>(
                    Expression.Convert(Expression.Call(m), typeof(object))).Compile();
            }
            catch { return () => m.Invoke(null, null); }
        }

        static Action<object, int, object> BuildStageSetCb(MethodInfo m)
        {
            if (m == null || m.DeclaringType == null) return null;
            var pars = m.GetParameters();
            if (pars.Length != 2) return null;
            try
            {
                var pStage = Expression.Parameter(typeof(object), "stage");
                var pSlot = Expression.Parameter(typeof(int), "slot");
                var pCb = Expression.Parameter(typeof(object), "cb");
                return Expression.Lambda<Action<object, int, object>>(
                    Expression.Call(
                        Expression.Convert(pStage, m.DeclaringType),
                        m,
                        pSlot,
                        Expression.Convert(pCb, pars[1].ParameterType)),
                    pStage, pSlot, pCb).Compile();
            }
            catch { return (st, sl, cb) => Call2(m, st, BoxInt(sl), cb); }
        }

        /// <summary>
        /// Clears Keen's compute-stage managed CS/CB/UAV/SRV cache and re-binds <c>MyCommon.FrameConstants</c> at slot 0.
        /// Defensive cleanup after subscriber passes that bind raw compute shaders (e.g. HopelessWater GpuSurfDrive).
        /// Uses compiled delegates + Array.Clear so the per-frame hot path allocates 0 bytes.
        /// </summary>
        public void ResyncComputeFrameConstants(object rc, DxDeviceContext ctx)
        {
            if (rc == null) return;
            if (System.Threading.Volatile.Read(ref _computeResyncCompiled) == 0) CompileComputeResyncDelegates();
            object csStage = _getCsFn != null ? _getCsFn(rc) : null;
            if (csStage != null)
            {
                if (_getCommonCbsFn != null)
                {
                    var cbs = _getCommonCbsFn(csStage);
                    if (cbs != null && cbs.Length > 0) Array.Clear(cbs, 0, 1);
                }
                if (_clearComputeShaderFn != null) _clearComputeShaderFn(csStage);
                if (_getComputeUavsFn != null)
                {
                    var uavs = _getComputeUavsFn(csStage);
                    if (uavs != null && uavs.Length > 0) Array.Clear(uavs, 0, uavs.Length);
                }
                if (_getCommonSrvsFn != null)
                {
                    var srvs = _getCommonSrvsFn(csStage);
                    if (srvs != null && srvs.Length > 0) Array.Clear(srvs, 0, srvs.Length);
                }
            }
#if !RENDERBUS_NO_GAME
            if (ctx != null) ctx.ComputeShader.Set(null);
#endif
            object fc = _getFrameConstantsFn != null ? _getFrameConstantsFn() : null;
            if (csStage != null && _csSetCbFn != null && fc != null)
                _csSetCbFn(csStage, 0, fc);
#if !RENDERBUS_NO_GAME
            else if (ctx != null) ctx.ComputeShader.SetConstantBuffer(0, null);
#endif
        }

        public void RestoreCascadeCbOld(object rc)
        {
            if (rc == null || ManagersShadows == null || ShadowsGetCascades == null || CascadesGetCbOld == null) return;
            object shadows = ManagersShadows.GetValue(null);
            if (shadows == null) return;
            object cascades = ShadowsGetCascades.Invoke(shadows, null);
            if (cascades == null) return;
            object cbOld = CascadesGetCbOld.Invoke(cascades, null);
            Call2(AllSetCb, GetAllStages.Invoke(rc, null), BoxInt(4), cbOld);
        }

        public object ResolveProfile(ShaderStageFilter stage)
        {
            if (ProfileType == null) return null;
            string needle = stage == ShaderStageFilter.Vertex ? "vs"
                          : stage == ShaderStageFilter.Pixel ? "ps"
                          : stage == ShaderStageFilter.Compute ? "cs"
                          : "gs";
            string[] names = Enum.GetNames(ProfileType);
            for (int i = 0; i < names.Length; i++)
                if (names[i].ToLowerInvariant().Contains(needle))
                    return Enum.Parse(ProfileType, names[i]);
            int fallback = stage == ShaderStageFilter.Vertex ? 0
                         : stage == ShaderStageFilter.Pixel ? 1
                         : stage == ShaderStageFilter.Compute ? 2 : 3;
            return Enum.ToObject(ProfileType, fallback);
        }

        public byte[] Compile11Safe(string filepath, object macros, object profile, string descriptor, bool invalidateCache, out string error)
        {
            error = null;
            if (Compile11 == null) { error = "MyShaderCompiler.Compile(11) not resolved"; return null; }
#if !RENDERBUS_NO_GAME
            object useMacros = macros ?? new ShaderMacro[0];
#else
            object useMacros = macros ?? new object[0];
#endif
            var args = new object[] { filepath, useMacros, profile, descriptor, true, invalidateCache, false, null, null, false, false };
            try
            {
                var bytes = (byte[])Compile11.Invoke(null, args);
                error = args[7] as string;
                return bytes;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                error = inner.GetType().Name + ": " + inner.Message;
                return null;
            }
        }
    }
}
