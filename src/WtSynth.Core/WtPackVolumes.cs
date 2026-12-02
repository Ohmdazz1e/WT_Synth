using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace WtSynth.Core;

public enum WtPackBackingKind
{
    SingleFile,
    SplitVolumes,
    ZipStoreEntry
}

public sealed record VolumeSegment(string FilePath, long LogicalOffset, long Length);

public sealed class WtPackSourceDescriptor
{
    public WtPackBackingKind BackingKind { get; init; }
    public string DisplayPath { get; init; } = "";
    public string LogicalBasePath { get; init; } = "";
    public IReadOnlyList<VolumeSegment> Segments { get; init; } = Array.Empty<VolumeSegment>();
    public long WindowOffset { get; init; }
    public long LogicalLength { get; init; }
    public long TotalDiskBytes { get; init; }
    public string? InnerZipEntryName { get; init; }

    public int VolumeCount => Segments.Count;
    public bool IsMultiVolume => BackingKind == WtPackBackingKind.SplitVolumes || Segments.Count > 1;
}

public sealed class PackConvertResult
{
    public string PrimaryOutputPath { get; set; } = "";
    public List<string> OutputVolumePaths { get; set; } = new();
    public int InputVolumeCount { get; set; }
    public int OutputVolumeCount => OutputVolumePaths.Count;
    public long TotalBytes { get; set; }
    public string SourceDescription { get; set; } = "";
    public double ElapsedSeconds { get; set; }
}

/// <summary>
/// Filesystem inspection helpers for FAT32 / FAT16 / exFAT / NTFS / ReFS / UNC compatibility.
/// </summary>
public static class FileSystemHelper
{
    public const long Fat32MaxFileBytes = 4L * 1024 * 1024 * 1024 - 1; // 4 GiB - 1 byte
    public const long Fat16MaxFileBytes = 2L * 1024 * 1024 * 1024 - 1; // 2 GiB - 1 byte
    public const long Fat32SafeSplitBytes = 3800L * 1024 * 1024;      // ~3.71 GiB (safe margin below 4 GiB)
    public const long Fat16SafeSplitBytes = 1900L * 1024 * 1024;      // ~1.86 GiB
    public const long MinSplitVolumeBytes = 64L * 1024;               // 64 KiB minimum

    public static string? GetDriveFormat(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return "SMB/UNC";

            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            var di = new DriveInfo(root);
            return di.IsReady ? di.DriveFormat : null;
        }
        catch
        {
            return null;
        }
    }

    public static bool SupportsHardLinks(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(path)) return false;

        string? format = GetDriveFormat(path);
        if (string.IsNullOrEmpty(format)) return false;

        return format.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
            || format.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
    }

    public static long? GetMaxSingleFileBytes(string path)
    {
        string? format = GetDriveFormat(path);
        if (string.IsNullOrEmpty(format)) return null;

        if (format.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
            return Fat32MaxFileBytes;
        if (format.Equals("FAT", StringComparison.OrdinalIgnoreCase)
            || format.Equals("FAT16", StringComparison.OrdinalIgnoreCase))
            return Fat16MaxFileBytes;
        return null;
    }

    public static long GetAutoSplitVolumeBytes(string path)
    {
        string? format = GetDriveFormat(path);
        if (string.IsNullOrEmpty(format)) return 0;

        if (format.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
            return Fat32SafeSplitBytes;
        if (format.Equals("FAT", StringComparison.OrdinalIgnoreCase)
            || format.Equals("FAT16", StringComparison.OrdinalIgnoreCase))
            return Fat16SafeSplitBytes;
        return 0;
    }

    /// <summary>
    /// Parses split size specification:
    ///   "0" / "none" / "off" -> 0 (single file)
    ///   "auto" / "fs"        -> auto-adapt to target filesystem (FAT32 -> 3800 MB, others -> 0)
    ///   "fat32"              -> 3800 MB
    ///   "1900M", "2G", "3.8GB", "1048576" -> exact bytes
    /// </summary>
    public static long ParseSplitSize(string? spec, string? targetPathForAuto = null)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return 0;

        string s = spec.Trim().ToLowerInvariant();
        if (s is "0" or "none" or "off" or "single")
            return 0;
        if (s is "auto" or "fs")
            return !string.IsNullOrEmpty(targetPathForAuto) ? GetAutoSplitVolumeBytes(targetPathForAuto) : 0;
        if (s is "fat32")
            return Fat32SafeSplitBytes;

        var m = Regex.Match(s, @"^(\d+(?:\.\d+)?)\s*(b|k|kb|kib|m|mb|mib|g|gb|gib)?$");
        if (!m.Success)
            throw new ArgumentException(L.F("core.err.split_spec_invalid", spec));

        double num = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        string unit = m.Groups[2].Value;
        double mult = unit switch
        {
            "" or "b" => 1.0,
            "k" or "kb" or "kib" => 1024.0,
            "m" or "mb" or "mib" => 1024.0 * 1024.0,
            "g" or "gb" or "gib" => 1024.0 * 1024.0 * 1024.0,
            _ => throw new ArgumentException(L.F("core.err.split_unit_unsupported", unit))
        };

        long bytes = (long)Math.Floor(num * mult);
        if (bytes == 0) return 0;
        if (bytes < MinSplitVolumeBytes)
            throw new ArgumentException(L.F("core.err.split_too_small_spec", Hashing.FormatBytes(MinSplitVolumeBytes), spec));

        return bytes;
    }

    /// <summary>
    /// Returns available free bytes on the volume containing path, or null for UNC/inaccessible drives.
    /// </summary>
    public static long? GetAvailableFreeSpaceBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return null;
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            var di = new DriveInfo(root);
            return di.IsReady ? di.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validates that the target volume has enough free disk space (including a modest safety buffer)
    /// before starting a large write/synthesis/pack operation.
    /// </summary>
    public static void EnsureSufficientDiskSpace(string targetPath, long requiredBytes, string? operationName = null)
    {
        if (requiredBytes <= 0) return;
        long? freeBytes = GetAvailableFreeSpaceBytes(targetPath);
        if (!freeBytes.HasValue) return;

        // Safety buffer: 2% of required bytes clamped between 32 MB and 256 MB (or 0 if requiredBytes < 32 MB)
        long margin = requiredBytes >= 32L * 1024 * 1024
            ? Math.Clamp(requiredBytes / 50, 32L * 1024 * 1024, 256L * 1024 * 1024)
            : 0;
        long needed = requiredBytes + margin;

        if (freeBytes.Value < needed)
        {
            string drive = Path.GetPathRoot(Path.GetFullPath(targetPath)) ?? targetPath;
            string opLabel = string.IsNullOrWhiteSpace(operationName)
                ? L.T("core.op.write")
                : WtSynthLocalization.FormatOperationName(operationName);
            throw new IOException(
                L.F("core.err.disk_space_insufficient", drive, opLabel, Hashing.FormatBytes(needed), Hashing.FormatBytes(freeBytes.Value)));
        }
    }
}

