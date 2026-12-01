using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WtSynth.Core;

/// <summary>
/// Multi-source Donor Pool: indexes one or more War Thunder online directories
/// (and/or previous WOP directories) by relative path AND content fingerprint (size + quickHash),
/// enabling instant path reuse and cross-path content-addressed recovery.
/// </summary>
public sealed class DonorPool
{
    private readonly List<DonorSourceInfo> _sources = new();
    private readonly Dictionary<string, List<DonorFileRecord>> _byWopRelPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(long Size, string QuickHash), List<DonorFileRecord>> _byQuickSig = new();
    private readonly ConcurrentDictionary<string, string> _verifiedShaCache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<DonorSourceInfo> Sources => _sources;

    public bool HasRelPath(string wopRelPath) => _byWopRelPath.ContainsKey(wopRelPath);

    /// <summary>Automatically discovers War Thunder installations from Steam libraries and common paths.</summary>
    public static List<string> AutoDiscoverWarThunderDirectories()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Common Steam library paths across drives (fixed & removable SSDs/USB drives)
        foreach (var drive in DriveInfo.GetDrives())
        {
            string root;
            try
            {
                if (!drive.IsReady || (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable))
                    continue;
                root = drive.RootDirectory.FullName;
            }
            catch { continue; }
            string[] candidates =
            [
                Path.Combine(root, "SteamLibrary", "steamapps", "common", "War Thunder"),
                Path.Combine(root, "Program Files (x86)", "Steam", "steamapps", "common", "War Thunder"),
                Path.Combine(root, "Steam", "steamapps", "common", "War Thunder"),
                Path.Combine(root, "Games", "War Thunder"),
                Path.Combine(root, "War Thunder"),
                Path.Combine(root, "WarThunder")
            ];
            foreach (string c in candidates)
            {
                if (IsValidWarThunderClientDir(c))
                    found.Add(Path.GetFullPath(c));
            }
        }

        // 2. Parse Steam libraryfolders.vdf if present
        string[] vdfCandidates =
        [
            @"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf",
            @"C:\Steam\steamapps\libraryfolders.vdf"
        ];
        foreach (string vdf in vdfCandidates)
        {
            if (!File.Exists(vdf)) continue;
            try
            {
                string txt = File.ReadAllText(vdf, Encoding.UTF8);
                foreach (Match m in Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\""))
                {
                    string libPath = m.Groups[1].Value.Replace(@"\\", @"\");
                    string wt = Path.Combine(libPath, "steamapps", "common", "War Thunder");
                    if (IsValidWarThunderClientDir(wt))
                        found.Add(Path.GetFullPath(wt));
                }
            }
            catch { }
        }

        return found.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsValidWarThunderClientDir(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        return File.Exists(Path.Combine(dir, "win64", "aces.exe"))
            || File.Exists(Path.Combine(dir, "aces.vromfs.bin"));
    }

