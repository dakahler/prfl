using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Prfl.App;

/// <param name="Before">The value for the recording it's compared with, if it was different.</param>
public sealed record SummaryFact(string Label, string Value, string? Before = null);

/// <summary>A line in one of the summary's lists. Threads have no function.</summary>
public sealed record HotSpotRow(HotSpot Spot, string Name, string Detail, bool HasCpuTimes, int? FunctionId)
{
    public string Cpu => HasCpuTimes ? DurationFormat.Format(Spot.CpuMs) : "–";
    public string Elapsed => DurationFormat.Format(Spot.ElapsedMs);
    /// <summary>The share in the recording it's compared with. Null if it isn't known.</summary>
    public double? ShareBefore { get; init; }
    public string BeforeText => IsNew ? "new" : ShareBefore is { } share ? $"{100 * share:0.0}%" : "–";
    /// <summary>The other recording doesn't have this function.</summary>
    public bool IsNew { get; init; }
    /// <summary>Where the mark for that share goes on the bar.</summary>
    public Avalonia.Thickness BeforeMargin => new(10 + Math.Clamp(ShareBefore ?? 0, 0, 1) * 80, 0, 0, 0);
    public bool HasBefore => ShareBefore is not null;
    public string Share => $"{100 * Spot.Share:0.0}%";
    public double BarWidth => Math.Clamp(Spot.Share, 0, 1) * 80;
    public string Tip => Detail.Length > 0 ? $"{Name}\n{Detail}" : Name;
}

public sealed partial class MainViewModel
{
    private const int MaxHotSpots = 8, MinComparedCalls = 5;

