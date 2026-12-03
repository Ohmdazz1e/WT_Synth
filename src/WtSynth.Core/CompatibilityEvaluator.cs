using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WtSynth.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CompatibilityGrade
{
    S,
    A,
    B,
    C,
    D
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CompatibilityEvaluationMode
{
    QuickEstimate,
    ExactFileScan
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VersionRelationKind
{
    ExactSameVersion,
    SameMajorClosePatch,
    SameMajorMidPatch,
    SameMajorFarPatch,
    CrossMajorAdjacent,
    CrossMajorFar,
    WopDeltaMatched,
    WopDeltaMismatch,
    NoLocalClient,
    UnknownVersion
}

public readonly record struct WtEngineVersion(int Epoch, int Major, int Mid, int Build) : IComparable<WtEngineVersion>
{
    private static readonly Regex VersionRegex = new(@"\b(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?\b", RegexOptions.Compiled);

    public static bool TryParse(string? text, out WtEngineVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = VersionRegex.Match(text);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out int epoch)) return false;
        if (!int.TryParse(m.Groups[2].Value, out int major)) return false;
        if (!int.TryParse(m.Groups[3].Value, out int mid)) return false;
        int build = 0;
        if (m.Groups[4].Success && !int.TryParse(m.Groups[4].Value, out build)) return false;
        version = new WtEngineVersion(epoch, major, mid, build);
        return true;
    }

    public int CompareTo(WtEngineVersion other)
    {
        int c = Epoch.CompareTo(other.Epoch);
        if (c != 0) return c;
        c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Mid.CompareTo(other.Mid);
        if (c != 0) return c;
        return Build.CompareTo(other.Build);
    }

    public override string ToString() => $"{Epoch}.{Major}.{Mid}.{Build}";
}

public sealed class ClientSourceSummary
{
    public string RootPath { get; set; } = "";
    public string Label { get; set; } = "";
    public bool IsWopRoot { get; set; }
    public string? DetectedWopVersion { get; set; }
    public string? DetectedEngineVersion { get; set; }
    public bool HasContentHq { get; set; }
    public string VolumeRoot { get; set; } = "";
}

public sealed class CompatibilityCategoryStat
{
    public string CategoryKey { get; set; } = "";
    public string CategoryName { get; set; } = "";
    public int TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public int ClientMatchedFiles { get; set; }
    public long ClientMatchedBytes { get; set; }
    public int PackAvailableFiles { get; set; }
    public long PackAvailableBytes { get; set; }
    public int PackFilledGapFiles { get; set; }
    public long PackFilledGapBytes { get; set; }
    public int MissingFiles { get; set; }
    public long MissingBytes { get; set; }
    public bool IsEstimated { get; set; }
    public string VolatilityNote { get; set; } = "";

    public double ClientMatchBytePct => TotalBytes > 0 ? Math.Round(100.0 * ClientMatchedBytes / TotalBytes, 2) : (TotalFiles > 0 ? Math.Round(100.0 * ClientMatchedFiles / TotalFiles, 2) : 100.0);
    public double PackAvailableBytePct => TotalBytes > 0 ? Math.Round(100.0 * PackAvailableBytes / TotalBytes, 2) : (TotalFiles > 0 ? Math.Round(100.0 * PackAvailableFiles / TotalFiles, 2) : 100.0);
    public double FinalReadyBytePct => TotalBytes > 0 ? Math.Round(100.0 * (TotalBytes - MissingBytes) / TotalBytes, 2) : (TotalFiles > 0 ? Math.Round(100.0 * (TotalFiles - MissingFiles) / TotalFiles, 2) : 100.0);

    public string StatusLabel
    {
        get
        {
            if (IsEstimated)
            {
                if (PackAvailableFiles >= TotalFiles) return L.T("core.compat.status.est_pack_full");
                return ClientMatchBytePct >= 95 ? L.T("core.compat.status.est_high")
                    : (ClientMatchBytePct >= 60 ? L.T("core.compat.status.est_partial") : L.T("core.compat.status.est_broken"));
            }
            if (MissingFiles == 0)
            {
                if (PackFilledGapFiles == 0) return L.T("core.compat.status.exact_client_full");
                if (ClientMatchedFiles == 0) return L.T("core.compat.status.exact_pack_full");
                return L.T("core.compat.status.exact_mixed");
            }
            return L.F("core.compat.status.missing_n", MissingFiles);
        }
    }
}

public sealed class StrategyCompatibilityProjection
{
    public ReuseMode Mode { get; set; }
    public string ModeName { get; set; } = "";
    public CompatibilityGrade ExpectedGrade { get; set; }
    public int ExpectedScore { get; set; }
    public string PackSizeHint { get; set; } = "";
    public string Feasibility { get; set; } = "";
    public string Notes { get; set; } = "";
}

public sealed class MissingFileSample
{
    public string RelPath { get; set; } = "";
    public long Size { get; set; }
    public string CategoryName { get; set; } = "";
}

public sealed class CompatibilityReport
{
    public CompatibilityEvaluationMode EvaluationMode { get; set; }
    public string EvaluatedAtUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public List<ClientSourceSummary> SourceClients { get; set; } = new();
    public string PrimaryClientSummary { get; set; } = "";
    public string TargetWopVersion { get; set; } = "";
    public string TargetEngineVersion { get; set; } = "";
    public string TargetRecipeId { get; set; } = "";

    public bool HasPack { get; set; }
    public PackKind? PackKind { get; set; }
    public ReuseMode? PackReuseMode { get; set; }
    public int PackObjectCount { get; set; }
    public long PackFileSize { get; set; }
    public string? PackSourceWopVersion { get; set; }
    public bool PackIsSelfContained { get; set; }

    public ReuseMode RequestedSynthReuseMode { get; set; }
    public bool IncludeOptionalInfantry { get; set; }

    public VersionRelationKind VersionRelation { get; set; }
    public string VersionRelationLabel { get; set; } = "";
    public int? MajorDelta { get; set; }
    public int? BuildDelta { get; set; }

    public CompatibilityGrade Grade { get; set; }
    public int Score { get; set; }
    public bool? CanSynthesize { get; set; }
    public string VerdictTitle { get; set; } = "";
    public string BannerSummary { get; set; } = "";

