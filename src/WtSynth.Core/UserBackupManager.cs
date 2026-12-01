using System.IO.Compression;
using System.Text.Json;

namespace WtSynth.Core;

[Flags]
public enum BackupScope
{
    None = 0, Saves = 1, OfflineNativeSaves = 2, ClientConfig = 4, Mods = 8,
    UserSkins = 16, UserMissions = 32, Replays = 64, Screenshots = 128,
    Default = Saves | OfflineNativeSaves | ClientConfig | Mods,
    All = Default | UserSkins | UserMissions | Replays | Screenshots
}

public enum BackupTrigger { Manual, PreUpgrade, PreRestore }

public sealed record BackupOptions(BackupScope Scopes = BackupScope.Default, IReadOnlyCollection<string>? Accounts = null,
    string? Output = null, string? Note = null, BackupTrigger Trigger = BackupTrigger.Manual,
    bool Pinned = false, bool AllowRunning = false);
public sealed record BackupRestoreOptions(BackupScope? Scopes = null, IReadOnlyCollection<string>? Accounts = null,
    bool CleanSelectedScopes = false, bool SafetyBackup = true, IReadOnlyCollection<string>? ExpectedRemovals = null);
public sealed record BackupFileEntry(string Path, BackupScope Scope, long Size, string Sha256, long LastWriteUtcTicks);
public sealed record BackupManifest(int SchemaVersion, string BackupId, DateTimeOffset CreatedAtUtc, BackupTrigger Trigger,
    string? Note, bool Pinned, string? WopVersion, string? RecipeId, string? EngineVersion, BackupScope IncludedScopes,
    string[]? Accounts, BackupFileEntry[] Files);
public sealed record BackupInfo(string Path, long ArchiveBytes, BackupManifest Manifest);
public sealed record BackupScopeInfo(BackupScope Scope, int FileCount, long TotalBytes);
public sealed record BackupScan(IReadOnlyList<BackupScopeInfo> Scopes, IReadOnlyList<string> Accounts);
public sealed record BackupDifference(string Path, string Status);
public sealed record BackupRestoreResult(int Restored, int Removed, string? SafetyBackupPath);

public static class UserBackupManager
{
    private const string ManifestName = "wtbackup_manifest.json";
    private const string ActiveSave = "data/active-save.txt";
    private const string Config = "client/config.blk";
    private static readonly (BackupScope Scope, string Path, bool SingleFile)[] Locations =
    [
        (BackupScope.Saves, "Save", false), (BackupScope.Saves, ActiveSave, true),
        (BackupScope.OfflineNativeSaves, "client/offline-native/Saves", false), (BackupScope.ClientConfig, Config, true),
        (BackupScope.Mods, "Mod", false), (BackupScope.UserSkins, "client/UserSkins", false),
        (BackupScope.UserMissions, "client/UserMissions", false), (BackupScope.Replays, "client/Replays", false),
        (BackupScope.Replays, "client/ReplayHits", false), (BackupScope.Screenshots, "client/Screenshots", false)
    ];

    public static BackupScan Scan(string wopDir)
    {
        string root = InstancePaths.Root(wopDir);
        string save = InstancePaths.Resolve(root, "Save");
        var accounts = Directory.Exists(save) ? Directory.EnumerateDirectories(save)
            .Select(path => { InstancePaths.RejectReparsePoint(path); return Path.GetFileName(path); })
            .Order(InstancePaths.Comparer).ToArray() : [];
        var files = Collect(root, BackupScope.All, null).ToArray();
        var scopes = Locations.Select(x => x.Scope).Distinct().Select(scope =>
        {
            var items = files.Where(f => f.Scope == scope).ToArray();
            return new BackupScopeInfo(scope, items.Length, items.Sum(f => new FileInfo(InstancePaths.Resolve(root, f.Path)).Length));
        }).ToArray();
        return new BackupScan(scopes, accounts);
    }

    public static async Task<BackupInfo> CreateAsync(string wopDir, BackupOptions? options = null,
        IProgress<ProgressUpdate>? progress = null, CancellationToken ct = default)
    {
        options ??= new BackupOptions();
        using var instance = InstanceTransaction.Open(wopDir);
        if (!options.AllowRunning || instance.HasPending) SystemGuards.EnsureNoLockingProcesses(instance.Root);
        await instance.RecoverAsync();
        return await CreateAsync(instance, options, progress, ct);
    }

