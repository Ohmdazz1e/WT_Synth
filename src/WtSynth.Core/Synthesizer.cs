namespace WtSynth.Core;

public sealed class SynthesisResult
{
    public string TargetDirectory { get; set; } = "";
    public string WopVersion { get; set; } = "";
    public int HardlinkedCount { get; set; }
    public int CopiedCount { get; set; }
    public int ExtractedCount { get; set; }
    public int SkippedOptionalCount { get; set; }
    public int PreservedUserInitCount { get; set; }
    public double ElapsedSeconds { get; set; }
    public string? RestorePointId { get; set; }
    public SaveInheritanceResult? SaveResult { get; set; }
}

/// <summary>
/// Plans and executes transactional synthesis (or targeted repair) of a WOP directory
/// from DonorPool + IObjectProvider (.wtpack or future HTTP CAS).
/// Uses NTFS file-level HardLinks on same drive (0 extra space, no directory Junctions!).
/// </summary>
public static class Synthesizer
{
    public static SynthesisPlan BuildPlan(
        RecipeDocument recipe,
        DonorPool donorPool,
        IObjectProvider provider,
        string targetDirectory,
        ReuseMode reuseMode = ReuseMode.SmallerSizeAllMatching,
        bool includeOptionalInfantry = false,
        bool forceCopy = false,
        bool overwriteExistingUserInit = false,
        bool verifyDonorSha256 = false,
        ISet<string>? onlyPaths = null,
        DiffRetentionSelection? diffSelection = null)
    {
        string targetFull = Path.GetFullPath(targetDirectory);
        string targetVol = Path.GetPathRoot(targetFull) ?? "";
        bool targetSupportsHardlinks = !forceCopy && FileSystemHelper.SupportsHardLinks(targetFull);

        var plan = new SynthesisPlan
        {
            RecipeId = recipe.RecipeId,
            WopVersion = recipe.WopVersion,
            TargetDirectory = targetFull,
            ReuseMode = reuseMode,
            IncludeOptionalInfantry = includeOptionalInfantry,
            ForceCopyInsteadOfHardlink = forceCopy,
            OverwriteExistingUserInit = overwriteExistingUserInit,
            Donors = donorPool.Sources.ToList()
        };

        foreach (var entry in recipe.Files)
        {
            if (onlyPaths != null && !onlyPaths.Contains(entry.RelPath))
                continue;

            string destPath = Path.Combine(targetFull, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));

            // 1. Preserve existing user_init files unless explicitly overwriting or repairing
            if (onlyPaths == null && !overwriteExistingUserInit && entry.Role == FileRole.UserInit && File.Exists(destPath))
            {
                plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                continue;
            }

            // 1b. Honor advanced diff file selection when overwriting/synthesizing
            if (onlyPaths == null && diffSelection != null)
            {
                if (File.Exists(destPath) && diffSelection.IsKeptLocalByUserOrPattern(entry.RelPath))
                {
                    plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                    continue;
                }
                if (!File.Exists(destPath) && entry.Role != FileRole.OptionalDlc && diffSelection.IsExcludedByUserOrPattern(entry.RelPath))
                {
                    plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                    continue;
                }
            }

            bool effectiveIncludeInfantry = includeOptionalInfantry
                || (diffSelection?.ForceIncludeOptionalRelPaths.Contains(entry.RelPath) == true);
            if (entry.Role == FileRole.OptionalDlc && diffSelection != null
                && diffSelection.HasExplicitFileChoices
                && !diffSelection.ForceIncludeOptionalRelPaths.Contains(entry.RelPath)
                && diffSelection.ExcludedRelPaths.Contains(entry.RelPath))
            {
                effectiveIncludeInfantry = false;
            }

            bool hasProviderObj = provider.TryGetObjectInfo(entry.Sha256, out var objInfo) && objInfo != null;
            bool verifyMatch = verifyDonorSha256 || WtPackCompression.IsSegmentDeltaPath(entry.RelPath);
            bool isModelOrTex = Classification.IsModelOrTextureAsset(entry.RelPath);
            bool hasWopDonor = donorPool.Sources.Any(s => s.IsWopRoot);

            // Reuse strategy:
            //   - SmallerSizeAllMatching: prefer exact-matching DonorPool first for all assets (smallest disk usage).
            //   - BetterCompatibilityModelsOnly: prefer DonorPool first ONLY for 3D models & textures (.grp/.dxp.bin);
            //     non-model files extract independently from .wtpack first.
            //   - AbsoluteCompatibilityStandalone: extract EVERYTHING independently from .wtpack first (zero hardlinks,
            //     100% cross-major-version & standalone isolation); gracefully fall back to DonorPool only if absent in pack.
            bool preferDonorFirst = reuseMode switch
            {
                ReuseMode.SmallerSizeAllMatching =>
                    entry.Role is FileRole.ClientAsset or FileRole.OptionalDlc || hasWopDonor,
                ReuseMode.BetterCompatibilityModelsOnly =>
                    (entry.Role is FileRole.ClientAsset or FileRole.OptionalDlc && isModelOrTex) || (hasWopDonor && !hasProviderObj),
                ReuseMode.AbsoluteCompatibilityStandalone =>
                    false,
                _ => false
            };

            if (preferDonorFirst)
            {
                var (match, byContent) = donorPool.FindBestMatch(entry, targetVol, verifyMatch);
                if (match != null)
                {
                    bool canHardlink = targetSupportsHardlinks
                        && DonorPool.SameVolume(match.VolumeRoot, targetVol)
                        && Classification.IsSafeToHardlink(entry);

                    plan.Items.Add(new PlanItem
                    {
                        Entry = entry,
                        Action = canHardlink ? PlanAction.ReuseHardlink : PlanAction.ReuseCopy,
                        DonorFullPath = match.FullPath,
                        MatchedByContentAddress = byContent
                    });
                    continue;
                }
            }

            // 3. Extract from ObjectProvider (.wtpack or future HTTP CAS)
            string? providerIssue = null;
            if (hasProviderObj && PlanExtraction(entry, objInfo!, donorPool.Sources, out providerIssue) is { } extraction)
            {
                plan.Items.Add(extraction);
                continue;
            }

            // 3b. Compatibility mode graceful fallback: if user chose BetterCompatibilityModelsOnly
            //     with a SmallerSize .wtpack, fall back to exact-matching DonorPool rather than failing.
            if (!preferDonorFirst && (entry.Role is FileRole.ClientAsset or FileRole.OptionalDlc || hasWopDonor))
            {
                var (match, byContent) = donorPool.FindBestMatch(entry, targetVol, verifyMatch);
                if (match != null)
                {
                    bool canHardlink = targetSupportsHardlinks
                        && DonorPool.SameVolume(match.VolumeRoot, targetVol)
                        && Classification.IsSafeToHardlink(entry);

                    plan.CompatFallbackToDonorCount++;
                    plan.Items.Add(new PlanItem
                    {
                        Entry = entry,
                        Action = canHardlink ? PlanAction.ReuseHardlink : PlanAction.ReuseCopy,
                        DonorFullPath = match.FullPath,
                        MatchedByContentAddress = byContent
                    });
                    continue;
                }
            }

            // 4. Optional DLC missing (infantry) -> skip gracefully unless user explicitly required it
            if (entry.Role == FileRole.OptionalDlc && !effectiveIncludeInfantry)
            {
                plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                continue;
            }

            // 5. Truly unresolved
            plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.MissingUnresolved, ProviderIssue = providerIssue });
        }

        donorPool.FlushCache();
        return plan;
    }

    public static async Task<SynthesisResult> ExecuteAsync(
        SynthesisPlan plan,
        IObjectProvider provider,
        bool markHardlinksReadOnly = false,
        bool verifyExtractedSha256 = true,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default,
        bool createRestorePoint = true,
        SaveInheritanceOptions? saveOptions = null,
        string? saveSource = null,
        System.Reflection.Assembly? saveTemplateAssembly = null)
    {
        ValidatePlan(plan);
        string root = Path.GetFullPath(plan.TargetDirectory);
        bool existing = Directory.Exists(Path.Combine(root, "client"))
            || Directory.Exists(Path.Combine(root, "Save")) || File.Exists(Path.Combine(root, "wtsynth_state.json"));
        using var instance = InstanceTransaction.Open(root, create: true);
        SystemGuards.EnsureNoLockingProcesses(instance.Root, "合成/修复 WOP");
        if (await instance.RecoverAsync())
            throw new InvalidOperationException("已恢复上次中断的操作，请重新生成合成或修复计划后重试。");
        var saves = SaveInheritanceManager.PlanChanges(saveSource, instance.Root, saveOptions, saveTemplateAssembly);
        string? backupPath = existing && saveOptions?.BackupBeforeInPlaceUpgrade == true
            ? (await UserBackupManager.CreateAsync(instance, new BackupOptions(Trigger: BackupTrigger.PreUpgrade), progress, ct)).Path
            : null;
        var writes = PlannedWrites(plan.Items);
        var links = SnapshotLinkCandidates(writes, saves.Files);
        await instance.PrepareAsync("合成/修复 WOP",
            writes.Select(i => i.Entry.RelPath).Concat(saves.Files).Append("wtsynth_state.json"),
            saves.Directories.Concat(RuntimeDirectories), links,
            checked(plan.EstimatedDiskBytesNeeded + saves.WriteBytes), ct);
        try
        {
            var decoded = await StageCompressedObjectsAsync(writes, provider, instance, progress, ct);
            instance.StartWriting();
            var result = await ExecutePlanAsync(plan, provider, instance, markHardlinksReadOnly, verifyExtractedSha256,
                maxParallelism, progress, ct, decoded);
            if (saveOptions != null && saveOptions.Mode != SaveInheritanceMode.None)
            {
                result.SaveResult = await Task.Run(() => SaveInheritanceManager.ApplySaveInheritanceCore(saveSource,
                    instance.Root, saveOptions, saveTemplateAssembly, ct, instance), ct);
                result.SaveResult.BackupDirectory = backupPath;
            }
            result.RestorePointId = await instance.CommitAsync(existing && createRestorePoint, ct);
            return result;
        }
        catch
        {
            await instance.AbortAsync();
            throw;
        }
    }

    internal static readonly string[] RuntimeDirectories = ["Save", "client/offline-native/Saves"];

    internal static PlanItem[] PlannedWrites(IEnumerable<PlanItem> items) =>
        items.Where(i => i.Action is PlanAction.ReuseHardlink or PlanAction.ReuseCopy or PlanAction.ExtractFromProvider).ToArray();

    internal static PlanItem? PlanExtraction(RecipeFileEntry entry, PackedObjectEntry packed,
        IEnumerable<DonorSourceInfo> sources, out string? issue)
    {
        issue = null;
        string? basePath = null;
        if (packed.RequiresV3 && packed.RawSize != entry.Size)
            issue = $"{entry.RelPath}：补丁对象大小与配方不一致。";
        else if (packed.DeltaBase is { } basis)
        {
            basePath = WtPackCompression.FindVerifiedBase(basis, sources);
            if (basePath == null)
                issue = $"{entry.RelPath}：缺少匹配的差分基准 {basis.RelPath}（SHA-256 {basis.Sha256}）。";
        }
        if (issue != null) return null;
        return new PlanItem
        {
            Entry = entry, Action = PlanAction.ExtractFromProvider, CompressedProviderBytes = packed.CompressedSize,
            DeltaBasePath = basePath
        };
    }

    public static IEnumerable<string> DescribeMissing(IEnumerable<PlanItem> items) => items
        .Where(item => item.Action == PlanAction.MissingUnresolved)
        .Select(item => item.ProviderIssue ?? item.Entry.RelPath);

    internal static async Task<Dictionary<PlanItem, string>> StageCompressedObjectsAsync(
        IEnumerable<PlanItem> items, IObjectProvider provider, InstanceTransaction instance,
        IProgress<ProgressUpdate>? progress, CancellationToken ct)
    {
        var staged = new Dictionary<PlanItem, string>();
        if (provider is not WtPackReader reader) return staged;
        var advanced = items.Where(item => item.Action == PlanAction.ExtractFromProvider
            && reader.TryGetObjectInfo(item.Entry.Sha256, out var packed) && packed!.RequiresV3).ToArray();
        long total = advanced.Sum(item => item.Entry.Size);
        long bytes = 0;
        // Finish decoding before any rename can replace an old file required by a later object.
        foreach (var item in advanced)
        {
            ct.ThrowIfCancellationRequested();
            string file = instance.WorkFile();
            await Task.Run(() => reader.ExtractObjectToFileAsync(item.Entry.Sha256, file, true, item.DeltaBasePath, ct), ct);
            if (new FileInfo(file).Length != item.Entry.Size)
                throw new InvalidDataException($"Decoded object size differs from recipe: {item.Entry.RelPath}");
            staged.Add(item, file);
            bytes += item.Entry.Size;
            progress?.Report(new ProgressUpdate("pack_decode", staged.Count, advanced.Length, bytes, total, item.Entry.RelPath));
        }
        ct.ThrowIfCancellationRequested();
        return staged;
    }

    internal static HashSet<string> SnapshotLinkCandidates(IEnumerable<PlanItem> writes, ISet<string> saveWrites) =>
        writes.Where(item => (item.Entry.Role is FileRole.ClientCore or FileRole.ClientAsset or FileRole.OptionalDlc)
                && item.Entry.RelPath.StartsWith("client/", StringComparison.OrdinalIgnoreCase)
                && Classification.IsSafeToHardlink(item.Entry) && !saveWrites.Contains(item.Entry.RelPath))
            .Select(item => item.Entry.RelPath).ToHashSet(InstancePaths.Comparer);

    private static void ValidatePlan(SynthesisPlan plan)
    {
        if (plan.MissingCount > 0)
        {
            var sample = string.Join(", ", DescribeMissing(plan.Items).Take(5));
            throw new InvalidOperationException(
                $"Cannot synthesize: {plan.MissingCount} required file(s) ({Hashing.FormatBytes(plan.MissingBytes)}) are unresolved. Examples: {sample}");
        }

        // Guard against synthesizing directly into a genuine online War Thunder donor directory!
        string targetNorm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.TargetDirectory));
        foreach (var d in plan.Donors)
        {
            if (d.IsWopRoot) continue; // Allow in-place upgrade/overwrite on an existing WOP directory
            string donorNorm = Path.GetFullPath(d.RootPath).TrimEnd(Path.DirectorySeparatorChar);
            if (targetNorm.Equals(donorNorm, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Refusing to overwrite online War Thunder directory directly: {targetNorm}");
        }
    }

    internal static async Task<SynthesisResult> ExecutePlanAsync(SynthesisPlan plan, IObjectProvider provider,
        InstanceTransaction instance, bool markHardlinksReadOnly, bool verifyExtractedSha256, int maxParallelism,
        IProgress<ProgressUpdate>? progress, CancellationToken ct, IReadOnlyDictionary<PlanItem, string> decoded)
    {
        string targetNorm = instance.Root;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Directory.CreateDirectory(targetNorm);
        // Ensure required runtime directories exist
        Directory.CreateDirectory(Path.Combine(targetNorm, "Save"));
        Directory.CreateDirectory(Path.Combine(targetNorm, "client", "offline-native", "Saves"));

        int total = plan.Items.Count;
        long totalBytes = plan.Items.Sum(i => i.Entry.Size);
        int done = 0;
        long bytesDone = 0;

        int hardlinked = 0;
        int copied = 0;
        int extracted = 0;
        int skippedOpt = 0;
        int keptUser = 0;
        int loggedHardlinkFail = 0;

        int degree = maxParallelism > 0 ? maxParallelism : Math.Clamp(Environment.ProcessorCount, 4, 8);

        await Parallel.ForEachAsync(
            plan.Items,
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
            async (item, token) =>
            {
                string destPath = InstancePaths.Resolve(targetNorm, item.Entry.RelPath);

                switch (item.Action)
                {
                    case PlanAction.KeepExistingUserInit:
                        Interlocked.Increment(ref keptUser);
                        break;

                    case PlanAction.SkipOptional:
                        Interlocked.Increment(ref skippedOpt);
                        break;

                    case PlanAction.ReuseHardlink:
                        string link = instance.WorkFile();
                        if (SystemGuards.TryCreateHardLink(link, item.DonorFullPath!, out int hlErr))
                        {
                            if (markHardlinksReadOnly)
                            {
                                try { File.SetAttributes(link, File.GetAttributes(link) | FileAttributes.ReadOnly); } catch { }
                            }
                            Interlocked.Increment(ref hardlinked);
                        }
                        else
                        {
                            if (Interlocked.Exchange(ref loggedHardlinkFail, 1) == 0)
                            {
                                Console.Error.WriteLine($"[warn] CreateHardLinkW failed (Win32 error {hlErr}) for {item.Entry.RelPath}; falling back to copy.");
                            }
                            // Fallback to copy if NTFS hardlink fails (e.g. non-NTFS FS or 1024-link limit)
                            await CopyFileAsync(item.DonorFullPath!, link, token);
                            Interlocked.Increment(ref copied);
                        }
                        InstancePaths.Replace(link, destPath);
                        break;

                    case PlanAction.ReuseCopy:
                        string copy = instance.WorkFile();
                        await CopyFileAsync(item.DonorFullPath!, copy, token);
                        InstancePaths.Replace(copy, destPath);
                        Interlocked.Increment(ref copied);
                        break;

                    case PlanAction.ExtractFromProvider:
                        if (!decoded.TryGetValue(item, out string? extractedFile))
                        {
                            extractedFile = instance.WorkFile();
                            await provider.ExtractObjectToFileAsync(item.Entry.Sha256, extractedFile, verifyExtractedSha256, token);
                        }
                        InstancePaths.Replace(extractedFile, destPath);
                        Interlocked.Increment(ref extracted);
                        break;
                }

                int c = Interlocked.Increment(ref done);
                long b = Interlocked.Add(ref bytesDone, item.Entry.Size);
                if (c % 50 == 0 || c == total || item.Action == PlanAction.ExtractFromProvider)
                {
                    progress?.Report(new ProgressUpdate("synthesize", c, total, b, totalBytes, item.Entry.RelPath));
                }
            });

        sw.Stop();

        var result = new SynthesisResult
        {
            TargetDirectory = targetNorm,
            WopVersion = plan.WopVersion,
            HardlinkedCount = hardlinked,
            CopiedCount = copied,
            ExtractedCount = extracted,
            SkippedOptionalCount = skippedOpt,
            PreservedUserInitCount = keptUser,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
        };

        // Write synthesis receipt for future diagnostics/upgrades
        string statePath = Path.Combine(targetNorm, "wtsynth_state.json");
        var receipt = new
        {
            recipeId = plan.RecipeId,
            wopVersion = plan.WopVersion,
            synthesizedAtUtc = DateTime.UtcNow.ToString("O"),
            provider = provider.ProviderName,
            donors = plan.Donors.Select(d => new { d.Label, d.RootPath, d.DetectedVersion }),
            result
        };
        ct.ThrowIfCancellationRequested();
        string stagedReceipt = instance.WorkFile();
        InstancePaths.WriteJson(stagedReceipt, receipt);
        InstancePaths.Replace(stagedReceipt, statePath);

        return result;
    }

    private static async Task CopyFileAsync(string src, string dst, CancellationToken ct)
    {
        await using var source = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous);
        await source.CopyToAsync(destination, 1024 * 1024, ct);
    }
}
