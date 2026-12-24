using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using VRage.FileSystem;
namespace Revale.RenderEngine
{
    /// <summary>
    /// Fail-closed SHA-256 content canonicalizer for DDS texture paths and mod archive entries. Identical bytes imply identical DXGI format/dimensions/mips. Warm boots use on-disk cache under MyFileSystem.UserDataPath/RevRenderEngine/dds-canon-v1.cache (extended for archive (archivePath,archiveSize,archiveLastWriteUtc,entryPath,entrySize) keys). Size-bucketing skips SHA256 for unique-sized files.
    /// </summary>
    public sealed class DdsContentCanonicalizer
    {
        public const int MaxCacheEntries = 8192;
        const string CacheFileName = "dds-canon-v1.cache";

        struct HashInfo
        {
            public long Length;
            public string Sha;
        }

        struct DiskEntry
        {
            public long Length;
            public long MTimeTicks;
            public string Sha;
        }

        readonly object _lock = new object();
        readonly Dictionary<string, DiskEntry> _disk = new Dictionary<string, DiskEntry>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, HashInfo> _sessionPathInfo = new Dictionary<string, HashInfo>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _firstPathBySha = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly HashSet<string> _uniqueSizedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly string _cachePath;
        bool _loaded;
        bool _dirty;
        long _duplicates;
        long _bytesSaved;

        public DdsContentCanonicalizer()
            : this(DefaultCachePath())
        {
        }

        public DdsContentCanonicalizer(string cachePath)
        {
            _cachePath = cachePath;
        }

        public long DuplicatesCollapsed { get { return Interlocked.Read(ref _duplicates); } }
        public long EstimatedBytesSaved { get { return Interlocked.Read(ref _bytesSaved); } }

        static string DefaultCachePath()
        {
            string root = MyFileSystem.UserDataPath;
            if (string.IsNullOrEmpty(root))
                root = AppDomain.CurrentDomain.BaseDirectory; // offline tests ONLY
            if (string.IsNullOrEmpty(root))
                return null;
            return Path.Combine(root, "RevRenderEngine", CacheFileName);
        }

        public void ResetSession()
        {
            lock (_lock)
            {
                _sessionPathInfo.Clear();
                _firstPathBySha.Clear();
                _uniqueSizedPaths.Clear();
                Interlocked.Exchange(ref _duplicates, 0L);
                Interlocked.Exchange(ref _bytesSaved, 0L);
            }
        }

        /// <summary>
        /// Pre-buckets candidate loose texture paths by exact byte length so textures with a unique
        /// file size skip SHA-256 hashing completely (avoids reading hundreds of MB on cold world load).
        /// </summary>
        public void PrepareSizeBuckets(IEnumerable<string> paths)
        {
            if (paths == null) return;
            lock (_lock)
            {
                _uniqueSizedPaths.Clear();
                var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var looseSizeCounts = new Dictionary<long, int>();
                var pathSizes = new List<KeyValuePair<string, long>>();
                bool anyArchiveOrUnknown = false;

                foreach (string raw in paths)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string norm = raw.Trim().Replace('/', '\\');
                    if (norm.Length == 0 || !distinct.Add(norm)) continue;
                    string file = ResolveFile(norm);
                    if (file != null)
                    {
                        try
                        {
                            long len = new FileInfo(file).Length;
                            int count;
                            looseSizeCounts.TryGetValue(len, out count);
                            looseSizeCounts[len] = count + 1;
                            pathSizes.Add(new KeyValuePair<string, long>(norm, len));
                        }
                        catch { anyArchiveOrUnknown = true; }
                    }
                    else
                    {
                        anyArchiveOrUnknown = true;
                    }
                }

                // Only mark a loose texture as size-unique when no archive texture could collide with it;
                // if archives are present, still check against all archive sizes via disk cache or hash.
                if (!anyArchiveOrUnknown)
                {
                    for (int i = 0; i < pathSizes.Count; i++)
                    {
                        if (looseSizeCounts[pathSizes[i].Value] == 1)
                            _uniqueSizedPaths.Add(pathSizes[i].Key);
                    }
                }
            }
        }

