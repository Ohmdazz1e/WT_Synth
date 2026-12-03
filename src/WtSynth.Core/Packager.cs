using System.IO.Compression;

namespace WtSynth.Core;

public sealed class PackBuildResult
{
    public string OutputPath { get; set; } = "";
    public List<string> OutputVolumePaths { get; set; } = new();
    public int VolumeCount => OutputVolumePaths.Count > 0 ? OutputVolumePaths.Count : (string.IsNullOrEmpty(OutputPath) ? 0 : 1);
    public ReuseMode ReuseMode { get; set; }
    public int RecipeCount { get; set; }
    public int PackedUniqueObjects { get; set; }
    public long TotalRawBytes { get; set; }
    public long FinalPackageBytes { get; set; }
    public int SkippedByDonorCount { get; set; }
    public long SkippedByDonorBytes { get; set; }
    public int SkippedOptionalCount { get; set; }
    public long SkippedOptionalBytes { get; set; }
    public int ExcludedByUserCount { get; set; }
    public long ExcludedByUserBytes { get; set; }
    public List<RecipeDocument> BuiltRecipes { get; set; } = new();
    public bool IsEncrypted { get; set; }
    public double ElapsedSeconds { get; set; }
}

/// <summary>
/// Builds a deduplicated .wtpack archive (single-file or multi-volume split) covering 1+ WOP recipes
/// against reference War Thunder directories and version manifests.
/// Supports ReuseMode.SmallerSizeAllMatching (skip any exact-matching online asset),
/// ReuseMode.BetterCompatibilityModelsOnly (only skip exact-matching 3D model/texture .grp/.dxp.bin assets),
/// and ReuseMode.AbsoluteCompatibilityStandalone (pack 100% of required files with zero online dependency).
/// </summary>
public static class Packager
{
    public static async Task<PackBuildResult> BuildPackageAsync(
        IReadOnlyList<(RecipeDocument Recipe, string GoldenWopDir)> wopSources,
        IReadOnlyList<DonorPool> referenceOnlinePools,
        string outputPackPath,
        ReuseMode reuseMode = ReuseMode.SmallerSizeAllMatching,
        bool includeOptionalInfantry = false,
        CompressionLevel compressionLevel = CompressionLevel.Fastest,
        string? description = null,
        long maxVolumeBytes = 0,
        string? password = null,
        DiffRetentionSelection? diffSelection = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? referenceManifestPaths = null,
        int maxParallelism = 0,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        if (wopSources.Count == 0)
            throw new ArgumentException(L.T("core.err.pack_need_source"), nameof(wopSources));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var enabledGroups = Classification.BuildEnabledOptionalGroups(includeOptionalInfantry, enabledOptionalGroups);
        var referenceManifests = await PackReferenceManifest.LoadAllAsync(referenceManifestPaths, reuseMode, ct);
        int referenceCount = referenceOnlinePools.Count + referenceManifests.Count;
        var objectsToPack = new Dictionary<string, (string SourceFilePath, long Size, string SampleRelPath)>(StringComparer.OrdinalIgnoreCase);
        var effectiveRecipes = new List<RecipeDocument>(wopSources.Count);

        int skippedDonorCount = 0;
        long skippedDonorBytes = 0;
        int skippedOptCount = 0;
        long skippedOptBytes = 0;
        int excludedUserCount = 0;
        long excludedUserBytes = 0;

        foreach (var (recipe, goldenDir) in wopSources)
        {
            RecipeSerializer.EnsureNotOnlineReferenceManifest(recipe);
            string goldenRoot = Path.GetFullPath(goldenDir);
            var keptRecipeFiles = new List<RecipeFileEntry>(recipe.Files.Count);

            foreach (var entry in recipe.Files)
            {
                ct.ThrowIfCancellationRequested();

                var (effectiveRole, effectiveGroup) = Classification.ResolveEffectiveClassification(entry);
                var normalizedEntry = effectiveRole == entry.Role && string.Equals(effectiveGroup, entry.OptionalGroup, StringComparison.OrdinalIgnoreCase)
                    ? entry
                    : new RecipeFileEntry
                    {
                        RelPath = entry.RelPath,
                        Size = entry.Size,
                        QuickHash = entry.QuickHash,
                        Sha256 = entry.Sha256,
                        Role = effectiveRole,
                        OptionalGroup = effectiveGroup
                    };

                if (effectiveRole == FileRole.OptionalDlc)
                {
                    bool included = Classification.IsOptionalEntryIncluded(normalizedEntry, enabledGroups, diffSelection);
                    if (!included)
                    {
                        skippedOptCount++;
                        skippedOptBytes += normalizedEntry.Size;
                        keptRecipeFiles.Add(normalizedEntry); // Keep optional entry metadata in recipe, strictly zero payload packed
                        continue;
                    }
                }
                else if (diffSelection != null && diffSelection.IsExcludedByUserOrPattern(normalizedEntry.RelPath))
                {
                    excludedUserCount++;
                    excludedUserBytes += normalizedEntry.Size;
                    continue;
                }

                keptRecipeFiles.Add(normalizedEntry);

                // Core / Shell / UserInit are ALWAYS bundled.
                // In BetterCompatibilityModelsOnly mode, non-model files (win64, sound, levels, ui, video, locales, patch) are ALSO always bundled.
                // In AbsoluteCompatibilityStandalone mode, ALL files are bundled independently for 100% cross-major-version compatibility!
                bool eligibleForOnlineReuse = Classification.IsEligibleForOnlineReuse(normalizedEntry, reuseMode);

                if (eligibleForOnlineReuse && referenceCount > 0 && referenceManifests.All(manifest => manifest.Matches(normalizedEntry)))
                {
                    bool allPoolsHaveExact = true;
                    foreach (var pool in referenceOnlinePools)
                    {
                        var (match, _) = pool.FindBestMatch(normalizedEntry, targetVolumeRoot: null,
                            verifyFullSha256: WtPackCompression.IsSegmentDeltaPath(normalizedEntry.RelPath));
                        if (match == null)
                        {
                            allPoolsHaveExact = false;
                            break;
                        }
                    }

                    if (allPoolsHaveExact)
                    {
                        skippedDonorCount++;
                        skippedDonorBytes += normalizedEntry.Size;
                        continue;
                    }
                }

                if (!objectsToPack.ContainsKey(normalizedEntry.Sha256))
                {
                    string srcPath = Path.Combine(goldenRoot, normalizedEntry.RelPath.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(srcPath))
                        throw new FileNotFoundException(L.F("core.err.golden_file_missing", srcPath));
                    objectsToPack[normalizedEntry.Sha256] = (srcPath, normalizedEntry.Size, normalizedEntry.RelPath);
                }
            }

            effectiveRecipes.Add(new RecipeDocument
            {
                SchemaVersion = recipe.SchemaVersion,
                RecipeId = recipe.RecipeId,
                WopVersion = recipe.WopVersion,
                EngineVersion = recipe.EngineVersion,
                GeneratedAtUtc = recipe.GeneratedAtUtc,
                SourceDescription = recipe.SourceDescription,
                Signature = recipe.Signature,
                Metadata = new Dictionary<string, string>(recipe.Metadata),
                Files = keptRecipeFiles
            });
        }

        var ordered = objectsToPack
            .OrderByDescending(kv => kv.Value.Size)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();

        long totalRaw = ordered.Sum(x => x.Value.Size);
        long estimatedMinOutBytes = compressionLevel == CompressionLevel.NoCompression
            ? totalRaw
            : (long)(totalRaw * 0.45);
        FileSystemHelper.EnsureSufficientDiskSpace(outputPackPath, estimatedMinOutBytes, L.T("core.op.pack"));

        string primaryOutput = Path.GetFullPath(outputPackPath);
        List<string> outputVolumes = new();
        long finalBytes = 0;

        var packInputs = ordered
            .Select(kv => (kv.Key, kv.Value.SourceFilePath, kv.Value.Size, kv.Value.SampleRelPath))
            .ToList();
        var pools = referenceOnlinePools.Select(pool => pool.Sources).ToArray();
        var fingerprints = new WtPackCompression.BaseFingerprints();
        bool allowDelta = reuseMode == ReuseMode.SmallerSizeAllMatching && pools.Length > 0 && referenceManifests.Count == 0;
        bool useV3 = compressionLevel != CompressionLevel.NoCompression && packInputs.Any(item =>
            WtPackCompression.IsMap(item.SampleRelPath) ||
            (allowDelta && WtPackCompression.CanEncodeDelta(item.SampleRelPath, item.Size)));

        await Task.Run(async () =>
        {
            using var writer = new WtPackWriter(outputPackPath, maxVolumeBytes, true, password, useV3);
            foreach (var recipe in effectiveRecipes)
            {
                writer.AddRecipe(recipe);
            }

            await writer.AddFilesParallelAsync(packInputs, compressionLevel, "pack", progress, maxParallelism, ct,
                allowDelta ? (relPath, token) => WtPackCompression.FindCommonBase(relPath, pools, fingerprints, token) : null);
            ct.ThrowIfCancellationRequested();

            string extraOptDesc = enabledGroups.Count == 0
                ? ""
                : $"; optionalGroups={string.Join(",", enabledGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase))}";
            string desc = description ?? $"WOP Pack ({string.Join(", ", effectiveRecipes.Select(r => r.WopVersion))}); reuseMode={reuseMode}; optionalInfantry={enabledGroups.Contains(Classification.OptionalGroupInfantry)}{extraOptDesc}";
            writer.FinalizePackage(desc, reuseMode, footerCompression: compressionLevel is CompressionLevel.Fastest or CompressionLevel.NoCompression
                ? CompressionLevel.Fastest : CompressionLevel.SmallestSize);
            primaryOutput = writer.PrimaryOutputPath;
            outputVolumes = writer.OutputVolumePaths.ToList();
            finalBytes = writer.TotalWrittenBytes;
        }, ct);

        sw.Stop();
        return new PackBuildResult
        {
            OutputPath = primaryOutput,
            OutputVolumePaths = outputVolumes,
            ReuseMode = reuseMode,
            RecipeCount = effectiveRecipes.Count,
            PackedUniqueObjects = ordered.Count,
            TotalRawBytes = totalRaw,
            FinalPackageBytes = finalBytes,
            SkippedByDonorCount = skippedDonorCount,
            SkippedByDonorBytes = skippedDonorBytes,
            SkippedOptionalCount = skippedOptCount,
            SkippedOptionalBytes = skippedOptBytes,
            ExcludedByUserCount = excludedUserCount,
            ExcludedByUserBytes = excludedUserBytes,
            BuiltRecipes = effectiveRecipes,
            IsEncrypted = !string.IsNullOrEmpty(password),
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
        };
    }
}
