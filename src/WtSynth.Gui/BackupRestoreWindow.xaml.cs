using System.Windows;
using System.Windows.Controls;
using WtSynth.Core;

namespace WtSynth.Gui;

public partial class BackupRestoreWindow : Window
{
    private readonly BackupScopeChoice[] _choices;
    private bool _narrowedToAccounts;

    public BackupRestoreOptions Options { get; private set; } = new();

    public BackupRestoreWindow(BackupInfo backup)
    {
        InitializeComponent();
        var manifest = backup.Manifest;
        _choices = BackupCenterView.MakeChoices(manifest.IncludedScopes, manifest.IncludedScopes);
        Scopes.ItemsSource = _choices;
        string[] accounts = manifest.Accounts ?? manifest.Files.Select(file => file.Path.Split('/'))
            .Where(parts => parts.Length > 2 && parts[0].Equals("Save", StringComparison.OrdinalIgnoreCase))
            .Select(parts => parts[1]).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Accounts.ItemsSource = accounts;
        AccountLabel.Visibility = Accounts.Visibility = accounts.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AccountsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_choices == null || Accounts.SelectedItems.Count == 0 || _narrowedToAccounts) return;
        _narrowedToAccounts = true;
        foreach (var choice in _choices) choice.Selected = choice.Scope == BackupScope.Saves;
        Scopes.ItemsSource = null;
        Scopes.ItemsSource = _choices;
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        var scopes = _choices.Where(choice => choice.Selected).Aggregate(BackupScope.None, (mask, item) => mask | item.Scope);
        if (scopes == BackupScope.None)
        {
            MessageBox.Show(this, L.T("gui.restore_win.err.select_scope"), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var accounts = Accounts.SelectedItems.Cast<string>().ToArray();
        Options = new BackupRestoreOptions(scopes, accounts.Length > 0 ? accounts : null,
            CleanScope.IsChecked == true, SafetyBackup.IsChecked == true);
        DialogResult = true;
    }
}
