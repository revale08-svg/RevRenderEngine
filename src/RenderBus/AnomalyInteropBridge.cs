using System;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;

namespace RevRenderBus
{
    internal sealed class AnomalyInteropBridge
    {
        internal delegate bool Open(string key, out Stream stream);
        readonly Open _overlay, _keen;
        readonly Action<string> _log;
        readonly Func<string, object> _active;
        internal readonly Action<string, string[]> SetDemand;
        internal readonly Action<string> ReleaseDemand, Release;
        internal readonly Func<string, bool> Claim;
        internal readonly Func<string> Owner;
        internal readonly Action<object, object> Notify;
        internal readonly bool HasShaders, HasUpscaler;
        static readonly HashSet<string> Guarded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Geometry/Passes/GBuffer/VertexStage.hlsli", "Geometry/Passes/GBuffer/PixelStage.hlsli",
            "GBuffer/GBufferWrite.hlsli", "GBuffer/GBuffer.hlsli", "Lighting/Light.hlsli",
            "Transparent/Atmosphere/AtmosphereCommon.hlsli"
        };

        internal AnomalyInteropBridge(Func<string, Type> lookup, Action<string> log)
        {
            _log = log;
            if (lookup("ClientPlugin.Bootstrap.BackendRuntime") != null)
                log?.Invoke("SE-Vulkan detected: RevRenderBus is DX11-only; native Vulkan coexistence unsupported (DX11 fallback required).");
            var catalog = lookup("ClientPlugin.Buffers.BufferCatalog");
            _active = Bind<Func<string, object>>(catalog, "Active");
            SetDemand = Bind<Action<string, string[]>>(catalog, "SetConsumerDemand");
            ReleaseDemand = Bind<Action<string>>(catalog, "ReleaseConsumerDemand");
            var passes = lookup("ClientPlugin.Shaders.OwnedPassRegistry");
            HasUpscaler = passes != null;
            Claim = Bind<Func<string, bool>>(passes, "ClaimUpscale");
            Release = Bind<Action<string>>(passes, "ReleaseUpscale");
            Notify = BindNotifyUpscale(passes, "NotifyUpscaleComplete");
            Owner = Bind<Func<string>>(passes, "get_UpscaleConsumerId");
            var guard = lookup("ClientPlugin.ShaderFramework.KeenShaderGuard");
            var compiler = lookup("ClientPlugin.ShaderFramework.ShaderCompileIntercept");
            HasShaders = guard != null || compiler != null;
            _keen = Bind<Open>(guard, "TryOpen");
            if (compiler == null) return;
            try
            {
                // Canonical root-relative keys are System includes, regardless of original spelling.
                var method = compiler.GetMethod("TryOpenOverlay", BindingFlags.Public | BindingFlags.Static);
                var kind = method.GetParameters()[0].ParameterType;
                var key = Expression.Parameter(typeof(string));
                var stream = Expression.Parameter(typeof(Stream).MakeByRefType());
                var call = Expression.Call(method, Expression.Constant(Enum.Parse(kind, "System")), key,
                    Expression.Constant(null, typeof(Stream)), stream);
                _overlay = Expression.Lambda<Open>(call, key, stream).Compile();
            }
            catch (Exception ex) { log?.Invoke("Anomaly overlay unavailable: " + ex.Message); }
        }

        T Bind<T>(Type type, string name) where T : Delegate
        {
            if (type == null) return null;
            try { return (T)Delegate.CreateDelegate(typeof(T), type, name, false, true); }
            catch (Exception ex) { _log?.Invoke("Anomaly " + name + " unavailable: " + ex.Message); return null; }
        }

        Action<object, object> BindNotifyUpscale(Type type, string name)
        {
            if (type == null) return null;
            try
            {
                var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
                MethodInfo target = null;
                for (int i = 0; i < methods.Length; i++)
                {
                    var m = methods[i];
                    if (string.Equals(m.Name, name, StringComparison.Ordinal) && m.ReturnType == typeof(void) && m.GetParameters().Length == 2)
                    {
                        target = m;
                        break;
                    }
                }
                if (target == null) return null;
                var ps = target.GetParameters();
                var a = Expression.Parameter(typeof(object), "rc");
                var b = Expression.Parameter(typeof(object), "dest");
                var call = Expression.Call(target, Expression.Convert(a, ps[0].ParameterType), Expression.Convert(b, ps[1].ParameterType));
                return Expression.Lambda<Action<object, object>>(call, a, b).Compile();
            }
            catch (Exception ex)
            {
                _log?.Invoke("Anomaly " + name + " unavailable: " + ex.Message);
                return null;
            }
        }

        internal object Active(string name)
        {
            try { return _active?.Invoke(name); }
            catch (Exception) { return null; }
        }

        internal string ReadOverlay(string key)
        {
            if (!HasShaders) return null;
            Stream stream = null;
            try
            {
                if ((_overlay != null && _overlay(key, out stream)) || (_keen != null && _keen(key, out stream)))
                {
                    if (stream == null) throw new IOException("Empty Anomaly stream: " + key);
                    using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
                }
                if (Guarded.Contains(key)) throw new IOException("Anomaly guarded include unavailable: " + key);
                return null;
            }
            finally { stream?.Dispose(); }
        }
    }
}
