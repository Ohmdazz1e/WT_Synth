using System.IO.Compression;
using System.Text;
using System.Text.Json;
using WtSynth.Core;

namespace WtSynth.Cli;

internal static partial class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        try
        {
            return cmd switch
            {
                "ingest" => await CmdIngestAsync(rest),
                "export-manifest" => await CmdExportManifestAsync(rest),
                "pack" => await CmdPackAsync(rest),
                "diff-pack" => await CmdDiffPackAsync(rest),
                "split-pack" => await CmdSplitPackAsync(rest),
                "merge-pack" => await CmdMergePackAsync(rest),
                "apply-patch" => await CmdApplyPatchAsync(rest),
                "plan" => await CmdPlanOrSynthesizeAsync(rest, execute: false),
                "synthesize" => await CmdPlanOrSynthesizeAsync(rest, execute: true),
                "verify" => await CmdVerifyAsync(rest),
                "sha-export" => CmdShaExport(rest),
                "inspect-pack" => CmdInspectPack(rest),
                "compat" => await CmdCompatAsync(rest),
                "matrix" => await CmdMatrixAsync(rest),
                "init-save" => CmdInitSave(rest),
                "discover" => CmdDiscover(),
                "backup-create" or "backup-list" or "backup-inspect" or "backup-verify" or "backup-diff"
                    or "backup-restore" or "backup-prune" => await CmdBackupAsync(cmd, rest),
                "snapshot-list" or "snapshot-preview" or "snapshot-rollback" or "snapshot-delete"
                    or "snapshot-recover" => await CmdSnapshotAsync(cmd, rest),
                _ => UnknownCommand(cmd)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            wt-synth — War Thunder Offline Multi-Version CAS Packager, Synthesizer & Verifier

            Commands:
              ingest       --wop <dir> --out <recipe.wtrecipe.json> [--out-br <file.wtrecipe.br>] [--out-sha <file.sha256>] [--version <ver>]
              export-manifest --wop <dir> --out <baseline.wtrecipe.br> [--version <ver>]
              pack         --wop <dir> [--recipe <file>] [--online <dir> ...] --out <file.wtpack> [--password <pwd>] [--reuse-mode smaller|compat|absolute] [--split-size auto|0|fat32|1900M|3800M] [--custom-version <text>] [--pack-desc <text>] [--include-infantry] [--exclude-pattern <pat>] [--level fastest|optimal|smallest|none] [--jobs <0=auto|N>]
              diff-pack    --from <wop-dir|.wtpack|.wtpack.001|.wtrecipe.br|.wtrecipe.json> --to <wop-dir|.wtpack|.wtpack.001> --out <delta.wtpack> [--password <pwd>] [--from-password <pwd>] [--to-password <pwd>] [--split-size auto|0|fat32|1900M|3800M] [--custom-version <text>] [--pack-desc <text>] [--include-infantry] [--keep-deleted] [--exclude-pattern <pat>] [--level fastest|optimal|none]
              split-pack   --in <file.wtpack|.wtpack.001|.zip|.zip.001> --out <out.wtpack> [--split-size 3800M|fat32|1900M|1G]
              merge-pack   --in <file.wtpack.001|.zip|.zip.001> --out <single.wtpack>
              apply-patch  --wop <current-wop-dir> --patch <delta.wtpack|.wtpack.001> [--password <pwd>] [--target <out-dir>] [--donor <online-dir> ...] [--include-infantry] [--copy] [--inherit-save] [--save-source <dir>] [--backup-save] [--keep-deleted] [--clean-extra] [--keep-pattern <pat>] [--dry-run]
              plan         --donor <dir> [--donor <dir> ...] [--pack <file.wtpack|.wtpack.001>] [--password <pwd>] [--recipe <file>] --target <dir> [--reuse-mode smaller|compat|absolute] [--include-infantry] [--copy]
              synthesize   --donor <dir> [--donor <dir> ...] [--pack <file.wtpack|.wtpack.001>] [--password <pwd>] [--recipe <file>] --target <dir> [--reuse-mode smaller|compat|absolute] [--include-infantry] [--copy] [--repair] [--overwrite-config] [--save-mode none|empty|full] [--overwrite-save]
              init-save    --target <wop-dir> --mode empty|full [--overwrite]
              verify       --recipe <file.wtrecipe.json|.br|.wtpack|.wtpack.001|.sha256> [--password <pwd>] --target <dir> [--mode quick|full] [--strict-user] [--out-json <report.json>]
              sha-export   --recipe <file> [--password <pwd>] --out <file.sha256> [--exclude-optional]
              inspect-pack --pack <file.wtpack|.wtpack.001|.zip|.zip.001> [--password <pwd>]
              compat       [--donor <dir> ...] [--pack <file.wtpack|.wtpack.001>] [--password <pwd>] [--recipe <file>] [--reuse-mode smaller|compat|absolute] [--include-infantry] [--quick] [--out-json <report.json>]
              matrix       --recipe <file> [--recipe ...] --donor <dir> [--donor ...]
              discover     Auto-discover local Steam / Gaijin War Thunder installations
              backup-create  --wop <dir> [--out <archive.wtbackup|dir>] [--accounts <a;b>] [--scopes <list>] [--include-skins] [--include-missions] [--include-replays] [--include-screenshots] [--no-mods] [--no-config] [--note <text>] [--pin] [--allow-running]
              backup-list    --dir <wop-or-backup-dir> [--json]
              backup-inspect --backup <archive.wtbackup> [--json]
              backup-verify  --backup <archive.wtbackup>
              backup-diff    --backup <archive.wtbackup> --wop <dir> [--accounts <a;b>] [--scopes <list>] [--json]
              backup-restore --backup <archive.wtbackup> --wop <dir> [--accounts <a;b>] [--scopes <list>] [--clean-scope] [--no-safety-backup]
              backup-prune   --dir <wop-or-backup-dir> [--keep <n>] [--max-mb <mb>] [--include-manual] [--dry-run]
              snapshot-list     --wop <dir> [--json]
              snapshot-preview  --wop <dir> [--id <id>] [--json]
              snapshot-rollback --wop <dir> [--id <id>] [--accept-conflicts]
              snapshot-delete   --wop <dir> (--id <id> [--cascade-older] | --keep <n> | --all)
              snapshot-recover  --wop <dir>

            Backup scopes: saves,native,config,mods,skins,missions,replays,screenshots
            apply-patch and synthesize accept --no-restore-point to skip retaining a successful operation.
            """);
    }

    private const string FlagSentinel = "\0__WT_FLAG__";

    private static Dictionary<string, List<string>> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--"))
            {
                string key = a[2..];
                if (!map.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    map[key] = list;
                }
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                {
                    list.Add(args[++i]);
                }
                else
                {
                    list.Add(FlagSentinel);
                }
            }
        }
        return map;
    }

    private static string RequireArg(Dictionary<string, List<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var list) || list.Count == 0 || list[0] == FlagSentinel)
            throw new ArgumentException($"Missing required option --{key}");
        return list[0];
    }

    private static string? OptionalArg(Dictionary<string, List<string>> map, string key)
        => map.TryGetValue(key, out var list) && list.Count > 0 && list[0] != FlagSentinel ? list[0] : null;

    private static bool HasFlag(Dictionary<string, List<string>> map, string key)
        => map.ContainsKey(key);

    private static List<string> MultiArg(Dictionary<string, List<string>> map, string key)
        => map.TryGetValue(key, out var list) ? list.Where(x => x != FlagSentinel).ToList() : new List<string>();

    private static IProgress<ProgressUpdate> CreateConsoleProgress()
    {
        long lastTick = 0;
        return new Progress<ProgressUpdate>(u =>
        {
            long now = Environment.TickCount64;
            if (u.Completed < u.Total && now - lastTick < 1500) return;
            lastTick = now;
            double pct = u.TotalBytes > 0 ? (double)u.BytesProcessed / u.TotalBytes * 100.0 : (u.Total > 0 ? (double)u.Completed / u.Total * 100.0 : 100.0);
            Console.WriteLine($"  [{u.Phase}] {u.Completed}/{u.Total} ({pct:F1}%) | {Hashing.FormatBytes(u.BytesProcessed)}/{Hashing.FormatBytes(u.TotalBytes)}");
        });
    }

    private static async Task<int> CmdIngestAsync(string[] args)
    {
        var map = ParseArgs(args);
        string wopDir = RequireArg(map, "wop");
        string outJson = RequireArg(map, "out");
        string? outBr = OptionalArg(map, "out-br");
        string? outSha = OptionalArg(map, "out-sha");
        string? ver = OptionalArg(map, "version");

        Console.WriteLine($"[ingest] Scanning golden WOP directory: {wopDir}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(
            wopDir,
            wopVersionOverride: ver,
            progress: CreateConsoleProgress());
        sw.Stop();

        RecipeSerializer.SaveJson(recipe, outJson);
        Console.WriteLine($"[ingest] Saved JSON recipe -> {Path.GetFullPath(outJson)}");

        if (!string.IsNullOrEmpty(outBr))
        {
            RecipeSerializer.SaveCompressed(recipe, outBr);
            Console.WriteLine($"[ingest] Saved Brotli recipe -> {Path.GetFullPath(outBr)} ({Hashing.FormatBytes(new FileInfo(outBr).Length)})");
        }
        if (!string.IsNullOrEmpty(outSha))
        {
            RecipeSerializer.ExportSha256SumFile(recipe, outSha);
            Console.WriteLine($"[ingest] Saved SHA-256 table -> {Path.GetFullPath(outSha)}");
        }

        var byRole = recipe.Files.GroupBy(f => f.Role).OrderBy(g => g.Key);
        Console.WriteLine($"\nIngest Summary ({sw.Elapsed.TotalSeconds:F1}s): WOP={recipe.WopVersion}, Engine={recipe.EngineVersion}");
        Console.WriteLine($"  Total files : {recipe.Files.Count} ({Hashing.FormatBytes(recipe.TotalBytes)})");
        foreach (var g in byRole)
        {
            Console.WriteLine($"    {g.Key,-14}: {g.Count(),6} files  {Hashing.FormatBytes(g.Sum(x => x.Size)),12}");
        }
        return 0;
    }

    private static async Task<int> CmdExportManifestAsync(string[] args)
    {
        var map = ParseArgs(args);
        string wopDir = RequireArg(map, "wop");
        string outputPath = RequireArg(map, "out");
        var recipe = await RecipeSerializer.ExportComparisonManifestAsync(
            wopDir, outputPath, OptionalArg(map, "version"), progress: CreateConsoleProgress());
        Console.WriteLine($"[export-manifest] WOP {recipe.WopVersion}, {recipe.Files.Count} files -> {Path.GetFullPath(outputPath)}");
        return 0;
    }

    private static ReuseMode ParseReuseMode(string? s) => (s ?? "smaller").ToLowerInvariant() switch
    {
        "absolute" or "abs" or "standalone" or "full" or "cross-major" => ReuseMode.AbsoluteCompatibilityStandalone,
        "compat" or "compatibility" or "models" or "models-only" => ReuseMode.BetterCompatibilityModelsOnly,
        _ => ReuseMode.SmallerSizeAllMatching
    };

    private static async Task<int> CmdPackAsync(string[] args)
    {
        var map = ParseArgs(args);
        var recipePaths = MultiArg(map, "recipe");
        var wopDirs = MultiArg(map, "wop");
        var onlineDirs = MultiArg(map, "online");
        string outPack = RequireArg(map, "out");
        bool includeInfantry = HasFlag(map, "include-infantry");
        var reuseMode = ParseReuseMode(OptionalArg(map, "reuse-mode"));
        string? customVersion = OptionalArg(map, "custom-version");
        string? packDesc = OptionalArg(map, "pack-desc");
        string levelStr = OptionalArg(map, "level") ?? "fastest";
        int maxParallelism = 0;
        if (map.ContainsKey("jobs") && (!int.TryParse(OptionalArg(map, "jobs"), out maxParallelism) || maxParallelism < 0))
            throw new ArgumentException("--jobs must be zero (automatic) or a positive integer.");
        string splitSpec = OptionalArg(map, "split-size") ?? "auto";
        long maxVolumeBytes = FileSystemHelper.ParseSplitSize(splitSpec, outPack);
        string? password = OptionalArg(map, "password");
        string? cacheDir = OptionalArg(map, "cache-dir");
        string? excludePattern = OptionalArg(map, "exclude-pattern");
        DiffRetentionSelection? diffSelection = !string.IsNullOrWhiteSpace(excludePattern)
            ? new DiffRetentionSelection { ExcludePatterns = DiffFileManager.ParsePatterns(excludePattern) }
            : null;

        if (wopDirs.Count == 0)
            throw new ArgumentException("Provide at least one --wop <dir>.");
        if (recipePaths.Count > 0 && recipePaths.Count != wopDirs.Count)
            throw new ArgumentException("When providing --recipe, its count must match --wop.");

        CompressionLevel level = levelStr.ToLowerInvariant() switch
        {
            "none" => CompressionLevel.NoCompression,
            "optimal" => CompressionLevel.Optimal,
            "smallest" => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Fastest
        };

        var wopSources = new List<(RecipeDocument, string)>();
        for (int i = 0; i < wopDirs.Count; i++)
        {
            RecipeDocument r;
            if (recipePaths.Count > 0)
            {
                r = RecipeSerializer.LoadAny(recipePaths[i]);
            }
            else
            {
                Console.WriteLine($"[pack] Auto-ingesting WOP directory #{i + 1}: {wopDirs[i]}");
                r = await RecipeSerializer.IngestOfflineDirectoryAsync(wopDirs[i], maxParallelism: maxParallelism,
                    progress: CreateConsoleProgress());
            }
            if (!string.IsNullOrWhiteSpace(customVersion) || !string.IsNullOrWhiteSpace(packDesc))
            {
                r = WopDeltaEngine.ApplyCustomVersionMetadata(r, customVersion, packDesc);
            }
            wopSources.Add((r, wopDirs[i]));
        }

        var onlinePools = new List<DonorPool>();
        if (reuseMode == ReuseMode.AbsoluteCompatibilityStandalone)
        {
            Console.WriteLine("[pack] AbsoluteCompatibilityStandalone mode: skipping reference online donor diff; packing 100% of required files independently.");
        }
        else
        {
            for (int i = 0; i < onlineDirs.Count; i++)
            {
                Console.WriteLine($"[pack] Scanning reference online donor #{i + 1}: {onlineDirs[i]}");
                var pool = new DonorPool();
                string? cachePath = cacheDir != null ? Path.Combine(cacheDir, $"donor_cache_{i}.json") : null;
                await pool.AddDonorDirectoryAsync(onlineDirs[i], cacheFilePath: cachePath, maxParallelism: maxParallelism,
                    progress: CreateConsoleProgress());
                onlinePools.Add(pool);
            }
        }

        string splitLabel = maxVolumeBytes > 0 ? Hashing.FormatBytes(maxVolumeBytes) : "single-file";
        Console.WriteLine($"[pack] Building .wtpack (reuseMode={reuseMode}, split={splitLabel}, encrypted={!string.IsNullOrEmpty(password)}, includeInfantry={includeInfantry}, level={level}) -> {outPack}");
        var res = await Packager.BuildPackageAsync(
            wopSources,
            onlinePools,
            outPack,
            reuseMode: reuseMode,
            includeOptionalInfantry: includeInfantry,
            compressionLevel: level,
            description: packDesc,
            maxVolumeBytes: maxVolumeBytes,
            password: password,
            diffSelection: diffSelection,
            progress: CreateConsoleProgress(),
            maxParallelism: maxParallelism);

        Console.WriteLine("\nPack Build Complete:");
        Console.WriteLine($"  Output Package    : {res.OutputPath}");
        Console.WriteLine($"  Password Protected: {(res.IsEncrypted ? "Yes (AES-256)" : "No")}");
        if (res.VolumeCount > 1)
        {
            Console.WriteLine($"  Split Volumes     : {res.VolumeCount} volume(s)");
            foreach (string v in res.OutputVolumePaths)
                Console.WriteLine($"    - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
        }
        Console.WriteLine($"  Reuse Mode        : {res.ReuseMode}");
        Console.WriteLine($"  Packed Objects    : {res.PackedUniqueObjects} unique files ({Hashing.FormatBytes(res.TotalRawBytes)} raw)");
        Console.WriteLine($"  Final Pack Size   : {Hashing.FormatBytes(res.FinalPackageBytes)} ({(res.TotalRawBytes > 0 ? (double)res.FinalPackageBytes / res.TotalRawBytes * 100 : 0):F1}% of raw)");
        Console.WriteLine($"  Reused From Online: {res.SkippedByDonorCount} files ({Hashing.FormatBytes(res.SkippedByDonorBytes)})");
        Console.WriteLine($"  Skipped Optional  : {res.SkippedOptionalCount} files ({Hashing.FormatBytes(res.SkippedOptionalBytes)})");
        Console.WriteLine($"  Elapsed           : {res.ElapsedSeconds}s");
        return 0;
    }

    private static async Task<int> CmdDiffPackAsync(string[] args)
    {
        var map = ParseArgs(args);
        string fromPath = RequireArg(map, "from");
        string toPath = RequireArg(map, "to");
        string outPack = RequireArg(map, "out");
        string? customVer = OptionalArg(map, "custom-version");
        string? packDesc = OptionalArg(map, "pack-desc");
        string? srcRecipe = OptionalArg(map, "from-recipe");
        string? dstRecipe = OptionalArg(map, "to-recipe");
        bool includeInf = HasFlag(map, "include-infantry");
        string levelStr = OptionalArg(map, "level") ?? "fastest";
        string splitSpec = OptionalArg(map, "split-size") ?? "auto";
        long maxVolumeBytes = FileSystemHelper.ParseSplitSize(splitSpec, outPack);
        string? password = OptionalArg(map, "password");
        string? fromPassword = OptionalArg(map, "from-password");
        string? toPassword = OptionalArg(map, "to-password");
        bool keepDeleted = HasFlag(map, "keep-deleted");
        string? excludePattern = OptionalArg(map, "exclude-pattern");
        DiffRetentionSelection? diffSelection = (keepDeleted || !string.IsNullOrWhiteSpace(excludePattern))
            ? new DiffRetentionSelection
            {
                KeepAllDeletedFiles = keepDeleted,
                ExcludePatterns = DiffFileManager.ParsePatterns(excludePattern)
            }
            : null;

        CompressionLevel level = levelStr.ToLowerInvariant() switch
        {
            "none" => CompressionLevel.NoCompression,
            "optimal" => CompressionLevel.Optimal,
            "smallest" => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Fastest
        };

        Console.WriteLine($"[diff-pack] From: {fromPath}");
        Console.WriteLine($"[diff-pack] To  : {toPath}");
        if (maxVolumeBytes > 0)
            Console.WriteLine($"[diff-pack] Split Volume Limit: {Hashing.FormatBytes(maxVolumeBytes)}");
        var res = await WopDeltaEngine.BuildDeltaPackageAsync(
            fromPath,
            toPath,
            outPack,
            customTargetVersionText: customVer,
            customDescription: packDesc,
            sourceRecipeOverridePath: srcRecipe,
            targetRecipeOverridePath: dstRecipe,
            includeOptionalInfantry: includeInf,
            compressionLevel: level,
            maxVolumeBytes: maxVolumeBytes,
            password: password,
            sourcePassword: fromPassword,
            targetPassword: toPassword,
            diffSelection: diffSelection,
            progress: CreateConsoleProgress());

        Console.WriteLine("\nWOP Delta Pack Complete:");
        Console.WriteLine($"  Output Package    : {res.OutputPath}");
        Console.WriteLine($"  Password Protected: {(res.IsEncrypted ? "Yes (AES-256)" : "No")}");
        if (res.VolumeCount > 1)
        {
            Console.WriteLine($"  Split Volumes     : {res.VolumeCount} volume(s)");
            foreach (string v in res.OutputVolumePaths)
                Console.WriteLine($"    - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
        }
        Console.WriteLine($"  Transition        : {res.SourceWopVersion} -> {res.TargetWopVersion}");
        Console.WriteLine($"  Unchanged         : {res.UnchangedCount} files ({Hashing.FormatBytes(res.UnchangedBytes)})");
        Console.WriteLine($"  Added             : {res.AddedCount} files ({Hashing.FormatBytes(res.AddedBytes)})");
        Console.WriteLine($"  Modified          : {res.ModifiedCount} files ({Hashing.FormatBytes(res.ModifiedBytes)})");
        Console.WriteLine($"  Deleted (Cleanup) : {res.DeletedCount} files");
        Console.WriteLine($"  Packed Objects    : {res.PackedUniqueObjects} unique ({Hashing.FormatBytes(res.TotalRawPackedBytes)} raw)");
        Console.WriteLine($"  Final Pack Size   : {Hashing.FormatBytes(res.FinalPackageBytes)}");
        if (res.UnbackedTargetDiffCount > 0)
            Console.WriteLine($"  Note              : {res.UnbackedTargetDiffCount} file(s) not inside target .wtpack (will resolve from online WT donor if needed).");
        Console.WriteLine($"  Elapsed           : {res.ElapsedSeconds}s");
        return 0;
    }

    private static async Task<int> CmdSplitPackAsync(string[] args)
    {
        var map = ParseArgs(args);
        string inPath = RequireArg(map, "in");
        string outPath = RequireArg(map, "out");
        string splitSpec = OptionalArg(map, "split-size") ?? "fat32";
        long maxVolumeBytes = FileSystemHelper.ParseSplitSize(splitSpec, outPath);
        if (maxVolumeBytes <= 0)
            throw new ArgumentException("split-pack 需要有效的分卷大小（例如 --split-size 3800M 或 fat32 或 1900M）。合并单文件请使用 merge-pack。");

        Console.WriteLine($"[split-pack] Input      : {inPath}");
        Console.WriteLine($"[split-pack] Output Base: {outPath}");
        Console.WriteLine($"[split-pack] Split Size : {Hashing.FormatBytes(maxVolumeBytes)}");

        var res = await WtPackVolumeTools.ConvertOrSplitAsync(
            inPath,
            outPath,
            maxVolumeBytes: maxVolumeBytes,
            keepSingleVolumePlainName: false,
            progress: CreateConsoleProgress());

        Console.WriteLine($"\nSplit Complete ({res.ElapsedSeconds}s):");
        Console.WriteLine($"  Primary Volume    : {res.PrimaryOutputPath}");
        Console.WriteLine($"  Total Size        : {Hashing.FormatBytes(res.TotalBytes)} ({res.OutputVolumeCount} volume(s))");
        foreach (string v in res.OutputVolumePaths)
            Console.WriteLine($"    - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
        return 0;
    }

    private static async Task<int> CmdMergePackAsync(string[] args)
    {
        var map = ParseArgs(args);
        string inPath = RequireArg(map, "in");
        string outPath = RequireArg(map, "out");

        Console.WriteLine($"[merge-pack] Input : {inPath}");
        Console.WriteLine($"[merge-pack] Output: {outPath}");

        var res = await WtPackVolumeTools.ConvertOrSplitAsync(
            inPath,
            outPath,
            maxVolumeBytes: 0,
            keepSingleVolumePlainName: true,
            progress: CreateConsoleProgress());

        Console.WriteLine($"\nMerge Complete ({res.ElapsedSeconds}s):");
        Console.WriteLine($"  Output Package    : {res.PrimaryOutputPath}");
        Console.WriteLine($"  Total Size        : {Hashing.FormatBytes(res.TotalBytes)} (from {res.InputVolumeCount} volume(s))");
        return 0;
    }

    private static async Task<int> CmdApplyPatchAsync(string[] args)
    {
        var map = ParseArgs(args);
        string currentWop = RequireArg(map, "wop");
        string patchPath = RequireArg(map, "patch");
        string? password = OptionalArg(map, "password");
        string targetDir = OptionalArg(map, "target") ?? currentWop;
        var extraDonors = MultiArg(map, "donor");
        bool includeInf = HasFlag(map, "include-infantry");
        bool forceCopy = HasFlag(map, "copy");
        bool dryRun = HasFlag(map, "dry-run");
        bool inheritSave = HasFlag(map, "inherit-save");
        bool backupSave = HasFlag(map, "backup-save");
        string? saveSource = OptionalArg(map, "save-source");
        bool keepDeleted = HasFlag(map, "keep-deleted");
        bool cleanExtra = HasFlag(map, "clean-extra");
        string? keepPattern = OptionalArg(map, "keep-pattern");

        DiffRetentionSelection? diffSelection = (keepDeleted || cleanExtra || !string.IsNullOrWhiteSpace(keepPattern))
            ? new DiffRetentionSelection
            {
                KeepAllDeletedFiles = keepDeleted,
                CleanAllLocalExtraFiles = cleanExtra,
                KeepPatterns = DiffFileManager.ParsePatterns(keepPattern)
            }
            : null;

        SaveInheritanceOptions? saveOptions = (inheritSave || backupSave || !string.IsNullOrWhiteSpace(saveSource))
            ? new SaveInheritanceOptions
            {
                Mode = !string.IsNullOrWhiteSpace(saveSource)
                    ? SaveInheritanceMode.InheritFromCustomDir
                    : SaveInheritanceMode.InheritFromSourceWop,
                CustomSourcePath = saveSource,
                BackupBeforeInPlaceUpgrade = backupSave
            }
            : null;

        using var deltaPack = WtPackReader.Open(patchPath, password);
        var donorPool = new DonorPool();
        Console.WriteLine($"[apply-patch] Indexing current WOP: {currentWop}");
        await donorPool.AddDonorDirectoryAsync(currentWop, label: "current_wop", progress: CreateConsoleProgress());
        foreach (string d in extraDonors)
        {
            Console.WriteLine($"[apply-patch] Indexing extra donor: {d}");
            await donorPool.AddDonorDirectoryAsync(d, progress: CreateConsoleProgress());
        }

        var plan = WopDeltaEngine.BuildMigrationPlan(
            deltaPack, donorPool, currentWop, targetDir,
            includeOptionalInfantry: includeInf,
            forceCopy: forceCopy,
            diffSelection: diffSelection,
            saveOptions: saveOptions);

        Console.WriteLine("\nWOP Migration Plan:");
        Console.WriteLine($"  Mode              : {(plan.IsInPlace ? "IN-PLACE (直接原地更迭)" : $"SIDE-BY-SIDE -> {plan.TargetDirectory}")}");
        Console.WriteLine($"  Transition        : {plan.ExpectedSourceVersion ?? "any"} -> {plan.TargetWopVersion}");
        Console.WriteLine($"  Keep Unchanged    : {plan.KeepInPlaceCount}");
        Console.WriteLine($"  Reuse Hardlink    : {plan.ReuseHardlinkCount} ({Hashing.FormatBytes(plan.ReuseHardlinkBytes)})");
        Console.WriteLine($"  Reuse Copy        : {plan.ReuseCopyCount} ({Hashing.FormatBytes(plan.ReuseCopyBytes)})");
        Console.WriteLine($"  Extract From Patch: {plan.ExtractCount} ({Hashing.FormatBytes(plan.ExtractBytes)})");
        Console.WriteLine($"  Delete Obsolete   : {plan.FilesToDelete.Count}");
        Console.WriteLine($"  Skip Optional     : {plan.SkipOptionalCount}");
        Console.WriteLine($"  Unresolved Missing: {plan.MissingCount} ({Hashing.FormatBytes(plan.MissingBytes)})");
        foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Console.WriteLine($"  {hint}");
        foreach (string missing in Synthesizer.DescribeMissing(plan.FileItems).Take(5))
            Console.WriteLine($"    {missing}");

        if (dryRun) return plan.MissingCount == 0 ? 0 : 3;

        var res = await WopDeltaEngine.ApplyMigrationAsync(plan, deltaPack, progress: CreateConsoleProgress(),
            createRestorePoint: !HasFlag(map, "no-restore-point"));
        Console.WriteLine($"\nWOP Migration Complete ({res.ElapsedSeconds}s) -> {res.TargetDirectory}");
        Console.WriteLine($"  New Version: {res.TargetWopVersion} | Kept: {res.KeptUnchangedCount} | Hardlinked: {res.HardlinkedCount} | Extracted: {res.ExtractedCount} | Deleted: {res.DeletedCount}");
        PrintRecoveryLocations(res.RestorePointId, res.BackupPath);
        return 0;
    }

    private static async Task<int> CmdPlanOrSynthesizeAsync(string[] args, bool execute)
    {
        var map = ParseArgs(args);
        var donors = MultiArg(map, "donor");
        string? packPath = OptionalArg(map, "pack");
        string? password = OptionalArg(map, "password");
        string? recipePath = OptionalArg(map, "recipe");
        string targetDir = RequireArg(map, "target");
        var reuseMode = ParseReuseMode(OptionalArg(map, "reuse-mode"));
        bool includeInfantry = HasFlag(map, "include-infantry");
        bool forceCopy = HasFlag(map, "copy");
        bool repair = HasFlag(map, "repair");
        bool overwriteConfig = HasFlag(map, "overwrite-config");
        var saveOptions = BuildCliSaveOptions(map);
        string? cachePath = OptionalArg(map, "cache");

        using IObjectProvider provider = !string.IsNullOrEmpty(packPath)
            ? WtPackReader.Open(packPath, password)
            : NullObjectProvider.Instance;

        // If user passes a WOP upgrade/downgrade delta .wtpack directly to plan/synthesize, handle seamlessly!
        if (provider is WtPackReader deltaReader && deltaReader.PackKind == PackKind.WopDeltaPatch && !repair)
        {
            var deltaPool = new DonorPool();
            bool targetHasWop = Directory.Exists(Path.Combine(targetDir, "client"));
            if (targetHasWop)
            {
                Console.WriteLine($"[upgrade] Indexing existing target WOP for in-place upgrade/downgrade: {targetDir}");
                await deltaPool.AddDonorDirectoryAsync(targetDir, label: "target_wop", progress: CreateConsoleProgress());
            }
            foreach (string d in donors)
            {
                if (Path.GetFullPath(d).Equals(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
                Console.WriteLine($"[donor] Scanning: {d}");
                await deltaPool.AddDonorDirectoryAsync(d, cacheFilePath: cachePath, progress: CreateConsoleProgress());
            }

            string baseWop = targetHasWop ? targetDir : (donors.FirstOrDefault() ?? targetDir);
            var mPlan = WopDeltaEngine.BuildMigrationPlan(
                deltaReader, deltaPool, baseWop, targetDir,
                includeOptionalInfantry: includeInfantry,
                forceCopy: forceCopy,
                overwriteUserInit: overwriteConfig,
                saveOptions: saveOptions);

            Console.WriteLine("\nWOP Upgrade / Downgrade Plan (Auto-detected Delta Pack):");
            Console.WriteLine($"  Mode              : {(mPlan.IsInPlace ? "IN-PLACE (原地更迭)" : $"SIDE-BY-SIDE -> {mPlan.TargetDirectory}")}");
            Console.WriteLine($"  Transition        : {mPlan.ExpectedSourceVersion ?? "any"} -> {mPlan.TargetWopVersion}");
            Console.WriteLine($"  Keep Unchanged    : {mPlan.KeepInPlaceCount}");
            Console.WriteLine($"  Reuse Hardlink    : {mPlan.ReuseHardlinkCount} ({Hashing.FormatBytes(mPlan.ReuseHardlinkBytes)})");
            Console.WriteLine($"  Reuse Copy        : {mPlan.ReuseCopyCount} ({Hashing.FormatBytes(mPlan.ReuseCopyBytes)})");
            Console.WriteLine($"  Extract From Patch: {mPlan.ExtractCount} ({Hashing.FormatBytes(mPlan.ExtractBytes)})");
            Console.WriteLine($"  Delete Obsolete   : {mPlan.FilesToDelete.Count}");
            Console.WriteLine($"  Skip Optional     : {mPlan.SkipOptionalCount}");
            Console.WriteLine($"  Unresolved Missing: {mPlan.MissingCount} ({Hashing.FormatBytes(mPlan.MissingBytes)})");
            foreach (string hint in mPlan.CopyDiagnostics?.FormatHints() ?? []) Console.WriteLine($"  {hint}");
            foreach (string missing in Synthesizer.DescribeMissing(mPlan.FileItems).Take(5))
                Console.WriteLine($"    {missing}");

            if (!execute) return mPlan.MissingCount == 0 ? 0 : 3;

            var mRes = await WopDeltaEngine.ApplyMigrationAsync(mPlan, deltaReader, progress: CreateConsoleProgress(),
                createRestorePoint: !HasFlag(map, "no-restore-point"));
            Console.WriteLine($"\nWOP Upgrade/Downgrade Complete ({mRes.ElapsedSeconds}s) -> {mRes.TargetDirectory}");
            Console.WriteLine($"  Version: {mRes.TargetWopVersion} | Kept: {mRes.KeptUnchangedCount} | Hardlinked: {mRes.HardlinkedCount} | Extracted: {mRes.ExtractedCount} | Deleted: {mRes.DeletedCount}");

            PrintSaveResult(mRes.SaveResult);
            PrintRecoveryLocations(mRes.RestorePointId, mRes.BackupPath);
            return 0;
        }

        RecipeDocument recipe;
        if (!string.IsNullOrEmpty(recipePath))
        {
            recipe = RecipeSerializer.LoadAny(recipePath, password);
        }
        else
        {
            var embedded = provider.GetEmbeddedRecipes();
            if (embedded.Count == 0)
                throw new ArgumentException("Provide --recipe or a --pack containing an embedded recipe.");
            recipe = embedded[0];
        }

        var donorPool = new DonorPool();
        foreach (string d in donors)
        {
            Console.WriteLine($"[donor] Scanning: {d}");
            await donorPool.AddDonorDirectoryAsync(d, cacheFilePath: cachePath, progress: CreateConsoleProgress());
        }

        ISet<string>? onlyPaths = null;
        if (repair && Directory.Exists(targetDir))
        {
            Console.WriteLine($"[repair] Running quick verification on existing target: {targetDir}");
            var vr = await Verifier.VerifyDirectoryAsync(recipe, targetDir, VerifyMode.Quick, progress: CreateConsoleProgress());
            onlyPaths = vr.Items
                .Where(i => i.Status is VerifyStatus.Missing or VerifyStatus.SizeMismatch or VerifyStatus.HashMismatch
                    || (includeInfantry && i.Status == VerifyStatus.OptionalMissing))
                .Select(i => i.RelPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Console.WriteLine($"[repair] Found {onlyPaths.Count} file(s) needing repair.");
            if (onlyPaths.Count == 0)
            {
                Console.WriteLine("[repair] Installation is already healthy. Nothing to do.");
                return 0;
            }
        }

        var plan = Synthesizer.BuildPlan(
            recipe,
            donorPool,
            provider,
            targetDir,
            reuseMode: reuseMode,
            includeOptionalInfantry: includeInfantry,
            forceCopy: forceCopy,
            overwriteExistingUserInit: overwriteConfig,
            onlyPaths: onlyPaths);

        Console.WriteLine("\nSynthesis Plan:");
        Console.WriteLine($"  Target WOP        : {plan.WopVersion} ({plan.RecipeId})");
        Console.WriteLine($"  Reuse Strategy    : {plan.ReuseMode}");
        Console.WriteLine($"  Output Directory  : {plan.TargetDirectory}");
        Console.WriteLine($"  Reuse Hardlink    : {plan.HardlinkCount,6} files ({Hashing.FormatBytes(plan.HardlinkBytes),10}) [0 extra disk space]");
        Console.WriteLine($"  Reuse Copy        : {plan.CopyCount,6} files ({Hashing.FormatBytes(plan.CopyBytes),10})");
        Console.WriteLine($"  Content-Recovered : {plan.ContentRecoveredCount,6} files ({Hashing.FormatBytes(plan.ContentRecoveredBytes),10}) [cross-path match]");
        Console.WriteLine($"  Extract From Pack : {plan.ExtractCount,6} files ({Hashing.FormatBytes(plan.ExtractBytes),10})");
        if (plan.CompatFallbackToDonorCount > 0)
            Console.WriteLine($"  Compat Fallback   : {plan.CompatFallbackToDonorCount,6} non-model files fell back to exact online donor (pack was built in SmallerSize mode)");
        Console.WriteLine($"  Skip Optional DLC : {plan.SkipOptionalCount,6} files ({Hashing.FormatBytes(plan.SkipOptionalBytes),10})");
        Console.WriteLine($"  Keep User Init    : {plan.KeepUserInitCount,6} files");
        Console.WriteLine($"  Unresolved Missing: {plan.MissingCount,6} files ({Hashing.FormatBytes(plan.MissingBytes),10})");
        foreach (string missing in Synthesizer.DescribeMissing(plan.Items).Take(5))
            Console.WriteLine($"    {missing}");
        Console.WriteLine($"  Extra Disk Needed : {Hashing.FormatBytes(plan.EstimatedDiskBytesNeeded)}");
        foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Console.WriteLine($"  {hint}");

        var compat = CompatibilityEvaluator.EvaluateExact(donorPool, recipe, provider, reuseMode, includeInfantry);
        Console.WriteLine($"  Compat Rating     : {compat.Grade} ({compat.Score}/100) — {compat.VerdictTitle} [{compat.VersionRelationLabel}]");

        if (!execute) return plan.MissingCount == 0 ? 0 : 3;

        Console.WriteLine("\n[synthesize] Executing plan...");
        var res = await Synthesizer.ExecuteAsync(plan, provider, progress: CreateConsoleProgress(),
            createRestorePoint: !HasFlag(map, "no-restore-point"), saveOptions: saveOptions);
        Console.WriteLine($"\nSynthesis Complete ({res.ElapsedSeconds}s) -> {res.TargetDirectory}");
        Console.WriteLine($"  Hardlinked: {res.HardlinkedCount} | Existing links kept: {res.PreservedHardlinkCount} | Copied: {res.CopiedCount} | Extracted: {res.ExtractedCount} | Skipped Optional: {res.SkippedOptionalCount}");

        PrintSaveResult(res.SaveResult);
        PrintRecoveryLocations(res.RestorePointId, null);
        return 0;
    }

    private static SaveInheritanceOptions? BuildCliSaveOptions(Dictionary<string, List<string>> map)
    {
        var mode = ParseSaveMode(OptionalArg(map, "save-mode") ?? "none");
        return mode == SaveTemplateMode.None ? null : new SaveInheritanceOptions
        {
            Mode = mode == SaveTemplateMode.StarterEmpty ? SaveInheritanceMode.TemplateStarterEmpty : SaveInheritanceMode.TemplateFullUnlock,
            OverwriteExistingAccounts = HasFlag(map, "overwrite-save")
        };
    }

    private static void PrintSaveResult(SaveInheritanceResult? result)
    {
        if (result?.TemplateResult is not { } save) return;
        Console.WriteLine(save.SkippedBecauseExists
            ? $"  [save] Save/{save.AccountName} already exists; skipped (pass --overwrite-save to replace)."
            : $"  [save] Installed {save.Mode} template into Save/{save.AccountName} ({save.FilesWritten} files).");
    }

    private static SaveTemplateMode ParseSaveMode(string s) => s.ToLowerInvariant() switch
    {
        "empty" or "starter" => SaveTemplateMode.StarterEmpty,
        "full" or "unlock" or "all" => SaveTemplateMode.FullUnlock,
        _ => SaveTemplateMode.None
    };

    private static int CmdInitSave(string[] args)
    {
        var map = ParseArgs(args);
        string targetDir = RequireArg(map, "target");
        string modeStr = RequireArg(map, "mode");
        bool overwrite = HasFlag(map, "overwrite");
        var mode = ParseSaveMode(modeStr);
        if (mode == SaveTemplateMode.None)
            throw new ArgumentException("Specify --mode empty or --mode full.");

        var res = SaveTemplateManager.InstallTemplate(targetDir, mode, overwriteExisting: overwrite);
        if (res.SkippedBecauseExists)
        {
            Console.WriteLine($"[init-save] Save/{res.AccountName} already exists in {res.TargetWopDir}. Pass --overwrite to replace.");
            return 5;
        }
        Console.WriteLine($"[init-save] Created {res.Mode} save in {res.TargetWopDir}\\Save\\{res.AccountName} ({res.FilesWritten} files; login: {res.AccountName} / {res.AccountName}).");
        return 0;
    }

    private static async Task<int> CmdVerifyAsync(string[] args)
    {
        var map = ParseArgs(args);
        string recipePath = RequireArg(map, "recipe");
        string? password = OptionalArg(map, "password");
        string targetDir = RequireArg(map, "target");
        string modeStr = OptionalArg(map, "mode") ?? "quick";
        bool strictUser = HasFlag(map, "strict-user");
        string? outJson = OptionalArg(map, "out-json");

        VerifyMode mode = modeStr.Equals("full", StringComparison.OrdinalIgnoreCase)
            ? VerifyMode.FullSha256
            : VerifyMode.Quick;

        var recipe = RecipeSerializer.LoadAny(recipePath, password);
        Console.WriteLine($"[verify] Target: {targetDir}");
        Console.WriteLine($"[verify] Recipe: {recipe.WopVersion} ({recipe.Files.Count} files) | Mode: {mode}");

        var report = await Verifier.VerifyDirectoryAsync(
            recipe,
            targetDir,
            mode: mode,
            strictUserInit: strictUser,
            progress: CreateConsoleProgress());

        Console.WriteLine($"\nVerification Result ({report.ElapsedSeconds}s): {(report.IsHealthy ? "HEALTHY (PASS)" : "ISSUES FOUND")}");
        Console.WriteLine($"  PASS             : {report.PassCount}");
        Console.WriteLine($"  USER_DATA_SKIP   : {report.UserDataSkippedCount}");
        Console.WriteLine($"  OPTIONAL_MISSING : {report.OptionalMissingCount}");
        Console.WriteLine($"  PROBLEMS         : {report.ProblemCount}");

        foreach (var bad in report.Items
            .Where(i => i.Status is VerifyStatus.Missing or VerifyStatus.SizeMismatch or VerifyStatus.HashMismatch)
            .Take(30))
        {
            Console.WriteLine($"    [{bad.Status,-13}] {bad.RelPath}");
        }

        if (!string.IsNullOrEmpty(outJson))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outJson))!);
            File.WriteAllText(outJson, JsonSerializer.Serialize(report, RecipeSerializer.JsonOptions), new UTF8Encoding(false));
            Console.WriteLine($"  Report written -> {Path.GetFullPath(outJson)}");
        }

        return report.IsHealthy ? 0 : 4;
    }

    private static int CmdShaExport(string[] args)
    {
        var map = ParseArgs(args);
        string recipePath = RequireArg(map, "recipe");
        string? password = OptionalArg(map, "password");
        string outPath = RequireArg(map, "out");
        bool includeOpt = !HasFlag(map, "exclude-optional");

        var recipe = RecipeSerializer.LoadAny(recipePath, password);
        RecipeSerializer.ExportSha256SumFile(recipe, outPath, includeOpt);
        Console.WriteLine($"[sha-export] Exported SHA-256 manifest -> {Path.GetFullPath(outPath)}");
        return 0;
    }

    private static int CmdInspectPack(string[] args)
    {
        var map = ParseArgs(args);
        string packPath = RequireArg(map, "pack");
        string? password = OptionalArg(map, "password");
        using var reader = WtPackReader.Open(packPath, password);

        Console.WriteLine($"Package      : {reader.PackagePath}");
        Console.WriteLine($"Format       : v{reader.FormatVersion}");
        Console.WriteLine($"Encrypted    : {(reader.IsEncrypted ? "Yes (AES-256)" : "No")}");
        Console.WriteLine($"Backing Kind : {reader.BackingKind} ({reader.VolumeCount} volume(s))");
        if (!string.IsNullOrEmpty(reader.SourceDescriptor.InnerZipEntryName))
            Console.WriteLine($"ZIP Entry    : {reader.SourceDescriptor.InnerZipEntryName}");
        if (reader.VolumeCount > 1)
        {
            foreach (var seg in reader.SourceDescriptor.Segments)
                Console.WriteLine($"  [vol] {Path.GetFileName(seg.FilePath)} ({Hashing.FormatBytes(seg.Length)})");
        }
        Console.WriteLine($"Pack Kind    : {reader.PackKind}");
        Console.WriteLine($"Logical Size : {Hashing.FormatBytes(reader.PackageFileSize)}");
        Console.WriteLine($"Reuse Mode   : {reader.PackReuseMode}");
        if (!string.IsNullOrEmpty(reader.SourceWopVersion))
            Console.WriteLine($"Source WOP   : {reader.SourceWopVersion} ({reader.SourceRecipeId})");
        if (reader.DeletedPaths.Count > 0)
            Console.WriteLine($"Deleted Paths: {reader.DeletedPaths.Count}");
        Console.WriteLine($"Created UTC  : {reader.CreatedAtUtc}");
        Console.WriteLine($"Description  : {reader.Description}");
        Console.WriteLine($"CAS Objects  : {reader.ObjectCount}");
        Console.WriteLine($"Recipes ({reader.GetEmbeddedRecipes().Count}):");
        foreach (var r in reader.GetEmbeddedRecipes())
        {
            Console.WriteLine($"  - {r.RecipeId} | {r.WopVersion} | Engine {r.EngineVersion} | {r.Files.Count} files ({Hashing.FormatBytes(r.TotalBytes)})");
        }
        return 0;
    }

    private static async Task<int> CmdCompatAsync(string[] args)
    {
        var map = ParseArgs(args);
        var donors = MultiArg(map, "donor");
        string? packPath = OptionalArg(map, "pack");
        string? password = OptionalArg(map, "password");
        string? recipePath = OptionalArg(map, "recipe");
        var reuseMode = ParseReuseMode(OptionalArg(map, "reuse-mode"));
        bool includeInfantry = HasFlag(map, "include-infantry");
        bool quickOnly = HasFlag(map, "quick");
        string? outJson = OptionalArg(map, "out-json");
        string? cachePath = OptionalArg(map, "cache");

        using IObjectProvider provider = !string.IsNullOrEmpty(packPath)
            ? WtPackReader.Open(packPath, password)
            : NullObjectProvider.Instance;

        RecipeDocument recipe;
        if (!string.IsNullOrEmpty(recipePath))
        {
            recipe = RecipeSerializer.LoadAny(recipePath, password);
        }
        else
        {
            var embedded = provider.GetEmbeddedRecipes();
            if (embedded.Count == 0)
                throw new ArgumentException("Provide --recipe or a --pack containing an embedded recipe.");
            recipe = embedded[0];
        }

        if (donors.Count == 0 && !HasFlag(map, "no-discover"))
        {
            donors = DonorPool.AutoDiscoverWarThunderDirectories();
            if (donors.Count > 0)
                Console.WriteLine($"[compat] Auto-discovered {donors.Count} local client(s): {string.Join(", ", donors)}");
        }

        CompatibilityReport report;
        if (quickOnly)
        {
            report = CompatibilityEvaluator.EvaluateQuick(donors, recipe, provider, reuseMode, includeInfantry);
        }
        else
        {
            var pool = new DonorPool();
            foreach (string d in donors)
            {
                Console.WriteLine($"[compat] Scanning local client: {d}");
                await pool.AddDonorDirectoryAsync(d, cacheFilePath: cachePath, progress: CreateConsoleProgress());
            }
            report = CompatibilityEvaluator.EvaluateExact(pool, recipe, provider, reuseMode, includeInfantry);
        }

        Console.WriteLine();
        Console.WriteLine(report.FormatTextReport());

        if (!string.IsNullOrEmpty(outJson))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outJson));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outJson, JsonSerializer.Serialize(report, RecipeSerializer.JsonOptions), new UTF8Encoding(false));
            Console.WriteLine($"[compat] Saved JSON report -> {Path.GetFullPath(outJson)}");
        }

        return report.CanSynthesize == false ? 3 : 0;
    }

    private static async Task<int> CmdMatrixAsync(string[] args)
    {
        var map = ParseArgs(args);
        var recipePaths = MultiArg(map, "recipe");
        var donorPaths = MultiArg(map, "donor");
        string? password = OptionalArg(map, "password");
        if (recipePaths.Count == 0 || donorPaths.Count == 0)
            throw new ArgumentException("Provide at least one --recipe and one --donor.");

        var recipes = recipePaths.Select(p => RecipeSerializer.LoadAny(p, password)).ToList();
        var pools = new List<DonorPool>();
        foreach (string d in donorPaths)
        {
            var pool = new DonorPool();
            await pool.AddDonorDirectoryAsync(d, progress: CreateConsoleProgress());
            pools.Add(pool);
        }

        Console.WriteLine("\nMulti-Version Coverage Matrix (Excluding Optional Infantry):");
        Console.WriteLine($"{"WOP Recipe",-26} | {"Online Donor",-24} | {"Reusable",-14} | {"Delta Raw",-12} | {"Delta Files",11}");
        Console.WriteLine(new string('-', 98));
        foreach (var r in recipes)
        {
            foreach (var p in pools)
            {
                var plan = Synthesizer.BuildPlan(r, p, NullObjectProvider.Instance, targetDirectory: "C:\\_matrix_dummy", includeOptionalInfantry: false);
                var src = p.Sources[0];
                string donorLabel = $"{src.Label} ({src.DetectedVersion ?? "?"})";
                long reusable = plan.HardlinkBytes + plan.CopyBytes;
                Console.WriteLine($"{r.WopVersion,-26} | {donorLabel,-24} | {Hashing.FormatBytes(reusable),-14} | {Hashing.FormatBytes(plan.MissingBytes),-12} | {plan.MissingCount,11}");
            }
        }
        return 0;
    }

    private static int CmdDiscover()
    {
        var dirs = DonorPool.AutoDiscoverWarThunderDirectories();
        Console.WriteLine($"Discovered {dirs.Count} War Thunder installation(s):");
        foreach (string d in dirs)
        {
            string ver = DonorPool.DetectClientVersion(d) ?? "unknown";
            Console.WriteLine($"  - {d} (version: {ver})");
        }
        return 0;
    }
}
