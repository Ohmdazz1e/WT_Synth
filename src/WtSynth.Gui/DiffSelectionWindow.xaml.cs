using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WtSynth.Core;

namespace WtSynth.Gui;

public sealed class DiffCategoryOption
{
    public DiffFileCategory? Category { get; init; }
    public string Label { get; init; } = "";
}

public sealed class DiffRowItem : INotifyPropertyChanged
{
    private readonly DiffScanContext _context;
    private bool _keep;

    public DiffRowItem(DiffFileEntry entry, DiffScanContext context)
    {
        Entry = entry;
        _context = context;
        _keep = entry.Keep;
    }

    public DiffFileEntry Entry { get; }
    public string RelPath => Entry.RelPath;
    public DiffFileCategory Category => Entry.Category;
    public FileRole Role => Entry.Role;
    public string RoleText => Entry.Role.ToString();
    public long Size => Entry.Size;
    public string SizeText => Hashing.FormatBytes(Entry.Size);
    public string Notes => Entry.Notes;

    public bool Keep
    {
        get => _keep;
        set
        {
            if (_keep == value) return;
            _keep = value;
            Entry.Keep = value;
            OnPropertyChanged(nameof(Keep));
            OnPropertyChanged(nameof(ActionPreview));
            OnPropertyChanged(nameof(ActionBrush));
        }
    }

    public string CategoryLabel => Category switch
    {
        DiffFileCategory.WopOnly => "WOP 独有",
        DiffFileCategory.ContentDiff => "与联机版差异",
        DiffFileCategory.CompatForced => "兼容模式打入",
        DiffFileCategory.Added => "目标版新增",
        DiffFileCategory.Modified => _context == DiffScanContext.WopUpgradeMigration ? "本地差异(待更新)" : "内容变更",
        DiffFileCategory.Deleted => "旧版废弃(待删)",
        DiffFileCategory.LocalExtra => "本地多余文件",
        DiffFileCategory.OptionalDlc => "可选步兵包",
        _ => Category.ToString()
    };

    public Brush CategoryBrush => Category switch
    {
        DiffFileCategory.WopOnly => BrushBlue,
        DiffFileCategory.Added => BrushGreen,
        DiffFileCategory.ContentDiff or DiffFileCategory.Modified => BrushAmber,
        DiffFileCategory.Deleted => BrushRed,
        DiffFileCategory.LocalExtra => BrushPurple,
        DiffFileCategory.CompatForced => BrushTeal,
        DiffFileCategory.OptionalDlc => BrushSlate,
        _ => BrushSlate
    };

    public string ActionPreview => _context switch
    {
        DiffScanContext.OnlinePackCreation => Keep ? "保留 · 打入合成包" : "不保留 · 从包中排除",
        DiffScanContext.DeltaPackCreation => Category switch
        {
            DiffFileCategory.Deleted => Keep ? "保留 · 不加入删除清单" : "不保留 · 升级时删除",
            DiffFileCategory.Modified => Keep ? "保留更新 · 打入差分包" : "不保留 · 维持旧版不变",
            _ => Keep ? "保留 · 打入差分包" : "不保留 · 从包中排除"
        },
        DiffScanContext.WopUpgradeMigration => Category switch
        {
            DiffFileCategory.Deleted => Keep ? "保留旧文件（不删除）" : "按升级包清理删除",
            DiffFileCategory.LocalExtra => Keep ? "保留本地文件" : "清理删除该多余文件",
            DiffFileCategory.Modified => Keep ? "保留本地（不覆写）" : "覆写更新为目标版",
            DiffFileCategory.OptionalDlc => Keep ? "写入此可选步兵文件" : "跳过可选步兵文件",
            _ => Keep ? "写入目标新增文件" : "跳过不写入"
        },
        _ => Keep ? "保留" : "不保留"
    };

    public Brush ActionBrush => _context switch
    {
        DiffScanContext.WopUpgradeMigration => Category switch
        {
            DiffFileCategory.Deleted => Keep ? BrushGreen : BrushRed,
            DiffFileCategory.LocalExtra => Keep ? BrushGreen : BrushRed,
            DiffFileCategory.Modified => Keep ? BrushPurple : BrushBlue,
            _ => Keep ? BrushGreen : BrushMuted
        },
        DiffScanContext.DeltaPackCreation when Category == DiffFileCategory.Deleted => Keep ? BrushGreen : BrushRed,
        _ => Keep ? BrushGreen : BrushRed
    };

