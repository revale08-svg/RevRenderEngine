using System;
using System.Collections.Generic;
using System.Linq;

namespace RevRenderBus
{
    internal sealed class OwnerRegistry
    {
        sealed class Lifetime
        {
            internal string Owner;
            internal Action<int, int> Resize;
            internal Action End;
        }

        readonly object _gate = new object();
        readonly Dictionary<string, HashSet<string>> _demand = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        volatile HashSet<string> _union = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        volatile Lifetime[] _listeners = Array.Empty<Lifetime>();
        readonly Action<string> _log;
        readonly AnomalyInteropBridge _bridge;

        internal OwnerRegistry(AnomalyInteropBridge bridge, Action<string> log)
        {
            _bridge = bridge;
            _log = log;
        }

        internal void RegisterLifetime(string owner, Action<int, int> resize, Action end)
        {
            if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException(nameof(owner));
            lock (_gate)
            {
                var next = _listeners.Where(x => x.Owner != owner).ToList();
                if (resize != null || end != null) next.Add(new Lifetime { Owner = owner, Resize = resize, End = end });
                _listeners = next.ToArray();
            }
        }

        internal void Dispatch(bool ending, int width, int height)
        {
            foreach (var item in _listeners)
            {
                try
                {
                    if (ending) item.End?.Invoke();
                    else item.Resize?.Invoke(width, height);
                }
                catch (Exception ex) { _log("Lifetime callback failed for " + item.Owner + ": " + ex.Message); }
            }
        }

        internal bool HasConsumerDemand(string key) => key != null && _union.Contains(key);

        internal void SetConsumerDemand(string owner, string key, bool needed)
        {
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(key)) return;
            lock (_gate)
            {
                if (!_demand.TryGetValue(owner, out var keys))
                {
                    if (!needed) return;
                    _demand.Add(owner, keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
                if (!(needed ? keys.Add(key) : keys.Remove(key))) return;
                if (keys.Count == 0) _demand.Remove(owner);
                Publish(owner, keys);
            }
        }

        void Publish(string owner, HashSet<string> keys)
        {
            var union = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var set in _demand.Values) union.UnionWith(set);
            _union = union;
            try
            {
                if (keys == null || keys.Count == 0) _bridge.ReleaseDemand?.Invoke(owner);
                else _bridge.SetDemand?.Invoke(owner, keys.ToArray());
            }
            catch (Exception ex) { _log("Anomaly demand failed for " + owner + ": " + ex.Message); }
        }

        internal void Remove(string owner)
        {
            if (string.IsNullOrWhiteSpace(owner)) return;
            lock (_gate)
            {
                _listeners = _listeners.Where(x => x.Owner != owner).ToArray();
                if (_demand.Remove(owner)) Publish(owner, null);
            }
        }
    }
}
