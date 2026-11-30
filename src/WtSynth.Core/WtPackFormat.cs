using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WtSynth.Core;

internal sealed class WtPackFooter
{
    public int FormatVersion { get; set; } = 1;
    public string CreatedAtUtc { get; set; } = "";
    public string Description { get; set; } = "";
    public PackKind PackKind { get; set; } = PackKind.FullOnlineSynthesis;
    public ReuseMode PackReuseMode { get; set; } = ReuseMode.SmallerSizeAllMatching;
    public string? SourceWopVersion { get; set; }
    public string? SourceRecipeId { get; set; }
    public List<string> DeletedPaths { get; set; } = new();
    public List<RecipeDocument> Recipes { get; set; } = new();
    public List<PackedObjectEntry> Objects { get; set; } = new();
}

/// <summary>
/// Streaming writer for .wtpack CAS container (single-file or multi-volume split .wtpack.001/.002/...):
///   [8B Magic: "WTPK\x01\0\0\0"]
///   [Object Payloads...]  (each stored as Brotli Fastest or raw Store if incompressible)
///   [Brotli-compressed JSON Footer (recipes + object offset table)]
///   [8B FooterCompressedLength (LE int64)]
///   [8B EndMagic: "WTPKEND1"]
/// Supports O(1) seek random extraction across single or split volumes without temporary extraction.
/// </summary>
public sealed class WtPackWriter : IDisposable
{
    internal static readonly byte[] StartMagic = [(byte)'W', (byte)'T', (byte)'P', (byte)'K', 1, 0, 0, 0];
    internal static readonly byte[] EndMagic = Encoding.ASCII.GetBytes("WTPKEND1");

    private readonly SegmentedWriteStream _stream;
    private readonly Dictionary<string, PackedObjectEntry> _objects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RecipeDocument> _recipes = new();
    private bool _finalized;

    public WtPackWriter(string outputPath, long maxVolumeBytes = 0, bool keepSingleVolumePlainName = true)
    {
        if (maxVolumeBytes > 0)
        {
            long? fsLimit = FileSystemHelper.GetMaxSingleFileBytes(outputPath);
            if (fsLimit.HasValue && maxVolumeBytes > fsLimit.Value)
            {
                string fmt = FileSystemHelper.GetDriveFormat(outputPath) ?? "当前文件系统";
                throw new InvalidOperationException(
                    $"目标文件系统 ({fmt}) 单文件上限为 {Hashing.FormatBytes(fsLimit.Value)}，所选分卷大小 ({Hashing.FormatBytes(maxVolumeBytes)}) 超出限制，请调小分卷大小（如 3800 MB）。");
            }
        }
        _stream = new SegmentedWriteStream(outputPath, maxVolumeBytes, keepSingleVolumePlainName, 1024 * 1024);
        _stream.Write(StartMagic, 0, StartMagic.Length);
    }

    public int ObjectCount => _objects.Count;
    public long TotalRawBytes => _objects.Values.Sum(o => o.RawSize);
    public long TotalCompressedBytes => _objects.Values.Sum(o => o.CompressedSize);
    public long TotalWrittenBytes => _stream.TotalBytesWritten;
    public string PrimaryOutputPath => _stream.PrimaryOutputPath;
    public IReadOnlyList<string> OutputVolumePaths => _stream.OutputVolumePaths;

    public void AddRecipe(RecipeDocument recipe) => _recipes.Add(recipe);

    public bool ContainsObject(string sha256) => _objects.ContainsKey(sha256);

