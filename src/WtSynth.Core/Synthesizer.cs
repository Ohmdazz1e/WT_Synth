namespace WtSynth.Core;

public sealed class SynthesisResult
{
    public string TargetDirectory { get; set; } = "";
    public string WopVersion { get; set; } = "";
    public int HardlinkedCount { get; set; }
    public int CopiedCount { get; set; }
    public int ExtractedCount { get; set; }
    public int SkippedOptionalCount { get; set; }
    public int SkippedMissingCount { get; set; }
    public int SkippedCoreMissingCount { get; set; }
    public long SkippedMissingBytes { get; set; }
    public List<SkippedMissingFileRecord> SkippedMissingFiles { get; set; } = new();
    public int PreservedUserInitCount { get; set; }
    public int PreservedHardlinkCount { get; set; }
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
        DiffRetentionSelection? diffSelection = null,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        string targetFull = Path.GetFullPath(targetDirectory);
        string targetVol = Path.GetPathRoot(targetFull) ?? "";
        bool targetSupportsHardlinks = !forceCopy && FileSystemHelper.SupportsHardLinks(targetFull);
        var verifiedBases = new Dictionary<PackDeltaBase, string?>();
        var enabledGroups = Classification.BuildEnabledOptionalGroups(includeOptionalInfantry, enabledOptionalGroups);

        var plan = new SynthesisPlan
        {
            RecipeId = recipe.RecipeId,
            WopVersion = recipe.WopVersion,
            EngineVersion = recipe.EngineVersion,
            TargetDirectory = targetFull,
            ReuseMode = reuseMode,
            IncludeOptionalInfantry = enabledGroups.Contains(Classification.OptionalGroupInfantry),
            EnabledOptionalGroups = enabledGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList(),
            ForceCopyInsteadOfHardlink = forceCopy,
            IsTargetedRepair = onlyPaths != null,
            OverwriteExistingUserInit = overwriteExistingUserInit,
            Donors = donorPool.Sources.ToList()
        };

        foreach (var entry in recipe.Files)
        {
            if (onlyPaths != null && !onlyPaths.Contains(entry.RelPath))
                continue;

            var (effectiveRole, _) = Classification.ResolveEffectiveClassification(entry);
            string destPath = Path.Combine(targetFull, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));

            // 1. Preserve existing user_init files unless explicitly overwriting or repairing
            if (onlyPaths == null && !overwriteExistingUserInit && effectiveRole == FileRole.UserInit && File.Exists(destPath))
            {
                plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                continue;
            }

            // 1a. Strictly skip disabled OptionalDlc groups BEFORE any DonorPool or CAS lookup!
            // Prevents half-baked optional groups (e.g. index-only infantry.rq2/ver or hc_pacific.rq2/ver
            // triggered via shared SHA-256 or cross-path content-addressed recovery).
            if (onlyPaths == null && effectiveRole == FileRole.OptionalDlc
                && !Classification.IsOptionalEntryIncluded(entry, enabledGroups, diffSelection))
            {
                plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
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
                if (!File.Exists(destPath) && effectiveRole != FileRole.OptionalDlc && diffSelection.IsExcludedByUserOrPattern(entry.RelPath))
                {
                    plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                    continue;
                }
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
                    effectiveRole is FileRole.ClientAsset or FileRole.OptionalDlc || hasWopDonor,
                ReuseMode.BetterCompatibilityModelsOnly =>
                    (effectiveRole is FileRole.ClientAsset or FileRole.OptionalDlc && isModelOrTex) || (hasWopDonor && !hasProviderObj),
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
            if (hasProviderObj && PlanExtraction(entry, objInfo!, donorPool.Sources, out providerIssue, verifiedBases) is { } extraction)
            {
                plan.Items.Add(extraction);
                continue;
            }

            // 3b. Compatibility mode graceful fallback: if user chose BetterCompatibilityModelsOnly
            //     with a SmallerSize .wtpack, fall back to exact-matching DonorPool rather than failing.
            if (!preferDonorFirst && (effectiveRole is FileRole.ClientAsset or FileRole.OptionalDlc || hasWopDonor))
            {
                var (match, byContent) = donorPool.FindBestMatch(entry, targetVol, verifyMatch);
                if (match != null)
                {
                    bool canHardlink = targetSupportsHardlinks && reuseMode != ReuseMode.AbsoluteCompatibilityStandalone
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

            // 4. Truly unresolved
            plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.MissingUnresolved, ProviderIssue = providerIssue });
        }

