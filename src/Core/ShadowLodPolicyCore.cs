using System;
using System.Globalization;
using System.Text;
using VRageRender;

namespace Revale.RenderEngine
{
    public struct ShadowLodMetrics
    {
        public bool Applied;
        public long ApplyCount;
        public int LastShadowQuality;
        public string ActiveShiftsSummary;
        public string LastFault;
    }

    /// <summary>
    /// Pure policy for graduated off-frustum shadow-caster LOD. Vanilla 1.211 derives every
    /// CascadeDepths[c].LodShift from ModelQuality (MyVideoSettingsManager); on HIGH/EXTREME shadows we
    /// cap the shift at 0/0/1/2/2/2 but never below LodShiftVisible and never above the vanilla value.
    /// </summary>
    public static class ShadowLodPolicyCore
    {
        public const int CascadeSlotCount = 8;
        public const int PrimaryCascadeCount = 6;

        static readonly int[] TargetGraduatedShifts = new[] { 0, 0, 1, 2, 2, 2, 2, 2 };

        // MyShadowsQuality.DISABLED == 3, so a ">= HIGH" test would be wrong.
        public static bool IsHighOrExtremeShadowQuality(MyShadowsQuality quality)
        {
            return quality == MyShadowsQuality.HIGH || quality == MyShadowsQuality.EXTREME;
        }

        public static bool IsHighOrExtremeShadowQuality(int rawQuality)
        {
            return rawQuality == (int)MyShadowsQuality.HIGH || rawQuality == (int)MyShadowsQuality.EXTREME;
        }

        public static int GetTargetGraduatedShift(int cascadeIndex)
        {
            if (cascadeIndex < 0)
                return TargetGraduatedShifts[0];
            if (cascadeIndex >= TargetGraduatedShifts.Length)
                return TargetGraduatedShifts[TargetGraduatedShifts.Length - 1];
            return TargetGraduatedShifts[cascadeIndex];
        }

        public static int ComputeCascadeLodShift(int cascadeIndex, MyPassLoddingSetting vanilla, bool enabled, MyShadowsQuality shadowQuality)
        {
            if (!enabled || !IsHighOrExtremeShadowQuality(shadowQuality))
                return vanilla.LodShift;
            int cap = Math.Max(GetTargetGraduatedShift(cascadeIndex), vanilla.LodShiftVisible);
            return Math.Min(vanilla.LodShift, cap);
        }

        public static bool ComputeDesiredShifts(MyPassLoddingSetting[] vanillaCascades, bool enabled, MyShadowsQuality shadowQuality, int[] outShifts)
        {
            if (outShifts == null)
                return false;
            bool differs = false;
            int vanillaLength = vanillaCascades == null ? 0 : vanillaCascades.Length;
            for (int c = 0; c < CascadeSlotCount && c < outShifts.Length; ++c)
            {
                if (c >= vanillaLength)
                {
                    outShifts[c] = 0;
                    continue;
                }
                MyPassLoddingSetting vanilla = vanillaCascades[c];
                int shift = ComputeCascadeLodShift(c, vanilla, enabled, shadowQuality);
                outShifts[c] = shift;
                if (shift != vanilla.LodShift)
                    differs = true;
            }
            return differs;
        }

        public static string FormatPrimaryShifts(int[] shifts)
        {
            if (shifts == null || shifts.Length < PrimaryCascadeCount)
                return "vanilla";
            var sb = new StringBuilder(PrimaryCascadeCount * 2);
            for (int i = 0; i < PrimaryCascadeCount; ++i)
            {
                if (i > 0)
                    sb.Append('/');
                sb.Append(shifts[i].ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }
    }
}
