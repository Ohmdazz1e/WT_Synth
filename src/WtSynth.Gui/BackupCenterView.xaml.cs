using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WtSynth.Core;
using WtSynth.Gui.Localization;

namespace WtSynth.Gui;

public sealed class BackupScopeChoice(BackupScope scope, string label, bool selected)
{
    public BackupScope Scope { get; } = scope;
    public string Label { get; set; } = label;
    public bool Selected { get; set; } = selected;
    public int? ScannedFiles { get; set; }
    public long? ScannedBytes { get; set; }
}

public partial class BackupCenterView : UserControl
{
    private readonly Dictionary<string, BackupInfo> _external = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _accounts;
    private string? _activeRoot;
    private BackupInfo[] _lastLocalBackups = [];
    private RestorePointInfo[] _lastPoints = [];

    public IReadOnlyList<BackupScopeChoice> ScopeChoices { get; private set; } = MakeChoices(BackupScope.All, BackupScope.Default);
    internal Func<string, Func<CancellationToken, IProgress<ProgressUpdate>, Task>, Task>? RunOperation { get; set; }
    internal Action<string>? InstanceChanged { get; set; }

    public BackupCenterView()
    {
        InitializeComponent();
        ScopeList.ItemsSource = ScopeChoices;
        LocalizationManager.Instance.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) => LocalizationManager.Instance.LanguageChanged -= OnLanguageChanged;
        Loaded += (_, _) =>
        {
            LocalizationManager.Instance.LanguageChanged -= OnLanguageChanged;
            LocalizationManager.Instance.LanguageChanged += OnLanguageChanged;
        };
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RefreshLocalizedDisplay();
    }

    internal void RefreshLocalizedDisplay()
    {
        AccountsText.Text = _accounts == null
            ? L.T("gui.backup.accounts.all")
            : L.F("gui.backup.accounts.selected", string.Join(WtSynthLocalization.ListSeparator, _accounts));

        if (!string.IsNullOrWhiteSpace(_activeRoot))
        {
            string repository = UserBackupManager.BackupDirectory(_activeRoot);
            RepositoryText.Text = L.F("gui.backup.repo_hint", repository);
        }

        var rebuilt = MakeChoices(BackupScope.All, ScopeChoices.Where(c => c.Selected)
            .Aggregate(BackupScope.None, (mask, item) => mask | item.Scope));
        foreach (var choice in rebuilt)
        {
            var prev = ScopeChoices.FirstOrDefault(x => x.Scope == choice.Scope);
            if (prev is { ScannedFiles: int f, ScannedBytes: long b })
            {
                choice.ScannedFiles = f;
                choice.ScannedBytes = b;
                choice.Label = L.F("gui.backup.scope_fmt", ScopeBaseLabel(choice.Scope), f, Hashing.FormatBytes(b));
            }
        }
        ScopeChoices = rebuilt;
        ScopeList.ItemsSource = ScopeChoices;

        if (_lastLocalBackups.Length > 0 || _external.Count > 0)
            LoadBackups(_lastLocalBackups);
        if (_lastPoints.Length > 0)
            PointsGrid.ItemsSource = _lastPoints.Select(point => new PointRow(point)).ToArray();
    }

    internal async Task SelectInstanceAsync(string? path, bool onlyIfUnset = false)
    {
        if (!string.IsNullOrWhiteSpace(path) && (!onlyIfUnset || string.IsNullOrWhiteSpace(InstanceBox.Text)))
            InstanceBox.Text = path;
        if (Directory.Exists(InstanceBox.Text.Trim())) await RefreshAsync();
    }

    private string Root() => Directory.Exists(InstanceBox.Text.Trim())
        ? Path.GetFullPath(InstanceBox.Text.Trim()) : throw new IOException(L.T("gui.backup.err.select_instance"));

    private BackupInfo SelectedBackup() => (BackupsGrid.SelectedItem as BackupRow)?.Info
        ?? throw new InvalidOperationException(L.T("gui.backup.err.select_backup"));

    private RestorePointInfo SelectedPoint() => (PointsGrid.SelectedItem as PointRow)?.Info
        ?? throw new InvalidOperationException(L.T("gui.backup.err.select_point"));

    private Window Owner => Window.GetWindow(this);

    private Task RunAsync(string title, Func<CancellationToken, IProgress<ProgressUpdate>, Task> work) =>
        RunOperation?.Invoke(title, work) ?? Task.CompletedTask;

    private async Task RefreshAsync()
    {
        string root = Root();
        if (!string.Equals(_activeRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            _activeRoot = root;
            _accounts = null;
            AccountsText.Text = L.T("gui.backup.accounts.all");
        }
        string repository = UserBackupManager.BackupDirectory(root);
        RepositoryText.Text = L.F("gui.backup.repo_hint", repository);
        var data = await Task.Run(() => (UserBackupManager.List(root), RestorePoints.List(root), RestorePoints.NeedsRecovery(root)));
        _lastLocalBackups = data.Item1;
        _lastPoints = data.Item2;
        LoadBackups(_lastLocalBackups);
        PointsGrid.ItemsSource = _lastPoints.Select(point => new PointRow(point)).ToArray();
        PendingBanner.Visibility = data.Item3 ? Visibility.Visible : Visibility.Collapsed;
        if (data.Item3) return;
        var scanned = await Task.Run(() => UserBackupManager.Scan(root));
        var choices = MakeChoices(BackupScope.All, ScopeChoices.Where(choice => choice.Selected)
            .Aggregate(BackupScope.None, (mask, item) => mask | item.Scope));
        foreach (var choice in choices)
        {
            var scope = scanned.Scopes.First(item => item.Scope == choice.Scope);
            choice.ScannedFiles = scope.FileCount;
            choice.ScannedBytes = scope.TotalBytes;
            choice.Label = L.F("gui.backup.scope_fmt", ScopeBaseLabel(choice.Scope), scope.FileCount, Hashing.FormatBytes(scope.TotalBytes));
        }
        ScopeChoices = choices;
        ScopeList.ItemsSource = ScopeChoices;
    }

    private void LoadBackups(BackupInfo[] local) =>
        BackupsGrid.ItemsSource = _external.Values.Concat(local).DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(item => item.Manifest.CreatedAtUtc).Select(item => new BackupRow(item)).ToArray();

    private async void Refresh(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.refresh"), (_, _) => RefreshAsync());

    private async void ChooseInstance(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = L.T("gui.backup.dlg.choose_instance") };
        if (dialog.ShowDialog(Owner) == true)
            await RunAsync(L.T("gui.backup.op.refresh"), (_, _) => SelectInstanceAsync(dialog.FolderName));
    }

    private async void ChooseBackupAccounts(object sender, RoutedEventArgs e) =>
        await RunAsync(L.T("gui.backup.op.choose_accounts"), async (_, _) =>
        {
            string root = Root();
            if (!string.Equals(_activeRoot, root, StringComparison.OrdinalIgnoreCase)) await RefreshAsync();
            var accounts = await Task.Run(() => SaveInheritanceManager.ListSaveAccounts(root));
            var dialog = new SaveAccountSelectionWindow(root, accounts, _accounts) { Owner = Owner };
            if (dialog.ShowDialog() != true) return;
            _accounts = dialog.SelectedAccounts;
            AccountsText.Text = _accounts == null
                ? L.T("gui.backup.accounts.all")
                : L.F("gui.backup.accounts.selected", string.Join(WtSynthLocalization.ListSeparator, _accounts));
        });

    private async void CreateBackup(object sender, RoutedEventArgs e) => await CreateAsync(null);

    private async void CreateExternalBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = L.T("gui.backup.dlg.save_title"), Filter = L.T("gui.backup.dlg.filter"), AddExtension = true,
            FileName = $"wtbackup_{DateTime.Now:yyyyMMdd_HHmmss}.wtbackup", OverwritePrompt = false
        };
        if (dialog.ShowDialog(Owner) == true) await CreateAsync(dialog.FileName);
    }

    private Task CreateAsync(string? path) => RunAsync(L.T("gui.backup.op.create"), async (ct, progress) =>
    {
        string root = Root();
        if (!string.Equals(_activeRoot, root, StringComparison.OrdinalIgnoreCase)) await RefreshAsync();
        var scopes = ScopeChoices.Where(choice => choice.Selected).Aggregate(BackupScope.None, (mask, item) => mask | item.Scope);
        var options = new BackupOptions(scopes, _accounts, path, NoteBox.Text.Trim());
        var backup = await Task.Run(() => UserBackupManager.CreateAsync(root, options, progress, ct), ct);
        if (path != null) _external[backup.Path] = backup;
        StatusText.Text = L.F("gui.backup.status.saved", backup.Path);
        await RefreshAsync();
    });

    private async void ImportBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = L.T("gui.backup.dlg.import_title"), Filter = L.T("gui.backup.dlg.filter") };
        if (dialog.ShowDialog(Owner) != true) return;
        await RunAsync(L.T("gui.backup.op.import"), async (_, _) =>
        {
            var info = await Task.Run(() => UserBackupManager.Inspect(dialog.FileName));
            _external[info.Path] = info;
            if (Directory.Exists(InstanceBox.Text.Trim())) await RefreshAsync();
            else { _lastLocalBackups = []; LoadBackups([]); }
            BackupsGrid.SelectedItem = BackupsGrid.Items.Cast<BackupRow>()
                .FirstOrDefault(item => item.Path.Equals(info.Path, StringComparison.OrdinalIgnoreCase));
        });
    }

    private async void VerifyBackup(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.verify"), async (ct, progress) =>
    {
        string path = SelectedBackup().Path;
        await Task.Run(() => UserBackupManager.VerifyAsync(path, progress, ct), ct);
        StatusText.Text = L.F("gui.backup.status.verified", path);
    });

    private async void RestoreBackup(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.restore"), async (ct, progress) =>
    {
        string root = Root();
        var backup = SelectedBackup();
        var dialog = new BackupRestoreWindow(backup) { Owner = Owner };
        if (dialog.ShowDialog() == true)
        {
            var selection = dialog.Options;
            var differences = await Task.Run(() => UserBackupManager.DiffAsync(backup.Path, root, selection, ct), ct);
            var changes = differences.Where(item => item.Status != "unchanged").ToArray();
            var removed = changes.Count(item => item.Status == "local-only" && selection.CleanSelectedScopes);
            var changedPaths = changes.Where(item => item.Status != "local-only" || selection.CleanSelectedScopes).ToArray();
            string preview = L.F("gui.backup.restore.preview_head", root,
                    changes.Count(item => item.Status == "missing"),
                    changes.Count(item => item.Status == "changed"),
                    removed)
                + string.Join("\n", changedPaths.Take(16).Select(item => item.Path))
                + (changedPaths.Length > 16 ? L.F("gui.backup.preview.more_files", changedPaths.Length - 16) : "");
            if (MessageBox.Show(Owner, preview, L.T("gui.backup.dlg.confirm_restore"), MessageBoxButton.OKCancel,
                removed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.OK) return;
            if (selection.CleanSelectedScopes)
                selection = selection with { ExpectedRemovals = changes.Where(item => item.Status == "local-only")
                    .Select(item => item.Path).ToArray() };
            var result = await Task.Run(() => UserBackupManager.RestoreAsync(backup.Path, root, selection, progress, ct), ct);
            StatusText.Text = L.F("gui.backup.status.restored", result.Restored, result.Removed)
                + (result.SafetyBackupPath is { } safety ? L.F("gui.backup.status.safety_backup", safety) : "");
            InstanceChanged?.Invoke(root);
            await RefreshAsync();
        }
    });

    private async void Recover(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.recover"), async (_, _) =>
    {
        string root = Root();
        bool recovered = await Task.Run(() => RestorePoints.RecoverAsync(root));
        StatusText.Text = recovered ? L.T("gui.backup.status.recovered") : L.T("gui.backup.status.nothing_to_recover");
        if (recovered) InstanceChanged?.Invoke(root);
        await RefreshAsync();
    });

    private async void Rollback(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.rollback"), async (ct, _) =>
    {
        string root = Root();
        string id = SelectedPoint().Id;
        var preview = await Task.Run(() => RestorePoints.PreviewAsync(root, id, ct), ct);
        string message = L.F("gui.backup.rollback.preview_head", WtSynthLocalization.FormatOperationName(preview.Point.Operation), preview.Point.Files);
        if (preview.Conflicts.Count > 0)
            message += L.T("gui.backup.rollback.conflicts_note")
                + string.Join("\n", preview.Conflicts.Take(12))
                + (preview.Conflicts.Count > 12 ? L.F("gui.backup.preview.more_files", preview.Conflicts.Count - 12) : "");
        if (MessageBox.Show(Owner, message, L.T("gui.backup.dlg.confirm_rollback"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        var result = await Task.Run(() => RestorePoints.RollbackAsync(root, id, preview.Conflicts.Count > 0,
            ct, preview.Conflicts), ct);
        InstanceChanged?.Invoke(root);
        StatusText.Text = L.F("gui.backup.status.rolled_back", result.Id)
            + (result.SafetyDirectory is { } safety ? L.F("gui.backup.status.safety_dir", safety) : "");
        await RefreshAsync();
    });

    private async void DeletePoint(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.delete_point"), async (_, _) =>
    {
        string root = Root();
        var point = SelectedPoint();
        if (MessageBox.Show(Owner, L.F("gui.backup.confirm.delete_point", point.Id), L.T("gui.backup.dlg.confirm_delete"),
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await Task.Run(() => RestorePoints.Delete(root, point.Id, cascadeOlder: true));
        await RefreshAsync();
    });

    private async void DeleteBackup(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.delete_backup"), async (_, _) =>
    {
        string path = SelectedBackup().Path;
        if (MessageBox.Show(Owner, path, L.T("gui.backup.dlg.confirm_delete_archive"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        await Task.Run(() => UserBackupManager.Delete(path));
        _external.Remove(path);
        if (Directory.Exists(InstanceBox.Text.Trim())) await RefreshAsync();
        else { _lastLocalBackups = []; LoadBackups([]); }
    });

    private async void PruneBackups(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.prune"), async (_, _) =>
    {
        string root = Root();
        int count = (await Task.Run(() => UserBackupManager.Prune(root, dryRun: true))).Length;
        if (count > 0 && MessageBox.Show(Owner, L.F("gui.backup.confirm.prune", count), L.T("gui.backup.dlg.confirm_prune"),
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
            count = (await Task.Run(() => UserBackupManager.Prune(root))).Length;
        else count = 0;
        StatusText.Text = L.F("gui.backup.status.pruned", count);
        await RefreshAsync();
    });

    private async void OpenRepository(object sender, RoutedEventArgs e) => await RunAsync(L.T("gui.backup.op.open_repo"), (_, _) =>
    {
        string repository = UserBackupManager.BackupDirectory(Root());
        if (!Directory.Exists(repository)) throw new IOException(L.T("gui.backup.err.open_repo_first"));
        Process.Start(new ProcessStartInfo(repository) { UseShellExecute = true });
        return Task.CompletedTask;
    });

    internal static string ScopeBaseLabel(BackupScope scope) => scope switch
    {
        BackupScope.Saves => L.T("gui.backup.scope.saves"),
        BackupScope.OfflineNativeSaves => L.T("gui.backup.scope.native"),
        BackupScope.ClientConfig => L.T("gui.backup.scope.config"),
        BackupScope.Mods => L.T("gui.backup.scope.mods"),
        BackupScope.UserSkins => L.T("gui.backup.scope.skins"),
        BackupScope.UserMissions => L.T("gui.backup.scope.missions"),
        BackupScope.Replays => L.T("gui.backup.scope.replays"),
        BackupScope.Screenshots => L.T("gui.backup.scope.screenshots"),
        _ => scope.ToString()
    };

    internal static BackupScopeChoice[] MakeChoices(BackupScope available, BackupScope selected)
    {
        return new[]
        {
            Choice(BackupScope.Saves), Choice(BackupScope.OfflineNativeSaves),
            Choice(BackupScope.ClientConfig), Choice(BackupScope.Mods),
            Choice(BackupScope.UserSkins), Choice(BackupScope.UserMissions),
            Choice(BackupScope.Replays), Choice(BackupScope.Screenshots)
        }.Where(choice => (available & choice.Scope) != 0).ToArray();

        BackupScopeChoice Choice(BackupScope scope) => new(scope, ScopeBaseLabel(scope), (selected & scope) != 0);
    }

    private sealed record BackupRow(BackupInfo Info)
    {
        public string Path => Info.Path;
        public BackupManifest Manifest => Info.Manifest;
        public int FileCount => Manifest.Files.Length;
        public string Size => Hashing.FormatBytes(Info.ArchiveBytes);
        public string TriggerLabel => Manifest.Trigger switch
        {
            BackupTrigger.PreRestore => L.T("gui.backup.trigger.pre_restore"),
            BackupTrigger.PreUpgrade => L.T("gui.backup.trigger.pre_upgrade"),
            _ => L.T("gui.backup.trigger.manual")
        } + (Manifest.Pinned ? L.T("gui.backup.trigger.pinned") : "");
    }

    private sealed record PointRow(RestorePointInfo Info)
    {
        public string Id => Info.Id;
        public string Operation => WtSynthLocalization.FormatOperationName(Info.Operation);
        public DateTimeOffset CreatedAtUtc => Info.CreatedAtUtc;
        public int Files => Info.Files;
        public string CopiedSize => Hashing.FormatBytes(Info.CopiedBytes);
    }
}
