using System;
using System.Collections.Generic;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Game-thread helper for id -> weak-handle tables that are refreshed on a timer (the 4 Hz room-light scan).
    /// Re-arms the existing <see cref="WeakReference{T}"/> instead of allocating a new one per entry per scan.
    /// </summary>
    public static class WeakHandleCache
    {
        /// <summary>Stores <paramref name="target"/> under <paramref name="id"/>. Allocates only the first time an id is seen.</summary>
        public static void Assign<T>(Dictionary<uint, WeakReference<T>> table, uint id, T target) where T : class
        {
            WeakReference<T> handle;
            if (table.TryGetValue(id, out handle) && handle != null)
                handle.SetTarget(target);
            else
                table[id] = new WeakReference<T>(target);
        }
    }
}
