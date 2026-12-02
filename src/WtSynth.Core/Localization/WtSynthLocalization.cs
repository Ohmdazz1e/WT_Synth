using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WtSynth.Core;

public sealed record LocaleDescriptor(
    string Code,
    string NativeName,
    string EnglishName,
    string FallbackCode,
    bool IsBuiltIn,
    bool HasExternalOverrides);

public sealed class LocalePackDocument
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("englishName")]
    public string? EnglishName { get; set; }

    [JsonPropertyName("fallback")]
    public string? Fallback { get; set; }

    [JsonPropertyName("strings")]
    public Dictionary<string, string> Strings { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Extension point for loading external or custom language packs (e.g. from disk, archives, or plugins).
/// </summary>
public interface ILocalePackSource
{
    string SourceName { get; }
    IEnumerable<LocalePackDocument> LoadPacks();
}

/// <summary>
/// Loads external JSON language pack files (*.json) from a directory on disk.
/// </summary>
public sealed class DirectoryLocalePackSource(string directoryPath) : ILocalePackSource
{
    public string DirectoryPath { get; } = Path.GetFullPath(directoryPath);
    public string SourceName => $"dir:{DirectoryPath}";

    public IEnumerable<LocalePackDocument> LoadPacks()
    {
        if (!Directory.Exists(DirectoryPath)) yield break;
        string[] files;
        try
        {
            files = Directory.GetFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            yield break;
        }

        foreach (string file in files)
        {
            LocalePackDocument? doc = TryReadPack(file);
            if (doc != null && !string.IsNullOrWhiteSpace(doc.Code))
                yield return doc;
        }
    }

    internal static LocalePackDocument? TryReadPack(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            var doc = ParseStream(stream);
            if (doc == null) return null;
            if (string.IsNullOrWhiteSpace(doc.Code))
                doc.Code = InferCodeFromFileName(Path.GetFileNameWithoutExtension(filePath));
            return doc;
        }
        catch
        {
            return null;
        }
    }

    internal static LocalePackDocument? ParseStream(Stream stream)
    {
        using var jsonDoc = JsonDocument.Parse(stream, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        if (jsonDoc.RootElement.ValueKind != JsonValueKind.Object) return null;

        var pack = new LocalePackDocument();
        var root = jsonDoc.RootElement;

        if (TryGetString(root, "code", out string? code)) pack.Code = code!;
        if (TryGetString(root, "name", out string? name)) pack.Name = name;
        if (TryGetString(root, "englishName", out string? englishName)) pack.EnglishName = englishName;
        if (TryGetString(root, "fallback", out string? fallback)) pack.Fallback = fallback;

        if (root.TryGetProperty("strings", out var stringsEl) && stringsEl.ValueKind == JsonValueKind.Object)
        {
            FlattenStrings(stringsEl, "", pack.Strings);
        }
        else
        {
            // Also tolerate flat key-value JSON files without a wrapping "strings" object.
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is "code" or "name" or "englishName" or "fallback" or "$schema" or "_comment")
                    continue;
                if (prop.Value.ValueKind == JsonValueKind.String)
                    pack.Strings[prop.Name] = prop.Value.GetString() ?? "";
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                    FlattenStrings(prop.Value, prop.Name, pack.Strings);
            }
        }

        return pack;
    }

    private static void FlattenStrings(JsonElement obj, string prefix, Dictionary<string, string> target)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            string key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            if (prop.Value.ValueKind == JsonValueKind.String)
                target[key] = prop.Value.GetString() ?? "";
            else if (prop.Value.ValueKind == JsonValueKind.Object)
                FlattenStrings(prop.Value, key, target);
        }
    }

    private static bool TryGetString(JsonElement obj, string name, out string? value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
            {
                value = prop.Value.GetString();
                return true;
            }
        }
        value = null;
        return false;
    }

    internal static string InferCodeFromFileName(string nameWithoutExt)
    {
        int dot = nameWithoutExt.LastIndexOf('.');
        return dot >= 0 && dot + 1 < nameWithoutExt.Length ? nameWithoutExt[(dot + 1)..] : nameWithoutExt;
    }
}