    public int TotalRequiredFiles { get; set; }
    public long TotalRequiredBytes { get; set; }
    public int DirectClientMatchFiles { get; set; }
    public long DirectClientMatchBytes { get; set; }
    public int PackTotalCoverFiles { get; set; }
    public long PackTotalCoverBytes { get; set; }
    public int PackFilledGapFiles { get; set; }
    public long PackFilledGapBytes { get; set; }
    public int MissingFiles { get; set; }
    public long MissingBytes { get; set; }

    public double DirectClientMatchFilePct => TotalRequiredFiles > 0 ? Math.Round(100.0 * DirectClientMatchFiles / TotalRequiredFiles, 2) : 0;
    public double DirectClientMatchBytePct => TotalRequiredBytes > 0 ? Math.Round(100.0 * DirectClientMatchBytes / TotalRequiredBytes, 2) : 0;
    public double PackTotalCoverBytePct => TotalRequiredBytes > 0 ? Math.Round(100.0 * PackTotalCoverBytes / TotalRequiredBytes, 2) : 0;
    public double FinalReadyFilePct => TotalRequiredFiles > 0 ? Math.Round(100.0 * (TotalRequiredFiles - MissingFiles) / TotalRequiredFiles, 2) : 100;
    public double FinalReadyBytePct => TotalRequiredBytes > 0 ? Math.Round(100.0 * (TotalRequiredBytes - MissingBytes) / TotalRequiredBytes, 2) : 100;

    public List<CompatibilityCategoryStat> Categories { get; set; } = new();
    public List<StrategyCompatibilityProjection> StrategyProjections { get; set; } = new();
    public List<string> Recommendations { get; set; } = new();
    public List<MissingFileSample> TopMissingSamples { get; set; } = new();

    private static string PadDisplayRight(string value, int width)
    {
        int cols = 0;
        foreach (char ch in value)
            cols += ch > 0x2E7F ? 2 : 1;
        return cols >= width ? value : value + new string(' ', width - cols);
    }

    public string FormatTextReport()
    {
        var sb = new StringBuilder();
        string modeTag = EvaluationMode == CompatibilityEvaluationMode.ExactFileScan
            ? L.T("core.compat.mode.exact")
            : L.T("core.compat.mode.quick");
        sb.AppendLine(L.F("core.compat.report.title", modeTag));
        sb.AppendLine(L.F("core.compat.report.grade", Grade, Score, VerdictTitle));
        sb.AppendLine(L.F("core.compat.report.client", PrimaryClientSummary));
        sb.AppendLine(L.F("core.compat.report.target", TargetWopVersion, TargetEngineVersion));
        sb.AppendLine(L.F("core.compat.report.relation", VersionRelationLabel));
        if (HasPack)
        {
            string pMode = PackKind == Core.PackKind.WopDeltaPatch
                ? L.F("core.compat.report.pack_delta", PackSourceWopVersion ?? "?", TargetWopVersion)
                : Classification.GetReuseModeDisplayName(PackReuseMode ?? ReuseMode.SmallerSizeAllMatching);
            sb.AppendLine(L.F("core.compat.report.pack_loaded", pMode, PackObjectCount, Hashing.FormatBytes(PackFileSize), PackTotalCoverBytePct));
        }
        else
        {
            sb.AppendLine(L.T("core.compat.report.pack_none"));
        }
        sb.AppendLine(L.F("core.compat.report.required", TotalRequiredFiles, Hashing.FormatBytes(TotalRequiredBytes)));
        if (EvaluationMode == CompatibilityEvaluationMode.ExactFileScan)
        {
            sb.AppendLine(L.F("core.compat.report.direct", DirectClientMatchFiles, Hashing.FormatBytes(DirectClientMatchBytes), DirectClientMatchBytePct));
            sb.AppendLine(L.F("core.compat.report.filled", PackFilledGapFiles, Hashing.FormatBytes(PackFilledGapBytes)));
            sb.AppendLine(L.F("core.compat.report.ready", FinalReadyBytePct, FinalReadyFilePct, MissingFiles, Hashing.FormatBytes(MissingBytes)));
        }
        else
        {
            sb.AppendLine(L.F("core.compat.report.pack_cover", PackTotalCoverFiles, Hashing.FormatBytes(PackTotalCoverBytes), PackTotalCoverBytePct));
        }

        sb.AppendLine();
        sb.AppendLine(L.T("core.compat.report.sec_cat"));
        string matchCol = EvaluationMode == CompatibilityEvaluationMode.ExactFileScan
            ? L.T("core.compat.report.col_client_match")
            : L.T("core.compat.report.col_est_match");
        sb.AppendLine(
            $"{PadDisplayRight(L.T("core.compat.report.col_cat"), 38)} | {PadDisplayRight(L.T("core.compat.report.col_files"), 6)} | " +
            $"{PadDisplayRight(L.T("core.compat.report.col_size"), 10)} | {PadDisplayRight(matchCol, 12)} | " +
            $"{PadDisplayRight(L.T("core.compat.report.col_pack_cover"), 8)} | {L.T("core.compat.report.col_status")}");
        sb.AppendLine(new string('-', 104));
        foreach (var cat in Categories)
        {
            sb.AppendLine(
                $"{PadDisplayRight(cat.CategoryName, 38)} | {cat.TotalFiles,6} | {Hashing.FormatBytes(cat.TotalBytes),10} | " +
                $"{cat.ClientMatchBytePct,11:F1}% | {cat.PackAvailableBytePct,7:F1}% | {cat.StatusLabel}");
        }

        sb.AppendLine();
        sb.AppendLine(L.T("core.compat.report.sec_strategy"));
        foreach (var sp in StrategyProjections)
        {
            sb.AppendLine(L.F("core.compat.report.strategy_row",
                sp.ExpectedGrade,
                sp.ExpectedScore,
                PadDisplayRight(sp.ModeName, 34),
                PadDisplayRight(sp.Feasibility, 18),
                sp.Notes));
        }

        if (Recommendations.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.T("core.compat.report.sec_rec"));
            foreach (string rec in Recommendations)
            {
                sb.AppendLine($"  • {rec}");
            }
        }