    private static readonly SolidColorBrush BrushBlue = Freeze(Color.FromRgb(37, 99, 235));
    private static readonly SolidColorBrush BrushGreen = Freeze(Color.FromRgb(22, 163, 74));
    private static readonly SolidColorBrush BrushAmber = Freeze(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush BrushRed = Freeze(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush BrushPurple = Freeze(Color.FromRgb(124, 58, 237));
    private static readonly SolidColorBrush BrushTeal = Freeze(Color.FromRgb(13, 148, 136));
    private static readonly SolidColorBrush BrushSlate = Freeze(Color.FromRgb(71, 85, 105));
    private static readonly SolidColorBrush BrushMuted = Freeze(Color.FromRgb(148, 163, 184));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class DiffSelectionWindow : Window
{
    private readonly DiffScanResult _scanResult;
    private readonly List<DiffRowItem> _allRows;
    private List<DiffRowItem> _filteredRows = new();
    private bool _initializing = true;

    public DiffSelectionWindow(DiffScanResult scanResult, string? initialWildcardPattern = null)
    {
        InitializeComponent();
        _scanResult = scanResult;
        _allRows = scanResult.Items.Select(i => new DiffRowItem(i, scanResult.Context)).ToList();

        string title = scanResult.Context switch
        {
            DiffScanContext.OnlinePackCreation => "差异文件搜索与复选窗口 — 制作在线合成包",
            DiffScanContext.DeltaPackCreation => "差异文件搜索与复选窗口 — 制作 WOP 升级 / 降级包",
            DiffScanContext.WopUpgradeMigration => "差异文件搜索与复选窗口 — WOP 版本更迭 / 升级",
            _ => "差异文件搜索与复选窗口"
        };
        Title = title;
        DialogTitleText.Text = title;
        DialogSubtitleText.Text = scanResult.HeaderSummary;
        TotalDiffBadge.Text = $"差异文件: {_allRows.Count} 项 ({Hashing.FormatBytes(_allRows.Sum(r => r.Size))})";

        WildcardLabelText.Text = scanResult.Context == DiffScanContext.WopUpgradeMigration
            ? "通配符强制保留规则："
            : "通配符排除规则：";
        WildcardRuleBox.Text = initialWildcardPattern ?? "";

        PopulateCategoryFilter();
        _initializing = false;
        ApplyFilter();
    }

    public IReadOnlyList<DiffFileEntry> ResultEntries => _allRows.Select(r => r.Entry).ToList();
    public string ResultWildcardPattern => WildcardRuleBox.Text.Trim();
    public bool ShouldSyncWildcardBack => SyncWildcardBackCheck.IsChecked == true;

    private void PopulateCategoryFilter()
    {
        var opts = new List<DiffCategoryOption>
        {
            new() { Category = null, Label = $"全部差异类型 ({_allRows.Count})" }
        };
        foreach (var grp in _allRows.GroupBy(r => r.Category).OrderBy(g => g.Key))
        {
            string name = grp.First().CategoryLabel;
            opts.Add(new DiffCategoryOption { Category = grp.Key, Label = $"{name} ({grp.Count()})" });
        }
        CategoryFilterCombo.ItemsSource = opts;
        CategoryFilterCombo.SelectedIndex = 0;
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initializing) ApplyFilter();
    }

    private void OnFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initializing) ApplyFilter();
    }