/// <summary>
/// Resolves single .wtpack files, multi-volume split .wtpack sets (.wtpack.001/.002, .wtpack.part001, .part001.wtpack),
/// and single or split .zip / .zip.001 archives containing a .wtpack payload.
/// </summary>
public static class WtPackVolumeResolver
{
    private static readonly Regex DotNumericSuffixRegex = new(@"^(.+\.(?:wtpack|zip))\.(\d{2,5})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DotPartSuffixRegex = new(@"^(.+\.wtpack)\.part(\d{1,5})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PreExtPartRegex = new(@"^(.+)\.part(\d{1,5})(\.wtpack)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GenericSplitZipRegex = new(@"^(.+\.zip)\.(\d{2,5})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsWtPackOrVolumePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string name = Path.GetFileName(path);
        if (name.EndsWith(".wtpack", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return true;
        if (DotNumericSuffixRegex.IsMatch(name)) return true;
        if (DotPartSuffixRegex.IsMatch(name)) return true;
        if (PreExtPartRegex.IsMatch(name)) return true;
        return false;
    }

    public static bool IsZipOrSplitZipPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string name = Path.GetFileName(path);
        return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || GenericSplitZipRegex.IsMatch(name);
    }

    public static bool Exists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path);
            if (File.Exists(full)) return true;
            if (full.EndsWith(".wtpack", StringComparison.OrdinalIgnoreCase)
                || full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(full + ".001")) return true;
                if (File.Exists(full + ".01")) return true;
                if (File.Exists(full + ".part001")) return true;
                if (File.Exists(full + ".part1")) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Normalizes "foo.wtpack.001" or "foo.wtpack.part001" -> "foo.wtpack".</summary>
    public static string NormalizeBasePackPath(string path)
    {
        string full = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(full) ?? "";
        string file = Path.GetFileName(full);

        var m1 = DotNumericSuffixRegex.Match(file);
        if (m1.Success) return Path.Combine(dir, m1.Groups[1].Value);

        var m2 = DotPartSuffixRegex.Match(file);
        if (m2.Success) return Path.Combine(dir, m2.Groups[1].Value);

        var m3 = PreExtPartRegex.Match(file);
        if (m3.Success) return Path.Combine(dir, m3.Groups[1].Value + m3.Groups[3].Value);

        return full;
    }

    public static string GetVolumePath(string basePackPath, int oneBasedIndex, int digits = 3)
        => $"{basePackPath}.{oneBasedIndex.ToString($"D{digits}", CultureInfo.InvariantCulture)}";

    /// <summary>Deletes pre-existing consecutive .001, .002, ... files for basePackPath before writing a fresh split set.</summary>
    public static void CleanupExistingSplitVolumes(string basePackPath, int digits = 3)
    {
        string normalized = NormalizeBasePackPath(basePackPath);
        string? dir = Path.GetDirectoryName(normalized);
        string baseName = Path.GetFileName(normalized);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

        string pattern = $"{baseName}.*";
        foreach (string candidate in Directory.EnumerateFiles(dir, pattern))
        {
            string fname = Path.GetFileName(candidate);
            if (fname.Length <= baseName.Length + 1) continue;
            string tail = fname[(baseName.Length + 1)..];
            if (tail.Length >= 2 && tail.All(char.IsAsciiDigit))
            {
                try
                {
                    File.SetAttributes(candidate, FileAttributes.Normal);
                    File.Delete(candidate);
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// Resolves any .wtpack input (single file, split .wtpack.001/.002, .part001, or .zip/.zip.001 containing Store .wtpack)
    /// into a WtPackSourceDescriptor ready for O(1) random-access reading.
    /// </summary>
    public static WtPackSourceDescriptor Resolve(string inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException(L.T("core.err.pack_path_empty"), nameof(inputPath));

        string full = Path.GetFullPath(inputPath);

        // 1. ZIP / Split ZIP (.zip or .zip.001)
        if (IsZipOrSplitZipPath(full))
        {
            var zipSegments = ResolveRawSegments(full, out string zipBase, out string zipDisplay);
            long totalZipBytes = zipSegments.Sum(s => s.Length);
            var rawDesc = new WtPackSourceDescriptor
            {
                BackingKind = zipSegments.Count > 1 ? WtPackBackingKind.SplitVolumes : WtPackBackingKind.SingleFile,
                DisplayPath = zipDisplay,
                LogicalBasePath = zipBase,
                Segments = zipSegments,
                WindowOffset = 0,
                LogicalLength = totalZipBytes,
                TotalDiskBytes = totalZipBytes
            };

            using var zipStream = new SegmentedReadStream(rawDesc);
            var entry = ZipStoreLocator.FindWtPackEntry(zipStream)
                ?? throw new InvalidDataException(L.F("core.err.zip_no_wtpack", Path.GetFileName(zipDisplay)));

            if (entry.CompressionMethod != 0)
            {
                throw new InvalidDataException(
                    L.F("core.err.zip_compressed_unsupported", Path.GetFileName(zipDisplay), entry.EntryName, entry.CompressionMethod));
            }

            return new WtPackSourceDescriptor
            {
                BackingKind = WtPackBackingKind.ZipStoreEntry,
                DisplayPath = zipDisplay,
                LogicalBasePath = zipBase,
                Segments = zipSegments,
                WindowOffset = entry.DataOffset,
                LogicalLength = entry.UncompressedSize,
                TotalDiskBytes = totalZipBytes,
                InnerZipEntryName = entry.EntryName
            };
        }

        // 2. Native single .wtpack or split .wtpack.001 / .part001 / .part1.wtpack
        var segments = ResolveRawSegments(full, out string basePath, out string displayPath);
        long totalLen = segments.Sum(s => s.Length);
        return new WtPackSourceDescriptor
        {
            BackingKind = segments.Count > 1 ? WtPackBackingKind.SplitVolumes : WtPackBackingKind.SingleFile,
            DisplayPath = displayPath,
            LogicalBasePath = basePath,
            Segments = segments,
            WindowOffset = 0,
            LogicalLength = totalLen,
            TotalDiskBytes = totalLen
        };
    }

    /// <summary>Resolves raw consecutive file segments (without interpreting ZIP internals).</summary>
    internal static List<VolumeSegment> ResolveRawSegments(string fullPath, out string basePath, out string displayPath)
    {
        string dir = Path.GetDirectoryName(fullPath) ?? "";
        string file = Path.GetFileName(fullPath);

        // Case A: explicit .001 / .01 suffix
        var mNum = DotNumericSuffixRegex.Match(file);
        if (mNum.Success)
        {
            string prefix = mNum.Groups[1].Value;
            int digits = mNum.Groups[2].Value.Length;
            basePath = Path.Combine(dir, prefix);
            var list = CollectNumberedVolumes(dir, prefix + ".", "", digits);
            displayPath = list[0].FilePath;
            return list;
        }

        // Case B: explicit .wtpack.part001 / .wtpack.part1
        var mPart = DotPartSuffixRegex.Match(file);
        if (mPart.Success)
        {
            string prefix = mPart.Groups[1].Value;
            string numStr = mPart.Groups[2].Value;
            int digits = numStr.StartsWith('0') ? numStr.Length : 1;
            basePath = Path.Combine(dir, prefix);
            var list = CollectNumberedVolumes(dir, prefix + ".part", "", digits);
            displayPath = list[0].FilePath;
            return list;
        }

        // Case C: explicit foo.part001.wtpack / foo.part1.wtpack
        var mPre = PreExtPartRegex.Match(file);
        if (mPre.Success)
        {
            string head = mPre.Groups[1].Value;
            string numStr = mPre.Groups[2].Value;
            string tail = mPre.Groups[3].Value;
            int digits = numStr.StartsWith('0') ? numStr.Length : 1;
            basePath = Path.Combine(dir, head + tail);
            var list = CollectNumberedVolumes(dir, head + ".part", tail, digits);
            displayPath = list[0].FilePath;
            return list;
        }

        // Case D: plain file exists directly
        if (File.Exists(fullPath))
        {
            basePath = fullPath;
            displayPath = fullPath;
            long len = new FileInfo(fullPath).Length;
            return [new VolumeSegment(fullPath, 0, len)];
        }

        // Case E: base path passed (e.g. foo.wtpack), probe auto-split volumes (.001, .01, .part001, .part1)
        if (File.Exists(fullPath + ".001"))
        {
            basePath = fullPath;
            var list = CollectNumberedVolumes(dir, file + ".", "", 3);
            displayPath = list[0].FilePath;
            return list;
        }
        if (File.Exists(fullPath + ".01"))
        {
            basePath = fullPath;
            var list = CollectNumberedVolumes(dir, file + ".", "", 2);
            displayPath = list[0].FilePath;
            return list;
        }
        if (File.Exists(fullPath + ".part001"))
        {
            basePath = fullPath;
            var list = CollectNumberedVolumes(dir, file + ".part", "", 3);
            displayPath = list[0].FilePath;
            return list;
        }
        if (File.Exists(fullPath + ".part1"))
        {
            basePath = fullPath;
            var list = CollectNumberedVolumes(dir, file + ".part", "", 1);
            displayPath = list[0].FilePath;
            return list;
        }

        throw new FileNotFoundException(L.F("core.err.pack_file_not_found", fullPath), fullPath);
    }

    private static List<VolumeSegment> CollectNumberedVolumes(string dir, string prefix, string suffix, int digits)
    {
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException(L.F("core.err.vol_dir_not_found", dir));

        // Scan directory for all matching volume numbers so we can detect missing gaps accurately
        var found = new SortedDictionary<int, string>();
        foreach (string f in Directory.EnumerateFiles(dir))
        {
            string name = Path.GetFileName(f);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(suffix) && !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

            int numLen = name.Length - prefix.Length - suffix.Length;
            if (numLen <= 0) continue;
            string mid = name.Substring(prefix.Length, numLen);
            if (!mid.All(char.IsAsciiDigit)) continue;
            if (int.TryParse(mid, NumberStyles.None, CultureInfo.InvariantCulture, out int volNum) && volNum >= 1)
            {
                // Prefer exact digit width match if duplicates exist
                if (!found.ContainsKey(volNum) || mid.Length == digits)
                    found[volNum] = Path.GetFullPath(f);
            }
        }

        if (found.Count == 0)
            throw new FileNotFoundException(L.F("core.err.vol_prefix_not_found", dir, prefix));

        int maxVol = found.Keys.Max();
        var segments = new List<VolumeSegment>(found.Count);
        long logicalOffset = 0;

        for (int i = 1; i <= maxVol; i++)
        {
            if (!found.TryGetValue(i, out string? volPath))
            {
                string expectedName = $"{prefix}{i.ToString($"D{digits}", CultureInfo.InvariantCulture)}{suffix}";
                string higherName = Path.GetFileName(found[maxVol]);
                throw new InvalidDataException(L.F("core.err.vol_missing_part", i, expectedName, higherName));
            }

            long len = new FileInfo(volPath).Length;
            if (len <= 0)
                throw new InvalidDataException(L.F("core.err.vol_empty", volPath));

            segments.Add(new VolumeSegment(volPath, logicalOffset, len));
            logicalOffset += len;
        }

        return segments;
    }
}

/// <summary>
/// Pure-C# ZIP / ZIP64 Central Directory &amp; Local File Header inspector.
/// Locates the exact raw payload offset of a .wtpack entry inside a single or split .zip archive
/// so Store-compressed .wtpack entries can be random-accessed in O(1) without extraction.
/// </summary>
internal static class ZipStoreLocator
{
    internal sealed record ZipWtPackEntryInfo(string EntryName, ushort CompressionMethod, long DataOffset, long UncompressedSize);

    public static ZipWtPackEntryInfo? FindWtPackEntry(Stream zipStream)
    {
        if (!zipStream.CanSeek || zipStream.Length < 22)
            return null;

        long fileLen = zipStream.Length;
        int searchLen = (int)Math.Min(fileLen, 65557);
        long searchStart = fileLen - searchLen;

        byte[] tail = new byte[searchLen];
        zipStream.Seek(searchStart, SeekOrigin.Begin);
        zipStream.ReadExactly(tail);

        // Find End of Central Directory (PK\x05\x06 = 0x06054b50) from the end
        int eocdRel = -1;
        for (int i = searchLen - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                if (i + 22 + commentLen == searchLen)
                {
                    eocdRel = i;
                    break;
                }
            }
        }
        if (eocdRel < 0)
            return null;

        long eocdPos = searchStart + eocdRel;
        long totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdRel + 10, 2));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdRel + 12, 4));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdRel + 16, 4));

        // Handle ZIP64 (>4 GiB archives, which is typical for 5+ GB .wtpack)
        if (totalEntries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF)
        {
            long locatorPos = eocdPos - 20;
            if (locatorPos < 0) return null;

            byte[] locBuf = new byte[20];
            zipStream.Seek(locatorPos, SeekOrigin.Begin);
            zipStream.ReadExactly(locBuf);
            if (BinaryPrimitives.ReadUInt32LittleEndian(locBuf.AsSpan(0, 4)) != 0x07064B50)
                return null;

            long zip64EocdPos = BinaryPrimitives.ReadInt64LittleEndian(locBuf.AsSpan(8, 8));
            if (zip64EocdPos < 0 || zip64EocdPos + 56 > fileLen)
                return null;

            byte[] z64 = new byte[56];
            zipStream.Seek(zip64EocdPos, SeekOrigin.Begin);
            zipStream.ReadExactly(z64);
            if (BinaryPrimitives.ReadUInt32LittleEndian(z64.AsSpan(0, 4)) != 0x06064B50)
                return null;

            totalEntries = BinaryPrimitives.ReadInt64LittleEndian(z64.AsSpan(32, 8));
            cdSize = BinaryPrimitives.ReadInt64LittleEndian(z64.AsSpan(40, 8));
            cdOffset = BinaryPrimitives.ReadInt64LittleEndian(z64.AsSpan(48, 8));
        }

        if (cdOffset < 0 || cdSize <= 0 || cdOffset + cdSize > fileLen)
            return null;

        // Walk Central Directory entries
        zipStream.Seek(cdOffset, SeekOrigin.Begin);
        byte[] hdr = new byte[46];
        long cdEnd = cdOffset + cdSize;

        for (long idx = 0; idx < totalEntries && zipStream.Position + 46 <= cdEnd; idx++)
        {
            zipStream.ReadExactly(hdr);
            if (BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0, 4)) != 0x02014B50)
                break;

            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(10, 2));
            uint comp32 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(20, 4));
            uint uncomp32 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(24, 4));
            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(28, 2));
            ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(30, 2));
            ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(32, 2));
            uint lfhOff32 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(42, 4));

            byte[] nameBytes = new byte[nameLen];
            zipStream.ReadExactly(nameBytes);
            string entryName = Encoding.UTF8.GetString(nameBytes);

            byte[] extraBytes = extraLen > 0 ? new byte[extraLen] : Array.Empty<byte>();
            if (extraLen > 0) zipStream.ReadExactly(extraBytes);
            if (commentLen > 0) zipStream.Seek(commentLen, SeekOrigin.Current);

            if (!entryName.EndsWith(".wtpack", StringComparison.OrdinalIgnoreCase))
                continue;

            long uncompSize = uncomp32;
            long compSize = comp32;
            long lfhOffset = lfhOff32;

            if (uncomp32 == 0xFFFFFFFF || comp32 == 0xFFFFFFFF || lfhOff32 == 0xFFFFFFFF)
            {
                ParseZip64Extra(extraBytes, uncomp32 == 0xFFFFFFFF, comp32 == 0xFFFFFFFF, lfhOff32 == 0xFFFFFFFF,
                    ref uncompSize, ref compSize, ref lfhOffset);
            }

            // Read Local File Header to get exact payload data offset
            if (lfhOffset < 0 || lfhOffset + 30 > fileLen)
                return null;

            byte[] lfh = new byte[30];
            zipStream.Seek(lfhOffset, SeekOrigin.Begin);
            zipStream.ReadExactly(lfh);
            if (BinaryPrimitives.ReadUInt32LittleEndian(lfh.AsSpan(0, 4)) != 0x04034B50)
                return null;

            ushort lfhNameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh.AsSpan(26, 2));
            ushort lfhExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh.AsSpan(28, 2));
            long dataOffset = lfhOffset + 30 + lfhNameLen + lfhExtraLen;

            return new ZipWtPackEntryInfo(entryName, method, dataOffset, uncompSize);
        }

        return null;
    }

    private static void ParseZip64Extra(
        byte[] extra,
        bool needUncomp,
        bool needComp,
        bool needOffset,
        ref long uncompSize,
        ref long compSize,
        ref long lfhOffset)
    {
        int p = 0;
        while (p + 4 <= extra.Length)
        {
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra.AsSpan(p, 2));
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(extra.AsSpan(p + 2, 2));
            p += 4;
            if (p + len > extra.Length) break;

            if (id == 0x0001)
            {
                int q = p;
                if (needUncomp && q + 8 <= p + len)
                {
                    uncompSize = BinaryPrimitives.ReadInt64LittleEndian(extra.AsSpan(q, 8));
                    q += 8;
                }
                if (needComp && q + 8 <= p + len)
                {
                    compSize = BinaryPrimitives.ReadInt64LittleEndian(extra.AsSpan(q, 8));
                    q += 8;
                }
                if (needOffset && q + 8 <= p + len)
                {
                    lfhOffset = BinaryPrimitives.ReadInt64LittleEndian(extra.AsSpan(q, 8));
                }
                return;
            }
            p += len;
        }
    }
}

