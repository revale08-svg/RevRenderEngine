using System.Threading;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Fixed-capacity previous/current world-space transform table. Construct once; Reset never allocates or grows.
    /// Positions are true world Vector3D. Camera-relative GPU records are packed only in CopyMoving.
    /// </summary>
    public sealed class ActorHistoryTracker
    {
        public const int MaxSlots = 256;
        public const int MaxUpload = 64;
        public const int KindObject = 1;
        public const int KindBone = 2;
        public const int KindTool = 3;
        const int HashCap = 512;
        const int HashMask = HashCap - 1;

        public struct Slot
        {
            public long Key;
            public int Kind;
            public Vector3D PrevWorld;
            public Vector3D CurrWorld;
            public float Radius;
            public int Generation;
            public int SampleGen;
            public bool HasHistory;
            public bool Retain;
        }

        readonly Slot[] _slots;
        readonly int[] _hash;
        readonly object _gate = new object();
        int _count;
        int _writeGen;
        int _arrayReplacements;

        public ActorHistoryTracker()
        {
            _slots = new Slot[MaxSlots];
            _hash = new int[HashCap];
            _arrayReplacements = 0;
        }

        public int Count
        {
            get
            {
                bool owned = Monitor.IsEntered(_gate);
                if (!owned) Monitor.Enter(_gate);
                try { return _count; }
                finally { if (!owned) Monitor.Exit(_gate); }
            }
        }
        public int Capacity { get { return _slots.Length; } }
        public int ArrayReplacements { get { return _arrayReplacements; } }
        public int WriteGeneration
        {
            get
            {
                bool owned = Monitor.IsEntered(_gate);
                if (!owned) Monitor.Enter(_gate);
                try { return _writeGen; }
                finally { if (!owned) Monitor.Exit(_gate); }
            }
        }

        public static long MakeKey(int kind, long id, int boneIndex)
        {
            long low = id & 0xFFFFFFFFFFFFL;
            return ((long)kind << 60) | (((long)boneIndex & 0xFFF) << 48) | low;
        }

        /// <summary>Hold the table lock across a whole Main-view sample. Nested public calls on this thread do not re-lock.</summary>
        public void EnterBatch()
        {
            Monitor.Enter(_gate);
        }

        public void LeaveBatch()
        {
            Monitor.Exit(_gate);
        }

        public void BeginFrame()
        {
            bool owned = Monitor.IsEntered(_gate);
            if (!owned) Monitor.Enter(_gate);
            try { _writeGen++; }
            finally { if (!owned) Monitor.Exit(_gate); }
        }

        public bool RecordWorld(long key, int kind, Vector3D world, float radius, int sampleGen, bool retain)
        {
            if (radius < 0.05f) radius = 0.05f;
            if (radius > 64f) radius = 64f;
            bool owned = Monitor.IsEntered(_gate);
            if (!owned) Monitor.Enter(_gate);
            try { return RecordCore(key, kind, world, radius, sampleGen, retain); }
            finally { if (!owned) Monitor.Exit(_gate); }
        }

        public int EndFrame()
        {
            bool owned = Monitor.IsEntered(_gate);
            if (!owned) Monitor.Enter(_gate);
            try { return EndFrameCore(); }
            finally { if (!owned) Monitor.Exit(_gate); }
        }

        public void Reset()
        {
            bool owned = Monitor.IsEntered(_gate);
            if (!owned) Monitor.Enter(_gate);
            try
            {
                for (int i = 0; i < _count; i++)
                    _slots[i] = default(Slot);
                ClearHash();
                _count = 0;
                _writeGen = 0;
            }
            finally { if (!owned) Monitor.Exit(_gate); }
        }

        /// <summary>
        /// Uploads actors whose world displacement is at least minDelta.
        /// GPU centers are camera-relative to the TAAU current and previous cameras, not to the sample-time camera.
        /// </summary>
        public int CopyMoving(ActorGpuRecord[] dst, float minDelta, Vector3D currCam, Vector3D prevCam)
        {
            if (dst == null || dst.Length == 0) return 0;
            double minSq = (double)minDelta * minDelta;
            bool owned = Monitor.IsEntered(_gate);
            if (!owned) Monitor.Enter(_gate);
            try
            {
                int n = 0;
                int limit = dst.Length < MaxUpload ? dst.Length : MaxUpload;
                for (int pass = 0; pass < 2 && n < limit; pass++)
                {
                    for (int i = 0; i < _count && n < limit; i++)
                    {
                        Slot s = _slots[i];
                        if (s.Generation != _writeGen || !s.HasHistory) continue;
                        bool preferred = s.Kind == KindBone || s.Kind == KindTool;
                        if (pass == 0 && !preferred) continue;
                        if (pass == 1 && preferred) continue;
                        if (!(Vector3D.DistanceSquared(s.CurrWorld, s.PrevWorld) >= minSq)) continue;
                        Vector3 currRel = (Vector3)(s.CurrWorld - currCam);
                        Vector3 prevRel = (Vector3)(s.PrevWorld - prevCam);
                        dst[n].PrevX = prevRel.X;
                        dst[n].PrevY = prevRel.Y;
                        dst[n].PrevZ = prevRel.Z;
                        dst[n].Radius = s.Radius;
                        dst[n].CurrX = currRel.X;
                        dst[n].CurrY = currRel.Y;
                        dst[n].CurrZ = currRel.Z;
                        dst[n].Kind = s.Kind;
                        n++;
                    }
                }
                return n;
            }
            finally { if (!owned) Monitor.Exit(_gate); }
        }

        bool RecordCore(long key, int kind, Vector3D world, float radius, int sampleGen, bool retain)
        {
            int found = Find(key);
            if (found < 0)
            {
                if (_count >= MaxSlots) return false;
                found = _count++;
                _slots[found].Key = key;
                _slots[found].HasHistory = false;
                _slots[found].SampleGen = int.MinValue;
                InsertHash(found);
            }
            Slot s = _slots[found];
            bool newRenderFrame = s.Generation != _writeGen;
            if (newRenderFrame)
            {
                bool advance = !retain || s.SampleGen != sampleGen;
                if (advance)
                {
                    s.PrevWorld = s.HasHistory ? s.CurrWorld : world;
                    s.HasHistory = true;
                    s.CurrWorld = world;
                    s.SampleGen = sampleGen;
                }
                s.Generation = _writeGen;
            }
            else if (!retain || s.SampleGen != sampleGen)
            {
                s.CurrWorld = world;
                s.SampleGen = sampleGen;
            }
            s.Kind = kind;
            s.Radius = radius;
            s.Retain = retain;
            _slots[found] = s;
            return true;
        }

        int EndFrameCore()
        {
            int write = 0;
            for (int i = 0; i < _count; i++)
            {
                if (_slots[i].Generation != _writeGen) continue;
                _slots[write++] = _slots[i];
            }
            for (int i = write; i < _count; i++)
                _slots[i] = default(Slot);
            _count = write;
            RebuildHash();
            return _count;
        }

        int Find(long key)
        {
            int slot = Hash(key);
            for (int n = 0; n < HashCap; n++)
            {
                int idx = _hash[slot];
                if (idx == 0) return -1;
                if (_slots[idx - 1].Key == key) return idx - 1;
                slot = (slot + 1) & HashMask;
            }
            return -1;
        }

        void InsertHash(int slotIndex)
        {
            int slot = Hash(_slots[slotIndex].Key);
            for (int n = 0; n < HashCap; n++)
            {
                if (_hash[slot] == 0)
                {
                    _hash[slot] = slotIndex + 1;
                    return;
                }
                slot = (slot + 1) & HashMask;
            }
        }

        void RebuildHash()
        {
            ClearHash();
            for (int i = 0; i < _count; i++)
                InsertHash(i);
        }

        void ClearHash()
        {
            for (int i = 0; i < HashCap; i++)
                _hash[i] = 0;
        }

        static int Hash(long key)
        {
            unchecked
            {
                ulong z = (ulong)key;
                z ^= z >> 30;
                z *= 0xbf58476d1ce4e5b9UL;
                z ^= z >> 27;
                z *= 0x94d049bb133111ebUL;
                z ^= z >> 31;
                return (int)(z & (ulong)HashMask);
            }
        }

    }

    public struct ActorGpuRecord
    {
        public float PrevX, PrevY, PrevZ, Radius;
        public float CurrX, CurrY, CurrZ, Kind;
    }
}
