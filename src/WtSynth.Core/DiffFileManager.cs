using System.Text.RegularExpressions;

namespace WtSynth.Core;

public enum DiffScanContext
{
    OnlinePackCreation,
    DeltaPackCreation,
    WopUpgradeMigration
}

public enum DiffFileCategory
{
    /// <summary>Only exists in WOP (not present in reference online War Thunder).</summary>
    WopOnly,
    /// <summary>Path exists in online WT, but file content/size differs.</summary>
    ContentDiff,
    /// <summary>Identical to online WT, bundled because Compatibility mode only reuses 3D models/textures.</summary>
    CompatForced,
    /// <summary>New file added in target WOP version.</summary>
    Added,
    /// <summary>File exists in both source and target WOP, but content/size differs.</summary>
    Modified,
    /// <summary>Obsolete file present in source WOP and scheduled for deletion in target WOP.</summary>
    Deleted,
    /// <summary>Extra local file present in current WOP directory that is not in the target recipe.</summary>
    LocalExtra,
    /// <summary>Optional infantry DLC asset.</summary>
    OptionalDlc
}

public sealed class DiffFileEntry
{
    public string RelPath { get; set; } = "";
    public DiffFileCategory Category { get; set; }
    public FileRole Role { get; set; }
    public string? OptionalGroup { get; set; }
    public long Size { get; set; }
    public long? SecondarySize { get; set; }
    public string? Sha256 { get; set; }
    public string? LocalFullPath { get; set; }
    public bool Keep { get; set; }
    public bool DefaultKeep { get; set; }
    public string Notes { get; set; } = "";
}

public sealed class DiffScanResult
{
    public DiffScanContext Context { get; set; }
    public string HeaderSummary { get; set; } = "";
    public List<DiffFileEntry> Items { get; set; } = new();
    public int UnchangedOrMatchedCount { get; set; }
    public long UnchangedOrMatchedBytes { get; set; }
    public string? SourceVersion { get; set; }
    public string? TargetVersion { get; set; }

    // Optional cached recipes from scanning so subsequent build doesn't need to re-hash unchanged dirs
    public List<(RecipeDocument Recipe, string GoldenDir)>? CachedOnlineSources { get; set; }
    public IReadOnlyList<DonorPool>? CachedReferenceDonors { get; set; }
    public RecipeDocument? CachedDeltaSourceRecipe { get; set; }
    public RecipeDocument? CachedDeltaTargetRecipe { get; set; }
}

/// <summary>
/// Captures user choices from "差异文件搜索与选择是否保留" and advanced path rules,
/// applicable across Online Pack Creation, Delta Pack Creation, and WOP Upgrade Migration.
/// </summary>
public sealed class DiffRetentionSelection
{
    /// <summary>
    /// Paths excluded from packing (in Pack/Delta creation) or skipped from being newly added (in WOP Upgrade).
    /// </summary>
    public HashSet<string> ExcludedRelPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Paths where the existing/source file should be KEPT:
    ///   - In Delta creation: Deleted path kept (omitted from deletion list), or Modified path reverted to source version.
    ///   - In WOP Upgrade: Deleted path kept (not deleted), or Modified path kept locally (not overwritten).
    /// </summary>
    public HashSet<string> KeepLocalRelPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional DLC paths explicitly selected by user to keep/include.</summary>
    public HashSet<string> ForceIncludeOptionalRelPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Local extra files explicitly unchecked by user in WOP Upgrade (scheduled for deletion in-place).</summary>
    public HashSet<string> DeleteLocalExtraRelPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Local extra or kept-deleted files to carry over into the new folder in side-by-side WOP Upgrade.</summary>
    public HashSet<string> CarryOverLocalRelPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Wildcard/keyword patterns for files to exclude (in pack creation).</summary>
    public List<string> ExcludePatterns { get; set; } = new();

    /// <summary>Wildcard/keyword patterns for local/deleted files to always keep (in delta creation / upgrade).</summary>
    public List<string> KeepPatterns { get; set; } = new();

    /// <summary>When true, all DeletedPaths are kept (no obsolete files are deleted).</summary>
    public bool KeepAllDeletedFiles { get; set; }

    /// <summary>When true, local extra files not in target recipe are deleted during in-place upgrade (unless explicitly kept).</summary>
    public bool CleanAllLocalExtraFiles { get; set; }

    public int TotalScannedDiffCount { get; set; }
    public bool HasExplicitFileChoices { get; set; }

    public bool IsExcludedByUserOrPattern(string relPath)
    {
        if (ExcludedRelPaths.Contains(relPath)) return true;
        if (ExcludePatterns.Count > 0 && DiffFileManager.MatchesAnyPattern(relPath, ExcludePatterns)) return true;
        return false;
    }

