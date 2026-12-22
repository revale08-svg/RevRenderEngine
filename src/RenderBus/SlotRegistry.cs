using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
#if !RENDERBUS_NO_GAME
using SharpDX.Direct3D11;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#else
using DxDeviceContext = System.Object;
#endif

namespace RevRenderBus
{
    /// <summary>
    /// Central D3D11 register reservation table (VS/PS/CS x t/b/u/s).
    /// Prevents cross-plugin slot clobbering (e.g. water unbinding Biosphere's VS t45 VAT)
    /// and enforces owner-scoped slot cleanup.
    /// </summary>
    internal sealed class SlotRegistry
    {
        // High custom slot floors for shared graphics stages (VS/PS).
        // Compute passes save/restore or run standalone, so CS slots are unrestricted.
        internal const int MinCustomSrvSlot = 40;
        internal const int MinCustomCbSlot = 8;

        struct SlotKey : IEquatable<SlotKey>
        {
            public readonly SlotStage Stage;
            public readonly SlotKind Kind;
            public readonly int Slot;

            public SlotKey(SlotStage stage, SlotKind kind, int slot)
            {
                Stage = stage;
                Kind = kind;
                Slot = slot;
            }

            public bool Equals(SlotKey other)
            {
                return Stage == other.Stage && Kind == other.Kind && Slot == other.Slot;
            }

            public override bool Equals(object obj)
            {
                return obj is SlotKey && Equals((SlotKey)obj);
            }

            public override int GetHashCode()
            {
                return ((int)Stage << 16) ^ ((int)Kind << 12) ^ Slot;
            }
        }

        readonly object _lock = new object();
        readonly Dictionary<SlotKey, SlotClaim> _claims = new Dictionary<SlotKey, SlotClaim>();
        readonly Dictionary<string, SlotClaim[]> _byOwnerCache = new Dictionary<string, SlotClaim[]>(StringComparer.Ordinal);
        readonly Action<string> _log;
        static readonly SlotClaim[] EmptyClaims = new SlotClaim[0];

        public SlotRegistry(Action<string> log)
        {
            _log = log;
        }

        internal static int MaxSlotFor(SlotKind kind)
        {
            switch (kind)
            {
                case SlotKind.Srv: return 127;
                case SlotKind.Cb: return 13;
                case SlotKind.Uav: return 7;
                case SlotKind.Sampler: return 15;
                default: return -1;
            }
        }

        /// <summary>
        /// Reserves a shader register slot for an owner.
        /// Returns null on success, or a diagnostic conflict/validation error message on failure.
        /// Re-reserving the exact same slot for the same owner succeeds idempotently.
        /// </summary>
        public string TryReserve(string owner, SlotStage stage, SlotKind kind, int slot, string purpose, bool allowEngineSlot)
        {
            if (string.IsNullOrEmpty(owner)) return "slot reservation requires a non-empty owner";
            int max = MaxSlotFor(kind);
            if (slot < 0 || slot > max)
                return "slot out of D3D11 range: " + FormatTag(stage, kind, slot) + " (valid 0.." + max + ")";

            if (!allowEngineSlot && stage != SlotStage.Compute)
            {
                if (kind == SlotKind.Srv && slot < MinCustomSrvSlot)
                    return "slot " + FormatTag(stage, kind, slot) + " is in the engine SRV range (< t" + MinCustomSrvSlot + "); pick t" + MinCustomSrvSlot + "..t127 or pass allowEngineSlot=true if intentionally sharing an engine slot";
                if (kind == SlotKind.Cb && slot < MinCustomCbSlot)
                    return "slot " + FormatTag(stage, kind, slot) + " is in the engine CB range (< b" + MinCustomCbSlot + "); pick b" + MinCustomCbSlot + "..b13 or pass allowEngineSlot=true";
            }

            if (stage != SlotStage.Compute && kind == SlotKind.Uav)
                return "UAV slot " + FormatTag(stage, kind, slot) + " is only valid on SlotStage.Compute";

            var key = new SlotKey(stage, kind, slot);
            var claim = new SlotClaim(stage, kind, slot, owner, purpose ?? "");

            lock (_lock)
            {
                SlotClaim existing;
                if (_claims.TryGetValue(key, out existing))
                {
                    if (string.Equals(existing.Owner, owner, StringComparison.Ordinal))
                    {
                        _claims[key] = claim;
                        RebuildOwnerCacheLocked(owner);
                        return null;
                    }
                    string err = "slot conflict: " + claim.Tag + " is already owned by '" + existing.Owner + "' (" + existing.Purpose + "); rejected '" + owner + "' (" + claim.Purpose + ")";
                    if (_log != null) _log(err);
                    return err;
                }

                _claims[key] = claim;
                RebuildOwnerCacheLocked(owner);
                if (_log != null) _log("slot reserved: " + claim.Tag + " -> " + owner + (claim.Purpose.Length > 0 ? " (" + claim.Purpose + ")" : ""));
                return null;
            }
        }

