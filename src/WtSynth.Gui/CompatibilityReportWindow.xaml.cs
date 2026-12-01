using System.Windows;
using System.Windows.Media;
using WtSynth.Core;

namespace WtSynth.Gui;

public partial class CompatibilityReportWindow : Window
{
    private CompatibilityReport _report;
    private readonly Func<Task<CompatibilityReport?>>? _exactEvaluator;
    private readonly Action? _cancelExactEvaluation;
    private bool _isRunningExact;

    public CompatibilityReport CurrentReport => _report;

    public CompatibilityReportWindow(
        CompatibilityReport initialReport,
        Func<Task<CompatibilityReport?>>? exactEvaluator = null,
        Action? cancelExactEvaluation = null)
    {
        InitializeComponent();
        _report = initialReport;
        _exactEvaluator = exactEvaluator;
        _cancelExactEvaluation = cancelExactEvaluation;
        RenderReport(_report);
    }

    private sealed class CategoryRowView
    {
        public string CategoryName { get; init; } = "";
        public int TotalFiles { get; init; }
        public string TotalBytesText { get; init; } = "";
        public string ClientMatchText { get; init; } = "";
        public string PackCoverText { get; init; } = "";
        public string MissingText { get; init; } = "";
        public string StatusLabel { get; init; } = "";
        public string VolatilityNote { get; init; } = "";
    }

    private sealed class StrategyRowView
    {
        public string ModeName { get; init; } = "";
        public string GradeScoreText { get; init; } = "";
        public string Feasibility { get; init; } = "";
        public string PackSizeHint { get; init; } = "";
        public string Notes { get; init; } = "";
    }

    private sealed class MissingRowView
    {
        public string CategoryName { get; init; } = "";
        public string SizeText { get; init; } = "";
        public string RelPath { get; init; } = "";
    }

    private void RenderReport(CompatibilityReport r)
    {
        bool exact = r.EvaluationMode == CompatibilityEvaluationMode.ExactFileScan;

        GradeLetterText.Text = r.Grade.ToString();
        GradeScoreText.Text = $"{r.Score} 分";
        GradeBadgeBorder.Background = GetGradeBrush(r.Grade);

        VerdictTitleText.Text = r.VerdictTitle;
        EvalModeText.Text = exact ? "逐文件精准实测" : "版本号快速预估";
        EvalModePill.Background = exact
            ? new SolidColorBrush(Color.FromRgb(15, 118, 110))
            : new SolidColorBrush(Color.FromRgb(71, 85, 105));

        VersionTransitionText.Text = $"现有客户端：{r.PrimaryClientSummary}   →   目标版本：{r.TargetWopVersion}（引擎 {r.TargetEngineVersion}）";
        PackInfoText.Text = r.HasPack
            ? $"补丁包：{(r.PackKind == PackKind.WopDeltaPatch ? $"升降级差分包 ({r.PackSourceWopVersion ?? "?"} → {r.TargetWopVersion})" : Classification.GetReuseModeDisplayName(r.PackReuseMode ?? ReuseMode.SmallerSizeAllMatching))} | {r.PackObjectCount} 对象 ({Hashing.FormatBytes(r.PackFileSize)})"
            : "当前未载入 .wtpack 补丁包（仅基于本地客户端与目标配方进行评估）";

        // KPI 1: Client match
        if (exact)
        {
            KpiClientLabel.Text = "本地客户端直接匹配 (实测)";
            KpiClientValue.Text = $"{r.DirectClientMatchBytePct:F1}%";
            KpiClientSub.Text = $"{r.DirectClientMatchFiles}/{r.TotalRequiredFiles} 项 ({Hashing.FormatBytes(r.DirectClientMatchBytes)})";
        }
        else
        {
            long estMatched = r.Categories.Sum(c => c.ClientMatchedBytes);
            double estPct = r.TotalRequiredBytes > 0 ? 100.0 * estMatched / r.TotalRequiredBytes : 0;
            KpiClientLabel.Text = "本地客户端预计匹配 (估算)";
            KpiClientValue.Text = $"~{estPct:F1}%";
            KpiClientSub.Text = "点击下方“精准实测”获取准确值";
        }

        // KPI 2: Pack coverage
        KpiPackValue.Text = r.HasPack ? $"{r.PackTotalCoverBytePct:F1}%" : "未加载";
        KpiPackSub.Text = r.HasPack
            ? $"{r.PackTotalCoverFiles}/{r.TotalRequiredFiles} 项 ({Hashing.FormatBytes(r.PackTotalCoverBytes)})"
            : "可载入 .wtpack 后查看覆盖率";

        // KPI 3: Final readiness
        if (exact)
        {
            KpiReadyLabel.Text = "最终可合成就绪率 (实测)";
            KpiReadyValue.Text = r.MissingFiles == 0 ? "100% 就绪" : $"{r.FinalReadyBytePct:F1}%";
            KpiReadyValue.Foreground = r.MissingFiles == 0
                ? new SolidColorBrush(Color.FromRgb(5, 150, 105))
                : new SolidColorBrush(Color.FromRgb(220, 38, 38));
            KpiReadySub.Text = r.MissingFiles == 0
                ? $"缺失 0 项 · 包补齐 {r.PackFilledGapFiles} 项"
                : $"缺失 {r.MissingFiles} 项 ({Hashing.FormatBytes(r.MissingBytes)})";
        }
        else if (r.PackIsSelfContained)
        {
            KpiReadyLabel.Text = "最终可合成就绪率";
            KpiReadyValue.Text = "100% 独立";
            KpiReadyValue.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
            KpiReadySub.Text = "绝对兼容包已自带全部必需文件";
        }
        else
        {
            KpiReadyLabel.Text = "综合预估可行性";
            KpiReadyValue.Text = $"{r.Grade} 级 ({r.Score}分)";
            KpiReadyValue.Foreground = GetGradeBrush(r.Grade);
            KpiReadySub.Text = "建议点击下方“精准实测”复核";
        }

        // KPI 4: Version relation
        KpiRelationValue.Text = r.VersionRelation switch
        {
            VersionRelationKind.ExactSameVersion => "完全同版本",
            VersionRelationKind.SameMajorClosePatch => "同大版本近热修",
            VersionRelationKind.SameMajorMidPatch => "同大版本中热修",
            VersionRelationKind.SameMajorFarPatch => "同大版本长热修",
            VersionRelationKind.CrossMajorAdjacent => "跨 1 个大版本",
            VersionRelationKind.CrossMajorFar => "跨多个大版本",
            VersionRelationKind.WopDeltaMatched => "WOP 差分匹配",
            VersionRelationKind.WopDeltaMismatch => "WOP 差分不匹配",
            VersionRelationKind.NoLocalClient => "无本地客户端",
            _ => "版本待识别"
        };
        KpiRelationSub.Text = r.VersionRelationLabel;

        // Category DataGrid
        CategoryGrid.ItemsSource = r.Categories.Select(c => new CategoryRowView
        {
            CategoryName = c.CategoryName,
            TotalFiles = c.TotalFiles,
            TotalBytesText = Hashing.FormatBytes(c.TotalBytes),
            ClientMatchText = c.IsEstimated ? $"~{c.ClientMatchBytePct:F1}%" : $"{c.ClientMatchBytePct:F1}%",
            PackCoverText = $"{c.PackAvailableBytePct:F1}%",
            MissingText = c.IsEstimated
                ? (c.MissingFiles == 0 ? "预计 0" : $"约 {c.MissingFiles} 项")
                : (c.MissingFiles == 0 ? "0" : $"{c.MissingFiles} ({Hashing.FormatBytes(c.MissingBytes)})"),
            StatusLabel = c.StatusLabel,
            VolatilityNote = c.VolatilityNote
        }).ToList();

        // Strategy Projections DataGrid
        StrategyGrid.ItemsSource = r.StrategyProjections.Select(s => new StrategyRowView
        {
            ModeName = s.ModeName,
            GradeScoreText = $"{s.ExpectedGrade} 级 · {s.ExpectedScore}分",
            Feasibility = s.Feasibility,
            PackSizeHint = s.PackSizeHint,
            Notes = s.Notes
        }).ToList();

        // Recommendations & Missing Samples
        RecommendationsText.Text = r.Recommendations.Count > 0
            ? string.Join(Environment.NewLine, r.Recommendations.Select((x, i) => $"{i + 1}. {x}"))
            : "暂无额外警告。";

        if (r.TopMissingSamples.Count > 0)
        {
            MissingHeaderText.Text = $"体积最大的缺失文件示例（共缺失 {r.MissingFiles} 个，总计 {Hashing.FormatBytes(r.MissingBytes)}）";
            MissingGrid.ItemsSource = r.TopMissingSamples.Select(m => new MissingRowView
            {
                CategoryName = m.CategoryName,
                SizeText = Hashing.FormatBytes(m.Size),
                RelPath = m.RelPath
            }).ToList();
        }
        else
        {
            MissingHeaderText.Text = exact
                ? "缺失文件：0 个（所有必备文件均已满足！）"
                : "当前为快速预估模式；点击左下角“执行逐文件精准实测扫描”可列出具体缺失文件。";
            MissingGrid.ItemsSource = Array.Empty<MissingRowView>();
        }

        RunExactBtn.IsEnabled = _exactEvaluator != null;
        RunExactBtn.Content = exact ? "重新执行精准实测扫描" : "执行逐文件精准实测扫描";
    }

