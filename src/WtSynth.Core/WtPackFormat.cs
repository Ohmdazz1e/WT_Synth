using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace WtSynth.Core;

public sealed class WtPackPasswordException : IOException
{
    public bool PasswordWasEmpty { get; }
    public bool IsPackEncrypted { get; }

    public WtPackPasswordException(string message, bool passwordWasEmpty, bool isPackEncrypted, Exception? innerException = null)
        : base(message, innerException)
    {
        PasswordWasEmpty = passwordWasEmpty;
        IsPackEncrypted = isPackEncrypted;
    }
}

public sealed class WtPackHeaderInfo
{
    public int FormatVersion { get; init; }
    public bool IsEncrypted { get; init; }
    public long PackageFileSize { get; init; }
    public WtPackSourceDescriptor SourceDescriptor { get; init; } = null!;
}

internal static class WtPackCrypto
{
    internal const int HeaderSizeV2 = 64;
    internal const int SaltSize = 32;
    internal const int KeyCheckTagSize = 16;
    internal const int AesKeySize = 32;
    internal const int AesIvSize = 16;
    internal const int GcmNonceSize = 12;
    internal const int GcmTagSize = 16;
    internal const int DefaultKdfIterations = 100_000;
    internal const uint FlagEncrypted = 1u;

    private static readonly byte[] KeyCheckDomain = Encoding.ASCII.GetBytes("WTPK2-KEYCHECK");

    internal static (byte[] EncKey, byte[] AuthKey) DeriveKeys(string password, byte[] salt, int iterations)
    {
        byte[] pwdBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            byte[] derived = Rfc2898DeriveBytes.Pbkdf2(pwdBytes, salt, iterations, HashAlgorithmName.SHA256, 64);
            byte[] encKey = new byte[AesKeySize];
            byte[] authKey = new byte[32];
            Buffer.BlockCopy(derived, 0, encKey, 0, AesKeySize);
            Buffer.BlockCopy(derived, AesKeySize, authKey, 0, 32);
            CryptographicOperations.ZeroMemory(derived);
            return (encKey, authKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwdBytes);
        }
    }

    internal static byte[] ComputeKeyCheckTag(byte[] authKey, byte[] salt)
    {
        byte[] input = new byte[KeyCheckDomain.Length + salt.Length];
        Buffer.BlockCopy(KeyCheckDomain, 0, input, 0, KeyCheckDomain.Length);
        Buffer.BlockCopy(salt, 0, input, KeyCheckDomain.Length, salt.Length);
        byte[] fullMac = HMACSHA256.HashData(authKey, input);
        byte[] tag = new byte[KeyCheckTagSize];
        Buffer.BlockCopy(fullMac, 0, tag, 0, KeyCheckTagSize);
        CryptographicOperations.ZeroMemory(fullMac);
        return tag;
    }

    internal static byte[] EncryptFooterGcm(byte[] plaintext, byte[] encKey, byte[] headerAssociatedData)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(GcmNonceSize);
        byte[] tag = new byte[GcmTagSize];
        byte[] ciphertext = new byte[plaintext.Length];

        using (var gcm = new AesGcm(encKey, GcmTagSize))
        {
            gcm.Encrypt(nonce, plaintext, ciphertext, tag, headerAssociatedData);
        }

        byte[] block = new byte[GcmNonceSize + GcmTagSize + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, block, 0, GcmNonceSize);
        Buffer.BlockCopy(tag, 0, block, GcmNonceSize, GcmTagSize);
        Buffer.BlockCopy(ciphertext, 0, block, GcmNonceSize + GcmTagSize, ciphertext.Length);
        return block;
    }

    internal static byte[] DecryptFooterGcm(byte[] block, byte[] encKey, byte[] headerAssociatedData)
    {
        if (block.Length < GcmNonceSize + GcmTagSize)
            throw new InvalidDataException("损坏的加密 .wtpack 索引块。");

        ReadOnlySpan<byte> nonce = block.AsSpan(0, GcmNonceSize);
        ReadOnlySpan<byte> tag = block.AsSpan(GcmNonceSize, GcmTagSize);
        ReadOnlySpan<byte> ciphertext = block.AsSpan(GcmNonceSize + GcmTagSize);
        byte[] plaintext = new byte[ciphertext.Length];

        using var gcm = new AesGcm(encKey, GcmTagSize);
        gcm.Decrypt(nonce, ciphertext, tag, plaintext, headerAssociatedData);
        return plaintext;
    }
}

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
///   v1 (unencrypted, password empty):
///     [8B Magic: "WTPK\x01\0\0\0"]
///     [Object Payloads...]  (each stored as Brotli Fastest or raw Store if incompressible)
///     [Brotli-compressed JSON Footer (recipes + object offset table)]
///     [8B FooterCompressedLength (LE int64)]
///     [8B EndMagic: "WTPKEND1"]
///   v2 (password-protected, AES-256-CBC payloads + AES-256-GCM footer, PBKDF2-HMAC-SHA256):
///     [64B Header: 8B "WTPK\x02\0\0\0" | 4B Flags | 4B KdfIter | 32B Salt | 16B KeyCheckTag]
///     [Object Payloads...]  (non-empty objects stored as [16B IV + AES-256-CBC(Brotli or Store)])
///     [AES-256-GCM encrypted Brotli-compressed JSON Footer: 12B Nonce | 16B Tag | Ciphertext]
///     [8B FooterBlockLength (LE int64)]
///     [8B EndMagic: "WTPKEND2"]
/// Format v3 has a distinct magic for each encryption mode, reuses the v2 encryption framing,
/// and supports Zstd texture, patch, and segmented delta objects.
/// Supports O(1) seek random extraction across single or split volumes without temporary extraction.
/// </summary>
public sealed class WtPackWriter : IDisposable
{
    internal static readonly byte[] StartMagic = [(byte)'W', (byte)'T', (byte)'P', (byte)'K', 1, 0, 0, 0];
    internal static readonly byte[] StartMagicV2 = [(byte)'W', (byte)'T', (byte)'P', (byte)'K', 2, 0, 0, 0];
    internal static readonly byte[] StartMagicV3 = [(byte)'W', (byte)'T', (byte)'P', (byte)'K', 3, 0, 0, 0];
    internal static readonly byte[] StartMagicV3Encrypted = [(byte)'W', (byte)'T', (byte)'P', (byte)'K', 3, 1, 0, 0];
    internal static readonly byte[] EndMagicV3 = Encoding.ASCII.GetBytes("WTPKEND3");
    internal static readonly byte[] EndMagic = Encoding.ASCII.GetBytes("WTPKEND1");
    internal static readonly byte[] EndMagicV2 = Encoding.ASCII.GetBytes("WTPKEND2");

