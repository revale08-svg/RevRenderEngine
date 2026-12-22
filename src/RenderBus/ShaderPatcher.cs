using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RevRenderBus
{
    /// <summary>
    /// Composable HLSL transform chain sitting behind a single MyShaderCompiler.Compile(5) prefix.
    /// Multiple plugins can safely patch the same vanilla shader or shared .hlsli include (e.g.
    /// VertexTemplateBase.hlsli, Lighting/Fog.hlsli, LightDir.hlsl) in deterministic order with
    /// per-patch compile failure isolation.
    /// </summary>
    internal sealed class ShaderPatcher
    {
        public delegate byte[] CompileBackend(string filepath, object macros, object profile, string descriptor, bool invalidateCache, out string error);

        internal sealed class PatchEntry
        {
            public readonly string Id;
            public readonly string Owner;
            public readonly int Order;
            public readonly ShaderStageFilter Stages;
            public readonly string TargetRelPath; // normalized forward-slash rel path, or null for "*"
            public readonly Func<string, string, string> Transform;

            public int Compiles;
            public int Failures;
            public volatile bool Disabled;
            public string LastError;

            public readonly KeenShaderGuard Guard;
            public PatchEntry(string id, string owner, int order, ShaderStageFilter stages, string targetRelPath, Func<string, string, string> transform, KeenShaderGuard guard)
            {
                Id = id;
                Owner = owner;
                Order = order;
                Stages = stages;
                TargetRelPath = NormalizeTarget(targetRelPath);
                Transform = transform;
                Guard = guard;
            }
        }

        static readonly Regex IncludeRx = new Regex("^\\s*#\\s*include\\s*([\"<])([^\">]+)[\">]", RegexOptions.Multiline);
        readonly object _lock = new object();
        readonly object _ioLock = new object();
        readonly List<PatchEntry> _patches = new List<PatchEntry>();
        readonly Dictionary<string, HashSet<string>> _closureCache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        readonly AnomalyInteropBridge _bridge;
        volatile Dictionary<string, Tuple<string, string>> _includes =
            new Dictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);
        readonly string _outDir;
        readonly Action<string> _log;

        volatile PatchEntry[] _sorted = new PatchEntry[0];
        public int TotalIntercepted, TotalCompiled, TotalFallbacks;

        public ShaderPatcher(string outDir, Action<string> log, AnomalyInteropBridge bridge = null)
        {
            _bridge = bridge;
            _outDir = outDir;
            _log = log;
        }

        public bool RegisterIncludeOverlay(string owner, string path, string source)
        {
            string key = NormalizeTarget(path);
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(key) || source == null) return false;
            if (!Lint(key, source)) return false;
            lock (_lock)
            {
                if (_includes.TryGetValue(key, out var entry) && entry.Item1 != owner) return false;
                _includes = new Dictionary<string, Tuple<string, string>>(_includes, StringComparer.OrdinalIgnoreCase)
                {
                    [key] = Tuple.Create(owner, source)
                };
                return true;
            }
        }

        public string TryOpenIncludeOverlay(string path)
        {
            string key = NormalizeTarget(path);
            return key != null && _includes.TryGetValue(key, out var entry) ? entry.Item2 : null;
        }

        bool Lint(string id, string text)
        {
            bool safe = HlslSafetyLinter.Check(text, out var diagnostic);
            if (diagnostic != null) _log?.Invoke("shader " + id + ": " + diagnostic);
            return safe;
        }

        public void Register(string id, string owner, int order, ShaderStageFilter stages, string targetRelPath, Func<string, string, string> transform, KeenShaderGuard guard = null)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("patch id required", "id");
            if (string.IsNullOrEmpty(owner)) throw new ArgumentException("patch owner required", "owner");
            if (guard != null && string.IsNullOrWhiteSpace(NormalizeTarget(targetRelPath)))
                throw new ArgumentException("Hash guards require one concrete Keen shader path.", "targetRelPath");
            if (transform == null) throw new ArgumentNullException("transform");

            lock (_lock)
            {
                _patches.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal));
                _patches.Add(new PatchEntry(id, owner, order, stages == ShaderStageFilter.None ? ShaderStageFilter.All : stages, targetRelPath, transform, guard));
                RebuildLocked();
            }
            if (_log != null)
                _log("shader patch registered: '" + id + "' (owner=" + owner + ", order=" + order + ", stages=" + stages + ", target=" + (string.IsNullOrEmpty(targetRelPath) ? "*" : NormalizeTarget(targetRelPath)) + ")");
        }

        public bool Unregister(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            lock (_lock)
            {
                int n = _patches.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal));
                if (n > 0) RebuildLocked();
                return n > 0;
            }
        }

        public int UnregisterOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            lock (_lock)
            {
                int n = _patches.RemoveAll(p => string.Equals(p.Owner, owner, StringComparison.Ordinal));
                if (_includes.Any(pair => pair.Value.Item1 == owner))
                    _includes = _includes.Where(pair => pair.Value.Item1 != owner)
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                if (n > 0) RebuildLocked();
                return n;
            }
        }

        void RebuildLocked()
        {
            _sorted = _patches
                .OrderBy(p => p.Order)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .ToArray();
        }

        /// <summary>
        /// Called from the single Harmony prefix on MyShaderCompiler.Compile(5).
        /// Returns true when this patcher handled compilation and filled <paramref name="result"/>;
        /// returns false when vanilla compilation should proceed untouched.
        /// </summary>
        public bool TryIntercept(
            string filepath,
            object macros,
            object profile,
            string sourceDescriptor,
            bool invalidateCache,
            CompileBackend compile,
            out byte[] result)
        {
            result = null;
            var patches = _sorted;
            if (patches.Length == 0 || string.IsNullOrEmpty(filepath) || compile == null) return false;

            string full;
            try { full = Path.GetFullPath(filepath); }
            catch { return false; }

            // Never recursively intercept files we already wrote into our own flattened output directory.
            if (!string.IsNullOrEmpty(_outDir) && full.StartsWith(Path.GetFullPath(_outDir), StringComparison.OrdinalIgnoreCase))
                return false;

            string root = FindShadersRoot(full);
            if (root == null) return false;

            var stage = ClassifyProfile(profile);
            var sources = new ShaderSources(root, _bridge, _includes, patches);
            HashSet<string> closure;
            try { closure = GetClosure(full, root, sources); }
            catch (Exception ex)
            {
                _log?.Invoke("shader patcher yielding " + full + ": " + ex.Message);
                return false;
            }
            if (closure.Count == 0) return false;

            var active = SelectMatchingPatches(patches, stage, closure);
            if (active.Count == 0) return false;

            Interlocked.Increment(ref TotalIntercepted);
            string rootRel = MakeRel(full, root);

            // Attempt 1: compose all matching active patches together.
            string err;
            byte[] bytes;
            bool changed;
            if (TryBuildAndCompile(sources, full, root, rootRel, active, macros, profile, invalidateCache, compile, out bytes, out changed, out err))
            {
                if (!changed) return false;
                for (int i = 0; i < active.Count; i++) Interlocked.Increment(ref active[i].Compiles);
                Interlocked.Increment(ref TotalCompiled);
                result = bytes;
                return true;
            }

            // Fault isolation: if multiple patches participated, identify which patch(es) break compilation
            // and recompile with the healthy subset so one bad prototype cannot disable working plugins.
            if (active.Count > 1)
            {
                var healthy = new List<PatchEntry>();
                for (int i = 0; i < active.Count; i++)
                {
                    var single = new List<PatchEntry> { active[i] };
                    byte[] sb; bool sc; string se;
                    if (TryBuildAndCompile(sources, full, root, rootRel, single, macros, profile, invalidateCache, compile, out sb, out sc, out se))
                    {
                        healthy.Add(active[i]);
                    }
                    else
                    {
                        RecordPatchFailure(active[i], rootRel, se);
                    }
                }

                if (healthy.Count > 0 && healthy.Count < active.Count)
                {
                    if (TryBuildAndCompile(sources, full, root, rootRel, healthy, macros, profile, invalidateCache, compile, out bytes, out changed, out err))
                    {
                        if (!changed) return false;
                        for (int i = 0; i < healthy.Count; i++) Interlocked.Increment(ref healthy[i].Compiles);
                        Interlocked.Increment(ref TotalCompiled);
                        result = bytes;
                        return true;
                    }
                }

                // Pairwise conflict (each compiles alone, together they collide): drop highest-order patch until clean.
                for (int drop = active.Count - 1; drop >= 0; drop--)
                {
                    var subset = new List<PatchEntry>(active);
                    var dropped = subset[drop];
                    subset.RemoveAt(drop);
                    if (subset.Count == 0) break;
                    if (TryBuildAndCompile(sources, full, root, rootRel, subset, macros, profile, invalidateCache, compile, out bytes, out changed, out err))
                    {
                        RecordPatchFailure(dropped, rootRel, "conflicts with lower-order patch(es): " + err);
                        if (!changed) return false;
                        for (int i = 0; i < subset.Count; i++) Interlocked.Increment(ref subset[i].Compiles);
                        Interlocked.Increment(ref TotalCompiled);
                        result = bytes;
                        return true;
                    }
                }
            }
            else
            {
                RecordPatchFailure(active[0], rootRel, err);
            }

            Interlocked.Increment(ref TotalFallbacks);
            if (_log != null) _log("shader patcher: falling back to vanilla '" + rootRel + "' (" + (err ?? "compile failed") + ")");
            return false;
        }

        internal const int MaxPatchFailures = 5;

        void RecordPatchFailure(PatchEntry p, string rootRel, string err)
        {
            p.Failures++;
            p.LastError = rootRel + ": " + (err ?? "compile failed");
            if (p.Failures >= MaxPatchFailures && !p.Disabled)
            {
                p.Disabled = true;
                if (_log != null) _log("shader patch '" + p.Id + "' DISABLED after " + p.Failures + " compile failures (last: " + p.LastError + ")");
            }
            else if (_log != null && p.Failures <= MaxPatchFailures)
            {
                _log("shader patch '" + p.Id + "' FAILED on " + p.LastError);
            }
        }

        bool TryBuildAndCompile(
            ShaderSources sources,
            string fullPath,
            string root,
            string rootRel,
            List<PatchEntry> active,
            object macros,
            object profile,
            bool invalidateCache,
            CompileBackend compile,
            out byte[] bytes,
            out bool changed,
            out string error)
        {
            bytes = null;
            changed = false;
            error = null;

            string flattened;
            try
            {
                bool anyChanged = false;
                flattened = FlattenAndPatch(sources, fullPath, root, active, 0, ref anyChanged);
                changed = anyChanged;
                if (!anyChanged) return true;
            }
            catch (Exception ex)
            {
                error = "flatten threw: " + ex.Message;
                return false;
            }

            string header = "// RevRenderBus composed shader: " + rootRel + " [" + string.Join(", ", active.Select(p => p.Id).ToArray()) + "]\n";
            string text = header + flattened;
            string outPath = WriteFlattened(rootRel, text);

            string desc = "RevRenderBus/" + rootRel;
            try
            {
                bytes = compile(outPath, macros, profile, desc, invalidateCache, out error);
                if (bytes != null) return true;
                if (string.IsNullOrEmpty(error)) error = "compiler returned null bytecode";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        string WriteFlattened(string rootRel, string text)
        {
            string safe = rootRel.Replace('/', '_').Replace('\\', '_');
            string hash = Fnv1aHex(text);
            string fileName = Path.GetFileNameWithoutExtension(safe) + "_" + hash + Path.GetExtension(safe);
            string path = Path.Combine(_outDir, fileName);

            lock (_ioLock)
            {
                Directory.CreateDirectory(_outDir);
                if (!File.Exists(path) || File.ReadAllText(path) != text)
                    File.WriteAllText(path, text);
            }
            return path;
        }

        string FlattenAndPatch(ShaderSources sources, string file, string root, IList<PatchEntry> patches, int depth, ref bool anyChanged)
        {
            if (depth > 40) throw new InvalidOperationException("include depth exceeded 40 at " + file);
            string rel = MakeRel(file, root);
            string text = sources.Read(file).Replace("\r\n", "\n");

            for (int i = 0; i < patches.Count; i++)
            {
                var p = patches[i];
                if (p.TargetRelPath != null && !string.Equals(p.TargetRelPath, rel, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (p.Guard != null && !p.Guard.Accept(p.Id, rel, sources.Hash(file), _log)) continue;
                string next = p.Transform(rel, text);
                if (next != null && !string.Equals(next, text, StringComparison.Ordinal))
                {
                    if (!Lint(p.Id, next)) continue;
                    text = next.Replace("\r\n", "\n");
                    anyChanged = true;
                }
            }

            bool localChanged = anyChanged;
            string dir = Path.GetDirectoryName(file);
            string expanded = IncludeRx.Replace(text, m =>
            {
                bool isSystem = m.Groups[1].Value == "<";
                string incName = m.Groups[2].Value;
                string resolved = sources.Resolve(incName, dir, isSystem);
                if (resolved == null) return m.Value;
                string childRel = MakeRel(resolved, root);
                string body = FlattenAndPatch(sources, resolved, root, patches, depth + 1, ref localChanged);
                return "\n// ---- begin " + childRel + "\n" + body + "\n// ---- end " + childRel + "\n";
            });
            anyChanged = localChanged;
            return expanded;
        }

        HashSet<string> GetClosure(string fullPath, string root, ShaderSources sources)
        {
            if (!sources.Dynamic) lock (_lock)
            {
                HashSet<string> cached;
                if (_closureCache.TryGetValue(fullPath, out cached)) return cached;
            }
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectClosure(fullPath, root, set, visited, 0, sources);
            if (!sources.Dynamic) lock (_lock) _closureCache[fullPath] = set;
            return set;
        }

        static void CollectClosure(string file, string root, HashSet<string> rels, HashSet<string> visited, int depth, ShaderSources sources)
        {
            if (depth > 40 || !visited.Add(file)) return;
            string rel = MakeRel(file, root);
            rels.Add(rel);
            string text = sources.Read(file);
            string dir = Path.GetDirectoryName(file);
            foreach (Match m in IncludeRx.Matches(text))
            {
                string resolved = sources.Resolve(m.Groups[2].Value, dir, m.Groups[1].Value == "<");
                if (resolved != null) CollectClosure(resolved, root, rels, visited, depth + 1, sources);
            }
        }

        static List<PatchEntry> SelectMatchingPatches(PatchEntry[] patches, ShaderStageFilter stage, HashSet<string> closure)
        {
            var list = new List<PatchEntry>();
            for (int i = 0; i < patches.Length; i++)
            {
                var p = patches[i];
                if (p.Disabled) continue;
                if ((p.Stages & stage) == 0) continue;
                if (p.TargetRelPath == null || closure.Contains(p.TargetRelPath))
                    list.Add(p);
            }
            return list;
        }

        internal static string FindShadersRoot(string fullPath)
        {
            string norm = fullPath.Replace('\\', '/');
            int idx = norm.LastIndexOf("/Shaders/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            return fullPath.Substring(0, idx + 8); // ends right after "Shaders"
        }


        internal static string MakeRel(string fullPath, string root)
        {
            string f = Path.GetFullPath(fullPath);
            string r = Path.GetFullPath(root);
            if (f.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                return f.Substring(r.Length).TrimStart('/', '\\').Replace('\\', '/');
            return Path.GetFileName(f);
        }

        internal static string NormalizeTarget(string targetRelPath)
        {
            if (string.IsNullOrEmpty(targetRelPath) || targetRelPath == "*") return null;
            return targetRelPath.Trim().TrimStart('/', '\\').Replace('\\', '/');
        }

        internal static ShaderStageFilter ClassifyProfile(object profile)
        {
            if (profile == null) return ShaderStageFilter.All;
            string s = profile.ToString().ToLowerInvariant();
            if (s.Contains("vs") || s.Contains("vertex")) return ShaderStageFilter.Vertex;
            if (s.Contains("ps") || s.Contains("pixel")) return ShaderStageFilter.Pixel;
            if (s.Contains("cs") || s.Contains("compute")) return ShaderStageFilter.Compute;
            if (s.Contains("gs") || s.Contains("geometry")) return ShaderStageFilter.Geometry;
            return ShaderStageFilter.All;
        }

        static string Fnv1aHex(string text)
        {
            uint h = 2166136261u;
            for (int i = 0; i < text.Length; i++)
            {
                h ^= text[i];
                h *= 16777619u;
            }
            return h.ToString("x8");
        }

        public string Describe()
        {
            var all = _sorted;
            if (all.Length == 0) return "shader patches: none";
            var sb = new StringBuilder();
            sb.Append("shader patches (").Append(all.Length).Append(", intercepted=").Append(TotalIntercepted)
              .Append(", compiled=").Append(TotalCompiled).Append(", fallbacks=").Append(TotalFallbacks).Append("):");
            for (int i = 0; i < all.Length; i++)
            {
                var p = all[i];
                sb.Append("\n  [").Append(p.Order).Append("] ").Append(p.Id)
                  .Append(" (").Append(p.Owner).Append(", ").Append(p.Stages).Append(", target=").Append(p.TargetRelPath ?? "*")
                  .Append(") compiled=").Append(p.Compiles).Append(" failed=").Append(p.Failures);
                if (p.Disabled) sb.Append(" DISABLED");
                if (!string.IsNullOrEmpty(p.LastError)) sb.Append(" lastErr=").Append(p.LastError);
            }
            return sb.ToString();
        }
    }
}