/// <summary>
/// Seekable, read-only stream seamlessly concatenating 1+ physical volume files
/// (and an optional byte window for Store-compressed ZIP entries) into a single logical byte stream.
/// Lazily keeps at most 1 OS file handle open at a time per instance.
/// </summary>
public sealed class SegmentedReadStream : Stream
{
    private readonly IReadOnlyList<VolumeSegment> _segments;
    private readonly long _windowOffset;
    private readonly long _logicalLength;
    private readonly int _bufferSize;
    private readonly FileOptions _fileOptions;

    private long _pos;
    private int _currentSegIdx = -1;
    private FileStream? _currentStream;

    public SegmentedReadStream(WtPackSourceDescriptor source, bool useAsync = false, int bufferSize = 256 * 1024)
    {
        _segments = source.Segments;
        _windowOffset = source.WindowOffset;
        _logicalLength = source.LogicalLength;
        _bufferSize = bufferSize;
        _fileOptions = useAsync ? FileOptions.Asynchronous : FileOptions.None;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _logicalLength;

    public override long Position
    {
        get => _pos;
        set
        {
            if (value < 0 || value > _logicalLength)
                throw new ArgumentOutOfRangeException(nameof(value));
            _pos = value;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            SeekOrigin.End => _logicalLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0 || target > _logicalLength)
            throw new IOException(L.F("core.err.seek_out_of_bounds", target, _logicalLength));
        _pos = target;
        return _pos;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0 || _pos >= _logicalLength) return 0;

        int totalRead = 0;
        while (count > 0 && _pos < _logicalLength)
        {
            long rawPos = _windowOffset + _pos;
            int segIdx = FindSegmentIndex(rawPos);
            var seg = _segments[segIdx];
            long segOffset = rawPos - seg.LogicalOffset;
            long segRemaining = seg.Length - segOffset;
            long logicalRemaining = _logicalLength - _pos;

            int toRead = (int)Math.Min(count, Math.Min(segRemaining, logicalRemaining));
            var fs = EnsureSegmentStream(segIdx, seg.FilePath);
            if (fs.Position != segOffset)
                fs.Seek(segOffset, SeekOrigin.Begin);

            int n = fs.Read(buffer, offset, toRead);
            if (n <= 0) break;

            _pos += n;
            offset += n;
            count -= n;
            totalRead += n;
        }
        return totalRead;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length <= 0 || _pos >= _logicalLength) return 0;

