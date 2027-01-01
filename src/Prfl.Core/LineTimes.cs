namespace Prfl.Core;

/// <summary>Time that a function's calls spent on one line of its source code.</summary>
/// <param name="Self">Time spent on the line itself.</param>
/// <param name="Total">Also includes the functions that the line called.</param>
public readonly record struct LineTime(double SelfCpuMs, double TotalCpuMs, double SelfMs, double TotalMs, int Samples);

public sealed record SourceFileTimes(string Path, IReadOnlyDictionary<int, LineTime> Lines, double TotalMs);

/// <summary>Shows where in its source code a function spent its time.</summary>
public sealed class LineTimes
{
    /// <summary>Files with the function's code, with the one that took the most time first. Usually there's only one.</summary>
    public required IReadOnlyList<SourceFileTimes> Files { get; init; }
    /// <summary>Duration of the chosen calls, including time that couldn't be matched to a line.</summary>
    public required double TotalMs { get; init; }
    public required double TotalCpuMs { get; init; }
    public required bool HasCpuTimes { get; init; }
    /// <summary>The recording has line numbers for this function, but they can't be trusted.</summary>
    public required bool HasUnreliableLines { get; init; }

    /// <summary>Adds up the time of some calls of one function. A recursive call inside another isn't counted again.</summary>
    /// <param name="range">Only counts time in this range.</param>
    public static LineTimes Build(Profile profile, IEnumerable<Call> calls, TimeRange? range = null)
    {
        var chosen = CallTree.WithoutNested(calls);
        var lines = new Dictionary<(int File, int Line), LineTime>();
        var unreliable = false;
        double total = 0, totalCpu = 0;

        void Add(StackEntry entry, LineTime time)
        {
            total += time.TotalMs;
            totalCpu += time.TotalCpuMs;
            unreliable |= entry.Line == StackEntry.UnreliableLine;
            if (entry.File < 0 || entry.Line <= 0) return;
            var t = lines.GetValueOrDefault((entry.File, entry.Line));
            lines[(entry.File, entry.Line)] = new LineTime(t.SelfCpuMs + time.SelfCpuMs, t.TotalCpuMs + time.TotalCpuMs,
                t.SelfMs + time.SelfMs, t.TotalMs + time.TotalMs, t.Samples + time.Samples);
        }

        foreach (var (path, ms) in CallTree.TimePerStack(profile, chosen, range))
        {
            var entry = profile.Samples[path.Thread].Stacks[path.Stack]![path.TargetDepth];
            Add(entry, new LineTime(0, 0, path.Length == path.TargetDepth + 1 ? ms : 0, ms, 0));
        }
        var hasCpuTimes = false;
        foreach (var call in chosen)
        {
            var samples = profile.Samples[call.ThreadId];
            hasCpuTimes |= samples.CpuDeltasMs is not null;
            for (var i = call.FirstSample; i < call.FirstSample + call.Samples; i++)
            {
                if (range?.Contains(samples.TimesMs[i]) == false) continue;
                var stack = samples.Stacks[samples.StackIndexes[i]]!;
                var cpu = samples.CpuDeltasMs?[i] ?? 0;
                Add(stack[call.Depth], new LineTime(stack.Length == call.Depth + 1 ? cpu : 0, cpu, 0, 0, 1));
            }
        }

        return new LineTimes
        {
            Files = [.. lines.GroupBy(l => l.Key.File)
                .Select(f => new SourceFileTimes(profile.SourceFiles[f.Key], f.ToDictionary(l => l.Key.Line, l => l.Value), f.Sum(l => l.Value.TotalMs)))
                .OrderByDescending(f => f.TotalMs)],
            TotalMs = total, TotalCpuMs = totalCpu, HasCpuTimes = hasCpuTimes, HasUnreliableLines = unreliable,
        };
    }
}
