using System.IO.Compression;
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
    public int PackedUniqueObjects { get; set; }
    public long TotalRawPackedBytes { get; set; }
    public long FinalPackageBytes { get; set; }
    public int UnbackedTargetDiffCount { get; set; }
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
    public int SkippedOptionalCount { get; set; }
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
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        WtPackReader? srcPackReader = null;
        WtPackReader? dstPackReader = null;
        string? dstWopDir = null;

        try
        {
            // 1. Load source WOP recipe (supports directory, single .wtpack, split .wtpack.001, or Store .zip/.zip.001)
            RecipeDocument srcRecipe;
            if (!Directory.Exists(sourceInputPath) && WtPackVolumeResolver.IsWtPackOrVolumePath(sourceInputPath) && WtPackVolumeResolver.Exists(sourceInputPath))
            {
                srcPackReader = WtPackReader.Open(sourceInputPath);
                srcRecipe = srcPackReader.GetEmbeddedRecipes().FirstOrDefault()
                    ?? throw new InvalidDataException($"Source .wtpack contains no embedded recipe: {sourceInputPath}");
            }
            else if (Directory.Exists(sourceInputPath))
            {
                srcRecipe = !string.IsNullOrEmpty(sourceRecipeOverridePath) && File.Exists(sourceRecipeOverridePath)
                    ? RecipeSerializer.LoadAny(sourceRecipeOverridePath)
                    : await RecipeSerializer.IngestOfflineDirectoryAsync(sourceInputPath, progress: progress, ct: ct);
            }
            else
            {
                throw new FileNotFoundException($"Source WOP path not found: {sourceInputPath}");
            }

            // 2. Load target WOP recipe (and backing payload source)
            RecipeDocument rawDstRecipe;
            if (!Directory.Exists(targetInputPath) && WtPackVolumeResolver.IsWtPackOrVolumePath(targetInputPath) && WtPackVolumeResolver.Exists(targetInputPath))
            {
                dstPackReader = WtPackReader.Open(targetInputPath);
                rawDstRecipe = dstPackReader.GetEmbeddedRecipes().FirstOrDefault()
                    ?? throw new InvalidDataException($"Target .wtpack contains no embedded recipe: {targetInputPath}");
            }
            else if (Directory.Exists(targetInputPath))
            {
                dstWopDir = Path.GetFullPath(targetInputPath);
                rawDstRecipe = !string.IsNullOrEmpty(targetRecipeOverridePath) && File.Exists(targetRecipeOverridePath)
                    ? RecipeSerializer.LoadAny(targetRecipeOverridePath)
                    : await RecipeSerializer.IngestOfflineDirectoryAsync(dstWopDir, progress: progress, ct: ct);
            }
            else
            {
                throw new FileNotFoundException($"Target WOP path not found: {targetInputPath}");
            }

            var dstRecipe = ApplyCustomVersionMetadata(rawDstRecipe, customTargetVersionText, customDescription);

            // 3. Diff source vs target recipes
            var srcByPath = srcRecipe.Files.ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
            var srcShaSet = srcRecipe.Files
                .Where(f => !string.IsNullOrEmpty(f.Sha256))
                .Select(f => f.Sha256)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var dstPathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int unchangedCount = 0;
            long unchangedBytes = 0;
            int addedCount = 0;
            long addedBytes = 0;
            int modifiedCount = 0;
            long modifiedBytes = 0;
            int unbackedDiffCount = 0;

            // Unique objects needed in delta .wtpack
            var objectsToPack = new Dictionary<string, (RecipeFileEntry Entry, bool FromPackReader)>(StringComparer.OrdinalIgnoreCase);

            foreach (var dstFile in dstRecipe.Files)
            {
                ct.ThrowIfCancellationRequested();
                dstPathSet.Add(dstFile.RelPath);

                if (!includeOptionalInfantry && dstFile.Role == FileRole.OptionalDlc)
                    continue;

                bool existedInSource = srcByPath.TryGetValue(dstFile.RelPath, out var srcFile);
                if (existedInSource && srcFile != null
                    && srcFile.Size == dstFile.Size
                    && srcFile.Sha256.Equals(dstFile.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    unchangedCount++;
                    unchangedBytes += dstFile.Size;
                    continue;
                }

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

            // Files present in source WOP but absent in target WOP -> schedule safe deletion on migration!
            var deletedPaths = new List<string>();
            foreach (var sf in srcRecipe.Files)
            {
                if (sf.Role == FileRole.UserInit) continue; // Never delete Save/ or config.blk!
                if (!dstPathSet.Contains(sf.RelPath) && IsSafeToDeleteOnMigration(sf.RelPath))
                {
                    deletedPaths.Add(sf.RelPath);
                }
            }

            // 4. Write delta .wtpack
            var ordered = objectsToPack.Values
                .OrderByDescending(x => x.Entry.Size)
                .ThenBy(x => x.Entry.Sha256, StringComparer.Ordinal)
                .ToList();

            long totalRaw = ordered.Sum(x => x.Entry.Size);
            long rawDone = 0;
            int countDone = 0;

            string primaryOutput = Path.GetFullPath(outputPackPath);
            List<string> outputVolumes = new();
            long finalBytes = 0;

            await Task.Run(() =>
            {
                using var writer = new WtPackWriter(outputPackPath, maxVolumeBytes: maxVolumeBytes);
                writer.AddRecipe(dstRecipe);

                foreach (var (entry, fromReader) in ordered)
                {
                    ct.ThrowIfCancellationRequested();
                    if (fromReader && dstPackReader != null)
                    {
                        writer.AddRawObjectFromReader(dstPackReader, entry.Sha256);
                    }
                    else if (dstWopDir != null)
                    {
                        string srcFull = Path.Combine(dstWopDir, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(srcFull))
                            throw new FileNotFoundException($"Target WOP file missing during delta pack: {srcFull}");
                        writer.AddFile(entry.Sha256, srcFull, compressionLevel);
                    }

                    countDone++;
                    rawDone += entry.Size;
                    if (countDone % 20 == 0 || countDone == ordered.Count || entry.Size >= 10 * 1024 * 1024)
                    {
                        progress?.Report(new ProgressUpdate("delta_pack", countDone, ordered.Count, rawDone, totalRaw, entry.RelPath));
                    }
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
                PackedUniqueObjects = ordered.Count,
                TotalRawPackedBytes = totalRaw,
                FinalPackageBytes = finalBytes,
                UnbackedTargetDiffCount = unbackedDiffCount,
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
    /// </summary>
    public static WopMigrationPlan BuildMigrationPlan(
        WtPackReader deltaPack,
        DonorPool donorPool,
        string currentWopDir,
        string targetDirectory,
        bool includeOptionalInfantry = false,
        bool forceCopy = false,
        bool overwriteUserInit = false)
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
            TargetRecipeId = targetRecipe.RecipeId
        };

        // Plan deletions (safe-filtered!)
        foreach (string delRel in deltaPack.DeletedPaths)
        {
            if (!IsSafeToDeleteOnMigration(delRel)) continue;
            string full = Path.Combine(dstNorm, delRel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
                plan.FilesToDelete.Add(delRel);
        }

        foreach (var entry in targetRecipe.Files)
        {
            string destPath = Path.Combine(dstNorm, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));

            // 1. UserInit (Save/存档说明.txt, config.blk, Mod/config.json): keep existing unless overwrite requested
            if (!overwriteUserInit && entry.Role == FileRole.UserInit && File.Exists(destPath))
            {
                plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.KeepExistingUserInit });
                continue;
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

                bool canHardlink = targetSupportsHardlinks && DonorPool.SameVolume(match.VolumeRoot, targetVol) && entry.Role != FileRole.UserInit;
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
                plan.FileItems.Add(new PlanItem
                {
                    Entry = entry,
                    Action = PlanAction.ExtractFromProvider,
                    CompressedProviderBytes = objInfo.CompressedSize
                });
                continue;
            }

            // 5. Optional infantry DLC
            if (entry.Role == FileRole.OptionalDlc && !includeOptionalInfantry)
            {
                plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.SkipOptional });
                continue;
            }

            // 6. Missing
            plan.FileItems.Add(new PlanItem { Entry = entry, Action = PlanAction.MissingUnresolved });
        }

        return plan;
    }

    public static async Task<WopMigrationResult> ApplyMigrationAsync(
        WopMigrationPlan plan,
        WtPackReader deltaPack,
        int maxParallelism = 0,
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
        Directory.CreateDirectory(targetNorm);
        Directory.CreateDirectory(Path.Combine(targetNorm, "Save"));
        Directory.CreateDirectory(Path.Combine(targetNorm, "client", "offline-native", "Saves"));

        // Execute file operations via Synthesizer (atomic temp+delete+move ensures NTFS hardlinks to Steam are NEVER polluted!)
        var synthPlan = new SynthesisPlan
        {
            RecipeId = plan.TargetRecipeId,
            WopVersion = plan.TargetWopVersion,
            TargetDirectory = targetNorm,
            Items = plan.FileItems,
            Donors = new List<DonorSourceInfo>() // In-place intentionally targets current WOP
        };

        var synthRes = await Synthesizer.ExecuteAsync(
            synthPlan,
            deltaPack,
            markHardlinksReadOnly: false,
            verifyExtractedSha256: true,
            maxParallelism: maxParallelism,
            progress: progress,
            ct: ct);

        // Safely remove obsolete files that were removed in target WOP version
        int deletedCount = 0;
        foreach (string delRel in plan.FilesToDelete)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSafeToDeleteOnMigration(delRel)) continue;
            string full = Path.GetFullPath(Path.Combine(targetNorm, delRel.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(targetNorm, StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(full))
            {
                File.SetAttributes(full, FileAttributes.Normal);
                File.Delete(full);
                deletedCount++;
            }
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
            SkippedOptionalCount = synthRes.SkippedOptionalCount,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
        };
    }

    public static bool IsSafeToDeleteOnMigration(string relPosix)
    {
        string low = relPosix.ToLowerInvariant().Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(low) || low.Contains("..")) return false;
        if (low.StartsWith("save/") || low == "save") return false;
        if (low.StartsWith("mod/") || low == "mod") return false;
        if (low == "client/config.blk") return false;
        if (low.StartsWith("client/replays/") || low.StartsWith("client/.game_logs/") || low.StartsWith("client/offline-native/")) return false;
        return true;
    }
}
