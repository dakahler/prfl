using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

public sealed partial class MainViewModel
{
    private bool _pickingInTimeline;

    /// <summary>The range of time the timeline is zoomed to, or null to show everything.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanLimitToView))] private DurationRange? _timelineView;

    /// <summary>Guesses at the program's main loop, with the most likely first.</summary>
    public IReadOnlyList<ProgramLoop> PossibleLoops { get; private set; } = [];

    /// <summary>The loop to mark in the timeline, or null if none was found.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoopText), nameof(LoopNote), nameof(MarkedLoop))]
    private ProgramLoop? _loop;

    /// <summary>Whether to mark the loop. Stays the same when another recording is opened.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarkedLoop))]
    private bool _showsLoop = true;

    public ProgramLoop? MarkedLoop => ShowsLoop ? Loop : null;
    public string LoopText => Loop is { } l ? LoopName(l) : "None found";
    public string LoopNote => Loop is not { } l ? "Click to use a function you've selected."
        : l.StartsMs.Count == 1 ? "1 time" : $"{l.StartsMs.Count:N0} times, typically {DurationFormat.Format(l.TypicalMs)} apart";

    public string LoopName(ProgramLoop loop) => _profile!.Functions[loop.FunctionId].Name;

    /// <summary>Marks each call of the selected function, in the thread of the selected call or else its busiest thread.</summary>
    public void UseSelectionAsLoop()
    {
        if (_profile is null || SelectedFunction is not { } function || AllCalls.Count == 0) return;
        var thread = SelectedCall?.Call.ThreadId
            ?? AllCalls.GroupBy(c => c.Call.ThreadId).MaxBy(g => g.Sum(c => c.DurationMs))!.Key;
        Loop = LoopFinder.From(_profile, function.Function.Id, thread);
    }

    // The order of the tabs.
    public const int SummaryTab = 0, TimelineTab = 1, HistogramTab = 2, CodeTab = 3;

    /// <summary>The selected tab.</summary>
    public int ViewIndex
    {
        get;
        set
        {
            if (value < 0 || !SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(ShowsHistogram));
            OnPropertyChanged(nameof(ShowsTimeline));
            OnPropertyChanged(nameof(ShowsSummary));
            OnPropertyChanged(nameof(ShowsCode));
            RebuildCode();
        }
    }

    public bool ShowsHistogram => ViewIndex == HistogramTab;
    public bool ShowsTimeline => ViewIndex == TimelineTab;
    public bool ShowsSummary => ViewIndex == SummaryTab;
    public bool ShowsCode => ViewIndex == CodeTab;
    public Profile? Profile => _profile;
    public int? ShownThreadId => SelectedThread?.ThreadId;
    public int SelectedFunctionId => SelectedFunction?.Function.Id ?? -1;
    public string TimelineNote => SelectedFunction is not { } f ? "Click a block to select that call."
        : SelectedCall is { } c ? $"{c.Duration} at {c.Start}: {f.Name}" : $"{f.Calls:N0} {(f.Calls == 1 ? "call" : "calls")}: {f.Name}";

    /// <summary>Selects a call and its function, and stays in the timeline.</summary>
    public void SelectInTimeline(Call call)
    {
        if (_profile is null) return;
        // Nested recursive calls may be left out of the list. If so, select the outermost one around it.
        if (!Includes(call))
            call = _profile.Lanes[call.ThreadId].Take(call.Depth).Select(lane => CallLane.At(lane, call.StartMs))
                .FirstOrDefault(c => c?.FunctionId == call.FunctionId) ?? call;
        if (_allFunctions.FirstOrDefault(f => f.Function.Id == call.FunctionId) is not { } function) return;
        _pickingInTimeline = true;
        try { SelectedFunction = function; }
        finally { _pickingInTimeline = false; }
        if (Range?.Contains(call.DurationMs) == false) Range = null;
        SelectedCall = Calls.FirstOrDefault(c => c.Call == call);
    }

    /// <summary>
    /// Selects the call of the selected function that has most to do with what the timeline shows: one that ran during
    /// the given call, or else the longest in view, or else the nearest.
    /// </summary>
    public void SelectCallNear(Call? other = null)
    {
        if (AllCalls.Count == 0) return;
        double from = TimelineView?.FromMs ?? 0, to = TimelineView?.ToMs ?? double.PositiveInfinity;
        double Overlap(CallRow row, double start, double end) => Math.Min(row.Call.StartMs + row.DurationMs, end) - Math.Max(row.Call.StartMs, start);
        if (Range is not null) Range = null;
        SelectedCall = (other is { } o ? Longest(AllCalls.Where(c => c.Call.ThreadId == o.ThreadId), o.StartMs, o.StartMs + o.DurationMs) : null)
            ?? Longest(AllCalls, from, to)
            // The gap to the view is a negative overlap.
            ?? AllCalls.MaxBy(c => Overlap(c, from, to));

        // Rounding can make calls next to each other overlap a little.
        CallRow? Longest(IEnumerable<CallRow> calls, double start, double end) =>
            calls.MaxBy(c => Overlap(c, start, end)) is { } best && Overlap(best, start, end) > 1e-6 ? best : null;
    }

    [RelayCommand]
    private void ShowHistogram() => ViewIndex = HistogramTab;

    [RelayCommand]
    private void ResetTimeline() => TimelineView = null;
}