        int totalRead = 0;
        while (totalRead < buffer.Length && _pos < _logicalLength)
        {
            long rawPos = _windowOffset + _pos;
            int segIdx = FindSegmentIndex(rawPos);
            var seg = _segments[segIdx];
            long segOffset = rawPos - seg.LogicalOffset;
            long segRemaining = seg.Length - segOffset;
            long logicalRemaining = _logicalLength - _pos;

            int toRead = (int)Math.Min(buffer.Length - totalRead, Math.Min(segRemaining, logicalRemaining));
            var fs = EnsureSegmentStream(segIdx, seg.FilePath);
            if (fs.Position != segOffset)
                fs.Seek(segOffset, SeekOrigin.Begin);

            int n = await fs.ReadAsync(buffer.Slice(totalRead, toRead), cancellationToken);
            if (n <= 0) break;

            _pos += n;
            totalRead += n;
        }
        return totalRead;
    }

    private int FindSegmentIndex(long rawPos)
    {
        if (_currentSegIdx >= 0 && _currentSegIdx < _segments.Count)
        {
            var cur = _segments[_currentSegIdx];
            if (rawPos >= cur.LogicalOffset && rawPos < cur.LogicalOffset + cur.Length)
                return _currentSegIdx;
            if (_currentSegIdx + 1 < _segments.Count)
            {
                var next = _segments[_currentSegIdx + 1];
                if (rawPos >= next.LogicalOffset && rawPos < next.LogicalOffset + next.Length)
                    return _currentSegIdx + 1;
            }
        }

        int lo = 0, hi = _segments.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var seg = _segments[mid];
            if (rawPos < seg.LogicalOffset)
                hi = mid - 1;
            else if (rawPos >= seg.LogicalOffset + seg.Length)
                lo = mid + 1;
            else
                return mid;
        }
        throw new IOException(L.F("core.err.offset_outside_segments", rawPos));
    }

    private FileStream EnsureSegmentStream(int segIdx, string filePath)
    {
        if (_currentSegIdx == segIdx && _currentStream != null)
            return _currentStream;

        _currentStream?.Dispose();
        _currentStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, _bufferSize, _fileOptions);
        _currentSegIdx = segIdx;
        return _currentStream;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _currentStream?.Dispose();
            _currentStream = null;
            _currentSegIdx = -1;
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Lightweight, stateless random-access reader over shared pre-opened SafeFileHandles
/// using .NET RandomAccess APIs. Enables lock-free multi-threaded extraction from .wtpack
/// without per-object OS file open/close churn.
/// </summary>
internal sealed class RandomAccessSegmentedStream : Stream
{
    private readonly IReadOnlyList<VolumeSegment> _segments;
    private readonly SafeFileHandle[] _handles;
    private readonly long _windowOffset;
    private readonly long _logicalLength;
    private long _pos;
    private int _lastSegIdx;

