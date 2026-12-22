namespace Revale.RenderEngine
{
    public struct VoxelUploadTelemetry
    {
        public long TotalCellsUploaded;
        public long SlicedFrames;
        public double PeakSliceMs;
        public int MaxDeferredQueueDepth;
        public int LastFrameCells;
    }

    public static class VoxelUploadPolicyCore
    {
        public const float DefaultBudgetMs = 2.2f;
        public const float MinBudgetMs = 0.5f;
        public const float MaxBudgetMs = 16.0f;
        public const int DefaultMaxCellsPerFrame = 12;
        public const int MinMaxCellsPerFrame = 1;
        public const int MaxMaxCellsPerFrame = 64;

        public static bool ShouldContinueDequeue(bool enabled, bool inUpdateQueued, bool isUnloaded,
            bool hasLoadedListeners, bool isFadeTransitionMode, int clipmapCellsProcessed,
            int frameCellsProcessed, double frameElapsedMs, float budgetMs, int maxCellsPerFrame)
        {
            if (!enabled || !inUpdateQueued || isUnloaded || hasLoadedListeners || !isFadeTransitionMode)
                return true;
            // The shared frame ceiling is soft: every clipmap must make forward progress.
            if (clipmapCellsProcessed <= 0) return true;
            if (frameCellsProcessed >= maxCellsPerFrame || frameElapsedMs >= budgetMs) return false;
            return true;
        }
    }
}
