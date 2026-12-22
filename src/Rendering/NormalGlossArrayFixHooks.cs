using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;
using SharpDX.Direct3D11;
using SharpDX.DXGI;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Fixes Keen SE 1.211's MyFileArrayTexture NORMALMAP_GLOSS sRGB poisoning bug:
    /// 1) MyFileArrayTexture.GetCorrectedFileTextureParams calls MakeSrgb for non-normal arrays, but never calls
    ///    MakeLinear for NORMALMAP_GLOSS arrays. A single BC7_UNorm_SRgb mod _ng.dds landing first creates the entire
    ///    voxel NormalGloss Texture2DArray as BC7_UNorm_SRgb, causing AddSlice to reject all 140+ linear BC7_UNorm
    ///    vanilla/mod voxel normals (and Keen's own BC7_UNorm fallback), leaving GPU slices zeroed (0,0,0,0) -> smooth
    ///    flat charcoal-black terrain blobs.
    /// 2) MyFileArrayTexture.AddSlice calls MyResourceUtils.CheckTexturesConsistency with strict Format equality,
    ///    rejecting legal same-typeless-group CopySubresourceRegion copies (e.g. BC7_UNorm_SRgb mod _ng.dds into a
    ///    linear BC7_UNorm array, or linear low:// BC7_UNorm _cm.dds into a BC7_UNorm_SRgb array).
    /// Both transpilers validate exact IL shapes, fail closed with atomic rollback, and add zero allocations on hot paths.
    /// </summary>
    public static class NormalGlossArrayFixHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        const string FileArrayTypeName = "VRage.Render11.Resources.Internal.MyFileArrayTexture";
        const string ResourceUtilsTypeName = "VRage.Render11.Resources.MyResourceUtils";
        const string ParamsTypeName = "MyFileTextureParams";
        const string EnumTypeName = "MyFileTextureEnum";
        const int MaxDetailedNormLogs = 8;

        static readonly object InstallLock = new object();
        static readonly MethodInfo ParamsTranspilerMethod = typeof(NormalGlossArrayFixHooks).GetMethod(nameof(ParamsTranspiler), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo AddSliceTranspilerMethod = typeof(NormalGlossArrayFixHooks).GetMethod(nameof(AddSliceTranspiler), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo NormalizeCallbackMethod = typeof(NormalGlossArrayFixHooks).GetMethod(nameof(NormalizeArrayFormatCallback), BindingFlags.Static | BindingFlags.Public);
        static readonly MethodInfo SliceCompatCallbackMethod = typeof(NormalGlossArrayFixHooks).GetMethod(nameof(CheckArraySliceCompatibilityCallback), BindingFlags.Static | BindingFlags.Public);

        static Action<string> _log;
        static MethodInfo _getCorrectedParams;
        static MethodInfo _addSlice;
        static volatile FieldInfo _typeField;
        static volatile FieldInfo _paramsFormatField;
        static volatile MethodInfo _makeSrgb;
        static volatile MethodInfo _checkConsistency;
        static volatile bool _isInstalled;
        static volatile string _paramsState = "off";
        static volatile string _sliceState = "off";
        static volatile string _state = "off";
        static volatile string _lastFault;
        static long _arraysNormalized;
        static long _sameFamilySlicesCopied;

        public static bool IsInstalled { get { return _isInstalled; } }
        public static string StateSummary { get { return _state; } }
        public static string LastFault { get { return _lastFault; } }
        public static long ArraysNormalized { get { return Interlocked.Read(ref _arraysNormalized); } }
        public static long SameFamilySlicesCopied { get { return Interlocked.Read(ref _sameFamilySlicesCopied); } }

        public static void ResetCounters()
        {
            Interlocked.Exchange(ref _arraysNormalized, 0L);
            Interlocked.Exchange(ref _sameFamilySlicesCopied, 0L);
        }

        public static Format NormalizeArrayFormatCallback(int textureType, Format format)
        {
            bool normalizedNormalGloss;
            Format result = NormalGlossArrayPolicyCore.NormalizeArrayFormat(textureType, format, out normalizedNormalGloss);
            if (normalizedNormalGloss)
            {
                long count = Interlocked.Increment(ref _arraysNormalized);
                if (count <= MaxDetailedNormLogs)
                    SafeLog("NormalGlossArrayFix normalized NORMALMAP_GLOSS array format " + format + " -> " + result + " (#" + count + ")");
            }
            return result;
        }

        public static bool CheckArraySliceCompatibilityCallback(Texture2DDescription arrayDesc, Texture2DDescription sliceDesc)
        {
            bool usedBridge;
            bool ok = NormalGlossArrayPolicyCore.IsArraySliceCompatible(arrayDesc, sliceDesc, out usedBridge);
            if (ok && usedBridge)
                Interlocked.Increment(ref _sameFamilySlicesCopied);
            return ok;
        }

        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            var missing = new List<string>();
            MethodInfo getParams, addSlice, makeSrgb, checkConsistency;
            FieldInfo typeField, formatField;
            Resolve(typeLookup, missing, out getParams, out addSlice, out typeField, out formatField, out makeSrgb, out checkConsistency);
            return new Render11HookProbeReport
            {
                AllCoreTargetsFound = missing.Count == 0,
                CompiledDelegateCount = 0,
                ExpectedDelegateCount = 0,
                MissingSummary = missing.Count == 0 ? "none" : string.Join(", ", missing.ToArray()),
            };
        }

        static void Resolve(
            Func<string, Type> typeLookup,
            List<string> missing,
            out MethodInfo getCorrectedParams,
            out MethodInfo addSlice,
            out FieldInfo typeField,
            out FieldInfo paramsFormatField,
            out MethodInfo makeSrgb,
            out MethodInfo checkConsistency)
        {
            getCorrectedParams = null;
            addSlice = null;
            typeField = null;
            paramsFormatField = null;
            makeSrgb = null;
            checkConsistency = null;

            Type arrayType = typeLookup == null ? null : typeLookup(FileArrayTypeName);
            Type utilsType = typeLookup == null ? null : typeLookup(ResourceUtilsTypeName);
            if (arrayType == null) missing.Add("MyFileArrayTexture");
            if (utilsType == null) missing.Add("MyResourceUtils");
            if (arrayType == null || utilsType == null)
                return;

            foreach (MethodInfo m in arrayType.GetMethods(All))
            {
                if (m.IsStatic)
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "GetCorrectedFileTextureParams" && getCorrectedParams == null
                    && m.ReturnType == typeof(bool)
                    && ps.Length == 1
                    && ps[0].ParameterType.IsByRef
                    && ps[0].ParameterType.GetElementType() != null
                    && ps[0].ParameterType.GetElementType().Name == ParamsTypeName)
                {
                    getCorrectedParams = m;
                    Type paramsType = ps[0].ParameterType.GetElementType();
                    FieldInfo fmt = paramsType.GetField("Format", All);
                    if (fmt != null && fmt.FieldType == typeof(Format))
                        paramsFormatField = fmt;
                }
                else if (m.Name == "AddSlice" && addSlice == null
                    && m.ReturnType == typeof(void)
                    && ps.Length == 4
                    && ps[0].ParameterType == typeof(int)
                    && ps[1].ParameterType.Name == "IResource"
                    && ps[2].ParameterType == typeof(int)
                    && ps[3].ParameterType == typeof(bool))
                {
                    addSlice = m;
                }
            }

            FieldInfo tf = arrayType.GetField("m_type", All);
            if (tf != null && tf.FieldType != null && tf.FieldType.IsEnum
                && tf.FieldType.Name == EnumTypeName
                && Enum.GetUnderlyingType(tf.FieldType) == typeof(int)
                && string.Equals(Enum.GetName(tf.FieldType, NormalGlossArrayPolicyCore.NormalMapGlossTypeValue), "NORMALMAP_GLOSS", StringComparison.Ordinal))
            {
                typeField = tf;
            }

            foreach (MethodInfo m in utilsType.GetMethods(All))
            {
                if (!m.IsStatic)
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "MakeSrgb" && makeSrgb == null
                    && m.ReturnType == typeof(Format)
                    && ps.Length == 1 && ps[0].ParameterType == typeof(Format))
                {
                    makeSrgb = m;
                }
                else if (m.Name == "CheckTexturesConsistency" && checkConsistency == null
                    && m.ReturnType == typeof(bool)
                    && ps.Length == 2
                    && ps[0].ParameterType == typeof(Texture2DDescription)
                    && ps[1].ParameterType == typeof(Texture2DDescription))
                {
                    checkConsistency = m;
                }
            }

            if (getCorrectedParams == null) missing.Add("MyFileArrayTexture.GetCorrectedFileTextureParams(out MyFileTextureParams)");
            if (addSlice == null) missing.Add("MyFileArrayTexture.AddSlice(int,IResource,int,bool)");
            if (typeField == null) missing.Add("MyFileArrayTexture.m_type(MyFileTextureEnum.NORMALMAP_GLOSS==2)");
            if (paramsFormatField == null) missing.Add("MyFileTextureParams.Format");
            if (makeSrgb == null) missing.Add("MyResourceUtils.MakeSrgb(Format)");
            if (checkConsistency == null) missing.Add("MyResourceUtils.CheckTexturesConsistency(Texture2DDescription,Texture2DDescription)");
        }

        /// <summary>
        /// Pure matcher/patcher for MyFileArrayTexture.GetCorrectedFileTextureParams.
        /// Replaces Keen's 9-instruction `if (m_type != NORMALMAP_GLOSS) parameters.Format = MakeSrgb(parameters.Format);`
        /// with a 7-instruction call to NormalizeArrayFormatCallback(m_type, parameters.Format).
        /// Leaves the instruction list completely untouched on mismatch or idempotent re-run.
        /// </summary>
        public static bool TryPatchGetCorrectedParamsInstructions(
            List<CodeInstruction> instructions,
            FieldInfo typeField,
            FieldInfo formatField,
            MethodInfo makeSrgb,
            MethodInfo normalizeCallback,
            out int patchedIndex,
            out string status)
        {
            patchedIndex = -1;
            if (instructions == null || typeField == null || formatField == null || makeSrgb == null || normalizeCallback == null)
            {
                status = "bad-arguments";
                return false;
            }

            int alreadyCount = 0;
            for (int i = 0; i < instructions.Count; i++)
            {
                if (instructions[i] != null && instructions[i].opcode == OpCodes.Call && Equals(instructions[i].operand, normalizeCallback))
                    alreadyCount++;
            }

            int matches = 0;
            int matchStart = -1;
            for (int i = 0; i + 9 < instructions.Count; i++)
            {
                if (!MatchesGetCorrectedParamsShape(instructions, i, typeField, formatField, makeSrgb))
                    continue;
                matches++;
                matchStart = i;
            }

            if (matches == 0 && alreadyCount == 1)
            {
                status = "already-fixed";
                return false;
            }
            if (matches != 1)
            {
                status = "match-count=" + matches;
                return false;
            }
            if (alreadyCount != 0)
            {
                status = "unexpected-existing-callback=" + alreadyCount;
                return false;
            }

            // Ensure no external branch target or exception block enters the interior of the replaced sequence.
            for (int j = matchStart + 1; j <= matchStart + 8; j++)
            {
                CodeInstruction inner = instructions[j];
                if (inner.labels.Count != 0 || inner.blocks.Count != 0)
                {
                    status = "interior-label-or-block@" + j;
                    return false;
                }
            }

            CodeInstruction firstOriginal = instructions[matchStart];
            var replacement = new CodeInstruction[]
            {
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, typeField),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldfld, formatField),
                new CodeInstruction(OpCodes.Call, normalizeCallback),
                new CodeInstruction(OpCodes.Stfld, formatField),
            };
            replacement[0].labels.AddRange(firstOriginal.labels);
            replacement[0].blocks.AddRange(firstOriginal.blocks);

            instructions.RemoveRange(matchStart, 9);
            instructions.InsertRange(matchStart, replacement);
            patchedIndex = matchStart;
            status = "patched";
            return true;
        }

        static bool MatchesGetCorrectedParamsShape(
            List<CodeInstruction> ins,
            int i,
            FieldInfo typeField,
            FieldInfo formatField,
            MethodInfo makeSrgb)
        {
            if (ins[i] == null || ins[i].opcode != OpCodes.Ldarg_0) return false;
            if (ins[i + 1] == null || ins[i + 1].opcode != OpCodes.Ldfld || !Equals(ins[i + 1].operand, typeField)) return false;
            if (!IsLdcI4Value(ins[i + 2], NormalGlossArrayPolicyCore.NormalMapGlossTypeValue)) return false;
            if (ins[i + 3] == null || (ins[i + 3].opcode != OpCodes.Beq_S && ins[i + 3].opcode != OpCodes.Beq)) return false;
            if (!(ins[i + 3].operand is Label)) return false;
            Label afterLabel = (Label)ins[i + 3].operand;
            if (ins[i + 4] == null || ins[i + 4].opcode != OpCodes.Ldarg_1) return false;
            if (ins[i + 5] == null || ins[i + 5].opcode != OpCodes.Ldarg_1) return false;
            if (ins[i + 6] == null || ins[i + 6].opcode != OpCodes.Ldfld || !Equals(ins[i + 6].operand, formatField)) return false;
            if (ins[i + 7] == null || ins[i + 7].opcode != OpCodes.Call || !Equals(ins[i + 7].operand, makeSrgb)) return false;
            if (ins[i + 8] == null || ins[i + 8].opcode != OpCodes.Stfld || !Equals(ins[i + 8].operand, formatField)) return false;
            if (ins[i + 9] == null || !ins[i + 9].labels.Contains(afterLabel)) return false;
            return true;
        }

        static bool IsLdcI4Value(CodeInstruction ci, int expected)
        {
            if (ci == null) return false;
            if (expected == 2 && ci.opcode == OpCodes.Ldc_I4_2) return true;
            if (ci.opcode == OpCodes.Ldc_I4_S && ci.operand is sbyte && (sbyte)ci.operand == expected) return true;
            if (ci.opcode == OpCodes.Ldc_I4 && ci.operand is int && (int)ci.operand == expected) return true;
            return false;
        }

        /// <summary>
        /// Pure matcher/patcher for MyFileArrayTexture.AddSlice.
        /// Rewrites both MyResourceUtils.CheckTexturesConsistency call sites in-place (preserving labels &amp; blocks)
        /// to CheckArraySliceCompatibilityCallback so legal same-typeless-group sRGB&lt;-&gt;Linear copies succeed.
        /// </summary>
        public static bool TryPatchAddSliceInstructions(
            IList<CodeInstruction> instructions,
            MethodInfo checkConsistency,
            MethodInfo compatCallback,
            out int patchedCount,
            out string status)
        {
            patchedCount = 0;
            if (instructions == null || checkConsistency == null || compatCallback == null)
            {
                status = "bad-arguments";
                return false;
            }

            var indices = new List<int>(2);
            int alreadyCount = 0;
            for (int i = 0; i < instructions.Count; i++)
            {
                CodeInstruction ci = instructions[i];
                if (ci == null || ci.opcode != OpCodes.Call)
                    continue;
                if (Equals(ci.operand, checkConsistency))
                    indices.Add(i);
                else if (Equals(ci.operand, compatCallback))
                    alreadyCount++;
            }

            if (indices.Count == 0 && alreadyCount == 2)
            {
                status = "already-fixed";
                return false;
            }
            if (indices.Count != 2 || alreadyCount != 0)
            {
                status = "call-count=" + indices.Count + ",existing=" + alreadyCount;
                return false;
            }

            for (int k = 0; k < indices.Count; k++)
                instructions[indices[k]].operand = compatCallback;

            patchedCount = indices.Count;
            status = "patched";
            return true;
        }

        public static bool Install(Harmony harmony, Action<string> log)
        {
            lock (InstallLock)
            {
                _log = log;
                if (harmony == null)
                    return false;
                if (Sync.IsDedicated || MySandboxGame.IsDedicated)
                {
                    _state = "off";
                    return false;
                }
                if (IsInstalled)
                    return true;

                _lastFault = null;
                _paramsState = "off";
                _sliceState = "off";
                _state = "off";

                MethodInfo getParams = null;
                MethodInfo addSlice = null;
                try
                {
                    var missing = new List<string>();
                    FieldInfo typeField, formatField;
                    MethodInfo makeSrgb, checkConsistency;
                    Resolve(n => AccessTools.TypeByName(n), missing, out getParams, out addSlice, out typeField, out formatField, out makeSrgb, out checkConsistency);
                    if (missing.Count != 0)
                    {
                        Fault("missing targets: " + string.Join(", ", missing.ToArray()));
                        return false;
                    }

                    _getCorrectedParams = getParams;
                    _addSlice = addSlice;
                    _typeField = typeField;
                    _paramsFormatField = formatField;
                    _makeSrgb = makeSrgb;
                    _checkConsistency = checkConsistency;

                    harmony.Patch(getParams, transpiler: new HarmonyMethod(ParamsTranspilerMethod));
                    if (_paramsState != "active" && _paramsState != "already-fixed")
                    {
                        if (_lastFault == null) Fault("GetCorrectedFileTextureParams transpiler did not run or did not patch");
                        Rollback(harmony);
                        return false;
                    }

                    harmony.Patch(addSlice, transpiler: new HarmonyMethod(AddSliceTranspilerMethod));
                    if (_sliceState != "active" && _sliceState != "already-fixed")
                    {
                        if (_lastFault == null) Fault("AddSlice transpiler did not run or did not patch");
                        Rollback(harmony);
                        return false;
                    }

                    if (_paramsState == "already-fixed")
                    {
                        try { harmony.Unpatch(getParams, ParamsTranspilerMethod); } catch { }
                        _getCorrectedParams = null;
                    }
                    if (_sliceState == "already-fixed")
                    {
                        try { harmony.Unpatch(addSlice, AddSliceTranspilerMethod); } catch { }
                        _addSlice = null;
                    }

                    _state = (_paramsState == "already-fixed" && _sliceState == "already-fixed") ? "already-fixed" : "active";
                    _isInstalled = true;
                    return true;
                }
                catch (Exception ex)
                {
                    Fault("install exception: " + ex.Message);
                    Rollback(harmony);
                    return false;
                }
            }
        }

        static void Rollback(Harmony harmony)
        {
            if (harmony != null)
            {
                if (_addSlice != null && AddSliceTranspilerMethod != null)
                {
                    try { harmony.Unpatch(_addSlice, AddSliceTranspilerMethod); } catch { }
                }
                if (_getCorrectedParams != null && ParamsTranspilerMethod != null)
                {
                    try { harmony.Unpatch(_getCorrectedParams, ParamsTranspilerMethod); } catch { }
                }
            }
            _getCorrectedParams = null;
            _addSlice = null;
            _typeField = null;
            _paramsFormatField = null;
            _makeSrgb = null;
            _checkConsistency = null;
            _paramsState = "off";
            _sliceState = "off";
            _isInstalled = false;
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                Rollback(harmony);
                _log = null;
                ResetCounters();
                _state = "off";
                _lastFault = null;
            }
        }

        static IEnumerable<CodeInstruction> ParamsTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            try
            {
                int patchedIndex;
                string status;
                bool patched = TryPatchGetCorrectedParamsInstructions(
                    list, _typeField, _paramsFormatField, _makeSrgb, NormalizeCallbackMethod, out patchedIndex, out status);
                if (patched)
                {
                    _paramsState = "active";
                    SafeLog("NormalGlossArrayFix active: patched MyFileArrayTexture.GetCorrectedFileTextureParams IL[" + patchedIndex + "] (NORMALMAP_GLOSS -> MakeLinear)");
                }
                else if (status == "already-fixed")
                {
                    _paramsState = "already-fixed";
                    SafeLog("NormalGlossArrayFix already-fixed: MyFileArrayTexture.GetCorrectedFileTextureParams already normalized");
                }
                else
                {
                    _paramsState = "fault";
                    Fault("GetCorrectedFileTextureParams IL mismatch (" + status + "); vanilla method left unchanged");
                }
            }
            catch (Exception ex)
            {
                _paramsState = "fault";
                Fault("GetCorrectedFileTextureParams transpiler exception: " + ex.Message);
            }
            return list;
        }

        static IEnumerable<CodeInstruction> AddSliceTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            try
            {
                int patchedCount;
                string status;
                bool patched = TryPatchAddSliceInstructions(
                    list, _checkConsistency, SliceCompatCallbackMethod, out patchedCount, out status);
                if (patched)
                {
                    _sliceState = "active";
                    SafeLog("NormalGlossArrayFix active: patched MyFileArrayTexture.AddSlice (" + patchedCount + " consistency checks -> same-typeless-family bridge)");
                }
                else if (status == "already-fixed")
                {
                    _sliceState = "already-fixed";
                    SafeLog("NormalGlossArrayFix already-fixed: MyFileArrayTexture.AddSlice already bridged");
                }
                else
                {
                    _sliceState = "fault";
                    Fault("AddSlice IL mismatch (" + status + "); vanilla method left unchanged");
                }
            }
            catch (Exception ex)
            {
                _sliceState = "fault";
                Fault("AddSlice transpiler exception: " + ex.Message);
            }
            return list;
        }

        static void Fault(string message)
        {
            _lastFault = message;
            _state = "fault";
            SafeLog("NormalGlossArrayFix fault: " + message);
        }

        static void SafeLog(string message)
        {
            try
            {
                Action<string> log = _log;
                if (log != null) log(message);
            }
            catch
            {
            }
        }
    }
}
