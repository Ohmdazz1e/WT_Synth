using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using Microsoft.Win32;
using WtSynth.Core;
using WtSynth.Gui.Localization;

namespace WtSynth.Gui;

public enum RecipeSourceKind
{
    Builtin,
    LocalDir,
    PackEmbedded,
    ExternalFile,
    MigrationTarget
}

public sealed class RecipeChoice : INotifyPropertyChanged
{
    public required RecipeDocument Recipe { get; init; }
    public required RecipeSourceKind SourceKind { get; init; }
    public string? ExternalFileName { get; init; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string SourceTag => SourceKind switch
    {
        RecipeSourceKind.Builtin => L.T("gui.mw.recipe.src.builtin"),
        RecipeSourceKind.LocalDir => L.T("gui.mw.recipe.src.local"),
        RecipeSourceKind.PackEmbedded => L.T("gui.mw.recipe.src.pack"),
        RecipeSourceKind.ExternalFile => L.F("gui.mw.recipe.src.external", ExternalFileName ?? ""),
        RecipeSourceKind.MigrationTarget => L.T("gui.mw.recipe.src.migration"),
        _ => ""
    };

    public string DisplayName
    {
        get
        {
            string desc = !string.IsNullOrWhiteSpace(Recipe.SourceDescription) && !Recipe.SourceDescription.StartsWith("Ingested from ")
                ? $" — {Recipe.SourceDescription}"
                : "";
            return L.F("gui.mw.recipe.display_fmt",
                SourceTag, Recipe.WopVersion, Recipe.EngineVersion, Recipe.Files.Count, Hashing.FormatBytes(Recipe.TotalBytes), desc);
        }
    }

    public void RefreshDisplay()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SourceTag)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
    }
}

public sealed class VerifyRowView
{
    public required string StatusText { get; init; }
    public required string RoleText { get; init; }
    public required string RelPath { get; init; }
    public required string ExpectedSizeText { get; init; }
    public required string ActualSizeText { get; init; }
    public required string ShortSha { get; init; }
    public required VerifyStatus RawStatus { get; init; }
}

public partial class MainWindow : Window
{
    private const string ProjectGitHubUrl = "https://github.com/Ohmdazz1e/WT_Synth";

    private readonly ObservableCollection<string> _donors = new();
    private readonly ObservableCollection<string> _packWops = new();
    private readonly ObservableCollection<string> _packReferences = new();
    private readonly ObservableCollection<RecipeChoice> _recipes = new();
    private List<VerifyRowView> _allVerifyRows = new();
    private VerifyReport? _lastVerifyReport;
    private CompatibilityReport? _lastCompatReport;
    private CancellationTokenSource? _cts;
    private string _operationName = "";
    private string _operationResult = "";

    // Advanced diff file retention selections & scan caches
    private DiffRetentionSelection? _synthDiffSelection;
    private DiffRetentionSelection? _packDiffSelection;
    private List<(RecipeDocument Recipe, string GoldenDir)>? _packCachedSources;
    private ReviewedPackDonors? _reviewedPackDonors;
    private DiffRetentionSelection? _deltaDiffSelection;
    private RecipeDocument? _deltaCachedSrcRecipe;
    private RecipeDocument? _deltaCachedDstRecipe;
    private string? _deltaCachedSrcKey;
    private string? _deltaCachedDstKey;
    private DiffRetentionSelection? _migrateDiffSelection;
    private HashSet<string>? _synthSelectedSaveAccounts;
    private HashSet<string>? _migrateSelectedSaveAccounts;

    public MainWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _reviewedPackDonors?.Dispose();
        BackupCenter.RunOperation = RunBackupOperationAsync;
        BackupCenter.InstanceChanged = InvalidateVerifyResultsForTarget;
        MainTabs.Tag = _recipes;
        var assembly = typeof(MainWindow).Assembly;
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString(3) ?? "";
        _appVersion = version;
        AboutVersionText.Text = $"V{version}";
        Title = $"{L.T("gui.main.window_title_base")} · {AboutVersionText.Text}";
        AboutRuntimeText.Text = L.F("gui.mw.about.runtime_fmt", RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture);
        InitializeLanguageControls();
        InitializeUpdateControls();
        DonorListBox.ItemsSource = _donors;
        PackWopListBox.ItemsSource = _packWops;
        PackReferenceListBox.ItemsSource = _packReferences;
        _packReferences.CollectionChanged += (_, _) =>
        {
            _packDiffSelection = null;
            PackDiffSummaryText.Text = L.T("gui.pack.adv.diff_default");
        };
        SynthRecipeCombo.ItemsSource = _recipes;
        VerifyRecipeCombo.ItemsSource = _recipes;
        LoadedRecipesListBox.ItemsSource = _recipes;
        LoadedRecipesListBox.DisplayMemberPath = "DisplayName";