    /// <summary>
    /// Adds an object payload using pre-compressed bytes or streaming compression.
    /// Automatically falls back to Store if Brotli does not save at least 2%.
    /// </summary>
    public PackedObjectEntry AddFile(string sha256, string sourceFilePath, CompressionLevel level = CompressionLevel.Fastest)
    {
        if (_objects.TryGetValue(sha256, out var existing))
            return existing;

        long rawSize = new FileInfo(sourceFilePath).Length;
        long offset = _stream.Position;

        if (rawSize == 0)
        {
            var emptyEntry = new PackedObjectEntry
            {
                Sha256 = sha256.ToLowerInvariant(),
                Offset = offset,
                CompressedSize = 0,
                RawSize = 0,
                Codec = ObjectCodec.Store
            };
            _objects[emptyEntry.Sha256] = emptyEntry;
            return emptyEntry;
        }

        // For files <= 64MB, test compress in memory to decide Brotli vs Store cleanly
        // For files > 64MB, check extension/compressibility on first 256KB sample first
        bool tryCompress = level != CompressionLevel.NoCompression && ShouldTryCompress(sourceFilePath, rawSize);
        ObjectCodec codec = ObjectCodec.Store;
        long compressedSize;

        if (tryCompress && rawSize <= 64 * 1024 * 1024)
        {
            byte[] rawBytes = File.ReadAllBytes(sourceFilePath);
            using var ms = new MemoryStream(rawBytes.Length);
            using (var br = new BrotliStream(ms, level, leaveOpen: true))
            {
                br.Write(rawBytes, 0, rawBytes.Length);
            }
            if (ms.Length < (long)(rawBytes.Length * 0.98))
            {
                codec = ObjectCodec.Brotli;
                ms.Position = 0;
                ms.CopyTo(_stream);
                compressedSize = ms.Length;
            }
            else
            {
                codec = ObjectCodec.Store;
                _stream.Write(rawBytes, 0, rawBytes.Length);
                compressedSize = rawBytes.Length;
            }
        }
        else if (tryCompress)
        {
            // Stream-compress large compressible file directly
            codec = ObjectCodec.Brotli;
            long startPos = _stream.Position;
            using (var br = new BrotliStream(_stream, level, leaveOpen: true))
            using (var src = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            {
                src.CopyTo(br);
            }
            compressedSize = _stream.Position - startPos;
        }
        else
        {
            codec = ObjectCodec.Store;
            using var src = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
            src.CopyTo(_stream);
            compressedSize = rawSize;
        }

        var entry = new PackedObjectEntry
        {
            Sha256 = sha256.ToLowerInvariant(),
            Offset = offset,
            CompressedSize = compressedSize,
            RawSize = rawSize,
            Codec = codec
        };
        _objects[entry.Sha256] = entry;
        return entry;
    }

    private static bool ShouldTryCompress(string filePath, long rawSize)
    {
        // Already heavily compressed media containers: skip compression on huge ones
        string low = filePath.ToLowerInvariant();
        if (low.EndsWith(".ivf") || low.EndsWith(".ogg") || low.EndsWith(".png") || low.EndsWith(".jpg") || low.EndsWith(".zip") || low.EndsWith(".7z"))
            return false;

        if (rawSize > 64 * 1024 * 1024)
        {
            // Probe first 256KB to see if compressible
            byte[] sample = new byte[256 * 1024];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int r = fs.Read(sample, 0, sample.Length);
            using var ms = new MemoryStream(r);
            using (var br = new BrotliStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                br.Write(sample, 0, r);
            }
            return ms.Length < (long)(r * 0.96);
        }
        return true;
    }

    /// <summary>
    /// Copies an already-packed object directly from an existing WtPackReader without decompressing/recompressing!
    /// Ideal for fast .wtpack-to-.wtpack upgrade/downgrade delta packaging.
    /// </summary>
    public PackedObjectEntry AddRawObjectFromReader(WtPackReader sourceReader, string sha256)
    {
        if (_objects.TryGetValue(sha256, out var existing))
            return existing;

        if (!sourceReader.TryGetObjectInfo(sha256, out var srcObj) || srcObj == null)
            throw new KeyNotFoundException($"Object {sha256} not found in source .wtpack.");

        long offset = _stream.Position;
        sourceReader.CopyRawPayloadTo(sha256, _stream);

        var entry = new PackedObjectEntry
        {
            Sha256 = srcObj.Sha256,
            Offset = offset,
            CompressedSize = srcObj.CompressedSize,
            RawSize = srcObj.RawSize,
            Codec = srcObj.Codec
        };
        _objects[entry.Sha256] = entry;
        return entry;
    }

    public void FinalizePackage(
        string description = "",
        ReuseMode packReuseMode = ReuseMode.SmallerSizeAllMatching,
        PackKind packKind = PackKind.FullOnlineSynthesis,
        string? sourceWopVersion = null,
        string? sourceRecipeId = null,
        IEnumerable<string>? deletedPaths = null)
    {
        if (_finalized) return;
        _finalized = true;

        var footer = new WtPackFooter
        {
            FormatVersion = 1,
            CreatedAtUtc = DateTime.UtcNow.ToString("O"),
            Description = description,
            PackKind = packKind,
            PackReuseMode = packReuseMode,
            SourceWopVersion = sourceWopVersion,
            SourceRecipeId = sourceRecipeId,
            DeletedPaths = deletedPaths?.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() ?? new(),
            Recipes = _recipes,
            Objects = _objects.Values.OrderBy(o => o.Offset).ToList()
        };

        byte[] rawJson = JsonSerializer.SerializeToUtf8Bytes(footer, RecipeSerializer.CompactJsonOptions);
        using var compFooter = new MemoryStream();
        using (var br = new BrotliStream(compFooter, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            br.Write(rawJson, 0, rawJson.Length);
        }

        byte[] footerBytes = compFooter.ToArray();
        _stream.Write(footerBytes, 0, footerBytes.Length);

        byte[] lenBuf = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lenBuf, footerBytes.LongLength);
        _stream.Write(lenBuf, 0, 8);
        _stream.Write(EndMagic, 0, EndMagic.Length);
        _stream.Flush();
        _stream.CompleteAndClose();
    }

    public void Dispose()
    {
        if (!_finalized) FinalizePackage();
        _stream.Dispose();
    }
}

/// <summary>
/// Thread-safe random-access reader for .wtpack archives (single-file, multi-volume split .wtpack.001/.002/...,
/// or Store-compressed .wtpack inside single/split .zip/.zip.001 archives).
/// Implements IObjectProvider so Synthesizer works identically against local .wtpack, split volumes, or future HTTP store.
/// </summary>
public sealed class WtPackReader : IObjectProvider
{
    private readonly WtPackSourceDescriptor _source;
    private readonly WtPackFooter _footer;
    private readonly Dictionary<string, PackedObjectEntry> _index;