    public RandomAccessSegmentedStream(WtPackSourceDescriptor source, SafeFileHandle[] sharedHandles)
    {
        _segments = source.Segments;
        _handles = sharedHandles;
        _windowOffset = source.WindowOffset;
        _logicalLength = source.LogicalLength;
        _lastSegIdx = 0;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _logicalLength;

    public override long Position
    {
        get => _pos;
        set
        {
            if (value < 0 || value > _logicalLength)
                throw new ArgumentOutOfRangeException(nameof(value));
            _pos = value;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            SeekOrigin.End => _logicalLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0 || target > _logicalLength)
            throw new IOException(L.F("core.err.seek_out_of_bounds", target, _logicalLength));
        _pos = target;
        return _pos;
    }

    public override int Read(byte[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0 || _pos >= _logicalLength) return 0;

        int totalRead = 0;
        while (totalRead < buffer.Length && _pos < _logicalLength)
        {
            long rawPos = _windowOffset + _pos;
            int segIdx = FindSegmentIndex(rawPos);
            var seg = _segments[segIdx];
            long segOffset = rawPos - seg.LogicalOffset;
            long segRemaining = seg.Length - segOffset;
            long logicalRemaining = _logicalLength - _pos;

            int toRead = (int)Math.Min(buffer.Length - totalRead, Math.Min(segRemaining, logicalRemaining));
            int n = RandomAccess.Read(_handles[segIdx], buffer.Slice(totalRead, toRead), segOffset);
            if (n <= 0) break;

            _pos += n;
            totalRead += n;
        }
        return totalRead;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0 || _pos >= _logicalLength) return 0;

        int totalRead = 0;
        while (totalRead < buffer.Length && _pos < _logicalLength)
        {
            long rawPos = _windowOffset + _pos;
            int segIdx = FindSegmentIndex(rawPos);
            var seg = _segments[segIdx];
            long segOffset = rawPos - seg.LogicalOffset;
            long segRemaining = seg.Length - segOffset;
            long logicalRemaining = _logicalLength - _pos;

            int toRead = (int)Math.Min(buffer.Length - totalRead, Math.Min(segRemaining, logicalRemaining));
            int n = await RandomAccess.ReadAsync(_handles[segIdx], buffer.Slice(totalRead, toRead), segOffset, cancellationToken);
            if (n <= 0) break;

            _pos += n;
            totalRead += n;
        }
        return totalRead;
    }

