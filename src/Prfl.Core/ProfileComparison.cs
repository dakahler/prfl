namespace Prfl.Core;

/// <summary>Finds the functions of one recording in another, and measures how different their calls are.</summary>
public sealed class ProfileComparison
{
    private readonly Dictionary<(string Name, string Module), int> _functions = [];
    private readonly Dictionary<string, int> _ownFunctions = [];
    private readonly Profile _profile;

    public Profile Baseline { get; }
    /// <summary>Where the baseline is now. It may have been loaded from somewhere else before it was saved there.</summary>
    public string BaselinePath { get; }
    public ProfileSummary BaselineSummary { get; }
    public IReadOnlyList<ProgramLoop> BaselineLoops { get; }

    public ProfileComparison(Profile profile, Profile baseline, string? baselinePath = null)
    {
        (_profile, Baseline) = (profile, baseline);
        BaselinePath = baselinePath ?? baseline.Path;
        (BaselineSummary, BaselineLoops) = (ProfileSummary.Build(baseline), LoopFinder.Find(baseline));
        foreach (var f in baseline.Functions)
        {
            _functions.TryAdd((f.Name, f.Module), f.Id);
            if (baseline.IsOwnCode[f.Id]) _ownFunctions.TryAdd(f.Name, f.Id);
        }
    }

    /// <summary>The same function in the baseline, or null. The program itself may have been renamed between the two.</summary>
    public int? FindFunction(int id)
    {
        var f = _profile.Functions[id];
        return _functions.TryGetValue((f.Name, f.Module), out var match) || _profile.IsOwnCode[id] && _ownFunctions.TryGetValue(f.Name, out match) ? match : null;
    }

    /// <summary>The threads of the baseline that correspond to a thread. Threads have other numbers in each recording, so this goes by name.</summary>
    public HashSet<int> FindThreads(int id)
    {
        var thread = _profile.Threads[id];
        return [.. Baseline.Threads.Where(t => thread.IsMain ? t.IsMain : !t.IsMain && t.Name == thread.Name).Select(t => t.Id)];
    }

    /// <summary>
    /// How far apart two histograms are: the average time by which the calls of one would have to change to give the
    /// other (the Wasserstein distance). Unlike the change of the average, this also shows when some calls got slower
    /// and others faster. How many calls there are makes no difference.
    /// </summary>
    public static double Difference(IEnumerable<double> durations, IEnumerable<double> baseline)
    {
        double[] a = [.. durations.Order()], b = [.. baseline.Order()];
        if (a.Length == 0 || b.Length == 0) return 0;
        double total = 0, done = 0;
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            double endA = (i + 1.0) / a.Length, endB = (j + 1.0) / b.Length, end = Math.Min(endA, endB);
            total += (end - done) * Math.Abs(a[i] - b[j]);
            done = end;
            // Compare as whole numbers, because both can end at the same place.
            long left = (i + 1L) * b.Length, right = (j + 1L) * a.Length;
            if (left <= right) i++;
            if (right <= left) j++;
        }
        return total;
    }
}
