using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using WtSynth.Core;

namespace WtSynth.Gui;

internal sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [JsonPropertyName("language")]
    public string Language { get; set; } = WtSynthLocalization.AutoLanguageCode;

    [JsonPropertyName("checkForUpdatesOnStartup")]
    public bool CheckForUpdatesOnStartup { get; set; } = true;

    [JsonPropertyName("lastUpdateCheckUtc")]
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WtSynth",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            string path = SettingsPath;
            if (!File.Exists(path)) return new AppSettings();
            string json = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded == null || string.IsNullOrWhiteSpace(loaded.Language))
                return new AppSettings();
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static bool Update(Func<AppSettings, bool> change)
    {
        string path = SettingsPath;
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        string? temporary = null;
        try
        {
            using var mutex = new Mutex(false, $@"Local\WtSynth.Settings.{key}");
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(1))) return false;
            }
            catch (AbandonedMutexException) { }
            try
            {
                var settings = Load();
                if (!change(settings)) return false;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                temporary = $"{path}.{Guid.NewGuid():N}.tmp";
                string json = JsonSerializer.Serialize(settings, JsonOptions);
                File.WriteAllText(temporary, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporary, path, overwrite: true);
                temporary = null;
                return true;
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (temporary != null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
