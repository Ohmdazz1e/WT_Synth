using System.IO.Compression;
using System.Reflection;

namespace WtSynth.Core;

internal sealed class SaveMutationFootprint
{
    internal HashSet<string> Files { get; } = new(InstancePaths.Comparer);
    internal HashSet<string> Directories { get; } = new(InstancePaths.Comparer);
    internal long WriteBytes { get; private set; }

    internal void AddFile(string relative, long bytes)
    {
        Files.Add(relative);
        WriteBytes = checked(WriteBytes + bytes);
    }

    internal void AddTree(string source, string destination, bool writes)
    {
        if (!Directory.Exists(source)) return;
        Directories.Add(destination);
        foreach (string path in InstancePaths.Tree(source, directories: true))
        {
            string relative = destination + "/" + InstancePaths.Relative(source, path);
            if (Directory.Exists(path)) Directories.Add(relative);
            else AddFile(relative, writes ? new FileInfo(path).Length : 0);
        }
    }
}

public enum SaveTemplateMode
{
    None,
    StarterEmpty,
    FullUnlock
}

public sealed class SaveInstallResult
{
    public SaveTemplateMode Mode { get; set; }
    public string TargetWopDir { get; set; } = "";
    public string AccountName { get; set; } = "qwe123456";
    public int FilesWritten { get; set; }
    public bool SkippedBecauseExists { get; set; }
}

/// <summary>
/// Installs optional clean save templates (starter empty save or full-unlock save)
/// into a WOP directory's Save/ folder from embedded assembly resources or local save_templates/ files.
/// Never overwrites an existing account unless overwriteExisting=true.
/// </summary>
public static class SaveTemplateManager
{
    public const string DefaultAccountName = "qwe123456";
    public const string StarterResourceSuffix = "starter_empty.zip";
    public const string FullUnlockResourceSuffix = "full_unlock.zip";