/// <summary>
/// Central zero-dependency localization registry shared across WtSynth.Core, WtSynth.Gui, and WtSynth.Cli.
/// Embeds built-in JSON catalogs and supports external directory / custom provider overrides.
/// </summary>
public static class WtSynthLocalization
{
    public const string AutoLanguageCode = "auto";
    public const string ChineseCode = "zh-CN";
    public const string EnglishCode = "en-US";
    public const string PseudoCode = "qps-ploc";

    private static readonly object Gate = new();
    private static readonly List<Assembly> RegisteredAssemblies = new();
    private static readonly List<ILocalePackSource> ExternalSources = new();
    private static readonly Dictionary<string, LocaleBucket> Buckets = new(StringComparer.OrdinalIgnoreCase);

    private static bool _defaultSourcesRegistered;
    private static string _requestedLanguage = AutoLanguageCode;
    private static string _currentLanguage = ChineseCode;
    private static CultureInfo _currentCulture = CultureInfo.GetCultureInfo(ChineseCode);

    public static event EventHandler? LanguageChanged;

    private sealed class LocaleBucket
    {
        public string Code { get; set; } = "";
        public string NativeName { get; set; } = "";
        public string EnglishName { get; set; } = "";
        public string FallbackCode { get; set; } = EnglishCode;
        public bool IsBuiltIn { get; set; }
        public bool HasExternalOverrides { get; set; }
        public Dictionary<string, string> BuiltInStrings { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ExternalStrings { get; } = new(StringComparer.Ordinal);
    }

    static WtSynthLocalization()
    {
        RegisterAssembly(typeof(WtSynthLocalization).Assembly);
        RegisterDefaultExternalDirectories();
        ApplyLanguageInternal(AutoLanguageCode, raiseEvent: false);
    }

    public static string RequestedLanguage
    {
        get { lock (Gate) return _requestedLanguage; }
    }

    public static string CurrentLanguage
    {
        get { lock (Gate) return _currentLanguage; }
    }

    public static CultureInfo CurrentCulture
    {
        get { lock (Gate) return _currentCulture; }
    }

    public static bool IsPseudoMode
    {
        get { lock (Gate) return _currentLanguage.Equals(PseudoCode, StringComparison.OrdinalIgnoreCase); }
    }

    public static string AppLocalesDirectory => Path.Combine(AppContext.BaseDirectory, "locales");

    public static string UserLocalesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WtSynth", "locales");

    public static void RegisterAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        lock (Gate)
        {
            if (RegisteredAssemblies.Contains(assembly)) return;
            RegisteredAssemblies.Add(assembly);
            RebuildCatalogsLocked();
            ApplyLanguageInternal(_requestedLanguage, raiseEvent: false);
        }
    }

    public static void RegisterDefaultExternalDirectories()
    {
        lock (Gate)
        {
            if (_defaultSourcesRegistered) return;
            _defaultSourcesRegistered = true;
            AddSourceLocked(new DirectoryLocalePackSource(AppLocalesDirectory));
            AddSourceLocked(new DirectoryLocalePackSource(UserLocalesDirectory));
            string? envDir = Environment.GetEnvironmentVariable("WTSYNTH_LOCALE_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
                AddSourceLocked(new DirectoryLocalePackSource(envDir));
            RebuildCatalogsLocked();
        }
    }

    public static void RegisterExternalDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return;
        RegisterExternalSource(new DirectoryLocalePackSource(directoryPath));
    }