    private WtPackReader(WtPackSourceDescriptor source, WtPackFooter footer)
    {
        _source = source;
        _footer = footer;
        _index = footer.Objects.ToDictionary(o => o.Sha256, StringComparer.OrdinalIgnoreCase);
    }

    public string ProviderName => _source.IsMultiVolume
        ? $"{Path.GetFileName(_source.DisplayPath)} ({_source.VolumeCount} 卷)"
        : Path.GetFileName(_source.DisplayPath);
    public string PackagePath => _source.DisplayPath;
    public WtPackSourceDescriptor SourceDescriptor => _source;
    public int VolumeCount => _source.VolumeCount;
    public bool IsMultiVolume => _source.IsMultiVolume;
    public WtPackBackingKind BackingKind => _source.BackingKind;
    public IReadOnlyList<string> VolumePaths => _source.Segments.Select(s => s.FilePath).ToList();
    public int ObjectCount => _index.Count;
    public long PackageFileSize => _source.LogicalLength;
    public string Description => _footer.Description;
    public string CreatedAtUtc => _footer.CreatedAtUtc;
    public PackKind PackKind => _footer.PackKind;
    public ReuseMode PackReuseMode => _footer.PackReuseMode;
    public string? SourceWopVersion => _footer.SourceWopVersion;
    public string? SourceRecipeId => _footer.SourceRecipeId;
    public IReadOnlyList<string> DeletedPaths => _footer.DeletedPaths;