    private async void OnRunExactClick(object sender, RoutedEventArgs e)
    {
        if (_exactEvaluator == null) return;
        if (_isRunningExact)
        {
            _cancelExactEvaluation?.Invoke();
            RunExactBtn.IsEnabled = false;
            RunExactBtn.Content = "正在取消…";
            return;
        }

        _isRunningExact = true;
        RunExactBtn.IsEnabled = _cancelExactEvaluation != null;
        RunExactBtn.Content = _cancelExactEvaluation == null ? "正在实测…" : "取消实测";
        try
        {
            var exactReport = await _exactEvaluator();
            if (exactReport != null)
            {
                _report = exactReport;
                RenderReport(_report);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"逐文件实测失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isRunningExact = false;
            RunExactBtn.IsEnabled = _exactEvaluator != null;
            RunExactBtn.Content = _report.EvaluationMode == CompatibilityEvaluationMode.ExactFileScan
                ? "重新执行精准实测扫描"
                : "执行逐文件精准实测扫描";
        }
    }

    private void OnCopyReportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_report.FormatTextReport());
            CopyReportBtn.Content = "已复制到剪贴板 ✓";
        }
        catch { }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    public static SolidColorBrush GetGradeBrush(CompatibilityGrade grade) => grade switch
    {
        CompatibilityGrade.S => new SolidColorBrush(Color.FromRgb(5, 150, 105)),    // Emerald
        CompatibilityGrade.A => new SolidColorBrush(Color.FromRgb(2, 132, 199)),    // Sky
        CompatibilityGrade.B => new SolidColorBrush(Color.FromRgb(217, 119, 6)),    // Amber
        CompatibilityGrade.C => new SolidColorBrush(Color.FromRgb(234, 88, 12)),    // Orange
        _ => new SolidColorBrush(Color.FromRgb(220, 38, 38))                        // Red
    };
}