    public bool IsKeptLocalByUserOrPattern(string relPath)
    {
        if (KeepLocalRelPaths.Contains(relPath)) return true;
        if (KeepPatterns.Count > 0 && DiffFileManager.MatchesAnyPattern(relPath, KeepPatterns)) return true;
        return false;
    }

    public string FormatSummary(DiffScanContext context)
    {
        if (!HasExplicitFileChoices && ExcludePatterns.Count == 0 && KeepPatterns.Count == 0 && !KeepAllDeletedFiles && !CleanAllLocalExtraFiles)
            return L.T("core.diff.summary.default");

        var parts = new List<string>();
        if (TotalScannedDiffCount > 0)
            parts.Add(L.F("core.diff.summary.scanned", TotalScannedDiffCount));

        if (context == DiffScanContext.OnlinePackCreation)
        {
            if (ExcludedRelPaths.Count > 0) parts.Add(L.F("core.diff.summary.excluded", ExcludedRelPaths.Count));
            if (ForceIncludeOptionalRelPaths.Count > 0) parts.Add(L.F("core.diff.summary.optional", ForceIncludeOptionalRelPaths.Count));
            if (ExcludePatterns.Count > 0) parts.Add(L.F("core.diff.summary.exclude_rules", ExcludePatterns.Count));
        }
        else if (context == DiffScanContext.DeltaPackCreation)
        {
            if (ExcludedRelPaths.Count > 0) parts.Add(L.F("core.diff.summary.delta_excluded", ExcludedRelPaths.Count));
            if (KeepLocalRelPaths.Count > 0) parts.Add(L.F("core.diff.summary.delta_keep_src", KeepLocalRelPaths.Count));
            if (KeepAllDeletedFiles) parts.Add(L.T("core.diff.summary.delta_keep_all_deleted"));
            if (ExcludePatterns.Count > 0) parts.Add(L.F("core.diff.summary.exclude_rules", ExcludePatterns.Count));
        }
        else
        {
            if (KeepLocalRelPaths.Count > 0) parts.Add(L.F("core.diff.summary.mig_keep_local", KeepLocalRelPaths.Count));
            if (DeleteLocalExtraRelPaths.Count > 0) parts.Add(L.F("core.diff.summary.mig_clean_extra", DeleteLocalExtraRelPaths.Count));
            if (ExcludedRelPaths.Count > 0) parts.Add(L.F("core.diff.summary.mig_skip_added", ExcludedRelPaths.Count));
            if (KeepAllDeletedFiles) parts.Add(L.T("core.diff.summary.mig_keep_all_deleted"));
            if (CleanAllLocalExtraFiles) parts.Add(L.T("core.diff.summary.mig_clean_all_extra"));
            if (KeepPatterns.Count > 0) parts.Add(L.F("core.diff.summary.keep_rules", KeepPatterns.Count));
        }

        return parts.Count > 0
            ? L.F("core.diff.summary.custom_prefix", string.Join(" · ", parts))
            : L.T("core.diff.summary.scanned_default");
    }
}