        if (TopMissingSamples.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.F("core.compat.report.sec_missing", MissingFiles));
            string tag = L.T("core.compat.report.missing_tag");
            foreach (var sample in TopMissingSamples.Take(15))
            {
                sb.AppendLine($"  {tag} {sample.RelPath} ({Hashing.FormatBytes(sample.Size)}) [{sample.CategoryName}]");
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Evaluates compatibility from an existing local War Thunder / WOP client version
/// to a target WOP recipe (optionally combined with a .wtpack object provider).
/// Supports both instant version-pair pre-evaluation (<see cref="EvaluateQuick"/>)
/// and exact file-by-file empirical evaluation (<see cref="EvaluateExact"/>).
/// </summary>
public static class CompatibilityEvaluator
{
    public static ClientSourceSummary InspectClientDirectoryQuick(string dirPath)
    {
        string full = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar);
        bool isWop = Directory.Exists(Path.Combine(full, "client"))
            && (File.Exists(Path.Combine(full, "WarThunderOffline.exe"))
                || Directory.Exists(Path.Combine(full, "backend"))
                || Directory.Exists(Path.Combine(full, "data")));
        string clientRoot = isWop ? Path.Combine(full, "client") : full;

        string? detectedEngine = Directory.Exists(clientRoot) ? DonorPool.DetectClientVersion(clientRoot) : null;
        string? detectedWop = null;
        if (isWop)
        {
            detectedWop = TryReadWopVersionFromState(full);
            if (string.IsNullOrEmpty(detectedWop))
            {
                string dirName = Path.GetFileName(full);
                var m = Regex.Match(dirName, @"(\d+\.\d+(?:\.\d+)?)");
                if (m.Success) detectedWop = $"WOP {m.Groups[1].Value}";
            }
        }

        return new ClientSourceSummary
        {
            RootPath = full,
            Label = Path.GetFileName(full),
            IsWopRoot = isWop,
            DetectedWopVersion = detectedWop,
            DetectedEngineVersion = detectedEngine,
            HasContentHq = Directory.Exists(Path.Combine(clientRoot, "content.hq")),
            VolumeRoot = Path.GetPathRoot(full) ?? ""
        };
    }

    private static string? TryReadWopVersionFromState(string wopRoot)
    {
        try
        {
            string statePath = Path.Combine(wopRoot, "wtsynth_state.json");
            if (!File.Exists(statePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("wopVersion", out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        catch { }
        return null;
    }

    public static (string Key, string Name, string VolatilityNote, int SortOrder) CategorizeFile(RecipeFileEntry entry)
    {
        string low = entry.RelPath.ToLowerInvariant();
        if (entry.Role is FileRole.Shell or FileRole.UserInit || !low.StartsWith("client/"))
            return ("shell", L.T("core.compat.cat.shell.name"), L.T("core.compat.cat.shell.note"), 90);

        if (entry.Role == FileRole.ClientCore || low.StartsWith("client/compiledshaders/"))
            return ("core", L.T("core.compat.cat.core.name"), L.T("core.compat.cat.core.note"), 60);

        if (low.StartsWith("client/content.hq/") && low.EndsWith(".dxp.bin"))
            return ("hq_tex", L.T("core.compat.cat.hq_tex.name"), L.T("core.compat.cat.hq_tex.note"), 10);

        if (low.StartsWith("client/content/") && low.EndsWith(".dxp.bin"))
            return ("base_tex", L.T("core.compat.cat.base_tex.name"), L.T("core.compat.cat.base_tex.note"), 20);

        if ((low.StartsWith("client/content/") || low.StartsWith("client/content.hq/")) && low.EndsWith(".grp"))
            return ("models_grp", L.T("core.compat.cat.models_grp.name"), L.T("core.compat.cat.models_grp.note"), 30);

        if (low.StartsWith("client/sound/"))
            return ("sound", L.T("core.compat.cat.sound.name"), L.T("core.compat.cat.sound.note"), 40);

        if (low.StartsWith("client/levels/"))
            return ("levels", L.T("core.compat.cat.levels.name"), L.T("core.compat.cat.levels.note"), 50);

        if (low.StartsWith("client/win64/"))
            return ("win64_dll", L.T("core.compat.cat.win64_dll.name"), L.T("core.compat.cat.win64_dll.note"), 65);

        if (low.StartsWith("client/patch/")
            || ((low.StartsWith("client/content/") || low.StartsWith("client/content.hq/"))
                && (low.EndsWith(".vromfs.bin") || low.EndsWith(".bin") || low.EndsWith(".rq2") || low.EndsWith(".ver"))))
            return ("patch_idx", L.T("core.compat.cat.patch_idx.name"), L.T("core.compat.cat.patch_idx.note"), 70);

        return ("ui_media", L.T("core.compat.cat.ui_media.name"), L.T("core.compat.cat.ui_media.note"), 80);
    }

    public static (VersionRelationKind Kind, string Label, int? MajorDelta, int? BuildDelta) AnalyzeVersionRelation(
        IReadOnlyList<ClientSourceSummary> clients,
        string targetEngineVersion,
        PackKind? packKind = null,
        string? packSourceWopVersion = null)
    {
        if (clients.Count == 0)
            return (VersionRelationKind.NoLocalClient, L.T("core.compat.rel.no_client"), null, null);

        if (packKind == PackKind.WopDeltaPatch && !string.IsNullOrWhiteSpace(packSourceWopVersion))
        {
            var wopClient = clients.FirstOrDefault(c => c.IsWopRoot);
            if (wopClient != null && !string.IsNullOrWhiteSpace(wopClient.DetectedWopVersion))
            {
                bool matches = wopClient.DetectedWopVersion.Contains(packSourceWopVersion, StringComparison.OrdinalIgnoreCase)
                    || packSourceWopVersion.Contains(wopClient.DetectedWopVersion, StringComparison.OrdinalIgnoreCase);
                return matches
                    ? (VersionRelationKind.WopDeltaMatched, L.F("core.compat.rel.delta_matched", wopClient.DetectedWopVersion, packSourceWopVersion), 0, 0)
                    : (VersionRelationKind.WopDeltaMismatch, L.F("core.compat.rel.delta_mismatch", wopClient.DetectedWopVersion, packSourceWopVersion), null, null);
            }
        }

        if (!WtEngineVersion.TryParse(targetEngineVersion, out var targetVer))
            return (VersionRelationKind.UnknownVersion, L.F("core.compat.rel.target_unparsed", targetEngineVersion), null, null);

        // Pick the closest client version among all configured donors
        WtEngineVersion? bestVer = null;
        int bestScore = int.MaxValue;
        foreach (var c in clients)
        {
            if (WtEngineVersion.TryParse(c.DetectedEngineVersion, out var cv))
            {
                int dist = Math.Abs(cv.Epoch - targetVer.Epoch) * 100000
                    + Math.Abs(cv.Major - targetVer.Major) * 1000
                    + Math.Abs(cv.Mid - targetVer.Mid) * 100
                    + Math.Abs(cv.Build - targetVer.Build);
                if (dist < bestScore)
                {
                    bestScore = dist;
                    bestVer = cv;
                }
            }
        }

        if (bestVer == null)
            return (VersionRelationKind.UnknownVersion, L.F("core.compat.rel.client_unknown", targetVer), null, null);

        var cur = bestVer.Value;
        int majorDelta = cur.Major - targetVer.Major;
        int buildDelta = cur.Build - targetVer.Build;
        int absMajor = Math.Abs(majorDelta);
        int absMid = Math.Abs(cur.Mid - targetVer.Mid);
        int absBuild = Math.Abs(buildDelta);

        if (cur.Epoch == targetVer.Epoch && absMajor == 0 && absMid == 0 && absBuild == 0)
            return (VersionRelationKind.ExactSameVersion, L.F("core.compat.rel.exact", cur, targetVer), 0, 0);

        if (cur.Epoch == targetVer.Epoch && absMajor == 0)
        {
            string dir = cur.CompareTo(targetVer) > 0 ? L.T("core.compat.rel.dir_newer") : L.T("core.compat.rel.dir_older");
            if (absMid == 0 && absBuild <= 15)
                return (VersionRelationKind.SameMajorClosePatch, L.F("core.compat.rel.close_patch", cur, targetVer, dir, absBuild), 0, buildDelta);
            if (absMid <= 1 && absBuild <= 60)
                return (VersionRelationKind.SameMajorMidPatch, L.F("core.compat.rel.mid_patch", cur, targetVer, dir, absBuild), 0, buildDelta);
            return (VersionRelationKind.SameMajorFarPatch, L.F("core.compat.rel.far_patch", cur, targetVer, dir, absBuild), 0, buildDelta);
        }

        // War Thunder major releases typically increment by 2 (e.g., 2.57 -> 2.59 -> 2.61 -> 2.63)
        if (cur.Epoch == targetVer.Epoch && absMajor <= 2)
        {
            string dir = majorDelta > 0 ? L.T("core.compat.rel.dir_ahead_one") : L.T("core.compat.rel.dir_behind_one");
            return (VersionRelationKind.CrossMajorAdjacent, L.F("core.compat.rel.cross_one", cur, targetVer, dir, majorDelta), majorDelta, buildDelta);
        }

        string farDir = cur.CompareTo(targetVer) > 0 ? L.T("core.compat.rel.dir_ahead_many") : L.T("core.compat.rel.dir_behind_many");
        return (VersionRelationKind.CrossMajorFar, L.F("core.compat.rel.cross_many", cur, targetVer, farDir, majorDelta), majorDelta, buildDelta);
    }

    /// <summary>
    /// Fast (&lt;10 ms) compatibility pre-evaluation using detected local client versions + target recipe + loaded pack index.
    /// Does not hash any local client files.
    /// </summary>
    public static CompatibilityReport EvaluateQuick(
        IReadOnlyList<string> donorDirectories,
        RecipeDocument targetRecipe,
        IObjectProvider? provider = null,
        ReuseMode requestedSynthReuseMode = ReuseMode.SmallerSizeAllMatching,
        bool includeOptionalInfantry = false,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        var clients = donorDirectories
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(InspectClientDirectoryQuick)
            .ToList();

        return EvaluateInternal(
            clients,
            donorPool: null,
            targetRecipe,
            provider,
            requestedSynthReuseMode,
            includeOptionalInfantry,
            enabledOptionalGroups);
    }

    /// <summary>
    /// Exact file-by-file empirical compatibility evaluation against a scanned DonorPool and loaded pack.
    /// </summary>
    public static CompatibilityReport EvaluateExact(
        DonorPool donorPool,
        RecipeDocument targetRecipe,
        IObjectProvider? provider = null,
        ReuseMode requestedSynthReuseMode = ReuseMode.SmallerSizeAllMatching,
        bool includeOptionalInfantry = false,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        var clients = donorPool.Sources.Select(s =>
        {
            var q = InspectClientDirectoryQuick(s.RootPath);
            if (!string.IsNullOrEmpty(s.DetectedVersion))
                q.DetectedEngineVersion = s.DetectedVersion;
            q.HasContentHq = s.HasContentHq;
            q.IsWopRoot = s.IsWopRoot;
            return q;
        }).ToList();

        return EvaluateInternal(
            clients,
            donorPool,
            targetRecipe,
            provider,
            requestedSynthReuseMode,
            includeOptionalInfantry,
            enabledOptionalGroups);
    }

    private static CompatibilityReport EvaluateInternal(
        List<ClientSourceSummary> clients,
        DonorPool? donorPool,
        RecipeDocument targetRecipe,
        IObjectProvider? provider,
        ReuseMode requestedSynthReuseMode,
        bool includeOptionalInfantry,
        IEnumerable<string>? enabledOptionalGroups = null)
    {
        bool exact = donorPool != null;
        var enabledGroups = Classification.BuildEnabledOptionalGroups(includeOptionalInfantry, enabledOptionalGroups);
        var wtPack = provider as WtPackReader;
        bool hasPack = wtPack != null || (provider != null && provider != NullObjectProvider.Instance);

        var (relKind, relLabel, majorDelta, buildDelta) = AnalyzeVersionRelation(
            clients,
            targetRecipe.EngineVersion,
            wtPack?.PackKind,
            wtPack?.SourceWopVersion);

        var report = new CompatibilityReport
        {
            EvaluationMode = exact ? CompatibilityEvaluationMode.ExactFileScan : CompatibilityEvaluationMode.QuickEstimate,
            SourceClients = clients,
            PrimaryClientSummary = FormatClientSummary(clients),
            TargetWopVersion = targetRecipe.WopVersion,
            TargetEngineVersion = targetRecipe.EngineVersion,
            TargetRecipeId = targetRecipe.RecipeId,
            HasPack = hasPack,
            PackKind = wtPack?.PackKind,
            PackReuseMode = wtPack?.PackReuseMode,
            PackObjectCount = wtPack?.ObjectCount ?? 0,
            PackFileSize = wtPack?.PackageFileSize ?? 0,
            PackSourceWopVersion = wtPack?.SourceWopVersion,
            RequestedSynthReuseMode = requestedSynthReuseMode,
            IncludeOptionalInfantry = includeOptionalInfantry,
            VersionRelation = relKind,
            VersionRelationLabel = relLabel,
            MajorDelta = majorDelta,
            BuildDelta = buildDelta
        };

        bool anyHasContentHq = clients.Any(c => c.HasContentHq);
        bool anyIsWop = clients.Any(c => c.IsWopRoot);

        var catMap = new Dictionary<string, (CompatibilityCategoryStat Stat, int Order)>();
        var missingList = new List<MissingFileSample>();
        int standaloneFiles = 0;

        foreach (var entry in targetRecipe.Files)
        {
            var (effectiveRole, effectiveGroup) = Classification.ResolveEffectiveClassification(entry);
            if (effectiveRole == FileRole.OptionalDlc
                && (string.IsNullOrEmpty(effectiveGroup) || !enabledGroups.Contains(effectiveGroup)))
            {
                continue;
            }

            report.TotalRequiredFiles++;
            report.TotalRequiredBytes += entry.Size;

            var (catKey, catName, volNote, sortOrder) = CategorizeFile(entry);
            if (!catMap.TryGetValue(catKey, out var catHolder))
            {
                catHolder = (new CompatibilityCategoryStat
                {
                    CategoryKey = catKey,
                    CategoryName = catName,
                    VolatilityNote = volNote,
                    IsEstimated = !exact
                }, sortOrder);
                catMap[catKey] = catHolder;
            }

            var stat = catHolder.Stat;
            stat.TotalFiles++;
            stat.TotalBytes += entry.Size;

            PackedObjectEntry? objInfo = null;
            bool inPack = provider != null && provider.TryGetObjectInfo(entry.Sha256, out objInfo) && objInfo != null;
            if (inPack && objInfo!.DeltaBase == null) standaloneFiles++;
            if (inPack && objInfo is { RequiresV3: true })
                inPack = exact
                    ? Synthesizer.PlanExtraction(entry, objInfo, donorPool!.Sources, out _) != null
                    : objInfo.DeltaBase == null && objInfo.RawSize == entry.Size;
            if (inPack)
            {
                report.PackTotalCoverFiles++;
                report.PackTotalCoverBytes += entry.Size;
                stat.PackAvailableFiles++;
                stat.PackAvailableBytes += entry.Size;
            }

            if (exact)
            {
                bool allowDonor = effectiveRole is FileRole.ClientAsset or FileRole.OptionalDlc || anyIsWop;
                bool clientMatched = false;
                if (allowDonor && donorPool!.Sources.Count > 0)
                {
                    var (match, _) = donorPool.FindBestMatch(entry, targetVolumeRoot: null,
                        verifyFullSha256: WtPackCompression.IsSegmentDeltaPath(entry.RelPath));
                    clientMatched = match != null;
                }

                if (clientMatched)
                {
                    report.DirectClientMatchFiles++;
                    report.DirectClientMatchBytes += entry.Size;
                    stat.ClientMatchedFiles++;
                    stat.ClientMatchedBytes += entry.Size;
                }
                else if (inPack)
                {
                    report.PackFilledGapFiles++;
                    report.PackFilledGapBytes += entry.Size;
                    stat.PackFilledGapFiles++;
                    stat.PackFilledGapBytes += entry.Size;
                }
                else
                {
                    report.MissingFiles++;
                    report.MissingBytes += entry.Size;
                    stat.MissingFiles++;
                    stat.MissingBytes += entry.Size;
                    missingList.Add(new MissingFileSample
                    {
                        RelPath = entry.RelPath,
                        Size = entry.Size,
                        CategoryName = catName
                    });
                }
            }
        }

        report.PackIsSelfContained = report.TotalRequiredFiles > 0 && standaloneFiles >= report.TotalRequiredFiles
            && report.PackTotalCoverFiles >= report.TotalRequiredFiles;

        // Populate estimated category metrics in QuickEstimate mode using empirical WT volatility profiles
        if (!exact)
        {
            foreach (var holder in catMap.Values)
            {
                var st = holder.Stat;
                double estMatchRatio = EstimateCategoryClientMatchRatio(st.CategoryKey, relKind, anyHasContentHq, anyIsWop);
                st.ClientMatchedFiles = (int)Math.Round(st.TotalFiles * estMatchRatio);
                st.ClientMatchedBytes = (long)Math.Round(st.TotalBytes * estMatchRatio);
                if (st.PackAvailableFiles >= st.TotalFiles)
                {
                    st.MissingFiles = 0;
                    st.MissingBytes = 0;
                }
                else
                {
                    double covered = Math.Min(1.0, estMatchRatio + (st.TotalBytes > 0 ? (double)st.PackAvailableBytes / st.TotalBytes : 0));
                    st.MissingFiles = Math.Max(0, (int)Math.Round(st.TotalFiles * (1.0 - covered)));
                    st.MissingBytes = Math.Max(0, (long)Math.Round(st.TotalBytes * (1.0 - covered)));
                }
            }
        }

        report.Categories = catMap.Values
            .OrderBy(x => x.Order)
            .Select(x => x.Stat)
            .ToList();

        report.TopMissingSamples = missingList
            .OrderByDescending(x => x.Size)
            .Take(25)
            .ToList();

        // Build 3-strategy projections for this version transition
        report.StrategyProjections = BuildStrategyProjections(relKind, anyHasContentHq, clients.Count > 0, targetRecipe);

        // Compute final Grade, Score, Verdict & Recommendations
        ComputeFinalScoreAndAdvice(report, anyHasContentHq);

        return report;
    }

    private static double EstimateCategoryClientMatchRatio(string catKey, VersionRelationKind rel, bool hasHq, bool isWop)
    {
        if (rel == VersionRelationKind.NoLocalClient) return 0.0;
        if (rel == VersionRelationKind.WopDeltaMatched) return 0.96;

        return catKey switch
        {
            "shell" => isWop ? 0.85 : 0.0,
            "core" => isWop ? 0.50 : 0.0,
            "hq_tex" => !hasHq ? 0.0 : rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.999,
                VersionRelationKind.SameMajorMidPatch => 0.995,
                VersionRelationKind.SameMajorFarPatch => 0.985,
                VersionRelationKind.CrossMajorAdjacent => 0.76,
                VersionRelationKind.CrossMajorFar => 0.52,
                _ => 0.85
            },
            "base_tex" => rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.999,
                VersionRelationKind.SameMajorMidPatch => 0.995,
                VersionRelationKind.SameMajorFarPatch => 0.98,
                VersionRelationKind.CrossMajorAdjacent => 0.41,
                VersionRelationKind.CrossMajorFar => 0.25,
                _ => 0.75
            },
            "models_grp" => rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.999,
                VersionRelationKind.SameMajorMidPatch => 0.995,
                VersionRelationKind.SameMajorFarPatch => 0.98,
                VersionRelationKind.CrossMajorAdjacent => 0.06,
                VersionRelationKind.CrossMajorFar => 0.03,
                _ => 0.50
            },
            "sound" => rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.96,
                VersionRelationKind.SameMajorMidPatch => 0.90,
                VersionRelationKind.SameMajorFarPatch => 0.78,
                VersionRelationKind.CrossMajorAdjacent => 0.55,
                VersionRelationKind.CrossMajorFar => 0.30,
                _ => 0.75
            },
            "levels" => rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.40,
                VersionRelationKind.SameMajorMidPatch => 0.03,
                VersionRelationKind.SameMajorFarPatch => 0.01,
                _ => 0.0
            },
            "win64_dll" => rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.95,
                VersionRelationKind.SameMajorMidPatch => 0.85,
                VersionRelationKind.SameMajorFarPatch => 0.75,
                VersionRelationKind.CrossMajorAdjacent => 0.45,
                _ => 0.30
            },
            "patch_idx" => rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.35,
                _ => 0.05
            },
            "ui_media" => rel switch
            {
                VersionRelationKind.ExactSameVersion => 1.00,
                VersionRelationKind.SameMajorClosePatch => 0.75,
                VersionRelationKind.SameMajorMidPatch => 0.65,
                _ => 0.55
            },
            _ => 0.50
        };
    }

    private static List<StrategyCompatibilityProjection> BuildStrategyProjections(
        VersionRelationKind rel,
        bool hasHq,
        bool hasClient,
        RecipeDocument targetRecipe)
    {
        string absSizeHint = L.F("core.compat.proj.abs_size_hint",
            Hashing.FormatBytes((long)(targetRecipe.TotalBytes * 0.78)),
            Hashing.FormatBytes((long)(targetRecipe.TotalBytes * 0.88)));

        var (sGrade, sScore, sFeas, sNote) = (!hasClient, hasHq, rel) switch
        {
            (true, _, _) => (CompatibilityGrade.D, 0, L.T("core.compat.proj.feas.unavailable"), L.T("core.compat.proj.s.no_client")),
            (false, false, _) => (CompatibilityGrade.D, 22, L.T("core.compat.proj.feas.no_hq"), L.T("core.compat.proj.s.no_hq")),
            (false, true, VersionRelationKind.ExactSameVersion) => (CompatibilityGrade.S, 95, L.T("core.compat.proj.feas.perfect"), L.T("core.compat.proj.s.exact")),
            (false, true, VersionRelationKind.SameMajorClosePatch) => (CompatibilityGrade.A, 84, L.T("core.compat.proj.feas.likely"), L.T("core.compat.proj.s.close")),
            (false, true, VersionRelationKind.SameMajorMidPatch) => (CompatibilityGrade.B, 68, L.T("core.compat.proj.feas.fragile"), L.T("core.compat.proj.s.mid")),
            (false, true, VersionRelationKind.SameMajorFarPatch) => (CompatibilityGrade.C, 48, L.T("core.compat.proj.feas.high_risk"), L.T("core.compat.proj.s.far")),
            (false, true, VersionRelationKind.CrossMajorAdjacent) => (CompatibilityGrade.D, 18, L.T("core.compat.proj.feas.incompatible"), L.T("core.compat.proj.s.cross_one")),
            (false, true, VersionRelationKind.CrossMajorFar) => (CompatibilityGrade.D, 8, L.T("core.compat.proj.feas.totally_incompatible"), L.T("core.compat.proj.s.cross_many")),
            _ => (CompatibilityGrade.B, 72, L.T("core.compat.proj.feas.needs_scan"), L.T("core.compat.proj.s.other"))
        };

        var (cGrade, cScore, cFeas, cNote) = (!hasClient, hasHq, rel) switch
        {
            (true, _, _) => (CompatibilityGrade.D, 0, L.T("core.compat.proj.feas.unavailable"), L.T("core.compat.proj.c.no_client")),
            (false, false, _) => (CompatibilityGrade.D, 26, L.T("core.compat.proj.feas.no_hq"), L.T("core.compat.proj.c.no_hq")),
            (false, true, VersionRelationKind.ExactSameVersion) => (CompatibilityGrade.S, 99, L.T("core.compat.proj.feas.perfect"), L.T("core.compat.proj.c.exact")),
            (false, true, VersionRelationKind.SameMajorClosePatch) => (CompatibilityGrade.S, 98, L.T("core.compat.proj.feas.very_high"), L.T("core.compat.proj.c.close")),
            (false, true, VersionRelationKind.SameMajorMidPatch) => (CompatibilityGrade.S, 96, L.T("core.compat.proj.feas.very_high"), L.T("core.compat.proj.c.mid")),
            (false, true, VersionRelationKind.SameMajorFarPatch) => (CompatibilityGrade.A, 89, L.T("core.compat.proj.feas.high"), L.T("core.compat.proj.c.far")),
            (false, true, VersionRelationKind.CrossMajorAdjacent) => (CompatibilityGrade.D, 25, L.T("core.compat.proj.feas.incompatible"), L.T("core.compat.proj.c.cross_one")),
            (false, true, VersionRelationKind.CrossMajorFar) => (CompatibilityGrade.D, 12, L.T("core.compat.proj.feas.totally_incompatible"), L.T("core.compat.proj.c.cross_many")),
            _ => (CompatibilityGrade.A, 85, L.T("core.compat.proj.feas.needs_scan"), L.T("core.compat.proj.c.other"))
        };

        string absNote = hasClient
            ? L.T("core.compat.proj.abs_note_with_client")
            : L.T("core.compat.proj.abs_note_no_client");

        return
        [
            new StrategyCompatibilityProjection
            {
                Mode = ReuseMode.SmallerSizeAllMatching,
                ModeName = L.T("core.compat.proj.smaller_mode"),
                ExpectedGrade = sGrade,
                ExpectedScore = sScore,
                PackSizeHint = L.T("core.compat.proj.smaller_size"),
                Feasibility = sFeas,
                Notes = sNote
            },
            new StrategyCompatibilityProjection
            {
                Mode = ReuseMode.BetterCompatibilityModelsOnly,
                ModeName = L.T("core.compat.proj.compat_mode"),
                ExpectedGrade = cGrade,
                ExpectedScore = cScore,
                PackSizeHint = L.T("core.compat.proj.compat_size"),
                Feasibility = cFeas,
                Notes = cNote
            },
            new StrategyCompatibilityProjection
            {
                Mode = ReuseMode.AbsoluteCompatibilityStandalone,
                ModeName = L.T("core.compat.proj.abs_mode"),
                ExpectedGrade = CompatibilityGrade.S,
                ExpectedScore = 100,
                PackSizeHint = absSizeHint,
                Feasibility = L.T("core.compat.proj.abs_feas"),
                Notes = absNote
            }
        ];
    }

    private static void ComputeFinalScoreAndAdvice(CompatibilityReport report, bool anyHasContentHq)
    {
        bool exact = report.EvaluationMode == CompatibilityEvaluationMode.ExactFileScan;

        // Special fast-path: Self-contained Absolute Compatibility package!
        if (report.PackIsSelfContained)
        {
            report.Grade = CompatibilityGrade.S;
            report.Score = 100;
            report.CanSynthesize = true;
            report.VerdictTitle = L.T("core.compat.verdict.self_contained_title");
            report.BannerSummary = L.F("core.compat.verdict.self_contained_banner", report.TotalRequiredFiles);
            report.Recommendations.Add(L.T("core.compat.rec.self_contained"));
            if (report.SourceClients.Count > 0 && report.RequestedSynthReuseMode == ReuseMode.AbsoluteCompatibilityStandalone)
                report.Recommendations.Add(L.T("core.compat.rec.self_contained_abs_tip"));
            else if (report.SourceClients.Count > 0)
                report.Recommendations.Add(L.T("core.compat.rec.self_contained_hybrid_tip"));
            return;
        }

        if (exact)
        {
            if (report.MissingFiles == 0)
            {
                report.CanSynthesize = true;
                int score = report.PackKind == Core.PackKind.WopDeltaPatch ? 98 : report.PackReuseMode switch
                {
                    ReuseMode.AbsoluteCompatibilityStandalone => 100,
                    ReuseMode.BetterCompatibilityModelsOnly => report.VersionRelation is VersionRelationKind.ExactSameVersion or VersionRelationKind.SameMajorClosePatch ? 98 : 96,
                    ReuseMode.SmallerSizeAllMatching => report.VersionRelation switch
                    {
                        VersionRelationKind.ExactSameVersion => 95,
                        VersionRelationKind.SameMajorClosePatch => 91,
                        VersionRelationKind.SameMajorMidPatch => 88,
                        _ => 85
                    },
                    _ => 92
                };
                report.Score = score;
                report.Grade = ScoreToGrade(score);
                report.VerdictTitle = report.Grade == CompatibilityGrade.S
                    ? L.T("core.compat.verdict.exact_perfect")
                    : L.T("core.compat.verdict.exact_hotfix_warn");
                report.BannerSummary = L.F("core.compat.banner.exact_ok",
                    report.Grade, score, report.PrimaryClientSummary, report.TargetWopVersion, report.TargetEngineVersion,
                    report.DirectClientMatchBytePct, report.PackFilledGapFiles);
                report.Recommendations.Add(L.F("core.compat.rec.exact_ok",
                    report.DirectClientMatchFiles, Hashing.FormatBytes(report.DirectClientMatchBytes), report.DirectClientMatchBytePct,
                    report.PackFilledGapFiles, Hashing.FormatBytes(report.PackFilledGapBytes)));
                if (report.PackReuseMode == ReuseMode.SmallerSizeAllMatching && report.VersionRelation != VersionRelationKind.ExactSameVersion)
                    report.Recommendations.Add(L.T("core.compat.rec.exact_smaller_warn"));
                return;
            }

            // Exact scan with missing files!
            report.CanSynthesize = false;
            double readyPct = report.FinalReadyBytePct;
            int missScore;
            if (!report.HasPack)
            {
                // Pure client-to-target native compatibility without a pack
                missScore = (int)Math.Clamp(Math.Round(report.DirectClientMatchBytePct * 0.90), 5, 90);
                report.Score = missScore;
                report.Grade = ScoreToGrade(missScore);
                report.VerdictTitle = L.F("core.compat.verdict.native_no_pack", report.DirectClientMatchBytePct);
                report.BannerSummary = L.F("core.compat.banner.native_no_pack",
                    report.Grade, missScore, report.PrimaryClientSummary, report.TargetWopVersion,
                    report.DirectClientMatchBytePct, report.MissingFiles, Hashing.FormatBytes(report.MissingBytes));
                report.Recommendations.Add(L.T("core.compat.rec.no_pack_info"));
                if (report.VersionRelation is VersionRelationKind.CrossMajorAdjacent or VersionRelationKind.CrossMajorFar)
                    report.Recommendations.Add(L.T("core.compat.rec.no_pack_cross"));
                else
                    report.Recommendations.Add(L.T("core.compat.rec.no_pack_load"));
                return;
            }

            if (readyPct >= 99.0 && report.MissingFiles <= 30 && report.MissingBytes <= 300L * 1024 * 1024)
                missScore = 60;
            else if (readyPct >= 95.0)
                missScore = 48;
            else if (readyPct >= 80.0)
                missScore = 34;
            else
                missScore = Math.Clamp((int)Math.Round(readyPct * 0.4), 5, 30);

            report.Score = missScore;
            report.Grade = ScoreToGrade(missScore);
            report.VerdictTitle = L.F("core.compat.verdict.exact_missing", report.MissingFiles, Hashing.FormatBytes(report.MissingBytes));
            report.BannerSummary = L.F("core.compat.banner.exact_missing",
                report.Grade, missScore, report.PrimaryClientSummary, report.TargetWopVersion,
                readyPct, report.MissingFiles, Hashing.FormatBytes(report.MissingBytes));

            if (!anyHasContentHq && report.Categories.Any(c => c.CategoryKey == "hq_tex" && c.MissingFiles > 50))
                report.Recommendations.Add(L.T("core.compat.rec.missing_hq"));

            if (report.VersionRelation is VersionRelationKind.CrossMajorAdjacent or VersionRelationKind.CrossMajorFar)
                report.Recommendations.Add(L.T("core.compat.rec.missing_cross"));
            else if (report.PackReuseMode == ReuseMode.SmallerSizeAllMatching)
                report.Recommendations.Add(L.T("core.compat.rec.missing_smaller"));
            else
                report.Recommendations.Add(L.T("core.compat.rec.missing_generic"));
            return;
        }

        // QuickEstimate mode (non-self-contained pack or no pack)
        if (report.SourceClients.Count == 0)
        {
            report.Grade = CompatibilityGrade.D;
            report.Score = 0;
            report.CanSynthesize = false;
            report.VerdictTitle = L.T("core.compat.verdict.no_client");
            report.BannerSummary = report.HasPack
                ? L.T("core.compat.banner.no_client_has_pack")
                : L.T("core.compat.banner.no_client_no_pack");
            report.Recommendations.Add(L.T("core.compat.rec.no_client"));
            return;
        }

        if (report.PackKind == Core.PackKind.WopDeltaPatch)
        {
            if (report.VersionRelation == VersionRelationKind.WopDeltaMatched)
            {
                report.Grade = CompatibilityGrade.S;
                report.Score = 96;
                report.CanSynthesize = null;
                report.VerdictTitle = L.T("core.compat.verdict.delta_ok");
                report.BannerSummary = L.F("core.compat.banner.delta_ok", report.VersionRelationLabel);
                report.Recommendations.Add(L.T("core.compat.rec.delta_ok"));
            }
            else
            {
                report.Grade = CompatibilityGrade.C;
                report.Score = 50;
                report.CanSynthesize = null;
                report.VerdictTitle = L.T("core.compat.verdict.delta_check");
                report.BannerSummary = L.F("core.compat.banner.delta_check", report.PackSourceWopVersion ?? "?");
                report.Recommendations.Add(L.F("core.compat.rec.delta_check", report.PackSourceWopVersion ?? L.T("core.common.unknown_version")));
            }
            return;
        }

        // FullOnlineSynthesis or Recipe-only QuickEstimate
        ReuseMode effectivePackMode = report.HasPack
            ? (report.PackReuseMode ?? ReuseMode.SmallerSizeAllMatching)
            : report.RequestedSynthReuseMode;

        var matchingProj = report.StrategyProjections.FirstOrDefault(p => p.Mode == effectivePackMode)
            ?? report.StrategyProjections[0];

        report.Score = matchingProj.ExpectedScore;
        report.Grade = matchingProj.ExpectedGrade;
        report.CanSynthesize = null;
        report.VerdictTitle = L.F("core.compat.verdict.quick_fmt", matchingProj.Feasibility);

        string packDesc = report.HasPack
            ? L.F("core.compat.quick.pack_desc_loaded", Classification.GetReuseModeShortBadge(effectivePackMode))
            : L.F("core.compat.quick.pack_desc_strategy", Classification.GetReuseModeShortBadge(effectivePackMode));

        report.BannerSummary = L.F("core.compat.banner.quick",
            report.Grade, report.Score, report.PrimaryClientSummary, report.TargetWopVersion, report.TargetEngineVersion,
            report.VersionRelationLabel, packDesc, matchingProj.Feasibility);

        if (!anyHasContentHq)
            report.Recommendations.Add(L.T("core.compat.rec.quick_no_hq"));

        if (report.VersionRelation is VersionRelationKind.CrossMajorAdjacent or VersionRelationKind.CrossMajorFar)
        {
            report.Recommendations.Add(L.T("core.compat.rec.quick_cross_1"));
            report.Recommendations.Add(L.T("core.compat.rec.quick_cross_2"));
        }
        else if (report.VersionRelation is VersionRelationKind.SameMajorMidPatch or VersionRelationKind.SameMajorFarPatch)
        {
            if (effectivePackMode == ReuseMode.SmallerSizeAllMatching)
                report.Recommendations.Add(L.T("core.compat.rec.quick_hotfix_smaller"));
            else
                report.Recommendations.Add(L.T("core.compat.rec.quick_hotfix_compat"));
        }
        else if (report.VersionRelation == VersionRelationKind.ExactSameVersion)
        {
            report.Recommendations.Add(L.T("core.compat.rec.quick_exact"));
        }
        else
        {
            report.Recommendations.Add(L.T("core.compat.rec.quick_default"));
        }
    }

    private static CompatibilityGrade ScoreToGrade(int score) => score switch
    {
        >= 95 => CompatibilityGrade.S,
        >= 85 => CompatibilityGrade.A,
        >= 65 => CompatibilityGrade.B,
        >= 35 => CompatibilityGrade.C,
        _ => CompatibilityGrade.D
    };

    private static string FormatClientSummary(List<ClientSourceSummary> clients)
    {
        if (clients.Count == 0) return L.T("core.compat.client.none");
        var parts = clients.Select(c =>
        {
            string kind = c.IsWopRoot ? L.T("core.compat.client.kind_wop") : L.T("core.compat.client.kind_online");
            string ver = !string.IsNullOrEmpty(c.DetectedWopVersion)
                ? $"{c.DetectedWopVersion} ({c.DetectedEngineVersion ?? "?"})"
                : (c.DetectedEngineVersion ?? L.T("core.common.unknown_version"));
            string hq = c.HasContentHq ? L.T("core.compat.client.has_hq") : L.T("core.compat.client.no_hq");
            return $"{ver} [{kind},{hq}]";
        });
        return string.Join(" + ", parts);
    }
}
