using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WtSynth.Core;

public sealed class DeltaPackBuildResult
{
    public string OutputPath { get; set; } = "";
    public List<string> OutputVolumePaths { get; set; } = new();
    public int VolumeCount => OutputVolumePaths.Count > 0 ? OutputVolumePaths.Count : (string.IsNullOrEmpty(OutputPath) ? 0 : 1);
    public string SourceWopVersion { get; set; } = "";
    public string TargetWopVersion { get; set; } = "";
    public int UnchangedCount { get; set; }
    public long UnchangedBytes { get; set; }
    public int AddedCount { get; set; }
    public long AddedBytes { get; set; }
    public int ModifiedCount { get; set; }
    public long ModifiedBytes { get; set; }
    public int DeletedCount { get; set; }
    public int ExcludedByUserCount { get; set; }
    public int KeptDeletedCount { get; set; }
    public int PackedUniqueObjects { get; set; }
    public long TotalRawPackedBytes { get; set; }
    public long FinalPackageBytes { get; set; }
    public int UnbackedTargetDiffCount { get; set; }
    public bool IsEncrypted { get; set; }
    public double ElapsedSeconds { get; set; }
}

public sealed class WopMigrationPlan
{
    public string SourceDirectory { get; set; } = "";
    public string TargetDirectory { get; set; } = "";
    public bool IsInPlace => Path.GetFullPath(SourceDirectory).TrimEnd(Path.DirectorySeparatorChar)
        .Equals(Path.GetFullPath(TargetDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    public string? ExpectedSourceVersion { get; set; }
    public string TargetWopVersion { get; set; } = "";
    public string TargetRecipeId { get; set; } = "";
    public List<PlanItem> FileItems { get; set; } = new();
    public List<string> FilesToDelete { get; set; } = new();
    public List<(string RelPath, string SourceFullPath)> ExtraFilesToCarryOver { get; set; } = new();
    public int KeptLocalOverrideCount { get; set; }
    public int SkippedAddedCount { get; set; }
    public int ExtraDeleteCount { get; set; }
    public SaveInheritanceOptions? SaveOptions { get; set; }

    public int KeepInPlaceCount => FileItems.Count(i => i.Action == PlanAction.KeepExistingUserInit);
    public int ReuseHardlinkCount => FileItems.Count(i => i.Action == PlanAction.ReuseHardlink);
    public long ReuseHardlinkBytes => FileItems.Where(i => i.Action == PlanAction.ReuseHardlink).Sum(i => i.Entry.Size);
    public int ReuseCopyCount => FileItems.Count(i => i.Action == PlanAction.ReuseCopy);
    public long ReuseCopyBytes => FileItems.Where(i => i.Action == PlanAction.ReuseCopy).Sum(i => i.Entry.Size);
    public int ExtractCount => FileItems.Count(i => i.Action == PlanAction.ExtractFromProvider);
    public long ExtractBytes => FileItems.Where(i => i.Action == PlanAction.ExtractFromProvider).Sum(i => i.Entry.Size);
    public int SkipOptionalCount => FileItems.Count(i => i.Action == PlanAction.SkipOptional);
    public int MissingCount => FileItems.Count(i => i.Action == PlanAction.MissingUnresolved);
    public long MissingBytes => FileItems.Where(i => i.Action == PlanAction.MissingUnresolved).Sum(i => i.Entry.Size);
}

public sealed class WopMigrationResult
{
    public string TargetDirectory { get; set; } = "";
    public string TargetWopVersion { get; set; } = "";
    public bool WasInPlace { get; set; }
    public int KeptUnchangedCount { get; set; }
    public int HardlinkedCount { get; set; }
    public int CopiedCount { get; set; }
    public int ExtractedCount { get; set; }
    public int DeletedCount { get; set; }
    public int CarriedOverExtraCount { get; set; }
    public int SkippedOptionalCount { get; set; }
    public SaveInheritanceResult? SaveResult { get; set; }
    public double ElapsedSeconds { get; set; }
}

/// <summary>
/// Builds WOP-to-WOP upgrade/downgrade delta .wtpack packages (from two WOP directories
/// OR directly from two .wtpack archives!) and applies them safely to migrate a WOP installation
/// in-place or side-by-side without ever touching Save/ or Mod/ or polluting online hardlinks.
/// </summary>
public static class WopDeltaEngine
{
    /// <summary>Applies custom display version &amp; modpack description cleanly onto a cloned RecipeDocument.</summary>
    public static RecipeDocument ApplyCustomVersionMetadata(
        RecipeDocument baseRecipe,
        string? customVersionText,
        string? customDescription = null)
    {
        string version = string.IsNullOrWhiteSpace(customVersionText) ? baseRecipe.WopVersion : customVersionText.Trim();
        string slug = Regex.Replace(version.ToLowerInvariant(), @"[^a-z0-9\u4e00-\u9fa5._-]+", "_").Trim('_');
        if (string.IsNullOrEmpty(slug)) slug = "custom";
        string recipeId = string.IsNullOrWhiteSpace(customVersionText)
            ? baseRecipe.RecipeId
            : $"wop_{slug}_{baseRecipe.EngineVersion}";

        return new RecipeDocument
        {
            SchemaVersion = baseRecipe.SchemaVersion,
            RecipeId = recipeId,
            WopVersion = version,
            EngineVersion = baseRecipe.EngineVersion,
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            SourceDescription = string.IsNullOrWhiteSpace(customDescription) ? baseRecipe.SourceDescription : customDescription.Trim(),
            Signature = baseRecipe.Signature,
            Metadata = new Dictionary<string, string>(baseRecipe.Metadata),
            Files = baseRecipe.Files.ToList()
        };
    }

    /// <summary>
    /// Builds a WOP upgrade or downgrade delta .wtpack package.
    /// Both sourceInput and targetInput can independently be EITHER:
    ///   - a full WOP directory (e.g. E:\...\WarThunderOffline_0.9.5)
    ///   - OR an existing .wtpack file!
    /// </summary>
    public static async Task<DeltaPackBuildResult> BuildDeltaPackageAsync(
        string sourceInputPath,
        string targetInputPath,
        string outputPackPath,
        string? customTargetVersionText = null,
        string? customDescription = null,
        string? sourceRecipeOverridePath = null,
        string? targetRecipeOverridePath = null,
        bool includeOptionalInfantry = false,
        CompressionLevel compressionLevel = CompressionLevel.Fastest,
        long maxVolumeBytes = 0,
        string? password = null,
        string? sourcePassword = null,
        string? targetPassword = null,
        bool includePersonalSaves = false,
        DiffRetentionSelection? diffSelection = null,
        RecipeDocument? preloadedSourceRecipe = null,
        RecipeDocument? preloadedTargetRecipe = null,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EnsureDeltaTargetHasPayload(targetInputPath);

        WtPackReader? srcPackReader = null;
        WtPackReader? dstPackReader = null;
        string? dstWopDir = null;

        try
        {
            // 1. Load the source version from a directory, a package or a standalone recipe.
            RecipeDocument srcRecipe;
            if (preloadedSourceRecipe != null)
            {
                srcRecipe = preloadedSourceRecipe;
            }
            else if (RecipeSerializer.IsStandaloneRecipePath(sourceInputPath) && !Directory.Exists(sourceInputPath))
            {
                srcRecipe = await Task.Run(() => RecipeSerializer.LoadComparisonManifest(sourceInputPath), ct);
            }
            else if (!Directory.Exists(sourceInputPath) && WtPackVolumeResolver.IsWtPackOrVolumePath(sourceInputPath) && WtPackVolumeResolver.Exists(sourceInputPath))
            {
                srcPackReader = WtPackReader.Open(sourceInputPath, sourcePassword);
                srcRecipe = srcPackReader.GetEmbeddedRecipes().FirstOrDefault()
                    ?? throw new InvalidDataException($"Source .wtpack contains no embedded recipe: {sourceInputPath}");
            }
            else if (Directory.Exists(sourceInputPath))
            {
                srcRecipe = !string.IsNullOrEmpty(sourceRecipeOverridePath) && File.Exists(sourceRecipeOverridePath)
                    ? RecipeSerializer.LoadAny(sourceRecipeOverridePath, sourcePassword)
                    : await RecipeSerializer.IngestOfflineDirectoryAsync(
                        sourceInputPath,
                        includePersonalSaves: includePersonalSaves,
                        maxParallelism: maxParallelism,
                        progress: progress,
                        ct: ct);
            }
            else
            {
                throw new FileNotFoundException($"Source WOP path not found: {sourceInputPath}");
            }

            // 2. Load target WOP recipe (and backing payload source)
            RecipeDocument rawDstRecipe;
            if (!Directory.Exists(targetInputPath) && WtPackVolumeResolver.IsWtPackOrVolumePath(targetInputPath) && WtPackVolumeResolver.Exists(targetInputPath))
            {
                dstPackReader = WtPackReader.Open(targetInputPath, targetPassword);
                rawDstRecipe = preloadedTargetRecipe
                    ?? dstPackReader.GetEmbeddedRecipes().FirstOrDefault()
                    ?? throw new InvalidDataException($"Target .wtpack contains no embedded recipe: {targetInputPath}");
            }
            else if (Directory.Exists(targetInputPath))
            {
                dstWopDir = Path.GetFullPath(targetInputPath);
                rawDstRecipe = preloadedTargetRecipe
                    ?? (!string.IsNullOrEmpty(targetRecipeOverridePath) && File.Exists(targetRecipeOverridePath)
                        ? RecipeSerializer.LoadAny(targetRecipeOverridePath, targetPassword)
                        : await RecipeSerializer.IngestOfflineDirectoryAsync(
                            dstWopDir,
                            includePersonalSaves: includePersonalSaves,
                            maxParallelism: maxParallelism,
                            progress: progress,
                            ct: ct));
            }
            else
            {
                throw new FileNotFoundException($"Target WOP path not found: {targetInputPath}");
            }

            var dstRecipe = ApplyCustomVersionMetadata(rawDstRecipe, customTargetVersionText, customDescription);

            // 3. Diff source vs target recipes (applying optional DiffRetentionSelection)
            var srcByPath = srcRecipe.Files.ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
            var srcShaSet = srcRecipe.Files
                .Where(f => !string.IsNullOrEmpty(f.Sha256))
                .Select(f => f.Sha256)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var dstPathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var effectiveDstFiles = new List<RecipeFileEntry>(dstRecipe.Files.Count);
            int unchangedCount = 0;
            long unchangedBytes = 0;
            int addedCount = 0;
            long addedBytes = 0;
            int modifiedCount = 0;
            long modifiedBytes = 0;
            int unbackedDiffCount = 0;
            int excludedByUserCount = 0;
            int keptDeletedCount = 0;

            // Unique objects needed in delta .wtpack
            var objectsToPack = new Dictionary<string, (RecipeFileEntry Entry, bool FromPackReader)>(StringComparer.OrdinalIgnoreCase);

            foreach (var dstFile in dstRecipe.Files)
            {
                ct.ThrowIfCancellationRequested();
                dstPathSet.Add(dstFile.RelPath);

                bool isInfantry = dstFile.Role == FileRole.OptionalDlc;
                if (isInfantry)
                {
                    bool forceInclude = diffSelection?.ForceIncludeOptionalRelPaths.Contains(dstFile.RelPath) == true;
                    bool excludedOpt = diffSelection?.IsExcludedByUserOrPattern(dstFile.RelPath) == true;
                    if (!forceInclude && (!includeOptionalInfantry || excludedOpt))
                    {
                        effectiveDstFiles.Add(dstFile);
                        continue;
                    }
                }

                bool existedInSource = srcByPath.TryGetValue(dstFile.RelPath, out var srcFile);
                if (existedInSource && srcFile != null
                    && srcFile.Size == dstFile.Size
                    && srcFile.Sha256.Equals(dstFile.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    effectiveDstFiles.Add(dstFile);
                    unchangedCount++;
                    unchangedBytes += dstFile.Size;
                    continue;
                }

                // Check user diff retention overrides for Added / Modified files
                if (diffSelection != null && !isInfantry)
                {
                    if (!existedInSource && diffSelection.IsExcludedByUserOrPattern(dstFile.RelPath))
                    {
                        // User chose not to retain this Added file -> omit from target recipe & delta pack
                        excludedByUserCount++;
                        continue;
                    }
                    if (existedInSource && srcFile != null
                        && (diffSelection.IsExcludedByUserOrPattern(dstFile.RelPath) || diffSelection.IsKeptLocalByUserOrPattern(dstFile.RelPath)))
                    {
                        // User chose not to ship this Modified diff -> keep source version in target recipe!
                        effectiveDstFiles.Add(srcFile);
                        unchangedCount++;
                        unchangedBytes += srcFile.Size;
                        excludedByUserCount++;
                        continue;
                    }
                }

                effectiveDstFiles.Add(dstFile);

                // Content moved/renamed from another path in source WOP -> target can recover by content-addressing from source WOP!
                bool alreadyInSourceByHash = dstFile.Size > 0 && srcShaSet.Contains(dstFile.Sha256);

                if (existedInSource)
                {
                    modifiedCount++;
                    modifiedBytes += dstFile.Size;
                }
                else
                {
                    addedCount++;
                    addedBytes += dstFile.Size;
                }

                if (alreadyInSourceByHash)
                    continue;

                if (!objectsToPack.ContainsKey(dstFile.Sha256))
                {
                    if (dstWopDir != null)
                    {
                        objectsToPack[dstFile.Sha256] = (dstFile, false);
                    }
                    else if (dstPackReader != null && dstPackReader.Contains(dstFile.Sha256))
                    {
                        objectsToPack[dstFile.Sha256] = (dstFile, true);
                    }
                    else
                    {
                        // In pack-vs-pack mode, an asset that wasn't stored in target .wtpack (meaning it comes from online WT)
                        // cannot be copied from target .wtpack; we track it so caller knows online donor may be needed.
                        unbackedDiffCount++;
                    }
                }
            }

            dstRecipe.Files = effectiveDstFiles;

            // Files present in source WOP but absent in target WOP -> schedule safe deletion on migration unless user chose to keep them!
            var deletedPaths = new List<string>();
            foreach (var sf in srcRecipe.Files)
            {
                if (sf.Role == FileRole.UserInit) continue; // Never delete Save/ or config.blk!
                if (!dstPathSet.Contains(sf.RelPath) && IsSafeToDeleteOnMigration(sf.RelPath))
                {
                    if (diffSelection != null && (diffSelection.KeepAllDeletedFiles || diffSelection.IsKeptLocalByUserOrPattern(sf.RelPath)))
                    {
                        keptDeletedCount++;
                        continue;
                    }
                    deletedPaths.Add(sf.RelPath);
                }
            }

            // 4. Write delta .wtpack
            var ordered = objectsToPack.Values
                .OrderByDescending(x => x.Entry.Size)
                .ThenBy(x => x.Entry.Sha256, StringComparer.Ordinal)
                .ToList();

            long totalRaw = ordered.Sum(x => x.Entry.Size);
            long estimatedMinOutBytes = compressionLevel == CompressionLevel.NoCompression
                ? totalRaw
                : (long)(totalRaw * 0.45);
            FileSystemHelper.EnsureSufficientDiskSpace(outputPackPath, estimatedMinOutBytes, "制作差分升级包");

            string primaryOutput = Path.GetFullPath(outputPackPath);
            List<string> outputVolumes = new();
            long finalBytes = 0;

            await Task.Run(async () =>
            {
                using var writer = new WtPackWriter(outputPackPath, maxVolumeBytes: maxVolumeBytes, password: password);
                writer.AddRecipe(dstRecipe);

                // Separate already-packed reader objects (fast zero-recompress copy) from disk files (parallel Brotli compression)
                var readerItems = new List<RecipeFileEntry>();
                var diskItems = new List<(string Sha256, string SourceFilePath, long Size, string SampleRelPath)>();

                foreach (var (entry, fromReader) in ordered)
                {
                    if (fromReader && dstPackReader != null)
                    {
                        readerItems.Add(entry);
                    }
                    else if (dstWopDir != null)
                    {
                        string srcFull = Path.Combine(dstWopDir, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(srcFull))
                            throw new FileNotFoundException($"Target WOP file missing during delta pack: {srcFull}");
                        diskItems.Add((entry.Sha256, srcFull, entry.Size, entry.RelPath));
                    }
                }

                int totalItems = readerItems.Count + diskItems.Count;
                int countDone = 0;
                long rawDone = 0;

                foreach (var entry in readerItems)
                {
                    ct.ThrowIfCancellationRequested();
                    writer.AddRawObjectFromReader(dstPackReader!, entry.Sha256);
                    countDone++;
                    rawDone += entry.Size;
                    if (countDone % 20 == 0 || countDone == totalItems || entry.Size >= 10 * 1024 * 1024)
                    {
                        progress?.Report(new ProgressUpdate("delta_pack", countDone, totalItems, rawDone, totalRaw, entry.RelPath));
                    }
                }

                if (diskItems.Count > 0)
                {
                    int baseCount = countDone;
                    long baseRaw = rawDone;
                    var mappedProgress = progress == null
                        ? null
                        : new Progress<ProgressUpdate>(p =>
                            progress.Report(new ProgressUpdate("delta_pack", baseCount + p.Completed, totalItems, baseRaw + p.BytesProcessed, totalRaw, p.CurrentItem)));

                    await writer.AddFilesParallelAsync(diskItems, compressionLevel, "delta_pack", mappedProgress, maxParallelism: maxParallelism, ct: ct);
                }

                string desc = string.IsNullOrWhiteSpace(customDescription)
                    ? $"WOP Delta Patch: {srcRecipe.WopVersion} -> {dstRecipe.WopVersion}"
                    : customDescription.Trim();

                writer.FinalizePackage(
                    description: desc,
                    packReuseMode: dstPackReader?.PackReuseMode ?? ReuseMode.SmallerSizeAllMatching,
                    packKind: PackKind.WopDeltaPatch,
                    sourceWopVersion: srcRecipe.WopVersion,
                    sourceRecipeId: srcRecipe.RecipeId,
                    deletedPaths: deletedPaths);

                primaryOutput = writer.PrimaryOutputPath;
                outputVolumes = writer.OutputVolumePaths.ToList();
                finalBytes = writer.TotalWrittenBytes;
            }, ct);

            sw.Stop();
            return new DeltaPackBuildResult
            {
                OutputPath = primaryOutput,
                OutputVolumePaths = outputVolumes,
                SourceWopVersion = srcRecipe.WopVersion,
                TargetWopVersion = dstRecipe.WopVersion,
                UnchangedCount = unchangedCount,
                UnchangedBytes = unchangedBytes,
                AddedCount = addedCount,
                AddedBytes = addedBytes,
                ModifiedCount = modifiedCount,
                ModifiedBytes = modifiedBytes,
                DeletedCount = deletedPaths.Count,
                ExcludedByUserCount = excludedByUserCount,
                KeptDeletedCount = keptDeletedCount,
                PackedUniqueObjects = ordered.Count,
                TotalRawPackedBytes = totalRaw,
                FinalPackageBytes = finalBytes,
                UnbackedTargetDiffCount = unbackedDiffCount,
                IsEncrypted = !string.IsNullOrEmpty(password),
                ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
            };
        }
        finally
        {
            srcPackReader?.Dispose();
            dstPackReader?.Dispose();
        }
    }

    /// <summary>
    /// Plans applying a WOP upgrade/downgrade .wtpack to an existing WOP directory
    /// (either in-place when targetDirectory == currentWopDir, or side-by-side into a new folder).
    /// Honors DiffRetentionSelection (selective keep/delete/skip) and SaveInheritanceOptions.
    /// </summary>
    public static WopMigrationPlan BuildMigrationPlan(
        WtPackReader deltaPack,
        DonorPool donorPool,
        string currentWopDir,
        string targetDirectory,
        bool includeOptionalInfantry = false,
        bool forceCopy = false,
        bool overwriteUserInit = false,
        DiffRetentionSelection? diffSelection = null,
        SaveInheritanceOptions? saveOptions = null)
    {
        var targetRecipe = deltaPack.GetEmbeddedRecipes().FirstOrDefault()
            ?? throw new InvalidDataException($"Delta pack contains no embedded target recipe: {deltaPack.ProviderName}");

        string srcNorm = Path.GetFullPath(currentWopDir).TrimEnd(Path.DirectorySeparatorChar);
        string dstNorm = Path.GetFullPath(targetDirectory).TrimEnd(Path.DirectorySeparatorChar);
        bool inPlace = srcNorm.Equals(dstNorm, StringComparison.OrdinalIgnoreCase);
        string targetVol = Path.GetPathRoot(dstNorm) ?? "";
        bool targetSupportsHardlinks = !forceCopy && FileSystemHelper.SupportsHardLinks(dstNorm);

        var plan = new WopMigrationPlan
        {
            SourceDirectory = srcNorm,
            TargetDirectory = dstNorm,
            ExpectedSourceVersion = deltaPack.SourceWopVersion,
            TargetWopVersion = targetRecipe.WopVersion,
            TargetRecipeId = targetRecipe.RecipeId,
            SaveOptions = saveOptions
        };

        var targetPathSet = targetRecipe.Files.Select(f => f.RelPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deletePlannedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var carryOverPlannedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Plan patch deletions (filtered by DiffRetentionSelection!)
        foreach (string delRel in deltaPack.DeletedPaths)
        {
            if (!IsSafeToDeleteOnMigration(delRel)) continue;

            bool keepDeleted = diffSelection != null
                && (diffSelection.KeepAllDeletedFiles || diffSelection.IsKeptLocalByUserOrPattern(delRel));

            if (keepDeleted)
            {
                if (!inPlace && !targetPathSet.Contains(delRel))
                {
                    string srcFile = Path.Combine(srcNorm, delRel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(srcFile) && carryOverPlannedSet.Add(delRel))
                        plan.ExtraFilesToCarryOver.Add((delRel, srcFile));
                }
                continue;
            }

            string full = Path.Combine(dstNorm, delRel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && deletePlannedSet.Add(delRel))
                plan.FilesToDelete.Add(delRel);
        }

        // 2. Plan local extra files (explicitly unchecked to delete, or CleanAllLocalExtraFiles, or carry over to new dir)
        if (diffSelection != null)
        {
            if (inPlace)
            {
                foreach (string extraDel in diffSelection.DeleteLocalExtraRelPaths)
                {
                    if (!IsSafeToDeleteOnMigration(extraDel) || targetPathSet.Contains(extraDel)) continue;
                    string full = Path.Combine(dstNorm, extraDel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(full) && deletePlannedSet.Add(extraDel))
                    {
                        plan.FilesToDelete.Add(extraDel);
                        plan.ExtraDeleteCount++;
                    }
                }

                if (diffSelection.CleanAllLocalExtraFiles && !diffSelection.HasExplicitFileChoices && Directory.Exists(dstNorm))
                {
                    foreach (string fullFile in EnumerateCleanableLocalFiles(dstNorm))
                    {
                        string rel = Path.GetRelativePath(dstNorm, fullFile).Replace('\\', '/');
                        if (targetPathSet.Contains(rel) || rel.Equals("wtsynth_state.json", StringComparison.OrdinalIgnoreCase)) continue;
                        if (diffSelection.IsKeptLocalByUserOrPattern(rel)) continue;
                        if (deletePlannedSet.Add(rel))
                        {
                            plan.FilesToDelete.Add(rel);
                            plan.ExtraDeleteCount++;
                        }
                    }
                }
            }
            else
            {
                // Side-by-side new directory: carry over local extra / kept deleted files that user marked as Keep!
                foreach (string carryRel in diffSelection.CarryOverLocalRelPaths)
                {
                    if (!IsSafeToDeleteOnMigration(carryRel) || targetPathSet.Contains(carryRel)) continue;
                    string srcFull = Path.Combine(srcNorm, carryRel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(srcFull) && carryOverPlannedSet.Add(carryRel))
                        plan.ExtraFilesToCarryOver.Add((carryRel, srcFull));
                }
            }
        }

        foreach (var entry in targetRecipe.Files)
        {
            string destPath = Path.Combine(dstNorm, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
            string srcPath = Path.Combine(srcNorm, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));

            // 1. UserInit (Save/存档说明.txt, config.blk, Mod/config.json): keep existing unless overwrite requested
            if (!overwriteUserInit && entry.Role == FileRole.UserInit && File.Exists(destPath))
            {
                plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                continue;
            }

            // 1b. User explicitly chose to keep local file instead of overwriting (via diff selection or keep patterns)
            if (diffSelection != null && File.Exists(srcPath) && diffSelection.IsKeptLocalByUserOrPattern(entry.RelPath))
            {
                if (inPlace)
                {
                    plan.KeptLocalOverrideCount++;
                    plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                    continue;
                }
                else
                {
                    plan.KeptLocalOverrideCount++;
                    plan.FileItems.Add(new PlanItem
                    {
                        Entry = entry,
                        Action = PlanAction.ReuseCopy,
                        DonorFullPath = srcPath
                    });
                    continue;
                }
            }

            // 1c. User explicitly chose to skip adding a new file that doesn't exist locally
            if (diffSelection != null && !File.Exists(srcPath)
                && entry.Role != FileRole.OptionalDlc
                && diffSelection.IsExcludedByUserOrPattern(entry.RelPath))
            {
                plan.SkippedAddedCount++;
                plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                continue;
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

            // 2. If in-place and target path ALREADY matches size + quickHash, keep untouched!
            if (inPlace && File.Exists(destPath))
            {
                var fi = new FileInfo(destPath);
                if (fi.Length == entry.Size && Hashing.ComputeQuickHash(destPath, fi.Length).Equals(entry.QuickHash, StringComparison.OrdinalIgnoreCase))
                {
                    plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                    continue;
                }
            }

            // 3. Try DonorPool (includes currentWopDir + any optional online WT donors!)
            var (match, byContent) = donorPool.FindBestMatch(entry, targetVol, verifyFullSha256: false);
            if (match != null)
            {
                // Avoid self-hardlinking a file onto itself in-place
                if (inPlace && Path.GetFullPath(match.FullPath).Equals(Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                {
                    plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                    continue;
                }

                bool canHardlink = targetSupportsHardlinks && DonorPool.SameVolume(match.VolumeRoot, targetVol) && Classification.IsSafeToHardlink(entry);
                plan.FileItems.Add(new PlanItem
                {
                    Entry = entry,
                    Action = canHardlink ? PlanAction.ReuseHardlink : PlanAction.ReuseCopy,
                    DonorFullPath = match.FullPath,
                    MatchedByContentAddress = byContent
                });
                continue;
            }

            // 4. Extract updated/added file from delta .wtpack
            if (deltaPack.TryGetObjectInfo(entry.Sha256, out var objInfo) && objInfo != null)
            {
                if (entry.Role == FileRole.OptionalDlc && !effectiveIncludeInfantry)
                {
                    plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                    continue;
                }

                plan.FileItems.Add(new PlanItem
                {
                    Entry = entry,
                    Action = PlanAction.ExtractFromProvider,
                    CompressedProviderBytes = objInfo.CompressedSize
                });
                continue;
            }

            // 5. Optional infantry DLC
            if (entry.Role == FileRole.OptionalDlc && !effectiveIncludeInfantry)
            {
                plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                continue;
            }

            // 6. Missing
            plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.MissingUnresolved });
        }

        donorPool.FlushCache();
        return plan;
    }

    public static async Task<WopMigrationResult> ApplyMigrationAsync(
        WopMigrationPlan plan,
        WtPackReader deltaPack,
        int maxParallelism = 0,
        bool verifyExtractedSha256 = true,
        Assembly? saveTemplateAssembly = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        if (plan.MissingCount > 0)
        {
            var sample = string.Join(", ", plan.FileItems
                .Where(i => i.Action == PlanAction.MissingUnresolved)
                .Take(5)
                .Select(i => i.Entry.RelPath));
            throw new InvalidOperationException(
                $"无法执行版本更迭：缺少 {plan.MissingCount} 个必需文件（{Hashing.FormatBytes(plan.MissingBytes)}）。请确认源 WOP 版本与补丁包匹配，或添加一个本地联机版战雷目录作为辅助素材。示例：{sample}");
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string targetNorm = Path.GetFullPath(plan.TargetDirectory);

        // Pre-flight safety checks: ensure no processes inside target directory hold file locks and enough disk space exists
        SystemGuards.EnsureNoLockingProcesses(targetNorm, "WOP 版本更迭");
        FileSystemHelper.EnsureSufficientDiskSpace(targetNorm, plan.ReuseCopyBytes + plan.ExtractBytes, "WOP 版本更迭");

        Directory.CreateDirectory(targetNorm);
        Directory.CreateDirectory(Path.Combine(targetNorm, "Save"));
        Directory.CreateDirectory(Path.Combine(targetNorm, "client", "offline-native", "Saves"));

        // Optional pre-upgrade save backup (before touching any files!)
        string? preBackupDir = null;
        if (plan.SaveOptions != null && plan.IsInPlace && plan.SaveOptions.BackupBeforeInPlaceUpgrade)
        {
            preBackupDir = await Task.Run(() => SaveInheritanceManager.BackupSaves(targetNorm, ct), ct);
        }

        // For in-place migration, stage zero-extra-space NTFS hardlink/move rollback snapshots
        // so that cancellation or mid-flight I/O errors cleanly restore the directory instead of leaving mixed versions.
        string? rollbackDir = null;
        var backedUpRelPaths = new List<string>();
        var newlyAddedRelPaths = new List<string>();
        bool targetSupportsHardlinks = FileSystemHelper.SupportsHardLinks(targetNorm);

        if (plan.IsInPlace)
        {
            rollbackDir = Path.Combine(targetNorm, $".wtsynth_rollback_{DateTime.Now:yyyyMMdd_HHmmss}_{Environment.ProcessId}");
            Directory.CreateDirectory(rollbackDir);
            try { File.SetAttributes(rollbackDir, FileAttributes.Hidden); } catch { }

            foreach (var item in plan.FileItems)
            {
                if (item.Action is not (PlanAction.ExtractFromProvider or PlanAction.ReuseCopy or PlanAction.ReuseHardlink))
                    continue;
                string rel = item.Entry.RelPath;
                string full = Path.GetFullPath(Path.Combine(targetNorm, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(targetNorm, StringComparison.OrdinalIgnoreCase)) continue;

                if (File.Exists(full))
                {
                    string snapPath = Path.Combine(rollbackDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(snapPath)!);
                    bool linked = targetSupportsHardlinks && SystemGuards.TryCreateHardLink(snapPath, full, out _);
                    if (!linked)
                    {
                        // Non-NTFS fallback: copy small/medium files (<= 64MB) for rollback safety without exploding disk usage
                        if (new FileInfo(full).Length <= 64L * 1024 * 1024)
                            File.Copy(full, snapPath, overwrite: true);
                        else
                            continue;
                    }
                    backedUpRelPaths.Add(rel);
                }
                else
                {
                    newlyAddedRelPaths.Add(rel);
                }
            }
        }

        SynthesisResult synthRes;
        int deletedCount = 0;
        int carriedOver = 0;

        try
        {
            // Execute file operations via Synthesizer (atomic temp+delete+move ensures NTFS hardlinks to Steam are NEVER polluted!)
            var synthPlan = new SynthesisPlan
            {
                RecipeId = plan.TargetRecipeId,
                WopVersion = plan.TargetWopVersion,
                TargetDirectory = targetNorm,
                Items = plan.FileItems,
                Donors = new List<DonorSourceInfo>() // In-place intentionally targets current WOP
            };

            synthRes = await Synthesizer.ExecuteAsync(
                synthPlan,
                deltaPack,
                markHardlinksReadOnly: false,
                verifyExtractedSha256: verifyExtractedSha256,
                maxParallelism: maxParallelism,
                progress: progress,
                ct: ct);

            // Safely remove obsolete / user-selected-for-deletion files (moving into rollback staging first during in-place migration)
            foreach (string delRel in plan.FilesToDelete)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsSafeToDeleteOnMigration(delRel)) continue;
                string full = Path.GetFullPath(Path.Combine(targetNorm, delRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(targetNorm, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(full))
                {
                    File.SetAttributes(full, FileAttributes.Normal);
                    if (rollbackDir != null)
                    {
                        string snapPath = Path.Combine(rollbackDir, delRel.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(snapPath)!);
                        if (File.Exists(snapPath))
                        {
                            File.SetAttributes(snapPath, FileAttributes.Normal);
                            File.Delete(snapPath);
                        }
                        File.Move(full, snapPath);
                        backedUpRelPaths.Add(delRel);
                    }
                    else
                    {
                        File.Delete(full);
                    }
                    deletedCount++;
                }
            }

            // In side-by-side new-directory mode, carry over local extra / kept-deleted files the user chose to keep
            if (!plan.IsInPlace && plan.ExtraFilesToCarryOver.Count > 0)
            {
                foreach (var (rel, srcFull) in plan.ExtraFilesToCarryOver)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(srcFull)) continue;
                    string dstFull = Path.GetFullPath(Path.Combine(targetNorm, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dstFull.StartsWith(targetNorm, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
                    if (File.Exists(dstFull)) File.SetAttributes(dstFull, FileAttributes.Normal);
                    File.Copy(srcFull, dstFull, overwrite: true);
                    carriedOver++;
                }
            }

            // Migration succeeded — clean up rollback staging directory!
            if (rollbackDir != null && Directory.Exists(rollbackDir))
            {
                try { Directory.Delete(rollbackDir, recursive: true); } catch { }
                rollbackDir = null;
            }
        }
        catch
        {
            // Automatic rollback for in-place migration so target WOP stays intact
            if (rollbackDir != null && Directory.Exists(rollbackDir))
            {
                TryRollbackInPlaceMigration(targetNorm, rollbackDir, backedUpRelPaths, newlyAddedRelPaths);
            }
            throw;
        }

        // Apply Save Inheritance / Backup / Template initialization
        SaveInheritanceResult? saveResult = null;
        if (plan.SaveOptions != null)
        {
            var effectiveSaveOpts = new SaveInheritanceOptions
            {
                Mode = plan.SaveOptions.Mode,
                CustomSourcePath = plan.SaveOptions.CustomSourcePath,
                BackupBeforeInPlaceUpgrade = preBackupDir == null && plan.SaveOptions.BackupBeforeInPlaceUpgrade,
                InheritClientConfigBlk = plan.SaveOptions.InheritClientConfigBlk,
                InheritModDirectory = plan.SaveOptions.InheritModDirectory,
                InheritOfflineNativeSaves = plan.SaveOptions.InheritOfflineNativeSaves,
                OverwriteExistingAccounts = plan.SaveOptions.OverwriteExistingAccounts,
                SelectedAccounts = plan.SaveOptions.SelectedAccounts
            };

            saveResult = await Task.Run(() => SaveInheritanceManager.ApplySaveInheritance(
                plan.SourceDirectory,
                targetNorm,
                effectiveSaveOpts,
                resourceAssembly: saveTemplateAssembly,
                ct: ct), ct);

            if (preBackupDir != null && string.IsNullOrEmpty(saveResult.BackupDirectory))
                saveResult.BackupDirectory = preBackupDir;
        }

        sw.Stop();
        return new WopMigrationResult
        {
            TargetDirectory = targetNorm,
            TargetWopVersion = plan.TargetWopVersion,
            WasInPlace = plan.IsInPlace,
            KeptUnchangedCount = synthRes.PreservedUserInitCount,
            HardlinkedCount = synthRes.HardlinkedCount,
            CopiedCount = synthRes.CopiedCount,
            ExtractedCount = synthRes.ExtractedCount,
            DeletedCount = deletedCount,
            CarriedOverExtraCount = carriedOver,
            SkippedOptionalCount = synthRes.SkippedOptionalCount,
            SaveResult = saveResult,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
        };
    }

    private static void TryRollbackInPlaceMigration(
        string targetNorm,
        string rollbackDir,
        List<string> backedUpRelPaths,
        List<string> newlyAddedRelPaths)
    {
        try
        {
            // 1. Remove any newly added files that did not exist before the failed migration
            foreach (string rel in newlyAddedRelPaths)
            {
                try
                {
                    string full = Path.GetFullPath(Path.Combine(targetNorm, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!full.StartsWith(targetNorm, StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(full))
                    {
                        File.SetAttributes(full, FileAttributes.Normal);
                        File.Delete(full);
                    }
                    string tmp = full + ".wtsynth.tmp";
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch { }
            }

            // 2. Restore all overwritten / deleted original files from rollback staging
            foreach (string rel in backedUpRelPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    string snapPath = Path.GetFullPath(Path.Combine(rollbackDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!File.Exists(snapPath)) continue;

                    string full = Path.GetFullPath(Path.Combine(targetNorm, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!full.StartsWith(targetNorm, StringComparison.OrdinalIgnoreCase)) continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    if (File.Exists(full))
                    {
                        File.SetAttributes(full, FileAttributes.Normal);
                        File.Delete(full);
                    }
                    File.Move(snapPath, full);
                }
                catch { }
            }

            // 3. Remove rollback staging folder
            if (Directory.Exists(rollbackDir))
                Directory.Delete(rollbackDir, recursive: true);
        }
        catch { }
    }

    private static IEnumerable<string> EnumerateCleanableLocalFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (Classification.ShouldExcludeDuringIngest(rel, includePersonalSaves: false)) continue;
                if (!IsSafeToDeleteOnMigration(rel)) continue;
                yield return file;
            }
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string relDir = Path.GetRelativePath(root, sub).Replace('\\', '/');
                if (Classification.ShouldSkipWopDirectory(relDir, includePersonalSaves: false)) continue;
                string low = relDir.ToLowerInvariant();
                if (low == "save" || low.StartsWith("save/") || low == "mod" || low.StartsWith("mod/")) continue;
                stack.Push(sub);
            }
        }
    }

    internal static void EnsureDeltaTargetHasPayload(string targetInputPath)
    {
        if (RecipeSerializer.IsStandaloneRecipePath(targetInputPath) && !Directory.Exists(targetInputPath))
            throw new ArgumentException("目标版本需要实际文件。请选择目标 WOP 目录或 .wtpack 包，版本清单可作为源版本。", nameof(targetInputPath));
    }

    public static bool IsSafeToDeleteOnMigration(string relPosix)
    {
        string low = relPosix.ToLowerInvariant().Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(low) || low.Contains("..")) return false;
        if (low.StartsWith("save/") || low == "save" || low.StartsWith("save_backup_") || low.StartsWith(".wtsynth_rollback_")) return false;
        if (low.StartsWith("mod/") || low == "mod") return false;
        if (low == "client/config.blk") return false;
        if (low.StartsWith("client/replays/") || low.StartsWith("client/.game_logs/") || low.StartsWith("client/offline-native/")) return false;
        return true;
    }
}
