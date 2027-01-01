namespace Prfl.Core;

/// <param name="CpuMs">CPU time, or 0 if the recording has no CPU times.</param>
/// <param name="ElapsedMs">Time that passed, including waiting.</param>
/// <param name="Share">Part of the whole recording's CPU time, or of its elapsed time if it has no CPU times.</param>
public sealed record HotSpot(int Id, double CpuMs, double ElapsedMs, double Share);

/// <summary>An overview of a recording: how much CPU time it used, and where.</summary>
public sealed class ProfileSummary
{
    public required double LengthMs { get; init; }
    /// <summary>Samples that could be used. Broken ones aren't counted.</summary>
    public int SampleCount { get; init; }
    public required bool HasCpuTimes { get; init; }
    public required double CpuMs { get; init; }
    /// <summary>Time in each function itself, without the functions it called. Busiest first.</summary>
    public required IReadOnlyList<HotSpot> Functions { get; init; }
    /// <summary>
    /// Time in each of the program's own functions and the library code it called, without its other own functions.
    /// Busiest first.
    /// </summary>
    public required IReadOnlyList<HotSpot> OwnFunctions { get; init; }
    public required IReadOnlyList<HotSpot> Threads { get; init; }

    /// <param name="range">Only counts this part of the recording.</param>
    public static ProfileSummary Build(Profile profile, TimeRange? range = null)
    {
        var part = range ?? TimeRange.All;
        var sampleCount = 0;
        var functions = new Dictionary<int, (double Cpu, double Elapsed)>();
        var own = new Dictionary<int, (double Cpu, double Elapsed)>();
        var threads = new Dictionary<int, (double Cpu, double Elapsed)>();
        var isOwn = profile.IsOwnCode;
        double length = 0;
        for (var t = 0; t < profile.Samples.Count; t++)
        {
            var samples = profile.Samples[t];
            var (times, indexes) = (samples.TimesMs, samples.StackIndexes);
            if (times.Length > 0) length = Math.Max(length, times[^1]);
            // Many samples share a stack, so add them up before looking through the stacks.
            var byStack = new Dictionary<int, (double Cpu, double Elapsed)>();
            for (var i = 0; i < times.Length; i++)
            {
                var elapsed = part.Overlap(times[i] - (i > 0 ? HalfGap(i - 1) : 0), times[i] + (i + 1 < times.Length ? HalfGap(i) : 0));
                var isInside = part.Contains(times[i]);
                if (isInside) sampleCount++;
                else if (elapsed <= 0) continue;
                Add(byStack, indexes[i], isInside ? samples.CpuDeltasMs?[i] ?? 0 : 0, elapsed);
            }
            foreach (var (index, (cpu, elapsed)) in byStack)
            {
                Add(threads, t, cpu, elapsed);
                if (index < 0 || samples.Stacks[index] is not { Length: > 0 } stack) continue;
                Add(functions, stack[^1].FunctionId, cpu, elapsed);
                for (var depth = stack.Length - 1; depth >= 0; depth--)
                {
                    if (!isOwn[stack[depth].FunctionId]) continue;
                    Add(own, stack[depth].FunctionId, cpu, elapsed);
                    break;
                }
            }

            // Across a long gap between different stacks, it isn't known what ran, as in CallReconstructor.
            double HalfGap(int i)
            {
                var gap = times[i + 1] - times[i];
                return (gap <= 2 * profile.IntervalMs || indexes[i] == indexes[i + 1] ? gap : profile.IntervalMs) / 2;
            }
        }

        var total = (Cpu: threads.Values.Sum(v => v.Cpu), Elapsed: threads.Values.Sum(v => v.Elapsed));
        var hasCpu = total.Cpu > 0;
        return new ProfileSummary
        {
            LengthMs = Math.Min(length, part.ToMs) - Math.Max(0, part.FromMs), SampleCount = sampleCount, HasCpuTimes = hasCpu, CpuMs = total.Cpu,
            Functions = Rank(functions), OwnFunctions = Rank(own), Threads = Rank(threads),
        };

        List<HotSpot> Rank(Dictionary<int, (double Cpu, double Elapsed)> times) =>
            [.. times.Select(p => new HotSpot(p.Key, p.Value.Cpu, p.Value.Elapsed,
                    hasCpu ? p.Value.Cpu / total.Cpu : total.Elapsed > 0 ? p.Value.Elapsed / total.Elapsed : 0))
                .OrderByDescending(h => h.Share).ThenByDescending(h => h.ElapsedMs)];

        static void Add(Dictionary<int, (double Cpu, double Elapsed)> times, int key, double cpu, double elapsed)
        {
            var (c, e) = times.GetValueOrDefault(key);
            times[key] = (c + cpu, e + elapsed);
        }
    }
}