    private readonly SegmentedWriteStream _stream;
    private readonly Dictionary<string, PackedObjectEntry> _objects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RecipeDocument> _recipes = new();
    private readonly byte[]? _encryptionKey;
    private readonly byte[]? _authKey;
    private readonly byte[]? _headerBytesV2;
    private bool _finalized;
    private readonly int _formatVersion;

    public WtPackWriter(string outputPath, long maxVolumeBytes = 0, bool keepSingleVolumePlainName = true, string? password = null)
        : this(outputPath, maxVolumeBytes, keepSingleVolumePlainName, password, useV3: false)
    {
    }

    internal WtPackWriter(string outputPath, long maxVolumeBytes, bool keepSingleVolumePlainName, string? password, bool useV3)
    {
        _formatVersion = useV3 ? 3 : string.IsNullOrEmpty(password) ? 1 : 2;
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

        if (!string.IsNullOrEmpty(password))
        {
            byte[] salt = RandomNumberGenerator.GetBytes(WtPackCrypto.SaltSize);
            int iterations = WtPackCrypto.DefaultKdfIterations;
            (_encryptionKey, _authKey) = WtPackCrypto.DeriveKeys(password, salt, iterations);
            byte[] keyCheckTag = WtPackCrypto.ComputeKeyCheckTag(_authKey, salt);

            byte[] header = new byte[WtPackCrypto.HeaderSizeV2];
            Buffer.BlockCopy(useV3 ? StartMagicV3Encrypted : StartMagicV2, 0, header, 0, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), WtPackCrypto.FlagEncrypted);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12, 4), iterations);
            Buffer.BlockCopy(salt, 0, header, 16, WtPackCrypto.SaltSize);
            Buffer.BlockCopy(keyCheckTag, 0, header, 48, WtPackCrypto.KeyCheckTagSize);

            _headerBytesV2 = header;
            _stream.Write(header, 0, header.Length);
        }
        else
        {
            _stream.Write(useV3 ? StartMagicV3 : StartMagic, 0, StartMagic.Length);
        }
    }

    public bool IsEncrypted => _encryptionKey != null;
    public int ObjectCount => _objects.Count;
    public long TotalRawBytes => _objects.Values.Sum(o => o.RawSize);
    public long TotalCompressedBytes => _objects.Values.Sum(o => o.CompressedSize);
    public long TotalWrittenBytes => _stream.TotalBytesWritten;
    public string PrimaryOutputPath => _stream.PrimaryOutputPath;
    public IReadOnlyList<string> OutputVolumePaths => _stream.OutputVolumePaths;

    public void AddRecipe(RecipeDocument recipe) => _recipes.Add(recipe);

    public bool ContainsObject(string sha256) => _objects.ContainsKey(sha256);

    private long WriteObjectStream(Action<Stream> writeInnerPayload)
    {
        long startPos = _stream.Position;
        if (_encryptionKey == null)
        {
            writeInnerPayload(_stream);
            return _stream.Position - startPos;
        }

        byte[] iv = RandomNumberGenerator.GetBytes(WtPackCrypto.AesIvSize);
        _stream.Write(iv, 0, iv.Length);

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = _encryptionKey;
        aes.IV = iv;

        using var encryptor = aes.CreateEncryptor();
        using (var crypto = new CryptoStream(_stream, encryptor, CryptoStreamMode.Write, leaveOpen: true))
        {
            writeInnerPayload(crypto);
            crypto.FlushFinalBlock();
        }
        return _stream.Position - startPos;
    }

    public const int InMemoryCompressThresholdBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Pre-compressed or pre-probed payload produced on worker threads and consumed sequentially
    /// by WtPackWriter to enable multi-core parallel compression with deterministic archive layout.
    /// </summary>
    public sealed class PreparedPackObject : IDisposable
    {
        public required string Sha256 { get; init; }
        public required string SourceFilePath { get; init; }
        public required long RawSize { get; init; }
        public required ObjectCodec Codec { get; init; }
        public required CompressionLevel CompressionLevel { get; init; }
        public byte[]? PooledBuffer { get; private set; }
        public int PayloadLength { get; init; }
        public bool StreamFromDisk { get; init; }

        internal PreparedPackObject(byte[]? pooledBuffer)
        {
            PooledBuffer = pooledBuffer;
        }

        public void Dispose()
        {
            var buf = Interlocked.Exchange(ref _disposedBuffer, null);
            if (buf != null)
            {
                PooledBuffer = null;
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private byte[]? _disposedBuffer;
        internal void AttachPooledBuffer(byte[] buf)
        {
            PooledBuffer = buf;
            _disposedBuffer = buf;
        }
    }

    /// <summary>
    /// Thread-safe worker method: reads and compresses files &lt;= 64 MB off the writer thread
    /// (falling back to Store if Brotli saves &lt; 2%), or probes compressibility for files &gt; 64 MB
    /// so they can be streamed directly without excessive RAM usage.
    /// </summary>
    public static PreparedPackObject PrepareFileForPack(
        string sha256,
        string sourceFilePath,
        CompressionLevel level = CompressionLevel.Fastest,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string normSha = sha256.ToLowerInvariant();
        long rawSize = new FileInfo(sourceFilePath).Length;

        if (rawSize == 0)
        {
            return new PreparedPackObject(null)
            {
                Sha256 = normSha,
                SourceFilePath = sourceFilePath,
                RawSize = 0,
                Codec = ObjectCodec.Store,
                CompressionLevel = level,
                PayloadLength = 0,
                StreamFromDisk = false
            };
        }

        bool tryCompress = level != CompressionLevel.NoCompression && ShouldTryCompress(sourceFilePath, rawSize);
        if (rawSize > InMemoryCompressThresholdBytes)
        {
            return new PreparedPackObject(null)
            {
                Sha256 = normSha,
                SourceFilePath = sourceFilePath,
                RawSize = rawSize,
                Codec = tryCompress ? ObjectCodec.Brotli : ObjectCodec.Store,
                CompressionLevel = level,
                PayloadLength = 0,
                StreamFromDisk = true
            };
        }

        int rawLen = (int)rawSize;
        byte[] rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
        bool ownershipTransferred = false;
        try
        {
            using (var fs = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, Math.Min(rawLen, 256 * 1024), FileOptions.SequentialScan))
            {
                int totalRead = 0;
                while (totalRead < rawLen)
                {
                    ct.ThrowIfCancellationRequested();
                    int r = fs.Read(rawBuf, totalRead, rawLen - totalRead);
                    if (r <= 0) break;
                    totalRead += r;
                }
                rawLen = totalRead;
            }

            if (tryCompress && rawLen > 0)
            {
                using var ms = new MemoryStream(Math.Min(rawLen, 1024 * 1024));
                using (var br = new BrotliStream(ms, level, leaveOpen: true))
                {
                    br.Write(rawBuf, 0, rawLen);
                }

                if (ms.Length < (long)(rawLen * 0.98))
                {
                    int compLen = (int)ms.Length;
                    byte[] compBuf = ArrayPool<byte>.Shared.Rent(compLen);
                    try
                    {
                        ms.Position = 0;
                        ms.ReadExactly(compBuf, 0, compLen);
                        var prepared = new PreparedPackObject(null)
                        {
                            Sha256 = normSha,
                            SourceFilePath = sourceFilePath,
                            RawSize = rawLen,
                            Codec = ObjectCodec.Brotli,
                            CompressionLevel = level,
                            PayloadLength = compLen,
                            StreamFromDisk = false
                        };
                        prepared.AttachPooledBuffer(compBuf);
                        return prepared;
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(compBuf);
                        throw;
                    }
                }
            }

            var storePrepared = new PreparedPackObject(null)
            {
                Sha256 = normSha,
                SourceFilePath = sourceFilePath,
                RawSize = rawLen,
                Codec = ObjectCodec.Store,
                CompressionLevel = level,
                PayloadLength = rawLen,
                StreamFromDisk = false
            };
            storePrepared.AttachPooledBuffer(rawBuf);
            ownershipTransferred = true;
            return storePrepared;
        }
        finally
        {
            if (!ownershipTransferred)
                ArrayPool<byte>.Shared.Return(rawBuf);
        }
    }

    /// <summary>
    /// Writes a pre-compressed / pre-probed object into the archive sequentially.
    /// </summary>
    public PackedObjectEntry AddPreparedObject(PreparedPackObject prepared)
    {
        if (_objects.TryGetValue(prepared.Sha256, out var existing))
            return existing;

        long offset = _stream.Position;
        if (prepared.RawSize == 0)
        {
            var emptyEntry = new PackedObjectEntry
            {
                Sha256 = prepared.Sha256,
                Offset = offset,
                CompressedSize = 0,
                RawSize = 0,
                Codec = ObjectCodec.Store
            };
            _objects[emptyEntry.Sha256] = emptyEntry;
            return emptyEntry;
        }

        long compressedSize;
        if (!prepared.StreamFromDisk && prepared.PooledBuffer != null)
        {
            byte[] payload = prepared.PooledBuffer;
            int payloadLen = prepared.PayloadLength;
            compressedSize = WriteObjectStream(dst => dst.Write(payload, 0, payloadLen));
        }
        else if (prepared.Codec == ObjectCodec.Brotli)
        {
            compressedSize = WriteObjectStream(dst =>
            {
                using var br = new BrotliStream(dst, prepared.CompressionLevel, leaveOpen: true);
                using var src = new FileStream(prepared.SourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
                CopyStreamPooled(src, br, 1024 * 1024);
            });
        }
        else
        {
            compressedSize = WriteObjectStream(dst =>
            {
                using var src = new FileStream(prepared.SourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
                CopyStreamPooled(src, dst, 1024 * 1024);
            });
        }

        var entry = new PackedObjectEntry
        {
            Sha256 = prepared.Sha256,
            Offset = offset,
            CompressedSize = compressedSize,
            RawSize = prepared.RawSize,
            Codec = prepared.Codec
        };
        _objects[entry.Sha256] = entry;
        return entry;
    }

    /// <summary>
    /// Compresses multiple files in parallel across CPU cores using a bounded-memory pipeline,
    /// then writes them sequentially in deterministic order to this WtPackWriter.
    /// </summary>
    public async Task AddFilesParallelAsync(
        IReadOnlyList<(string Sha256, string SourceFilePath, long Size, string SampleRelPath)> items,
        CompressionLevel level,
        string progressPhase,
        IProgress<ProgressUpdate>? progress = null,
        int maxParallelism = 0,
        CancellationToken ct = default)
        => await AddFilesParallelAsync(items, level, progressPhase, progress, maxParallelism, ct, findBase: null);

    internal async Task AddFilesParallelAsync(
        IReadOnlyList<(string Sha256, string SourceFilePath, long Size, string SampleRelPath)> items,
        CompressionLevel level, string progressPhase, IProgress<ProgressUpdate>? progress, int maxParallelism,
        CancellationToken ct, Func<string, (PackDeltaBase Base, string Path)?>? findBase)
    {
        if (items.Count == 0) return;

        int degree = maxParallelism > 0 ? maxParallelism : Math.Clamp(Environment.ProcessorCount, 2, 8);
        long totalRaw = items.Sum(x => x.Size);
        long rawDone = 0;
        int countDone = 0;

        // Bound both queued item count and concurrent workers to keep memory footprint well-controlled
        int channelCapacity = Math.Max(4, degree * 2);
        var channel = Channel.CreateBounded<(Task<PreparedPackObject> Task, long Size, string SampleRelPath)>(
            new BoundedChannelOptions(channelCapacity)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });

        using var workerSlots = new SemaphoreSlim(degree, degree);
        // Byte budget (256 MB) for in-memory compressed buffers so concurrent medium/large files never spike RAM
        // Reserve headroom for the serial v3 encoder while workers hold legacy payloads.
        int budgetUnitsTotal = _formatVersion == 3 ? 128 : 256;
        using var memBudget = new SemaphoreSlim(budgetUnitsTotal, budgetUnitsTotal);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken linkedCt = linkedCts.Token;
        var seen = _objects.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        static int EstimateBudgetUnits(long size)
        {
            if (size <= 0 || size > InMemoryCompressThresholdBytes) return 1;
            return Math.Clamp((int)((size + (1024 * 1024 - 1)) / (1024 * 1024)), 1, 64);
        }

        Task producer = Task.Run(async () =>
        {
            try
            {
                foreach (var item in items)
                {
                    linkedCt.ThrowIfCancellationRequested();
                    if (!seen.Add(item.Sha256))
                        continue;

                    int units = EstimateBudgetUnits(item.Size);
                    for (int u = 0; u < units; u++)
                        await memBudget.WaitAsync(linkedCt);

                    await workerSlots.WaitAsync(linkedCt);

                    var capturedItem = item;
                    int capturedUnits = units;
                    Task<PreparedPackObject> prepTask = Task.Run(() =>
                    {
                        try
                        {
                            return PrepareFileForPack(capturedItem.Sha256, capturedItem.SourceFilePath, level, linkedCt);
                        }
                        catch
                        {
                            memBudget.Release(capturedUnits);
                            throw;
                        }
                        finally
                        {
                            workerSlots.Release();
                        }
                    }, CancellationToken.None);

                    try
                    {
                        await channel.Writer.WriteAsync((prepTask, capturedItem.Size, capturedItem.SampleRelPath), linkedCt);
                    }
                    catch
                    {
                        try
                        {
                            using var abandoned = await prepTask;
                            memBudget.Release(capturedUnits);
                        }
                        catch { }
                        throw;
                    }
                }
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        Exception? consumerError = null;
        try
        {
            await foreach (var (prepTask, size, sampleRel) in channel.Reader.ReadAllAsync(ct))
            {
                int units = EstimateBudgetUnits(size);
                using var prepared = await prepTask;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (_formatVersion < 3 || level == CompressionLevel.NoCompression
                        || !TryAddOptimized(prepared, sampleRel, findBase, ct))
                        AddPreparedObject(prepared);
                }
                finally
                {
                    prepared.Dispose();
                    memBudget.Release(units);
                }

                countDone++;
                rawDone += size;
                if (countDone % 25 == 0 || countDone == items.Count || size >= 10 * 1024 * 1024)
                {
                    progress?.Report(new ProgressUpdate(progressPhase, countDone, items.Count, rawDone, totalRaw, sampleRel));
                }
            }
            await producer;
        }
        catch (Exception ex)
        {
            consumerError = ex;
            linkedCts.Cancel();
            // Drain any already-queued tasks so rented ArrayPool buffers are cleanly returned
            while (channel.Reader.TryRead(out var leftover))
            {
                int units = EstimateBudgetUnits(leftover.Size);
                try
                {
                    using var p = await leftover.Task;
                    memBudget.Release(units);
                }
                catch { }
            }
            try { await producer; } catch { }
            throw;
        }
        finally
        {
            if (consumerError != null)
                linkedCts.Cancel();
        }
    }

    private bool TryAddOptimized(PreparedPackObject prepared, string relPath,
        Func<string, (PackDeltaBase Base, string Path)?>? findBase, CancellationToken ct)
    {
        if (prepared.RawSize == 0) return false;
        if (WtPackCompression.IsMap(relPath))
        {
            using var input = File.OpenRead(prepared.SourceFilePath);
            var ranges = WtPackCompression.FindTextures(input, ct);
            if (ranges.Length == 0) return false;
            using var encoded = CreateCandidateFile();
            WtPackCompression.EncodeTextures(input, encoded, ranges, ct);
            long candidateSize = encoded.Length + 128 + 32 * ranges.Length;
            if (candidateSize >= IndependentSize(input, prepared, candidateSize, ct)) return false;
            CheckSource(input, prepared, ct);
            encoded.Position = 0;
            AddOptimized(prepared, ObjectCodec.ZstdTexture, ranges, null,
                dst => CopyStreamPooled(encoded, dst, 128 * 1024, ct));
            return true;
        }

        if (!WtPackCompression.CanEncodeDelta(relPath, prepared.RawSize)
            || findBase?.Invoke(relPath) is not { } basis) return false;
        using var target = File.OpenRead(prepared.SourceFilePath);
        long metadataSize = 256L + basis.Base.RelPath.Length * 4L;
        if (WtPackCompression.IsSegmentDeltaPath(relPath))
        {
            long upperBound = (long)((prepared.StreamFromDisk ? prepared.RawSize : prepared.PayloadLength) * 0.85)
                - metadataSize;
            if (upperBound <= 0) return false;
            using var encoded = CreateCandidateFile();
            if (!WtPackCompression.EncodeSegments(target, encoded, basis.Base, basis.Path, upperBound, ct)) return false;
            long candidateSize = encoded.Length + metadataSize;
            if (candidateSize >= IndependentSize(target, prepared, candidateSize, ct) * 0.85) return false;
            CheckSource(target, prepared, ct);
            encoded.Position = 0;
            AddOptimized(prepared, ObjectCodec.ZstdSegmentDelta, null, basis.Base,
                dst => CopyStreamPooled(encoded, dst, 128 * 1024, ct));
            return true;
        }

        var patch = WtPackCompression.EncodePatch(target, basis.Base, basis.Path, ct);
        if (patch is not { } delta || delta.Payload.Length + metadataSize
            + 32L * delta.Ranges.Length >= prepared.PayloadLength * 0.85) return false;
        CheckSource(target, prepared, ct);
        AddOptimized(prepared, ObjectCodec.ZstdPatch, delta.Ranges, basis.Base, dst => dst.Write(delta.Payload));
        return true;
    }

    private FileStream CreateCandidateFile()
    {
        string path = Path.Combine(Path.GetDirectoryName(PrimaryOutputPath)!, $".wtsynth-{Guid.NewGuid():N}.tmp");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            128 * 1024, FileOptions.DeleteOnClose);
    }

    private static long IndependentSize(FileStream input, PreparedPackObject prepared, long candidateSize,
        CancellationToken ct)
    {
        if (!prepared.StreamFromDisk) return prepared.PayloadLength;
        if (prepared.Codec != ObjectCodec.Brotli || candidateSize >= prepared.RawSize) return prepared.RawSize;
        using var counter = new PayloadLengthCounter();
        input.Position = 0;
        using (var brotli = new BrotliStream(counter, prepared.CompressionLevel, leaveOpen: true))
            CopyStreamPooled(input, brotli, 1024 * 1024, ct);
        return counter.Length;
    }

    private static void CheckSource(FileStream input, PreparedPackObject prepared, CancellationToken ct)
    {
        input.Position = 0;
        ct.ThrowIfCancellationRequested();
        if (input.Length != prepared.RawSize ||
            !Convert.ToHexString(SHA256.HashData(input)).Equals(prepared.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Source file changed since the recipe was built: {prepared.SourceFilePath}");
    }

    private void AddOptimized(PreparedPackObject prepared, ObjectCodec codec, PackByteRange[]? ranges,
        PackDeltaBase? basis, Action<Stream> write)
    {
        long offset = _stream.Position;
        _objects.Add(prepared.Sha256, new PackedObjectEntry
        {
            Sha256 = prepared.Sha256, Offset = offset, CompressedSize = WriteObjectStream(write),
            RawSize = prepared.RawSize, Codec = codec, Ranges = ranges, DeltaBase = basis
        });
    }

    private sealed class PayloadLengthCounter : Stream
    {
        private long _length;
        public override long Length => _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static void CopyStreamPooled(Stream source, Stream destination, int bufferSize, CancellationToken ct = default)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            int read;
            while ((read = source.Read(buf, 0, bufferSize)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                destination.Write(buf, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>
    /// Adds an object payload using pre-compressed bytes or streaming compression.
    /// Automatically falls back to Store if Brotli does not save at least 2%.
    /// </summary>
    public PackedObjectEntry AddFile(string sha256, string sourceFilePath, CompressionLevel level = CompressionLevel.Fastest)
    {
        if (_objects.TryGetValue(sha256, out var existing))
            return existing;

        using var prepared = PrepareFileForPack(sha256, sourceFilePath, level);
        return AddPreparedObject(prepared);
    }

    private static bool ShouldTryCompress(string filePath, long rawSize)
    {
        // Already heavily compressed media containers: skip compression on huge ones
        string low = filePath.ToLowerInvariant();
        if (low.EndsWith(".ivf") || low.EndsWith(".ogg") || low.EndsWith(".png") || low.EndsWith(".jpg") || low.EndsWith(".zip") || low.EndsWith(".7z"))
            return false;

        if (rawSize > InMemoryCompressThresholdBytes)
        {
            // Probe first 256KB using pooled buffer to see if compressible
            byte[] sample = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int r = fs.Read(sample, 0, 256 * 1024);
                using var ms = new MemoryStream(r);
                using (var br = new BrotliStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    br.Write(sample, 0, r);
                }
                return ms.Length < (long)(r * 0.96);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(sample);
            }
        }
        return true;
    }

    /// <summary>
    /// Copies an already-packed object directly from an existing WtPackReader without decompressing/recompressing!
    /// Seamlessly handles encrypted/unencrypted transitions by re-encrypting (or decrypting) the compressed stream in-flight.
    /// Ideal for fast .wtpack-to-.wtpack upgrade/downgrade delta packaging.
    /// </summary>
    public PackedObjectEntry AddRawObjectFromReader(WtPackReader sourceReader, string sha256)
    {
        if (_objects.TryGetValue(sha256, out var existing))
            return existing;

        if (!sourceReader.TryGetObjectInfo(sha256, out var srcObj) || srcObj == null)
            throw new KeyNotFoundException($"Object {sha256} not found in source .wtpack.");
        if (srcObj.RequiresV3 && _formatVersion < 3)
            throw new InvalidOperationException("This object requires .wtpack v3.");

        long offset = _stream.Position;
        long storedSize;

        if (srcObj.RawSize == 0 || srcObj.CompressedSize == 0)
        {
            storedSize = 0;
        }
        else if (!sourceReader.IsEncrypted && !IsEncrypted)
        {
            sourceReader.CopyCompressedPayloadTo(sha256, _stream);
            storedSize = srcObj.CompressedSize;
        }
        else
        {
            storedSize = WriteObjectStream(dst => sourceReader.CopyCompressedPayloadTo(sha256, dst));
        }

        var entry = new PackedObjectEntry
        {
            Sha256 = srcObj.Sha256,
            Offset = offset,
            CompressedSize = storedSize,
            RawSize = srcObj.RawSize,
            Codec = srcObj.Codec,
            Ranges = srcObj.Ranges,
            DeltaBase = srcObj.DeltaBase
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
            FormatVersion = _formatVersion,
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
        if (IsEncrypted)
            footerBytes = WtPackCrypto.EncryptFooterGcm(footerBytes, _encryptionKey!, _headerBytesV2!);
        byte[] endMagic = _formatVersion == 3 ? EndMagicV3 : IsEncrypted ? EndMagicV2 : EndMagic;

        _stream.Write(footerBytes, 0, footerBytes.Length);

        byte[] lenBuf = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lenBuf, footerBytes.LongLength);
        _stream.Write(lenBuf, 0, 8);
        _stream.Write(endMagic, 0, endMagic.Length);
        _stream.Flush();
        _stream.CompleteAndClose();
    }

    public void Dispose()
    {
        if (!_finalized)
        {
            // Never silently finalize an incomplete/cancelled/failed package!
            // Abort and remove any partial output volumes instead.
            _stream.AbortAndCleanup();
        }
        _stream.Dispose();
        if (_encryptionKey != null) CryptographicOperations.ZeroMemory(_encryptionKey);
        if (_authKey != null) CryptographicOperations.ZeroMemory(_authKey);
    }
}

/// <summary>
/// Thread-safe random-access reader for .wtpack archives (single-file, multi-volume split .wtpack.001/.002/...,
/// or Store-compressed .wtpack inside single/split .zip/.zip.001 archives).
/// Keeps shared read-only SafeFileHandles per volume segment for lock-free RandomAccess concurrent extraction.
/// Implements IObjectProvider so Synthesizer works identically against local .wtpack, split volumes, or future HTTP store.
/// </summary>
public sealed class WtPackReader : IObjectProvider
{
    private readonly WtPackSourceDescriptor _source;
    private readonly WtPackFooter _footer;
    private readonly Dictionary<string, PackedObjectEntry> _index;
    private readonly byte[]? _encryptionKey;
    private readonly SafeFileHandle[] _segmentHandles;
    private int _disposed;

    private WtPackReader(WtPackSourceDescriptor source, WtPackFooter footer, byte[]? encryptionKey)
    {
        _source = source;
        _footer = footer;
        _encryptionKey = encryptionKey;
        _index = footer.Objects.ToDictionary(o => o.Sha256, StringComparer.OrdinalIgnoreCase);

        _segmentHandles = new SafeFileHandle[source.Segments.Count];
        try
        {
            for (int i = 0; i < source.Segments.Count; i++)
            {
                _segmentHandles[i] = File.OpenHandle(
                    source.Segments[i].FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    FileOptions.RandomAccess | FileOptions.Asynchronous);
            }
        }
        catch
        {
            foreach (var h in _segmentHandles)
                h?.Dispose();
            throw;
        }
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
    public bool IsEncrypted => _encryptionKey != null;
    public int FormatVersion => _footer.FormatVersion;
    public int ObjectCount => _index.Count;
    public long PackageFileSize => _source.LogicalLength;
    public string Description => _footer.Description;
    public string CreatedAtUtc => _footer.CreatedAtUtc;
    public PackKind PackKind => _footer.PackKind;
    public ReuseMode PackReuseMode => _footer.PackReuseMode;
    public string? SourceWopVersion => _footer.SourceWopVersion;
    public string? SourceRecipeId => _footer.SourceRecipeId;
    public IReadOnlyList<string> DeletedPaths => _footer.DeletedPaths;

    internal void CopyCompressedPayloadTo(string sha256, Stream destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_index.TryGetValue(sha256, out var obj))
            throw new KeyNotFoundException($"Object {sha256} not found in {_source.DisplayPath}");

        if (obj.RawSize == 0 || obj.CompressedSize == 0)
            return;

        using var pkg = new RandomAccessSegmentedStream(_source, _segmentHandles);
        pkg.Seek(obj.Offset, SeekOrigin.Begin);

        byte[] copyBuf = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            if (_encryptionKey == null)
            {
                using var slice = new BoundedReadStream(pkg, obj.CompressedSize);
                int r;
                while ((r = slice.Read(copyBuf, 0, 256 * 1024)) > 0)
                    destination.Write(copyBuf, 0, r);
                return;
            }

            if (obj.CompressedSize < WtPackCrypto.AesIvSize + 16)
                throw new InvalidDataException($"损坏的加密对象长度 ({obj.CompressedSize})：{obj.Sha256}");

            byte[] iv = new byte[WtPackCrypto.AesIvSize];
            pkg.ReadExactly(iv);
            using var cipherSlice = new BoundedReadStream(pkg, obj.CompressedSize - WtPackCrypto.AesIvSize);
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = _encryptionKey;
            aes.IV = iv;
            using var decryptor = aes.CreateDecryptor();
            using var crypto = new CryptoStream(cipherSlice, decryptor, CryptoStreamMode.Read, leaveOpen: true);
            int n;
            while ((n = crypto.Read(copyBuf, 0, 256 * 1024)) > 0)
                destination.Write(copyBuf, 0, n);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuf);
        }
    }

    /// <summary>
    /// Validates container framing (header magic, trailer magic, footer length bounds) and detects encryption
    /// without requiring a password. Ideal for volume split/merge and UI inspection.
    /// </summary>
    public static WtPackHeaderInfo Probe(string packagePath)
    {
        var source = WtPackVolumeResolver.Resolve(packagePath);
        using var fs = new SegmentedReadStream(source, useAsync: false, bufferSize: 64 * 1024);
        var (formatVersion, encryptedHeader, _, _) = ReadAndValidateFraming(source, fs);
        return new WtPackHeaderInfo
        {
            FormatVersion = formatVersion,
            IsEncrypted = encryptedHeader != null,
            PackageFileSize = source.LogicalLength,
            SourceDescriptor = source
        };
    }

    private static (int FormatVersion, byte[]? HeaderV2, long FooterPos, long FooterLen) ReadAndValidateFraming(
        WtPackSourceDescriptor source,
        SegmentedReadStream fs)
    {
        if (fs.Length < 24)
            throw new InvalidDataException($"无效的 .wtpack 文件（体积过小）：{source.DisplayPath}");

        byte[] start = new byte[8];
        fs.ReadExactly(start);

        int formatVersion;
        byte[]? headerV2 = null;
        byte[] expectedEndMagic;
        long minFooterPos;

        if (start.AsSpan().SequenceEqual(WtPackWriter.StartMagic))
        {
            formatVersion = 1;
            expectedEndMagic = WtPackWriter.EndMagic;
            minFooterPos = 8;
        }
        else if (start.AsSpan().SequenceEqual(WtPackWriter.StartMagicV3))
        {
            formatVersion = 3;
            expectedEndMagic = WtPackWriter.EndMagicV3;
            minFooterPos = 8;
        }
        else if (start.AsSpan().SequenceEqual(WtPackWriter.StartMagicV2)
            || start.AsSpan().SequenceEqual(WtPackWriter.StartMagicV3Encrypted))
        {
            if (fs.Length < WtPackCrypto.HeaderSizeV2 + 16)
                throw new InvalidDataException($"无效的加密 .wtpack 文件（体积过小）：{source.DisplayPath}");
            formatVersion = start[4];
            expectedEndMagic = formatVersion == 3 ? WtPackWriter.EndMagicV3 : WtPackWriter.EndMagicV2;
            minFooterPos = WtPackCrypto.HeaderSizeV2;

            headerV2 = new byte[WtPackCrypto.HeaderSizeV2];
            Buffer.BlockCopy(start, 0, headerV2, 0, 8);
            fs.ReadExactly(headerV2, 8, WtPackCrypto.HeaderSizeV2 - 8);
        }
        else
        {
            throw new InvalidDataException($"无效的 .wtpack 文件头标识：{source.DisplayPath}");
        }

        fs.Seek(-16, SeekOrigin.End);
        byte[] trailer = new byte[16];
        fs.ReadExactly(trailer);
        if (!trailer.AsSpan(8, 8).SequenceEqual(expectedEndMagic))
        {
            string expectedTag = Encoding.ASCII.GetString(expectedEndMagic);
            string volHint = source.IsMultiVolume
                ? $"（当前仅检测到 {source.VolumeCount} 个分卷，末尾分卷为 {Path.GetFileName(source.Segments[^1].FilePath)}，请确认所有分卷完整且位于同一目录）"
                : "（文件可能被截断或损坏）";
            throw new InvalidDataException($"未找到 .wtpack 结束标识 {expectedTag}{volHint}：{source.DisplayPath}");
        }

        long footerLen = BinaryPrimitives.ReadInt64LittleEndian(trailer.AsSpan(0, 8));
        long footerPos = fs.Length - 16 - footerLen;
        if (footerLen <= 0 || footerPos < minFooterPos)
            throw new InvalidDataException($"损坏的 .wtpack 索引表长度：{footerLen}");

        return (formatVersion, headerV2, footerPos, footerLen);
    }

    public static WtPackReader Open(string packagePath, string? password = null)
    {
        string pwd = password ?? "";
        var source = WtPackVolumeResolver.Resolve(packagePath);
        using var fs = new SegmentedReadStream(source, useAsync: false, bufferSize: 64 * 1024);
        var (formatVersion, headerV2, footerPos, footerLen) = ReadAndValidateFraming(source, fs);

        byte[]? encKey = null;

        if (headerV2 == null)
        {
            if (!string.IsNullOrEmpty(pwd))
                throw new WtPackPasswordException("密码错误：该补丁包/升级包未设置密码（请将密码留空）。", passwordWasEmpty: false, isPackEncrypted: false);
        }
        else
        {
            if (string.IsNullOrEmpty(pwd))
                throw new WtPackPasswordException("密码错误：该补丁包/升级包已设置密码保护，请输入正确密码。", passwordWasEmpty: true, isPackEncrypted: true);

            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(headerV2.AsSpan(8, 4));
            if ((flags & WtPackCrypto.FlagEncrypted) == 0)
                throw new InvalidDataException($"不支持的 .wtpack v2 加密标志位：{flags}");

            int iterations = BinaryPrimitives.ReadInt32LittleEndian(headerV2.AsSpan(12, 4));
            if (iterations < 1_000 || iterations > 10_000_000)
                throw new InvalidDataException($"损坏的 .wtpack 密钥派生参数：{iterations}");

            byte[] salt = new byte[WtPackCrypto.SaltSize];
            Buffer.BlockCopy(headerV2!, 16, salt, 0, WtPackCrypto.SaltSize);
            ReadOnlySpan<byte> storedKeyTag = headerV2.AsSpan(48, WtPackCrypto.KeyCheckTagSize);

            var (derivedEncKey, derivedAuthKey) = WtPackCrypto.DeriveKeys(pwd, salt, iterations);
            try
            {
                byte[] expectedTag = WtPackCrypto.ComputeKeyCheckTag(derivedAuthKey, salt);
                bool matched = CryptographicOperations.FixedTimeEquals(storedKeyTag, expectedTag);
                CryptographicOperations.ZeroMemory(expectedTag);
                if (!matched)
                {
                    CryptographicOperations.ZeroMemory(derivedEncKey);
                    throw new WtPackPasswordException("密码错误，无法打开该补丁包/升级包，请检查密码后重试。", passwordWasEmpty: false, isPackEncrypted: true);
                }
                encKey = derivedEncKey;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(derivedAuthKey);
            }
        }

        fs.Seek(footerPos, SeekOrigin.Begin);
        byte[] footerBytes = new byte[footerLen];
        fs.ReadExactly(footerBytes);

        byte[] compressedFooterBytes;
        if (encKey != null)
        {
            try
            {
                compressedFooterBytes = WtPackCrypto.DecryptFooterGcm(footerBytes, encKey, headerV2!);
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(encKey);
                throw new WtPackPasswordException("密码错误或补丁包索引已损坏，无法解锁。", passwordWasEmpty: false, isPackEncrypted: true, ex);
            }
        }
        else
        {
            compressedFooterBytes = footerBytes;
        }

        try
        {
            using var ms = new MemoryStream(compressedFooterBytes);
            using var br = new BrotliStream(ms, CompressionMode.Decompress);
            var footer = JsonSerializer.Deserialize<WtPackFooter>(br, RecipeSerializer.CompactJsonOptions)
                ?? throw new InvalidDataException("无法反序列化 .wtpack 索引表。");

            if (footer.FormatVersion != formatVersion)
                throw new InvalidDataException("The .wtpack header and footer versions differ.");
            long headerSize = headerV2?.Length ?? 8;
            foreach (var obj in footer.Objects)
            {
                if (!Enum.IsDefined(obj.Codec) || (obj.RequiresV3 && formatVersion < 3)
                    || (!obj.RequiresV3 && (obj.DeltaBase != null || obj.Ranges != null))
                    || obj.RawSize < 0 || obj.CompressedSize < 0 || obj.Offset < headerSize
                    || obj.Offset > footerPos - obj.CompressedSize)
                    throw new InvalidDataException($"Invalid .wtpack entry: {obj.Sha256}");
                if (obj.RequiresV3) WtPackCompression.Validate(obj);
            }
            return new WtPackReader(source, footer, encKey);
        }
        catch
        {
            if (encKey != null) CryptographicOperations.ZeroMemory(encKey);
            throw;
        }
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
        => await ExtractObjectToFileAsync(sha256, destinationPath, verifySha256, null, ct);

    internal async Task ExtractObjectToFileAsync(
        string sha256, string destinationPath, bool verifySha256, string? deltaBasePath, CancellationToken ct)
    {
        if (!_index.TryGetValue(sha256, out var obj))
            throw new KeyNotFoundException($"Object {sha256} not found in {_source.DisplayPath}");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        string tempPath = destinationPath + ".wtsynth.tmp";

        try
        {
            if (obj.RawSize == 0 && obj.CompressedSize == 0)
            {
                using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                {
                }
                if (verifySha256)
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    string actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                    if (!actual.Equals(obj.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"SHA-256 verification failed extracting empty object {obj.Sha256}: got {actual}");
                }
            }
            else
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                using var pkg = new RandomAccessSegmentedStream(_source, _segmentHandles);
                pkg.Seek(obj.Offset, SeekOrigin.Begin);

                Aes? aes = null;
                ICryptoTransform? decryptor = null;
                CryptoStream? cryptoStream = null;
                BoundedReadStream? slice = null;
                BrotliStream? brotliStream = null;
                byte[] buf = ArrayPool<byte>.Shared.Rent(256 * 1024);

                try
                {
                    Stream compressedStream;
                    if (_encryptionKey != null)
                    {
                        if (obj.CompressedSize < WtPackCrypto.AesIvSize + 16)
                            throw new InvalidDataException($"损坏的加密对象长度 ({obj.CompressedSize})：{obj.Sha256}");

                        byte[] iv = new byte[WtPackCrypto.AesIvSize];
                        await pkg.ReadExactlyAsync(iv, ct);
                        slice = new BoundedReadStream(pkg, obj.CompressedSize - WtPackCrypto.AesIvSize);
                        aes = Aes.Create();
                        aes.KeySize = 256;
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.PKCS7;
                        aes.Key = _encryptionKey;
                        aes.IV = iv;
                        decryptor = aes.CreateDecryptor();
                        cryptoStream = new CryptoStream(slice, decryptor, CryptoStreamMode.Read, leaveOpen: true);
                        compressedStream = cryptoStream;
                    }
                    else
                    {
                        slice = new BoundedReadStream(pkg, obj.CompressedSize);
                        compressedStream = slice;
                    }

                    if (obj.RequiresV3)
                    {
                        using var decoded = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
                        try
                        {
                            WtPackCompression.Decode(obj, compressedStream, decoded, deltaBasePath, ct);
                        }
                        catch (Exception ex) when (ex is ZstdSharp.ZstdException or EndOfStreamException)
                        {
                            throw new InvalidDataException($"Damaged compressed object {obj.Sha256}.", ex);
                        }
                        decoded.Flush(flushToDisk: true);
                    }
                    else
                    {
                        Stream source = compressedStream;
                        if (obj.Codec == ObjectCodec.Brotli)
                            source = brotliStream = new BrotliStream(compressedStream, CompressionMode.Decompress, leaveOpen: true);

                        using var sha = verifySha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                        using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous))
                        {
                            int read;
                            while ((read = await source.ReadAsync(buf.AsMemory(0, 256 * 1024), ct)) > 0)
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
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                    brotliStream?.Dispose();
                    cryptoStream?.Dispose();
                    decryptor?.Dispose();
                    aes?.Dispose();
                    slice?.Dispose();
                }
            }

            if (obj.RequiresV3)
            {
                string actual = await InstancePaths.HashAsync(tempPath, ct);
                if (new FileInfo(tempPath).Length != obj.RawSize || !actual.Equals(obj.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 or size verification failed extracting {obj.Sha256}.");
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        foreach (var h in _segmentHandles)
        {
            try { h?.Dispose(); } catch { }
        }
        if (_encryptionKey != null)
            CryptographicOperations.ZeroMemory(_encryptionKey);
    }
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

        if (obj.Codec is not (ObjectCodec.Store or ObjectCodec.Brotli))
            throw new InvalidDataException($"Unsupported HTTP object codec: {obj.Codec}.");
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
            byte[] buf = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                await using var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous);
                int read;
                while ((read = await source.ReadAsync(buf.AsMemory(0, 256 * 1024), ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct);
                    sha?.AppendData(buf.AsSpan(0, read));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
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
