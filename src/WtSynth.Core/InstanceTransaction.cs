using System.Collections.Concurrent;
using System.Text.Json;

namespace WtSynth.Core;

public sealed record RestorePointInfo(string Id, string Operation, DateTimeOffset CreatedAtUtc, int Files, long CopiedBytes);
public sealed record RollbackPreview(RestorePointInfo Point, IReadOnlyList<string> Conflicts);
public sealed record RollbackResult(string Id, string? SafetyDirectory);

internal sealed record MutationFile(string Path, string? BeforeHash, long Size, int Attributes, long LastWriteTicks,
    bool Linked, string? AfterHash = null);
internal sealed record MutationDirectory(string Path, bool Existed);
internal sealed record MutationJournal(string Id, string Operation, DateTimeOffset CreatedAtUtc,
    MutationFile[] Files, MutationDirectory[] Directories, bool Started = false, bool Finished = false,
    bool Keep = false, string? Consume = null, bool Safety = false, long Sequence = 0);

internal sealed class InstanceTransaction : IDisposable
{
    private const string JournalName = "journal.json";
    private readonly FileStream _lock;
    private MutationJournal? _journal;
    private readonly ConcurrentDictionary<string, (string Hash, SystemGuards.FileStamp Stamp)> _writtenHashes =
        new(InstancePaths.Comparer);
    private int _ioDegree = 1;
    internal bool RecordHashes { get; private set; }
    private HashSet<string> _files = new(InstancePaths.Comparer);
    private HashSet<string> _directories = new(InstancePaths.Comparer);

    internal string Root { get; }
    internal string Storage { get; }
    private string Active => Path.Combine(Storage, "active");
    private string Points => Path.Combine(Storage, "restore_points");
    private string Safety => Path.Combine(Storage, "rollback_safety");

    private InstanceTransaction(string root, string storage, FileStream instanceLock)
    {
        Root = root;
        Storage = storage;
        _lock = instanceLock;
    }