        LoadBuiltinRecipes();
        AutoDiscoverDonors();
        AutoLoadAdjacentWtPack();
    }

    private void AutoLoadAdjacentWtPack()
    {
        try
        {
            var packs = Directory.EnumerateFiles(AppContext.BaseDirectory)
                .Where(p =>
                {
                    string name = Path.GetFileName(p);
                    return name.EndsWith(".wtpack", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".wtpack.001", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".wtpack.part001", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".wtpack.part1", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (packs.Count > 0)
                LoadPackIntoSynthTab(packs[0]);
        }
        catch { }
    }

    private void LoadBuiltinRecipes()
    {
        var builtins = RecipeSerializer.LoadEmbeddedFromAssembly(Assembly.GetExecutingAssembly());
        foreach (var r in builtins)
        {
            _recipes.Add(new RecipeChoice { Recipe = r, SourceKind = RecipeSourceKind.Builtin });
        }

        string localRecipesDir = Path.Combine(AppContext.BaseDirectory, "recipes");
        if (Directory.Exists(localRecipesDir))
        {
            foreach (string f in Directory.EnumerateFiles(localRecipesDir, "*.wtrecipe.*"))
            {
                try
                {
                    var r = RecipeSerializer.LoadAny(f);
                    if (_recipes.All(x => x.Recipe.RecipeId != r.RecipeId))
                        _recipes.Add(new RecipeChoice { Recipe = r, SourceKind = RecipeSourceKind.LocalDir });
                }
                catch { }
            }
        }

        if (_recipes.Count > 0)
        {
            SynthRecipeCombo.SelectedIndex = 0;
            VerifyRecipeCombo.SelectedIndex = 0;
        }
    }

    private void AutoDiscoverDonors()
    {
        var dirs = DonorPool.AutoDiscoverWarThunderDirectories();
        foreach (string d in dirs)
        {
            if (!_donors.Contains(d, StringComparer.OrdinalIgnoreCase))
                _donors.Add(d);
            if (!_packReferences.Contains(d, StringComparer.OrdinalIgnoreCase))
                _packReferences.Add(d);
        }

        if (_donors.Count > 0 && string.IsNullOrWhiteSpace(TargetDirBox.Text))
        {
            string? root = Path.GetPathRoot(_donors[0]);
            if (!string.IsNullOrEmpty(root))
                TargetDirBox.Text = Path.Combine(root, "WarThunderOffline_0.9.5");
        }
        UpdateHardlinkHint();
        RefreshQuickCompatibilityBanner();
        Log(L.F("gui.mw.log.auto_donors", dirs.Count));
    }

    private void OnAutoDiscoverDonors(object sender, RoutedEventArgs e) => AutoDiscoverDonors();

    private void OnAddDonor(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.add_donor") };
        if (dlg.ShowDialog() == true && !_donors.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _donors.Add(dlg.FolderName);
            UpdateHardlinkHint();
            RefreshQuickCompatibilityBanner();
        }
    }

    private void OnRemoveDonor(object sender, RoutedEventArgs e)
    {
        if (DonorListBox.SelectedItem is string s)
        {
            _donors.Remove(s);
            UpdateHardlinkHint();
            RefreshQuickCompatibilityBanner();
        }
    }

    private static string WtPackOpenFilter => L.T("gui.mw.filter.wtpack");

    // ==================== PASSWORD INPUT HELPERS ====================

    private static string ReadPassword(PasswordBox? pwdBox, TextBox? plainBox, CheckBox? showCheck)
    {
        if (showCheck?.IsChecked == true)
            return plainBox?.Text ?? "";
        return pwdBox?.Password ?? "";
    }

    private static void ClearPassword(PasswordBox? pwdBox, TextBox? plainBox)
    {
        if (pwdBox != null) pwdBox.Password = "";
        if (plainBox != null) plainBox.Text = "";
    }

    private static void TogglePasswordVisibility(PasswordBox? pwdBox, TextBox? plainBox, bool show)
    {
        if (pwdBox == null || plainBox == null) return;
        if (show)
        {
            plainBox.Text = pwdBox.Password;
            pwdBox.Visibility = Visibility.Collapsed;
            plainBox.Visibility = Visibility.Visible;
            plainBox.Focus();
            plainBox.CaretIndex = plainBox.Text.Length;
        }
        else
        {
            pwdBox.Password = plainBox.Text;
            plainBox.Visibility = Visibility.Collapsed;
            pwdBox.Visibility = Visibility.Visible;
            pwdBox.Focus();
        }
    }

    private string GetSynthPackPassword() => ReadPassword(SynthPackPasswordBox, SynthPackPasswordPlainBox, SynthShowPwdCheck);
    private string GetPackCreatePassword() => ReadPassword(PackCreatePasswordBox, PackCreatePasswordPlainBox, PackCreateShowPwdCheck);
    private string GetDeltaCreatePassword() => ReadPassword(DeltaCreatePasswordBox, DeltaCreatePasswordPlainBox, DeltaCreateShowPwdCheck);
    private string GetMigratePatchPassword() => ReadPassword(MigratePatchPasswordBox, MigratePatchPasswordPlainBox, MigrateShowPwdCheck);

    private void OnSynthShowPwdChanged(object sender, RoutedEventArgs e)
        => TogglePasswordVisibility(SynthPackPasswordBox, SynthPackPasswordPlainBox, SynthShowPwdCheck?.IsChecked == true);

    private void OnPackCreateShowPwdChanged(object sender, RoutedEventArgs e)
        => TogglePasswordVisibility(PackCreatePasswordBox, PackCreatePasswordPlainBox, PackCreateShowPwdCheck?.IsChecked == true);

    private void OnDeltaCreateShowPwdChanged(object sender, RoutedEventArgs e)
        => TogglePasswordVisibility(DeltaCreatePasswordBox, DeltaCreatePasswordPlainBox, DeltaCreateShowPwdCheck?.IsChecked == true);

    private void OnMigrateShowPwdChanged(object sender, RoutedEventArgs e)
        => TogglePasswordVisibility(MigratePatchPasswordBox, MigratePatchPasswordPlainBox, MigrateShowPwdCheck?.IsChecked == true);

    private void OnSynthPackPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnSynthLoadPackWithPasswordClick(sender, e);
        }
    }

    private void OnSynthLoadPackWithPasswordClick(object sender, RoutedEventArgs e)
    {
        string packPath = PackPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(packPath))
        {
            MessageBox.Show(L.T("gui.mw.msg.select_pack_first"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        LoadPackIntoSynthTab(packPath, isExplicitVerify: true);
    }

    private void OnMigratePatchPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnMigrateLoadPatchWithPasswordClick(sender, e);
        }
    }

    private void OnMigrateLoadPatchWithPasswordClick(object sender, RoutedEventArgs e)
    {
        string patchPath = MigratePatchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(patchPath))
        {
            MessageBox.Show(L.T("gui.mw.msg.select_patch_first"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        LoadDeltaPackIntoMigrateTab(patchPath, isExplicitVerify: true);
    }

    /// <summary>
    /// If path is an encrypted .wtpack, prompts the user for its password (empty default allowed so wrong/empty password errors cleanly).
    /// Returns false if the user cancelled the prompt dialog.
    /// </summary>
    private bool TryPromptPasswordIfPackEncrypted(string path, string roleLabel, out string? password)
    {
        password = null;
        if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path) || !WtPackVolumeResolver.IsWtPackOrVolumePath(path) || !WtPackVolumeResolver.Exists(path))
            return true;

        try
        {
            var header = WtPackReader.Probe(path);
            if (!header.IsEncrypted)
                return true;
        }
        catch
        {
            return true;
        }

        var dlg = new PasswordPromptWindow(
            L.F("gui.mw.pwd.prompt_title", roleLabel),
            L.F("gui.mw.pwd.prompt_body", Path.GetFileName(path)))
        {
            Owner = this
        };
        if (dlg.ShowDialog() != true)
            return false;

        password = dlg.EnteredPassword;
        return true;
    }

    private static string? GetDroppedPackage(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } files) return null;
        string path = files[0];
        return WtPackVolumeResolver.IsWtPackOrVolumePath(path) || WtPackVolumeResolver.IsZipOrSplitZipPath(path)
            ? path
            : null;
    }

    private void OnPackageDragOver(object sender, DragEventArgs e)
    {
        e.Effects = GetDroppedPackage(e) != null && e.AllowedEffects.HasFlag(DragDropEffects.Copy)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnPackageDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (GetDroppedPackage(e) is not { } path) return;
        if (sender == PackPathBox) LoadPackIntoSynthTab(path);
        else LoadDeltaPackIntoMigrateTab(path);
    }

    private void OnBrowsePack(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.browse_pack"),
            Filter = WtPackOpenFilter
        };
        if (dlg.ShowDialog() == true)
        {
            LoadPackIntoSynthTab(dlg.FileName, isExplicitVerify: false);
        }
    }

    private void LoadPackIntoSynthTab(string fileName, bool isExplicitVerify = false)
    {
        PackPathBox.Text = fileName;
        _loadedSynthPackIsDelta = false;
        SynthBtn.Content = L.T("gui.synth.btn.start");
        string password = GetSynthPackPassword();
        try
        {
            using var reader = WtPackReader.Open(fileName, password);
            bool isDelta = reader.PackKind == PackKind.WopDeltaPatch;
            _loadedSynthPackIsDelta = isDelta;
            string lockTag = reader.IsEncrypted ? "🔒 " : "";
            string kindTag = isDelta ? L.T("gui.mw.pack.kind_delta") : L.T("gui.mw.pack.kind_online");
            string volTag = reader.IsMultiVolume ? L.F("gui.mw.pack.vol_tag", reader.VolumeCount) : "";
            string modeLabel = isDelta
                ? $"{lockTag}{L.T("gui.mw.pack.kind_delta_short")}{volTag} ({reader.SourceWopVersion ?? "?"} → {reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "?"})"
                : $"{lockTag}{kindTag}{volTag} · {Classification.GetReuseModeShortBadge(reader.PackReuseMode)}";

            if (!isDelta)
            {
                SynthReuseModeCombo.SelectedIndex = reader.PackReuseMode switch
                {
                    ReuseMode.AbsoluteCompatibilityStandalone => 2,
                    ReuseMode.BetterCompatibilityModelsOnly => 1,
                    _ => 0
                };
            }

            SynthBtn.Content = isDelta ? L.T("gui.mw.synth.btn_upgrade") : L.T("gui.synth.btn.start");
            if (isDelta)
            {
                string dstVer = reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? L.T("gui.mw.pack.target_default");
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(254, 252, 232));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(253, 224, 71));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(133, 77, 14));
                PlanSummaryText.Text = L.F("gui.mw.synth.loaded_delta",
                    lockTag, volTag, reader.SourceWopVersion ?? L.T("gui.mw.pack.source_default"), dstVer, reader.ObjectCount, reader.DeletedPaths.Count);
            }
            else
            {
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(239, 246, 255));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(191, 219, 254));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(30, 58, 138));
                PlanSummaryText.Text = L.F("gui.mw.synth.loaded_online",
                    lockTag, volTag, reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? L.T("gui.mw.pack.target_default"), reader.ObjectCount, Hashing.FormatBytes(reader.PackageFileSize));
            }

            string volDetail = reader.IsMultiVolume ? L.F("gui.mw.pack.vol_detail", reader.VolumeCount) : "";
            string encDetail = reader.IsEncrypted ? L.T("gui.mw.pack.enc_detail") : "";
            Log(L.F("gui.mw.log.pack_loaded", Path.GetFileName(reader.PackagePath), encDetail, volDetail, Hashing.FormatBytes(reader.PackageFileSize), reader.ObjectCount, modeLabel));
            if (!string.IsNullOrWhiteSpace(reader.Description))
                Log(L.F("gui.mw.log.pack_desc", reader.Description));

            foreach (var r in reader.GetEmbeddedRecipes())
            {
                var existing = _recipes.FirstOrDefault(x => x.Recipe.RecipeId == r.RecipeId && x.Recipe.WopVersion == r.WopVersion && x.SourceKind == RecipeSourceKind.PackEmbedded);
                if (existing == null)
                {
                    var choice = new RecipeChoice { Recipe = r, SourceKind = RecipeSourceKind.PackEmbedded };
                    _recipes.Insert(0, choice);
                    SynthRecipeCombo.SelectedItem = choice;
                    VerifyRecipeCombo.SelectedItem = choice;
                }
                else
                {
                    SynthRecipeCombo.SelectedItem = existing;
                }
            }

            RefreshQuickCompatibilityBanner();
        }
        catch (WtPackPasswordException pex)
        {
            if (!isExplicitVerify && pex.PasswordWasEmpty && pex.IsPackEncrypted)
            {
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(254, 243, 199));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14));
                PlanSummaryText.Text = L.F("gui.mw.synth.encrypted_hint", Path.GetFileName(fileName));
                Log(L.F("gui.mw.log.encrypted_pack", Path.GetFileName(fileName)));
                RefreshQuickCompatibilityBanner();
                if (SynthShowPwdCheck?.IsChecked == true) SynthPackPasswordPlainBox?.Focus();
                else SynthPackPasswordBox?.Focus();
            }
            else
            {
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 165, 165));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27));
                PlanSummaryText.Text = pex.Message;
                Log(L.F("gui.mw.log.error_fmt", pex.Message));
                MessageBox.Show(pex.Message, L.T("gui.mw.pwd.err_title"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            _loadedSynthPackIsDelta = false;
            SynthBtn.Content = L.T("gui.synth.btn.start");
            PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242));
            PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 165, 165));
            PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27));
            PlanSummaryText.Text = L.F("gui.mw.synth.pack_read_err", ex.Message);
            Log(PlanSummaryText.Text);
            RefreshQuickCompatibilityBanner();
        }
    }

    private void OnImportSynthRecipe(object sender, RoutedEventArgs e) => ImportExternalRecipe(selectForSynth: true);
    private void OnImportVerifyRecipe(object sender, RoutedEventArgs e) => ImportExternalRecipe(selectForSynth: false);

    private void ImportExternalRecipe(bool selectForSynth)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.import_recipe"),
            Filter = L.T("gui.mw.filter.recipe_all")
        };
        if (dlg.ShowDialog() != true) return;
        if (!TryPromptPasswordIfPackEncrypted(dlg.FileName, L.T("gui.mw.pwd.role_import_recipe"), out string? pwd))
            return;
        try
        {
            var r = RecipeSerializer.LoadAny(dlg.FileName, pwd);
            if (RecipeSerializer.IsOnlineReferenceManifest(r))
            {
                MessageBox.Show(
                    this,
                    L.F("gui.mw.msg.online_manifest_for_import", Path.GetFileName(dlg.FileName), r.WopVersion),
                    L.T("gui.mw.msg.online_manifest_wrong_slot_title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
            var choice = new RecipeChoice { Recipe = r, SourceKind = RecipeSourceKind.ExternalFile, ExternalFileName = Path.GetFileName(dlg.FileName) };
            _recipes.Insert(0, choice);
            if (selectForSynth) SynthRecipeCombo.SelectedItem = choice;
            else VerifyRecipeCombo.SelectedItem = choice;

            Log(L.F("gui.mw.log.imported_recipe", choice.DisplayName));
        }
        catch (WtPackPasswordException pex)
        {
            MessageBox.Show(pex.Message, L.T("gui.mw.pwd.err_title"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.F("gui.mw.msg.import_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnExportSha256(object sender, RoutedEventArgs e)
    {
        if (VerifyRecipeCombo.SelectedItem is not RecipeChoice choice)
        {
            MessageBox.Show(L.T("gui.mw.msg.select_sha_recipe"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = L.T("gui.mw.dlg.export_sha"),
            FileName = $"{choice.Recipe.RecipeId}.sha256",
            Filter = L.T("gui.mw.filter.sha256")
        };
        if (dlg.ShowDialog() == true)
        {
            RecipeSerializer.ExportSha256SumFile(choice.Recipe, dlg.FileName, includeOptional: true);
            MessageBox.Show(L.F("gui.mw.msg.export_sha_ok", choice.Recipe.Files.Count, dlg.FileName), L.T("gui.mw.msg.export_ok_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnBrowseTargetDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.browse_target") };
        if (dlg.ShowDialog() == true)
            TargetDirBox.Text = dlg.FolderName;
    }

    private void OnOpenTargetVerificationClick(object sender, RoutedEventArgs e)
    {
        string target = TargetDirBox.Text.Trim();
        if (!Directory.Exists(target))
        {
            PlanSummaryText.Text = L.T("gui.mw.synth.verify_need_existing");
            TargetDirBox.Focus();
            return;
        }

        PrepareVerification(target, (SynthRecipeCombo.SelectedItem as RecipeChoice)?.Recipe);
        MainTabs.SelectedItem = VerifyTab;
        VerifyBtn.Focus();
    }

    private void PrepareVerification(string targetDirectory, RecipeDocument? recipe)
    {
        VerifyTargetBox.Text = targetDirectory;
        if (recipe == null) return;

        var choice = _recipes.FirstOrDefault(item => ReferenceEquals(item.Recipe, recipe));
        if (choice == null)
        {
            choice = new RecipeChoice { Recipe = recipe, SourceKind = RecipeSourceKind.MigrationTarget };
            _recipes.Insert(0, choice);
        }
        VerifyRecipeCombo.SelectedItem = choice;
    }

    private void OnBrowseVerifyTarget(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.browse_verify") };
        if (dlg.ShowDialog() == true)
            VerifyTargetBox.Text = dlg.FolderName;
    }

    private void OnSynthOptionalChanged(object sender, RoutedEventArgs e) => RefreshQuickCompatibilityBanner();

    private void OnTargetDirChanged(object sender, TextChangedEventArgs e)
    {
        UpdateHardlinkHint();
        RefreshQuickCompatibilityBanner();
    }

    private void UpdateHardlinkHint()
    {
        if (_donors.Count == 0 || string.IsNullOrWhiteSpace(TargetDirBox.Text))
        {
            HardlinkHintText.Text = "";
            return;
        }
        try
        {
            string targetFull = Path.GetFullPath(TargetDirBox.Text);
            string? targetVol = Path.GetPathRoot(targetFull);
            string fsFormat = FileSystemHelper.GetDriveFormat(targetFull) ?? L.T("gui.mw.fs.unknown");
            long? freeBytes = FileSystemHelper.GetAvailableFreeSpaceBytes(targetFull);
            string freeHint = freeBytes.HasValue ? L.F("gui.mw.fs.free_hint", Hashing.FormatBytes(freeBytes.Value)) : "";
            bool supportsHl = FileSystemHelper.SupportsHardLinks(targetFull);
            bool anySame = _donors.Any(d => DonorPool.SameVolume(Path.GetPathRoot(d), targetVol));

            if (!supportsHl)
            {
                string extra = fsFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase)
                    ? L.T("gui.mw.fs.fat32_extra")
                    : "";
                HardlinkHintText.Text = L.F("gui.mw.hl.unsupported", targetVol, fsFormat, freeHint, extra);
                HardlinkHintText.Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9));
            }
            else if (anySame)
            {
                HardlinkHintText.Text = L.F("gui.mw.hl.same_vol", targetVol, fsFormat, freeHint);
                HardlinkHintText.Foreground = new SolidColorBrush(Color.FromRgb(15, 118, 110));
            }
            else
            {
                HardlinkHintText.Text = L.F("gui.mw.hl.cross_vol", targetVol, fsFormat, freeHint, Path.GetPathRoot(_donors[0]));
                HardlinkHintText.Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9));
            }
        }
        catch { HardlinkHintText.Text = ""; }
    }

    private static long ReadSplitSizeFromControls(ComboBox combo, TextBox customMbBox, string outputPath)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            if (tag == "custom")
            {
                if (!double.TryParse(customMbBox.Text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double mb) || mb < 1)
                    throw new ArgumentException(L.T("gui.mw.err.custom_split_mb"));
                return (long)Math.Floor(mb * 1024 * 1024);
            }
            return FileSystemHelper.ParseSplitSize(tag, outputPath);
        }
        return 0;
    }

    private void OnPackSplitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PackSplitCustomMbBox == null) return;
        PackSplitCustomMbBox.IsEnabled = PackSplitCombo.SelectedItem is ComboBoxItem item && item.Tag as string == "custom";
    }

    private void OnDeltaSplitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeltaSplitCustomMbBox == null) return;
        DeltaSplitCustomMbBox.IsEnabled = DeltaSplitCombo.SelectedItem is ComboBoxItem item && item.Tag as string == "custom";
    }

    private static ReuseMode ReadReuseModeFromCombo(ComboBox combo)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "Absolute" => ReuseMode.AbsoluteCompatibilityStandalone,
                "Compat" => ReuseMode.BetterCompatibilityModelsOnly,
                _ => ReuseMode.SmallerSizeAllMatching
            };
        }
        return ReuseMode.SmallerSizeAllMatching;
    }

    private void OnSynthCompatInputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshQuickCompatibilityBanner();
    }

    private void OnPackReuseModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PackReuseModeHintText == null || PackOutputPathBox == null) return;
        ReuseMode mode = ReadReuseModeFromCombo(PackReuseModeCombo);
        string suffix = Classification.GetReuseModeFileSuffix(mode);

        // Keep default output file name synced with selected reuse mode
        string curOut = PackOutputPathBox.Text.Trim();
        if (!string.IsNullOrEmpty(curOut))
        {
            string file = Path.GetFileName(curOut);
            if (file.Equals("wop_pack_smaller.wtpack", StringComparison.OrdinalIgnoreCase)
                || file.Equals("wop_pack_compat.wtpack", StringComparison.OrdinalIgnoreCase)
                || file.Equals("wop_pack_absolute.wtpack", StringComparison.OrdinalIgnoreCase))
            {
                string? dir = Path.GetDirectoryName(curOut);
                PackOutputPathBox.Text = string.IsNullOrEmpty(dir)
                    ? $"wop_pack_{suffix}.wtpack"
                    : Path.Combine(dir, $"wop_pack_{suffix}.wtpack");
            }
        }

        if (mode == ReuseMode.AbsoluteCompatibilityStandalone)
        {
            PackReuseModeHintText.Text = L.T("gui.mw.pack.hint_absolute");
            PackReuseModeHintText.Foreground = new SolidColorBrush(Color.FromRgb(15, 118, 110));
            PackReuseModeHintText.Visibility = Visibility.Visible;
        }
        else if (mode == ReuseMode.BetterCompatibilityModelsOnly)
        {
            PackReuseModeHintText.Text = L.T("gui.mw.pack.hint_compat");
            PackReuseModeHintText.Foreground = new SolidColorBrush(Color.FromRgb(3, 105, 161));
            PackReuseModeHintText.Visibility = Visibility.Visible;
        }
        else
        {
            PackReuseModeHintText.Visibility = Visibility.Collapsed;
        }
    }

    private List<string> CollectEffectiveCompatClientDirs()
    {
        var dirs = new List<string>(_donors);
        string targetDir = TargetDirBox?.Text.Trim() ?? "";
        if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(Path.Combine(targetDir, "client")))
        {
            if (!dirs.Contains(targetDir, StringComparer.OrdinalIgnoreCase))
                dirs.Add(targetDir);
        }
        return dirs;
    }

    private static HashSet<string> CollectOptionalGroups(
        CheckBox? infantry, CheckBox? vulkan, CheckBox? ulq, CheckBox? pacific, CheckBox? redundant)
    {
        var extra = new List<string>();
        if (vulkan?.IsChecked == true) extra.Add(Classification.OptionalGroupVulkan);
        if (ulq?.IsChecked == true) extra.Add(Classification.OptionalGroupUlq);
        if (pacific?.IsChecked == true) extra.Add(Classification.OptionalGroupPacific);
        if (redundant?.IsChecked == true) extra.Add(Classification.OptionalGroupRedundant);
        return Classification.BuildEnabledOptionalGroups(infantry?.IsChecked == true, extra);
    }

    private HashSet<string> GetSynthOptionalGroups() =>
        CollectOptionalGroups(IncludeInfantryCheck, SynthIncludeVulkanCheck, SynthIncludeUlqCheck, SynthIncludePacificCheck, SynthIncludeRedundantCheck);

    private HashSet<string> GetMigrateOptionalGroups() =>
        CollectOptionalGroups(MigrateIncludeInfantryCheck, MigrateIncludeVulkanCheck, MigrateIncludeUlqCheck, MigrateIncludePacificCheck, MigrateIncludeRedundantCheck);

    private HashSet<string> GetPackOptionalGroups() =>
        CollectOptionalGroups(PackIncludeInfantryCheck, PackIncludeVulkanCheck, PackIncludeUlqCheck, PackIncludePacificCheck, PackIncludeRedundantCheck);

    private HashSet<string> GetDeltaOptionalGroups() =>
        CollectOptionalGroups(DeltaIncludeInfantryCheck, DeltaIncludeVulkanCheck, DeltaIncludeUlqCheck, DeltaIncludePacificCheck, DeltaIncludeRedundantCheck);

    private void RefreshQuickCompatibilityBanner()
    {
        if (CompatBannerText == null || CompatGradeBadge == null || CompatGradeBadgeText == null)
            return;

        _lastCompatReport = null;

        var recipe = (SynthRecipeCombo?.SelectedItem as RecipeChoice)?.Recipe;
        if (recipe == null)
        {
            CompatGradeBadge.Background = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            CompatGradeBadgeText.Text = L.T("gui.mw.compat.badge_wait");
            CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105));
            CompatBannerText.Text = L.T("gui.mw.compat.text_wait");
            _lastCompatReport = null;
            return;
        }

        try
        {
            string packPath = PackPathBox?.Text.Trim() ?? "";
            string packPwd = GetSynthPackPassword();
            using IObjectProvider provider = !string.IsNullOrEmpty(packPath) && WtPackVolumeResolver.Exists(packPath)
                ? WtPackReader.Open(packPath, packPwd)
                : NullObjectProvider.Instance;

            var synthOptGroups = GetSynthOptionalGroups();
            var report = CompatibilityEvaluator.EvaluateQuick(
                CollectEffectiveCompatClientDirs(),
                recipe,
                provider,
                requestedSynthReuseMode: ReadReuseModeFromCombo(SynthReuseModeCombo),
                includeOptionalInfantry: IncludeInfantryCheck?.IsChecked == true,
                enabledOptionalGroups: synthOptGroups);

            UpdateCompatibilityBanner(report);
        }
        catch (WtPackPasswordException pex)
        {
            CompatGradeBadge.Background = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            CompatGradeBadgeText.Text = pex.PasswordWasEmpty ? L.T("gui.mw.compat.badge_need_pwd") : L.T("gui.mw.compat.badge_wrong_pwd");
            CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(255, 251, 235));
            CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 211, 77));
            CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14));
            CompatBannerText.Text = pex.Message;
        }
        catch (Exception ex)
        {
            CompatGradeBadge.Background = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            CompatGradeBadgeText.Text = L.T("gui.mw.compat.badge_err");
            CompatBannerText.Text = L.F("gui.mw.compat.err_quick", ex.Message);
        }
    }

    private void UpdateCompatibilityBanner(CompatibilityReport report)
    {
        _lastCompatReport = report;
        string tag = report.EvaluationMode == CompatibilityEvaluationMode.ExactFileScan ? L.T("gui.mw.compat.tag_exact") : L.T("gui.mw.compat.tag_quick");
        CompatGradeBadge.Background = CompatibilityReportWindow.GetGradeBrush(report.Grade);
        CompatGradeBadgeText.Text = L.F("gui.mw.compat.badge_fmt", report.Grade, report.Score, tag);
        CompatBannerText.Text = report.BannerSummary;

        switch (report.Grade)
        {
            case CompatibilityGrade.S:
                CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(240, 253, 244));
                CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(134, 239, 172));
                CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(20, 83, 45));
                break;
            case CompatibilityGrade.A:
                CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(240, 249, 255));
                CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(125, 211, 252));
                CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(12, 74, 110));
                break;
            case CompatibilityGrade.B:
                CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(255, 251, 235));
                CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 211, 77));
                CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14));
                break;
            case CompatibilityGrade.C:
                CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(255, 247, 237));
                CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(253, 186, 116));
                CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(154, 52, 18));
                break;
            default:
                CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242));
                CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 165, 165));
                CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27));
                break;
        }
    }

    private void OnCompatDetailClick(object sender, RoutedEventArgs e)
    {
        if (_lastCompatReport == null)
            RefreshQuickCompatibilityBanner();
        if (_lastCompatReport == null)
        {
            MessageBox.Show(L.T("gui.mw.compat.msg_select_target"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new CompatibilityReportWindow(_lastCompatReport, () => RunExactCompatEvaluationAsync(openDialogWhenDone: false), RequestTaskCancellation)
        {
            Owner = this
        };
        dlg.ShowDialog();
        if (dlg.CurrentReport != null)
            UpdateCompatibilityBanner(dlg.CurrentReport);
    }

    private async void OnCompatExactEvalClick(object sender, RoutedEventArgs e)
    {
        await RunExactCompatEvaluationAsync(openDialogWhenDone: true);
    }

    private async Task<CompatibilityReport?> RunExactCompatEvaluationAsync(bool openDialogWhenDone)
    {
        var recipe = (SynthRecipeCombo.SelectedItem as RecipeChoice)?.Recipe;
        if (recipe == null)
        {
            MessageBox.Show(L.T("gui.mw.compat.msg_select_or_import"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        string packPath = PackPathBox.Text.Trim();
        string packPwd = GetSynthPackPassword();
        ReuseMode reuseMode = ReadReuseModeFromCombo(SynthReuseModeCombo);
        bool includeInf = IncludeInfantryCheck.IsChecked == true;
        var synthOptGroups = GetSynthOptionalGroups();
        int maxParallel = ReadParallelism(SynthParallelCombo);
        var clientDirs = CollectEffectiveCompatClientDirs();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.compat.op_name"), sw);

        try
        {
            using IObjectProvider provider = !string.IsNullOrEmpty(packPath) && WtPackVolumeResolver.Exists(packPath)
                ? WtPackReader.Open(packPath, packPwd)
                : NullObjectProvider.Instance;

            if (recipe == null)
                throw new InvalidOperationException(L.T("gui.mw.compat.msg_select_or_import"));

            var donorPool = new DonorPool();
            string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
            foreach (string d in clientDirs)
            {
                Log(L.F("gui.mw.compat.log_scan", d));
                await donorPool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFile, maxParallelism: maxParallel, progress: progress, ct: ct);
            }

            var report = await Task.Run(() => CompatibilityEvaluator.EvaluateExact(
                donorPool,
                recipe,
                provider,
                requestedSynthReuseMode: reuseMode,
                includeOptionalInfantry: includeInf,
                enabledOptionalGroups: synthOptGroups), ct);

            UpdateCompatibilityBanner(report);
            Log(L.F("gui.mw.compat.log_done", sw.Elapsed.TotalSeconds, report.BannerSummary));
            foreach (string rec in report.Recommendations)
                Log(L.F("gui.mw.compat.log_rec", rec));

            if (openDialogWhenDone)
            {
                EndOperation(sw);
                var dlg = new CompatibilityReportWindow(report, () => RunExactCompatEvaluationAsync(openDialogWhenDone: false), RequestTaskCancellation)
                {
                    Owner = this
                };
                dlg.ShowDialog();
                if (dlg.CurrentReport != null)
                    UpdateCompatibilityBanner(dlg.CurrentReport);
            }
            return report;
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.compat.log_cancelled"));
            return null;
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.compat.log_failed", ex.Message));
            MessageBox.Show(L.F("gui.mw.compat.msg_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
        finally
        {
            EndOperation(sw);
        }
    }

    private static CompressionLevel ReadCompressionLevel(ComboBox combo)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "optimal" => CompressionLevel.Optimal,
                "none" => CompressionLevel.NoCompression,
                _ => CompressionLevel.Fastest
            };
        }
        return CompressionLevel.Fastest;
    }

    private static int ReadParallelism(ComboBox? combo)
    {
        if (combo?.SelectedItem is ComboBoxItem item && item.Tag is string tag && int.TryParse(tag, out int n))
            return n;
        return 0;
    }

    private static DiffRetentionSelection? CloneAndAugmentSelection(
        DiffRetentionSelection? baseSel,
        DiffScanContext context,
        string? patternText,
        bool keepAllDeleted = false,
        bool cleanAllLocalExtra = false)
    {
        var patterns = DiffFileManager.ParsePatterns(patternText);
        if (baseSel == null && patterns.Count == 0 && !keepAllDeleted && !cleanAllLocalExtra)
            return null;

        var sel = new DiffRetentionSelection
        {
            ExcludedRelPaths = baseSel != null ? new HashSet<string>(baseSel.ExcludedRelPaths, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase),
            KeepLocalRelPaths = baseSel != null ? new HashSet<string>(baseSel.KeepLocalRelPaths, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase),
            ForceIncludeOptionalRelPaths = baseSel != null ? new HashSet<string>(baseSel.ForceIncludeOptionalRelPaths, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase),
            DeleteLocalExtraRelPaths = baseSel != null ? new HashSet<string>(baseSel.DeleteLocalExtraRelPaths, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase),
            CarryOverLocalRelPaths = baseSel != null ? new HashSet<string>(baseSel.CarryOverLocalRelPaths, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase),
            KeepAllDeletedFiles = keepAllDeleted || (baseSel?.KeepAllDeletedFiles == true),
            CleanAllLocalExtraFiles = cleanAllLocalExtra || (baseSel?.CleanAllLocalExtraFiles == true),
            TotalScannedDiffCount = baseSel?.TotalScannedDiffCount ?? 0,
            HasExplicitFileChoices = baseSel?.HasExplicitFileChoices == true
        };

        if (context == DiffScanContext.WopUpgradeMigration)
            sel.KeepPatterns = patterns;
        else
            sel.ExcludePatterns = patterns;

        return sel;
    }

    private DiffRetentionSelection? BuildSynthDiffSelection() => CloneAndAugmentSelection(
        _synthDiffSelection,
        DiffScanContext.WopUpgradeMigration,
        SynthKeepPatternBox?.Text,
        keepAllDeleted: SynthKeepDeletedCheck?.IsChecked == true,
        cleanAllLocalExtra: SynthCleanExtraCheck?.IsChecked == true);

    private DiffRetentionSelection? BuildPackDiffSelection() => CloneAndAugmentSelection(
        _packDiffSelection,
        DiffScanContext.OnlinePackCreation,
        PackExcludePatternBox?.Text);

    private DiffRetentionSelection? BuildDeltaDiffSelection() => CloneAndAugmentSelection(
        _deltaDiffSelection,
        DiffScanContext.DeltaPackCreation,
        DeltaExcludePatternBox?.Text,
        keepAllDeleted: DeltaKeepDeletedCheck?.IsChecked == true);

    private DiffRetentionSelection? BuildMigrateDiffSelection() => CloneAndAugmentSelection(
        _migrateDiffSelection,
        DiffScanContext.WopUpgradeMigration,
        MigrateKeepPatternBox?.Text,
        keepAllDeleted: MigrateKeepDeletedCheck?.IsChecked == true,
        cleanAllLocalExtra: MigrateCleanExtraCheck?.IsChecked == true);

    private SaveInheritanceOptions BuildSynthSaveOptions(string? fallbackSourceWop)
    {
        string tag = (SaveModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "None";
        string customSrc = SynthSaveSourceBox?.Text?.Trim() ?? "";
        var mode = tag switch
        {
            "Inherit" or "InheritBackup" => !string.IsNullOrWhiteSpace(customSrc)
                ? SaveInheritanceMode.InheritFromCustomDir
                : SaveInheritanceMode.InheritFromSourceWop,
            "StarterEmpty" => SaveInheritanceMode.TemplateStarterEmpty,
            "FullUnlock" => SaveInheritanceMode.TemplateFullUnlock,
            _ => SaveInheritanceMode.None
        };

        return new SaveInheritanceOptions
        {
            Mode = mode,
            CustomSourcePath = !string.IsNullOrWhiteSpace(customSrc) ? customSrc : fallbackSourceWop,
            BackupBeforeInPlaceUpgrade = tag == "InheritBackup",
            InheritClientConfigBlk = SynthInheritConfigCheck?.IsChecked == true,
            InheritModDirectory = SynthInheritModCheck?.IsChecked == true,
            InheritOfflineNativeSaves = true,
            OverwriteExistingAccounts = SynthOverwriteSaveCheck?.IsChecked == true,
            SelectedAccounts = _synthSelectedSaveAccounts
        };
    }

    private SaveInheritanceOptions BuildMigrateSaveOptions()
    {
        string tag = (MigrateSaveInheritCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "InheritSource";
        var mode = tag switch
        {
            "InheritSource" or "InheritSourceWithBackup" => SaveInheritanceMode.InheritFromSourceWop,
            "InheritCustom" => SaveInheritanceMode.InheritFromCustomDir,
            "StarterEmpty" => SaveInheritanceMode.TemplateStarterEmpty,
            "FullUnlock" => SaveInheritanceMode.TemplateFullUnlock,
            _ => SaveInheritanceMode.None
        };

        return new SaveInheritanceOptions
        {
            Mode = mode,
            CustomSourcePath = MigrateCustomSaveSourceBox?.Text?.Trim(),
            BackupBeforeInPlaceUpgrade = tag == "InheritSourceWithBackup",
            InheritClientConfigBlk = MigrateInheritConfigCheck?.IsChecked == true,
            InheritModDirectory = MigrateInheritModCheck?.IsChecked == true,
            InheritOfflineNativeSaves = true,
            OverwriteExistingAccounts = MigrateOverwriteSaveCheck?.IsChecked == true,
            SelectedAccounts = _migrateSelectedSaveAccounts
        };
    }

    private static string FormatSaveInheritanceSummary(SaveInheritanceResult? res)
    {
        if (res == null || res.Mode == SaveInheritanceMode.None) return "";

        var lines = new List<string>();
        if (!string.IsNullOrEmpty(res.BackupDirectory))
            lines.Add(L.F("gui.mw.save.backed_up", res.BackupDirectory));

        if (res.TemplateResult != null)
        {
            if (res.TemplateResult.SkippedBecauseExists)
                lines.Add(L.F("gui.mw.save.exists_skip", res.TemplateResult.AccountName));
            else
            {
                string label = res.TemplateResult.Mode == SaveTemplateMode.StarterEmpty ? L.T("gui.mw.save.tpl_starter") : L.T("gui.mw.save.tpl_full");
                lines.Add(L.F("gui.mw.save.tpl_created", label, res.TemplateResult.AccountName));
            }
        }
        else if (res.WasInPlacePreserved)
        {
            string accText = res.InheritedAccounts.Count > 0 ? string.Join(", ", res.InheritedAccounts) : L.T("gui.mw.save.current_dir");
            lines.Add(L.F("gui.mw.save.inplace_preserved", accText));
        }
        else
        {
            if (res.InheritedAccounts.Count > 0)
                lines.Add(L.F("gui.mw.save.inherited", string.Join(", ", res.InheritedAccounts), res.FilesCopied, Hashing.FormatBytes(res.BytesCopied)));
            if (res.SkippedExistingAccounts.Count > 0)
                lines.Add(L.F("gui.mw.save.skipped_existing", string.Join(", ", res.SkippedExistingAccounts)));
            var extras = new List<string>();
            if (res.CopiedConfigBlk) extras.Add("config.blk");
            if (res.CopiedNativeSaveFiles > 0) extras.Add(L.F("gui.mw.save.extra_native", res.CopiedNativeSaveFiles));
            if (res.CopiedModFiles > 0) extras.Add(L.F("gui.mw.save.extra_mod", res.CopiedModFiles));
            if (extras.Count > 0)
                lines.Add(L.F("gui.mw.save.extra_line", string.Join(WtSynthLocalization.ListSeparator, extras)));
            if (res.InheritedAccounts.Count == 0 && res.SkippedExistingAccounts.Count == 0 && res.FilesCopied == 0)
                lines.Add(L.T("gui.mw.save.none_found"));
        }

        return lines.Count > 0 ? "\n" + string.Join("\n", lines) : "";
    }

    private static void RefreshSaveAccountsHint(string? path, TextBlock? hintBlock)
    {
        if (hintBlock == null) return;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            hintBlock.Text = "";
            return;
        }
        try
        {
            var accounts = SaveInheritanceManager.ListSaveAccounts(path);
            if (accounts.Count == 0)
            {
                hintBlock.Text = L.T("gui.mw.save.hint_none");
                hintBlock.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }
            else
            {
                string names = string.Join(", ", accounts.Take(3).Select(a => a.AccountName));
                if (accounts.Count > 3) names += L.F("gui.mw.save.hint_more", accounts.Count);
                hintBlock.Text = L.F("gui.mw.save.hint_fmt", accounts.Count, names);
                hintBlock.Foreground = new SolidColorBrush(Color.FromRgb(15, 118, 110));
                hintBlock.ToolTip = string.Join("\n", accounts.Select(a => L.F("gui.mw.save.tooltip_row", a.AccountName, a.FileCount, Hashing.FormatBytes(a.TotalBytes))));
            }
        }
        catch
        {
            hintBlock.Text = "";
        }
    }

    private void OnSynthSaveModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SynthSaveSourcePanel == null || SynthSaveSourceLabel == null || SynthSaveSourceBtn == null) return;
        string tag = (SaveModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "None";
        bool isInherit = tag is "Inherit" or "InheritBackup";
        var vis = isInherit ? Visibility.Visible : Visibility.Collapsed;
        SynthSaveSourceLabel.Visibility = vis;
        SynthSaveSourcePanel.Visibility = vis;
        SynthSaveSourceBtn.Visibility = vis;

        if (isInherit && string.IsNullOrWhiteSpace(SynthSaveSourceBox.Text))
        {
            string? autoWop = _donors.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "Save")))
                ?? (Directory.Exists(Path.Combine(TargetDirBox.Text.Trim(), "Save")) ? TargetDirBox.Text.Trim() : null);
            if (!string.IsNullOrEmpty(autoWop))
                SynthSaveSourceBox.Text = autoWop;
        }
        RefreshSaveAccountsHint(
            !string.IsNullOrWhiteSpace(SynthSaveSourceBox.Text) ? SynthSaveSourceBox.Text.Trim() : TargetDirBox.Text.Trim(),
            SynthSaveAccountsHint);
    }

    private void OnSynthSaveSourceChanged(object sender, TextChangedEventArgs e)
    {
        _synthSelectedSaveAccounts = null;
        RefreshSaveAccountsHint(SynthSaveSourceBox.Text.Trim(), SynthSaveAccountsHint);
    }

    private void OnBrowseSynthSaveSource(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.browse_save_source") };
        if (dlg.ShowDialog() == true)
            SynthSaveSourceBox.Text = dlg.FolderName;
    }

    private void OnSynthSelectSaveAccountsClick(object sender, RoutedEventArgs e)
    {
        string? src = !string.IsNullOrWhiteSpace(SynthSaveSourceBox.Text)
            ? SynthSaveSourceBox.Text.Trim()
            : (_donors.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "Save"))) ?? TargetDirBox.Text.Trim());
        if (string.IsNullOrWhiteSpace(src) || !Directory.Exists(src))
        {
            MessageBox.Show(L.T("gui.mw.msg.select_save_src"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var accounts = SaveInheritanceManager.ListSaveAccounts(src);
        if (accounts.Count == 0)
        {
            MessageBox.Show(L.F("gui.mw.msg.no_save_accounts", src), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveAccountSelectionWindow(src, accounts, _synthSelectedSaveAccounts) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _synthSelectedSaveAccounts = dlg.SelectedAccounts;
            SynthSaveAccountsHint.Text = _synthSelectedSaveAccounts == null
                ? L.F("gui.mw.save.selected_all", accounts.Count)
                : L.F("gui.mw.save.selected_part", _synthSelectedSaveAccounts.Count, accounts.Count);
            Log(L.F("gui.mw.log.synth_save_acct", SynthSaveAccountsHint.Text));
        }
    }

    private async void OnSynthScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenSynthDiffDialogAsync();

    private async Task<bool> TryOpenSynthDiffDialogAsync()
    {
        string packPath = PackPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(packPath) || !WtPackVolumeResolver.Exists(packPath))
        {
            MessageBox.Show(L.T("gui.mw.synth.msg_need_pack"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        string targetDir = TargetDirBox.Text.Trim();
        string? wopDir = (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(Path.Combine(targetDir, "client")))
            ? targetDir
            : _donors.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "client")));

        if (string.IsNullOrWhiteSpace(wopDir) || !Directory.Exists(wopDir))
        {
            MessageBox.Show(L.T("gui.mw.synth.msg_need_existing_wop"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        string packPwd = GetSynthPackPassword();
        var synthOptGroups = GetSynthOptionalGroups();
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.scan_synth_diff"), sw);
        try
        {
            Log(L.F("gui.mw.log.scanning_diff", wopDir, Path.GetFileName(packPath)));
            var scan = await DiffFileManager.ScanUpgradeMigrationDiffsAsync(
                wopDir,
                packPath,
                includeOptionalInfantry: IncludeInfantryCheck.IsChecked == true,
                packPassword: packPwd,
                previousSelection: _synthDiffSelection,
                keepPatternText: SynthKeepPatternBox.Text,
                keepAllDeleted: SynthKeepDeletedCheck.IsChecked == true,
                cleanAllLocalExtra: SynthCleanExtraCheck.IsChecked == true,
                maxParallelism: ReadParallelism(SynthParallelCombo),
                progress: progress,
                ct: ct,
                enabledOptionalGroups: synthOptGroups);

            EndOperation(sw);

            var dlg = new DiffSelectionWindow(scan, SynthKeepPatternBox.Text) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                if (dlg.ShouldSyncWildcardBack)
                    SynthKeepPatternBox.Text = dlg.ResultWildcardPattern;

                _synthDiffSelection = DiffFileManager.BuildSelectionFromEntries(
                    DiffScanContext.WopUpgradeMigration,
                    dlg.ResultEntries,
                    excludeOrKeepPatternText: SynthKeepPatternBox.Text,
                    keepAllDeleted: SynthKeepDeletedCheck.IsChecked == true,
                    cleanAllLocalExtra: SynthCleanExtraCheck.IsChecked == true);
                SynthEnableDiffReviewCheck.IsChecked = true;
                string summary = _synthDiffSelection.FormatSummary(DiffScanContext.WopUpgradeMigration);
                SynthDiffSummaryText.Text = summary;
                Log(L.F("gui.mw.log.diff_custom", summary));
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.diff_cancelled"));
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.diff_failed", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.diff_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            EndOperation(sw);
        }
    }

    private void OnSynthResetDiffsClick(object sender, RoutedEventArgs e)
    {
        _synthDiffSelection = null;
        SynthEnableDiffReviewCheck.IsChecked = false;
        SynthKeepDeletedCheck.IsChecked = false;
        SynthCleanExtraCheck.IsChecked = false;
        SynthKeepPatternBox.Text = "";
        SynthDiffSummaryText.Text = L.T("gui.synth.adv.diff_default");
        Log(L.T("gui.mw.log.synth_diff_reset"));
    }

    private async void OnPlanClick(object sender, RoutedEventArgs e) => await RunPlanOrSynthesizeAsync(execute: false);
    private async void OnSynthesizeClick(object sender, RoutedEventArgs e) => await RunPlanOrSynthesizeAsync(execute: true, allowSkipMissingButton: false);
    private async void OnSynthesizeSkipMissingClick(object sender, RoutedEventArgs e) => await RunPlanOrSynthesizeAsync(execute: true, allowSkipMissingButton: true);

    private bool TryResolveMissingSkipPolicy(
        int missingCount,
        long missingBytes,
        int coreMissingCount,
        long coreMissingBytes,
        IEnumerable<string> sampleMissing,
        IEnumerable<string> sampleCoreMissing,
        bool skipMissingButtonClicked,
        out MissingSkipPolicy resolvedPolicy)
    {
        resolvedPolicy = MissingSkipPolicy.Disallow;
        if (missingCount <= 0)
            return true;

        string formatList(IEnumerable<string> items) =>
            string.Join(Environment.NewLine, items.Take(8).Select(s => "  • " + s));

        if (!skipMissingButtonClicked)
        {
            if (coreMissingCount > 0)
            {
                _operationResult = L.T("gui.mw.op.res_missing");
                MessageBox.Show(
                    L.F("gui.mw.missing.core_blocked_body",
                        missingCount, Hashing.FormatBytes(missingBytes),
                        coreMissingCount, Hashing.FormatBytes(coreMissingBytes),
                        formatList(sampleCoreMissing)),
                    L.T("gui.mw.missing.core_blocked_title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return false;
            }

            var nonCoreConfirm = MessageBox.Show(
                L.F("gui.mw.missing.noncore_prompt_body",
                    missingCount, Hashing.FormatBytes(missingBytes),
                    formatList(sampleMissing)),
                L.T("gui.mw.missing.noncore_prompt_title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (nonCoreConfirm != MessageBoxResult.Yes)
            {
                _operationResult = L.T("gui.mw.op.res_missing");
                return false;
            }

            resolvedPolicy = MissingSkipPolicy.AllowNonCoreOnly;
            return true;
        }

        if (coreMissingCount > 0)
        {
            var forceConfirm = MessageBox.Show(
                L.F("gui.mw.missing.core_force_body",
                    missingCount, Hashing.FormatBytes(missingBytes),
                    coreMissingCount, Hashing.FormatBytes(coreMissingBytes),
                    formatList(sampleCoreMissing)),
                L.T("gui.mw.missing.core_force_title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (forceConfirm != MessageBoxResult.Yes)
            {
                _operationResult = L.T("gui.common.cancelled");
                return false;
            }

            resolvedPolicy = MissingSkipPolicy.AllowAll;
            return true;
        }

        resolvedPolicy = MissingSkipPolicy.AllowNonCoreOnly;
        return true;
    }

    private void LogSkippedMissingSummary(IReadOnlyList<SkippedMissingFileRecord> skipped)
    {
        if (skipped.Count == 0) return;
        int coreCount = skipped.Count(s => s.IsCore);
        long totalBytes = skipped.Sum(s => s.Size);
        Log(L.F("gui.mw.log.skipped_missing_summary", skipped.Count, Hashing.FormatBytes(totalBytes), coreCount));
        foreach (var item in skipped.Take(20))
            Log($"  [skip-missing] {(item.IsCore ? "[CORE] " : "")}{item.RelPath} ({Hashing.FormatBytes(item.Size)})");
    }

    private async Task RunPlanOrSynthesizeAsync(bool execute, ISet<string>? onlyPaths = null, string? overrideTarget = null, RecipeDocument? overrideRecipe = null, bool allowSkipMissingButton = false)
    {
        string packPath = PackPathBox.Text.Trim();
        string packPwd = GetSynthPackPassword();
        var recipe = overrideRecipe ?? (SynthRecipeCombo.SelectedItem as RecipeChoice)?.Recipe;
        if (recipe == null && (string.IsNullOrWhiteSpace(packPath) || !WtPackVolumeResolver.Exists(packPath)))
        {
            MessageBox.Show(L.T("gui.mw.compat.msg_select_or_import"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string targetDir = overrideTarget ?? TargetDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            MessageBox.Show(L.T("gui.mw.msg.need_target_dir"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // If user checked diff review before executing and hasn't reviewed yet, open the diff dialog before executing
        if (execute && onlyPaths == null && SynthEnableDiffReviewCheck?.IsChecked == true && _synthDiffSelection == null)
        {
            bool hasExistingWop = Directory.Exists(Path.Combine(targetDir, "client"))
                || _donors.Any(d => Directory.Exists(Path.Combine(d, "client")));
            if (hasExistingWop && !string.IsNullOrEmpty(packPath) && WtPackVolumeResolver.Exists(packPath))
            {
                if (!await TryOpenSynthDiffDialogAsync())
                    return;
            }
        }

        ReuseMode reuseMode = ReadReuseModeFromCombo(SynthReuseModeCombo);
        bool includeInf = IncludeInfantryCheck.IsChecked == true;
        var synthOptGroups = GetSynthOptionalGroups();
        bool forceCopy = ForceCopyCheck.IsChecked == true;
        bool overwriteCfg = OverwriteConfigCheck.IsChecked == true;
        bool verifySha = SynthVerifyShaCheck?.IsChecked != false;
        int maxParallel = ReadParallelism(SynthParallelCombo);
        var synthDiffSelection = BuildSynthDiffSelection();
        var donors = _donors.ToList();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(
            onlyPaths != null ? L.T("gui.mw.op.repair") : execute ? L.T("gui.mw.op.synth") : L.T("gui.mw.op.plan_synth"),
            sw);

        try
        {
            using IObjectProvider provider = !string.IsNullOrEmpty(packPath) && WtPackVolumeResolver.Exists(packPath)
                ? WtPackReader.Open(packPath, packPwd)
                : NullObjectProvider.Instance;

            if (provider is WtPackReader openedPack)
            {
                var embedded = openedPack.GetEmbeddedRecipes();
                if (recipe == null && embedded.Count > 0)
                {
                    recipe = embedded[0];
                    var existingChoice = _recipes.FirstOrDefault(x => x.Recipe.RecipeId == recipe.RecipeId && x.Recipe.WopVersion == recipe.WopVersion && x.SourceKind == RecipeSourceKind.PackEmbedded);
                    if (existingChoice == null)
                    {
                        existingChoice = new RecipeChoice { Recipe = recipe, SourceKind = RecipeSourceKind.PackEmbedded };
                        _recipes.Insert(0, existingChoice);

                    }
                    SynthRecipeCombo.SelectedItem = existingChoice;
                }
            }

            // Seamless WOP Upgrade / Downgrade path right inside Tab 1!
            if (onlyPaths == null && provider is WtPackReader deltaReader && deltaReader.PackKind == PackKind.WopDeltaPatch)
            {
                var deltaPool = new DonorPool();
                string cacheFileDelta = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
                bool targetHasWop = Directory.Exists(Path.Combine(targetDir, "client"));
                if (targetHasWop)
                {
                    Log(L.F("gui.mw.log.target_has_wop", targetDir));
                    await deltaPool.AddDonorDirectoryAsync(targetDir, label: "target_wop", maxParallelism: maxParallel, progress: progress, ct: ct);
                }
                foreach (string d in donors)
                {
                    if (Path.GetFullPath(d).Equals(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
                    Log(L.F("gui.mw.log.scanning_aux_donor", d));
                    await deltaPool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFileDelta, maxParallelism: maxParallel, progress: progress, ct: ct);
                }

                string baseWopDir = targetHasWop ? targetDir : (donors.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "client"))) ?? donors.FirstOrDefault() ?? targetDir);
                var saveOpts = BuildSynthSaveOptions(baseWopDir);

                var mPlan = await Task.Run(() => WopDeltaEngine.BuildMigrationPlan(
                    deltaReader, deltaPool, baseWopDir, targetDir,
                    includeOptionalInfantry: includeInf,
                    forceCopy: forceCopy,
                    overwriteUserInit: overwriteCfg,
                    diffSelection: synthDiffSelection,
                    saveOptions: saveOpts,
                    enabledOptionalGroups: synthOptGroups), ct);

                string mModeStr = mPlan.IsInPlace ? L.T("gui.mw.mig.mode_inplace_long") : L.F("gui.mw.mig.mode_side_by_side", mPlan.TargetDirectory);
                string advNote = (mPlan.KeptLocalOverrideCount > 0 || mPlan.SkippedAddedCount > 0 || mPlan.ExtraFilesToCarryOver.Count > 0)
                    ? L.F("gui.mw.mig.adv_note_synth", mPlan.KeptLocalOverrideCount, mPlan.SkippedAddedCount, mPlan.ExtraFilesToCarryOver.Count)
                    : "";
                string mSummary = L.F("gui.mw.synth.delta_summary",
                    mModeStr,
                    mPlan.ExpectedSourceVersion ?? L.T("gui.mw.mig.current_ver"),
                    mPlan.TargetWopVersion,
                    mPlan.KeepInPlaceCount,
                    mPlan.ReuseHardlinkCount,
                    Hashing.FormatBytes(mPlan.ReuseHardlinkBytes),
                    mPlan.ExtractCount,
                    Hashing.FormatBytes(mPlan.ExtractBytes),
                    mPlan.FilesToDelete.Count,
                    mPlan.SkipOptionalCount,
                    mPlan.MissingCount,
                    Hashing.FormatBytes(mPlan.MissingBytes),
                    advNote);

                PlanSummaryText.Text = mSummary;
                Log(mSummary);
                foreach (string hint in mPlan.CopyDiagnostics?.FormatHints() ?? []) Log(hint);
                foreach (string missing in Synthesizer.DescribeMissing(mPlan.FileItems).Take(5))
                    Log(missing);

                if (!execute)
                {
                    if (mPlan.MissingCount > 0)
                        Log(L.F("gui.mw.synth.delta_plan_warn", mPlan.MissingCount));
                    else
                        Log(L.T("gui.mw.synth.delta_plan_ok"));
                    return;
                }

                if (!TryResolveMissingSkipPolicy(
                    mPlan.MissingCount, mPlan.MissingBytes,
                    mPlan.CoreMissingCount, mPlan.CoreMissingBytes,
                    Synthesizer.DescribeMissing(mPlan.FileItems),
                    Synthesizer.DescribeCoreMissing(mPlan.FileItems),
                    allowSkipMissingButton,
                    out var mSkipPolicy))
                {
                    return;
                }

                if (mPlan.IsInPlace)
                {
                    string backupLine = saveOpts.BackupBeforeInPlaceUpgrade ? L.T("gui.mw.synth.delta_backup_line") : "";
                    var confirm = MessageBox.Show(
                        L.F("gui.mw.synth.delta_confirm_body", mPlan.TargetDirectory, mPlan.TargetWopVersion, mPlan.ExtractCount, mPlan.FilesToDelete.Count, backupLine),
                        L.T("gui.mw.synth.delta_confirm_title"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (confirm != MessageBoxResult.Yes)
                    {
                        _operationResult = L.T("gui.common.cancelled");
                        return;
                    }
                }

                InvalidateVerifyResultsForTarget(mPlan.TargetDirectory);
                Log(L.F("gui.mw.log.delta_exec_start", mModeStr, mPlan.TargetDirectory));
                var mRes = await WopDeltaEngine.ApplyMigrationAsync(
                    mPlan,
                    deltaReader,
                    maxParallelism: maxParallel,
                    verifyExtractedSha256: verifySha,
                    saveTemplateAssembly: Assembly.GetExecutingAssembly(),
                    progress: progress,
                    ct: ct,
                    createRestorePoint: SynthRestorePointCheck.IsChecked == true,
                    missingSkipPolicy: mSkipPolicy);

                Log(L.F("gui.mw.log.delta_exec_done", mRes.ElapsedSeconds, mRes.TargetWopVersion, mRes.KeptUnchangedCount, mRes.HardlinkedCount, mRes.ExtractedCount, mRes.DeletedCount) +
                    (mRes.CarriedOverExtraCount > 0 ? L.F("gui.mw.log.delta_carried_extra", mRes.CarriedOverExtraCount) : ""));
                LogSkippedMissingSummary(mRes.SkippedMissingFiles);

                string mSaveNote = FormatSaveInheritanceSummary(mRes.SaveResult);
                if (!string.IsNullOrEmpty(mSaveNote))
                    Log(mSaveNote.Trim());
                string mSkippedNote = mRes.SkippedMissingCount > 0
                    ? L.F("gui.mw.done.skipped_missing_note", mRes.SkippedMissingCount, Hashing.FormatBytes(mRes.SkippedMissingBytes), mRes.SkippedCoreMissingCount)
                    : "";

                PrepareVerification(mRes.TargetDirectory, deltaReader.GetEmbeddedRecipes().FirstOrDefault());
                await ShowRecoveryCompletionAsync(mRes.TargetDirectory, mRes.RestorePointId,
                    L.F("gui.mw.synth.delta_done_body", mRes.ElapsedSeconds, mModeStr, mRes.TargetWopVersion, mRes.TargetDirectory, mRes.ExtractedCount, mRes.DeletedCount, mSaveNote + mSkippedNote),
                    L.T("gui.mw.synth.delta_done_title"));
                return;
            }

            if (recipe == null)
                throw new InvalidOperationException(L.T("gui.mw.compat.msg_select_or_import"));

            var donorPool = new DonorPool();
            bool skipDonorScan = reuseMode == ReuseMode.AbsoluteCompatibilityStandalone
                && provider is WtPackReader absReader
                && absReader.PackReuseMode == ReuseMode.AbsoluteCompatibilityStandalone
                && onlyPaths == null;

            if (skipDonorScan)
            {
                Log(L.T("gui.mw.log.abs_skip_donor"));
            }
            else
            {
                string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
                foreach (string d in donors)
                {
                    Log(L.F("gui.mw.log.scanning_donor", d));
                    await donorPool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFile, maxParallelism: maxParallel, progress: progress, ct: ct);
                }
            }

            var plan = await Task.Run(() => Synthesizer.BuildPlan(
                recipe, donorPool, provider, targetDir,
                reuseMode: reuseMode,
                includeOptionalInfantry: includeInf,
                forceCopy: forceCopy,
                overwriteExistingUserInit: overwriteCfg,
                onlyPaths: onlyPaths,
                diffSelection: synthDiffSelection,
                enabledOptionalGroups: synthOptGroups), ct);

            var exactCompat = await Task.Run(() => CompatibilityEvaluator.EvaluateExact(
                donorPool, recipe, provider, reuseMode, includeInf, synthOptGroups), ct);
            UpdateCompatibilityBanner(exactCompat);

            string modeName = Classification.GetReuseModeDisplayName(reuseMode);
            string fallbackNote = plan.CompatFallbackToDonorCount > 0
                ? L.F("gui.mw.synth.compat_fallback", plan.CompatFallbackToDonorCount)
                : "";

            string summary = L.F("gui.mw.synth.plan_summary",
                plan.WopVersion,
                modeName,
                plan.HardlinkCount,
                Hashing.FormatBytes(plan.HardlinkBytes),
                plan.ContentRecoveredCount,
                Hashing.FormatBytes(plan.ContentRecoveredBytes),
                plan.CopyCount,
                Hashing.FormatBytes(plan.CopyBytes),
                plan.ExtractCount,
                Hashing.FormatBytes(plan.ExtractBytes),
                plan.SkipOptionalCount,
                plan.MissingCount,
                Hashing.FormatBytes(plan.MissingBytes),
                Hashing.FormatBytes(plan.EstimatedDiskBytesNeeded),
                fallbackNote);

            PlanSummaryText.Text = summary;
            Log(summary);
            foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Log(hint);
            foreach (string missing in Synthesizer.DescribeMissing(plan.Items).Take(5))
                Log(missing);

            if (!execute)
            {
                if (plan.MissingCount > 0)
                    Log(L.F("gui.mw.synth.plan_warn_missing", plan.MissingCount));
                else
                    Log(L.T("gui.mw.synth.plan_ok"));
                return;
            }

            if (!TryResolveMissingSkipPolicy(
                plan.MissingCount, plan.MissingBytes,
                plan.CoreMissingCount, plan.CoreMissingBytes,
                Synthesizer.DescribeMissing(plan.Items),
                Synthesizer.DescribeCoreMissing(plan.Items),
                allowSkipMissingButton,
                out var synthSkipPolicy))
            {
                return;
            }

            Log(L.F("gui.mw.log.synth_start", onlyPaths != null ? L.T("gui.mw.synth.action_repair") : L.T("gui.mw.synth.action_synth"), modeName, targetDir));
            InvalidateVerifyResultsForTarget(plan.TargetDirectory);
            string? fallbackWop = donors.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "Save")));
            var synthSaveOptions = onlyPaths == null ? BuildSynthSaveOptions(fallbackWop) : null;
            var res = await Synthesizer.ExecuteAsync(
                plan,
                provider,
                verifyExtractedSha256: verifySha,
                maxParallelism: maxParallel,
                progress: progress,
                ct: ct,
                createRestorePoint: SynthRestorePointCheck.IsChecked == true,
                saveOptions: synthSaveOptions,
                saveSource: fallbackWop,
                saveTemplateAssembly: Assembly.GetExecutingAssembly(),
                missingSkipPolicy: synthSkipPolicy);
            Log(L.F("gui.mw.log.synth_done", res.ElapsedSeconds, res.HardlinkedCount, res.PreservedHardlinkCount, res.CopiedCount, res.ExtractedCount, res.SkippedOptionalCount));
            LogSkippedMissingSummary(res.SkippedMissingFiles);

            string saveNote = FormatSaveInheritanceSummary(res.SaveResult);
            if (!string.IsNullOrEmpty(saveNote)) Log(saveNote.Trim());
            string skippedNote = res.SkippedMissingCount > 0
                ? L.F("gui.mw.done.skipped_missing_note", res.SkippedMissingCount, Hashing.FormatBytes(res.SkippedMissingBytes), res.SkippedCoreMissingCount)
                : "";

            PrepareVerification(res.TargetDirectory, recipe);
            await ShowRecoveryCompletionAsync(res.TargetDirectory, res.RestorePointId,
                L.F("gui.mw.synth.done_body",
                    onlyPaths != null ? L.T("gui.mw.synth.action_repair") : L.T("gui.mw.synth.action_synth_short"),
                    res.ElapsedSeconds, res.WopVersion, modeName, res.TargetDirectory, res.HardlinkedCount, res.ExtractedCount, saveNote + skippedNote),
                L.T("gui.mw.msg.success_title"));
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.op_cancelled"));
        }
        catch (WtPackPasswordException pex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.pwd_error_fmt", pex.Message));
            MessageBox.Show(pex.Message, L.T("gui.mw.pwd.err_title"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.error_fmt", ex.Message));
            MessageBox.Show(ex.Message, L.T("gui.mw.msg.exec_failed_title"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== SUB-TAB 2.1: CREATE FULL ONLINE SYNTHESIS .WTPACK ====================

    private void OnPackAddWop(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.pack_add_wop") };
        if (dlg.ShowDialog() == true && !_packWops.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(Path.Combine(dlg.FolderName, "client")))
            {
                MessageBox.Show(L.T("gui.mw.msg.invalid_wop_dir"), L.T("gui.mw.msg.invalid_dir_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _packWops.Add(dlg.FolderName);
            _packCachedSources = null;
            if (string.IsNullOrWhiteSpace(PackOutputPathBox.Text))
            {
                string modeSuffix = Classification.GetReuseModeFileSuffix(ReadReuseModeFromCombo(PackReuseModeCombo));
                PackOutputPathBox.Text = Path.Combine(AppContext.BaseDirectory, $"wop_pack_{modeSuffix}.wtpack");
            }
            Log(L.F("gui.mw.log.added_wop_src", dlg.FolderName));
        }
    }

    private void OnPackRemoveWop(object sender, RoutedEventArgs e)
    {
        if (PackWopListBox.SelectedItem is string s)
        {
            _packWops.Remove(s);
            _packCachedSources = null;
        }
    }

    private void OnPackAutoDiscoverOnline(object sender, RoutedEventArgs e)
    {
        var dirs = DonorPool.AutoDiscoverWarThunderDirectories();
        int added = 0;
        foreach (string d in dirs)
        {
            if (!_packReferences.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                _packReferences.Add(d);
                added++;
            }
        }
        Log(L.F("gui.mw.log.auto_online_refs", added));
    }

    private void OnPackAddOnline(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.pack_add_online") };
        if (dlg.ShowDialog() == true && !_packReferences.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _packReferences.Add(dlg.FolderName);
            Log(L.F("gui.mw.log.added_online_ref", dlg.FolderName));
        }
    }

    private void OnPackRemoveOnline(object sender, RoutedEventArgs e)
    {
        if (PackReferenceListBox.SelectedItem is string s) _packReferences.Remove(s);
    }

    private async void OnPackExportManifestClick(object sender, RoutedEventArgs e) =>
        await ExportSourceManifestAsync(PackReferenceListBox.SelectedItem as string, PackParallelCombo, forOnlinePack: true);

    private void OnPackImportManifestClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.import_ref_manifest"),
            Filter = L.T("gui.mw.filter.manifest"),
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true) return;
        if (dialog.FileNames.Any(path => !RecipeSerializer.IsStandaloneRecipePath(path)))
        {
            MessageBox.Show(this, L.T("gui.mw.msg.manifest_format_err"), L.T("gui.mw.msg.manifest_format_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        foreach (string path in dialog.FileNames)
        {
            if (_packReferences.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            _packReferences.Add(path);
            Log(L.F("gui.mw.log.added_ref_manifest", path));
        }
        PackReferenceListBox.SelectedItem = dialog.FileName;
    }

    private (List<string> Directories, List<string> Manifests) ReadPackReferences()
    {
        var directories = new List<string>();
        var manifests = new List<string>();
        foreach (string path in _packReferences)
        {
            if (RecipeSerializer.IsStandaloneRecipePath(path) && !Directory.Exists(path))
                manifests.Add(path);
            else
                directories.Add(path);
        }
        return (directories, manifests);
    }

    private bool RejectOnlineManifestInExistingRecipeSlot(string filePath)
    {
        if (!RecipeSerializer.IsStandaloneRecipePath(filePath) || !File.Exists(filePath))
            return false;
        try
        {
            var recipe = RecipeSerializer.LoadAny(filePath);
            if (!RecipeSerializer.IsOnlineReferenceManifest(recipe))
                return false;

            MessageBox.Show(
                this,
                L.F("gui.mw.msg.online_manifest_for_existing_recipe", Path.GetFileName(filePath), recipe.WopVersion),
                L.T("gui.mw.msg.online_manifest_wrong_slot_title"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnPackBrowseExistingRecipe(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.pack_existing_recipe"),
            Filter = L.T("gui.mw.filter.recipe_only")
        };
        if (dlg.ShowDialog() == true && !RejectOnlineManifestInExistingRecipeSlot(dlg.FileName))
            PackExistingRecipeBox.Text = dlg.FileName;
    }

    private void OnPackBrowseOutput(object sender, RoutedEventArgs e)
    {
        string modeSuffix = Classification.GetReuseModeFileSuffix(ReadReuseModeFromCombo(PackReuseModeCombo));
        var dlg = new SaveFileDialog
        {
            Title = L.T("gui.mw.dlg.pack_output"),
            FileName = $"wop_0.9.5_{modeSuffix}.wtpack",
            Filter = L.T("gui.mw.filter.wtpack_save")
        };
        if (dlg.ShowDialog() == true)
            PackOutputPathBox.Text = dlg.FileName;
    }

    private async void OnPackScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenPackDiffDialogAsync();

    private async Task<bool> TryOpenPackDiffDialogAsync()
    {
        if (_packWops.Count == 0)
        {
            MessageBox.Show(L.T("gui.mw.msg.pack_need_wop"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        ReuseMode reuseMode = ReadReuseModeFromCombo(PackReuseModeCombo);
        bool includeInfantry = PackIncludeInfantryCheck.IsChecked == true;
        var packOptGroups = GetPackOptionalGroups();
        bool includePersonalSaves = PackIncludePersonalSavesCheck.IsChecked == true;
        bool ignoreCache = PackIgnoreCacheCheck.IsChecked == true;
        int maxParallel = ReadParallelism(PackParallelCombo);
        string existingRecipePath = PackExistingRecipeBox.Text.Trim();
        string customVer = PackCustomVersionBox.Text.Trim();
        string customDesc = PackCustomDescBox.Text.Trim();
        var wopDirs = _packWops.ToList();
        var (onlineDirs, manifestPaths) = ReadPackReferences();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.scan_pack_diff"), sw);
        _reviewedPackDonors?.Dispose();
        _reviewedPackDonors = null;
        ReviewedPackDonors? reviewed = !ignoreCache && reuseMode != ReuseMode.AbsoluteCompatibilityStandalone && onlineDirs.Count > 0
            ? new ReviewedPackDonors(onlineDirs, reuseMode) : null;

        try
        {
            Log(L.F("gui.mw.log.scan_pack_diff", wopDirs.Count, onlineDirs.Count, manifestPaths.Count));
            var scan = await DiffFileManager.ScanOnlinePackDiffsAsync(
                wopDirs,
                onlineDirs,
                reuseMode: reuseMode,
                includeOptionalInfantry: includeInfantry,
                includePersonalSaves: includePersonalSaves,
                existingRecipePath: string.IsNullOrWhiteSpace(existingRecipePath) ? null : existingRecipePath,
                customVersionText: string.IsNullOrWhiteSpace(customVer) ? null : customVer,
                customDescription: string.IsNullOrWhiteSpace(customDesc) ? null : customDesc,
                ignoreOnlineCache: ignoreCache,
                previousSelection: _packDiffSelection,
                excludePatternText: PackExcludePatternBox.Text,
                maxParallelism: maxParallel,
                progress: progress,
                ct: ct,
                referenceManifestPaths: manifestPaths,
                enabledOptionalGroups: packOptGroups);

            _packCachedSources = scan.CachedOnlineSources;
            EndOperation(sw);

            var dlg = new DiffSelectionWindow(scan, PackExcludePatternBox.Text) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                if (dlg.ShouldSyncWildcardBack)
                    PackExcludePatternBox.Text = dlg.ResultWildcardPattern;

                _packDiffSelection = DiffFileManager.BuildSelectionFromEntries(
                    DiffScanContext.OnlinePackCreation,
                    dlg.ResultEntries,
                    excludeOrKeepPatternText: PackExcludePatternBox.Text);
                if (reviewed != null)
                {
                    reviewed.Donors = scan.CachedReferenceDonors;
                    _reviewedPackDonors = reviewed;
                    reviewed = null;
                }
                PackEnableDiffReviewCheck.IsChecked = true;
                string summary = _packDiffSelection.FormatSummary(DiffScanContext.OnlinePackCreation);
                PackDiffSummaryText.Text = summary;
                Log(L.F("gui.mw.log.pack_diff_custom", summary));
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.diff_cancelled"));
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.diff_failed", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.diff_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            reviewed?.Dispose();
            EndOperation(sw);
        }
    }

    private void OnPackResetDiffsClick(object sender, RoutedEventArgs e)
    {
        _packDiffSelection = null;
        _packCachedSources = null;
        _reviewedPackDonors?.Dispose();
        _reviewedPackDonors = null;
        PackEnableDiffReviewCheck.IsChecked = false;
        PackExcludePatternBox.Text = "";
        PackDiffSummaryText.Text = L.T("gui.pack.adv.diff_default");
        Log(L.T("gui.mw.log.pack_diff_reset"));
    }

    private async void OnBuildPackClick(object sender, RoutedEventArgs e)
    {
        if (_packWops.Count == 0)
        {
            MessageBox.Show(L.T("gui.mw.msg.pack_need_wop"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string outPath = PackOutputPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show(L.T("gui.mw.msg.pack_need_out"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (PackEnableDiffReviewCheck?.IsChecked == true && _packDiffSelection == null)
        {
            if (!await TryOpenPackDiffDialogAsync())
                return;
        }

        ReuseMode reuseMode = ReadReuseModeFromCombo(PackReuseModeCombo);
        CompressionLevel level = ReadCompressionLevel(PackLevelCombo);
        bool includeInfantry = PackIncludeInfantryCheck.IsChecked == true;
        var packOptGroups = GetPackOptionalGroups();
        bool exportRecipe = PackExportRecipeCheck.IsChecked == true;
        bool includePersonalSaves = PackIncludePersonalSavesCheck.IsChecked == true;
        bool ignoreCache = PackIgnoreCacheCheck.IsChecked == true;
        int maxParallel = ReadParallelism(PackParallelCombo);
        string existingRecipePath = PackExistingRecipeBox.Text.Trim();
        string customVer = PackCustomVersionBox.Text.Trim();
        string customDesc = PackCustomDescBox.Text.Trim();
        string packPassword = GetPackCreatePassword();
        var diffSelection = BuildPackDiffSelection();

        string? existingRecipePwd = null;
        if (_packWops.Count == 1 && !string.IsNullOrEmpty(existingRecipePath) && File.Exists(existingRecipePath))
        {
            if (!TryPromptPasswordIfPackEncrypted(existingRecipePath, L.T("gui.mw.pwd.role_existing_recipe"), out existingRecipePwd))
                return;
        }

        long maxVolumeBytes;
        try
        {
            maxVolumeBytes = ReadSplitSizeFromControls(PackSplitCombo, PackSplitCustomMbBox, outPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, L.T("gui.mw.msg.invalid_split_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var wopDirs = _packWops.ToList();
        var (onlineDirs, manifestPaths) = ReadPackReferences();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.build_pack"), sw);
        using var reviewedDonors = _reviewedPackDonors;
        _reviewedPackDonors = null;

        try
        {
            List<(RecipeDocument Recipe, string GoldenDir)> wopSources;
            if (_packCachedSources != null
                && _packCachedSources.Count == wopDirs.Count
                && _packCachedSources.Select(x => x.GoldenDir).SequenceEqual(wopDirs, StringComparer.OrdinalIgnoreCase))
            {
                wopSources = _packCachedSources.Select(x =>
                {
                    var rec = (!string.IsNullOrWhiteSpace(customVer) || !string.IsNullOrWhiteSpace(customDesc))
                        ? WopDeltaEngine.ApplyCustomVersionMetadata(x.Recipe, customVer, customDesc)
                        : x.Recipe;
                    return (rec, x.GoldenDir);
                }).ToList();
                Log(L.F("gui.mw.log.reuse_cached_recipes", wopSources.Count));
            }
            else
            {
                wopSources = new List<(RecipeDocument Recipe, string GoldenDir)>();
                for (int i = 0; i < wopDirs.Count; i++)
                {
                    RecipeDocument recipe;
                    if (wopDirs.Count == 1 && !string.IsNullOrEmpty(existingRecipePath) && File.Exists(existingRecipePath))
                    {
                        Log(L.F("gui.mw.log.loading_recipe", existingRecipePath));
                        recipe = await Task.Run(() => RecipeSerializer.LoadAny(existingRecipePath, existingRecipePwd), ct);
                        RecipeSerializer.EnsureNotOnlineReferenceManifest(recipe, existingRecipePath);
                    }
                    else
                    {
                        Log(L.F("gui.mw.log.ingesting_wop", wopDirs[i]));
                        recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(
                            wopDirs[i],
                            includePersonalSaves: includePersonalSaves,
                            maxParallelism: maxParallel,
                            progress: progress,
                            ct: ct);
                    }

                    if (!string.IsNullOrWhiteSpace(customVer) || !string.IsNullOrWhiteSpace(customDesc))
                    {
                        recipe = WopDeltaEngine.ApplyCustomVersionMetadata(recipe, customVer, customDesc);
                    }
                    Log(L.F("gui.mw.log.recipe_ready", recipe.WopVersion, recipe.EngineVersion, recipe.Files.Count, Hashing.FormatBytes(recipe.TotalBytes)));
                    wopSources.Add((recipe, wopDirs[i]));
                }
            }

            IReadOnlyList<DonorPool>? reusablePools = ignoreCache ? null : reviewedDonors?.TryReuse(onlineDirs, reuseMode);
            var onlinePools = new List<DonorPool>();
            if (reuseMode == ReuseMode.AbsoluteCompatibilityStandalone)
            {
                Log(L.T("gui.mw.log.pack_abs_skip_online"));
            }
            else
            {
                foreach (string path in manifestPaths)
                    Log(L.F("gui.mw.log.using_ref_manifest", path));
                string cacheDir = Path.Combine(Path.GetTempPath(), "wtsynth_pack_cache");
                if (reusablePools != null)
                {
                    onlinePools.AddRange(reusablePools);
                    Log(L.F("gui.mw.log.reuse_reviewed_donors", onlinePools.Count));
                }
                else
                {
                    for (int i = 0; i < onlineDirs.Count; i++)
                    {
                        Log(L.F("gui.mw.log.scanning_online_ref", i + 1, onlineDirs[i]));
                        var pool = new DonorPool();
                        string? cachePath = ignoreCache ? null : Path.Combine(cacheDir, $"online_{i}.json");
                        await pool.AddDonorDirectoryAsync(onlineDirs[i], cacheFilePath: cachePath, maxParallelism: maxParallel, progress: progress, ct: ct);
                        onlinePools.Add(pool);
                    }
                }
            }

            string modeLabel = Classification.GetReuseModeDisplayName(reuseMode);
            string splitNote = maxVolumeBytes > 0 ? L.F("gui.mw.pack.split_limit", Hashing.FormatBytes(maxVolumeBytes)) : L.T("gui.mw.pack.single_file_opt");
            string pwdNote = !string.IsNullOrEmpty(packPassword) ? L.T("gui.mw.pack.pwd_on_opt") : L.T("gui.mw.pack.pwd_off_opt");
            if (diffSelection != null)
                Log(L.F("gui.mw.log.applied_diff_custom", diffSelection.FormatSummary(DiffScanContext.OnlinePackCreation)));
            Log(L.F("gui.mw.log.pack_starting", modeLabel, level, splitNote, pwdNote, includeInfantry, outPath));

            var res = await Packager.BuildPackageAsync(
                wopSources,
                onlinePools,
                outPath,
                reuseMode: reuseMode,
                includeOptionalInfantry: includeInfantry,
                compressionLevel: level,
                description: string.IsNullOrWhiteSpace(customDesc) ? null : customDesc,
                maxVolumeBytes: maxVolumeBytes,
                password: string.IsNullOrEmpty(packPassword) ? null : packPassword,
                diffSelection: diffSelection,
                progress: progress,
                ct: ct,
                referenceManifestPaths: manifestPaths,
                maxParallelism: maxParallel,
                enabledOptionalGroups: packOptGroups);

            Log(L.F("gui.mw.log.pack_reusable", res.SkippedByDonorCount, Hashing.FormatBytes(res.SkippedByDonorBytes)));

            if (exportRecipe)
            {
                string outDir = Path.GetDirectoryName(Path.GetFullPath(res.OutputPath))!;
                Directory.CreateDirectory(outDir);
                foreach (var builtRecipe in res.BuiltRecipes)
                {
                    string brPath = Path.Combine(outDir, $"{builtRecipe.RecipeId}.wtrecipe.br");
                    string shaPath = Path.Combine(outDir, $"{builtRecipe.RecipeId}.sha256");
                    RecipeSerializer.SaveCompressed(builtRecipe, brPath);
                    RecipeSerializer.ExportSha256SumFile(builtRecipe, shaPath);
                    Log(L.F("gui.mw.log.exported_recipe_pair", Path.GetFileName(brPath), Path.GetFileName(shaPath)));
                }
            }

            string volSummary = res.VolumeCount > 1 ? L.F("gui.mw.pack.vol_summary_multi", res.VolumeCount) : L.T("gui.mw.pack.vol_summary_single");
            string encSummary = res.IsEncrypted ? L.T("gui.mw.pack.enc_summary_on") : L.T("gui.mw.pack.enc_summary_off");
            string excludedNote = res.ExcludedByUserCount > 0 ? L.F("gui.mw.pack.excluded_note", res.ExcludedByUserCount, Hashing.FormatBytes(res.ExcludedByUserBytes)) : "";
            Log(L.F("gui.mw.log.pack_done", res.ElapsedSeconds, res.OutputPath, volSummary, encSummary, Hashing.FormatBytes(res.FinalPackageBytes), res.PackedUniqueObjects) +
                (res.ExcludedByUserCount > 0 ? L.F("gui.mw.log.pack_excluded_tail", res.ExcludedByUserCount) : ""));
            if (res.VolumeCount > 1)
            {
                foreach (string v in res.OutputVolumePaths)
                    Log(L.F("gui.mw.log.vol_entry", Path.GetFileName(v), Hashing.FormatBytes(new FileInfo(v).Length)));
            }
            ClearPassword(SynthPackPasswordBox, SynthPackPasswordPlainBox);
            LoadPackIntoSynthTab(res.OutputPath, isExplicitVerify: false);

            MessageBox.Show(
                L.F("gui.mw.pack.done_body", res.ElapsedSeconds, wopSources[0].Recipe.WopVersion, modeLabel, encSummary, volSummary, Hashing.FormatBytes(res.FinalPackageBytes), res.PackedUniqueObjects, excludedNote, res.OutputPath),
                L.T("gui.mw.pack.done_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.pack_cancelled"));
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.error_fmt", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.pack_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== SUB-TAB 2.2: CREATE WOP UPGRADE / DOWNGRADE DELTA PACK ====================

    private async void OnDeltaExportManifestClick(object sender, RoutedEventArgs e) =>
        await ExportSourceManifestAsync(DeltaFromBox.Text.Trim(), DeltaParallelCombo, forOnlinePack: false);

    private async Task ExportSourceManifestAsync(string? sourceDirectory, ComboBox parallelCombo, bool forOnlinePack)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            var folderDialog = new OpenFolderDialog
            {
                Title = forOnlinePack ? L.T("gui.mw.dlg.export_manifest_dir_online") : L.T("gui.mw.dlg.export_manifest_dir_delta")
            };
            if (folderDialog.ShowDialog(this) != true) return;
            sourceDirectory = folderDialog.FolderName;
        }

        var saveDialog = new SaveFileDialog
        {
            Title = forOnlinePack ? L.T("gui.mw.dlg.export_manifest_save_online") : L.T("gui.mw.dlg.export_manifest_save_delta"),
            FileName = forOnlinePack ? "pack_baseline.wtrecipe.br" : "wop_baseline.wtrecipe.br",
            DefaultExt = ".br",
            AddExtension = true,
            Filter = L.T("gui.mw.filter.manifest_br")
        };
        if (saveDialog.ShowDialog(this) != true) return;

        string outputPath = RecipeSerializer.NormalizeManifestOutputPath(saveDialog.FileName, ensureExtension: true);
        int maxParallelism = ReadParallelism(parallelCombo);
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.export_manifest"), sw);
        try
        {
            var recipe = await Task.Run(() => forOnlinePack
                ? RecipeSerializer.ExportPackReferenceManifestAsync(sourceDirectory!, outputPath, maxParallelism, progress, ct)
                : RecipeSerializer.ExportComparisonManifestAsync(sourceDirectory!, outputPath,
                    maxParallelism: maxParallelism, progress: progress, ct: ct), ct);
            Log(L.F("gui.mw.log.exported_manifest", recipe.WopVersion, recipe.Files.Count, outputPath));
            EndOperation(sw);
            string importHint = forOnlinePack
                ? L.T("gui.mw.manifest.hint_online")
                : L.T("gui.mw.manifest.hint_delta");
            MessageBox.Show(this, L.F("gui.mw.manifest.done_body", recipe.WopVersion, recipe.Files.Count, importHint, outputPath),
                L.T("gui.mw.manifest.done_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.manifest.failed", ex.Message));
            MessageBox.Show(this, L.F("gui.mw.manifest.failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    private void OnDeltaBrowseFromDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.delta_from_dir") };
        if (dlg.ShowDialog() == true) DeltaFromBox.Text = dlg.FolderName;
    }

    private void OnDeltaBrowseFromPack(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.delta_from_pack"),
            Filter = L.T("gui.mw.filter.delta_from") + WtPackOpenFilter
        };
        if (dlg.ShowDialog() == true) DeltaFromBox.Text = dlg.FileName;
    }

    private void OnDeltaBrowseToDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.delta_to_dir") };
        if (dlg.ShowDialog() == true) DeltaToBox.Text = dlg.FolderName;
    }

    private void OnDeltaBrowseToPack(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = L.T("gui.mw.dlg.delta_to_pack"), Filter = WtPackOpenFilter };
        if (dlg.ShowDialog() == true) DeltaToBox.Text = dlg.FileName;
    }

    private void OnDeltaSwapClick(object sender, RoutedEventArgs e)
    {
        (DeltaFromBox.Text, DeltaToBox.Text) = (DeltaToBox.Text, DeltaFromBox.Text);
        Log(L.T("gui.mw.log.delta_swapped"));
    }

    private void OnDeltaBrowseOut(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = L.T("gui.mw.dlg.delta_out"),
            FileName = "wop_delta_patch.wtpack",
            Filter = L.T("gui.mw.filter.wtpack_save")
        };
        if (dlg.ShowDialog() == true) DeltaOutBox.Text = dlg.FileName;
    }

    private void OnDeltaSourceOrTargetChanged(object sender, TextChangedEventArgs e)
    {
        _deltaCachedSrcRecipe = null;
        _deltaCachedDstRecipe = null;
        _deltaCachedSrcKey = null;
        _deltaCachedDstKey = null;
        if (_deltaDiffSelection != null)
        {
            _deltaDiffSelection = null;
            DeltaDiffSummaryText.Text = L.T("gui.mw.delta.diff_stale");
        }
    }

    private void OnDeltaBrowseFromRecipe(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.delta_from_recipe"),
            Filter = L.T("gui.mw.filter.recipe_only")
        };
        if (dlg.ShowDialog() == true && !RejectOnlineManifestInExistingRecipeSlot(dlg.FileName))
            DeltaFromRecipeBox.Text = dlg.FileName;
    }

    private void OnDeltaBrowseToRecipe(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.delta_to_recipe"),
            Filter = L.T("gui.mw.filter.recipe_only")
        };
        if (dlg.ShowDialog() == true && !RejectOnlineManifestInExistingRecipeSlot(dlg.FileName))
            DeltaToRecipeBox.Text = dlg.FileName;
    }

    private async void OnDeltaScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenDeltaDiffDialogAsync();

    private async Task<bool> TryOpenDeltaDiffDialogAsync()
    {
        string fromPath = DeltaFromBox.Text.Trim();
        string toPath = DeltaToBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(fromPath) || string.IsNullOrWhiteSpace(toPath))
        {
            MessageBox.Show(L.T("gui.mw.delta.msg_need_from_to"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        bool includeInf = DeltaIncludeInfantryCheck.IsChecked == true;
        var deltaOptGroups = GetDeltaOptionalGroups();
        bool includePersonalSaves = DeltaIncludePersonalSavesCheck.IsChecked == true;
        bool keepDeleted = DeltaKeepDeletedCheck.IsChecked == true;
        string srcRec = DeltaFromRecipeBox.Text.Trim();
        string dstRec = DeltaToRecipeBox.Text.Trim();
        int maxParallel = ReadParallelism(DeltaParallelCombo);

        if (!TryPromptPasswordIfPackEncrypted(fromPath, L.T("gui.mw.pwd.role_delta_from"), out string? srcPwd))
            return false;
        if (!TryPromptPasswordIfPackEncrypted(toPath, L.T("gui.mw.pwd.role_delta_to"), out string? dstPwd))
            return false;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.scan_delta_diff"), sw);

        try
        {
            Log(L.F("gui.mw.log.scan_delta_diff", fromPath, toPath));
            var scan = await DiffFileManager.ScanDeltaPackDiffsAsync(
                fromPath,
                toPath,
                includeOptionalInfantry: includeInf,
                includePersonalSaves: includePersonalSaves,
                sourceRecipeOverridePath: string.IsNullOrWhiteSpace(srcRec) ? null : srcRec,
                targetRecipeOverridePath: string.IsNullOrWhiteSpace(dstRec) ? null : dstRec,
                sourcePassword: srcPwd,
                targetPassword: dstPwd,
                previousSelection: _deltaDiffSelection,
                excludePatternText: DeltaExcludePatternBox.Text,
                keepAllDeleted: keepDeleted,
                maxParallelism: maxParallel,
                progress: progress,
                ct: ct,
                enabledOptionalGroups: deltaOptGroups);

            _deltaCachedSrcRecipe = scan.CachedDeltaSourceRecipe;
            _deltaCachedDstRecipe = scan.CachedDeltaTargetRecipe;
            _deltaCachedSrcKey = $"{fromPath}|{srcRec}|{includePersonalSaves}";
            _deltaCachedDstKey = $"{toPath}|{dstRec}|{includePersonalSaves}";

            EndOperation(sw);

            var dlg = new DiffSelectionWindow(scan, DeltaExcludePatternBox.Text) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                if (dlg.ShouldSyncWildcardBack)
                    DeltaExcludePatternBox.Text = dlg.ResultWildcardPattern;

                _deltaDiffSelection = DiffFileManager.BuildSelectionFromEntries(
                    DiffScanContext.DeltaPackCreation,
                    dlg.ResultEntries,
                    excludeOrKeepPatternText: DeltaExcludePatternBox.Text,
                    keepAllDeleted: keepDeleted);
                DeltaEnableDiffReviewCheck.IsChecked = true;
                string summary = _deltaDiffSelection.FormatSummary(DiffScanContext.DeltaPackCreation);
                DeltaDiffSummaryText.Text = summary;
                Log(L.F("gui.mw.log.delta_diff_custom", summary));
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.delta_diff_cancelled"));
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.delta_diff_failed", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.diff_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            EndOperation(sw);
        }
    }

    private void OnDeltaResetDiffsClick(object sender, RoutedEventArgs e)
    {
        _deltaDiffSelection = null;
        _deltaCachedSrcRecipe = null;
        _deltaCachedDstRecipe = null;
        DeltaEnableDiffReviewCheck.IsChecked = false;
        DeltaKeepDeletedCheck.IsChecked = false;
        DeltaExcludePatternBox.Text = "";
        DeltaDiffSummaryText.Text = L.T("gui.delta.adv.diff_default");
        Log(L.T("gui.mw.log.delta_diff_reset"));
    }

    private async void OnBuildDeltaPackClick(object sender, RoutedEventArgs e)
    {
        string fromPath = DeltaFromBox.Text.Trim();
        string toPath = DeltaToBox.Text.Trim();
        string outPath = DeltaOutBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(fromPath) || string.IsNullOrWhiteSpace(toPath))
        {
            MessageBox.Show(L.T("gui.mw.delta.msg_need_from_to"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show(L.T("gui.mw.delta.msg_need_out"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (DeltaEnableDiffReviewCheck?.IsChecked == true && _deltaDiffSelection == null)
        {
            if (!await TryOpenDeltaDiffDialogAsync())
                return;
        }

        string customVer = DeltaCustomVersionBox.Text.Trim();
        string desc = DeltaDescBox.Text.Trim();
        string deltaPassword = GetDeltaCreatePassword();
        bool includeInf = DeltaIncludeInfantryCheck.IsChecked == true;
        var deltaOptGroups = GetDeltaOptionalGroups();
        bool exportRecipe = DeltaExportRecipeCheck.IsChecked == true;
        bool includePersonalSaves = DeltaIncludePersonalSavesCheck.IsChecked == true;
        string srcRec = DeltaFromRecipeBox.Text.Trim();
        string dstRec = DeltaToRecipeBox.Text.Trim();
        int maxParallel = ReadParallelism(DeltaParallelCombo);
        CompressionLevel level = ReadCompressionLevel(DeltaLevelCombo);
        var diffSelection = BuildDeltaDiffSelection();

        long maxVolumeBytes;
        try
        {
            maxVolumeBytes = ReadSplitSizeFromControls(DeltaSplitCombo, DeltaSplitCustomMbBox, outPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, L.T("gui.mw.msg.invalid_split_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string srcKey = $"{fromPath}|{srcRec}|{includePersonalSaves}";
        string dstKey = $"{toPath}|{dstRec}|{includePersonalSaves}";
        RecipeDocument? preSrc = _deltaCachedSrcKey == srcKey ? _deltaCachedSrcRecipe : null;
        RecipeDocument? preDst = _deltaCachedDstKey == dstKey ? _deltaCachedDstRecipe : null;

        string? srcPwd = null;
        if (preSrc == null && !TryPromptPasswordIfPackEncrypted(fromPath, L.T("gui.mw.pwd.role_delta_from"), out srcPwd))
            return;
        if (!TryPromptPasswordIfPackEncrypted(toPath, L.T("gui.mw.pwd.role_delta_to"), out string? dstPwd))
            return;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.build_delta"), sw);

        try
        {
            Log(L.T("gui.mw.log.delta_start"));
            Log(L.F("gui.mw.log.delta_from", fromPath));
            Log(L.F("gui.mw.log.delta_to", toPath));
            Log(L.F("gui.mw.log.delta_pwd", !string.IsNullOrEmpty(deltaPassword) ? L.T("gui.mw.pack.enc_summary_on") : L.T("gui.mw.pack.enc_summary_off")));
            if (maxVolumeBytes > 0)
                Log(L.F("gui.mw.log.delta_split", Hashing.FormatBytes(maxVolumeBytes)));
            if (diffSelection != null)
                Log(L.F("gui.mw.log.delta_custom", diffSelection.FormatSummary(DiffScanContext.DeltaPackCreation)));

            var res = await WopDeltaEngine.BuildDeltaPackageAsync(
                fromPath,
                toPath,
                outPath,
                customTargetVersionText: string.IsNullOrWhiteSpace(customVer) ? null : customVer,
                customDescription: string.IsNullOrWhiteSpace(desc) ? null : desc,
                sourceRecipeOverridePath: string.IsNullOrWhiteSpace(srcRec) ? null : srcRec,
                targetRecipeOverridePath: string.IsNullOrWhiteSpace(dstRec) ? null : dstRec,
                includeOptionalInfantry: includeInf,
                compressionLevel: level,
                maxVolumeBytes: maxVolumeBytes,
                password: string.IsNullOrEmpty(deltaPassword) ? null : deltaPassword,
                sourcePassword: srcPwd,
                targetPassword: dstPwd,
                includePersonalSaves: includePersonalSaves,
                diffSelection: diffSelection,
                preloadedSourceRecipe: preSrc,
                preloadedTargetRecipe: preDst,
                maxParallelism: maxParallel,
                progress: progress,
                ct: ct,
                enabledOptionalGroups: deltaOptGroups);

            if (exportRecipe)
            {
                using var reader = WtPackReader.Open(res.OutputPath, deltaPassword);
                var targetRecipe = reader.GetEmbeddedRecipes().FirstOrDefault();
                if (targetRecipe != null)
                {
                    string outDir = Path.GetDirectoryName(Path.GetFullPath(res.OutputPath))!;
                    string brPath = Path.Combine(outDir, $"{targetRecipe.RecipeId}.wtrecipe.br");
                    string shaPath = Path.Combine(outDir, $"{targetRecipe.RecipeId}.sha256");
                    RecipeSerializer.SaveCompressed(targetRecipe, brPath);
                    RecipeSerializer.ExportSha256SumFile(targetRecipe, shaPath);
                    Log(L.F("gui.mw.log.delta_exported_recipe", Path.GetFileName(brPath), Path.GetFileName(shaPath)));
                }
            }

            string volSummary = res.VolumeCount > 1 ? L.F("gui.mw.pack.vol_summary_multi", res.VolumeCount) : L.T("gui.mw.pack.vol_summary_single");
            string encSummary = res.IsEncrypted ? L.T("gui.mw.pack.enc_summary_on") : L.T("gui.mw.pack.enc_summary_off");
            string customDiffNote = (res.ExcludedByUserCount > 0 || res.KeptDeletedCount > 0)
                ? L.F("gui.mw.delta.custom_note", res.ExcludedByUserCount, res.KeptDeletedCount)
                : "";
            Log(L.F("gui.mw.log.delta_done_head", res.ElapsedSeconds));
            Log(L.F("gui.mw.log.delta_done_ver", res.SourceWopVersion, res.TargetWopVersion));
            Log(L.F("gui.mw.log.delta_pwd", encSummary));
            Log(L.F("gui.mw.log.delta_done_unchanged", res.UnchangedCount, Hashing.FormatBytes(res.UnchangedBytes)));
            Log(L.F("gui.mw.log.delta_done_changes", res.AddedCount, res.ModifiedCount, res.DeletedCount));
            if (res.ExcludedByUserCount > 0 || res.KeptDeletedCount > 0)
                Log(L.F("gui.mw.log.delta_done_custom", res.ExcludedByUserCount, res.KeptDeletedCount));
            Log(L.F("gui.mw.log.delta_done_size", Hashing.FormatBytes(res.FinalPackageBytes), volSummary, res.PackedUniqueObjects));
            if (res.VolumeCount > 1)
            {
                foreach (string v in res.OutputVolumePaths)
                    Log(L.F("gui.mw.log.vol_entry", Path.GetFileName(v), Hashing.FormatBytes(new FileInfo(v).Length)));
            }
            if (res.UnbackedTargetDiffCount > 0)
                Log(L.F("gui.mw.log.delta_unbacked_tip", res.UnbackedTargetDiffCount));

            // Auto-fill both Tab 1 (Unified Synthesize/Upgrade) and Sub-tab 3 (clearing password fields so user must enter password to unlock)
            ClearPassword(SynthPackPasswordBox, SynthPackPasswordPlainBox);
            ClearPassword(MigratePatchPasswordBox, MigratePatchPasswordPlainBox);
            LoadPackIntoSynthTab(res.OutputPath, isExplicitVerify: false);
            LoadDeltaPackIntoMigrateTab(res.OutputPath, isExplicitVerify: false);

            MessageBox.Show(
                L.F("gui.mw.delta.done_body", res.ElapsedSeconds, res.SourceWopVersion, res.TargetWopVersion, encSummary, res.AddedCount, res.ModifiedCount, res.DeletedCount, customDiffNote, volSummary, Hashing.FormatBytes(res.FinalPackageBytes), res.OutputPath),
                L.T("gui.mw.delta.done_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.delta_cancelled"));
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.error_fmt", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.delta_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== SUB-TAB 2.3: APPLY WOP UPGRADE / DOWNGRADE ====================

    private void OnMigrateBrowseWop(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.mig_browse_wop") };
        if (dlg.ShowDialog() == true) MigrateCurrentWopBox.Text = dlg.FolderName;
    }

    private void OnMigrateBrowsePatch(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = L.T("gui.mw.dlg.mig_browse_patch"), Filter = WtPackOpenFilter };
        if (dlg.ShowDialog() == true) LoadDeltaPackIntoMigrateTab(dlg.FileName, isExplicitVerify: false);
    }

    private void LoadDeltaPackIntoMigrateTab(string patchPath, bool isExplicitVerify = false)
    {
        MigratePatchBox.Text = patchPath;
        string pwd = GetMigratePatchPassword();
        try
        {
            using var reader = WtPackReader.Open(patchPath, pwd);
            var targetRecipe = reader.GetEmbeddedRecipes().FirstOrDefault();
            string srcVer = reader.SourceWopVersion ?? L.T("gui.mw.mig.any_compat_ver");
            string dstVer = targetRecipe?.WopVersion ?? L.T("gui.mw.mig.unknown_target");
            string lockTag = reader.IsEncrypted ? "🔒 " : "";
            string kind = reader.PackKind == PackKind.WopDeltaPatch ? L.T("gui.mw.mig.kind_delta") : L.T("gui.mw.mig.kind_full");
            string volInfo = reader.IsMultiVolume ? L.F("gui.mw.pack.vol_tag", reader.VolumeCount) : "";
            MigratePatchInfoText.Text =
                L.F("gui.mw.mig.patch_info", lockTag, kind, volInfo, srcVer, dstVer, Hashing.FormatBytes(reader.PackageFileSize), reader.ObjectCount, reader.DeletedPaths.Count) +
                (!string.IsNullOrWhiteSpace(reader.Description) ? L.F("gui.mw.mig.patch_desc", reader.Description) : "");
            if (isExplicitVerify)
                Log(L.F("gui.mw.log.mig_verified", Path.GetFileName(patchPath), srcVer, dstVer));
        }
        catch (WtPackPasswordException pex)
        {
            if (!isExplicitVerify && pex.PasswordWasEmpty && pex.IsPackEncrypted)
            {
                MigratePatchInfoText.Text = L.F("gui.mw.mig.encrypted_hint", Path.GetFileName(patchPath));
                Log(L.F("gui.mw.log.mig_encrypted", Path.GetFileName(patchPath)));
                if (MigrateShowPwdCheck?.IsChecked == true) MigratePatchPasswordPlainBox?.Focus();
                else MigratePatchPasswordBox?.Focus();
            }
            else
            {
                MigratePatchInfoText.Text = $"🔒 {pex.Message}";
                Log(L.F("gui.mw.log.pwd_error_fmt", pex.Message));
                MessageBox.Show(pex.Message, L.T("gui.mw.pwd.err_title"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            MigratePatchInfoText.Text = L.F("gui.mw.mig.read_err", ex.Message);
        }
    }

    private void OnMigrateModeChanged(object sender, RoutedEventArgs e)
    {
        if (MigrateNewTargetBox == null || MigrateNewTargetBtn == null) return;
        bool newDir = MigrateNewDirRadio.IsChecked == true;
        MigrateNewTargetBox.IsEnabled = newDir;
        MigrateNewTargetBtn.IsEnabled = newDir;
    }

    private void OnMigrateBrowseNewTarget(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.mig_new_target") };
        if (dlg.ShowDialog() == true) MigrateNewTargetBox.Text = dlg.FolderName;
    }

    private void OnMigrateSaveInheritChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MigrateCustomSaveLabel == null || MigrateCustomSaveSourceBox == null || MigrateCustomSaveBtn == null) return;
        string tag = (MigrateSaveInheritCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "InheritSource";
        var vis = tag == "InheritCustom" ? Visibility.Visible : Visibility.Collapsed;
        MigrateCustomSaveLabel.Visibility = vis;
        MigrateCustomSaveSourceBox.Visibility = vis;
        MigrateCustomSaveBtn.Visibility = vis;
        UpdateMigrateSaveAccountsHint();
    }

    private void OnMigrateWopOrSaveChanged(object sender, TextChangedEventArgs e)
    {
        _migrateSelectedSaveAccounts = null;
        UpdateMigrateSaveAccountsHint();
    }

    private void UpdateMigrateSaveAccountsHint()
    {
        if (MigrateSaveAccountsHint == null) return;
        string tag = (MigrateSaveInheritCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "InheritSource";
        bool canSelectAccounts = tag is "InheritSource" or "InheritSourceWithBackup" or "InheritCustom";
        if (MigrateSelectAccountsBtn != null)
            MigrateSelectAccountsBtn.IsEnabled = canSelectAccounts;
        if (!canSelectAccounts)
        {
            MigrateSaveAccountsHint.Text = "";
            return;
        }
        string? src = tag == "InheritCustom"
            ? MigrateCustomSaveSourceBox?.Text?.Trim()
            : MigrateCurrentWopBox?.Text?.Trim();
        RefreshSaveAccountsHint(src, MigrateSaveAccountsHint);
    }

    private void OnMigrateBrowseCustomSave(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("gui.mw.dlg.browse_save_source") };
        if (dlg.ShowDialog() == true) MigrateCustomSaveSourceBox.Text = dlg.FolderName;
    }

    private void OnMigrateSelectSaveAccountsClick(object sender, RoutedEventArgs e)
    {
        string tag = (MigrateSaveInheritCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "InheritSource";
        string? src = tag == "InheritCustom"
            ? MigrateCustomSaveSourceBox.Text.Trim()
            : MigrateCurrentWopBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(src) || !Directory.Exists(src))
        {
            MessageBox.Show(L.T("gui.mw.mig.msg_need_save_src"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var accounts = SaveInheritanceManager.ListSaveAccounts(src);
        if (accounts.Count == 0)
        {
            MessageBox.Show(L.F("gui.mw.msg.no_save_accounts", src), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveAccountSelectionWindow(src, accounts, _migrateSelectedSaveAccounts) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _migrateSelectedSaveAccounts = dlg.SelectedAccounts;
            MigrateSaveAccountsHint.Text = _migrateSelectedSaveAccounts == null
                ? L.F("gui.mw.save.selected_all", accounts.Count)
                : L.F("gui.mw.save.selected_part", _migrateSelectedSaveAccounts.Count, accounts.Count);
            Log(L.F("gui.mw.log.mig_save_acct", MigrateSaveAccountsHint.Text));
        }
    }

    private async void OnMigrateScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenMigrateDiffDialogAsync();

    private async Task<bool> TryOpenMigrateDiffDialogAsync()
    {
        string currentWop = MigrateCurrentWopBox.Text.Trim();
        string patchPath = MigratePatchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(currentWop) || !Directory.Exists(currentWop))
        {
            MessageBox.Show(L.T("gui.mw.mig.msg_need_wop"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (string.IsNullOrWhiteSpace(patchPath) || !WtPackVolumeResolver.Exists(patchPath))
        {
            MessageBox.Show(L.T("gui.mw.mig.msg_need_patch"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        string patchPwd = GetMigratePatchPassword();
        var migrateOptGroups = GetMigrateOptionalGroups();
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.scan_mig_diff"), sw);

        try
        {
            Log(L.F("gui.mw.log.scan_mig_diff", currentWop, Path.GetFileName(patchPath)));
            var scan = await DiffFileManager.ScanUpgradeMigrationDiffsAsync(
                currentWop,
                patchPath,
                includeOptionalInfantry: MigrateIncludeInfantryCheck.IsChecked == true,
                packPassword: patchPwd,
                previousSelection: _migrateDiffSelection,
                keepPatternText: MigrateKeepPatternBox.Text,
                keepAllDeleted: MigrateKeepDeletedCheck.IsChecked == true,
                cleanAllLocalExtra: MigrateCleanExtraCheck.IsChecked == true,
                maxParallelism: ReadParallelism(MigrateParallelCombo),
                progress: progress,
                ct: ct,
                enabledOptionalGroups: migrateOptGroups);

            EndOperation(sw);

            var dlg = new DiffSelectionWindow(scan, MigrateKeepPatternBox.Text) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                if (dlg.ShouldSyncWildcardBack)
                    MigrateKeepPatternBox.Text = dlg.ResultWildcardPattern;

                _migrateDiffSelection = DiffFileManager.BuildSelectionFromEntries(
                    DiffScanContext.WopUpgradeMigration,
                    dlg.ResultEntries,
                    excludeOrKeepPatternText: MigrateKeepPatternBox.Text,
                    keepAllDeleted: MigrateKeepDeletedCheck.IsChecked == true,
                    cleanAllLocalExtra: MigrateCleanExtraCheck.IsChecked == true);
                MigrateEnableDiffReviewCheck.IsChecked = true;
                string summary = _migrateDiffSelection.FormatSummary(DiffScanContext.WopUpgradeMigration);
                MigrateDiffSummaryText.Text = summary;
                Log(L.F("gui.mw.log.mig_diff_custom", summary));
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.diff_cancelled"));
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.diff_failed", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.diff_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            EndOperation(sw);
        }
    }

    private void OnMigrateResetDiffsClick(object sender, RoutedEventArgs e)
    {
        _migrateDiffSelection = null;
        MigrateEnableDiffReviewCheck.IsChecked = false;
        MigrateKeepDeletedCheck.IsChecked = false;
        MigrateCleanExtraCheck.IsChecked = false;
        MigrateKeepPatternBox.Text = "";
        MigrateDiffSummaryText.Text = L.T("gui.migrate.adv.diff_default");
        Log(L.T("gui.mw.log.mig_diff_reset"));
    }

    private async void OnMigratePlanClick(object sender, RoutedEventArgs e) => await RunMigrationAsync(execute: false);
    private async void OnMigrateApplyClick(object sender, RoutedEventArgs e) => await RunMigrationAsync(execute: true, allowSkipMissingButton: false);
    private async void OnMigrateSkipMissingClick(object sender, RoutedEventArgs e) => await RunMigrationAsync(execute: true, allowSkipMissingButton: true);

    private async Task RunMigrationAsync(bool execute, bool allowSkipMissingButton = false)
    {
        string currentWop = MigrateCurrentWopBox.Text.Trim();
        string patchPath = MigratePatchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(currentWop) || !Directory.Exists(currentWop))
        {
            MessageBox.Show(L.T("gui.mw.mig.msg_need_wop"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(patchPath) || !WtPackVolumeResolver.Exists(patchPath))
        {
            MessageBox.Show(L.T("gui.mw.mig.msg_need_patch"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (execute && MigrateEnableDiffReviewCheck?.IsChecked == true && _migrateDiffSelection == null)
        {
            if (!await TryOpenMigrateDiffDialogAsync())
                return;
        }

        bool inPlace = MigrateInPlaceRadio.IsChecked == true;
        string targetDir = inPlace ? currentWop : MigrateNewTargetBox.Text.Trim();
        if (!inPlace && string.IsNullOrWhiteSpace(targetDir))
        {
            MessageBox.Show(L.T("gui.mw.mig.msg_need_new_target"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var saveOptions = BuildMigrateSaveOptions();
        if (saveOptions.Mode == SaveInheritanceMode.InheritFromCustomDir
            && (string.IsNullOrWhiteSpace(saveOptions.CustomSourcePath) || !Directory.Exists(saveOptions.CustomSourcePath)))
        {
            MessageBox.Show(L.T("gui.mw.mig.msg_need_custom_save"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool useOnlineFallback = MigrateUseOnlineFallbackCheck.IsChecked == true;
        bool includeInf = MigrateIncludeInfantryCheck.IsChecked == true;
        var migrateOptGroups = GetMigrateOptionalGroups();
        bool forceCopy = MigrateForceCopyCheck?.IsChecked == true;
        bool overwriteCfg = MigrateOverwriteConfigCheck?.IsChecked == true;
        bool verifySha = MigrateVerifyShaCheck?.IsChecked != false;
        int maxParallel = ReadParallelism(MigrateParallelCombo);
        var diffSelection = BuildMigrateDiffSelection();
        var extraDonors = useOnlineFallback ? _donors.ToList() : new List<string>();

        string patchPwd = GetMigratePatchPassword();
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(execute ? L.T("gui.mw.op.migrate") : L.T("gui.mw.op.plan_migrate"), sw);

        try
        {
            using var deltaPack = WtPackReader.Open(patchPath, patchPwd);
            var pool = new DonorPool();
            Log(L.F("gui.mw.log.scanning_cur_wop", currentWop));
            await pool.AddDonorDirectoryAsync(currentWop, label: "current_wop", maxParallelism: maxParallel, progress: progress, ct: ct);

            string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
            foreach (string d in extraDonors)
            {
                if (Path.GetFullPath(d).Equals(Path.GetFullPath(currentWop), StringComparison.OrdinalIgnoreCase)) continue;
                Log(L.F("gui.mw.log.scanning_fallback", d));
                await pool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFile, maxParallelism: maxParallel, progress: progress, ct: ct);
            }

            var plan = await Task.Run(() => WopDeltaEngine.BuildMigrationPlan(
                deltaPack,
                pool,
                currentWop,
                targetDir,
                includeOptionalInfantry: includeInf,
                forceCopy: forceCopy,
                overwriteUserInit: overwriteCfg,
                diffSelection: diffSelection,
                saveOptions: saveOptions,
                enabledOptionalGroups: migrateOptGroups), ct);

            string modeStr = plan.IsInPlace ? L.T("gui.mw.mig.mode_inplace") : L.F("gui.mw.mig.mode_new_dir", plan.TargetDirectory);
            string advNote = (plan.KeptLocalOverrideCount > 0 || plan.SkippedAddedCount > 0 || plan.ExtraFilesToCarryOver.Count > 0 || plan.ExtraDeleteCount > 0)
                ? L.F("gui.mw.mig.adv_note_mig", plan.KeptLocalOverrideCount, plan.SkippedAddedCount, plan.ExtraFilesToCarryOver.Count, plan.ExtraDeleteCount)
                : "";
            string summary = L.F("gui.mw.mig.plan_summary",
                modeStr,
                plan.TargetWopVersion,
                plan.KeepInPlaceCount,
                plan.ReuseHardlinkCount,
                Hashing.FormatBytes(plan.ReuseHardlinkBytes),
                plan.ExtractCount,
                Hashing.FormatBytes(plan.ExtractBytes),
                plan.FilesToDelete.Count,
                plan.SkipOptionalCount,
                plan.MissingCount,
                Hashing.FormatBytes(plan.MissingBytes),
                advNote);

            MigratePatchInfoText.Text = summary;
            Log(summary);
            foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Log(hint);
            foreach (string missing in Synthesizer.DescribeMissing(plan.FileItems).Take(5))
                Log(missing);

            if (!execute)
            {
                if (plan.MissingCount > 0)
                    Log(L.F("gui.mw.mig.plan_warn_missing", plan.MissingCount));
                else
                    Log(L.T("gui.mw.mig.plan_ok"));
                return;
            }

            if (!TryResolveMissingSkipPolicy(
                plan.MissingCount, plan.MissingBytes,
                plan.CoreMissingCount, plan.CoreMissingBytes,
                Synthesizer.DescribeMissing(plan.FileItems),
                Synthesizer.DescribeCoreMissing(plan.FileItems),
                allowSkipMissingButton,
                out var migSkipPolicy))
            {
                return;
            }

            if (plan.IsInPlace)
            {
                string backupLine = saveOptions.BackupBeforeInPlaceUpgrade ? L.T("gui.mw.mig.backup_line") : "";
                var confirm = MessageBox.Show(
                    L.F("gui.mw.mig.confirm_body", plan.TargetDirectory, plan.TargetWopVersion, plan.ExtractCount, plan.FilesToDelete.Count, backupLine),
                    L.T("gui.mw.mig.confirm_title"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    _operationResult = L.T("gui.common.cancelled");
                    return;
                }
            }

            Log(L.F("gui.mw.log.mig_start", plan.TargetDirectory));
            InvalidateVerifyResultsForTarget(plan.TargetDirectory);
            var res = await WopDeltaEngine.ApplyMigrationAsync(
                plan,
                deltaPack,
                maxParallelism: maxParallel,
                verifyExtractedSha256: verifySha,
                saveTemplateAssembly: Assembly.GetExecutingAssembly(),
                progress: progress,
                ct: ct,
                createRestorePoint: MigrateRestorePointCheck.IsChecked == true,
                missingSkipPolicy: migSkipPolicy);

            Log(L.F("gui.mw.log.mig_done", res.ElapsedSeconds, res.TargetWopVersion, res.ExtractedCount, res.HardlinkedCount, res.DeletedCount) +
                (res.CarriedOverExtraCount > 0 ? L.F("gui.mw.log.mig_carried", res.CarriedOverExtraCount) : ""));
            LogSkippedMissingSummary(res.SkippedMissingFiles);

            string saveSummary = FormatSaveInheritanceSummary(res.SaveResult);
            if (!string.IsNullOrEmpty(saveSummary))
                Log(saveSummary.Trim());
            string skippedNote = res.SkippedMissingCount > 0
                ? L.F("gui.mw.done.skipped_missing_note", res.SkippedMissingCount, Hashing.FormatBytes(res.SkippedMissingBytes), res.SkippedCoreMissingCount)
                : "";

            PrepareVerification(res.TargetDirectory, deltaPack.GetEmbeddedRecipes().FirstOrDefault());

            string carriedNote = res.CarriedOverExtraCount > 0 ? L.F("gui.mw.mig.done_carried", res.CarriedOverExtraCount) : "";
            await ShowRecoveryCompletionAsync(res.TargetDirectory, res.RestorePointId,
                L.F("gui.mw.mig.done_body", res.ElapsedSeconds, res.TargetDirectory, res.TargetWopVersion, res.ExtractedCount, res.DeletedCount, carriedNote, saveSummary + skippedNote),
                L.T("gui.mw.mig.done_title"));
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.mig_cancelled"));
        }
        catch (WtPackPasswordException pex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.pwd_error_fmt", pex.Message));
            MessageBox.Show(pex.Message, L.T("gui.mw.pwd.err_title"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.error_fmt", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.mig_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== SUB-TAB 2.4: SPLIT / MERGE / CONVERT MULTI-VOLUME .WTPACK ====================

    private void OnVolumeBrowseInput(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("gui.mw.dlg.vol_input"),
            Filter = WtPackOpenFilter
        };
        if (dlg.ShowDialog() != true) return;

        VolumeInputBox.Text = dlg.FileName;
        string basePath = WtPackVolumeResolver.NormalizeBasePackPath(dlg.FileName);
        string dir = Path.GetDirectoryName(basePath) ?? AppContext.BaseDirectory;
        string stem = Path.GetFileNameWithoutExtension(basePath);
        if (stem.EndsWith(".wtpack", StringComparison.OrdinalIgnoreCase))
            stem = Path.GetFileNameWithoutExtension(stem);

        try
        {
            var header = WtPackReader.Probe(dlg.FileName);
            string kind = header.SourceDescriptor.BackingKind switch
            {
                WtPackBackingKind.SplitVolumes => L.F("gui.mw.vol.kind_split", header.SourceDescriptor.VolumeCount),
                WtPackBackingKind.ZipStoreEntry => L.F("gui.mw.vol.kind_zip", header.SourceDescriptor.VolumeCount, header.SourceDescriptor.InnerZipEntryName),
                _ => L.T("gui.mw.vol.kind_single")
            };

            if (header.IsEncrypted)
            {
                VolumeInfoText.Text = L.F("gui.mw.vol.info_enc", kind, Hashing.FormatBytes(header.PackageFileSize));
            }
            else
            {
                using var reader = WtPackReader.Open(dlg.FileName);
                string ver = reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? L.T("gui.mw.mig.unknown_target");
                VolumeInfoText.Text = L.F("gui.mw.vol.info_plain", kind, ver, Hashing.FormatBytes(reader.PackageFileSize), reader.ObjectCount);
            }

            // Suggest sensible default mode & output filename
            if (header.SourceDescriptor.IsMultiVolume && header.SourceDescriptor.BackingKind == WtPackBackingKind.SplitVolumes)
            {
                VolumeMergeRadio.IsChecked = true;
                VolumeOutputBox.Text = Path.Combine(dir, $"{stem}_merged.wtpack");
            }
            else
            {
                VolumeSplitRadio.IsChecked = true;
                VolumeOutputBox.Text = Path.Combine(dir, $"{stem}_split.wtpack");
            }
        }
        catch (Exception ex)
        {
            // Could be a Deflate-compressed .zip/.zip.001 — still convertible via streaming!
            VolumeInfoText.Text = WtPackVolumeResolver.IsZipOrSplitZipPath(dlg.FileName)
                ? L.F("gui.mw.vol.info_zip", Path.GetFileName(dlg.FileName))
                : L.F("gui.mw.vol.info_err", ex.Message);
            VolumeSplitRadio.IsChecked = true;
            VolumeOutputBox.Text = Path.Combine(dir, $"{stem}_converted.wtpack");
        }
    }

    private void OnVolumeModeChanged(object sender, RoutedEventArgs e)
    {
        if (VolumeSplitSizeCombo == null || VolumeCustomMbBox == null) return;
        bool isSplit = VolumeSplitRadio.IsChecked == true;
        VolumeSplitSizeCombo.IsEnabled = isSplit;
        VolumeCustomMbBox.IsEnabled = isSplit && VolumeSplitSizeCombo.SelectedItem is ComboBoxItem item && item.Tag as string == "custom";
    }

    private void OnVolumeSplitSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VolumeCustomMbBox == null) return;
        bool isSplit = VolumeSplitRadio?.IsChecked == true;
        VolumeCustomMbBox.IsEnabled = isSplit && VolumeSplitSizeCombo.SelectedItem is ComboBoxItem item && item.Tag as string == "custom";
    }

    private void OnVolumeBrowseOutput(object sender, RoutedEventArgs e)
    {
        bool isSplit = VolumeSplitRadio.IsChecked == true;
        var dlg = new SaveFileDialog
        {
            Title = isSplit ? L.T("gui.mw.dlg.vol_out_split") : L.T("gui.mw.dlg.vol_out_merge"),
            FileName = isSplit ? "wop_split.wtpack" : "wop_merged.wtpack",
            Filter = L.T("gui.mw.filter.wtpack_save")
        };
        if (dlg.ShowDialog() == true)
            VolumeOutputBox.Text = dlg.FileName;
    }

    private async void OnVolumeConvertClick(object sender, RoutedEventArgs e)
    {
        string inPath = VolumeInputBox.Text.Trim();
        string outPath = VolumeOutputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(inPath) || !WtPackVolumeResolver.Exists(inPath))
        {
            MessageBox.Show(L.T("gui.mw.vol.msg_need_input"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show(L.T("gui.mw.vol.msg_need_output"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool isSplit = VolumeSplitRadio.IsChecked == true;
        long maxVolumeBytes = 0;
        if (isSplit)
        {
            try
            {
                maxVolumeBytes = ReadSplitSizeFromControls(VolumeSplitSizeCombo, VolumeCustomMbBox, outPath);
                if (maxVolumeBytes <= 0)
                {
                    MessageBox.Show(L.T("gui.mw.vol.msg_need_split_size"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, L.T("gui.mw.msg.invalid_split_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        bool autoLoad = VolumeAutoLoadSynthCheck.IsChecked == true;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(isSplit ? L.T("gui.mw.op.vol_split") : L.T("gui.mw.op.vol_merge"), sw);

        try
        {
            string opName = isSplit ? L.F("gui.mw.vol.op_split_desc", Hashing.FormatBytes(maxVolumeBytes)) : L.T("gui.mw.vol.op_merge_desc");
            Log(L.F("gui.mw.log.vol_start", opName));
            Log(L.F("gui.mw.log.vol_in", inPath));
            Log(L.F("gui.mw.log.vol_out", outPath));

            var res = await WtPackVolumeTools.ConvertOrSplitAsync(
                inPath,
                outPath,
                maxVolumeBytes: maxVolumeBytes,
                keepSingleVolumePlainName: !isSplit,
                progress: progress,
                ct: ct);

            Log(L.F("gui.mw.log.vol_done", res.ElapsedSeconds, Hashing.FormatBytes(res.TotalBytes), res.OutputVolumeCount));
            foreach (string v in res.OutputVolumePaths)
                Log($"  - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");

            VolumeInfoText.Text = L.F("gui.mw.vol.done_banner", res.ElapsedSeconds, res.OutputVolumeCount, Hashing.FormatBytes(res.TotalBytes), res.PrimaryOutputPath);

            if (autoLoad)
                LoadPackIntoSynthTab(res.PrimaryOutputPath);

            MessageBox.Show(
                L.F("gui.mw.vol.done_body", isSplit ? L.T("gui.mw.vol.action_split") : L.T("gui.mw.vol.action_merge"), res.ElapsedSeconds, res.OutputVolumeCount, Hashing.FormatBytes(res.TotalBytes), res.PrimaryOutputPath),
                L.T("gui.mw.vol.done_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            Log(L.T("gui.mw.log.vol_cancelled"));
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            Log(L.F("gui.mw.log.error_fmt", ex.Message));
            MessageBox.Show(L.F("gui.mw.msg.vol_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== TAB 3: VERIFY & REPAIR ====================

    private async void OnVerifyClick(object sender, RoutedEventArgs e)
    {
        if (VerifyRecipeCombo.SelectedItem is not RecipeChoice choice)
        {
            ResetVerifyResults(L.T("gui.mw.verify.need_recipe"));
            VerifyRecipeCombo.Focus();
            return;
        }
        string targetDir = VerifyTargetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            ResetVerifyResults(L.T("gui.mw.verify.need_dir"));
            VerifyTargetBox.Focus();
            return;
        }

        ResetVerifyResults(L.T("gui.mw.verify.running"));
        VerifyMode mode = ModeFullRadio.IsChecked == true ? VerifyMode.FullSha256 : VerifyMode.Quick;
        bool strictUser = StrictUserCheck.IsChecked == true;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(L.T("gui.mw.op.verify"), sw);

        try
        {
            var report = await Verifier.VerifyDirectoryAsync(
                choice.Recipe, targetDir, mode: mode, strictUserInit: strictUser, progress: progress, ct: ct);
            _lastVerifyReport = report;
            _lastVerifyMode = mode;

            RenderVerifyReport(report, mode);
        }
        catch (OperationCanceledException)
        {
            _operationResult = L.T("gui.common.cancelled");
            ResetVerifyResults(L.T("gui.mw.verify.cancelled"));
        }
        catch (Exception ex)
        {
            _operationResult = L.T("gui.common.failed");
            ResetVerifyResults(L.F("gui.mw.verify.failed", ex.Message));
            Log(VerifySummaryText.Text);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    private void RenderVerifyReport(VerifyReport report, VerifyMode mode)
    {
        _allVerifyRows = report.Items.Select(i => new VerifyRowView
        {
            StatusText = i.Status switch
            {
                VerifyStatus.Pass => L.T("gui.mw.verify.st.pass"),
                VerifyStatus.UserDataSkipped => L.T("gui.mw.verify.st.user"),
                VerifyStatus.OptionalMissing => L.T("gui.mw.verify.st.opt_missing"),
                VerifyStatus.Missing => L.T("gui.mw.verify.st.missing"),
                VerifyStatus.SizeMismatch => L.T("gui.mw.verify.st.size"),
                VerifyStatus.HashMismatch => L.T("gui.mw.verify.st.hash"),
                _ => i.Status.ToString()
            },
            RoleText = i.Role.ToString(),
            RelPath = i.RelPath,
            ExpectedSizeText = i.ExpectedSize >= 0 ? Hashing.FormatBytes(i.ExpectedSize) : "-",
            ActualSizeText = i.ActualSize.HasValue ? Hashing.FormatBytes(i.ActualSize.Value) : "-",
            ShortSha = i.ExpectedSha256.Length >= 16 ? i.ExpectedSha256[..16] : i.ExpectedSha256,
            RawStatus = i.Status
        }).ToList();

        ApplyVerifyFilter();
        VerifySummaryText.Text = L.F("gui.mw.verify.summary_fmt",
            report.IsHealthy ? L.T("gui.mw.verify.healthy") : L.F("gui.mw.verify.problems", report.ProblemCount),
            report.WopVersion,
            mode == VerifyMode.FullSha256 ? L.T("gui.verify.mode.full") : L.T("gui.verify.mode.quick"),
            report.ElapsedSeconds,
            report.PassCount,
            report.UserDataSkippedCount,
            report.OptionalMissingCount);

        VerifySummaryBorder.Background = new SolidColorBrush(report.IsHealthy
            ? Color.FromRgb(236, 253, 245)
            : Color.FromRgb(254, 242, 242));
        RepairBtn.IsEnabled = report.ProblemCount > 0;
    }

    private async void OnRepairClick(object sender, RoutedEventArgs e)
    {
        if (_lastVerifyReport == null || _lastVerifyReport.ProblemCount == 0) return;
        if (VerifyRecipeCombo.SelectedItem is not RecipeChoice choice) return;

        var badPaths = _lastVerifyReport.Items
            .Where(i => i.Status is VerifyStatus.Missing or VerifyStatus.SizeMismatch or VerifyStatus.HashMismatch)
            .Select(i => i.RelPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (badPaths.Count == 0) return;

        var confirm = MessageBox.Show(
            L.F("gui.mw.verify.confirm_repair", badPaths.Count),
            L.T("gui.mw.verify.confirm_repair_title"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        string targetDirectory = _lastVerifyReport.TargetDirectory;
        MainTabs.SelectedItem = SynthTab;
        await RunPlanOrSynthesizeAsync(execute: true, onlyPaths: badPaths, overrideTarget: targetDirectory, overrideRecipe: choice.Recipe);
    }

    private void OnVerifyInputChanged(object sender, RoutedEventArgs e)
        => ResetVerifyResults(_lastVerifyReport != null
            ? L.T("gui.mw.verify.input_changed")
            : L.T("gui.verify.placeholder"));

    private void InvalidateVerifyResultsForTarget(string targetDirectory)
    {
        if (_lastVerifyReport != null && StringComparer.OrdinalIgnoreCase.Equals(
                Path.TrimEndingDirectorySeparator(_lastVerifyReport.TargetDirectory),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory))))
            ResetVerifyResults(L.T("gui.mw.verify.updating_dir"));
    }

    private void ResetVerifyResults(string message)
    {
        if (VerifyGrid == null) return;
        _lastVerifyReport = null;
        _allVerifyRows = new();
        VerifySummaryText.Text = message;
        VerifySummaryBorder.Background = (Brush)FindResource("SurfaceBrush");
        RepairBtn.IsEnabled = false;
        ApplyVerifyFilter();
    }

    private void OnFilterVerifyGrid(object sender, RoutedEventArgs e) => ApplyVerifyFilter();

    private void ApplyVerifyFilter()
    {
        if (VerifyGrid == null) return;
        bool onlyBad = OnlyProblemsCheck?.IsChecked == true;
        string query = VerifySearchBox?.Text.Trim() ?? "";
        VerifyGrid.ItemsSource = _allVerifyRows.Where(row =>
            (!onlyBad || row.RawStatus is VerifyStatus.Missing or VerifyStatus.SizeMismatch or VerifyStatus.HashMismatch) &&
            row.RelPath.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private string ApplySelectedSaveTemplateIfNeeded(string targetDirectory)
    {
        var saveMode = GetSelectedSaveMode();
        if (saveMode == SaveTemplateMode.None) return "";
        var saveRes = SaveTemplateManager.InstallTemplate(
            targetDirectory,
            saveMode,
            overwriteExisting: false,
            resourceAssembly: Assembly.GetExecutingAssembly());
        if (saveRes.SkippedBecauseExists)
        {
            string skipMsg = L.F("gui.mw.save.exists_skip", saveRes.AccountName);
            Log(skipMsg);
            return "\n" + skipMsg;
        }
        string label = saveMode == SaveTemplateMode.StarterEmpty ? L.T("gui.mw.save.tpl_starter") : L.T("gui.mw.save.tpl_full");
        Log(L.F("gui.mw.log.save_tpl_written", targetDirectory, saveRes.AccountName, label, saveRes.FilesWritten));
        return "\n" + L.F("gui.mw.save.tpl_created", label, saveRes.AccountName);
    }

    private SaveTemplateMode GetSelectedSaveMode()
    {
        if (SaveModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "StarterEmpty" => SaveTemplateMode.StarterEmpty,
                "FullUnlock" => SaveTemplateMode.FullUnlock,
                _ => SaveTemplateMode.None
            };
        }
        return SaveTemplateMode.None;
    }

    private void OnCreateSaveOnlyClick(object sender, RoutedEventArgs e)
    {
        string targetDir = TargetDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            MessageBox.Show(L.T("gui.mw.save.only_need_target"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string tag = (SaveModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "None";
        if (tag is "Inherit" or "InheritBackup")
        {
            string? fallbackWop = _donors.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "Save")));
            var opts = BuildSynthSaveOptions(fallbackWop);
            string? effSrc = opts.Mode == SaveInheritanceMode.InheritFromCustomDir ? opts.CustomSourcePath : fallbackWop;
            if (string.IsNullOrWhiteSpace(effSrc) || !Directory.Exists(effSrc))
            {
                MessageBox.Show(L.T("gui.mw.save.only_need_src"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                var res = SaveInheritanceManager.ApplySaveInheritance(effSrc, targetDir, opts, Assembly.GetExecutingAssembly());
                string note = FormatSaveInheritanceSummary(res).Trim();
                Log(L.F("gui.mw.log.save_inherit", note));
                MessageBox.Show(L.F("gui.mw.save.inherit_done_body", res.TargetWopDir, note), L.T("gui.mw.save.inherit_done_title"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(L.F("gui.mw.save.inherit_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        var mode = GetSelectedSaveMode();
        if (mode == SaveTemplateMode.None)
        {
            MessageBox.Show(L.T("gui.mw.save.only_choose_mode"), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string label = mode == SaveTemplateMode.StarterEmpty ? L.T("gui.mw.save.tpl_starter_long") : L.T("gui.mw.save.tpl_full_long");
        try
        {
            var res = SaveTemplateManager.InstallTemplate(targetDir, mode, overwriteExisting: false, resourceAssembly: Assembly.GetExecutingAssembly());
            if (res.SkippedBecauseExists)
            {
                var confirm = MessageBox.Show(
                    L.F("gui.mw.save.replace_confirm", targetDir, res.AccountName, label),
                    L.T("gui.mw.save.replace_title"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
                res = SaveTemplateManager.InstallTemplate(targetDir, mode, overwriteExisting: true, resourceAssembly: Assembly.GetExecutingAssembly());
            }

            Log(L.F("gui.mw.log.save_tpl_written", res.TargetWopDir, res.AccountName, label, res.FilesWritten));
            MessageBox.Show(
                L.F("gui.mw.save.tpl_done_body", label, res.TargetWopDir, res.AccountName),
                L.T("gui.mw.save.tpl_done_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.F("gui.mw.save.tpl_failed", ex.Message), L.T("gui.common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => RequestTaskCancellation();

    private void RequestTaskCancellation()
    {
        if (_cts is not { IsCancellationRequested: false } operation) return;
        CancelBtn.IsEnabled = false;
        ProgressLabel.Text = L.F("gui.mw.progress.cancelling", _operationName);
        operation.Cancel();
    }

    private void OnToggleActivityLog(object sender, RoutedEventArgs e)
    {
        bool expand = ActivityLogBox.Visibility != Visibility.Visible;
        ActivityLogBox.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ActivityLogBtn.Content = expand ? L.T("gui.mw.btn.collapse_log") : L.T("gui.main.btn.activity_log");
        if (expand) ActivityLogBox.ScrollToEnd();
    }

    private void OnOpenExternalLink(object sender, RequestNavigateEventArgs e)
    {
        OpenExternalUrl(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void OnOpenGitHubButtonClick(object sender, RoutedEventArgs e) => OpenExternalUrl(ProjectGitHubUrl);

    private async void OnCopyGitHubUrlClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ProjectGitHubUrl);
            CopyGitHubBtn.Content = L.T("gui.mw.about.copied");
            await Task.Delay(1500);
            CopyGitHubBtn.Content = L.T("gui.about.btn.copy_link");
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.F("gui.mw.about.copy_failed", ex.Message, ProjectGitHubUrl), L.T("gui.common.tip"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.F("gui.mw.about.open_url_failed", ex.Message, url), L.T("gui.mw.about.open_url_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private (CancellationToken Token, IProgress<ProgressUpdate> Progress) BeginOperation(string name, Stopwatch stopwatch)
    {
        var operation = new CancellationTokenSource();
        _cts = operation;
        _operationName = name;
        _operationResult = L.T("gui.common.done");
        MainTabs.IsEnabled = false;
        RefreshUpdateControls();
        CancelBtn.Visibility = Visibility.Visible;
        CancelBtn.IsEnabled = true;
        MainProgressBar.Value = 0;
        MainProgressBar.IsIndeterminate = true;
        MainProgressBar.Visibility = Visibility.Visible;
        ProgressLabel.Text = L.F("gui.mw.progress.preparing", name);
        ElapsedLabel.Text = "";
        Log(L.F("gui.mw.log.task_started", name));

        var progress = new Progress<ProgressUpdate>(update =>
        {
            if (!ReferenceEquals(_cts, operation) || operation.IsCancellationRequested) return;
            bool hasBytes = update.TotalBytes > 0;
            bool hasTotal = hasBytes || update.Total > 0;
            double percent = hasBytes ? (double)update.BytesProcessed / update.TotalBytes * 100
                : update.Total > 0 ? (double)update.Completed / update.Total * 100 : 0;
            MainProgressBar.IsIndeterminate = !hasTotal;
            MainProgressBar.Value = Math.Clamp(percent, 0, 100);
            string count = update.Total > 0 ? $" · {update.Completed:N0} / {update.Total:N0}" : "";
            string percentText = hasTotal ? $" · {MainProgressBar.Value:F0}%" : "";
            string phase = update.Phase switch
            {
                "scan_donor" => L.T("gui.mw.phase.scan_donor"),
                "diff_scan" => L.T("gui.mw.phase.diff_scan"),
                "ingest" => L.T("gui.mw.phase.ingest"),
                "synthesize" => L.T("gui.mw.phase.synthesize"),
                "pack_decode" => L.T("gui.mw.phase.pack_decode"),
                "delta_pack" or "pack" => L.T("gui.mw.phase.pack"),
                "verify" => L.T("gui.mw.phase.verify"),
                "backup_create" => L.T("gui.mw.phase.backup_create"),
                "backup_verify" => L.T("gui.mw.phase.backup_verify"),
                "backup_restore" => L.T("gui.mw.phase.backup_restore"),
                "split_pack" => L.T("gui.mw.phase.split_pack"),
                "merge_pack" => L.T("gui.mw.phase.merge_pack"),
                "convert_pack" => L.T("gui.mw.phase.convert_pack"),
                _ => L.T("gui.mw.phase.default")
            };
            ProgressLabel.Text = $"{name} · {phase}{count}{percentText}";
            ElapsedLabel.Text = L.F("gui.mw.elapsed_sec", stopwatch.Elapsed.TotalSeconds);
        });
        return (operation.Token, progress);
    }

    private void EndOperation(Stopwatch stopwatch)
    {
        if (!stopwatch.IsRunning) return;
        stopwatch.Stop();
        _cts?.Dispose();
        _cts = null;
        MainTabs.IsEnabled = true;
        RefreshUpdateControls();
        CancelBtn.Visibility = Visibility.Collapsed;
        CancelBtn.IsEnabled = false;
        MainProgressBar.IsIndeterminate = false;
        MainProgressBar.Visibility = Visibility.Collapsed;
        ProgressLabel.Text = $"{_operationName} · {_operationResult}";
        ElapsedLabel.Text = L.F("gui.mw.elapsed_sec", stopwatch.Elapsed.TotalSeconds);
        Log(L.F("gui.mw.log.task_ended", ProgressLabel.Text, ElapsedLabel.Text));
    }

    private void Log(string message)
    {
        ActivityLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        if (ActivityLogBox.Visibility == Visibility.Visible) ActivityLogBox.ScrollToEnd();
    }
}
