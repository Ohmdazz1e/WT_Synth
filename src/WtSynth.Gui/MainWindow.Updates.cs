using System.IO;
using System.Net.Http;
using System.Windows;
using WtSynth.Core;
using WtSynth.Gui.Localization;

namespace WtSynth.Gui;

public partial class MainWindow
{
    private static readonly HttpClient UpdateHttp = new();
    private UpdateRelease? _updateRelease;
    private CancellationTokenSource? _updateCancellation;
    private string? _updateDownloadPath;
    private string _updateStatus = "gui.update.idle";
    private object?[] _updateStatusArgs = [];
    private string[] _updateLaunchArgs = [];
    private bool _downloadingUpdate;
    private bool _closeAfterUpdateDownload;
    private bool _restartingForUpdate;
    private bool _updateWindowClosed;

    private void InitializeUpdateControls()
    {
        AutoUpdateCheckBox.IsChecked = AppSettings.Load().CheckForUpdatesOnStartup;
        if (UpdateInstaller.PublicKey.Length == 0)
            SetUpdateStatus("gui.update.unconfigured");
        else if (!UpdateInstaller.CanInstall)
            SetUpdateStatus("gui.update.manual_build");
        else
            RefreshUpdateControls();

        Closing += (_, args) =>
        {
            if (_downloadingUpdate)
            {
                _closeAfterUpdateDownload = true;
                _updateCancellation?.Cancel();
            }
            args.Cancel |= _restartingForUpdate || _downloadingUpdate;
        };
        Closed += (_, _) =>
        {
            _updateWindowClosed = true;
            _updateCancellation?.Cancel();
            DeleteUpdateDownload(_updateDownloadPath);
        };
    }

    internal async Task BeginUpdateChecksAsync(string[] launchArgs, bool skipStartupCheck)
    {
        _updateLaunchArgs = launchArgs;
        if (skipStartupCheck || UpdateInstaller.PublicKey.Length == 0 || _updateWindowClosed) return;
        await CheckForUpdateAsync(automatic: true);
    }

    internal void ShowUpdateRestored() =>
        MessageBox.Show(this, L.T("gui.update.restored"), L.T("gui.update.heading"), MessageBoxButton.OK, MessageBoxImage.Warning);

    private void OnAutoUpdateCheckClick(object sender, RoutedEventArgs e)
    {
        AppSettings.Update(settings =>
        {
            settings.CheckForUpdatesOnStartup = AutoUpdateCheckBox.IsChecked == true;
            return true;
        });
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e) => await CheckForUpdateAsync(automatic: false);

    private async Task CheckForUpdateAsync(bool automatic)
    {
        if (_updateCancellation != null || _restartingForUpdate || UpdateInstaller.PublicKey.Length == 0) return;
        bool recorded = AppSettings.Update(settings =>
        {
            var now = DateTimeOffset.UtcNow;
            if (automatic && (!settings.CheckForUpdatesOnStartup ||
                (settings.LastUpdateCheckUtc is { } last && last <= now && now - last < TimeSpan.FromDays(1))))
                return false;
            settings.LastUpdateCheckUtc = now;
            return true;
        });
        if (automatic && !recorded) return;

        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _updateCancellation = operation;
        SetUpdateStatus("gui.update.checking");
        try
        {
            var feed = new UpdateFeed(UpdateHttp, UpdateInstaller.PublicKey);
            var found = await feed.CheckAsync(UpdateInstaller.CurrentVersion, operation.Token);
            if (_updateDownloadPath != null && (found == null || _updateRelease is not { } previous ||
                previous.FileVersion != found.FileVersion || !previous.Sha256.AsSpan().SequenceEqual(found.Sha256)))
            {
                DeleteUpdateDownload(_updateDownloadPath);
                _updateDownloadPath = null;
            }
            _updateRelease = found;
            if (found == null)
                SetUpdateStatus("gui.update.up_to_date");
            else if (_updateDownloadPath != null)
                SetUpdateStatus("gui.update.downloaded");
            else
                ShowAvailableUpdate();
        }
        catch (OperationCanceledException)
        {
            if (!_updateWindowClosed) SetUpdateStatus("gui.update.timed_out");
        }
        catch (Exception ex)
        {
            SetUpdateStatus("gui.update.check_failed", ex.Message);
        }
        finally
        {
            _updateCancellation = null;
            RefreshUpdateControls();
        }
    }

