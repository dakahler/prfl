using Avalonia;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Prfl.Core;

namespace Prfl.App;

/// <summary>
/// Shows every call as a block over time, with one group of rows per thread and callers above the functions they
/// called. Scroll or pinch to zoom, drag to move, click a block to select that call. Drag along the time scale to select a
/// range of time.
/// </summary>
public sealed class TimelineChart : ChartBase
{
    public static readonly StyledProperty<Profile?> ProfileProperty =
        AvaloniaProperty.Register<TimelineChart, Profile?>(nameof(Profile));
    public static readonly StyledProperty<int?> ThreadIdProperty =
        AvaloniaProperty.Register<TimelineChart, int?>(nameof(ThreadId));
    public static readonly StyledProperty<bool> HidesLibrariesProperty =
        AvaloniaProperty.Register<TimelineChart, bool>(nameof(HidesLibraries));
    public static readonly StyledProperty<int> SelectedFunctionIdProperty =
        AvaloniaProperty.Register<TimelineChart, int>(nameof(SelectedFunctionId), -1);
    public static readonly StyledProperty<CallRow?> SelectedProperty =
        AvaloniaProperty.Register<TimelineChart, CallRow?>(nameof(Selected));
    public static readonly StyledProperty<DurationRange?> ViewProperty =
        AvaloniaProperty.Register<TimelineChart, DurationRange?>(nameof(View), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<DurationRange?> RangeProperty =
        AvaloniaProperty.Register<TimelineChart, DurationRange?>(nameof(Range), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<ProgramLoop?> LoopProperty =
        AvaloniaProperty.Register<TimelineChart, ProgramLoop?>(nameof(Loop));
    public static readonly DirectProperty<TimelineChart, bool> HidesLoopProperty =
        AvaloniaProperty.RegisterDirect<TimelineChart, bool>(nameof(HidesLoop), c => c.HidesLoop);
    public static readonly StyledProperty<double> OffsetProperty =
        AvaloniaProperty.Register<TimelineChart, double>(nameof(Offset), defaultBindingMode: BindingMode.TwoWay);
    public static readonly DirectProperty<TimelineChart, double> MaxOffsetProperty =
        AvaloniaProperty.RegisterDirect<TimelineChart, double>(nameof(MaxOffset), c => c.MaxOffset);
    public static readonly DirectProperty<TimelineChart, double> ViewportProperty =
        AvaloniaProperty.RegisterDirect<TimelineChart, double>(nameof(Viewport), c => c.Viewport);

    private const double RulerHeight = 22, HeaderHeight = 22, LaneHeight = 18, TrackGap = 6;
    private const double EdgeWidth = 5;
    private const double MinSpanMs = 0.001, MinLoopSpacing = 24, MinRevealedWidth = 24;

    private sealed class Track(ThreadInfo thread, IReadOnlyList<IReadOnlyList<Call>> lanes, OwnCalls? own)
    {
        public ThreadInfo Thread => thread;
        public IReadOnlyList<IReadOnlyList<Call>> Lanes => lanes;
        public bool IsExpanded { get; set; } = true;
        public double Top { get; set; }
        public double Height => HeaderHeight + TrackGap + (IsExpanded ? lanes.Count * LaneHeight : 0);
        public double LaneTop(int lane) => Top + HeaderHeight + lane * LaneHeight;
        /// <summary>The row of a call, or null if it's hidden.</summary>
        public int? LaneOf(Call call) => own is null ? call.Depth : own.LaneOf(call);
    }

    private List<Track> _tracks = [];
    private double _endMs = 1, _maxOffset, _viewport;
    private (Point At, double From, double Offset)? _press;
    private bool _dragged, _picking, _revealWhenSized;
    private Call? _picked;
    private double? _offsetWhenSized;
    // While a range is being selected: the end that stays where it is, and the range so far.
    private double? _rangeAnchor;
    private DurationRange? _newRange;

    static TimelineChart() => AffectsRender<TimelineChart>(SelectedFunctionIdProperty, SelectedProperty, ViewProperty, OffsetProperty, LoopProperty, RangeProperty);

    public TimelineChart() => AddHandler(PointerTouchPadGestureMagnifyEvent, (_, e) =>
    {
        ZoomBy(Math.Exp(Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y), e.GetPosition(this).X);
        e.Handled = true;
    });

    public Profile? Profile { get => GetValue(ProfileProperty); set => SetValue(ProfileProperty, value); }
    /// <summary>The thread to show, or null for all of them.</summary>
    public int? ThreadId { get => GetValue(ThreadIdProperty); set => SetValue(ThreadIdProperty, value); }
    /// <summary>Leaves out library functions, and threads that only ran those.</summary>
    public bool HidesLibraries { get => GetValue(HidesLibrariesProperty); set => SetValue(HidesLibrariesProperty, value); }
    /// <summary>The function whose calls are highlighted, or -1.</summary>
    public int SelectedFunctionId { get => GetValue(SelectedFunctionIdProperty); set => SetValue(SelectedFunctionIdProperty, value); }
    public CallRow? Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    /// <summary>The visible range of time, or null to show everything.</summary>
    public DurationRange? View { get => GetValue(ViewProperty); set => SetValue(ViewProperty, value); }
    /// <summary>The selected range of time, or null if nothing is left out.</summary>
    public DurationRange? Range { get => GetValue(RangeProperty); set => SetValue(RangeProperty, value); }
    /// <summary>The loop to mark with a dotted line at the start of each frame.</summary>
    public ProgramLoop? Loop { get => GetValue(LoopProperty); set => SetValue(LoopProperty, value); }
    /// <summary>The loop's lines would be too close together, so they aren't drawn until the view is zoomed in.</summary>
    public bool HidesLoop { get; private set => SetAndRaise(HidesLoopProperty, ref field, value); }
    /// <summary>How far down the rows are scrolled.</summary>
    public double Offset { get => GetValue(OffsetProperty); set => SetValue(OffsetProperty, value); }
    public double MaxOffset { get => _maxOffset; private set => SetAndRaise(MaxOffsetProperty, ref _maxOffset, value); }
    public double Viewport { get => _viewport; private set => SetAndRaise(ViewportProperty, ref _viewport, value); }

    /// <summary>The threads whose calls are hidden.</summary>
    public int[] CollapsedThreads => [.. _tracks.Where(t => !t.IsExpanded).Select(t => t.Thread.Id)];

    /// <summary>How far it's scrolled, or will be once it has been shown.</summary>
    public double RestorableOffset => _offsetWhenSized ?? Offset;

    /// <summary>Puts the rows back as they were, even if that leaves the selected call out of view.</summary>
    public void Restore(double offset, IReadOnlyCollection<int> collapsedThreads)
    {
        _revealWhenSized = false;
        foreach (var track in _tracks) track.IsExpanded = !collapsedThreads.Contains(track.Thread.Id);
        Arrange();
        // Before the first layout, there's no telling how far it can scroll.
        if (Viewport > 0) Offset = Math.Clamp(offset, 0, MaxOffset);
        else _offsetWhenSized = offset;
    }

    /// <summary>A call was clicked.</summary>
    public event Action<Call>? CallPicked;
    /// <summary>A moment on the time scale was double-clicked.</summary>
    public event Action<double>? TimeOpened;
    /// <summary>A call was double-clicked.</summary>
    public event Action<Call>? CallOpened;

    /// <summary>Says whether the selected call is only being selected again, after a filter changed. That's no reason to move.</summary>
    public Func<bool>? IsReselecting { get; set; }

    private double From => View?.FromMs ?? 0;
    private double Span => View is { } v ? v.ToMs - v.FromMs : _endMs;
    private double XOf(double ms) => (ms - From) / Span * Bounds.Width;
    private double TimeAt(double x) => From + x / Bounds.Width * Span;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LoopProperty || change.Property == ViewProperty || change.Property == BoundsProperty || change.Property == ProfileProperty)
            // Loops often run in bursts, so the average spacing would be misleading.
            HidesLoop = Loop is { StartsMs.Count: > 1 } loop && loop.TypicalMs / Span * Bounds.Width < MinLoopSpacing;
        if (change.Property == ProfileProperty || change.Property == ThreadIdProperty) BuildTracks();
        else if (change.Property == HidesLibrariesProperty)
        {
            // The threads stay the same, so those that were closed stay closed.
            var collapsed = CollapsedThreads;
            BuildTracks();
            foreach (var track in _tracks) track.IsExpanded = !collapsed.Contains(track.Thread.Id);
            Arrange();
        }
        else if (change.Property == SelectedProperty && IsReselecting?.Invoke() != true) Reveal();
        else if (change.Property == BoundsProperty)
        {
            Arrange();
            if (_offsetWhenSized is { } offset && Viewport > 0)
            {
                _offsetWhenSized = null;
                Offset = Math.Clamp(offset, 0, MaxOffset);
            }
            if (_revealWhenSized) Reveal();
        }
    }

