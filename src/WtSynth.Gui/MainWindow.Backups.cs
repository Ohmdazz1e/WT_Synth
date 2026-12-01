using System.Diagnostics;
using System.IO;
using System.Windows;
using WtSynth.Core;

namespace WtSynth.Gui;

public partial class MainWindow
{
    private void OnMainTabChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, MainTabs) || MainTabs.SelectedItem != BackupTab
            || _cts != null || BackupCenter?.RunOperation == null) return;
        string? target = new[] { TargetDirBox.Text.Trim(), MigrateCurrentWopBox.Text.Trim(), VerifyTargetBox.Text.Trim() }
            .FirstOrDefault(Directory.Exists);
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, async () =>
        {
            if (MainTabs.SelectedItem != BackupTab || _cts != null || BackupCenter?.RunOperation == null) return;
            await RunBackupOperationAsync("刷新备份列表", (_, _) =>
                BackupCenter.SelectInstanceAsync(target, onlyIfUnset: true));
        });
    }

    private async Task RunBackupOperationAsync(string name, Func<CancellationToken, IProgress<ProgressUpdate>, Task> work)
    {
        if (_cts != null) return;
        var stopwatch = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(name, stopwatch);
        try
        {
            await work(ct, progress);
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log(ex.Message);
            MessageBox.Show(this, ex.Message, name, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(stopwatch);
        }
    }

    private async Task ShowRecoveryCompletionAsync(string target, string? id, string message, string title)
    {
        if (id == null)
        {
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Log($"恢复点 · {id}");
        if (MessageBox.Show(this, $"{message}\n\n恢复点 · {id}\n打开“备份与恢复”？", title,
            MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
        MainTabs.SelectedItem = BackupTab;
        try { await BackupCenter.SelectInstanceAsync(target); }
        catch (Exception ex)
        {
            Log(ex.Message);
            MessageBox.Show(this, ex.Message, "打开备份与恢复", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
