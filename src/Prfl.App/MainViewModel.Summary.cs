using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Prfl.App;

public sealed record SummaryFact(string Label, string Value);

/// <summary>A line in one of the summary's lists. Threads have no function.</summary>
public sealed record HotSpotRow(HotSpot Spot, string Name, string Detail, bool HasCpuTimes, int? FunctionId)
{
    public string Cpu => HasCpuTimes ? DurationFormat.Format(Spot.CpuMs) : "–";
    public string Elapsed => DurationFormat.Format(Spot.ElapsedMs);
    public string Share => $"{100 * Spot.Share:0.0}%";
    public double BarWidth => Math.Clamp(Spot.Share, 0, 1) * 80;
    public string Tip => Detail.Length > 0 ? $"{Name}\n{Detail}" : Name;
}

public sealed partial class MainViewModel
{
    private const int MaxHotSpots = 8;

    [ObservableProperty] private IReadOnlyList<SummaryFact> _summaryFacts = [];
    [ObservableProperty] private IReadOnlyList<HotSpotRow> _ownHotSpots = [];
    [ObservableProperty] private IReadOnlyList<HotSpotRow> _hotSpots = [];
    [ObservableProperty] private IReadOnlyList<HotSpotRow> _busyThreads = [];
    [ObservableProperty] private bool _lacksCpuTimes;

    private void SetSummary(Profile profile, ProfileSummary summary)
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
        facts.Add(new("Samples", profile.SampleCount.ToString("N0")));
        facts.Add(new("Threads", profile.Threads.Count.ToString("N0")));
        if (PossibleLoops.FirstOrDefault() is { } loop)
            facts.Add(new("Likely main loop", $"{LoopName(loop)}, every {DurationFormat.Format(loop.TypicalMs)}"));

        HotSpotRow Row(HotSpot h) =>
            new(h, profile.Functions[h.Id].Name, profile.Functions[h.Id].Module, summary.HasCpuTimes, h.Id);
        SummaryFacts = facts;
        OwnHotSpots = [.. summary.OwnFunctions.Take(MaxHotSpots).Select(Row)];
        HotSpots = [.. summary.Functions.Take(MaxHotSpots).Select(Row)];
        BusyThreads = [.. summary.Threads.Take(MaxHotSpots).Select(h => new HotSpotRow(h, profile.Threads[h.Id].Display,
            $"{profile.Threads[h.Id].SampleCount:N0} samples", summary.HasCpuTimes, null))];
        LacksCpuTimes = !summary.HasCpuTimes;
    }

    /// <summary>Shows the histogram of a hot spot. The summary covers all threads, so the thread filter may have to go.</summary>
    public void OpenHotSpot(HotSpotRow row)
    {
        if (row.FunctionId is not { } id) return;
        if (_allFunctions.All(f => f.Function.Id != id)) SelectedThread = Threads[0];
        if (_allFunctions.FirstOrDefault(f => f.Function.Id == id) is not { } function) return;
        SelectedFunction = function;
        ViewIndex = HistogramTab;
    }
}
