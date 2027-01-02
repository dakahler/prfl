using Prfl.Core;

namespace Prfl.App;

/// <summary>A function, by name because the numbers can change when names are looked up again.</summary>
public sealed record SavedFunction(string Name, string Module);

/// <param name="Column">The position of the column in the list, before any reordering.</param>
public sealed record SavedSort(int Column, bool Descending);

/// <summary>Everything about how a recording was shown. Saved as JSON, so missing values must have a sensible default.</summary>
public sealed record RecordingView
{
    public int Tab { get; init; } = MainViewModel.TimelineTab;
    public int? Thread { get; init; }
    public bool IncludeRecursive { get; init; }
    public bool JustMyCode { get; init; }
    public string Search { get; init; } = "";
    public bool LogScale { get; init; }

    public SavedFunction? Function { get; init; }
    /// <summary>The thread filter and recursive calls setting when the function was chosen. It may be hidden since.</summary>
    public int? FunctionThread { get; init; }
    public bool FunctionRecursive { get; init; }
    public int? CallThread { get; init; }
    public double? CallStartMs { get; init; }
    public DurationRange? Range { get; init; }
    public DurationRange? Zoom { get; init; }
    public double HeightShare { get; init; } = 1;
    /// <summary>The lines of the call stack that were opened or closed, in order.</summary>
    public int[] StackToggles { get; init; } = [];
    public int StackRow { get; init; } = -1;

    public DurationRange? Timeline { get; init; }
    public DurationRange? TimelineRange { get; init; }
    /// <summary>The time range when the function was chosen.</summary>
    public DurationRange? FunctionTimelineRange { get; init; }
    /// <summary>The recording it was compared with.</summary>
    public string? Baseline { get; init; }
    public bool ShowsLoop { get; init; } = true;
    /// <summary>The main loop, if the user chose it. A guess isn't saved, so that a better one can replace it.</summary>
    public SavedFunction? ChosenLoop { get; init; }
    public int LoopThread { get; init; }
    public int CodeTime { get; init; }

    // The window fills in the rest.
    public double TimelineOffset { get; set; }
    public int[] CollapsedThreads { get; set; } = [];
    public SavedSort? FunctionSort { get; set; }
    public SavedSort? CallSort { get; set; }
    public double? CodeOffset { get; set; }
}

public sealed partial class MainViewModel
{
    private readonly List<int> _stackToggles = [];
    private bool _sorting;

    public SavedViews Views { get; } = views ?? new SavedViews();

    /// <summary>Adds or applies what only the window knows, such as scroll positions.</summary>
    public Action<RecordingView>? CaptureWindow { get; set; }
    public Action<RecordingView>? RestoreWindow { get; set; }

    /// <summary>Remembers how the open recording is shown, for the next time it's opened.</summary>
    public void SaveView()
    {
        if (_profile is null || _tab is not { } tab) return;
        var view = new RecordingView
        {
            Tab = ViewIndex, Thread = ShownThreadId, IncludeRecursive = IncludeRecursive, JustMyCode = JustMyCode, Search = Search, LogScale = LogScale,
            Function = Named(_choice.Function), FunctionThread = _choice.Filter.Thread?.ThreadId, FunctionRecursive = _choice.Filter.Recursive,
            CallThread = _choice.Call?.ThreadId, CallStartMs = _choice.Call?.StartMs, Range = _choice.Range, Zoom = _choice.Zoom,
            HeightShare = HeightShare, StackToggles = [.. _stackToggles], StackRow = SelectedStackRow is { } row ? StackRows.IndexOf(row) : -1,
            Timeline = TimelineView, TimelineRange = TimelineRange, FunctionTimelineRange = _choice.Filter.Time, Baseline = BaselinePath, ShowsLoop = ShowsLoop, CodeTime = CodeTimeIndex,
            ChosenLoop = Loop is { } loop && loop != PossibleLoops.FirstOrDefault() ? Named(_profile.Functions[loop.FunctionId]) : null, LoopThread = Loop?.ThreadId ?? 0,
        };
        CaptureWindow?.Invoke(view);
        tab.View = view;
        Views.Save(tab.ViewName, view);

        static SavedFunction? Named(FunctionInfo? f) => f is null ? null : new SavedFunction(f.Name, f.Module);
    }

