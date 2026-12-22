using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Multiplayer;

namespace Revale.RenderEngine
{
    /// <summary>
    /// Fixes Keen's MyDepthRenderPass.PreprocessData: inside the part loop the first AddDepthSegment call passes the NEXT
    /// part (local "part") instead of "prevPart", so ALPHA_MASKED parts followed by DECAL_CUTOUT/GLASS parts get the
    /// no-clip DEPTH_ONLY decal pixel shader (solid black grate shadows on LOD0/LOD1). The transpiler rewrites only the
    /// part-argument load of call #1 to the load used by call #2 (after the loop, which is correct). No-ops when Keen fixes it.
    /// Transpiler runs once at patch time; nothing is added to the render hot path.
    /// </summary>
    public static class AlphaMaskedShadowFixHooks
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        const string DepthPassTypeName = "VRage.Render11.GeometryStage2.RenderPass.MyDepthRenderPass";
        const string PartTypeName = "MyMwmDataPart";
        const int ArgPrefixLength = 7;

        static readonly object InstallLock = new object();
        static readonly MethodInfo TranspilerMethod = typeof(AlphaMaskedShadowFixHooks).GetMethod(nameof(Transpiler), BindingFlags.Static | BindingFlags.NonPublic);
        static Action<string> _log;
        static MethodInfo _preprocessData;
        static volatile MethodInfo _addDepthSegment;
        static volatile string _state = "off";
        static volatile string _lastFault;

        public static bool IsInstalled { get; private set; }
        public static string StateSummary { get { return _state; } }
        public static string LastFault { get { return _lastFault; } }

        public static Render11HookProbeReport ProbeRender11(Func<string, Type> typeLookup)
        {
            var missing = new List<string>();
            MethodInfo pre;
            MethodInfo add;
            Resolve(typeLookup, missing, out pre, out add);
            return new Render11HookProbeReport
            {
                AllCoreTargetsFound = missing.Count == 0,
                CompiledDelegateCount = 0,
                ExpectedDelegateCount = 0,
                MissingSummary = missing.Count == 0 ? "none" : string.Join(", ", missing.ToArray()),
            };
        }

        static void Resolve(Func<string, Type> typeLookup, List<string> missing, out MethodInfo preprocessData, out MethodInfo addDepthSegment)
        {
            preprocessData = null;
            addDepthSegment = null;
            Type t = typeLookup == null ? null : typeLookup(DepthPassTypeName);
            if (t == null)
            {
                missing.Add("MyDepthRenderPass");
                return;
            }

            foreach (MethodInfo m in t.GetMethods(All))
            {
                if (!m.IsStatic)
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "PreprocessData" && preprocessData == null && ps.Length == 3
                    && ps[0].ParameterType.IsByRef
                    && ps[0].ParameterType.GetElementType().IsGenericType
                    && ps[0].ParameterType.GetElementType().GetGenericTypeDefinition() == typeof(List<>)
                    && ps[1].ParameterType.Name == "MyMwmData"
                    && ps[2].ParameterType.Name == "MyLod")
                    preprocessData = m;
                else if (m.Name == "AddDepthSegment" && addDepthSegment == null && ps.Length == 6
                    && ps[1].ParameterType.Name == PartTypeName)
                    addDepthSegment = m;
            }

