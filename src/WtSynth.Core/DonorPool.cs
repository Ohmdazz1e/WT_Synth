using System.Collections.Concurrent;
using System.Runtime.InteropServices;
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
    private string? _lastCacheFilePath;
    private ConcurrentDictionary<string, CachedFileFingerprint>? _activeCache;
    private int _cacheDirty;
    private bool _recheckFileMetadata;

    public IReadOnlyList<DonorSourceInfo> Sources => _sources;

    public bool HasRelPath(string wopRelPath) => _byWopRelPath.ContainsKey(wopRelPath);

    private static readonly HashSet<string> SkippedDriveTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows",
        "$Recycle.Bin",
        "System Volume Information",
        "PerfLogs",
        "Recovery",
        "MSOCache",
        "ProgramData",
        "Users",
        "Config.Msi",
        "Documents and Settings",
        "OneDriveTemp",
        "Intel",
        "AMD",
        "NVIDIA"
    };

    /// <summary>
    /// Automatically discovers War Thunder installations across ALL ready drives (Fixed &amp; Removable),
    /// Windows Registry (Steam + Gaijin Launcher), all Steam libraryfolders.vdf files, and all SteamLibrary folders.
    /// </summary>
    public static List<string> AutoDiscoverWarThunderDirectories()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vdfFilesToParse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steamRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddClientCandidate(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                string trimmed = dir.Trim().Trim('"');
                if (IsValidWarThunderClientDir(trimmed))
                    found.Add(Path.GetFullPath(trimmed));
            }
            catch { }
        }

        void RegisterSteamRoot(string? steamRoot)
        {
            if (string.IsNullOrWhiteSpace(steamRoot)) return;
            try
            {
                string normalized = Path.GetFullPath(steamRoot.Trim().Trim('"'));
                if (!Directory.Exists(normalized)) return;
                if (!steamRoots.Add(normalized)) return;

                TryAddClientCandidate(Path.Combine(normalized, "steamapps", "common", "War Thunder"));
                string vdf1 = Path.Combine(normalized, "steamapps", "libraryfolders.vdf");
                string vdf2 = Path.Combine(normalized, "config", "libraryfolders.vdf");
                if (File.Exists(vdf1)) vdfFilesToParse.Add(vdf1);
                if (File.Exists(vdf2)) vdfFilesToParse.Add(vdf2);
            }
            catch { }
        }

        // 1. Query Windows Registry for Steam & Gaijin/War Thunder installation paths (zero NuGet dependencies)
        if (OperatingSystem.IsWindows())
        {
            RegisterSteamRoot(Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_CURRENT_USER, @"Software\Valve\Steam", "SteamPath"));
            string? steamExe = Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_CURRENT_USER, @"Software\Valve\Steam", "SteamExe");
            if (!string.IsNullOrEmpty(steamExe))
                RegisterSteamRoot(Path.GetDirectoryName(steamExe));

            RegisterSteamRoot(Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"));
            RegisterSteamRoot(Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\Valve\Steam", "InstallPath"));

            // Direct War Thunder / Steam App 236390 / Gaijin Launcher registry entries
            string?[] directRegCandidates =
            [
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 236390", "InstallLocation"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 236390", "InstallLocation"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_CURRENT_USER, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\War Thunder", "InstallLocation"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\War Thunder", "InstallLocation"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\War Thunder", "InstallLocation"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_CURRENT_USER, @"Software\Gaijin\WarThunder", "InstallPath"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_CURRENT_USER, @"Software\Gaijin\WarThunder", "Path"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\WOW6432Node\Gaijin\WarThunder", "InstallPath"),
                Win32RegistryHelper.TryReadString(Win32RegistryHelper.HKEY_LOCAL_MACHINE, @"SOFTWARE\Gaijin\WarThunder", "InstallPath")
            ];
            foreach (string? regPath in directRegCandidates)
                TryAddClientCandidate(regPath);
        }

        // 2. Scan ALL ready drives (Fixed & Removable SSDs/USB drives) for Steam, SteamLibrary, libraryfolders.vdf, and War Thunder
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

            // Check well-known Steam roots on every drive (including non-C: Steam installations)
            RegisterSteamRoot(Path.Combine(root, "Steam"));
            RegisterSteamRoot(Path.Combine(root, "Program Files (x86)", "Steam"));
            RegisterSteamRoot(Path.Combine(root, "Program Files", "Steam"));
            RegisterSteamRoot(Path.Combine(root, "Games", "Steam"));

            // Check direct SteamLibrary and War Thunder paths on every drive
            string[] directCandidates =
            [
                Path.Combine(root, "SteamLibrary", "steamapps", "common", "War Thunder"),
                Path.Combine(root, "Games", "SteamLibrary", "steamapps", "common", "War Thunder"),
                Path.Combine(root, "Games", "War Thunder"),
                Path.Combine(root, "War Thunder"),
                Path.Combine(root, "WarThunder")
            ];
            foreach (string c in directCandidates)
                TryAddClientCandidate(c);

            // Check SteamLibrary\libraryfolders.vdf on every drive
            string rootLibVdf = Path.Combine(root, "SteamLibrary", "libraryfolders.vdf");
            if (File.Exists(rootLibVdf)) vdfFilesToParse.Add(rootLibVdf);

            // Shallow 1-level scan of every drive root to discover custom-named SteamLibrary folders
            // (e.g. D:\MySteamLibrary\steamapps\common\War Thunder, E:\GameLib\SteamLibrary\..., F:\WT_Online)
            try
            {
                foreach (string topDir in Directory.EnumerateDirectories(root))
                {
                    string name = Path.GetFileName(topDir);
                    if (string.IsNullOrEmpty(name) || name.StartsWith('.') || SkippedDriveTopDirs.Contains(name))
                        continue;

                    // Direct client folder at drive root
                    TryAddClientCandidate(topDir);

                    // Any custom Steam library folder at drive root (has steamapps\common\War Thunder)
                    TryAddClientCandidate(Path.Combine(topDir, "steamapps", "common", "War Thunder"));

                    // Nested SteamLibrary / Steam / War Thunder (1 level deeper, e.g. D:\Games\SteamLibrary\...)
                    TryAddClientCandidate(Path.Combine(topDir, "SteamLibrary", "steamapps", "common", "War Thunder"));
                    TryAddClientCandidate(Path.Combine(topDir, "Steam", "steamapps", "common", "War Thunder"));
                    TryAddClientCandidate(Path.Combine(topDir, "War Thunder"));
                    TryAddClientCandidate(Path.Combine(topDir, "WarThunder"));

                    // Also collect any libraryfolders.vdf under top-level Steam / SteamLibrary directories
                    string topVdf1 = Path.Combine(topDir, "steamapps", "libraryfolders.vdf");
                    string topVdf2 = Path.Combine(topDir, "libraryfolders.vdf");
                    string topVdf3 = Path.Combine(topDir, "Steam", "steamapps", "libraryfolders.vdf");
                    if (File.Exists(topVdf1)) vdfFilesToParse.Add(topVdf1);
                    if (File.Exists(topVdf2)) vdfFilesToParse.Add(topVdf2);
                    if (File.Exists(topVdf3)) vdfFilesToParse.Add(topVdf3);
                }
            }
            catch { }
        }

        // 3. Parse ALL discovered Steam libraryfolders.vdf files (supports both modern "path" and legacy numeric keys)
        foreach (string vdf in vdfFilesToParse)
        {
            try
            {
                string txt = File.ReadAllText(vdf, Encoding.UTF8);
                // Modern VDF format: "path"  "D:\\SteamLibrary"
                foreach (Match m in Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
                {
                    string libPath = m.Groups[1].Value.Replace(@"\\", @"\");
                    TryAddClientCandidate(Path.Combine(libPath, "steamapps", "common", "War Thunder"));
                }
                // Legacy VDF format: "1"  "D:\\SteamLibrary"
                foreach (Match m in Regex.Matches(txt, "\"\\d+\"\\s+\"([A-Za-z]:[^\"]+)\""))
                {
                    string libPath = m.Groups[1].Value.Replace(@"\\", @"\");
                    TryAddClientCandidate(Path.Combine(libPath, "steamapps", "common", "War Thunder"));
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
            throw new DirectoryNotFoundException(L.F("core.err.donor_not_found", root));

        bool isWopRoot = Directory.Exists(Path.Combine(root, "client"))
            && (File.Exists(Path.Combine(root, "WarThunderOffline.exe"))
                || Directory.Exists(Path.Combine(root, "backend"))
                || Directory.Exists(Path.Combine(root, "data")));
        string clientRoot = isWopRoot ? Path.Combine(root, "client") : root;

        // Load optional persistent quickHash cache (keyed by fullPath -> {size, mtime, quickHash, sha256})
        var cachedMap = LoadCache(cacheFilePath);
        var updatedCache = new ConcurrentDictionary<string, CachedFileFingerprint>(cachedMap, StringComparer.OrdinalIgnoreCase);
        int cacheChanged = 0;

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
        int degree = maxParallelism > 0 ? maxParallelism : new StorageTopology().ForPath(root).SeekPenalty == true
            ? 1 : Math.Clamp(Environment.ProcessorCount, 4, 12);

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
                    Interlocked.Exchange(ref cacheChanged, 1);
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
            _lastCacheFilePath = cacheFilePath;
            _activeCache = updatedCache;
            if (PruneStaleCacheEntries(updatedCache) || cacheChanged != 0)
                SaveCache(cacheFilePath, updatedCache);
            Interlocked.Exchange(ref _cacheDirty, 0);
        }
    }

    /// <summary>
    /// Flushes any newly computed full SHA-256 digests back to the persistent donor cache file.
    /// Safe to call after planning / content-addressed matching.
    /// </summary>
    public void FlushCache()
    {
        if (string.IsNullOrEmpty(_lastCacheFilePath) || _activeCache == null)
            return;
        if (Interlocked.Exchange(ref _cacheDirty, 0) == 0)
            return;
        SaveCache(_lastCacheFilePath, _activeCache);
    }

    internal string? FindScannedQuickHash(string relative, FileInfo file)
    {
        if (!_byWopRelPath.TryGetValue(relative, out var candidates)) return null;
        return candidates.FirstOrDefault(candidate => candidate.FullPath.Equals(file.FullName, StringComparison.OrdinalIgnoreCase)
            && candidate.Size == file.Length && candidate.LastWriteUtcTicks == file.LastWriteTimeUtc.Ticks)?.QuickHash;
    }

    public void RecheckFileMetadataOnMatch() => _recheckFileMetadata = true;

    private bool IsCurrent(DonorFileRecord candidate)
    {
        if (!_recheckFileMetadata) return true;
        var file = new FileInfo(candidate.FullPath);
        return file.Exists && file.Length == candidate.Size && file.LastWriteTimeUtc.Ticks == candidate.LastWriteUtcTicks;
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
                if (IsCurrent(cand) && (!verifyFullSha256 || VerifyCandidateSha256(cand, entry.Sha256)))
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
                if (!IsCurrent(cand)) continue;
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

        // Write verified SHA-256 back into the in-memory cache so future runs skip re-hashing
        if (_activeCache != null)
        {
            _activeCache[cand.FullPath] = new CachedFileFingerprint
            {
                Size = cand.Size,
                MtimeTicks = cand.LastWriteUtcTicks,
                QuickHash = cand.QuickHash,
                Sha256 = sha
            };
            Interlocked.Exchange(ref _cacheDirty, 1);
        }

        return sha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static bool SameVolume(string? volA, string? volB)
        => !string.IsNullOrEmpty(volA) && !string.IsNullOrEmpty(volB)
           && volA.Equals(volB, StringComparison.OrdinalIgnoreCase);

    internal static void EnumerateOnlineDonor(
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
            if (InstancePaths.Comparer.Equals(Path.GetFileName(dir), InstancePaths.Storage)) continue;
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

    private static bool PruneStaleCacheEntries(ConcurrentDictionary<string, CachedFileFingerprint> cache)
    {
        if (cache.Count == 0) return false;
        bool changed = false;

        // Only prune missing files on currently mounted/ready drives so unplugged external SSD caches are preserved
        var readyRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady)
                    readyRoots.Add(d.RootDirectory.FullName);
            }
            catch { }
        }

        foreach (var key in cache.Keys)
        {
            try
            {
                string? root = Path.GetPathRoot(key);
                if (!string.IsNullOrEmpty(root) && readyRoots.Contains(root) && !File.Exists(key))
                {
                    changed |= cache.TryRemove(key, out _);
                }
            }
            catch { }
        }
        return changed;
    }

    private static void SaveCache(string path, ConcurrentDictionary<string, CachedFileFingerprint> cache)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var dict = new Dictionary<string, CachedFileFingerprint>(cache, StringComparer.OrdinalIgnoreCase);
            string tmpPath = fullPath + $".{Environment.ProcessId}.tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(dict), new UTF8Encoding(false));
            File.Move(tmpPath, fullPath, overwrite: true);
        }
        catch { }
    }
}