    private void ApplyFilter()
    {
        string rawQuery = SearchBox?.Text?.Trim() ?? "";
        var selectedCat = (CategoryFilterCombo?.SelectedItem as DiffCategoryOption)?.Category;
        string roleTag = (RoleFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";
        string keepTag = (KeepFilterCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";

        // Split OR clauses by ';' or ',' ; within each clause, space-separated tokens are ANDed
        string[] orClauses = string.IsNullOrWhiteSpace(rawQuery)
            ? []
            : rawQuery.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        IEnumerable<DiffRowItem> query = _allRows;

        if (selectedCat.HasValue)
            query = query.Where(r => r.Category == selectedCat.Value);

        if (roleTag != "All" && Enum.TryParse<FileRole>(roleTag, out var parsedRole))
            query = query.Where(r => r.Role == parsedRole);

        if (keepTag == "Kept")
            query = query.Where(r => r.Keep);
        else if (keepTag == "Unkept")
            query = query.Where(r => !r.Keep);

        if (orClauses.Length > 0)
        {
            query = query.Where(r => MatchesSearch(r.RelPath, r.Notes, orClauses));
        }

        _filteredRows = query.ToList();
        DiffGrid.ItemsSource = _filteredRows;
        UpdateStatsFooter();
    }

    private static bool MatchesSearch(string relPath, string notes, string[] orClauses)
    {
        string fileName = System.IO.Path.GetFileName(relPath);
        foreach (string clause in orClauses)
        {
            string[] tokens = clause.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0) continue;

            bool allMatch = true;
            foreach (string tok in tokens)
            {
                if (tok.Contains('*') || tok.Contains('?'))
                {
                    string regex = "^" + Regex.Escape(tok).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                    bool matched = Regex.IsMatch(relPath, regex, RegexOptions.IgnoreCase)
                        || (!tok.Contains('/') && Regex.IsMatch(fileName, regex, RegexOptions.IgnoreCase));
                    if (!matched) { allMatch = false; break; }
                }
                else
                {
                    if (!relPath.Contains(tok, StringComparison.OrdinalIgnoreCase)
                        && !notes.Contains(tok, StringComparison.OrdinalIgnoreCase))
                    {
                        allMatch = false;
                        break;
                    }
                }
            }
            if (allMatch) return true;
        }
        return false;
    }

    private void UpdateStatsFooter()
    {
        int keptCount = 0;
        long keptBytes = 0;
        int unkeptCount = 0;
        long unkeptBytes = 0;

        foreach (var r in _allRows)
        {
            if (r.Keep) { keptCount++; keptBytes += r.Size; }
            else { unkeptCount++; unkeptBytes += r.Size; }
        }

        StatsFooterText.Text =
            $"总差异: {_allRows.Count} 项 | 当前显示: {_filteredRows.Count} 项 | " +
            $"已选保留: {keptCount} 项 ({Hashing.FormatBytes(keptBytes)}) | " +
            $"不保留/排除/更新: {unkeptCount} 项 ({Hashing.FormatBytes(unkeptBytes)})";
    }

    private void OnRowCheckChanged(object sender, RoutedEventArgs e)
    {
        UpdateStatsFooter();
    }

    private void OnDiffGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && DiffGrid.SelectedItems.Count > 0)
        {
            var selected = DiffGrid.SelectedItems.OfType<DiffRowItem>().ToList();
            if (selected.Count > 0)
            {
                bool targetState = !selected[0].Keep;
                foreach (var item in selected)
                    item.Keep = targetState;
                UpdateStatsFooter();
                e.Handled = true;
            }
        }
    }

    private void OnKeepFilteredClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredRows)
            item.Keep = true;
        UpdateStatsFooter();
    }

    private void OnUnkeepFilteredClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredRows)
            item.Keep = false;
        UpdateStatsFooter();
    }

    private void OnHeaderSelectAllClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb)
        {
            bool target = cb.IsChecked == true;
            foreach (var item in _filteredRows)
                item.Keep = target;
            UpdateStatsFooter();
        }
    }

    private void OnKeepSelectedRowsClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in DiffGrid.SelectedItems.OfType<DiffRowItem>())
            item.Keep = true;
        UpdateStatsFooter();
    }

    private void OnUnkeepSelectedRowsClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in DiffGrid.SelectedItems.OfType<DiffRowItem>())
            item.Keep = false;
        UpdateStatsFooter();
    }

    private void OnWildcardKeepClick(object sender, RoutedEventArgs e) => ApplyWildcardToRows(keepValue: true);
    private void OnWildcardUnkeepClick(object sender, RoutedEventArgs e) => ApplyWildcardToRows(keepValue: false);

    private void ApplyWildcardToRows(bool keepValue)
    {
        var patterns = DiffFileManager.ParsePatterns(WildcardRuleBox.Text);
        if (patterns.Count == 0)
        {
            MessageBox.Show("请先在通配符规则输入框中填写规则（例如 *.log;CONTINUE.md;backend/custom_*）。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int matched = 0;
        foreach (var item in _allRows)
        {
            if (DiffFileManager.MatchesAnyPattern(item.RelPath, patterns))
            {
                item.Keep = keepValue;
                matched++;
            }
        }
        UpdateStatsFooter();
        MessageBox.Show($"通配符规则共匹配 {matched} 个差异文件，已全部设为【{(keepValue ? "保留" : "不保留")}】。", "通配符批量应用", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnInvertFilteredClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _filteredRows)
            item.Keep = !item.Keep;
        UpdateStatsFooter();
    }

    private void OnResetDefaultClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _allRows)
            item.Keep = item.Entry.DefaultKeep;
        UpdateStatsFooter();
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        _initializing = true;
        SearchBox.Text = "";
        CategoryFilterCombo.SelectedIndex = 0;
        RoleFilterCombo.SelectedIndex = 0;
        KeepFilterCombo.SelectedIndex = 0;
        _initializing = false;
        ApplyFilter();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
