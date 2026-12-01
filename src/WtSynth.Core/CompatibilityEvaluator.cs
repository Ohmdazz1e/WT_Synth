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
                if (PackAvailableFiles >= TotalFiles) return "包内全覆盖 (100%)";
                return ClientMatchBytePct >= 95 ? "预计高兼容" : (ClientMatchBytePct >= 60 ? "预计部分差异" : "预计大面积失效");
            }
            if (MissingFiles == 0)
            {
                if (PackFilledGapFiles == 0) return "客户端全匹配";
                if (ClientMatchedFiles == 0) return "包内全覆盖";
                return "完全就绪 (混合补齐)";
            }
            return $"缺失 {MissingFiles} 项";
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

    public string FormatTextReport()
    {
        var sb = new StringBuilder();
        string modeTag = EvaluationMode == CompatibilityEvaluationMode.ExactFileScan ? "逐文件精准实测" : "版本号快速预估";
        sb.AppendLine($"================ WtSynth 版本兼容性评价报告 ({modeTag}) ================");
        sb.AppendLine($"综合评级       : {Grade} 级 ({Score}/100 分) — {VerdictTitle}");
        sb.AppendLine($"现有客户端     : {PrimaryClientSummary}");
        sb.AppendLine($"目标 WOP 版本  : {TargetWopVersion} (引擎 {TargetEngineVersion})");
        sb.AppendLine($"版本跨度判定   : {VersionRelationLabel}");
        if (HasPack)
        {
            string pMode = PackKind == Core.PackKind.WopDeltaPatch
                ? $"升降级差分包 ({PackSourceWopVersion ?? "?"} → {TargetWopVersion})"
                : Classification.GetReuseModeDisplayName(PackReuseMode ?? ReuseMode.SmallerSizeAllMatching);
            sb.AppendLine($"当前补丁包     : {pMode} | {PackObjectCount} 对象 ({Hashing.FormatBytes(PackFileSize)}) | 覆盖目标 {PackTotalCoverBytePct:F1}%");
        }
        else
        {
            sb.AppendLine("当前补丁包     : 未加载 .wtpack（仅评估本地客户端原生兼容度）");
        }
        sb.AppendLine($"总必备资源     : {TotalRequiredFiles} 文件 ({Hashing.FormatBytes(TotalRequiredBytes)})");
        if (EvaluationMode == CompatibilityEvaluationMode.ExactFileScan)
        {
            sb.AppendLine($"本地直接复用   : {DirectClientMatchFiles} 文件 ({Hashing.FormatBytes(DirectClientMatchBytes)}, {DirectClientMatchBytePct:F2}%)");
            sb.AppendLine($"补丁包补齐差异 : {PackFilledGapFiles} 文件 ({Hashing.FormatBytes(PackFilledGapBytes)})");
            sb.AppendLine($"最终可合成率   : {FinalReadyBytePct:F2}% 体积 / {FinalReadyFilePct:F2}% 文件 | 仍缺失: {MissingFiles} 文件 ({Hashing.FormatBytes(MissingBytes)})");
        }
        else
        {
            sb.AppendLine($"包内已自带覆盖 : {PackTotalCoverFiles} 文件 ({Hashing.FormatBytes(PackTotalCoverBytes)}, {PackTotalCoverBytePct:F2}%)");
        }

        sb.AppendLine();
        sb.AppendLine("--- 分资产类别兼容性明细 ---");
        sb.AppendLine($"{"资产类别",-26} | {"文件数",6} | {"总体积",10} | {(EvaluationMode == CompatibilityEvaluationMode.ExactFileScan ? "客户端匹配" : "预计匹配"),10} | {"包内覆盖",8} | {"状态"}");
        sb.AppendLine(new string('-', 92));
        foreach (var cat in Categories)
        {
            sb.AppendLine($"{cat.CategoryName,-26} | {cat.TotalFiles,6} | {Hashing.FormatBytes(cat.TotalBytes),10} | {cat.ClientMatchBytePct,9:F1}% | {cat.PackAvailableBytePct,7:F1}% | {cat.StatusLabel}");
        }

        sb.AppendLine();
        sb.AppendLine("--- 三档打包策略针对当前版本跨度的适配评估 ---");
        foreach (var sp in StrategyProjections)
        {
            sb.AppendLine($"  [{sp.ExpectedGrade}级 {sp.ExpectedScore,3}分] {sp.ModeName,-26} | {sp.Feasibility,-12} | {sp.Notes}");
        }

        if (Recommendations.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("--- 诊断结论与建议 ---");
            foreach (string rec in Recommendations)
            {
                sb.AppendLine($"  • {rec}");
            }
        }

        if (TopMissingSamples.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"--- 体积最大的缺失文件示例 (共缺失 {MissingFiles} 个) ---");
            foreach (var sample in TopMissingSamples.Take(15))
            {
                sb.AppendLine($"  [缺失] {sample.RelPath} ({Hashing.FormatBytes(sample.Size)}) [{sample.CategoryName}]");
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
            return ("shell", "离线壳与初始化配置 (Shell/UserInit)", "离线版独有文件，始终由补丁包提供", 90);

        if (entry.Role == FileRole.ClientCore || low.StartsWith("client/compiledshaders/"))
            return ("core", "引擎核心与着色器 (ClientCore)", "每个小版本几乎必变，始终由补丁包提供", 60);

        if (low.StartsWith("client/content.hq/") && low.EndsWith(".dxp.bin"))
            return ("hq_tex", "高清贴图包 (content.hq .dxp.bin)", "同大版本 ~99.9% 稳定；跨 1 个大版本约 76% 保持不变", 10);

        if (low.StartsWith("client/content/") && low.EndsWith(".dxp.bin"))
            return ("base_tex", "基础贴图包 (content .dxp.bin)", "同大版本 ~99.9% 稳定；跨 1 个大版本约 59% 会重写", 20);

        if ((low.StartsWith("client/content/") || low.StartsWith("client/content.hq/")) && low.EndsWith(".grp"))
            return ("models_grp", "3D 建模资产包 (.grp)", "同大版本 ~99.9% 稳定；跨大版本 ~94% 重烘焙失效", 30);

        if (low.StartsWith("client/sound/"))
            return ("sound", "音效资源库 (sound/*.bank)", "高频热修区：几乎每月均有更新，小体积包极易失效", 40);

        if (low.StartsWith("client/levels/"))
            return ("levels", "地图关卡文件 (levels/*.bin)", "极高频变动：同大版本跨 30+ 热修变动率 >98%", 50);

        if (low.StartsWith("client/win64/"))
            return ("win64_dll", "运行库与驱动 DLL (win64)", "随 DLSS/XeSS/FSR/CEF 升级变动，高兼容包已内置", 65);

        if (low.StartsWith("client/patch/")
            || ((low.StartsWith("client/content/") || low.StartsWith("client/content.hq/"))
                && (low.EndsWith(".vromfs.bin") || low.EndsWith(".bin") || low.EndsWith(".rq2") || low.EndsWith(".ver"))))
            return ("patch_idx", "热修补丁与索引头 (patch/grp_hdr)", "每次热修均可能变动，高兼容包已内置", 70);

        return ("ui_media", "界面/视频/语言包 (ui/video/locales)", "UI 高频变动，历史战役视频与语言包长期稳定", 80);
    }

    public static (VersionRelationKind Kind, string Label, int? MajorDelta, int? BuildDelta) AnalyzeVersionRelation(
        IReadOnlyList<ClientSourceSummary> clients,
        string targetEngineVersion,
        PackKind? packKind = null,
        string? packSourceWopVersion = null)
    {
        if (clients.Count == 0)
            return (VersionRelationKind.NoLocalClient, "未配置本地游戏客户端", null, null);

        if (packKind == PackKind.WopDeltaPatch && !string.IsNullOrWhiteSpace(packSourceWopVersion))
        {
            var wopClient = clients.FirstOrDefault(c => c.IsWopRoot);
            if (wopClient != null && !string.IsNullOrWhiteSpace(wopClient.DetectedWopVersion))
            {
                bool matches = wopClient.DetectedWopVersion.Contains(packSourceWopVersion, StringComparison.OrdinalIgnoreCase)
                    || packSourceWopVersion.Contains(wopClient.DetectedWopVersion, StringComparison.OrdinalIgnoreCase);
                return matches
                    ? (VersionRelationKind.WopDeltaMatched, $"WOP 差分起点匹配 ({wopClient.DetectedWopVersion} == {packSourceWopVersion})", 0, 0)
                    : (VersionRelationKind.WopDeltaMismatch, $"WOP 差分起点不一致 (本地 {wopClient.DetectedWopVersion} vs 补丁要求 {packSourceWopVersion})", null, null);
            }
        }

        if (!WtEngineVersion.TryParse(targetEngineVersion, out var targetVer))
            return (VersionRelationKind.UnknownVersion, $"目标引擎版本 ({targetEngineVersion}) 无法解析", null, null);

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
            return (VersionRelationKind.UnknownVersion, $"未识别到本地客户端版本号（目标 {targetVer}）", null, null);

        var cur = bestVer.Value;
        int majorDelta = cur.Major - targetVer.Major;
        int buildDelta = cur.Build - targetVer.Build;
        int absMajor = Math.Abs(majorDelta);
        int absMid = Math.Abs(cur.Mid - targetVer.Mid);
        int absBuild = Math.Abs(buildDelta);

        if (cur.Epoch == targetVer.Epoch && absMajor == 0 && absMid == 0 && absBuild == 0)
            return (VersionRelationKind.ExactSameVersion, $"完全同版本 ({cur} == {targetVer})", 0, 0);

        if (cur.Epoch == targetVer.Epoch && absMajor == 0)
        {
            string dir = cur.CompareTo(targetVer) > 0 ? "本地更新" : "本地更旧";
            if (absMid == 0 && absBuild <= 15)
                return (VersionRelationKind.SameMajorClosePatch, $"同大版本近热修 ({cur} → {targetVer}，{dir} {absBuild} 个小版本)", 0, buildDelta);
            if (absMid <= 1 && absBuild <= 60)
                return (VersionRelationKind.SameMajorMidPatch, $"同大版本中跨度热修 ({cur} → {targetVer}，{dir} {absBuild} 个小版本)", 0, buildDelta);
            return (VersionRelationKind.SameMajorFarPatch, $"同大版本长跨度热修 ({cur} → {targetVer}，{dir} {absBuild} 个小版本)", 0, buildDelta);
        }

        // War Thunder major releases typically increment by 2 (e.g., 2.57 -> 2.59 -> 2.61 -> 2.63)
        if (cur.Epoch == targetVer.Epoch && absMajor <= 2)
        {
            string dir = majorDelta > 0 ? "本地领先 1 个大版本" : "本地落后 1 个大版本";
            return (VersionRelationKind.CrossMajorAdjacent, $"跨 1 个大版本 ({cur} → {targetVer}，{dir}，ΔMajor={majorDelta:+#;-#;0})", majorDelta, buildDelta);
        }

        string farDir = cur.CompareTo(targetVer) > 0 ? "本地领先多个大版本" : "本地落后多个大版本";
        return (VersionRelationKind.CrossMajorFar, $"跨多个大版本 ({cur} → {targetVer}，{farDir}，ΔMajor={majorDelta:+#;-#;0})", majorDelta, buildDelta);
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
        bool includeOptionalInfantry = false)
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
            includeOptionalInfantry);
    }

    /// <summary>
    /// Exact file-by-file empirical compatibility evaluation against a scanned DonorPool and loaded pack.
    /// </summary>
    public static CompatibilityReport EvaluateExact(
        DonorPool donorPool,
        RecipeDocument targetRecipe,
        IObjectProvider? provider = null,
        ReuseMode requestedSynthReuseMode = ReuseMode.SmallerSizeAllMatching,
        bool includeOptionalInfantry = false)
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
            includeOptionalInfantry);
    }

    private static CompatibilityReport EvaluateInternal(
        List<ClientSourceSummary> clients,
        DonorPool? donorPool,
        RecipeDocument targetRecipe,
        IObjectProvider? provider,
        ReuseMode requestedSynthReuseMode,
        bool includeOptionalInfantry)
    {
        bool exact = donorPool != null;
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
            if (!includeOptionalInfantry
                && entry.Role == FileRole.OptionalDlc
                && string.Equals(entry.OptionalGroup, Classification.OptionalGroupInfantry, StringComparison.OrdinalIgnoreCase))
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
                bool allowDonor = entry.Role is FileRole.ClientAsset or FileRole.OptionalDlc || anyIsWop;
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
        string absSizeHint = $"约 {Hashing.FormatBytes((long)(targetRecipe.TotalBytes * 0.78))}~{Hashing.FormatBytes((long)(targetRecipe.TotalBytes * 0.88))} (支持自动分卷)";

        var (sGrade, sScore, sFeas, sNote) = (!hasClient, hasHq, rel) switch
        {
            (true, _, _) => (CompatibilityGrade.D, 0, "不可用", "需要同版本联机客户端作为素材底包"),
            (false, false, _) => (CompatibilityGrade.D, 22, "缺高清包", "本地客户端缺少 content.hq，无法靠小体积包补全"),
            (false, true, VersionRelationKind.ExactSameVersion) => (CompatibilityGrade.S, 95, "完美兼容", "与联机版同小版本，硬链接最多、体积最小 (~5 GB)"),
            (false, true, VersionRelationKind.SameMajorClosePatch) => (CompatibilityGrade.A, 84, "大概率可用", "热修差较小，但若热修修改了音效/地图/索引头可能缺失少量文件"),
            (false, true, VersionRelationKind.SameMajorMidPatch) => (CompatibilityGrade.B, 68, "热修脆弱", "同大版本中跨度热修中 sound/levels/patch 极易失效，建议实测或换高兼容包"),
            (false, true, VersionRelationKind.SameMajorFarPatch) => (CompatibilityGrade.C, 48, "高失效风险", "长跨度热修下多类非建模文件几乎必然与打包时基准不一致"),
            (false, true, VersionRelationKind.CrossMajorAdjacent) => (CompatibilityGrade.D, 18, "不兼容", "跨大版本下引擎/地图/音效及 ~94% 的 .grp 建模均失效"),
            (false, true, VersionRelationKind.CrossMajorFar) => (CompatibilityGrade.D, 8, "完全不兼容", "跨多个大版本，绝大多数资源均无法匹配"),
            _ => (CompatibilityGrade.B, 72, "待实测", "建议执行逐文件精准评估确认覆盖率")
        };

        var (cGrade, cScore, cFeas, cNote) = (!hasClient, hasHq, rel) switch
        {
            (true, _, _) => (CompatibilityGrade.D, 0, "不可用", "仍需联机版提供 3D 建模与贴图 (.grp/.dxp.bin)"),
            (false, false, _) => (CompatibilityGrade.D, 26, "缺高清包", "本地客户端缺少 content.hq (~45 GB 高清贴图)，无法合成"),
            (false, true, VersionRelationKind.ExactSameVersion) => (CompatibilityGrade.S, 99, "完美兼容", "非建模文件全独立释放，彻底隔离联机版后续热修"),
            (false, true, VersionRelationKind.SameMajorClosePatch) => (CompatibilityGrade.S, 98, "极高兼容", "同大版本热修不改 content 原包，兼容率 ~99.9%+"),
            (false, true, VersionRelationKind.SameMajorMidPatch) => (CompatibilityGrade.S, 96, "极高兼容", "实测跨 30+ 小版本 .grp/.dxp.bin 兼容率 99.99%，强烈推荐"),
            (false, true, VersionRelationKind.SameMajorFarPatch) => (CompatibilityGrade.A, 89, "高度兼容", "同大版本内长期有效，仅极少数热修回写原包时可能缺极个别文件"),
            (false, true, VersionRelationKind.CrossMajorAdjacent) => (CompatibilityGrade.D, 25, "不兼容", "跨 1 个大版本时 .grp 建模 ~94% 重烘焙、贴图 ~24~59% 变动，预计缺 25~30 GB"),
            (false, true, VersionRelationKind.CrossMajorFar) => (CompatibilityGrade.D, 12, "完全不兼容", "跨多个大版本，建模与贴图均大面积失效"),
            _ => (CompatibilityGrade.A, 85, "待实测", "同大版本内推荐选择，建议执行逐文件精准评估")
        };

        string absNote = hasClient
            ? "包内收录 100% 必需文件，跨任意大版本绝对成功；若合成时切至“更小体积”还可顺带硬链接复用本地未变贴图省空间"
            : "包内收录 100% 必需文件，无需安装任何联机版客户端即可直接一键部署";

        return
        [
            new StrategyCompatibilityProjection
            {
                Mode = ReuseMode.SmallerSizeAllMatching,
                ModeName = "更小的体积 (全复用)",
                ExpectedGrade = sGrade,
                ExpectedScore = sScore,
                PackSizeHint = "最小 (~5 GB)",
                Feasibility = sFeas,
                Notes = sNote
            },
            new StrategyCompatibilityProjection
            {
                Mode = ReuseMode.BetterCompatibilityModelsOnly,
                ModeName = "更好的兼容性 (仅复用建模)",
                ExpectedGrade = cGrade,
                ExpectedScore = cScore,
                PackSizeHint = "中等 (~9.6 GB)",
                Feasibility = cFeas,
                Notes = cNote
            },
            new StrategyCompatibilityProjection
            {
                Mode = ReuseMode.AbsoluteCompatibilityStandalone,
                ModeName = "绝对兼容性 (全量独立)",
                ExpectedGrade = CompatibilityGrade.S,
                ExpectedScore = 100,
                PackSizeHint = absSizeHint,
                Feasibility = "100% 绝对兼容",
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
            report.VerdictTitle = "绝对兼容 · 100% 独立可合成";
            report.BannerSummary = $"[兼容性评价: S 级 · 100分] 绝对兼容！补丁包已完整收录 100% 必需文件 ({report.TotalRequiredFiles} 项)，支持跨任意大版本或无联机版直接合成。";
            report.Recommendations.Add("当前加载的 .wtpack 包含目标版本 100% 必需对象，不受现有游戏客户端版本（含跨大版本）限制。");
            if (report.SourceClients.Count > 0 && report.RequestedSynthReuseMode == ReuseMode.AbsoluteCompatibilityStandalone)
                report.Recommendations.Add("提示：当前合成策略为【绝对兼容性】，将全量独立解压（0 硬链接）；若希望节省同盘 SSD 空间，可将合成策略切换为【更小的体积】，自动复用本地未变贴图并由独立包补齐全部跨版本差异。");
            else if (report.SourceClients.Count > 0)
                report.Recommendations.Add("当前将优先硬链接复用本地客户端未变资产，并由绝对兼容包 100% 补齐剩余所有差异（兼得省空间与绝对成功率）。");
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
                report.VerdictTitle = report.Grade == CompatibilityGrade.S ? "实测完美兼容 · 可立即合成" : "实测可完整合成（注意热修风险）";
                report.BannerSummary =
                    $"[实测评价: {report.Grade} 级 · {score}分] {report.PrimaryClientSummary} → {report.TargetWopVersion} ({report.TargetEngineVersion}) | " +
                    $"本地复用 {report.DirectClientMatchBytePct:F1}% + 补丁包补齐 {report.PackFilledGapFiles} 项 = 100% 就绪（缺失 0 项）";
                report.Recommendations.Add($"逐文件实测通过：本地客户端直接匹配 {report.DirectClientMatchFiles} 项 ({Hashing.FormatBytes(report.DirectClientMatchBytes)}, {report.DirectClientMatchBytePct:F2}%)，补丁包精准补齐剩余 {report.PackFilledGapFiles} 项 ({Hashing.FormatBytes(report.PackFilledGapBytes)})。");
                if (report.PackReuseMode == ReuseMode.SmallerSizeAllMatching && report.VersionRelation != VersionRelationKind.ExactSameVersion)
                    report.Recommendations.Add("提醒：当前使用的是【更小体积】包，尽管本次实测通过，但若未来联机版热修修改了音效/地图/DLL，可能失效；长期分发建议改用【更好兼容性】或【绝对兼容性】包。");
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
                report.VerdictTitle = $"原生文件匹配率 {report.DirectClientMatchBytePct:F1}%（尚未载入补丁包）";
                report.BannerSummary =
                    $"[原生兼容实测: {report.Grade} 级 · {missScore}分] {report.PrimaryClientSummary} → {report.TargetWopVersion} | " +
                    $"无补丁包直接匹配 {report.DirectClientMatchBytePct:F1}%，需补齐差异 {report.MissingFiles} 项 ({Hashing.FormatBytes(report.MissingBytes)})";
                report.Recommendations.Add("尚未选择 .wtpack 补丁包，上述分数反映本地客户端与目标版本的原生文件重合度。");
                if (report.VersionRelation is VersionRelationKind.CrossMajorAdjacent or VersionRelationKind.CrossMajorFar)
                    report.Recommendations.Add("当前属于跨大版本，常规补丁包无法补齐 ~25+ GB 建模/贴图变更，请使用【绝对兼容性（全量独立）】.wtpack。");
                else
                    report.Recommendations.Add("请载入对应的在线合成 .wtpack 补丁包后再次评估，即可补齐全部差异。");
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
            report.VerdictTitle = $"无法直接合成 · 缺失 {report.MissingFiles} 项 ({Hashing.FormatBytes(report.MissingBytes)})";
            report.BannerSummary =
                $"[实测评价: {report.Grade} 级 · {missScore}分] {report.PrimaryClientSummary} → {report.TargetWopVersion} | " +
                $"可就绪 {readyPct:F1}%，仍缺失 {report.MissingFiles} 项 ({Hashing.FormatBytes(report.MissingBytes)})";

            if (!anyHasContentHq && report.Categories.Any(c => c.CategoryKey == "hq_tex" && c.MissingFiles > 50))
                report.Recommendations.Add("关键原因：本地联机端缺少 content.hq 高清贴图包，请在战雷启动器/Steam 勾选完整高清客户端，或改用【绝对兼容性】包。");

            if (report.VersionRelation is VersionRelationKind.CrossMajorAdjacent or VersionRelationKind.CrossMajorFar)
                report.Recommendations.Add("关键原因：检测到跨大版本，联机端 .grp 建模与部分 .dxp.bin 贴图已重烘焙，当前补丁包未收录这些文件。请改用【绝对兼容性（全量独立）】包或切换至对应大版本的联机客户端！");
            else if (report.PackReuseMode == ReuseMode.SmallerSizeAllMatching)
                report.Recommendations.Add("关键原因：当前【更小体积】包未内置音效/地图/DLL/索引等热修易变文件，联机版小更新已造成差异；请改用【更好兼容性】或【绝对兼容性】包。");
            else
                report.Recommendations.Add("请检查下方“缺失文件示例”，确认是否需要更换更高兼容等级的 .wtpack 或补充对应的旧版素材目录。");
            return;
        }

        // QuickEstimate mode (non-self-contained pack or no pack)
        if (report.SourceClients.Count == 0)
        {
            report.Grade = CompatibilityGrade.D;
            report.Score = 0;
            report.CanSynthesize = false;
            report.VerdictTitle = "缺少本地客户端素材目录";
            report.BannerSummary = $"[预估评价: D 级 · 0分] 未添加本地客户端，且当前{(report.HasPack ? "补丁包非绝对独立包" : "未加载补丁包")}，无法合成（请添加本地战雷目录，或改用【绝对兼容性】包）。";
            report.Recommendations.Add("请点击“自动探测”或“添加目录”指定本地战雷客户端；若无联机版客户端，请使用【绝对兼容性（全量独立）】.wtpack。");
            return;
        }

        if (report.PackKind == Core.PackKind.WopDeltaPatch)
        {
            if (report.VersionRelation == VersionRelationKind.WopDeltaMatched)
            {
                report.Grade = CompatibilityGrade.S;
                report.Score = 96;
                report.CanSynthesize = null;
                report.VerdictTitle = "差分包版本匹配 · 预计完美升级/降级";
                report.BannerSummary = $"[预估评价: S 级 · 96分] 检测到匹配的源 WOP 版本，{report.VersionRelationLabel}，可直接原地更迭或新目录共存。";
                report.Recommendations.Add("源 WOP 版本与差分包起点一致，点击“预演方案”或“精准评估”可进行逐文件校验。");
            }
            else
            {
                report.Grade = CompatibilityGrade.C;
                report.Score = 50;
                report.CanSynthesize = null;
                report.VerdictTitle = "差分包起点待确认";
                report.BannerSummary = $"[预估评价: C 级 · 50分] 当前为升降级差分包 (要求起点 {report.PackSourceWopVersion ?? "?"})，请确保素材或目标目录指向对应旧版 WOP。";
                report.Recommendations.Add($"差分包预期起点为 {report.PackSourceWopVersion ?? "未知版本"}，若版本不符请在素材列表补充对应版本或联机版兜底。");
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
        report.VerdictTitle = $"{matchingProj.Feasibility}（快速预估）";

        string packDesc = report.HasPack
            ? $"当前【{Classification.GetReuseModeShortBadge(effectivePackMode)}】包"
            : $"按【{Classification.GetReuseModeShortBadge(effectivePackMode)}】策略预估";

        report.BannerSummary =
            $"[预估评价: {report.Grade} 级 · {report.Score}分] {report.PrimaryClientSummary} → {report.TargetWopVersion} ({report.TargetEngineVersion}) | " +
            $"{report.VersionRelationLabel} | {packDesc}：{matchingProj.Feasibility}";

        if (!anyHasContentHq)
            report.Recommendations.Add("警告：未在本地客户端检测到 content.hq 高清包，使用【更小体积】或【更好兼容性】包将缺失 ~45 GB 高清贴图！请开启高清客户端或使用【绝对兼容性】包。");

        if (report.VersionRelation is VersionRelationKind.CrossMajorAdjacent or VersionRelationKind.CrossMajorFar)
        {
            report.Recommendations.Add("跨大版本警告：Dagor 引擎在每个大版本均会重烘焙 ~94% 的 .grp 建模与 24%~59% 的贴图，【更小体积】与【更好兼容性】包将大面积缺文件！");
            report.Recommendations.Add("解决方案：请制作或下载【绝对兼容性（全量独立）】.wtpack（支持分卷），或使用与目标引擎同大版本的联机端。");
        }
        else if (report.VersionRelation is VersionRelationKind.SameMajorMidPatch or VersionRelationKind.SameMajorFarPatch)
        {
            if (effectivePackMode == ReuseMode.SmallerSizeAllMatching)
                report.Recommendations.Add("当前为同大版本热修跨度，【更小体积】包容易因音效/地图/DLL 热修而缺少文件，强烈建议点击“精准实测”或改用【更好兼容性】包。");
            else
                report.Recommendations.Add("当前为同大版本热修跨度，【更好兼容性】包已独立内置音效/地图/UI/DLL/索引头，预计兼容率 ~99.9%+，可点击“精准实测”做逐文件验证。");
        }
        else if (report.VersionRelation == VersionRelationKind.ExactSameVersion)
        {
            report.Recommendations.Add("本地客户端与目标引擎版本完全一致，三种模式均可顺利合成。");
        }
        else
        {
            report.Recommendations.Add("点击“逐文件精准实测”或“预演方案”可获取 100% 准确的逐文件兼容报告。");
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
        if (clients.Count == 0) return "未配置本地客户端";
        var parts = clients.Select(c =>
        {
            string kind = c.IsWopRoot ? "WOP" : "联机版";
            string ver = !string.IsNullOrEmpty(c.DetectedWopVersion)
                ? $"{c.DetectedWopVersion} ({c.DetectedEngineVersion ?? "?"})"
                : (c.DetectedEngineVersion ?? "未知版本");
            string hq = c.HasContentHq ? "含HQ" : "无HQ";
            return $"{ver} [{kind},{hq}]";
        });
        return string.Join(" + ", parts);
    }
}
