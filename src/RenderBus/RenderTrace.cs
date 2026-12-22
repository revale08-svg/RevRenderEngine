using System;
using System.Text;

namespace RevRenderBus
{
    internal sealed class RenderTrace
    {
        struct Entry
        {
            internal long Frame;
            internal string Owner, Stage, Label;
        }

        readonly Entry[] _entries = new Entry[64];
        readonly Func<long> _frame;
        int _next, _count;

        internal RenderTrace(Func<long> frame) { _frame = frame; }

        internal void RecordBreadcrumb(string owner, string stage, string label)
        {
            lock (_entries)
            {
                _entries[_next] = new Entry { Frame = _frame(), Owner = owner, Stage = stage, Label = label };
                _next = (_next + 1) % _entries.Length;
                if (_count < _entries.Length) _count++;
            }
        }

        internal string DumpTrace(int maxEntries)
        {
            var text = new StringBuilder("GPU submit breadcrumbs:");
            lock (_entries)
            {
                for (int i = Math.Min(maxEntries, _count); i > 0; i--)
                {
                    ref var e = ref _entries[(_next + _entries.Length - i) % _entries.Length];
                    text.Append("\nframeGen=").Append(e.Frame).Append(" owner=").Append(e.Owner)
                        .Append(" stage=").Append(e.Stage).Append(" label=").Append(e.Label);
                }
            }
            return text.ToString();
        }
    }
}