/// <summary>
/// Minimal zero-dependency Windows Registry string reader via advapi32.dll P/Invoke.
/// </summary>
internal static class Win32RegistryHelper
{
    internal static readonly nint HKEY_CURRENT_USER = unchecked((nint)0x80000001);
    internal static readonly nint HKEY_LOCAL_MACHINE = unchecked((nint)0x80000002);

    private const uint KEY_READ = 0x20019;
    private const uint KEY_WOW64_64KEY = 0x0100;
    private const uint KEY_WOW64_32KEY = 0x0200;
    private const uint REG_SZ = 1;
    private const uint REG_EXPAND_SZ = 2;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(nint hKey, string lpValueName, nint lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint hKey);

    internal static string? TryReadString(nint rootKey, string subKey, string valueName)
    {
        if (!OperatingSystem.IsWindows()) return null;
        return TryReadWithAccess(rootKey, subKey, valueName, KEY_READ | KEY_WOW64_64KEY)
            ?? TryReadWithAccess(rootKey, subKey, valueName, KEY_READ | KEY_WOW64_32KEY);
    }

    private static string? TryReadWithAccess(nint rootKey, string subKey, string valueName, uint access)
    {
        nint hKey = 0;
        try
        {
            if (RegOpenKeyExW(rootKey, subKey, 0, access, out hKey) != 0 || hKey == 0)
                return null;

            uint size = 0;
            if (RegQueryValueExW(hKey, valueName, 0, out uint type, null, ref size) != 0 || size == 0)
                return null;
            if (type != REG_SZ && type != REG_EXPAND_SZ)
                return null;

            byte[] buf = new byte[size];
            if (RegQueryValueExW(hKey, valueName, 0, out type, buf, ref size) != 0)
                return null;

            string raw = Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
            if (type == REG_EXPAND_SZ)
                raw = Environment.ExpandEnvironmentVariables(raw);
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hKey != 0) RegCloseKey(hKey);
        }
    }
}
