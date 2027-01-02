namespace Prfl.Core;

/// <summary>A function that a thread keeps calling, so that each call starts another frame of a loop.</summary>
/// <param name="StartsMs">When each frame starts, in order.</param>
/// <param name="CpuMs">CPU time used by the calls, or their duration if the recording has no CPU times.</param>
public sealed record ProgramLoop(int FunctionId, int ThreadId, IReadOnlyList<double> StartsMs, double CpuMs)
{
    /// <summary>The typical time from one frame to the next.</summary>
    public double TypicalMs { get; } = Median([.. StartsMs.Zip(StartsMs.Skip(1), (a, b) => b - a)]);

    /// <summary>The frame that was running at a moment. Before the first one, that's the first. Null if there are none.</summary>
    public int? FrameAt(double ms)
    {
        if (StartsMs.Count == 0) return null;
        int low = 0, high = StartsMs.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (StartsMs[middle] <= ms) low = middle + 1;
            else high = middle;
        }
        return Math.Max(0, low - 1);
    }

    /// <summary>A frame lasts until the next one starts. The last one takes as long as usual, or until its call ends.</summary>
    public (double FromMs, double ToMs) FrameRange(Profile profile, int frame)
    {
        var from = StartsMs[frame];
        if (frame + 1 < StartsMs.Count) return (from, StartsMs[frame + 1]);
        var call = profile.CallsByFunction[FunctionId].FirstOrDefault(c => c.ThreadId == ThreadId && c.StartMs == from);
        return (from, from + Math.Max(TypicalMs, call.DurationMs));
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values.Length == 0 ? 0 : values[values.Length / 2];
    }
}

/// <summary>
/// Guesses a program's main loop from the shape of its calls: one call that runs for much of the recording, and
/// keeps calling the same function throughout. Of the functions called that way, the one using the most CPU time is
/// taken as the loop's work, because the others are mostly waiting for the next frame.
/// <para>
/// In programs with an event loop, such as Mac apps, that's a system function that waits for events and calls the
/// program's own function for each frame from deep inside. See <see cref="WorkInside"/>.
/// </para>
/// </summary>
public static class LoopFinder
{
    private const double MinParentShare = 0.4;
    private const int MinFrames = 8, Slices = 10, MinActiveSlices = 5;
    // Worker threads can be busier than the main thread, but are less likely to run the main loop.
    private const double MainThreadWeight = 3;
    private const double MinWorkShare = 0.5;

    /// <summary>Possible loops, with the most likely first and each function at most once per thread.</summary>
    public static List<ProgramLoop> Find(Profile profile)
    {
        var end = profile.Lanes.SelectMany(l => l.Take(1)).Where(l => l.Count > 0).Select(l => l[^1].StartMs + l[^1].DurationMs).DefaultIfEmpty(0).Max();
        var found = new List<ProgramLoop>();
        for (var thread = 0; thread < profile.Lanes.Count; thread++)
        {
            var lanes = profile.Lanes[thread];
            for (var depth = 1; depth < lanes.Count; depth++)
                foreach (var parent in lanes[depth - 1])
                    if (parent.DurationMs >= end * MinParentShare)
                        found.AddRange(RepeatedIn(parent, lanes[depth], thread).Select(l => WorkInside(profile, l, depth, parent)));
        }
        return [.. found.OrderByDescending(l => l.CpuMs * (profile.Threads[l.ThreadId].IsMain ? MainThreadWeight : 1))
            .DistinctBy(l => (l.ThreadId, l.FunctionId))];
    }

    /// <summary>Treats each call of a chosen function in one thread as a frame of the loop.</summary>
    public static ProgramLoop From(Profile profile, int functionId, int threadId)
    {
        var calls = profile.CallsByFunction[functionId].Where(c => c.ThreadId == threadId && !c.IsRecursive).OrderBy(c => c.StartMs).ToList();
        return new ProgramLoop(functionId, threadId, [.. calls.Select(c => c.StartMs)], calls.Sum(Work));
    }

    /// <summary>
    /// Follows the calls that use most of a loop's CPU time down from a library's function. Returns the program's own
    /// function if that is called throughout too, or else the first one called at steady intervals.
    /// </summary>
    private static ProgramLoop WorkInside(Profile profile, ProgramLoop loop, int depth, Call parent)
    {
        if (profile.IsOwnCode[loop.FunctionId]) return loop;
        var lanes = profile.Lanes[loop.ThreadId];
        var chain = new List<ProgramLoop> { loop };
        var callers = CallsIn(parent, lanes[depth]).Where(c => c.FunctionId == loop.FunctionId).ToList();
        while (++depth < lanes.Count)
        {
            var most = callers.SelectMany(c => CallsIn(c, lanes[depth])).GroupBy(c => c.FunctionId).MaxBy(g => g.Sum(Work));
            if (most is null || most.Sum(Work) < loop.CpuMs * MinWorkShare) break;
            callers = [.. most];
            if (!IsThroughout(parent, callers)) break;
            var inner = From(profile, most.Key, loop.ThreadId);
            if (profile.IsOwnCode[most.Key]) return inner;
            chain.Add(inner);
        }
        var steadiest = chain.Max(Steadiness);
        return chain.First(l => Steadiness(l) >= steadiest - 0.1);
    }

    /// <summary>The share of frames that come about as long after the last one as usual.</summary>
    private static double Steadiness(ProgramLoop loop) =>
        loop.StartsMs.Zip(loop.StartsMs.Skip(1), (a, b) => b - a).Average(gap => gap > loop.TypicalMs / 2 && gap < loop.TypicalMs * 1.5 ? 1.0 : 0);

    private static double Work(Call call) => call.CpuMs ?? call.DurationMs;

    private static IEnumerable<Call> CallsIn(Call parent, IReadOnlyList<Call> lane)
    {
        var end = parent.StartMs + parent.DurationMs;
        for (var i = CallLane.FirstEndingAfter(lane, parent.StartMs); i < lane.Count && lane[i].StartMs < end; i++) yield return lane[i];
    }

    /// <summary>A loop goes on throughout, unlike something repeated during one stage of the program.</summary>
    private static bool IsThroughout(Call parent, List<Call> calls) => calls.Count >= MinFrames
        && calls.Select(c => (int)((c.StartMs - parent.StartMs) / parent.DurationMs * Slices)).Distinct().Count() >= MinActiveSlices;

    private static IEnumerable<ProgramLoop> RepeatedIn(Call parent, IReadOnlyList<Call> lane, int thread)
    {
        foreach (var group in CallsIn(parent, lane).GroupBy(c => c.FunctionId))
        {
            var calls = group.ToList();
            if (IsThroughout(parent, calls))
                yield return new ProgramLoop(group.Key, thread, [.. calls.Select(c => c.StartMs)], calls.Sum(Work));
        }
    }
}
