using System;
using System.Diagnostics;
using System.Threading;
using SharpDX.Direct3D11;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Asynchronous 8-slot D3D11 timestamp ring measuring DepthAndAo, Cmaa2, EnvProbe, ShadowSscs, and TaauRcas GPU ms
    /// without ever flushing or stalling the pipeline.
    /// D3D11 rule: Timestamp End() queries may run on deferred or immediate contexts;
    /// TimestampDisjoint Begin()/End() and GetData(DoNotFlush) run exclusively on the immediate context.
    /// </summary>
    public sealed class EngineGpuTimer : IDisposable
    {
        const int RingSize = 8;
        const int LayerCount = (int)EnginePassId.Count;

        readonly EngineGpuBudget[] _budgets = new EngineGpuBudget[LayerCount];
        readonly Query[] _disjoint = new Query[RingSize];
        readonly Query[,] _begin = new Query[RingSize, LayerCount];
        readonly Query[,] _end = new Query[RingSize, LayerCount];
        const int SlotIdle = 0;
        const int SlotRecording = 1;
        const int SlotPendingGpu = 2;
        // 0 = idle, 1 = recording (Begin emitted), 2 = recorded (End emitted)
        readonly int[,] _layerState = new int[RingSize, LayerCount];
        readonly int[] _slotState = new int[RingSize];
        readonly Stopwatch _clock = Stopwatch.StartNew();

        IntPtr _devicePtr = IntPtr.Zero;
        int _writeSlot;
        volatile bool _initialized;
        bool _slotBegunThisFrame; // immediate-thread only

        public EngineGpuTimer()
        {
            for (int i = 0; i < LayerCount; i++)
                _budgets[i] = new EngineGpuBudget();
        }

        public EngineGpuBudget GetBudget(EnginePassId id)
        {
            return _budgets[(int)id];
        }

        public bool IsTripped(EnginePassId id)
        {
            return _budgets[(int)id].IsTripped;
        }

        public float GetDecayedAverageMs(EnginePassId id)
        {
            return _budgets[(int)id].GetDecayedAverageMs(_clock.Elapsed.TotalSeconds);
        }

        public void ResetAllCutoffs()
        {
            for (int i = 0; i < LayerCount; i++)
                _budgets[i].Reset();
        }

        public void EnsureInitialized(DxDevice device)
        {
            if (device == null) return;
            if (_initialized && _devicePtr == device.NativePointer) return;

            DisposeQueries();
            _devicePtr = device.NativePointer;
            var disjointDesc = new QueryDescription { Type = QueryType.TimestampDisjoint };
            var tsDesc = new QueryDescription { Type = QueryType.Timestamp };

            for (int s = 0; s < RingSize; s++)
            {
                _disjoint[s] = new Query(device, disjointDesc);
                Volatile.Write(ref _slotState[s], SlotIdle);
                for (int l = 0; l < LayerCount; l++)
                {
                    _begin[s, l] = new Query(device, tsDesc);
                    _end[s, l] = new Query(device, tsDesc);
                    Volatile.Write(ref _layerState[s, l], 0);
                }
            }

            Volatile.Write(ref _writeSlot, 0);
            _slotBegunThisFrame = false;
            _initialized = true;
        }

        /// <summary>Called once per frame on the immediate context before any pass runs.</summary>
        public void BeginFrameImmediate(DxDeviceContext immCtx)
        {
            if (!_initialized || immCtx == null || immCtx.TypeInfo != DeviceContextType.Immediate || _slotBegunThisFrame)
                return;

            PollReadySlots(immCtx);

            int slot = Volatile.Read(ref _writeSlot);
            if (Volatile.Read(ref _slotState[slot]) != SlotIdle)
            {
                // Ring full (GPU has not retired this slot yet): skip timing this frame, no Begin and no End.
                _slotBegunThisFrame = false;
                return;
            }

            for (int l = 0; l < LayerCount; l++)
                Volatile.Write(ref _layerState[slot, l], 0);

            immCtx.Begin(_disjoint[slot]);
            Volatile.Write(ref _slotState[slot], SlotRecording);
            _slotBegunThisFrame = true;
        }

        /// <summary>Called once per frame on the immediate context after passes complete.</summary>
        public void EndFrameImmediate(DxDeviceContext immCtx)
        {
            if (!_initialized || immCtx == null || immCtx.TypeInfo != DeviceContextType.Immediate || !_slotBegunThisFrame)
                return;
            _slotBegunThisFrame = false;

            int slot = Volatile.Read(ref _writeSlot);
            // Close recording BEFORE End so late BeginLayer calls can never claim this slot.
            Volatile.Write(ref _slotState[slot], SlotPendingGpu);
            try
            {
                immCtx.End(_disjoint[slot]);
            }
            finally
            {
                Volatile.Write(ref _writeSlot, (slot + 1) % RingSize);
            }
        }

        /// <summary>Starts a per-layer timestamp bracket (valid on deferred OR immediate context).</summary>
        public int BeginLayer(DxDeviceContext ctx, EnginePassId id)
        {
            if (!_initialized || ctx == null) return -1;
            int slot = Volatile.Read(ref _writeSlot);
            if (Volatile.Read(ref _slotState[slot]) != SlotRecording) return -1;
            int layer = (int)id;
            if (Interlocked.CompareExchange(ref _layerState[slot, layer], 1, 0) != 0) return -1;

            ctx.End(_begin[slot, layer]);
            return slot;
        }

        /// <summary>Ends a per-layer timestamp bracket started by BeginLayer. Single-use per slot: repeat calls are no-ops.</summary>
        public void EndLayer(DxDeviceContext ctx, EnginePassId id, int slot)
        {
            if (!_initialized || ctx == null || slot < 0 || slot >= RingSize) return;
            int layer = (int)id;
            if (Interlocked.CompareExchange(ref _layerState[slot, layer], 2, 1) != 1) return;
            ctx.End(_end[slot, layer]);
        }

        void PollReadySlots(DxDeviceContext immCtx)
        {
            double nowSec = _clock.Elapsed.TotalSeconds;
            for (int s = 0; s < RingSize; s++)
            {
                // Only slots whose disjoint End has been issued are pollable; a Recording slot is never touched.
                if (Volatile.Read(ref _slotState[s]) != SlotPendingGpu)
                    continue;

                QueryDataTimestampDisjoint disjointData;
                if (!immCtx.GetData(_disjoint[s], AsynchronousFlags.DoNotFlush, out disjointData))
                    continue;

                if (!disjointData.Disjoint && disjointData.Frequency > 0)
                {
                    double invFreqMs = 1000.0 / disjointData.Frequency;
                    for (int l = 0; l < LayerCount; l++)
                    {
                        if (Volatile.Read(ref _layerState[s, l]) != 2) continue;
                        long t0, t1;
                        if (immCtx.GetData(_begin[s, l], AsynchronousFlags.DoNotFlush, out t0) &&
                            immCtx.GetData(_end[s, l], AsynchronousFlags.DoNotFlush, out t1) &&
                            t1 >= t0)
                        {
                            float ms = (float)((t1 - t0) * invFreqMs);
                            _budgets[l].RecordAndCheckCutoff(ms, nowSec, EngineGpuBudget.DefaultLimitFor((EnginePassId)l), EngineGpuBudget.DefaultSustainSeconds, 2.0);
                        }
                    }
                }

                for (int l = 0; l < LayerCount; l++)
                    Volatile.Write(ref _layerState[s, l], 0);
                Volatile.Write(ref _slotState[s], SlotIdle);
            }
        }

        void DisposeQueries()
        {
            _initialized = false;
            _slotBegunThisFrame = false;
            for (int s = 0; s < RingSize; s++)
            {
                if (_disjoint[s] != null) { _disjoint[s].Dispose(); _disjoint[s] = null; }
                Volatile.Write(ref _slotState[s], SlotIdle);
                for (int l = 0; l < LayerCount; l++)
                {
                    if (_begin[s, l] != null) { _begin[s, l].Dispose(); _begin[s, l] = null; }
                    if (_end[s, l] != null) { _end[s, l].Dispose(); _end[s, l] = null; }
                    Volatile.Write(ref _layerState[s, l], 0);
                }
            }
            _devicePtr = IntPtr.Zero;
        }

        public void Dispose()
        {
            DisposeQueries();
        }
    }
}
