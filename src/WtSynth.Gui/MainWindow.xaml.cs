using System.Collections.ObjectModel;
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

namespace WtSynth.Gui;

public sealed class RecipeChoice
{
    public required RecipeDocument Recipe { get; init; }
    public required string SourceTag { get; init; }
    public string DisplayName
    {
        get
        {
            string desc = !string.IsNullOrWhiteSpace(Recipe.SourceDescription) && !Recipe.SourceDescription.StartsWith("Ingested from ")
                ? $" — {Recipe.SourceDescription}"
                : "";
            return $"[{SourceTag}] {Recipe.WopVersion} (引擎 {Recipe.EngineVersion}, {Recipe.Files.Count} 文件, {Hashing.FormatBytes(Recipe.TotalBytes)}){desc}";
        }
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
    private readonly ObservableCollection<string> _packOnlines = new();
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
        AboutVersionText.Text = $"V{version}";
        Title = $"{Title} · {AboutVersionText.Text}";
        AboutRuntimeText.Text = $"{RuntimeInformation.FrameworkDescription} (WPF · {RuntimeInformation.ProcessArchitecture}) · 纯 C# 零第三方依赖";
        DonorListBox.ItemsSource = _donors;
        PackWopListBox.ItemsSource = _packWops;
        PackOnlineListBox.ItemsSource = _packOnlines;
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
            _recipes.Add(new RecipeChoice { Recipe = r, SourceTag = "内置" });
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
                        _recipes.Add(new RecipeChoice { Recipe = r, SourceTag = "本地目录" });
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
            if (!_packOnlines.Contains(d, StringComparer.OrdinalIgnoreCase))
                _packOnlines.Add(d);
        }

