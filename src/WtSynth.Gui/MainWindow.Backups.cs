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
            await RunBackupOperationAsync(L.T("gui.backup.op.refresh"), (_, _) =>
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
            _operationResult = L.T("gui.common.cancelled");
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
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

        Log(L.F("gui.backup.log.restore_point", id));
        if (MessageBox.Show(this, L.F("gui.backup.prompt.open_center", message, id), title,
            MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
        MainTabs.SelectedItem = BackupTab;
        try { await BackupCenter.SelectInstanceAsync(target); }
        catch (Exception ex)
        {
            Log(ex.Message);
            MessageBox.Show(this, ex.Message, L.T("gui.backup.dlg.open_center_err"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
