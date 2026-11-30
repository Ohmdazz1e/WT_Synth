namespace WtSynth.Core;

public enum ObjectCodec : byte
{
    Store = 0,
    Brotli = 1
}

public sealed class PackedObjectEntry
{
    public string Sha256 { get; set; } = "";
    public long Offset { get; set; }
    public long CompressedSize { get; set; }
    public long RawSize { get; set; }
    public ObjectCodec Codec { get; set; }
}

/// <summary>
/// Unified CAS object provider abstraction.
/// Today backed by local .wtpack single-package archive; tomorrow effortlessly backed by
/// HttpObjectProvider (Cloudflare R2 / OSS / static CDN) without changing Recipe or Synthesizer.
/// </summary>
public interface IObjectProvider : IDisposable
{
    string ProviderName { get; }
    bool Contains(string sha256);
    bool TryGetObjectInfo(string sha256, out PackedObjectEntry? entry);
    IReadOnlyList<RecipeDocument> GetEmbeddedRecipes();
    Task ExtractObjectToFileAsync(string sha256, string destinationPath, bool verifySha256 = true, CancellationToken ct = default);
}

/// <summary>
/// Empty provider used when planning/verifying without an offline .wtpack archive.
/// </summary>
public sealed class NullObjectProvider : IObjectProvider
{
    public static readonly NullObjectProvider Instance = new();
    public string ProviderName => "none";
    public bool Contains(string sha256) => false;
    public bool TryGetObjectInfo(string sha256, out PackedObjectEntry? entry) { entry = null; return false; }
    public IReadOnlyList<RecipeDocument> GetEmbeddedRecipes() => Array.Empty<RecipeDocument>();
    public Task ExtractObjectToFileAsync(string sha256, string destinationPath, bool verifySha256 = true, CancellationToken ct = default)
        => throw new InvalidOperationException($"No object provider available for {sha256}");
    public void Dispose() { }
}
