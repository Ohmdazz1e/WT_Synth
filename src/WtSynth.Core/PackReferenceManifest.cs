namespace WtSynth.Core;

internal sealed class PackReferenceManifest(RecipeDocument recipe)
{
    private readonly Dictionary<string, RecipeFileEntry> _files =
        recipe.Files.ToDictionary(entry => entry.RelPath, StringComparer.OrdinalIgnoreCase);

    public bool HasRelPath(string relPath) => _files.ContainsKey(relPath);

    public bool Matches(RecipeFileEntry entry) =>
        _files.TryGetValue(entry.RelPath, out var reference)
        && reference.Size == entry.Size
        && reference.Sha256.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase);

    public static async Task<List<PackReferenceManifest>> LoadAllAsync(
        IReadOnlyList<string>? paths, ReuseMode reuseMode, CancellationToken ct)
    {
        if (paths is not { Count: > 0 } || reuseMode == ReuseMode.AbsoluteCompatibilityStandalone)
            return [];

        return await Task.Run(() =>
        {
            var manifests = new List<PackReferenceManifest>(paths.Count);
            foreach (string path in paths)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    manifests.Add(new PackReferenceManifest(RecipeSerializer.LoadComparisonManifest(path)));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                    or System.Text.Json.JsonException or ArgumentException)
                {
                    throw new InvalidDataException(L.F("core.err.read_ref_manifest", path, ex.Message), ex);
                }
            }
            return manifests;
        }, ct).ConfigureAwait(false);
    }
}
