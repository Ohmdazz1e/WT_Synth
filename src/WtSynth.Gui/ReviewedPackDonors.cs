using System.IO;
using WtSynth.Core;

namespace WtSynth.Gui;

internal sealed class ReviewedPackDonors : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly string[] _directories;
    private readonly ReuseMode _mode;
    private int _invalid;

    internal ReviewedPackDonors(IEnumerable<string> directories, ReuseMode mode)
    {
        _directories = directories.ToArray();
        _mode = mode;
        foreach (string path in _directories)
        {
            try
            {
                var watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                };
                _watchers.Add(watcher);
                watcher.Changed += (_, _) => Invalidate();
                watcher.Created += (_, _) => Invalidate();
                watcher.Deleted += (_, _) => Invalidate();
                watcher.Renamed += (_, _) => Invalidate();
                watcher.Error += (_, _) => Invalidate();
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Dispose();
                break;
            }
        }
    }

    internal IReadOnlyList<DonorPool>? Donors { get; set; }

    internal IReadOnlyList<DonorPool>? TryReuse(IEnumerable<string> directories, ReuseMode mode)
    {
        if (Volatile.Read(ref _invalid) != 0 || mode != _mode || Donors?.Count != _directories.Length ||
            !_directories.SequenceEqual(directories, StringComparer.OrdinalIgnoreCase))
            return null;

        foreach (var donor in Donors) donor.RecheckFileMetadataOnMatch();
        return Donors;
    }

    private void Invalidate() => Interlocked.Exchange(ref _invalid, 1);

    public void Dispose()
    {
        Invalidate();
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
    }
}