    /// <summary>A list deselects its row and selects it again while being sorted. This keeps that from changing anything else.</summary>
    public void WhileSorting(Action sort)
    {
        _sorting = true;
        try { sort(); }
        finally { _sorting = false; }
    }

    /// <summary>Loads the recording that this one was compared with. Nothing is said if it's gone, because the user didn't ask for it now.</summary>
    private async Task<ProfileComparison?> LoadSavedBaselineAsync(Profile profile, string name)
    {
        // A recording that's opened again keeps its current view, which is saved after this.
        var path = name == _tab?.ViewName ? BaselinePath : Views.Load<RecordingView>(name)?.Baseline;
        if (path is null || !File.Exists(path)) return null;
        try { return await Task.Run(async () => new ProfileComparison(profile, await ProfileLoader.LoadAsync(path, false))); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private void RestoreView(Profile profile, RecordingView view)
    {
        FunctionInfo? Find(SavedFunction? saved) => saved is null ? null : profile.Functions.FirstOrDefault(f => f.Name == saved.Name && f.Module == saved.Module);
        ThreadChoice ThreadOf(int? id) => Threads.FirstOrDefault(t => t.ThreadId == id) ?? Threads[0];

        _loading = true;
        (IncludeRecursive, JustMyCode, SelectedThread, Search, LogScale) = (view.IncludeRecursive, view.JustMyCode, ThreadOf(view.Thread), view.Search, view.LogScale);
        (ShowsLoop, CodeTimeIndex) = (view.ShowsLoop, view.CodeTime);
        TimelineRange = view.TimelineRange is { } range && range.ToMs > range.FromMs ? range : null;
        _loading = false;
        if (Find(view.Function) is { } function)
            _choice = new Choice(function,
                profile.CallsByFunction[function.Id].FirstOrDefault(c => c.ThreadId == view.CallThread && c.StartMs == view.CallStartMs), view.Range, view.Zoom)
                { Filter = (ThreadOf(view.FunctionThread), view.FunctionRecursive, view.FunctionTimelineRange) };
        // The same as after changing a filter: this selects what was chosen, or says that it's hidden.
        RebuildFunctions();
        if (TimelineRange is not null) SetSummary(ProfileSummary.Build(profile, TimelineRange.ToTime()));
        else ShowSummary();

        if (SelectedFunction is not null)
        {
            _restoring = true;
            try
            {
                // Selecting the call may have moved the histogram to it.
                if (_choice.Filter == (SelectedThread, IncludeRecursive, TimelineRange)) Zoom = _choice.Zoom;
                if (Zoom is not null && view.HeightShare is > 0 and <= 1) HeightShare = view.HeightShare;
            }
            finally { _restoring = false; }
            foreach (var index in view.StackToggles)
                if (index >= 0 && index < StackRows.Count) ToggleStackRow(StackRows[index]);
            if (view.StackRow >= 0 && view.StackRow < StackRows.Count) SelectedStackRow = StackRows[view.StackRow];
        }

        if (Find(view.ChosenLoop) is { } loop && view.LoopThread >= 0 && view.LoopThread < profile.Threads.Count)
            Loop = PossibleLoops.FirstOrDefault(l => l.FunctionId == loop.Id && l.ThreadId == view.LoopThread) ?? LoopFinder.From(profile, loop.Id, view.LoopThread);
        TimelineView = view.Timeline;
        ViewIndex = Math.Clamp(view.Tab, SummaryTab, CodeTab);
        RestoreWindow?.Invoke(view);
    }
}