            if (preprocessData == null) missing.Add("MyDepthRenderPass.PreprocessData(ref List,MyMwmData,MyLod)");
            if (addDepthSegment == null) missing.Add("MyDepthRenderPass.AddDepthSegment(6)");
        }

        /// <summary>
        /// Pure matcher/patcher. Patches only when exactly two AddDepthSegment call sites share the 7-instruction
        /// argument shape and differ solely in the part-argument local.
        /// </summary>
        public static bool TryPatchPreprocessDataInstructions(
            IList<CodeInstruction> instructions,
            MethodInfo addDepthSegment,
            IList<LocalVariableInfo> locals,
            out int patchedIndex,
            out int fromLocalIndex,
            out int toLocalIndex,
            out string status)
        {
            patchedIndex = -1;
            fromLocalIndex = -1;
            toLocalIndex = -1;

            if (instructions == null || addDepthSegment == null)
            {
                status = "bad-arguments";
                return false;
            }

            int firstCall = -1;
            int secondCall = -1;
            int calls = 0;
            for (int i = 0; i < instructions.Count; i++)
            {
                CodeInstruction ci = instructions[i];
                if (ci.opcode != OpCodes.Call || !Equals(ci.operand, addDepthSegment))
                    continue;
                calls++;
                if (calls == 1) firstCall = i;
                else if (calls == 2) secondCall = i;
            }

            if (calls != 2)
            {
                status = "call-count=" + calls;
                return false;
            }
            if (firstCall < ArgPrefixLength || secondCall < ArgPrefixLength)
            {
                status = "short-prefix";
                return false;
            }

            int a;
            int b;
            if (!IsOp(instructions[firstCall - 7], OpCodes.Ldarg_0) || !IsOp(instructions[secondCall - 7], OpCodes.Ldarg_0)
                || !IsOp(instructions[firstCall - 6], OpCodes.Ldind_Ref) || !IsOp(instructions[secondCall - 6], OpCodes.Ldind_Ref)
                || !IsOp(instructions[firstCall - 4], OpCodes.Ldarg_2) || !IsOp(instructions[secondCall - 4], OpCodes.Ldarg_2))
            {
                status = "shape-mismatch";
                return false;
            }

            for (int k = 3; k >= 1; k--)
            {
                if (!TryGetLocalLoadIndex(instructions[firstCall - k], out a)
                    || !TryGetLocalLoadIndex(instructions[secondCall - k], out b)
                    || a != b)
                {
                    status = "shared-local-mismatch";
                    return false;
                }
            }

            if (!TryGetLocalLoadIndex(instructions[firstCall - 5], out fromLocalIndex)
                || !TryGetLocalLoadIndex(instructions[secondCall - 5], out toLocalIndex))
            {
                status = "part-load-mismatch";
                return false;
            }

            if (locals != null)
            {
                if (fromLocalIndex < 0 || fromLocalIndex >= locals.Count || toLocalIndex < 0 || toLocalIndex >= locals.Count
                    || locals[fromLocalIndex].LocalType == null || locals[toLocalIndex].LocalType == null
                    || locals[fromLocalIndex].LocalType.Name != PartTypeName
                    || locals[toLocalIndex].LocalType.Name != PartTypeName)
                {
                    status = "local-type-mismatch";
                    return false;
                }
            }

            if (fromLocalIndex == toLocalIndex)
            {
                status = "already-fixed";
                return false;
            }

            CodeInstruction target = instructions[firstCall - 5];
            CodeInstruction source = instructions[secondCall - 5];
            target.opcode = source.opcode;
            target.operand = source.operand;
            patchedIndex = firstCall - 5;
            status = "patched";
            return true;
        }

        static bool IsOp(CodeInstruction ci, OpCode op)
        {
            return ci != null && ci.opcode == op;
        }

        static bool TryGetLocalLoadIndex(CodeInstruction ci, out int index)
        {
            index = -1;
            if (ci == null) return false;
            OpCode op = ci.opcode;
            if (op == OpCodes.Ldloc_0) { index = 0; return true; }
            if (op == OpCodes.Ldloc_1) { index = 1; return true; }
            if (op == OpCodes.Ldloc_2) { index = 2; return true; }
            if (op == OpCodes.Ldloc_3) { index = 3; return true; }
            if (op != OpCodes.Ldloc_S && op != OpCodes.Ldloc) return false;

            object o = ci.operand;
            var lvi = o as LocalVariableInfo;
            if (lvi != null) { index = lvi.LocalIndex; return true; }
            if (o is int) { index = (int)o; return true; }
            if (o is byte) { index = (byte)o; return true; }
            if (o is sbyte) { index = (sbyte)o; return true; }
            if (o is short) { index = (short)o; return true; }
            if (o is ushort) { index = (ushort)o; return true; }
            return false;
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
                _state = "off";
                try
                {
                    var missing = new List<string>();
                    MethodInfo pre;
                    MethodInfo add;
                    Resolve(n => AccessTools.TypeByName(n), missing, out pre, out add);
                    if (missing.Count != 0)
                    {
                        Fault("missing targets: " + string.Join(", ", missing.ToArray()));
                        return false;
                    }

                    _preprocessData = pre;
                    _addDepthSegment = add;
                    harmony.Patch(pre, transpiler: new HarmonyMethod(TranspilerMethod));

                    // Harmony applies the transpiler synchronously; it records its outcome in _state.
                    if (_state == "active")
                    {
                        IsInstalled = true;
                        return true;
                    }
                    if (_state == "already-fixed")
                    {
                        try { harmony.Unpatch(pre, TranspilerMethod); } catch { }
                        _preprocessData = null;
                        _addDepthSegment = null;
                        IsInstalled = true;
                        return true;
                    }

                    if (_lastFault == null)
                        Fault("transpiler did not run or did not patch");
                    try { harmony.Unpatch(pre, TranspilerMethod); } catch { }
                    _preprocessData = null;
                    _addDepthSegment = null;
                    return false;
                }
                catch (Exception ex)
                {
                    if (_preprocessData != null)
                    {
                        try { harmony.Unpatch(_preprocessData, TranspilerMethod); } catch { }
                    }
                    _preprocessData = null;
                    _addDepthSegment = null;
                    Fault("install exception: " + ex.Message);
                    return false;
                }
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (InstallLock)
            {
                if (harmony != null && _preprocessData != null && TranspilerMethod != null)
                {
                    try { harmony.Unpatch(_preprocessData, TranspilerMethod); }
                    catch { }
                }
                _preprocessData = null;
                _addDepthSegment = null;
                IsInstalled = false;
                _state = "off";
                _lastFault = null;
            }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var list = new List<CodeInstruction>(instructions);
            try
            {
                IList<LocalVariableInfo> locals = null;
                MethodBody body = original == null ? null : original.GetMethodBody();
                if (body != null) locals = body.LocalVariables;

                int patchedIndex, fromLocal, toLocal;
                string status;
                bool patched = TryPatchPreprocessDataInstructions(list, _addDepthSegment, locals, out patchedIndex, out fromLocal, out toLocal, out status);
                if (patched)
                {
                    _state = "active";
                    SafeLog("AlphaMaskedShadowFix active: patched MyDepthRenderPass.PreprocessData IL[" + patchedIndex + "] (local " + fromLocal + " -> local " + toLocal + ")");
                }
                else if (status == "already-fixed")
                {
                    _state = "already-fixed";
                    SafeLog("AlphaMaskedShadowFix already-fixed: MyDepthRenderPass.PreprocessData passes prevPart upstream; no patch applied");
                }
                else
                {
                    Fault("IL mismatch (" + status + "); vanilla PreprocessData left unchanged");
                }
            }
            catch (Exception ex)
            {
                Fault("transpiler exception: " + ex.Message);
                return list;
            }
            return list;
        }

        static void Fault(string message)
        {
            _lastFault = message;
            _state = "fault";
            SafeLog("AlphaMaskedShadowFix fault: " + message);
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
