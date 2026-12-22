using System;
using System.Collections;
using System.Collections.Generic;
using VRageMath;

namespace Revale.RenderEngine
{
    public enum LcdPriorityTier : byte
    {
        ActiveCockpit = 0,
        LocalControlledGrid = 1,
        InFrustumNear = 2,
        Unknown = 3,
        OffScreenOrFar = 4,
    }

    /// <summary>Game-thread captured facts about one LCD offscreen texture.</summary>
    public struct LcdScreenMeta
    {
        public Vector3D WorldPosition;
        public bool IsCockpit;
        public bool IsLocalControlledGrid;
        public long UpdatedTick;
    }

    public struct LcdQueueMetrics
    {
        public long RenderPasses;
        public long ReorderedPasses;
        public long ItemsEvaluated;
        public long PromotedItems;
        public long StarvationBoosts;
        public int TrackedScreens;
        public int LastQueueDepth;
    }

    /// <summary>
    /// Total order over queued LCD renders. Effective rank:
    ///   0 hard-starved (oldest enqueue first) &lt; 1 ActiveCockpit &lt; 2 LocalControlledGrid
    ///   &lt; 3 soft-starved tier&gt;=2 &lt; 4 InFrustumNear &lt; 5 Unknown &lt; 6 OffScreenOrFar.
    /// Ties: nearer, older enqueue, lower original index (hard-starved: older, nearer, index).
    /// </summary>
    public struct LcdPriorityScore : IComparable<LcdPriorityScore>
    {
        public LcdPriorityTier Tier;
        /// <summary>True when an age boost changed the effective rank (soft for tier&gt;=2, or hard).</summary>
        public bool StarvationBoosted;
        public bool HardStarved;
        public double DistanceSq;
        public long EnqueueFrame;
        public int OriginalIndex;

        public int Rank
        {
            get
            {
                if (HardStarved) return 0;
                if (StarvationBoosted) return 3;
                return Tier <= LcdPriorityTier.LocalControlledGrid ? (int)Tier + 1 : (int)Tier + 2;
            }
        }

        public int CompareTo(LcdPriorityScore o)
        {
            int c = Rank.CompareTo(o.Rank);
            if (c != 0) return c;
            if (HardStarved)
            {
                c = EnqueueFrame.CompareTo(o.EnqueueFrame);
                if (c != 0) return c;
                c = DistanceSq.CompareTo(o.DistanceSq);
                if (c != 0) return c;
                return OriginalIndex.CompareTo(o.OriginalIndex);
            }
            c = ((int)Tier).CompareTo((int)o.Tier);
            if (c != 0) return c;
            c = DistanceSq.CompareTo(o.DistanceSq);
            if (c != 0) return c;
            c = EnqueueFrame.CompareTo(o.EnqueueFrame);
            if (c != 0) return c;
            return OriginalIndex.CompareTo(o.OriginalIndex);
        }
    }

    public static class OffscreenLcdPriorityCore
    {
        public const int SoftStarvationFrames = 12;
        public const int HardStarvationFrames = 24;
        /// <summary>In-frustum LCDs beyond this squared distance (150 m) rank as OffScreenOrFar.</summary>
        public const double NearDistanceSq = 150.0 * 150.0;

        sealed class OrderComparer : IComparer<int>
        {
            public LcdPriorityScore[] Scores;
            public int Compare(int a, int b) { return Scores[a].CompareTo(Scores[b]); }
        }

        [ThreadStatic] static OrderComparer _comparer;

        public static LcdPriorityScore EvaluateScore(
            bool hasMeta, in LcdScreenMeta meta, Vector3D cameraPos, bool inFrustum,
            long currentFrame, long enqueueFrame, int originalIndex, out bool starvationBoosted)
        {
            LcdPriorityTier tier;
            double distSq = double.MaxValue;
            if (!hasMeta)
            {
                tier = LcdPriorityTier.Unknown;
            }
            else
            {
                distSq = Vector3D.DistanceSquared(meta.WorldPosition, cameraPos);
                if (meta.IsCockpit) tier = LcdPriorityTier.ActiveCockpit;
                else if (meta.IsLocalControlledGrid) tier = LcdPriorityTier.LocalControlledGrid;
                else if (inFrustum && distSq <= NearDistanceSq) tier = LcdPriorityTier.InFrustumNear;
                else tier = LcdPriorityTier.OffScreenOrFar;
            }

            long age = currentFrame - enqueueFrame;
            bool hard = age >= HardStarvationFrames;
            bool soft = !hard && age >= SoftStarvationFrames && tier >= LcdPriorityTier.InFrustumNear;
            starvationBoosted = hard || soft;

            return new LcdPriorityScore
            {
                Tier = tier,
                StarvationBoosted = starvationBoosted,
                HardStarved = hard,
                DistanceSq = distSq,
                EnqueueFrame = enqueueFrame,
                OriginalIndex = originalIndex,
            };
        }

        /// <summary>
        /// Fills order[0..count) with the sorted permutation of scores[0..count). Returns true if it differs from identity.
        /// </summary>
        public static bool ComputeOrder(LcdPriorityScore[] scores, int[] order, int count)
        {
            for (int i = 0; i < count; i++) order[i] = i;
            if (count < 2) return false;

            OrderComparer cmp = _comparer;
            if (cmp == null) cmp = _comparer = new OrderComparer();
            cmp.Scores = scores;
            try { Array.Sort(order, 0, count, cmp); }
            finally { cmp.Scores = null; }

            for (int i = 0; i < count; i++)
                if (order[i] != i) return true;
            return false;
        }

        static int CountPromoted(int[] order, int count, int budgetSlots)
        {
            int window = Math.Min(budgetSlots, count);
            int promoted = 0;
            for (int i = 0; i < window; i++)
                if (order[i] >= window) promoted++;
            return promoted;
        }

        /// <summary>
        /// In-place reorder of list[0..count) by scores (indexed by original position). snapshot must hold count items.
        /// Elements are only permuted, never dropped. Returns true if order changed.
        /// promoted = items moved from outside into the first budgetSlots positions.
        /// </summary>
        public static bool SortByScore<T>(IList<T> list, LcdPriorityScore[] scores, int[] order, T[] snapshot, int count, int budgetSlots, out int promoted)
        {
            promoted = 0;
            if (list == null || count < 2 || list.Count < count) return false;
            if (!ComputeOrder(scores, order, count)) return false;

            for (int i = 0; i < count; i++) snapshot[i] = list[i];
            for (int i = 0; i < count; i++) list[i] = snapshot[order[i]];
            Array.Clear(snapshot, 0, count);
            promoted = CountPromoted(order, count, budgetSlots);
            return true;
        }

        /// <summary>Non-generic variant for runtime-private element types (List&lt;T&gt; implements IList).</summary>
        public static bool SortByScore(IList list, LcdPriorityScore[] scores, int[] order, object[] snapshot, int count, int budgetSlots, out int promoted)
        {
            promoted = 0;
            if (list == null || count < 2 || list.Count < count) return false;
            if (!ComputeOrder(scores, order, count)) return false;

            for (int i = 0; i < count; i++) snapshot[i] = list[i];
            for (int i = 0; i < count; i++) list[i] = snapshot[order[i]];
            Array.Clear(snapshot, 0, count);
            promoted = CountPromoted(order, count, budgetSlots);
            return true;
        }
    }
}
