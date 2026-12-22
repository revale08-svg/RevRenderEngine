using System;
#if !RENDERBUS_NO_GAME
using SharpDX.Direct3D11;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#else
using DxDeviceContext = System.Object;
#endif

namespace RevRenderBus
{
    public enum RenderStage
    {
        /// <summary>Prefix on MyRender11.ProcessMessageInternal (render thread).</summary>
        RenderThreadTick = 0,
        /// <summary>Postfix on MyRenderingPass.Begin (G-buffer, depth, forward; may be a deferred context).</summary>
        MeshPassBegin = 1,
        /// <summary>Prefix on MyAtmosphereRenderer.RenderGBuffer (after opaque + lighting, before atmosphere &amp; clouds).</summary>
        BeforeAtmosphere = 2,
        /// <summary>Prefix on MyBillboardRenderer.RenderStandard (before standard billboards).</summary>
        BeforeBillboards = 3,
        /// <summary>Postfix on MyBillboardRenderer.RenderStandard (after standard billboards, before scene copy release).</summary>
        AfterBillboards = 4,
        /// <summary>Prefix on MyTransparentModelPass.RecordCommandsInternal (per transparent proxy, before draw).</summary>
        TransparentProxyRecord = 5,
        /// <summary>Postfix on MyTransparentModelPass.RecordCommandsInternal (per transparent proxy, after draw for cleanup).</summary>
        TransparentProxyAfter = 6,
        /// <summary>Prefix on MyLightsRendering.Render (after opaque + SSAO/HBAO, before point/spot/directional lighting).</summary>
        BeforeLighting = 7,
        /// <summary>Postfix on MyAtmosphereRenderer.RenderGBuffer (after planetary atmosphere &amp; clouds, before billboards/OIT).</summary>
        AfterAtmosphere = 8,
        /// <summary>Prefix on MyTransparentModelRenderer.Render and MyGeometryRenderer.RenderTransparent (before transparent glass draws).</summary>
        BeforeTransparentGlass = 9,
        /// <summary>Prefix on MyToneMapping.Run (after OIT &amp; bloom, before HDR-to-LDR tonemapping &amp; FXAA).</summary>
        AfterTransparent = 10,
    }

    [Flags]
    public enum PassNeeds
    {
        None = 0,
        /// <summary>Skip this pass cleanly when MSAA is enabled (does not count as a fault).</summary>
        NonMsaa = 1 << 0,
        /// <summary>Pass may request a shared lit-scene (LBuffer) copy via StageContext.GetSceneCopy().</summary>
        ReadSceneCopy = 1 << 1,
        /// <summary>Pass may request a shared depth copy via StageContext.GetDepthCopy().</summary>
        ReadDepthCopy = 1 << 2,
        /// <summary>Pass binds the live depth buffer for writing; bus unbinds depth SRVs first and resets RTVs before later depth readers.</summary>
        WriteDepth = 1 << 3,
        /// <summary>Pass binds the live LBuffer for writing; bus calls SetRtvNull at stage end.</summary>
        WriteLBuffer = 1 << 4,
        /// <summary>BeforeAtmosphere / AfterAtmosphere: restore b4 = CascadeConstantBufferOld after the stage finishes.</summary>
        RestoreCascadeCbOld = 1 << 5,
        /// <summary>BeforeLighting: pass binds GBuffer0/1/2 RTVs for writing; bus guarantees SetRtvNull before lighting binds GBuffer SRVs.</summary>
        WriteGBuffer = 1 << 6,
    }

    public enum SlotStage
    {
        Vertex = 0,
        Pixel = 1,
        Compute = 2,
    }

    public enum SlotKind
    {
        Srv = 0,     // t#
        Cb = 1,      // b#
        Uav = 2,     // u#
        Sampler = 3, // s#
    }

    [Flags]
    public enum ShaderStageFilter
    {
        None = 0,
        Vertex = 1 << 0,
        Pixel = 1 << 1,
        Compute = 1 << 2,
        Geometry = 1 << 3,
        All = Vertex | Pixel | Compute | Geometry,
    }

    public struct SlotClaim
    {
        public readonly SlotStage Stage;
        public readonly SlotKind Kind;
        public readonly int Slot;
        public readonly string Owner;
        public readonly string Purpose;

        public SlotClaim(SlotStage stage, SlotKind kind, int slot, string owner, string purpose)
        {
            Stage = stage;
            Kind = kind;
            Slot = slot;
            Owner = owner;
            Purpose = purpose;
        }

