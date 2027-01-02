namespace Prfl.Core;

/// <summary>
/// The calls of one thread without those of library functions. What's left moves up, so that each call is right below
/// the nearest of the program's own functions that led to it.
/// </summary>
public sealed class OwnCalls
{
    private readonly IReadOnlyList<IReadOnlyList<Call>> _all;
    private readonly IReadOnlyList<bool> _isOwn;
    // For each call in the full lanes, how many of the program's own functions are above it.
    private readonly int[][] _depths;

    public OwnCalls(IReadOnlyList<IReadOnlyList<Call>> lanes, IReadOnlyList<bool> isOwn)
    {
        (_all, _isOwn) = (lanes, isOwn);
        _depths = [.. lanes.Select(l => new int[l.Count])];
        var own = new List<List<Call>>();
        for (var depth = 0; depth < lanes.Count; depth++)
            for (int i = 0, caller = 0; i < lanes[depth].Count; i++)
            {
                var call = lanes[depth][i];
                if (depth > 0)
                {
                    caller = Math.Min(CallLane.FirstEndingAfter(lanes[depth - 1], Middle(call), caller), lanes[depth - 1].Count - 1);
                    _depths[depth][i] = _depths[depth - 1][caller] + (isOwn[lanes[depth - 1][caller].FunctionId] ? 1 : 0);
                }
                if (!isOwn[call.FunctionId]) continue;
                while (own.Count <= _depths[depth][i]) own.Add([]);
                own[_depths[depth][i]].Add(call);
            }
        // Calls with different numbers of library functions above them can end up in the same lane.
        foreach (var lane in own) lane.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        Lanes = own;
    }

    /// <summary>Calls by how many of the program's own functions are above them, ordered by start time.</summary>
    public IReadOnlyList<IReadOnlyList<Call>> Lanes { get; }

    /// <summary>The lane that a call is in, or null if it's a library function.</summary>
    public int? LaneOf(Call call) =>
        _isOwn[call.FunctionId] ? _depths[call.Depth][CallLane.FirstEndingAfter(_all[call.Depth], Middle(call))] : null;

    // Rounding can make calls touch the next one, but never at their middle.
    private static double Middle(Call call) => call.StartMs + call.DurationMs / 2;
}
