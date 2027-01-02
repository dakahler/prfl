namespace Prfl.Core;

/// <summary>A function reached through one particular chain of callers.</summary>
public sealed class CallTreeNode(int functionId)
{
    private readonly Dictionary<int, CallTreeNode> _children = [];

    /// <summary>The function, or -1 for the root of the tree.</summary>
    public int FunctionId => functionId;
    /// <summary>Time spent here during the chosen calls, including in the functions it called.</summary>
    public double TotalMs { get; internal set; }
    /// <summary>The part of <see cref="TotalMs"/> that wasn't spent in any function it called.</summary>
    public double SelfMs { get; internal set; }
    /// <summary>True for the chosen calls themselves. Nodes above are their callers, nodes below are what they called.</summary>
    public bool IsTarget { get; internal set; }
    public IReadOnlyCollection<CallTreeNode> Children => _children.Values;

    internal CallTreeNode Child(int id)
    {
        if (!_children.TryGetValue(id, out var child)) _children.Add(id, child = new CallTreeNode(id));
        return child;
    }
}

public static class CallTree
{
    internal readonly record struct Path(int Thread, int Stack, int Length, int TargetDepth);

    /// <summary>
    /// Combines the stacks sampled during some calls of one function. The times add up to the durations of the
    /// calls. A recursive call inside another of the calls isn't counted again.
    /// </summary>
    /// <param name="range">Only counts time in this range.</param>
    /// <param name="onlyOwn">
    /// Leaves out library functions, except the one the calls are of. Their time goes to the function that called them.
    /// </param>
    public static CallTreeNode Build(Profile profile, IEnumerable<Call> calls, TimeRange? range = null, bool onlyOwn = false)
    {
        var times = TimePerStack(profile, WithoutNested(calls), range);
        var root = new CallTreeNode(-1);
        foreach (var (path, ms) in times)
        {
            var stack = profile.Samples[path.Thread].Stacks[path.Stack]!;
            var node = root;
            node.TotalMs += ms;
            for (var depth = 0; depth < path.Length; depth++)
            {
                if (onlyOwn && depth != path.TargetDepth && !profile.IsOwnCode[stack[depth].FunctionId]) continue;
                node = node.Child(stack[depth].FunctionId);
                node.TotalMs += ms;
                if (depth == path.TargetDepth) node.IsTarget = true;
            }
            node.SelfMs += ms;
        }
        return root;
    }

    /// <summary>Leaves out recursive calls that are inside another of the calls.</summary>
    internal static List<Call> WithoutNested(IEnumerable<Call> calls)
    {
        var result = new List<Call>();
        int thread = -1, coveredUntil = 0;
        foreach (var call in calls.OrderBy(c => c.ThreadId).ThenBy(c => c.FirstSample).ThenBy(c => c.Depth))
        {
            if (call.ThreadId != thread) (thread, coveredUntil) = (call.ThreadId, 0);
            if (call.FirstSample < coveredUntil) continue;
            coveredUntil = call.FirstSample + call.Samples;
            result.Add(call);
        }
        return result;
    }

    /// <summary>Divides the durations of the calls between their stacks. Many samples share a stack.</summary>
    internal static Dictionary<Path, double> TimePerStack(Profile profile, List<Call> calls, TimeRange? range = null)
    {
        var times = new Dictionary<Path, double>();
        foreach (var call in calls) AddCall(profile.Samples[call.ThreadId], call, profile.IntervalMs, times, range ?? TimeRange.All);
        // Without a range, keep even what took no time, so that every function that was seen is there.
        if (range is not null)
            foreach (var (path, ms) in times)
                if (ms <= 0) times.Remove(path);
        return times;
    }

    /// <summary>Divides the call's duration between its stacks, in the same way as <see cref="CallReconstructor"/>.</summary>
    private static void AddCall(ThreadSamples samples, Call call, double intervalMs, Dictionary<Path, double> times, TimeRange range)
    {
        var time = call.StartMs;
        var last = call.FirstSample + call.Samples - 1;
        for (var i = call.FirstSample; i < last; i++)
        {
            int stack = samples.StackIndexes[i], next = samples.StackIndexes[i + 1];
            if (stack == next) continue;
            double here = samples.TimesMs[i], there = samples.TimesMs[i + 1];
            if (there - here <= 2 * intervalMs)
            {
                AddUntil(stack, samples.Stacks[stack]!.Length, (here + there) / 2);
                continue;
            }
            // In a long gap, only the calls that were running on both sides are known.
            AddUntil(stack, samples.Stacks[stack]!.Length, here + intervalMs / 2);
            AddUntil(stack, CallReconstructor.CommonCalls(samples.Stacks[stack]!, samples.Stacks[next]!), there - intervalMs / 2);
        }
        var final = samples.StackIndexes[last];
        AddUntil(final, samples.Stacks[final]!.Length, call.StartMs + call.DurationMs);

        void AddUntil(int stack, int length, double end)
        {
            var path = new Path(call.ThreadId, stack, length, call.Depth);
            times[path] = times.GetValueOrDefault(path) + range.Overlap(time, end);
            time = end;
        }
    }
}
