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
    public CopyPlanDiagnostics? CopyDiagnostics { get; internal set; }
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
    public string? RestorePointId { get; set; }
    public string? BackupPath { get; set; }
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
            bool sourceOnDisk = Directory.Exists(sourceInputPath);
            bool useV3 = ordered.Any(item =>
            {
                if (item.FromPackReader && dstPackReader != null)
                    return dstPackReader.TryGetObjectInfo(item.Entry.Sha256, out var obj) && obj!.RequiresV3;
                return compressionLevel != CompressionLevel.NoCompression &&
                    (WtPackCompression.IsMap(item.Entry.RelPath) ||
                        (sourceOnDisk && WtPackCompression.CanEncodeDelta(item.Entry.RelPath, item.Entry.Size)));
            });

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
                using var writer = new WtPackWriter(outputPackPath, maxVolumeBytes, true, password, useV3);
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
                    if (dstPackReader!.TryGetObjectInfo(entry.Sha256, out var objectInfo)
                        && objectInfo?.DeltaBase is { } basis && !MatchesSourceRecipe(basis))
                        throw new InvalidDataException($"Cannot copy {entry.RelPath}: the source WOP recipe lacks delta base " +
                            $"{basis.RelPath} ({basis.Sha256}). Select an unpacked target WOP directory.");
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

                    await writer.AddFilesParallelAsync(diskItems, compressionLevel, "delta_pack", mappedProgress,
                        maxParallelism, ct, sourceOnDisk ? FindSourceBase : null);
                }

                ct.ThrowIfCancellationRequested();
                string desc = string.IsNullOrWhiteSpace(customDescription)
                    ? $"WOP Delta Patch: {srcRecipe.WopVersion} -> {dstRecipe.WopVersion}"
                    : customDescription.Trim();

                writer.FinalizePackage(
                    description: desc,
                    packReuseMode: dstPackReader?.PackReuseMode ?? ReuseMode.SmallerSizeAllMatching,
                    packKind: PackKind.WopDeltaPatch,
                    sourceWopVersion: srcRecipe.WopVersion,
                    sourceRecipeId: srcRecipe.RecipeId,
                    deletedPaths: deletedPaths,
                    footerCompression: compressionLevel is CompressionLevel.Fastest or CompressionLevel.NoCompression
                        ? CompressionLevel.Fastest : CompressionLevel.SmallestSize);

                primaryOutput = writer.PrimaryOutputPath;
                outputVolumes = writer.OutputVolumePaths.ToList();
                finalBytes = writer.TotalWrittenBytes;
            }, ct);

            bool MatchesSourceRecipe(PackDeltaBase basis) => srcByPath.TryGetValue(basis.RelPath, out var sourceFile)
                && sourceFile.Size == basis.Size && sourceFile.Sha256.Equals(basis.Sha256, StringComparison.OrdinalIgnoreCase);

            (PackDeltaBase Base, string Path)? FindSourceBase(string relPath, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return WtPackCompression.FindRecipeBase(relPath, sourceInputPath, srcByPath);
            }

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
        var deltaSources = donorPool.Sources.Prepend(new DonorSourceInfo { RootPath = srcNorm, IsWopRoot = true }).ToArray();
        var verifiedBases = new Dictionary<PackDeltaBase, string?>();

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

            bool verifyMatch = WtPackCompression.IsSegmentDeltaPath(entry.RelPath);
            // 2. Keep already matching files. UI and audio can differ outside the quick-hash samples.
            bool canKeepCurrent = !forceCopy || !inPlace || (OperatingSystem.IsWindows() && File.Exists(destPath)
                && SystemGuards.ReadFileStamp(destPath, requireSingleLink: true) != null);
            if (inPlace && canKeepCurrent && File.Exists(destPath))
            {
                var fi = new FileInfo(destPath);
                string? cached = donorPool.FindScannedQuickHash(entry.RelPath, fi);
                if (fi.Length == entry.Size && (cached ?? Hashing.ComputeQuickHash(destPath, fi.Length)).Equals(entry.QuickHash, StringComparison.OrdinalIgnoreCase)
                    && (!verifyMatch || Hashing.ComputeSha256(destPath).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase)))
                {
                    plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                    continue;
                }
            }

            // 3. Try DonorPool (includes currentWopDir + any optional online WT donors!)
            var (match, byContent) = donorPool.FindBestMatch(entry, targetVol, verifyFullSha256: verifyMatch);
            if (match != null)
            {
                // Avoid self-hardlinking a file onto itself in-place
                if (inPlace && canKeepCurrent && Path.GetFullPath(match.FullPath).Equals(Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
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
            string? providerIssue = null;
            if (deltaPack.TryGetObjectInfo(entry.Sha256, out var objInfo) && objInfo != null)
            {
                if (entry.Role == FileRole.OptionalDlc && !effectiveIncludeInfantry)
                {
                    plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                    continue;
                }

                if (Synthesizer.PlanExtraction(entry, objInfo, deltaSources, out providerIssue, verifiedBases) is { } extraction)
                {
                    plan.FileItems.Add(extraction);
                    continue;
                }
            }

            // 5. Optional infantry DLC
            if (entry.Role == FileRole.OptionalDlc && !effectiveIncludeInfantry)
            {
                plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                continue;
            }

            // 6. Missing
            plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.MissingUnresolved, ProviderIssue = providerIssue });
        }

        plan.CopyDiagnostics = StorageTopology.DescribeCopies(plan.FileItems, dstNorm, forceCopy);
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
        CancellationToken ct = default,
        bool createRestorePoint = true)
    {
        if (plan.MissingCount > 0)
        {
            var sample = string.Join(", ", Synthesizer.DescribeMissing(plan.FileItems).Take(5));
            throw new InvalidOperationException($"无法执行版本更迭，缺少 {plan.MissingCount} 个必需文件。示例：{sample}");
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var instance = InstanceTransaction.Open(plan.TargetDirectory, create: true);
        SystemGuards.EnsureNoLockingProcesses(instance.Root, "WOP 版本更迭");
        if (await instance.RecoverAsync())
            throw new InvalidOperationException("已恢复上次中断的操作，请重新生成迁移计划后重试。");

        var saves = SaveInheritanceManager.PlanChanges(plan.SourceDirectory, instance.Root, plan.SaveOptions, saveTemplateAssembly);
        string? backupPath = null;
        if (plan.IsInPlace && plan.SaveOptions?.BackupBeforeInPlaceUpgrade == true)
            backupPath = (await UserBackupManager.CreateAsync(instance, new BackupOptions(Trigger: BackupTrigger.PreUpgrade),
                progress, ct)).Path;

        var writes = Synthesizer.PlannedWrites(plan.FileItems);
        var deletes = plan.FilesToDelete.Where(IsSafeToDeleteOnMigration).Distinct(InstancePaths.Comparer).ToArray();
        var carry = plan.IsInPlace ? [] : plan.ExtraFilesToCarryOver.Where(f => File.Exists(f.SourceFullPath)).ToArray();
        long writeBytes = checked(plan.ReuseCopyBytes + plan.ExtractBytes + saves.WriteBytes
            + carry.Sum(f => new FileInfo(f.SourceFullPath).Length));
        var paths = writes.Select(i => i.Entry.RelPath).Concat(deletes).Concat(carry.Select(f => f.RelPath))
            .Concat(saves.Files).Append("wtsynth_state.json");
        var storage = new StorageTopology();
        bool keepRestorePoint = plan.IsInPlace && createRestorePoint;
        await instance.PrepareAsync("WOP 版本更迭", paths, saves.Directories.Concat(Synthesizer.RuntimeDirectories),
            Synthesizer.SnapshotLinkCandidates(writes, saves.Files), writeBytes, ct,
            Synthesizer.TransactionDegree(storage, instance.Root, maxParallelism), recordHashes: keepRestorePoint);
        try
        {
            var decoded = await Synthesizer.StageCompressedObjectsAsync(writes, deltaPack, instance, progress, ct, maxParallelism, storage);
            instance.StartWriting();
            var synthPlan = new SynthesisPlan
            {
                RecipeId = plan.TargetRecipeId,
                WopVersion = plan.TargetWopVersion,
                TargetDirectory = instance.Root,
                Items = plan.FileItems
            };
            var synth = await Synthesizer.ExecutePlanAsync(synthPlan, deltaPack, instance, false, verifyExtractedSha256,
                maxParallelism, progress, ct, decoded, storage);

            int deleted = 0;
            foreach (string relative in deletes)
            {
                ct.ThrowIfCancellationRequested();
                string path = InstancePaths.Resolve(instance.Root, relative);
                if (!File.Exists(path)) continue;
                InstancePaths.DeleteFile(path);
                deleted++;
            }

            foreach (var (relative, source) in carry)
            {
                ct.ThrowIfCancellationRequested();
                string staged = instance.WorkFile();
                File.Copy(source, staged);
                InstancePaths.Replace(staged, InstancePaths.Resolve(instance.Root, relative));
            }

            SaveInheritanceResult? saveResult = null;
            if (plan.SaveOptions != null)
            {
                instance.ForgetWrittenHashes(saves.Files);
                saveResult = await Task.Run(() => SaveInheritanceManager.ApplySaveInheritanceCore(plan.SourceDirectory,
                    instance.Root, plan.SaveOptions, saveTemplateAssembly, ct, instance), ct);
                saveResult.BackupDirectory = backupPath;
            }
            string? restorePoint = await instance.CommitAsync(keepRestorePoint, ct);
            return new WopMigrationResult
            {
                TargetDirectory = instance.Root,
                TargetWopVersion = plan.TargetWopVersion,
                WasInPlace = plan.IsInPlace,
                KeptUnchangedCount = synth.PreservedUserInitCount,
                HardlinkedCount = synth.HardlinkedCount,
                CopiedCount = synth.CopiedCount,
                ExtractedCount = synth.ExtractedCount,
                DeletedCount = deleted,
                CarriedOverExtraCount = carry.Length,
                SkippedOptionalCount = synth.SkippedOptionalCount,
                SaveResult = saveResult,
                BackupPath = backupPath,
                RestorePointId = restorePoint,
                ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
            };
        }
        catch
        {
            await instance.AbortAsync();
            throw;
        }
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
        if (low.StartsWith("mod/") || low == "mod" || low == ".wtsynth" || low.StartsWith(".wtsynth/")) return false;
        if (low == "client/config.blk") return false;
        if (low.StartsWith("client/replays/") || low.StartsWith("client/.game_logs/") || low.StartsWith("client/offline-native/")) return false;
        return true;
    }
}