    public static Stream? OpenTemplateStream(SaveTemplateMode mode, Assembly? resourceAssembly = null, string? customTemplatesDir = null)
    {
        if (mode == SaveTemplateMode.None) return null;
        string fileName = mode == SaveTemplateMode.StarterEmpty ? StarterResourceSuffix : FullUnlockResourceSuffix;

        // 1. Check explicit custom folder
        if (!string.IsNullOrEmpty(customTemplatesDir))
        {
            string p = Path.Combine(customTemplatesDir, fileName);
            if (File.Exists(p)) return File.OpenRead(p);
        }

        // 2. Check embedded assembly resources (e.g. inside WtSynth.exe or wt-synth.exe)
        Assembly[] assembliesToCheck = resourceAssembly != null
            ? [resourceAssembly, Assembly.GetEntryAssembly() ?? resourceAssembly]
            : [Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly(), Assembly.GetExecutingAssembly()];

        foreach (var asm in assembliesToCheck.Distinct())
        {
            string? resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
            if (resName != null)
            {
                var stream = asm.GetManifestResourceStream(resName);
                if (stream != null) return stream;
            }
        }

        // 3. Check save_templates/ adjacent to executable or parent workspace
        string[] probeDirs =
        [
            Path.Combine(AppContext.BaseDirectory, "save_templates"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "save_templates")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "save_templates"))
        ];
        foreach (string dir in probeDirs)
        {
            string p = Path.Combine(dir, fileName);
            if (File.Exists(p)) return File.OpenRead(p);
        }

        return null;
    }

    public static bool HasTemplate(SaveTemplateMode mode, Assembly? resourceAssembly = null, string? customTemplatesDir = null)
    {
        if (mode == SaveTemplateMode.None) return true;
        using var s = OpenTemplateStream(mode, resourceAssembly, customTemplatesDir);
        return s != null;
    }

    public static SaveInstallResult InstallTemplate(
        string wopTargetDir,
        SaveTemplateMode mode,
        bool overwriteExisting = false,
        Assembly? resourceAssembly = null,
        string? customTemplatesDir = null)
        => SaveInheritanceManager.WithSaveTransaction(wopTargetDir,
            root =>
            {
                var footprint = new SaveMutationFootprint();
                if (mode != SaveTemplateMode.None)
                    PlanTemplate(footprint, root, mode, overwriteExisting, resourceAssembly, customTemplatesDir);
                return footprint;
            },
            instance => InstallTemplateCore(instance.Root, mode, overwriteExisting, resourceAssembly, customTemplatesDir, instance),
            backup: false, CancellationToken.None);

    internal static void PlanTemplate(SaveMutationFootprint footprint, string root, SaveTemplateMode mode,
        bool overwriteExisting, Assembly? resourceAssembly, string? customTemplatesDir = null)
    {
        string relative = $"Save/{DefaultAccountName}";
        string account = InstancePaths.Resolve(root, relative);
        if (Directory.Exists(account) && Directory.EnumerateFileSystemEntries(account).Any())
        {
            if (!overwriteExisting) return;
            footprint.AddTree(account, relative, writes: false);
        }
        using var source = OpenTemplateStream(mode, resourceAssembly, customTemplatesDir)
            ?? throw new FileNotFoundException($"Save template archive not found for mode: {mode}");
        using var zip = new ZipArchive(source, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            string? path = TemplatePath(entry);
            if (path == null) continue;
            if (entry.Name.Length == 0) footprint.Directories.Add(path);
            else footprint.AddFile(path, entry.Length);
        }
    }

    private static string? TemplatePath(ZipArchiveEntry entry)
    {
        string path = entry.FullName.Replace('\\', '/').TrimEnd('/');
        if (!path.Equals("Save", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith("Save/", StringComparison.OrdinalIgnoreCase)) return null;
        return InstancePaths.ValidateRelative(path);
    }

    internal static SaveInstallResult InstallTemplateCore(string wopTargetDir, SaveTemplateMode mode, bool overwriteExisting,
        Assembly? resourceAssembly, string? customTemplatesDir, InstanceTransaction? transaction)
    {
        string targetRoot = Path.GetFullPath(wopTargetDir);
        string saveRoot = Path.Combine(targetRoot, "Save");
        Directory.CreateDirectory(saveRoot);

        var result = new SaveInstallResult
        {
            Mode = mode,
            TargetWopDir = targetRoot,
            AccountName = DefaultAccountName
        };

        if (mode == SaveTemplateMode.None)
            return result;

        string accountDir = Path.Combine(saveRoot, DefaultAccountName);
        if (Directory.Exists(accountDir) && Directory.EnumerateFileSystemEntries(accountDir).Any())
        {
            if (!overwriteExisting)
            {
                result.SkippedBecauseExists = true;
                return result;
            }
            SaveInheritanceManager.DeleteSaveDirectory(accountDir, transaction);
        }

        using var zipStream = OpenTemplateStream(mode, resourceAssembly, customTemplatesDir)
            ?? throw new FileNotFoundException($"Save template archive not found for mode: {mode}");

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);
        int written = 0;

        foreach (var entry in archive.Entries)
        {
            string? relative = TemplatePath(entry);
            if (relative == null) continue;
            string destPath = InstancePaths.Resolve(targetRoot, relative);
            if (entry.Name.Length == 0)
            {
                transaction?.CheckPlannedDirectory(destPath);
                Directory.CreateDirectory(destPath);
                continue;
            }

            transaction?.CheckPlannedFile(destPath);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            using var src = entry.Open();
            string staged = transaction?.WorkFile() ?? destPath;
            using (var dst = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None))
                src.CopyTo(dst);
            if (transaction != null) InstancePaths.Replace(staged, destPath);
            written++;
        }

        result.FilesWritten = written;
        return result;
    }
}

public enum SaveInheritanceMode
{
    None,
    InheritFromSourceWop,
    InheritFromCustomDir,
    TemplateStarterEmpty,
    TemplateFullUnlock
}

public sealed class SaveAccountInfo
{
    public string AccountName { get; set; } = "";
    public string FullPath { get; set; } = "";
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
}

