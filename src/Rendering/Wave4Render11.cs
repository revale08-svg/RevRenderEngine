using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using SharpDX.Direct3D11;
using VRageMath;

namespace Revale.RenderEngine
{
    public struct Wave4ProbeReport
    {
        public bool AllFound;
        public int Compiled;
        public int Expected;
        public string MissingSummary;
    }

    public struct AtmosphereInfo
    {
        public bool Valid;
        public Vector3D Center;
        public float PlanetRadius;
        public float AtmosphereRadius;
    }

    /// <summary>
    /// Expression-compiled reflection targets for the Wave 4 sky, lighting and opaque indirect passes, verified against the
    /// SE 1.211 decompile (MyRender11.Environment{Matrices.CameraPosition/ViewAt0/ProjectionForSkybox, Data.Skybox/SkyboxOrientation/
    /// EnvironmentLight.SunLightDirection, SkyboxIndirect}, MyEyeAdaptation.GetExposure, MyAtmosphereRenderer.m_atmospheres,
    /// MyRenderContext.PixelShader.m_srvs). Failure of any target disables only the dependent feature.
    /// </summary>
    public static class Wave4Render11
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        public const int ExpectedTargets = 20;

        public static Func<Vector3D> CameraPosition;
        public static Func<Matrix> ViewAt0;
        public static Func<Matrix> InvViewAt0;
        public static Func<Matrix> ProjectionForSkybox;
        public static Func<string> SkyboxPath;
        public static Func<string> SkyboxIndirectPath;
        public static Func<Quaternion> SkyboxOrientation;
        public static Func<Vector3> SunLightDirection;
        public static Func<ShaderResourceView> ExposureSrv;
        public static Func<float> BloomLumaThreshold;
        public static Func<float> BloomEmissiveness;
        public static Func<object, ShaderResourceView> GBuffer0Srv;
        public static Func<object, ShaderResourceView> GBuffer2Srv;
        public static Func<object, ShaderResourceView> LBufferSrv;
        public static Func<object, RenderTargetView> LBufferRtv;
        public static Func<bool> StereoEnabled;
        public static Action<object, int> NullPixelSrvCache;
        public static Func<object, int, object> GetPixelSrvCache;
        public static Action<object, int, object> SetPixelSrvCache;

        static Func<IDictionary> _atmoDict;
        static Func<object, MatrixD> _atmoWorld;
        static Func<object, float> _atmoRadius;
        static Func<object, float> _atmoPlanetRadius;

