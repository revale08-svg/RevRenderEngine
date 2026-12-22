using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
#if !RENDERBUS_NO_GAME
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#else
using DxDeviceContext = System.Object;
#endif

namespace RevRenderBus
{
    /// <summary>
    /// Ordered render-stage callback scheduler with lock-free draw-time snapshots,
    /// per-subscriber fault isolation, MSAA gating, lazy-once scene/depth copy sharing,
    /// and automatic depth/RTV hazard cleanup between subscribers.
    /// </summary>
    internal sealed class PassScheduler
    {
        internal sealed class PassEntry
        {
            public readonly string Id;
            public readonly string Owner;
            public readonly RenderStage Stage;
            public readonly int Order;
            public readonly PassNeeds Needs;
            public readonly Action<StageContext> Callback;
            public readonly int MaxFaults;

            public long Draws;
            public int Faults;
            public int SkippedMsaa;
            public volatile bool Disabled;
            public string LastError;
            public double LastCpuMs;

            public PassEntry(string id, string owner, RenderStage stage, int order, PassNeeds needs, Action<StageContext> callback, int maxFaults)
            {
                Id = id;
                Owner = owner;
                Stage = stage;
                Order = order;
                Needs = needs;
                Callback = callback;
                MaxFaults = maxFaults > 0 ? maxFaults : 3;
            }
        }

        internal interface IStageOps
        {
            object BorrowSceneCopy(object rc, object lbuffer, string tag);
            object BorrowDepthCopy(object rc, object depthStencil, string tag);
            void ReleaseBorrowed(object borrowed);
            void UnbindDepthFromStages(object rc, object depthStencil);
            void UnbindGBufferFromStages(object rc);
            void SetRtvNull(object rc);
            void RestoreCascadeCbOld(object rc);
            void ResyncComputeFrameConstants(object rc, DxDeviceContext ctx);
        }

        static bool NeedsComputeFrameConstantsResync(RenderStage stage)
        {
            switch (stage)
            {
                case RenderStage.BeforeLighting:
                case RenderStage.BeforeAtmosphere:
                case RenderStage.AfterAtmosphere:
                case RenderStage.BeforeBillboards:
                case RenderStage.AfterBillboards:
                case RenderStage.AfterTransparent:
                    return true;
                default:
                    return false;
            }
        }

        readonly object _lock = new object();
        readonly List<PassEntry>[] _lists = new List<PassEntry>[RenderBusWire.StageCount];
        readonly PassEntry[][] _snapshots = new PassEntry[RenderBusWire.StageCount][];
        readonly Action<string> _log;
        readonly RenderTrace _trace;

        // Per-stage scene/depth copy held across BeforeBillboards -> AfterBillboards so both stages share one LBuffer copy.
        [ThreadStatic] static object _heldBillboardSceneCopy;
        [ThreadStatic] static object _heldBillboardDepthCopy;

        // Pooled per-thread dispatch frames (nesting depth up to MaxPooledFrames). Each frame owns its three
        // StageContext delegates, bound once, so steady-state Dispatch allocates nothing.
        const int MaxPooledFrames = 4;
        [ThreadStatic] static DispatchFrame[] _framePool;
        [ThreadStatic] static int _frameDepth;

        static readonly string[] StageNames = BuildCopyTags("");
        static readonly string[] SceneCopyTags = BuildCopyTags("RevRenderBus.Scene.");
        static readonly string[] DepthCopyTags = BuildCopyTags("RevRenderBus.Depth.");

        static string[] BuildCopyTags(string prefix)
        {
            var tags = new string[RenderBusWire.StageCount];
            for (int i = 0; i < tags.Length; i++) tags[i] = prefix + (RenderStage)i;
            return tags;
        }

        static DispatchFrame AcquireFrame()
        {
            int depth = _frameDepth++;
            if (depth >= MaxPooledFrames) return new DispatchFrame();
            var pool = _framePool ?? (_framePool = new DispatchFrame[MaxPooledFrames]);
            return pool[depth] ?? (pool[depth] = new DispatchFrame());
        }

        static void ReleaseFrame()
        {
            if (_frameDepth > 0) _frameDepth--;
        }

        sealed class DispatchFrame
        {
            public readonly Func<object> GetSceneCopy;
            public readonly Func<object> GetDepthCopy;
            public readonly Action UnbindDepth;

            public object SceneCopy;
            public object DepthCopy;

