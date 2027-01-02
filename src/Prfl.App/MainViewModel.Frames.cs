using Prfl.Core;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

/// <summary>Limits the views to one frame: one round of the main loop, whether or not the program draws anything in it.</summary>
public sealed partial class MainViewModel
{
    // A frame narrower than this part of the timeline is hard to see. Then, the timeline zooms in to it.
    private const double MinFrameShare = 0.03;

    /// <summary>The number of the frame that's selected, from 0, or null if the selected range isn't one.</summary>
    private int? SelectedFrame => TimelineRange is { } r && Loop?.FrameAt(r.FromMs) is { } frame && FrameRange(frame) == r ? frame : null;

    public bool HasFrame => SelectedFrame is not null;
    public bool CanSelectFrame => MarkedLoop is { StartsMs.Count: > 0 } && !HasFrame;
    public string RangeChipText => SelectedFrame is { } frame ? $"Frame {frame + 1:N0} of {Loop!.StartsMs.Count:N0}" : TimelineRangeText;
    public string RangeChipTip => (SelectedFrame is null ? "" : $"{LoopText}, {TimelineRangeText}. ")
        + "All views only show this part of the recording. Calls that ran partly in it keep their full duration. Totals only count the time in it.";

    private DurationRange FrameRange(int frame)
    {
        var (from, to) = Loop!.FrameRange(_profile!, frame);
        return new DurationRange(from, to);
    }

    private void NotifyFrame()
    {
        foreach (var name in (string[])[nameof(HasFrame), nameof(CanSelectFrame), nameof(RangeChipText), nameof(RangeChipTip)]) OnPropertyChanged(name);
        PreviousFrameCommand.NotifyCanExecuteChanged();
        NextFrameCommand.NotifyCanExecuteChanged();
    }

    partial void OnLoopChanged(ProgramLoop? value) => NotifyFrame();
    partial void OnShowsLoopChanged(bool value) => NotifyFrame();

    /// <summary>Selects the frame around a moment.</summary>
    public void SelectFrameAt(double ms)
    {
        if (MarkedLoop?.FrameAt(ms) is { } frame) Select(frame);
    }

    /// <summary>Selects the frame with the selected call if that's in view, or else the one in the middle of the timeline.</summary>
    [RelayCommand]
    private void SelectFrame()
    {
        double from = TimelineView?.FromMs ?? 0, to = TimelineView?.ToMs ?? EndMs;
        SelectFrameAt(SelectedCall?.Call is { } c && c.StartMs < to && c.StartMs + c.DurationMs > from ? c.StartMs : (from + to) / 2);
    }

    private bool HasPreviousFrame => SelectedFrame > 0;
    private bool HasNextFrame => SelectedFrame is { } frame && frame + 1 < Loop!.StartsMs.Count;

    [RelayCommand(CanExecute = nameof(HasPreviousFrame))]
    private void PreviousFrame() => Select(SelectedFrame!.Value - 1);

    [RelayCommand(CanExecute = nameof(HasNextFrame))]
    private void NextFrame() => Select(SelectedFrame!.Value + 1);

    private double EndMs => _profile!.Samples.Max(s => s.TimesMs is [.., var last] ? last : 0);

    private void Select(int frame)
    {
        var range = FrameRange(frame);
        TimelineRange = range;

        // Only move the timeline if the frame can't be seen well, and leave room to show what's around it.
        double length = range.ToMs - range.FromMs, end = Math.Max(EndMs, range.ToMs);
        double from = TimelineView?.FromMs ?? 0, span = (TimelineView?.ToMs ?? end) - from;
        var fits = length >= span * MinFrameShare && length <= span;
        if (fits && range.FromMs >= from && range.ToMs <= from + span) return;
        if (!fits) span = Math.Min(length * 2, end);
        from = Math.Clamp(range.FromMs + length / 2 - span / 2, 0, end - span);
        TimelineView = new DurationRange(from, from + span);
    }
}