    internal static InstanceTransaction Open(string root, bool create = false)
    {
        root = InstancePaths.Root(root);
        if (!create && !Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        string storage = InstancePaths.Resolve(root, InstancePaths.Storage, internalPath: true);
        bool newStorage = !Directory.Exists(storage);
        Directory.CreateDirectory(storage);
        if (newStorage && OperatingSystem.IsWindows())
            File.SetAttributes(storage, File.GetAttributes(storage) | FileAttributes.Hidden);
        string path = InstancePaths.Resolve(root, ".wtsynth/instance.lock", internalPath: true);
        try
        {
            return new InstanceTransaction(root, storage, new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
        {
            throw new IOException($"Another WtSynth operation is using this instance: {root}", ex);
        }
    }

    internal bool HasPending => Directory.Exists(Active);

    internal async Task<bool> RecoverAsync()
    {
        if (_journal != null) throw new InvalidOperationException("An operation is already active.");
        foreach (string retired in Directory.EnumerateDirectories(Storage, "discard_*"))
            if (Guid.TryParseExact(Path.GetFileName(retired)["discard_".Length..], "N", out _))
                TryDeleteRetired(retired);
        if (!HasPending) return false;
        InstancePaths.RejectReparsePoint(Active);
        string journalPath = Path.Combine(Active, JournalName);
        InstancePaths.RejectReparsePoint(journalPath);
        if (!File.Exists(journalPath))
        {
            Retire(Active);
            return true;
        }

        var journal = ReadJournal(Active);
        if (journal.Finished) Finish(journal);
        else if (journal.Started) await UndoAsync(journal);
        else Retire(Active);
        return true;
    }

    internal async Task PrepareAsync(string operation, IEnumerable<string> paths, IEnumerable<string> directories,
        ISet<string>? linkCandidates, long writeBytes, CancellationToken ct, int ioDegree = 1, bool recordHashes = false)
    {
        if (HasPending) throw new InvalidOperationException("Recover the interrupted operation first.");
        _writtenHashes.Clear();
        _ioDegree = ioDegree;
        RecordHashes = recordHashes;
        var filePaths = paths.Distinct(InstancePaths.Comparer).ToArray();
        var directoryPaths = new Dictionary<string, bool>(InstancePaths.Comparer);
        void AddDirectories(string relative)
        {
            for (string? part = relative; part != null;)
            {
                if (directoryPaths.ContainsKey(part)) break;
                string path = InstancePaths.Resolve(Root, part);
                if (File.Exists(path)) throw new IOException($"A file blocks the required directory: {path}");
                directoryPaths.TryAdd(part, Directory.Exists(path));
                int slash = part.LastIndexOf('/');
                part = slash >= 0 ? part[..slash] : null;
            }
        }

        foreach (string directory in directories) AddDirectories(directory);
        var sources = new List<(string Relative, string Path, FileInfo? Info, bool CanLink)>();
        long copyBytes = 0;
        foreach (string relative in filePaths)
        {
            ct.ThrowIfCancellationRequested();
            string path = InstancePaths.Resolve(Root, relative);
            if (Directory.Exists(path)) throw new IOException($"A directory blocks the required file: {path}");
            int slash = relative.LastIndexOf('/');
            if (slash >= 0) AddDirectories(relative[..slash]);

            var info = File.Exists(path) ? new FileInfo(path) : null;
            bool canLink = info != null && !info.IsReadOnly && linkCandidates?.Contains(relative) == true
                && SystemGuards.HasSingleHardLink(path);
            if (info != null && !canLink) copyBytes = checked(copyBytes + info.Length);
            sources.Add((relative, path, info, canLink));
        }

        FileSystemHelper.EnsureSufficientDiskSpace(Root, checked(copyBytes + writeBytes), operation);
        Directory.CreateDirectory(Path.Combine(Active, "before"));
        Directory.CreateDirectory(Path.Combine(Active, "work"));
        try
        {
            var records = new MutationFile[sources.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, sources.Count), IoOptions(ct), async (index, token) =>
            {
                var source = sources[index];
                if (source.Info == null)
                {
                    records[index] = new MutationFile(source.Relative, null, 0, 0, 0, false);
                    return;
                }

                InstancePaths.Resolve(Root, source.Relative);
                string snapshot = InstancePaths.Resolve(Path.Combine(Active, "before"), source.Relative);
                Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
                var info = source.Info;
                long length = info.Length;
                int attributes = (int)info.Attributes;
                long lastWrite = info.LastWriteTimeUtc.Ticks;
                bool linked = source.CanLink && SystemGuards.TryCreateHardLink(snapshot, source.Path, out _);
                string hash;
                if (linked)
                {
                    hash = await InstancePaths.HashAsync(snapshot, token);
                }
                else
                {
                    FileSystemHelper.EnsureSufficientDiskSpace(Root, checked(length + writeBytes), operation);
                    await using var input = InstancePaths.OpenSequentialRead(source.Path);
                    await using var output = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        1, FileOptions.Asynchronous);
                    hash = await InstancePaths.CopyAndHashAsync(input, output, length, token);
                    output.Flush(flushToDisk: true);
                }

                records[index] = new MutationFile(source.Relative, hash, length, attributes, lastWrite, linked);
            });

            var now = DateTimeOffset.UtcNow;
            var journal = new MutationJournal($"{now:yyyyMMddHHmmssfffffff}_{Guid.NewGuid():N}", operation, now,
                records, directoryPaths.Select(pair => new MutationDirectory(pair.Key, pair.Value)).ToArray());
            InstancePaths.WriteJson(Path.Combine(Active, JournalName), journal);
            _journal = journal;
            _files = filePaths.ToHashSet(InstancePaths.Comparer);
            _directories = directoryPaths.Keys.ToHashSet(InstancePaths.Comparer);
        }
        catch
        {
            Retire(Active);
            throw;
        }
    }

    internal string WorkFile() => Path.Combine(Active, "work", Guid.NewGuid().ToString("N"));

    private ParallelOptions IoOptions(CancellationToken ct) =>
        new() { MaxDegreeOfParallelism = _ioDegree, CancellationToken = ct };

    internal void InstallFile(string staged, string destination, string relative, string? actualHash)
    {
        var stamp = RecordHashes && actualHash != null
            ? SystemGuards.ReadFileStamp(staged, requireSingleLink: true) : null;
        InstancePaths.Resolve(Root, relative);
        InstancePaths.Replace(staged, destination);
        if (stamp is { } verified)
            _writtenHashes[relative] = (actualHash!, verified);
        else
            _writtenHashes.TryRemove(relative, out _);
    }

    internal void ForgetWrittenHashes(IEnumerable<string> paths)
    {
        foreach (string path in paths) _writtenHashes.TryRemove(path, out _);
    }

    internal void CheckPlannedFile(string destination)
    {
        string relative = InstancePaths.Relative(Root, destination);
        if (!_files.Contains(relative))
            throw new IOException($"The source changed after planning its write to: {destination}");
        InstancePaths.Resolve(Root, relative);
    }

    internal void CheckPlannedDirectory(string destination)
    {
        string relative = InstancePaths.Relative(Root, destination);
        if (!_directories.Contains(relative))
            throw new IOException($"The source changed after planning its directory: {destination}");
        InstancePaths.Resolve(Root, relative);
    }

    internal void StartWriting()
    {
        var journal = (_journal ?? throw new InvalidOperationException("No prepared operation.")) with { Started = true };
        InstancePaths.WriteJson(Path.Combine(Active, JournalName), journal);
        _journal = journal;
    }

    internal async Task<string?> CommitAsync(bool keep, CancellationToken ct, string? consume = null, bool safety = false)
    {
        var journal = _journal ?? throw new InvalidOperationException("No prepared operation.");
        string[]? discardedSnapshots = null;
        if (keep)
        {
            var changed = new MutationFile?[journal.Files.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, journal.Files.Length), IoOptions(ct), async (index, token) =>
            {
                var file = journal.Files[index];
                string target = InstancePaths.Resolve(Root, file.Path);
                string? hash = null;
                if (_writtenHashes.TryGetValue(file.Path, out var written)
                    && SystemGuards.ReadFileStamp(target, requireSingleLink: true) == written.Stamp)
                    hash = written.Hash;
                else if (File.Exists(target))
                    hash = await InstancePaths.HashAsync(target, token);
                if (hash != file.BeforeHash || (hash != null && ((int)File.GetAttributes(target) != file.Attributes
                    || File.GetLastWriteTimeUtc(target).Ticks != file.LastWriteTicks)))
                    changed[index] = file with { AfterHash = hash };
            });
            long nextSequence = checked((History().FirstOrDefault()?.Sequence ?? 0) + 1);
            discardedSnapshots = journal.Files.Where((file, index) => changed[index] == null && file.BeforeHash != null)
                .Select(file => file.Path).ToArray();
            journal = journal with { Files = changed.OfType<MutationFile>().ToArray(), Sequence = nextSequence };
        }

        ct.ThrowIfCancellationRequested();
        journal = journal with { Finished = true, Keep = keep, Consume = consume, Safety = safety };
        if (keep) PrepareStorageDirectory(Points);
        if (safety) PrepareStorageDirectory(Safety);
        InstancePaths.WriteJson(Path.Combine(Active, JournalName), journal);
        _journal = null;
        Finish(journal, discardedSnapshots);
        if (keep)
        {
            try { Prune(retain: 3); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return keep ? journal.Id : safety ? Path.Combine(Safety, journal.Id, "before") : null;
    }

    internal async Task AbortAsync()
    {
        if (_journal == null) return;
        var journal = _journal;
        _journal = null;
        if (journal.Started) await UndoAsync(journal);
        else Retire(Active);
    }

    private async Task UndoAsync(MutationJournal journal)
    {
        foreach (var file in journal.Files)
        {
            string target = InstancePaths.Resolve(Root, file.Path);
            if (file.BeforeHash == null)
            {
                InstancePaths.DeleteFile(target);
                continue;
            }

            string snapshot = Snapshot(Active, file.Path);
            if (File.Exists(snapshot))
            {
                if (File.Exists(target) && File.GetLastWriteTimeUtc(target).Ticks == file.LastWriteTicks
                    && (int)File.GetAttributes(target) == file.Attributes
                    && await InstancePaths.HashAsync(target, CancellationToken.None) == file.BeforeHash)
                    continue;
                if (await InstancePaths.HashAsync(snapshot, CancellationToken.None) != file.BeforeHash)
                    throw new InvalidDataException($"The recovery copy has been modified: {snapshot}");
                InstancePaths.Replace(snapshot, target);
            }
            else if (!File.Exists(target) || await InstancePaths.HashAsync(target, CancellationToken.None) != file.BeforeHash)
                throw new IOException($"The recovery copy is missing: {file.Path}. Recovery data: {Active}");
            ApplyMetadata(target, file);
        }
        RestoreDirectories(journal.Directories);
        Retire(Active);
    }

    private void RestoreDirectories(IEnumerable<MutationDirectory> directories)
    {
        foreach (var directory in directories.OrderByDescending(d => d.Path.Length))
        {
            string path = InstancePaths.Resolve(Root, directory.Path);
            if (directory.Existed) Directory.CreateDirectory(path);
            else if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
    }

    private void Finish(MutationJournal journal, string[]? discardedSnapshots = null)
    {
        if (journal.Consume != null)
        {
            string point = PointPath(journal.Consume);
            if (Directory.Exists(point)) Retire(point);
        }

        if (journal.Keep || journal.Safety)
        {
            string repository = journal.Keep ? Points : Safety;
            PrepareStorageDirectory(repository);
            if (journal.Keep) RemoveUnreferencedSnapshots(journal, discardedSnapshots);
            InstancePaths.MoveDirectory(Active, Path.Combine(repository, journal.Id));
        }
        else
        {
            Retire(Active);
        }
    }

    private void RemoveUnreferencedSnapshots(MutationJournal journal, string[]? discardedSnapshots)
    {
        string before = Path.Combine(Active, "before");
        try
        {
            InstancePaths.RejectReparsePoint(before);
            var unused = discardedSnapshots?.Select(path => InstancePaths.Resolve(before, path));
            if (unused == null)
            {
                var referenced = journal.Files.Where(f => f.BeforeHash != null).Select(f => f.Path).ToHashSet(InstancePaths.Comparer);
                unused = InstancePaths.Tree(before).Where(path => !referenced.Contains(InstancePaths.Relative(before, path)));
            }
            foreach (string entry in unused)
            {
                try
                {
                    if (!File.Exists(entry)) continue;
                    if (SystemGuards.HasSingleHardLink(entry)) InstancePaths.DeleteFile(entry);
                    else File.Delete(entry);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void ApplyMetadata(string path, MutationFile file)
    {
        if (File.GetLastWriteTimeUtc(path).Ticks != file.LastWriteTicks)
            File.SetLastWriteTimeUtc(path, new DateTime(file.LastWriteTicks, DateTimeKind.Utc));
        if ((int)File.GetAttributes(path) != file.Attributes)
            File.SetAttributes(path, (FileAttributes)file.Attributes);
    }

    private static string Snapshot(string directory, string path)
    {
        string before = Path.Combine(directory, "before");
        InstancePaths.RejectReparsePoint(before);
        return InstancePaths.Resolve(before, path);
    }

    private static void PrepareStorageDirectory(string path)
    {
        InstancePaths.RejectReparsePoint(path);
        Directory.CreateDirectory(path);
    }

    private string PointPath(string id)
    {
        InstancePaths.RejectReparsePoint(Points);
        InstancePaths.ValidateRelative(id);
        if (id.Contains('/')) throw new InvalidDataException("Invalid restore point ID.");
        string path = Path.Combine(Points, id);
        InstancePaths.RejectReparsePoint(path);
        return path;
    }

    private static MutationJournal ReadJournal(string path)
    {
        InstancePaths.RejectReparsePoint(path);
        string manifest = Path.Combine(path, JournalName);
        InstancePaths.RejectReparsePoint(manifest);
        using var stream = File.OpenRead(manifest);
        var journal = JsonSerializer.Deserialize<MutationJournal>(stream, RecipeSerializer.JsonOptions)
            ?? throw new InvalidDataException($"Missing operation journal: {path}");
        InstancePaths.ValidateRelative(journal.Id);
        if (journal.Id.Contains('/')) throw new InvalidDataException("Invalid recovery journal ID.");
        return journal;
    }

    private IEnumerable<MutationJournal> History()
    {
        InstancePaths.RejectReparsePoint(Points);
        if (!Directory.Exists(Points)) return [];
        return Directory.EnumerateDirectories(Points).Select(ReadJournal)
            .OrderByDescending(journal => journal.Sequence)
            .ThenByDescending(journal => journal.CreatedAtUtc).ThenByDescending(journal => journal.Id)
            .ToArray();
    }

    internal RestorePointInfo[] List() => History().Select(Summarize).ToArray();

    private static RestorePointInfo Summarize(MutationJournal journal) => new(journal.Id, journal.Operation,
        journal.CreatedAtUtc, journal.Files.Length, journal.Files.Where(f => !f.Linked).Sum(f => f.Size));

    internal int Prune(int retain)
    {
        var old = History().Skip(retain).ToArray();
        foreach (var journal in old)
            Retire(PointPath(journal.Id));
        return old.Length;
    }

    internal void DeletePoint(string id, bool cascadeOlder)
    {
        var history = History().ToArray();
        int index = Array.FindIndex(history, entry => entry.Id == id);
        if (index < 0) throw new InvalidOperationException($"Restore point not found: {id}");
        if (!cascadeOlder && index != history.Length - 1)
            throw new InvalidOperationException("Deleting this restore point requires deleting older points in the same chain.");
        foreach (var journal in history.Skip(index).Reverse())
            Retire(PointPath(journal.Id));
    }

    internal async Task<RollbackPreview> PreviewAsync(string? id, CancellationToken ct)
    {
        var journal = Latest(id);
        _ioDegree = new StorageTopology().ForPath(Root).SeekPenalty == true ? 1 : 2;
        var conflicts = await GetConflictsAsync(journal, ct);
        return new RollbackPreview(Summarize(journal), conflicts);
    }

    private MutationJournal Latest(string? id)
    {
        var latest = History().FirstOrDefault() ?? throw new InvalidOperationException("No restore points exist.");
        if (id != null && id != latest.Id)
            throw new InvalidOperationException($"Roll back the latest restore point first: {latest.Id}");
        return latest;
    }

    private async Task<string[]> GetConflictsAsync(MutationJournal journal, CancellationToken ct)
    {
        var conflicts = new string?[journal.Files.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, journal.Files.Length), IoOptions(ct), async (index, token) =>
        {
            var file = journal.Files[index];
            string target = InstancePaths.Resolve(Root, file.Path);
            string? current = File.Exists(target) ? await InstancePaths.HashAsync(target, token) : null;
            if (current != file.AfterHash) conflicts[index] = file.Path;
        });
        return conflicts.OfType<string>().ToArray();
    }

    internal async Task<RollbackResult> RollbackAsync(string? id, bool acceptConflicts, CancellationToken ct,
        IReadOnlyCollection<string>? expectedConflicts)
    {
        var journal = Latest(id);
        string point = PointPath(journal.Id);
        int degree = new StorageTopology().ForPath(Root).SeekPenalty == true ? 1 : 2;
        await PrepareAsync("Rollback", journal.Files.Select(f => f.Path), journal.Directories.Select(d => d.Path),
            null, journal.Files.Sum(f => f.Size), ct, degree);
        try
        {
            var current = _journal!.Files.ToDictionary(f => f.Path, InstancePaths.Comparer);
            // Prepare captured the current bytes in the safety snapshot that would be kept on conflict.
            var conflicts = journal.Files.Where(file => current[file.Path].BeforeHash != file.AfterHash)
                .Select(file => file.Path).ToArray();
            if (conflicts.Contains("wtsynth_state.json", InstancePaths.Comparer))
                throw new InvalidOperationException("The current synthesis receipt does not match the latest restore point.");
            if (expectedConflicts != null && !new HashSet<string>(expectedConflicts, InstancePaths.Comparer).SetEquals(conflicts))
                throw new InvalidOperationException("The files changed after the preview. Review the rollback again.");
            if (conflicts.Length > 0 && !acceptConflicts)
                throw new InvalidOperationException($"Files changed after the operation. Review the rollback preview first: {string.Join(", ", conflicts.Take(8))}");

            var originals = new (MutationFile File, string? Staged)[journal.Files.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, journal.Files.Length), IoOptions(ct), async (index, token) =>
            {
                var file = journal.Files[index];
                if (file.BeforeHash == null)
                {
                    originals[index] = (file, null);
                    return;
                }

                string staged = WorkFile();
                await using (var original = InstancePaths.OpenSequentialRead(Snapshot(point, file.Path)))
                await using (var copy = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1, FileOptions.Asynchronous))
                {
                    string hash = await InstancePaths.CopyAndHashAsync(original, copy, file.Size, token);
                    if (hash != file.BeforeHash) throw new InvalidDataException($"Damaged restore point file: {file.Path}");
                    copy.Flush(flushToDisk: true);
                }
                originals[index] = (file, staged);
            });

            StartWriting();
            foreach (var (file, staged) in originals)
            {
                ct.ThrowIfCancellationRequested();
                string target = InstancePaths.Resolve(Root, file.Path);
                if (staged == null) InstancePaths.DeleteFile(target);
                else
                {
                    InstancePaths.Replace(staged, target);
                    ApplyMetadata(target, file);
                }
            }

            RestoreDirectories(journal.Directories);
            string? protectedFiles = await CommitAsync(false, ct, consume: journal.Id, safety: conflicts.Length > 0);
            return new RollbackResult(journal.Id, protectedFiles);
        }
        catch
        {
            await AbortAsync();
            throw;
        }
    }

    private void Retire(string directory)
    {
        string retired = Path.Combine(Storage, $"discard_{Guid.NewGuid():N}");
        InstancePaths.MoveDirectory(directory, retired);
        TryDeleteRetired(retired);
    }

    private static void TryDeleteRetired(string directory)
    {
        try
        {
            foreach (string entry in InstancePaths.Tree(directory))
            {
                // Clear ReadOnly only on private files to avoid affecting other names for shared data.
                if (SystemGuards.HasSingleHardLink(entry)) InstancePaths.DeleteFile(entry);
                else File.Delete(entry);
            }
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _lock.Dispose();
}

public static class RestorePoints
{
    public static bool NeedsRecovery(string wopDir)
    {
        string root = InstancePaths.Root(wopDir);
        return Directory.Exists(InstancePaths.Resolve(root, ".wtsynth/active", internalPath: true));
    }

    public static async Task<bool> RecoverAsync(string wopDir)
    {
        using var instance = InstanceTransaction.Open(wopDir);
        SystemGuards.EnsureNoLockingProcesses(instance.Root);
        return await instance.RecoverAsync();
    }

    public static RestorePointInfo[] List(string wopDir)
    {
        using var instance = InstanceTransaction.Open(wopDir);
        return instance.List();
    }

    public static async Task<RollbackPreview> PreviewAsync(string wopDir, string? id = null, CancellationToken ct = default)
    {
        using var instance = InstanceTransaction.Open(wopDir);
        if (instance.HasPending) throw new InvalidOperationException("Recover the interrupted operation first.");
        return await instance.PreviewAsync(id, ct);
    }

    public static async Task<RollbackResult> RollbackAsync(string wopDir, string? id = null, bool acceptConflicts = false,
        CancellationToken ct = default, IReadOnlyCollection<string>? expectedConflicts = null)
    {
        using var instance = InstanceTransaction.Open(wopDir);
        SystemGuards.EnsureNoLockingProcesses(instance.Root);
        await instance.RecoverAsync();
        return await instance.RollbackAsync(id, acceptConflicts, ct, expectedConflicts);
    }

    public static int Prune(string wopDir, int retain)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retain);
        using var instance = InstanceTransaction.Open(wopDir);
        if (instance.HasPending) throw new InvalidOperationException("Recover the interrupted operation first.");
        return instance.Prune(retain);
    }

    public static void Delete(string wopDir, string id, bool cascadeOlder = false)
    {
        using var instance = InstanceTransaction.Open(wopDir);
        if (instance.HasPending) throw new InvalidOperationException("Recover the interrupted operation first.");
        instance.DeletePoint(id, cascadeOlder);
    }
}
