using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Prfl.Core;

/// <param name="Cpu">CPU time used since the previous reading.</param>
public readonly record struct ActivityReading(TimeSpan Cpu, long MemoryBytes, int Threads);

/// <summary>Watches how busy a running program is.</summary>
/// <param name="withChildren">Also count the programs it started. Only works on macOS, where samply records those too.</param>
public sealed partial class ProcessActivity(int id, bool withChildren) : IDisposable
{
    private readonly Dictionary<int, (Process Process, TimeSpan Cpu)> _seen = [];
    private bool _started;

    public bool HasExited { get; private set; }

    /// <summary>Returns null if the program has ended, or if the system doesn't let us see it. The first reading has no CPU time.</summary>
    public ActivityReading? Read()
    {
        if (Read(id) is not { } total) return null;
        if (withChildren)
            foreach (var child in Descendants(id))
                if (Read(child) is { } more)
                    total = new(total.Cpu + more.Cpu, total.MemoryBytes + more.MemoryBytes, total.Threads + more.Threads);
        // CPU time from before the first reading belongs to no interval.
        if (!_started) total = total with { Cpu = TimeSpan.Zero };
        _started = true;
        return total;
    }

    private ActivityReading? Read(int process)
    {
        try
        {
            if (!_seen.TryGetValue(process, out var seen)) _seen[process] = seen = (Process.GetProcessById(process), TimeSpan.Zero);
            seen.Process.Refresh();
            var cpu = seen.Process.TotalProcessorTime;
            var reading = new ActivityReading(cpu - seen.Cpu, seen.Process.WorkingSet64, seen.Process.Threads.Count);
            _seen[process] = (seen.Process, cpu);
            return reading;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            if (process == id) HasExited = !RunningProcess.IsRunning(id);
            return null;
        }
    }

    public void Dispose()
    {
        foreach (var (process, _) in _seen.Values) process.Dispose();
    }

    private static IEnumerable<int> Descendants(int parent) => Children(parent).SelectMany(c => Descendants(c).Prepend(c));

    /// <summary>The processes that a process started. Always empty on systems other than macOS.</summary>
    internal static int[] Children(int parent)
    {
        if (!OperatingSystem.IsMacOS()) return [];
        var ids = new int[1024];
        var count = ListChildren(parent, ids, ids.Length * sizeof(int));
        return ids[..Math.Clamp(count, 0, ids.Length)];
    }

    [LibraryImport("libproc", EntryPoint = "proc_listchildpids")]
    private static partial int ListChildren(int parent, [Out] int[] ids, int size);
}
