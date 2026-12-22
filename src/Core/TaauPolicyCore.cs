using System;
using System.Threading;
using VRageMath;

namespace Revale.RenderEngine
{
    public struct TaauMetrics
    {
        public long FramesResolved;
        public long HistoryResets;
        public long MainSpriteNativeFixes;
        public long LodCoeffFixes;
        public int NativeWidth;
        public int NativeHeight;
        public int InternalWidth;
        public int InternalHeight;
        public float AppliedMipBias;
        public string LastFault;
    }

    public struct TaauCharacterFrame
    {
        public Vector4 CurCharBaseRadius;
        public Vector4 CurCharAxisHeight;
        public Vector4 PrevCharBaseRadius;
        public Vector4 PrevCharAxisHeight;
        public Vector4 CharMoveDelta;
    }

    /// <summary>
    /// Pure TAAU state machine (no DX11 / Render11 dependencies): Halton jitter sequencing, history-reset detection,
    /// camera delta, desired internal resolution / mip bias and telemetry.
    /// </summary>
    public sealed class TaauPolicyCore
    {
        public const double TeleportDistanceMeters = 50.0;
        public const float MaxRelativeProjScaleDelta = 0.15f;

        uint _frameIndex;
        bool _prevValid;
        Vector3D _prevCamPos;
        Matrix _prevProj;
        Matrix _prevViewProjAt0Unjit;
        int _lastNativeW;
        int _lastNativeH;
        int _lastInternalW;
        int _lastInternalH;
        int _forceReset;
        long _characterId;
        long _pendingCharacterId;
        bool _characterValid;
        bool _pendingCharacterValid;
        Vector3D _characterCenter;
        Vector3D _pendingCharacterCenter;
        Vector3 _characterUp;
        Vector3 _pendingCharacterUp;
        float _characterRadius;
        float _characterSegment;
        float _pendingCharacterRadius;
        float _pendingCharacterSegment;

        public static bool CharacterMaskEnabled(bool live, bool firstPerson, bool cockpit, bool characterCamera)
        {
            return live && !firstPerson && !cockpit && characterCamera;
        }

        // Render thread only. Pending state is committed only with the history that used it.
        public TaauCharacterFrame PrepareCharacter(long id, bool enabled, Vector3D center, Vector3 up,
            float halfHeight, float radius, Vector3D camera, bool reset)
        {
            var result = new TaauCharacterFrame();
            double upLength = up.LengthSquared();
            enabled = enabled && id != 0 && radius > 0 && radius <= 2 && halfHeight > 0 && halfHeight <= 3
                && upLength > 0.5 && upLength < 1.5 && !double.IsNaN(center.LengthSquared())
                && !double.IsInfinity(center.LengthSquared());
            _pendingCharacterValid = enabled;
            if (_characterValid && _prevValid && !reset)
            {
                // Keep the previous mask for one departure frame, including 3P -> 1P.
                result.PrevCharBaseRadius = new Vector4((Vector3)(_characterCenter - _prevCamPos)
                    - _characterUp * (_characterSegment * 0.5f), _characterRadius);
                result.PrevCharAxisHeight = new Vector4(_characterUp, _characterSegment);
            }
            if (!enabled) return result;
            up.Normalize();
            float segment = Math.Max(0, 2 * (halfHeight - radius));
            Vector3D delta = center - _characterCenter;
            bool previous = _characterValid && _prevValid && !reset && id == _characterId
                && delta.LengthSquared() <= TeleportDistanceMeters * TeleportDistanceMeters;
            result.CurCharBaseRadius = new Vector4((Vector3)(center - camera) - up * (segment * 0.5f), radius);
            result.CurCharAxisHeight = new Vector4(up, segment);
            if (previous)
            {
                result.CharMoveDelta = new Vector4((Vector3)delta, 1);
            }
            _pendingCharacterId = id;
            _pendingCharacterCenter = center;
            _pendingCharacterUp = up;
            _pendingCharacterRadius = radius;
            _pendingCharacterSegment = segment;
            return result;
        }

        long _framesResolved;
        long _historyResets;
        long _mainSpriteNativeFixes;
        long _lodCoeffFixes;
        volatile int _metricNativeW;
        volatile int _metricNativeH;
        volatile int _metricInternalW;
        volatile int _metricInternalH;
        volatile float _appliedMipBias;

        public Matrix PrevViewProjAt0Unjit { get { return _prevViewProjAt0Unjit; } }

        public bool TryGetPreviousCamera(out Vector3D previous)
        {
            previous = _prevCamPos;
            return _prevValid;
        }

        public static bool ShouldResetHistory(Vector3D currCamPos, Vector3D prevCamPos, Matrix currProj, Matrix prevProj, bool prevValid, bool forceReset)
        {
            if (!prevValid || forceReset)
                return true;
            double deltaLen = (currCamPos - prevCamPos).Length();
            if (!(deltaLen <= TeleportDistanceMeters))
                return true;
            float d11 = Math.Abs(currProj.M11 - prevProj.M11) / Math.Max(Math.Abs(prevProj.M11), 1e-6f);
            float d22 = Math.Abs(currProj.M22 - prevProj.M22) / Math.Max(Math.Abs(prevProj.M22), 1e-6f);
            float relativeProjScaleDelta = Math.Max(d11, d22);
            return !(relativeProjScaleDelta <= MaxRelativeProjScaleDelta);
        }

