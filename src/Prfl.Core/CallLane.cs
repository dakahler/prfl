namespace Prfl.Core;

/// <summary>Searches calls that don't overlap and are ordered by start time, such as those at one stack depth.</summary>
public static class CallLane
{
    /// <summary>Index of the first call that ends after a time, or the number of calls if there is none.</summary>
    public static int FirstEndingAfter(IReadOnlyList<Call> calls, double timeMs, int from = 0)
    {
        int low = from, high = calls.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (calls[middle].StartMs + calls[middle].DurationMs > timeMs) high = middle;
            else low = middle + 1;
        }
        return low;
    }

    /// <summary>The call running at a time, or the first one within a tolerance of it.</summary>
    public static Call? At(IReadOnlyList<Call> calls, double timeMs, double toleranceMs = 0)
    {
        var exact = FirstEndingAfter(calls, timeMs);
        if (exact < calls.Count && calls[exact].StartMs <= timeMs) return calls[exact];
        var near = FirstEndingAfter(calls, timeMs - toleranceMs);
        return near < calls.Count && calls[near].StartMs <= timeMs + toleranceMs ? calls[near] : null;
    }
}
