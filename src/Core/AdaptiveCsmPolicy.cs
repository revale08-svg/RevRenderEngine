using VRageMath;

namespace Revale.RenderEngine
{
    public struct CsmCascadeConfig
    {
        public double MaxTranslationMeters;
        public float MinOrientationDot;
        public float MinSunDot;
        public int MaxConsecutiveSkips;

        public static readonly CsmCascadeConfig DefaultCascade2 = new CsmCascadeConfig
        {
            MaxTranslationMeters = 2.5,
            MinOrientationDot = 0.9996573f,
            MinSunDot = 0.999999f,
            MaxConsecutiveSkips = 1,
        };

        public static readonly CsmCascadeConfig DefaultCascade3 = new CsmCascadeConfig
        {
            MaxTranslationMeters = 8.0,
            MinOrientationDot = 0.9990482f,
            MinSunDot = 0.999999f,
            MaxConsecutiveSkips = 3,
        };
    }

    public struct CsmFrameInput
    {
        public bool Enabled;
        public bool UpdateCascadesEveryFrame;
        public int CascadeCount;
        public Vector3D CameraPosition;
        public Vector3 CameraForward;
        public Vector3 CameraUp;
        public Vector3 SunDirection;
        public float ProjectionM11;
        public float ProjectionM22;
        public bool HasCascade2State;
        public Vector3D Cascade2UpdatePosition;
        public Vector3 Cascade2LightDirection;
        public bool HasCascade3State;
        public Vector3D Cascade3UpdatePosition;
        public Vector3 Cascade3LightDirection;
    }

    public struct CsmMetrics
    {
        public long FramesEvaluated;
        public long Cascade2Frozen;
        public long Cascade2Refreshed;
        public long Cascade3Frozen;
        public long Cascade3Refreshed;
        public long Invalidations;
        public long ForceClears;
    }

    public sealed class AdaptiveCsmPolicy
    {
        const double MinLengthSquared = 1e-12;
        const float MinProjectionScale = 1e-5f;
        const float MaxProjectionRelativeDelta = 0.01f;

        struct Baseline
        {
            public bool Valid;
            public int Skips;
            public Vector3D Position;
            public Vector3 Forward;
            public Vector3 Up;
            public Vector3 Sun;
            public float ProjectionM11;
            public float ProjectionM22;
        }

        readonly object _gate = new object();
        Baseline _cascade2;
        Baseline _cascade3;
        bool _provisionalRefresh2;
        bool _provisionalRefresh3;
        CsmMetrics _metrics;

        public void Evaluate(ref CsmFrameInput input, out bool freezeC2, out bool freezeC3)
        {
            lock (_gate)
            {
                _metrics.FramesEvaluated++;
                _provisionalRefresh2 = false;
                _provisionalRefresh3 = false;
                freezeC2 = freezeC3 = false;
                if (!input.Enabled || input.UpdateCascadesEveryFrame || input.CascadeCount < 4 || !HasValidView(ref input))
                {
                    if (_cascade2.Valid || _cascade3.Valid) _metrics.Invalidations++;
                    _cascade2 = _cascade3 = default;
                    return;
                }

                freezeC2 = EvaluateCascade(ref input, ref _cascade2, in CsmCascadeConfig.DefaultCascade2,
                    input.HasCascade2State, in input.Cascade2UpdatePosition, input.Cascade2LightDirection,
                    ref _metrics.Cascade2Frozen, ref _metrics.Cascade2Refreshed);
                _provisionalRefresh2 = !freezeC2;
                freezeC3 = EvaluateCascade(ref input, ref _cascade3, in CsmCascadeConfig.DefaultCascade3,
                    input.HasCascade3State, in input.Cascade3UpdatePosition, input.Cascade3LightDirection,
                    ref _metrics.Cascade3Frozen, ref _metrics.Cascade3Refreshed);
                _provisionalRefresh3 = !freezeC3;
            }
        }

