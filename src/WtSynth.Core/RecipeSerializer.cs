using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace WtSynth.Core;

public static class RecipeSerializer
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static void SaveJson(RecipeDocument recipe, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string json = JsonSerializer.Serialize(recipe, JsonOptions);
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    public static void SaveCompressed(RecipeDocument recipe, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(recipe, CompactJsonOptions);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var br = new BrotliStream(fs, CompressionLevel.SmallestSize, leaveOpen: false);
        br.Write(raw, 0, raw.Length);
    }

    public static bool IsStandaloneRecipePath(string path) =>
        path.EndsWith(".wtrecipe.br", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".wtrecipe.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Collapses repeated ".wtrecipe.br" suffixes (e.g. from Windows multi-dot SaveFileDialog)
    /// and optionally ensures the path ends with a single ".wtrecipe.br" suffix.
    /// </summary>
    public static string NormalizeManifestOutputPath(string outputPath, bool ensureExtension = false)
    {
        const string ext = ".wtrecipe.br";
        string normalized = (outputPath ?? string.Empty).Trim();
        if (normalized.Length == 0)
            return normalized;

        while (normalized.EndsWith(ext + ext, StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^ext.Length];

        if (!ensureExtension)
            return normalized;

        while (normalized.EndsWith(ext + ".br", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^3];

        while (normalized.EndsWith(ext + ext, StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^ext.Length];

        if (normalized.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            return normalized;
        if (normalized.EndsWith(".wtrecipe", StringComparison.OrdinalIgnoreCase))
            return normalized + ".br";
        if (normalized.EndsWith(".br", StringComparison.OrdinalIgnoreCase))
            return normalized[..^3] + ext;
        return normalized + ext;
    }

    /// <summary>
    /// Returns true when the recipe was exported as an online War Thunder reference manifest
    /// (e.g. pack_baseline.wtrecipe.br with recipeId "online_&lt;version&gt;") rather than a WOP offline recipe.
    /// </summary>
    public static bool IsOnlineReferenceManifest(RecipeDocument? recipe) =>
        recipe != null && recipe.RecipeId.StartsWith("online_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rejects online client reference manifests when a WOP offline recipe is required.
    /// </summary>
    public static void EnsureNotOnlineReferenceManifest(RecipeDocument recipe, string? sourcePath = null)
    {
        if (!IsOnlineReferenceManifest(recipe))
            return;
        string label = string.IsNullOrWhiteSpace(sourcePath) ? recipe.WopVersion : Path.GetFileName(sourcePath);
        throw new InvalidDataException(L.F("core.err.online_manifest_not_wop_recipe", label, recipe.WopVersion));
    }

    public static async Task<RecipeDocument> ExportComparisonManifestAsync(
        string wopRootDir,
        string outputPath,
        string? wopVersionOverride = null,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        outputPath = NormalizeManifestOutputPath(outputPath);
        if (!outputPath.EndsWith(".wtrecipe.br", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(L.T("core.err.manifest_ext_required"), nameof(outputPath));

        string fullPath = Path.GetFullPath(outputPath);
        var recipe = await IngestOfflineDirectoryAsync(
            wopRootDir, wopVersionOverride, includePersonalSaves: false,
            maxParallelism: maxParallelism, progress: progress, ct: ct).ConfigureAwait(false);
        recipe.SourceDescription = null;
        recipe.Metadata.Clear();
        SaveComparisonManifest(recipe, fullPath, ct);
        return recipe;
    }

    public static async Task<RecipeDocument> ExportPackReferenceManifestAsync(
        string sourceDirectory,
        string outputPath,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        outputPath = NormalizeManifestOutputPath(outputPath);
        string root = Path.GetFullPath(sourceDirectory);
        if (Directory.Exists(Path.Combine(root, "client")))
            return await ExportComparisonManifestAsync(root, outputPath, maxParallelism: maxParallelism,
                progress: progress, ct: ct).ConfigureAwait(false);

        if (!outputPath.EndsWith(".wtrecipe.br", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(L.T("core.err.manifest_ext_required"), nameof(outputPath));

        var donorFiles = new List<(string WopRelPath, string FullPath, long Size, long MtimeTicks)>();
        DonorPool.EnumerateOnlineDonor(root, root, donorFiles);
        var candidates = donorFiles
            .Where(file => !IsStandaloneRecipePath(file.WopRelPath)
                && !Classification.ShouldExcludeDuringIngest(file.WopRelPath))
            .Select(file => (file.WopRelPath, file.FullPath, file.Size))
            .ToList();
        string version = DonorPool.DetectClientVersion(root) ?? "unknown";
        var recipe = new RecipeDocument
        {
            RecipeId = $"online_{version}",
            WopVersion = $"{L.T("core.compat.client.kind_online")} {version}",
            EngineVersion = version,
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            Files = await HashRecipeFilesAsync(candidates, maxParallelism, progress, ct).ConfigureAwait(false)
        };
        SaveComparisonManifest(recipe, Path.GetFullPath(outputPath), ct);
        return recipe;
    }

    private static void SaveComparisonManifest(RecipeDocument recipe, string fullPath, CancellationToken ct)
    {
        ValidateComparisonManifest(recipe);
        string tempPath = Path.Combine(Path.GetDirectoryName(fullPath)!, $".{Guid.NewGuid():N}.wtrecipe.br");
        try
        {
            ct.ThrowIfCancellationRequested();
            SaveCompressed(recipe, tempPath);
            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }

    }

    internal static RecipeDocument LoadComparisonManifest(string path)
    {
        var recipe = LoadAny(path);
        ValidateComparisonManifest(recipe);
        return recipe;
    }

    private static void ValidateComparisonManifest(RecipeDocument recipe)
    {
        if (recipe.SchemaVersion != 1 || recipe.Files is not { Count: > 0 }
            || string.IsNullOrWhiteSpace(recipe.RecipeId) || string.IsNullOrWhiteSpace(recipe.WopVersion))
            throw new InvalidDataException(L.T("core.err.manifest_missing_fields"));

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        foreach (var file in recipe.Files)
        {
            if (file == null || string.IsNullOrWhiteSpace(file.RelPath) || file.Size < 0
                || file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidDataException(L.T("core.err.manifest_invalid_entries"));

            if (file.RelPath.Contains('\\') || file.RelPath.Contains(':')
                || file.RelPath.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')
                    || part.IndexOfAny(invalidFileNameChars) >= 0))
                throw new InvalidDataException(L.F("core.err.manifest_invalid_relpath", file.RelPath));

            if (!paths.Add(file.RelPath))
                throw new InvalidDataException(L.F("core.err.manifest_duplicate_path", file.RelPath));
        }
    }

    public static RecipeDocument LoadAny(string path, string? password = null)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".br")
        {
            using var fs = File.OpenRead(path);
            return LoadCompressedStream(fs);
        }
        if (ext == ".sha256" || ext == ".txt")
        {
            return ImportSha256SumFile(path);
        }
        if (WtPackVolumeResolver.IsWtPackOrVolumePath(path))
        {
            using var reader = WtPackReader.Open(path, password);
            var list = reader.GetEmbeddedRecipes();
            if (list.Count == 0)
                throw new InvalidDataException(L.F("core.err.pack_no_recipe", path));
            return list[0];
        }
        string json = File.ReadAllText(path, Encoding.UTF8);
        return JsonSerializer.Deserialize<RecipeDocument>(json, JsonOptions)
            ?? throw new InvalidDataException(L.F("core.err.recipe_json_parse", path));
    }

    public static RecipeDocument LoadCompressedStream(Stream stream)
    {
        using var br = new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true);
        return JsonSerializer.Deserialize<RecipeDocument>(br, CompactJsonOptions)
            ?? throw new InvalidDataException(L.T("core.err.recipe_br_parse"));
    }

    /// <summary>Loads any .wtrecipe.br embedded as resources in an assembly (e.g. WtSynth.Gui).</summary>
    public static List<RecipeDocument> LoadEmbeddedFromAssembly(Assembly assembly)
    {
        var recipes = new List<RecipeDocument>();
        foreach (string name in assembly.GetManifestResourceNames())
        {
            if (!name.EndsWith(".wtrecipe.br", StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream == null) continue;
            recipes.Add(LoadCompressedStream(stream));
        }
        return recipes.OrderBy(r => r.WopVersion, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Export standard sha256sum compatible file: &lt;sha256&gt;  &lt;relPath&gt;</summary>
    public static void ExportSha256SumFile(RecipeDocument recipe, string path, bool includeOptional = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
        sw.WriteLine($"# WtSynth SHA-256 Manifest | WOP {recipe.WopVersion} | Engine {recipe.EngineVersion} | Files: {recipe.Files.Count}");
        foreach (var f in recipe.Files.OrderBy(x => x.RelPath, StringComparer.OrdinalIgnoreCase))
        {
            if (!includeOptional && Classification.ResolveEffectiveClassification(f).Role == FileRole.OptionalDlc) continue;
            sw.WriteLine($"{f.Sha256}  {f.RelPath}");
        }
    }

    /// <summary>Import standard sha256sum text list as a verifiable RecipeDocument.</summary>
    public static RecipeDocument ImportSha256SumFile(string path)
    {
        var doc = new RecipeDocument
        {
            RecipeId = Path.GetFileNameWithoutExtension(path),
            WopVersion = Path.GetFileNameWithoutExtension(path),
            EngineVersion = "external-sha256",
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            SourceDescription = $"Imported from {Path.GetFileName(path)}"
        };

        foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            // Format: <64-hex>  <path>  or  <64-hex> *<path>
            int sep = line.IndexOfAny([' ', '\t']);
            if (sep != 64) continue;
            string hex = line[..64].ToLowerInvariant();
            string rel = line[(sep + 1)..].Trim().TrimStart('*').Replace('\\', '/');
            if (string.IsNullOrEmpty(rel)) continue;
            var (role, optGroup) = Classification.ClassifyWopFile(rel);
            doc.Files.Add(new RecipeFileEntry
            {
                RelPath = rel,
                Size = -1, // Unknown in plain sha256sum format; verifier handles Size < 0 gracefully
                QuickHash = "",
                Sha256 = hex,
                Role = role,
                OptionalGroup = optGroup
            });
        }
        return doc;
    }

    /// <summary>Scans a golden WOP directory and builds a full SHA-256 RecipeDocument.</summary>
    public static async Task<RecipeDocument> IngestOfflineDirectoryAsync(
        string wopRootDir,
        string? wopVersionOverride = null,
        bool includePersonalSaves = false,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        string root = Path.GetFullPath(wopRootDir);
        if (!Directory.Exists(Path.Combine(root, "client")))
            throw new DirectoryNotFoundException(L.F("core.err.wop_client_missing", root));

        string engineVer = "unknown";
        string wopVer = wopVersionOverride ?? "0.9.5";
        var metadata = new Dictionary<string, string>();

        string buildJsonPath = Path.Combine(root, "data", "client-build.json");
        if (File.Exists(buildJsonPath))
        {
            try
            {
                using var jdoc = JsonDocument.Parse(await File.ReadAllTextAsync(buildJsonPath, ct));
                var r = jdoc.RootElement;
                if (r.TryGetProperty("clientVersion", out var cv) && cv.GetString() is string cvs)
                    engineVer = cvs;
                if (wopVersionOverride == null && r.TryGetProperty("displayVersion", out var dv) && dv.GetString() is string dvs)
                    wopVer = dvs;
                foreach (string key in new[] { "patchedSHA256", "guiSHA256", "acesSHA256", "gameSHA256", "charSHA256", "cefHelperSHA256" })
                {
                    if (r.TryGetProperty(key, out var val) && val.GetString() is string s)
                        metadata[key] = s;
                }
            }
            catch { }
        }

        // Enumerate candidate files cleanly
        var candidates = new List<(string RelPosix, string FullPath, long Size)>();
        EnumerateWopFiles(root, root, includePersonalSaves, candidates);

        string cleanSlug = wopVer.StartsWith("WOP ", StringComparison.OrdinalIgnoreCase)
            ? wopVer[4..].Trim().Replace(' ', '_').ToLowerInvariant()
            : wopVer.Replace(' ', '_').ToLowerInvariant();
        return new RecipeDocument
        {
            SchemaVersion = 1,
            RecipeId = $"wop_{cleanSlug}_{engineVer}",
            WopVersion = wopVer,
            EngineVersion = engineVer,
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            SourceDescription = $"Ingested from {Path.GetFileName(root)}",
            Metadata = metadata,
            Files = await HashRecipeFilesAsync(candidates, maxParallelism, progress, ct).ConfigureAwait(false)
        };
    }

    private static async Task<List<RecipeFileEntry>> HashRecipeFilesAsync(
        List<(string RelPosix, string FullPath, long Size)> candidates,
        int maxParallelism,
        IProgress<ProgressUpdate>? progress,
        CancellationToken ct)
    {
        candidates.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelPosix, b.RelPosix));

        long totalBytes = candidates.Sum(c => c.Size);
        int totalCount = candidates.Count;
        int done = 0;
        long bytesDone = 0;

        var entries = new RecipeFileEntry[totalCount];
        int degree = maxParallelism > 0 ? maxParallelism : Math.Clamp(Environment.ProcessorCount, 4, 12);

        await Parallel.ForEachAsync(
            Enumerable.Range(0, totalCount),
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
            (idx, _) =>
            {
                var (rel, fullPath, size) = candidates[idx];
                var (qHash, sha) = Hashing.ComputeBoth(fullPath, size);
                var (role, optGroup) = Classification.ClassifyWopFile(rel);
                entries[idx] = new RecipeFileEntry
                {
                    RelPath = rel,
                    Size = size,
                    QuickHash = qHash,
                    Sha256 = sha,
                    Role = role,
                    OptionalGroup = optGroup
                };

                int c = Interlocked.Increment(ref done);
                long b = Interlocked.Add(ref bytesDone, size);
                if (c % 50 == 0 || c == totalCount)
                {
                    progress?.Report(new ProgressUpdate("ingest", c, totalCount, b, totalBytes, rel));
                }
                return ValueTask.CompletedTask;
            });

        return entries.ToList();
    }

    private static void EnumerateWopFiles(
        string root,
        string currentDir,
        bool includePersonalSaves,
        List<(string RelPosix, string FullPath, long Size)> output)
    {
        foreach (string file in Directory.EnumerateFiles(currentDir))
        {
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (IsStandaloneRecipePath(rel)) continue;
            if (Classification.ShouldExcludeDuringIngest(rel, includePersonalSaves)) continue;
            var fi = new FileInfo(file);
            output.Add((rel, file, fi.Length));
        }

        foreach (string dir in Directory.EnumerateDirectories(currentDir))
        {
            string relDir = Path.GetRelativePath(root, dir).Replace('\\', '/');
            if (Classification.ShouldSkipWopDirectory(relDir, includePersonalSaves)) continue;

            EnumerateWopFiles(root, dir, includePersonalSaves, output);
        }
    }
}