            PassScheduler _owner;
            RenderStage _stage;
            object _rc;
            object _depthStencil;
            object _lbuffer;
            bool _msaa;
            bool _billboardPair;
            bool _sceneFailed;
            bool _depthFailed;
            IStageOps _ops;

            public DispatchFrame()
            {
                GetSceneCopy = DoGetSceneCopy;
                GetDepthCopy = DoGetDepthCopy;
                UnbindDepth = DoUnbindDepth;
            }

            public void Begin(PassScheduler owner, RenderStage stage, object rc, object depthStencil, object lbuffer, bool msaa, IStageOps ops, bool billboardPair)
            {
                _owner = owner;
                _stage = stage;
                _rc = rc;
                _depthStencil = depthStencil;
                _lbuffer = lbuffer;
                _msaa = msaa;
                _ops = ops;
                _billboardPair = billboardPair;
                _sceneFailed = false;
                _depthFailed = false;
                SceneCopy = billboardPair ? _heldBillboardSceneCopy : null;
                DepthCopy = billboardPair ? _heldBillboardDepthCopy : null;
            }

            /// <summary>Drops every object reference so the pooled frame never keeps rc/lbuffer/depth alive.</summary>
            public void Reset()
            {
                _owner = null;
                _rc = null;
                _depthStencil = null;
                _lbuffer = null;
                _ops = null;
                SceneCopy = null;
                DepthCopy = null;
                _billboardPair = false;
                _sceneFailed = false;
                _depthFailed = false;
                _msaa = false;
            }

            object DoGetSceneCopy()
            {
                if (SceneCopy != null || _sceneFailed || _ops == null || _lbuffer == null || _msaa) return SceneCopy;
                try
                {
                    SceneCopy = _ops.BorrowSceneCopy(_rc, _lbuffer, SceneCopyTags[(int)_stage]);
                    if (_billboardPair) _heldBillboardSceneCopy = SceneCopy;
                }
                catch (Exception ex)
                {
                    _sceneFailed = true;
                    if (_owner != null && _owner._log != null) _owner._log("scene copy borrow failed in " + _stage + ": " + ex.Message);
                }
                return SceneCopy;
            }

            object DoGetDepthCopy()
            {
                if (DepthCopy != null || _depthFailed || _ops == null || _depthStencil == null || _msaa) return DepthCopy;
                try
                {
                    DepthCopy = _ops.BorrowDepthCopy(_rc, _depthStencil, DepthCopyTags[(int)_stage]);
                    if (_billboardPair) _heldBillboardDepthCopy = DepthCopy;
                }
                catch (Exception ex)
                {
                    _depthFailed = true;
                    if (_owner != null && _owner._log != null) _owner._log("depth copy borrow failed in " + _stage + ": " + ex.Message);
                }
                return DepthCopy;
            }

            void DoUnbindDepth()
            {
                if (_ops != null && _rc != null && _depthStencil != null)
                    _ops.UnbindDepthFromStages(_rc, _depthStencil);
            }
        }

        public PassScheduler(Action<string> log, RenderTrace trace = null)
        {
            _log = log;
            _trace = trace;
            for (int i = 0; i < RenderBusWire.StageCount; i++)
            {
                _lists[i] = new List<PassEntry>();
                _snapshots[i] = new PassEntry[0];
            }
        }

        public void Register(string id, string owner, RenderStage stage, int order, PassNeeds needs, Action<StageContext> callback, int maxFaults)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("pass id required", "id");
            if (string.IsNullOrEmpty(owner)) throw new ArgumentException("pass owner required", "owner");
            if (callback == null) throw new ArgumentNullException("callback");
            int idx = (int)stage;
            if (idx < 0 || idx >= RenderBusWire.StageCount) throw new ArgumentOutOfRangeException("stage");