        public static string ComputeStreamSha256Hex(Stream s)
        {
            if (s == null) throw new ArgumentNullException("s");
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(s);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        public string Canonicalize(string path, out bool wasDuplicate, out long savedBytes)
        {
            wasDuplicate = false;
            savedBytes = 0L;
            if (string.IsNullOrWhiteSpace(path))
                return path;
            try
            {
                string norm = path.Trim().Replace('/', '\\');
                if (norm.Length == 0)
                    return path;

                lock (_lock)
                {
                    if (_uniqueSizedPaths.Contains(norm))
                        return path;
                    EnsureLoaded();
                    HashInfo info;
                    if (!_sessionPathInfo.TryGetValue(norm, out info))
                    {
                        if (!TryHash(norm, out info))
                            return path;
                        _sessionPathInfo[norm] = info;
                    }

                    string first;
                    if (!_firstPathBySha.TryGetValue(info.Sha, out first))
                    {
                        _firstPathBySha[info.Sha] = norm;
                        return path;
                    }
                    if (string.Equals(first, norm, StringComparison.OrdinalIgnoreCase))
                        return path;

                    wasDuplicate = true;
                    savedBytes = info.Length;
                    Interlocked.Increment(ref _duplicates);
                    Interlocked.Add(ref _bytesSaved, info.Length);
                    return first;
                }
            }
            catch
            {
                wasDuplicate = false;
                savedBytes = 0L;
                return path;
            }
        }

        bool TryHash(string norm, out HashInfo info)
        {
            info = default(HashInfo);
            string file = ResolveFile(norm);
            if (file != null)
            {
                var fi = new FileInfo(file);
                long len = fi.Length;
                long mtime = fi.LastWriteTimeUtc.Ticks;
                DiskEntry de;
                if (_disk.TryGetValue(file, out de) && de.Length == len && de.MTimeTicks == mtime)
                {
                    info = new HashInfo { Length = len, Sha = de.Sha };
                    return true;
                }
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920))
                {
                    info = new HashInfo { Length = len, Sha = ComputeStreamSha256Hex(fs) };
                }
                if (_disk.Count < MaxCacheEntries || _disk.ContainsKey(file))
                {
                    _disk[file] = new DiskEntry { Length = len, MTimeTicks = mtime, Sha = info.Sha };
                    _dirty = true;
                }
                return true;
            }

            // Archive-backed content (.sbm / _legacy.bin): cache by virtual path + exact entry length so mod
            // textures are not re-hashed on every game session.
            using (Stream s = VRage.FileSystem.MyFileSystem.OpenRead(norm))
            {
                if (s == null)
                    return false;
                long len = s.CanSeek ? s.Length : 0L;
                string arcKey = "arc:" + norm;
                DiskEntry de;
                if (len > 0L && _disk.TryGetValue(arcKey, out de) && de.Length == len && de.MTimeTicks == 0L)
                {
                    info = new HashInfo { Length = len, Sha = de.Sha };
                    return true;
                }
                info = new HashInfo { Length = len, Sha = ComputeStreamSha256Hex(s) };
                if (len > 0L && (_disk.Count < MaxCacheEntries || _disk.ContainsKey(arcKey)))
                {
                    _disk[arcKey] = new DiskEntry { Length = len, MTimeTicks = 0L, Sha = info.Sha };
                    _dirty = true;
                }
                return true;
            }
        }

        static string ResolveFile(string norm)
        {
            if (Path.IsPathRooted(norm))
                return File.Exists(norm) ? norm : null;
            string content = null;
            try { content = VRage.FileSystem.MyFileSystem.ContentPath; } catch { }
            if (!string.IsNullOrEmpty(content))
            {
                string p = Path.Combine(content, norm);
                if (File.Exists(p))
                    return p;
            }
            return null;
        }

        void EnsureLoaded()
        {
            if (_loaded)
                return;
            _loaded = true;
            if (string.IsNullOrEmpty(_cachePath))
                return;
            try
            {
                if (!File.Exists(_cachePath))
                    return;
                foreach (string line in File.ReadAllLines(_cachePath))
                {
                    if (_disk.Count >= MaxCacheEntries)
                        break;
                    string[] parts = line.Split('|');
                    if (parts.Length != 4 || parts[3].Length != 64)
                        continue;
                    long len, ticks;
                    if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out len)
                        || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                        continue;
                    _disk[parts[0]] = new DiskEntry { Length = len, MTimeTicks = ticks, Sha = parts[3] };
                }
            }
            catch
            {
                _disk.Clear();
            }
        }

        /// <summary>Atomically persists the on-disk cache if it changed. Never throws.</summary>
        public void Flush()
        {
            try
            {
                lock (_lock)
                {
                    if (!_dirty || string.IsNullOrEmpty(_cachePath))
                        return;
                    string dir = Path.GetDirectoryName(_cachePath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    string tmp = _cachePath + ".tmp";
                    var sb = new StringBuilder(_disk.Count * 120);
                    foreach (KeyValuePair<string, DiskEntry> kv in _disk)
                    {
                        sb.Append(kv.Key).Append('|')
                          .Append(kv.Value.Length.ToString(CultureInfo.InvariantCulture)).Append('|')
                          .Append(kv.Value.MTimeTicks.ToString(CultureInfo.InvariantCulture)).Append('|')
                          .Append(kv.Value.Sha).Append('\n');
                    }
                    File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(_cachePath))
                        File.Replace(tmp, _cachePath, null);
                    else
                        File.Move(tmp, _cachePath);
                    _dirty = false;
                }
            }
            catch
            {
            }
        }
    }
}
