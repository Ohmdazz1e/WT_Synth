using System.IO.Compression;
using System.Reflection;

namespace WtSynth.Core;

public enum SaveTemplateMode
{
    None,
    StarterEmpty,
    FullUnlock
}

public sealed class SaveInstallResult
{
    public SaveTemplateMode Mode { get; set; }
    public string TargetWopDir { get; set; } = "";
    public string AccountName { get; set; } = "qwe123456";
    public int FilesWritten { get; set; }
    public bool SkippedBecauseExists { get; set; }
}

/// <summary>
/// Installs optional clean save templates (starter empty save or full-unlock save)
/// into a WOP directory's Save/ folder from embedded assembly resources or local save_templates/ files.
/// Never overwrites an existing account unless overwriteExisting=true.
/// </summary>
public static class SaveTemplateManager
{
    public const string DefaultAccountName = "qwe123456";
    public const string StarterResourceSuffix = "starter_empty.zip";
    public const string FullUnlockResourceSuffix = "full_unlock.zip";

    public static Stream? OpenTemplateStream(SaveTemplateMode mode, Assembly? resourceAssembly = null, string? customTemplatesDir = null)
    {
        if (mode == SaveTemplateMode.None) return null;
        string fileName = mode == SaveTemplateMode.StarterEmpty ? StarterResourceSuffix : FullUnlockResourceSuffix;

        // 1. Check explicit custom folder
        if (!string.IsNullOrEmpty(customTemplatesDir))
        {
            string p = Path.Combine(customTemplatesDir, fileName);
            if (File.Exists(p)) return File.OpenRead(p);
        }

        // 2. Check embedded assembly resources (e.g. inside WtSynth.exe or wt-synth.exe)
        Assembly[] assembliesToCheck = resourceAssembly != null
            ? [resourceAssembly, Assembly.GetEntryAssembly() ?? resourceAssembly]
            : [Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly(), Assembly.GetExecutingAssembly()];

        foreach (var asm in assembliesToCheck.Distinct())
        {
            string? resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
            if (resName != null)
            {
                var stream = asm.GetManifestResourceStream(resName);
                if (stream != null) return stream;
            }
        }

        // 3. Check save_templates/ adjacent to executable or parent workspace
        string[] probeDirs =
        [
            Path.Combine(AppContext.BaseDirectory, "save_templates"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "save_templates")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "save_templates"))
        ];
        foreach (string dir in probeDirs)
        {
            string p = Path.Combine(dir, fileName);
            if (File.Exists(p)) return File.OpenRead(p);
        }

        return null;
    }

    public static bool HasTemplate(SaveTemplateMode mode, Assembly? resourceAssembly = null, string? customTemplatesDir = null)
    {
        if (mode == SaveTemplateMode.None) return true;
        using var s = OpenTemplateStream(mode, resourceAssembly, customTemplatesDir);
        return s != null;
    }

    public static SaveInstallResult InstallTemplate(
        string wopTargetDir,
        SaveTemplateMode mode,
        bool overwriteExisting = false,
        Assembly? resourceAssembly = null,
        string? customTemplatesDir = null)
    {
        string targetRoot = Path.GetFullPath(wopTargetDir);
        string saveRoot = Path.Combine(targetRoot, "Save");
        Directory.CreateDirectory(saveRoot);

        var result = new SaveInstallResult
        {
            Mode = mode,
            TargetWopDir = targetRoot,
            AccountName = DefaultAccountName
        };

        if (mode == SaveTemplateMode.None)
            return result;

        string accountDir = Path.Combine(saveRoot, DefaultAccountName);
        if (Directory.Exists(accountDir) && Directory.EnumerateFileSystemEntries(accountDir).Any())
        {
            if (!overwriteExisting)
            {
                result.SkippedBecauseExists = true;
                return result;
            }
            Directory.Delete(accountDir, recursive: true);
        }

        using var zipStream = OpenTemplateStream(mode, resourceAssembly, customTemplatesDir)
            ?? throw new FileNotFoundException($"Save template archive not found for mode: {mode}");

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);
        int written = 0;

        foreach (var entry in archive.Entries)
        {
            string rel = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(rel)) continue;
            // Security: ensure all archive entries stay strictly under Save/
            if (!rel.StartsWith("Save/", StringComparison.OrdinalIgnoreCase)) continue;

            string destPath = Path.GetFullPath(Path.Combine(targetRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!destPath.StartsWith(saveRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsafe save template entry path: {entry.FullName}");

            if (rel.EndsWith('/'))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            using var src = entry.Open();
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
            written++;
        }

        result.FilesWritten = written;
        return result;
    }
}
