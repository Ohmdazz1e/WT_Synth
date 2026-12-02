using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WtSynth.Core;

internal static partial class Program
{
    private static readonly Regex PlaceholderRegex = new(@"\{\{|\}\}|\{(\d+)(?:,[-+]?\d+)?(?::([^}]+))?\}", RegexOptions.Compiled);

    private static Task LocalizationCatalogParity(string root)
    {
        // 1. Verify embedded Core catalogs loaded inside WtSynth.Core.dll
        var coreBuiltInZh = WtSynthLocalization.GetBuiltInStringsSnapshot(WtSynthLocalization.ChineseCode);
        var coreBuiltInEn = WtSynthLocalization.GetBuiltInStringsSnapshot(WtSynthLocalization.EnglishCode);
        Check(coreBuiltInZh.Count >= 100, $"Expected >= 100 embedded zh-CN Core keys, found {coreBuiltInZh.Count}");
        Check(coreBuiltInEn.Count >= 100, $"Expected >= 100 embedded en-US Core keys, found {coreBuiltInEn.Count}");
        AssertCatalogPairParity("Core (embedded)", coreBuiltInZh, coreBuiltInEn);

        // 2. Locate repository root and verify Core, GUI, and CLI JSON source catalogs
        string? repoRoot = FindRepoRoot();
        Check(repoRoot != null, "Unable to locate WtSynth.sln repository root.");

        var pairs = new (string Label, string ZhRel, string EnRel)[]
        {
            ("Core", "src/WtSynth.Core/Localization/core.zh-CN.json", "src/WtSynth.Core/Localization/core.en-US.json"),
            ("GUI",  "src/WtSynth.Gui/Localization/gui.zh-CN.json",   "src/WtSynth.Gui/Localization/gui.en-US.json"),
            ("CLI",  "src/WtSynth.Cli/Localization/cli.zh-CN.json",   "src/WtSynth.Cli/Localization/cli.en-US.json")
        };

        foreach (var (label, zhRel, enRel) in pairs)
        {
            string zhPath = Path.Combine(repoRoot!, zhRel.Replace('/', Path.DirectorySeparatorChar));
            string enPath = Path.Combine(repoRoot!, enRel.Replace('/', Path.DirectorySeparatorChar));
            Check(File.Exists(zhPath), $"Missing catalog file: {zhPath}");
            Check(File.Exists(enPath), $"Missing catalog file: {enPath}");

            var zh = ReadJsonCatalog(zhPath);
            var en = ReadJsonCatalog(enPath);
            Check(zh.Count > 0, $"{label} zh-CN catalog is empty.");
            AssertCatalogPairParity(label, zh, en);
        }

        return Task.CompletedTask;
    }