public sealed class SaveInheritanceOptions
{
    public SaveInheritanceMode Mode { get; set; } = SaveInheritanceMode.InheritFromSourceWop;
    public string? CustomSourcePath { get; set; }
    public bool BackupBeforeInPlaceUpgrade { get; set; }
    public bool InheritClientConfigBlk { get; set; } = true;
    public bool InheritModDirectory { get; set; } = true;
    public bool InheritOfflineNativeSaves { get; set; } = true;
    public bool OverwriteExistingAccounts { get; set; }
    public HashSet<string>? SelectedAccounts { get; set; }
}

public sealed class SaveInheritanceResult
{
    public SaveInheritanceMode Mode { get; set; }
    public string? SourcePath { get; set; }
    public string TargetWopDir { get; set; } = "";
    public bool WasInPlacePreserved { get; set; }
    public string? BackupDirectory { get; set; }
    public List<string> InheritedAccounts { get; set; } = new();
    public List<string> SkippedExistingAccounts { get; set; } = new();
    public int FilesCopied { get; set; }
    public long BytesCopied { get; set; }
    public bool CopiedConfigBlk { get; set; }
    public int CopiedModFiles { get; set; }
    public int CopiedNativeSaveFiles { get; set; }
    public bool CopiedActiveSaveTxt { get; set; }
    public SaveInstallResult? TemplateResult { get; set; }
}

