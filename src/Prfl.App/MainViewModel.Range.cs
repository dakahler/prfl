using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

public sealed partial class MainViewModel
{
    /// <summary>
    /// The part of the recording that all views are limited to, or null for everything. Calls that ran partly in it
    /// keep their real durations, because cutting them would put calls in the histogram that never happened. Times
    /// that are added up, such as totals and the call stack, only count what's in the range.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimelineRange), nameof(TimelineRangeText), nameof(CanLimitToView))]
    private DurationRange? _timelineRange;

    public bool HasTimelineRange => TimelineRange is not null;
    public string TimelineRangeText => TimelineRange is { } r
        ? $"{DurationFormat.TimeInRecording(r.FromMs, (r.ToMs - r.FromMs) / 100)} to {DurationFormat.TimeInRecording(r.ToMs, (r.ToMs - r.FromMs) / 100)}" : "";
    public bool CanLimitToView => TimelineView is not null && TimelineView != TimelineRange;

    private double TimeInRange(Call call) => TimelineRange?.ToTime().Overlap(call) ?? call.DurationMs;

    partial void OnTimelineRangeChanged(DurationRange? value)
    {
        NotifyFrame();
        if (_loading || _profile is not { } profile) return;
        RebuildFunctions();
        SetSummary(profile, ProfileSummary.Build(profile, value?.ToTime()));
    }

    [RelayCommand]
    private void ClearTimelineRange() => TimelineRange = null;

    /// <summary>Selects what the timeline shows.</summary>
    [RelayCommand]
    private void LimitToView()
    {
        if (TimelineView is { } view) TimelineRange = view;
    }
}