    private static Task ExternalLocalePackInterface(string root)
    {
        string prevRequested = WtSynthLocalization.RequestedLanguage;
        string localeDir = At(root, "ext_locales");
        Directory.CreateDirectory(localeDir);
        var source = new DirectoryLocalePackSource(localeDir);

        try
        {
            // (a) Partial override for built-in en-US + malformed format string fallback test
            File.WriteAllText(Path.Combine(localeDir, "override.en-US.json"), """
                {
                  "code": "en-US",
                  "strings": {
                    "core.reuse.short.smaller": "Custom Small Override",
                    "core.copy.hint.reason": "{broken format {99"
                  }
                }
                """, new UTF8Encoding(false));

            WtSynthLocalization.RegisterExternalSource(source);
            WtSynthLocalization.SetLanguage("en-US");

            Check(WtSynthLocalization.T("core.reuse.short.smaller") == "Custom Small Override",
                "External override did not replace built-in en-US string.");
            Check(WtSynthLocalization.T("core.reuse.short.compat") == "High Compat (Models Only)",
                "Non-overridden key must still resolve from built-in en-US catalog.");

            // Malformed external format string must never throw; should fall back cleanly
            string safeFmt = WtSynthLocalization.F("core.copy.hint.reason", "ReasonX", "42 MB");
            Check(!string.IsNullOrWhiteSpace(safeFmt) && safeFmt.Contains("ReasonX") && safeFmt.Contains("42 MB"),
                $"Malformed external format string fallback failed: '{safeFmt}'");

            // (b) Dynamic discovery of a brand-new community locale with fallback
            File.WriteAllText(Path.Combine(localeDir, "ru-RU.json"), """
                {
                  "code": "ru-RU",
                  "name": "Русский",
                  "englishName": "Russian",
                  "fallback": "en-US",
                  "strings": {
                    "core.op.migrate": "Миграция версии WOP"
                  }
                }
                """, new UTF8Encoding(false));

            WtSynthLocalization.ReloadExternalPacks();
            var locales = WtSynthLocalization.GetAvailableLocales();
            var ru = locales.FirstOrDefault(l => l.Code.Equals("ru-RU", StringComparison.OrdinalIgnoreCase));
            Check(ru != null && !ru.IsBuiltIn && ru.HasExternalOverrides && ru.NativeName == "Русский",
                "Dynamically added external locale ru-RU was not discovered.");

            WtSynthLocalization.SetLanguage("ru-RU");
            Check(WtSynthLocalization.CurrentLanguage.Equals("ru-RU", StringComparison.OrdinalIgnoreCase),
                "CurrentLanguage should switch to ru-RU.");
            Check(WtSynthLocalization.T("core.op.migrate") == "Миграция версии WOP",
                "External locale key should resolve to Russian text.");
            Check(WtSynthLocalization.T("core.reuse.short.compat") == "High Compat (Models Only)",
                "Missing key in external locale must fall back to its declared en-US fallback.");

            // (c) ExportTemplate round-trip
            string exportedPath = At(root, "exported/fr-FR.json");
            WtSynthLocalization.ExportTemplate(exportedPath, sourceLanguageCode: "en-US", targetCode: "fr-FR");
            Check(File.Exists(exportedPath), "ExportTemplate did not create output file.");
            using var exportedDoc = JsonDocument.Parse(File.ReadAllText(exportedPath, Encoding.UTF8));
            Check(exportedDoc.RootElement.GetProperty("code").GetString() == "fr-FR",
                "Exported template has wrong target code.");
            var exportedStrings = exportedDoc.RootElement.GetProperty("strings");
            Check(exportedStrings.TryGetProperty("core.op.migrate", out _),
                "Exported template is missing core keys.");

            // (d) Unregister cleanup
            WtSynthLocalization.UnregisterExternalSource(source.SourceName);
            WtSynthLocalization.SetLanguage("en-US");
            Check(WtSynthLocalization.T("core.reuse.short.smaller") == "Smaller (Full Reuse)",
                "Unregistering external source must restore built-in en-US value.");
            Check(WtSynthLocalization.GetAvailableLocales().All(l => !l.Code.Equals("ru-RU", StringComparison.OrdinalIgnoreCase)),
                "Unregistering external source must remove external-only locale ru-RU.");
        }
        finally
        {
            WtSynthLocalization.UnregisterExternalSource(source.SourceName);
            WtSynthLocalization.SetLanguage(prevRequested);
        }

        return Task.CompletedTask;
    }

    private static Task LocalizationCoreDualCultureSmoke(string root)
    {
        string prevRequested = WtSynthLocalization.RequestedLanguage;
        try
        {
            // Legacy + canonical operation name compatibility in zh-CN & en-US
            WtSynthLocalization.SetLanguage("zh-CN");
            Check(WtSynthLocalization.FormatOperationName("op.migrate") == WtSynthLocalization.FormatOperationName("WOP 版本更迭"),
                "zh-CN operation name mismatch between canonical and legacy migrate.");
            Check(WtSynthLocalization.FormatOperationName("op.backup_restore") == WtSynthLocalization.FormatOperationName("User backup restore"),
                "zh-CN operation name mismatch between canonical and legacy backup_restore.");
            string zhMigrateOp = WtSynthLocalization.FormatOperationName("op.migrate");

            WtSynthLocalization.SetLanguage("en-US");
            Check(WtSynthLocalization.FormatOperationName("op.migrate") == WtSynthLocalization.FormatOperationName("WOP 版本更迭"),
                "en-US operation name mismatch between canonical and legacy migrate.");
            Check(WtSynthLocalization.FormatOperationName("op.synthesize") == WtSynthLocalization.FormatOperationName("合成/修复 WOP"),
                "en-US operation name mismatch between canonical and legacy synthesize.");
            string enMigrateOp = WtSynthLocalization.FormatOperationName("op.migrate");
            Check(zhMigrateOp != enMigrateOp, "zh-CN and en-US operation names should differ.");

            // CompatibilityEvaluator quick evaluation + FormatTextReport in both languages
            var recipe = new RecipeDocument
            {
                RecipeId = "wop_test",
                WopVersion = "WOP 0.9.5",
                EngineVersion = "2.51.0.50",
                Files =
                [
                    new RecipeFileEntry { RelPath = "client/win64/aces.exe", Role = FileRole.ClientCore, Size = 512 },
                    new RecipeFileEntry { RelPath = "client/content/tanks.grp", Role = FileRole.ClientAsset, Size = 512 }
                ]
            };

            WtSynthLocalization.SetLanguage("zh-CN");
            var repZh = CompatibilityEvaluator.EvaluateQuick([], recipe, NullObjectProvider.Instance);
            string txtZh = repZh.FormatTextReport();
            string diffZh = new DiffRetentionSelection { TotalScannedDiffCount = 5, ExcludedRelPaths = ["a"] }
                .FormatSummary(DiffScanContext.OnlinePackCreation);

            WtSynthLocalization.SetLanguage("en-US");
            var repEn = CompatibilityEvaluator.EvaluateQuick([], recipe, NullObjectProvider.Instance);
            string txtEn = repEn.FormatTextReport();
            string diffEn = new DiffRetentionSelection { TotalScannedDiffCount = 5, ExcludedRelPaths = ["a"] }
                .FormatSummary(DiffScanContext.OnlinePackCreation);

            Check(txtZh != txtEn, "Compatibility text report should differ between zh-CN and en-US.");
            Check(!txtZh.Contains("core.", StringComparison.Ordinal) && !txtEn.Contains("core.", StringComparison.Ordinal),
                "Unresolved core.* localization key leaked into compatibility report.");
            Check(diffZh != diffEn && !diffZh.Contains("core.", StringComparison.Ordinal) && !diffEn.Contains("core.", StringComparison.Ordinal),
                "DiffRetentionSelection.FormatSummary must localize cleanly without raw keys.");

            // Pseudo-localization smoke check
            WtSynthLocalization.SetLanguage(WtSynthLocalization.PseudoCode);
            string pseudo = WtSynthLocalization.F("core.compat.report.grade", "S", 100, "OK");
            Check(pseudo.StartsWith("[", StringComparison.Ordinal) && pseudo.Contains("S") && pseudo.Contains("100"),
                $"Pseudo-localization broke formatting: '{pseudo}'");
        }
        finally
        {
            WtSynthLocalization.SetLanguage(prevRequested);
        }

        return Task.CompletedTask;
    }

