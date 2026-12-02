using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using WtSynth.Core;
using WtSynth.Gui.Localization;

namespace WtSynth.Gui;

public partial class MainWindow
{
    private string _appVersion = "";
    private bool _updatingLanguageUi;
    private bool _loadedSynthPackIsDelta;
    private VerifyMode _lastVerifyMode = VerifyMode.Quick;

    private void InitializeLanguageControls()
    {
        RefreshLanguageSelectors();
        LocalizationManager.Instance.LanguageChanged += OnAppLanguageChanged;
        Closed += (_, _) => LocalizationManager.Instance.LanguageChanged -= OnAppLanguageChanged;
    }

    private void OnAppLanguageChanged(object? sender, EventArgs e)
    {
        ApplyDynamicLocalization();
    }

    private void RefreshLanguageSelectors()
    {
        if (SidebarLanguageCombo == null || AboutLanguageCombo == null) return;

        _updatingLanguageUi = true;
        try
        {
            var options = LocalizationManager.Instance.GetLanguageOptions();
            string selectedCode = LocalizationManager.Instance.RequestedLanguage;
            if (!options.Any(o => o.Code.Equals(selectedCode, StringComparison.OrdinalIgnoreCase)))
                selectedCode = WtSynthLocalization.AutoLanguageCode;

            SidebarLanguageCombo.ItemsSource = options;
            SidebarLanguageCombo.SelectedValue = selectedCode;

            AboutLanguageCombo.ItemsSource = options;
            AboutLanguageCombo.SelectedValue = selectedCode;
        }
        finally
        {
            _updatingLanguageUi = false;
        }
    }

    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLanguageUi) return;
        if (sender is ComboBox combo && combo.SelectedValue is string code && !string.IsNullOrWhiteSpace(code))
        {
            LocalizationManager.Instance.SetLanguage(code, persist: true);
        }
    }

    private void OnOpenLocalesFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string userDir = WtSynthLocalization.UserLocalesDirectory;
            Directory.CreateDirectory(userDir);
            Process.Start(new ProcessStartInfo(userDir) { UseShellExecute = true });
            Log(L.F("gui.lang.open_folder_log", userDir, WtSynthLocalization.AppLocalesDirectory));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnReloadLocalesClick(object sender, RoutedEventArgs e)
    {
        LocalizationManager.Instance.ReloadExternalPacks();
        RefreshLanguageSelectors();
        string msg = L.F("gui.lang.reloaded", WtSynthLocalization.GetAvailableLocales().Count);
        Log(msg);
        if (_cts == null)
            ProgressLabel.Text = msg;
    }

    private void OnExportLocaleTemplateClick(object sender, RoutedEventArgs e)
    {
        string userDir = WtSynthLocalization.UserLocalesDirectory;
        try { Directory.CreateDirectory(userDir); } catch { }

        var dlg = new SaveFileDialog
        {
            Title = L.T("gui.lang.export_title"),
            Filter = L.T("gui.lang.export_filter"),
            FileName = "custom-locale.json",
            InitialDirectory = Directory.Exists(userDir) ? userDir : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            string stem = Path.GetFileNameWithoutExtension(dlg.FileName);
            int dot = stem.LastIndexOf('.');
            string targetCode = dot >= 0 && dot + 1 < stem.Length ? stem[(dot + 1)..] : stem;
            if (string.IsNullOrWhiteSpace(targetCode) || targetCode.Equals("custom-locale", StringComparison.OrdinalIgnoreCase))
                targetCode = "xx-XX";

            WtSynthLocalization.ExportTemplate(
                dlg.FileName,
                sourceLanguageCode: LocalizationManager.Instance.CurrentLanguage,
                targetCode: targetCode);

            MessageBox.Show(
                this,
                L.F("gui.lang.export_done", dlg.FileName, WtSynthLocalization.UserLocalesDirectory, WtSynthLocalization.AppLocalesDirectory),
                L.T("gui.lang.export_done_title"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, L.F("gui.lang.export_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ApplyDynamicLocalization()
    {
        RefreshLanguageSelectors();

        Title = string.IsNullOrEmpty(_appVersion)
            ? L.T("gui.main.window_title_base")
            : $"{L.T("gui.main.window_title_base")} · V{_appVersion}";

        if (AboutRuntimeText != null)
            AboutRuntimeText.Text = L.F("gui.mw.about.runtime_fmt", RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture);

        foreach (var choice in _recipes)
            choice.RefreshDisplay();
        CollectionViewSource.GetDefaultView(_recipes)?.Refresh();

        if (ActivityLogBtn != null && ActivityLogBox != null)
            ActivityLogBtn.Content = ActivityLogBox.Visibility == Visibility.Visible
                ? L.T("gui.mw.btn.collapse_log")
                : L.T("gui.main.btn.activity_log");

        if (SynthBtn != null)
            SynthBtn.Content = _loadedSynthPackIsDelta
                ? L.T("gui.mw.synth.btn_upgrade")
                : L.T("gui.synth.btn.start");

        if (CopyGitHubBtn != null)
            CopyGitHubBtn.Content = L.T("gui.about.btn.copy_link");

        RefreshUpdateControls();
        UpdateHardlinkHint();
        RefreshQuickCompatibilityBanner();
        if (PackReuseModeCombo != null)
            OnPackReuseModeChanged(PackReuseModeCombo, null!);

        if (SynthDiffSummaryText != null)
            SynthDiffSummaryText.Text = _synthDiffSelection != null
                ? _synthDiffSelection.FormatSummary(DiffScanContext.WopUpgradeMigration)
                : L.T("gui.synth.adv.diff_default");

        if (PackDiffSummaryText != null)
            PackDiffSummaryText.Text = _packDiffSelection != null
                ? _packDiffSelection.FormatSummary(DiffScanContext.OnlinePackCreation)
                : L.T("gui.pack.adv.diff_default");

        if (DeltaDiffSummaryText != null)
            DeltaDiffSummaryText.Text = _deltaDiffSelection != null
                ? _deltaDiffSelection.FormatSummary(DiffScanContext.DeltaPackCreation)
                : L.T("gui.delta.adv.diff_default");

        if (MigrateDiffSummaryText != null)
            MigrateDiffSummaryText.Text = _migrateDiffSelection != null
                ? _migrateDiffSelection.FormatSummary(DiffScanContext.WopUpgradeMigration)
                : L.T("gui.migrate.adv.diff_default");

        UpdateMigrateSaveAccountsHint();
        if (SynthSaveSourceBox != null && TargetDirBox != null && SynthSaveAccountsHint != null)
        {
            RefreshSaveAccountsHint(
                !string.IsNullOrWhiteSpace(SynthSaveSourceBox.Text) ? SynthSaveSourceBox.Text.Trim() : TargetDirBox.Text.Trim(),
                SynthSaveAccountsHint);
        }

        if (_lastVerifyReport != null)
            RenderVerifyReport(_lastVerifyReport, _lastVerifyMode);
        else if (VerifySummaryText != null && _cts == null)
            VerifySummaryText.Text = L.T("gui.verify.placeholder");

        if (_cts == null && string.IsNullOrEmpty(_operationName) && ProgressLabel != null)
            ProgressLabel.Text = L.T("gui.main.status.ready");
    }
}