        public string Tag
        {
            get
            {
                string st = Stage == SlotStage.Vertex ? "VS" : Stage == SlotStage.Pixel ? "PS" : "CS";
                string kd = Kind == SlotKind.Srv ? "t" : Kind == SlotKind.Cb ? "b" : Kind == SlotKind.Uav ? "u" : "s";
                return st + " " + kd + Slot;
            }
        }
    }

    /// <summary>
    /// Stack-allocated per-draw stage context handed to pass callbacks (zero per-frame heap allocation).
    /// Internal VRage.Render11 objects are carried as object so callers never need compile-time refs to VRage.Render11.dll.
    /// </summary>
    public struct StageContext
    {
        public readonly RenderStage Stage;
        /// <summary>VRage.Render11.RenderContext.MyRenderContext (null on RenderThreadTick).</summary>
        public readonly object RenderContext;
        /// <summary>SharpDX.Direct3D11.DeviceContext for this pass (may be deferred on MeshPassBegin).</summary>
        public readonly DxDeviceContext DeviceContext;
        /// <summary>Stage-specific payload: MyRenderMessageBase, MyRenderingPass, depthRead ISrvBindable, MyRenderableProxy, or MyCullResults (BeforeLighting).</summary>
        public readonly object Payload;
        /// <summary>Live MyGBuffer.Main.DepthStencil (IDepthStencil), or null if unavailable.</summary>
        public readonly object DepthStencil;
        /// <summary>Live MyGBuffer.Main.LBuffer (IRtvBindable / ISrvBindable), or null if unavailable.</summary>
        public readonly object LBuffer;
        /// <summary>True when MyRender11.MultisamplingEnabled is active.</summary>
        public readonly bool Msaa;

        readonly Func<object> _getSceneCopy;
        readonly Func<object> _getDepthCopy;
        readonly Action _unbindDepth;

        public StageContext(
            RenderStage stage,
            object renderContext,
            DxDeviceContext deviceContext,
            object payload,
            object depthStencil,
            object lbuffer,
            bool msaa,
            Func<object> getSceneCopy,
            Func<object> getDepthCopy,
            Action unbindDepth)
        {
            Stage = stage;
            RenderContext = renderContext;
            DeviceContext = deviceContext;
            Payload = payload;
            DepthStencil = depthStencil;
            LBuffer = lbuffer;
            Msaa = msaa;
            _getSceneCopy = getSceneCopy;
            _getDepthCopy = getDepthCopy;
            _unbindDepth = unbindDepth;
        }

        /// <summary>
        /// Lazily borrows and copies the lit scene (LBuffer) once for the whole stage invocation.
        /// Returned object is VRage IBorrowedRtvTexture (usable with MyCommonStage.SetSrv or Handles.GetSrv).
        /// Released automatically by the bus when the stage finishes.
        /// </summary>
        public object GetSceneCopy()
        {
            return _getSceneCopy != null ? _getSceneCopy() : null;
        }

        /// <summary>
        /// Lazily borrows and copies the depth buffer once for the whole stage invocation.
        /// Returned object is VRage IBorrowedDepthStencilTexture (IDepthStencil).
        /// Released automatically by the bus when the stage finishes.
        /// </summary>
        public object GetDepthCopy()
        {
            return _getDepthCopy != null ? _getDepthCopy() : null;
        }

        /// <summary>
        /// Unbinds the live depth/stencil SRVs through VRage's own MyCommonStage cache before binding the live DSV for writing.
        /// </summary>
        public void UnbindDepthFromStages()
        {
            if (_unbindDepth != null) _unbindDepth();
        }

        // Raw delegate accessors so the host never boxes StageContext or allocates method-group delegates per pass.
        internal Func<object> GetSceneCopyDelegate { get { return _getSceneCopy; } }
        internal Func<object> GetDepthCopyDelegate { get { return _getDepthCopy; } }
        internal Action UnbindDepthDelegate { get { return _unbindDepth; } }
    }

    internal static class RenderBusWire
    {
        public const string AppDomainKey = "Rev.RenderBus/1";
        public const int Version = 1;
        public const string PackageVersion = "0.4.0";
        public const int StageCount = 11;
    }

    public enum SharedResourceKind
    {
        Texture2D = 0,
        StructuredBuffer = 1,
        ScalarDataOnly = 2,
    }