        public int ReleaseOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            lock (_lock)
            {
                var drop = new List<SlotKey>();
                foreach (var kv in _claims)
                    if (string.Equals(kv.Value.Owner, owner, StringComparison.Ordinal))
                        drop.Add(kv.Key);
                for (int i = 0; i < drop.Count; i++) _claims.Remove(drop[i]);
                _byOwnerCache.Remove(owner);
                return drop.Count;
            }
        }

        public SlotClaim[] GetOwnedClaims(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return EmptyClaims;
            lock (_lock)
            {
                SlotClaim[] arr;
                return _byOwnerCache.TryGetValue(owner, out arr) ? arr : EmptyClaims;
            }
        }

        public SlotClaim[] Snapshot()
        {
            lock (_lock)
            {
                return _claims.Values
                    .OrderBy(c => c.Stage)
                    .ThenBy(c => c.Kind)
                    .ThenBy(c => c.Slot)
                    .ToArray();
            }
        }

        /// <summary>
        /// Clears ONLY the slots owned by <paramref name="owner"/> on the given device context.
        /// Prevents a plugin from accidentally wiping another plugin's bound resources.
        /// </summary>
        public int UnbindOwned(string owner, DxDeviceContext ctx, Action<SlotStage, SlotKind, int> customUnbinder = null)
        {
            var owned = GetOwnedClaims(owner);
            if (owned.Length == 0) return 0;

            if (customUnbinder != null)
            {
                for (int i = 0; i < owned.Length; i++)
                    customUnbinder(owned[i].Stage, owned[i].Kind, owned[i].Slot);
                return owned.Length;
            }

#if !RENDERBUS_NO_GAME
            if (ctx == null) return 0;
            for (int i = 0; i < owned.Length; i++)
            {
                var c = owned[i];
                if (c.Stage == SlotStage.Vertex)
                {
                    if (c.Kind == SlotKind.Srv) ctx.VertexShader.SetShaderResource(c.Slot, null);
                    else if (c.Kind == SlotKind.Cb) ctx.VertexShader.SetConstantBuffer(c.Slot, null);
                    else if (c.Kind == SlotKind.Sampler) ctx.VertexShader.SetSampler(c.Slot, null);
                }
                else if (c.Stage == SlotStage.Pixel)
                {
                    if (c.Kind == SlotKind.Srv) ctx.PixelShader.SetShaderResource(c.Slot, null);
                    else if (c.Kind == SlotKind.Cb) ctx.PixelShader.SetConstantBuffer(c.Slot, null);
                    else if (c.Kind == SlotKind.Sampler) ctx.PixelShader.SetSampler(c.Slot, null);
                }
                else if (c.Stage == SlotStage.Compute)
                {
                    if (c.Kind == SlotKind.Srv) ctx.ComputeShader.SetShaderResource(c.Slot, null);
                    else if (c.Kind == SlotKind.Cb) ctx.ComputeShader.SetConstantBuffer(c.Slot, null);
                    else if (c.Kind == SlotKind.Uav) ctx.ComputeShader.SetUnorderedAccessView(c.Slot, null);
                    else if (c.Kind == SlotKind.Sampler) ctx.ComputeShader.SetSampler(c.Slot, null);
                }
            }
#endif
            return owned.Length;
        }

