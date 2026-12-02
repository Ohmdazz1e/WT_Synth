using System.ComponentModel;
using System.Windows;
using WtSynth.Core;

namespace WtSynth.Gui;

public sealed class SaveAccountRow : INotifyPropertyChanged
{
    private bool _isSelected;
    public required SaveAccountInfo Info { get; init; }
    public string AccountName => Info.AccountName;
    public int FileCount => Info.FileCount;
    public long TotalBytes => Info.TotalBytes;
    public string SizeText => Hashing.FormatBytes(Info.TotalBytes);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class SaveAccountSelectionWindow : Window
{
    private readonly List<SaveAccountRow> _rows;

    public SaveAccountSelectionWindow(string sourcePath, IReadOnlyList<SaveAccountInfo> accounts, HashSet<string>? preselected = null)
    {
        InitializeComponent();
        SaveSourceHintText.Text = L.F("gui.save_acct.source_fmt", sourcePath);
        bool selectAll = preselected == null || preselected.Count == 0;
        _rows = accounts.Select(a => new SaveAccountRow
        {
            Info = a,
            IsSelected = selectAll || preselected!.Contains(a.AccountName)
        }).ToList();

        AccountsGrid.ItemsSource = _rows;
        UpdateSummary();
    }

    /// <summary>Returns null when all accounts are selected (meaning inherit all), or the chosen subset.</summary>
    public HashSet<string>? SelectedAccounts
    {
        get
        {
            var chosen = _rows.Where(r => r.IsSelected).Select(r => r.AccountName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return chosen.Count == _rows.Count ? null : chosen;
        }
    }

    public int SelectedCount => _rows.Count(r => r.IsSelected);

    private void UpdateSummary()
    {
        var chosen = _rows.Where(r => r.IsSelected).ToList();
        SummaryText.Text = L.F("gui.save_acct.summary_fmt", chosen.Count, _rows.Count, Hashing.FormatBytes(chosen.Sum(x => x.TotalBytes)));
    }

    private void OnCheckChanged(object sender, RoutedEventArgs e) => UpdateSummary();

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.IsSelected = true;
        UpdateSummary();
    }

    private void OnUnselectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.IsSelected = false;
        UpdateSummary();
    }

    private void OnInvertClick(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.IsSelected = !r.IsSelected;
        UpdateSummary();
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