    /// <summary>
    /// Fixed 15-element object[] transport record for cross-plugin shared GPU resources / scalar state.
    /// BCL + SharpDX types only, so independently loaded plugin assemblies never hit type-identity clashes.
    /// </summary>
    public static class SharedResourceBag
    {
        public const int Length = 15;
        public const int IdxOwner = 0;        // string
        public const int IdxKind = 1;         // int (SharedResourceKind)
        public const int IdxFrameGen = 2;     // long
        public const int IdxDevicePtr = 3;    // IntPtr
        public const int IdxSrvPtr = 4;       // IntPtr
        public const int IdxSrvObject = 5;    // object (SharpDX ShaderResourceView, or null for ScalarDataOnly)
        public const int IdxWidth = 6;        // int
        public const int IdxHeight = 7;       // int
        public const int IdxArrayOrMips = 8;  // int
        public const int IdxDxgiFormat = 9;   // int
        public const int IdxValidX = 10;      // int
        public const int IdxValidY = 11;      // int
        public const int IdxValidW = 12;      // int
        public const int IdxValidH = 13;      // int
        public const int IdxMetadata = 14;    // float[]

        public static object[] Create(
            string owner, SharedResourceKind kind, IntPtr devicePtr, IntPtr srvPtr, object srvObject,
            int width, int height, int arrayOrMipCount, int dxgiFormat,
            int validX, int validY, int validW, int validH, float[] metadata)
        {
            var bag = new object[Length];
            bag[IdxOwner] = owner;
            bag[IdxKind] = (int)kind;
            bag[IdxFrameGen] = 0L;
            bag[IdxDevicePtr] = devicePtr;
            bag[IdxSrvPtr] = srvPtr;
            bag[IdxSrvObject] = srvObject;
            bag[IdxWidth] = width;
            bag[IdxHeight] = height;
            bag[IdxArrayOrMips] = arrayOrMipCount;
            bag[IdxDxgiFormat] = dxgiFormat;
            bag[IdxValidX] = validX;
            bag[IdxValidY] = validY;
            bag[IdxValidW] = validW;
            bag[IdxValidH] = validH;
            bag[IdxMetadata] = metadata;
            return bag;
        }

        /// <summary>
        /// Steady-state zero-allocation refresh: boxed int/IntPtr elements are only replaced when the value changed.
        /// Does not touch bag[IdxFrameGen] (the facade stamps it on publish).
        /// </summary>
        public static void UpdateInPlace(
            object[] bag, string owner, SharedResourceKind kind, IntPtr devicePtr, IntPtr srvPtr, object srvObject,
            int width, int height, int arrayOrMipCount, int dxgiFormat,
            int validX, int validY, int validW, int validH, float[] metadata)
        {
            if (bag == null || bag.Length < Length) throw new ArgumentException("bag must be a SharedResourceBag.Create() array", "bag");
            bag[IdxOwner] = owner;
            SetInt(bag, IdxKind, (int)kind);
            SetPtr(bag, IdxDevicePtr, devicePtr);
            SetPtr(bag, IdxSrvPtr, srvPtr);
            bag[IdxSrvObject] = srvObject;
            SetInt(bag, IdxWidth, width);
            SetInt(bag, IdxHeight, height);
            SetInt(bag, IdxArrayOrMips, arrayOrMipCount);
            SetInt(bag, IdxDxgiFormat, dxgiFormat);
            SetInt(bag, IdxValidX, validX);
            SetInt(bag, IdxValidY, validY);
            SetInt(bag, IdxValidW, validW);
            SetInt(bag, IdxValidH, validH);
            bag[IdxMetadata] = metadata;
        }

        static void SetInt(object[] bag, int idx, int value)
        {
            object cur = bag[idx];
            if (!(cur is int) || (int)cur != value) bag[idx] = value;
        }

        static void SetPtr(object[] bag, int idx, IntPtr value)
        {
            object cur = bag[idx];
            if (!(cur is IntPtr) || (IntPtr)cur != value) bag[idx] = value;
        }
    }

    public static class SharedResourceKeys
    {
        public const string SharedOwner = "RevRenderBus.Shared";
        public const string OpaqueDepthPyramid = "RevRenderEngine/OpaqueDepthPyramid";
        public const string NightSkyState = "RevRenderEngine/NightSkyState";
        public const string SkyCloudOcta = "RevaleWeather/SkyCloudOcta";
        public const string CloudShadowCascade = "RevaleWeather/CloudShadowCascade";
        public const string RoomMask = "RevaleWeather/RoomMask";
        public const string OceanShoreState = "RevaleTidewright/OceanShoreState";
        public const int SlotSkyCloudOcta = 100;
        public const int SlotOpaqueDepthPyramid = 101;
        public const int SlotCloudShadowCascade = 102;
        public const int SlotSharedClampSampler = 13;
    }
}
