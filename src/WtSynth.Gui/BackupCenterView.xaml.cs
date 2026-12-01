using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WtSynth.Core;

namespace WtSynth.Gui;

public sealed class BackupScopeChoice(BackupScope scope, string label, bool selected)
{
    public BackupScope Scope { get; } = scope;
    public string Label { get; set; } = label;
    public bool Selected { get; set; } = selected;
}

public partial class BackupCenterView : UserControl
{
    private readonly Dictionary<string, BackupInfo> _external = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _accounts;
    private string? _activeRoot;

    public IReadOnlyList<BackupScopeChoice> ScopeChoices { get; private set; } = MakeChoices(BackupScope.All, BackupScope.Default);
    internal Func<string, Func<CancellationToken, IProgress<ProgressUpdate>, Task>, Task>? RunOperation { get; set; }
    internal Action<string>? InstanceChanged { get; set; }

    public BackupCenterView()
    {
        InitializeComponent();
        ScopeList.ItemsSource = ScopeChoices;
    }

    internal async Task SelectInstanceAsync(string? path, bool onlyIfUnset = false)
    {
        if (!string.IsNullOrWhiteSpace(path) && (!onlyIfUnset || string.IsNullOrWhiteSpace(InstanceBox.Text)))
            InstanceBox.Text = path;
        if (Directory.Exists(InstanceBox.Text.Trim())) await RefreshAsync();
    }

    private string Root() => Directory.Exists(InstanceBox.Text.Trim())
        ? Path.GetFullPath(InstanceBox.Text.Trim()) : throw new IOException("请选择现有的 WOP 实例目录。");

    private BackupInfo SelectedBackup() => (BackupsGrid.SelectedItem as BackupRow)?.Info
        ?? throw new InvalidOperationException("请先选择一个备份归档。");

