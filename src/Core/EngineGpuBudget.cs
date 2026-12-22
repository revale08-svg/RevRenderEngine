using System;
using System.Globalization;

namespace Revale.RenderEngine
{
    public enum EnginePassId
    {
        DepthAndAo = 0,
        Cmaa2 = 1,
        EnvProbe = 2,
        ShadowSscs = 3,
        TaauRcas = 4,
        Ssgi = 5,
        Ssr = 6,
        TiledSpotlights = 7,
        Count = 8,
    }

    /// <summary>
    /// Pure per-module GPU time EMA tracker with sustained-over-limit safety cutoff
    /// and automatic idle decay (0.75 s) so status reports never display stale ms.
    /// </summary>
    public sealed class EngineGpuBudget
    {
        public const double DefaultIdleDecaySeconds = 0.75;
        public const double DefaultSustainSeconds = 4.0;

        public const float DefaultDepthAndAoLimitMs = 3.5f;
        public const float DefaultCmaa2LimitMs = 2.0f;
        public const float DefaultEnvProbeLimitMs = 2.5f;
        public const float DefaultShadowSscsLimitMs = 2.5f;
        public const float DefaultTaauRcasLimitMs = 2.5f;
        public const float DefaultSsgiLimitMs = 1.5f;
        public const float DefaultSsrLimitMs = 1.8f;
        public const float DefaultTiledSpotlightsLimitMs = 1.2f;

        readonly object _lock = new object();
        double _overLimitSince = -1.0;
        double _lastSampleSec = double.NegativeInfinity;
        volatile bool _isTripped;

        public float LastMs { get; private set; }
        public float AverageMs { get; private set; }
        public float PeakMs { get; private set; }
        public long Samples { get; private set; }
        public bool IsTripped { get { return _isTripped; } }
        public string TripReason { get; private set; }
        public double LastSampleSec { get { lock (_lock) { return _lastSampleSec; } } }

        public static float DefaultLimitFor(EnginePassId id)
        {
            switch (id)
            {
                case EnginePassId.DepthAndAo: return DefaultDepthAndAoLimitMs;
                case EnginePassId.Cmaa2: return DefaultCmaa2LimitMs;
                case EnginePassId.EnvProbe: return DefaultEnvProbeLimitMs;
                case EnginePassId.ShadowSscs: return DefaultShadowSscsLimitMs;
                case EnginePassId.TaauRcas: return DefaultTaauRcasLimitMs;
                case EnginePassId.Ssgi: return DefaultSsgiLimitMs;
                case EnginePassId.Ssr: return DefaultSsrLimitMs;
                case EnginePassId.TiledSpotlights: return DefaultTiledSpotlightsLimitMs;
                default: return 3.0f;
            }
        }

        public float GetDecayedAverageMs(double nowSec, double idleTimeoutSec = DefaultIdleDecaySeconds)
        {
            if (double.IsNaN(nowSec) || double.IsInfinity(nowSec))
                return 0f;
            lock (_lock)
            {
                if (Samples <= 0 || double.IsNegativeInfinity(_lastSampleSec))
                    return 0f;
                if (nowSec - _lastSampleSec > idleTimeoutSec)
                    return 0f;
                return AverageMs;
            }
        }

        public bool RecordAndCheckCutoff(float gpuMs, double nowSec, float limitMs, double sustainSec = DefaultSustainSeconds, double maxGapSec = 0.0)
        {
            if (float.IsNaN(gpuMs) || float.IsInfinity(gpuMs) || gpuMs < 0f)
                return _isTripped;
            if (double.IsNaN(nowSec) || double.IsInfinity(nowSec))
                return _isTripped;

            lock (_lock)
            {
                if (maxGapSec > 0.0 && !double.IsNegativeInfinity(_lastSampleSec) && (nowSec < _lastSampleSec || nowSec - _lastSampleSec > maxGapSec))
                    _overLimitSince = -1.0;

                _lastSampleSec = nowSec;
                LastMs = gpuMs;
                Samples++;
                AverageMs = Samples == 1 ? gpuMs : (AverageMs * 0.90f + gpuMs * 0.10f);
                if (gpuMs > PeakMs) PeakMs = gpuMs;

                if (_isTripped)
                    return true;

                if (limitMs > 0f && gpuMs > limitMs)
                {
                    if (_overLimitSince < 0.0 || nowSec < _overLimitSince)
                        _overLimitSince = nowSec;

                    if (nowSec - _overLimitSince >= sustainSec)
                    {
                        _isTripped = true;
                        TripReason = string.Format(
                            CultureInfo.InvariantCulture,
                            "GPU {0:0.00}ms (avg {1:0.00}ms) exceeded {2:0.0}ms for {3:0.0}s",
                            gpuMs, AverageMs, limitMs, sustainSec);
                    }
                }
                else
                {
                    _overLimitSince = -1.0;
                }

                return _isTripped;
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _overLimitSince = -1.0;
                _lastSampleSec = double.NegativeInfinity;
                LastMs = 0f;
                AverageMs = 0f;
                PeakMs = 0f;
                Samples = 0;
                _isTripped = false;
                TripReason = null;
            }
        }
    }
}
