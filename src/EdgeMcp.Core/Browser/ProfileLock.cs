using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EdgeMcp.Core.Browser;

/// <summary>
/// A running Edge keeps the file "lockfile" in its user data folder open, and the Windows Restart Manager names the
/// processes that do. The DevTools port cannot tell: Edge can hold a profile without the port this session knows,
/// for example after it restarted itself to finish an update.
/// </summary>
internal static class ProfileLock
{
    /// <summary>A process holding the profile; the start time tells it apart from a later process with the same id.</summary>
    internal readonly record struct Owner(int Id, DateTime StartedUtc)
    {
        /// <summary>The same process, with start times that may differ by their rounding.</summary>
        public bool Is(Owner other) => Id == other.Id && Math.Abs((StartedUtc - other.StartedUtc).TotalSeconds) <= 1;
    }

    private const int ProcessInfoSize = 668; // sizeof(RM_PROCESS_INFO): process id, start time, then names and flags
    private const int ErrorMoreData = 234;
    private const uint SnapProcess = 2;

    // PROCESSENTRY32W: size, usage, process id, heap id (pointer-sized), module id, threads, the parent id, priority,
    // flags, then the image name in 260 UTF-16 characters.
    private static readonly int EntrySize = IntPtr.Size == 8 ? 568 : 556;
    private static readonly int ParentOffset = IntPtr.Size == 8 ? 32 : 24;

    /// <summary>The processes holding the profile, or null when Windows cannot tell.</summary>
    public static IReadOnlyList<Owner>? Owners(string profile)
    {
        var path = Path.Combine(profile, "lockfile");
        if (!File.Exists(path)) return [];
        if (!OperatingSystem.IsWindows()) return null;
        if (RmStartSession(out var session, 0, new char[33]) != 0) return null;
        try
        {
            if (RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, null) != 0) return null;
            uint count = 0;
            byte[]? buffer = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                uint reasons = 0;
                var result = RmGetList(session, out var needed, ref count, buffer, ref reasons);
                if (result == 0)
                {
                    return Enumerable.Range(0, (int)count).Select(i => new Owner(
                        BitConverter.ToInt32(buffer!, i * ProcessInfoSize),
                        DateTime.FromFileTimeUtc(BitConverter.ToInt64(buffer!, (i * ProcessInfoSize) + 4)))).ToList();
                }

                if (result != ErrorMoreData) return null;
                count = needed;
                buffer = new byte[needed * ProcessInfoSize];
            }

            return null;
        }
        finally
        {
            _ = RmEndSession(session);
        }
    }

    /// <summary>
    /// Whether a process holds the profile. Opening the lock file exclusively fails while Edge holds it, which takes
    /// microseconds; asking the Restart Manager who holds it takes about half a second.
    /// </summary>
    public static bool IsHeld(string profile)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(profile, "lockfile"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use, or deleted while its last handle is still open.
            return true;
        }
    }

    /// <summary>Whether the process still runs; a later process with the same id does not count.</summary>
    public static bool IsRunning(Owner owner)
    {
        try
        {
            using var process = Process.GetProcessById(owner.Id);
            return !process.HasExited && Math.Abs((process.StartTime.ToUniversalTime() - owner.StartedUtc).TotalSeconds) <= 1;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Kills the owners that match, with their child processes, and waits until they let go of the profile.</summary>
    /// <returns>How many processes were ended.</returns>
    public static async Task<int> EndAsync(string profile, Func<Owner, bool> which, CancellationToken cancellationToken)
    {
        var ended = new HashSet<Owner>();
        for (var i = 0; i < 50; i++)
        {
            var targets = (Owners(profile) ?? []).Where(which).ToList();
            if (targets.Count == 0) break;
            foreach (var owner in targets)
                if (Kill(owner)) ended.Add(owner);
            await Task.Delay(100, cancellationToken);
        }

        return ended.Count;
    }

    /// <summary>
    /// Whether one of the parents started a process with the image name <paramref name="image"/> at or after
    /// <paramref name="since"/> that still runs.
    /// </summary>
    public static bool ChildStartedSince(IReadOnlyCollection<int> parents, string image, DateTime since)
    {
        if (parents.Count == 0 || !OperatingSystem.IsWindows()) return false;
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == new IntPtr(-1)) return false;
        try
        {
            var entry = new byte[EntrySize];
            BitConverter.TryWriteBytes(entry, EntrySize);
            for (var found = Process32FirstW(snapshot, entry); found; found = Process32NextW(snapshot, entry))
            {
                if (parents.Contains(BitConverter.ToInt32(entry, ParentOffset))
                    && string.Equals(ExeFile(entry), image, StringComparison.OrdinalIgnoreCase)
                    && StartedSince(BitConverter.ToInt32(entry, 8), since))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            _ = CloseHandle(snapshot);
        }
    }

    private static string ExeFile(byte[] entry)
    {
        var name = MemoryMarshal.Cast<byte, char>(entry.AsSpan(ParentOffset + 12, 520));
        var end = name.IndexOf('\0');
        return new string(end < 0 ? name : name[..end]);
    }

    private static bool StartedSince(int id, DateTime since)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.StartTime.ToUniversalTime() >= since;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool Kill(Owner owner)
    {
        try
        {
            using var process = Process.GetProcessById(owner.Id);
            if (Math.Abs((process.StartTime.ToUniversalTime() - owner.StartedUtc).TotalSeconds) > 1) return false;
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            // Already gone, or not ours to end.
            return false;
        }
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RmStartSession(out uint session, int flags, [Out] char[] key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RmRegisterResources(uint session, uint fileCount, string[] files, uint processCount,
        IntPtr processes, uint serviceCount, string[]? services);

    [DllImport("rstrtmgr.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] byte[]? processes,
        ref uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RmEndSession(uint session);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr snapshot, [In, Out] byte[] entry);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr snapshot, [In, Out] byte[] entry);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