    private RestorePointInfo SelectedPoint() => (PointsGrid.SelectedItem as PointRow)?.Info
        ?? throw new InvalidOperationException("请先选择一个恢复点。");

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
            AccountsText.Text = "备份账号 · 全部";
        }
        string repository = UserBackupManager.BackupDirectory(root);
        RepositoryText.Text = $"备份目录 · {repository}（可用“备份到”将归档保存到其他磁盘）";
        var data = await Task.Run(() => (UserBackupManager.List(root), RestorePoints.List(root), RestorePoints.NeedsRecovery(root)));
        LoadBackups(data.Item1);
        PointsGrid.ItemsSource = data.Item2.Select(point => new PointRow(point)).ToArray();
        PendingBanner.Visibility = data.Item3 ? Visibility.Visible : Visibility.Collapsed;
        if (data.Item3) return;
        var scanned = await Task.Run(() => UserBackupManager.Scan(root));
        var choices = MakeChoices(BackupScope.All, ScopeChoices.Where(choice => choice.Selected)
            .Aggregate(BackupScope.None, (mask, item) => mask | item.Scope));
        foreach (var choice in choices)
        {
            var scope = scanned.Scopes.First(item => item.Scope == choice.Scope);
            choice.Label += $" · {scope.FileCount} 文件 / {Hashing.FormatBytes(scope.TotalBytes)}";
        }
        ScopeChoices = choices;
        ScopeList.ItemsSource = ScopeChoices;
    }

    private void LoadBackups(BackupInfo[] local) =>
        BackupsGrid.ItemsSource = _external.Values.Concat(local).DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(item => item.Manifest.CreatedAtUtc).Select(item => new BackupRow(item)).ToArray();

    private async void Refresh(object sender, RoutedEventArgs e) => await RunAsync("刷新备份列表", (_, _) => RefreshAsync());

    private async void ChooseInstance(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 WOP 实例目录" };
        if (dialog.ShowDialog(Owner) == true)
            await RunAsync("刷新备份列表", (_, _) => SelectInstanceAsync(dialog.FolderName));
    }

    private async void ChooseBackupAccounts(object sender, RoutedEventArgs e) =>
        await RunAsync("选择备份账号", async (_, _) =>
        {
            string root = Root();
            if (!string.Equals(_activeRoot, root, StringComparison.OrdinalIgnoreCase)) await RefreshAsync();
            var accounts = await Task.Run(() => SaveInheritanceManager.ListSaveAccounts(root));
            var dialog = new SaveAccountSelectionWindow(root, accounts, _accounts) { Owner = Owner };
            if (dialog.ShowDialog() != true) return;
            _accounts = dialog.SelectedAccounts;
            AccountsText.Text = _accounts == null ? "备份账号 · 全部" : $"备份账号 · {string.Join("、", _accounts)}";
        });

    private async void CreateBackup(object sender, RoutedEventArgs e) => await CreateAsync(null);

    private async void CreateExternalBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "保存用户资产备份", Filter = "WtSynth 备份|*.wtbackup", AddExtension = true,
            FileName = $"wtbackup_{DateTime.Now:yyyyMMdd_HHmmss}.wtbackup", OverwritePrompt = false
        };
        if (dialog.ShowDialog(Owner) == true) await CreateAsync(dialog.FileName);
    }

    private Task CreateAsync(string? path) => RunAsync("创建备份", async (ct, progress) =>
    {
        string root = Root();
        if (!string.Equals(_activeRoot, root, StringComparison.OrdinalIgnoreCase)) await RefreshAsync();
        var scopes = ScopeChoices.Where(choice => choice.Selected).Aggregate(BackupScope.None, (mask, item) => mask | item.Scope);
        var options = new BackupOptions(scopes, _accounts, path, NoteBox.Text.Trim());
        var backup = await Task.Run(() => UserBackupManager.CreateAsync(root, options, progress, ct), ct);
        if (path != null) _external[backup.Path] = backup;
        StatusText.Text = $"备份已保存并通过校验 · {backup.Path}";
        await RefreshAsync();
    });

    private async void ImportBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "打开外部备份", Filter = "WtSynth 备份|*.wtbackup" };
        if (dialog.ShowDialog(Owner) != true) return;
        await RunAsync("打开外部备份", async (_, _) =>
        {
            var info = await Task.Run(() => UserBackupManager.Inspect(dialog.FileName));
            _external[info.Path] = info;
            if (Directory.Exists(InstanceBox.Text.Trim())) await RefreshAsync();
            else LoadBackups([]);
            BackupsGrid.SelectedItem = BackupsGrid.Items.Cast<BackupRow>()
                .FirstOrDefault(item => item.Path.Equals(info.Path, StringComparison.OrdinalIgnoreCase));
        });
    }

    private async void VerifyBackup(object sender, RoutedEventArgs e) => await RunAsync("校验备份", async (ct, progress) =>
    {
        string path = SelectedBackup().Path;
        await Task.Run(() => UserBackupManager.VerifyAsync(path, progress, ct), ct);
        StatusText.Text = $"SHA-256 校验通过 · {path}";
    });

    private async void RestoreBackup(object sender, RoutedEventArgs e) => await RunAsync("差异与还原", async (ct, progress) =>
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
            string preview = $"目标 · {root}\n新增 {changes.Count(item => item.Status == "missing")} 个，覆盖 {changes.Count(item => item.Status == "changed")} 个，删除 {removed} 个。\n"
                + string.Join("\n", changedPaths.Take(16).Select(item => item.Path))
                + (changedPaths.Length > 16 ? $"\n另有 {changedPaths.Length - 16} 个文件。" : "");
            if (MessageBox.Show(Owner, preview, "确认还原", MessageBoxButton.OKCancel,
                removed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.OK) return;
            if (selection.CleanSelectedScopes)
                selection = selection with { ExpectedRemovals = changes.Where(item => item.Status == "local-only")
                    .Select(item => item.Path).ToArray() };
            var result = await Task.Run(() => UserBackupManager.RestoreAsync(backup.Path, root, selection, progress, ct), ct);
            StatusText.Text = $"已还原 {result.Restored} 个文件，删除 {result.Removed} 个。"
                + (result.SafetyBackupPath is { } safety ? $"\n操作前备份 · {safety}" : "");
            InstanceChanged?.Invoke(root);
            await RefreshAsync();
        }
    });

    private async void Recover(object sender, RoutedEventArgs e) => await RunAsync("恢复中断操作", async (_, _) =>
    {
        string root = Root();
        bool recovered = await Task.Run(() => RestorePoints.RecoverAsync(root));
        StatusText.Text = recovered ? "已处理上次中断的操作。" : "当前没有待恢复的操作。";
        if (recovered) InstanceChanged?.Invoke(root);
        await RefreshAsync();
    });

    private async void Rollback(object sender, RoutedEventArgs e) => await RunAsync("回退恢复点", async (ct, _) =>
    {
        string root = Root();
        string id = SelectedPoint().Id;
        var preview = await Task.Run(() => RestorePoints.PreviewAsync(root, id, ct), ct);
        string message = $"回退 {preview.Point.Operation} · {preview.Point.Files} 个文件。";
        if (preview.Conflicts.Count > 0)
            message += $"\n以下文件在操作完成后又有变化，回退前会保留当前副本。\n"
                + string.Join("\n", preview.Conflicts.Take(12))
                + (preview.Conflicts.Count > 12 ? $"\n另有 {preview.Conflicts.Count - 12} 个文件。" : "");
        if (MessageBox.Show(Owner, message, "确认回退", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        var result = await Task.Run(() => RestorePoints.RollbackAsync(root, id, preview.Conflicts.Count > 0,
            ct, preview.Conflicts), ct);
        InstanceChanged?.Invoke(root);
        StatusText.Text = $"已回退恢复点 · {result.Id}"
            + (result.SafetyDirectory is { } safety ? $"\n回退前文件 · {safety}" : "");
        await RefreshAsync();
    });

    private async void DeletePoint(object sender, RoutedEventArgs e) => await RunAsync("删除恢复点", async (_, _) =>
    {
        string root = Root();
        var point = SelectedPoint();
        if (MessageBox.Show(Owner, $"删除 {point.Id} 及其之前的恢复点？", "确认删除",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await Task.Run(() => RestorePoints.Delete(root, point.Id, cascadeOlder: true));
        await RefreshAsync();
    });

    private async void DeleteBackup(object sender, RoutedEventArgs e) => await RunAsync("删除备份", async (_, _) =>
    {
        string path = SelectedBackup().Path;
        if (MessageBox.Show(Owner, path, "确认删除归档", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        await Task.Run(() => UserBackupManager.Delete(path));
        _external.Remove(path);
        if (Directory.Exists(InstanceBox.Text.Trim())) await RefreshAsync();
        else LoadBackups([]);
    });

    private async void PruneBackups(object sender, RoutedEventArgs e) => await RunAsync("清理旧自动备份", async (_, _) =>
    {
        string root = Root();
        int count = (await Task.Run(() => UserBackupManager.Prune(root, dryRun: true))).Length;
        if (count > 0 && MessageBox.Show(Owner, $"删除 {count} 份旧自动备份并保留最新 10 份？", "确认清理",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
            count = (await Task.Run(() => UserBackupManager.Prune(root))).Length;
        else count = 0;
        StatusText.Text = $"已清理 {count} 份自动备份。";
        await RefreshAsync();
    });

    private async void OpenRepository(object sender, RoutedEventArgs e) => await RunAsync("打开备份目录", (_, _) =>
    {
        string repository = UserBackupManager.BackupDirectory(Root());
        if (!Directory.Exists(repository)) throw new IOException("首次备份完成后即可打开备份目录。");
        Process.Start(new ProcessStartInfo(repository) { UseShellExecute = true });
        return Task.CompletedTask;
    });

    internal static BackupScopeChoice[] MakeChoices(BackupScope available, BackupScope selected)
    {
        return new[]
    {
        Choice(BackupScope.Saves, "账号存档"), Choice(BackupScope.OfflineNativeSaves, "离线原生存档"),
        Choice(BackupScope.ClientConfig, "客户端配置"), Choice(BackupScope.Mods, "Mod"),
        Choice(BackupScope.UserSkins, "涂装"), Choice(BackupScope.UserMissions, "任务"),
        Choice(BackupScope.Replays, "回放"), Choice(BackupScope.Screenshots, "截图")
        }.Where(choice => (available & choice.Scope) != 0).ToArray();

        BackupScopeChoice Choice(BackupScope scope, string label) => new(scope, label, (selected & scope) != 0);
    }

    private sealed record BackupRow(BackupInfo Info)
    {
        public string Path => Info.Path;
        public BackupManifest Manifest => Info.Manifest;
        public int FileCount => Manifest.Files.Length;
        public string Size => Hashing.FormatBytes(Info.ArchiveBytes);
        public string TriggerLabel => Manifest.Trigger switch
        {
            BackupTrigger.PreRestore => "还原前",
            BackupTrigger.PreUpgrade => "升级前",
            _ => "手动"
        } + (Manifest.Pinned ? " · 置顶" : "");
    }

    private sealed record PointRow(RestorePointInfo Info)
    {
        public string Id => Info.Id;
        public string Operation => Info.Operation;
        public DateTimeOffset CreatedAtUtc => Info.CreatedAtUtc;
        public int Files => Info.Files;
        public string CopiedSize => Hashing.FormatBytes(Info.CopiedBytes);
    }
}