    private void BuildTracks()
    {
        _picked = null;
        _tracks = Profile is not { } profile ? [] : [.. profile.Threads
            .Where(t => ThreadId is not { } id || t.Id == id).OrderByDescending(t => t.SampleCount)
            .Select(t => HidesLibraries && profile.OwnCallsOf(t.Id) is var own ? new Track(t, own.Lanes, own) : new Track(t, profile.Lanes[t.Id], null))
            .Where(t => t.Lanes.Count > 0 || ThreadId is not null || !HidesLibraries)];
        if (Profile is { } p)
        {
            _endMs = Math.Max(1, p.Lanes.SelectMany(l => l.Take(1)).Where(l => l.Count > 0).Select(l => l[^1].StartMs + l[^1].DurationMs).DefaultIfEmpty(1).Max());
        }
        Offset = 0;
        _offsetWhenSized = null;
        Arrange();
        Reveal(keepTime: true);
    }

    private void Arrange()
    {
        var y = 0.0;
        foreach (var track in _tracks)
        {
            track.Top = y;
            y += track.Height;
        }
        Viewport = Math.Max(0, Bounds.Height - RulerHeight);
        MaxOffset = Math.Max(0, y - Viewport);
        Offset = Math.Clamp(Offset, 0, MaxOffset);
        InvalidateVisual();
    }