        if (onlyPaths == null)
            plan.AutoSkippedOptionalGroups = EnforceAtomicOptionalGroups(plan.Items, diffSelection);

        plan.CopyDiagnostics = StorageTopology.DescribeCopies(plan.Items, targetFull, forceCopy,
            standalone: reuseMode == ReuseMode.AbsoluteCompatibilityStandalone);
        donorPool.FlushCache();
        return plan;
    }

    /// <summary>
    /// Ensures coupled optional groups (infantry, vulkan, ulq, hc_pacific) are never partially written:
    /// if any file in an atomic optional group was skipped and the user did not explicitly cherry-pick
    /// individual files from that group, all remaining files in that group are collapsed to SkipOptional.
    /// </summary>
    internal static List<string> EnforceAtomicOptionalGroups(List<PlanItem> items, DiffRetentionSelection? diffSelection)
    {
        var collapsed = new List<string>();
        var byGroup = new Dictionary<string, List<PlanItem>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            var (role, group) = Classification.ResolveEffectiveClassification(item.Entry);
            if (role != FileRole.OptionalDlc || string.IsNullOrEmpty(group) || !Classification.AtomicOptionalGroups.Contains(group))
                continue;

            if (!byGroup.TryGetValue(group, out var list))
            {
                list = new List<PlanItem>();
                byGroup[group] = list;
            }
            list.Add(item);
        }

        foreach (var (group, groupItems) in byGroup)
        {
            bool hasManualCherryPick = diffSelection?.HasExplicitFileChoices == true
                && groupItems.Any(i => diffSelection.ForceIncludeOptionalRelPaths.Contains(i.Entry.RelPath));
            if (hasManualCherryPick)
                continue;

            bool hasSkipped = groupItems.Any(i => i.Action == PlanAction.SkipOptional);
            bool hasResolved = groupItems.Any(i => i.Action is PlanAction.ReuseHardlink or PlanAction.ReuseCopy or PlanAction.ExtractFromProvider);
            if (!hasSkipped || !hasResolved)
                continue;

            foreach (var item in groupItems)
            {
                if (item.Action is PlanAction.ReuseHardlink or PlanAction.ReuseCopy or PlanAction.ExtractFromProvider)
                {
                    item.Action = PlanAction.SkipOptional;
                    item.DonorFullPath = null;
                    item.DeltaBasePath = null;
                    item.MatchedByContentAddress = false;
                    item.CompressedProviderBytes = 0;
                }
            }
            collapsed.Add(group);
        }

        return collapsed;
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
        System.Reflection.Assembly? saveTemplateAssembly = null,
        MissingSkipPolicy missingSkipPolicy = MissingSkipPolicy.Disallow)
    {
        ValidatePlan(plan, missingSkipPolicy);
        string root = Path.GetFullPath(plan.TargetDirectory);
        bool existing = Directory.Exists(Path.Combine(root, "client"))
            || Directory.Exists(Path.Combine(root, "Save")) || File.Exists(Path.Combine(root, "wtsynth_state.json"));
        using var instance = InstanceTransaction.Open(root, create: true);
        SystemGuards.EnsureNoLockingProcesses(instance.Root, "op.synthesize");
        if (await instance.RecoverAsync())
            throw new InvalidOperationException(L.T("core.err.recovered_replan_synth"));
        var saves = SaveInheritanceManager.PlanChanges(saveSource, instance.Root, saveOptions, saveTemplateAssembly);
        string? backupPath = existing && saveOptions?.BackupBeforeInPlaceUpgrade == true
            ? (await UserBackupManager.CreateAsync(instance, new BackupOptions(Trigger: BackupTrigger.PreUpgrade), progress, ct)).Path
            : null;
        var storage = new StorageTopology();
        var preserved = new HashSet<PlanItem>();
        if (!plan.IsTargetedRepair && existing)
        {
            foreach (var item in PlannedWrites(plan.Items))
            {
                ct.ThrowIfCancellationRequested();
                if (item.Action == PlanAction.ReuseHardlink && !saves.Files.Contains(item.Entry.RelPath)
                    && CanPreserveHardlink(item, instance.Root, markHardlinksReadOnly))
                    preserved.Add(item);
            }
        }
        var writes = PlannedWrites(plan.Items).Where(item => !preserved.Contains(item)).ToArray();
        var links = SnapshotLinkCandidates(writes, saves.Files);
        bool keepRestorePoint = existing && createRestorePoint;
        await instance.PrepareAsync("op.synthesize",
            writes.Select(i => i.Entry.RelPath).Concat(saves.Files).Append("wtsynth_state.json"),
            saves.Directories.Concat(RuntimeDirectories), links,
            checked(plan.EstimatedDiskBytesNeeded + saves.WriteBytes), ct, TransactionDegree(storage, root, maxParallelism),
            recordHashes: keepRestorePoint);
        try
        {
            var decoded = await StageCompressedObjectsAsync(writes, provider, instance, progress, ct, maxParallelism, storage);
            instance.StartWriting();
            var result = await ExecutePlanAsync(plan, provider, instance, markHardlinksReadOnly, verifyExtractedSha256,
                maxParallelism, progress, ct, decoded, storage, preserved, missingSkipPolicy);
            if (saveOptions != null && saveOptions.Mode != SaveInheritanceMode.None)
            {
                instance.ForgetWrittenHashes(saves.Files);
                result.SaveResult = await Task.Run(() => SaveInheritanceManager.ApplySaveInheritanceCore(saveSource,
                    instance.Root, saveOptions, saveTemplateAssembly, ct, instance), ct);
                result.SaveResult.BackupDirectory = backupPath;
            }
            result.RestorePointId = await instance.CommitAsync(keepRestorePoint, ct);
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

    private static bool CanPreserveHardlink(PlanItem item, string root, bool readOnly)
    {
        string destination = InstancePaths.Resolve(root, item.Entry.RelPath);
        if (!File.Exists(destination)) return false;
        var target = SystemGuards.ReadFileStamp(destination);
        var donor = SystemGuards.ReadFileStamp(item.DonorFullPath!);
        return target is { } current && donor is { } source && current.SameFile(source)
            && current.Size == (ulong)item.Entry.Size && current.ReadOnly == readOnly;
    }

    internal static int TransactionDegree(StorageTopology storage, string target, int requested) =>
        requested > 0 ? requested : storage.ForPath(target).SeekPenalty == true ? 1 : 2;

    internal static PlanItem? PlanExtraction(RecipeFileEntry entry, PackedObjectEntry packed,
        IEnumerable<DonorSourceInfo> sources, out string? issue, Dictionary<PackDeltaBase, string?>? verifiedBases = null)
    {
        issue = null;
        string? basePath = null;
        if (packed.RequiresV3 && packed.RawSize != entry.Size)
            issue = L.F("core.err.plan_obj_size_mismatch", entry.RelPath);
        else if (packed.DeltaBase is { } basis)
        {
            if (verifiedBases == null || !verifiedBases.TryGetValue(basis, out basePath))
            {
                basePath = WtPackCompression.FindVerifiedBase(basis, sources);
                if (verifiedBases != null) verifiedBases[basis] = basePath;
            }
            if (basePath == null)
                issue = L.F("core.err.plan_missing_delta_base", entry.RelPath, basis.RelPath, basis.Sha256);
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

    public static IEnumerable<string> DescribeCoreMissing(IEnumerable<PlanItem> items) => items
        .Where(item => item.Action == PlanAction.MissingUnresolved
            && Classification.IsCoreRole(Classification.ResolveEffectiveClassification(item.Entry).Role))
        .Select(item => item.ProviderIssue ?? item.Entry.RelPath);

    internal static List<SkippedMissingFileRecord> CollectSkippedMissingRecords(IEnumerable<PlanItem> items) => items
        .Where(item => item.Action == PlanAction.MissingUnresolved)
        .Select(item =>
        {
            var (role, group) = Classification.ResolveEffectiveClassification(item.Entry);
            return new SkippedMissingFileRecord(
                item.Entry.RelPath,
                role,
                group,
                item.Entry.Size,
                item.Entry.Sha256,
                Classification.IsCoreRole(role),
                item.ProviderIssue);
        })
        .OrderByDescending(r => r.IsCore)
        .ThenByDescending(r => r.Size)
        .ThenBy(r => r.RelPath, StringComparer.OrdinalIgnoreCase)
        .ToList();

    internal static string GetManagerVersion()
    {
        var asm = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(Synthesizer).Assembly;
        var infoAttr = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            string raw = infoAttr.InformationalVersion;
            int plus = raw.IndexOf('+');
            return plus > 0 ? raw[..plus] : raw;
        }
        return asm.GetName().Version?.ToString() ?? "unknown";
    }

    internal static async Task<Dictionary<PlanItem, string>> StageCompressedObjectsAsync(
        IEnumerable<PlanItem> items, IObjectProvider provider, InstanceTransaction instance,
        IProgress<ProgressUpdate>? progress, CancellationToken ct, int maxParallelism, StorageTopology storage)
    {
        var staged = new Dictionary<PlanItem, string>();
        if (provider is not WtPackReader reader) return staged;
        var advanced = items.Where(item => item.Action == PlanAction.ExtractFromProvider
            && reader.TryGetObjectInfo(item.Entry.Sha256, out var packed) && packed!.RequiresV3).ToArray();
        long total = advanced.Sum(item => item.Entry.Size);
        long bytes = 0;
        int done = 0;
        int degree = Math.Min(TransactionDegree(storage, instance.Root, maxParallelism), 4);
        if (maxParallelism == 0 && storage.ForPath(reader.PackagePath).SeekPenalty == true) degree = 1;
        var decoded = new System.Collections.Concurrent.ConcurrentDictionary<PlanItem, string>();
        // Finish decoding before any rename can replace an old file required by a later object.
        await Parallel.ForEachAsync(InPackOrder(advanced, reader, staged),
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct }, async (item, token) =>
        {
            string file = instance.WorkFile();
            await reader.ExtractObjectToFileAsync(item.Entry.Sha256, file, true, item.DeltaBasePath, token);
            if (new FileInfo(file).Length != item.Entry.Size)
                throw new InvalidDataException(L.F("core.err.decoded_size_mismatch", item.Entry.RelPath));
            decoded[item] = file;
            int completed = Interlocked.Increment(ref done);
            long completedBytes = Interlocked.Add(ref bytes, item.Entry.Size);
            progress?.Report(new ProgressUpdate("pack_decode", completed, advanced.Length, completedBytes, total, item.Entry.RelPath));
        });
        return new Dictionary<PlanItem, string>(decoded);
    }

    // Keep non-extraction work in its original slots and favor nearby payloads within each window.
    private static IEnumerable<PlanItem> InPackOrder(IEnumerable<PlanItem> items, IObjectProvider provider,
        IReadOnlyDictionary<PlanItem, string> staged)
    {
        if (provider is not WtPackReader reader) return items;
        return items.Chunk(128).SelectMany(batch =>
        {
            var objects = new List<(int Index, long Offset)>();
            for (int i = 0; i < batch.Length; i++)
            {
                var item = batch[i];
                if (item.Action == PlanAction.ExtractFromProvider && !staged.ContainsKey(item)
                    && reader.TryGetObjectInfo(item.Entry.Sha256, out var packed))
                    objects.Add((i, packed!.Offset));
            }
            var sorted = objects.OrderBy(entry => entry.Offset).Select(entry => batch[entry.Index]).ToArray();
            for (int i = 0; i < objects.Count; i++) batch[objects[i].Index] = sorted[i];
            return batch;
        });
    }

    internal static HashSet<string> SnapshotLinkCandidates(IEnumerable<PlanItem> writes, ISet<string> saveWrites) =>
        writes.Where(item => (item.Entry.Role is FileRole.ClientCore or FileRole.ClientAsset or FileRole.OptionalDlc)
                && item.Entry.RelPath.StartsWith("client/", StringComparison.OrdinalIgnoreCase)
                && Classification.IsSafeToHardlink(item.Entry) && !saveWrites.Contains(item.Entry.RelPath))
            .Select(item => item.Entry.RelPath).ToHashSet(InstancePaths.Comparer);

    private static void ValidatePlan(SynthesisPlan plan, MissingSkipPolicy missingSkipPolicy = MissingSkipPolicy.Disallow)
    {
        if (plan.MissingCount > 0)
        {
            if (missingSkipPolicy == MissingSkipPolicy.Disallow)
            {
                var sample = string.Join(WtSynthLocalization.ListSeparator, DescribeMissing(plan.Items).Take(5));
                throw new InvalidOperationException(
                    L.F("core.err.cannot_synthesize_missing", plan.MissingCount, Hashing.FormatBytes(plan.MissingBytes), sample));
            }
            if (missingSkipPolicy == MissingSkipPolicy.AllowNonCoreOnly && plan.CoreMissingCount > 0)
            {
                var coreSample = string.Join(WtSynthLocalization.ListSeparator, DescribeCoreMissing(plan.Items).Take(5));
                throw new InvalidOperationException(
                    L.F("core.err.cannot_skip_core_missing", plan.CoreMissingCount, Hashing.FormatBytes(plan.CoreMissingBytes), coreSample));
            }
        }

        // Guard against synthesizing directly into a genuine online War Thunder donor directory!
        string targetNorm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.TargetDirectory));
        foreach (var d in plan.Donors)
        {
            if (d.IsWopRoot) continue; // Allow in-place upgrade/overwrite on an existing WOP directory
            string donorNorm = Path.GetFullPath(d.RootPath).TrimEnd(Path.DirectorySeparatorChar);
            if (targetNorm.Equals(donorNorm, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(L.F("core.err.refuse_overwrite_online", targetNorm));
        }
    }

    internal static async Task<SynthesisResult> ExecutePlanAsync(SynthesisPlan plan, IObjectProvider provider,
        InstanceTransaction instance, bool markHardlinksReadOnly, bool verifyExtractedSha256, int maxParallelism,
        IProgress<ProgressUpdate>? progress, CancellationToken ct, IReadOnlyDictionary<PlanItem, string> decoded,
        StorageTopology storage, IReadOnlySet<PlanItem>? preserved = null,
        MissingSkipPolicy missingSkipPolicy = MissingSkipPolicy.Disallow)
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
        var targetDevice = storage.ForPath(targetNorm);
        using var ioSlots = new SemaphoreSlim(maxParallelism == 0 && targetDevice.SeekPenalty == true ? 1 : degree);
        int localDegree = targetDevice.SeekPenalty == false ? 4 : 2;
        using var localCopies = new SemaphoreSlim(maxParallelism == 0 ? Math.Min(degree, localDegree) : degree);
        using var rotationalCopies = new SemaphoreSlim(maxParallelism == 0 ? 1 : degree);
        bool slowProvider = maxParallelism == 0 && provider is WtPackReader pack
            && storage.ForPath(pack.PackagePath).SeekPenalty == true;
        using var packReaders = new SemaphoreSlim(slowProvider ? 1 : degree);
        async Task CopyAndInstallAsync(PlanItem item, string staged, string destination, CancellationToken token)
        {
            string source = item.DonorFullPath!;
            bool local = storage.ShareDisk(source, targetNorm);
            var sourceDevice = storage.ForPath(source);
            bool overlap = !local && targetDevice.Disks.Length > 0 && sourceDevice.Disks.Length > 0;
            var copySlots = sourceDevice.SeekPenalty == true ? rotationalCopies : local ? localCopies : null;
            if (copySlots != null) await copySlots.WaitAsync(token);
            try
            {
                await ioSlots.WaitAsync(token);
                try
                {
                    string? hash = await CopyFileAsync(source, staged, instance.RecordHashes, overlap, token);
                    instance.InstallFile(staged, destination, item.Entry.RelPath, hash);
                    Interlocked.Increment(ref copied);
                }
                finally { ioSlots.Release(); }
            }
            finally { copySlots?.Release(); }
        }

        await Parallel.ForEachAsync(
            InPackOrder(plan.Items, provider, decoded),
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
                        if (preserved?.Contains(item) == true)
                        {
                            if (!CanPreserveHardlink(item, targetNorm, markHardlinksReadOnly))
                                throw new IOException(L.F("core.err.hardlink_changed", item.Entry.RelPath));
                            break;
                        }
                        string link = instance.WorkFile();
                        if (SystemGuards.TryCreateHardLink(link, item.DonorFullPath!, out int hlErr))
                        {
                            if (markHardlinksReadOnly)
                            {
                                try { File.SetAttributes(link, File.GetAttributes(link) | FileAttributes.ReadOnly); } catch { }
                            }
                            Interlocked.Increment(ref hardlinked);
                            instance.InstallFile(link, destPath, item.Entry.RelPath, null);
                        }
                        else
                        {
                            if (Interlocked.Exchange(ref loggedHardlinkFail, 1) == 0)
                            {
                                Console.Error.WriteLine($"[warn] CreateHardLinkW failed (Win32 error {hlErr}) for {item.Entry.RelPath}; falling back to copy.");
                            }
                            // Fallback to copy if NTFS hardlink fails (e.g. non-NTFS FS or 1024-link limit)
                            FileSystemHelper.EnsureSufficientDiskSpace(targetNorm, item.Entry.Size, L.T("core.op.synth_copy"));
                            await CopyAndInstallAsync(item, link, destPath, token);
                        }
                        break;

                    case PlanAction.ReuseCopy:
                        string copy = instance.WorkFile();
                        await CopyAndInstallAsync(item, copy, destPath, token);
                        break;

                    case PlanAction.ExtractFromProvider:
                        bool preverified = decoded.TryGetValue(item, out string? extractedFile);
                        if (!preverified)
                        {
                            extractedFile = instance.WorkFile();
                            await packReaders.WaitAsync(token);
                            try
                            {
                                await ioSlots.WaitAsync(token);
                                try { await provider.ExtractObjectToFileAsync(item.Entry.Sha256, extractedFile, verifyExtractedSha256, token); }
                                finally { ioSlots.Release(); }
                            }
                            finally { packReaders.Release(); }
                        }
                        instance.InstallFile(extractedFile!, destPath, item.Entry.RelPath,
                            preverified || (provider is WtPackReader && verifyExtractedSha256) ? item.Entry.Sha256 : null);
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

        var skippedMissing = CollectSkippedMissingRecords(plan.Items);
        var result = new SynthesisResult
        {
            TargetDirectory = targetNorm,
            WopVersion = plan.WopVersion,
            HardlinkedCount = hardlinked,
            CopiedCount = copied,
            ExtractedCount = extracted,
            SkippedOptionalCount = skippedOpt,
            SkippedMissingCount = skippedMissing.Count,
            SkippedCoreMissingCount = skippedMissing.Count(r => r.IsCore),
            SkippedMissingBytes = skippedMissing.Sum(r => r.Size),
            SkippedMissingFiles = skippedMissing,
            PreservedUserInitCount = keptUser,
            PreservedHardlinkCount = preserved?.Count ?? 0,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
        };

        // Write synthesis receipt for future diagnostics/upgrades
        string statePath = Path.Combine(targetNorm, "wtsynth_state.json");
        string operation = plan.OperationOverride ?? (plan.IsTargetedRepair ? "repair" : "synthesize");
        var receipt = new
        {
            schemaVersion = 2,
            managerName = "WtSynth",
            managerVersion = GetManagerVersion(),
            runtimeVersion = $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} | {System.Runtime.InteropServices.RuntimeInformation.OSDescription}",
            operation,
            recipeId = plan.RecipeId,
            wopVersion = plan.WopVersion,
            engineVersion = plan.EngineVersion,
            reuseMode = plan.ReuseMode.ToString(),
            enabledOptionalGroups = plan.EnabledOptionalGroups,
            autoSkippedOptionalGroups = plan.AutoSkippedOptionalGroups,
            missingSkipPolicy = missingSkipPolicy.ToString(),
            synthesizedAtUtc = DateTime.UtcNow.ToString("O"),
            provider = provider.ProviderName,
            donors = plan.Donors.Select(d => new { d.Label, d.RootPath, d.DetectedVersion }),
            skippedMissingCount = result.SkippedMissingCount,
            skippedCoreMissingCount = result.SkippedCoreMissingCount,
            skippedMissingBytes = result.SkippedMissingBytes,
            skippedMissingFiles = skippedMissing,
            result
        };
        ct.ThrowIfCancellationRequested();
        string stagedReceipt = instance.WorkFile();
        InstancePaths.WriteJson(stagedReceipt, receipt);
        InstancePaths.Replace(stagedReceipt, statePath);

        return result;
    }

    private static async Task<string?> CopyFileAsync(string src, string dst, bool hash, bool overlap, CancellationToken ct)
    {
        await using var source = InstancePaths.OpenSequentialRead(src);
        long size = source.Length;
        await using var destination = new FileStream(dst, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            BufferSize = 1, Options = FileOptions.Asynchronous,
            PreallocationSize = size >= 1024 * 1024 ? size : 0
        });
        return await InstancePaths.TransferAsync(source, destination, size, hash, overlap, ct);
    }
}
