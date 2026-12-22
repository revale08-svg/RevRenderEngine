using System;
using System.Collections.Generic;
using System.IO;

namespace RevRenderBus
{
    // A compilation (including fault-isolation retries) sees one version of each include.
    internal sealed class ShaderSources
    {
        readonly string _root;
        readonly AnomalyInteropBridge _bridge;
        readonly Dictionary<string, Tuple<string, string>> _includes;
        readonly ShaderPatcher.PatchEntry[] _patches;
        readonly Dictionary<string, string> _text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal bool Dynamic => _includes.Count != 0 || _bridge?.HasShaders == true;

        internal ShaderSources(string root, AnomalyInteropBridge bridge, Dictionary<string, Tuple<string, string>> includes,
            ShaderPatcher.PatchEntry[] patches)
        {
            _root = root;
            _bridge = bridge;
            _includes = includes;
            _patches = patches;
        }

        internal string Resolve(string name, string dir, bool system)
        {
            return Candidate(system ? _root : dir, name) ?? Candidate(system ? dir : _root, name);
        }

        string Candidate(string dir, string name)
        {
            string file = Path.GetFullPath(Path.Combine(dir, name));
            if (_text.ContainsKey(file) || File.Exists(file)) return file;
            if (Dynamic && Overlay(file) != null) return file;
            return null;
        }

        string Overlay(string file)
        {
            if (_text.TryGetValue(file, out var cached)) return cached;
            string key = ShaderPatcher.MakeRel(file, _root);
            string text = _bridge?.ReadOverlay(key);
            if (text == null && _includes.TryGetValue(key, out var entry)) text = entry.Item2;
            if (text != null) _text[file] = text;
            return text;
        }

        internal string Read(string file)
        {
            string text = Overlay(file);
            string key = ShaderPatcher.MakeRel(file, _root);
            foreach (var patch in _patches)
            {
                if (patch.Guard == null || !string.Equals(key, patch.TargetRelPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (_hashes.ContainsKey(file)) break;
                if (!File.Exists(file)) _hashes[file] = null;
                else
                {
                    byte[] raw = File.ReadAllBytes(file);
                    _hashes[file] = KeenShaderGuard.Hash(raw);
                    if (text == null)
                        using (var reader = new StreamReader(new MemoryStream(raw, false))) text = reader.ReadToEnd();
                }
            }
            return _text[file] = text ?? File.ReadAllText(file);
        }

        internal string Hash(string file) => _hashes[file];
    }
}