        public static void ComputeDesiredResolution(int nativeW, int nativeH, int scalePct, out int internalW, out int internalH)
        {
            Vector2I r = RenderEngineMath.ComputeInternalResolution(nativeW, nativeH, scalePct);
            internalW = r.X;
            internalH = r.Y;
        }

        public static float ComputeDesiredMipBias(int scalePct)
        {
            return RenderEngineMath.ComputeTaauMipLodBias(scalePct);
        }

        public static float ComputeNativeLodCoefficient(float currentCoeff, int internalH, int nativeH)
        {
            if (float.IsNaN(currentCoeff) || float.IsInfinity(currentCoeff) || currentCoeff <= 0f ||
                internalH <= 0 || nativeH <= 0 || internalH == nativeH)
                return currentCoeff;
            return currentCoeff * ((float)internalH / (float)nativeH);
        }

        /// <summary>Thread-safe: next PrepareFrame reports a history reset.</summary>
        public void RequestHistoryReset()
        {
            Interlocked.Exchange(ref _forceReset, 1);
        }

        public void InvalidateHistory()
        {
            _prevValid = false;
            _characterValid = false;
            _pendingCharacterValid = false;
        }

        /// <summary>Advances the Halton sequence and decides whether history must be discarded.</summary>
        public bool PrepareFrame(Vector3D camPos, Matrix unjitProj, int scalePct, int nativeW, int nativeH, int internalW, int internalH,
            out Vector2 jitterPx, out Vector3 cameraDelta)
        {
            bool force = Interlocked.Exchange(ref _forceReset, 0) != 0;
            if (nativeW != _lastNativeW || nativeH != _lastNativeH || internalW != _lastInternalW || internalH != _lastInternalH)
                force = true;
            _lastNativeW = nativeW;
            _lastNativeH = nativeH;
            _lastInternalW = internalW;
            _lastInternalH = internalH;
            _metricNativeW = nativeW;
            _metricNativeH = nativeH;
            _metricInternalW = internalW;
            _metricInternalH = internalH;

            bool reset = ShouldResetHistory(camPos, _prevCamPos, unjitProj, _prevProj, _prevValid, force);
            if (reset)
                Interlocked.Increment(ref _historyResets);

            jitterPx = RenderEngineMath.ComputeHalton23JitterPixels(_frameIndex, scalePct);
            unchecked { _frameIndex++; }

            if (_prevValid && !reset)
            {
                Vector3D d = camPos - _prevCamPos;
                cameraDelta = new Vector3((float)d.X, (float)d.Y, (float)d.Z);
            }
            else
            {
                cameraDelta = Vector3.Zero;
            }
            return reset;
        }

        public void CommitFrame(Vector3D camPos, Matrix unjitProj, Matrix unjitViewProjAt0)
        {
            _prevCamPos = camPos;
            _prevProj = unjitProj;
            _prevViewProjAt0Unjit = unjitViewProjAt0;
            _characterValid = _pendingCharacterValid;
            _characterId = _pendingCharacterId;
            _characterCenter = _pendingCharacterCenter;
            _characterUp = _pendingCharacterUp;
            _characterRadius = _pendingCharacterRadius;
            _characterSegment = _pendingCharacterSegment;
            _pendingCharacterValid = false;
            _prevValid = true;
            Interlocked.Increment(ref _framesResolved);
        }

        public void NoteMainSpriteNativeFix()
        {
            Interlocked.Increment(ref _mainSpriteNativeFixes);
        }

        public void NoteLodCoeffFix()
        {
            Interlocked.Increment(ref _lodCoeffFixes);
        }

        public void NoteAppliedMipBias(float bias)
        {
            _appliedMipBias = bias;
        }

        public void ResetCounters()
        {
            Interlocked.Exchange(ref _framesResolved, 0);
            Interlocked.Exchange(ref _historyResets, 0);
            Interlocked.Exchange(ref _mainSpriteNativeFixes, 0);
            Interlocked.Exchange(ref _lodCoeffFixes, 0);
        }

        public TaauMetrics GetMetrics(string lastFault)
        {
            return new TaauMetrics
            {
                FramesResolved = Interlocked.Read(ref _framesResolved),
                HistoryResets = Interlocked.Read(ref _historyResets),
                MainSpriteNativeFixes = Interlocked.Read(ref _mainSpriteNativeFixes),
                LodCoeffFixes = Interlocked.Read(ref _lodCoeffFixes),
                NativeWidth = _metricNativeW,
                NativeHeight = _metricNativeH,
                InternalWidth = _metricInternalW,
                InternalHeight = _metricInternalH,
                AppliedMipBias = _appliedMipBias,
                LastFault = lastFault,
            };
        }
    }
}