    private int FindSegmentIndex(long rawPos)
    {
        if (_lastSegIdx >= 0 && _lastSegIdx < _segments.Count)
        {
            var cur = _segments[_lastSegIdx];
            if (rawPos >= cur.LogicalOffset && rawPos < cur.LogicalOffset + cur.Length)
                return _lastSegIdx;
            if (_lastSegIdx + 1 < _segments.Count)
            {
                var next = _segments[_lastSegIdx + 1];
                if (rawPos >= next.LogicalOffset && rawPos < next.LogicalOffset + next.Length)
                {
                    _lastSegIdx++;
                    return _lastSegIdx;
                }
            }
        }

        int lo = 0, hi = _segments.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var seg = _segments[mid];
            if (rawPos < seg.LogicalOffset)
                hi = mid - 1;
            else if (rawPos >= seg.LogicalOffset + seg.Length)
                lo = mid + 1;
            else
            {
                _lastSegIdx = mid;
                return mid;
            }
        }
        throw new IOException(L.F("core.err.offset_outside_segments", rawPos));
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// Streaming multi-volume writer that strictly caps every output volume file at maxVolumeBytes.
/// Writes a single file when maxVolumeBytes &lt;= 0, or sequential .001 / .002 / ... volumes when &gt; 0.
/// </summary>
public sealed class SegmentedWriteStream : Stream
{
    private readonly string _basePackPath;
    private readonly long _maxVolumeBytes;
    private readonly bool _keepSingleVolumePlainName;
    private readonly int _bufferSize;
    private readonly List<string> _volumePaths = new();

    private FileStream? _currentStream;
    private int _currentVolumeIndex;
    private long _currentVolumeBytes;
    private long _totalBytesWritten;
    private bool _completed;
    private bool _aborted;

    public SegmentedWriteStream(
        string outputPath,
        long maxVolumeBytes = 0,
        bool keepSingleVolumePlainName = true,
        int bufferSize = 1024 * 1024)
    {
        if (maxVolumeBytes > 0 && maxVolumeBytes < FileSystemHelper.MinSplitVolumeBytes)
            throw new ArgumentOutOfRangeException(nameof(maxVolumeBytes), L.F("core.err.split_too_small", Hashing.FormatBytes(FileSystemHelper.MinSplitVolumeBytes)));

        _basePackPath = WtPackVolumeResolver.NormalizeBasePackPath(outputPath);
        _maxVolumeBytes = maxVolumeBytes;
        _keepSingleVolumePlainName = keepSingleVolumePlainName;
        _bufferSize = bufferSize;

        Directory.CreateDirectory(Path.GetDirectoryName(_basePackPath)!);

        if (_maxVolumeBytes > 0)
        {
            WtPackVolumeResolver.CleanupExistingSplitVolumes(_basePackPath);
            OpenNextVolume();
        }
        else
        {
            _volumePaths.Add(_basePackPath);
            _currentStream = new FileStream(_basePackPath, FileMode.Create, FileAccess.Write, FileShare.None, _bufferSize);
            _currentVolumeIndex = 1;
        }
    }

