using System;
using System.Globalization;

namespace Revale.RenderEngine
{
    /// <summary>One scheduled Leonid storm day.</summary>
    public struct LeonidDateEntry
    {
        public DateTime Date;
        public int DurationSeconds;   // 180..300
        public float RadiantSeed;     // [0, 2*PI) radiant azimuth in radians
        public string Label;
    }

    public struct LeonidStatusSnapshot
    {
        public bool Active;
        public bool IsManual;
        public double RemainingSeconds;
        public double TotalDurationSeconds;
        public float Intensity;
        public float RadiantSeed;
    }

    /// <summary>
    /// Pure deterministic Leonid meteor-storm schedule (4 days per year), intensity envelope and net wire format.
    /// No SE / SharpDX dependencies.
    /// </summary>
    public static class LeonidScheduleCore
    {
        public const int MinDurationSeconds = 180;
        public const int MaxDurationSeconds = 300;
        public const float RampInSeconds = 12.0f;
        public const float RampOutSeconds = 18.0f;
        public const float ManualStopFadeSeconds = 4.0f;
        public const float ClearNightDwellSeconds = 10.0f;
        public const ushort NetChannelId = 49231;
        public const int NetPacketLength = 13;
        public const int MinSpacingDays = 30;

        const double TwoPi = 6.28318530717958647692;
        const uint YearSalt = 0x4C454F4Eu;

        sealed class YearCache
        {
            public readonly int Year;
            public readonly LeonidDateEntry[] Entries;

            public YearCache(int year, LeonidDateEntry[] entries)
            {
                Year = year;
                Entries = entries;
            }
        }

        static volatile YearCache _cache;

        static uint Hash(uint x)
        {
            unchecked
            {
                x ^= x >> 16; x *= 0x7FEB352Du; x ^= x >> 15; x *= 0x846CA68Bu; x ^= x >> 16;
                return x;
            }
        }

        static float WrapRadians(double v)
        {
            double w = v - Math.Floor(v / TwoPi) * TwoPi;
            float f = (float)w;
            if (!(f >= 0.0f) || f >= (float)TwoPi) f = 0.0f;
            return f;
        }

        static LeonidDateEntry MakeEntry(DateTime date, string label, uint salt)
        {
            uint hd = Hash(unchecked(salt * 2654435761u + 0x9E3779B9u));
            uint hs = Hash(unchecked(hd + 0x85EBCA6Bu));
            LeonidDateEntry e;
            e.Date = date.Date;
            e.DurationSeconds = MinDurationSeconds + (int)(hd % (uint)(MaxDurationSeconds - MinDurationSeconds + 1));
            e.RadiantSeed = WrapRadians((hs / 4294967296.0) * TwoPi);
            e.Label = label;
            return e;
        }

        static bool IsExcludedRandomDay(DateTime d)
        {
            if (d.Month == 4 && d.Day == 1) return true;
            if (d.Month == 12 && d.Day >= 24 && d.Day <= 26) return true;
            return false;
        }

