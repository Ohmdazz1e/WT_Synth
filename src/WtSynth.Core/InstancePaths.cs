using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace WtSynth.Core;

internal static class InstancePaths
{
    internal const string Storage = ".wtsynth";
    internal static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    internal static string ValidateRelative(string path, bool internalPath = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\'))
            throw new InvalidDataException($"Invalid WOP path: {path}");

        string[] parts = path.Split('/');
        foreach (string part in parts)
        {
            string stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')
                || part.Any(c => c < 32 || "<>:\"|?*".Contains(c))
                || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
                || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT"))
                    && "123456789¹²³".Contains(stem[3])))
                throw new InvalidDataException($"Invalid WOP path: {path}");
        }

        if (!internalPath && Comparer.Equals(parts[0], Storage))
            throw new InvalidDataException($"Reserved WtSynth path: {path}");
        return path;
    }

    internal static string Root(string path)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (string? current = root; current != null; current = Path.GetDirectoryName(current))
            RejectReparsePoint(current);
        return root;
    }

    internal static string Resolve(string root, string relative, bool internalPath = false)
    {
        ValidateRelative(relative, internalPath);
        string full = root;
        foreach (string part in relative.Split('/'))
        {
            full = Path.Combine(full, part);
            RejectReparsePoint(full);
        }
        return full;
    }

    internal static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    internal static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"WtSynth cannot operate through a symbolic link or junction: {path}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static IEnumerable<string> Tree(string directory, bool directories = false)
    {
        RejectReparsePoint(directory);
        if (!Directory.Exists(directory)) yield break;
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            RejectReparsePoint(entry);
            if (Directory.Exists(entry))
            {
                if (directories) yield return entry;
                foreach (string child in Tree(entry, directories)) yield return child;
            }
            else
            {
                yield return entry;
            }
        }
    }

    internal static void Replace(string staged, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) MakeWritable(destination);
        RetryTransientWindowsLock(() => File.Move(staged, destination, overwrite: true));
    }

    internal static void MoveDirectory(string source, string destination) =>
        RetryTransientWindowsLock(() => Directory.Move(source, destination));

    internal static void MoveNewFile(string source, string destination) =>
        RetryTransientWindowsLock(() => File.Move(source, destination, overwrite: false));

    private static void RetryTransientWindowsLock(Action action)
    {
        int delayMs = 20;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < 8 && ex is (IOException or UnauthorizedAccessException)
                && ex is not FileNotFoundException and not DirectoryNotFoundException and not PathTooLongException
                && (ex.HResult & 0xffff) != 183 /* ERROR_ALREADY_EXISTS */)
            {
                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs * 2, 250);
            }
        }
    }

    internal static void DeleteFile(string path)
    {
        if (!File.Exists(path)) return;
        MakeWritable(path);
        File.Delete(path);
    }

    private static void MakeWritable(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    internal static async Task<string> CopyAndHashAsync(Stream source, Stream? destination, long size, CancellationToken ct)
        => (await TransferAsync(source, destination, size, hash: true, overlap: false, ct))!;

    internal static async Task<string?> TransferAsync(Stream source, Stream? destination, long size, bool hash,
        bool overlap, CancellationToken ct)
    {
        using var digest = hash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        int blockSize = size >= 8 * 1024 * 1024 ? 1024 * 1024 : 128 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(blockSize);
        byte[]? nextBuffer = overlap && size > blockSize ? ArrayPool<byte>.Shared.Rent(blockSize) : null;
        long remaining = size;
        try
        {
            int read = await source.ReadAsync(buffer.AsMemory(0, blockSize), ct);
            while (read != 0)
            {
                if (read > remaining) throw new InvalidDataException("File exceeded its declared size.");
                remaining -= read;
                digest?.AppendData(buffer, 0, read);
                if (nextBuffer != null && destination != null)
                {
                    var nextRead = source.ReadAsync(nextBuffer.AsMemory(0, blockSize), ct);
                    try { await destination.WriteAsync(buffer.AsMemory(0, read), ct); }
                    finally { read = await nextRead; }
                    (buffer, nextBuffer) = (nextBuffer, buffer);
                    continue;
                }
                if (destination != null) await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                read = await source.ReadAsync(buffer.AsMemory(0, blockSize), ct);
            }
            if (remaining != 0) throw new InvalidDataException("File ended before its declared size.");
            return digest == null ? null : Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (nextBuffer != null) ArrayPool<byte>.Shared.Return(nextBuffer);
        }
    }

    internal static FileStream OpenSequentialRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var file = OpenSequentialRead(path);
        return await CopyAndHashAsync(file, null, file.Length, ct);
    }

    internal static void WriteJson<T>(string destination, T value)
    {
        string temporary = destination + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, RecipeSerializer.JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        Replace(temporary, destination);
    }
}
