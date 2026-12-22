namespace Revale.RenderEngine
{
    /// <summary>
    /// Decides when RevRenderEngine may produce its own velocity / reactive targets.
    /// Anomaly wins when its buffer actually resolved. MSAA never expands a target.
    /// </summary>
    public static class NativeTemporalInputsPolicy
    {
        public const string VelocityKey = "RevRenderEngine/Velocity";
        public const string ReactiveKey = "RevRenderEngine/ReactiveMask";

        // Matches AnomalyTemporalInputs.Direction: 15 = current-to-previous, pixel space.
        public const int NativeConvention = 15;
        public const float NativeDirection = 1f;
        public const float SentinelPixels = 65504f;

        public static bool ShouldProduceVelocity(bool masterEnabled, bool motionVectors, bool taau, bool msaa, bool anomalyVelocityLive)
        {
            return masterEnabled && motionVectors && taau && !msaa && !anomalyVelocityLive;
        }

        public static bool ShouldProduceReactive(bool masterEnabled, bool reactiveMask, bool taau, bool msaa, bool anomalyReactiveLive)
        {
            return masterEnabled && reactiveMask && taau && !msaa && !anomalyReactiveLive;
        }

        /// <summary>Keen G-buffer MRT expansion is refused under MSAA. Non-MSAA still uses a separate compute target, never Keen's RT count.</summary>
        public static bool AllowsMrtExpansion(bool msaa)
        {
            return !msaa;
        }

        public static bool ShouldSampleActors(bool masterEnabled, bool taau, bool msaa, bool needVelocity, bool needReactive)
        {
            return masterEnabled && taau && !msaa && (needVelocity || needReactive);
        }
    }
}
