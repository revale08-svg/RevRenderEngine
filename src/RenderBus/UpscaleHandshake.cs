using System;

namespace RevRenderBus
{
    internal sealed class UpscaleHandshake
    {
        readonly AnomalyInteropBridge _bridge;
        readonly Action<string> _log;
        readonly object _gate = new object();
        volatile string _owner;

        internal UpscaleHandshake(AnomalyInteropBridge bridge, Action<string> log)
        {
            _bridge = bridge;
            _log = log;
        }

        internal bool ClaimUpscale(string owner)
        {
            if (string.IsNullOrWhiteSpace(owner)) return false;
            lock (_gate)
            {
                if (_owner != null) return _owner == owner;
                try
                {
                    if (_bridge.HasUpscaler && (_bridge.Notify == null || _bridge.Release == null ||
                        _bridge.Claim?.Invoke(owner) != true)) return false;
                    _owner = owner;
                    return true;
                }
                catch (Exception ex) { _log("Upscale claim failed: " + ex.Message); return false; }
            }
        }

        internal void ReleaseUpscale(string owner)
        {
            lock (_gate)
            {
                if (_owner == null || owner != _owner) return;
                _owner = null;
                try { _bridge.Release?.Invoke(owner); }
                catch (Exception ex) { _log("Upscale release failed: " + ex.Message); }
            }
        }

        internal void NotifyUpscaleComplete(object rc, object dest)
        {
            if (_owner == null) return;
            try { _bridge.Notify?.Invoke(rc, dest); }
            catch (Exception ex) { _log("Upscale notify failed: " + ex.Message); }
        }

        internal string GetUpscaleOwner()
        {
            if (_owner != null) return _owner;
            try
            {
                string id = _bridge.Owner?.Invoke();
                return string.IsNullOrEmpty(id) ? null : id;
            }
            catch (Exception) { return null; }
        }
    }
}