    private async void OnDownloadUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_updateRelease is not { } release || _updateCancellation != null || !UpdateInstaller.CanInstall) return;
        using var operation = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        _updateCancellation = operation;
        _downloadingUpdate = true;
        UpdateProgress.Value = 0;
        SetUpdateStatus("gui.update.downloading");
        string? download = null;
        try
        {
            download = Path.Combine(Directory.CreateTempSubdirectory("WtSynth-download-").FullName, "WtSynth.exe");
            var progress = new Progress<long>(bytes =>
            {
                if (_downloadingUpdate && ReferenceEquals(_updateCancellation, operation))
                    UpdateProgress.Value = bytes * 100.0 / release.Size;
            });
            var feed = new UpdateFeed(UpdateHttp, UpdateInstaller.PublicKey);
            await feed.DownloadAsync(release, download, progress, deadline.Token);
            if (_updateWindowClosed) return;
            _updateDownloadPath = download;
            SetUpdateStatus("gui.update.downloaded");
        }
        catch (OperationCanceledException)
        {
            SetUpdateStatus(operation.IsCancellationRequested ? "gui.update.cancelled" : "gui.update.timed_out");
        }
        catch (Exception ex)
        {
            SetUpdateStatus("gui.update.download_failed", ex.Message);
        }
        finally
        {
            if (download != _updateDownloadPath) DeleteUpdateDownload(download);
            _downloadingUpdate = false;
            _updateCancellation = null;
            RefreshUpdateControls();
            if (_closeAfterUpdateDownload) Close();
        }
    }

    private void OnCancelUpdateClick(object sender, RoutedEventArgs e) => _updateCancellation?.Cancel();

    private async void OnRestartUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_updateRelease is not { } release || _updateDownloadPath is not { } download ||
            _updateCancellation != null || _cts != null || _restartingForUpdate) return;
        if (MessageBox.Show(this, L.F("gui.update.confirm_restart", release.DisplayVersion),
                L.T("gui.update.heading"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes ||
            _cts != null) return;

        _restartingForUpdate = true;
        SetUpdateStatus("gui.update.preparing_restart");
        IsEnabled = false;
        try
        {
            await UpdateInstaller.PrepareRestartAsync(release, download, _updateLaunchArgs);
        }
        catch (Exception ex)
        {
            IsEnabled = true;
            _restartingForUpdate = false;
            SetUpdateStatus("gui.update.restart_failed", ex.Message);
            return;
        }
        _restartingForUpdate = false;
        Close();
    }

    private void OnUpdateNoticeClick(object sender, RoutedEventArgs e) => MainTabs.SelectedItem = AboutTab;

    private void OnOpenUpdateReleasesClick(object sender, RoutedEventArgs e) => OpenExternalUrl(UpdateFeed.ReleasesUrl + "/latest");

    private void ShowAvailableUpdate()
    {
        if (_updateRelease is not { } release) return;
        SetUpdateStatus(UpdateInstaller.CanInstall ? "gui.update.available" : "gui.update.available_manual",
            _appVersion, release.DisplayVersion, Hashing.FormatBytes(release.Size));
    }

    private void SetUpdateStatus(string key, params object?[] args)
    {
        _updateStatus = key;
        _updateStatusArgs = args;
        RefreshUpdateControls();
    }

    private void RefreshUpdateControls()
    {
        if (_updateWindowClosed || UpdateStatusText == null) return;
        bool configured = UpdateInstaller.PublicKey.Length != 0;
        bool canInstall = UpdateInstaller.CanInstall;
        bool idle = _updateCancellation == null && !_restartingForUpdate;
        bool available = _updateRelease != null;
        bool downloaded = _updateDownloadPath != null;
        CheckUpdateBtn.IsEnabled = configured && idle;
        AutoUpdateCheckBox.IsEnabled = configured;
        UpdateStatusText.Text = L.F(_updateStatus, _updateStatusArgs);
        UpdateNotesText.Text = _updateRelease?.Notes ?? "";
        UpdateNotesScroll.Visibility = string.IsNullOrWhiteSpace(UpdateNotesText.Text) ? Visibility.Collapsed : Visibility.Visible;
        UpdateNoticeBtn.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateNoticeBtn.IsEnabled = _cts == null;
        DownloadUpdateBtn.Visibility = canInstall && available && !downloaded && !_downloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
        DownloadUpdateBtn.IsEnabled = idle;
        RestartUpdateBtn.Visibility = canInstall && downloaded ? Visibility.Visible : Visibility.Collapsed;
        RestartUpdateBtn.IsEnabled = idle && _cts == null;
        CancelUpdateBtn.Visibility = _downloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.Visibility = _downloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void DeleteUpdateDownload(string? path)
    {
        if (path == null) return;
        try
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