public static class DiffFileManager
{
    public static List<string> ParsePatterns(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool MatchesAnyPattern(string relPath, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0) return false;
        string norm = relPath.Replace('\\', '/');
        string fileName = Path.GetFileName(norm);

        foreach (string rawPat in patterns)
        {
            string pat = rawPat.Replace('\\', '/').Trim();
            if (string.IsNullOrEmpty(pat)) continue;

            if (pat.Contains('*') || pat.Contains('?'))
            {
                string regex = "^" + Regex.Escape(pat).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                if (Regex.IsMatch(norm, regex, RegexOptions.IgnoreCase)
                    || (!pat.Contains('/') && Regex.IsMatch(fileName, regex, RegexOptions.IgnoreCase)))
                {
                    return true;
                }
            }
            else
            {
                if (norm.Contains(pat, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static DiffRetentionSelection BuildSelectionFromEntries(
        DiffScanContext context,
        IEnumerable<DiffFileEntry> entries,
        string? excludeOrKeepPatternText = null,
        bool keepAllDeleted = false,
        bool cleanAllLocalExtra = false)
    {
        var list = entries.ToList();
        var sel = new DiffRetentionSelection
        {
            TotalScannedDiffCount = list.Count,
            HasExplicitFileChoices = true,
            KeepAllDeletedFiles = keepAllDeleted,
            CleanAllLocalExtraFiles = cleanAllLocalExtra
        };

        if (context == DiffScanContext.WopUpgradeMigration)
            sel.KeepPatterns = ParsePatterns(excludeOrKeepPatternText);
        else
            sel.ExcludePatterns = ParsePatterns(excludeOrKeepPatternText);

        foreach (var item in list)
        {
            switch (context)
            {
                case DiffScanContext.OnlinePackCreation:
                    if (item.Category == DiffFileCategory.OptionalDlc)
                    {
                        if (item.Keep) sel.ForceIncludeOptionalRelPaths.Add(item.RelPath);
                        else sel.ExcludedRelPaths.Add(item.RelPath);
                    }
                    else if (!item.Keep)
                    {
                        sel.ExcludedRelPaths.Add(item.RelPath);
                    }
                    break;

                case DiffScanContext.DeltaPackCreation:
                    switch (item.Category)
                    {
                        case DiffFileCategory.Added:
                            if (!item.Keep) sel.ExcludedRelPaths.Add(item.RelPath);
                            break;
                        case DiffFileCategory.Modified:
                            if (!item.Keep)
                            {
                                sel.ExcludedRelPaths.Add(item.RelPath);
                                sel.KeepLocalRelPaths.Add(item.RelPath);
                            }
                            break;
                        case DiffFileCategory.Deleted:
                            if (item.Keep) sel.KeepLocalRelPaths.Add(item.RelPath);
                            break;
                        case DiffFileCategory.OptionalDlc:
                            if (item.Keep) sel.ForceIncludeOptionalRelPaths.Add(item.RelPath);
                            else sel.ExcludedRelPaths.Add(item.RelPath);
                            break;
                    }
                    break;

                case DiffScanContext.WopUpgradeMigration:
                    switch (item.Category)
                    {
                        case DiffFileCategory.Deleted:
                            if (item.Keep)
                            {
                                sel.KeepLocalRelPaths.Add(item.RelPath);
                                sel.CarryOverLocalRelPaths.Add(item.RelPath);
                            }
                            break;
                        case DiffFileCategory.LocalExtra:
                            if (item.Keep)
                            {
                                sel.KeepLocalRelPaths.Add(item.RelPath);
                                sel.CarryOverLocalRelPaths.Add(item.RelPath);
                            }
                            else
                            {
                                sel.DeleteLocalExtraRelPaths.Add(item.RelPath);
                            }
                            break;
                        case DiffFileCategory.Modified:
                            if (item.Keep) sel.KeepLocalRelPaths.Add(item.RelPath);
                            break;
                        case DiffFileCategory.Added:
                            if (!item.Keep) sel.ExcludedRelPaths.Add(item.RelPath);
                            break;
                        case DiffFileCategory.OptionalDlc:
                            if (item.Keep) sel.ForceIncludeOptionalRelPaths.Add(item.RelPath);
                            else sel.ExcludedRelPaths.Add(item.RelPath);
                            break;
                    }
                    break;
            }
        }

        return sel;
    }

    /// <summary>
    /// Scans WOP files against reference directories and version manifests for Online Pack Creation.
    /// </summary>
    public static async Task<DiffScanResult> ScanOnlinePackDiffsAsync(
        IReadOnlyList<string> wopDirs,
        IReadOnlyList<string> onlineDirs,
        ReuseMode reuseMode,
        bool includeOptionalInfantry,
        bool includePersonalSaves = false,
        string? existingRecipePath = null,
        string? customVersionText = null,
        string? customDescription = null,
        bool ignoreOnlineCache = false,
        DiffRetentionSelection? previousSelection = null,
        string? excludePatternText = null,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? referenceManifestPaths = null,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        var enabledGroups = Classification.BuildEnabledOptionalGroups(includeOptionalInfantry, enabledOptionalGroups);
        var referenceManifests = await PackReferenceManifest.LoadAllAsync(referenceManifestPaths, reuseMode, ct);
        var wopSources = new List<(RecipeDocument Recipe, string GoldenDir)>();
        for (int i = 0; i < wopDirs.Count; i++)
        {
            RecipeDocument recipe;
            if (wopDirs.Count == 1 && !string.IsNullOrEmpty(existingRecipePath) && File.Exists(existingRecipePath))
            {
                recipe = await Task.Run(() => RecipeSerializer.LoadAny(existingRecipePath), ct);
                RecipeSerializer.EnsureNotOnlineReferenceManifest(recipe, existingRecipePath);
            }
            else
            {
                recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(
                    wopDirs[i],
                    includePersonalSaves: includePersonalSaves,
                    maxParallelism: maxParallelism,
                    progress: progress,
                    ct: ct);
            }

            if (!string.IsNullOrWhiteSpace(customVersionText) || !string.IsNullOrWhiteSpace(customDescription))
                recipe = WopDeltaEngine.ApplyCustomVersionMetadata(recipe, customVersionText, customDescription);

            wopSources.Add((recipe, wopDirs[i]));
        }

        var onlinePools = new List<DonorPool>();
        if (reuseMode != ReuseMode.AbsoluteCompatibilityStandalone)
        {
            string cacheDir = Path.Combine(Path.GetTempPath(), "wtsynth_pack_cache");
            for (int i = 0; i < onlineDirs.Count; i++)
            {
                var pool = new DonorPool();
                string? cachePath = ignoreOnlineCache ? null : Path.Combine(cacheDir, $"online_{i}.json");
                await pool.AddDonorDirectoryAsync(onlineDirs[i], cacheFilePath: cachePath, maxParallelism: maxParallelism, progress: progress, ct: ct);
                onlinePools.Add(pool);
            }
        }

        var patterns = ParsePatterns(excludePatternText);
        var itemsByPath = new Dictionary<string, DiffFileEntry>(StringComparer.OrdinalIgnoreCase);
        int referenceCount = onlinePools.Count + referenceManifests.Count;
        int matchedCount = 0;
        long matchedBytes = 0;

        foreach (var (recipe, goldenDir) in wopSources)
        {
            string goldenRoot = Path.GetFullPath(goldenDir);
            foreach (var entry in recipe.Files)
            {
                ct.ThrowIfCancellationRequested();

                var (effectiveRole, effectiveGroup) = Classification.ResolveEffectiveClassification(entry);
                bool isOptional = effectiveRole == FileRole.OptionalDlc;

                bool allPoolsHaveExact = referenceCount > 0 && referenceManifests.All(manifest => manifest.Matches(entry));
                bool anyPoolHasPath = referenceManifests.Any(manifest => manifest.HasRelPath(entry.RelPath));
                foreach (var pool in onlinePools)
                {
                    if (pool.HasRelPath(entry.RelPath)) anyPoolHasPath = true;
                    if (allPoolsHaveExact)
                    {
                        var (match, _) = pool.FindBestMatch(entry, targetVolumeRoot: null,
                            verifyFullSha256: WtPackCompression.IsSegmentDeltaPath(entry.RelPath));
                        if (match == null) allPoolsHaveExact = false;
                    }
                }

                bool eligibleForOnlineReuse = Classification.IsEligibleForOnlineReuse(entry, reuseMode);

                if (!isOptional && eligibleForOnlineReuse && allPoolsHaveExact)
                {
                    matchedCount++;
                    matchedBytes += entry.Size;
                    continue;
                }

                if (itemsByPath.ContainsKey(entry.RelPath))
                    continue;

                DiffFileCategory cat;
                string notes;
                bool defaultKeep;

                if (isOptional)
                {
                    cat = DiffFileCategory.OptionalDlc;
                    defaultKeep = !string.IsNullOrEmpty(effectiveGroup) && enabledGroups.Contains(effectiveGroup);
                    string groupLabel = Classification.GetOptionalGroupDisplayName(effectiveGroup);
                    string optNote = allPoolsHaveExact ? L.T("core.diff.note.opt_in_ref") : L.T("core.diff.note.opt_wop_diff");
                    notes = $"[{groupLabel}] {optNote}";
                }
                else if (allPoolsHaveExact && !eligibleForOnlineReuse)
                {
                    cat = DiffFileCategory.CompatForced;
                    defaultKeep = true;
                    notes = reuseMode == ReuseMode.AbsoluteCompatibilityStandalone
                        ? L.T("core.diff.note.abs_standalone")
                        : L.T("core.diff.note.compat_forced");
                }
                else if (anyPoolHasPath)
                {
                    cat = DiffFileCategory.ContentDiff;
                    defaultKeep = true;
                    notes = L.T("core.diff.note.content_diff");
                }
                else
                {
                    cat = reuseMode == ReuseMode.AbsoluteCompatibilityStandalone ? DiffFileCategory.CompatForced : DiffFileCategory.WopOnly;
                    defaultKeep = true;
                    notes = reuseMode == ReuseMode.AbsoluteCompatibilityStandalone
                        ? L.T("core.diff.note.abs_no_online")
                        : (referenceCount == 0 ? L.T("core.diff.note.no_ref") : L.T("core.diff.note.wop_only"));
                }

                bool keep = defaultKeep;
                if (patterns.Count > 0 && MatchesAnyPattern(entry.RelPath, patterns))
                    keep = false;
                if (previousSelection != null && previousSelection.HasExplicitFileChoices)
                {
                    if (isOptional)
                        keep = previousSelection.ForceIncludeOptionalRelPaths.Contains(entry.RelPath);
                    else if (previousSelection.ExcludedRelPaths.Contains(entry.RelPath))
                        keep = false;
                }

                itemsByPath[entry.RelPath] = new DiffFileEntry
                {
                    RelPath = entry.RelPath,
                    Category = cat,
                    Role = effectiveRole,
                    OptionalGroup = effectiveGroup,
                    Size = entry.Size,
                    Sha256 = entry.Sha256,
                    LocalFullPath = Path.Combine(goldenRoot, entry.RelPath.Replace('/', Path.DirectorySeparatorChar)),
                    Keep = keep,
                    DefaultKeep = defaultKeep,
                    Notes = notes
                };
            }
        }

        var items = itemsByPath.Values
            .OrderByDescending(i => i.Size)
            .ThenBy(i => i.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DiffScanResult
        {
            Context = DiffScanContext.OnlinePackCreation,
            SourceVersion = wopSources.FirstOrDefault().Recipe.WopVersion,
            HeaderSummary = L.F("core.diff.header.online", wopDirs.Count, onlinePools.Count, referenceManifests.Count, matchedCount, Hashing.FormatBytes(matchedBytes)),
            Items = items,
            UnchangedOrMatchedCount = matchedCount,
            UnchangedOrMatchedBytes = matchedBytes,
            CachedOnlineSources = wopSources,
            CachedReferenceDonors = onlinePools
        };
    }

    /// <summary>
    /// Scans source and target WOP differences, including a source comparison manifest.
    /// </summary>
    public static async Task<DiffScanResult> ScanDeltaPackDiffsAsync(
        string sourceInputPath,
        string targetInputPath,
        bool includeOptionalInfantry,
        bool includePersonalSaves = false,
        string? sourceRecipeOverridePath = null,
        string? targetRecipeOverridePath = null,
        string? sourcePassword = null,
        string? targetPassword = null,
        DiffRetentionSelection? previousSelection = null,
        string? excludePatternText = null,
        bool keepAllDeleted = false,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        var enabledGroups = Classification.BuildEnabledOptionalGroups(includeOptionalInfantry, enabledOptionalGroups);
        WopDeltaEngine.EnsureDeltaTargetHasPayload(targetInputPath);
        RecipeDocument srcRecipe = RecipeSerializer.IsStandaloneRecipePath(sourceInputPath) && !Directory.Exists(sourceInputPath)
            ? await Task.Run(() => RecipeSerializer.LoadComparisonManifest(sourceInputPath), ct)
            : await LoadWopSourceRecipeAsync(sourceInputPath, sourceRecipeOverridePath, sourcePassword, includePersonalSaves, maxParallelism, progress, ct);
        RecipeDocument dstRecipe = await LoadWopSourceRecipeAsync(targetInputPath, targetRecipeOverridePath, targetPassword, includePersonalSaves, maxParallelism, progress, ct);

        var srcByPath = srcRecipe.Files.ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
        var dstPathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var patterns = ParsePatterns(excludePatternText);

        var items = new List<DiffFileEntry>();
        int unchangedCount = 0;
        long unchangedBytes = 0;

        foreach (var dstFile in dstRecipe.Files)
        {
            ct.ThrowIfCancellationRequested();
            dstPathSet.Add(dstFile.RelPath);

            bool existedInSource = srcByPath.TryGetValue(dstFile.RelPath, out var srcFile);
            if (existedInSource && srcFile != null
                && srcFile.Size == dstFile.Size
                && srcFile.Sha256.Equals(dstFile.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                unchangedCount++;
                unchangedBytes += dstFile.Size;
                continue;
            }

            var (effectiveRole, effectiveGroup) = Classification.ResolveEffectiveClassification(dstFile);
            bool isOptional = effectiveRole == FileRole.OptionalDlc;
            DiffFileCategory cat = isOptional
                ? DiffFileCategory.OptionalDlc
                : (existedInSource ? DiffFileCategory.Modified : DiffFileCategory.Added);

            bool defaultKeep = !isOptional || (!string.IsNullOrEmpty(effectiveGroup) && enabledGroups.Contains(effectiveGroup));
            bool keep = defaultKeep;
            if (patterns.Count > 0 && MatchesAnyPattern(dstFile.RelPath, patterns))
                keep = false;
            if (previousSelection != null && previousSelection.HasExplicitFileChoices)
            {
                if (isOptional)
                    keep = previousSelection.ForceIncludeOptionalRelPaths.Contains(dstFile.RelPath);
                else if (previousSelection.ExcludedRelPaths.Contains(dstFile.RelPath))
                    keep = false;
            }

            string baseNotes = existedInSource && srcFile != null
                ? L.F("core.diff.note.delta_changed", Hashing.FormatBytes(srcFile.Size), Hashing.FormatBytes(dstFile.Size))
                : L.T("core.diff.note.delta_added");
            string notes = isOptional
                ? $"[{Classification.GetOptionalGroupDisplayName(effectiveGroup)}] {baseNotes}"
                : baseNotes;

            items.Add(new DiffFileEntry
            {
                RelPath = dstFile.RelPath,
                Category = cat,
                Role = effectiveRole,
                OptionalGroup = effectiveGroup,
                Size = dstFile.Size,
                SecondarySize = srcFile?.Size,
                Sha256 = dstFile.Sha256,
                Keep = keep,
                DefaultKeep = defaultKeep,
                Notes = notes
            });
        }

        // Obsolete files present in source WOP but absent in target WOP
        foreach (var sf in srcRecipe.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (sf.Role == FileRole.UserInit) continue;
            if (!dstPathSet.Contains(sf.RelPath) && WopDeltaEngine.IsSafeToDeleteOnMigration(sf.RelPath))
            {
                bool defaultKeep = keepAllDeleted;
                bool keep = defaultKeep;
                if (previousSelection != null && previousSelection.HasExplicitFileChoices)
                    keep = previousSelection.KeepLocalRelPaths.Contains(sf.RelPath);

                items.Add(new DiffFileEntry
                {
                    RelPath = sf.RelPath,
                    Category = DiffFileCategory.Deleted,
                    Role = sf.Role,
                    Size = sf.Size,
                    Sha256 = sf.Sha256,
                    Keep = keep,
                    DefaultKeep = defaultKeep,
                    Notes = L.T("core.diff.note.delta_deleted")
                });
            }
        }

        items.Sort((a, b) =>
        {
            int c = b.Size.CompareTo(a.Size);
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.RelPath, b.RelPath);
        });

        return new DiffScanResult
        {
            Context = DiffScanContext.DeltaPackCreation,
            SourceVersion = srcRecipe.WopVersion,
            TargetVersion = dstRecipe.WopVersion,
            HeaderSummary = L.F("core.diff.header.delta", srcRecipe.WopVersion, dstRecipe.WopVersion, unchangedCount, Hashing.FormatBytes(unchangedBytes)),
            Items = items,
            UnchangedOrMatchedCount = unchangedCount,
            UnchangedOrMatchedBytes = unchangedBytes,
            CachedDeltaSourceRecipe = srcRecipe,
            CachedDeltaTargetRecipe = dstRecipe
        };
    }

    /// <summary>
    /// Scans diff files for WOP Upgrade / Downgrade Migration (Current Local WOP directory vs Target Patch/Recipe).
    /// Finds: Deleted (patch cleanup), LocalExtra (untracked local files), Modified (local files differing from target), Added (new target files).
    /// </summary>
    public static async Task<DiffScanResult> ScanUpgradeMigrationDiffsAsync(
        string currentWopDir,
        string patchOrPackPath,
        bool includeOptionalInfantry,
        string? packPassword = null,
        DiffRetentionSelection? previousSelection = null,
        string? keepPatternText = null,
        bool keepAllDeleted = false,
        bool cleanAllLocalExtra = false,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        var enabledGroups = Classification.BuildEnabledOptionalGroups(includeOptionalInfantry, enabledOptionalGroups);
        string wopRoot = Path.GetFullPath(currentWopDir).TrimEnd(Path.DirectorySeparatorChar);
        if (!Directory.Exists(wopRoot))
            throw new DirectoryNotFoundException(L.F("core.err.wop_dir_not_found", wopRoot));

        using var reader = WtPackReader.Open(patchOrPackPath, packPassword);
        var targetRecipe = reader.GetEmbeddedRecipes().FirstOrDefault()
            ?? throw new InvalidDataException(L.F("core.err.pack_missing_target_recipe", patchOrPackPath));

        var deletedSet = reader.DeletedPaths
            .Where(WopDeltaEngine.IsSafeToDeleteOnMigration)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var targetByPath = targetRecipe.Files.ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
        var keepPatterns = ParsePatterns(keepPatternText);

        // 1. Enumerate local WOP files (skipping protected runtime/cache/Save/Mod dirs)
        var localFiles = await Task.Run(() =>
        {
            var list = new List<(string RelPosix, string FullPath, long Size)>();
            EnumerateLocalWopForUpgradeDiff(wopRoot, wopRoot, list, ct);
            return list;
        }, ct);

        var localByPath = localFiles.ToDictionary(x => x.RelPosix, StringComparer.OrdinalIgnoreCase);
        var items = new List<DiffFileEntry>();
        int unchangedCount = 0;
        long unchangedBytes = 0;

        int totalChecks = targetRecipe.Files.Count + localFiles.Count;
        int checkedCount = 0;
        long bytesChecked = 0;
        long totalBytes = targetRecipe.TotalBytes;

        // 2. Check target recipe files against local WOP
        int degree = maxParallelism > 0 ? maxParallelism : Math.Clamp(Environment.ProcessorCount, 4, 8);
        var recipeDiffs = new DiffFileEntry?[targetRecipe.Files.Count];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, targetRecipe.Files.Count),
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
            (idx, _) =>
            {
                var entry = targetRecipe.Files[idx];
                var (effectiveRole, effectiveGroup) = Classification.ResolveEffectiveClassification(entry);
                string fullLocal = Path.Combine(wopRoot, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
                bool existsLocal = File.Exists(fullLocal);

                if (existsLocal)
                {
                    var fi = new FileInfo(fullLocal);
                    bool same = fi.Length == entry.Size
                        && Hashing.ComputeQuickHash(fullLocal, fi.Length).Equals(entry.QuickHash, StringComparison.OrdinalIgnoreCase);

                    if (same)
                    {
                        Interlocked.Increment(ref unchangedCount);
                        Interlocked.Add(ref unchangedBytes, entry.Size);
                    }
                    else
                    {
                        bool defaultKeep = effectiveRole == FileRole.UserInit; // UserInit defaults to keeping local
                        bool keep = defaultKeep;
                        if (keepPatterns.Count > 0 && MatchesAnyPattern(entry.RelPath, keepPatterns))
                            keep = true;
                        if (previousSelection != null && previousSelection.HasExplicitFileChoices)
                            keep = previousSelection.KeepLocalRelPaths.Contains(entry.RelPath);

                        recipeDiffs[idx] = new DiffFileEntry
                        {
                            RelPath = entry.RelPath,
                            Category = DiffFileCategory.Modified,
                            Role = effectiveRole,
                            OptionalGroup = effectiveGroup,
                            Size = entry.Size,
                            SecondarySize = fi.Length,
                            Sha256 = entry.Sha256,
                            LocalFullPath = fullLocal,
                            Keep = keep,
                            DefaultKeep = defaultKeep,
                            Notes = effectiveRole == FileRole.UserInit
                                ? L.F("core.diff.note.mig_user_cfg", Hashing.FormatBytes(fi.Length))
                                : L.F("core.diff.note.mig_modified", Hashing.FormatBytes(fi.Length), Hashing.FormatBytes(entry.Size))
                        };
                    }
                }
                else
                {
                    bool isOptional = effectiveRole == FileRole.OptionalDlc;
                    bool defaultKeep = !isOptional || (!string.IsNullOrEmpty(effectiveGroup) && enabledGroups.Contains(effectiveGroup));
                    bool keep = defaultKeep;
                    if (previousSelection != null && previousSelection.HasExplicitFileChoices)
                    {
                        if (isOptional)
                            keep = previousSelection.ForceIncludeOptionalRelPaths.Contains(entry.RelPath);
                        else if (previousSelection.ExcludedRelPaths.Contains(entry.RelPath))
                            keep = false;
                    }

                    recipeDiffs[idx] = new DiffFileEntry
                    {
                        RelPath = entry.RelPath,
                        Category = isOptional ? DiffFileCategory.OptionalDlc : DiffFileCategory.Added,
                        Role = effectiveRole,
                        OptionalGroup = effectiveGroup,
                        Size = entry.Size,
                        Sha256 = entry.Sha256,
                        Keep = keep,
                        DefaultKeep = defaultKeep,
                        Notes = isOptional
                            ? $"[{Classification.GetOptionalGroupDisplayName(effectiveGroup)}] {L.T("core.diff.note.mig_opt_added")}"
                            : L.T("core.diff.note.mig_added")
                    };
                }

                int c = Interlocked.Increment(ref checkedCount);
                long b = Interlocked.Add(ref bytesChecked, entry.Size);
                if (c % 200 == 0 || c == targetRecipe.Files.Count)
                    progress?.Report(new ProgressUpdate("diff_scan", c, totalChecks, b, totalBytes, entry.RelPath));

                return ValueTask.CompletedTask;
            });

        foreach (var d in recipeDiffs)
        {
            if (d != null) items.Add(d);
        }

        // 3. Check local files NOT in target recipe -> Deleted (in patch DeletedPaths) or LocalExtra
        foreach (var (rel, fullPath, size) in localFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (targetByPath.ContainsKey(rel)) continue;
            if (!WopDeltaEngine.IsSafeToDeleteOnMigration(rel)) continue;
            if (rel.Equals("wtsynth_state.json", StringComparison.OrdinalIgnoreCase)) continue;

            var (role, _) = Classification.ClassifyWopFile(rel);
            bool isPatchDeleted = deletedSet.Contains(rel);

            if (isPatchDeleted)
            {
                bool defaultKeep = keepAllDeleted;
                bool keep = defaultKeep;
                if (keepPatterns.Count > 0 && MatchesAnyPattern(rel, keepPatterns))
                    keep = true;
                if (previousSelection != null && previousSelection.HasExplicitFileChoices)
                    keep = previousSelection.KeepLocalRelPaths.Contains(rel);

                items.Add(new DiffFileEntry
                {
                    RelPath = rel,
                    Category = DiffFileCategory.Deleted,
                    Role = role,
                    Size = size,
                    LocalFullPath = fullPath,
                    Keep = keep,
                    DefaultKeep = defaultKeep,
                    Notes = L.T("core.diff.note.mig_deleted")
                });
            }
            else
            {
                bool defaultKeep = !cleanAllLocalExtra;
                bool keep = defaultKeep;
                if (keepPatterns.Count > 0 && MatchesAnyPattern(rel, keepPatterns))
                    keep = true;
                if (previousSelection != null && previousSelection.HasExplicitFileChoices)
                    keep = !previousSelection.DeleteLocalExtraRelPaths.Contains(rel);

                items.Add(new DiffFileEntry
                {
                    RelPath = rel,
                    Category = DiffFileCategory.LocalExtra,
                    Role = role,
                    Size = size,
                    LocalFullPath = fullPath,
                    Keep = keep,
                    DefaultKeep = defaultKeep,
                    Notes = L.T("core.diff.note.mig_local_extra")
                });
            }
        }

        // Sort: Deleted & LocalExtra & Modified first for immediate visibility, then by size descending
        items.Sort((a, b) =>
        {
            int pa = UpgradeCategoryPriority(a.Category);
            int pb = UpgradeCategoryPriority(b.Category);
            if (pa != pb) return pa.CompareTo(pb);
            int sz = b.Size.CompareTo(a.Size);
            return sz != 0 ? sz : StringComparer.OrdinalIgnoreCase.Compare(a.RelPath, b.RelPath);
        });

        string srcVer = reader.SourceWopVersion ?? L.T("core.common.local_wop");
        return new DiffScanResult
        {
            Context = DiffScanContext.WopUpgradeMigration,
            SourceVersion = srcVer,
            TargetVersion = targetRecipe.WopVersion,
            HeaderSummary = L.F("core.diff.header.mig", srcVer, targetRecipe.WopVersion, unchangedCount, Hashing.FormatBytes(unchangedBytes)),
            Items = items,
            UnchangedOrMatchedCount = unchangedCount,
            UnchangedOrMatchedBytes = unchangedBytes
        };
    }

    private static int UpgradeCategoryPriority(DiffFileCategory cat) => cat switch
    {
        DiffFileCategory.Deleted => 0,
        DiffFileCategory.LocalExtra => 1,
        DiffFileCategory.Modified => 2,
        DiffFileCategory.Added => 3,
        DiffFileCategory.OptionalDlc => 4,
        _ => 5
    };

    private static void EnumerateLocalWopForUpgradeDiff(
        string root,
        string currentDir,
        List<(string RelPosix, string FullPath, long Size)> output,
        CancellationToken ct)
    {
        foreach (string file in Directory.EnumerateFiles(currentDir))
        {
            ct.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Classification.ShouldExcludeDuringIngest(rel, includePersonalSaves: false)) continue;
            if (!WopDeltaEngine.IsSafeToDeleteOnMigration(rel)) continue;
            var fi = new FileInfo(file);
            output.Add((rel, file, fi.Length));
        }

        foreach (string dir in Directory.EnumerateDirectories(currentDir))
        {
            ct.ThrowIfCancellationRequested();
            string relDir = Path.GetRelativePath(root, dir).Replace('\\', '/');
            if (Classification.ShouldSkipWopDirectory(relDir, includePersonalSaves: false)) continue;
            string low = relDir.ToLowerInvariant();
            if (low == "save" || low.StartsWith("save/") || low == "mod" || low.StartsWith("mod/")) continue;
            EnumerateLocalWopForUpgradeDiff(root, dir, output, ct);
        }
    }

    private static async Task<RecipeDocument> LoadWopSourceRecipeAsync(
        string inputPath,
        string? recipeOverridePath,
        string? packPassword,
        bool includePersonalSaves,
        int maxParallelism,
        IProgress<ProgressUpdate>? progress,
        CancellationToken ct)
    {
        if (!Directory.Exists(inputPath) && WtPackVolumeResolver.IsWtPackOrVolumePath(inputPath) && WtPackVolumeResolver.Exists(inputPath))
        {
            using var reader = WtPackReader.Open(inputPath, packPassword);
            return reader.GetEmbeddedRecipes().FirstOrDefault()
                ?? throw new InvalidDataException(L.F("core.err.src_pack_no_recipe", inputPath));
        }
        if (Directory.Exists(inputPath))
        {
            if (!string.IsNullOrEmpty(recipeOverridePath) && File.Exists(recipeOverridePath))
            {
                var overrideRecipe = await Task.Run(() => RecipeSerializer.LoadAny(recipeOverridePath, packPassword), ct);
                RecipeSerializer.EnsureNotOnlineReferenceManifest(overrideRecipe, recipeOverridePath);
                return overrideRecipe;
            }
            return await RecipeSerializer.IngestOfflineDirectoryAsync(
                inputPath,
                includePersonalSaves: includePersonalSaves,
                maxParallelism: maxParallelism,
                progress: progress,
                ct: ct);
        }
        throw new FileNotFoundException(L.F("core.err.wop_path_not_found", inputPath));
    }
}
