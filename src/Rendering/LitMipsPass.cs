using System;
using System.IO;
using RevRenderBus;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using DxDevice = SharpDX.Direct3D11.Device;

namespace Revale.RenderEngine
{
    public sealed class LitMipsPass : IDisposable
    {
        const Format TextureFormat = Format.R16G16B16A16_Float;
        public const string Key = "RevRenderEngine/LitMips";
        internal const string Owner = "RevRenderEngine.LitMips";
        internal const string Demand = "litMips";
        internal const int SourceSlot = 106;
        readonly string _shaderPath;
        readonly object _sync = new object();
        static LitMipsPass _session;
        bool _disposed;
        volatile bool _resetPending;
        IntPtr _device;
        ComputeShader _shader;
        Texture2D _texture;
        ShaderResourceView _view;
        ShaderResourceView[] _sourceMips;
        UnorderedAccessView[] _destinationMips;
        object[] _bag;
        int _width, _height;
        bool _published;

        public LitMipsPass(string shaderDirectory)
        {
            _shaderPath = Path.Combine(shaderDirectory, "LitMipsDownsample.hlsl");
        }

        public static bool ShouldRun(RenderEngineConfig config, bool demand, bool msaa)
            => config.Enabled && !msaa && (config.EnableLitMips || demand);

        internal void Run(StageContext stage, RenderEngineConfig config)
        {
            DrainPendingReset();
            bool want = RenderEngineHooks.SessionLoaded && ShouldRun(config, RenderBus.HasConsumerDemand(Demand), stage.Msaa);
            if (!want && _shader == null) return;
            lock (_sync)
            {
                if (_disposed) return;
                if (!want || !RenderEngineHooks.SessionLoaded)
                {
                    ResetTargets();
                    return;
                }

                var device = RenderBus.GetDevice();
                var size = RenderEngineHooks.GetResourceSizeOf(stage.LBuffer);
                if (device == null || stage.DeviceContext == null || size.X <= 0 || size.Y <= 0)
                {
                    ResetTargets();
                    return;
                }
                var handles = RenderBus.Handles;
                var source = handles.GetRawSrv(stage.LBuffer);
                if (source == null)
                {
                    ResetTargets();
                    return;
                }

                try
                {
                    // Tone mapping reads LBuffer next. Unbind it as an output instead of making another HDR copy.
                    handles.SetRtvNull(stage.RenderContext);
                    Execute(device, stage.DeviceContext, source, size.X, size.Y);
                    if (_bag == null)
                        _bag = SharedResourceBag.Create(Owner, SharedResourceKind.Texture2D, _device, _view.NativePointer,
                            _view, _width, _height, _destinationMips.Length, (int)TextureFormat, 0, 0, _width, _height, null);
                    _published = RenderBus.PublishSharedResource(Owner, Key, _bag);
                }
                catch
                {
                    ResetTargets();
                    throw; // The bus logs and isolates the pass fault.
                }
                finally
                {
                    handles.ResyncComputeFrameConstants(stage.RenderContext, stage.DeviceContext);
                }
            }
        }

        public Texture2D Execute(DxDevice device, DeviceContext context, ShaderResourceView source, int width, int height)
        {
            if (_device != device.NativePointer || _width != width || _height != height)
                Allocate(device, width, height);

            var compute = context.ComputeShader;
            try
            {
                compute.Set(_shader);
                for (int mip = 0; mip < _destinationMips.Length; mip++)
                {
                    compute.SetShaderResource(SourceSlot, mip == 0 ? source : _sourceMips[mip - 1]);
                    compute.SetUnorderedAccessView(0, _destinationMips[mip]);
                    context.Dispatch(RenderEngineMath.DispatchGroups(Math.Max(1, width >> mip), 8),
                        RenderEngineMath.DispatchGroups(Math.Max(1, height >> mip), 8), 1);
                    compute.SetUnorderedAccessView(0, null);
                }
            }
            finally
            {
                compute.SetUnorderedAccessView(0, null);
                compute.SetShaderResource(SourceSlot, null);
                compute.Set(null);
            }
            return _texture;
        }

        void Allocate(DxDevice device, int width, int height)
        {
            ResetTargets();
            int mips = 1;
            for (int extent = Math.Max(width, height); extent > 1; extent >>= 1) mips++;
            try
            {
                using (var compiled = ShaderBytecode.CompileFromFile(_shaderPath, "CSMain", "cs_5_0",
                    ShaderFlags.OptimizationLevel3 | ShaderFlags.WarningsAreErrors, EffectFlags.None))
                    _shader = new ComputeShader(device, compiled.Bytecode);
                _texture = new Texture2D(device, new Texture2DDescription
                {
                    Width = width, Height = height, MipLevels = mips, ArraySize = 1, Format = TextureFormat,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess
                });
                _view = new ShaderResourceView(device, _texture);
                _sourceMips = new ShaderResourceView[mips - 1];
                _destinationMips = new UnorderedAccessView[mips];
                for (int mip = 0; mip < mips; mip++)
                {
                    if (mip + 1 < mips)
                        _sourceMips[mip] = new ShaderResourceView(device, _texture, new ShaderResourceViewDescription
                        {
                            Format = TextureFormat, Dimension = SharpDX.Direct3D.ShaderResourceViewDimension.Texture2D,
                            Texture2D = new ShaderResourceViewDescription.Texture2DResource { MostDetailedMip = mip, MipLevels = 1 }
                        });
                    _destinationMips[mip] = new UnorderedAccessView(device, _texture, new UnorderedAccessViewDescription
                    {
                        Format = TextureFormat, Dimension = UnorderedAccessViewDimension.Texture2D,
                        Texture2D = new UnorderedAccessViewDescription.Texture2DResource { MipSlice = mip }
                    });
                }
                _width = width;
                _height = height;
                _device = device.NativePointer;
            }
            catch
            {
                ResetTargets();
                throw;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                ResetTargets();
            }
        }

        public static void BindSession(LitMipsPass pass) { _session = pass; }

        public static void UnbindSession(LitMipsPass pass)
        {
            if (ReferenceEquals(_session, pass)) _session = null;
        }

        public static void DrainSessionOnRenderThread()
        {
            LitMipsPass pass = _session;
            if (pass != null) pass.DrainPendingReset();
        }

        /// <summary>Any thread: asks the render thread to free GPU resources at its next safe point.</summary>
        public void RequestReset()
        {
            _resetPending = true;
        }

        /// <summary>Render thread only. Returns true when a pending reset ran.</summary>
        public bool DrainPendingReset()
        {
            if (!_resetPending) return false;
            _resetPending = false;
            Reset();
            return true;
        }

        internal void Reset()
        {
            lock (_sync) ResetTargets();
        }

        void ResetTargets()
        {
            if (_published) RenderBus.RevokeSharedResource(Owner, Key);
            _published = false;
            _bag = null;
            if (_sourceMips != null)
                foreach (var mip in _sourceMips) mip?.Dispose();
            if (_destinationMips != null)
                foreach (var mip in _destinationMips) mip?.Dispose();
            _view?.Dispose();
            _texture?.Dispose();
            _shader?.Dispose();
            _sourceMips = null;
            _destinationMips = null;
            _view = null;
            _texture = null;
            _shader = null;
            _device = IntPtr.Zero;
        }
    }
}
