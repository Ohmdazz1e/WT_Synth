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
    public string RoleText => Entry.Role == FileRole.OptionalDlc && !string.IsNullOrWhiteSpace(Entry.OptionalGroup)
        ? $"{Entry.Role} ({Entry.OptionalGroup})"
        : Entry.Role.ToString();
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
        DiffFileCategory.WopOnly => L.T("gui.diff_win.cat.wop_only"),
        DiffFileCategory.ContentDiff => L.T("gui.diff_win.cat.content_diff"),
        DiffFileCategory.CompatForced => L.T("gui.diff_win.cat.compat_forced"),
        DiffFileCategory.Added => L.T("gui.diff_win.cat.added"),
        DiffFileCategory.Modified => _context == DiffScanContext.WopUpgradeMigration
            ? L.T("gui.diff_win.cat.modified_mig")
            : L.T("gui.diff_win.cat.modified"),
        DiffFileCategory.Deleted => L.T("gui.diff_win.cat.deleted"),
        DiffFileCategory.LocalExtra => L.T("gui.diff_win.cat.local_extra"),
        DiffFileCategory.OptionalDlc => L.T("gui.diff_win.cat.optional_dlc"),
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
        DiffScanContext.OnlinePackCreation => Keep ? L.T("gui.diff_win.act.online_keep") : L.T("gui.diff_win.act.online_unkeep"),
        DiffScanContext.DeltaPackCreation => Category switch
        {
            DiffFileCategory.Deleted => Keep ? L.T("gui.diff_win.act.delta_del_keep") : L.T("gui.diff_win.act.delta_del_unkeep"),
            DiffFileCategory.Modified => Keep ? L.T("gui.diff_win.act.delta_mod_keep") : L.T("gui.diff_win.act.delta_mod_unkeep"),
            _ => Keep ? L.T("gui.diff_win.act.delta_keep") : L.T("gui.diff_win.act.delta_unkeep")
        },
        DiffScanContext.WopUpgradeMigration => Category switch
        {
            DiffFileCategory.Deleted => Keep ? L.T("gui.diff_win.act.mig_del_keep") : L.T("gui.diff_win.act.mig_del_unkeep"),
            DiffFileCategory.LocalExtra => Keep ? L.T("gui.diff_win.act.mig_extra_keep") : L.T("gui.diff_win.act.mig_extra_unkeep"),
            DiffFileCategory.Modified => Keep ? L.T("gui.diff_win.act.mig_mod_keep") : L.T("gui.diff_win.act.mig_mod_unkeep"),
            DiffFileCategory.OptionalDlc => Keep ? L.T("gui.diff_win.act.mig_opt_keep") : L.T("gui.diff_win.act.mig_opt_unkeep"),
            _ => Keep ? L.T("gui.diff_win.act.mig_add_keep") : L.T("gui.diff_win.act.mig_add_unkeep")
        },
        _ => Keep ? L.T("gui.diff_win.act.keep") : L.T("gui.diff_win.act.unkeep")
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
            DiffScanContext.OnlinePackCreation => L.T("gui.diff_win.title.online"),
            DiffScanContext.DeltaPackCreation => L.T("gui.diff_win.title.delta"),
            DiffScanContext.WopUpgradeMigration => L.T("gui.diff_win.title.mig"),
            _ => L.T("gui.diff_win.title.default")
        };
        Title = title;
        DialogTitleText.Text = title;
        DialogSubtitleText.Text = scanResult.HeaderSummary;
        TotalDiffBadge.Text = L.F("gui.diff_win.total_badge_fmt", _allRows.Count, Hashing.FormatBytes(_allRows.Sum(r => r.Size)));

        WildcardLabelText.Text = scanResult.Context == DiffScanContext.WopUpgradeMigration
            ? L.T("gui.synth.adv.keep_pattern_label")
            : L.T("gui.pack.adv.exclude_pattern_label");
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
            new() { Category = null, Label = L.F("gui.diff_win.all_categories_fmt", _allRows.Count) }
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

        StatsFooterText.Text = L.F("gui.diff_win.stats_fmt",
            _allRows.Count,
            _filteredRows.Count,
            keptCount, Hashing.FormatBytes(keptBytes),
            unkeptCount, Hashing.FormatBytes(unkeptBytes));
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
            MessageBox.Show(L.T("gui.diff_win.wc.empty_tip"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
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
        MessageBox.Show(
            L.F("gui.diff_win.wc.applied", matched, keepValue ? L.T("gui.diff_win.act.keep") : L.T("gui.diff_win.act.unkeep")),
            L.T("gui.diff_win.wc.applied_title"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);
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