/// <summary>
/// Discovers, backs up, and inherits WOP player saves (Save/&lt;account&gt;, data/active-save.txt,
/// client/offline-native/Saves/, optional client/config.blk &amp; Mod/) during WOP upgrades or new synthesis.
/// </summary>
public static class SaveInheritanceManager
{
    public static (string? WopRoot, string? SaveRoot, string? SingleAccountDir) ResolveSaveSource(string? wopOrSaveDir)
    {
        if (string.IsNullOrWhiteSpace(wopOrSaveDir) || !Directory.Exists(wopOrSaveDir))
            return (null, null, null);

        string full = Path.GetFullPath(wopOrSaveDir).TrimEnd(Path.DirectorySeparatorChar);

        // 1. Standard WOP root containing Save/
        string nestedSave = Path.Combine(full, "Save");
        if (Directory.Exists(nestedSave))
            return (full, nestedSave, null);

        // 2. Direct single account directory (contains account.json)
        if (File.Exists(Path.Combine(full, "account.json")))
        {
            string? parentSave = Path.GetDirectoryName(full);
            string? grandParent = parentSave != null ? Path.GetDirectoryName(parentSave) : null;
            string? wopRoot = grandParent != null && Directory.Exists(Path.Combine(grandParent, "client")) ? grandParent : null;
            return (wopRoot, parentSave, full);
        }

        // 3. Direct Save directory (named Save or contains account subdirectories)
        string dirName = Path.GetFileName(full);
        if (dirName.Equals("Save", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(full);
            string? wopRoot = parent != null && Directory.Exists(Path.Combine(parent, "client")) ? parent : null;
            return (wopRoot, full, null);
        }

        bool hasAccountSubdir = Directory.EnumerateDirectories(full)
            .Any(sub => File.Exists(Path.Combine(sub, "account.json")) || Directory.EnumerateFiles(sub, "*.db").Any());
        if (hasAccountSubdir)
            return (null, full, null);

        // 4. WOP root whose Save/ folder hasn't been created yet
        if (Directory.Exists(Path.Combine(full, "client")))
            return (full, nestedSave, null);

        return (null, full, null);
    }

    public static List<SaveAccountInfo> ListSaveAccounts(string? wopOrSaveDir)
    {
        var result = new List<SaveAccountInfo>();
        var (_, saveRoot, singleAccountDir) = ResolveSaveSource(wopOrSaveDir);

        if (!string.IsNullOrEmpty(singleAccountDir) && Directory.Exists(singleAccountDir))
        {
            result.Add(InspectAccountDir(singleAccountDir));
            return result;
        }

        if (string.IsNullOrEmpty(saveRoot) || !Directory.Exists(saveRoot))
            return result;

        foreach (string dir in Directory.EnumerateDirectories(saveRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(InspectAccountDir(dir));
        }

        return result;
    }

    private static SaveAccountInfo InspectAccountDir(string accountDir)
    {
        int count = 0;
        long bytes = 0;
        try
        {
            foreach (string f in Directory.EnumerateFiles(accountDir, "*", SearchOption.AllDirectories))
            {
                count++;
                bytes += new FileInfo(f).Length;
            }
        }
        catch { }

        return new SaveAccountInfo
        {
            AccountName = Path.GetFileName(accountDir.TrimEnd(Path.DirectorySeparatorChar)),
            FullPath = accountDir,
            FileCount = count,
            TotalBytes = bytes
        };
    }

    public static string? BackupSaves(string wopDir, CancellationToken ct = default)
    {
        string root = Path.GetFullPath(wopDir).TrimEnd(Path.DirectorySeparatorChar);
        string saveDir = Path.Combine(root, "Save");
        string activeSaveFile = Path.Combine(root, "data", "active-save.txt");
        string nativeSavesDir = Path.Combine(root, "client", "offline-native", "Saves");

        bool hasSaveFiles = Directory.Exists(saveDir) && Directory.EnumerateFiles(saveDir, "*", SearchOption.AllDirectories).Any();
        bool hasNativeFiles = Directory.Exists(nativeSavesDir) && Directory.EnumerateFiles(nativeSavesDir, "*", SearchOption.AllDirectories).Any();
        bool hasActiveTxt = File.Exists(activeSaveFile);

        if (!hasSaveFiles && !hasNativeFiles && !hasActiveTxt)
            return null;

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string backupRoot = Path.Combine(root, $"Save_backup_{stamp}");
        int suffix = 1;
        while (Directory.Exists(backupRoot))
        {
            backupRoot = Path.Combine(root, $"Save_backup_{stamp}_{suffix++}");
        }

        Directory.CreateDirectory(backupRoot);

        if (hasSaveFiles)
        {
            CopyDirectoryRecursive(saveDir, Path.Combine(backupRoot, "Save"), overwrite: true, ct: ct);
        }
        if (hasActiveTxt)
        {
            string dstActive = Path.Combine(backupRoot, "data", "active-save.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(dstActive)!);
            File.Copy(activeSaveFile, dstActive, overwrite: true);
        }
        if (hasNativeFiles)
        {
            CopyDirectoryRecursive(nativeSavesDir, Path.Combine(backupRoot, "client", "offline-native", "Saves"), overwrite: true, ct: ct);
        }

        return backupRoot;
    }

    public static SaveInheritanceResult ApplySaveInheritance(
        string? sourceWopOrSaveDir,
        string targetWopDir,
        SaveInheritanceOptions options,
        Assembly? resourceAssembly = null,
        CancellationToken ct = default)
        => WithSaveTransaction(targetWopDir, root => PlanChanges(sourceWopOrSaveDir, root, options, resourceAssembly),
            instance => ApplySaveInheritanceCore(sourceWopOrSaveDir, instance.Root, options, resourceAssembly, ct, instance),
            options.BackupBeforeInPlaceUpgrade, ct);

    internal static T WithSaveTransaction<T>(string target, Func<string, SaveMutationFootprint> prepare,
        Func<InstanceTransaction, T> apply, bool backup, CancellationToken ct) => Task.Run(async () =>
    {
        using var instance = InstanceTransaction.Open(target, create: true);
        SystemGuards.EnsureNoLockingProcesses(instance.Root);
        await instance.RecoverAsync();
        var footprint = prepare(instance.Root);
        string? archive = backup ? (await UserBackupManager.CreateAsync(instance,
            new BackupOptions(Trigger: BackupTrigger.PreUpgrade), null, ct)).Path : null;
        await instance.PrepareAsync("存档操作", footprint.Files, footprint.Directories.Concat(Synthesizer.RuntimeDirectories),
            null, footprint.WriteBytes, ct);
        try
        {
            instance.StartWriting();
            var result = apply(instance);
            if (result is SaveInheritanceResult inheritance) inheritance.BackupDirectory = archive;
            await instance.CommitAsync(false, ct);
            return result;
        }
        catch
        {
            await instance.AbortAsync();
            throw;
        }
    }, ct).GetAwaiter().GetResult();

    internal static SaveMutationFootprint PlanChanges(string? source, string target, SaveInheritanceOptions? options, Assembly? resourceAssembly)
    {
        var footprint = new SaveMutationFootprint();
        if (options == null || options.Mode == SaveInheritanceMode.None) return footprint;
        if (options.Mode is SaveInheritanceMode.TemplateStarterEmpty or SaveInheritanceMode.TemplateFullUnlock)
        {
            SaveTemplateManager.PlanTemplate(footprint, target, TemplateMode(options.Mode), options.OverwriteExistingAccounts, resourceAssembly);
            return footprint;
        }

        string? effectiveSource = options.Mode == SaveInheritanceMode.InheritFromCustomDir ? options.CustomSourcePath : source;
        var (wop, save, account) = ResolveSaveSource(effectiveSource);
        if (wop != null && InstancePaths.Comparer.Equals(Path.TrimEndingDirectorySeparator(wop), target)) return footprint;

        if (save != null && Directory.Exists(save))
        {
            InstancePaths.Root(save);
            var accounts = account != null ? new[] { account } : Directory.EnumerateDirectories(save)
                .Where(path => options.SelectedAccounts == null || options.SelectedAccounts.Count == 0
                    || options.SelectedAccounts.Contains(Path.GetFileName(path)));
            foreach (string path in accounts)
            {
                string relative = "Save/" + Path.GetFileName(path);
                string destination = InstancePaths.Resolve(target, relative);
                if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
                {
                    if (!options.OverwriteExistingAccounts) continue;
                    footprint.AddTree(destination, relative, writes: false);
                }
                footprint.AddTree(path, relative, writes: true);
            }
            foreach (string file in Directory.EnumerateFiles(save))
            {
                InstancePaths.RejectReparsePoint(file);
                footprint.AddFile("Save/" + Path.GetFileName(file), new FileInfo(file).Length);
            }
        }
        if (wop != null)
        {
            wop = InstancePaths.Root(wop);
            if (options.InheritOfflineNativeSaves)
            {
                AddFile("data/active-save.txt");
                footprint.AddTree(InstancePaths.Resolve(wop, "client/offline-native/Saves"), "client/offline-native/Saves", writes: true);
            }
            if (options.InheritClientConfigBlk) AddFile("client/config.blk");
            if (options.InheritModDirectory) footprint.AddTree(InstancePaths.Resolve(wop, "Mod"), "Mod", writes: true);
        }
        return footprint;

        void AddFile(string relative)
        {
            string path = InstancePaths.Resolve(wop!, relative);
            if (File.Exists(path)) footprint.AddFile(relative, new FileInfo(path).Length);
        }
    }

    private static SaveTemplateMode TemplateMode(SaveInheritanceMode mode) =>
        mode == SaveInheritanceMode.TemplateStarterEmpty ? SaveTemplateMode.StarterEmpty : SaveTemplateMode.FullUnlock;

    internal static SaveInheritanceResult ApplySaveInheritanceCore(string? sourceWopOrSaveDir, string targetWopDir,
        SaveInheritanceOptions options, Assembly? resourceAssembly, CancellationToken ct, InstanceTransaction? transaction)
    {
        string targetRoot = Path.GetFullPath(targetWopDir).TrimEnd(Path.DirectorySeparatorChar);
        Directory.CreateDirectory(Path.Combine(targetRoot, "Save"));
        Directory.CreateDirectory(Path.Combine(targetRoot, "client", "offline-native", "Saves"));

        var result = new SaveInheritanceResult
        {
            Mode = options.Mode,
            TargetWopDir = targetRoot
        };

        if (options.Mode == SaveInheritanceMode.None)
            return result;

        if (options.Mode is SaveInheritanceMode.TemplateStarterEmpty or SaveInheritanceMode.TemplateFullUnlock)
        {
            if (options.BackupBeforeInPlaceUpgrade && transaction == null)
            {
                result.BackupDirectory = BackupSaves(targetRoot, ct);
            }
            result.TemplateResult = SaveTemplateManager.InstallTemplateCore(targetRoot, TemplateMode(options.Mode),
                options.OverwriteExistingAccounts, resourceAssembly, null, transaction);
            return result;
        }

        string? effectiveSource = options.Mode == SaveInheritanceMode.InheritFromCustomDir
            ? options.CustomSourcePath
            : sourceWopOrSaveDir;
        result.SourcePath = effectiveSource;

        if (string.IsNullOrWhiteSpace(effectiveSource) || !Directory.Exists(effectiveSource))
            return result;

        var (srcWopRoot, srcSaveRoot, singleAccountDir) = ResolveSaveSource(effectiveSource);
        bool sameWopDir = !string.IsNullOrEmpty(srcWopRoot)
            && Path.GetFullPath(srcWopRoot).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(targetRoot, StringComparison.OrdinalIgnoreCase);

        if (sameWopDir)
        {
            result.WasInPlacePreserved = true;
            if (options.BackupBeforeInPlaceUpgrade && transaction == null)
            {
                result.BackupDirectory = BackupSaves(targetRoot, ct);
            }
            foreach (var acc in ListSaveAccounts(targetRoot))
            {
                result.InheritedAccounts.Add(acc.AccountName);
            }
            return result;
        }

        // Cross-directory or external save inheritance
        string targetSaveRoot = Path.Combine(targetRoot, "Save");

        var accountsToCopy = new List<SaveAccountInfo>();
        if (!string.IsNullOrEmpty(singleAccountDir) && Directory.Exists(singleAccountDir))
        {
            accountsToCopy.Add(InspectAccountDir(singleAccountDir));
        }
        else if (!string.IsNullOrEmpty(srcSaveRoot) && Directory.Exists(srcSaveRoot))
        {
            foreach (var acc in ListSaveAccounts(srcSaveRoot))
            {
                if (options.SelectedAccounts != null && options.SelectedAccounts.Count > 0
                    && !options.SelectedAccounts.Contains(acc.AccountName))
                {
                    continue;
                }
                accountsToCopy.Add(acc);
            }
        }

        foreach (var acc in accountsToCopy)
        {
            ct.ThrowIfCancellationRequested();
            string dstAccDir = Path.Combine(targetSaveRoot, acc.AccountName);
            if (Directory.Exists(dstAccDir) && Directory.EnumerateFileSystemEntries(dstAccDir).Any())
            {
                if (!options.OverwriteExistingAccounts)
                {
                    result.SkippedExistingAccounts.Add(acc.AccountName);
                    continue;
                }
                DeleteSaveDirectory(dstAccDir, transaction);
            }

            var (copiedFiles, copiedBytes) = CopyDirectoryRecursive(acc.FullPath, dstAccDir, overwrite: true, ct: ct, transaction);
            result.InheritedAccounts.Add(acc.AccountName);
            result.FilesCopied += copiedFiles;
            result.BytesCopied += copiedBytes;
        }

        // Copy top-level helper text files under Save/ if absent in target (e.g., 存档说明.txt)
        if (!string.IsNullOrEmpty(srcSaveRoot) && Directory.Exists(srcSaveRoot))
        {
            foreach (string topFile in Directory.EnumerateFiles(srcSaveRoot))
            {
                string dstFile = Path.Combine(targetSaveRoot, Path.GetFileName(topFile));
                if (!File.Exists(dstFile))
                {
                    CopySaveFile(topFile, dstFile, transaction);
                    result.FilesCopied++;
                    result.BytesCopied += new FileInfo(topFile).Length;
                }
            }
        }

        if (!string.IsNullOrEmpty(srcWopRoot))
        {
            // Inherit data/active-save.txt and client/offline-native/Saves/
            if (options.InheritOfflineNativeSaves)
            {
                string srcActive = Path.Combine(srcWopRoot, "data", "active-save.txt");
                string dstActive = Path.Combine(targetRoot, "data", "active-save.txt");
                if (File.Exists(srcActive) && (!File.Exists(dstActive) || options.OverwriteExistingAccounts))
                {
                    CopySaveFile(srcActive, dstActive, transaction);
                    result.CopiedActiveSaveTxt = true;
                    result.FilesCopied++;
                    result.BytesCopied += new FileInfo(srcActive).Length;
                }

                string srcNative = Path.Combine(srcWopRoot, "client", "offline-native", "Saves");
                string dstNative = Path.Combine(targetRoot, "client", "offline-native", "Saves");
                if (Directory.Exists(srcNative))
                {
                    var (nf, nb) = CopyDirectoryRecursive(srcNative, dstNative, options.OverwriteExistingAccounts, ct, transaction);
                    result.CopiedNativeSaveFiles = nf;
                    result.FilesCopied += nf;
                    result.BytesCopied += nb;
                }
            }

            // Inherit client/config.blk
            if (options.InheritClientConfigBlk)
            {
                string srcCfg = Path.Combine(srcWopRoot, "client", "config.blk");
                string dstCfg = Path.Combine(targetRoot, "client", "config.blk");
                if (File.Exists(srcCfg))
                {
                    CopySaveFile(srcCfg, dstCfg, transaction);
                    result.CopiedConfigBlk = true;
                    result.FilesCopied++;
                    result.BytesCopied += new FileInfo(srcCfg).Length;
                }
            }

            // Inherit Mod/ directory (preserving user-installed mods when migrating to a new directory)
            if (options.InheritModDirectory)
            {
                string srcMod = Path.Combine(srcWopRoot, "Mod");
                string dstMod = Path.Combine(targetRoot, "Mod");
                if (Directory.Exists(srcMod))
                {
                    var (mf, mb) = CopyDirectoryRecursive(srcMod, dstMod, options.OverwriteExistingAccounts, ct, transaction);
                    result.CopiedModFiles = mf;
                    result.FilesCopied += mf;
                    result.BytesCopied += mb;
                }
            }
        }

        return result;
    }

    private static (int Files, long Bytes) CopyDirectoryRecursive(
        string sourceDir,
        string destDir,
        bool overwrite,
        CancellationToken ct,
        InstanceTransaction? transaction = null)
    {
        transaction?.CheckPlannedDirectory(destDir);
        Directory.CreateDirectory(destDir);
        int files = 0;
        long bytes = 0;

        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            string dstFile = Path.Combine(destDir, Path.GetFileName(file));
            if (File.Exists(dstFile))
            {
                if (!overwrite) continue;
            }
            CopySaveFile(file, dstFile, transaction);
            files++;
            bytes += new FileInfo(file).Length;
        }

        foreach (string sub in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(sub);
            if (name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)) continue;
            var (sf, sb) = CopyDirectoryRecursive(sub, Path.Combine(destDir, name), overwrite, ct, transaction);
            files += sf;
            bytes += sb;
        }

        return (files, bytes);
    }

    private static void CopySaveFile(string source, string destination, InstanceTransaction? transaction)
    {
        if (transaction == null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination)) File.SetAttributes(destination, FileAttributes.Normal);
            File.Copy(source, destination, overwrite: true);
            return;
        }
        transaction.CheckPlannedFile(destination);
        string staged = transaction.WorkFile();
        File.Copy(source, staged);
        InstancePaths.Replace(staged, destination);
    }

    internal static void DeleteSaveDirectory(string dir, InstanceTransaction? transaction)
    {
        var paths = InstancePaths.Tree(dir, directories: true).ToArray();
        foreach (string file in paths.Where(File.Exists))
        {
            transaction?.CheckPlannedFile(file);
            InstancePaths.DeleteFile(file);
        }
        foreach (string directory in paths.Where(Directory.Exists).OrderByDescending(path => path.Length).Append(dir))
        {
            transaction?.CheckPlannedDirectory(directory);
            Directory.Delete(directory);
        }
    }
}
