using System.Security.Cryptography;
using System.Text;

namespace WtSynth.Core;

public static class Hashing
{
    public const int SampleChunkBytes = 64 * 1024; // 64 KiB head/mid/tail

    public static string ComputeQuickHash(string filePath, long? knownSize = null)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.None);
        long size = knownSize ?? fs.Length;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.ASCII.GetBytes($"size:{size}:"));

        if (size <= SampleChunkBytes * 3L)
        {
            byte[] buf = new byte[Math.Max(1, (int)size)];
            int read = ReadExact(fs, buf, 0, (int)size);
            if (read > 0) sha.AppendData(buf.AsSpan(0, read));
        }
        else
        {
            byte[] buf = new byte[SampleChunkBytes];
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

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static (string QuickHash, string Sha256) ComputeBoth(string filePath, long? knownSize = null)
    {
        // For small files (<= 192KB), read once into memory and compute both hashes with a single disk read
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        long size = knownSize ?? fs.Length;
        if (size <= SampleChunkBytes * 3L)
        {
            byte[] data = new byte[(int)size];
            int read = ReadExact(fs, data, 0, (int)size);
            ReadOnlySpan<byte> span = data.AsSpan(0, read);

            using var q = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            q.AppendData(Encoding.ASCII.GetBytes($"size:{size}:"));
            q.AppendData(span);
            string qHex = Convert.ToHexString(q.GetHashAndReset()).ToLowerInvariant();
            string fHex = Convert.ToHexString(SHA256.HashData(span)).ToLowerInvariant();
            return (qHex, fHex);
        }

        // Larger files: single sequential pass for SHA-256 + extract head/mid/tail in memory
        byte[] head = new byte[SampleChunkBytes];
        byte[] midBuf = new byte[SampleChunkBytes];
        byte[] tail = new byte[SampleChunkBytes];
        long midStart = Math.Max(0, (size / 2) - (SampleChunkBytes / 2));
        long tailStart = Math.Max(0, size - SampleChunkBytes);

        using var fullSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] ioBuf = new byte[1024 * 1024];
        long pos = 0;
        int n;
        while ((n = fs.Read(ioBuf, 0, ioBuf.Length)) > 0)
        {
            fullSha.AppendData(ioBuf.AsSpan(0, n));
            CopyOverlap(ioBuf, pos, n, 0, head);
            CopyOverlap(ioBuf, pos, n, midStart, midBuf);
            CopyOverlap(ioBuf, pos, n, tailStart, tail);
            pos += n;
        }

        using var qSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        qSha.AppendData(Encoding.ASCII.GetBytes($"size:{size}:"));
        qSha.AppendData(head);
        qSha.AppendData(midBuf);
        qSha.AppendData(tail);

        return (
            Convert.ToHexString(qSha.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(fullSha.GetHashAndReset()).ToLowerInvariant()
        );
    }

    private static void CopyOverlap(byte[] src, long srcOffset, int srcLen, long targetStart, byte[] target)
    {
        long targetEnd = targetStart + target.Length;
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