    public string BasePackPath => _basePackPath;
    public long MaxVolumeBytes => _maxVolumeBytes;
    public long TotalBytesWritten => _totalBytesWritten;
    public IReadOnlyList<string> OutputVolumePaths => _volumePaths;
    public string PrimaryOutputPath => _volumePaths.Count > 0 ? _volumePaths[0] : _basePackPath;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _totalBytesWritten;
    public override long Position { get => _totalBytesWritten; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (_completed) throw new ObjectDisposedException(nameof(SegmentedWriteStream));
        if (count <= 0) return;

        if (_maxVolumeBytes <= 0)
        {
            _currentStream!.Write(buffer, offset, count);
            _currentVolumeBytes += count;
            _totalBytesWritten += count;
            return;
        }

        while (count > 0)
        {
            long spaceLeft = _maxVolumeBytes - _currentVolumeBytes;
            if (spaceLeft <= 0)
            {
                OpenNextVolume();
                spaceLeft = _maxVolumeBytes;
            }

            int toWrite = (int)Math.Min(count, spaceLeft);
            _currentStream!.Write(buffer, offset, toWrite);
            _currentVolumeBytes += toWrite;
            _totalBytesWritten += toWrite;
            offset += toWrite;
            count -= toWrite;
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (_completed) throw new ObjectDisposedException(nameof(SegmentedWriteStream));
        if (buffer.Length == 0) return;

        if (_maxVolumeBytes <= 0)
        {
            _currentStream!.Write(buffer);
            _currentVolumeBytes += buffer.Length;
            _totalBytesWritten += buffer.Length;
            return;
        }

        int offset = 0;
        int remaining = buffer.Length;
        while (remaining > 0)
        {
            long spaceLeft = _maxVolumeBytes - _currentVolumeBytes;
            if (spaceLeft <= 0)
            {
                OpenNextVolume();
                spaceLeft = _maxVolumeBytes;
            }

            int toWrite = (int)Math.Min(remaining, spaceLeft);
            _currentStream!.Write(buffer.Slice(offset, toWrite));
            _currentVolumeBytes += toWrite;
            _totalBytesWritten += toWrite;
            offset += toWrite;
            remaining -= toWrite;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_completed) throw new ObjectDisposedException(nameof(SegmentedWriteStream));
        if (buffer.Length == 0) return;

        if (_maxVolumeBytes <= 0)
        {
            await _currentStream!.WriteAsync(buffer, cancellationToken);
            _currentVolumeBytes += buffer.Length;
            _totalBytesWritten += buffer.Length;
            return;
        }

        int offset = 0;
        int remaining = buffer.Length;
        while (remaining > 0)
        {
            long spaceLeft = _maxVolumeBytes - _currentVolumeBytes;
            if (spaceLeft <= 0)
            {
                OpenNextVolume();
                spaceLeft = _maxVolumeBytes;
            }

            int toWrite = (int)Math.Min(remaining, spaceLeft);
            await _currentStream!.WriteAsync(buffer.Slice(offset, toWrite), cancellationToken);
            _currentVolumeBytes += toWrite;
            _totalBytesWritten += toWrite;
            offset += toWrite;
            remaining -= toWrite;
        }
    }

    private void OpenNextVolume()
    {
        if (_currentStream != null)
        {
            _currentStream.Flush();
            _currentStream.Dispose();
            _currentStream = null;
        }

        _currentVolumeIndex++;
        string volPath = WtPackVolumeResolver.GetVolumePath(_basePackPath, _currentVolumeIndex);
        _volumePaths.Add(volPath);
        _currentStream = new FileStream(volPath, FileMode.Create, FileAccess.Write, FileShare.None, _bufferSize);
        _currentVolumeBytes = 0;
    }

    public void CompleteAndClose()
    {
        if (_completed || _aborted) return;
        _completed = true;

        if (_currentStream != null)
        {
            _currentStream.Flush();
            _currentStream.Dispose();
            _currentStream = null;
        }

        // If split mode was enabled but the entire package fit into 1 volume and plain naming is preferred,
        // rename foo.wtpack.001 -> foo.wtpack cleanly.
        if (_maxVolumeBytes > 0 && _volumePaths.Count == 1 && _keepSingleVolumePlainName)
        {
            string onlyVol = _volumePaths[0];
            if (!onlyVol.Equals(_basePackPath, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(_basePackPath))
                {
                    File.SetAttributes(_basePackPath, FileAttributes.Normal);
                    File.Delete(_basePackPath);
                }
                File.Move(onlyVol, _basePackPath);
                _volumePaths[0] = _basePackPath;
            }
        }
    }

    /// <summary>
    /// Closes any active file handle and deletes all incomplete partial output volumes created so far.
    /// Prevents cancelled/failed pack builds from leaving corrupt half-written archives behind.
    /// </summary>
    public void AbortAndCleanup()
    {
        if (_completed || _aborted) return;
        _aborted = true;

        try
        {
            _currentStream?.Dispose();
        }
        catch { }
        finally
        {
            _currentStream = null;
        }

        foreach (string volPath in _volumePaths)
        {
            try
            {
                if (File.Exists(volPath))
                {
                    File.SetAttributes(volPath, FileAttributes.Normal);
                    File.Delete(volPath);
                }
            }
            catch { }
        }
    }

    public override void Flush() => _currentStream?.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (!_completed && !_aborted)
            {
                // Uncommitted stream disposed (e.g. cancelled or exception thrown):
                // clean up incomplete files instead of finalizing a broken package.
                AbortAndCleanup();
            }
            else if (_currentStream != null)
            {
                _currentStream.Dispose();
                _currentStream = null;
            }
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// High-speed streaming converter between single .wtpack, multi-volume .wtpack.001/.002,
/// and single or split .zip/.zip.001 archives (supporting both Store and Deflate ZIP entries without &gt;4GB temp files).
/// </summary>
public static class WtPackVolumeTools
{
    public static async Task<PackConvertResult> ConvertOrSplitAsync(
        string inputPath,
        string outputPath,
        long maxVolumeBytes,
        bool keepSingleVolumePlainName = false,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string fullIn = Path.GetFullPath(inputPath);
        string outBase = WtPackVolumeResolver.NormalizeBasePackPath(outputPath);

        // Resolve raw segments of input (works for .wtpack, .wtpack.001, .zip, .zip.001)
        var inSegments = WtPackVolumeResolver.ResolveRawSegments(fullIn, out string inBase, out string inDisplay);

        // Guard against overwriting input volumes in-place while streaming!
        if (inBase.Equals(outBase, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.T("core.err.output_same_as_input"));

        bool isZip = WtPackVolumeResolver.IsZipOrSplitZipPath(fullIn);
        long expectedOutputBytes = 0;
        string sourceDesc = "";

        long totalRawIn = inSegments.Sum(s => s.Length);
        var rawInDesc = new WtPackSourceDescriptor
        {
            BackingKind = inSegments.Count > 1 ? WtPackBackingKind.SplitVolumes : WtPackBackingKind.SingleFile,
            DisplayPath = inDisplay,
            LogicalBasePath = inBase,
            Segments = inSegments,
            WindowOffset = 0,
            LogicalLength = totalRawIn,
            TotalDiskBytes = totalRawIn
        };

        // Pre-validate single-file filesystem limit (e.g. refusing to merge >4GB onto FAT32)
        long? maxFsFile = maxVolumeBytes <= 0 ? FileSystemHelper.GetMaxSingleFileBytes(outBase) : null;
        if (maxVolumeBytes > 0)
        {
            long? fsLimit = FileSystemHelper.GetMaxSingleFileBytes(outBase);
            if (fsLimit.HasValue && maxVolumeBytes > fsLimit.Value)
            {
                string fmt = FileSystemHelper.GetDriveFormat(outBase) ?? L.T("core.common.current_fs");
                throw new InvalidOperationException(
                    L.F("core.err.pack_fs_split_limit", fmt, Hashing.FormatBytes(fsLimit.Value), Hashing.FormatBytes(maxVolumeBytes)));
            }
        }

        string primaryOut = "";
        List<string> outVolumes = new();
        long writtenBytes = 0;

        await Task.Run(async () =>
        {
            if (isZip)
            {
                using var zipRawStream = new SegmentedReadStream(rawInDesc, useAsync: true);
                using var archive = new ZipArchive(zipRawStream, ZipArchiveMode.Read, leaveOpen: false);
                var wtEntry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".wtpack", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException(L.F("core.err.zip_no_wtpack", Path.GetFileName(inDisplay)));

                expectedOutputBytes = wtEntry.Length;
                sourceDesc = $"{Path.GetFileName(inDisplay)} -> {wtEntry.FullName}";
                CheckSingleFileFsLimit(maxFsFile, expectedOutputBytes, outBase);
                FileSystemHelper.EnsureSufficientDiskSpace(outBase, expectedOutputBytes, L.T("core.op.convert_split"));

                await using var entryStream = wtEntry.Open();
                using var writer = new SegmentedWriteStream(outBase, maxVolumeBytes, keepSingleVolumePlainName);
                writtenBytes = await CopyWithProgressAsync(entryStream, writer, expectedOutputBytes, "convert_pack", wtEntry.FullName, progress, ct);
                writer.CompleteAndClose();
                primaryOut = writer.PrimaryOutputPath;
                outVolumes = writer.OutputVolumePaths.ToList();
            }
            else
            {
                // Validate input framing before copying. Probing encrypted packs does not require a password.
                var headerInfo = WtPackReader.Probe(fullIn);
                expectedOutputBytes = headerInfo.PackageFileSize;
                string encTag = headerInfo.IsEncrypted ? $", {L.T("core.common.encrypted")}" : "";
                sourceDesc = L.F("core.pack.volumes_desc", Path.GetFileName(inDisplay), inSegments.Count, encTag);
                CheckSingleFileFsLimit(maxFsFile, expectedOutputBytes, outBase);
                FileSystemHelper.EnsureSufficientDiskSpace(outBase, expectedOutputBytes, maxVolumeBytes > 0 ? L.T("core.op.split_pack") : L.T("core.op.merge_pack"));

                using var srcStream = new SegmentedReadStream(rawInDesc, useAsync: true, bufferSize: 1024 * 1024);
                using var writer = new SegmentedWriteStream(outBase, maxVolumeBytes, keepSingleVolumePlainName);
                writtenBytes = await CopyWithProgressAsync(srcStream, writer, expectedOutputBytes, maxVolumeBytes > 0 ? "split_pack" : "merge_pack", Path.GetFileName(outBase), progress, ct);
                writer.CompleteAndClose();
                primaryOut = writer.PrimaryOutputPath;
                outVolumes = writer.OutputVolumePaths.ToList();
            }

            // Self-verify output package header & footer framing immediately!
            _ = WtPackReader.Probe(primaryOut);
        }, ct);

        sw.Stop();
        return new PackConvertResult
        {
            PrimaryOutputPath = primaryOut,
            OutputVolumePaths = outVolumes,
            InputVolumeCount = inSegments.Count,
            TotalBytes = writtenBytes,
            SourceDescription = sourceDesc,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2)
        };
    }

    private static void CheckSingleFileFsLimit(long? maxFsFile, long expectedBytes, string outBase)
    {
        if (maxFsFile.HasValue && expectedBytes > maxFsFile.Value)
        {
            string fmt = FileSystemHelper.GetDriveFormat(outBase) ?? L.T("core.common.current_fs");
            throw new InvalidOperationException(
                L.F("core.err.fs_single_file_limit", fmt, Hashing.FormatBytes(maxFsFile.Value), Hashing.FormatBytes(expectedBytes)));
        }
    }

    private static async Task<long> CopyWithProgressAsync(
        Stream source,
        Stream destination,
        long expectedTotalBytes,
        string phase,
        string label,
        IProgress<ProgressUpdate>? progress,
        CancellationToken ct)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long totalCopied = 0;
            long lastReported = 0;
            int read;
            while ((read = await source.ReadAsync(buf.AsMemory(0, 1024 * 1024), ct)) > 0)
            {
                await destination.WriteAsync(buf.AsMemory(0, read), ct);
                totalCopied += read;
                if (totalCopied - lastReported >= 16 * 1024 * 1024 || (expectedTotalBytes > 0 && totalCopied >= expectedTotalBytes))
                {
                    lastReported = totalCopied;
                    int pct = expectedTotalBytes > 0 ? (int)Math.Clamp(totalCopied * 100 / expectedTotalBytes, 0, 100) : 0;
                    progress?.Report(new ProgressUpdate(phase, pct, 100, totalCopied, Math.Max(expectedTotalBytes, totalCopied), label));
                }
            }
            progress?.Report(new ProgressUpdate(phase, 100, 100, totalCopied, Math.Max(expectedTotalBytes, totalCopied), label));
            return totalCopied;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
