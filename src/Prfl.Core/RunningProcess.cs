using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Prfl.Core;

/// <param name="WindowTitle">Title of the main window. Only available on Windows.</param>
/// <param name="Started">Null if the system doesn't let us see it, as for some system processes.</param>
/// <param name="IsSystem">Part of the operating system, or belongs to another user.</param>
public sealed partial record RunningProcess(int Id, string Name, string WindowTitle, DateTime? Started, bool IsSystem)
{
    /// <summary>macOS won't let any profiler attach to this process.</summary>
    public bool IsProtected { get; init; }
    public string Note => IsProtected ? "Protected" : "";

    public string StartedText => Started is not { } s ? "" : s.Date == DateTime.Today ? s.ToString("T") : s.ToString("g");

    /// <summary>Lists running processes other than this one, most recently started first.</summary>
    public static List<RunningProcess> List()
    {
        var result = new List<RunningProcess>();
        foreach (var process in Process.GetProcesses())
            using (process)
            {
                if (process.Id == Environment.ProcessId || process.Id == 0) continue;
                // A process can exit, or refuse access, at any point while we look at it.
                var name = Read(() => process.ProcessName);
                if (string.IsNullOrEmpty(name)) continue;
                result.Add(new RunningProcess(process.Id, name, Read(() => process.MainWindowTitle) ?? "",
                    Read(() => (DateTime?)process.StartTime), IsSystemProcess(process))
                    { IsProtected = IsProtectedByMacOS(process.Id) });
            }
        return [.. result.OrderByDescending(p => p.Started ?? DateTime.MinValue).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The full path of a running program, or null if the system doesn't let us see it.</summary>
    public static string? PathOf(int id) => Read(() =>
    {
        using var process = Process.GetProcessById(id);
        return process.MainModule?.FileName;
    });

    public static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// Checks for the hardened runtime, which most downloaded Mac apps use. It blocks attaching unless the
    /// app was signed with the get-task-allow entitlement, as Xcode's debug builds are.
    /// </summary>
    public static bool IsProtectedByMacOS(int id)
    {
        const uint getTaskAllow = 0x4, restricted = 0x800, hardenedRuntime = 0x10000;
        return OperatingSystem.IsMacOS() && CodeSigningStatus(id, 0, out var flags, sizeof(uint)) == 0
            && (flags & (restricted | hardenedRuntime)) != 0 && (flags & getTaskAllow) == 0;
    }

    [LibraryImport("libc", EntryPoint = "csops")]
    private static partial int CodeSigningStatus(int pid, uint operation, out uint flags, nuint size);

    private static bool IsSystemProcess(Process process)
    {
        var path = Read(() => process.MainModule?.FileName);
        if (OperatingSystem.IsWindows())
        {
            // Session 0 holds services. Programs running as administrator hide their path, but are worth listing.
            if (Read(() => (int?)process.SessionId) is null or 0) return true;
            return path?.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\", StringComparison.OrdinalIgnoreCase) == true;
        }
        if (string.IsNullOrEmpty(path)) return true;
        // macOS doesn't allow attaching to programs in these folders.
        return OperatingSystem.IsMacOS() && !path.StartsWith("/usr/local/")
            && ((string[])["/System/", "/usr/", "/bin/", "/sbin/"]).Any(path.StartsWith);
    }

    private static T? Read<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return default; }
    }
}
