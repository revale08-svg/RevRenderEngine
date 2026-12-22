using System;

namespace Revale.RenderEngine
{
    public struct EyeAdaptationDecision
    {
        public bool RejectedNonFinite;
        public bool PreservedExisting;
        public bool Changed;
        public float AppliedFilterMax;
        public float AppliedSkyboxFactor;
    }

    public struct EyeAdaptationScopeState
    {
        public bool Active;
        public float OriginalFilterMax;
        public float OriginalSkyboxFactor;
    }

    // Game-thread state. A signed transition timestamp is the entire render-thread snapshot.
    public struct EyeAdaptationContext
    {
        public const double DwellSeconds = 2;
        public const double RampSeconds = 2;
        bool _enclosed;
        double _pendingSince;

        public bool Sample(bool enclosed, double now, out double transition)
        {
            transition = 0;
            if (enclosed == _enclosed)
            {
                _pendingSince = 0;
                return false;
            }
            if (_pendingSince == 0)
                _pendingSince = now;
            if (now - _pendingSince < DwellSeconds)
                return false;
            _enclosed = enclosed;
            _pendingSince = 0;
            transition = enclosed ? now : -now;
            return true;
        }

        public static float Blend(double transition, double now)
        {
            if (transition == 0) return 0;
            float t = (float)Math.Min(1, Math.Max(0, (now - Math.Abs(transition)) / RampSeconds));
            t = t * t * (3 - 2 * t);
            return transition > 0 ? t : 1 - t;
        }
    }

    public static class EyeAdaptationPolicyCore
    {
        public const float DefaultFilterMaxPct = 91f;
        public const float MinFilterMaxPct = 80f;
        public const float MaxFilterMaxPct = 98f;
        public const float SafetyGapPct = 5f;
        public const float OutdoorSkyboxFactor = 0.25f;
        public const float EnclosedSkyboxFactor = 1f;

        public static float SanitizeConfiguredTarget(float target)
        {
            return IsFinite(target) ? Math.Max(MinFilterMaxPct, Math.Min(MaxFilterMaxPct, target)) : DefaultFilterMaxPct;
        }

        public static EyeAdaptationDecision Evaluate(float filterMin, float filterMax, float sky, float configuredTarget, float blend)
        {
            var decision = new EyeAdaptationDecision { AppliedFilterMax = filterMax, AppliedSkyboxFactor = sky };
            if (!IsFinite(filterMin) || !IsFinite(filterMax) || !IsFinite(sky))
            {
                decision.RejectedNonFinite = true;
                return decision;
            }

            // Outdoors never raise an existing stricter clamp. Indoors deliberately relax it;
            // do not invent an invalid histogram range for a custom high FilterMin.
            float floor = filterMin + SafetyGapPct;
            float outdoor = Math.Min(filterMax, Math.Max(floor, SanitizeConfiguredTarget(configuredTarget)));
            float indoor = floor <= MaxFilterMaxPct ? MaxFilterMaxPct : filterMax;
            decision.AppliedFilterMax = outdoor + (indoor - outdoor) * blend;
            decision.AppliedSkyboxFactor = OutdoorSkyboxFactor + (EnclosedSkyboxFactor - OutdoorSkyboxFactor) * blend;
            decision.Changed = decision.AppliedFilterMax != filterMax || decision.AppliedSkyboxFactor != sky;
            decision.PreservedExisting = !decision.Changed;
            return decision;
        }

        public static EyeAdaptationScopeState Enter(ref float filterMax, ref float sky, float filterMin, float target, float blend, bool allow, out EyeAdaptationDecision decision)
        {
            decision = allow ? Evaluate(filterMin, filterMax, sky, target, blend) : default;
            if (!decision.Changed)
                return default;
            var state = new EyeAdaptationScopeState { Active = true, OriginalFilterMax = filterMax, OriginalSkyboxFactor = sky };
            filterMax = decision.AppliedFilterMax;
            sky = decision.AppliedSkyboxFactor;
            return state;
        }

        public static void Leave(ref float filterMax, ref float sky, ref EyeAdaptationScopeState state)
        {
            if (!state.Active) return;
            filterMax = state.OriginalFilterMax;
            sky = state.OriginalSkyboxFactor;
            state = default;
        }

        public static EyeAdaptationDecision RunScoped(ref float filterMax, ref float sky, float filterMin, float target, float blend, Action body)
        {
            var state = Enter(ref filterMax, ref sky, filterMin, target, blend, true, out var decision);
            try
            {
                body();
                return decision;
            }
            finally
            {
                Leave(ref filterMax, ref sky, ref state);
            }
        }

        static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
