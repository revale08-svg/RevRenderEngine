using System;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using DxResource = SharpDX.Direct3D11.Resource;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Persistent world-locked HDR galactic cubemaps: main (2048^2 Balanced/High, 1024^2 Low) and the 128^2 EnvProbe indirect companion,
    /// using R11G11B10_Float (RGBA16F fallback) with full mip chains. Baked 1 cube face per call (both cubes) so the whole bake is amortised
    /// over 6 frames, followed by GenerateMips. Runtime cost after the bake is zero (the cubes are simply bound instead of Keen's).
    /// </summary>
    public sealed class SkyboxPass : IDisposable
    {
        public const int IndirectResolution = 128;
        // Calibrated against Workshop 670718659 (pre-SkyboxBrightness linear mean 0.0038, p99 0.070, p99.9 0.287, max 1.0) so the
        // 6-face mean stays <= 0.008 (MyEyeAdaptation dark floor) while the core / nebulae / M31 carry real HDR range.
        public const float CoreLuma = 0.24f;
        public const float DiskLuma = 0.085f;
        public const float FloorLuma = 0.000025f;
        public const float NebulaLuma = 0.085f;
        const uint DitherSeed = 0xB16B00B5u;

        sealed class Cube
        {
            public Texture2D Tex;
            public ShaderResourceView Srv;
            public UnorderedAccessView Uav;
            public int Resolution;
            public int Mips;

            public void Dispose()
            {
                if (Uav != null) Uav.Dispose();
                if (Srv != null) Srv.Dispose();
                if (Tex != null) Tex.Dispose();
                Uav = null; Srv = null; Tex = null;
            }
        }

        Cube _main;
        Cube _indirect;
        IntPtr _devicePtr;
        int _nextFace;
        volatile bool _ready;

        public bool Ready
        {
            get { return _ready && _main != null && _main.Srv != null && !_main.Srv.IsDisposed && _indirect != null && !_indirect.Srv.IsDisposed; }
        }

        public int MainResolution { get { return _main == null ? 0 : _main.Resolution; } }
        public int BakedFaces { get { return _ready ? 6 : _nextFace; } }
        public ShaderResourceView MainSrv { get { return _main == null ? null : _main.Srv; } }
        public ShaderResourceView IndirectSrv { get { return _indirect == null ? null : _indirect.Srv; } }

        /// <summary>Low 1024^2, Balanced/High 2048^2 per face (the Workshop 670718659 reference is 4096^2 DXT5 = 100 MB; R11G11B10F 2048^2 x 6 + mips = 134 MB, true HDR).</summary>
        public static int ResolutionForQuality(RenderQualityPreset q)
        {
            return q == RenderQualityPreset.Low ? 1024 : 2048;
        }

        const FormatSupport RequiredCubeSupport = FormatSupport.TextureCube | FormatSupport.ShaderSample | FormatSupport.TypedUnorderedAccessView
            | FormatSupport.RenderTarget | FormatSupport.MipAutogen;

        /// <summary>R11G11B10_Float (half the VRAM of RGBA16F, no alpha needed) when the device allows typed UAV stores + mip autogen; else R16G16B16A16_Float.</summary>
        public static Format SelectCubeFormat(DxDevice device)
        {
            try
            {
                if ((device.CheckFormatSupport(Format.R11G11B10_Float) & RequiredCubeSupport) == RequiredCubeSupport)
                    return Format.R11G11B10_Float;
            }
            catch { }
            return Format.R16G16B16A16_Float;
        }

        static int MipCount(int res)
        {
            int m = 1;
            while ((res >> m) > 0) m++;
            return m;
        }

        static Cube CreateCube(DxDevice device, int res, Format format)
        {
            var c = new Cube { Resolution = res, Mips = MipCount(res) };
            try
            {
                c.Tex = new Texture2D(device, new Texture2DDescription
                {
                    Width = res,
                    Height = res,
                    MipLevels = c.Mips,
                    ArraySize = 6,
                    Format = format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess | BindFlags.RenderTarget,
                    OptionFlags = ResourceOptionFlags.TextureCube | ResourceOptionFlags.GenerateMipMaps,
                });
                c.Uav = new UnorderedAccessView(device, c.Tex, new UnorderedAccessViewDescription
                {
                    Format = format,
                    Dimension = UnorderedAccessViewDimension.Texture2DArray,
                    Texture2DArray = { MipSlice = 0, FirstArraySlice = 0, ArraySize = 6 },
                });
                c.Srv = new ShaderResourceView(device, c.Tex, new ShaderResourceViewDescription
                {
                    Format = format,
                    Dimension = ShaderResourceViewDimension.TextureCube,
                    TextureCube = { MostDetailedMip = 0, MipLevels = c.Mips },
                });
                return c;
            }
            catch
            {
                c.Dispose();
                throw;
            }
        }

        /// <summary>(Re)creates the cubes when the device or the requested resolution changed; restarts the bake.</summary>
        public bool EnsureResources(DxDevice device, int mainResolution)
        {
            if (device == null) return false;
            if (_main != null && _devicePtr == device.NativePointer && _main.Resolution == mainResolution)
                return true;
            ReleaseCubes();
            Format format = SelectCubeFormat(device);
            try
            {
                _main = CreateCube(device, mainResolution, format);
                _indirect = CreateCube(device, IndirectResolution, format);
            }
            catch
            {
                ReleaseCubes();
                if (format == Format.R16G16B16A16_Float)
                    throw;
                try
                {
                    _main = CreateCube(device, mainResolution, Format.R16G16B16A16_Float);
                    _indirect = CreateCube(device, IndirectResolution, Format.R16G16B16A16_Float);
                }
                catch
                {
                    ReleaseCubes();
                    throw;
                }
            }
            _devicePtr = device.NativePointer;
            _nextFace = 0;
            _ready = false;
            return true;
        }

        public void RestartBake()
        {
            _nextFace = 0;
            _ready = false;
        }

        /// <summary>Bakes the next face of both cubes; after face 5 generates the mip chains and marks the cubes Ready.</summary>
        public bool BakeNextFace(DxDeviceContext ctx, SharedRenderResources res, out bool touchedCompute)
        {
            touchedCompute = false;
            if (_ready || ctx == null || res == null || !res.ShadersReady || _main == null || _indirect == null)
                return _ready;

            var cs = ctx.ComputeShader;
            touchedCompute = true;
            try
            {
                cs.Set(res.SkyboxBakeCs);
                cs.SetConstantBuffer(0, res.SkyboxBakeCb);
                BakeFace(ctx, cs, res, _main, 0u);
                BakeFace(ctx, cs, res, _indirect, 1u);
            }
            finally
            {
                cs.SetUnorderedAccessView(0, null);
                cs.SetConstantBuffer(0, null);
                cs.Set(null);
            }

            _nextFace++;
            if (_nextFace >= 6)
            {
                ctx.GenerateMips(_main.Srv);
                ctx.GenerateMips(_indirect.Srv);
                _ready = true;
            }
            return _ready;
        }

        void BakeFace(DxDeviceContext ctx, ComputeShaderStage cs, SharedRenderResources res, Cube cube, uint indirect)
        {
            var cb = new SkyboxBakeCbData
            {
                Resolution = (uint)cube.Resolution,
                FaceId = (uint)_nextFace,
                Indirect = indirect,
                DitherSeed = DitherSeed,
                PoleX = GalacticFrame.Pole.X, PoleY = GalacticFrame.Pole.Y, PoleZ = GalacticFrame.Pole.Z, CoreLuma = CoreLuma,
                CenterX = GalacticFrame.Center.X, CenterY = GalacticFrame.Center.Y, CenterZ = GalacticFrame.Center.Z, DiskLuma = DiskLuma,
                AntiX = GalacticFrame.Anti.X, AntiY = GalacticFrame.Anti.Y, AntiZ = GalacticFrame.Anti.Z, FloorLuma = FloorLuma,
                EclipticX = GalacticFrame.EclipticPole.X, EclipticY = GalacticFrame.EclipticPole.Y, EclipticZ = GalacticFrame.EclipticPole.Z, NebulaLuma = NebulaLuma,
            };
            SharedRenderResources.UploadDynamicCb(ctx, res.SkyboxBakeCb, ref cb);
            cs.SetUnorderedAccessView(0, cube.Uav);
            int groups = RenderEngineMath.DispatchGroups(cube.Resolution, 8);
            ctx.Dispatch(groups, groups, 1);
            cs.SetUnorderedAccessView(0, null);
        }

        void ReleaseCubes()
        {
            _ready = false;
            if (_main != null) _main.Dispose();
            if (_indirect != null) _indirect.Dispose();
            _main = null;
            _indirect = null;
            _devicePtr = IntPtr.Zero;
        }

        /// <summary>Render thread only (never while a deferred context may still reference the SRVs).</summary>
        public void Dispose()
        {
            ReleaseCubes();
        }
    }
}