        if (_donors.Count > 0 && string.IsNullOrWhiteSpace(TargetDirBox.Text))
        {
            string? root = Path.GetPathRoot(_donors[0]);
            if (!string.IsNullOrEmpty(root))
                TargetDirBox.Text = Path.Combine(root, "WarThunderOffline_0.9.5");
        }
        UpdateHardlinkHint();
        RefreshQuickCompatibilityBanner();
        Log($"自动探测到 {dirs.Count} 个本地战雷安装目录。");
    }

    private void OnAutoDiscoverDonors(object sender, RoutedEventArgs e) => AutoDiscoverDonors();

    private void OnAddDonor(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择战雷联机版或旧版 WOP 目录" };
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

    private const string WtPackOpenFilter =
        "WtSynth 离线包与分卷 (*.wtpack;*.wtpack.001;*.wtpack.part001;*.wtpack.part1;*.zip;*.zip.001)|*.wtpack;*.wtpack.001;*.wtpack.part001;*.wtpack.part1;*.zip;*.zip.001|" +
        "所有分卷文件 (*.wtpack.*;*.zip.*)|*.wtpack.*;*.zip.*|" +
        "所有文件 (*.*)|*.*";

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
            MessageBox.Show("请先选择补丁包或升级/降级包 (.wtpack / 分卷)。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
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
            MessageBox.Show("请先选择升级/降级包 (.wtpack / 分卷)。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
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
            $"需要密码：{roleLabel}",
            $"文件 “{Path.GetFileName(path)}” 已设置密码保护。\n请输入密码（不输入直接确定则默认为空密码）：")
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
            Title = "选择离线合成包或分卷 (.wtpack / .wtpack.001 / .zip.001)",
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
        SynthBtn.Content = "开始合成";
        string password = GetSynthPackPassword();
        try
        {
            using var reader = WtPackReader.Open(fileName, password);
            bool isDelta = reader.PackKind == PackKind.WopDeltaPatch;
            string lockTag = reader.IsEncrypted ? "🔒 " : "";
            string kindTag = isDelta ? "升降级差分包" : "在线合成包";
            string volTag = reader.IsMultiVolume ? $" · {reader.VolumeCount}分卷" : "";
            string modeLabel = isDelta
                ? $"{lockTag}升降级包{volTag} ({reader.SourceWopVersion ?? "?"} → {reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "?"})"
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

            SynthBtn.Content = isDelta ? "开始升级 / 降级" : "开始合成";
            if (isDelta)
            {
                string dstVer = reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "目标版本";
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(254, 252, 232));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(253, 224, 71));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(133, 77, 14));
                PlanSummaryText.Text =
                    $"已载入{lockTag}WOP 升级/降级差分包{volTag}：{reader.SourceWopVersion ?? "原版本"} → {dstVer}（{reader.ObjectCount} 个更新对象，需清理 {reader.DeletedPaths.Count} 个旧文件）。" +
                    $"目标目录可选现有 WOP 目录以原地迁移，也可选新目录。";
            }
            else
            {
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(239, 246, 255));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(191, 219, 254));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(30, 58, 138));
                PlanSummaryText.Text =
                    $"已载入{lockTag}合成包{volTag}：{reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "目标版本"}（{reader.ObjectCount} 个对象，{Hashing.FormatBytes(reader.PackageFileSize)}）。";
            }

            string volDetail = reader.IsMultiVolume ? $"共 {reader.VolumeCount} 卷, " : "";
            string encDetail = reader.IsEncrypted ? "已加密解锁, " : "";
            Log($"已加载补丁包: {Path.GetFileName(reader.PackagePath)} ({encDetail}{volDetail}总计 {Hashing.FormatBytes(reader.PackageFileSize)}, {reader.ObjectCount} 对象, {modeLabel})");
            if (!string.IsNullOrWhiteSpace(reader.Description))
                Log($"  说明: {reader.Description}");

            foreach (var r in reader.GetEmbeddedRecipes())
            {
                var existing = _recipes.FirstOrDefault(x => x.Recipe.RecipeId == r.RecipeId && x.Recipe.WopVersion == r.WopVersion && x.SourceTag == "补丁包内嵌");
                if (existing == null)
                {
                    var choice = new RecipeChoice { Recipe = r, SourceTag = "补丁包内嵌" };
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
                PlanSummaryText.Text = $"补丁包 {Path.GetFileName(fileName)} 已加密。输入密码后按回车，或点击“验证 / 载入”。";
                Log($"[提示] 检测到加密补丁包 {Path.GetFileName(fileName)}，请输入密码后使用。");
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
                Log($"[错误] {pex.Message}");
                MessageBox.Show(pex.Message, "密码错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            SynthBtn.Content = "开始合成";
            PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242));
            PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 165, 165));
            PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27));
            PlanSummaryText.Text = $"无法读取补丁包：{ex.Message}";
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
            Title = "导入外部 SHA-256 表、配方或 .wtpack 分卷",
            Filter = "支持的所有表 (*.wtrecipe.json;*.wtrecipe.br;*.wtpack;*.wtpack.001;*.zip;*.zip.001;*.sha256;*.txt)|*.wtrecipe.json;*.wtrecipe.br;*.wtpack;*.wtpack.001;*.zip;*.zip.001;*.sha256;*.txt|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        if (!TryPromptPasswordIfPackEncrypted(dlg.FileName, "导入外部补丁包配方", out string? pwd))
            return;
        try
        {
            var r = RecipeSerializer.LoadAny(dlg.FileName, pwd);
            var choice = new RecipeChoice { Recipe = r, SourceTag = $"外部:{Path.GetFileName(dlg.FileName)}" };
            _recipes.Insert(0, choice);
            if (selectForSynth) SynthRecipeCombo.SelectedItem = choice;
            else VerifyRecipeCombo.SelectedItem = choice;

            Log($"已导入外部 SHA 表: {choice.DisplayName}");
        }
        catch (WtPackPasswordException pex)
        {
            MessageBox.Show(pex.Message, "密码错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导入失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnExportSha256(object sender, RoutedEventArgs e)
    {
        if (VerifyRecipeCombo.SelectedItem is not RecipeChoice choice)
        {
            MessageBox.Show("请先选择一份 SHA 基准表。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "导出标准 sha256sum 文本清单",
            FileName = $"{choice.Recipe.RecipeId}.sha256",
            Filter = "SHA-256 清单 (*.sha256)|*.sha256|文本文件 (*.txt)|*.txt"
        };
        if (dlg.ShowDialog() == true)
        {
            RecipeSerializer.ExportSha256SumFile(choice.Recipe, dlg.FileName, includeOptional: true);
            MessageBox.Show($"已导出 {choice.Recipe.Files.Count} 条 SHA-256 记录到：\n{dlg.FileName}", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnBrowseTargetDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择离线版合成输出目录（建议使用空目录）" };
        if (dlg.ShowDialog() == true)
            TargetDirBox.Text = dlg.FolderName;
    }

    private void OnOpenTargetVerificationClick(object sender, RoutedEventArgs e)
    {
        string target = TargetDirBox.Text.Trim();
        if (!Directory.Exists(target))
        {
            PlanSummaryText.Text = "请选择已存在的目标目录，再进入校验。";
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
            choice = new RecipeChoice { Recipe = recipe, SourceTag = "迁移目标" };
            _recipes.Insert(0, choice);
        }
        VerifyRecipeCombo.SelectedItem = choice;
    }

    private void OnBrowseVerifyTarget(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择要校验的 WOP 离线版根目录" };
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
            string fsFormat = FileSystemHelper.GetDriveFormat(targetFull) ?? "未知文件系统";
            long? freeBytes = FileSystemHelper.GetAvailableFreeSpaceBytes(targetFull);
            string freeHint = freeBytes.HasValue ? $"，剩余 {Hashing.FormatBytes(freeBytes.Value)}" : "";
            bool supportsHl = FileSystemHelper.SupportsHardLinks(targetFull);
            bool anySame = _donors.Any(d => DonorPool.SameVolume(Path.GetPathRoot(d), targetVol));

            if (!supportsHl)
            {
                string extra = fsFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase)
                    ? "（单文件上限 4GB，推荐使用分卷 .wtpack）"
                    : "";
                HardlinkHintText.Text = $"目标盘 ({targetVol} {fsFormat}{freeHint})：不支持硬链接，将自动复制复用{extra}";
                HardlinkHintText.Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9));
            }
            else if (anySame)
            {
                HardlinkHintText.Text = $"同盘符 ({targetVol} {fsFormat}{freeHint})：支持零空间硬链接（配置类小文件自动独立复制防互改）";
                HardlinkHintText.Foreground = new SolidColorBrush(Color.FromRgb(15, 118, 110));
            }
            else
            {
                HardlinkHintText.Text = $"跨盘符 (目标 {targetVol} {fsFormat}{freeHint})：将复制复用（输出到 {Path.GetPathRoot(_donors[0])} 盘可零空间硬链接）";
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
                    throw new ArgumentException("请输入有效的自定义分卷大小（至少 1 MB）。");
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
            PackReuseModeHintText.Text = "绝对兼容性：跳过联机版比对，全量打包所有必需资产（~65-75 GB，支持无联机版及跨任意大版本 100% 合成），建议下方分卷选 3800 MB 或 1900 MB。";
            PackReuseModeHintText.Foreground = new SolidColorBrush(Color.FromRgb(15, 118, 110));
            PackReuseModeHintText.Visibility = Visibility.Visible;
        }
        else if (mode == ReuseMode.BetterCompatibilityModelsOnly)
        {
            PackReuseModeHintText.Text = "更好兼容性：跳过联机版一致的 3D 建模/贴图 (.grp/.dxp.bin)，将引擎/地图/音效/UI/DLL/索引头全部独立打入包内（同大版本跨热修 ~99.9%+ 兼容）。";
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

    private void RefreshQuickCompatibilityBanner()
    {
        if (CompatBannerText == null || CompatGradeBadge == null || CompatGradeBadgeText == null)
            return;

        _lastCompatReport = null;

        var recipe = (SynthRecipeCombo?.SelectedItem as RecipeChoice)?.Recipe;
        if (recipe == null)
        {
            CompatGradeBadge.Background = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            CompatGradeBadgeText.Text = "待选择";
            CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105));
            CompatBannerText.Text = "请选择目标 WOP 配方或载入 .wtpack 补丁包以自动评价版本兼容性。";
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

            var report = CompatibilityEvaluator.EvaluateQuick(
                CollectEffectiveCompatClientDirs(),
                recipe,
                provider,
                requestedSynthReuseMode: ReadReuseModeFromCombo(SynthReuseModeCombo),
                includeOptionalInfantry: IncludeInfantryCheck?.IsChecked == true);

            UpdateCompatibilityBanner(report);
        }
        catch (WtPackPasswordException pex)
        {
            CompatGradeBadge.Background = new SolidColorBrush(Color.FromRgb(217, 119, 6));
            CompatGradeBadgeText.Text = pex.PasswordWasEmpty ? "需要密码" : "密码错误";
            CompatBannerBorder.Background = new SolidColorBrush(Color.FromRgb(255, 251, 235));
            CompatBannerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 211, 77));
            CompatBannerText.Foreground = new SolidColorBrush(Color.FromRgb(146, 64, 14));
            CompatBannerText.Text = pex.Message;
        }
        catch (Exception ex)
        {
            CompatGradeBadge.Background = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            CompatGradeBadgeText.Text = "评估失败";
            CompatBannerText.Text = $"快速兼容性预估异常：{ex.Message}";
        }
    }

    private void UpdateCompatibilityBanner(CompatibilityReport report)
    {
        _lastCompatReport = report;
        string tag = report.EvaluationMode == CompatibilityEvaluationMode.ExactFileScan ? "实测" : "预估";
        CompatGradeBadge.Background = CompatibilityReportWindow.GetGradeBrush(report.Grade);
        CompatGradeBadgeText.Text = $"{report.Grade} 级 · {report.Score}分 ({tag})";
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
            MessageBox.Show("请先选择目标 WOP 配方或补丁包。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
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
            MessageBox.Show("请先选择或导入目标 WOP 配方 / 补丁包。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        string packPath = PackPathBox.Text.Trim();
        string packPwd = GetSynthPackPassword();
        ReuseMode reuseMode = ReadReuseModeFromCombo(SynthReuseModeCombo);
        bool includeInf = IncludeInfantryCheck.IsChecked == true;
        int maxParallel = ReadParallelism(SynthParallelCombo);
        var clientDirs = CollectEffectiveCompatClientDirs();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("兼容性实测", sw);

        try
        {
            using IObjectProvider provider = !string.IsNullOrEmpty(packPath) && WtPackVolumeResolver.Exists(packPath)
                ? WtPackReader.Open(packPath, packPwd)
                : NullObjectProvider.Instance;

            if (recipe == null)
                throw new InvalidOperationException("请先选择或导入目标 WOP 配方 / 补丁包。");

            var donorPool = new DonorPool();
            string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
            foreach (string d in clientDirs)
            {
                Log($"[兼容性实测] 正在扫描本地客户端: {d}");
                await donorPool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFile, maxParallelism: maxParallel, progress: progress, ct: ct);
            }

            var report = await Task.Run(() => CompatibilityEvaluator.EvaluateExact(
                donorPool,
                recipe,
                provider,
                requestedSynthReuseMode: reuseMode,
                includeOptionalInfantry: includeInf), ct);

            UpdateCompatibilityBanner(report);
            Log($"[兼容性实测完成 · {sw.Elapsed.TotalSeconds:F1}s] {report.BannerSummary}");
            foreach (string rec in report.Recommendations)
                Log($"  [建议] {rec}");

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
            _operationResult = "已取消";
            Log("兼容性实测已取消。");
            return null;
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] 兼容性实测失败: {ex.Message}");
            MessageBox.Show($"兼容性实测失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
            lines.Add($"资产已自动备份至：{res.BackupDirectory}");

        if (res.TemplateResult != null)
        {
            if (res.TemplateResult.SkippedBecauseExists)
                lines.Add($"存档提示：Save/{res.TemplateResult.AccountName} 已存在，已自动保留原存档。");
            else
            {
                string label = res.TemplateResult.Mode == SaveTemplateMode.StarterEmpty ? "初始空存档" : "全解锁存档";
                lines.Add($"已新建{label}：Save/{res.TemplateResult.AccountName}（账号/密码均为 {res.TemplateResult.AccountName}）");
            }
        }
        else if (res.WasInPlacePreserved)
        {
            string accText = res.InheritedAccounts.Count > 0 ? string.Join(", ", res.InheritedAccounts) : "当前存档目录";
            lines.Add($"原地保留存档：{accText}");
        }
        else
        {
            if (res.InheritedAccounts.Count > 0)
                lines.Add($"已继承存档账号：{string.Join(", ", res.InheritedAccounts)}（{res.FilesCopied} 文件, {Hashing.FormatBytes(res.BytesCopied)}）");
            if (res.SkippedExistingAccounts.Count > 0)
                lines.Add($"已跳过目标同名存档：{string.Join(", ", res.SkippedExistingAccounts)}");
            var extras = new List<string>();
            if (res.CopiedConfigBlk) extras.Add("config.blk");
            if (res.CopiedNativeSaveFiles > 0) extras.Add($"native存档({res.CopiedNativeSaveFiles})");
            if (res.CopiedModFiles > 0) extras.Add($"Mod({res.CopiedModFiles})");
            if (extras.Count > 0)
                lines.Add($"同步继承：{string.Join("、", extras)}");
            if (res.InheritedAccounts.Count == 0 && res.SkippedExistingAccounts.Count == 0 && res.FilesCopied == 0)
                lines.Add("存档继承：源目录中未检测到可复制的账号存档");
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
                hintBlock.Text = "未检测到账号存档";
                hintBlock.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }
            else
            {
                string names = string.Join(", ", accounts.Take(3).Select(a => a.AccountName));
                if (accounts.Count > 3) names += $" 等{accounts.Count}个";
                hintBlock.Text = $"存档({accounts.Count}): {names}";
                hintBlock.Foreground = new SolidColorBrush(Color.FromRgb(15, 118, 110));
                hintBlock.ToolTip = string.Join("\n", accounts.Select(a => $"{a.AccountName} ({a.FileCount} 文件, {Hashing.FormatBytes(a.TotalBytes)})"));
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
        var dlg = new OpenFolderDialog { Title = "选择旧版 WOP 根目录或 Save 存档目录" };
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
            MessageBox.Show("请先选择有效的旧版 WOP 目录或 Save 文件夹。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var accounts = SaveInheritanceManager.ListSaveAccounts(src);
        if (accounts.Count == 0)
        {
            MessageBox.Show($"在目录中未检测到任何 Save 账号文件夹：\n{src}", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveAccountSelectionWindow(src, accounts, _synthSelectedSaveAccounts) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _synthSelectedSaveAccounts = dlg.SelectedAccounts;
            SynthSaveAccountsHint.Text = _synthSelectedSaveAccounts == null
                ? $"已选全部 {accounts.Count} 个账号"
                : $"已选 {_synthSelectedSaveAccounts.Count}/{accounts.Count} 个账号";
            Log($"[存档账号复选] {SynthSaveAccountsHint.Text}");
        }
    }

    private async void OnSynthScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenSynthDiffDialogAsync();

    private async Task<bool> TryOpenSynthDiffDialogAsync()
    {
        string packPath = PackPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(packPath) || !WtPackVolumeResolver.Exists(packPath))
        {
            MessageBox.Show("请先选择有效的补丁/升降级包 (.wtpack 或分卷)。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        string targetDir = TargetDirBox.Text.Trim();
        string? wopDir = (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(Path.Combine(targetDir, "client")))
            ? targetDir
            : _donors.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "client")));

        if (string.IsNullOrWhiteSpace(wopDir) || !Directory.Exists(wopDir))
        {
            MessageBox.Show("未检测到本地已有 WOP 目录。\n请将“目标目录”指向现有 WOP 目录，或在素材列表中添加旧版 WOP 目录后再搜索差异文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        string packPwd = GetSynthPackPassword();
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("扫描合成差异", sw);
        try
        {
            Log($"正在扫描差异文件: {wopDir} vs {Path.GetFileName(packPath)}");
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
                ct: ct);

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
                Log($"[差异文件定制] {summary}");
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("差异文件扫描已取消。");
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] 差异文件扫描失败: {ex.Message}");
            MessageBox.Show($"差异文件扫描失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
        SynthDiffSummaryText.Text = "未定制（升级/覆写时按默认差异策略执行）";
        Log("已重置一键合成/升降级页的差异文件保留定制。");
    }

    private async void OnPlanClick(object sender, RoutedEventArgs e) => await RunPlanOrSynthesizeAsync(execute: false);
    private async void OnSynthesizeClick(object sender, RoutedEventArgs e) => await RunPlanOrSynthesizeAsync(execute: true);

    private async Task RunPlanOrSynthesizeAsync(bool execute, ISet<string>? onlyPaths = null, string? overrideTarget = null, RecipeDocument? overrideRecipe = null)
    {
        string packPath = PackPathBox.Text.Trim();
        string packPwd = GetSynthPackPassword();
        var recipe = overrideRecipe ?? (SynthRecipeCombo.SelectedItem as RecipeChoice)?.Recipe;
        if (recipe == null && (string.IsNullOrWhiteSpace(packPath) || !WtPackVolumeResolver.Exists(packPath)))
        {
            MessageBox.Show("请先选择或导入目标 WOP 配方 / 补丁包。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string targetDir = overrideTarget ?? TargetDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            MessageBox.Show("请先填写合成输出目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // If user checked "执行前弹出差异文件复选窗口" and hasn't reviewed yet, open the diff dialog before executing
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
        bool forceCopy = ForceCopyCheck.IsChecked == true;
        bool overwriteCfg = OverwriteConfigCheck.IsChecked == true;
        bool verifySha = SynthVerifyShaCheck?.IsChecked != false;
        int maxParallel = ReadParallelism(SynthParallelCombo);
        var synthDiffSelection = BuildSynthDiffSelection();
        var donors = _donors.ToList();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(onlyPaths != null ? "精准修复" : execute ? "合成安装" : "预演合成", sw);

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
                    var existingChoice = _recipes.FirstOrDefault(x => x.Recipe.RecipeId == recipe.RecipeId && x.Recipe.WopVersion == recipe.WopVersion && x.SourceTag == "补丁包内嵌");
                    if (existingChoice == null)
                    {
                        existingChoice = new RecipeChoice { Recipe = recipe, SourceTag = "补丁包内嵌" };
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
                    Log($"检测到目标目录已有 WOP，将按原地升级/降级更迭处理: {targetDir}");
                    await deltaPool.AddDonorDirectoryAsync(targetDir, label: "target_wop", maxParallelism: maxParallel, progress: progress, ct: ct);
                }
                foreach (string d in donors)
                {
                    if (Path.GetFullPath(d).Equals(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
                    Log($"正在扫描辅助素材目录: {d}");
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
                    saveOptions: saveOpts), ct);

                string mModeStr = mPlan.IsInPlace ? "原地升级/降级更迭" : $"新目录双版本共存 -> {mPlan.TargetDirectory}";
                string advNote = (mPlan.KeptLocalOverrideCount > 0 || mPlan.SkippedAddedCount > 0 || mPlan.ExtraFilesToCarryOver.Count > 0)
                    ? $" | 差异定制(留本地:{mPlan.KeptLocalOverrideCount}, 跳新增:{mPlan.SkippedAddedCount}, 携带额外:{mPlan.ExtraFilesToCarryOver.Count})"
                    : "";
                string mSummary =
                    $"[{mModeStr}] 版本变迁: {mPlan.ExpectedSourceVersion ?? "当前版"} → {mPlan.TargetWopVersion} | " +
                    $"保留未变: {mPlan.KeepInPlaceCount} | 硬链接复用: {mPlan.ReuseHardlinkCount} ({Hashing.FormatBytes(mPlan.ReuseHardlinkBytes)}) | " +
                    $"补丁包写入: {mPlan.ExtractCount} ({Hashing.FormatBytes(mPlan.ExtractBytes)}) | " +
                    $"清理废弃旧文件: {mPlan.FilesToDelete.Count} | 跳过可选步兵: {mPlan.SkipOptionalCount} | " +
                    $"缺失: {mPlan.MissingCount} ({Hashing.FormatBytes(mPlan.MissingBytes)}){advNote}";

                PlanSummaryText.Text = mSummary;
                Log(mSummary);
                foreach (string hint in mPlan.CopyDiagnostics?.FormatHints() ?? []) Log(hint);
                foreach (string missing in Synthesizer.DescribeMissing(mPlan.FileItems).Take(5))
                    Log(missing);

                if (!execute)
                {
                    if (mPlan.MissingCount > 0)
                        Log($"警告：仍缺 {mPlan.MissingCount} 个必需文件，请确认目标目录为对应旧版 WOP 或在素材列表中添加旧版 WOP / 联机版目录。");
                    else
                        Log("预演通过：可点击“开始升级 / 降级”安全执行版本更迭！");
                    return;
                }

                if (mPlan.MissingCount > 0)
                {
                    _operationResult = "缺少必需文件";
                    MessageBox.Show($"仍缺少 {mPlan.MissingCount} 个必需文件（{Hashing.FormatBytes(mPlan.MissingBytes)}），无法执行版本更迭。\n请确认“目标目录”指向对应的旧版 WOP 目录，或在上方素材目录中加入旧版 WOP / 联机版战雷目录。", "缺少必需文件", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (mPlan.IsInPlace)
                {
                    string backupLine = saveOpts.BackupBeforeInPlaceUpgrade ? "\n（将在变更前自动备份原 Save 存档目录）" : "";
                    var confirm = MessageBox.Show(
                        $"即将在当前 WOP 目录原地执行版本更迭：\n{mPlan.TargetDirectory}\n\n目标版本：{mPlan.TargetWopVersion}\n将写入 {mPlan.ExtractCount} 个更新文件，清理 {mPlan.FilesToDelete.Count} 个旧版本/选中废弃文件。\n（Save 存档与 Mod 目录受严格保护，且不会污染正版硬链接）{backupLine}\n\n是否继续？",
                        "确认执行原地升级/降级", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (confirm != MessageBoxResult.Yes)
                    {
                        _operationResult = "已取消";
                        return;
                    }
                }

                InvalidateVerifyResultsForTarget(mPlan.TargetDirectory);
                Log($"开始执行 WOP 版本更迭 [{mModeStr}] -> {mPlan.TargetDirectory}");
                var mRes = await WopDeltaEngine.ApplyMigrationAsync(
                    mPlan,
                    deltaReader,
                    maxParallelism: maxParallel,
                    verifyExtractedSha256: verifySha,
                    saveTemplateAssembly: Assembly.GetExecutingAssembly(),
                    progress: progress,
                    ct: ct,
                    createRestorePoint: SynthRestorePointCheck.IsChecked == true);

                Log($"更迭完成！耗时 {mRes.ElapsedSeconds}s | 当前版本: {mRes.TargetWopVersion} | 保留未变 {mRes.KeptUnchangedCount} | 硬链接 {mRes.HardlinkedCount} | 写入 {mRes.ExtractedCount} | 清理旧文件 {mRes.DeletedCount}" +
                    (mRes.CarriedOverExtraCount > 0 ? $" | 携带额外文件 {mRes.CarriedOverExtraCount}" : ""));

                string mSaveNote = FormatSaveInheritanceSummary(mRes.SaveResult);
                if (!string.IsNullOrEmpty(mSaveNote))
                    Log(mSaveNote.Trim());

                PrepareVerification(mRes.TargetDirectory, deltaReader.GetEmbeddedRecipes().FirstOrDefault());
                await ShowRecoveryCompletionAsync(mRes.TargetDirectory, mRes.RestorePointId,
                    $"WOP 版本更迭完成！（耗时 {mRes.ElapsedSeconds} 秒）\n\n模式：{mModeStr}\n当前版本：{mRes.TargetWopVersion}\n目标目录：{mRes.TargetDirectory}\n更新写入：{mRes.ExtractedCount} 个 | 清理旧文件：{mRes.DeletedCount} 个{mSaveNote}",
                    "升级/降级成功");
                return;
            }

            if (recipe == null)
                throw new InvalidOperationException("请先选择或导入目标 WOP 配方 / 补丁包。");

            var donorPool = new DonorPool();
            bool skipDonorScan = reuseMode == ReuseMode.AbsoluteCompatibilityStandalone
                && provider is WtPackReader absReader
                && absReader.PackReuseMode == ReuseMode.AbsoluteCompatibilityStandalone
                && onlyPaths == null;

            if (skipDonorScan)
            {
                Log("绝对兼容性模式：检测到独立全量补丁包，跳过联机版扫描，将全部必需文件直接独立释放。");
            }
            else
            {
                string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
                foreach (string d in donors)
                {
                    Log($"正在扫描素材目录: {d}");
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
                diffSelection: synthDiffSelection), ct);

            var exactCompat = await Task.Run(() => CompatibilityEvaluator.EvaluateExact(
                donorPool, recipe, provider, reuseMode, includeInf), ct);
            UpdateCompatibilityBanner(exactCompat);

            string modeName = Classification.GetReuseModeDisplayName(reuseMode);
            string fallbackNote = plan.CompatFallbackToDonorCount > 0
                ? $" | 注：{plan.CompatFallbackToDonorCount} 个文件因补丁包未收录已回退复用在线版"
                : "";

            string summary =
                $"目标版本: {plan.WopVersion} [{modeName}] | 硬链接复用: {plan.HardlinkCount} 个 ({Hashing.FormatBytes(plan.HardlinkBytes)}, 0额外空间) | " +
                $"跨路径找回: {plan.ContentRecoveredCount} 个 ({Hashing.FormatBytes(plan.ContentRecoveredBytes)}) | " +
                $"拷贝: {plan.CopyCount} 个 ({Hashing.FormatBytes(plan.CopyBytes)}) | " +
                $"补丁包释放: {plan.ExtractCount} 个 ({Hashing.FormatBytes(plan.ExtractBytes)}) | " +
                $"跳过可选步兵: {plan.SkipOptionalCount} 个 | 缺失: {plan.MissingCount} 个 ({Hashing.FormatBytes(plan.MissingBytes)}) | " +
                $"预计额外占用: {Hashing.FormatBytes(plan.EstimatedDiskBytesNeeded)}{fallbackNote}";

            PlanSummaryText.Text = summary;
            Log(summary);
            foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Log(hint);
            foreach (string missing in Synthesizer.DescribeMissing(plan.Items).Take(5))
                Log(missing);

            if (!execute)
            {
                if (plan.MissingCount > 0)
                    Log($"警告：仍有 {plan.MissingCount} 个必需文件缺失，请确认已选择正确的 .wtpack 补丁包。");
                else
                    Log("预演通过：所有必需文件均已就绪，可点击“开始合成”！");
                return;
            }

            if (plan.MissingCount > 0)
            {
                _operationResult = "缺少必需文件";
                MessageBox.Show($"仍有 {plan.MissingCount} 个必需文件（{Hashing.FormatBytes(plan.MissingBytes)}）无法在本地素材池或补丁包中找到，无法继续合成。", "缺少必需文件", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            Log($"开始执行{(onlyPaths != null ? "精准修复" : "无损合成/复写")} [{modeName}] -> {targetDir}");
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
                saveTemplateAssembly: Assembly.GetExecutingAssembly());
            Log($"完成！耗时 {res.ElapsedSeconds}s | 新建硬链接 {res.HardlinkedCount} | 保留现有链接 {res.PreservedHardlinkCount} | 复制 {res.CopiedCount} | 解压 {res.ExtractedCount} | 跳过可选 {res.SkippedOptionalCount}");

            string saveNote = FormatSaveInheritanceSummary(res.SaveResult);
            if (!string.IsNullOrEmpty(saveNote)) Log(saveNote.Trim());

            PrepareVerification(res.TargetDirectory, recipe);
            await ShowRecoveryCompletionAsync(res.TargetDirectory, res.RestorePointId,
                $"{(onlyPaths != null ? "精准修复" : "合成/复写")}完成！（耗时 {res.ElapsedSeconds} 秒）\n\n目标版本：{res.WopVersion}\n策略：{modeName}\n输出目录：{res.TargetDirectory}\n硬链接复用：{res.HardlinkedCount} 个\n补丁包释放：{res.ExtractedCount} 个{saveNote}",
                "成功");
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("操作已由用户取消。");
        }
        catch (WtPackPasswordException pex)
        {
            _operationResult = "失败";
            Log($"[密码错误] {pex.Message}");
            MessageBox.Show(pex.Message, "密码错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] {ex.Message}");
            MessageBox.Show(ex.Message, "执行失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== SUB-TAB 2.1: CREATE FULL ONLINE SYNTHESIS .WTPACK ====================

    private void OnPackAddWop(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择 WOP 离线版完整根目录（包含 client/）" };
        if (dlg.ShowDialog() == true && !_packWops.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(Path.Combine(dlg.FolderName, "client")))
            {
                MessageBox.Show("所选目录中未找到 client/ 子目录，请确认选择的是 WOP 根目录。", "目录无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _packWops.Add(dlg.FolderName);
            _packCachedSources = null;
            if (string.IsNullOrWhiteSpace(PackOutputPathBox.Text))
            {
                string modeSuffix = Classification.GetReuseModeFileSuffix(ReadReuseModeFromCombo(PackReuseModeCombo));
                PackOutputPathBox.Text = Path.Combine(AppContext.BaseDirectory, $"wop_pack_{modeSuffix}.wtpack");
            }
            Log($"已添加 WOP 源目录: {dlg.FolderName}");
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
            if (!_packOnlines.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                _packOnlines.Add(d);
                added++;
            }
        }
        Log($"自动探测完成，新增 {added} 个联机版参考目录（当前共 {_packOnlines.Count} 个）。");
    }

    private void OnPackAddOnline(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择参考联机版战雷目录" };
        if (dlg.ShowDialog() == true && !_packOnlines.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _packOnlines.Add(dlg.FolderName);
            Log($"已添加联机版参考目录: {dlg.FolderName}");
        }
    }

    private void OnPackRemoveOnline(object sender, RoutedEventArgs e)
    {
        if (PackOnlineListBox.SelectedItem is string s) _packOnlines.Remove(s);
    }

    private void OnPackBrowseExistingRecipe(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择已有配方以跳过 WOP 全量扫描（仅单 WOP 时生效）",
            Filter = "WtSynth 配方 (*.wtrecipe.json;*.wtrecipe.br)|*.wtrecipe.json;*.wtrecipe.br|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            PackExistingRecipeBox.Text = dlg.FileName;
    }

    private void OnPackBrowseOutput(object sender, RoutedEventArgs e)
    {
        string modeSuffix = Classification.GetReuseModeFileSuffix(ReadReuseModeFromCombo(PackReuseModeCombo));
        var dlg = new SaveFileDialog
        {
            Title = "保存 .wtpack 离线补丁包",
            FileName = $"wop_0.9.5_{modeSuffix}.wtpack",
            Filter = "WtSynth 离线包 (*.wtpack)|*.wtpack"
        };
        if (dlg.ShowDialog() == true)
            PackOutputPathBox.Text = dlg.FileName;
    }

    private async void OnPackScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenPackDiffDialogAsync();

    private async Task<bool> TryOpenPackDiffDialogAsync()
    {
        if (_packWops.Count == 0)
        {
            MessageBox.Show("请先至少添加一个源 WOP 完整目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        ReuseMode reuseMode = ReadReuseModeFromCombo(PackReuseModeCombo);
        bool includeInfantry = PackIncludeInfantryCheck.IsChecked == true;
        bool includePersonalSaves = PackIncludePersonalSavesCheck.IsChecked == true;
        bool ignoreCache = PackIgnoreCacheCheck.IsChecked == true;
        int maxParallel = ReadParallelism(PackParallelCombo);
        string existingRecipePath = PackExistingRecipeBox.Text.Trim();
        string customVer = PackCustomVersionBox.Text.Trim();
        string customDesc = PackCustomDescBox.Text.Trim();
        var wopDirs = _packWops.ToList();
        var onlineDirs = _packOnlines.ToList();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("扫描打包差异", sw);
        _reviewedPackDonors?.Dispose();
        _reviewedPackDonors = null;
        ReviewedPackDonors? reviewed = !ignoreCache && reuseMode != ReuseMode.AbsoluteCompatibilityStandalone && onlineDirs.Count > 0
            ? new ReviewedPackDonors(onlineDirs, reuseMode) : null;

        try
        {
            Log($"正在扫描在线合成包差异文件 ({wopDirs.Count} 个 WOP vs {onlineDirs.Count} 个联机版)...");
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
                ct: ct);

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
                Log($"[在线合成包 · 差异文件定制] {summary}");
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("差异文件扫描已取消。");
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] 差异文件扫描失败: {ex.Message}");
            MessageBox.Show($"扫描差异文件失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
        PackDiffSummaryText.Text = "未定制（默认保留并打包全部差异文件）";
        Log("已重置在线合成包的差异文件保留定制。");
    }

    private async void OnBuildPackClick(object sender, RoutedEventArgs e)
    {
        if (_packWops.Count == 0)
        {
            MessageBox.Show("请至少添加一个 WOP 离线版完整目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string outPath = PackOutputPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show("请指定输出 .wtpack 文件路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            if (!TryPromptPasswordIfPackEncrypted(existingRecipePath, "复用已有配方包", out existingRecipePwd))
                return;
        }

        long maxVolumeBytes;
        try
        {
            maxVolumeBytes = ReadSplitSizeFromControls(PackSplitCombo, PackSplitCustomMbBox, outPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "分卷参数无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var wopDirs = _packWops.ToList();
        var onlineDirs = _packOnlines.ToList();

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("制作在线合成包", sw);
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
                Log($"复用刚才差异扫描缓存的 WOP 配方（共 {wopSources.Count} 份）。");
            }
            else
            {
                wopSources = new List<(RecipeDocument Recipe, string GoldenDir)>();
                for (int i = 0; i < wopDirs.Count; i++)
                {
                    RecipeDocument recipe;
                    if (wopDirs.Count == 1 && !string.IsNullOrEmpty(existingRecipePath) && File.Exists(existingRecipePath))
                    {
                        Log($"正在加载已有配方: {existingRecipePath}");
                        recipe = await Task.Run(() => RecipeSerializer.LoadAny(existingRecipePath, existingRecipePwd), ct);
                    }
                    else
                    {
                        Log($"正在扫描 WOP 目录并计算全量 SHA-256: {wopDirs[i]}");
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
                    Log($"目标配方就绪: {recipe.WopVersion} (引擎 {recipe.EngineVersion}, {recipe.Files.Count} 文件, {Hashing.FormatBytes(recipe.TotalBytes)})");
                    wopSources.Add((recipe, wopDirs[i]));
                }
            }

            IReadOnlyList<DonorPool>? reusablePools = ignoreCache ? null : reviewedDonors?.TryReuse(onlineDirs, reuseMode);
            var onlinePools = new List<DonorPool>();
            if (reuseMode == ReuseMode.AbsoluteCompatibilityStandalone)
            {
                Log("绝对兼容性模式：跳过联机版比对扫描，将全部必需文件（含 3D 建模与高清贴图）独立打入 .wtpack，实现跨任意大版本 100% 兼容。");
            }
            else
            {
                string cacheDir = Path.Combine(Path.GetTempPath(), "wtsynth_pack_cache");
                if (reusablePools != null)
                {
                    onlinePools.AddRange(reusablePools);
                    Log($"复用刚才差异审阅的参考目录索引（{onlinePools.Count} 个）。");
                }
                else
                {
                    for (int i = 0; i < onlineDirs.Count; i++)
                    {
                        Log($"正在扫描参考联机版 #{i + 1}: {onlineDirs[i]}");
                        var pool = new DonorPool();
                        string? cachePath = ignoreCache ? null : Path.Combine(cacheDir, $"online_{i}.json");
                        await pool.AddDonorDirectoryAsync(onlineDirs[i], cacheFilePath: cachePath, maxParallelism: maxParallel, progress: progress, ct: ct);
                        onlinePools.Add(pool);
                    }
                }
            }

            string modeLabel = Classification.GetReuseModeDisplayName(reuseMode);
            string splitNote = maxVolumeBytes > 0 ? $", 分卷上限={Hashing.FormatBytes(maxVolumeBytes)}" : ", 单文件";
            string pwdNote = !string.IsNullOrEmpty(packPassword) ? ", 已启用密码保护(AES-256)" : ", 无密码";
            if (diffSelection != null)
                Log($"已应用高级差异定制: {diffSelection.FormatSummary(DiffScanContext.OnlinePackCreation)}");
            Log($"开始打包 .wtpack [{modeLabel}, 压缩={level}{splitNote}{pwdNote}, 含步兵={includeInfantry}] -> {outPath}");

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
                maxParallelism: maxParallel);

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
                    Log($"已导出配方与校验表: {Path.GetFileName(brPath)}, {Path.GetFileName(shaPath)}");
                }
            }

            string volSummary = res.VolumeCount > 1 ? $"共 {res.VolumeCount} 个分卷" : "单文件";
            string encSummary = res.IsEncrypted ? "已加密 (AES-256 密码保护)" : "无密码";
            string excludedNote = res.ExcludedByUserCount > 0 ? $"\n高级排除：{res.ExcludedByUserCount} 个差异文件 ({Hashing.FormatBytes(res.ExcludedByUserBytes)})" : "";
            Log($"打包完成！耗时 {res.ElapsedSeconds}s | 输出: {res.OutputPath} ({volSummary}, {encSummary}, 总计 {Hashing.FormatBytes(res.FinalPackageBytes)}, {res.PackedUniqueObjects} 对象)" +
                (res.ExcludedByUserCount > 0 ? $" | 已排除 {res.ExcludedByUserCount} 个差异文件" : ""));
            if (res.VolumeCount > 1)
            {
                foreach (string v in res.OutputVolumePaths)
                    Log($"  [分卷] {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
            }
            ClearPassword(SynthPackPasswordBox, SynthPackPasswordPlainBox);
            LoadPackIntoSynthTab(res.OutputPath, isExplicitVerify: false);

            MessageBox.Show(
                $"在线合成补丁包制作完成！（耗时 {res.ElapsedSeconds} 秒）\n\n目标版本：{wopSources[0].Recipe.WopVersion}\n策略：{modeLabel}\n密码保护：{encSummary}\n输出形式：{volSummary}\n最终体积：{Hashing.FormatBytes(res.FinalPackageBytes)}\n去重对象：{res.PackedUniqueObjects} 个{excludedNote}\n入口路径：{res.OutputPath}\n已自动载入“合成安装”标签页。",
                "打包成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("打包已由用户取消。");
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] {ex.Message}");
            MessageBox.Show($"制作补丁包失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== SUB-TAB 2.2: CREATE WOP UPGRADE / DOWNGRADE DELTA PACK ====================

    private async void OnDeltaExportManifestClick(object sender, RoutedEventArgs e)
    {
        string sourceDirectory = DeltaFromBox.Text.Trim();
        if (!Directory.Exists(sourceDirectory))
        {
            var folderDialog = new OpenFolderDialog { Title = "选择要扫描的标准版 WOP 目录" };
            if (folderDialog.ShowDialog(this) != true) return;
            sourceDirectory = folderDialog.FolderName;
        }

        var saveDialog = new SaveFileDialog
        {
            Title = "保存源版本对比清单",
            FileName = "wop_baseline.wtrecipe.br",
            DefaultExt = ".wtrecipe.br",
            Filter = "WtSynth 版本清单 (*.wtrecipe.br)|*.wtrecipe.br"
        };
        if (saveDialog.ShowDialog(this) != true) return;

        string outputPath = saveDialog.FileName;
        int maxParallelism = ReadParallelism(DeltaParallelCombo);
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("导出源版本清单", sw);
        try
        {
            var recipe = await Task.Run(() => RecipeSerializer.ExportComparisonManifestAsync(
                sourceDirectory, outputPath, maxParallelism: maxParallelism, progress: progress, ct: ct), ct);
            Log($"已导出 WOP {recipe.WopVersion} 的对比清单（{recipe.Files.Count:N0} 个文件）：{outputPath}");
            EndOperation(sw);
            MessageBox.Show(this, $"已导出 WOP {recipe.WopVersion} 的清单（{recipe.Files.Count:N0} 个文件）。\n\n" +
                $"将此文件发给新版所在电脑，在“升级 / 降级包”中将它选为源 WOP。\n{outputPath}",
                "源版本清单已导出", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"导出源版本清单失败：{ex.Message}");
            MessageBox.Show(this, $"导出源版本清单失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    private void OnDeltaBrowseFromDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择源 WOP 目录（旧版/起点）" };
        if (dlg.ShowDialog() == true) DeltaFromBox.Text = dlg.FolderName;
    }

    private void OnDeltaBrowseFromPack(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择源 WOP 版本清单、补丁包或分卷",
            Filter = "版本清单与包 (*.wtrecipe.br;*.wtrecipe.json;*.wtpack;*.wtpack.*;*.zip;*.zip.*)|*.wtrecipe.br;*.wtrecipe.json;*.wtpack;*.wtpack.*;*.zip;*.zip.*|" + WtPackOpenFilter
        };
        if (dlg.ShowDialog() == true) DeltaFromBox.Text = dlg.FileName;
    }

    private void OnDeltaBrowseToDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择目标 WOP 目录（新版/终点）" };
        if (dlg.ShowDialog() == true) DeltaToBox.Text = dlg.FolderName;
    }

    private void OnDeltaBrowseToPack(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "选择目标 WOP .wtpack 或分卷 (.wtpack.001)", Filter = WtPackOpenFilter };
        if (dlg.ShowDialog() == true) DeltaToBox.Text = dlg.FileName;
    }

    private void OnDeltaSwapClick(object sender, RoutedEventArgs e)
    {
        (DeltaFromBox.Text, DeltaToBox.Text) = (DeltaToBox.Text, DeltaFromBox.Text);
        Log("已交换源 WOP 与目标 WOP（可用于制作反向降级包）。");
    }

    private void OnDeltaBrowseOut(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "保存 WOP 升级/降级差分包 (.wtpack)",
            FileName = "wop_delta_patch.wtpack",
            Filter = "WtSynth 离线包 (*.wtpack)|*.wtpack"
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
            DeltaDiffSummaryText.Text = "源或目标已更改，需重新扫描差异。";
        }
    }

    private void OnDeltaBrowseFromRecipe(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择源 WOP 已有配方（跳过源目录全量扫描）",
            Filter = "WtSynth 配方 (*.wtrecipe.json;*.wtrecipe.br)|*.wtrecipe.json;*.wtrecipe.br|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) DeltaFromRecipeBox.Text = dlg.FileName;
    }

    private void OnDeltaBrowseToRecipe(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择目标 WOP 已有配方（跳过目标目录全量扫描）",
            Filter = "WtSynth 配方 (*.wtrecipe.json;*.wtrecipe.br)|*.wtrecipe.json;*.wtrecipe.br|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) DeltaToRecipeBox.Text = dlg.FileName;
    }

    private async void OnDeltaScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenDeltaDiffDialogAsync();

    private async Task<bool> TryOpenDeltaDiffDialogAsync()
    {
        string fromPath = DeltaFromBox.Text.Trim();
        string toPath = DeltaToBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(fromPath) || string.IsNullOrWhiteSpace(toPath))
        {
            MessageBox.Show("请选择源版本清单、目录或包，并指定目标 WOP 目录或包。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        bool includeInf = DeltaIncludeInfantryCheck.IsChecked == true;
        bool includePersonalSaves = DeltaIncludePersonalSavesCheck.IsChecked == true;
        bool keepDeleted = DeltaKeepDeletedCheck.IsChecked == true;
        string srcRec = DeltaFromRecipeBox.Text.Trim();
        string dstRec = DeltaToRecipeBox.Text.Trim();
        int maxParallel = ReadParallelism(DeltaParallelCombo);

        if (!TryPromptPasswordIfPackEncrypted(fromPath, "源 WOP 补丁包", out string? srcPwd))
            return false;
        if (!TryPromptPasswordIfPackEncrypted(toPath, "目标 WOP 补丁包", out string? dstPwd))
            return false;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("扫描版本差异", sw);

        try
        {
            Log($"正在扫描双版本 WOP 差异文件: {fromPath} → {toPath}");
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
                ct: ct);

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
                Log($"[升级/降级差分包 · 差异文件定制] {summary}");
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("双版本差异扫描已取消。");
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] 双版本差异扫描失败: {ex.Message}");
            MessageBox.Show($"扫描差异文件失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
        DeltaDiffSummaryText.Text = "未定制（默认打包全部新增/修改差异，并清理旧版废弃文件）";
        Log("已重置升级/降级包的差异文件保留定制。");
    }

    private async void OnBuildDeltaPackClick(object sender, RoutedEventArgs e)
    {
        string fromPath = DeltaFromBox.Text.Trim();
        string toPath = DeltaToBox.Text.Trim();
        string outPath = DeltaOutBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(fromPath) || string.IsNullOrWhiteSpace(toPath))
        {
            MessageBox.Show("请选择源版本清单、目录或包，并指定目标 WOP 目录或包。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show("请指定输出差分 .wtpack 路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            MessageBox.Show(ex.Message, "分卷参数无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string srcKey = $"{fromPath}|{srcRec}|{includePersonalSaves}";
        string dstKey = $"{toPath}|{dstRec}|{includePersonalSaves}";
        RecipeDocument? preSrc = _deltaCachedSrcKey == srcKey ? _deltaCachedSrcRecipe : null;
        RecipeDocument? preDst = _deltaCachedDstKey == dstKey ? _deltaCachedDstRecipe : null;

        string? srcPwd = null;
        if (preSrc == null && !TryPromptPasswordIfPackEncrypted(fromPath, "源 WOP 补丁包", out srcPwd))
            return;
        if (!TryPromptPasswordIfPackEncrypted(toPath, "目标 WOP 补丁包", out string? dstPwd))
            return;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("制作升降级包", sw);

        try
        {
            Log($"开始生成 WOP 升级/降级差分包...");
            Log($"  源 WOP  : {fromPath}");
            Log($"  目标 WOP: {toPath}");
            Log($"  密码保护: {(!string.IsNullOrEmpty(deltaPassword) ? "已启用 (AES-256)" : "无密码")}");
            if (maxVolumeBytes > 0)
                Log($"  分卷上限: {Hashing.FormatBytes(maxVolumeBytes)}");
            if (diffSelection != null)
                Log($"  差异定制: {diffSelection.FormatSummary(DiffScanContext.DeltaPackCreation)}");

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
                ct: ct);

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
                    Log($"已导出目标版校验表: {Path.GetFileName(brPath)}, {Path.GetFileName(shaPath)}");
                }
            }

            string volSummary = res.VolumeCount > 1 ? $"共 {res.VolumeCount} 个分卷" : "单文件";
            string encSummary = res.IsEncrypted ? "已加密 (AES-256 密码保护)" : "无密码";
            string customDiffNote = (res.ExcludedByUserCount > 0 || res.KeptDeletedCount > 0)
                ? $"\n高级差异定制：排除新增/修改 {res.ExcludedByUserCount} 个 | 保留废弃旧文件 {res.KeptDeletedCount} 个"
                : "";
            Log($"升级/降级包制作完成！({res.ElapsedSeconds}s)");
            Log($"  版本变迁: {res.SourceWopVersion} -> {res.TargetWopVersion}");
            Log($"  密码保护: {encSummary}");
            Log($"  未变复用: {res.UnchangedCount} 文件 ({Hashing.FormatBytes(res.UnchangedBytes)})");
            Log($"  新增/修改: +{res.AddedCount} / ~{res.ModifiedCount} 文件 | 需清理旧文件: -{res.DeletedCount}");
            if (res.ExcludedByUserCount > 0 || res.KeptDeletedCount > 0)
                Log($"  差异定制: 排除新增/修改 {res.ExcludedByUserCount} 个 | 保留旧文件(不删除) {res.KeptDeletedCount} 个");
            Log($"  最终包体: {Hashing.FormatBytes(res.FinalPackageBytes)} ({volSummary}, {res.PackedUniqueObjects} 个去重对象)");
            if (res.VolumeCount > 1)
            {
                foreach (string v in res.OutputVolumePaths)
                    Log($"  [分卷] {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
            }
            if (res.UnbackedTargetDiffCount > 0)
                Log($"  提示: 有 {res.UnbackedTargetDiffCount} 个差异资产未含在目标 .wtpack 中（来自联机版），更迭时请开启联机版兜底。");

            // Auto-fill both Tab 1 (Unified Synthesize/Upgrade) and Sub-tab 3 (clearing password fields so user must enter password to unlock)
            ClearPassword(SynthPackPasswordBox, SynthPackPasswordPlainBox);
            ClearPassword(MigratePatchPasswordBox, MigratePatchPasswordPlainBox);
            LoadPackIntoSynthTab(res.OutputPath, isExplicitVerify: false);
            LoadDeltaPackIntoMigrateTab(res.OutputPath, isExplicitVerify: false);

            MessageBox.Show(
                $"升级 / 降级差分包生成完成！（耗时 {res.ElapsedSeconds} 秒）\n\n版本变更：{res.SourceWopVersion} → {res.TargetWopVersion}\n密码保护：{encSummary}\n新增：{res.AddedCount} 文件 | 修改：{res.ModifiedCount} 文件 | 清理旧文件：{res.DeletedCount} 个{customDiffNote}\n输出形式：{volSummary}\n最终体积：{Hashing.FormatBytes(res.FinalPackageBytes)}\n输出路径：{res.OutputPath}",
                "差分包制作成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("差分打包已取消。");
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] {ex.Message}");
            MessageBox.Show($"生成升级/降级包失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndOperation(sw);
        }
    }

    // ==================== SUB-TAB 2.3: APPLY WOP UPGRADE / DOWNGRADE ====================

    private void OnMigrateBrowseWop(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择当前本地 WOP 根目录" };
        if (dlg.ShowDialog() == true) MigrateCurrentWopBox.Text = dlg.FolderName;
    }

    private void OnMigrateBrowsePatch(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "选择 WOP 升级/降级 .wtpack 或分卷 (.wtpack.001)", Filter = WtPackOpenFilter };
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
            string srcVer = reader.SourceWopVersion ?? "任意兼容版本";
            string dstVer = targetRecipe?.WopVersion ?? "未知目标版本";
            string lockTag = reader.IsEncrypted ? "🔒 " : "";
            string kind = reader.PackKind == PackKind.WopDeltaPatch ? "WOP 升级/降级差分包" : "WOP 完整合成包(同样可用于更迭)";
            string volInfo = reader.IsMultiVolume ? $" · {reader.VolumeCount} 分卷" : "";
            MigratePatchInfoText.Text =
                $"[{lockTag}{kind}{volInfo}] 版本变迁：{srcVer} → {dstVer} | 大小：{Hashing.FormatBytes(reader.PackageFileSize)} | " +
                $"含 {reader.ObjectCount} 个对象 | 需清理旧文件：{reader.DeletedPaths.Count} 个" +
                (!string.IsNullOrWhiteSpace(reader.Description) ? $"\n说明：{reader.Description}" : "");
            if (isExplicitVerify)
                Log($"[验证成功] 已解锁并载入升级/降级包：{Path.GetFileName(patchPath)} ({srcVer} -> {dstVer})");
        }
        catch (WtPackPasswordException pex)
        {
            if (!isExplicitVerify && pex.PasswordWasEmpty && pex.IsPackEncrypted)
            {
                MigratePatchInfoText.Text = $"🔒 检测到加密升级/降级包（{Path.GetFileName(patchPath)}），请在上方“升级 / 降级包密码”框中输入密码后点击“验证 / 载入”或直接执行（不输入默认为空密码将报错）。";
                Log($"[提示] 检测到加密升级/降级包 {Path.GetFileName(patchPath)}，请输入密码后使用。");
                if (MigrateShowPwdCheck?.IsChecked == true) MigratePatchPasswordPlainBox?.Focus();
                else MigratePatchPasswordBox?.Focus();
            }
            else
            {
                MigratePatchInfoText.Text = $"🔒 {pex.Message}";
                Log($"[密码错误] {pex.Message}");
                MessageBox.Show(pex.Message, "密码错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            MigratePatchInfoText.Text = $"读取补丁包失败：{ex.Message}";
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
        var dlg = new OpenFolderDialog { Title = "选择新版本 WOP 的输出目录" };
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
        var dlg = new OpenFolderDialog { Title = "选择旧版 WOP 根目录或 Save 存档目录" };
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
            MessageBox.Show("请先选择有效的当前 WOP 目录或外部存档源目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var accounts = SaveInheritanceManager.ListSaveAccounts(src);
        if (accounts.Count == 0)
        {
            MessageBox.Show($"在目录中未检测到任何 Save 账号文件夹：\n{src}", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveAccountSelectionWindow(src, accounts, _migrateSelectedSaveAccounts) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _migrateSelectedSaveAccounts = dlg.SelectedAccounts;
            MigrateSaveAccountsHint.Text = _migrateSelectedSaveAccounts == null
                ? $"已选全部 {accounts.Count} 个账号"
                : $"已选 {_migrateSelectedSaveAccounts.Count}/{accounts.Count} 个账号";
            Log($"[WOP 版本更迭 · 存档账号复选] {MigrateSaveAccountsHint.Text}");
        }
    }

    private async void OnMigrateScanDiffsClick(object sender, RoutedEventArgs e) => await TryOpenMigrateDiffDialogAsync();

    private async Task<bool> TryOpenMigrateDiffDialogAsync()
    {
        string currentWop = MigrateCurrentWopBox.Text.Trim();
        string patchPath = MigratePatchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(currentWop) || !Directory.Exists(currentWop))
        {
            MessageBox.Show("请先选择有效的当前本地 WOP 目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (string.IsNullOrWhiteSpace(patchPath) || !WtPackVolumeResolver.Exists(patchPath))
        {
            MessageBox.Show("请先选择有效的升级/降级 .wtpack 补丁包或分卷。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        string patchPwd = GetMigratePatchPassword();
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("扫描迁移差异", sw);

        try
        {
            Log($"正在扫描本地 WOP 差异文件: {currentWop} vs {Path.GetFileName(patchPath)}");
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
                ct: ct);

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
                Log($"[WOP 版本更迭 · 差异文件定制] {summary}");
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("差异文件扫描已取消。");
            return false;
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] 差异文件扫描失败: {ex.Message}");
            MessageBox.Show($"扫描差异文件失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
        MigrateDiffSummaryText.Text = "未定制（按升级包默认更新，清理废弃旧文件，保留本地多余文件）";
        Log("已重置 WOP 版本更迭页的差异文件保留定制。");
    }

    private async void OnMigratePlanClick(object sender, RoutedEventArgs e) => await RunMigrationAsync(execute: false);
    private async void OnMigrateApplyClick(object sender, RoutedEventArgs e) => await RunMigrationAsync(execute: true);

    private async Task RunMigrationAsync(bool execute)
    {
        string currentWop = MigrateCurrentWopBox.Text.Trim();
        string patchPath = MigratePatchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(currentWop) || !Directory.Exists(currentWop))
        {
            MessageBox.Show("请选择有效的当前本地 WOP 目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(patchPath) || !WtPackVolumeResolver.Exists(patchPath))
        {
            MessageBox.Show("请选择有效的升级/降级 .wtpack 补丁包或分卷。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            MessageBox.Show("请指定新版本输出目录，或切换为“原地直接更迭”。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var saveOptions = BuildMigrateSaveOptions();
        if (saveOptions.Mode == SaveInheritanceMode.InheritFromCustomDir
            && (string.IsNullOrWhiteSpace(saveOptions.CustomSourcePath) || !Directory.Exists(saveOptions.CustomSourcePath)))
        {
            MessageBox.Show("已选择“从指定旧版 WOP / Save 目录继承存档”，请先选择有效的外部存档源目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool useOnlineFallback = MigrateUseOnlineFallbackCheck.IsChecked == true;
        bool includeInf = MigrateIncludeInfantryCheck.IsChecked == true;
        bool forceCopy = MigrateForceCopyCheck?.IsChecked == true;
        bool overwriteCfg = MigrateOverwriteConfigCheck?.IsChecked == true;
        bool verifySha = MigrateVerifyShaCheck?.IsChecked != false;
        int maxParallel = ReadParallelism(MigrateParallelCombo);
        var diffSelection = BuildMigrateDiffSelection();
        var extraDonors = useOnlineFallback ? _donors.ToList() : new List<string>();

        string patchPwd = GetMigratePatchPassword();
        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(execute ? "版本迁移" : "预演迁移", sw);

        try
        {
            using var deltaPack = WtPackReader.Open(patchPath, patchPwd);
            var pool = new DonorPool();
            Log($"正在扫描当前 WOP 目录: {currentWop}");
            await pool.AddDonorDirectoryAsync(currentWop, label: "current_wop", maxParallelism: maxParallel, progress: progress, ct: ct);

            string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
            foreach (string d in extraDonors)
            {
                if (Path.GetFullPath(d).Equals(Path.GetFullPath(currentWop), StringComparison.OrdinalIgnoreCase)) continue;
                Log($"正在加载兜底素材目录: {d}");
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
                saveOptions: saveOptions), ct);

            string modeStr = plan.IsInPlace ? "原地更迭" : $"输出至新目录 {plan.TargetDirectory}";
            string advNote = (plan.KeptLocalOverrideCount > 0 || plan.SkippedAddedCount > 0 || plan.ExtraFilesToCarryOver.Count > 0 || plan.ExtraDeleteCount > 0)
                ? $" | 差异定制(留本地:{plan.KeptLocalOverrideCount}, 跳新增:{plan.SkippedAddedCount}, 携带额外:{plan.ExtraFilesToCarryOver.Count}, 清多余:{plan.ExtraDeleteCount})"
                : "";
            string summary =
                $"[{modeStr}] 目标版本: {plan.TargetWopVersion} | 保留未变: {plan.KeepInPlaceCount} | " +
                $"硬链接复用: {plan.ReuseHardlinkCount} ({Hashing.FormatBytes(plan.ReuseHardlinkBytes)}) | " +
                $"从补丁包写入: {plan.ExtractCount} ({Hashing.FormatBytes(plan.ExtractBytes)}) | " +
                $"清理旧文件: {plan.FilesToDelete.Count} | 跳过可选步兵: {plan.SkipOptionalCount} | " +
                $"缺失: {plan.MissingCount} ({Hashing.FormatBytes(plan.MissingBytes)}){advNote}";

            MigratePatchInfoText.Text = summary;
            Log(summary);
            foreach (string hint in plan.CopyDiagnostics?.FormatHints() ?? []) Log(hint);
            foreach (string missing in Synthesizer.DescribeMissing(plan.FileItems).Take(5))
                Log(missing);

            if (!execute)
            {
                if (plan.MissingCount > 0)
                    Log($"警告：仍缺 {plan.MissingCount} 个必需文件，请确认源 WOP 版本或勾选联机版兜底素材。");
                else
                    Log("预演通过：可以安全执行版本更迭！");
                return;
            }

            if (plan.MissingCount > 0)
            {
                _operationResult = "缺少必需文件";
                MessageBox.Show($"仍缺少 {plan.MissingCount} 个必需文件（{Hashing.FormatBytes(plan.MissingBytes)}），无法继续版本更迭。", "缺少文件", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (plan.IsInPlace)
            {
                string backupLine = saveOptions.BackupBeforeInPlaceUpgrade ? "\n（将在更迭前自动备份 Save 目录）" : "";
                var confirm = MessageBox.Show(
                    $"即将在原目录执行版本更迭：\n{plan.TargetDirectory}\n\n目标版本：{plan.TargetWopVersion}\n将写入 {plan.ExtractCount} 个更新文件，清理 {plan.FilesToDelete.Count} 个旧版本/选中废弃文件。\n（Save 存档与 Mod 目录受严格保护不会被删除）{backupLine}\n\n是否继续？",
                    "确认执行版本更迭", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    _operationResult = "已取消";
                    return;
                }
            }

            Log($"开始执行版本更迭 -> {plan.TargetDirectory}");
            InvalidateVerifyResultsForTarget(plan.TargetDirectory);
            var res = await WopDeltaEngine.ApplyMigrationAsync(
                plan,
                deltaPack,
                maxParallelism: maxParallel,
                verifyExtractedSha256: verifySha,
                saveTemplateAssembly: Assembly.GetExecutingAssembly(),
                progress: progress,
                ct: ct,
                createRestorePoint: MigrateRestorePointCheck.IsChecked == true);

            Log($"版本更迭完成！耗时 {res.ElapsedSeconds}s | 当前版本: {res.TargetWopVersion} | 写入 {res.ExtractedCount} | 硬链接 {res.HardlinkedCount} | 清理旧文件 {res.DeletedCount}" +
                (res.CarriedOverExtraCount > 0 ? $" | 携带保留文件 {res.CarriedOverExtraCount}" : ""));

            string saveSummary = FormatSaveInheritanceSummary(res.SaveResult);
            if (!string.IsNullOrEmpty(saveSummary))
                Log(saveSummary.Trim());

            PrepareVerification(res.TargetDirectory, deltaPack.GetEmbeddedRecipes().FirstOrDefault());

            await ShowRecoveryCompletionAsync(res.TargetDirectory, res.RestorePointId,
                $"WOP 版本更迭完成！（耗时 {res.ElapsedSeconds} 秒）\n\n目标目录：{res.TargetDirectory}\n当前版本：{res.TargetWopVersion}\n更新写入：{res.ExtractedCount} 个文件\n清理旧文件：{res.DeletedCount} 个" +
                (res.CarriedOverExtraCount > 0 ? $"\n携带保留的本地/旧文件：{res.CarriedOverExtraCount} 个" : "") +
                $"{saveSummary}\n（已自动同步目标版本 SHA 表到“完整性校验”页）",
                "更迭成功");
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("版本更迭已取消。");
        }
        catch (WtPackPasswordException pex)
        {
            _operationResult = "失败";
            Log($"[密码错误] {pex.Message}");
            MessageBox.Show(pex.Message, "密码错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] {ex.Message}");
            MessageBox.Show($"版本更迭失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
            Title = "选择要拆分、合并或转换的 .wtpack / 分卷 / .zip.001",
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
                WtPackBackingKind.SplitVolumes => $"多卷分卷包（共 {header.SourceDescriptor.VolumeCount} 卷）",
                WtPackBackingKind.ZipStoreEntry => $"ZIP 仅存储包（{header.SourceDescriptor.VolumeCount} 卷，内含 {header.SourceDescriptor.InnerZipEntryName}）",
                _ => "单文件 .wtpack"
            };

            if (header.IsEncrypted)
            {
                VolumeInfoText.Text = $"已识别：🔒 已加密 {kind} | 逻辑总大小：{Hashing.FormatBytes(header.PackageFileSize)}（支持直接无损拆分/合并，不改变原包密码）";
            }
            else
            {
                using var reader = WtPackReader.Open(dlg.FileName);
                string ver = reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "未知版本";
                VolumeInfoText.Text = $"已识别：{kind} | WOP 版本：{ver} | 逻辑总大小：{Hashing.FormatBytes(reader.PackageFileSize)} | 含 {reader.ObjectCount} 个对象";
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
                ? $"检测到 ZIP 压缩包（{Path.GetFileName(dlg.FileName)}）：可直接流式解出并拆分为 .wtpack.001/.002 或单文件 .wtpack（无需 4GB 临时文件）。"
                : $"源包信息提示：{ex.Message}";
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
            Title = isSplit ? "选择分卷输出基准路径（将自动生成 .001 / .002 ...）" : "保存合并后的单文件 .wtpack",
            FileName = isSplit ? "wop_split.wtpack" : "wop_merged.wtpack",
            Filter = "WtSynth 离线包 (*.wtpack)|*.wtpack"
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
            MessageBox.Show("请先选择有效的输入源包或分卷文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show("请指定输出基准路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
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
                    MessageBox.Show("拆分模式下请指定有效的分卷大小。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "分卷参数无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        bool autoLoad = VolumeAutoLoadSynthCheck.IsChecked == true;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation(isSplit ? "拆分分卷" : "合并分卷", sw);

        try
        {
            string opName = isSplit ? $"流式拆分（每卷上限 {Hashing.FormatBytes(maxVolumeBytes)}）" : "合并 / 提取为单文件 .wtpack";
            Log($"开始{opName}...");
            Log($"  输入: {inPath}");
            Log($"  输出: {outPath}");

            var res = await WtPackVolumeTools.ConvertOrSplitAsync(
                inPath,
                outPath,
                maxVolumeBytes: maxVolumeBytes,
                keepSingleVolumePlainName: !isSplit,
                progress: progress,
                ct: ct);

            Log($"分卷处理完成！耗时 {res.ElapsedSeconds}s | 总计 {Hashing.FormatBytes(res.TotalBytes)} | 生成 {res.OutputVolumeCount} 个文件：");
            foreach (string v in res.OutputVolumePaths)
                Log($"  - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");

            VolumeInfoText.Text = $"完成（{res.ElapsedSeconds}s）：已生成 {res.OutputVolumeCount} 个文件，总计 {Hashing.FormatBytes(res.TotalBytes)}，并已通过头尾完整性自检。入口：{res.PrimaryOutputPath}";

            if (autoLoad)
                LoadPackIntoSynthTab(res.PrimaryOutputPath);

            MessageBox.Show(
                $"{(isSplit ? "分卷拆分" : "合并 / 提取")}完成！（耗时 {res.ElapsedSeconds} 秒）\n\n输出文件数：{res.OutputVolumeCount} 个\n总计大小：{Hashing.FormatBytes(res.TotalBytes)}\n入口文件：{res.PrimaryOutputPath}\n（已自动通过 WtPack 完整性校验）",
                "处理成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            Log("分卷拆分/合并已由用户取消。");
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            Log($"[错误] {ex.Message}");
            MessageBox.Show($"分卷处理失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
            ResetVerifyResults("请先选择或导入一份 SHA-256 基准清单。");
            VerifyRecipeCombo.Focus();
            return;
        }
        string targetDir = VerifyTargetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            ResetVerifyResults("请选择有效的待校验游戏目录。");
            VerifyTargetBox.Focus();
            return;
        }

        ResetVerifyResults("正在校验文件…");
        VerifyMode mode = ModeFullRadio.IsChecked == true ? VerifyMode.FullSha256 : VerifyMode.Quick;
        bool strictUser = StrictUserCheck.IsChecked == true;

        var sw = Stopwatch.StartNew();
        var (ct, progress) = BeginOperation("完整性校验", sw);

        try
        {
            var report = await Verifier.VerifyDirectoryAsync(
                choice.Recipe, targetDir, mode: mode, strictUserInit: strictUser, progress: progress, ct: ct);
            _lastVerifyReport = report;

            _allVerifyRows = report.Items.Select(i => new VerifyRowView
            {
                StatusText = i.Status switch
                {
                    VerifyStatus.Pass => "通过 (PASS)",
                    VerifyStatus.UserDataSkipped => "用户数据 (放行)",
                    VerifyStatus.OptionalMissing => "可选步兵缺失",
                    VerifyStatus.Missing => "缺失 (MISSING)",
                    VerifyStatus.SizeMismatch => "大小不符",
                    VerifyStatus.HashMismatch => "哈希损坏",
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
            VerifySummaryText.Text =
                $"{(report.IsHealthy ? "校验通过" : $"发现 {report.ProblemCount} 个待修复文件")} · " +
                $"{report.WopVersion} · {(mode == VerifyMode.FullSha256 ? "完整 SHA-256" : "快速抽样")}（{report.ElapsedSeconds} 秒）\n" +
                $"通过 {report.PassCount} · 跳过用户数据 {report.UserDataSkippedCount} · 可选步兵缺失 {report.OptionalMissingCount}";

            VerifySummaryBorder.Background = new SolidColorBrush(report.IsHealthy
                ? Color.FromRgb(236, 253, 245)
                : Color.FromRgb(254, 242, 242));
            RepairBtn.IsEnabled = report.ProblemCount > 0;
        }
        catch (OperationCanceledException)
        {
            _operationResult = "已取消";
            ResetVerifyResults("校验已取消。");
        }
        catch (Exception ex)
        {
            _operationResult = "失败";
            ResetVerifyResults($"校验失败：{ex.Message}");
            Log(VerifySummaryText.Text);
        }
        finally
        {
            EndOperation(sw);
        }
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
            $"将使用“合成安装”页中配置的素材目录、.wtpack 补丁包与所选复用策略，仅针对这 {badPaths.Count} 个异常文件执行精准修复。是否继续？",
            "确认精准修复", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        string targetDirectory = _lastVerifyReport.TargetDirectory;
        MainTabs.SelectedItem = SynthTab;
        await RunPlanOrSynthesizeAsync(execute: true, onlyPaths: badPaths, overrideTarget: targetDirectory, overrideRecipe: choice.Recipe);
    }

    private void OnVerifyInputChanged(object sender, RoutedEventArgs e)
        => ResetVerifyResults(_lastVerifyReport != null
            ? "校验条件已更改，请重新校验。"
            : "选择基准清单和目录后开始校验。");

    private void InvalidateVerifyResultsForTarget(string targetDirectory)
    {
        if (_lastVerifyReport != null && StringComparer.OrdinalIgnoreCase.Equals(
                Path.TrimEndingDirectorySeparator(_lastVerifyReport.TargetDirectory),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory))))
            ResetVerifyResults("目录正在更新，请在写入完成后重新校验。");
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
            Log($"Save/{saveRes.AccountName} 已存在，跳过覆盖。");
            return $"\n存档提示：Save/{saveRes.AccountName} 已存在，已自动保留原存档。";
        }
        string label = saveMode == SaveTemplateMode.StarterEmpty ? "初始空存档" : "全解锁存档";
        Log($"已写入{label}到 Save/{saveRes.AccountName}（{saveRes.FilesWritten} 个文件）。");
        return $"\n已新建{label}：Save/{saveRes.AccountName}（账号/密码均为 {saveRes.AccountName}）";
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
            MessageBox.Show("请先选择或填写 WOP 游戏根目录（合成输出目录）。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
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
                MessageBox.Show("请先在“存档继承来源”中选择有效的旧版 WOP 目录或 Save 文件夹。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                var res = SaveInheritanceManager.ApplySaveInheritance(effSrc, targetDir, opts, Assembly.GetExecutingAssembly());
                string note = FormatSaveInheritanceSummary(res).Trim();
                Log($"[存档继承] {note}");
                MessageBox.Show($"存档继承处理完成！\n\n目标目录：{res.TargetWopDir}\n{note}", "存档继承完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"存档继承失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        var mode = GetSelectedSaveMode();
        if (mode == SaveTemplateMode.None)
        {
            MessageBox.Show("请先在左侧下拉框中选择“继承已有 WOP 存档”、“新建初始空存档”或“新建全解锁存档”。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string label = mode == SaveTemplateMode.StarterEmpty ? "初始空存档（什么都没有）" : "全解锁存档（全部解锁）";
        try
        {
            var res = SaveTemplateManager.InstallTemplate(targetDir, mode, overwriteExisting: false, resourceAssembly: Assembly.GetExecutingAssembly());
            if (res.SkippedBecauseExists)
            {
                var confirm = MessageBox.Show(
                    $"目录 {targetDir}\\Save\\{res.AccountName} 已存在！\n\n是否删除旧的 {res.AccountName} 存档并替换为【{label}】？",
                    "确认替换已有存档", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
                res = SaveTemplateManager.InstallTemplate(targetDir, mode, overwriteExisting: true, resourceAssembly: Assembly.GetExecutingAssembly());
            }

            Log($"已在 {res.TargetWopDir}\\Save\\{res.AccountName} 新建{label}（{res.FilesWritten} 个文件）。");
            MessageBox.Show(
                $"已成功新建{label}！\n\n位置：{res.TargetWopDir}\\Save\\{res.AccountName}\n游戏内登录账号：{res.AccountName}\n游戏内登录密码：{res.AccountName}",
                "存档创建成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"新建存档失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => RequestTaskCancellation();

    private void RequestTaskCancellation()
    {
        if (_cts is not { IsCancellationRequested: false } operation) return;
        CancelBtn.IsEnabled = false;
        ProgressLabel.Text = $"{_operationName} · 正在取消…";
        operation.Cancel();
    }

    private void OnToggleActivityLog(object sender, RoutedEventArgs e)
    {
        bool expand = ActivityLogBox.Visibility != Visibility.Visible;
        ActivityLogBox.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ActivityLogBtn.Content = expand ? "收起日志" : "任务日志";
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
            CopyGitHubBtn.Content = "已复制";
            await Task.Delay(1500);
            CopyGitHubBtn.Content = "复制链接";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"复制链接失败：{ex.Message}\n\n{ProjectGitHubUrl}", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            MessageBox.Show($"无法自动打开浏览器：{ex.Message}\n\n请手动访问：\n{url}", "打开链接失败", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private (CancellationToken Token, IProgress<ProgressUpdate> Progress) BeginOperation(string name, Stopwatch stopwatch)
    {
        var operation = new CancellationTokenSource();
        _cts = operation;
        _operationName = name;
        _operationResult = "已完成";
        MainTabs.IsEnabled = false;
        CancelBtn.Visibility = Visibility.Visible;
        CancelBtn.IsEnabled = true;
        MainProgressBar.Value = 0;
        MainProgressBar.IsIndeterminate = true;
        MainProgressBar.Visibility = Visibility.Visible;
        ProgressLabel.Text = $"{name} · 正在准备…";
        ElapsedLabel.Text = "";
        Log($"开始任务 · {name}");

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
                "scan_donor" => "扫描素材",
                "diff_scan" => "比较文件",
                "ingest" => "读取基准清单",
                "synthesize" => "写入目标",
                "pack_decode" => "解码并校验补丁",
                "delta_pack" or "pack" => "写入补丁包",
                "verify" => "校验文件",
                "backup_create" => "写入备份",
                "backup_verify" => "校验归档",
                "backup_restore" => "还原文件",
                _ => "处理中"
            };
            ProgressLabel.Text = $"{name} · {phase}{count}{percentText}";
            ElapsedLabel.Text = $"{stopwatch.Elapsed.TotalSeconds:F1} 秒";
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
        CancelBtn.Visibility = Visibility.Collapsed;
        CancelBtn.IsEnabled = false;
        MainProgressBar.IsIndeterminate = false;
        MainProgressBar.Visibility = Visibility.Collapsed;
        ProgressLabel.Text = $"{_operationName} · {_operationResult}";
        ElapsedLabel.Text = $"{stopwatch.Elapsed.TotalSeconds:F1} 秒";
        Log($"{ProgressLabel.Text}（{ElapsedLabel.Text}）");
    }

    private void Log(string message)
    {
        ActivityLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        if (ActivityLogBox.Visibility == Visibility.Visible) ActivityLogBox.ScrollToEnd();
    }
}