    [ObservableProperty] private IReadOnlyList<SummaryFact> _summaryFacts = [];
    [ObservableProperty] private IReadOnlyList<HotSpotRow> _ownHotSpots = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsAllHotSpots))] private IReadOnlyList<HotSpotRow> _hotSpots = [];
    [ObservableProperty] private IReadOnlyList<HotSpotRow> _busyThreads = [];
    [ObservableProperty] private bool _lacksCpuTimes;

    /// <summary>The functions of the program whose calls changed most, when comparing.</summary>
    [ObservableProperty] private IReadOnlyList<FunctionRow> _changedFunctions = [];
    private ProfileSummary? _summary;

    private void SetSummary(ProfileSummary summary)
    {
        _summary = summary;
        ShowSummary();
    }

    private void ShowSummary()
    {
        if (_profile is not { } profile || _summary is not { } summary) return;
        var facts = FactsOf(profile, summary, PossibleLoops, TimelineRange is null ? profile.SampleCount : summary.SampleCount);
        if (_comparison is { } comparison)
        {
            var before = FactsOf(comparison.Baseline, comparison.BaselineSummary, comparison.BaselineLoops, comparison.Baseline.SampleCount).ToDictionary(f => f.Label, f => f.Value);
            // The number of a process is different each time, which says nothing.
            static IEnumerable<string> Programs(Profile p) => p.Threads.Select(t => t.ProcessName).Distinct();
            if (Programs(profile).SequenceEqual(Programs(comparison.Baseline))) before["Program"] = facts[0].Value;
            facts = [.. facts.Select(f => before.GetValueOrDefault(f.Label, "–") is var old && old != f.Value ? f with { Before = $"was {old}" } : f)];
        }
        SummaryFacts = facts;

        // Shares of CPU time and of elapsed time can't be compared.
        var baseline = _comparison is { } c && c.BaselineSummary.HasCpuTimes == summary.HasCpuTimes ? c.BaselineSummary : null;
        double? ShareBefore(IReadOnlyList<HotSpot>? spots, int? id) =>
            spots is null || id is null ? null : spots.FirstOrDefault(s => s.Id == id)?.Share ?? 0;
        HotSpotRow Row(HotSpot h, IReadOnlyList<HotSpot>? before) => new(h, profile.Functions[h.Id].Name, profile.Functions[h.Id].Module, summary.HasCpuTimes, h.Id)
            { ShareBefore = ShareBefore(before, _comparison?.FindFunction(h.Id)), IsNew = _comparison is { } other && other.FindFunction(h.Id) is null };
        // Several threads can share a name, and then it isn't known which is which.
        int? SameThread(int id) => _comparison?.FindThreads(id) is { Count: 1 } found
            && profile.Threads.Count(t => t.IsMain == profile.Threads[id].IsMain && (t.IsMain || t.Name == profile.Threads[id].Name)) == 1 ? found.First() : null;
        OwnHotSpots = [.. summary.OwnFunctions.Take(MaxHotSpots).Select(h => Row(h, baseline?.OwnFunctions))];
        HotSpots = [.. summary.Functions.Take(MaxHotSpots).Select(h => Row(h, baseline?.Functions))];
        BusyThreads = [.. summary.Threads.Take(MaxHotSpots).Select(h => new HotSpotRow(h, profile.Threads[h.Id].Display,
            $"{(TimelineRange is { } r ? profile.Samples[h.Id].TimesMs.Count(r.Contains) : profile.Threads[h.Id].SampleCount):N0} samples", summary.HasCpuTimes, null)
            { ShareBefore = ShareBefore(baseline?.Threads, SameThread(h.Id)) })];
        LacksCpuTimes = !summary.HasCpuTimes;
        ChangedFunctions = FindChanged(profile);
    }

    private static List<SummaryFact> FactsOf(Profile profile, ProfileSummary summary, IReadOnlyList<ProgramLoop> loops, int samples)
    {
        var processes = profile.Threads.Select(t => $"{t.ProcessName} ({t.Pid})").Distinct().ToList();
        var facts = new List<SummaryFact>
        {
            new("Program", processes.Count switch { 0 => "–", 1 => processes[0], var n => $"{processes[0]} and {n - 1:N0} more" }),
        };
        if (profile.RecordedAt is { } time) facts.Add(new("Recorded", time.LocalDateTime.ToString("g")));
        if (profile.System is { Length: > 0 } system) facts.Add(new("System", system));
        facts.Add(new("Length", DurationFormat.Format(summary.LengthMs)));
        if (summary.HasCpuTimes)
            facts.Add(new("CPU time", DurationFormat.Format(summary.CpuMs)
                + (summary.LengthMs > 0 ? $" ({100 * summary.CpuMs / summary.LengthMs:0.#}% of one core)" : "")));
        facts.Add(new("Sampling", $"{1000 / profile.IntervalMs:N0} per second"));
        facts.Add(new("Samples", samples.ToString("N0")));
        facts.Add(new("Threads", profile.Threads.Count.ToString("N0")));
        if (loops.FirstOrDefault() is { } loop)
            facts.Add(new("Likely main loop", $"{profile.Functions[loop.FunctionId].Name}, every {DurationFormat.Format(loop.TypicalMs)}"));
        return facts;
    }

    /// <summary>
    /// Ranks the program's functions by how much their histograms differ and how often they were called, so that a small
    /// change to a call that's made often counts as well. With only a few calls, the difference is mostly chance.
    /// </summary>
    private List<FunctionRow> FindChanged(Profile profile)
    {
        // The summary covers all threads, whatever the filter says.
        if (BaselineCalls(null, recursive: false) is not { } before) return [];
        var range = TimelineRange?.ToTime() ?? TimeRange.All;
        // Some imported recordings don't say which code is the program's.
        var knowsOwn = KnowsOwnCode;
        return [.. profile.Functions.Where(f => !knowsOwn || profile.IsOwnCode[f.Id])
            .Select(f => RowOf(f, profile.CallsByFunction[f.Id].Where(c => !c.IsRecursive && range.Includes(c)), before)).OfType<FunctionRow>()
            .Where(r => r.Calls >= MinComparedCalls && r.Change!.Baseline.Length >= MinComparedCalls && r.DifferenceMs > 0)
            .OrderByDescending(r => r.DifferenceMs * r.Calls).Take(MaxHotSpots)];
    }

    /// <summary>Shows the histogram of a hot spot. The summary covers all threads, so the thread filter may have to go.</summary>
    public void OpenHotSpot(HotSpotRow row)
    {
        if (row.FunctionId is { } id) OpenFromSummary(id);
    }

    public void OpenFromSummary(int id)
    {
        if (_allFunctions.All(f => f.Function.Id != id)) SelectedThread = Threads[0];
        if (_allFunctions.FirstOrDefault(f => f.Function.Id == id) is not { } function) return;
        SelectedFunction = function;
        ViewIndex = HistogramTab;
    }
}
