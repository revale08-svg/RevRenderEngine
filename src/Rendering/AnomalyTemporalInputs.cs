using System;
using System.Linq.Expressions;
using System.Reflection;
using RevRenderBus;
using SharpDX.Direct3D11;
using SharpDX.DXGI;

namespace Revale.RenderEngine
{
    // Bind to Anomaly's public contracts, never its concrete DX11 implementation types.
    internal sealed class AnomalyTemporalInputs
    {
        internal const string VelocityKey = "velocity";
        internal const string ReactiveKey = "reactiveMask";
        readonly Type _shared;
        readonly Func<object, bool> _available;
        readonly Func<object, int> _width, _height;
        readonly Func<object, IntPtr> _native;
        readonly Func<object, object> _srv;
        readonly Func<object> _activeVelocity;
        readonly Func<object, IntPtr> _velocityNative;
        readonly Func<object, bool> _historyValid;
        readonly Func<object, int> _convention;

        internal static AnomalyTemporalInputs TryCreate(Assembly assembly)
        {
            if (assembly == null) return null;
            try { return new AnomalyTemporalInputs(assembly); }
            catch (Exception) { return null; } // Unexpected versions fall back to Route 2b's analytic path.
        }

        AnomalyTemporalInputs(Assembly assembly)
        {
            _shared = assembly.GetType("ClientPlugin.Buffers.ISharedBuffer", true);
            _available = Getter<bool>(_shared, "IsAvailable");
            _width = Getter<int>(_shared, "Width");
            _height = Getter<int>(_shared, "Height");
            _native = Getter<IntPtr>(_shared, "NativeResource");
            _srv = Getter<object>(_shared, "Srv");

            var velocity = assembly.GetType("ClientPlugin.Velocity.IVelocityBuffer", true);
            var registry = assembly.GetType("ClientPlugin.Velocity.VelocityRegistry", true);
            _activeVelocity = Expression.Lambda<Func<object>>(
                Expression.Convert(Expression.Property(null, registry.GetProperty("Active")), typeof(object))).Compile();
            _velocityNative = Getter<IntPtr>(velocity, "NativeResource");
            _historyValid = Getter<bool>(velocity, "HistoryValid");
            _convention = Getter<int>(velocity, "Convention");
        }

        static Func<object, T> Getter<T>(Type type, string name)
        {
            var input = Expression.Parameter(typeof(object));
            return Expression.Lambda<Func<object, T>>(
                Expression.Convert(Expression.Property(Expression.Convert(input, type), name), typeof(T)), input).Compile();
        }

        internal ShaderResourceView TryReadVelocity(int width, int height, out float direction)
        {
            direction = 0f;
            object buffer = RenderBus.TryGetAnomalyBuffer(VelocityKey);
            if (!Matches(buffer, width, height)) return null;
            var velocity = _activeVelocity();
            if (velocity == null || !_historyValid(velocity) || _velocityNative(velocity) != _native(buffer)) return null;
            direction = Direction(_convention(velocity));
            if (direction == 0f) return null;
            var srv = RenderBus.Handles.GetRawSrv(_srv(buffer));
            return srv != null && !srv.IsDisposed && srv.Description.Format == Format.R16G16_Float ? srv : null;
        }

        internal ShaderResourceView TryReadReactive(int width, int height)
        {
            object buffer = RenderBus.TryGetAnomalyBuffer(ReactiveKey);
            if (!Matches(buffer, width, height)) return null;
            var srv = RenderBus.Handles.GetRawSrv(_srv(buffer));
            if (srv == null || srv.IsDisposed) return null;
            var format = srv.Description.Format;
            return format == Format.R8_UNorm || format == Format.R16_Float ? srv : null;
        }

        bool Matches(object buffer, int width, int height) => buffer != null && _shared.IsInstanceOfType(buffer)
            && _available(buffer) && _width(buffer) == width && _height(buffer) == height && _native(buffer) != IntPtr.Zero;

        // Unjittered, render-resolution, pixel-space only. Bit 3 selects current-to-previous.
        internal static float Direction(int convention) => convention == 15 ? 1f : convention == 7 ? -1f : 0f;
    }
}
