using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using SharpDX.Direct3D11;
using VRageMath;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.RenderEngine
{
    public static class ShadowGatherSscsHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        const string ResourceNamespace = "VRage.Render11.Resources.";
        const int ExpectedDelegateCount = 21;

        static readonly object InstallLock = new object();
        static readonly MethodInfo PrefixMethod = typeof(ShadowGatherSscsHooks).GetMethod(nameof(GatherArrayPrefix), All);
        static volatile Installation _active;
        static volatile RenderEngineConfig _config = RenderEngineConfig.CreateDefault();
        static string _lastFault;
        static long _framesReplaced;
        static long _pyramidReuses;
        static long _skippedQualityOrBlur;

        public static bool IsInstalled { get { return _active != null; } }
        public static string LastFault { get { return Volatile.Read(ref _lastFault); } }

        public static void SetConfig(RenderEngineConfig config)
        {
            if (config != null)
                _config = config;
        }

        public static void ResetFaultsAndCounters(bool resetCounters = false)
        {
            Interlocked.Exchange(ref _lastFault, null);
            if (resetCounters)
            {
                Interlocked.Exchange(ref _framesReplaced, 0);
                Interlocked.Exchange(ref _pyramidReuses, 0);
                Interlocked.Exchange(ref _skippedQualityOrBlur, 0);
            }
        }

        public static SscsMetrics GetMetrics()
        {
            return new SscsMetrics
            {
                FramesReplaced = Interlocked.Read(ref _framesReplaced),
                PyramidReuses = Interlocked.Read(ref _pyramidReuses),
                SkippedQualityOrBlur = Interlocked.Read(ref _skippedQualityOrBlur),
                LastFault = LastFault,
            };
        }

        internal static void RecordPyramidReuse()
        {
            Interlocked.Increment(ref _pyramidReuses);
        }

        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            return BindRender11(typeLookup, out _);
        }

        public static bool Install(Harmony harmony, SharedRenderResources resources, EngineGpuTimer timer,
            RenderEngineConfig config, Action<string> log)
        {
            lock (InstallLock)
            {
                if (harmony == null || resources == null)
                    return false;
                if (_active != null)
                    return true;

                _config = config ?? RenderEngineConfig.CreateDefault();
                ResetFaultsAndCounters(true);
                try
                {
                    Render11HookProbeReport report = BindRender11(AccessTools.TypeByName, out Bindings bindings);
                    if (!report.AllCoreTargetsFound)
                    {
                        ReportFault("Missing Render11 targets: " + report.MissingSummary, log);
                        return false;
                    }

                    var installation = new Installation(bindings, resources, timer, log);
                    harmony.Patch(bindings.GatherArray, prefix: new HarmonyMethod(PrefixMethod));
                    _active = installation;
                    return true;
                }
                catch (Exception ex)
                {
                    ReportFault(ex.Message, log);
                    return false;
                }
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                Installation installation = _active;
                _active = null;
                if (harmony == null || installation == null)
                    return;
                try { harmony.Unpatch(installation.Bindings.GatherArray, PrefixMethod); }
                catch (Exception ex) { ReportFault(ex.Message, installation.Log); }
            }
        }

        static bool GatherArrayPrefix(object __0, object __1, object __2, object __3)
        {
            Installation installation = _active;
            RenderEngineConfig config = _config;
            if (installation == null || !config.Enabled || !config.EnableSscs || LastFault != null)
                return true;

            Bindings b = installation.Bindings;
            EngineGpuTimer timer = installation.Timer;
            bool touchedCompute = false;
            bool builtNow = false;
            bool replaced = false;
            try
            {
                if ((timer != null && timer.IsTripped(EnginePassId.ShadowSscs)) || b.Msaa() || b.Stereo() || b.Ansel())
                    return true;

                int quality = b.ShadowQuality();
                bool blur = b.ShadowBlur();
                if (!ShadowGatherPolicyCore.ShouldReplaceGatherArray(true, true,
                    false, false, false, quality, blur, b.CascadeCount()))
                {
                    if (quality < 2 || !blur)
                        Interlocked.Increment(ref _skippedQualityOrBlur);
                    return true;
                }

                DxDevice device = b.Device();
                DxDeviceContext ctx = b.Context(__0);
                ShaderResourceView depthSrv = b.Depth();
                ShaderResourceView gbuffer1Srv = b.GBuffer1();
                ShaderResourceView cascadeSrv = b.Srv(__2);
                DxBuffer cascadeCb = b.ConstantBuffer(__3);
                UnorderedAccessView dstUav = b.Uav(__1);
                Vector2I size = b.Size(__1);
                if (device == null || ctx == null || depthSrv == null || gbuffer1Srv == null || cascadeSrv == null
                    || cascadeCb == null || dstUav == null || size.X <= 0 || size.Y <= 0)
                    return true;

                Matrix viewAt0 = b.ViewAt0();
                Matrix invViewAt0 = b.InvViewAt0();
                Matrix projection = b.Projection();
                // MyEnvironmentLightData.SunLightDirection is FROM the sun (also negated by LightDir.hlsl).
                Vector3 towardSun = -b.SunDirection();
                // Only temporally rotate IGN/SSCS when TAAU is active so non-temporal mode has zero 60 Hz boiling.
                uint frame = TaauHooks.IsActiveThisFrame(config, timer)
                    ? unchecked((uint)installation.Resources.CurrentFrameGeneration)
                    : 0u;
                b.SetRtvNull(__0);
                replaced = ShadowGatherSscsPass.Execute(device, ctx, installation.Resources, depthSrv, gbuffer1Srv,
                    cascadeSrv, cascadeCb, dstUav, size.X, size.Y, ref viewAt0, ref invViewAt0, ref projection,
                    towardSun, frame, config, out touchedCompute, out builtNow, timer);
                if (!replaced && installation.Resources.ShaderError != null)
                    ReportFault(installation.Resources.ShaderError, installation.Log);
            }
            catch (Exception ex)
            {
                replaced = false;
                ReportFault(ex.Message, installation.Log);
            }
            finally
            {
                if (touchedCompute)
                {
                    try
                    {
                        b.InvalidateCompute(__0);
                        // Critical: vanilla GatherArray leaves CS b0 = MyCommon.FrameConstants bound on this
                        // deferred RC, and MyShadowCascadesStats.Gather (ShadowStats.hlsl) reads CS b0 without
                        // rebinding it. Rebind via Keen's cached setter so both HW and cache match vanilla!
                        if (replaced)
                            b.RebindFrameConstantsCs0(__0);
                    }
                    catch (Exception ex)
                    {
                        replaced = false;
                        ReportFault("CS cache resync: " + ex.Message, installation.Log);
                    }
                }
            }

            if (!replaced)
                return true;
            if (!builtNow)
                RecordPyramidReuse();
            Interlocked.Increment(ref _framesReplaced);
            return false;
        }

        static void ReportFault(string detail, Action<string> log)
        {
            if (Interlocked.CompareExchange(ref _lastFault, detail, null) != null)
                return;
            // A logger failure must never prevent vanilla fallback on the render thread.
            try { if (log != null) log("ShadowGatherSscs -> vanilla: " + detail); }
            catch { }
        }

        sealed class Installation
        {
            public readonly Bindings Bindings;
            public readonly SharedRenderResources Resources;
            public readonly EngineGpuTimer Timer;
            public readonly Action<string> Log;

            public Installation(Bindings bindings, SharedRenderResources resources, EngineGpuTimer timer, Action<string> log)
            {
                Bindings = bindings;
                Resources = resources;
                Timer = timer;
                Log = log;
            }
        }

        sealed class Bindings
        {
            public MethodInfo GatherArray;
            public Func<DxDevice> Device;
            public Func<bool> Msaa, Stereo, Ansel, ShadowBlur;
            public Func<int> ShadowQuality, CascadeCount;
            public Func<Vector3> SunDirection;
            public Func<Matrix> ViewAt0, InvViewAt0, Projection;
            public Func<ShaderResourceView> Depth, GBuffer1;
            public Func<object, ShaderResourceView> Srv;
            public Func<object, UnorderedAccessView> Uav;
            public Func<object, Vector2I> Size;
            public Func<object, DxBuffer> ConstantBuffer;
            public Func<object, DxDeviceContext> Context;
            public Action<object> SetRtvNull, InvalidateCompute, RebindFrameConstantsCs0;
        }

        static Render11HookProbeReport BindRender11(Func<string, Type> lookup, out Bindings bindings)
        {
            var probe = new ProbeBuilder(lookup);
            Type gather = probe.FindType("VRageRender.MyShadowCascadesPostProcess");
            Type render = probe.FindType("VRageRender.MyRender11");
            Type common = probe.FindType("VRageRender.MyCommon");
            Type stereo = probe.FindType("VRageRender.MyStereoRender");
            Type managers = probe.FindType("VRage.Render11.Common.MyManagers");
            Type cascades = probe.FindType("VRageRender.MyShadowCascades");
            Type rc = probe.FindType("VRage.Render11.RenderContext.MyRenderContext");
            Type gbuffer = probe.FindType(ResourceNamespace + "MyGBuffer");
            Type uav = probe.FindType(ResourceNamespace + "IUavTexture");
            Type srv = probe.FindType(ResourceNamespace + "ISrvBindable");
            Type cb = probe.FindType(ResourceNamespace + "IConstantBuffer");
            Type resource = probe.FindType(ResourceNamespace + "IResource");

            bindings = new Bindings();
            if (gather != null && rc != null && uav != null && srv != null && cb != null)
                bindings.GatherArray = gather.GetMethod("GatherArray", All, null, new[] { rc, uav, srv, cb }, null);
            if (bindings.GatherArray == null || bindings.GatherArray.IsStatic || bindings.GatherArray.ReturnType != typeof(void))
                probe.Missing.Add("MyShadowCascadesPostProcess.GatherArray(MyRenderContext,IUavTexture,ISrvBindable,IConstantBuffer)");

            bindings.Device = probe.Static<DxDevice>(render, "DeviceInstance");
            bindings.Msaa = probe.Static<bool>(render, "MultisamplingEnabled");
            bindings.Stereo = probe.Static<bool>(stereo, "Enable");
            bindings.Ansel = probe.Bind("MyManagers.Ansel.IsCaptureRunning", () => CompileAnsel(managers));
            bindings.ShadowQuality = probe.Static<int>(render, "Settings", "User", "ShadowGPUQuality");
            bindings.ShadowBlur = probe.Static<bool>(cascades, "Settings", "Data", "EnableShadowBlur");
            bindings.CascadeCount = probe.Static<int>(cascades, "Settings", "Data", "CascadesCount");
            bindings.SunDirection = probe.Static<Vector3>(render, "Environment", "Data", "EnvironmentLight", "SunLightDirection");
            bindings.ViewAt0 = probe.Static<Matrix>(render, "Environment", "Matrices", "ViewAt0");
            bindings.InvViewAt0 = probe.Static<Matrix>(render, "Environment", "Matrices", "InvViewAt0");
            bindings.Projection = probe.Static<Matrix>(render, "Environment", "Matrices", "Projection");
            bindings.Depth = probe.Bind("MyGBuffer.Main.ResolvedDepthStencil.SrvDepth.Srv", () => CompileNullSafeDepthSrv(gbuffer));
            bindings.GBuffer1 = probe.Bind("MyGBuffer.Main.GBuffer1.Srv", () => CompileNullSafeGBuffer1Srv(gbuffer));
            bindings.Uav = probe.Getter<UnorderedAccessView>(uav, "Uav");
            bindings.Size = probe.Getter<Vector2I>(resource, "Size");
            bindings.Srv = probe.Getter<ShaderResourceView>(srv, "Srv");
            bindings.ConstantBuffer = probe.Getter<DxBuffer>(cb, "Buffer");
            bindings.Context = probe.Getter<DxDeviceContext>(rc, "DeviceContext");
            bindings.SetRtvNull = probe.Bind("MyRenderContext.SetRtvNull", () => CompileSetRtvNull(rc));
            bindings.InvalidateCompute = probe.Bind("MyRenderContext.ComputeShader cache", () => CompileInvalidateCompute(rc));
            bindings.RebindFrameConstantsCs0 = probe.Bind("MyRenderContext.ComputeShader.SetConstantBuffer(0, MyCommon.FrameConstants)", () => CompileRebindFrameConstantsCs0(rc, common, cb));
            return probe.Report();
        }

        sealed class ProbeBuilder
        {
            readonly Func<string, Type> _lookup;
            public readonly List<string> Missing = new List<string>();
            int _compiled;

            public ProbeBuilder(Func<string, Type> lookup) { _lookup = lookup; }

            public Type FindType(string name)
            {
                Type type = _lookup == null ? null : _lookup(name);
                if (type == null)
                    Missing.Add(name);
                return type;
            }

            public T Bind<T>(string name, Func<T> compile) where T : class
            {
                try
                {
                    T compiled = compile();
                    ++_compiled;
                    return compiled;
                }
                catch (Exception ex)
                {
                    Missing.Add(name + " (" + ex.Message + ")");
                    return null;
                }
            }

            public Func<T> Static<T>(Type type, params string[] path)
            {
                return Bind(TypeName(type) + "." + string.Join(".", path), () =>
                {
                    Expression value = ReadMember(null, type, path[0]);
                    for (int i = 1; i < path.Length; ++i)
                        value = ReadMember(value, value.Type, path[i]);
                    return Expression.Lambda<Func<T>>(ConvertResult<T>(value)).Compile();
                });
            }

            public Func<object, T> Getter<T>(Type type, string name)
            {
                return Bind(TypeName(type) + "." + name, () =>
                {
                    ParameterExpression obj = Expression.Parameter(typeof(object));
                    Expression value = ReadMember(Expression.Convert(obj, type), type, name);
                    return Expression.Lambda<Func<object, T>>(ConvertResult<T>(value), obj).Compile();
                });
            }

            public Render11HookProbeReport Report()
            {
                return new Render11HookProbeReport
                {
                    AllCoreTargetsFound = Missing.Count == 0 && _compiled == ExpectedDelegateCount,
                    CompiledDelegateCount = _compiled,
                    ExpectedDelegateCount = ExpectedDelegateCount,
                    MissingSummary = Missing.Count == 0 ? "none" : string.Join(", ", Missing),
                };
            }
        }

        static string TypeName(Type type) { return type == null ? "<missing type>" : type.Name; }

        static Expression ConvertResult<T>(Expression value)
        {
            Type target = typeof(T);
            if (target == value.Type)
                return value;
            if (target.IsAssignableFrom(value.Type)
                || (value.Type.IsEnum && Enum.GetUnderlyingType(value.Type) == target))
                return Expression.Convert(value, target);
            throw new InvalidOperationException("Expected " + target.Name + ", got " + value.Type.Name);
        }

        static Expression ReadMember(Expression instance, Type type, string name)
        {
            if (type == null)
                throw new MissingMemberException(TypeName(type), name);
            for (Type current = type; current != null; current = current.BaseType)
            {
                MemberInfo member = (MemberInfo)current.GetField(name, All | BindingFlags.DeclaredOnly)
                    ?? current.GetProperty(name, All | BindingFlags.DeclaredOnly);
                if (member != null)
                    return Expression.MakeMemberAccess(instance, member);
            }
            if (type.IsInterface)
            {
                foreach (Type iface in type.GetInterfaces())
                {
                    PropertyInfo property = iface.GetProperty(name, All | BindingFlags.DeclaredOnly);
                    if (property != null)
                        return Expression.Property(instance, property);
                }
            }
            throw new MissingMemberException(type.FullName, name);
        }

        static Func<bool> CompileAnsel(Type managers)
        {
            Expression member = ReadMember(null, managers, "Ansel");
            ParameterExpression ansel = Expression.Variable(member.Type, "ansel");
            Expression captureRunning = ConvertResult<bool>(ReadMember(ansel, ansel.Type, "IsCaptureRunning"));
            return Expression.Lambda<Func<bool>>(Expression.Block(new[] { ansel },
                Expression.Assign(ansel, member),
                Expression.AndAlso(Expression.ReferenceNotEqual(ansel, Expression.Constant(null, ansel.Type)), captureRunning))).Compile();
        }

        static Func<ShaderResourceView> CompileNullSafeDepthSrv(Type gbuffer)
        {
            Expression mainExpr = ReadMember(null, gbuffer, "Main");
            ParameterExpression main = Expression.Variable(mainExpr.Type, "main");
            Expression rdsExpr = ReadMember(main, main.Type, "ResolvedDepthStencil");
            ParameterExpression rds = Expression.Variable(rdsExpr.Type, "rds");
            Expression sdExpr = ReadMember(rds, rds.Type, "SrvDepth");
            ParameterExpression sd = Expression.Variable(sdExpr.Type, "sd");
            Expression srvExpr = ConvertResult<ShaderResourceView>(ReadMember(sd, sd.Type, "Srv"));
            Expression nullSrv = Expression.Constant(null, typeof(ShaderResourceView));
            return Expression.Lambda<Func<ShaderResourceView>>(Expression.Block(new[] { main, rds, sd },
                Expression.Assign(main, mainExpr),
                Expression.Condition(Expression.ReferenceEqual(main, Expression.Constant(null, main.Type)), nullSrv,
                    Expression.Block(
                        Expression.Assign(rds, rdsExpr),
                        Expression.Condition(Expression.ReferenceEqual(rds, Expression.Constant(null, rds.Type)), nullSrv,
                            Expression.Block(
                                Expression.Assign(sd, sdExpr),
                                Expression.Condition(Expression.ReferenceEqual(sd, Expression.Constant(null, sd.Type)), nullSrv, srvExpr))))))).Compile();
        }

        static Func<ShaderResourceView> CompileNullSafeGBuffer1Srv(Type gbuffer)
        {
            Expression mainExpr = ReadMember(null, gbuffer, "Main");
            ParameterExpression main = Expression.Variable(mainExpr.Type, "main");
            Expression gb1Expr = ReadMember(main, main.Type, "GBuffer1");
            ParameterExpression gb1 = Expression.Variable(gb1Expr.Type, "gb1");
            Expression srvExpr = ConvertResult<ShaderResourceView>(ReadMember(gb1, gb1.Type, "Srv"));
            Expression nullSrv = Expression.Constant(null, typeof(ShaderResourceView));
            return Expression.Lambda<Func<ShaderResourceView>>(Expression.Block(new[] { main, gb1 },
                Expression.Assign(main, mainExpr),
                Expression.Condition(Expression.ReferenceEqual(main, Expression.Constant(null, main.Type)), nullSrv,
                    Expression.Block(
                        Expression.Assign(gb1, gb1Expr),
                        Expression.Condition(Expression.ReferenceEqual(gb1, Expression.Constant(null, gb1.Type)), nullSrv, srvExpr))))).Compile();
        }

        static Action<object> CompileRebindFrameConstantsCs0(Type rc, Type common, Type cbType)
        {
            ParameterExpression obj = Expression.Parameter(typeof(object), "rc");
            Expression csStage = ReadMember(Expression.Convert(obj, rc), rc, "ComputeShader");
            MethodInfo setCb = null;
            for (Type t = csStage.Type; t != null && setCb == null; t = t.BaseType)
                setCb = t.GetMethod("SetConstantBuffer", All | BindingFlags.DeclaredOnly, null, new[] { typeof(int), cbType }, null);
            if (setCb == null)
                throw new MissingMethodException(TypeName(csStage.Type), "SetConstantBuffer(int, IConstantBuffer)");
            Expression frameCb = ReadMember(null, common, "FrameConstants");
            return Expression.Lambda<Action<object>>(
                Expression.Call(csStage, setCb, Expression.Constant(0), Expression.Convert(frameCb, cbType)), obj).Compile();
        }

        static Action<object> CompileSetRtvNull(Type rc)
        {
            MethodInfo method = rc == null ? null : rc.GetMethod("SetRtvNull", All, null, Type.EmptyTypes, null);
            if (method == null || method.IsStatic || method.ReturnType != typeof(void))
                throw new MissingMethodException(TypeName(rc), "SetRtvNull");
            ParameterExpression obj = Expression.Parameter(typeof(object));
            return Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(obj, rc), method), obj).Compile();
        }

        static Action<object> CompileInvalidateCompute(Type rc)
        {
            ParameterExpression obj = Expression.Parameter(typeof(object));
            Expression member = ReadMember(Expression.Convert(obj, rc), rc, "ComputeShader");
            ParameterExpression stage = Expression.Variable(member.Type, "cs");
            Expression shader = ReadMember(stage, stage.Type, "m_computeShader");
            Expression cbs = ReadMember(stage, stage.Type, "m_constantBuffers");
            Expression samplers = ReadMember(stage, stage.Type, "m_samplers");
            Expression srvs = ReadMember(stage, stage.Type, "m_srvs");
            Expression uavs = ReadMember(stage, stage.Type, "m_uavs");
            MethodInfo clear = typeof(Array).GetMethod(nameof(Array.Clear), new[] { typeof(Array), typeof(int), typeof(int) });
            // PUL-75: mirror only the raw CS slots the passes nulled; leave all graphics and higher CS slots alone.
            return Expression.Lambda<Action<object>>(Expression.Block(new[] { stage },
                Expression.Assign(stage, member),
                Expression.Assign(shader, Expression.Default(shader.Type)),
                ClearSlots(cbs, 2, clear), ClearSlots(samplers, 2, clear), ClearSlots(srvs, 4, clear),
                ClearSlots(uavs, SharedRenderResources.DepthPyramidMips, clear)), obj).Compile();
        }

        static Expression ClearSlots(Expression array, int count, MethodInfo clear)
        {
            if (!array.Type.IsArray || array.Type.GetArrayRank() != 1 || array.Type.GetElementType().IsValueType)
                throw new InvalidOperationException("Expected reference-type state cache: " + array);
            return Expression.Call(clear, Expression.Convert(array, typeof(Array)), Expression.Constant(0), Expression.Constant(count));
        }
    }
}