        static LeonidDateEntry[] BuildYear(int year)
        {
            DateTime apr1 = new DateTime(year, 4, 1);
            DateTime xmas = new DateTime(year, 12, 25);
            int daysInYear = DateTime.IsLeapYear(year) ? 366 : 365;
            int[] chosen = new int[4];
            int count = 0;
            chosen[count++] = apr1.DayOfYear;
            chosen[count++] = xmas.DayOfYear;

            uint state = unchecked((uint)year ^ YearSalt);
            DateTime[] randoms = new DateTime[2];
            int found = 0;
            for (int attempt = 0; attempt < 8192 && found < 2; attempt++)
            {
                state = Hash(unchecked(state + 0x9E3779B9u));
                int doy = 1 + (int)(state % (uint)daysInYear);
                if (!TryAcceptDay(year, daysInYear, doy, chosen, count)) continue;
                chosen[count++] = doy;
                randoms[found++] = new DateTime(year, 1, 1).AddDays(doy - 1);
            }
            // Deterministic exhaustive fallback (unreachable in practice: ~300 admissible days remain).
            for (int doy = 1; doy <= daysInYear && found < 2; doy++)
            {
                if (!TryAcceptDay(year, daysInYear, doy, chosen, count)) continue;
                chosen[count++] = doy;
                randoms[found++] = new DateTime(year, 1, 1).AddDays(doy - 1);
            }

            LeonidDateEntry[] list = new LeonidDateEntry[4];
            list[0] = MakeEntry(apr1, "April 1", unchecked((uint)year * 4u + 0u));
            list[1] = MakeEntry(xmas, "Christmas", unchecked((uint)year * 4u + 1u));
            list[2] = MakeEntry(randoms[0], "Random #1", unchecked((uint)year * 4u + 2u));
            list[3] = MakeEntry(randoms[1], "Random #2", unchecked((uint)year * 4u + 3u));
            Array.Sort(list, CompareByDate.Instance);
            // Labels "Random #1/#2" follow chronological order of the two random picks.
            int r = 1;
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i].Label != null && list[i].Label.StartsWith("Random", StringComparison.Ordinal))
                    list[i].Label = "Random #" + (r++).ToString(CultureInfo.InvariantCulture);
            }
            return list;
        }

        static bool TryAcceptDay(int year, int daysInYear, int doy, int[] chosen, int count)
        {
            DateTime d = new DateTime(year, 1, 1).AddDays(doy - 1);
            if (IsExcludedRandomDay(d)) return false;
            for (int i = 0; i < count; i++)
            {
                int diff = Math.Abs(chosen[i] - doy);
                if (Math.Min(diff, daysInYear - diff) < MinSpacingDays) return false;
            }
            return true;
        }

        sealed class CompareByDate : System.Collections.Generic.IComparer<LeonidDateEntry>
        {
            public static readonly CompareByDate Instance = new CompareByDate();
            public int Compare(LeonidDateEntry a, LeonidDateEntry b) { return a.Date.CompareTo(b.Date); }
        }

        static LeonidDateEntry[] GetCachedYear(int year)
        {
            YearCache c = _cache;
            if (c != null && c.Year == year) return c.Entries;
            c = new YearCache(year, BuildYear(year));
            _cache = c;
            return c.Entries;
        }

        /// <summary>Exactly 4 sorted distinct dates: April 1, Dec 25 and two seeded random days (>= 30 days apart).</summary>
        public static LeonidDateEntry[] GetScheduledDatesForYear(int year)
        {
            if (year < 1 || year > 9998) year = Math.Max(1, Math.Min(9998, year));
            return (LeonidDateEntry[])GetCachedYear(year).Clone();
        }

        /// <summary>Allocation-free after the per-year cache is warm.</summary>
        public static bool TryGetScheduledEvent(DateTime localDate, out LeonidDateEntry entry)
        {
            int year = localDate.Year;
            if (year < 1 || year > 9998) { entry = default(LeonidDateEntry); return false; }
            LeonidDateEntry[] list = GetCachedYear(year);
            DateTime d = localDate.Date;
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i].Date == d) { entry = list[i]; return true; }
            }
            entry = default(LeonidDateEntry);
            return false;
        }

        public static string FormatDateKey(DateTime date)
        {
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        static float SmoothStep01(double t)
        {
            if (t <= 0.0) return 0.0f;
            if (t >= 1.0) return 1.0f;
            return (float)(t * t * (3.0 - 2.0 * t));
        }

        public static float ComputeIntensityEnvelope(double elapsedSeconds, double totalDurationSeconds)
        {
            if (double.IsNaN(elapsedSeconds) || double.IsNaN(totalDurationSeconds)) return 0.0f;
            if (elapsedSeconds < 0.0 || elapsedSeconds > totalDurationSeconds) return 0.0f;
            float fin = SmoothStep01(elapsedSeconds / RampInSeconds);
            float fout = SmoothStep01((totalDurationSeconds - elapsedSeconds) / RampOutSeconds);
            return Math.Min(fin, fout);
        }

        internal static float ClampDuration(float seconds)
        {
            if (float.IsNaN(seconds) || float.IsInfinity(seconds)) return (MinDurationSeconds + MaxDurationSeconds) * 0.5f;
            return Math.Max((float)MinDurationSeconds, Math.Min((float)MaxDurationSeconds, seconds));
        }

        internal static float WrapSeed(float seed)
        {
            if (float.IsNaN(seed) || float.IsInfinity(seed)) return 0.0f;
            return WrapRadians(seed);
        }

        public static byte[] EncodeNetPacket(bool start, float durationSeconds, float seed)
        {
            byte[] p = new byte[NetPacketLength];
            p[0] = (byte)'R'; p[1] = (byte)'L'; p[2] = (byte)'E'; p[3] = (byte)'O';
            p[4] = (byte)(start ? 1 : 0);
            Buffer.BlockCopy(BitConverter.GetBytes(durationSeconds), 0, p, 5, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(seed), 0, p, 9, 4);
            return p;
        }

        public static bool TryDecodeNetPacket(byte[] data, out bool start, out float durationSeconds, out float seed)
        {
            start = false; durationSeconds = 0.0f; seed = 0.0f;
            if (data == null || data.Length != NetPacketLength) return false;
            if (data[0] != (byte)'R' || data[1] != (byte)'L' || data[2] != (byte)'E' || data[3] != (byte)'O') return false;
            if (data[4] > 1) return false;
            float dur = BitConverter.ToSingle(data, 5);
            float sd = BitConverter.ToSingle(data, 9);
            if (float.IsNaN(dur) || float.IsInfinity(dur) || float.IsNaN(sd) || float.IsInfinity(sd)) return false;
            start = data[4] == 1;
            durationSeconds = ClampDuration(dur);
            seed = WrapSeed(sd);
            return true;
        }
    }

    /// <summary>
    /// Leonid storm state machine driven from the render thread (SampleForRender) and the main/network thread (StartManual/Stop/GetSnapshot).
    /// Thread-safe via a private lock; no allocations per sample once the year schedule is cached.
    /// </summary>
    public sealed class LeonidEventController
    {
        readonly object _lock = new object();
        bool _active;
        bool _manual;
        bool _stopping;
        DateTime _startUtc;
        DateTime _stopUtc;
        float _stopInitialIntensity;
        double _durationSec;
        float _radiantSeed;
        double _dwellSec;
        DateTime _lastSampleUtc;
        bool _haveLastSample;
        DateTime _keyDate;
        string _keyStr;
        string _lastTriggeredKey;

        string KeyFor(DateTime localDate)
        {
            DateTime d = localDate.Date;
            if (_keyStr == null || _keyDate != d)
            {
                _keyStr = LeonidScheduleCore.FormatDateKey(d);
                _keyDate = d;
            }
            return _keyStr;
        }

        float CurrentIntensity(DateTime utcNow, out bool finished)
        {
            finished = false;
            double elapsed = (utcNow - _startUtc).TotalSeconds;
            if (_stopping)
            {
                double f = (utcNow - _stopUtc).TotalSeconds / LeonidScheduleCore.ManualStopFadeSeconds;
                if (f >= 1.0) { finished = true; return 0.0f; }
                if (f < 0.0) f = 0.0;
                return _stopInitialIntensity * (float)(1.0 - f);
            }
            if (elapsed >= _durationSec) { finished = true; return 0.0f; }
            return LeonidScheduleCore.ComputeIntensityEnvelope(elapsed, _durationSec);
        }

        void Clear()
        {
            _active = false;
            _manual = false;
            _stopping = false;
        }

        public void SampleForRender(DateTime utcNow, DateTime localDate, bool clearAtmoNight, string lastAutoDateKey,
            out float intensity, out float radiantSeed, out bool autoTriggered, out string triggeredDateKey, out int triggeredDurationSec)
        {
            autoTriggered = false;
            triggeredDateKey = null;
            triggeredDurationSec = 0;
            lock (_lock)
            {
                double dt = 0.0;
                if (_haveLastSample)
                    dt = Math.Max(0.0, Math.Min(1.0, (utcNow - _lastSampleUtc).TotalSeconds));
                _lastSampleUtc = utcNow;
                _haveLastSample = true;

                if (_active)
                {
                    bool finished;
                    float v = CurrentIntensity(utcNow, out finished);
                    if (finished)
                    {
                        Clear();
                        intensity = 0.0f;
                        radiantSeed = _radiantSeed;
                        return;
                    }
                    intensity = v;
                    radiantSeed = _radiantSeed;
                    return;
                }

                if (!clearAtmoNight)
                {
                    _dwellSec = 0.0;
                }
                else
                {
                    LeonidDateEntry entry;
                    if (LeonidScheduleCore.TryGetScheduledEvent(localDate, out entry))
                    {
                        string key = KeyFor(localDate);
                        if (!string.Equals(lastAutoDateKey, key, StringComparison.Ordinal)
                            && !string.Equals(_lastTriggeredKey, key, StringComparison.Ordinal))
                        {
                            _dwellSec += dt;
                            if (_dwellSec >= LeonidScheduleCore.ClearNightDwellSeconds)
                            {
                                _active = true;
                                _manual = false;
                                _stopping = false;
                                _startUtc = utcNow;
                                _durationSec = entry.DurationSeconds;
                                _radiantSeed = entry.RadiantSeed;
                                _dwellSec = 0.0;
                                _lastTriggeredKey = key;
                                autoTriggered = true;
                                triggeredDateKey = key;
                                triggeredDurationSec = entry.DurationSeconds;
                            }
                        }
                    }
                }

                intensity = 0.0f;
                radiantSeed = _radiantSeed;
            }
        }

        public void StartManual(DateTime utcNow, float durationSeconds, float radiantSeed)
        {
            lock (_lock)
            {
                _active = true;
                _manual = true;
                _stopping = false;
                _startUtc = utcNow;
                _durationSec = LeonidScheduleCore.ClampDuration(durationSeconds);
                _radiantSeed = LeonidScheduleCore.WrapSeed(radiantSeed);
                _dwellSec = 0.0;
            }
        }

        public void Stop(DateTime utcNow)
        {
            lock (_lock)
            {
                if (!_active || _stopping) return;
                bool finished;
                float v = CurrentIntensity(utcNow, out finished);
                if (finished) { Clear(); return; }
                _stopping = true;
                _stopUtc = utcNow;
                _stopInitialIntensity = v;
            }
        }

        public LeonidStatusSnapshot GetSnapshot(DateTime utcNow)
        {
            lock (_lock)
            {
                LeonidStatusSnapshot s = default(LeonidStatusSnapshot);
                s.RadiantSeed = _radiantSeed;
                if (!_active) return s;
                bool finished;
                float v = CurrentIntensity(utcNow, out finished);
                if (finished) return s;
                s.Active = true;
                s.IsManual = _manual;
                s.TotalDurationSeconds = _durationSec;
                s.Intensity = v;
                double remaining = _stopping
                    ? LeonidScheduleCore.ManualStopFadeSeconds - (utcNow - _stopUtc).TotalSeconds
                    : _durationSec - (utcNow - _startUtc).TotalSeconds;
                s.RemainingSeconds = Math.Max(0.0, remaining);
                return s;
            }
        }

        public void ResetOnSessionUnload()
        {
            lock (_lock)
            {
                Clear();
                _dwellSec = 0.0;
                _haveLastSample = false;
            }
        }
    }
}
