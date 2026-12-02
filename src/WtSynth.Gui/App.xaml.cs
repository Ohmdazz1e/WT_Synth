using System.Windows;
using System.Windows.Media.Imaging;
using WtSynth.Gui.Localization;

namespace WtSynth.Gui;

public partial class App : Application
{
    private static readonly Lazy<BitmapFrame> EmbeddedIcon = new(() =>
    {
        var uri = new Uri("pack://application:,,,/WtSynth;component/Assets/WtSynth.ico");
        var decoder = new IconBitmapDecoder(uri, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames.MaxBy(frame => frame.PixelWidth)!;
    });

    public static BitmapFrame WindowIcon => EmbeddedIcon.Value;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is [UpdateInstaller.ApplyArgument, var attempt, var parent, var started, var target, .. var originalArgs] &&
            UpdateInstaller.IsAttemptId(attempt) && int.TryParse(parent, out int parentId) &&
            long.TryParse(started, out long startTicks))
        {
            try
            {
                UpdateInstaller.Apply(attempt, parentId, startTicks, target, originalArgs);
                Shutdown();
            }
            catch (Exception ex)
            {
                LocalizationManager.Instance.Initialize(originalArgs);
                MessageBox.Show(L.F("gui.update.recovery_failed", ex.Message, UpdateInstaller.WorkDirectory(target, attempt)),
                    L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

        string? id = null;
        int workerId = 0;
        bool restored = false;
        string[] launchArgs = e.Args;
        if (launchArgs is [UpdateInstaller.StartupArgument or UpdateInstaller.RestoredArgument, var token, var worker, .. var args] &&
            UpdateInstaller.IsAttemptId(token) && int.TryParse(worker, out workerId))
        {
            id = token;
            restored = launchArgs[0] == UpdateInstaller.RestoredArgument;
            launchArgs = args;
        }

        LocalizationManager.Instance.Initialize(launchArgs);
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.IsEnabled = id == null || restored;
        window.ContentRendered += OnWindowRendered;
        window.Show();

        async void OnWindowRendered(object? sender, EventArgs args)
        {
            window.ContentRendered -= OnWindowRendered;
            if (id != null)
            {
                if (restored)
                    window.ShowUpdateRestored();
                else
                {
                    try { await UpdateInstaller.ConfirmStartupAsync(id); }
                    catch (WaitHandleCannotBeOpenedException) { }
                    window.IsEnabled = true;
                }
                _ = UpdateInstaller.CleanHelperAsync(id, workerId);
            }
            await window.BeginUpdateChecksAsync(launchArgs, skipStartupCheck: restored);
        }
    }
}
