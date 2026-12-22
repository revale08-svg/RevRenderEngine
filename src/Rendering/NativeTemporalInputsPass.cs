using System;
using System.IO;
using System.Runtime.InteropServices;
using SharpDX;
using RevRenderBus;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRageMath;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Standalone compute producer for per-object/per-bone velocity and a reactive mask.
    /// Does not expand Keen's G-buffer MRT. Allocates nothing while production is refused.
    /// </summary>
    public sealed class NativeTemporalInputsPass : IDisposable
    {
        public const string Owner = "RevRenderEngine.NativeTemporal";
        public const int ActorSlot = 110;
        public const int DepthSlot = 111;
        public const int ColorSlot = 110;
        public const int PrevColorSlot = 111;
        public const int ReactiveDepthSlot = 112;
        public const int ReactiveActorSlot = 113;
        public const int CbSlot = 2;

        readonly string _velocityShader;
        readonly string _reactiveShader;
        readonly object _sync = new object();
        readonly ActorGpuRecord[] _upload = new ActorGpuRecord[ActorHistoryTracker.MaxUpload];
        readonly ActorHistoryTracker _history;
        readonly Action<string> _log;
        bool _disposed;
        volatile bool _resetPending;
        bool _velocityProduced, _reactiveProduced;
        bool _velocityShaderFaulted, _reactiveShaderFaulted;
        IntPtr _device;
        int _width, _height;
        ComputeShader _velocityCs, _reactiveCs;
        DxBuffer _cb;
        DxBuffer _actors;
        ShaderResourceView _actorSrv;
        Texture2D _velocityTex, _reactiveTex;
        UnorderedAccessView _velocityUav, _reactiveUav;
        ShaderResourceView _velocitySrv, _reactiveSrv;
        object[] _velocityBag, _reactiveBag;
        bool _velocityPublished, _reactivePublished;

        public NativeTemporalInputsPass(string shaderDirectory, ActorHistoryTracker history, Action<string> log = null)
        {
            _velocityShader = Path.Combine(shaderDirectory ?? "", "ObjectVelocity.hlsl");
            _reactiveShader = Path.Combine(shaderDirectory ?? "", "ReactiveMaskPass.hlsl");
            _history = history ?? new ActorHistoryTracker();
            _log = log;
        }

        public ActorHistoryTracker History { get { return _history; } }
        public ShaderResourceView VelocitySrv { get { return _velocitySrv; } }
        public ShaderResourceView ReactiveSrv { get { return _reactiveSrv; } }
        public bool HasVelocityTarget { get { return _velocityTex != null; } }
        public bool HasReactiveTarget { get { return _reactiveTex != null; } }
        public bool VelocityPublished { get { return _velocityPublished; } }
        public bool ReactivePublished { get { return _reactivePublished; } }
        /// <summary>True only while the velocity target holds data written for the CURRENT frame.</summary>
        public bool VelocityProducedThisFrame { get { return _velocityProduced; } }
        /// <summary>True only while the reactive target holds data written for the CURRENT frame.</summary>
        public bool ReactiveProducedThisFrame { get { return _reactiveProduced; } }
        public bool ShaderFaulted { get { return _velocityShaderFaulted || _reactiveShaderFaulted; } }

        /// <summary>
        /// Render thread only. Returns true when ANY compute state was touched, so the caller resyncs Keen's
        /// MyRenderContext CS cache even if the consuming TAAU pass bails out afterwards.
        /// </summary>
        public bool Produce(
            DxDevice device,
            DeviceContext context,
            ShaderResourceView color,
            ShaderResourceView depth,
            ShaderResourceView prevColor,
            int width,
            int height,
            bool masterEnabled,
            bool motionVectors,
            bool reactiveMask,
            bool taau,
            bool msaa,
            bool anomalyVelocityLive,
            bool anomalyReactiveLive,
            ref Matrix currInvViewProj,
            ref Matrix prevViewProj,
            Vector3D currCam,
            Vector3D prevCam,
            Vector2 jitterPx)
        {
            DrainPendingReset();
            _velocityProduced = false;
            _reactiveProduced = false;
            bool wantV = NativeTemporalInputsPolicy.ShouldProduceVelocity(masterEnabled, motionVectors, taau, msaa, anomalyVelocityLive);
            bool wantR = NativeTemporalInputsPolicy.ShouldProduceReactive(masterEnabled, reactiveMask, taau, msaa, anomalyReactiveLive);
            if (msaa || !taau || !masterEnabled || (!wantV && !wantR))
            {
                ReleaseIfAllocated();
                return false;
            }
            if (device == null || context == null || width <= 0 || height <= 0)
            {
                ReleaseIfAllocated();
                return false;
            }
            lock (_sync)
            {
                if (_disposed) return false;
                int actors = _history.CopyMoving(_upload, 0.002f, currCam, prevCam);
                // Anomaly owning one side must not keep ~8 MB of our unused targets resident.
                if (!wantV) ReleaseVelocityTargets();
                if (!wantR) ReleaseReactiveTargets();
                Ensure(device, width, height, wantV, wantR);
                var cb = new NativeTemporalCbData
                {
                    CurrInvViewProj = Matrix.Transpose(currInvViewProj),
                    PrevViewProj = Matrix.Transpose(prevViewProj),
                    InvSize = new Vector2(1f / width, 1f / height),
                    Size = new Vector2(width, height),
                    ActorCount = (uint)actors,
                    Sentinel = NativeTemporalInputsPolicy.SentinelPixels,
                    EmissiveLuma = 0.85f,
                    LumaChange = 0.25f,
                    DepthEdge = 0.02f,
                    HasPrevColor = prevColor != null ? 1u : 0u,
                    JitterPx = jitterPx,
                    InvInternalSize = new Vector2(1f / width, 1f / height),
                };
                bool didVelocity, didReactive;
                Dispatch(context, color, depth, prevColor, ref cb, wantV && actors > 0, wantR, out didVelocity, out didReactive);
                _velocityProduced = didVelocity;
                _reactiveProduced = didReactive;
                Publish(device, didVelocity, didReactive, width, height);
                return true;
            }
        }

        public Texture2D ExecuteVelocity(DxDevice device, DeviceContext context, ShaderResourceView depth, int width, int height,
            ActorGpuRecord[] actors, int actorCount, ref Matrix currInv, ref Matrix prevVp, Vector2 jitterPx = default(Vector2))
        {
            return ExecuteOne(device, context, null, depth, null, width, height, actors, actorCount, ref currInv, ref prevVp, true, jitterPx);
        }

        public Texture2D ExecuteReactive(DxDevice device, DeviceContext context, ShaderResourceView color, ShaderResourceView prev,
            ShaderResourceView depth, int width, int height, ActorGpuRecord[] actors, int actorCount,
            ref Matrix currInv, ref Matrix prevVp, Vector2 jitterPx = default(Vector2))
        {
            ExecuteOne(device, context, color, depth, prev, width, height, actors, actorCount, ref currInv, ref prevVp, false, jitterPx);
            return _reactiveTex;
        }

        Texture2D ExecuteOne(DxDevice device, DeviceContext context, ShaderResourceView color, ShaderResourceView depth,
            ShaderResourceView prev, int width, int height, ActorGpuRecord[] actors, int actorCount,
            ref Matrix currInv, ref Matrix prevVp, bool velocity, Vector2 jitterPx)
        {
            lock (_sync)
            {
                if (actorCount < 0) actorCount = 0;
                if (actors != null && actorCount > _upload.Length) actorCount = _upload.Length;
                for (int i = 0; i < actorCount; i++)
                    _upload[i] = actors[i];
                Ensure(device, width, height, velocity, !velocity);
                var cb = new NativeTemporalCbData
                {
                    CurrInvViewProj = Matrix.Transpose(currInv),
                    PrevViewProj = Matrix.Transpose(prevVp),
                    InvSize = new Vector2(1f / width, 1f / height),
                    Size = new Vector2(width, height),
                    ActorCount = (uint)actorCount,
                    Sentinel = NativeTemporalInputsPolicy.SentinelPixels,
                    EmissiveLuma = 0.85f,
                    LumaChange = 0.25f,
                    DepthEdge = 0.02f,
                    HasPrevColor = prev != null ? 1u : 0u,
                    JitterPx = jitterPx,
                    InvInternalSize = new Vector2(1f / width, 1f / height),
                };
                bool didVelocity, didReactive;
                // Same gate as Produce: with zero moving actors the velocity target keeps the PREVIOUS frame's content.
                Dispatch(context, color, depth, prev, ref cb, velocity && actorCount > 0, !velocity, out didVelocity, out didReactive);
                if (velocity) _velocityProduced = didVelocity;
                else _reactiveProduced = didReactive;
                return velocity ? _velocityTex : _reactiveTex;
            }
        }

        void Dispatch(DeviceContext context, ShaderResourceView color, ShaderResourceView depth, ShaderResourceView prev,
            ref NativeTemporalCbData cb, bool velocity, bool reactive, out bool dispatchedVelocity, out bool dispatchedReactive)
        {
            dispatchedVelocity = false;
            dispatchedReactive = false;
            var cs = context.ComputeShader;
            try
            {
                UploadActors(context, (int)cb.ActorCount);
                SharedRenderResources.UploadDynamicCb(context, _cb, ref cb);
                cs.SetConstantBuffer(CbSlot, _cb);
                if (velocity && _velocityCs != null && _velocityUav != null && depth != null)
                {
                    cs.Set(_velocityCs);
                    cs.SetShaderResource(ActorSlot, _actorSrv);
                    cs.SetShaderResource(DepthSlot, depth);
                    cs.SetUnorderedAccessView(0, _velocityUav);
                    context.Dispatch(RenderEngineMath.DispatchGroups(_width, 8), RenderEngineMath.DispatchGroups(_height, 8), 1);
                    dispatchedVelocity = true;
                    cs.SetUnorderedAccessView(0, null);
                    cs.SetShaderResource(ActorSlot, null);
                    cs.SetShaderResource(DepthSlot, null);
                }
                if (reactive && _reactiveCs != null && _reactiveUav != null && color != null && depth != null)
                {
                    cs.Set(_reactiveCs);
                    cs.SetShaderResource(ColorSlot, color);
                    cs.SetShaderResource(PrevColorSlot, prev);
                    cs.SetShaderResource(ReactiveDepthSlot, depth);
                    cs.SetShaderResource(ReactiveActorSlot, _actorSrv);
                    cs.SetUnorderedAccessView(0, _reactiveUav);
                    context.Dispatch(RenderEngineMath.DispatchGroups(_width, 8), RenderEngineMath.DispatchGroups(_height, 8), 1);
                    dispatchedReactive = true;
                }
            }
            finally
            {
                cs.SetUnorderedAccessView(0, null);
                cs.SetShaderResource(ActorSlot, null);
                cs.SetShaderResource(DepthSlot, null);
                cs.SetShaderResource(ColorSlot, null);
                cs.SetShaderResource(PrevColorSlot, null);
                cs.SetShaderResource(ReactiveDepthSlot, null);
                cs.SetShaderResource(ReactiveActorSlot, null);
                cs.SetConstantBuffer(CbSlot, null);
                cs.Set(null);
            }
        }

        void UploadActors(DeviceContext context, int count)
        {
            if (_actors == null || count <= 0) return;
            DataBox box = context.MapSubresource(_actors, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            GCHandle pin = GCHandle.Alloc(_upload, GCHandleType.Pinned);
            try
            {
                Utilities.CopyMemory(box.DataPointer, pin.AddrOfPinnedObject(), count * Marshal.SizeOf(typeof(ActorGpuRecord)));
            }
            finally
            {
                pin.Free();
                context.UnmapSubresource(_actors, 0);
            }
        }

        void Ensure(DxDevice device, int width, int height, bool velocity, bool reactive)
        {
            if (_device != device.NativePointer || _width != width || _height != height)
                ResetTargets();
            if (_cb == null)
            {
                _cb = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = Marshal.SizeOf(typeof(NativeTemporalCbData)),
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });
                _actors = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = ActorHistoryTracker.MaxUpload * Marshal.SizeOf(typeof(ActorGpuRecord)),
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = Marshal.SizeOf(typeof(ActorGpuRecord)),
                });
                _actorSrv = new ShaderResourceView(device, _actors);
            }
            if (velocity && _velocityTex == null && !_velocityShaderFaulted)
            {
                ComputeShader cs = CompileCs(device, _velocityShader, ref _velocityShaderFaulted);
                if (cs != null)
                {
                    _velocityCs = cs;
                    _velocityTex = new Texture2D(device, TargetDesc(width, height, Format.R16G16_Float));
                    _velocityUav = new UnorderedAccessView(device, _velocityTex);
                    _velocitySrv = new ShaderResourceView(device, _velocityTex);
                }
            }
            if (reactive && _reactiveTex == null && !_reactiveShaderFaulted)
            {
                ComputeShader cs = CompileCs(device, _reactiveShader, ref _reactiveShaderFaulted);
                if (cs != null)
                {
                    _reactiveCs = cs;
                    _reactiveTex = new Texture2D(device, TargetDesc(width, height, Format.R16_Float));
                    _reactiveUav = new UnorderedAccessView(device, _reactiveTex);
                    _reactiveSrv = new ShaderResourceView(device, _reactiveTex);
                }
            }
            _width = width;
            _height = height;
            _device = device.NativePointer;
        }

        /// <summary>Latches the fault so a missing or broken HLSL file never retries disk I/O and never throws again.</summary>
        ComputeShader CompileCs(DxDevice device, string path, ref bool faulted)
        {
            try
            {
                using (var compiled = ShaderBytecode.CompileFromFile(path, "CSMain", "cs_5_0",
                    ShaderFlags.OptimizationLevel3 | ShaderFlags.WarningsAreErrors, EffectFlags.None))
                    return new ComputeShader(device, compiled.Bytecode);
            }
            catch (Exception ex)
            {
                faulted = true;
                if (_log != null) _log("NativeTemporalInputsPass disabled " + Path.GetFileName(path) + ": " + ex.Message);
                return null;
            }
        }

        static Texture2DDescription TargetDesc(int width, int height, Format format)
        {
            return new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
            };
        }

        void Publish(DxDevice device, bool velocity, bool reactive, int width, int height)
        {
            if (velocity && _velocitySrv != null)
            {
                if (_velocityBag == null)
                    _velocityBag = SharedResourceBag.Create(Owner, SharedResourceKind.Texture2D, device.NativePointer,
                        _velocitySrv.NativePointer, _velocitySrv, width, height, 1, (int)Format.R16G16_Float, 0, 0, width, height, null);
                else
                    SharedResourceBag.UpdateInPlace(_velocityBag, Owner, SharedResourceKind.Texture2D, device.NativePointer,
                        _velocitySrv.NativePointer, _velocitySrv, width, height, 1, (int)Format.R16G16_Float, 0, 0, width, height, null);
                _velocityPublished = RenderBus.PublishSharedResource(Owner, NativeTemporalInputsPolicy.VelocityKey, _velocityBag);
            }
            else RevokeVelocity();
            if (reactive && _reactiveSrv != null)
            {
                if (_reactiveBag == null)
                    _reactiveBag = SharedResourceBag.Create(Owner, SharedResourceKind.Texture2D, device.NativePointer,
                        _reactiveSrv.NativePointer, _reactiveSrv, width, height, 1, (int)Format.R16_Float, 0, 0, width, height, null);
                else
                    SharedResourceBag.UpdateInPlace(_reactiveBag, Owner, SharedResourceKind.Texture2D, device.NativePointer,
                        _reactiveSrv.NativePointer, _reactiveSrv, width, height, 1, (int)Format.R16_Float, 0, 0, width, height, null);
                _reactivePublished = RenderBus.PublishSharedResource(Owner, NativeTemporalInputsPolicy.ReactiveKey, _reactiveBag);
            }
            else RevokeReactive();
        }

        void Revoke()
        {
            RevokeVelocity();
            RevokeReactive();
        }

        void RevokeVelocity()
        {
            if (_velocityPublished)
                RenderBus.RevokeSharedResource(Owner, NativeTemporalInputsPolicy.VelocityKey);
            _velocityPublished = false;
        }

        void RevokeReactive()
        {
            if (_reactivePublished)
                RenderBus.RevokeSharedResource(Owner, NativeTemporalInputsPolicy.ReactiveKey);
            _reactivePublished = false;
        }

        /// <summary>Any thread: asks the render thread to free GPU resources at its next safe point.</summary>
        public void RequestReset()
        {
            _resetPending = true;
        }

        /// <summary>Render thread only: runs a pending <see cref="RequestReset"/>. Returns true when a reset ran.</summary>
        public bool DrainPendingReset()
        {
            if (!_resetPending) return false;
            _resetPending = false;
            Reset();
            return true;
        }

        /// <summary>Render thread only (disposes SRVs the render thread may bind).</summary>
        public void Reset()
        {
            lock (_sync)
            {
                Revoke();
                ResetTargets();
                _history.Reset();
            }
        }

        /// <summary>Render thread: frees targets and publications exactly once, then no-ops while production stays refused.</summary>
        public void ReleaseIfAllocated()
        {
            if (DrainPendingReset()) return;
            if (!_velocityPublished && !_reactivePublished && _velocityTex == null && _reactiveTex == null && _cb == null)
                return;
            lock (_sync)
            {
                if (_disposed) return;
                Revoke();
                ResetTargets();
                _history.Reset();
            }
        }

        void ReleaseVelocityTargets()
        {
            RevokeVelocity();
            Dispose(ref _velocitySrv);
            Dispose(ref _velocityUav);
            Dispose(ref _velocityTex);
            Dispose(ref _velocityCs);
            _velocityBag = null;
            _velocityProduced = false;
        }

        void ReleaseReactiveTargets()
        {
            RevokeReactive();
            Dispose(ref _reactiveSrv);
            Dispose(ref _reactiveUav);
            Dispose(ref _reactiveTex);
            Dispose(ref _reactiveCs);
            _reactiveBag = null;
            _reactiveProduced = false;
        }

        void ResetTargets()
        {
            ReleaseVelocityTargets();
            ReleaseReactiveTargets();
            Dispose(ref _actorSrv);
            Dispose(ref _actors);
            Dispose(ref _cb);
            _width = 0;
            _height = 0;
            _device = IntPtr.Zero;
        }

        static void Dispose<T>(ref T item) where T : class, IDisposable
        {
            if (item != null) item.Dispose();
            item = null;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                ResetTargets();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeTemporalCbData
    {
        public Matrix CurrInvViewProj;
        public Matrix PrevViewProj;
        public Vector2 InvSize;
        public Vector2 Size;
        public uint ActorCount;
        public float Sentinel;
        public float EmissiveLuma;
        public float LumaChange;
        public float DepthEdge;
        public uint HasPrevColor;
        public Vector2 JitterPx;
        public Vector2 InvInternalSize;
        public Vector2 Pad;
    }
}
