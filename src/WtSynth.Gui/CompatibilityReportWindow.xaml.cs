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
        GradeScoreText.Text = L.F("gui.compat_win.score_fmt", r.Score);
        GradeBadgeBorder.Background = GetGradeBrush(r.Grade);

        VerdictTitleText.Text = r.VerdictTitle;
        EvalModeText.Text = exact ? L.T("core.compat.mode.exact") : L.T("core.compat.mode.quick");
        EvalModePill.Background = exact
            ? new SolidColorBrush(Color.FromRgb(15, 118, 110))
            : new SolidColorBrush(Color.FromRgb(71, 85, 105));

        VersionTransitionText.Text = L.F("gui.compat_win.transition_fmt", r.PrimaryClientSummary, r.TargetWopVersion, r.TargetEngineVersion);
        if (r.HasPack)
        {
            string modeLabel = r.PackKind == PackKind.WopDeltaPatch
                ? L.F("core.compat.report.pack_delta", r.PackSourceWopVersion ?? "?", r.TargetWopVersion)
                : Classification.GetReuseModeDisplayName(r.PackReuseMode ?? ReuseMode.SmallerSizeAllMatching);
            PackInfoText.Text = L.F("gui.compat_win.pack_loaded_fmt", modeLabel, r.PackObjectCount, Hashing.FormatBytes(r.PackFileSize));
        }
        else
        {
            PackInfoText.Text = L.T("gui.compat_win.pack_none");
        }

        // KPI 1: Client match
        if (exact)
        {
            KpiClientLabel.Text = L.T("gui.compat_win.kpi.client_exact");
            KpiClientValue.Text = $"{r.DirectClientMatchBytePct:F1}%";
            KpiClientSub.Text = L.F("gui.compat_win.kpi.items_bytes", r.DirectClientMatchFiles, r.TotalRequiredFiles, Hashing.FormatBytes(r.DirectClientMatchBytes));
        }
        else
        {
            long estMatched = r.Categories.Sum(c => c.ClientMatchedBytes);
            double estPct = r.TotalRequiredBytes > 0 ? 100.0 * estMatched / r.TotalRequiredBytes : 0;
            KpiClientLabel.Text = L.T("gui.compat_win.kpi.client_est");
            KpiClientValue.Text = $"~{estPct:F1}%";
            KpiClientSub.Text = L.T("gui.compat_win.kpi.click_exact_hint");
        }

        // KPI 2: Pack coverage
        KpiPackValue.Text = r.HasPack ? $"{r.PackTotalCoverBytePct:F1}%" : L.T("gui.compat_win.kpi.not_loaded");
        KpiPackSub.Text = r.HasPack
            ? L.F("gui.compat_win.kpi.items_bytes", r.PackTotalCoverFiles, r.TotalRequiredFiles, Hashing.FormatBytes(r.PackTotalCoverBytes))
            : L.T("gui.compat_win.kpi.load_pack_hint");

        // KPI 3: Final readiness
        if (exact)
        {
            KpiReadyLabel.Text = L.T("gui.compat_win.kpi.ready_exact");
            KpiReadyValue.Text = r.MissingFiles == 0 ? L.T("gui.compat_win.kpi.ready_100") : $"{r.FinalReadyBytePct:F1}%";
            KpiReadyValue.Foreground = r.MissingFiles == 0
                ? new SolidColorBrush(Color.FromRgb(5, 150, 105))
                : new SolidColorBrush(Color.FromRgb(220, 38, 38));
            KpiReadySub.Text = r.MissingFiles == 0
                ? L.F("gui.compat_win.kpi.ready_exact_ok_sub", r.PackFilledGapFiles)
                : L.F("gui.compat_win.kpi.ready_exact_miss_sub", r.MissingFiles, Hashing.FormatBytes(r.MissingBytes));
        }
        else if (r.PackIsSelfContained)
        {
            KpiReadyLabel.Text = L.T("gui.compat_win.kpi.ready");
            KpiReadyValue.Text = L.T("gui.compat_win.kpi.ready_standalone");
            KpiReadyValue.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
            KpiReadySub.Text = L.T("gui.compat_win.kpi.ready_standalone_sub");
        }
        else
        {
            KpiReadyLabel.Text = L.T("gui.compat_win.kpi.est_feasibility");
            KpiReadyValue.Text = L.F("gui.compat_win.kpi.grade_score_fmt", r.Grade, r.Score);
            KpiReadyValue.Foreground = GetGradeBrush(r.Grade);
            KpiReadySub.Text = L.T("gui.compat_win.kpi.click_verify_hint");
        }

        // KPI 4: Version relation
        KpiRelationValue.Text = r.VersionRelation switch
        {
            VersionRelationKind.ExactSameVersion => L.T("gui.compat_win.rel.exact"),
            VersionRelationKind.SameMajorClosePatch => L.T("gui.compat_win.rel.close"),
            VersionRelationKind.SameMajorMidPatch => L.T("gui.compat_win.rel.mid"),
            VersionRelationKind.SameMajorFarPatch => L.T("gui.compat_win.rel.far"),
            VersionRelationKind.CrossMajorAdjacent => L.T("gui.compat_win.rel.cross_one"),
            VersionRelationKind.CrossMajorFar => L.T("gui.compat_win.rel.cross_many"),
            VersionRelationKind.WopDeltaMatched => L.T("gui.compat_win.rel.delta_ok"),
            VersionRelationKind.WopDeltaMismatch => L.T("gui.compat_win.rel.delta_mismatch"),
            VersionRelationKind.NoLocalClient => L.T("gui.compat_win.rel.no_client"),
            _ => L.T("gui.compat_win.rel.unknown")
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
                ? (c.MissingFiles == 0 ? L.T("gui.compat_win.missing.est_zero") : L.F("gui.compat_win.missing.est_n", c.MissingFiles))
                : (c.MissingFiles == 0 ? "0" : $"{c.MissingFiles} ({Hashing.FormatBytes(c.MissingBytes)})"),
            StatusLabel = c.StatusLabel,
            VolatilityNote = c.VolatilityNote
        }).ToList();

        // Strategy Projections DataGrid
        StrategyGrid.ItemsSource = r.StrategyProjections.Select(s => new StrategyRowView
        {
            ModeName = s.ModeName,
            GradeScoreText = L.F("gui.compat_win.strategy.grade_fmt", s.ExpectedGrade, s.ExpectedScore),
            Feasibility = s.Feasibility,
            PackSizeHint = s.PackSizeHint,
            Notes = s.Notes
        }).ToList();

        // Recommendations & Missing Samples
        RecommendationsText.Text = r.Recommendations.Count > 0
            ? string.Join(Environment.NewLine, r.Recommendations.Select((x, i) => $"{i + 1}. {x}"))
            : L.T("gui.compat_win.no_warnings");

        if (r.TopMissingSamples.Count > 0)
        {
            MissingHeaderText.Text = L.F("gui.compat_win.missing_header_fmt", r.MissingFiles, Hashing.FormatBytes(r.MissingBytes));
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
                ? L.T("gui.compat_win.missing_header_zero")
                : L.T("gui.compat_win.missing_header_quick");
            MissingGrid.ItemsSource = Array.Empty<MissingRowView>();
        }

        RunExactBtn.IsEnabled = _exactEvaluator != null;
        RunExactBtn.Content = exact ? L.T("gui.compat_win.btn.rerun_exact") : L.T("gui.compat_win.btn.run_exact");
    }

    private async void OnRunExactClick(object sender, RoutedEventArgs e)
    {
        if (_exactEvaluator == null) return;
        if (_isRunningExact)
        {
            _cancelExactEvaluation?.Invoke();
            RunExactBtn.IsEnabled = false;
            RunExactBtn.Content = L.T("gui.compat_win.btn.cancelling");
            return;
        }

        _isRunningExact = true;
        RunExactBtn.IsEnabled = _cancelExactEvaluation != null;
        RunExactBtn.Content = _cancelExactEvaluation == null ? L.T("gui.compat_win.btn.scanning") : L.T("gui.compat_win.btn.cancel_scan");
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
            MessageBox.Show(L.F("gui.compat_win.err.exact_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isRunningExact = false;
            RunExactBtn.IsEnabled = _exactEvaluator != null;
            RunExactBtn.Content = _report.EvaluationMode == CompatibilityEvaluationMode.ExactFileScan
                ? L.T("gui.compat_win.btn.rerun_exact")
                : L.T("gui.compat_win.btn.run_exact");
        }
    }

    private void OnCopyReportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_report.FormatTextReport());
            CopyReportBtn.Content = L.T("gui.compat_win.copied");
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
