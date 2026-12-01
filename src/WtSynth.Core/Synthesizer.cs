using System.Text;
using System.Text.Json;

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
                var (match, byContent) = donorPool.FindBestMatch(entry, targetVol, verifyDonorSha256);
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
            if (hasProviderObj)
            {
                plan.Items.Add(new PlanItem
                {
                    Entry = entry,
                    Action = PlanAction.ExtractFromProvider,
                    CompressedProviderBytes = objInfo!.CompressedSize
                });
                continue;
            }

            // 3b. Compatibility mode graceful fallback: if user chose BetterCompatibilityModelsOnly
            //     with a SmallerSize .wtpack, fall back to exact-matching DonorPool rather than failing.
            if (!preferDonorFirst && (entry.Role is FileRole.ClientAsset or FileRole.OptionalDlc || hasWopDonor))
            {
                var (match, byContent) = donorPool.FindBestMatch(entry, targetVol, verifyDonorSha256);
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
            plan.Items.Add(new PlanItem { Entry = entry, Action = PlanAction.MissingUnresolved });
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
        CancellationToken ct = default)
    {
        if (plan.MissingCount > 0)
        {
            var sample = string.Join(", ", plan.Items
                .Where(i => i.Action == PlanAction.MissingUnresolved)
                .Take(5)
                .Select(i => i.Entry.RelPath));
            throw new InvalidOperationException(
                $"Cannot synthesize: {plan.MissingCount} required file(s) ({Hashing.FormatBytes(plan.MissingBytes)}) are unresolved. Examples: {sample}");
        }

        // Guard against synthesizing directly into a genuine online War Thunder donor directory!
        string targetNorm = Path.GetFullPath(plan.TargetDirectory).TrimEnd(Path.DirectorySeparatorChar);
        foreach (var d in plan.Donors)
        {
            if (d.IsWopRoot) continue; // Allow in-place upgrade/overwrite on an existing WOP directory
            string donorNorm = Path.GetFullPath(d.RootPath).TrimEnd(Path.DirectorySeparatorChar);
            if (targetNorm.Equals(donorNorm, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Refusing to overwrite online War Thunder directory directly: {targetNorm}");
        }

        // Pre-flight safety checks: ensure no game/launcher processes hold locks and target drive has enough free space
        SystemGuards.EnsureNoLockingProcesses(targetNorm, "合成/修复 WOP");
        FileSystemHelper.EnsureSufficientDiskSpace(targetNorm, plan.EstimatedDiskBytesNeeded, "合成/修复 WOP");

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
                string destPath = Path.Combine(targetNorm, item.Entry.RelPath.Replace('/', Path.DirectorySeparatorChar));

                switch (item.Action)
                {
                    case PlanAction.KeepExistingUserInit:
                        Interlocked.Increment(ref keptUser);
                        break;

                    case PlanAction.SkipOptional:
                        Interlocked.Increment(ref skippedOpt);
                        break;

                    case PlanAction.ReuseHardlink:
                        EnsureParentDir(destPath);
                        RemoveIfExists(destPath);
                        if (TryCreateHardLink(destPath, item.DonorFullPath!, out int hlErr))
                        {
                            if (markHardlinksReadOnly)
                            {
                                try { File.SetAttributes(destPath, File.GetAttributes(destPath) | FileAttributes.ReadOnly); } catch { }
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
                            await CopyFileAsync(item.DonorFullPath!, destPath, token);
                            Interlocked.Increment(ref copied);
                        }
                        break;

                    case PlanAction.ReuseCopy:
                        EnsureParentDir(destPath);
                        RemoveIfExists(destPath);
                        await CopyFileAsync(item.DonorFullPath!, destPath, token);
                        Interlocked.Increment(ref copied);
                        break;

                    case PlanAction.ExtractFromProvider:
                        EnsureParentDir(destPath);
                        await provider.ExtractObjectToFileAsync(item.Entry.Sha256, destPath, verifyExtractedSha256, token);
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
        await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(receipt, RecipeSerializer.JsonOptions), new UTF8Encoding(false), ct);

        return result;
    }

    private static void EnsureParentDir(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static void RemoveIfExists(string filePath)
    {
        if (File.Exists(filePath))
        {
            File.SetAttributes(filePath, FileAttributes.Normal);
            File.Delete(filePath);
        }
    }

    private static bool TryCreateHardLink(string newLinkPath, string existingFilePath, out int win32Error)
        => SystemGuards.TryCreateHardLink(newLinkPath, existingFilePath, out win32Error);

    private static async Task CopyFileAsync(string src, string dst, CancellationToken ct)
    {
        string tmp = dst + ".wtsynth.tmp";
        try
        {
            await using (var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var d = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
            {
                await s.CopyToAsync(d, 1024 * 1024, ct);
            }
            RemoveIfExists(dst);
            File.Move(tmp, dst);
        }
        catch
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            throw;
        }
    }
}
