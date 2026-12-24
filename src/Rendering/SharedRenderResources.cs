using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRage.FileSystem;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Owns all Direct3D 11 shaders, samplers, constant buffers, resolution-tracked UAV/SRV textures,
    /// and cached cubemap Texture2DArray SRV views for RevRenderEngine.
    /// Safe against SharpDX managed wrapper recreation via NativePointer comparison (SameDevice).
    /// </summary>
    public sealed class SharedRenderResources : IDisposable
    {
        public const int DepthPyramidMips = 5;

        readonly object _lock = new object();
        readonly string _shaderDir;
        readonly Action<string> _log;

        IntPtr _devicePtr = IntPtr.Zero;
        IntPtr _failedDevicePtr = IntPtr.Zero;
        volatile bool _disposed;
        int _initCount;
        string _shaderCacheDir;
        static readonly byte[] CacheMagic = { (byte)'R', (byte)'R', (byte)'E', (byte)'D', (byte)'X', (byte)'B', (byte)'C', 1 };
        static readonly Regex IncludeRegex = new Regex("^\\s*#\\s*include\\s*\"([^\"]+)\"", RegexOptions.Multiline | RegexOptions.Compiled);

        // Compiled shaders
        public ComputeShader DepthPyramidCs { get; private set; }
        public ComputeShader XeGtaoCs { get; private set; }
        public ComputeShader XeGtaoDenoiseCs { get; private set; }
        public ComputeShader ShadowGatherSscsCs { get; private set; }
        public ComputeShader Cmaa2EdgesCs { get; private set; }
        public ComputeShader Cmaa2CandidatesCs { get; private set; }
        public ComputeShader Cmaa2ApplyCs { get; private set; }
        public VertexShader Cmaa2PresentVs { get; private set; }
        public PixelShader Cmaa2PresentPs { get; private set; }
        public ComputeShader TaauResolveCs { get; private set; }
        public VertexShader TaauRcasPresentVs { get; private set; }
        public PixelShader TaauRcasPresentPs { get; private set; }
        public ComputeShader EnvProbePrefilterCs { get; private set; }
        public ComputeShader EnvProbeBlendCs { get; private set; }
        public ComputeShader SkyboxBakeCs { get; private set; }
        public VertexShader StarfieldVs { get; private set; }
        public PixelShader StarfieldPs { get; private set; }
        public ComputeShader SsgiEmissivePrepCs { get; private set; }
        public ComputeShader SsgiSsilvbCs { get; private set; }
        public ComputeShader OpaqueHiZSsrCs { get; private set; }
        public ComputeShader IndirectDenoiseCs { get; private set; }
        public VertexShader IndirectCompositeVs { get; private set; }
        public PixelShader IndirectCompositePs { get; private set; }

        // Static states & samplers
        public SamplerState PointClampSampler { get; private set; }
        public SamplerState LinearClampSampler { get; private set; }
        public SamplerState LinearWrapSampler { get; private set; }
        public SamplerState ShadowCmpSampler { get; private set; }
        public RasterizerState NoCullRaster { get; private set; }
        public DepthStencilState IgnoreDepthState { get; private set; }
        public BlendState OpaqueBlendState { get; private set; }
        public BlendState AdditiveBlendState { get; private set; }

        // Dynamic constant buffers (safe with MapMode.WriteDiscard on deferred & immediate contexts)
        public DxBuffer DepthPyramidCb { get; private set; }
        public DxBuffer XeGtaoCb { get; private set; }
        public DxBuffer XeGtaoDenoiseCb { get; private set; }
        public DxBuffer ShadowGatherSscsCb { get; private set; }
        public DxBuffer LightExtCb { get; private set; }
        public DxBuffer OrbitalAtmoCb { get; private set; }
        public DxBuffer Cmaa2Cb { get; private set; }
        public DxBuffer TaauResolveCb { get; private set; }
        public DxBuffer TaauRcasCb { get; private set; }
        public DxBuffer EnvProbePrefilterCb { get; private set; }
        public DxBuffer EnvProbeBlendCb { get; private set; }
        public DxBuffer SkyboxBakeCb { get; private set; }
        public DxBuffer StarfieldCb { get; private set; }
        public DxBuffer SsgiEmissivePrepCb { get; private set; }
        public DxBuffer SsgiSsilvbCb { get; private set; }
        public DxBuffer OpaqueSsrCb { get; private set; }
        public DxBuffer IndirectCompositeCb { get; private set; }

        // 1x1 neutral bent-normal fallback (0.5, 0.5, 1.0, 0.0 -> valid=0) so PS t99 is never null
        Texture2D _fallbackBentTex;
        public ShaderResourceView FallbackBentSrv { get; private set; }

        // 1x1 sky depth fallback (R16G16_Float = (65024, 65024)) so TAAU opaque depth reference is never null
        Texture2D _fallbackDepthTex;
        public ShaderResourceView FallbackDepthSrv { get; private set; }

        Texture2D _fallbackWhiteAoTex;
        public ShaderResourceView FallbackWhiteAoSrv { get; private set; }

        // Zero-valued 1x1 inputs for whichever indirect effect is not running.
        public ShaderResourceView FallbackBlackSsgiSrv { get; private set; }
        public ShaderResourceView FallbackBlackSsrSrv { get; private set; }

        // Hoisted depth pyramid build stamp (same frame + same deferred/immediate RC + same depth SRV + size)
        long _depthPyramidFrameGen = -1L;
        IntPtr _depthPyramidCtxPtr = IntPtr.Zero;
        IntPtr _depthPyramidDepthSrvPtr = IntPtr.Zero;
        int _depthPyramidBuiltW;
        int _depthPyramidBuiltH;

        // Native-resolution TAAU ping-pong history targets (tracked separately from internal ScreenWidth/Height)
        volatile int _taauNativeWidth;
        volatile int _taauNativeHeight;
        public int TaauNativeWidth { get { return _taauNativeWidth; } private set { _taauNativeWidth = value; } }
        public int TaauNativeHeight { get { return _taauNativeHeight; } private set { _taauNativeHeight = value; } }
        public Texture2D TaauHistoryATex { get; private set; }
        public ShaderResourceView TaauHistoryASrv { get; private set; }
        public UnorderedAccessView TaauHistoryAUav { get; private set; }
        public Texture2D TaauHistoryBTex { get; private set; }
        public ShaderResourceView TaauHistoryBSrv { get; private set; }
        public UnorderedAccessView TaauHistoryBUav { get; private set; }
        volatile bool _taauHistoryFlip;
        volatile bool _taauHistoryValid;
        public bool TaauHistoryValid
        {
            get { return _taauHistoryValid; }
            set { _taauHistoryValid = value; }
        }

        // Screen-resolution-tracked textures (Depth Pyramid, XeGTAO, CMAA2)
        volatile int _screenWidth;
        volatile int _screenHeight;
        public int ScreenWidth { get { return _screenWidth; } private set { _screenWidth = value; } }
        public int ScreenHeight { get { return _screenHeight; } private set { _screenHeight = value; } }

        volatile Texture2D _depthPyramidTex;
        public Texture2D DepthPyramidTex { get { return _depthPyramidTex; } private set { _depthPyramidTex = value; } }
        public ShaderResourceView DepthPyramidSrv { get; private set; }
        public UnorderedAccessView[] DepthPyramidMipUavs { get; private set; }

        public Texture2D RawAoTex { get; private set; }
        public ShaderResourceView RawAoSrv { get; private set; }
        public UnorderedAccessView RawAoUav { get; private set; }

        public Texture2D DenoisedAoTex { get; private set; }
        public ShaderResourceView DenoisedAoSrv { get; private set; }
        public UnorderedAccessView DenoisedAoUav { get; private set; }

        public Texture2D RawBentTex { get; private set; }
        public ShaderResourceView RawBentSrv { get; private set; }
        public UnorderedAccessView RawBentUav { get; private set; }

        public Texture2D DenoisedBentTex { get; private set; }
        volatile ShaderResourceView _denoisedBentSrv;
        public ShaderResourceView DenoisedBentSrv
        {
            get { return _denoisedBentSrv; }
            private set { _denoisedBentSrv = value; }
        }
        public UnorderedAccessView DenoisedBentUav { get; private set; }

        public Texture2D Cmaa2EdgesTex { get; private set; }
        public ShaderResourceView Cmaa2EdgesSrv { get; private set; }
        public UnorderedAccessView Cmaa2EdgesUav { get; private set; }

        public Texture2D Cmaa2BlendMetaTex { get; private set; }
        public ShaderResourceView Cmaa2BlendMetaSrv { get; private set; }
        public UnorderedAccessView Cmaa2BlendMetaUav { get; private set; }

        public Texture2D Cmaa2OutTex { get; private set; }
        public ShaderResourceView Cmaa2OutSrv { get; private set; }
        public UnorderedAccessView Cmaa2OutUav { get; private set; }

        public int HalfWidth { get; private set; }
        public int HalfHeight { get; private set; }
        public Texture2D SsgiEmissiveHalfTex { get; private set; }
        public ShaderResourceView SsgiEmissiveHalfSrv { get; private set; }
        public UnorderedAccessView SsgiEmissiveHalfUav { get; private set; }
        public Texture2D SsgiRawTex { get; private set; }
        public ShaderResourceView SsgiRawSrv { get; private set; }
        public UnorderedAccessView SsgiRawUav { get; private set; }
        public Texture2D SsgiDenoisedTex { get; private set; }
        public ShaderResourceView SsgiDenoisedSrv { get; private set; }
        public UnorderedAccessView SsgiDenoisedUav { get; private set; }
        public Texture2D SsrRawTex { get; private set; }
        public ShaderResourceView SsrRawSrv { get; private set; }
        public UnorderedAccessView SsrRawUav { get; private set; }
        public Texture2D SsrDenoisedTex { get; private set; }
        public ShaderResourceView SsrDenoisedSrv { get; private set; }
        public UnorderedAccessView SsrDenoisedUav { get; private set; }

        // Cubemap scratch sets for EnvProbeComputePass, cached by (size, mips, format); guarded by _lock
        const int MaxProbeScratchSets = 4;
        readonly List<ProbeScratchSet> _probeScratchSets = new List<ProbeScratchSet>(MaxProbeScratchSets);

        // Cached Texture2DArray SRVs over Keen's cubemap resources (zero per-frame allocs)
        readonly Dictionary<IntPtr, ShaderResourceView> _tex2DArraySrvCache = new Dictionary<IntPtr, ShaderResourceView>();

        volatile bool _shadersReady;
        public bool ShadersReady { get { return _shadersReady; } private set { _shadersReady = value; } }
        public string ShaderError { get; private set; }
        public int InitCount { get { return _initCount; } }
        long _currentFrameGen;
        long _validBentNormalFrameGen = -1L;
        volatile bool _pendingSessionCleanup;
        readonly List<ShaderResourceView> _retiredViews = new List<ShaderResourceView>();
        readonly List<ProbeScratchSet> _retiredScratchSets = new List<ProbeScratchSet>();
        readonly List<IDisposable> _retiredDisposables = new List<IDisposable>();
        public bool HasValidBentNormalsThisFrame
        {
            get { return Volatile.Read(ref _validBentNormalFrameGen) == Volatile.Read(ref _currentFrameGen); }
            set { if (value) MarkBentNormalsValidForCurrentFrame(); else InvalidateBentNormals(); }
        }

        public SharedRenderResources(string shaderDir, Action<string> log)
        {
            _shaderDir = shaderDir;
            _log = log;
        }

        public static bool SameDevice(DxDevice a, DxDevice b)
        {
            if (a == null || b == null) return false;
            return a.NativePointer == b.NativePointer;
        }

        public bool EnsureDevice(DxDevice device)
        {
            if (_disposed || device == null) return false;
            IntPtr devPtr = device.NativePointer;
            if (ShadersReady && _devicePtr == devPtr) return true;
            if (_failedDevicePtr == devPtr) return false;

            lock (_lock)
            {
                if (_disposed) return false;
                if (ShadersReady && _devicePtr == devPtr) return true;
                if (_failedDevicePtr == devPtr) return false;

                DisposeDeviceResourcesLocked();
                _devicePtr = devPtr;
                _initCount++;

                try
                {
                    CompileAllShadersLocked(device);
                    CreateStaticStatesAndBuffersLocked(device);
                    _failedDevicePtr = IntPtr.Zero;
                    ShadersReady = true;
                    ShaderError = null;
                    if (_log != null) _log("SharedRenderResources initialized (initCount=" + _initCount + ", dir=" + _shaderDir + ")");
                    return true;
                }
                catch (Exception ex)
                {
                    ShadersReady = false;
                    _failedDevicePtr = devPtr;
                    ShaderError = ex.Message;
                    if (_log != null) _log("SharedRenderResources init FAILED (latched until DX11 device changes): " + ex.Message);
                    DisposeDeviceResourcesLocked();
                    return false;
                }
            }
        }

        public bool EnsureScreenTargets(DxDevice device, int width, int height)
        {
            if (!EnsureDevice(device) || width <= 0 || height <= 0)
                return false;

            if (ScreenWidth == width && ScreenHeight == height && DepthPyramidTex != null)
                return true;

            lock (_lock)
            {
                if (_disposed || !ShadersReady || _devicePtr != device.NativePointer)
                    return false;
                if (ScreenWidth == width && ScreenHeight == height && DepthPyramidTex != null)
                    return true;

                DisposeScreenTargetsLocked(deferDisposal: true);

                try
                {
                    // 5-mip dual-channel linear depth pyramid (R16G16_Float: R=weighted foreground, G=conservative min-Z)
                    int mips = ComputeMaxUsefulMips(width, height, DepthPyramidMips);
                    DepthPyramidTex = new Texture2D(device, new Texture2DDescription
                    {
                        Width = width,
                        Height = height,
                        MipLevels = mips,
                        ArraySize = 1,
                        Format = Format.R16G16_Float,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
                    });
                    DepthPyramidSrv = new ShaderResourceView(device, DepthPyramidTex, new ShaderResourceViewDescription
                    {
                        Format = Format.R16G16_Float,
                        Dimension = ShaderResourceViewDimension.Texture2D,
                        Texture2D = new ShaderResourceViewDescription.Texture2DResource { MostDetailedMip = 0, MipLevels = mips }
                    });
                    DepthPyramidMipUavs = new UnorderedAccessView[DepthPyramidMips];
                    for (int m = 0; m < DepthPyramidMips; m++)
                    {
                        int actualMip = Math.Min(m, mips - 1);
                        DepthPyramidMipUavs[m] = new UnorderedAccessView(device, DepthPyramidTex, new UnorderedAccessViewDescription
                        {
                            Format = Format.R16G16_Float,
                            Dimension = UnorderedAccessViewDimension.Texture2D,
                            Texture2D = new UnorderedAccessViewDescription.Texture2DResource { MipSlice = actualMip }
                        });
                    }

                    // XeGTAO raw & denoised AO (R8_UNorm)
                    CreateTex2DUavSrv(device, width, height, Format.R8_UNorm, out Texture2D rawAo, out ShaderResourceView rawAoSrv, out UnorderedAccessView rawAoUav);
                    RawAoTex = rawAo; RawAoSrv = rawAoSrv; RawAoUav = rawAoUav;

                    CreateTex2DUavSrv(device, width, height, Format.R8_UNorm, out Texture2D denAo, out ShaderResourceView denAoSrv, out UnorderedAccessView denAoUav);
                    DenoisedAoTex = denAo; DenoisedAoSrv = denAoSrv; DenoisedAoUav = denAoUav;

                    // Bent Normals raw & denoised (R8G8B8A8_UNorm)
                    CreateTex2DUavSrv(device, width, height, Format.R8G8B8A8_UNorm, out Texture2D rawB, out ShaderResourceView rawBSrv, out UnorderedAccessView rawBUav);
                    RawBentTex = rawB; RawBentSrv = rawBSrv; RawBentUav = rawBUav;

                    CreateTex2DUavSrv(device, width, height, Format.R8G8B8A8_UNorm, out Texture2D denB, out ShaderResourceView denBSrv, out UnorderedAccessView denBUav);
                    DenoisedBentTex = denB; DenoisedBentSrv = denBSrv; DenoisedBentUav = denBUav;

                    // CMAA2 targets (Edges R8_UInt, BlendMeta R8G8B8A8_UNorm, Output R8G8B8A8_UNorm)
                    CreateTex2DUavSrv(device, width, height, Format.R8_UInt, out Texture2D edges, out ShaderResourceView edgesSrv, out UnorderedAccessView edgesUav);
                    Cmaa2EdgesTex = edges; Cmaa2EdgesSrv = edgesSrv; Cmaa2EdgesUav = edgesUav;

                    CreateTex2DUavSrv(device, width, height, Format.R8G8B8A8_UNorm, out Texture2D meta, out ShaderResourceView metaSrv, out UnorderedAccessView metaUav);
                    Cmaa2BlendMetaTex = meta; Cmaa2BlendMetaSrv = metaSrv; Cmaa2BlendMetaUav = metaUav;

                    CreateTex2DUavSrv(device, width, height, Format.R8G8B8A8_UNorm, out Texture2D outCol, out ShaderResourceView outColSrv, out UnorderedAccessView outColUav);
                    Cmaa2OutTex = outCol; Cmaa2OutSrv = outColSrv; Cmaa2OutUav = outColUav;

                    ScreenWidth = width;
                    ScreenHeight = height;
                    HasValidBentNormalsThisFrame = false;
                    InvalidateDepthPyramid();
                    if (_log != null) _log("Allocated screen targets " + width + "x" + height + " (depthMips=" + mips + ", fmt=R16G16F)");
                    return true;
                }
                catch
                {
                    DisposeScreenTargetsLocked(deferDisposal: true);
                    throw;
                }
            }
        }

        public bool EnsureIndirectTargets(DxDevice device, int width, int height, bool needSsgi, bool needSsr)
        {
            if (width <= 0 || height <= 0 || !EnsureDevice(device))
                return false;

            int halfW = RenderEngineMath.ComputeHalfRes(width);
            int halfH = RenderEngineMath.ComputeHalfRes(height);
            lock (_lock)
            {
                if (_disposed || !ShadersReady || _devicePtr != device.NativePointer)
                    return false;

                if (HalfWidth != halfW || HalfHeight != halfH)
                {
                    DisposeIndirectTargetsLocked(deferDisposal: true);
                    HalfWidth = halfW;
                    HalfHeight = halfH;
                }

                try
                {
                    const Format rgba = Format.R16G16B16A16_Float;
                    Format ssgiFmt = SelectSsgiFormat(device);
                    if (needSsgi && SsgiRawTex == null)
                    {
                        CreateTex2DUavSrv(device, halfW, halfH, rgba, out var emissive, out var emissiveSrv, out var emissiveUav);
                        SsgiEmissiveHalfTex = emissive; SsgiEmissiveHalfSrv = emissiveSrv; SsgiEmissiveHalfUav = emissiveUav;
                        CreateTex2DUavSrv(device, halfW, halfH, ssgiFmt, out var raw, out var rawSrv, out var rawUav);
                        SsgiRawTex = raw; SsgiRawSrv = rawSrv; SsgiRawUav = rawUav;
                        CreateTex2DUavSrv(device, halfW, halfH, ssgiFmt, out var denoised, out var denoisedSrv, out var denoisedUav);
                        SsgiDenoisedTex = denoised; SsgiDenoisedSrv = denoisedSrv; SsgiDenoisedUav = denoisedUav;
                    }
                    if (needSsr && SsrRawTex == null)
                    {
                        CreateTex2DUavSrv(device, halfW, halfH, rgba, out var raw, out var rawSrv, out var rawUav);
                        SsrRawTex = raw; SsrRawSrv = rawSrv; SsrRawUav = rawUav;
                        CreateTex2DUavSrv(device, halfW, halfH, rgba, out var denoised, out var denoisedSrv, out var denoisedUav);
                        SsrDenoisedTex = denoised; SsrDenoisedSrv = denoisedSrv; SsrDenoisedUav = denoisedUav;
                    }
                    return true;
                }
                catch
                {
                    DisposeIndirectTargetsLocked(deferDisposal: true);
                    throw;
                }
            }
        }

        /// <summary>
        /// Ensures native-resolution ping-pong TAAU history textures (R16G16B16A16_Float) exist at nativeWidth x nativeHeight.
        /// Tracked independently from ScreenWidth/ScreenHeight so internal upscaling never thrashes native history allocations.
        /// </summary>
        public bool EnsureTaauTargets(DxDevice device, int nativeWidth, int nativeHeight)
        {
            if (!EnsureDevice(device) || nativeWidth <= 0 || nativeHeight <= 0)
                return false;

            if (TaauNativeWidth == nativeWidth && TaauNativeHeight == nativeHeight && TaauHistoryATex != null && TaauHistoryBTex != null)
                return true;

            lock (_lock)
            {
                if (_disposed || !ShadersReady || _devicePtr != device.NativePointer)
                    return false;
                if (TaauNativeWidth == nativeWidth && TaauNativeHeight == nativeHeight && TaauHistoryATex != null && TaauHistoryBTex != null)
                    return true;

                DisposeTaauTargetsLocked(deferDisposal: true);

                try
                {
                    CreateTex2DUavSrv(device, nativeWidth, nativeHeight, Format.R16G16B16A16_Float, out Texture2D ha, out ShaderResourceView haSrv, out UnorderedAccessView haUav);
                    TaauHistoryATex = ha; TaauHistoryASrv = haSrv; TaauHistoryAUav = haUav;

                    CreateTex2DUavSrv(device, nativeWidth, nativeHeight, Format.R16G16B16A16_Float, out Texture2D hb, out ShaderResourceView hbSrv, out UnorderedAccessView hbUav);
                    TaauHistoryBTex = hb; TaauHistoryBSrv = hbSrv; TaauHistoryBUav = hbUav;

                    TaauNativeWidth = nativeWidth;
                    TaauNativeHeight = nativeHeight;
                    _taauHistoryFlip = false;
                    _taauHistoryValid = false;
                    if (_log != null) _log("Allocated native TAAU history targets " + nativeWidth + "x" + nativeHeight + " (R16G16B16A16F x2)");
                    return true;
                }
                catch
                {
                    DisposeTaauTargetsLocked(deferDisposal: true);
                    throw;
                }
            }
        }

        public void GetTaauHistoryPair(out ShaderResourceView prevSrv, out UnorderedAccessView nextUav, out ShaderResourceView nextSrv)
        {
            if (_taauHistoryFlip)
            {
                prevSrv = TaauHistoryBSrv;
                nextUav = TaauHistoryAUav;
                nextSrv = TaauHistoryASrv;
            }
            else
            {
                prevSrv = TaauHistoryASrv;
                nextUav = TaauHistoryBUav;
                nextSrv = TaauHistoryBSrv;
            }
        }

        public void SwapTaauHistory()
        {
            _taauHistoryFlip = !_taauHistoryFlip;
            _taauHistoryValid = true;
        }

        public void InvalidateTaauHistory()
        {
            _taauHistoryValid = false;
        }

        internal void ReleaseTaauTargetsOnDeviceEnd()
        {
            lock (_lock) DisposeTaauTargetsLocked();
        }

        public bool IsDepthPyramidValid(long frameGen, IntPtr ctxPtr, IntPtr depthSrvPtr, int width, int height)
        {
            return Volatile.Read(ref _depthPyramidFrameGen) == frameGen
                && _depthPyramidCtxPtr == ctxPtr
                && _depthPyramidDepthSrvPtr == depthSrvPtr
                && _depthPyramidBuiltW == width
                && _depthPyramidBuiltH == height
                && DepthPyramidSrv != null
                && !DepthPyramidSrv.IsDisposed;
        }

        public bool HasOpaqueDepthPyramidForFrame(long frameGen, int width, int height)
        {
            return Volatile.Read(ref _depthPyramidFrameGen) == frameGen
                && _depthPyramidBuiltW == width
                && _depthPyramidBuiltH == height
                && DepthPyramidSrv != null
                && !DepthPyramidSrv.IsDisposed;
        }

        public void MarkDepthPyramidBuilt(long frameGen, IntPtr ctxPtr, IntPtr depthSrvPtr, int width, int height)
        {
            if (Volatile.Read(ref _currentFrameGen) != frameGen)
                return;
            _depthPyramidCtxPtr = ctxPtr;
            _depthPyramidDepthSrvPtr = depthSrvPtr;
            _depthPyramidBuiltW = width;
            _depthPyramidBuiltH = height;
            Volatile.Write(ref _depthPyramidFrameGen, frameGen);
        }

        public void InvalidateDepthPyramid()
        {
            Volatile.Write(ref _depthPyramidFrameGen, -1L);
            _depthPyramidCtxPtr = IntPtr.Zero;
            _depthPyramidDepthSrvPtr = IntPtr.Zero;
            _depthPyramidBuiltW = 0;
            _depthPyramidBuiltH = 0;
        }

        /// <summary>
        /// Returns a cached scratch set for (size, mips, format), creating it on demand.
        /// Cache is guarded by _lock and capped at MaxProbeScratchSets; oldest entry is evicted first.
        /// </summary>
        public ProbeScratchSet EnsureProbeScratch(DxDevice device, int size, int mipLevels, Format format)
        {
            if (!EnsureDevice(device) || size <= 0 || mipLevels <= 0)
                return null;

            lock (_lock)
            {
                if (_disposed || !ShadersReady || _devicePtr != device.NativePointer)
                    return null;

                for (int i = 0; i < _probeScratchSets.Count; i++)
                {
                    ProbeScratchSet s = _probeScratchSets[i];
                    if (s.Size == size && s.Mips == mipLevels && s.Format == format)
                        return s;
                }

                if (_probeScratchSets.Count >= MaxProbeScratchSets)
                {
                    _retiredScratchSets.Add(_probeScratchSets[0]);
                    _probeScratchSets.RemoveAt(0);
                }

                var tex = new Texture2D(device, new Texture2DDescription
                {
                    Width = size,
                    Height = size,
                    MipLevels = mipLevels,
                    ArraySize = 6,
                    Format = format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.UnorderedAccess | BindFlags.ShaderResource,
                });

                var uavs = new UnorderedAccessView[mipLevels];
                for (int m = 0; m < mipLevels; m++)
                {
                    uavs[m] = new UnorderedAccessView(device, tex, new UnorderedAccessViewDescription
                    {
                        Format = format,
                        Dimension = UnorderedAccessViewDimension.Texture2DArray,
                        Texture2DArray = new UnorderedAccessViewDescription.Texture2DArrayResource
                        {
                            MipSlice = m,
                            FirstArraySlice = 0,
                            ArraySize = 6,
                        }
                    });
                }

                var set = new ProbeScratchSet(tex, uavs, size, mipLevels, format);
                _probeScratchSets.Add(set);
                return set;
            }
        }

        /// <summary>
        /// Session boundary (game thread, BEFORE render workers are joined): never dispose here.
        /// Invalidates bent normals and defers cache disposal to the next render-thread frame start.
        /// </summary>
        public void OnSessionUnload()
        {
            AdvanceFrameGeneration();
            InvalidateBentNormals();
            InvalidateDepthPyramid();
            InvalidateTaauHistory();
            _pendingSessionCleanup = true;
            SharedBusPublisher.RevokeAll();
        }

        /// <summary>Starts a new render frame: bent normals &amp; depth pyramid produced earlier are no longer valid.</summary>
        public void AdvanceFrameGeneration()
        {
            Interlocked.Increment(ref _currentFrameGen);
            InvalidateDepthPyramid();
        }

        public long CurrentFrameGeneration
        {
            get { return Volatile.Read(ref _currentFrameGen); }
        }

        public void MarkBentNormalsValidForCurrentFrame()
        {
            Volatile.Write(ref _validBentNormalFrameGen, Volatile.Read(ref _currentFrameGen));
        }

        /// <summary>
        /// Publishes bent normals only for the generation captured when XeGTAO started.
        /// If OnSessionUnload() advanced the generation mid-pass, the stale pass cannot re-validate bent normals.
        /// </summary>
        public void MarkBentNormalsValidForGeneration(long capturedGen)
        {
            if (Volatile.Read(ref _currentFrameGen) == capturedGen)
                Volatile.Write(ref _validBentNormalFrameGen, capturedGen);
        }

        public void InvalidateBentNormals()
        {
            Volatile.Write(ref _validBentNormalFrameGen, -1L);
        }

        /// <summary>
        /// Render thread only, before render workers start for the frame: disposes session-unload and retired views.
        /// </summary>
        public void QueueDeferredDispose(IDisposable disposable)
        {
            if (disposable == null) return;
            lock (_lock)
            {
                if (_disposed) { disposable.Dispose(); return; }
                _retiredDisposables.Add(disposable);
            }
        }

        public void DrainDeferredCleanupOnRenderThread(bool keepSsgi = true, bool keepSsr = true)
        {
            lock (_lock)
            {
                if (_pendingSessionCleanup)
                {
                    _pendingSessionCleanup = false;
                    ClearTex2DArrayCacheLocked();
                }
                DisposeRetiredLocked();
                // Workers from the previous frame have joined. Drop warmed targets for effects now disabled.
                if (!keepSsgi && SsgiRawTex != null) DisposeSsgiTargetsLocked(deferDisposal: false);
                if (!keepSsr && SsrRawTex != null) DisposeSsrTargetsLocked(deferDisposal: false);
            }
        }

        void DisposeRetiredLocked()
        {
            for (int i = 0; i < _retiredViews.Count; i++)
                if (!_retiredViews[i].IsDisposed) _retiredViews[i].Dispose();
            _retiredViews.Clear();
            for (int i = 0; i < _retiredScratchSets.Count; i++)
                _retiredScratchSets[i].DisposeViews();
            _retiredScratchSets.Clear();
            for (int i = 0; i < _retiredDisposables.Count; i++)
            {
                try { _retiredDisposables[i].Dispose(); }
                catch { }
            }
            _retiredDisposables.Clear();
        }

        /// <summary>Volatile snapshot of the denoised bent-normal SRV; null if absent or already disposed (resize race).</summary>
        public ShaderResourceView GetDenoisedBentSrv()
        {
            ShaderResourceView srv = _denoisedBentSrv;
            return srv != null && !srv.IsDisposed ? srv : null;
        }

        public ShaderResourceView GetOrCreateTex2DArraySrv(DxDevice device, Texture2D tex)
        {
            if (device == null || tex == null) return null;
            IntPtr ptr = tex.NativePointer;
            lock (_lock)
            {
                if (_disposed || _devicePtr != device.NativePointer) return null;
                ShaderResourceView existing;
                if (_tex2DArraySrvCache.TryGetValue(ptr, out existing) && existing != null && !existing.IsDisposed)
                    return existing;

                // Keep cache bounded (SE only has ~4-8 env probe arrays)
                if (_tex2DArraySrvCache.Count > 32)
                {
                    // Retire, never dispose mid-frame: a sibling lookup (src0 vs src1) may still be in flight on a worker.
                    foreach (var kv in _tex2DArraySrvCache)
                        if (kv.Value != null) _retiredViews.Add(kv.Value);
                    _tex2DArraySrvCache.Clear();
                }

                var desc = tex.Description;
                var srv = new ShaderResourceView(device, tex, new ShaderResourceViewDescription
                {
                    Format = desc.Format,
                    Dimension = ShaderResourceViewDimension.Texture2DArray,
                    Texture2DArray = new ShaderResourceViewDescription.Texture2DArrayResource
                    {
                        MostDetailedMip = 0,
                        MipLevels = desc.MipLevels,
                        FirstArraySlice = 0,
                        ArraySize = desc.ArraySize,
                    }
                });
                _tex2DArraySrvCache[ptr] = srv;
                return srv;
            }
        }

        public static void UploadDynamicCb<T>(DxDeviceContext ctx, DxBuffer cb, ref T data) where T : struct
        {
            DataBox box = ctx.MapSubresource(cb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                Utilities.Write(box.DataPointer, ref data);
            }
            finally
            {
                ctx.UnmapSubresource(cb, 0);
            }
        }

        void CompileAllShadersLocked(DxDevice device)
        {
            DepthPyramidCs = CompileCs(device, "DepthPyramid.hlsl", "CSMain");
            XeGtaoCs = CompileCs(device, "XeGtao.hlsl", "CSMain");
            XeGtaoDenoiseCs = CompileCs(device, "XeGtaoDenoise.hlsl", "CSMain");
            ShadowGatherSscsCs = CompileCs(device, "ShadowGatherSscs.hlsl", "CSMain");
            Cmaa2EdgesCs = CompileCs(device, "Cmaa2Edges.hlsl", "CSMain");
            Cmaa2CandidatesCs = CompileCs(device, "Cmaa2Candidates.hlsl", "CSMain");
            Cmaa2ApplyCs = CompileCs(device, "Cmaa2Apply.hlsl", "CSMain");
            Cmaa2PresentVs = CompileVs(device, "Cmaa2Present.hlsl", "VSMain");
            Cmaa2PresentPs = CompilePs(device, "Cmaa2Present.hlsl", "PSMain");
            TaauResolveCs = CompileCs(device, "TaauResolve.hlsl", "CSMain");
            TaauRcasPresentVs = CompileVs(device, "TaauRcasPresent.hlsl", "VSMain");
            TaauRcasPresentPs = CompilePs(device, "TaauRcasPresent.hlsl", "PSMain");
            EnvProbePrefilterCs = CompileCs(device, "EnvProbePrefilterCS.hlsl", "CSMain");
            EnvProbeBlendCs = CompileCs(device, "EnvProbeBlendCS.hlsl", "CSMain");
            SkyboxBakeCs = CompileCs(device, "SkyboxBakeCS.hlsl", "CSMain");
            StarfieldVs = CompileVs(device, "Starfield.hlsl", "VSMain");
            StarfieldPs = CompilePs(device, "Starfield.hlsl", "PSMain");
            SsgiEmissivePrepCs = CompileCs(device, "SsgiEmissivePrep.hlsl", "CSMain");
            SsgiSsilvbCs = CompileCs(device, "SsgiSsilvb.hlsl", "CSMain");
            OpaqueHiZSsrCs = CompileCs(device, "OpaqueHiZSsr.hlsl", "CSMain");
            IndirectDenoiseCs = CompileCs(device, "IndirectDenoiseComposite.hlsl", "CSDenoise");
            IndirectCompositeVs = CompileVs(device, "IndirectDenoiseComposite.hlsl", "VSMain");
            IndirectCompositePs = CompilePs(device, "IndirectDenoiseComposite.hlsl", "PSComposite");
        }

        string ResolveShaderCacheDir()
        {
            if (_shaderCacheDir != null) return _shaderCacheDir;
            string root = null;
            try
            {
                if (!string.IsNullOrEmpty(MyFileSystem.UserDataPath))
                    root = MyFileSystem.UserDataPath;
            }
            catch { }
            if (string.IsNullOrEmpty(root))
                root = AppDomain.CurrentDomain.BaseDirectory;
            _shaderCacheDir = string.IsNullOrEmpty(root) ? string.Empty : Path.Combine(root, "RevRenderEngine", "ShaderCache");
            return _shaderCacheDir;
        }

        byte[] CompileCachedBytecode(string file, string entry, string profile, ShaderFlags flags = ShaderFlags.OptimizationLevel3)
        {
            string full = Path.Combine(_shaderDir, file);
            string keyHex = ComputeShaderSourceHash(full, entry, profile, flags);
            string cacheDir = ResolveShaderCacheDir();
            string stem = Path.GetFileNameWithoutExtension(file) + "_" + entry + "_" + profile;
            string cacheFile = (!string.IsNullOrEmpty(cacheDir) && !string.IsNullOrEmpty(keyHex))
                ? Path.Combine(cacheDir, stem + "_" + keyHex.Substring(0, 16) + ".dxbc")
                : null;

            if (cacheFile != null && File.Exists(cacheFile))
            {
                try
                {
                    byte[] raw = File.ReadAllBytes(cacheFile);
                    if (TryExtractCachedDxbc(raw, keyHex, out byte[] cachedDxbc))
                        return cachedDxbc;
                }
                catch { }
            }

            byte[] compiled;
            using (CompilationResult res = ShaderBytecode.CompileFromFile(full, entry, profile, flags, EffectFlags.None))
            {
                if (res.Bytecode == null)
                    throw new InvalidOperationException(profile + " compile failed (" + file + ":" + entry + "): " + res.Message);
                compiled = res.Bytecode.Data;
            }

            if (cacheFile != null && compiled != null && compiled.Length > 0)
            {
                TryWriteCachedDxbc(cacheDir, stem, cacheFile, keyHex, compiled);
            }
            return compiled;
        }

        string ComputeShaderSourceHash(string fullPath, string entry, string profile, ShaderFlags flags)
        {
            try
            {
                if (!File.Exists(fullPath)) return null;
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var sha = SHA256.Create())
                using (var ms = new MemoryStream())
                using (var w = new StreamWriter(ms, Encoding.UTF8, 4096, true))
                {
                    w.Write("RevRenderEngine|v0.9.5|");
                    w.Write(entry);
                    w.Write('|');
                    w.Write(profile);
                    w.Write('|');
                    w.Write((int)flags);
                    w.Write('|');
                    AppendFileAndIncludes(fullPath, visited, w, 0);
                    w.Flush();
                    ms.Position = 0;
                    byte[] hash = sha.ComputeHash(ms);
                    var sb = new StringBuilder(hash.Length * 2);
                    for (int i = 0; i < hash.Length; i++)
                        sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                    return sb.ToString();
                }
            }
            catch
            {
                return null;
            }
        }

        static void AppendFileAndIncludes(string filePath, HashSet<string> visited, StreamWriter writer, int depth)
        {
            if (depth > 16 || string.IsNullOrEmpty(filePath)) return;
            string norm = Path.GetFullPath(filePath);
            if (!visited.Add(norm) || !File.Exists(norm)) return;
            string text = File.ReadAllText(norm, Encoding.UTF8);
            writer.Write("\n//FILE:");
            writer.WriteLine(Path.GetFileName(norm));
            writer.WriteLine(text);
            string dir = Path.GetDirectoryName(norm);
            var matches = IncludeRegex.Matches(text);
            for (int i = 0; i < matches.Count; i++)
            {
                string incRel = matches[i].Groups[1].Value;
                if (string.IsNullOrEmpty(incRel)) continue;
                string incPath = Path.Combine(dir ?? string.Empty, incRel.Replace('/', Path.DirectorySeparatorChar));
                AppendFileAndIncludes(incPath, visited, writer, depth + 1);
            }
        }

        static bool TryExtractCachedDxbc(byte[] raw, string expectedKeyHex, out byte[] dxbc)
        {
            dxbc = null;
            if (raw == null || expectedKeyHex == null || expectedKeyHex.Length != 64) return false;
            int headerLen = CacheMagic.Length + 64 + 4;
            if (raw.Length <= headerLen) return false;
            for (int i = 0; i < CacheMagic.Length; i++)
            {
                if (raw[i] != CacheMagic[i]) return false;
            }
            string storedKey = Encoding.ASCII.GetString(raw, CacheMagic.Length, 64);
            if (!string.Equals(storedKey, expectedKeyHex, StringComparison.OrdinalIgnoreCase)) return false;
            int payloadLen = BitConverter.ToInt32(raw, CacheMagic.Length + 64);
            if (payloadLen <= 0 || headerLen + payloadLen != raw.Length) return false;
            dxbc = new byte[payloadLen];
            System.Buffer.BlockCopy(raw, headerLen, dxbc, 0, payloadLen);
            return true;
        }

        static void TryWriteCachedDxbc(string cacheDir, string stem, string cacheFile, string keyHex, byte[] dxbc)
        {
            try
            {
                Directory.CreateDirectory(cacheDir);
                byte[] keyBytes = Encoding.ASCII.GetBytes(keyHex);
                byte[] lenBytes = BitConverter.GetBytes(dxbc.Length);
                int headerLen = CacheMagic.Length + keyBytes.Length + lenBytes.Length;
                byte[] blob = new byte[headerLen + dxbc.Length];
                System.Buffer.BlockCopy(CacheMagic, 0, blob, 0, CacheMagic.Length);
                System.Buffer.BlockCopy(keyBytes, 0, blob, CacheMagic.Length, keyBytes.Length);
                System.Buffer.BlockCopy(lenBytes, 0, blob, CacheMagic.Length + keyBytes.Length, lenBytes.Length);
                System.Buffer.BlockCopy(dxbc, 0, blob, headerLen, dxbc.Length);

                string tmp = cacheFile + ".tmp." + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(tmp, blob);
                if (File.Exists(cacheFile))
                {
                    try { File.Replace(tmp, cacheFile, null); }
                    catch { try { File.Delete(tmp); } catch { } }
                }
                else
                {
                    try { File.Move(tmp, cacheFile); }
                    catch { try { File.Delete(tmp); } catch { } }
                }

                // Prune older hash versions for the same shader stem.
                foreach (string existing in Directory.GetFiles(cacheDir, stem + "_*.dxbc"))
                {
                    if (!string.Equals(existing, cacheFile, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(existing); } catch { }
                    }
                }
            }
            catch { }
        }

        ComputeShader CompileCs(DxDevice device, string file, string entry)
        {
            // SkyboxBakeCS runs once per session (6 cubemap faces); SkipOptimization cuts cold FXC compile time ~5x while warm launches hit the DXBC disk cache.
            ShaderFlags flags = string.Equals(file, "SkyboxBakeCS.hlsl", StringComparison.OrdinalIgnoreCase)
                ? ShaderFlags.SkipOptimization
                : ShaderFlags.OptimizationLevel3;
            byte[] bytecode = CompileCachedBytecode(file, entry, "cs_5_0", flags);
            return new ComputeShader(device, bytecode);
        }

        VertexShader CompileVs(DxDevice device, string file, string entry)
        {
            byte[] bytecode = CompileCachedBytecode(file, entry, "vs_5_0");
            return new VertexShader(device, bytecode);
        }

        PixelShader CompilePs(DxDevice device, string file, string entry)
        {
            byte[] bytecode = CompileCachedBytecode(file, entry, "ps_5_0");
            return new PixelShader(device, bytecode);
        }

        void CreateStaticStatesAndBuffersLocked(DxDevice device)
        {
            PointClampSampler = new SamplerState(device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipPoint,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue,
            });
            LinearClampSampler = new SamplerState(device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue,
            });
            LinearWrapSampler = new SamplerState(device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                MaximumLod = float.MaxValue,
            });
            ShadowCmpSampler = new SamplerState(device, new SamplerStateDescription
            {
                Filter = Filter.ComparisonMinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = Comparison.LessEqual,
                MaximumLod = float.MaxValue,
            });
            NoCullRaster = new RasterizerState(device, new RasterizerStateDescription
            {
                CullMode = CullMode.None,
                FillMode = FillMode.Solid,
                IsDepthClipEnabled = false,
            });
            IgnoreDepthState = new DepthStencilState(device, new DepthStencilStateDescription
            {
                IsDepthEnabled = false,
                DepthWriteMask = DepthWriteMask.Zero,
                IsStencilEnabled = false,
            });
            var blendDesc = new BlendStateDescription();
            blendDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                IsBlendEnabled = false,
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
            };
            OpaqueBlendState = new BlendState(device, blendDesc);
            var addDesc = new BlendStateDescription();
            addDesc.RenderTarget[0] = new RenderTargetBlendDescription
            {
                IsBlendEnabled = true,
                SourceBlend = BlendOption.One,
                DestinationBlend = BlendOption.One,
                BlendOperation = BlendOperation.Add,
                SourceAlphaBlend = BlendOption.One,
                DestinationAlphaBlend = BlendOption.One,
                AlphaBlendOperation = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
            };
            AdditiveBlendState = new BlendState(device, addDesc);

            DepthPyramidCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(DepthPyramidCbData)));
            XeGtaoCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(XeGtaoCbData)));
            XeGtaoDenoiseCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(XeGtaoDenoiseCbData)));
            ShadowGatherSscsCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(ShadowGatherSscsCbData)));
            LightExtCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(LightExtCbData)));
            OrbitalAtmoCb = CreateDynamicCb(device, 16);
            Cmaa2Cb = CreateDynamicCb(device, Marshal.SizeOf(typeof(Cmaa2CbData)));
            TaauResolveCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(TaauResolveCbData)));
            TaauRcasCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(TaauRcasCbData)));
            EnvProbePrefilterCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(EnvProbePrefilterCbData)));
            EnvProbeBlendCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(EnvProbeBlendCbData)));
            SkyboxBakeCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(SkyboxBakeCbData)));
            StarfieldCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(StarfieldCbData)));
            SsgiEmissivePrepCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(SsgiEmissivePrepCbData)));
            SsgiSsilvbCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(SsgiSsilvbCbData)));
            OpaqueSsrCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(OpaqueSsrCbData)));
            IndirectCompositeCb = CreateDynamicCb(device, Marshal.SizeOf(typeof(IndirectCompositeCbData)));

            // 1x1 fallback neutral bent normal (R=128, G=128, B=255, A=0 -> invalid mask -> LightDir vanilla)
            uint neutralPixel = 0x00FF8080u;
            var handle = GCHandle.Alloc(neutralPixel, GCHandleType.Pinned);
            try
            {
                var initRect = new DataRectangle(handle.AddrOfPinnedObject(), 4);
                _fallbackBentTex = new Texture2D(device, new Texture2DDescription
                {
                    Width = 1,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, initRect);
                FallbackBentSrv = new ShaderResourceView(device, _fallbackBentTex);
            }
            finally
            {
                handle.Free();
            }

            // 1x1 fallback sky depth (R16G16_Float = (65024.0, 65024.0) -> half 0x7BF0 x2)
            uint skyDepthPixel = 0x7BF07BF0u;
            var depthHandle = GCHandle.Alloc(skyDepthPixel, GCHandleType.Pinned);
            try
            {
                var initRect = new DataRectangle(depthHandle.AddrOfPinnedObject(), 4);
                _fallbackDepthTex = new Texture2D(device, new Texture2DDescription
                {
                    Width = 1,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R16G16_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, initRect);
                FallbackDepthSrv = new ShaderResourceView(device, _fallbackDepthTex);
            }
            finally
            {
                depthHandle.Free();
            }

            var aoHandle = GCHandle.Alloc((byte)0xFF, GCHandleType.Pinned);
            try
            {
                _fallbackWhiteAoTex = new Texture2D(device, new Texture2DDescription
                {
                    Width = 1,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, new DataRectangle(aoHandle.AddrOfPinnedObject(), 1));
                FallbackWhiteAoSrv = new ShaderResourceView(device, _fallbackWhiteAoTex);
            }
            finally
            {
                aoHandle.Free();
            }

            var blackHandle = GCHandle.Alloc(0UL, GCHandleType.Pinned);
            try
            {
                IntPtr blackPixel = blackHandle.AddrOfPinnedObject();
                Format ssgiFmt = SelectSsgiFormat(device);
                int ssgiPitch = ssgiFmt == Format.R11G11B10_Float ? 4 : 8;
                FallbackBlackSsgiSrv = CreateBlackIndirectFallback(device, ssgiFmt, new DataRectangle(blackPixel, ssgiPitch));
                FallbackBlackSsrSrv = CreateBlackIndirectFallback(device, Format.R16G16B16A16_Float, new DataRectangle(blackPixel, 8));
            }
            finally
            {
                blackHandle.Free();
            }
        }

        static Format SelectSsgiFormat(DxDevice device)
        {
            const FormatSupport req = FormatSupport.Texture2D | FormatSupport.ShaderSample | FormatSupport.TypedUnorderedAccessView;
            try
            {
                if ((device.CheckFormatSupport(Format.R11G11B10_Float) & req) == req)
                    return Format.R11G11B10_Float;
            }
            catch { }
            return Format.R16G16B16A16_Float;
        }

        static ShaderResourceView CreateBlackIndirectFallback(DxDevice device, Format format, DataRectangle pixel)
        {
            using (var texture = new Texture2D(device, new Texture2DDescription
            {
                Width = 1,
                Height = 1,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
            }, pixel))
                return new ShaderResourceView(device, texture); // The SRV retains the native texture.
        }

        static DxBuffer CreateDynamicCb(DxDevice device, int byteSize)
        {
            int aligned = (byteSize + 15) & ~15;
            return new DxBuffer(device, new BufferDescription
            {
                SizeInBytes = aligned,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ConstantBuffer,
                CpuAccessFlags = CpuAccessFlags.Write,
            });
        }

        static void CreateTex2DUavSrv(DxDevice device, int w, int h, Format fmt, out Texture2D tex, out ShaderResourceView srv, out UnorderedAccessView uav)
        {
            tex = null;
            srv = null;
            uav = null;
            try
            {
                tex = new Texture2D(device, new Texture2DDescription
                {
                    Width = w,
                    Height = h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = fmt,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
                });
                srv = new ShaderResourceView(device, tex);
                uav = new UnorderedAccessView(device, tex);
            }
            catch
            {
                if (uav != null) { uav.Dispose(); uav = null; }
                if (srv != null) { srv.Dispose(); srv = null; }
                if (tex != null) { tex.Dispose(); tex = null; }
                throw;
            }
        }

        static int ComputeMaxUsefulMips(int w, int h, int requested)
        {
            int maxDim = Math.Min(w, h);
            int m = 1;
            while (m < requested && (maxDim >> m) >= 1)
                m++;
            return m;
        }

        T RetireOrDispose<T>(T obj, bool defer) where T : class, IDisposable
        {
            if (obj != null)
            {
                if (defer) _retiredDisposables.Add(obj);
                else obj.Dispose();
            }
            return null;
        }

        void DisposeScreenTargetsLocked(bool deferDisposal = false)
        {
            SharedBusPublisher.RevokeDepthPyramid(); // never leave a bag pointing at a retired / disposed pyramid SRV
            if (DepthPyramidMipUavs != null)
            {
                for (int i = 0; i < DepthPyramidMipUavs.Length; i++)
                    DepthPyramidMipUavs[i] = RetireOrDispose(DepthPyramidMipUavs[i], deferDisposal);
                DepthPyramidMipUavs = null;
            }
            DepthPyramidSrv = RetireOrDispose(DepthPyramidSrv, deferDisposal);
            DepthPyramidTex = RetireOrDispose(DepthPyramidTex, deferDisposal);

            RawAoUav = RetireOrDispose(RawAoUav, deferDisposal); RawAoSrv = RetireOrDispose(RawAoSrv, deferDisposal); RawAoTex = RetireOrDispose(RawAoTex, deferDisposal);
            DenoisedAoUav = RetireOrDispose(DenoisedAoUav, deferDisposal); DenoisedAoSrv = RetireOrDispose(DenoisedAoSrv, deferDisposal); DenoisedAoTex = RetireOrDispose(DenoisedAoTex, deferDisposal);
            RawBentUav = RetireOrDispose(RawBentUav, deferDisposal); RawBentSrv = RetireOrDispose(RawBentSrv, deferDisposal); RawBentTex = RetireOrDispose(RawBentTex, deferDisposal);
            ShaderResourceView oldBentSrv = DenoisedBentSrv;
            DenoisedBentSrv = null; // unpublish before dispose/retire so GetDenoisedBentSrv() never hands out a dead view
            RetireOrDispose(oldBentSrv, deferDisposal);
            DenoisedBentUav = RetireOrDispose(DenoisedBentUav, deferDisposal); DenoisedBentTex = RetireOrDispose(DenoisedBentTex, deferDisposal);

            Cmaa2EdgesUav = RetireOrDispose(Cmaa2EdgesUav, deferDisposal); Cmaa2EdgesSrv = RetireOrDispose(Cmaa2EdgesSrv, deferDisposal); Cmaa2EdgesTex = RetireOrDispose(Cmaa2EdgesTex, deferDisposal);
            Cmaa2BlendMetaUav = RetireOrDispose(Cmaa2BlendMetaUav, deferDisposal); Cmaa2BlendMetaSrv = RetireOrDispose(Cmaa2BlendMetaSrv, deferDisposal); Cmaa2BlendMetaTex = RetireOrDispose(Cmaa2BlendMetaTex, deferDisposal);
            Cmaa2OutUav = RetireOrDispose(Cmaa2OutUav, deferDisposal); Cmaa2OutSrv = RetireOrDispose(Cmaa2OutSrv, deferDisposal); Cmaa2OutTex = RetireOrDispose(Cmaa2OutTex, deferDisposal);

            DisposeIndirectTargetsLocked(deferDisposal: true);
            ScreenWidth = 0;
            ScreenHeight = 0;
            HasValidBentNormalsThisFrame = false;
            InvalidateDepthPyramid();
        }

        void DisposeIndirectTargetsLocked(bool deferDisposal)
        {
            DisposeSsgiTargetsLocked(deferDisposal);
            DisposeSsrTargetsLocked(deferDisposal);
            HalfWidth = 0;
            HalfHeight = 0;
        }

        void DisposeSsgiTargetsLocked(bool deferDisposal)
        {
            SsgiEmissiveHalfUav = RetireOrDispose(SsgiEmissiveHalfUav, deferDisposal); SsgiEmissiveHalfSrv = RetireOrDispose(SsgiEmissiveHalfSrv, deferDisposal); SsgiEmissiveHalfTex = RetireOrDispose(SsgiEmissiveHalfTex, deferDisposal);
            SsgiRawUav = RetireOrDispose(SsgiRawUav, deferDisposal); SsgiRawSrv = RetireOrDispose(SsgiRawSrv, deferDisposal); SsgiRawTex = RetireOrDispose(SsgiRawTex, deferDisposal);
            SsgiDenoisedUav = RetireOrDispose(SsgiDenoisedUav, deferDisposal); SsgiDenoisedSrv = RetireOrDispose(SsgiDenoisedSrv, deferDisposal); SsgiDenoisedTex = RetireOrDispose(SsgiDenoisedTex, deferDisposal);
        }

        void DisposeSsrTargetsLocked(bool deferDisposal)
        {
            SsrRawUav = RetireOrDispose(SsrRawUav, deferDisposal); SsrRawSrv = RetireOrDispose(SsrRawSrv, deferDisposal); SsrRawTex = RetireOrDispose(SsrRawTex, deferDisposal);
            SsrDenoisedUav = RetireOrDispose(SsrDenoisedUav, deferDisposal); SsrDenoisedSrv = RetireOrDispose(SsrDenoisedSrv, deferDisposal); SsrDenoisedTex = RetireOrDispose(SsrDenoisedTex, deferDisposal);
        }

        void DisposeTaauTargetsLocked(bool deferDisposal = false)
        {
            TaauHistoryAUav = RetireOrDispose(TaauHistoryAUav, deferDisposal); TaauHistoryASrv = RetireOrDispose(TaauHistoryASrv, deferDisposal); TaauHistoryATex = RetireOrDispose(TaauHistoryATex, deferDisposal);
            TaauHistoryBUav = RetireOrDispose(TaauHistoryBUav, deferDisposal); TaauHistoryBSrv = RetireOrDispose(TaauHistoryBSrv, deferDisposal); TaauHistoryBTex = RetireOrDispose(TaauHistoryBTex, deferDisposal);
            TaauNativeWidth = 0;
            TaauNativeHeight = 0;
            _taauHistoryFlip = false;
            _taauHistoryValid = false;
        }

        void DisposeProbeScratchLocked()
        {
            for (int i = 0; i < _probeScratchSets.Count; i++)
                _probeScratchSets[i].DisposeViews();
            _probeScratchSets.Clear();
        }

        void ClearTex2DArrayCacheLocked()
        {
            foreach (var kv in _tex2DArraySrvCache)
                if (kv.Value != null && !kv.Value.IsDisposed) kv.Value.Dispose();
            _tex2DArraySrvCache.Clear();
        }

        void DisposeDeviceResourcesLocked()
        {
            DisposeScreenTargetsLocked(); // Also retires indirect targets, drained below.
            DisposeTaauTargetsLocked();
            DisposeProbeScratchLocked();
            ClearTex2DArrayCacheLocked();
            DisposeRetiredLocked();
            _pendingSessionCleanup = false;

            DepthPyramidCs = DisposeRef(DepthPyramidCs);
            XeGtaoCs = DisposeRef(XeGtaoCs);
            XeGtaoDenoiseCs = DisposeRef(XeGtaoDenoiseCs);
            ShadowGatherSscsCs = DisposeRef(ShadowGatherSscsCs);
            Cmaa2EdgesCs = DisposeRef(Cmaa2EdgesCs);
            Cmaa2CandidatesCs = DisposeRef(Cmaa2CandidatesCs);
            Cmaa2ApplyCs = DisposeRef(Cmaa2ApplyCs);
            Cmaa2PresentVs = DisposeRef(Cmaa2PresentVs);
            Cmaa2PresentPs = DisposeRef(Cmaa2PresentPs);
            TaauResolveCs = DisposeRef(TaauResolveCs);
            TaauRcasPresentVs = DisposeRef(TaauRcasPresentVs);
            TaauRcasPresentPs = DisposeRef(TaauRcasPresentPs);
            EnvProbePrefilterCs = DisposeRef(EnvProbePrefilterCs);
            EnvProbeBlendCs = DisposeRef(EnvProbeBlendCs);
            SkyboxBakeCs = DisposeRef(SkyboxBakeCs);
            StarfieldVs = DisposeRef(StarfieldVs);
            StarfieldPs = DisposeRef(StarfieldPs);
            SsgiEmissivePrepCs = DisposeRef(SsgiEmissivePrepCs);
            SsgiSsilvbCs = DisposeRef(SsgiSsilvbCs);
            OpaqueHiZSsrCs = DisposeRef(OpaqueHiZSsrCs);
            IndirectDenoiseCs = DisposeRef(IndirectDenoiseCs);
            IndirectCompositeVs = DisposeRef(IndirectCompositeVs);
            IndirectCompositePs = DisposeRef(IndirectCompositePs);

            PointClampSampler = DisposeRef(PointClampSampler);
            LinearClampSampler = DisposeRef(LinearClampSampler);
            LinearWrapSampler = DisposeRef(LinearWrapSampler);
            ShadowCmpSampler = DisposeRef(ShadowCmpSampler);
            NoCullRaster = DisposeRef(NoCullRaster);
            IgnoreDepthState = DisposeRef(IgnoreDepthState);
            OpaqueBlendState = DisposeRef(OpaqueBlendState);
            AdditiveBlendState = DisposeRef(AdditiveBlendState);

            DepthPyramidCb = DisposeRef(DepthPyramidCb);
            XeGtaoCb = DisposeRef(XeGtaoCb);
            XeGtaoDenoiseCb = DisposeRef(XeGtaoDenoiseCb);
            ShadowGatherSscsCb = DisposeRef(ShadowGatherSscsCb);
            LightExtCb = DisposeRef(LightExtCb);
            OrbitalAtmoCb = DisposeRef(OrbitalAtmoCb);
            Cmaa2Cb = DisposeRef(Cmaa2Cb);
            TaauResolveCb = DisposeRef(TaauResolveCb);
            TaauRcasCb = DisposeRef(TaauRcasCb);
            EnvProbePrefilterCb = DisposeRef(EnvProbePrefilterCb);
            EnvProbeBlendCb = DisposeRef(EnvProbeBlendCb);
            SkyboxBakeCb = DisposeRef(SkyboxBakeCb);
            StarfieldCb = DisposeRef(StarfieldCb);
            SsgiEmissivePrepCb = DisposeRef(SsgiEmissivePrepCb);
            SsgiSsilvbCb = DisposeRef(SsgiSsilvbCb);
            OpaqueSsrCb = DisposeRef(OpaqueSsrCb);
            IndirectCompositeCb = DisposeRef(IndirectCompositeCb);

            FallbackBentSrv = DisposeRef(FallbackBentSrv);
            _fallbackBentTex = DisposeRef(_fallbackBentTex);
            FallbackDepthSrv = DisposeRef(FallbackDepthSrv);
            _fallbackDepthTex = DisposeRef(_fallbackDepthTex);
            FallbackWhiteAoSrv = DisposeRef(FallbackWhiteAoSrv);
            _fallbackWhiteAoTex = DisposeRef(_fallbackWhiteAoTex);
            FallbackBlackSsgiSrv = DisposeRef(FallbackBlackSsgiSrv);
            FallbackBlackSsrSrv = DisposeRef(FallbackBlackSsrSrv);

            ShadersReady = false;
            _devicePtr = IntPtr.Zero;
        }

        static T DisposeRef<T>(T obj) where T : class, IDisposable
        {
            if (obj != null) obj.Dispose();
            return null;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                DisposeDeviceResourcesLocked();
            }
        }
    }

    /// <summary>
    /// Immutable cubemap scratch (6-slice UAV array texture + per-mip UAVs) keyed by (size, mips, format).
    /// Lifetime is owned by SharedRenderResources; callers hold the reference only for one pass.
    /// </summary>
    public sealed class ProbeScratchSet
    {
        public readonly Texture2D Tex;
        public readonly UnorderedAccessView[] MipUavs;
        public readonly int Size;
        public readonly int Mips;
        public readonly Format Format;

        internal ProbeScratchSet(Texture2D tex, UnorderedAccessView[] mipUavs, int size, int mips, Format format)
        {
            Tex = tex;
            MipUavs = mipUavs;
            Size = size;
            Mips = mips;
            Format = format;
        }

        internal void DisposeViews()
        {
            for (int i = 0; i < MipUavs.Length; i++)
            {
                if (MipUavs[i] != null) { MipUavs[i].Dispose(); MipUavs[i] = null; }
            }
            if (Tex != null) Tex.Dispose();
        }
    }
}