    private static void AssertCatalogPairParity(
        string label,
        IReadOnlyDictionary<string, string> zh,
        IReadOnlyDictionary<string, string> en)
    {
        var missingInEn = zh.Keys.Except(en.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var missingInZh = en.Keys.Except(zh.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Check(missingInEn.Count == 0, $"{label}: keys present in zh-CN but missing in en-US: {string.Join(", ", missingInEn.Take(10))}");
        Check(missingInZh.Count == 0, $"{label}: keys present in en-US but missing in zh-CN: {string.Join(", ", missingInZh.Take(10))}");

        foreach (string key in zh.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            string zhVal = zh[key];
            string enVal = en[key];
            Check(!string.IsNullOrWhiteSpace(zhVal), $"{label}: empty zh-CN value for '{key}'");
            Check(!string.IsNullOrWhiteSpace(enVal), $"{label}: empty en-US value for '{key}'");

            var zhPh = ExtractPlaceholders(zhVal);
            var enPh = ExtractPlaceholders(enVal);
            Check(zhPh.Keys.Order().SequenceEqual(enPh.Keys.Order()),
                $"{label}: placeholder index mismatch for '{key}': zh=[{string.Join(",", zhPh.Keys.Order())}] vs en=[{string.Join(",", enPh.Keys.Order())}]");

            ValidateFormatTemplate($"{label} zh-CN '{key}'", zhVal, zhPh);
            ValidateFormatTemplate($"{label} en-US '{key}'", enVal, enPh);
        }
    }

    private static Dictionary<int, string?> ExtractPlaceholders(string template)
    {
        var indices = new Dictionary<int, string?>();
        foreach (Match m in PlaceholderRegex.Matches(template))
        {
            if (!m.Groups[1].Success) continue;
            int idx = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            string? fmt = m.Groups[2].Success ? m.Groups[2].Value : null;
            if (!indices.ContainsKey(idx) || fmt != null)
                indices[idx] = fmt;
        }
        return indices;
    }

    private static void ValidateFormatTemplate(string label, string template, Dictionary<int, string?> placeholders)
    {
        if (placeholders.Count == 0)
        {
            // Still ensure no stray unescaped braces
            if (template.Contains('{') || template.Contains('}'))
                _ = string.Format(CultureInfo.InvariantCulture, template);
            return;
        }

        int maxIdx = placeholders.Keys.Max();
        object[] args = new object[maxIdx + 1];
        for (int i = 0; i <= maxIdx; i++)
        {
            placeholders.TryGetValue(i, out string? fmt);
            args[i] = fmt switch
            {
                "u" or "O" or "s" => DateTimeOffset.UtcNow,
                string f when f.StartsWith("F", StringComparison.OrdinalIgnoreCase) || f.StartsWith("N", StringComparison.OrdinalIgnoreCase) || f.StartsWith("0", StringComparison.OrdinalIgnoreCase) => 12.5,
                string f when f.StartsWith("D", StringComparison.OrdinalIgnoreCase) || f.StartsWith("X", StringComparison.OrdinalIgnoreCase) => 42,
                _ => "sample"
            };
        }

        try
        {
            _ = string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"Invalid format template in {label}: {ex.Message}");
        }
    }

    private static Dictionary<string, string> ReadJsonCatalog(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.GetProperty("strings").EnumerateObject())
            map[prop.Name] = prop.Value.GetString() ?? "";
        return map;
    }

    private static string? FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "WtSynth.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }
}
