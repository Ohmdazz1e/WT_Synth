using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace WtSynth.Core;

internal static class WtPackCompression
{
    private const int MiB = 1024 * 1024;
    private const int TileBytes = MiB;
    private const int MaxPatchBytes = 16 * MiB;
    private const int MaxPrefixBytes = 32 * MiB;
    private const int MaxRanges = 256;
    private const int PatchWindowLog = 26;
    private const int TextureWindowLog = 23;
    // Part of the ZstdSegmentDelta format. Each frame covers 16 MiB of target bytes
    // and may reference up to 16 MiB before and after that span in the base.
    private const int SegmentBytes = 16 * MiB;
    private const int SegmentHaloBytes = 16 * MiB;
    private const int MaxFrameBytes = SegmentBytes + MiB;
    private const int SegmentWindowLog = 26;
    private const int RegionBytes = 256 * 1024;
    private const int OffsetBucketBytes = 4096;
    private static ReadOnlySpan<byte> Anchor => [0x81, 0x9a];

    internal static bool IsMap(string path) => path.StartsWith("client/levels/", StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);

    private static bool IsPatch(string path) => path.StartsWith("client/patch/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSegmentDeltaPath(string path) => path.StartsWith("client/ui/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("client/sound/", StringComparison.OrdinalIgnoreCase);

    internal static bool CanEncodeDelta(string path, long size) =>
        size >= 16 && (IsSegmentDeltaPath(path) || (IsPatch(path) && size <= MaxPatchBytes));

    internal static string? DonorPath(string root, string relPath, bool wop)
    {
        try
        {
            string path = InstancePaths.Resolve(InstancePaths.Root(root), wop ? relPath : relPath["client/".Length..]);
            return File.Exists(path) ? path : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal sealed class BaseFingerprints
    {
        private readonly ConcurrentDictionary<(string Path, long Size, DateTime Written), Lazy<string>> _sha256 = new();

        internal string Hash(FileStream donor, CancellationToken ct) =>
            _sha256.GetOrAdd((donor.Name, donor.Length, File.GetLastWriteTimeUtc(donor.SafeFileHandle)),
                _ => new Lazy<string>(() => WtPackCompression.Hash(donor, ct))).Value;
    }

    private static string[] BasePaths(string targetPath) => IsPatch(targetPath)
        ? [targetPath, "client/" + targetPath["client/patch/".Length..]]
        : [targetPath];

    internal static (PackDeltaBase Base, string Path)? FindRecipeBase(string targetPath, string sourceRoot,
        IReadOnlyDictionary<string, RecipeFileEntry> sourceFiles)
    {
        foreach (string hint in BasePaths(targetPath))
        {
            if (!sourceFiles.TryGetValue(hint, out var file) || file.Size < 16 || !IsHash(file.Sha256)) continue;
            string? path = DonorPath(sourceRoot, hint, wop: true);
            if (path != null) return (new PackDeltaBase(hint, file.Sha256.ToLowerInvariant(), file.Size), path);
        }
        return null;
    }

    internal static (PackDeltaBase Base, string Path)? FindCommonBase(string targetPath,
        IEnumerable<IReadOnlyList<DonorSourceInfo>> pools, BaseFingerprints fingerprints, CancellationToken ct)
    {
        foreach (string hint in BasePaths(targetPath))
        {
            (PackDeltaBase Base, string Path)? common = null;
            bool allMatch = true;
            foreach (var pool in pools)
            {
                bool matched = false;
                foreach (var source in pool)
                {
                    ct.ThrowIfCancellationRequested();
                    string? path = DonorPath(source.RootPath, hint, source.IsWopRoot);
                    if (path == null) continue;
                    try
                    {
                        using var donor = File.OpenRead(path);
                        if (donor.Length < 16 || (common != null && common.Value.Base.Size != donor.Length)) continue;
                        string hash = fingerprints.Hash(donor, ct);
                        if (common != null && common.Value.Base.Sha256 != hash) continue;
                        common ??= (new PackDeltaBase(hint, hash, donor.Length), path);
                        matched = true;
                        break;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                if (matched) continue;
                allMatch = false;
                break;
            }
            if (allMatch && common != null) return common;
        }
        return null;
    }

    internal static string? FindVerifiedBase(PackDeltaBase required, IEnumerable<DonorSourceInfo> sources)
    {
        foreach (var source in sources)
        {
            string? path = DonorPath(source.RootPath, required.RelPath, source.IsWopRoot);
            if (path == null) continue;
            try
            {
                using var donor = File.OpenRead(path);
                if (Matches(donor, required, CancellationToken.None)) return path;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string Hash(Stream file, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MiB);
        try
        {
            int read;
            while ((read = file.Read(buffer, 0, MiB)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buffer.AsSpan(0, read));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool Matches(FileStream file, PackDeltaBase required, CancellationToken ct) =>
        file.Length == required.Size && Hash(file, ct).Equals(required.Sha256, StringComparison.OrdinalIgnoreCase);

    internal static PackByteRange[] FindTextures(Stream file, CancellationToken ct)
    {
        Span<byte> header = stackalloc byte[12];
        if (file.Length < header.Length) return [];
        file.ReadExactly(header);
        if (!header[..8].SequenceEqual("DBLD3x64"u8)) return [];

        byte[] probe = new byte[64 * 1024];
        var ranges = new List<PackByteRange>();
        while (file.Length - file.Position >= 8)
        {
            ct.ThrowIfCancellationRequested();
            long start = file.Position;
            file.ReadExactly(header[..8]);
            int size = (int)(BinaryPrimitives.ReadUInt32LittleEndian(header) & 0x3FFFFFFF);
            if (size < 4 || size > file.Length - start - 4) break;
            long end = start + 4 + size;
            if (header[5..8].SequenceEqual("TEX"u8))
            {
                var bytes = probe.AsSpan(0, Math.Min(size - 4, probe.Length));
                file.ReadExactly(bytes);
                int marker = bytes.IndexOf("DDSxDXT5"u8);
                if (marker >= 0 && bytes.Length - marker >= 32)
                {
                    var dds = bytes[marker..];
                    int length = BinaryPrimitives.ReadInt32LittleEndian(dds[24..]);
                    long offset = start + 8 + marker + 32;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(dds[28..]) == 0 && length > 0
                        && length % 16 == 0 && length <= end - offset)
                        ranges.Add(new PackByteRange(offset, length));
                }
            }
            if (ranges.Count > MaxRanges) return [];
            file.Position = end;
        }
        return ranges.ToArray();
    }

    internal static void EncodeTextures(Stream file, Stream destination, PackByteRange[] ranges, CancellationToken ct,
        IncrementalHash? digest = null, Stream? rawCopy = null)
    {
        using var encoder = new CompressionStream(destination, level: 9, leaveOpen: true);
        encoder.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, TextureWindowLog);
        file.Position = 0;
        TransferTextures(file, encoder, file.Length, ranges, restore: false, ct, digest, rawCopy);
    }

    private static void TransferTextures(Stream input, Stream output, long size, PackByteRange[] ranges,
        bool restore, CancellationToken ct, IncrementalHash? digest = null, Stream? rawCopy = null)
    {
        byte[] source = ArrayPool<byte>.Shared.Rent(TileBytes);
        byte[] shuffled = ArrayPool<byte>.Shared.Rent(TileBytes);
        long position = 0;

        void Copy(long length, bool texture)
        {
            while (length > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(length, TileBytes);
                input.ReadExactly(source.AsSpan(0, count));
                rawCopy?.Write(source, 0, count);
                if (texture)
                {
                    int blocks = count / 16;
                    for (int lane = 0; lane < 16; lane++)
                    for (int block = 0; block < blocks; block++)
                    {
                        int row = block * 16 + lane;
                        int column = lane * blocks + block;
                        if (restore) shuffled[row] = source[column];
                        else shuffled[column] = source[row];
                    }
                }
                byte[] result = texture ? shuffled : source;
                digest?.AppendData(restore ? result : source, 0, count);
                output.Write(result, 0, count);
                length -= count;
            }
        }

        try
        {
            foreach (var range in ranges)
            {
                Copy(range.Offset - position, texture: false);
                Copy(range.Length, texture: true);
                position = range.Offset + range.Length;
            }
            Copy(size - position, texture: false);
            if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected bytes after the texture object.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(source);
            ArrayPool<byte>.Shared.Return(shuffled);
        }
    }

    internal static (byte[] Payload, PackByteRange[] Ranges)? EncodePatch(Stream target, PackDeltaBase required,
        string path, CancellationToken ct)
    {
        if (target.Length is < 16 or > MaxPatchBytes) return null;
        using var donor = File.OpenRead(path);
        if (donor.Length != required.Size) return null;
        byte[] data = new byte[(int)target.Length];
        target.ReadExactly(data);
        var ranges = SelectRanges(data, donor, required, ct);
        if (ranges.Length == 0) return null;
        byte[] prefix = ReadPrefix(donor, ranges, ct);
        using var encoder = new Compressor(9);
        encoder.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, PatchWindowLog);
        encoder.SetParameter(ZSTD_cParameter.ZSTD_c_enableLongDistanceMatching, 1);
        encoder.RefPrefix(prefix);
        byte[] payload = encoder.Wrap(data).ToArray();
        return (payload, ranges);
    }

    internal static bool EncodeSegments(Stream target, Stream destination, PackDeltaBase required, string path,
        long maximumBytes, CancellationToken ct, IncrementalHash? digest = null, Stream? rawCopy = null)
    {
        FileStream? baseFile;
        try { baseFile = File.OpenRead(path); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        using var donor = baseFile;
        if (!Matches(donor, required, ct)) return false;

        int capacity = (int)Math.Min(SegmentBytes, target.Length);
        byte[] data = new byte[capacity];
        byte[] frame = new byte[Math.Min(MaxFrameBytes, capacity + MiB)];
        var prefix = new SegmentPrefix(donor);
        Span<byte> header = stackalloc byte[sizeof(int)];
        using var encoder = new Compressor(9);
        encoder.SetParameter(ZSTD_cParameter.ZSTD_c_enableLongDistanceMatching, 1);
        for (long offset = 0; offset < target.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(data.Length, target.Length - offset);
            target.ReadExactly(data.AsSpan(0, count));
            digest?.AppendData(data, 0, count);
            rawCopy?.Write(data, 0, count);
            var dictionary = prefix.Read(offset, count);
            int window = Math.Max(20, BitOperations.Log2((uint)(count + (dictionary?.Length ?? 0) - 1)) + 1);
            encoder.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, window);
            encoder.RefPrefix(dictionary);
            int length = encoder.Wrap(data.AsSpan(0, count), frame);
            if (length + header.Length > maximumBytes - destination.Length) return false;
            BinaryPrimitives.WriteInt32LittleEndian(header, length);
            destination.Write(header);
            destination.Write(frame.AsSpan(0, length));
            offset += count;
        }
        return true;
    }

    private sealed class SegmentPrefix(FileStream donor)
    {
        private readonly long _length = donor.Length;
        private byte[]? _bytes;
        private long _start;

        internal byte[]? Read(long offset, int count)
        {
            long start = Math.Max(0, offset - SegmentHaloBytes);
            if (start >= _length) return null;
            long end = Math.Min(_length, offset + count + SegmentHaloBytes);
            int length = (int)(end - start);
            byte[] buffer = _bytes?.Length == length ? _bytes : new byte[length];
            int reused = 0;
            if (_bytes != null && start >= _start && start < _start + _bytes.Length)
            {
                int from = (int)(start - _start);
                reused = Math.Min(length, _bytes.Length - from);
                _bytes.AsSpan(from, reused).CopyTo(buffer);
            }
            if (reused < length)
            {
                donor.Position = start + reused;
                donor.ReadExactly(buffer.AsSpan(reused));
            }
            _bytes = buffer;
            _start = start;
            return buffer;
        }
    }

    private static void DecodeSegments(PackedObjectEntry item, Stream payload, Stream output, FileStream donor,
        CancellationToken ct, IncrementalHash digest)
    {
        int capacity = (int)Math.Min(SegmentBytes, item.RawSize);
        byte[] data = new byte[capacity];
        byte[] frame = new byte[Math.Min(MaxFrameBytes, capacity + MiB)];
        var prefix = new SegmentPrefix(donor);
        Span<byte> header = stackalloc byte[sizeof(int)];
        using var decoder = new Decompressor();
        decoder.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, SegmentWindowLog);
        for (long offset = 0; offset < item.RawSize;)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(data.Length, item.RawSize - offset);
            payload.ReadExactly(header);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length <= 0 || length > count + MiB)
                throw new InvalidDataException($"Invalid Zstandard segment size in object {item.Sha256}.");
            payload.ReadExactly(frame.AsSpan(0, length));
            decoder.RefPrefix(prefix.Read(offset, count));
            if (decoder.Unwrap(frame.AsSpan(0, length), data.AsSpan(0, count)) != count)
                throw new InvalidDataException($"Invalid decoded segment size in object {item.Sha256}.");
            output.Write(data.AsSpan(0, count));
            digest.AppendData(data, 0, count);
            offset += count;
        }
        if (payload.ReadByte() != -1)
            throw new InvalidDataException($"Unexpected bytes after the final segment in object {item.Sha256}.");
    }

    private static PackByteRange[] SelectRanges(byte[] target, FileStream donor, PackDeltaBase required, CancellationToken ct)
    {
        var anchors = new Dictionary<UInt128, int>();
        int regions = (target.Length + RegionBytes - 1) / RegionBytes;
        for (int start = 0; start < regions; start++)
        {
            int offset = start * RegionBytes;
            int length = Math.Min(RegionBytes, target.Length - offset);
            var region = target.AsSpan(offset, length);
            for (int i = 0, count = 0; i <= region.Length - 16 && count < 256;)
            {
                int marker = region[i..].IndexOf(Anchor);
                if (marker < 0 || i + marker > region.Length - 16) break;
                i += marker;
                anchors.TryAdd(BinaryPrimitives.ReadUInt128LittleEndian(region[i..]), offset + i);
                i += 16;
                count++;
            }
        }
        if (anchors.Count == 0) return [];

        var votes = Enumerable.Range(0, regions).Select(_ => new Dictionary<long, int>()).ToArray();
        byte[] buffer = new byte[4 * MiB + 15];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        donor.Position = 0;
        int carried = 0;
        for (long offset = 0; offset < required.Size;)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(4 * MiB, required.Size - offset);
            int read = (int)Math.Min(buffer.Length, required.Size - offset);
            donor.ReadExactly(buffer.AsSpan(carried, read - carried));
            hash.AppendData(buffer, carried, read - carried);
            var bytes = buffer.AsSpan(0, read);
            for (int i = 0; i < count && i <= read - 16;)
            {
                int marker = bytes[i..].IndexOf(Anchor);
                if (marker < 0 || i + marker >= count || i + marker > read - 16) break;
                i += marker;
                if (anchors.TryGetValue(BinaryPrimitives.ReadUInt128LittleEndian(bytes[i..]), out int targetOffset))
                {
                    int region = targetOffset / RegionBytes;
                    long guessed = Math.Max(0, offset + i - targetOffset % RegionBytes) / OffsetBucketBytes;
                    var candidates = votes[region];
                    if (candidates.TryGetValue(guessed, out int n) && n < int.MaxValue) candidates[guessed] = n + 1;
                    else if (candidates.Count < MaxRanges) candidates.TryAdd(guessed, 1);
                }
                i += Anchor.Length;
            }
            carried = read - count;
            bytes[count..].CopyTo(buffer);
            offset += count;
        }
        if (donor.ReadByte() != -1 || !Convert.ToHexString(hash.GetHashAndReset()).Equals(required.Sha256, StringComparison.OrdinalIgnoreCase))
            return [];

        var selected = new List<PackByteRange>();
        for (int region = 0; region < regions; region++)
        {
            long first = -1;
            foreach (var vote in votes[region].OrderByDescending(v => v.Value).ThenBy(v => v.Key))
            {
                long predicted = vote.Key * OffsetBucketBytes;
                if (first >= 0 && Math.Abs(predicted - first) < RegionBytes / 2) continue;
                long start = Math.Max(0, predicted - OffsetBucketBytes);
                long end = Math.Min(donor.Length, predicted + Math.Min(RegionBytes, target.Length - region * RegionBytes) + 2 * OffsetBucketBytes);
                if (end <= start) continue;
                selected.Add(new PackByteRange(start, (int)(end - start)));
                if (first >= 0) break;
                first = predicted;
            }
        }

        var merged = new List<PackByteRange>();
        foreach (var range in selected.OrderBy(r => r.Offset))
        {
            if (merged.Count == 0 || range.Offset > merged[^1].Offset + merged[^1].Length)
                merged.Add(range);
            else
            {
                var last = merged[^1];
                long end = Math.Max(last.Offset + last.Length, range.Offset + range.Length);
                merged[^1] = last with { Length = (int)(end - last.Offset) };
            }
        }
        return merged.Sum(r => r.Length) <= MaxPrefixBytes ? merged.ToArray() : [];
    }

    private static byte[] ReadPrefix(FileStream donor, PackByteRange[] ranges, CancellationToken ct)
    {
        byte[] prefix = new byte[ranges.Sum(r => r.Length)];
        int offset = 0;
        foreach (var range in ranges)
        {
            ct.ThrowIfCancellationRequested();
            donor.Position = range.Offset;
            donor.ReadExactly(prefix.AsSpan(offset, range.Length));
            offset += range.Length;
        }
        return prefix;
    }

    internal static void Validate(PackedObjectEntry item)
    {
        bool patch = item.Codec == ObjectCodec.ZstdPatch;
        bool segmented = item.Codec == ObjectCodec.ZstdSegmentDelta;
        if (item.RawSize <= 0 || item.CompressedSize <= 0 || !IsHash(item.Sha256)
            || (patch || segmented) != (item.DeltaBase != null))
            throw new InvalidDataException($"Invalid metadata for object {item.Sha256}.");
        if (item.DeltaBase is { } basis && (basis.Size <= 0 || !IsHash(basis.Sha256)
            || !InstancePaths.ValidateRelative(basis.RelPath).StartsWith("client/", StringComparison.OrdinalIgnoreCase)
            || (patch && (item.RawSize > MaxPatchBytes || item.CompressedSize > MaxPatchBytes + MiB))
            || (segmented && !IsSegmentDeltaPath(basis.RelPath))))
            throw new InvalidDataException($"Invalid base for object {item.Sha256}.");
        if (segmented)
        {
            if (item.Ranges != null)
                throw new InvalidDataException($"Unexpected range metadata for segmented object {item.Sha256}.");
            return;
        }
        if (item.Ranges is not { Length: > 0 and <= MaxRanges })
            throw new InvalidDataException($"Missing or excessive range metadata for object {item.Sha256}.");
        long limit = item.DeltaBase?.Size ?? item.RawSize;
        long previousEnd = 0;
        long total = 0;
        foreach (var range in item.Ranges)
        {
            if (range == null || range.Offset < previousEnd || range.Length <= 0 || range.Offset > limit - range.Length
                || (!patch && range.Length % 16 != 0))
                throw new InvalidDataException($"Invalid byte range for object {item.Sha256}.");
            previousEnd = range.Offset + range.Length;
            total += range.Length;
        }
        if (patch && total > MaxPrefixBytes)
            throw new InvalidDataException($"Delta prefix exceeds its limit for object {item.Sha256}.");
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static void Decode(PackedObjectEntry item, Stream payload, Stream output, string? basePath, CancellationToken ct,
        IncrementalHash digest)
    {
        if (item.DeltaBase is { } basis)
        {
            if (basePath == null) throw new InvalidDataException($"Missing delta base {basis.RelPath} ({basis.Sha256}).");
            using var donor = File.OpenRead(basePath);
            if (!Matches(donor, basis, ct))
                throw new InvalidDataException($"Delta base changed: {basis.RelPath} ({basis.Sha256}).");

            if (item.Codec == ObjectCodec.ZstdSegmentDelta)
            {
                DecodeSegments(item, payload, output, donor, ct, digest);
                return;
            }

            byte[] prefix = ReadPrefix(donor, item.Ranges!, ct);
            using var decoder = new Decompressor();
            decoder.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, PatchWindowLog);
            decoder.RefPrefix(prefix);
            using var decoded = new DecompressionStream(payload, decoder, leaveOpen: true);
            byte[] buffer = new byte[TileBytes];
            for (long remaining = item.RawSize; remaining > 0;)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(remaining, buffer.Length);
                decoded.ReadExactly(buffer.AsSpan(0, count));
                output.Write(buffer, 0, count);
                digest.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (decoded.ReadByte() != -1) throw new InvalidDataException("Unexpected bytes after the patch object.");
        }
        else
        {
            using var decoded = new DecompressionStream(payload, leaveOpen: true);
            decoded.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, TextureWindowLog);
            TransferTextures(decoded, output, item.RawSize, item.Ranges!, restore: true, ct, digest);
        }
    }
}
