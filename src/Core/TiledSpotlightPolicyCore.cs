using System;
using VRageMath;

namespace Revale.RenderEngine
{
    /// <summary>
    /// One visible spotlight considered by Route 4C two-tier partitioning. CookiePtr is the reflector SRV
    /// native pointer (0 = analytic / missing cookie). CastShadowsWithLiveMap is true only when Keen
    /// (or RevaleWeather) currently has an allocated shadow map for this light.
    /// </summary>
    public struct TiledSpotlightKey
    {
        public int SourceIndex;
        public long CookiePtr;
        public bool CastShadowsWithLiveMap;
    }

    /// <summary>
    /// One Tier-1 reflector-SRV bucket. Indices are packed contiguously in the caller-provided tier1Indices array.
    /// </summary>
    public struct TiledSpotlightBucket
    {
        public long CookiePtr;
        public int Offset;
        public int Count;
    }

    /// <summary>
    /// Pure CPU policy for Route 4C two-tier tiled spotlights. Zero DX11 / Render11 types.
    /// Tier 1: unshadowed lights whose exact ReflectorTexture SRV bucket has Count &gt;= minPerBucket (capped at MaxTiledSpotlights).
    /// Tier 2: live-shadow maps + sparse cookie buckets stay on Keen's vanilla cone loop.
    /// </summary>
    public static class TiledSpotlightPolicyCore
    {
        public const int MaxTiledSpotlights = 128;
        public const int MaxSpotsPerTile = 32;
        public const int TileSize = 16;
        public const int DefaultMinPerBucket = 4;
        public const float ConeSphereCos45 = 0.70710678f;

        public static int ClampMinPerBucket(int minPerBucket)
        {
            if (minPerBucket < 2) return 2;
            if (minPerBucket > 32) return 32;
            return minPerBucket;
        }

        public static int TilesX(int screenWidth)
        {
            if (screenWidth <= 0) return 0;
            return (screenWidth + TileSize - 1) / TileSize;
        }

        public static int TilesY(int screenHeight)
        {
            if (screenHeight <= 0) return 0;
            return (screenHeight + TileSize - 1) / TileSize;
        }

        public static int TileIndexBufferUints(int tilesX, int tilesY)
        {
            int tilesNum = tilesX * tilesY;
            if (tilesNum <= 0) return 0;
            return tilesNum * (1 + MaxSpotsPerTile);
        }

        /// <summary>
        /// Tight bounding sphere of a finite cone (apex, unit dir, range, apertureCos). Encloses apex and the far rim.
        /// </summary>
        public static void ConeBoundingSphere(Vector3 apex, Vector3 dir, float range, float apertureCos, out Vector3 center, out float radius)
        {
            float c = apertureCos;
            if (c < ConeSphereCos45)
            {
                float s2 = Math.Max(0f, 1f - c * c);
                center = apex + dir * (range * c);
                radius = range * (float)Math.Sqrt(s2);
            }
            else
            {
                float inv = 1f / Math.Max(c * 2f, 1e-6f);
                float r = range * inv;
                center = apex + dir * r;
                radius = r;
            }
        }

        /// <summary>
        /// Zero-alloc partition. Caller owns every array. uniqueCookieScratch length &gt;= keyCount.
        /// Returns false if inputs are unusable (callers must fall through to vanilla).
        /// </summary>
        public static bool TryPartition(
            TiledSpotlightKey[] keys,
            int keyCount,
            int minPerBucket,
            int maxTier1,
            long[] uniqueCookieScratch,
            int[] uniqueCountScratch,
            int[] uniqueEligibleScratch,
            int[] tier1Indices,
            TiledSpotlightBucket[] buckets,
            int[] tier2Indices,
            out int bucketCount,
            out int totalTier1,
            out int tier2Count)
        {
            bucketCount = 0;
            totalTier1 = 0;
            tier2Count = 0;
            if (keys == null || uniqueCookieScratch == null || uniqueCountScratch == null || uniqueEligibleScratch == null
                || tier1Indices == null || buckets == null || tier2Indices == null)
                return false;
            if (keyCount < 0 || keyCount > keys.Length)
                return false;

            int minB = ClampMinPerBucket(minPerBucket);
            int cap = maxTier1 < 0 ? 0 : Math.Min(maxTier1, MaxTiledSpotlights);
            cap = Math.Min(cap, tier1Indices.Length);

            int unique = 0;
            for (int i = 0; i < keyCount; i++)
            {
                if (keys[i].CastShadowsWithLiveMap)
                    continue;
                long cookie = keys[i].CookiePtr;
                int found = -1;
                for (int u = 0; u < unique; u++)
                {
                    if (uniqueCookieScratch[u] == cookie)
                    {
                        found = u;
                        break;
                    }
                }
                if (found < 0)
                {
                    if (unique >= uniqueCookieScratch.Length || unique >= uniqueCountScratch.Length || unique >= uniqueEligibleScratch.Length)
                        return false;
                    uniqueCookieScratch[unique] = cookie;
                    uniqueCountScratch[unique] = 1;
                    uniqueEligibleScratch[unique] = 1;
                    unique++;
                }
                else
                {
                    uniqueCountScratch[found]++;
                    uniqueEligibleScratch[found]++;
                }
            }

            for (int u = 0; u < unique; u++)
            {
                if (uniqueCountScratch[u] < minB)
                    uniqueEligibleScratch[u] = 0;
            }

            int plannedT1 = 0;
            int bCount = 0;
            for (int u = 0; u < unique; u++)
            {
                if (uniqueEligibleScratch[u] == 0)
                    continue;
                int count = uniqueCountScratch[u];
                if (count > cap - plannedT1 || bCount >= buckets.Length)
                {
                    uniqueEligibleScratch[u] = 0;
                    continue;
                }
                buckets[bCount] = new TiledSpotlightBucket
                {
                    CookiePtr = uniqueCookieScratch[u],
                    Offset = plannedT1,
                    Count = 0,
                };
                uniqueCountScratch[u] = bCount;
                plannedT1 += count;
                bCount++;
            }

            int t2 = 0;
            for (int i = 0; i < keyCount; i++)
            {
                int src = keys[i].SourceIndex;
                if (keys[i].CastShadowsWithLiveMap)
                {
                    if (t2 >= tier2Indices.Length) return false;
                    tier2Indices[t2++] = src;
                    continue;
                }

                long cookie = keys[i].CookiePtr;
                int found = -1;
                for (int u = 0; u < unique; u++)
                {
                    if (uniqueCookieScratch[u] == cookie)
                    {
                        found = u;
                        break;
                    }
                }
                bool tier1 = found >= 0 && uniqueEligibleScratch[found] != 0;
                if (!tier1)
                {
                    if (t2 >= tier2Indices.Length) return false;
                    tier2Indices[t2++] = src;
                    continue;
                }

                int bi = uniqueCountScratch[found];
                TiledSpotlightBucket bucket = buckets[bi];
                int dst = bucket.Offset + bucket.Count;
                if (dst >= tier1Indices.Length) return false;
                tier1Indices[dst] = src;
                bucket.Count++;
                buckets[bi] = bucket;
            }

            bucketCount = bCount;
            totalTier1 = plannedT1;
            tier2Count = t2;
            return true;
        }
    }
}
