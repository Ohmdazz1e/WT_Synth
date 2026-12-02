using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WtSynth.Core;

internal sealed class StorageTopology
{
    internal sealed record Device(bool? SeekPenalty, int[] Disks);
    private readonly ConcurrentDictionary<string, Device> _devices = new(StringComparer.OrdinalIgnoreCase);

    internal Device ForPath(string path)
    {
        string root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "";
        return _devices.GetOrAdd(root, Query);
    }

    internal bool ShareDisk(string source, string target)
    {
        var sourceDevice = ForPath(source);
        var targetDevice = ForPath(target);
        return sourceDevice.Disks.Length > 0 && targetDevice.Disks.Length > 0
            ? sourceDevice.Disks.Intersect(targetDevice.Disks).Any()
            : DonorPool.SameVolume(Path.GetPathRoot(Path.GetFullPath(source)), Path.GetPathRoot(Path.GetFullPath(target)));
    }

    internal static CopyPlanDiagnostics DescribeCopies(IEnumerable<PlanItem> items, string target, bool forceCopy,
        bool standalone = false)
    {
        var storage = new StorageTopology();
        string? targetVolume = Path.GetPathRoot(target);
        bool supportsLinks = FileSystemHelper.SupportsHardLinks(target);
        var byReason = new Dictionary<HardlinkFallbackReason, long>();
        long sameDisk = 0;
        foreach (var item in items.Where(item => item.Action == PlanAction.ReuseCopy && item.DonorFullPath != null))
        {
            string source = item.DonorFullPath!;
            if (storage.ShareDisk(source, target)) sameDisk += item.Entry.Size;
            if (!Classification.IsSafeToHardlink(item.Entry)) continue;
            HardlinkFallbackReason? reason = forceCopy ? HardlinkFallbackReason.ForceCopy
                : standalone ? HardlinkFallbackReason.Standalone
                : !supportsLinks ? HardlinkFallbackReason.UnsupportedFilesystem
                : !DonorPool.SameVolume(Path.GetPathRoot(source), targetVolume) ? HardlinkFallbackReason.CrossVolume
                : null;
            if (reason is { } value) byReason[value] = byReason.GetValueOrDefault(value) + item.Entry.Size;
        }
        return new CopyPlanDiagnostics(byReason, sameDisk, storage.ForPath(target).SeekPenalty);
    }

    private static Device Query(string root)
    {
        if (!OperatingSystem.IsWindows() || root.Length != 3 || root[1] != ':')
            return new Device(null, []);
        using var volume = CreateFile(@"\\.\" + root[..2], 0, 3, 0, 3, 0, 0);
        if (volume.IsInvalid) return new Device(null, []);

        const uint queryStorageProperty = 0x002D1400;
        const uint getVolumeDiskExtents = 0x00560000;
        byte[] output = new byte[4096];
        byte[] query = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(query, 7); // StorageDeviceSeekPenaltyProperty
        bool? seeks = DeviceIoControl(volume, queryStorageProperty, query, query.Length, output, output.Length,
            out int length, 0) && length >= 9 ? output[8] != 0 : null;

        if (!DeviceIoControl(volume, getVolumeDiskExtents, null, 0, output, output.Length, out length, 0) || length < 8)
            return new Device(seeks, []);
        int count = BinaryPrimitives.ReadInt32LittleEndian(output);
        if (count <= 0 || count > (length - 8) / 24) return new Device(seeks, []);
        var disks = new int[count];
        for (int i = 0; i < count; i++)
            disks[i] = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8 + i * 24));
        // Multi-disk volumes still participate in contention checks, but aren't classified as one drive.
        return new Device(count == 1 ? seeks : null, disks);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, nint overlapped);
}
