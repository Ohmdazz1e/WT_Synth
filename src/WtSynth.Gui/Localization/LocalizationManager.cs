using System.ComponentModel;
using System.Windows;
using WtSynth.Core;

namespace WtSynth.Gui.Localization;

public sealed record LanguageOption(string Code, string DisplayName);

public sealed class LocalizationManager : INotifyPropertyChanged
{
    public static LocalizationManager Instance { get; } = new();

    private bool _initialized;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? LanguageChanged;

    private LocalizationManager()
    {
        WtSynthLocalization.LanguageChanged += OnCoreLanguageChanged;
    }

    public string this[string key] => WtSynthLocalization.T(key);

    public string RequestedLanguage => WtSynthLocalization.RequestedLanguage;
    public string CurrentLanguage => WtSynthLocalization.CurrentLanguage;

    public void Initialize(string[]? args = null)
    {
        if (_initialized) return;
        _initialized = true;

        WtSynthLocalization.RegisterAssembly(typeof(LocalizationManager).Assembly);
        WtSynthLocalization.RegisterDefaultExternalDirectories();

        string? cliLang = ParseCliLanguage(args);
        string? envLang = Environment.GetEnvironmentVariable("WTSYNTH_LANG");
        string preferred = !string.IsNullOrWhiteSpace(cliLang)
            ? cliLang
            : !string.IsNullOrWhiteSpace(envLang)
                ? envLang
                : AppSettings.Load().Language;

        WtSynthLocalization.SetLanguage(preferred);
        NotifyAllBindings();
    }

    public void SetLanguage(string languageCode, bool persist = true)
    {
        WtSynthLocalization.SetLanguage(languageCode);
        if (persist)
        {
            AppSettings.Update(settings =>
            {
                settings.Language = WtSynthLocalization.RequestedLanguage;
                return true;
            });
        }
    }

    public void ReloadExternalPacks()
    {
        WtSynthLocalization.ReloadExternalPacks();
    }

    public IReadOnlyList<LanguageOption> GetLanguageOptions()
    {
        var list = new List<LanguageOption>
        {
            new(WtSynthLocalization.AutoLanguageCode, T("gui.lang.auto"))
        };
        foreach (var locale in WtSynthLocalization.GetAvailableLocales())
        {
            string label = locale.HasExternalOverrides && !locale.IsBuiltIn
                ? $"{locale.NativeName} ({locale.Code}) *"
                : locale.NativeName.Equals(locale.EnglishName, StringComparison.OrdinalIgnoreCase)
                    ? locale.NativeName
                    : $"{locale.NativeName} ({locale.EnglishName})";
            list.Add(new LanguageOption(locale.Code, label));
        }
        return list;
    }

    public static string T(string key) => WtSynthLocalization.T(key);
    public static string F(string key, params object?[] args) => WtSynthLocalization.F(key, args);

    private void OnCoreLanguageChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(NotifyAllBindings);
        }
        else
        {
            NotifyAllBindings();
        }
    }

    private void NotifyAllBindings()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RequestedLanguage)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string? ParseCliLanguage(string[]? args)
    {
        if (args == null) return null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
                return args[i]["--lang=".Length..];
        }
        return null;
    }
}