        public string Describe()
        {
            var all = Snapshot();
            if (all.Length == 0) return "slots: none reserved";
            var sb = new StringBuilder();
            sb.Append("slots (").Append(all.Length).Append("):");
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i];
                sb.Append("\n  ").Append(c.Tag.PadRight(8)).Append(" -> ").Append(c.Owner);
                if (!string.IsNullOrEmpty(c.Purpose)) sb.Append(" (").Append(c.Purpose).Append(')');
            }
            return sb.ToString();
        }

        void RebuildOwnerCacheLocked(string owner)
        {
            var list = new List<SlotClaim>();
            foreach (var c in _claims.Values)
                if (string.Equals(c.Owner, owner, StringComparison.Ordinal))
                    list.Add(c);
            list.Sort((a, b) =>
            {
                int cmp = a.Stage.CompareTo(b.Stage);
                if (cmp != 0) return cmp;
                cmp = a.Kind.CompareTo(b.Kind);
                return cmp != 0 ? cmp : a.Slot.CompareTo(b.Slot);
            });
            _byOwnerCache[owner] = list.ToArray();
        }

        static string FormatTag(SlotStage stage, SlotKind kind, int slot)
        {
            string st = stage == SlotStage.Vertex ? "VS" : stage == SlotStage.Pixel ? "PS" : "CS";
            string kd = kind == SlotKind.Srv ? "t" : kind == SlotKind.Cb ? "b" : kind == SlotKind.Uav ? "u" : "s";
            return st + " " + kd + slot;
        }
    }

    /// <summary>
    /// Cross-plugin shared-resource table (Wave 4). One preallocated Entry per key is updated in place on every
    /// publish, so steady-state Publish/TryAcquire never allocate. An entry is owned by its first publisher until
    /// that owner revokes it (or UnregisterOwner runs); other owners are rejected meanwhile.
    /// </summary>
    internal sealed class SharedResourceRegistry
    {
        internal const int MaxKeys = 64;

        sealed class Entry
        {
            public string Key;
            public string Owner;
            public bool Active;
            public bool RejectLogged;
            public int Kind;
            public long FrameGen;
            public IntPtr DevicePtr;
            public IntPtr SrvPtr;
            public int Width, Height, ArrayOrMips, DxgiFormat;
            public object[] Bag;
        }

        readonly object _lock = new object();
        readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        readonly Action<string> _log;

        public SharedResourceRegistry(Action<string> log)
        {
            _log = log;
        }

        /// <summary>Publishes or refreshes <paramref name="key"/>; returns false when rejected (invalid bag, foreign owner, key table full).</summary>
        public bool Publish(string owner, string key, object[] bag)
        {
            if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(key)) return false;
            if (bag == null || bag.Length < SharedResourceBag.Length) return false;

            object kindObj = bag[SharedResourceBag.IdxKind];
            if (!(kindObj is int)) return false;
            int kind = (int)kindObj;
            if (kind < (int)SharedResourceKind.Texture2D || kind > (int)SharedResourceKind.ScalarDataOnly) return false;

            object genObj = bag[SharedResourceBag.IdxFrameGen];
            long gen = genObj is long ? (long)genObj : 0L;
            object devObj = bag[SharedResourceBag.IdxDevicePtr];
            IntPtr dev = devObj is IntPtr ? (IntPtr)devObj : IntPtr.Zero;
            object srvObj = bag[SharedResourceBag.IdxSrvPtr];
            IntPtr srv = srvObj is IntPtr ? (IntPtr)srvObj : IntPtr.Zero;
            object w = bag[SharedResourceBag.IdxWidth], h = bag[SharedResourceBag.IdxHeight];
            object am = bag[SharedResourceBag.IdxArrayOrMips], fmt = bag[SharedResourceBag.IdxDxgiFormat];

            string message = null;
            bool ok = false;
            lock (_lock)
            {
                Entry e;
                if (!_entries.TryGetValue(key, out e))
                {
                    if (_entries.Count >= MaxKeys)
                    {
                        List<string> stale = null;
                        foreach (var kv in _entries)
                        {
                            if (!kv.Value.Active)
                                (stale ?? (stale = new List<string>())).Add(kv.Key);
                        }
                        if (stale != null)
                        {
                            for (int i = 0; i < stale.Count; i++)
                                _entries.Remove(stale[i]);
                        }
                    }
                    if (_entries.Count >= MaxKeys)
                    {
                        message = "shared resource table full (" + MaxKeys + "); rejected '" + key + "' from '" + owner + "'";
                    }
                    else
                    {
                        e = new Entry { Key = key };
                        _entries.Add(key, e);
                    }
                }
                if (e != null)
                {
                    if (e.Active && !string.Equals(e.Owner, owner, StringComparison.Ordinal))
                    {
                        if (!e.RejectLogged)
                        {
                            e.RejectLogged = true;
                            message = "shared resource '" + key + "' is owned by '" + e.Owner + "'; publish from '" + owner + "' rejected";
                        }
                    }
                    else
                    {
                        e.Owner = owner;
                        e.Active = true;
                        e.RejectLogged = false;
                        e.Kind = kind;
                        e.FrameGen = gen;
                        e.DevicePtr = dev;
                        e.SrvPtr = srv;
                        e.Width = w is int ? (int)w : 0;
                        e.Height = h is int ? (int)h : 0;
                        e.ArrayOrMips = am is int ? (int)am : 0;
                        e.DxgiFormat = fmt is int ? (int)fmt : 0;
                        e.Bag = bag;
                        ok = true;
                    }
                }
            }
            if (message != null && _log != null) _log(message);
            return ok;
        }

        /// <summary>Revokes <paramref name="key"/> if currently owned by <paramref name="owner"/>.</summary>
        public bool Revoke(string owner, string key)
        {
            if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(key)) return false;
            string message = null;
            bool ok = false;
            lock (_lock)
            {
                Entry e;
                if (_entries.TryGetValue(key, out e) && e.Active)
                {
                    if (string.Equals(e.Owner, owner, StringComparison.Ordinal))
                    {
                        Deactivate(e);
                        ok = true;
                    }
                    else if (!e.RejectLogged)
                    {
                        e.RejectLogged = true;
                        message = "shared resource '" + key + "' is owned by '" + e.Owner + "'; revoke from '" + owner + "' rejected";
                    }
                }
            }
            if (message != null && _log != null) _log(message);
            return ok;
        }

        public int RevokeOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            int n = 0;
            lock (_lock)
            {
                foreach (var kv in _entries)
                {
                    var e = kv.Value;
                    if (e.Active && string.Equals(e.Owner, owner, StringComparison.Ordinal))
                    {
                        Deactivate(e);
                        n++;
                    }
                }
            }
            return n;
        }

        static void Deactivate(Entry e)
        {
            e.Active = false;
            e.Owner = null;
            e.Bag = null;
            e.SrvPtr = IntPtr.Zero;
            e.DevicePtr = IntPtr.Zero;
            e.RejectLogged = false;
        }

        /// <summary>Zero-allocation lookup. Null when absent, revoked, stale (frameGen &lt; minFrameGen), SRV-less, device-lost, or from another device.</summary>
        public object[] TryAcquire(string key, long minFrameGen, IntPtr expectedDevicePtr)
        {
            if (key == null) return null;
            lock (_lock)
            {
                Entry e;
                if (!_entries.TryGetValue(key, out e) || !e.Active) return null;
                if (e.FrameGen < minFrameGen) return null;
                if (e.Kind == (int)SharedResourceKind.ScalarDataOnly)
                {
                    if (e.DevicePtr != IntPtr.Zero && expectedDevicePtr != IntPtr.Zero && e.DevicePtr != expectedDevicePtr) return null;
                    return e.Bag;
                }
                if (e.SrvPtr == IntPtr.Zero) return null;
                if (e.DevicePtr == IntPtr.Zero || expectedDevicePtr == IntPtr.Zero || e.DevicePtr != expectedDevicePtr) return null;
                return e.Bag;
            }
        }

        public string Describe()
        {
            lock (_lock)
            {
                var active = new List<Entry>();
                foreach (var kv in _entries)
                    if (kv.Value.Active) active.Add(kv.Value);
                if (active.Count == 0) return "shared resources: none";
                active.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                var sb = new StringBuilder();
                sb.Append("shared resources (").Append(active.Count).Append("):");
                for (int i = 0; i < active.Count; i++)
                {
                    var e = active[i];
                    sb.Append("\n  ").Append(e.Key).Append(" <- ").Append(e.Owner)
                      .Append(" kind=").Append((SharedResourceKind)e.Kind)
                      .Append(' ').Append(e.Width).Append('x').Append(e.Height)
                      .Append(" arrayOrMips=").Append(e.ArrayOrMips)
                      .Append(" fmt=").Append(e.DxgiFormat)
                      .Append(" frameGen=").Append(e.FrameGen);
                }
                return sb.ToString();
            }
        }
    }
}
