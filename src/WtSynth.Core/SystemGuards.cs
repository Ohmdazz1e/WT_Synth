using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WtSynth.Core;

/// <summary>
/// Runtime safety guards executed before destructive or in-place file operations
/// (process lock checks, hardlink helper, etc.).
/// </summary>
public static class SystemGuards
{
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleFileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME AccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME WriteTime;
        public uint VolumeSerialNumber;
        public uint SizeHigh;
        public uint SizeLow;
        public uint NumberOfLinks;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, out HandleFileInformation information);

    internal static bool HasSingleHardLink(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandle(handle, out var info) && info.NumberOfLinks == 1;
    }

    internal readonly record struct FileStamp(uint Volume, ulong Index, ulong Size, ulong WriteTime, uint Attributes)
    {
        internal bool SameFile(FileStamp other) => Volume == other.Volume && Index == other.Index;
        internal bool ReadOnly => (Attributes & (uint)FileAttributes.ReadOnly) != 0;
    }

    internal static FileStamp? ReadFileStamp(string path, bool requireSingleLink = false)
    {
        if (!OperatingSystem.IsWindows()) return null;
        static ulong Combine(uint high, uint low) => ((ulong)high << 32) | low;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!GetFileInformationByHandle(handle, out var info) || (requireSingleLink && info.NumberOfLinks != 1)
                || (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return null;
            return new FileStamp(info.VolumeSerialNumber, Combine(info.IndexHigh, info.IndexLow),
                Combine(info.SizeHigh, info.SizeLow),
                Combine(unchecked((uint)info.WriteTime.dwHighDateTime), unchecked((uint)info.WriteTime.dwLowDateTime)),
                info.Attributes);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    internal static bool TryCreateHardLink(string newLinkPath, string existingFilePath, out int win32Error)
    {
        if (!OperatingSystem.IsWindows())
        {
            win32Error = -1;
            return false;
        }
        bool ok = CreateHardLinkW(newLinkPath, existingFilePath, IntPtr.Zero);
        win32Error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    /// <summary>
    /// Detects running processes whose executable lives inside <paramref name="targetDirectory"/>
    /// (e.g. aces.exe, WarThunderOffline.exe, cefprocess.exe, bundled runtime python/backend).
    /// Throws a descriptive InvalidOperationException if any locking process is active.
    /// </summary>
    public static void EnsureNoLockingProcesses(string targetDirectory, string operationName = "修改目录")
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
            return;

        string dirPrefix = Path.GetFullPath(targetDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var locking = new List<string>();
        int currentPid = Environment.ProcessId;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == currentPid || proc.Id <= 4)
                    continue;

                string? exePath = TryGetProcessImagePath(proc);
                if (string.IsNullOrEmpty(exePath))
                    continue;

                string fullExe = Path.GetFullPath(exePath);
                if (fullExe.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    locking.Add($"{proc.ProcessName}.exe (PID {proc.Id})");
                }
            }
            catch
            {
                // Access denied / exited process: safely ignore
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (locking.Count > 0)
        {
            string list = string.Join("、", locking.Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
            throw new InvalidOperationException(
                $"检测到目标目录内仍有程序正在运行（{list}），无法安全执行{operationName}。\n请先完全关闭游戏客户端与离线启动器/后台进程后再重试。");
        }
    }

    private static string? TryGetProcessImagePath(Process proc)
    {
        if (OperatingSystem.IsWindows())
        {
            nint handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, proc.Id);
            if (handle != 0)
            {
                try
                {
                    char[] buf = new char[1024];
                    uint len = (uint)buf.Length;
                    if (QueryFullProcessImageNameW(handle, 0, buf, ref len) && len > 0)
                        return new string(buf, 0, (int)len);
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
            return null;
        }

        try
        {
            return proc.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }
}