    internal void CopyRawPayloadTo(string sha256, Stream destination)
    {
        if (!_index.TryGetValue(sha256, out var obj))
            throw new KeyNotFoundException($"Object {sha256} not found in {_source.DisplayPath}");

        using var pkg = new SegmentedReadStream(_source, useAsync: false, bufferSize: 256 * 1024);
        pkg.Seek(obj.Offset, SeekOrigin.Begin);
        using var slice = new BoundedReadStream(pkg, obj.CompressedSize);
        slice.CopyTo(destination, 256 * 1024);
    }

    public static WtPackReader Open(string packagePath)
    {
        var source = WtPackVolumeResolver.Resolve(packagePath);
        using var fs = new SegmentedReadStream(source, useAsync: false, bufferSize: 64 * 1024);
        if (fs.Length < 24)
            throw new InvalidDataException($"无效的 .wtpack 文件（体积过小）：{source.DisplayPath}");

        byte[] start = new byte[8];
        fs.ReadExactly(start);
        if (!start.AsSpan().SequenceEqual(WtPackWriter.StartMagic))
            throw new InvalidDataException($"无效的 .wtpack 文件头标识：{source.DisplayPath}");

        fs.Seek(-16, SeekOrigin.End);
        byte[] trailer = new byte[16];
        fs.ReadExactly(trailer);
        if (!trailer.AsSpan(8, 8).SequenceEqual(WtPackWriter.EndMagic))
        {
            string volHint = source.IsMultiVolume
                ? $"（当前仅检测到 {source.VolumeCount} 个分卷，末尾分卷为 {Path.GetFileName(source.Segments[^1].FilePath)}，请确认所有分卷完整且位于同一目录）"
                : "（文件可能被截断或损坏）";
            throw new InvalidDataException($"未找到 .wtpack 结束标识 WTPKEND1{volHint}：{source.DisplayPath}");
        }

        long footerLen = BinaryPrimitives.ReadInt64LittleEndian(trailer.AsSpan(0, 8));
        long footerPos = fs.Length - 16 - footerLen;
        if (footerLen <= 0 || footerPos < 8)
            throw new InvalidDataException($"损坏的 .wtpack 索引表长度：{footerLen}");

        fs.Seek(footerPos, SeekOrigin.Begin);
        byte[] footerBytes = new byte[footerLen];
        fs.ReadExactly(footerBytes);

        using var ms = new MemoryStream(footerBytes);
        using var br = new BrotliStream(ms, CompressionMode.Decompress);
        var footer = JsonSerializer.Deserialize<WtPackFooter>(br, RecipeSerializer.CompactJsonOptions)
            ?? throw new InvalidDataException("无法反序列化 .wtpack 索引表。");

        return new WtPackReader(source, footer);
    }

    public bool Contains(string sha256) => _index.ContainsKey(sha256);

    public bool TryGetObjectInfo(string sha256, out PackedObjectEntry? entry)
        => _index.TryGetValue(sha256, out entry);

    public IReadOnlyList<RecipeDocument> GetEmbeddedRecipes() => _footer.Recipes;

    public async Task ExtractObjectToFileAsync(
        string sha256,
        string destinationPath,
        bool verifySha256 = true,
        CancellationToken ct = default)
    {
        if (!_index.TryGetValue(sha256, out var obj))
            throw new KeyNotFoundException($"Object {sha256} not found in {_source.DisplayPath}");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        string tempPath = destinationPath + ".wtsynth.tmp";

        try
        {
            using (var pkg = new SegmentedReadStream(_source, useAsync: true, bufferSize: 256 * 1024))
            {
                pkg.Seek(obj.Offset, SeekOrigin.Begin);
                using var slice = new BoundedReadStream(pkg, obj.CompressedSize);
                using Stream source = obj.Codec == ObjectCodec.Brotli
                    ? new BrotliStream(slice, CompressionMode.Decompress, leaveOpen: true)
                    : slice;

                using var sha = verifySha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous))
                {
                    byte[] buf = new byte[256 * 1024];
                    int read;
                    while ((read = await source.ReadAsync(buf, ct)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, read), ct);
                        sha?.AppendData(buf.AsSpan(0, read));
                    }
                }