        bool EvaluateCascade(ref CsmFrameInput input, ref Baseline baseline, in CsmCascadeConfig config,
            bool hasState, in Vector3D updatePosition, Vector3 lightDirection, ref long frozen, ref long refreshed)
        {
            Vector3 normForward = Vector3.Normalize(input.CameraForward);
            Vector3 normUp = Vector3.Normalize(input.CameraUp);
            Vector3 normSun = Vector3.Normalize(input.SunDirection);
            bool validLight = IsDirection(lightDirection);
            Vector3 normLight = validLight ? Vector3.Normalize(lightDirection) : Vector3.Zero;

            double maxDistanceSquared = config.MaxTranslationMeters * config.MaxTranslationMeters;
            bool compatible = baseline.Valid && hasState && IsFinite(in updatePosition) && validLight
                && Vector3D.DistanceSquared(input.CameraPosition, baseline.Position) <= maxDistanceSquared
                && Vector3D.DistanceSquared(input.CameraPosition, updatePosition) <= maxDistanceSquared
                && Vector3.Dot(normForward, baseline.Forward) >= config.MinOrientationDot
                && Vector3.Dot(normUp, baseline.Up) >= config.MinOrientationDot
                && Vector3.Dot(normSun, baseline.Sun) >= config.MinSunDot
                && Vector3.Dot(normSun, normLight) >= config.MinSunDot
                && IsProjectionCompatible(input.ProjectionM11, baseline.ProjectionM11)
                && IsProjectionCompatible(input.ProjectionM22, baseline.ProjectionM22);

            if (compatible && baseline.Skips < config.MaxConsecutiveSkips)
            {
                baseline.Skips++;
                frozen++;
                return true;
            }

            if (!compatible) _metrics.Invalidations++;
            refreshed++;
            baseline = new Baseline
            {
                Valid = true,
                Position = input.CameraPosition,
                Forward = normForward,
                Up = normUp,
                Sun = normSun,
                ProjectionM11 = input.ProjectionM11,
                ProjectionM22 = input.ProjectionM22,
            };
            return false;
        }

        static bool HasValidView(ref CsmFrameInput input)
        {
            return IsFinite(in input.CameraPosition)
                && IsDirection(input.CameraForward) && IsDirection(input.CameraUp) && IsDirection(input.SunDirection)
                && IsValidProjectionScale(input.ProjectionM11) && IsValidProjectionScale(input.ProjectionM22);
        }

        static bool IsValidProjectionScale(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && System.Math.Abs(value) >= MinProjectionScale;
        }

        static bool IsProjectionCompatible(float current, float baseline)
        {
            float denom = System.Math.Max(System.Math.Abs(baseline), MinProjectionScale);
            return System.Math.Abs(current - baseline) <= denom * MaxProjectionRelativeDelta;
        }

        static bool IsFinite(in Vector3D position)
        {
            return IsFinite(position.X) && IsFinite(position.Y) && IsFinite(position.Z);
        }

        static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        static bool IsDirection(Vector3 direction)
        {
            float lengthSquared = direction.LengthSquared();
            return lengthSquared > MinLengthSquared && lengthSquared <= float.MaxValue;
        }

        public void Reset()
        {
            lock (_gate)
            {
                _cascade2 = _cascade3 = default;
                _provisionalRefresh2 = _provisionalRefresh3 = false;
            }
        }

        // A refresh decision is provisional until Keen actually queues that cascade.
        internal void RejectRefreshes(bool cascade2, bool cascade3)
        {
            lock (_gate)
            {
                if (cascade2)
                {
                    _cascade2 = default;
                    if (_provisionalRefresh2 && _metrics.Cascade2Refreshed > 0) _metrics.Cascade2Refreshed--;
                    _provisionalRefresh2 = false;
                }
                if (cascade3)
                {
                    _cascade3 = default;
                    if (_provisionalRefresh3 && _metrics.Cascade3Refreshed > 0) _metrics.Cascade3Refreshed--;
                    _provisionalRefresh3 = false;
                }
            }
        }

        internal void RecordForceClear()
        {
            lock (_gate) _metrics.ForceClears++;
        }

        public CsmMetrics GetMetrics()
        {
            lock (_gate) return _metrics;
        }

        public void ResetCounters()
        {
            lock (_gate) _metrics = default;
        }
    }
}
