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
        args = InitializeLocalization(args);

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
                "locales" => CmdLocales(),
                "export-locale" => CmdExportLocale(rest),
                "backup-create" or "backup-list" or "backup-inspect" or "backup-verify" or "backup-diff"
                    or "backup-restore" or "backup-prune" => await CmdBackupAsync(cmd, rest),
                "snapshot-list" or "snapshot-preview" or "snapshot-rollback" or "snapshot-delete"
                    or "snapshot-recover" => await CmdSnapshotAsync(cmd, rest),
                _ => UnknownCommand(cmd)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(L.F("cli.err.prefix", ex.Message));
            return 1;
        }
    }

    private static string[] InitializeLocalization(string[] args)
    {
        WtSynthLocalization.RegisterAssembly(typeof(Program).Assembly);
        WtSynthLocalization.RegisterDefaultExternalDirectories();

        string? cliLang = null;
        var extraLocaleDirs = new List<string>();
        var remaining = new List<string>(args.Length);

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                cliLang = args[++i];
                continue;
            }
            if (a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                cliLang = a["--lang=".Length..];
                continue;
            }
            if (a.Equals("--locale-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                extraLocaleDirs.Add(args[++i]);
                continue;
            }
            if (a.StartsWith("--locale-dir=", StringComparison.OrdinalIgnoreCase))
            {
                extraLocaleDirs.Add(a["--locale-dir=".Length..]);
                continue;
            }
            remaining.Add(a);
        }

        foreach (string dir in extraLocaleDirs)
            WtSynthLocalization.RegisterExternalDirectory(dir);

        string preferred = !string.IsNullOrWhiteSpace(cliLang)
            ? cliLang
            : Environment.GetEnvironmentVariable("WTSYNTH_LANG") ?? WtSynthLocalization.AutoLanguageCode;
        WtSynthLocalization.SetLanguage(preferred);

        return remaining.ToArray();
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine(L.F("cli.err.unknown_cmd", cmd));
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(L.T("cli.usage"));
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
            throw new ArgumentException(L.F("cli.err.missing_opt", key));
        return list[0];
    }

    private static string? OptionalArg(Dictionary<string, List<string>> map, string key)
        => map.TryGetValue(key, out var list) && list.Count > 0 && list[0] != FlagSentinel ? list[0] : null;

    private static bool HasFlag(Dictionary<string, List<string>> map, string key)
        => map.ContainsKey(key);

    private static List<string> MultiArg(Dictionary<string, List<string>> map, string key)
        => map.TryGetValue(key, out var list) ? list.Where(x => x != FlagSentinel).ToList() : new List<string>();

    private static string FormatPhase(string phase) => phase switch
    {
        "scan_donor" => L.T("cli.phase.scan_donor"),
        "diff_scan" => L.T("cli.phase.diff_scan"),
        "ingest" => L.T("cli.phase.ingest"),
        "synthesize" => L.T("cli.phase.synthesize"),
        "pack_decode" => L.T("cli.phase.pack_decode"),
        "delta_pack" or "pack" => L.T("cli.phase.pack"),
        "verify" => L.T("cli.phase.verify"),
        "backup_create" => L.T("cli.phase.backup_create"),
        "backup_verify" => L.T("cli.phase.backup_verify"),
        "backup_restore" => L.T("cli.phase.backup_restore"),
        "split_pack" => L.T("cli.phase.split_pack"),
        "merge_pack" => L.T("cli.phase.merge_pack"),
        "convert_pack" => L.T("cli.phase.convert_pack"),
        _ => phase
    };

    private static IProgress<ProgressUpdate> CreateConsoleProgress()
    {
        long lastTick = 0;
        return new Progress<ProgressUpdate>(u =>
        {
            long now = Environment.TickCount64;
            if (u.Completed < u.Total && now - lastTick < 1500) return;
            lastTick = now;
            double pct = u.TotalBytes > 0 ? (double)u.BytesProcessed / u.TotalBytes * 100.0 : (u.Total > 0 ? (double)u.Completed / u.Total * 100.0 : 100.0);
            Console.WriteLine($"  [{FormatPhase(u.Phase)}] {u.Completed}/{u.Total} ({pct:F1}%) | {Hashing.FormatBytes(u.BytesProcessed)}/{Hashing.FormatBytes(u.TotalBytes)}");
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

        Console.WriteLine(L.F("cli.ingest.scanning", wopDir));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(
            wopDir,
            wopVersionOverride: ver,
            progress: CreateConsoleProgress());
        sw.Stop();

        RecipeSerializer.SaveJson(recipe, outJson);
        Console.WriteLine(L.F("cli.ingest.saved_json", Path.GetFullPath(outJson)));

        if (!string.IsNullOrEmpty(outBr))
        {
            RecipeSerializer.SaveCompressed(recipe, outBr);
            Console.WriteLine(L.F("cli.ingest.saved_br", Path.GetFullPath(outBr), Hashing.FormatBytes(new FileInfo(outBr).Length)));
        }
        if (!string.IsNullOrEmpty(outSha))
        {
            RecipeSerializer.ExportSha256SumFile(recipe, outSha);
            Console.WriteLine(L.F("cli.ingest.saved_sha", Path.GetFullPath(outSha)));
        }

        var byRole = recipe.Files.GroupBy(f => f.Role).OrderBy(g => g.Key);
        Console.WriteLine(L.F("cli.ingest.summary", sw.Elapsed.TotalSeconds, recipe.WopVersion, recipe.EngineVersion));
        Console.WriteLine(L.F("cli.ingest.total_files", recipe.Files.Count, Hashing.FormatBytes(recipe.TotalBytes)));
        foreach (var g in byRole)
        {
            Console.WriteLine(L.F("cli.ingest.role_line", g.Key.ToString().PadRight(14), g.Count(), Hashing.FormatBytes(g.Sum(x => x.Size))));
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
        Console.WriteLine(L.F("cli.manifest.done", recipe.WopVersion, recipe.Files.Count, Path.GetFullPath(outputPath)));
        return 0;
    }

    private static ReuseMode ParseReuseMode(string? s) => (s ?? "smaller").ToLowerInvariant() switch
    {
        "absolute" or "abs" or "standalone" or "full" or "cross-major" => ReuseMode.AbsoluteCompatibilityStandalone,
        "compat" or "compatibility" or "models" or "models-only" => ReuseMode.BetterCompatibilityModelsOnly,
        _ => ReuseMode.SmallerSizeAllMatching
    };

    private static MissingSkipPolicy ParseMissingSkipPolicy(Dictionary<string, List<string>> map)
    {
        if (HasFlag(map, "force-skip-missing")) return MissingSkipPolicy.AllowAll;
        if (HasFlag(map, "skip-missing")) return MissingSkipPolicy.AllowNonCoreOnly;
        return MissingSkipPolicy.Disallow;
    }

    private static HashSet<string> ParseOptionalGroups(Dictionary<string, List<string>> map)
    {
        var list = new List<string>();
        if (HasFlag(map, "include-vulkan")) list.Add(Classification.OptionalGroupVulkan);
        if (HasFlag(map, "include-ulq")) list.Add(Classification.OptionalGroupUlq);
        if (HasFlag(map, "include-pacific")) list.Add(Classification.OptionalGroupPacific);
        if (HasFlag(map, "include-redundant")) list.Add(Classification.OptionalGroupRedundant);
        foreach (string raw in MultiArg(map, "include-optional"))
        {
            foreach (string token in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                list.Add(token);
        }
        return Classification.BuildEnabledOptionalGroups(HasFlag(map, "include-infantry"), list);
    }

    private static async Task<int> CmdPackAsync(string[] args)
    {
        var map = ParseArgs(args);
        var recipePaths = MultiArg(map, "recipe");
        var wopDirs = MultiArg(map, "wop");
        var onlineDirs = MultiArg(map, "online");
        string outPack = RequireArg(map, "out");
        var enabledOptionalGroups = ParseOptionalGroups(map);
        bool includeInfantry = enabledOptionalGroups.Contains(Classification.OptionalGroupInfantry);
        var reuseMode = ParseReuseMode(OptionalArg(map, "reuse-mode"));
        string? customVersion = OptionalArg(map, "custom-version");
        string? packDesc = OptionalArg(map, "pack-desc");
        string levelStr = OptionalArg(map, "level") ?? "fastest";
        int maxParallelism = 0;
        if (map.ContainsKey("jobs") && (!int.TryParse(OptionalArg(map, "jobs"), out maxParallelism) || maxParallelism < 0))
            throw new ArgumentException(L.T("cli.err.jobs"));
        string splitSpec = OptionalArg(map, "split-size") ?? "auto";
        long maxVolumeBytes = FileSystemHelper.ParseSplitSize(splitSpec, outPack);
        string? password = OptionalArg(map, "password");
        string? cacheDir = OptionalArg(map, "cache-dir");
        string? excludePattern = OptionalArg(map, "exclude-pattern");
        DiffRetentionSelection? diffSelection = !string.IsNullOrWhiteSpace(excludePattern)
            ? new DiffRetentionSelection { ExcludePatterns = DiffFileManager.ParsePatterns(excludePattern) }
            : null;

        if (wopDirs.Count == 0)
            throw new ArgumentException(L.T("cli.err.pack_need_wop"));
        if (recipePaths.Count > 0 && recipePaths.Count != wopDirs.Count)
            throw new ArgumentException(L.T("cli.err.pack_recipe_count"));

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
                Console.WriteLine(L.F("cli.pack.auto_ingest", i + 1, wopDirs[i]));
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
            Console.WriteLine(L.T("cli.pack.abs_skip"));
        }
        else
        {
            for (int i = 0; i < onlineDirs.Count; i++)
            {
                Console.WriteLine(L.F("cli.pack.scan_online", i + 1, onlineDirs[i]));
                var pool = new DonorPool();
                string? cachePath = cacheDir != null ? Path.Combine(cacheDir, $"donor_cache_{i}.json") : null;
                await pool.AddDonorDirectoryAsync(onlineDirs[i], cacheFilePath: cachePath, maxParallelism: maxParallelism,
                    progress: CreateConsoleProgress());
                onlinePools.Add(pool);
            }
        }

        string splitLabel = maxVolumeBytes > 0 ? Hashing.FormatBytes(maxVolumeBytes) : L.T("cli.single_file");
        Console.WriteLine(L.F("cli.pack.building", Classification.GetReuseModeDisplayName(reuseMode), splitLabel, !string.IsNullOrEmpty(password), includeInfantry, level, outPack));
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
            maxParallelism: maxParallelism,
            enabledOptionalGroups: enabledOptionalGroups);

        Console.WriteLine(L.T("cli.pack.done_head"));
        Console.WriteLine(L.F("cli.pack.out_pkg", res.OutputPath));
        Console.WriteLine(L.F("cli.pack.pwd", res.IsEncrypted ? L.T("cli.yes_aes") : L.T("cli.no")));
        if (res.VolumeCount > 1)
        {
            Console.WriteLine(L.F("cli.pack.vols", res.VolumeCount));
            foreach (string v in res.OutputVolumePaths)
                Console.WriteLine($"    - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
        }
        Console.WriteLine(L.F("cli.pack.reuse_mode", Classification.GetReuseModeDisplayName(res.ReuseMode)));
        Console.WriteLine(L.F("cli.pack.objects", res.PackedUniqueObjects, Hashing.FormatBytes(res.TotalRawBytes)));
        Console.WriteLine(L.F("cli.pack.final_size", Hashing.FormatBytes(res.FinalPackageBytes), res.TotalRawBytes > 0 ? (double)res.FinalPackageBytes / res.TotalRawBytes * 100 : 0));
        Console.WriteLine(L.F("cli.pack.reused", res.SkippedByDonorCount, Hashing.FormatBytes(res.SkippedByDonorBytes)));
        Console.WriteLine(L.F("cli.pack.skipped_opt", res.SkippedOptionalCount, Hashing.FormatBytes(res.SkippedOptionalBytes)));
        Console.WriteLine(L.F("cli.pack.elapsed", res.ElapsedSeconds));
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
        var enabledOptionalGroups = ParseOptionalGroups(map);
        bool includeInf = enabledOptionalGroups.Contains(Classification.OptionalGroupInfantry);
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

        Console.WriteLine(L.F("cli.diff.from", fromPath));
        Console.WriteLine(L.F("cli.diff.to", toPath));
        if (maxVolumeBytes > 0)
            Console.WriteLine(L.F("cli.diff.split_limit", Hashing.FormatBytes(maxVolumeBytes)));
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
            progress: CreateConsoleProgress(),
            enabledOptionalGroups: enabledOptionalGroups);

        Console.WriteLine(L.T("cli.diff.done_head"));
        Console.WriteLine(L.F("cli.pack.out_pkg", res.OutputPath));
        Console.WriteLine(L.F("cli.pack.pwd", res.IsEncrypted ? L.T("cli.yes_aes") : L.T("cli.no")));
        if (res.VolumeCount > 1)
        {
            Console.WriteLine(L.F("cli.pack.vols", res.VolumeCount));
            foreach (string v in res.OutputVolumePaths)
                Console.WriteLine($"    - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
        }
        Console.WriteLine(L.F("cli.diff.transition", res.SourceWopVersion, res.TargetWopVersion));
        Console.WriteLine(L.F("cli.diff.unchanged", res.UnchangedCount, Hashing.FormatBytes(res.UnchangedBytes)));
        Console.WriteLine(L.F("cli.diff.added", res.AddedCount, Hashing.FormatBytes(res.AddedBytes)));
        Console.WriteLine(L.F("cli.diff.modified", res.ModifiedCount, Hashing.FormatBytes(res.ModifiedBytes)));
        Console.WriteLine(L.F("cli.diff.deleted", res.DeletedCount));
        Console.WriteLine(L.F("cli.pack.objects", res.PackedUniqueObjects, Hashing.FormatBytes(res.TotalRawPackedBytes)));
        Console.WriteLine(L.F("cli.pack.final_size", Hashing.FormatBytes(res.FinalPackageBytes), res.TotalRawPackedBytes > 0 ? (double)res.FinalPackageBytes / res.TotalRawPackedBytes * 100 : 0));
        if (res.UnbackedTargetDiffCount > 0)
            Console.WriteLine(L.F("cli.diff.unbacked", res.UnbackedTargetDiffCount));
        Console.WriteLine(L.F("cli.pack.elapsed", res.ElapsedSeconds));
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
            throw new ArgumentException(L.T("cli.err.split_size"));

        Console.WriteLine(L.F("cli.split.in", inPath));
        Console.WriteLine(L.F("cli.split.out", outPath));
        Console.WriteLine(L.F("cli.split.size", Hashing.FormatBytes(maxVolumeBytes)));

        var res = await WtPackVolumeTools.ConvertOrSplitAsync(
            inPath,
            outPath,
            maxVolumeBytes: maxVolumeBytes,
            keepSingleVolumePlainName: false,
            progress: CreateConsoleProgress());

        Console.WriteLine(L.F("cli.split.done_head", res.ElapsedSeconds));
        Console.WriteLine(L.F("cli.split.primary", res.PrimaryOutputPath));
        Console.WriteLine(L.F("cli.split.total", Hashing.FormatBytes(res.TotalBytes), res.OutputVolumeCount));
        foreach (string v in res.OutputVolumePaths)
            Console.WriteLine($"    - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
        return 0;
    }

    private static async Task<int> CmdMergePackAsync(string[] args)
    {
        var map = ParseArgs(args);
        string inPath = RequireArg(map, "in");
        string outPath = RequireArg(map, "out");

        Console.WriteLine(L.F("cli.merge.in", inPath));
        Console.WriteLine(L.F("cli.merge.out", outPath));

        var res = await WtPackVolumeTools.ConvertOrSplitAsync(
            inPath,
            outPath,
            maxVolumeBytes: 0,
            keepSingleVolumePlainName: true,
            progress: CreateConsoleProgress());

        Console.WriteLine(L.F("cli.merge.done_head", res.ElapsedSeconds));
        Console.WriteLine(L.F("cli.pack.out_pkg", res.PrimaryOutputPath));
        Console.WriteLine(L.F("cli.merge.total", Hashing.FormatBytes(res.TotalBytes), res.InputVolumeCount));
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
        var enabledOptionalGroups = ParseOptionalGroups(map);
        bool includeInf = enabledOptionalGroups.Contains(Classification.OptionalGroupInfantry);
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
        Console.WriteLine(L.F("cli.apply.index_cur", currentWop));
        await donorPool.AddDonorDirectoryAsync(currentWop, label: "current_wop", progress: CreateConsoleProgress());
        foreach (string d in extraDonors)
        {
            Console.WriteLine(L.F("cli.apply.index_extra", d));
            await donorPool.AddDonorDirectoryAsync(d, progress: CreateConsoleProgress());
        }

        var plan = WopDeltaEngine.BuildMigrationPlan(
            deltaPack, donorPool, currentWop, targetDir,
            includeOptionalInfantry: includeInf,
            forceCopy: forceCopy,
            diffSelection: diffSelection,
            saveOptions: saveOptions,
            enabledOptionalGroups: enabledOptionalGroups);

        Console.WriteLine(L.T("cli.apply.plan_head"));
        Console.WriteLine(L.F("cli.apply.mode_line", plan.IsInPlace ? L.T("cli.apply.mode_inplace") : L.F("cli.apply.mode_side", plan.TargetDirectory)));
        Console.WriteLine(L.F("cli.diff.transition", plan.ExpectedSourceVersion ?? L.T("cli.any_version"), plan.TargetWopVersion));
        Console.WriteLine(L.F("cli.apply.keep", plan.KeepInPlaceCount));
        Console.WriteLine(L.F("cli.apply.hl", plan.ReuseHardlinkCount, Hashing.FormatBytes(plan.ReuseHardlinkBytes)));
        Console.WriteLine(L.F("cli.apply.copy", plan.ReuseCopyCount, Hashing.FormatBytes(plan.ReuseCopyBytes)));
        Console.WriteLine(L.F("cli.apply.extract", plan.ExtractCount, Hashing.FormatBytes(plan.ExtractBytes)));
        Console.WriteLine(L.F("cli.apply.delete", plan.FilesToDelete.Count));
        Console.WriteLine(L.F("cli.apply.skip_opt", plan.SkipOptionalCount));
        Console.WriteLine(L.F("cli.apply.missing", plan.MissingCount, Hashing.FormatBytes(plan.MissingBytes)));
        foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Console.WriteLine($"  {hint}");
        foreach (string missing in Synthesizer.DescribeMissing(plan.FileItems).Take(5))
            Console.WriteLine($"    {missing}");

        if (dryRun) return plan.MissingCount == 0 ? 0 : 3;

        var skipPolicy = ParseMissingSkipPolicy(map);
        var res = await WopDeltaEngine.ApplyMigrationAsync(plan, deltaPack, progress: CreateConsoleProgress(),
            createRestorePoint: !HasFlag(map, "no-restore-point"), missingSkipPolicy: skipPolicy);
        Console.WriteLine(L.F("cli.apply.done_head", res.ElapsedSeconds, res.TargetDirectory));
        Console.WriteLine(L.F("cli.apply.done_stats", res.TargetWopVersion, res.KeptUnchangedCount, res.HardlinkedCount, res.ExtractedCount, res.DeletedCount));
        if (res.SkippedMissingCount > 0)
            Console.WriteLine($"  [warn] Skipped missing: {res.SkippedMissingCount} ({Hashing.FormatBytes(res.SkippedMissingBytes)}; core: {res.SkippedCoreMissingCount}) -> wtsynth_state.json");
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
        var enabledOptionalGroups = ParseOptionalGroups(map);
        bool includeInfantry = enabledOptionalGroups.Contains(Classification.OptionalGroupInfantry);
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
                Console.WriteLine(L.F("cli.synth.upgrade_index", targetDir));
                await deltaPool.AddDonorDirectoryAsync(targetDir, label: "target_wop", progress: CreateConsoleProgress());
            }
            foreach (string d in donors)
            {
                if (Path.GetFullPath(d).Equals(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
                Console.WriteLine(L.F("cli.synth.scan_donor", d));
                await deltaPool.AddDonorDirectoryAsync(d, cacheFilePath: cachePath, progress: CreateConsoleProgress());
            }

            string baseWop = targetHasWop ? targetDir : (donors.FirstOrDefault() ?? targetDir);
            var mPlan = WopDeltaEngine.BuildMigrationPlan(
                deltaReader, deltaPool, baseWop, targetDir,
                includeOptionalInfantry: includeInfantry,
                forceCopy: forceCopy,
                overwriteUserInit: overwriteConfig,
                saveOptions: saveOptions,
                enabledOptionalGroups: enabledOptionalGroups);

            Console.WriteLine(L.T("cli.synth.delta_plan_head"));
            Console.WriteLine(L.F("cli.apply.mode_line", mPlan.IsInPlace ? L.T("cli.apply.mode_inplace") : L.F("cli.apply.mode_side", mPlan.TargetDirectory)));
            Console.WriteLine(L.F("cli.diff.transition", mPlan.ExpectedSourceVersion ?? L.T("cli.any_version"), mPlan.TargetWopVersion));
            Console.WriteLine(L.F("cli.apply.keep", mPlan.KeepInPlaceCount));
            Console.WriteLine(L.F("cli.apply.hl", mPlan.ReuseHardlinkCount, Hashing.FormatBytes(mPlan.ReuseHardlinkBytes)));
            Console.WriteLine(L.F("cli.apply.copy", mPlan.ReuseCopyCount, Hashing.FormatBytes(mPlan.ReuseCopyBytes)));
            Console.WriteLine(L.F("cli.apply.extract", mPlan.ExtractCount, Hashing.FormatBytes(mPlan.ExtractBytes)));
            Console.WriteLine(L.F("cli.apply.delete", mPlan.FilesToDelete.Count));
            Console.WriteLine(L.F("cli.apply.skip_opt", mPlan.SkipOptionalCount));
            Console.WriteLine(L.F("cli.apply.missing", mPlan.MissingCount, Hashing.FormatBytes(mPlan.MissingBytes)));
            foreach (string hint in mPlan.CopyDiagnostics?.FormatHints() ?? []) Console.WriteLine($"  {hint}");
            foreach (string missing in Synthesizer.DescribeMissing(mPlan.FileItems).Take(5))
                Console.WriteLine($"    {missing}");

            if (!execute) return mPlan.MissingCount == 0 ? 0 : 3;

            var mSkipPolicy = ParseMissingSkipPolicy(map);
            var mRes = await WopDeltaEngine.ApplyMigrationAsync(mPlan, deltaReader, progress: CreateConsoleProgress(),
                createRestorePoint: !HasFlag(map, "no-restore-point"), missingSkipPolicy: mSkipPolicy);
            Console.WriteLine(L.F("cli.synth.delta_done_head", mRes.ElapsedSeconds, mRes.TargetDirectory));
            Console.WriteLine(L.F("cli.apply.done_stats", mRes.TargetWopVersion, mRes.KeptUnchangedCount, mRes.HardlinkedCount, mRes.ExtractedCount, mRes.DeletedCount));
            if (mRes.SkippedMissingCount > 0)
                Console.WriteLine($"  [warn] Skipped missing: {mRes.SkippedMissingCount} ({Hashing.FormatBytes(mRes.SkippedMissingBytes)}; core: {mRes.SkippedCoreMissingCount}) -> wtsynth_state.json");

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
                throw new ArgumentException(L.T("cli.err.need_recipe_or_pack"));
            recipe = embedded[0];
        }

        var donorPool = new DonorPool();
        foreach (string d in donors)
        {
            Console.WriteLine(L.F("cli.synth.scan_donor", d));
            await donorPool.AddDonorDirectoryAsync(d, cacheFilePath: cachePath, progress: CreateConsoleProgress());
        }

        ISet<string>? onlyPaths = null;
        if (repair && Directory.Exists(targetDir))
        {
            Console.WriteLine(L.F("cli.synth.repair_verify", targetDir));
            var vr = await Verifier.VerifyDirectoryAsync(recipe, targetDir, VerifyMode.Quick, progress: CreateConsoleProgress());
            onlyPaths = vr.Items
                .Where(i => i.Status is VerifyStatus.Missing or VerifyStatus.SizeMismatch or VerifyStatus.HashMismatch
                    || (i.Status == VerifyStatus.OptionalMissing && !string.IsNullOrEmpty(i.OptionalGroup) && enabledOptionalGroups.Contains(i.OptionalGroup)))
                .Select(i => i.RelPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Console.WriteLine(L.F("cli.synth.repair_found", onlyPaths.Count));
            if (onlyPaths.Count == 0)
            {
                Console.WriteLine(L.T("cli.synth.repair_healthy"));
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
            onlyPaths: onlyPaths,
            enabledOptionalGroups: enabledOptionalGroups);

        Console.WriteLine(L.T("cli.synth.plan_head"));
        Console.WriteLine(L.F("cli.synth.target_wop", plan.WopVersion, plan.RecipeId));
        Console.WriteLine(L.F("cli.pack.reuse_mode", Classification.GetReuseModeDisplayName(plan.ReuseMode)));
        Console.WriteLine(L.F("cli.synth.out_dir", plan.TargetDirectory));
        Console.WriteLine(L.F("cli.synth.hl_line", plan.HardlinkCount, Hashing.FormatBytes(plan.HardlinkBytes)));
        Console.WriteLine(L.F("cli.synth.copy_line", plan.CopyCount, Hashing.FormatBytes(plan.CopyBytes)));
        Console.WriteLine(L.F("cli.synth.recovered_line", plan.ContentRecoveredCount, Hashing.FormatBytes(plan.ContentRecoveredBytes)));
        Console.WriteLine(L.F("cli.synth.extract_line", plan.ExtractCount, Hashing.FormatBytes(plan.ExtractBytes)));
        if (plan.CompatFallbackToDonorCount > 0)
            Console.WriteLine(L.F("cli.synth.compat_fb", plan.CompatFallbackToDonorCount));
        Console.WriteLine(L.F("cli.synth.skip_opt_line", plan.SkipOptionalCount, Hashing.FormatBytes(plan.SkipOptionalBytes)));
        Console.WriteLine(L.F("cli.synth.keep_user_line", plan.KeepUserInitCount));
        Console.WriteLine(L.F("cli.synth.missing_line", plan.MissingCount, Hashing.FormatBytes(plan.MissingBytes)));
        foreach (string missing in Synthesizer.DescribeMissing(plan.Items).Take(5))
            Console.WriteLine($"    {missing}");
        Console.WriteLine(L.F("cli.synth.extra_disk", Hashing.FormatBytes(plan.EstimatedDiskBytesNeeded)));
        foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Console.WriteLine($"  {hint}");

        var compat = CompatibilityEvaluator.EvaluateExact(donorPool, recipe, provider, reuseMode, includeInfantry, enabledOptionalGroups);
        Console.WriteLine(L.F("cli.synth.compat_rating", compat.Grade, compat.Score, compat.VerdictTitle, compat.VersionRelationLabel));

        if (!execute) return plan.MissingCount == 0 ? 0 : 3;

        var skipPolicy = ParseMissingSkipPolicy(map);
        Console.WriteLine(L.T("cli.synth.executing"));
        var res = await Synthesizer.ExecuteAsync(plan, provider, progress: CreateConsoleProgress(),
            createRestorePoint: !HasFlag(map, "no-restore-point"), saveOptions: saveOptions, missingSkipPolicy: skipPolicy);
        Console.WriteLine(L.F("cli.synth.done_head", res.ElapsedSeconds, res.TargetDirectory));
        Console.WriteLine(L.F("cli.synth.done_stats", res.HardlinkedCount, res.PreservedHardlinkCount, res.CopiedCount, res.ExtractedCount, res.SkippedOptionalCount));
        if (res.SkippedMissingCount > 0)
            Console.WriteLine($"  [warn] Skipped missing: {res.SkippedMissingCount} ({Hashing.FormatBytes(res.SkippedMissingBytes)}; core: {res.SkippedCoreMissingCount}) -> wtsynth_state.json");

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
            ? L.F("cli.save.exists_skip", save.AccountName)
            : L.F("cli.save.installed", save.Mode, save.AccountName, save.FilesWritten));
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
            throw new ArgumentException(L.T("cli.err.save_mode"));

        var res = SaveTemplateManager.InstallTemplate(targetDir, mode, overwriteExisting: overwrite);
        if (res.SkippedBecauseExists)
        {
            Console.WriteLine(L.F("cli.initsave.exists", res.AccountName, res.TargetWopDir));
            return 5;
        }
        Console.WriteLine(L.F("cli.initsave.created", res.Mode, res.TargetWopDir, res.AccountName, res.FilesWritten));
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
        Console.WriteLine(L.F("cli.verify.target", targetDir));
        Console.WriteLine(L.F("cli.verify.recipe", recipe.WopVersion, recipe.Files.Count, mode == VerifyMode.FullSha256 ? L.T("cli.verify.mode_full") : L.T("cli.verify.mode_quick")));

        var report = await Verifier.VerifyDirectoryAsync(
            recipe,
            targetDir,
            mode: mode,
            strictUserInit: strictUser,
            progress: CreateConsoleProgress());

        Console.WriteLine(L.F("cli.verify.result_head", report.ElapsedSeconds, report.IsHealthy ? L.T("cli.verify.healthy") : L.T("cli.verify.issues")));
        Console.WriteLine(L.F("cli.verify.pass", report.PassCount));
        Console.WriteLine(L.F("cli.verify.user_skip", report.UserDataSkippedCount));
        Console.WriteLine(L.F("cli.verify.opt_miss", report.OptionalMissingCount));
        Console.WriteLine(L.F("cli.verify.problems", report.ProblemCount));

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
            Console.WriteLine(L.F("cli.verify.report_written", Path.GetFullPath(outJson)));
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
        Console.WriteLine(L.F("cli.sha.exported", Path.GetFullPath(outPath)));
        return 0;
    }

    private static int CmdInspectPack(string[] args)
    {
        var map = ParseArgs(args);
        string packPath = RequireArg(map, "pack");
        string? password = OptionalArg(map, "password");
        using var reader = WtPackReader.Open(packPath, password);

        Console.WriteLine(L.F("cli.inspect.pkg", reader.PackagePath));
        Console.WriteLine(L.F("cli.inspect.fmt", reader.FormatVersion));
        Console.WriteLine(L.F("cli.inspect.enc", reader.IsEncrypted ? L.T("cli.yes_aes") : L.T("cli.no")));
        Console.WriteLine(L.F("cli.inspect.backing", reader.BackingKind, reader.VolumeCount));
        if (!string.IsNullOrEmpty(reader.SourceDescriptor.InnerZipEntryName))
            Console.WriteLine(L.F("cli.inspect.zip_entry", reader.SourceDescriptor.InnerZipEntryName));
        if (reader.VolumeCount > 1)
        {
            foreach (var seg in reader.SourceDescriptor.Segments)
                Console.WriteLine($"  [vol] {Path.GetFileName(seg.FilePath)} ({Hashing.FormatBytes(seg.Length)})");
        }
        Console.WriteLine(L.F("cli.inspect.kind", reader.PackKind));
        Console.WriteLine(L.F("cli.inspect.size", Hashing.FormatBytes(reader.PackageFileSize)));
        Console.WriteLine(L.F("cli.inspect.reuse", Classification.GetReuseModeDisplayName(reader.PackReuseMode)));
        if (!string.IsNullOrEmpty(reader.SourceWopVersion))
            Console.WriteLine(L.F("cli.inspect.src_wop", reader.SourceWopVersion, reader.SourceRecipeId));
        if (reader.DeletedPaths.Count > 0)
            Console.WriteLine(L.F("cli.inspect.deleted", reader.DeletedPaths.Count));
        Console.WriteLine(L.F("cli.inspect.created", reader.CreatedAtUtc));
        Console.WriteLine(L.F("cli.inspect.desc", reader.Description));
        Console.WriteLine(L.F("cli.inspect.objects", reader.ObjectCount));
        Console.WriteLine(L.F("cli.inspect.recipes_head", reader.GetEmbeddedRecipes().Count));
        foreach (var r in reader.GetEmbeddedRecipes())
        {
            Console.WriteLine(L.F("cli.inspect.recipe_row", r.RecipeId, r.WopVersion, r.EngineVersion, r.Files.Count, Hashing.FormatBytes(r.TotalBytes)));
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
                throw new ArgumentException(L.T("cli.err.need_recipe_or_pack"));
            recipe = embedded[0];
        }

        if (donors.Count == 0 && !HasFlag(map, "no-discover"))
        {
            donors = DonorPool.AutoDiscoverWarThunderDirectories();
            if (donors.Count > 0)
                Console.WriteLine(L.F("cli.compat.discovered", donors.Count, string.Join(", ", donors)));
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
                Console.WriteLine(L.F("cli.compat.scanning", d));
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
            Console.WriteLine(L.F("cli.compat.saved_json", Path.GetFullPath(outJson)));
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
            throw new ArgumentException(L.T("cli.err.matrix_args"));

        var recipes = recipePaths.Select(p => RecipeSerializer.LoadAny(p, password)).ToList();
        var pools = new List<DonorPool>();
        foreach (string d in donorPaths)
        {
            var pool = new DonorPool();
            await pool.AddDonorDirectoryAsync(d, progress: CreateConsoleProgress());
            pools.Add(pool);
        }

        Console.WriteLine(L.T("cli.matrix.head"));
        Console.WriteLine($"{PadDisplayRight(L.T("cli.matrix.col_recipe"), 26)} | {PadDisplayRight(L.T("cli.matrix.col_donor"), 24)} | {PadDisplayRight(L.T("cli.matrix.col_reusable"), 14)} | {PadDisplayRight(L.T("cli.matrix.col_delta"), 12)} | {PadDisplayLeft(L.T("cli.matrix.col_files"), 11)}");
        Console.WriteLine(new string('-', 98));
        foreach (var r in recipes)
        {
            foreach (var p in pools)
            {
                var plan = Synthesizer.BuildPlan(r, p, NullObjectProvider.Instance, targetDirectory: "C:\\_matrix_dummy", includeOptionalInfantry: false);
                var src = p.Sources[0];
                string donorLabel = $"{src.Label} ({src.DetectedVersion ?? "?"})";
                long reusable = plan.HardlinkBytes + plan.CopyBytes;
                Console.WriteLine($"{PadDisplayRight(r.WopVersion, 26)} | {PadDisplayRight(donorLabel, 24)} | {PadDisplayRight(Hashing.FormatBytes(reusable), 14)} | {PadDisplayRight(Hashing.FormatBytes(plan.MissingBytes), 12)} | {plan.MissingCount,11}");
            }
        }
        return 0;
    }

    private static int CmdDiscover()
    {
        var dirs = DonorPool.AutoDiscoverWarThunderDirectories();
        Console.WriteLine(L.F("cli.discover.head", dirs.Count));
        foreach (string d in dirs)
        {
            string ver = DonorPool.DetectClientVersion(d) ?? L.T("cli.unknown");
            Console.WriteLine(L.F("cli.discover.row", d, ver));
        }
        return 0;
    }

    private static int CmdLocales()
    {
        Console.WriteLine(L.F("cli.locales.head", WtSynthLocalization.CurrentLanguage, WtSynthLocalization.RequestedLanguage));
        Console.WriteLine(L.F("cli.locales.dirs", WtSynthLocalization.AppLocalesDirectory, WtSynthLocalization.UserLocalesDirectory));
        string? envDir = Environment.GetEnvironmentVariable("WTSYNTH_LOCALE_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            Console.WriteLine(L.F("cli.locales.env_dir", envDir));

        var locales = WtSynthLocalization.GetAvailableLocales();
        Console.WriteLine(L.F("cli.locales.list_head", locales.Count));
        foreach (var loc in locales)
        {
            string tag = loc.IsBuiltIn
                ? (loc.HasExternalOverrides ? L.T("cli.locales.tag_override") : L.T("cli.locales.tag_builtin"))
                : L.T("cli.locales.tag_external");
            Console.WriteLine(L.F("cli.locales.row", loc.Code, loc.NativeName, loc.EnglishName, tag));
        }
        return 0;
    }

    private static int CmdExportLocale(string[] args)
    {
        var map = ParseArgs(args);
        string outPath = RequireArg(map, "out");
        string? fromLang = OptionalArg(map, "from") ?? WtSynthLocalization.CurrentLanguage;
        string? targetCode = OptionalArg(map, "code");
        if (string.IsNullOrWhiteSpace(targetCode))
        {
            string stem = Path.GetFileNameWithoutExtension(outPath);
            int dot = stem.LastIndexOf('.');
            targetCode = dot >= 0 && dot + 1 < stem.Length ? stem[(dot + 1)..] : stem;
        }
        WtSynthLocalization.ExportTemplate(outPath, sourceLanguageCode: fromLang, targetCode: targetCode);
        Console.WriteLine(L.F("cli.locales.exported", Path.GetFullPath(outPath), fromLang, targetCode));
        Console.WriteLine(L.T("cli.locales.export_tip"));
        return 0;
    }

    private static int MeasureDisplayWidth(string text)
    {
        int width = 0;
        foreach (char c in text)
            width += c >= 0x1100 ? 2 : 1;
        return width;
    }

    private static string PadDisplayRight(string text, int totalWidth)
    {
        int pad = totalWidth - MeasureDisplayWidth(text);
        return pad > 0 ? text + new string(' ', pad) : text;
    }

    private static string PadDisplayLeft(string text, int totalWidth)
    {
        int pad = totalWidth - MeasureDisplayWidth(text);
        return pad > 0 ? new string(' ', pad) + text : text;
    }
}