    public static string? DetectClientVersion(string clientDir)
    {
        string yup = Path.Combine(clientDir, "warthunder.yup");
        if (File.Exists(yup))
        {
            try
            {
                using var fs = File.OpenRead(yup);
                byte[] buf = new byte[Math.Min(65536, fs.Length)];
                int r = fs.Read(buf, 0, buf.Length);
                string ascii = Encoding.ASCII.GetString(buf, 0, r);
                var m = Regex.Match(ascii, @"\b(2\.\d{2}\.\d+\.\d+)\b");
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
        }

        string contentDir = Path.Combine(clientDir, "content");
        if (Directory.Exists(contentDir))
        {
            foreach (string vf in Directory.EnumerateFiles(contentDir, "*.ver").Take(10))
            {
                try
                {
                    string txt = File.ReadAllText(vf).Trim();
                    var m = Regex.Match(txt, @"\b(2\.\d{2}\.\d+\.\d+)\b");
                    if (m.Success) return m.Groups[1].Value;
                }
                catch { }
            }
        }
        return null;
    }

    public async Task AddDonorDirectoryAsync(
        string directoryPath,
        string? label = null,
        string? cacheFilePath = null,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        string root = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Donor directory not found: {root}");

        bool isWopRoot = Directory.Exists(Path.Combine(root, "client"))
            && (File.Exists(Path.Combine(root, "WarThunderOffline.exe"))
                || Directory.Exists(Path.Combine(root, "backend"))
                || Directory.Exists(Path.Combine(root, "data")));
        string clientRoot = isWopRoot ? Path.Combine(root, "client") : root;

        // Load optional persistent quickHash cache (keyed by fullPath -> {size, mtime, quickHash, sha256})
        var cachedMap = LoadCache(cacheFilePath);
        var updatedCache = new ConcurrentDictionary<string, CachedFileFingerprint>(cachedMap, StringComparer.OrdinalIgnoreCase);

        var fileList = new List<(string WopRelPath, string FullPath, long Size, long MtimeTicks)>();
        if (isWopRoot)
        {
            EnumerateWopDonor(root, root, fileList);
        }
        else
        {
            EnumerateOnlineDonor(root, root, fileList);
        }

        int total = fileList.Count;
        long totalBytes = fileList.Sum(x => x.Size);
        int done = 0;
        long bytesDone = 0;
        string volRoot = Path.GetPathRoot(root) ?? "";
        var records = new DonorFileRecord[total];
        int degree = maxParallelism > 0 ? maxParallelism : Math.Clamp(Environment.ProcessorCount, 4, 12);

        await Parallel.ForEachAsync(
            Enumerable.Range(0, total),
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
            (idx, _) =>
            {
                var (wopRel, fullPath, size, mtime) = fileList[idx];
                string qHash;
                string? sha = null;
                if (cachedMap.TryGetValue(fullPath, out var hit) && hit.Size == size && hit.MtimeTicks == mtime)
                {
                    qHash = hit.QuickHash;
                    sha = hit.Sha256;
                }
                else
                {
                    qHash = Hashing.ComputeQuickHash(fullPath, size);
                    updatedCache[fullPath] = new CachedFileFingerprint
                    {
                        Size = size,
                        MtimeTicks = mtime,
                        QuickHash = qHash,
                        Sha256 = null
                    };
                }

                records[idx] = new DonorFileRecord
                {
                    FullPath = fullPath,
                    RelPath = wopRel,
                    Size = size,
                    LastWriteUtcTicks = mtime,
                    QuickHash = qHash,
                    Sha256 = sha,
                    VolumeRoot = volRoot
                };

                int c = Interlocked.Increment(ref done);
                long b = Interlocked.Add(ref bytesDone, size);
                if (c % 200 == 0 || c == total)
                {
                    progress?.Report(new ProgressUpdate("scan_donor", c, total, b, totalBytes, wopRel));
                }
                return ValueTask.CompletedTask;
            });

        foreach (var rec in records)
        {
            if (!_byWopRelPath.TryGetValue(rec.RelPath, out var listByPath))
            {
                listByPath = new List<DonorFileRecord>();
                _byWopRelPath[rec.RelPath] = listByPath;
            }
            listByPath.Add(rec);

            if (rec.Size > 0)
            {
                var sig = (rec.Size, rec.QuickHash);
                if (!_byQuickSig.TryGetValue(sig, out var listBySig))
                {
                    listBySig = new List<DonorFileRecord>();
                    _byQuickSig[sig] = listBySig;
                }
                listBySig.Add(rec);
            }
        }

        _sources.Add(new DonorSourceInfo
        {
            Label = label ?? Path.GetFileName(root),
            RootPath = root,
            DetectedVersion = DetectClientVersion(clientRoot),
            IsWopRoot = isWopRoot,
            HasContentHq = Directory.Exists(Path.Combine(clientRoot, "content.hq")),
            FileCount = records.Length,
            TotalBytes = totalBytes
        });

        if (!string.IsNullOrEmpty(cacheFilePath))
        {
            SaveCache(cacheFilePath, updatedCache);
        }
    }

    /// <summary>
    /// Finds a matching donor file for a recipe entry:
    /// 1) Direct path match (same size + quickHash, optionally verifying full SHA-256)
    /// 2) Cross-path content-addressed match by (size, quickHash)
    /// Prefers donors on the same drive volume as targetVolumeRoot to maximize NTFS hardlinks!
    /// </summary>
    public (DonorFileRecord? Match, bool ByContentAddress) FindBestMatch(
        RecipeFileEntry entry,
        string? targetVolumeRoot,
        bool verifyFullSha256 = false)
    {
        // 1. Direct path match
        if (_byWopRelPath.TryGetValue(entry.RelPath, out var pathCandidates))
        {
            var matched = pathCandidates
                .Where(c => c.Size == entry.Size && c.QuickHash.Equals(entry.QuickHash, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => SameVolume(c.VolumeRoot, targetVolumeRoot))
                .ToList();

            foreach (var cand in matched)
            {
                if (!verifyFullSha256 || VerifyCandidateSha256(cand, entry.Sha256))
                    return (cand, false);
            }
        }

        // 2. Content-addressed recovery across different paths (e.g. wop_26109_*, merged patch/, infantry mirrors)
        if (entry.Size > 0 && !string.IsNullOrEmpty(entry.QuickHash)
            && _byQuickSig.TryGetValue((entry.Size, entry.QuickHash), out var sigCandidates))
        {
            var ordered = sigCandidates
                .OrderByDescending(c => SameVolume(c.VolumeRoot, targetVolumeRoot))
                .ToList();

            foreach (var cand in ordered)
            {
                // Always verify full SHA-256 on cross-path content-addressed match when small or requested
                if (!verifyFullSha256 && cand.Size > 32 * 1024 * 1024)
                    return (cand, true);
                if (VerifyCandidateSha256(cand, entry.Sha256))
                    return (cand, true);
            }
        }

        return (null, false);
    }

    private bool VerifyCandidateSha256(DonorFileRecord cand, string expectedSha256)
    {
        if (string.IsNullOrEmpty(expectedSha256)) return true;
        if (!string.IsNullOrEmpty(cand.Sha256))
            return cand.Sha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);

        string sha = _verifiedShaCache.GetOrAdd(cand.FullPath, Hashing.ComputeSha256);
        cand.Sha256 = sha;
        return sha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static bool SameVolume(string? volA, string? volB)
        => !string.IsNullOrEmpty(volA) && !string.IsNullOrEmpty(volB)
           && volA.Equals(volB, StringComparison.OrdinalIgnoreCase);

    private static void EnumerateOnlineDonor(
        string onlineRoot,
        string currentDir,
        List<(string WopRelPath, string FullPath, long Size, long MtimeTicks)> output)
    {
        foreach (string file in Directory.EnumerateFiles(currentDir))
        {
            string rel = Path.GetRelativePath(onlineRoot, file).Replace('\\', '/');
            var fi = new FileInfo(file);
            output.Add(($"client/{rel}", file, fi.Length, fi.LastWriteTimeUtc.Ticks));
        }
        foreach (string dir in Directory.EnumerateDirectories(currentDir))
        {
            string rel = Path.GetRelativePath(onlineRoot, dir).Replace('\\', '/');
            if (!rel.Contains('/') && Classification.IgnoredClientTopDirs.Contains(rel)) continue;
            EnumerateOnlineDonor(onlineRoot, dir, output);
        }
    }

    private static void EnumerateWopDonor(
        string wopRoot,
        string currentDir,
        List<(string WopRelPath, string FullPath, long Size, long MtimeTicks)> output)
    {
        foreach (string file in Directory.EnumerateFiles(currentDir))
        {
            string rel = Path.GetRelativePath(wopRoot, file).Replace('\\', '/');
            if (Classification.ShouldExcludeDuringIngest(rel, includePersonalSaves: false)) continue;
            var fi = new FileInfo(file);
            output.Add((rel, file, fi.Length, fi.LastWriteTimeUtc.Ticks));
        }
        foreach (string dir in Directory.EnumerateDirectories(currentDir))
        {
            string relDir = Path.GetRelativePath(wopRoot, dir).Replace('\\', '/');
            if (Classification.ShouldSkipWopDirectory(relDir, includePersonalSaves: false)) continue;
            EnumerateWopDonor(wopRoot, dir, output);
        }
    }

    private sealed class CachedFileFingerprint
    {
        public long Size { get; set; }
        public long MtimeTicks { get; set; }
        public string QuickHash { get; set; } = "";
        public string? Sha256 { get; set; }
    }

    private static Dictionary<string, CachedFileFingerprint> LoadCache(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return new Dictionary<string, CachedFileFingerprint>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var map = JsonSerializer.Deserialize<Dictionary<string, CachedFileFingerprint>>(json);
            return map != null
                ? new Dictionary<string, CachedFileFingerprint>(map, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, CachedFileFingerprint>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, CachedFileFingerprint>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveCache(string path, ConcurrentDictionary<string, CachedFileFingerprint> cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var dict = new Dictionary<string, CachedFileFingerprint>(cache, StringComparer.OrdinalIgnoreCase);
            File.WriteAllText(path, JsonSerializer.Serialize(dict), new UTF8Encoding(false));
        }
        catch { }
    }
}