    public static void RegisterExternalSource(ILocalePackSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (Gate)
        {
            if (!AddSourceLocked(source)) return;
            RebuildCatalogsLocked();
            ApplyLanguageInternal(_requestedLanguage, raiseEvent: false);
        }
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void UnregisterExternalSource(string sourceName)
    {
        lock (Gate)
        {
            int removed = ExternalSources.RemoveAll(s => s.SourceName.Equals(sourceName, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return;
            RebuildCatalogsLocked();
            ApplyLanguageInternal(_requestedLanguage, raiseEvent: false);
        }
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void ReloadExternalPacks()
    {
        lock (Gate)
        {
            RebuildCatalogsLocked();
            ApplyLanguageInternal(_requestedLanguage, raiseEvent: false);
        }
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static IReadOnlyList<LocaleDescriptor> GetAvailableLocales()
    {
        lock (Gate)
        {
            return Buckets.Values
                .OrderBy(b => b.Code.Equals(ChineseCode, StringComparison.OrdinalIgnoreCase) ? 0
                    : b.Code.Equals(EnglishCode, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .ThenBy(b => b.Code, StringComparer.OrdinalIgnoreCase)
                .Select(b => new LocaleDescriptor(
                    b.Code,
                    string.IsNullOrWhiteSpace(b.NativeName) ? b.Code : b.NativeName,
                    string.IsNullOrWhiteSpace(b.EnglishName) ? b.Code : b.EnglishName,
                    b.FallbackCode,
                    b.IsBuiltIn,
                    b.HasExternalOverrides))
                .ToArray();
        }
    }

    public static string SetLanguage(string? languageCode)
    {
        string normalized = string.IsNullOrWhiteSpace(languageCode) ? AutoLanguageCode : languageCode.Trim();
        string applied;
        bool shouldRaise;
        lock (Gate)
        {
            string prevReq = _requestedLanguage;
            string prevCur = _currentLanguage;
            ApplyLanguageInternal(normalized, raiseEvent: false);
            applied = _currentLanguage;
            shouldRaise = !prevReq.Equals(_requestedLanguage, StringComparison.OrdinalIgnoreCase)
                || !prevCur.Equals(_currentLanguage, StringComparison.OrdinalIgnoreCase);
        }
        if (shouldRaise)
            LanguageChanged?.Invoke(null, EventArgs.Empty);
        return applied;
    }

    public static string ResolveLanguageCode(string? requested)
    {
        lock (Gate)
        {
            return ResolveLanguageCodeLocked(requested);
        }
    }

    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        string value;
        bool pseudo;
        lock (Gate)
        {
            pseudo = _currentLanguage.Equals(PseudoCode, StringComparison.OrdinalIgnoreCase);
            string lookupCode = pseudo ? EnglishCode : _currentLanguage;
            value = ResolveStringLocked(key, lookupCode) ?? key;
        }
        return pseudo ? PseudoLocalize(value) : value;
    }

    public static string F(string key, params object?[] args)
    {
        string template = T(key);
        if (args.Length == 0) return template;
        try
        {
            return string.Format(_currentCulture, template, args);
        }
        catch (FormatException)
        {
            // Never crash on a malformed external translation format string; fall back to built-in zh-CN/en-US.
            string? fallback;
            lock (Gate)
            {
                fallback = ResolveBuiltInOnlyLocked(key, EnglishCode) ?? ResolveBuiltInOnlyLocked(key, ChineseCode);
            }
            if (fallback != null)
            {
                try { return string.Format(CultureInfo.InvariantCulture, fallback, args); }
                catch (FormatException) { }
            }
            return template;
        }
    }

    public static string ListSeparator => T("core.common.list_separator");

    public static string FormatOperationName(string? storedOperation)
    {
        if (string.IsNullOrWhiteSpace(storedOperation)) return "";
        return storedOperation.Trim() switch
        {
            "op.migrate" or "WOP 版本更迭" => T("core.op.migrate"),
            "op.synthesize" or "合成/修复 WOP" => T("core.op.synthesize"),
            "op.save" or "存档操作" => T("core.op.save"),
            "op.backup_restore" or "User backup restore" => T("core.op.backup_restore"),
            "op.rollback" or "Rollback" => T("core.op.rollback"),
            _ => storedOperation
        };
    }

    public static IReadOnlyDictionary<string, string> GetBuiltInStringsSnapshot(string languageCode)
    {
        lock (Gate)
        {
            if (Buckets.TryGetValue(languageCode, out var bucket))
                return new Dictionary<string, string>(bucket.BuiltInStrings, StringComparer.Ordinal);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Exports a merged locale template JSON file containing all known keys (Core + registered GUI/CLI)
    /// so external translators can create or customize a language pack cleanly.
    /// </summary>
    public static void ExportTemplate(string outputPath, string? sourceLanguageCode = null, string? targetCode = null)
    {
        LocalePackDocument doc;
        lock (Gate)
        {
            string src = ResolveLanguageCodeLocked(string.IsNullOrWhiteSpace(sourceLanguageCode) ? EnglishCode : sourceLanguageCode);
            if (src.Equals(PseudoCode, StringComparison.OrdinalIgnoreCase)) src = EnglishCode;

            var allKeys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var b in Buckets.Values)
            {
                foreach (string k in b.BuiltInStrings.Keys) allKeys.Add(k);
                foreach (string k in b.ExternalStrings.Keys) allKeys.Add(k);
            }

            string code = string.IsNullOrWhiteSpace(targetCode) ? src : targetCode.Trim();
            Buckets.TryGetValue(code, out var targetBucket);
            doc = new LocalePackDocument
            {
                Code = code,
                Name = targetBucket?.NativeName ?? code,
                EnglishName = targetBucket?.EnglishName ?? code,
                Fallback = EnglishCode,
                Strings = new Dictionary<string, string>(allKeys.Count, StringComparer.Ordinal)
            };

            foreach (string key in allKeys)
            {
                doc.Strings[key] = ResolveStringLocked(key, src) ?? "";
            }
        }

        string full = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string json = JsonSerializer.Serialize(doc, options);
        File.WriteAllText(full, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static bool AddSourceLocked(ILocalePackSource source)
    {
        if (ExternalSources.Any(s => s.SourceName.Equals(source.SourceName, StringComparison.OrdinalIgnoreCase)))
            return false;
        ExternalSources.Add(source);
        return true;
    }

    private static void RebuildCatalogsLocked()
    {
        Buckets.Clear();

        foreach (var asm in RegisteredAssemblies)
        {
            string[] names;
            try { names = asm.GetManifestResourceNames(); }
            catch { continue; }

            foreach (string resName in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (!resName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    || !resName.Contains(".Localization.", StringComparison.OrdinalIgnoreCase))
                    continue;

                using var stream = asm.GetManifestResourceStream(resName);
                if (stream == null) continue;
                var pack = DirectoryLocalePackSource.ParseStream(stream);
                if (pack == null || string.IsNullOrWhiteSpace(pack.Code)) continue;
                MergePackLocked(pack, isBuiltIn: true);
            }
        }

        foreach (var source in ExternalSources)
        {
            IEnumerable<LocalePackDocument> packs;
            try { packs = source.LoadPacks().ToArray(); }
            catch { continue; }

            foreach (var pack in packs)
            {
                if (string.IsNullOrWhiteSpace(pack.Code)) continue;
                MergePackLocked(pack, isBuiltIn: false);
            }
        }
    }

    private static void MergePackLocked(LocalePackDocument pack, bool isBuiltIn)
    {
        string code = NormalizeLocaleKey(pack.Code);
        if (!Buckets.TryGetValue(code, out var bucket))
        {
            bucket = new LocaleBucket { Code = code };
            Buckets[code] = bucket;
        }

        if (isBuiltIn) bucket.IsBuiltIn = true;
        else bucket.HasExternalOverrides = true;

        if (!string.IsNullOrWhiteSpace(pack.Name) && (!isBuiltIn || string.IsNullOrWhiteSpace(bucket.NativeName)))
            bucket.NativeName = pack.Name.Trim();
        if (!string.IsNullOrWhiteSpace(pack.EnglishName) && (!isBuiltIn || string.IsNullOrWhiteSpace(bucket.EnglishName)))
            bucket.EnglishName = pack.EnglishName.Trim();
        if (!string.IsNullOrWhiteSpace(pack.Fallback))
            bucket.FallbackCode = NormalizeLocaleKey(pack.Fallback);

        var target = isBuiltIn ? bucket.BuiltInStrings : bucket.ExternalStrings;
        foreach (var kv in pack.Strings)
            target[kv.Key] = kv.Value;
    }

    private static bool ApplyLanguageInternal(string requested, bool raiseEvent)
    {
        string prev = _currentLanguage;
        _requestedLanguage = string.IsNullOrWhiteSpace(requested) ? AutoLanguageCode : requested.Trim();
        _currentLanguage = ResolveLanguageCodeLocked(_requestedLanguage);
        _currentCulture = TryGetCulture(_currentLanguage);
        bool changed = !prev.Equals(_currentLanguage, StringComparison.OrdinalIgnoreCase);
        if (changed && raiseEvent)
            LanguageChanged?.Invoke(null, EventArgs.Empty);
        return changed;
    }

    private static string ResolveLanguageCodeLocked(string? requested)
    {
        string req = string.IsNullOrWhiteSpace(requested) ? AutoLanguageCode : requested.Trim();
        if (req.Equals("pseudo", StringComparison.OrdinalIgnoreCase)
            || req.Equals(PseudoCode, StringComparison.OrdinalIgnoreCase))
            return PseudoCode;

        if (req.Equals(AutoLanguageCode, StringComparison.OrdinalIgnoreCase))
            req = CultureInfo.CurrentUICulture.Name;

        string normalized = NormalizeLocaleKey(req);
        if (Buckets.TryGetValue(normalized, out var exact))
            return exact.Code;

        // Prefix / primary language match (e.g. zh-SG -> zh-CN, en-GB -> en-US, ru -> ru-RU)
        string primary = normalized.Split('-', '_')[0];
        if (!string.IsNullOrEmpty(primary))
        {
            if (primary.Equals("zh", StringComparison.OrdinalIgnoreCase))
            {
                if ((normalized.Contains("TW", StringComparison.OrdinalIgnoreCase)
                     || normalized.Contains("HK", StringComparison.OrdinalIgnoreCase)
                     || normalized.Contains("Hant", StringComparison.OrdinalIgnoreCase))
                    && Buckets.TryGetValue("zh-TW", out var zhTw))
                    return zhTw.Code;
                if (Buckets.TryGetValue(ChineseCode, out var zhCn))
                    return zhCn.Code;
            }

            var prefixMatch = Buckets.Values.FirstOrDefault(b =>
                b.Code.Equals(primary, StringComparison.OrdinalIgnoreCase)
                || b.Code.StartsWith(primary + "-", StringComparison.OrdinalIgnoreCase));
            if (prefixMatch != null) return prefixMatch.Code;
        }

        if (Buckets.TryGetValue(EnglishCode, out var en)) return en.Code;
        if (Buckets.TryGetValue(ChineseCode, out var zh)) return zh.Code;
        return Buckets.Values.FirstOrDefault()?.Code ?? EnglishCode;
    }

    private static string? ResolveStringLocked(string key, string languageCode)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? cursor = languageCode;
        while (!string.IsNullOrWhiteSpace(cursor) && visited.Add(cursor))
        {
            if (Buckets.TryGetValue(cursor, out var bucket))
            {
                if (bucket.ExternalStrings.TryGetValue(key, out string? extVal)) return extVal;
                if (bucket.BuiltInStrings.TryGetValue(key, out string? builtVal)) return builtVal;
                cursor = bucket.FallbackCode;
            }
            else
            {
                break;
            }
        }

        if (visited.Add(EnglishCode) && Buckets.TryGetValue(EnglishCode, out var en))
        {
            if (en.ExternalStrings.TryGetValue(key, out string? v)) return v;
            if (en.BuiltInStrings.TryGetValue(key, out string? b)) return b;
        }

        if (visited.Add(ChineseCode) && Buckets.TryGetValue(ChineseCode, out var zh))
        {
            if (zh.ExternalStrings.TryGetValue(key, out string? v)) return v;
            if (zh.BuiltInStrings.TryGetValue(key, out string? b)) return b;
        }

        return null;
    }

    private static string? ResolveBuiltInOnlyLocked(string key, string languageCode)
    {
        return Buckets.TryGetValue(languageCode, out var bucket)
            && bucket.BuiltInStrings.TryGetValue(key, out string? value)
            ? value
            : null;
    }

    private static string NormalizeLocaleKey(string raw)
    {
        string s = raw.Trim().Replace('_', '-');
        return s.ToLowerInvariant() switch
        {
            "zh" or "zh-cn" or "zh-hans" or "zh-hans-cn" => ChineseCode,
            "en" or "en-us" => EnglishCode,
            _ => s
        };
    }

    private static CultureInfo TryGetCulture(string code)
    {
        if (code.Equals(PseudoCode, StringComparison.OrdinalIgnoreCase))
            return CultureInfo.GetCultureInfo(EnglishCode);
        try { return CultureInfo.GetCultureInfo(code); }
        catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }
    }

    private static string PseudoLocalize(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        // Preserve format placeholders like {0} or {1:F2} while wrapping and padding ~35% for layout stress testing.
        int pad = Math.Clamp(input.Length / 3, 2, 16);
        return $"[{input} {new string('~', pad)}]";
    }
}

internal static class L
{
    internal static string T(string key) => WtSynthLocalization.T(key);
    internal static string F(string key, params object?[] args) => WtSynthLocalization.F(key, args);
}
