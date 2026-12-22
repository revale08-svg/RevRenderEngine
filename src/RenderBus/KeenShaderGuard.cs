using System;
using System.Security.Cryptography;
using System.Threading;

namespace RevRenderBus
{
    // One immutable policy per patch. Never cache a successful check across recompilations.
    internal sealed class KeenShaderGuard
    {
        readonly string _expected;
        readonly bool _allowOverride;
        int _reported;

        internal KeenShaderGuard(string expectedSha256, bool allowUnverifiedHashOverride)
        {
            _expected = string.IsNullOrEmpty(expectedSha256) ? null : expectedSha256;
            _allowOverride = allowUnverifiedHashOverride;
        }

        internal static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        internal bool Accept(string id, string rel, string actual, Action<string> log)
        {
            if (_expected != null && string.Equals(_expected, actual, StringComparison.OrdinalIgnoreCase)) return true;
            bool allowed = actual != null && (_expected == null || _allowOverride);
            if (Interlocked.Exchange(ref _reported, 1) == 0)
                log?.Invoke("shader guard " + id + " " + rel + " SHA-256=" + (actual ?? "missing Keen file") +
                    " expected=" + (_expected ?? "unpinned") + (!allowed ? " SKIPPED" : _expected == null ? "" : " DEV OVERRIDE"));
            return allowed;
        }
    }
}