        public static Wave4ProbeReport Probe(Func<string, Type> lookup)
        {
            var missing = new List<string>();
            int compiled = 0;
            Type render = lookup("VRageRender.MyRender11");
            Type eye = lookup("VRageRender.MyEyeAdaptation");
            Type atmo = lookup("VRageRender.MyAtmosphereRenderer");
            Type rc = lookup("VRage.Render11.RenderContext.MyRenderContext");
            Type srvBindable = lookup("VRage.Render11.Resources.ISrvBindable");
            Type gbuffer = lookup("VRage.Render11.Resources.MyGBuffer");

            Bind(ref CameraPosition, render, missing, ref compiled, "Environment", "Matrices", "CameraPosition");
            Bind(ref ViewAt0, render, missing, ref compiled, "Environment", "Matrices", "ViewAt0");
            Bind(ref InvViewAt0, render, missing, ref compiled, "Environment", "Matrices", "InvViewAt0");
            Bind(ref ProjectionForSkybox, render, missing, ref compiled, "Environment", "Matrices", "ProjectionForSkybox");
            Bind(ref SkyboxPath, render, missing, ref compiled, "Environment", "Data", "Skybox");
            Bind(ref SkyboxIndirectPath, render, missing, ref compiled, "Environment", "SkyboxIndirect");
            Bind(ref SkyboxOrientation, render, missing, ref compiled, "Environment", "Data", "SkyboxOrientation");
            Bind(ref SunLightDirection, render, missing, ref compiled, "Environment", "Data", "EnvironmentLight", "SunLightDirection");

            try
            {
                MethodInfo getExposure = eye == null ? null : eye.GetMethod("GetExposure", All);
                PropertyInfo srvProp = srvBindable == null ? null : srvBindable.GetProperty("Srv", All);
                if (getExposure == null || srvProp == null) throw new MissingMemberException("MyEyeAdaptation.GetExposure / ISrvBindable.Srv");
                Expression call = Expression.Call(getExposure);
                Expression srv = Expression.Property(Expression.Convert(call, srvBindable), srvProp);
                ExposureSrv = Expression.Lambda<Func<ShaderResourceView>>(Expression.Convert(srv, typeof(ShaderResourceView))).Compile();
                compiled++;
            }
            catch (Exception ex) { missing.Add("MyEyeAdaptation.GetExposure().Srv (" + ex.Message + ")"); }

            Bind(ref BloomLumaThreshold, render, missing, ref compiled, "Postprocess", "Data", "BloomLumaThreshold");
            Bind(ref BloomEmissiveness, render, missing, ref compiled, "Postprocess", "Data", "BloomEmissiveness");
            BindGBufferView(ref GBuffer0Srv, gbuffer, "GBuffer0", "Srv", missing, ref compiled);
            BindGBufferView(ref GBuffer2Srv, gbuffer, "GBuffer2", "Srv", missing, ref compiled);
            BindGBufferView(ref LBufferSrv, gbuffer, "LBuffer", "Srv", missing, ref compiled);
            BindGBufferView(ref LBufferRtv, gbuffer, "LBuffer", "Rtv", missing, ref compiled);
            Bind(ref StereoEnabled, lookup("VRageRender.MyStereoRender"), missing, ref compiled, "Enable");

            try
            {
                FieldInfo atmoField = atmo == null ? null : atmo.GetField("m_atmospheres", All);
                Type atmoType = atmoField == null ? null : atmoField.FieldType.GetGenericArguments()[1];
                FieldInfo atmoWorld = atmoType == null ? null : atmoType.GetField("WorldMatrix", All);
                FieldInfo atmoRadius = atmoType == null ? null : atmoType.GetField("AtmosphereRadius", All);
                FieldInfo atmoPlanetRadius = atmoType == null ? null : atmoType.GetField("PlanetRadius", All);
                if (atmoField == null || atmoWorld == null || atmoRadius == null || atmoPlanetRadius == null || atmoWorld.FieldType != typeof(MatrixD))
                    throw new MissingMemberException("MyAtmosphereRenderer.m_atmospheres field layout");

                _atmoDict = Expression.Lambda<Func<IDictionary>>(Expression.Convert(Expression.Field(null, atmoField), typeof(IDictionary))).Compile();
                ParameterExpression atmoObj = Expression.Parameter(typeof(object), "a");
                _atmoWorld = Expression.Lambda<Func<object, MatrixD>>(Expression.Convert(Expression.Field(Expression.Convert(atmoObj, atmoType), atmoWorld), typeof(MatrixD)), atmoObj).Compile();
                _atmoRadius = Expression.Lambda<Func<object, float>>(Expression.Convert(Expression.Field(Expression.Convert(atmoObj, atmoType), atmoRadius), typeof(float)), atmoObj).Compile();
                _atmoPlanetRadius = Expression.Lambda<Func<object, float>>(Expression.Convert(Expression.Field(Expression.Convert(atmoObj, atmoType), atmoPlanetRadius), typeof(float)), atmoObj).Compile();
                compiled++;
            }
            catch (Exception ex)
            {
                _atmoDict = null;
                missing.Add(ex.Message);
            }

            try
            {
                PropertyInfo psProp = rc == null ? null : rc.GetProperty("PixelShader", All);
                FieldInfo srvs = null;
                for (Type t = psProp == null ? null : psProp.PropertyType; t != null && srvs == null; t = t.BaseType)
                    srvs = t.GetField("m_srvs", All | BindingFlags.DeclaredOnly);
                if (psProp == null || srvs == null) throw new MissingMemberException("MyRenderContext.PixelShader.m_srvs");
                Type elemType = srvs.FieldType.GetElementType();
                ParameterExpression p = Expression.Parameter(typeof(object), "rc");
                ParameterExpression slot = Expression.Parameter(typeof(int), "slot");
                Expression arr = Expression.Field(Expression.Property(Expression.Convert(p, rc), psProp), srvs);
                NullPixelSrvCache = Expression.Lambda<Action<object, int>>(
                    Expression.Assign(Expression.ArrayAccess(arr, slot), Expression.Default(elemType)), p, slot).Compile();
                GetPixelSrvCache = Expression.Lambda<Func<object, int, object>>(
                    Expression.Convert(Expression.ArrayAccess(arr, slot), typeof(object)), p, slot).Compile();
                ParameterExpression srvVal = Expression.Parameter(typeof(object), "srv");
                SetPixelSrvCache = Expression.Lambda<Action<object, int, object>>(
                    Expression.Assign(Expression.ArrayAccess(arr, slot), Expression.Convert(srvVal, elemType)), p, slot, srvVal).Compile();
                compiled += 3;
            }
            catch (Exception ex) { missing.Add("MyRenderContext.PixelShader.m_srvs (" + ex.Message + ")"); }

            return new Wave4ProbeReport
            {
                AllFound = missing.Count == 0 && compiled == ExpectedTargets,
                Compiled = compiled,
                Expected = ExpectedTargets,
                MissingSummary = missing.Count == 0 ? "none" : string.Join(", ", missing.ToArray()),
            };
        }

