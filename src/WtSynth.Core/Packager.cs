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
    public double ElapsedSeconds { get; set; }
}

/// <summary>
/// Builds a deduplicated .wtpack archive (single-file or multi-volume split) covering 1+ WOP recipes
/// against 1+ reference online War Thunder directories.
/// Supports ReuseMode.SmallerSizeAllMatching (skip any exact-matching online asset)
/// and ReuseMode.BetterCompatibilityModelsOnly (only skip exact-matching 3D model/texture .grp/.dxp.bin assets).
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
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        if (wopSources.Count == 0)
            throw new ArgumentException("At least one WOP source is required.", nameof(wopSources));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var objectsToPack = new Dictionary<string, (string SourceFilePath, long Size, string SampleRelPath)>(StringComparer.OrdinalIgnoreCase);

        int skippedDonorCount = 0;
        long skippedDonorBytes = 0;
        int skippedOptCount = 0;
        long skippedOptBytes = 0;

        foreach (var (recipe, goldenDir) in wopSources)
        {
            string goldenRoot = Path.GetFullPath(goldenDir);
            foreach (var entry in recipe.Files)
            {
                ct.ThrowIfCancellationRequested();

                if (!includeOptionalInfantry
                    && entry.Role == FileRole.OptionalDlc
                    && string.Equals(entry.OptionalGroup, Classification.OptionalGroupInfantry, StringComparison.OrdinalIgnoreCase))
                {
                    skippedOptCount++;
                    skippedOptBytes += entry.Size;
                    continue;
                }

                // Core / Shell / UserInit are ALWAYS bundled.
                // In BetterCompatibilityModelsOnly mode, non-model files (win64, sound, levels, ui, video, locales, patch) are ALSO always bundled!
                bool eligibleForOnlineReuse = entry.Role is FileRole.ClientAsset or FileRole.OptionalDlc
                    && (reuseMode == ReuseMode.SmallerSizeAllMatching || Classification.IsModelOrTextureAsset(entry.RelPath));

                if (eligibleForOnlineReuse && referenceOnlinePools.Count > 0)
                {
                    bool allPoolsHaveExact = true;
                    foreach (var pool in referenceOnlinePools)
                    {
                        var (match, _) = pool.FindBestMatch(entry, targetVolumeRoot: null, verifyFullSha256: false);
                        if (match == null)
                        {
                            allPoolsHaveExact = false;
                            break;
                        }
                    }

                    if (allPoolsHaveExact)
                    {
                        skippedDonorCount++;
                        skippedDonorBytes += entry.Size;
                        continue;
                    }
                }

                if (!objectsToPack.ContainsKey(entry.Sha256))
                {
                    string srcPath = Path.Combine(goldenRoot, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(srcPath))
                        throw new FileNotFoundException($"Golden WOP file missing during pack: {srcPath}");
                    objectsToPack[entry.Sha256] = (srcPath, entry.Size, entry.RelPath);
                }
            }
        }

        var ordered = objectsToPack
            .OrderByDescending(kv => kv.Value.Size)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();

        long totalRaw = ordered.Sum(x => x.Value.Size);
        long rawDone = 0;
        int countDone = 0;

        string primaryOutput = Path.GetFullPath(outputPackPath);
        List<string> outputVolumes = new();
        long finalBytes = 0;

        await Task.Run(() =>
        {
            using var writer = new WtPackWriter(outputPackPath, maxVolumeBytes: maxVolumeBytes);
            foreach (var (recipe, _) in wopSources)
            {
                writer.AddRecipe(recipe);
            }

            foreach (var kv in ordered)
            {
                ct.ThrowIfCancellationRequested();
                writer.AddFile(kv.Key, kv.Value.SourceFilePath, compressionLevel);
                countDone++;
                rawDone += kv.Value.Size;
                if (countDone % 25 == 0 || countDone == ordered.Count || kv.Value.Size >= 10 * 1024 * 1024)
                {
                    progress?.Report(new ProgressUpdate("pack", countDone, ordered.Count, rawDone, totalRaw, kv.Value.SampleRelPath));
                }
            }

            string desc = description ?? $"WOP Pack ({string.Join(", ", wopSources.Select(w => w.Recipe.WopVersion))}); reuseMode={reuseMode}; optionalInfantry={includeOptionalInfantry}";
            writer.FinalizePackage(desc, reuseMode);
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
            RecipeCount = wopSources.Count,
            PackedUniqueObjects = ordered.Count,
            TotalRawBytes = totalRaw,
            FinalPackageBytes = finalBytes,
            SkippedByDonorCount = skippedDonorCount,
            SkippedByDonorBytes = skippedDonorBytes,
            SkippedOptionalCount = skippedOptCount,
            SkippedOptionalBytes = skippedOptBytes,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
        };
    }
}