                if (sha != null)
                {
                    string actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                    if (!actual.Equals(obj.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"SHA-256 verification failed extracting {obj.Sha256}: got {actual}");
                }
            }

            if (File.Exists(destinationPath))
            {
                File.SetAttributes(destinationPath, FileAttributes.Normal);
                File.Delete(destinationPath);
            }
            File.Move(tempPath, destinationPath);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    public void Dispose() { }
}

/// <summary>
/// Future-ready HTTP CAS ObjectProvider (Cloudflare R2 / OSS / static CDN).
/// Layout: &lt;baseUrl&gt;/objects/&lt;2hex&gt;/&lt;sha256&gt;.br (Brotli) or .raw
/// </summary>
public sealed class HttpObjectProvider : IObjectProvider
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly Dictionary<string, PackedObjectEntry> _remoteIndex;
    private readonly List<RecipeDocument> _recipes;

    public HttpObjectProvider(string baseUrl, IEnumerable<PackedObjectEntry> remoteIndex, IEnumerable<RecipeDocument>? recipes = null, HttpClient? httpClient = null)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _http = httpClient ?? new HttpClient();
        _remoteIndex = remoteIndex.ToDictionary(o => o.Sha256, StringComparer.OrdinalIgnoreCase);
        _recipes = recipes?.ToList() ?? new List<RecipeDocument>();
    }

    public string ProviderName => _baseUrl;
    public bool Contains(string sha256) => _remoteIndex.ContainsKey(sha256);
    public bool TryGetObjectInfo(string sha256, out PackedObjectEntry? entry) => _remoteIndex.TryGetValue(sha256, out entry);
    public IReadOnlyList<RecipeDocument> GetEmbeddedRecipes() => _recipes;

    public async Task ExtractObjectToFileAsync(string sha256, string destinationPath, bool verifySha256 = true, CancellationToken ct = default)
    {
        if (!_remoteIndex.TryGetValue(sha256, out var obj))
            throw new KeyNotFoundException($"Remote object {sha256} not in index.");

        string ext = obj.Codec == ObjectCodec.Brotli ? ".br" : ".raw";
        string url = $"{_baseUrl}/objects/{obj.Sha256[..2]}/{obj.Sha256}{ext}";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        string tempPath = destinationPath + ".wtsynth.tmp";

        try
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            await using Stream source = obj.Codec == ObjectCodec.Brotli
                ? new BrotliStream(netStream, CompressionMode.Decompress, leaveOpen: true)
                : netStream;

            using var sha = verifySha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous))
            {
                byte[] buf = new byte[256 * 1024];
                int read;
                while ((read = await source.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct);
                    sha?.AppendData(buf.AsSpan(0, read));
                }
            }

            if (sha != null)
            {
                string actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (!actual.Equals(obj.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Remote SHA-256 mismatch for {obj.Sha256}: got {actual}");
            }

            if (File.Exists(destinationPath))
            {
                File.SetAttributes(destinationPath, FileAttributes.Normal);
                File.Delete(destinationPath);
            }
            File.Move(tempPath, destinationPath);
        }
        catch
        {
            if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public void Dispose() => _http.Dispose();
}

internal sealed class BoundedReadStream : Stream
{
    private readonly Stream _inner;
    private long _remaining;

    public BoundedReadStream(Stream inner, long length)
    {
        _inner = inner;
        _remaining = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _remaining;
    public override long Position { get => 0; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_remaining <= 0) return 0;
        int toRead = (int)Math.Min(count, _remaining);
        int read = _inner.Read(buffer, offset, toRead);
        _remaining -= read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining <= 0) return 0;
        int toRead = (int)Math.Min(buffer.Length, _remaining);
        int read = await _inner.ReadAsync(buffer[..toRead], cancellationToken);
        _remaining -= read;
        return read;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
