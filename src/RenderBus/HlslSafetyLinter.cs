using System;
using System.Text.RegularExpressions;

namespace RevRenderBus
{
    // Conservative lexical check, not a proof of termination. Ignore strings and comments;
    // a break in an inner loop or switch cannot terminate the outer loop.
    public static class HlslSafetyLinter
    {
        static readonly Regex Trivia = new Regex(@"//[^\n]*|/\*[\s\S]*?\*/|""(?:\\.|[^""\\])*""");
        static readonly Regex Loop = new Regex(@"(?:\[\s*unroll\s*\(\s*[1-9]\d*\s*\)\s*\]\s*)?\b(?:while\s*\(\s*(?:true|1[uU]?|1\s*==\s*1)\s*\)|for\s*\([^;{}]*;\s*(?:true|1[uU]?)?\s*;[^){}]*\))", RegexOptions.IgnoreCase);
        static readonly Regex Token = new Regex(@"[{};]|\b(?:break|return|discard|while|for|switch|do)\b");

        public static bool Check(string source, out string diagnostic)
        {
            diagnostic = null;
            if (string.IsNullOrEmpty(source)) return true;
            string code = Trivia.Replace(source, m => new string(' ', m.Length));
            foreach (Match loop in Loop.Matches(code))
            {
                bool bounded = loop.Value[0] == '[' || HasExit(code, loop.Index + loop.Length);
                int line = 1;
                for (int i = 0; i < loop.Index; i++) if (source[i] == '\n') line++;
                diagnostic = (bounded ? "warning HLSL002" : "error HLSL001") + " line=" + line +
                    (bounded ? " constant loop: verify bound" : " unbounded loop without an exit");
                if (!bounded) return false;
            }
            return true;
        }

        static bool HasExit(string code, int start)
        {
            int depth = 0, nestedDepth = -1;
            bool nestedStmt = false;
            int pos = start;
            while (pos < code.Length)
            {
                Match t = Token.Match(code, pos);
                if (!t.Success) return false;
                pos = t.Index + t.Length;
                switch (t.Value)
                {
                    case "{":
                        depth++;
                        if (nestedStmt) { nestedStmt = false; nestedDepth = depth - 1; }
                        break;
                    case "}":
                        if (--depth <= 0) return false;
                        if (nestedDepth >= 0 && depth <= nestedDepth) nestedDepth = -1;
                        break;
                    case ";":
                        if (depth == 0) return false;
                        if (nestedStmt) nestedStmt = false;
                        break;
                    case "break":
                        if (nestedDepth < 0 && !nestedStmt) return true;
                        break;
                    case "return":
                    case "discard":
                        return true;
                    case "do":
                        if (nestedDepth < 0 && !nestedStmt) nestedStmt = true;
                        break;
                    default: // for, while, switch: skip header (...) before inspecting body
                        pos = SkipParens(code, pos);
                        if (nestedDepth < 0 && !nestedStmt) nestedStmt = true;
                        break;
                }
            }
            return false;
        }

        static int SkipParens(string code, int pos)
        {
            while (pos < code.Length && char.IsWhiteSpace(code[pos])) pos++;
            if (pos >= code.Length || code[pos] != '(') return pos;
            int p = 0;
            while (pos < code.Length)
            {
                char c = code[pos++];
                if (c == '(') p++;
                else if (c == ')' && --p == 0) break;
            }
            return pos;
        }
    }
}