            lock (_lock)
            {
                for (int s = 0; s < RenderBusWire.StageCount; s++)
                {
                    if (_lists[s].RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal)) > 0)
                        RebuildLocked(s);
                }
                _lists[idx].Add(new PassEntry(id, owner, stage, order, needs, callback, maxFaults));
                RebuildLocked(idx);
            }
            if (_log != null)
                _log("pass registered: '" + id + "' (owner=" + owner + ", stage=" + stage + ", order=" + order + ", needs=" + needs + ")");
        }

        public bool Unregister(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            bool removed = false;
            lock (_lock)
            {
                for (int s = 0; s < RenderBusWire.StageCount; s++)
                {
                    if (_lists[s].RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal)) > 0)
                    {
                        RebuildLocked(s);
                        removed = true;
                    }
                }
            }
            return removed;
        }

        public int UnregisterOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            int total = 0;
            lock (_lock)
            {
                for (int s = 0; s < RenderBusWire.StageCount; s++)
                {
                    int n = _lists[s].RemoveAll(p => string.Equals(p.Owner, owner, StringComparison.Ordinal));
                    if (n > 0)
                    {
                        total += n;
                        RebuildLocked(s);
                    }
                }
            }
            return total;
        }

        void RebuildLocked(int stageIdx)
        {
            Volatile.Write(ref _snapshots[stageIdx], _lists[stageIdx]
                .OrderBy(p => p.Order)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .ToArray());
        }

        public bool HasSubscribers(RenderStage stage)
        {
            var snap = Volatile.Read(ref _snapshots[(int)stage]);
            return snap.Length > 0;
        }

        /// <summary>
        /// Dispatches all active subscribers for <paramref name="stage"/> in deterministic order.
        /// For BeforeBillboards, borrowed copies remain alive until EndBillboards() is called after AfterBillboards.
        /// </summary>
        public void Dispatch(
            RenderStage stage,
            object rc,
            DxDeviceContext ctx,
            object payload,
            object depthStencil,
            object lbuffer,
            bool msaa,
            IStageOps ops)
        {
            var snap = Volatile.Read(ref _snapshots[(int)stage]);
            if (snap.Length == 0) return;

            bool isBillboardPair = stage == RenderStage.BeforeBillboards || stage == RenderStage.AfterBillboards;
            var frame = AcquireFrame();
            frame.Begin(this, stage, rc, depthStencil, lbuffer, msaa, ops, isBillboardPair);

            bool depthBoundForWrite = false;
            bool gbufferBoundForWrite = false;
            bool anyTargetWrite = false;
            bool needCascadeRestore = false;
            bool anyRan = false;

            try
            {
                for (int i = 0; i < snap.Length; i++)
                {
                    var p = snap[i];
                    if (p.Disabled) continue;
                    if ((p.Needs & PassNeeds.NonMsaa) != 0 && msaa)
                    {
                        p.SkippedMsaa++;
                        continue;
                    }

                    bool writesDepth = (p.Needs & PassNeeds.WriteDepth) != 0;
                    bool writesLBuffer = (p.Needs & PassNeeds.WriteLBuffer) != 0;
                    bool writesGBuffer = (p.Needs & PassNeeds.WriteGBuffer) != 0;

                    if (writesDepth)
                    {
                        // Ensure VRage's SRV cache drops the live depth buffer before binding it as a DSV.
                        frame.UnbindDepth();
                    }
                    else if (depthBoundForWrite && ops != null && rc != null)
                    {
                        // A previous subscriber wrote depth; unbind RTV/DSV so this subscriber can safely read live depth as SRV.
                        ops.SetRtvNull(rc);
                        depthBoundForWrite = false;
                    }

                    if (writesGBuffer && ops != null && rc != null)
                    {
                        // Ensure VRage's MyCommonStage.m_srvs cache drops GBuffer0/1/2 SRVs (left bound by SSAO/HBAO)
                        // before binding GbufferRtvs as MRT render targets, preventing D3D11 SRV-RTV hazard & stale SRV cache.
                        ops.UnbindGBufferFromStages(rc);
                    }
                    else if (gbufferBoundForWrite && ops != null && rc != null)
                    {
                        ops.SetRtvNull(rc);
                        gbufferBoundForWrite = false;
                    }

                    if (writesDepth || writesLBuffer || writesGBuffer)
                        anyTargetWrite = true;
                    if ((p.Needs & PassNeeds.RestoreCascadeCbOld) != 0)
                        needCascadeRestore = true;

                    var stageCtx = new StageContext(stage, rc, ctx, payload, depthStencil, lbuffer, msaa, frame.GetSceneCopy, frame.GetDepthCopy, frame.UnbindDepth);
                    long t0 = Stopwatch.GetTimestamp();
                    anyRan = true;
                    try
                    {
                        _trace?.RecordBreadcrumb(p.Owner, StageNames[(int)stage], p.Id);
                        p.Callback(stageCtx);
                        p.Draws++;
                        if (writesDepth) depthBoundForWrite = true;
                        if (writesGBuffer) gbufferBoundForWrite = true;
                    }
                    catch (Exception ex)
                    {
                        if (_trace != null) _log?.Invoke(_trace.DumpTrace(64));
                        p.Faults++;
                        p.LastError = ex.GetType().Name + ": " + ex.Message;
                        if (p.Faults >= p.MaxFaults)
                        {
                            p.Disabled = true;
                            if (_log != null) _log("pass '" + p.Id + "' DISABLED after " + p.Faults + " faults (other passes unaffected) -- " + ex);
                        }
                        else if (_log != null)
                        {
                            _log("pass '" + p.Id + "' fault #" + p.Faults + " in " + stage + " -- " + p.LastError);
                        }
                    }
                    finally
                    {
                        p.LastCpuMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                        // In AfterTransparent (sequential post-processing chain), any pass that writes LBuffer invalidates
                        // the cached SceneCopy so downstream passes (e.g. VisorGlassPass after UnderwaterEnv) sample the
                        // updated LBuffer rather than overwriting earlier post-process passes with a stale pre-pass copy.
                        if (stage == RenderStage.AfterTransparent && writesLBuffer && ops != null)
                        {
                            if (rc != null) { try { ops.SetRtvNull(rc); } catch { } }
                            if (frame.SceneCopy != null)
                            {
                                object staleScene = frame.SceneCopy;
                                frame.SceneCopy = null;
                                try { ops.ReleaseBorrowed(staleScene); } catch { }
                            }
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    if (ops != null && rc != null)
                    {
                        if (depthBoundForWrite || anyTargetWrite)
                        {
                            try { ops.SetRtvNull(rc); } catch { }
                        }
                        if (needCascadeRestore || ((stage == RenderStage.BeforeAtmosphere || stage == RenderStage.AfterAtmosphere) && anyTargetWrite))
                        {
                            try { ops.RestoreCascadeCbOld(rc); } catch { }
                        }
                        if (anyRan && NeedsComputeFrameConstantsResync(stage))
                        {
                            try { ops.ResyncComputeFrameConstants(rc, ctx); } catch { }
                        }
                    }

                    if (!isBillboardPair && ops != null)
                    {
                        object sceneCopy = frame.SceneCopy;
                        object depthCopy = frame.DepthCopy;
                        if (sceneCopy != null) { try { ops.ReleaseBorrowed(sceneCopy); } catch { } }
                        if (depthCopy != null) { try { ops.ReleaseBorrowed(depthCopy); } catch { } }
                    }
                }
                finally
                {
                    frame.Reset();
                    ReleaseFrame();
                }
            }
        }

        /// <summary>
        /// Releases any scene/depth copies borrowed during BeforeBillboards or AfterBillboards.
        /// Always called at the end of MyBillboardRenderer.RenderStandard postfix.
        /// </summary>
        public void EndBillboards(IStageOps ops)
        {
            object sc = _heldBillboardSceneCopy; _heldBillboardSceneCopy = null;
            object dc = _heldBillboardDepthCopy; _heldBillboardDepthCopy = null;
            if (ops == null) return;
            if (sc != null) { try { ops.ReleaseBorrowed(sc); } catch { } }
            if (dc != null) { try { ops.ReleaseBorrowed(dc); } catch { } }
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            int total = 0;
            for (int s = 0; s < RenderBusWire.StageCount; s++) total += Volatile.Read(ref _snapshots[s]).Length;
            if (total == 0) return "passes: none";
            sb.Append("passes (").Append(total).Append("):");
            for (int s = 0; s < RenderBusWire.StageCount; s++)
            {
                var snap = Volatile.Read(ref _snapshots[s]);
                if (snap.Length == 0) continue;
                sb.Append("\n  ").Append((RenderStage)s).Append(':');
                for (int i = 0; i < snap.Length; i++)
                {
                    var p = snap[i];
                    sb.Append("\n    [").Append(p.Order).Append("] ").Append(p.Id)
                      .Append(" (").Append(p.Owner).Append(") draws=").Append(p.Draws)
                      .Append(" cpu=").Append(p.LastCpuMs.ToString("0.00")).Append("ms")
                      .Append(" faults=").Append(p.Faults);
                    if (p.SkippedMsaa > 0) sb.Append(" msaaSkip=").Append(p.SkippedMsaa);
                    if (p.Disabled) sb.Append(" DISABLED (").Append(p.LastError).Append(')');
                }
            }
            return sb.ToString();
        }
    }
}
