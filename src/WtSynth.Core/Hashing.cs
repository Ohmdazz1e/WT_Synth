using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace WtSynth.Core;

public static class Hashing
{
    public const int SampleChunkBytes = 64 * 1024; // 64 KiB head/mid/tail
    private const int IoBufferBytes = 1024 * 1024;  // 1 MiB sequential I/O buffer (rented from ArrayPool)

    private static int FormatSizePrefix(long size, Span<byte> dest)
    {
        // Writes ASCII "size:<size>:" into stackalloc buffer with zero heap allocation
        "size:"u8.CopyTo(dest);
        Utf8Formatter.TryFormat(size, dest[5..], out int written);
        dest[5 + written] = (byte)':';
        return 6 + written;
    }

    public static string ComputeQuickHash(string filePath, long? knownSize = null)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.None);
        long size = knownSize ?? fs.Length;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        Span<byte> prefix = stackalloc byte[40];
        int prefixLen = FormatSizePrefix(size, prefix);
        sha.AppendData(prefix[..prefixLen]);

        if (size == 0)
        {
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        if (size <= SampleChunkBytes * 3L)
        {
            int len = (int)size;
            byte[] buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                int read = ReadExact(fs, buf, 0, len);
                if (read > 0) sha.AppendData(buf.AsSpan(0, read));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        else
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(SampleChunkBytes);
            try
            {
                // Head
                int r1 = ReadExact(fs, buf, 0, SampleChunkBytes);
                sha.AppendData(buf.AsSpan(0, r1));
                // Middle
                long mid = Math.Max(0, (size / 2) - (SampleChunkBytes / 2));
                fs.Seek(mid, SeekOrigin.Begin);
                int r2 = ReadExact(fs, buf, 0, SampleChunkBytes);
                sha.AppendData(buf.AsSpan(0, r2));
                // Tail
                fs.Seek(Math.Max(0, size - SampleChunkBytes), SeekOrigin.Begin);
                int r3 = ReadExact(fs, buf, 0, SampleChunkBytes);
                sha.AppendData(buf.AsSpan(0, r3));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferBytes, FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = ArrayPool<byte>.Shared.Rent(IoBufferBytes);
        try
        {
            int n;
            while ((n = fs.Read(buf, 0, IoBufferBytes)) > 0)
            {
                sha.AppendData(buf.AsSpan(0, n));
            }
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public static (string QuickHash, string Sha256) ComputeBoth(string filePath, long? knownSize = null)
    {
        // For small files (<= 192KB), read once into a pooled buffer and compute both hashes with a single disk read
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.SequentialScan);
        long size = knownSize ?? fs.Length;
        Span<byte> prefix = stackalloc byte[40];
        int prefixLen = FormatSizePrefix(size, prefix);

        if (size <= SampleChunkBytes * 3L)
        {
            int len = (int)size;
            byte[]? data = len > 0 ? ArrayPool<byte>.Shared.Rent(len) : null;
            try
            {
                int read = len > 0 ? ReadExact(fs, data!, 0, len) : 0;
                ReadOnlySpan<byte> span = data != null ? data.AsSpan(0, read) : ReadOnlySpan<byte>.Empty;

                using var q = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                q.AppendData(prefix[..prefixLen]);
                if (!span.IsEmpty) q.AppendData(span);
                string qHex = Convert.ToHexString(q.GetHashAndReset()).ToLowerInvariant();

                Span<byte> fullDigest = stackalloc byte[32];
                SHA256.HashData(span, fullDigest);
                string fHex = Convert.ToHexString(fullDigest).ToLowerInvariant();
                return (qHex, fHex);
            }
            finally
            {
                if (data != null) ArrayPool<byte>.Shared.Return(data);
            }
        }

        // Larger files: single sequential pass for SHA-256 + extract head/mid/tail using pooled buffers (zero LOH churn)
        byte[] head = ArrayPool<byte>.Shared.Rent(SampleChunkBytes);
        byte[] midBuf = ArrayPool<byte>.Shared.Rent(SampleChunkBytes);
        byte[] tail = ArrayPool<byte>.Shared.Rent(SampleChunkBytes);
        byte[] ioBuf = ArrayPool<byte>.Shared.Rent(IoBufferBytes);
        try
        {
            long midStart = Math.Max(0, (size / 2) - (SampleChunkBytes / 2));
            long tailStart = Math.Max(0, size - SampleChunkBytes);

            using var fullSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long pos = 0;
            int n;
            while ((n = fs.Read(ioBuf, 0, IoBufferBytes)) > 0)
            {
                fullSha.AppendData(ioBuf.AsSpan(0, n));
                CopyOverlap(ioBuf, pos, n, 0, head, SampleChunkBytes);
                CopyOverlap(ioBuf, pos, n, midStart, midBuf, SampleChunkBytes);
                CopyOverlap(ioBuf, pos, n, tailStart, tail, SampleChunkBytes);
                pos += n;
            }

            using var qSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            qSha.AppendData(prefix[..prefixLen]);
            qSha.AppendData(head.AsSpan(0, SampleChunkBytes));
            qSha.AppendData(midBuf.AsSpan(0, SampleChunkBytes));
            qSha.AppendData(tail.AsSpan(0, SampleChunkBytes));

            return (
                Convert.ToHexString(qSha.GetHashAndReset()).ToLowerInvariant(),
                Convert.ToHexString(fullSha.GetHashAndReset()).ToLowerInvariant()
            );
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(ioBuf);
            ArrayPool<byte>.Shared.Return(tail);
            ArrayPool<byte>.Shared.Return(midBuf);
            ArrayPool<byte>.Shared.Return(head);
        }
    }

    private static void CopyOverlap(byte[] src, long srcOffset, int srcLen, long targetStart, byte[] target, int targetLen)
    {
        long targetEnd = targetStart + targetLen;
        long srcEnd = srcOffset + srcLen;
        long overlapStart = Math.Max(srcOffset, targetStart);
        long overlapEnd = Math.Min(srcEnd, targetEnd);
        if (overlapEnd <= overlapStart) return;

        int sIdx = (int)(overlapStart - srcOffset);
        int tIdx = (int)(overlapStart - targetStart);
        int count = (int)(overlapEnd - overlapStart);
        Buffer.BlockCopy(src, sIdx, target, tIdx, count);
    }

    private static int ReadExact(Stream s, byte[] buf, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int r = s.Read(buf, offset + total, count - total);
            if (r == 0) break;
            total += r;
        }
        return total;
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (Math.Abs(val) >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        return idx == 0 ? $"{bytes} B" : $"{val:F2} {units[idx]}";
    }
}
