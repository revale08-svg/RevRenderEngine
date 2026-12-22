using System;
using System.IO;
using System.Threading;
using RevRenderBus;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.D3DCompiler;
using SharpDX.Mathematics.Interop;
using VRageMath;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using DxPrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Route 4C Tier-1 tiled spotlight GPU pass: PrepareSpotLights compute + LightSpotTiled additive fullscreen.
    /// Owns shaders and transient buffers; borrows blend/samplers/fullscreen helpers from <see cref="SharedRenderResources"/>.
    /// </summary>
    public sealed class TiledSpotlightPass
    {
        const int SpotStrideBytes = 144;
        const int MaxSpots = TiledSpotlightPolicyCore.MaxTiledSpotlights;
        const int MaxPsSrvSlots = 8;
        const int MaxCsSrvSlots = 2;
        const int MaxCsCbSlots = 1;

        static readonly object EnsureLock = new object();

        readonly Action<string> _log;
        readonly string _shaderDir;

        IntPtr _devicePtr;
        ComputeShader _prepareCs;
        VertexShader _tiledVs;
        PixelShader _tiledPs;
        DxBuffer _prepareCb;
        DxBuffer _tiledCb;
        DxBuffer _spotLightsBuf;
        DxBuffer _tileIndicesBuf;
        UnorderedAccessView _tileIndicesUav;
        ShaderResourceView _tileIndicesSrv;
        ShaderResourceView _spotLightsSrv;
        ShaderResourceView _dummyRoomMaskSrv;
        DxBuffer _dummyRoomMaskBuf;

        int _tileBufUints;
        int _screenW;
        int _screenH;
        string _initError;

        public bool IsReady
        {
            get
            {
                return _prepareCs != null && _tiledPs != null && _tiledVs != null
                    && _prepareCb != null && _tiledCb != null
                    && _spotLightsBuf != null && _spotLightsSrv != null && _dummyRoomMaskSrv != null;
            }
        }

        public TiledSpotlightPass(string shaderDir, Action<string> log)
        {
            _shaderDir = shaderDir ?? string.Empty;
            _log = log;
        }

        public void ResetResources()
        {
            lock (EnsureLock)
            {
                DisposeDeviceResources();
                _devicePtr = IntPtr.Zero;
                _initError = null;
                _tileBufUints = 0;
                _screenW = 0;
                _screenH = 0;
            }
        }

        public bool EnsureReady(DxDevice device, SharedRenderResources shared)
        {
            if (device == null || shared == null || string.IsNullOrEmpty(_shaderDir))
                return false;
            if (IsReady && _devicePtr == device.NativePointer && shared.ShadersReady)
                return true;

            lock (EnsureLock)
            {
                if (_devicePtr != IntPtr.Zero && _devicePtr != device.NativePointer)
                    DisposeDeviceResources();

                if (IsReady && _devicePtr == device.NativePointer && shared.ShadersReady)
                    return true;

                if (!shared.EnsureDevice(device))
                {
                    _initError = shared.ShaderError ?? "SharedRenderResources not ready";
                    return false;
                }

                try
                {
                    _prepareCs = CompileCs(device, "PrepareSpotLights.hlsl", "CSMain");
                    _tiledVs = CompileVs(device, "LightSpotTiled.hlsl", "VSMain");
                    _tiledPs = CompilePs(device, "LightSpotTiled.hlsl", "PSMain");
                    _prepareCb = CreateDynamicCb(device, 160);
                    _tiledCb = CreateDynamicCb(device, 112);
                    _spotLightsBuf = new DxBuffer(device, new BufferDescription
                    {
                        SizeInBytes = SpotStrideBytes * MaxSpots,
                        Usage = ResourceUsage.Dynamic,
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.Write,
                        OptionFlags = ResourceOptionFlags.BufferStructured,
                        StructureByteStride = SpotStrideBytes,
                    });
                    _spotLightsSrv = new ShaderResourceView(device, _spotLightsBuf);
                    CreateDummyRoomMask(device);
                    _devicePtr = device.NativePointer;
                    _initError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    _initError = ex.Message;
                    DisposeDeviceResources();
                    if (_log != null) _log("TiledSpotlightPass init failed: " + ex.Message);
                    return false;
                }
            }
        }

        public string InitError { get { return Volatile.Read(ref _initError); } }

        /// <summary>
        /// Uploads <paramref name="spotCount"/> lights, runs per-bucket prepare + tiled draw into <paramref name="lBufferRtv"/>.
        /// </summary>
        public bool RenderBuckets(
            DxDevice device,
            DxDeviceContext ctx,
            SharedRenderResources shared,
            EngineGpuTimer timer,
            RenderEngineConfig cfg,
            RenderTargetView lBufferRtv,
            ShaderResourceView gb0,
            ShaderResourceView gb1,
            ShaderResourceView gb2,
            ShaderResourceView nativeDepth,
            int width,
            int height,
            ref Matrix viewAt0,
            ref Matrix invProj,
            ref Matrix invViewProj,
            Vector3 eyeOffsetInWorld,
            float nearPlane,
            float aoSpotLight,
            SpotLightGpu[] spots,
            int spotCount,
            TiledSpotlightBucket[] buckets,
            int bucketCount,
            Func<int, ShaderResourceView> cookieSrvForTier1Index)
        {
            if (device == null || ctx == null || shared == null || cfg == null || lBufferRtv == null || gb0 == null || gb1 == null || gb2 == null
                || nativeDepth == null || spots == null || buckets == null || cookieSrvForTier1Index == null)
                return false;
            if (spotCount <= 0 || bucketCount <= 0 || width <= 0 || height <= 0 || !IsReady)
                return false;

            if (device.NativePointer != _devicePtr)
                return false;

            int tilesX = TiledSpotlightPolicyCore.TilesX(width);
            int tilesY = TiledSpotlightPolicyCore.TilesY(height);
            int tileUints = TiledSpotlightPolicyCore.TileIndexBufferUints(tilesX, tilesY);
            if (tilesX <= 0 || tilesY <= 0 || tileUints <= 0)
                return false;
            if (!EnsureTileIndices(device, tileUints, width, height))
                return false;

            float roomGridCount;
            ShaderResourceView roomMask = AcquireRoomMask(device, cfg, out roomGridCount);
            if (roomMask == null)
                roomMask = _dummyRoomMaskSrv;

            float safeNear = (float.IsNaN(nearPlane) || float.IsInfinity(nearPlane) || nearPlane <= 1e-5f) ? 0.05f : nearPlane;
            float safeAoSpot = (float.IsNaN(aoSpotLight) || float.IsInfinity(aoSpotLight)) ? 1f : aoSpotLight;

            int timerSlot = timer != null ? timer.BeginLayer(ctx, EnginePassId.TiledSpotlights) : -1;
            bool touchedCs = false;
            bool touchedGfx = false;
            try
            {
                var prepareFixed = new PrepareSpotLightsCbData
                {
                    ViewAt0T = Matrix.Transpose(viewAt0),
                    InvProjT = Matrix.Transpose(invProj),
                    ScreenWidth = (uint)width,
                    ScreenHeight = (uint)height,
                    TilesX = (uint)tilesX,
                    TilesY = (uint)tilesY,
                    MaxSpotsPerTile = (uint)TiledSpotlightPolicyCore.MaxSpotsPerTile,
                    NearPlane = safeNear,
                    SkyLinearDepth = RenderEngineMath.SkyLinearDepth,
                };

                ComputeShaderStage cs = ctx.ComputeShader;
                PixelShaderStage ps = ctx.PixelShader;
                VertexShaderStage vs = ctx.VertexShader;

                for (int bi = 0; bi < bucketCount; bi++)
                {
                    TiledSpotlightBucket bucket = buckets[bi];
                    if (bucket.Count <= 0)
                        continue;

                    prepareFixed.SpotCount = (uint)bucket.Count;
                    UploadSpots(ctx, spots, bucket.Offset, bucket.Count);
                    SharedRenderResources.UploadDynamicCb(ctx, _prepareCb, ref prepareFixed);

                    touchedCs = true;
                    cs.Set(_prepareCs);
                    cs.SetConstantBuffer(0, _prepareCb);
                    cs.SetShaderResource(0, nativeDepth);
                    cs.SetShaderResource(1, _spotLightsSrv);
                    cs.SetUnorderedAccessView(0, _tileIndicesUav);
                    ctx.Dispatch(tilesX, tilesY, 1);

                    cs.SetUnorderedAccessView(0, null);
                    cs.SetShaderResource(0, null);
                    cs.SetShaderResource(1, null);
                    cs.SetConstantBuffer(0, null);
                    cs.Set(null);

                    ShaderResourceView cookieSrv = null;
                    int cookieIdx = bucket.Offset;
                    if (bucket.CookiePtr != 0)
                        cookieSrv = cookieSrvForTier1Index(cookieIdx);

                    var tiledCb = new LightSpotTiledCbData
                    {
                        InvViewProjT = Matrix.Transpose(invViewProj),
                        ScreenWidth = (uint)width,
                        ScreenHeight = (uint)height,
                        TilesX = (uint)tilesX,
                        TilesY = (uint)tilesY,
                        MaxSpotsPerTile = (uint)TiledSpotlightPolicyCore.MaxSpotsPerTile,
                        RoomGridCount = (uint)Math.Max(0, (int)roomGridCount),
                        RoomLightEnabled = cfg.EnableRoomLightIsolation ? 1f : 0f,
                        AoSpotLight = safeAoSpot,
                        EyeOffsetInWorld = new Vector4(eyeOffsetInWorld.X, eyeOffsetInWorld.Y, eyeOffsetInWorld.Z, cookieSrv != null ? 1f : 0f),
                    };
                    SharedRenderResources.UploadDynamicCb(ctx, _tiledCb, ref tiledCb);

                    touchedGfx = true;
                    ctx.OutputMerger.SetTargets((DepthStencilView)null, lBufferRtv);
                    ctx.OutputMerger.SetBlendState(shared.AdditiveBlendState, new RawColor4(0f, 0f, 0f, 0f), -1);
                    ctx.OutputMerger.SetDepthStencilState(shared.IgnoreDepthState, 0);
                    ctx.Rasterizer.SetViewport(0f, 0f, width, height, 0f, 1f);
                    ctx.Rasterizer.State = shared.NoCullRaster;
                    ctx.InputAssembler.InputLayout = null;
                    ctx.InputAssembler.PrimitiveTopology = DxPrimitiveTopology.TriangleList;
                    vs.Set(_tiledVs);
                    ps.Set(_tiledPs);
                    ps.SetConstantBuffer(0, _tiledCb);
                    ps.SetShaderResource(0, gb0);
                    ps.SetShaderResource(1, gb1);
                    ps.SetShaderResource(2, gb2);
                    ps.SetShaderResource(3, nativeDepth);
                    ps.SetShaderResource(4, _spotLightsSrv);
                    ps.SetShaderResource(5, _tileIndicesSrv);
                    ps.SetShaderResource(6, cookieSrv);
                    ps.SetShaderResource(7, roomMask);
                    ps.SetSampler(0, shared.LinearClampSampler);
                    ctx.Draw(3, 0);

                    for (int i = 0; i < MaxPsSrvSlots; i++)
                        ps.SetShaderResource(i, null);
                    ps.SetSampler(0, null);
                    ps.SetConstantBuffer(0, null);
                    vs.Set(null);
                    ps.Set(null);
                }

                return true;
            }
            finally
            {
                if (timerSlot >= 0 && timer != null)
                    timer.EndLayer(ctx, EnginePassId.TiledSpotlights, timerSlot);

                if (touchedCs)
                {
                    ComputeShaderStage cs = ctx.ComputeShader;
                    cs.Set(null);
                    for (int i = 0; i < MaxCsCbSlots; i++) cs.SetConstantBuffer(i, null);
                    for (int i = 0; i < MaxCsSrvSlots; i++) cs.SetShaderResource(i, null);
                    cs.SetUnorderedAccessView(0, null);
                }

                if (touchedGfx)
                {
                    PixelShaderStage ps = ctx.PixelShader;
                    for (int i = 0; i < MaxPsSrvSlots; i++) ps.SetShaderResource(i, null);
                    ps.SetSampler(0, null);
                    ps.SetConstantBuffer(0, null);
                    ctx.VertexShader.Set(null);
                    ps.Set(null);
                    ctx.OutputMerger.ResetTargets();
                    ctx.OutputMerger.SetBlendState(null);
                    ctx.OutputMerger.SetDepthStencilState(null, 0);
                    ctx.Rasterizer.State = null;
                    ctx.InputAssembler.InputLayout = null;
                    ctx.InputAssembler.PrimitiveTopology = DxPrimitiveTopology.TriangleList;
                }
            }
        }

        void UploadSpots(DxDeviceContext ctx, SpotLightGpu[] spots, int offset, int count)
        {
            if (spots == null || count <= 0)
                return;
            int n = Math.Min(count, MaxSpots);
            if (offset < 0 || offset + n > spots.Length)
                n = Math.Max(0, Math.Min(n, spots.Length - offset));
            DataBox box = ctx.MapSubresource(_spotLightsBuf, 0, MapMode.WriteDiscard, MapFlags.None);
            try
            {
                IntPtr dst = box.DataPointer;
                for (int i = 0; i < n; i++)
                {
                    SpotLightGpu spot = spots[offset + i];
                    Utilities.Write(dst, ref spot);
                    dst = IntPtr.Add(dst, SpotStrideBytes);
                }
            }
            finally
            {
                ctx.UnmapSubresource(_spotLightsBuf, 0);
            }
        }

        static ShaderResourceView AcquireRoomMask(DxDevice device, RenderEngineConfig cfg, out float roomGridCount)
        {
            roomGridCount = 0f;
            if (cfg == null || !cfg.Enabled || !cfg.EnableRoomLightIsolation || !RenderBus.SupportsSharedResources)
                return null;

            long frame = RenderBus.CurrentFrameGen;
            object[] bag = RenderBus.TryAcquireSharedResource(SharedResourceKeys.RoomMask, frame);
            if (bag == null || (long)bag[SharedResourceBag.IdxFrameGen] != frame
                || (IntPtr)bag[SharedResourceBag.IdxDevicePtr] != device.NativePointer)
                return null;

            var srv = bag[SharedResourceBag.IdxSrvObject] as ShaderResourceView;
            var meta = bag[SharedResourceBag.IdxMetadata] as float[];
            if (srv == null || srv.IsDisposed || srv.NativePointer == IntPtr.Zero || meta == null || meta.Length < 4
                || !(meta[2] > 0.5f) || !(meta[0] >= 1f && meta[0] <= 16f))
                return null;
            roomGridCount = meta[0];
            return srv;
        }

        bool EnsureTileIndices(DxDevice device, int tileUints, int width, int height)
        {
            if (_tileIndicesBuf != null && _tileBufUints == tileUints && _screenW == width && _screenH == height)
                return true;

            if (_tileIndicesUav != null) _tileIndicesUav.Dispose();
            if (_tileIndicesSrv != null) _tileIndicesSrv.Dispose();
            if (_tileIndicesBuf != null) _tileIndicesBuf.Dispose();
            _tileIndicesUav = null;
            _tileIndicesSrv = null;
            _tileIndicesBuf = null;

            int bytes = Math.Max(tileUints, 1) * sizeof(uint);
            _tileIndicesBuf = new DxBuffer(device, new BufferDescription
            {
                SizeInBytes = bytes,
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.UnorderedAccess | BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.BufferStructured,
                StructureByteStride = sizeof(uint),
            });
            _tileIndicesUav = new UnorderedAccessView(device, _tileIndicesBuf);
            _tileIndicesSrv = new ShaderResourceView(device, _tileIndicesBuf);
            _tileBufUints = tileUints;
            _screenW = width;
            _screenH = height;
            return true;
        }

        void CreateDummyRoomMask(DxDevice device)
        {
            var cell = new Vector4[1];
            cell[0] = Vector4.Zero;
            _dummyRoomMaskBuf = DxBuffer.Create(device, BindFlags.ShaderResource, cell, 0, ResourceUsage.Immutable,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 16);
            _dummyRoomMaskSrv = new ShaderResourceView(device, _dummyRoomMaskBuf);
        }

        static DxBuffer CreateDynamicCb(DxDevice device, int sizeBytes)
        {
            return new DxBuffer(device, new BufferDescription
            {
                SizeInBytes = sizeBytes,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ConstantBuffer,
                CpuAccessFlags = CpuAccessFlags.Write,
            });
        }

        ComputeShader CompileCs(DxDevice device, string file, string entry)
        {
            string full = Path.Combine(_shaderDir, file);
            using (CompilationResult res = ShaderBytecode.CompileFromFile(full, entry, "cs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None))
            {
                if (res.Bytecode == null)
                    throw new InvalidOperationException("CS compile failed (" + file + "): " + res.Message);
                return new ComputeShader(device, res.Bytecode);
            }
        }

        VertexShader CompileVs(DxDevice device, string file, string entry)
        {
            string full = Path.Combine(_shaderDir, file);
            using (CompilationResult res = ShaderBytecode.CompileFromFile(full, entry, "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None))
            {
                if (res.Bytecode == null)
                    throw new InvalidOperationException("VS compile failed (" + file + "): " + res.Message);
                return new VertexShader(device, res.Bytecode);
            }
        }

        PixelShader CompilePs(DxDevice device, string file, string entry)
        {
            string full = Path.Combine(_shaderDir, file);
            using (CompilationResult res = ShaderBytecode.CompileFromFile(full, entry, "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None))
            {
                if (res.Bytecode == null)
                    throw new InvalidOperationException("PS compile failed (" + file + "): " + res.Message);
                return new PixelShader(device, res.Bytecode);
            }
        }

        void DisposeDeviceResources()
        {
            if (_prepareCs != null) _prepareCs.Dispose();
            if (_tiledVs != null) _tiledVs.Dispose();
            if (_tiledPs != null) _tiledPs.Dispose();
            if (_prepareCb != null) _prepareCb.Dispose();
            if (_tiledCb != null) _tiledCb.Dispose();
            if (_spotLightsSrv != null) _spotLightsSrv.Dispose();
            if (_spotLightsBuf != null) _spotLightsBuf.Dispose();
            if (_tileIndicesUav != null) _tileIndicesUav.Dispose();
            if (_tileIndicesSrv != null) _tileIndicesSrv.Dispose();
            if (_tileIndicesBuf != null) _tileIndicesBuf.Dispose();
            if (_dummyRoomMaskSrv != null) _dummyRoomMaskSrv.Dispose();
            if (_dummyRoomMaskBuf != null) _dummyRoomMaskBuf.Dispose();
            _prepareCs = null;
            _tiledVs = null;
            _tiledPs = null;
            _prepareCb = null;
            _tiledCb = null;
            _spotLightsSrv = null;
            _spotLightsBuf = null;
            _tileIndicesUav = null;
            _tileIndicesSrv = null;
            _tileIndicesBuf = null;
            _dummyRoomMaskSrv = null;
            _dummyRoomMaskBuf = null;
        }
    }
}