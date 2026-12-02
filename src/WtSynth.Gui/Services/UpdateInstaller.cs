using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace WtSynth.Gui;

internal static class UpdateInstaller
{
    public const string ApplyArgument = "--wtsynth-update-apply";
    public const string StartupArgument = "--wtsynth-update-startup";
    public const string RestoredArgument = "--wtsynth-update-restored";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(45);

    public static string PublicKey { get; } = typeof(UpdateInstaller).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "WtSynthUpdatePublicKey")?.Value ?? "";

    public static Version CurrentVersion { get; } = Version.Parse(
        typeof(UpdateInstaller).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version);

    public static bool CanInstall => Environment.ProcessPath is string path &&
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(typeof(UpdateInstaller).Assembly.Location);

    public static async Task PrepareRestartAsync(UpdateRelease release, string download, string[] launchArgs)
    {
        if (!CanInstall || Environment.ProcessPath is not string target)
            throw new InvalidOperationException("Self-update requires a single-file WtSynth executable.");

        string id = Guid.NewGuid().ToString("N");
        string work = WorkDirectory(target, id);
        string helper = HelperPath(id);
        using var ready = CreateEvent(id, "ready");
        Process? worker = null;
        bool handedOff = false;
        try
        {
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(Path.GetDirectoryName(helper)!);
            File.Copy(download, Path.Combine(work, "candidate.exe"));
            File.WriteAllBytes(Path.Combine(work, UpdateFeed.ManifestName), release.Envelope);
            File.Copy(target, helper);

            using var current = Process.GetCurrentProcess();
            worker = Start(helper,
                [ApplyArgument, id, current.Id.ToString(), current.StartTime.ToUniversalTime().Ticks.ToString(), target, .. launchArgs]);
            handedOff = await Task.Run(() => WaitForSignal(ready, worker, TimeSpan.FromSeconds(20)));
            if (!handedOff)
            {
                string failure = Path.Combine(work, "failure.txt");
                throw new IOException(File.Exists(failure) ? File.ReadAllText(failure) : "The update helper did not become ready.");
            }
        }
        finally
        {
            if (!handedOff)
            {
                if (worker != null) Stop(worker);
                CleanWorkDirectory(work);
                CleanHelper(id);
            }
            worker?.Dispose();
        }
    }

    public static void Apply(string id, int parentId, long parentStartTicks, string target, string[] launchArgs)
    {
        string work = WorkDirectory(target, id);
        string candidate = Path.Combine(work, "candidate.exe");
        string backup = Path.Combine(work, "backup.exe");
        string backupDirectory = Path.GetDirectoryName(work)!;
        bool readyToRestart = false;
        Process? next = null;
        try
        {
            if (!string.Equals(Environment.ProcessPath, HelperPath(id), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected update helper path.");

            using var parent = Process.GetProcessById(parentId);
            if (parent.StartTime.ToUniversalTime().Ticks != parentStartTicks ||
                !string.Equals(parent.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The original WtSynth process could not be identified.");

            _ = parent.Handle;
            using var updateLock = new FileStream(Path.Combine(backupDirectory, "update.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string manifest = Path.Combine(work, UpdateFeed.ManifestName);
            if (new FileInfo(manifest).Length > UpdateFeed.MaxManifestBytes)
                throw new InvalidDataException("The update manifest is too large.");
            var release = UpdateFeed.VerifyManifest(File.ReadAllBytes(manifest), PublicKey);
            if (release.FileVersion <= CurrentVersion)
                throw new InvalidDataException("The update is not newer than the running version.");
            UpdateFeed.VerifyFile(candidate, release);
            if (FileVersionInfo.GetVersionInfo(candidate).FileVersion != release.FileVersion.ToString())
                throw new InvalidDataException("The staged executable version does not match the signed manifest.");
            RequireClosed(target, parentId);

            using var ready = EventWaitHandle.OpenExisting(EventName(id, "ready"));
            using var healthy = CreateEvent(id, "healthy");
            using var committed = CreateEvent(id, "committed");
            ready.Set();
            readyToRestart = true;
            if (!parent.WaitForExit(30_000))
                throw new IOException("The original WtSynth process did not close.");

            try
            {
                RequireClosed(target);
                File.Replace(candidate, target, backup);
                using var current = Process.GetCurrentProcess();
                next = Start(target, [StartupArgument, id, current.Id.ToString(), .. launchArgs]);
                if (!WaitForSignal(healthy, next, StartupTimeout))
                    throw new IOException("The new version did not open its main window.");
            }
            catch
            {
                if (next != null) Stop(next);
                if (File.Exists(backup))
                {
                    if (File.Exists(target))
                        File.Replace(backup, target, null);
                    else
                        File.Move(backup, target);
                }
                using var current = Process.GetCurrentProcess();
                using var restored = Start(target, [RestoredArgument, id, current.Id.ToString(), .. launchArgs]);
                return;
            }

            // If promotion fails, the old executable is still available in this attempt's directory.
            try { File.Move(backup, Path.Combine(backupDirectory, "previous.exe"), overwrite: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            committed.Set();
        }
        catch (Exception ex) when (!readyToRestart)
        {
            File.WriteAllText(Path.Combine(work, "failure.txt"), ex.Message);
        }
        finally
        {
            next?.Dispose();
            if (readyToRestart) CleanWorkDirectory(work);
        }
    }

    public static async Task ConfirmStartupAsync(string id)
    {
        using var healthy = EventWaitHandle.OpenExisting(EventName(id, "healthy"));
        using var committed = EventWaitHandle.OpenExisting(EventName(id, "committed"));
        healthy.Set();
        await Task.Run(() => committed.WaitOne(StartupTimeout));
    }

    public static async Task CleanHelperAsync(string id, int workerId)
    {
        try
        {
            using var worker = Process.GetProcessById(workerId);
            if (!string.Equals(worker.MainModule?.FileName, HelperPath(id), StringComparison.OrdinalIgnoreCase))
                return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await worker.WaitForExitAsync(deadline.Token);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) { return; }
        catch (System.ComponentModel.Win32Exception) { return; }
        CleanHelper(id);
    }

    public static bool IsAttemptId(string id) => Guid.TryParseExact(id, "N", out _);

    public static string WorkDirectory(string target, string id)
    {
        string name = Path.GetFileName(target).ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..16];
        return Path.Combine(Path.GetDirectoryName(target)!, ".wtsynth-update", key, id);
    }

    private static string HelperPath(string id) => Path.Combine(Path.GetTempPath(), "WtSynth", id, "updater.exe");
    private static string EventName(string id, string name) => $@"Local\WtSynth.Update.{id}.{name}";
    private static EventWaitHandle CreateEvent(string id, string name) => new(false, EventResetMode.ManualReset, EventName(id, name));

    private static Process Start(string path, string[] args)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new IOException("Could not start the WtSynth executable.");
    }

    private static bool WaitForSignal(EventWaitHandle signal, Process process, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout && !process.HasExited)
        {
            if (signal.WaitOne(100)) return !process.HasExited;
        }
        return false;
    }

    private static void Stop(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(); }
        catch (InvalidOperationException) when (process.HasExited) { }
        if (!process.WaitForExit(5000))
            throw new IOException("The update process did not exit.");
    }

    private static void RequireClosed(string target, int? parentId = null)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(target)))
        {
            using (process)
            {
                if (process.Id == parentId) continue;
                try
                {
                    if (string.Equals(process.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Another copy of this WtSynth executable is running.");
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
    }

    private static void CleanWorkDirectory(string work) =>
        RemoveFilesAndDirectory(work, "candidate.exe", UpdateFeed.ManifestName, "failure.txt");

    private static void CleanHelper(string id) =>
        RemoveFilesAndDirectory(Path.GetDirectoryName(HelperPath(id))!, "updater.exe");

    private static void RemoveFilesAndDirectory(string directory, params string[] files)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (string file in files) File.Delete(Path.Combine(directory, file));
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
