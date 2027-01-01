namespace Prfl.Core;

/// <summary>One function on a sampled stack. An inlined function shares its physical frame with its caller.</summary>
/// <param name="Address">Code address of the physical frame. For a caller, this identifies the call site.</param>
/// <param name="EndsPhysicalFrame">True for the innermost function of a physical frame.</param>
/// <param name="File">Index into <see cref="Profile.SourceFiles"/>, or -1 if unknown.</param>
/// <param name="Line">The line that was running, or that made the call. 0 if unknown.</param>
public readonly record struct StackEntry(int FunctionId, long Address, bool EndsPhysicalFrame, int File = -1, int Line = 0)
{
    /// <summary>A value for <see cref="Line"/>: the recording has a line number, but probably not the right one.</summary>
    public const int UnreliableLine = -1;
}

/// <summary>Samples of a single thread. Stacks are ordered from the outermost function to the innermost.</summary>
public sealed class ThreadSamples
{
    public required double[] TimesMs { get; init; }
    /// <summary>Index into <see cref="Stacks"/> for each sample, or -1 if it has no stack.</summary>
    public required int[] StackIndexes { get; init; }
    public required StackEntry[]?[] Stacks { get; init; }
    /// <summary>CPU time used since the previous sample, or null if unknown.</summary>
    public double[]? CpuDeltasMs { get; init; }
}

/// <summary>
/// Infers individual calls from stack samples. A function that stays at the same place on the stack in
/// consecutive samples is treated as one call, unless a caller's return address changed in between: a
/// caller can't move on to another call site while the call is still running, so that proves a new call.
/// </summary>
public static class CallReconstructor
{
    private readonly record struct OpenCall(
        int FunctionId, double Start, int FirstSample, double CpuBefore, bool Recursive, bool Truncated);

    /// <summary>Returns the samples that were used, which leaves out broken stacks.</summary>
    public static ThreadSamples Reconstruct(ThreadSamples samples, int threadId, double intervalMs, Action<Call> emit)
    {
        var times = samples.TimesMs;
        var open = new List<OpenCall>();
        StackEntry[] previous = [];
        var previousIndex = -1;
        var previousTime = 0.0;
        var usedSamples = 0;
        var used = new List<int>(times.Length);
        var cpu = 0.0;
        var usedCpu = new List<double>(times.Length);
        var skippedCpu = 0.0;
        var half = intervalMs / 2;

        for (var i = 0; i < times.Length; i++)
        {
            var stackIndex = samples.StackIndexes[i];
            var stack = stackIndex < 0 ? [] : samples.Stacks[stackIndex]!;
            var cpuBefore = cpu;
            cpu += samples.CpuDeltasMs?[i] ?? 0;

            if (IsBrokenStack(samples, i, previous, stack))
            {
                skippedCpu += cpu - cpuBefore;
                continue;
            }
            usedCpu.Add(cpu - cpuBefore + skippedCpu);
            skippedCpu = 0;

            if (usedSamples == 0 || stackIndex != previousIndex)
            {
                var keep = CommonCalls(previous, stack);
                var time = times[i];
                // The change happened somewhere between the two samples, so the midpoint is the unbiased
                // guess. Across a long gap we know less, so stay within half an interval of each sample.
                var gap = time - previousTime;
                var end = gap <= 2 * intervalMs ? previousTime + gap / 2 : previousTime + half;
                var start = usedSamples == 0 ? time : gap <= 2 * intervalMs ? end : time - half;

                CloseTo(keep, end, usedSamples, cpuBefore, atEnd: false);
                for (var depth = keep; depth < stack.Length; depth++)
                {
                    var function = stack[depth].FunctionId;
                    var recursive = false;
                    foreach (var o in open)
                        if (o.FunctionId == function) { recursive = true; break; }
                    open.Add(new OpenCall(function, start, usedSamples, cpuBefore, recursive, usedSamples == 0));
                }
                previous = stack;
                previousIndex = stackIndex;
            }
            previousTime = times[i];
            usedSamples++;
            used.Add(i);
        }
        CloseTo(0, previousTime, usedSamples, cpu, atEnd: true);
        return used.Count == times.Length ? samples : new ThreadSamples
        {
            TimesMs = [.. used.Select(i => times[i])],
            StackIndexes = [.. used.Select(i => samples.StackIndexes[i])],
            Stacks = samples.Stacks,
            CpuDeltasMs = samples.CpuDeltasMs is null ? null : [.. usedCpu],
        };

        void CloseTo(int depth, double end, int sampleIndex, double cpuNow, bool atEnd)
        {
            for (var d = open.Count - 1; d >= depth; d--)
            {
                var o = open[d];
                emit(new Call(o.FunctionId, threadId, o.Start, Math.Max(0, end - o.Start),
                    sampleIndex - o.FirstSample, samples.CpuDeltasMs is null ? null : cpuNow - o.CpuBefore,
                    o.Recursive, o.Truncated || atEnd, o.FirstSample, d));
            }
            if (open.Count > depth) open.RemoveRange(depth, open.Count - depth);
        }
    }

    /// <summary>How many of the calls active in <paramref name="a"/> are still the same calls in <paramref name="b"/>.</summary>
    internal static int CommonCalls(StackEntry[] a, StackEntry[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            if (a[i].FunctionId != b[i].FunctionId) return i;
            // A different inline structure or call site means everything deeper is a new call.
            if (a[i].EndsPhysicalFrame != b[i].EndsPhysicalFrame) return i + 1;
            if (a[i].EndsPhysicalFrame && a[i].Address != b[i].Address) return i + 1;
        }
        return n;
    }

    /// <summary>
    /// Detects a failed unwind: one sample whose outermost function differs from the samples on both sides,
    /// which agree with each other. Counting it would split every running call in two.
    /// </summary>
    private static bool IsBrokenStack(ThreadSamples samples, int i, StackEntry[] previous, StackEntry[] stack)
    {
        if (previous.Length == 0 || i + 1 >= samples.StackIndexes.Length) return false;
        var root = previous[0].FunctionId;
        if (stack.Length > 0 && stack[0].FunctionId == root) return false;
        var nextIndex = samples.StackIndexes[i + 1];
        return nextIndex >= 0 && samples.Stacks[nextIndex] is { Length: > 0 } next && next[0].FunctionId == root;
    }
}