    internal static async Task<BackupInfo> CreateAsync(InstanceTransaction instance, BackupOptions options,
        IProgress<ProgressUpdate>? progress, CancellationToken ct)
    {
        if (options.Scopes == BackupScope.None || (options.Scopes & ~BackupScope.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Select at least one supported backup scope.");
        var accounts = AccountSet(options.Accounts);
        var files = Collect(instance.Root, options.Scopes, accounts).OrderBy(file => file.Path, InstancePaths.Comparer).ToArray();
        var now = DateTimeOffset.UtcNow;
        string id = Guid.NewGuid().ToString("N");
        string name = $"wtbackup_{now:yyyyMMdd_HHmmss}_{id[..8]}.wtbackup";
        string path = options.Output == null
            ? Path.Combine(BackupDirectory(instance.Root), name)
            : Path.GetExtension(options.Output).Equals(".wtbackup", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFullPath(options.Output) : Path.Combine(Path.GetFullPath(options.Output), name);
        string outputDirectory = InstancePaths.Root(Path.GetDirectoryName(path)!);
        InstancePaths.RejectReparsePoint(path);
        if (File.Exists(path)) throw new IOException($"A backup already exists at {path}");
        string relative = InstancePaths.Relative(instance.Root, path);
        if (!relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative) && ScopeFor(relative) != BackupScope.None)
            throw new IOException("Choose a backup location outside the user asset directories.");
        if (relative.StartsWith(".wtsynth/", StringComparison.OrdinalIgnoreCase)
            && !relative.StartsWith(".wtsynth/backups/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a backup location outside the instance recovery data.");

        var sources = files.Select(f => (f.Path, f.Scope, Info: new FileInfo(InstancePaths.Resolve(instance.Root, f.Path)))).ToArray();
        long total = sources.Sum(f => f.Info.Length);
        FileSystemHelper.EnsureSufficientDiskSpace(outputDirectory, total, "backup");
        Directory.CreateDirectory(outputDirectory);
        string temp = Path.Combine(outputDirectory, $".{id}.wtbackup.tmp");
        BackupManifest manifest;
        try
        {
            await using (var archiveFile = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var archive = new ZipArchive(archiveFile, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entries = new List<BackupFileEntry>();
                    long bytes = 0;
                    foreach (var file in sources)
                    {
                        ct.ThrowIfCancellationRequested();
                        string extension = file.Info.Extension.ToLowerInvariant();
                        var level = extension is ".zip" or ".7z" or ".png" or ".jpg" or ".dds"
                            ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
                        var entry = archive.CreateEntry("payload/" + file.Path, level);
                        await using var source = File.OpenRead(file.Info.FullName);
                        await using var output = entry.Open();
                        long size = file.Info.Length;
                        string hash = await InstancePaths.CopyAndHashAsync(source, output, size, ct);
                        entries.Add(new BackupFileEntry(file.Path, file.Scope, size, hash, file.Info.LastWriteTimeUtc.Ticks));
                        bytes += size;
                        progress?.Report(new ProgressUpdate("backup_create", entries.Count, sources.Length, bytes, total, file.Path));
                    }

                    var (version, recipe) = ReadReceipt(instance.Root);
                    manifest = new BackupManifest(1, id, now, options.Trigger, options.Note, options.Pinned,
                        version, recipe, typeof(UserBackupManager).Assembly.GetName().Version?.ToString(),
                        options.Scopes, accounts?.Order(InstancePaths.Comparer).ToArray(), entries.ToArray());
                    await using var metadata = archive.CreateEntry(ManifestName).Open();
                    await JsonSerializer.SerializeAsync(metadata, manifest, RecipeSerializer.JsonOptions, ct);
                }
                archiveFile.Flush(flushToDisk: true);
            }
            await VerifyAsync(temp, progress, ct);
            ct.ThrowIfCancellationRequested();
            InstancePaths.MoveNewFile(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }

        if (options.Trigger != BackupTrigger.Manual && options.Output == null)
        {
            try { PruneDirectory(BackupDirectory(instance.Root), 10, null, false, false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new BackupInfo(path, new FileInfo(path).Length, manifest);
    }

    public static BackupInfo Inspect(string path)
    {
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        return new BackupInfo(Path.GetFullPath(path), file.Length, ReadArchive(zip).Manifest);
    }

    public static async Task VerifyAsync(string path, IProgress<ProgressUpdate>? progress = null, CancellationToken ct = default)
    {
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var (manifest, entries) = ReadArchive(zip);
        long total = manifest.Files.Sum(f => f.Size);
        long complete = 0;
        int count = 0;
        foreach (var item in manifest.Files)
        {
            await ReadPayloadAsync(entries[item.Path], item, null, ct);
            complete += item.Size;
            progress?.Report(new ProgressUpdate("backup_verify", ++count, manifest.Files.Length, complete, total, item.Path));
        }
    }

    public static async Task<BackupDifference[]> DiffAsync(string path, string wopDir, BackupRestoreOptions? options = null,
        CancellationToken ct = default)
    {
        var info = Inspect(path);
        using var instance = InstanceTransaction.Open(wopDir);
        if (instance.HasPending) throw new InvalidOperationException("Recover the interrupted operation first.");
        var (selected, local) = SelectFiles(info.Manifest, instance.Root, options ?? new BackupRestoreOptions());
        var diffs = new List<BackupDifference>();
        foreach (var item in selected)
        {
            ct.ThrowIfCancellationRequested();
            string target = InstancePaths.Resolve(instance.Root, item.Path);
            string status = !local.Remove(item.Path) ? "missing"
                : await InstancePaths.HashAsync(target, ct) == item.Sha256 ? "unchanged" : "changed";
            diffs.Add(new BackupDifference(item.Path, status));
        }
        diffs.AddRange(local.Order(InstancePaths.Comparer).Select(rel => new BackupDifference(rel, "local-only")));
        return diffs.ToArray();
    }

    public static async Task<BackupRestoreResult> RestoreAsync(string path, string wopDir, BackupRestoreOptions? options = null,
        IProgress<ProgressUpdate>? progress = null, CancellationToken ct = default)
    {
        options ??= new BackupRestoreOptions();
        using var instance = InstanceTransaction.Open(wopDir);
        SystemGuards.EnsureNoLockingProcesses(instance.Root);
        await instance.RecoverAsync();
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var (manifest, entries) = ReadArchive(zip);
        var (selected, local) = SelectFiles(manifest, instance.Root, options);
        local.ExceptWith(selected.Select(item => item.Path));
        string[] removals = options.CleanSelectedScopes ? local.ToArray() : [];
        if (options.ExpectedRemovals != null && !new HashSet<string>(options.ExpectedRemovals, InstancePaths.Comparer).SetEquals(removals))
            throw new InvalidOperationException("The files marked for deletion changed after the preview. Review the restore again.");
        if (selected.Length == 0 && removals.Length == 0) return new BackupRestoreResult(0, 0, null);

        string? safety = null;
        long total = selected.Sum(item => item.Size);
        await instance.PrepareAsync("User backup restore", selected.Select(item => item.Path).Concat(removals),
            [], null, total, ct);
        try
        {
            var replacements = new List<(BackupFileEntry Item, string Staged)>();
            foreach (var item in selected)
            {
                string staged = instance.WorkFile();
                await using (var destination = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await ReadPayloadAsync(entries[item.Path], item, destination, ct);
                    destination.Flush(flushToDisk: true);
                }
                File.SetLastWriteTimeUtc(staged, new DateTime(item.LastWriteUtcTicks, DateTimeKind.Utc));
                replacements.Add((item, staged));
            }

            if (options.SafetyBackup)
            {
                var (scopes, accounts) = Selection(manifest, options);
                safety = (await CreateAsync(instance, new BackupOptions(scopes, accounts, Trigger: BackupTrigger.PreRestore),
                    progress, ct)).Path;
            }

            long bytes = 0;
            int done = 0;
            ct.ThrowIfCancellationRequested();
            instance.StartWriting();
            foreach (string relative in removals)
            {
                ct.ThrowIfCancellationRequested();
                InstancePaths.DeleteFile(InstancePaths.Resolve(instance.Root, relative));
            }
            foreach (var (item, staged) in replacements)
            {
                ct.ThrowIfCancellationRequested();
                InstancePaths.Replace(staged, InstancePaths.Resolve(instance.Root, item.Path));
                bytes += item.Size;
                progress?.Report(new ProgressUpdate("backup_restore", ++done, selected.Length, bytes, total, item.Path));
            }
            await instance.CommitAsync(false, ct);
            return new BackupRestoreResult(selected.Length, removals.Length, safety);
        }
        catch
        {
            await instance.AbortAsync();
            throw;
        }
    }

    public static BackupInfo[] List(string wopOrBackupDir) => ListDirectory(ResolveRepository(wopOrBackupDir));

    public static string[] Prune(string wopOrBackupDir, int keep = 10, long? maxBytes = null, bool includeManual = false,
        bool dryRun = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keep);
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        string root = InstancePaths.Root(wopOrBackupDir);
        string repository = ResolveRepository(root);
        using var instance = InstancePaths.Comparer.Equals(repository, root) ? null : InstanceTransaction.Open(root);
        if (instance?.HasPending == true) throw new InvalidOperationException("Recover the interrupted operation first.");
        return PruneDirectory(repository, keep, maxBytes, includeManual, dryRun);
    }

    public static void Delete(string path)
    {
        path = Path.GetFullPath(path);
        InstancePaths.Root(Path.GetDirectoryName(path)!);
        InstancePaths.RejectReparsePoint(path);
        _ = Inspect(path);
        File.Delete(path);
    }

    public static string BackupDirectory(string wopDir) =>
        InstancePaths.Resolve(InstancePaths.Root(wopDir), ".wtsynth/backups", internalPath: true);

    private static string ResolveRepository(string directory)
    {
        string root = InstancePaths.Root(directory);
        return Directory.Exists(Path.Combine(root, InstancePaths.Storage)) || Directory.Exists(Path.Combine(root, "client"))
            || Directory.Exists(Path.Combine(root, "Save")) ? BackupDirectory(root) : root;
    }

    private static BackupInfo[] ListDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        var backups = new List<BackupInfo>();
        foreach (string file in Directory.EnumerateFiles(directory, "*.wtbackup"))
        {
            InstancePaths.RejectReparsePoint(file);
            try { backups.Add(Inspect(file)); }
            catch (InvalidDataException) { }
            catch (JsonException) { }
            catch (FileNotFoundException) { }
        }
        return backups.OrderByDescending(item => item.Manifest.CreatedAtUtc)
            .ThenByDescending(item => item.Manifest.BackupId).ToArray();
    }

    private static string[] PruneDirectory(string directory, int keep, long? maxBytes, bool includeManual, bool dryRun)
    {
        var eligible = ListDirectory(directory)
            .Where(item => !item.Manifest.Pinned && (includeManual || item.Manifest.Trigger != BackupTrigger.Manual)).ToArray();
        var removals = new List<string>();
        long bytes = 0;
        for (int index = 0; index < eligible.Length; index++)
        {
            var item = eligible[index];
            if (index >= keep || (maxBytes != null && item.ArchiveBytes > maxBytes - bytes))
                removals.Add(item.Path);
            else
                bytes = checked(bytes + item.ArchiveBytes);
        }
        if (!dryRun) foreach (string path in removals) File.Delete(path);
        return removals.ToArray();
    }

    private static (BackupFileEntry[] Files, HashSet<string> Local) SelectFiles(BackupManifest manifest, string root,
        BackupRestoreOptions options)
    {
        var (scopes, accounts) = Selection(manifest, options);
        var files = manifest.Files.Where(item => (scopes & item.Scope) != 0 && InAccountSelection(item.Path, accounts)).ToArray();
        var local = Collect(root, scopes, accounts).Select(item => item.Path).ToHashSet(InstancePaths.Comparer);
        return (files, local);
    }

    private static (BackupScope Scopes, HashSet<string>? Accounts) Selection(BackupManifest manifest, BackupRestoreOptions options)
    {
        var accounts = AccountSet(options.Accounts);
        var archivedAccounts = AccountSet(manifest.Accounts);
        if (accounts != null && archivedAccounts != null) accounts.IntersectWith(archivedAccounts);
        var scopes = options.Scopes ?? (accounts == null ? BackupScope.All : BackupScope.Saves);
        if (scopes == BackupScope.None || (scopes & ~BackupScope.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Select at least one supported restore scope.");
        return (scopes & manifest.IncludedScopes, accounts ?? archivedAccounts);
    }

    private static HashSet<string>? AccountSet(IReadOnlyCollection<string>? accounts)
    {
        if (accounts == null) return null;
        foreach (string account in accounts)
        {
            InstancePaths.ValidateRelative(account);
            if (account.Contains('/')) throw new InvalidDataException($"Invalid backup account: {account}");
        }
        return accounts.ToHashSet(InstancePaths.Comparer);
    }

    private static bool InAccountSelection(string path, HashSet<string>? accounts)
    {
        if (accounts == null) return true;
        if (InstancePaths.Comparer.Equals(path, ActiveSave)) return false;
        if (!path.StartsWith("Save/", StringComparison.OrdinalIgnoreCase)) return true;
        int delimiter = path.IndexOf('/', 5);
        return delimiter > 5 && accounts.Contains(path[5..delimiter]);
    }

    private static IEnumerable<(string Path, BackupScope Scope)> Collect(string root, BackupScope scopes, HashSet<string>? accounts)
    {
        foreach (var (scope, relative, singleFile) in Locations)
        {
            if ((scopes & scope) == 0 || (singleFile && !InAccountSelection(relative, accounts))) continue;
            string path = InstancePaths.Resolve(root, relative);
            if (singleFile)
            {
                if (File.Exists(path)) yield return (relative, scope);
                continue;
            }
            IEnumerable<string> files = scope == BackupScope.Saves && accounts != null
                ? accounts.SelectMany(account => InstancePaths.Tree(InstancePaths.Resolve(root, $"Save/{account}")))
                : InstancePaths.Tree(path);
            foreach (string file in files)
            {
                string rel = InstancePaths.Relative(root, file);
                if (ScopeFor(rel) == scope) yield return (InstancePaths.ValidateRelative(rel), scope);
            }
        }
    }

    private static BackupScope ScopeFor(string path)
    {
        foreach (var (scope, root, singleFile) in Locations)
        {
            if (singleFile ? InstancePaths.Comparer.Equals(path, root) : path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                return scope == BackupScope.Mods && path.Split('/').Contains("__pycache__", InstancePaths.Comparer)
                    ? BackupScope.None : scope;
        }
        return BackupScope.None;
    }

    private static (BackupManifest Manifest, Dictionary<string, ZipArchiveEntry> Entries) ReadArchive(ZipArchive zip)
    {
        var items = new Dictionary<string, ZipArchiveEntry>(InstancePaths.Comparer);
        foreach (var entry in zip.Entries)
            if (!items.TryAdd(entry.FullName, entry))
                throw new InvalidDataException($"Duplicate ZIP entry: {entry.FullName}");
        if (!items.Remove(ManifestName, out var metadata) || metadata.Length > 32 * 1024 * 1024)
            throw new InvalidDataException("Missing or oversized backup manifest.");

        using var stream = metadata.Open();
        var manifest = JsonSerializer.Deserialize<BackupManifest>(stream, RecipeSerializer.JsonOptions)
            ?? throw new InvalidDataException("Invalid backup manifest.");
        if (manifest.SchemaVersion != 1 || manifest.Files == null || manifest.IncludedScopes == BackupScope.None
            || (manifest.IncludedScopes & ~BackupScope.All) != 0 || !Enum.IsDefined(manifest.Trigger))
            throw new InvalidDataException("Unsupported backup manifest.");

        var accounts = AccountSet(manifest.Accounts);
        var entries = new Dictionary<string, ZipArchiveEntry>(InstancePaths.Comparer);
        foreach (var item in manifest.Files)
        {
            if (item == null) throw new InvalidDataException("Invalid backup file record.");
            InstancePaths.ValidateRelative(item.Path);
            if (ScopeFor(item.Path) != item.Scope || item.Scope == BackupScope.None
                || (manifest.IncludedScopes & item.Scope) == 0 || !InAccountSelection(item.Path, accounts)
                || item.Size < 0 || item.Sha256?.Length != 64 || !item.Sha256.All(Uri.IsHexDigit)
                || item.LastWriteUtcTicks <= 0 || item.LastWriteUtcTicks > DateTime.MaxValue.Ticks
                || !items.Remove("payload/" + item.Path, out var entry) || entry.Length != item.Size)
                throw new InvalidDataException($"Invalid backup entry: {item.Path}");
            entries.Add(item.Path, entry);
        }
        if (items.Count != 0) throw new InvalidDataException("Archive contains entries absent from the backup manifest.");
        foreach (string path in entries.Keys)
        {
            for (int slash = path.LastIndexOf('/'); slash >= 0; slash = path.LastIndexOf('/', slash - 1))
                if (entries.ContainsKey(path[..slash])) throw new InvalidDataException($"Conflicting backup paths: {path}");
        }
        return (manifest, entries);
    }

    private static async Task ReadPayloadAsync(ZipArchiveEntry entry, BackupFileEntry item, Stream? destination, CancellationToken ct)
    {
        await using var source = entry.Open();
        string hash = await InstancePaths.CopyAndHashAsync(source, destination, item.Size, ct);
        if (!hash.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Backup SHA-256 check failed: {item.Path}");
    }

    private static (string? Version, string? Recipe) ReadReceipt(string root)
    {
        string path = InstancePaths.Resolve(root, "wtsynth_state.json");
        if (!File.Exists(path)) return (null, null);
        try
        {
            using var file = File.OpenRead(path);
            using var document = JsonDocument.Parse(file);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            string? Read(string key) => document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            return (Read("wopVersion"), Read("recipeId"));
        }
        catch (JsonException) { return (null, null); }
    }
}
