using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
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
    private CancellationTokenSource? _cts;

    public MainWindow()
    {
        InitializeComponent();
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
            {
                LoadPackIntoSynthTab(packs[0]);
                Log($"已自动载入同目录补丁包: {Path.GetFileName(packs[0])}");
            }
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

        BuiltinCountBadge.Text = $"已加载 SHA 表: {_recipes.Count} 份";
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
        }
    }

    private void OnRemoveDonor(object sender, RoutedEventArgs e)
    {
        if (DonorListBox.SelectedItem is string s)
        {
            _donors.Remove(s);
            UpdateHardlinkHint();
        }
    }

    private const string WtPackOpenFilter =
        "WtSynth 离线包与分卷 (*.wtpack;*.wtpack.001;*.wtpack.part001;*.wtpack.part1;*.zip;*.zip.001)|*.wtpack;*.wtpack.001;*.wtpack.part001;*.wtpack.part1;*.zip;*.zip.001|" +
        "所有分卷文件 (*.wtpack.*;*.zip.*)|*.wtpack.*;*.zip.*|" +
        "所有文件 (*.*)|*.*";

    private void OnBrowsePack(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择离线合成包或分卷 (.wtpack / .wtpack.001 / .zip.001)",
            Filter = WtPackOpenFilter
        };
        if (dlg.ShowDialog() == true)
        {
            LoadPackIntoSynthTab(dlg.FileName);
        }
    }

    private void LoadPackIntoSynthTab(string fileName)
    {
        PackPathBox.Text = fileName;
        try
        {
            using var reader = WtPackReader.Open(fileName);
            bool isDelta = reader.PackKind == PackKind.WopDeltaPatch;
            string kindTag = isDelta ? "升降级差分包" : "在线合成包";
            string volTag = reader.IsMultiVolume ? $" · {reader.VolumeCount}分卷" : "";
            string modeLabel = isDelta
                ? $"升降级包{volTag} ({reader.SourceWopVersion ?? "?"} → {reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "?"})"
                : (reader.PackReuseMode == ReuseMode.BetterCompatibilityModelsOnly
                    ? $"{kindTag}{volTag} · 高兼容(仅复用建模)"
                    : $"{kindTag}{volTag} · 小体积(全复用)");
            PackModeBadge.Text = modeLabel;
            if (!isDelta)
                SynthReuseModeCombo.SelectedIndex = reader.PackReuseMode == ReuseMode.BetterCompatibilityModelsOnly ? 1 : 0;

            SynthBtn.Content = isDelta ? "开始升级/降级" : "开始合成/复写";
            if (isDelta)
            {
                string dstVer = reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "目标版本";
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(254, 252, 232));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(253, 224, 71));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(133, 77, 14));
                PlanSummaryText.Text =
                    $"已载入 WOP 升级/降级差分包{volTag}：{reader.SourceWopVersion ?? "原版本"} → {dstVer}（{reader.ObjectCount} 个更新对象，需清理 {reader.DeletedPaths.Count} 个旧文件）。" +
                    $"将“目标/当前 WOP”指向现有 WOP 根目录即可原地更迭（保留 Save/Mod），或指向新目录实现双版本共存！";
            }
            else
            {
                PlanSummaryBorder.Background = new SolidColorBrush(Color.FromRgb(239, 246, 255));
                PlanSummaryBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(191, 219, 254));
                PlanSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(30, 58, 138));
            }

            string volDetail = reader.IsMultiVolume ? $"共 {reader.VolumeCount} 卷, " : "";
            Log($"已加载补丁包: {Path.GetFileName(reader.PackagePath)} ({volDetail}总计 {Hashing.FormatBytes(reader.PackageFileSize)}, {reader.ObjectCount} 对象, {modeLabel})");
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
            BuiltinCountBadge.Text = $"已加载 SHA 表: {_recipes.Count} 份";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"读取 .wtpack 失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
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
        try
        {
            var r = RecipeSerializer.LoadAny(dlg.FileName);
            var choice = new RecipeChoice { Recipe = r, SourceTag = $"外部:{Path.GetFileName(dlg.FileName)}" };
            _recipes.Insert(0, choice);
            if (selectForSynth) SynthRecipeCombo.SelectedItem = choice;
            else VerifyRecipeCombo.SelectedItem = choice;
            BuiltinCountBadge.Text = $"已加载 SHA 表: {_recipes.Count} 份";
            Log($"已导入外部 SHA 表: {choice.DisplayName}");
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

    private void OnBrowseVerifyTarget(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择要校验的 WOP 离线版根目录" };
        if (dlg.ShowDialog() == true)
            VerifyTargetBox.Text = dlg.FolderName;
    }

    private void OnTargetDirChanged(object sender, TextChangedEventArgs e) => UpdateHardlinkHint();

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
            bool supportsHl = FileSystemHelper.SupportsHardLinks(targetFull);
            bool anySame = _donors.Any(d => DonorPool.SameVolume(Path.GetPathRoot(d), targetVol));

            if (!supportsHl)
            {
                string extra = fsFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase)
                    ? "（单文件上限 4GB，推荐使用分卷 .wtpack）"
                    : "";
                HardlinkHintText.Text = $"目标盘 ({targetVol} {fsFormat})：不支持硬链接，将自动复制复用{extra}";
                HardlinkHintText.Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9));
            }
            else if (anySame)
            {
                HardlinkHintText.Text = $"同盘符 ({targetVol} {fsFormat})：支持零空间硬链接";
                HardlinkHintText.Foreground = new SolidColorBrush(Color.FromRgb(15, 118, 110));
            }
            else
            {
                HardlinkHintText.Text = $"跨盘符 (目标 {targetVol} {fsFormat})：将复制复用（输出到 {Path.GetPathRoot(_donors[0])} 盘可零空间硬链接）";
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
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag == "Compat")
            return ReuseMode.BetterCompatibilityModelsOnly;
        return ReuseMode.SmallerSizeAllMatching;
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

    private async void OnPlanClick(object sender, RoutedEventArgs e) => await RunPlanOrSynthesizeAsync(execute: false);
    private async void OnSynthesizeClick(object sender, RoutedEventArgs e) => await RunPlanOrSynthesizeAsync(execute: true);

    private async Task RunPlanOrSynthesizeAsync(bool execute, ISet<string>? onlyPaths = null, string? overrideTarget = null, RecipeDocument? overrideRecipe = null)
    {
        var recipe = overrideRecipe ?? (SynthRecipeCombo.SelectedItem as RecipeChoice)?.Recipe;
        if (recipe == null)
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

        string packPath = PackPathBox.Text.Trim();
        ReuseMode reuseMode = ReadReuseModeFromCombo(SynthReuseModeCombo);
        bool includeInf = IncludeInfantryCheck.IsChecked == true;
        bool forceCopy = ForceCopyCheck.IsChecked == true;
        bool overwriteCfg = OverwriteConfigCheck.IsChecked == true;
        var donors = _donors.ToList();

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = CreateUiProgress(sw);

        try
        {
            using IObjectProvider provider = !string.IsNullOrEmpty(packPath) && WtPackVolumeResolver.Exists(packPath)
                ? WtPackReader.Open(packPath)
                : NullObjectProvider.Instance;

            // Seamless WOP Upgrade / Downgrade path right inside Tab 1!
            if (onlyPaths == null && provider is WtPackReader deltaReader && deltaReader.PackKind == PackKind.WopDeltaPatch)
            {
                var deltaPool = new DonorPool();
                string cacheFileDelta = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
                bool targetHasWop = Directory.Exists(Path.Combine(targetDir, "client"));
                if (targetHasWop)
                {
                    Log($"检测到目标目录已有 WOP，将按原地升级/降级更迭处理: {targetDir}");
                    await deltaPool.AddDonorDirectoryAsync(targetDir, label: "target_wop", progress: progress, ct: _cts.Token);
                }
                foreach (string d in donors)
                {
                    if (Path.GetFullPath(d).Equals(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
                    Log($"正在扫描辅助素材目录: {d}");
                    await deltaPool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFileDelta, progress: progress, ct: _cts.Token);
                }

                string baseWopDir = targetHasWop ? targetDir : (donors.FirstOrDefault() ?? targetDir);
                var mPlan = await Task.Run(() => WopDeltaEngine.BuildMigrationPlan(
                    deltaReader, deltaPool, baseWopDir, targetDir,
                    includeOptionalInfantry: includeInf,
                    forceCopy: forceCopy,
                    overwriteUserInit: overwriteCfg), _cts.Token);

                string mModeStr = mPlan.IsInPlace ? "原地升级/降级更迭" : $"新目录双版本共存 -> {mPlan.TargetDirectory}";
                string mSummary =
                    $"[{mModeStr}] 版本变迁: {mPlan.ExpectedSourceVersion ?? "当前版"} → {mPlan.TargetWopVersion} | " +
                    $"保留未变: {mPlan.KeepInPlaceCount} | 硬链接复用: {mPlan.ReuseHardlinkCount} ({Hashing.FormatBytes(mPlan.ReuseHardlinkBytes)}) | " +
                    $"补丁包写入: {mPlan.ExtractCount} ({Hashing.FormatBytes(mPlan.ExtractBytes)}) | " +
                    $"清理废弃旧文件: {mPlan.FilesToDelete.Count} | 跳过可选步兵: {mPlan.SkipOptionalCount} | " +
                    $"缺失: {mPlan.MissingCount} ({Hashing.FormatBytes(mPlan.MissingBytes)})";

                PlanSummaryText.Text = mSummary;
                Log(mSummary);

                if (!execute)
                {
                    if (mPlan.MissingCount > 0)
                        Log($"警告：仍缺 {mPlan.MissingCount} 个必需文件，请确认目标目录为对应旧版 WOP 或在素材列表中添加旧版 WOP / 联机版目录。");
                    else
                        Log("预演通过：可点击“开始升级/降级”安全执行版本更迭！");
                    return;
                }

                if (mPlan.MissingCount > 0)
                {
                    MessageBox.Show($"仍缺少 {mPlan.MissingCount} 个必需文件（{Hashing.FormatBytes(mPlan.MissingBytes)}），无法执行版本更迭。\n请确认“目标/当前 WOP”指向对应的旧版 WOP 目录，或在上方素材目录中加入旧版 WOP / 联机版战雷目录。", "缺少必需文件", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (mPlan.IsInPlace)
                {
                    var confirm = MessageBox.Show(
                        $"即将在当前 WOP 目录原地执行版本更迭：\n{mPlan.TargetDirectory}\n\n目标版本：{mPlan.TargetWopVersion}\n将写入 {mPlan.ExtractCount} 个更新文件，清理 {mPlan.FilesToDelete.Count} 个旧版本废弃文件。\n（Save 存档与 Mod 目录受严格保护，且不会污染正版硬链接）\n\n是否继续？",
                        "确认执行原地升级/降级", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (confirm != MessageBoxResult.Yes) return;
                }

                Log($"开始执行 WOP 版本更迭 [{mModeStr}] -> {mPlan.TargetDirectory}");
                var mRes = await WopDeltaEngine.ApplyMigrationAsync(mPlan, deltaReader, progress: progress, ct: _cts.Token);
                Log($"更迭完成！耗时 {mRes.ElapsedSeconds}s | 当前版本: {mRes.TargetWopVersion} | 保留未变 {mRes.KeptUnchangedCount} | 硬链接 {mRes.HardlinkedCount} | 写入 {mRes.ExtractedCount} | 清理旧文件 {mRes.DeletedCount}");

                string mSaveNote = ApplySelectedSaveTemplateIfNeeded(mRes.TargetDirectory);
                VerifyTargetBox.Text = mRes.TargetDirectory;
                MessageBox.Show(
                    $"WOP 版本更迭完成！（耗时 {mRes.ElapsedSeconds} 秒）\n\n模式：{mModeStr}\n当前版本：{mRes.TargetWopVersion}\n目标目录：{mRes.TargetDirectory}\n更新写入：{mRes.ExtractedCount} 个 | 清理旧文件：{mRes.DeletedCount} 个{mSaveNote}",
                    "升级/降级成功", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var donorPool = new DonorPool();
            string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
            foreach (string d in donors)
            {
                Log($"正在扫描素材目录: {d}");
                await donorPool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFile, progress: progress, ct: _cts.Token);
            }

            var plan = await Task.Run(() => Synthesizer.BuildPlan(
                recipe, donorPool, provider, targetDir,
                reuseMode: reuseMode,
                includeOptionalInfantry: includeInf,
                forceCopy: forceCopy,
                overwriteExistingUserInit: overwriteCfg,
                onlyPaths: onlyPaths), _cts.Token);

            string modeName = reuseMode == ReuseMode.BetterCompatibilityModelsOnly ? "更好兼容性(仅复用建模)" : "更小体积(全复用)";
            string fallbackNote = plan.CompatFallbackToDonorCount > 0
                ? $" | 注：{plan.CompatFallbackToDonorCount} 个非建模文件因补丁包未收录已回退复用在线版"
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

            if (!execute)
            {
                if (plan.MissingCount > 0)
                    Log($"警告：仍有 {plan.MissingCount} 个必需文件缺失，请确认已选择正确的 .wtpack 补丁包。");
                else
                    Log("预演通过：所有必需文件均已就绪，可点击“开始合成/复写”！");
                return;
            }

            if (plan.MissingCount > 0)
            {
                MessageBox.Show($"仍有 {plan.MissingCount} 个必需文件（{Hashing.FormatBytes(plan.MissingBytes)}）无法在本地素材池或补丁包中找到，无法继续合成。", "缺少必需文件", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            Log($"开始执行{(onlyPaths != null ? "精准修复" : "无损合成/复写")} [{modeName}] -> {targetDir}");
            var res = await Synthesizer.ExecuteAsync(plan, provider, progress: progress, ct: _cts.Token);
            Log($"完成！耗时 {res.ElapsedSeconds}s | 硬链接 {res.HardlinkedCount} | 复制 {res.CopiedCount} | 解压 {res.ExtractedCount} | 跳过可选 {res.SkippedOptionalCount}");

            string saveNote = onlyPaths == null ? ApplySelectedSaveTemplateIfNeeded(res.TargetDirectory) : "";

            VerifyTargetBox.Text = targetDir;
            MessageBox.Show(
                $"{(onlyPaths != null ? "精准修复" : "合成/复写")}完成！（耗时 {res.ElapsedSeconds} 秒）\n\n目标版本：{res.WopVersion}\n策略：{modeName}\n输出目录：{res.TargetDirectory}\n硬链接复用：{res.HardlinkedCount} 个\n补丁包释放：{res.ExtractedCount} 个{saveNote}",
                "成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            Log("操作已由用户取消。");
        }
        catch (Exception ex)
        {
            Log($"[错误] {ex.Message}");
            MessageBox.Show(ex.Message, "执行失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            sw.Stop();
            SetBusy(false);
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
            if (string.IsNullOrWhiteSpace(PackOutputPathBox.Text))
            {
                string modeSuffix = ReadReuseModeFromCombo(PackReuseModeCombo) == ReuseMode.BetterCompatibilityModelsOnly ? "compat" : "smaller";
                PackOutputPathBox.Text = Path.Combine(AppContext.BaseDirectory, $"wop_pack_{modeSuffix}.wtpack");
            }
            PackLog($"已添加 WOP 源目录: {dlg.FolderName}");
        }
    }

    private void OnPackRemoveWop(object sender, RoutedEventArgs e)
    {
        if (PackWopListBox.SelectedItem is string s) _packWops.Remove(s);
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
        PackLog($"自动探测完成，新增 {added} 个联机版参考目录（当前共 {_packOnlines.Count} 个）。");
    }

    private void OnPackAddOnline(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择参考联机版战雷目录" };
        if (dlg.ShowDialog() == true && !_packOnlines.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _packOnlines.Add(dlg.FolderName);
            PackLog($"已添加联机版参考目录: {dlg.FolderName}");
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
        string modeSuffix = ReadReuseModeFromCombo(PackReuseModeCombo) == ReuseMode.BetterCompatibilityModelsOnly ? "compat" : "smaller";
        var dlg = new SaveFileDialog
        {
            Title = "保存 .wtpack 离线补丁包",
            FileName = $"wop_0.9.5_{modeSuffix}.wtpack",
            Filter = "WtSynth 离线包 (*.wtpack)|*.wtpack"
        };
        if (dlg.ShowDialog() == true)
            PackOutputPathBox.Text = dlg.FileName;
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

        ReuseMode reuseMode = ReadReuseModeFromCombo(PackReuseModeCombo);
        CompressionLevel level = ReadCompressionLevel(PackLevelCombo);
        bool includeInfantry = PackIncludeInfantryCheck.IsChecked == true;
        bool exportRecipe = PackExportRecipeCheck.IsChecked == true;
        string existingRecipePath = PackExistingRecipeBox.Text.Trim();
        string customVer = PackCustomVersionBox.Text.Trim();
        string customDesc = PackCustomDescBox.Text.Trim();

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

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = CreateUiProgress(sw);

        try
        {
            var wopSources = new List<(RecipeDocument Recipe, string GoldenDir)>();
            for (int i = 0; i < wopDirs.Count; i++)
            {
                RecipeDocument recipe;
                if (wopDirs.Count == 1 && !string.IsNullOrEmpty(existingRecipePath) && File.Exists(existingRecipePath))
                {
                    PackLog($"正在加载已有配方: {existingRecipePath}");
                    recipe = await Task.Run(() => RecipeSerializer.LoadAny(existingRecipePath), _cts.Token);
                }
                else
                {
                    PackLog($"正在扫描 WOP 目录并计算全量 SHA-256: {wopDirs[i]}");
                    recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(wopDirs[i], progress: progress, ct: _cts.Token);
                }

                if (!string.IsNullOrWhiteSpace(customVer) || !string.IsNullOrWhiteSpace(customDesc))
                {
                    recipe = WopDeltaEngine.ApplyCustomVersionMetadata(recipe, customVer, customDesc);
                }
                PackLog($"目标配方就绪: {recipe.WopVersion} (引擎 {recipe.EngineVersion}, {recipe.Files.Count} 文件, {Hashing.FormatBytes(recipe.TotalBytes)})");

                if (exportRecipe)
                {
                    string outDir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
                    Directory.CreateDirectory(outDir);
                    string brPath = Path.Combine(outDir, $"{recipe.RecipeId}.wtrecipe.br");
                    string shaPath = Path.Combine(outDir, $"{recipe.RecipeId}.sha256");
                    RecipeSerializer.SaveCompressed(recipe, brPath);
                    RecipeSerializer.ExportSha256SumFile(recipe, shaPath);
                    PackLog($"已导出配方与校验表: {Path.GetFileName(brPath)}, {Path.GetFileName(shaPath)}");
                }

                wopSources.Add((recipe, wopDirs[i]));
            }

            var onlinePools = new List<DonorPool>();
            string cacheDir = Path.Combine(Path.GetTempPath(), "wtsynth_pack_cache");
            for (int i = 0; i < onlineDirs.Count; i++)
            {
                PackLog($"正在扫描参考联机版 #{i + 1}: {onlineDirs[i]}");
                var pool = new DonorPool();
                await pool.AddDonorDirectoryAsync(onlineDirs[i], cacheFilePath: Path.Combine(cacheDir, $"online_{i}.json"), progress: progress, ct: _cts.Token);
                onlinePools.Add(pool);
            }

            string modeLabel = reuseMode == ReuseMode.BetterCompatibilityModelsOnly ? "更好兼容性(仅跳过完全一致建模)" : "更小体积(跳过全部一致文件)";
            string splitNote = maxVolumeBytes > 0 ? $", 分卷上限={Hashing.FormatBytes(maxVolumeBytes)}" : ", 单文件";
            PackLog($"开始打包 .wtpack [{modeLabel}, 压缩={level}{splitNote}, 含步兵={includeInfantry}] -> {outPath}");

            var res = await Packager.BuildPackageAsync(
                wopSources,
                onlinePools,
                outPath,
                reuseMode: reuseMode,
                includeOptionalInfantry: includeInfantry,
                compressionLevel: level,
                description: string.IsNullOrWhiteSpace(customDesc) ? null : customDesc,
                maxVolumeBytes: maxVolumeBytes,
                progress: progress,
                ct: _cts.Token);

            string volSummary = res.VolumeCount > 1 ? $"共 {res.VolumeCount} 个分卷" : "单文件";
            PackLog($"打包完成！耗时 {res.ElapsedSeconds}s | 输出: {res.OutputPath} ({volSummary}, 总计 {Hashing.FormatBytes(res.FinalPackageBytes)}, {res.PackedUniqueObjects} 对象)");
            if (res.VolumeCount > 1)
            {
                foreach (string v in res.OutputVolumePaths)
                    PackLog($"  [分卷] {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
            }
            LoadPackIntoSynthTab(res.OutputPath);

            MessageBox.Show(
                $"在线合成补丁包制作完成！（耗时 {res.ElapsedSeconds} 秒）\n\n目标版本：{wopSources[0].Recipe.WopVersion}\n策略：{modeLabel}\n输出形式：{volSummary}\n最终体积：{Hashing.FormatBytes(res.FinalPackageBytes)}\n去重对象：{res.PackedUniqueObjects} 个\n入口路径：{res.OutputPath}\n已自动载入“一键合成/复写”标签页。",
                "打包成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            PackLog("打包已由用户取消。");
        }
        catch (Exception ex)
        {
            PackLog($"[错误] {ex.Message}");
            MessageBox.Show($"制作补丁包失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            sw.Stop();
            SetBusy(false);
        }
    }

    // ==================== SUB-TAB 2.2: CREATE WOP UPGRADE / DOWNGRADE DELTA PACK ====================

    private void OnDeltaBrowseFromDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择源 WOP 目录（旧版/起点）" };
        if (dlg.ShowDialog() == true) DeltaFromBox.Text = dlg.FolderName;
    }

    private void OnDeltaBrowseFromPack(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "选择源 WOP .wtpack 或分卷 (.wtpack.001)", Filter = WtPackOpenFilter };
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
        PackLog("已交换源 WOP 与目标 WOP（可用于制作反向降级包）。");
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

    private async void OnBuildDeltaPackClick(object sender, RoutedEventArgs e)
    {
        string fromPath = DeltaFromBox.Text.Trim();
        string toPath = DeltaToBox.Text.Trim();
        string outPath = DeltaOutBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(fromPath) || string.IsNullOrWhiteSpace(toPath))
        {
            MessageBox.Show("请先指定源 WOP 与目标 WOP（目录或 .wtpack 文件均可）。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(outPath))
        {
            MessageBox.Show("请指定输出差分 .wtpack 路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string customVer = DeltaCustomVersionBox.Text.Trim();
        string desc = DeltaDescBox.Text.Trim();
        bool includeInf = DeltaIncludeInfantryCheck.IsChecked == true;
        bool exportRecipe = DeltaExportRecipeCheck.IsChecked == true;
        CompressionLevel level = ReadCompressionLevel(DeltaLevelCombo);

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

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = CreateUiProgress(sw);

        try
        {
            PackLog($"开始生成 WOP 升级/降级差分包...");
            PackLog($"  源 WOP  : {fromPath}");
            PackLog($"  目标 WOP: {toPath}");
            if (maxVolumeBytes > 0)
                PackLog($"  分卷上限: {Hashing.FormatBytes(maxVolumeBytes)}");

            var res = await WopDeltaEngine.BuildDeltaPackageAsync(
                fromPath,
                toPath,
                outPath,
                customTargetVersionText: string.IsNullOrWhiteSpace(customVer) ? null : customVer,
                customDescription: string.IsNullOrWhiteSpace(desc) ? null : desc,
                includeOptionalInfantry: includeInf,
                compressionLevel: level,
                maxVolumeBytes: maxVolumeBytes,
                progress: progress,
                ct: _cts.Token);

            if (exportRecipe)
            {
                using var reader = WtPackReader.Open(res.OutputPath);
                var targetRecipe = reader.GetEmbeddedRecipes().FirstOrDefault();
                if (targetRecipe != null)
                {
                    string outDir = Path.GetDirectoryName(Path.GetFullPath(res.OutputPath))!;
                    string brPath = Path.Combine(outDir, $"{targetRecipe.RecipeId}.wtrecipe.br");
                    string shaPath = Path.Combine(outDir, $"{targetRecipe.RecipeId}.sha256");
                    RecipeSerializer.SaveCompressed(targetRecipe, brPath);
                    RecipeSerializer.ExportSha256SumFile(targetRecipe, shaPath);
                    PackLog($"已导出目标版校验表: {Path.GetFileName(brPath)}, {Path.GetFileName(shaPath)}");
                }
            }

            string volSummary = res.VolumeCount > 1 ? $"共 {res.VolumeCount} 个分卷" : "单文件";
            PackLog($"升级/降级包制作完成！({res.ElapsedSeconds}s)");
            PackLog($"  版本变迁: {res.SourceWopVersion} -> {res.TargetWopVersion}");
            PackLog($"  未变复用: {res.UnchangedCount} 文件 ({Hashing.FormatBytes(res.UnchangedBytes)})");
            PackLog($"  新增/修改: +{res.AddedCount} / ~{res.ModifiedCount} 文件 | 需清理旧文件: -{res.DeletedCount}");
            PackLog($"  最终包体: {Hashing.FormatBytes(res.FinalPackageBytes)} ({volSummary}, {res.PackedUniqueObjects} 个去重对象)");
            if (res.VolumeCount > 1)
            {
                foreach (string v in res.OutputVolumePaths)
                    PackLog($"  [分卷] {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");
            }
            if (res.UnbackedTargetDiffCount > 0)
                PackLog($"  提示: 有 {res.UnbackedTargetDiffCount} 个差异资产未含在目标 .wtpack 中（来自联机版），更迭时请开启联机版兜底。");

            // Auto-fill both Tab 1 (Unified Synthesize/Upgrade) and Sub-tab 3
            LoadPackIntoSynthTab(res.OutputPath);
            LoadDeltaPackIntoMigrateTab(res.OutputPath);

            MessageBox.Show(
                $"升级 / 降级差分包生成完成！（耗时 {res.ElapsedSeconds} 秒）\n\n版本变更：{res.SourceWopVersion} → {res.TargetWopVersion}\n新增：{res.AddedCount} 文件 | 修改：{res.ModifiedCount} 文件 | 清理旧文件：{res.DeletedCount} 个\n输出形式：{volSummary}\n最终体积：{Hashing.FormatBytes(res.FinalPackageBytes)}\n输出路径：{res.OutputPath}",
                "差分包制作成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            PackLog("差分打包已取消。");
        }
        catch (Exception ex)
        {
            PackLog($"[错误] {ex.Message}");
            MessageBox.Show($"生成升级/降级包失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            sw.Stop();
            SetBusy(false);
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
        if (dlg.ShowDialog() == true) LoadDeltaPackIntoMigrateTab(dlg.FileName);
    }

    private void LoadDeltaPackIntoMigrateTab(string patchPath)
    {
        MigratePatchBox.Text = patchPath;
        try
        {
            using var reader = WtPackReader.Open(patchPath);
            var targetRecipe = reader.GetEmbeddedRecipes().FirstOrDefault();
            string srcVer = reader.SourceWopVersion ?? "任意兼容版本";
            string dstVer = targetRecipe?.WopVersion ?? "未知目标版本";
            string kind = reader.PackKind == PackKind.WopDeltaPatch ? "WOP 升级/降级差分包" : "WOP 完整合成包(同样可用于更迭)";
            string volInfo = reader.IsMultiVolume ? $" · {reader.VolumeCount} 分卷" : "";
            MigratePatchInfoText.Text =
                $"[{kind}{volInfo}] 版本变迁：{srcVer} → {dstVer} | 大小：{Hashing.FormatBytes(reader.PackageFileSize)} | " +
                $"含 {reader.ObjectCount} 个对象 | 需清理旧文件：{reader.DeletedPaths.Count} 个" +
                (!string.IsNullOrWhiteSpace(reader.Description) ? $"\n说明：{reader.Description}" : "");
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

        bool inPlace = MigrateInPlaceRadio.IsChecked == true;
        string targetDir = inPlace ? currentWop : MigrateNewTargetBox.Text.Trim();
        if (!inPlace && string.IsNullOrWhiteSpace(targetDir))
        {
            MessageBox.Show("请指定新版本输出目录，或切换为“原地直接更迭”。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool useOnlineFallback = MigrateUseOnlineFallbackCheck.IsChecked == true;
        bool includeInf = MigrateIncludeInfantryCheck.IsChecked == true;
        var extraDonors = useOnlineFallback ? _donors.ToList() : new List<string>();

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = CreateUiProgress(sw);

        try
        {
            using var deltaPack = WtPackReader.Open(patchPath);
            var pool = new DonorPool();
            PackLog($"正在扫描当前 WOP 目录: {currentWop}");
            await pool.AddDonorDirectoryAsync(currentWop, label: "current_wop", progress: progress, ct: _cts.Token);

            string cacheFile = Path.Combine(Path.GetTempPath(), "wtsynth_donor_cache.json");
            foreach (string d in extraDonors)
            {
                if (Path.GetFullPath(d).Equals(Path.GetFullPath(currentWop), StringComparison.OrdinalIgnoreCase)) continue;
                PackLog($"正在加载兜底素材目录: {d}");
                await pool.AddDonorDirectoryAsync(d, cacheFilePath: cacheFile, progress: progress, ct: _cts.Token);
            }

            var plan = await Task.Run(() => WopDeltaEngine.BuildMigrationPlan(
                deltaPack, pool, currentWop, targetDir,
                includeOptionalInfantry: includeInf), _cts.Token);

            string modeStr = plan.IsInPlace ? "原地更迭" : $"输出至新目录 {plan.TargetDirectory}";
            string summary =
                $"[{modeStr}] 目标版本: {plan.TargetWopVersion} | 保留未变: {plan.KeepInPlaceCount} | " +
                $"硬链接复用: {plan.ReuseHardlinkCount} ({Hashing.FormatBytes(plan.ReuseHardlinkBytes)}) | " +
                $"从补丁包写入: {plan.ExtractCount} ({Hashing.FormatBytes(plan.ExtractBytes)}) | " +
                $"清理旧文件: {plan.FilesToDelete.Count} | 跳过可选步兵: {plan.SkipOptionalCount} | " +
                $"缺失: {plan.MissingCount} ({Hashing.FormatBytes(plan.MissingBytes)})";

            MigratePatchInfoText.Text = summary;
            PackLog(summary);

            if (!execute)
            {
                if (plan.MissingCount > 0)
                    PackLog($"警告：仍缺 {plan.MissingCount} 个必需文件，请确认源 WOP 版本或勾选联机版兜底素材。");
                else
                    PackLog("预演通过：可以安全执行版本更迭！");
                return;
            }

            if (plan.MissingCount > 0)
            {
                MessageBox.Show($"仍缺少 {plan.MissingCount} 个必需文件（{Hashing.FormatBytes(plan.MissingBytes)}），无法继续版本更迭。", "缺少文件", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (plan.IsInPlace)
            {
                var confirm = MessageBox.Show(
                    $"即将在原目录执行版本更迭：\n{plan.TargetDirectory}\n\n目标版本：{plan.TargetWopVersion}\n将写入 {plan.ExtractCount} 个更新文件，清理 {plan.FilesToDelete.Count} 个旧版本废弃文件。\n（Save 存档与 Mod 目录受严格保护不会被删除）\n\n是否继续？",
                    "确认执行版本更迭", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;
            }

            PackLog($"开始执行版本更迭 -> {plan.TargetDirectory}");
            var res = await WopDeltaEngine.ApplyMigrationAsync(plan, deltaPack, progress: progress, ct: _cts.Token);
            PackLog($"版本更迭完成！耗时 {res.ElapsedSeconds}s | 当前版本: {res.TargetWopVersion} | 写入 {res.ExtractedCount} | 硬链接 {res.HardlinkedCount} | 清理旧文件 {res.DeletedCount}");

            // Register target recipe in Verify tab automatically
            var targetRecipe = deltaPack.GetEmbeddedRecipes().FirstOrDefault();
            if (targetRecipe != null)
            {
                var choice = new RecipeChoice { Recipe = targetRecipe, SourceTag = "更迭目标" };
                _recipes.Insert(0, choice);
                VerifyRecipeCombo.SelectedItem = choice;
                VerifyTargetBox.Text = res.TargetDirectory;
                BuiltinCountBadge.Text = $"已加载 SHA 表: {_recipes.Count} 份";
            }

            MessageBox.Show(
                $"WOP 版本更迭完成！（耗时 {res.ElapsedSeconds} 秒）\n\n目标目录：{res.TargetDirectory}\n当前版本：{res.TargetWopVersion}\n更新写入：{res.ExtractedCount} 个文件\n清理旧文件：{res.DeletedCount} 个\n（已自动同步目标版本 SHA 表到“完整性校验”页）",
                "更迭成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            PackLog("版本更迭已取消。");
        }
        catch (Exception ex)
        {
            PackLog($"[错误] {ex.Message}");
            MessageBox.Show($"版本更迭失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            sw.Stop();
            SetBusy(false);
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
            using var reader = WtPackReader.Open(dlg.FileName);
            string ver = reader.GetEmbeddedRecipes().FirstOrDefault()?.WopVersion ?? "未知版本";
            string kind = reader.BackingKind switch
            {
                WtPackBackingKind.SplitVolumes => $"多卷分卷包（共 {reader.VolumeCount} 卷）",
                WtPackBackingKind.ZipStoreEntry => $"ZIP 仅存储包（{reader.VolumeCount} 卷，内含 {reader.SourceDescriptor.InnerZipEntryName}）",
                _ => "单文件 .wtpack"
            };
            VolumeInfoText.Text = $"已识别：{kind} | WOP 版本：{ver} | 逻辑总大小：{Hashing.FormatBytes(reader.PackageFileSize)} | 含 {reader.ObjectCount} 个对象";

            // Suggest sensible default mode & output filename
            if (reader.IsMultiVolume && reader.BackingKind == WtPackBackingKind.SplitVolumes)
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

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = CreateUiProgress(sw);

        try
        {
            string opName = isSplit ? $"流式拆分（每卷上限 {Hashing.FormatBytes(maxVolumeBytes)}）" : "合并 / 提取为单文件 .wtpack";
            PackLog($"开始{opName}...");
            PackLog($"  输入: {inPath}");
            PackLog($"  输出: {outPath}");

            var res = await WtPackVolumeTools.ConvertOrSplitAsync(
                inPath,
                outPath,
                maxVolumeBytes: maxVolumeBytes,
                keepSingleVolumePlainName: !isSplit,
                progress: progress,
                ct: _cts.Token);

            PackLog($"分卷处理完成！耗时 {res.ElapsedSeconds}s | 总计 {Hashing.FormatBytes(res.TotalBytes)} | 生成 {res.OutputVolumeCount} 个文件：");
            foreach (string v in res.OutputVolumePaths)
                PackLog($"  - {Path.GetFileName(v)} ({Hashing.FormatBytes(new FileInfo(v).Length)})");

            VolumeInfoText.Text = $"完成（{res.ElapsedSeconds}s）：已生成 {res.OutputVolumeCount} 个文件，总计 {Hashing.FormatBytes(res.TotalBytes)}，并已通过头尾完整性自检。入口：{res.PrimaryOutputPath}";

            if (autoLoad)
                LoadPackIntoSynthTab(res.PrimaryOutputPath);

            MessageBox.Show(
                $"{(isSplit ? "分卷拆分" : "合并 / 提取")}完成！（耗时 {res.ElapsedSeconds} 秒）\n\n输出文件数：{res.OutputVolumeCount} 个\n总计大小：{Hashing.FormatBytes(res.TotalBytes)}\n入口文件：{res.PrimaryOutputPath}\n（已自动通过 WtPack 完整性校验）",
                "处理成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            PackLog("分卷拆分/合并已由用户取消。");
        }
        catch (Exception ex)
        {
            PackLog($"[错误] {ex.Message}");
            MessageBox.Show($"分卷处理失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            sw.Stop();
            SetBusy(false);
        }
    }

    // ==================== TAB 3: VERIFY & REPAIR ====================

    private async void OnVerifyClick(object sender, RoutedEventArgs e)
    {
        if (VerifyRecipeCombo.SelectedItem is not RecipeChoice choice)
        {
            MessageBox.Show("请先选择或导入一份 SHA-256 基准表。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string targetDir = VerifyTargetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            MessageBox.Show("请选择有效的待校验游戏目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        VerifyMode mode = ModeFullRadio.IsChecked == true ? VerifyMode.FullSha256 : VerifyMode.Quick;
        bool strictUser = StrictUserCheck.IsChecked == true;

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var progress = CreateUiProgress(sw);

        try
        {
            var report = await Verifier.VerifyDirectoryAsync(
                choice.Recipe, targetDir, mode: mode, strictUserInit: strictUser, progress: progress, ct: _cts.Token);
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
                $"{(report.IsHealthy ? "校验通过 (完整健康)" : $"发现 {report.ProblemCount} 个异常文件！")} | " +
                $"目标: {report.WopVersion} | 模式: {(mode == VerifyMode.FullSha256 ? "完整 SHA-256" : "快速抽样")} ({report.ElapsedSeconds}s) | " +
                $"通过: {report.PassCount} | 用户数据放行: {report.UserDataSkippedCount} | 可选步兵缺失: {report.OptionalMissingCount} | 异常: {report.ProblemCount}";

            VerifySummaryBorder.Background = new SolidColorBrush(report.IsHealthy
                ? Color.FromRgb(236, 253, 245)
                : Color.FromRgb(254, 242, 242));
            RepairBtn.IsEnabled = report.ProblemCount > 0;
        }
        catch (OperationCanceledException)
        {
            VerifySummaryText.Text = "校验已取消。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"校验失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            sw.Stop();
            SetBusy(false);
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
            $"将使用“一键合成/复写”页中配置的素材目录、.wtpack 补丁包与所选复用策略，仅针对这 {badPaths.Count} 个异常文件执行精准修复。是否继续？",
            "确认精准修复", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        MainTabs.SelectedIndex = 0;
        await RunPlanOrSynthesizeAsync(execute: true, onlyPaths: badPaths, overrideTarget: _lastVerifyReport.TargetDirectory, overrideRecipe: choice.Recipe);
    }

    private void OnFilterVerifyGrid(object sender, RoutedEventArgs e) => ApplyVerifyFilter();

    private void ApplyVerifyFilter()
    {
        if (VerifyGrid == null) return;
        bool onlyBad = OnlyProblemsCheck?.IsChecked == true;
        VerifyGrid.ItemsSource = onlyBad
            ? _allVerifyRows.Where(r => r.RawStatus is not VerifyStatus.Pass and not VerifyStatus.UserDataSkipped).ToList()
            : _allVerifyRows;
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
        var mode = GetSelectedSaveMode();
        if (mode == SaveTemplateMode.None)
        {
            MessageBox.Show("请先在左侧下拉框中选择“新建初始空存档”或“新建全解锁存档”。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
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

    private void OnCancelClick(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void OnOpenGitHubLink(object sender, RequestNavigateEventArgs e)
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

    private IProgress<ProgressUpdate> CreateUiProgress(System.Diagnostics.Stopwatch sw)
    {
        return new Progress<ProgressUpdate>(u =>
        {
            double pct = u.TotalBytes > 0
                ? (double)u.BytesProcessed / u.TotalBytes * 100.0
                : (u.Total > 0 ? (double)u.Completed / u.Total * 100.0 : 0);
            MainProgressBar.Value = Math.Clamp(pct, 0, 100);
            ProgressLabel.Text = $"[{u.Phase}] {u.Completed}/{u.Total} ({pct:F1}%) · {Hashing.FormatBytes(u.BytesProcessed)} / {Hashing.FormatBytes(u.TotalBytes)}";
            ElapsedLabel.Text = $"{sw.Elapsed.TotalSeconds:F1}s";
        });
    }

    private void SetBusy(bool busy)
    {
        PlanBtn.IsEnabled = !busy;
        SynthBtn.IsEnabled = !busy;
        BuildPackBtn.IsEnabled = !busy;
        BuildDeltaBtn.IsEnabled = !busy;
        MigratePlanBtn.IsEnabled = !busy;
        MigrateApplyBtn.IsEnabled = !busy;
        VolumeConvertBtn.IsEnabled = !busy;
        VerifyBtn.IsEnabled = !busy;
        CreateSaveOnlyBtn.IsEnabled = !busy;
        CancelBtn.IsEnabled = busy;
        PackCancelBtn.IsEnabled = busy;
        DeltaCancelBtn.IsEnabled = busy;
        MigrateCancelBtn.IsEnabled = busy;
        VolumeCancelBtn.IsEnabled = busy;
        if (!busy)
        {
            MainProgressBar.Value = 100;
            ProgressLabel.Text = "就绪";
        }
    }

    private void Log(string msg)
    {
        SynthLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
        SynthLogBox.ScrollToEnd();
    }

    private void PackLog(string msg)
    {
        PackLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
        PackLogBox.ScrollToEnd();
    }
}