    private (int First, int Count) VisibleFrames()
    {
        if (Loop is not { } loop) return (0, 0);
        var first = FirstFrameFrom(From);
        return (first, FirstFrameFrom(From + Span) - first);

        int FirstFrameFrom(double ms)
        {
            int low = 0, high = loop.StartsMs.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (loop.StartsMs[middle] >= ms) high = middle;
                else low = middle + 1;
            }
            return low;
        }
    }

    private void DrawLoop(DrawingContext context)
    {
        if (Loop is not { } loop || HidesLoop) return;
        var pen = new Pen(Brush("InkBrush"), 1, new DashStyle([1, 3], 0));
        var (first, count) = VisibleFrames();
        using (context.PushOpacity(0.5))
            for (var i = first; i < first + count; i++)
            {
                var x = Math.Round(XOf(loop.StartsMs[i])) + 0.5;
                // Skip the threads' names, to keep them readable.
                foreach (var track in _tracks)
                    if (track.IsExpanded && RulerHeight + track.LaneTop(0) - Offset is var top && top < Bounds.Height)
                        context.DrawLine(pen, new Point(x, top), new Point(x, top + track.Lanes.Count * LaneHeight));
            }
    }

    private void Show(double from, double span)
    {
        if (span >= _endMs * 0.9999) { View = null; return; }
        span = Math.Max(span, MinSpanMs);
        from = Math.Clamp(from, 0, _endMs - span);
        View = new DurationRange(from, from + span);
    }

    private void ZoomBy(double factor, double x)
    {
        if (Bounds.Width <= 0 || Profile is null) return;
        var span = Math.Clamp(Span / factor, MinSpanMs, _endMs);
        Show(TimeAt(x) - x / Bounds.Width * span, span);
    }

    /// <summary>Moves to the selected call, and zooms in if it's too short to see, unless it was clicked here.</summary>
    /// <param name="keepTime">Only scrolls up or down to its row.</param>
    public void Reveal(bool keepTime = false)
    {
        _revealWhenSized = false;
        if (_picking || Selected?.Call is not { } call || _tracks.Find(t => t.Thread.Id == call.ThreadId) is not { } track) return;
        if (Bounds.Width <= 0 || Viewport <= 0) { _revealWhenSized = true; return; }
        double left = XOf(call.StartMs), right = XOf(call.StartMs + call.DurationMs);
        if (!keepTime && (right - left < MinRevealedWidth || right < 0 || left > Bounds.Width))
        {
            // Leave room around it, to show what ran before and after.
            var span = right - left < MinRevealedWidth ? Math.Min(call.DurationMs * 8, _endMs) : Span;
            Show(call.StartMs + call.DurationMs / 2 - span / 2, span);
        }
        if (track.LaneOf(call) is not { } lane) return;
        if (!track.IsExpanded)
        {
            track.IsExpanded = true;
            Arrange();
        }
        var top = track.LaneTop(lane);
        if (top < Offset || top + LaneHeight > Offset + Viewport) Offset = Math.Clamp(top - Viewport / 2, 0, MaxOffset);
    }

    private (Track Track, int Lane)? RowAt(double y)
    {
        if (y < RulerHeight) return null;
        y += Offset - RulerHeight;
        foreach (var track in _tracks)
            if (y >= track.Top && y < track.Top + track.Height - TrackGap)
                return (track, (int)Math.Floor((y - track.Top - HeaderHeight) / LaneHeight));
        return null;
    }

    private Call? CallAt(Point p) =>
        RowAt(p.Y) is (var track, >= 0 and var lane) && Bounds.Width > 0
            && CallLane.At(track.Lanes[lane], TimeAt(p.X), 2 / Bounds.Width * Span) is { } call
            // Calls outside the range aren't in the other views.
            && Range?.ToTime().Includes(call) != false ? call : null;

    private double ClampedTimeAt(double x) => Math.Clamp(TimeAt(x), 0, _endMs);

    /// <summary>Starts a new range, or moves an end of the one there is.</summary>
    private void PressRuler(double x)
    {
        _newRange = null;
        _rangeAnchor = Range is { } r && Math.Abs(XOf(r.FromMs) - x) <= EdgeWidth ? r.ToMs
            : Range is { } s && Math.Abs(XOf(s.ToMs) - x) <= EdgeWidth ? s.FromMs : ClampedTimeAt(x);
    }

    private void ReleaseRuler()
    {
        var range = _newRange;
        (_rangeAnchor, _newRange) = (null, null);
        InvalidateVisual();
        Range = range;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Profile is null) return;
        var (dx, dy) = (e.Delta.X, e.Delta.Y);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && dx == 0) (dx, dy) = (dy, 0);
        // Trackpads report a little of both directions, so follow only the main one.
        if (Math.Abs(dx) > Math.Abs(dy)) { if (View is not null) Show(From - dx * 0.08 * Span, Span); }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) Offset = Math.Clamp(Offset - dy * LaneHeight * 3, 0, MaxOffset);
        else ZoomBy(Math.Pow(1.25, dy), e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2 && _picked is { } call && CallAt(e.GetPosition(this)) == call)
        {
            _press = null;
            CallOpened?.Invoke(call);
            return;
        }
        if (e.ClickCount == 2 && e.GetPosition(this).Y < RulerHeight && Loop is not null && Bounds.Width > 0)
        {
            _press = null;
            TimeOpened?.Invoke(ClampedTimeAt(e.GetPosition(this).X));
            return;
        }
        _dragged = false;
        if (e.GetPosition(this).Y < RulerHeight && Profile is not null && Bounds.Width > 0) PressRuler(e.GetPosition(this).X);
        else _press = (e.GetPosition(this), From, Offset);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Cursor = _rangeAnchor is not null || _press is null && e.GetPosition(this).Y < RulerHeight ? RangeCursor : null;
        if (_rangeAnchor is { } anchor)
        {
            // Clicking without moving clears the range, except on one of its ends.
            if (!_dragged && Pointer is { } p && Math.Abs(XOf(anchor) - p.X) <= 3) return;
            _dragged = true;
            var time = ClampedTimeAt(e.GetPosition(this).X);
            if (time != anchor) _newRange = new(Math.Min(anchor, time), Math.Max(anchor, time));
            return;
        }
        if (_press is not { } press) return;
        var moved = e.GetPosition(this) - press.At;
        if (!_dragged && Math.Abs(moved.X) <= 3 && Math.Abs(moved.Y) <= 3) return;
        _dragged = true;
        if (View is not null) Show(press.From - moved.X / Bounds.Width * Span, Span);
        Offset = Math.Clamp(press.Offset - moved.Y, 0, MaxOffset);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_rangeAnchor is not null)
        {
            ReleaseRuler();
            e.Pointer.Capture(null);
            return;
        }
        var clicked = _press is not null && !_dragged;
        _press = null;
        e.Pointer.Capture(null);
        if (!clicked) return;
        var position = e.GetPosition(this);
        if (CallAt(position) is { } call)
        {
            _picked = call;
            _picking = true;
            try { CallPicked?.Invoke(call); }
            finally { _picking = false; }
        }
        else if (RowAt(position.Y) is (var track, < 0))
        {
            track.IsExpanded = !track.IsExpanded;
            Arrange();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _press = null;
        (_rangeAnchor, _newRange) = (null, null);
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        context.FillRectangle(Brushes.Transparent, new Rect(size));
        if (Profile is not { } profile || size.Width <= 0 || size.Height <= RulerHeight) return;

        DrawRuler(context);
        using (context.PushClip(new Rect(0, RulerHeight, size.Width, size.Height - RulerHeight)))
        {
            foreach (var track in _tracks)
            {
                var top = RulerHeight + track.Top - Offset;
                if (top > size.Height || top + track.Height < RulerHeight) continue;
                DrawHeader(context, track, top);
                if (!track.IsExpanded) continue;
                for (var depth = 0; depth < track.Lanes.Count; depth++)
                {
                    var y = RulerHeight + track.LaneTop(depth) - Offset;
                    if (y < size.Height && y + LaneHeight > RulerHeight) DrawLane(context, profile, track.Lanes[depth], y);
                }
            }
            DrawShortSelectedCalls(context, profile);
            if (Selected?.Call is { } selected && RectOf(selected) is { } rect) DrawBlock(context, profile, selected, rect, "HighlightBrush", "OnHighlightBrush");
            DrawLoop(context);
        }
        DrawRange(context);
        if (_rangeAnchor is null && Pointer is { Y: < (int)RulerHeight } hint)
            DrawTooltip(context, hint + new Vector(0, 34), Range is null ? "Drag to select a range of time" : "Drag to select another range. Click to show all.",
                Range is null ? Loop is null ? "The other views then only show that time." : "Double-click to select one frame." : "To change this one, drag one of its ends.");
        if (_dragged && _press is not null) return;
        if (Pointer is { } pointer && CallAt(pointer) is { } hovered && RectOf(hovered) is { } hoveredRect)
        {
            context.DrawRectangle(null, new Pen(Brush("InkBrush"), 1.5), hoveredRect, 2, 2);
            var function = profile.Functions[hovered.FunctionId];
            var name = function.Name.Length > 90 ? function.Name[..89] + "…" : function.Name;
            var place = function.Module.Length > 0 ? $" in {function.Module}" : "";
            DrawTooltip(context, pointer, name, $"{DurationFormat.Format(hovered.DurationMs)} at {hovered.StartMs / 1000:0.0000} s{place}. Double-click for its histogram.");
        }
    }

    private void DrawRange(DrawingContext context)
    {
        if ((_newRange ?? Range) is not { } range) return;
        double left = Math.Clamp(XOf(range.FromMs), 0, Bounds.Width), right = Math.Clamp(XOf(range.ToMs), 0, Bounds.Width);
        using (context.PushOpacity(0.65))
        {
            context.FillRectangle(Brush("SurfaceBrush"), new Rect(0, 0, left, Bounds.Height));
            context.FillRectangle(Brush("SurfaceBrush"), new Rect(right, 0, Bounds.Width - right, Bounds.Height));
        }
        if (right <= 0 || left >= Bounds.Width) return;
        var pen = new Pen(Brush("SeriesBrush"), 1.5);
        context.FillRectangle(Brush("SeriesBrush"), new Rect(left, RulerHeight - 4, Math.Max(1, right - left), 3));
        if (XOf(range.FromMs) >= 0) context.DrawLine(pen, new Point(left, 0), new Point(left, Bounds.Height));
        if (XOf(range.ToMs) <= Bounds.Width) context.DrawLine(pen, new Point(right, 0), new Point(right, Bounds.Height));
    }

    private void DrawRuler(DrawingContext context)
    {
        var step = Histogram.NiceStep(Span / Math.Max(2, Bounds.Width / 110));
        var line = new Pen(Brush("LineBrush"));
        for (var i = (long)Math.Ceiling(From / step - 1e-9); i * step <= From + Span; i++)
        {
            var x = Math.Round(XOf(i * step)) + 0.5;
            context.DrawLine(line, new Point(x, 0), new Point(x, Bounds.Height));
            var label = Text(DurationFormat.TimeInRecording(i * step, step));
            if (x + 4 + label.Width < Bounds.Width) context.DrawText(label, new Point(x + 4, 3));
        }
    }

    private void DrawHeader(DrawingContext context, Track track, double top)
    {
        context.FillRectangle(Brush("SurfaceBrush"), new Rect(0, top, Bounds.Width, HeaderHeight));
        var pen = new Pen(Brush("InkBrush"), 1.5);
        var c = new Point(9, top + HeaderHeight / 2);
        Point[] arrow = track.IsExpanded ? [new(-4, -2), new(0, 2), new(4, -2)] : [new(-2, -4), new(2, 0), new(-2, 4)];
        context.DrawLine(pen, c + arrow[0], c + arrow[1]);
        context.DrawLine(pen, c + arrow[1], c + arrow[2]);
        var label = Text($"{track.Thread.Display}, {track.Thread.SampleCount:N0} samples", "InkBrush", 12);
        context.DrawText(label, new Point(20, top + (HeaderHeight - label.Height) / 2));
    }

    private void DrawLane(DrawingContext context, Profile profile, IReadOnlyList<Call> calls, double y)
    {
        var i = CallLane.FirstEndingAfter(calls, From);
        while (i < calls.Count && XOf(calls[i].StartMs) is var left && left < Bounds.Width)
        {
            var call = calls[i];
            var right = XOf(call.StartMs + call.DurationMs);
            var (fill, ink) = call.FunctionId == SelectedFunctionId ? ("SeriesBrush", "OnSeriesBrush")
                : (profile.IsOwnCode[call.FunctionId] ? "OwnCodeBrush" : "OtherCodeBrush", "InkBrush");
            DrawBlock(context, profile, call, BlockRect(left, right, y), fill, ink);
            // Where calls are narrower than a pixel, one block stands for all that share it.
            i = right - left < 1 ? Math.Max(i + 1, CallLane.FirstEndingAfter(calls, TimeAt(left + 1), i)) : i + 1;
        }
    }

    /// <summary>Calls of the selected function that are too narrow to be sure <see cref="DrawLane"/> drew them.</summary>
    private void DrawShortSelectedCalls(DrawingContext context, Profile profile)
    {
        if (SelectedFunctionId < 0 || SelectedFunctionId >= profile.CallsByFunction.Count) return;
        var drawn = new HashSet<(int, int)>();
        foreach (var call in profile.CallsByFunction[SelectedFunctionId])
            if (call.DurationMs / Span * Bounds.Width < 3 && RectOf(call) is { } rect && drawn.Add(((int)rect.X, (int)rect.Y)))
                context.FillRectangle(Brush("SeriesBrush"), rect);
    }

    private static Rect BlockRect(double left, double right, double y)
    {
        var width = right - left;
        return new Rect(left, y, Math.Max(1.5, width > 3 ? width - 1 : width), LaneHeight - 1);
    }

    private Rect? RectOf(Call call)
    {
        if (_tracks.Find(t => t.Thread.Id == call.ThreadId) is not { IsExpanded: true } track || track.LaneOf(call) is not { } lane) return null;
        double left = XOf(call.StartMs), right = XOf(call.StartMs + call.DurationMs), y = RulerHeight + track.LaneTop(lane) - Offset;
        return right < 0 || left > Bounds.Width || y > Bounds.Height || y + LaneHeight < RulerHeight ? null
            : BlockRect(Math.Max(left, -10), Math.Min(right, Bounds.Width + 10), y);
    }

    private void DrawBlock(DrawingContext context, Profile profile, Call call, Rect rect, string fill, string ink)
    {
        // Very wide rectangles lose precision when zoomed in, so keep to what's visible.
        rect = rect.Intersect(new Rect(-10, rect.Y, Bounds.Width + 20, rect.Height));
        context.DrawRectangle(Brush(fill), null, rect, rect.Width > 4 ? 2 : 0, rect.Width > 4 ? 2 : 0);
        var textLeft = Math.Max(rect.X, 0) + 4;
        var room = Math.Min(rect.Right, Bounds.Width) - textLeft - 3;
        if (room < 24) return;
        var label = Text(profile.Functions[call.FunctionId].Name, ink);
        label.MaxLineCount = 1;
        label.MaxTextWidth = room;
        label.Trimming = TextTrimming.CharacterEllipsis;
        context.DrawText(label, new Point(textLeft, rect.Y + (rect.Height - label.Height) / 2));
    }
}