        /// <summary>Nearest atmosphere whose sphere contains (or nearly contains) the camera. Compiled field reads; low cadence only.</summary>
        public static AtmosphereInfo FindAtmosphere(Vector3D camera)
        {
            var best = new AtmosphereInfo();
            if (_atmoDict == null || _atmoWorld == null || _atmoRadius == null || _atmoPlanetRadius == null)
                return best;
            IDictionary dict = _atmoDict();
            if (dict == null || dict.Count == 0) return best;
            double bestD = double.MaxValue;
            foreach (DictionaryEntry e in dict)
            {
                object atmo = e.Value;
                MatrixD world = _atmoWorld(atmo);
                float rA = _atmoRadius(atmo);
                float rP = _atmoPlanetRadius(atmo);
                double d = Vector3D.Distance(world.Translation, camera);
                if (d < rA * 2.0 && d < bestD)
                {
                    bestD = d;
                    best.Valid = true;
                    best.Center = world.Translation;
                    best.AtmosphereRadius = rA;
                    best.PlanetRadius = rP;
                }
            }
            return best;
        }

        static void Bind<T>(ref Func<T> target, Type root, List<string> missing, ref int compiled, params string[] path)
        {
            string label = (root == null ? "?" : root.Name) + "." + string.Join(".", path);
            try
            {
                if (root == null) throw new MissingMemberException("type");
                Expression e = Member(null, root, path[0]);
                for (int i = 1; i < path.Length; i++)
                    e = Member(e, e.Type, path[i]);
                target = Expression.Lambda<Func<T>>(Expression.Convert(e, typeof(T))).Compile();
                compiled++;
            }
            catch (Exception ex)
            {
                target = null;
                missing.Add(label + " (" + ex.Message + ")");
            }
        }

        static void BindGBufferView<T>(ref Func<object, T> target, Type gbuffer, string name, string viewName, List<string> missing, ref int compiled) where T : class
        {
            try
            {
                PropertyInfo texture = RenderEngineHooks.FindProperty(gbuffer, name);
                PropertyInfo view = texture == null ? null : RenderEngineHooks.FindProperty(texture.PropertyType, viewName);
                if (view == null || view.PropertyType != typeof(T))
                    throw new MissingMemberException("IRtvTexture." + viewName);

                var gb = Expression.Parameter(typeof(object), "gb");
                var tex = Expression.Variable(texture.PropertyType, "tex");
                target = Expression.Lambda<Func<object, T>>(
                    Expression.Block(new[] { tex },
                        Expression.Assign(tex, Expression.Property(Expression.Convert(gb, gbuffer), texture)),
                        Expression.Condition(Expression.ReferenceEqual(tex, Expression.Constant(null, tex.Type)),
                            Expression.Constant(null, typeof(T)),
                            Expression.Property(Expression.Convert(tex, view.DeclaringType), view))), gb).Compile();
                compiled++;
            }
            catch (Exception ex)
            {
                target = null;
                missing.Add("MyGBuffer." + name + "." + viewName + " (" + ex.Message + ")");
            }
        }

        static Expression Member(Expression instance, Type type, string name)
        {
            PropertyInfo p = type.GetProperty(name, All);
            if (p != null && (instance != null || (p.GetGetMethod(true) != null && p.GetGetMethod(true).IsStatic)))
                return Expression.Property(instance, p);
            FieldInfo f = type.GetField(name, All);
            if (f != null) return Expression.Field(instance, f);
            throw new MissingMemberException(type.Name + "." + name);
        }
    }
}