using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Prfl.Core;

namespace Prfl.App;

/// <summary>A range of call durations, or of time. The end is exclusive, except in the histogram's last bin.</summary>
public sealed record DurationRange(double FromMs, double ToMs)
{
    public bool Contains(double ms) => ms >= FromMs && ms < ToMs;
    public TimeRange ToTime() => new(FromMs, ToMs);
}

/// <summary>
/// Shows how many calls took how long. Scroll or pinch to zoom, and drag to move when zoomed in. Click a bar,
/// or drag along the axis, to select a range of durations. When everything is in view, dragging across the bars does
/// that too. When there is room, each bar is drawn as one block per call, and clicking a block selects
/// that call. When comparing with another recording, an outline shows the bars of that one.
/// </summary>
public sealed class HistogramChart : ChartBase
{
    public static readonly StyledProperty<Histogram?> HistogramProperty =
        AvaloniaProperty.Register<HistogramChart, Histogram?>(nameof(Histogram));
    public static readonly StyledProperty<IReadOnlyList<CallRow>?> CallsProperty =
        AvaloniaProperty.Register<HistogramChart, IReadOnlyList<CallRow>?>(nameof(Calls));
    public static readonly StyledProperty<DurationRange?> SelectionProperty =
        AvaloniaProperty.Register<HistogramChart, DurationRange?>(nameof(Selection), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<DurationRange?> ViewProperty =
        AvaloniaProperty.Register<HistogramChart, DurationRange?>(nameof(View), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<CallRow?> SelectedProperty =
        AvaloniaProperty.Register<HistogramChart, CallRow?>(nameof(Selected), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    private const double MinBlockHeight = 6;
    /// <summary>After this many seconds, a bar has covered about two thirds of the way to its new height.</summary>
    private const double EaseSeconds = 0.06;

    /// <summary>Turns off the transition between bars. Meant for tests, which look at the result right away.</summary>
    public static bool IsAnimated { get; set; } = true;

    private sealed record Bar(double From, double To, double Height, double Baseline);

    // What's drawn while the bars move to their new heights, or null if they're there.
    private Bar[]? _moving;
    private double _movingYMax;
    private TimeSpan? _lastFrame;
    private bool _frameRequested;
    public static readonly StyledProperty<double> HeightShareProperty =
        AvaloniaProperty.Register<HistogramChart, double>(nameof(HeightShare), 1);

    private double? _dragStart;
    /// <summary>What was shown when a drag that moves the view started. Null while selecting.</summary>
    private Histogram? _moveFrom;
    private bool _dragged;
    private List<CallRow>?[]? _callsByBin;

    static HistogramChart() =>
        AffectsRender<HistogramChart>(HistogramProperty, CallsProperty, SelectionProperty, SelectedProperty, HeightShareProperty);

    public HistogramChart() => AddHandler(PointerTouchPadGestureMagnifyEvent, OnMagnify);

    public Histogram? Histogram { get => GetValue(HistogramProperty); set => SetValue(HistogramProperty, value); }
    /// <summary>Every call in the histogram, whether or not it's in the visible range.</summary>
    public IReadOnlyList<CallRow>? Calls { get => GetValue(CallsProperty); set => SetValue(CallsProperty, value); }
    public DurationRange? Selection { get => GetValue(SelectionProperty); set => SetValue(SelectionProperty, value); }
    /// <summary>How much of the tallest bar fits in the chart. Less than 1 makes short bars easier to see, and cuts off tall ones.</summary>
    public double HeightShare { get => GetValue(HeightShareProperty); set => SetValue(HeightShareProperty, value); }
    /// <summary>The visible range of durations, or null to show everything.</summary>
    public DurationRange? View { get => GetValue(ViewProperty); set => SetValue(ViewProperty, value); }
    public CallRow? Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HistogramProperty || change.Property == CallsProperty) _callsByBin = null;
        // Other calls aren't a change to the same bars, so show them at once.
        if (change.Property == CallsProperty) _moving = null;
        if (change.Property == HeightShareProperty && IsAnimated && Histogram is { } shown && TopLevel.GetTopLevel(this) is not null)
        {
            if (_moving is null) (_moving, _movingYMax) = (Bars(shown), YMaxOf(shown, change.GetOldValue<double>()));
            RequestFrame();
        }
        if (change.Property == HistogramProperty) StartMoving(change.OldValue as Histogram, change.NewValue as Histogram);
    }

    /// <summary>Whether bars are still on their way to their new heights.</summary>
    public bool IsMoving => _moving is not null;

    private void StartMoving(Histogram? old, Histogram? now)
    {
        // Only zooming keeps the full range. Anything else is a different chart.
        if (!IsAnimated || old is null || now is null || old.IsLog != now.IsLog || old.FullFrom != now.FullFrom || old.FullTo != now.FullTo
            || old.BaselineCounts is null != now.BaselineCounts is null
            || TopLevel.GetTopLevel(this) is null)
        {
            _moving = null;
            return;
        }
        var before = _moving ?? Bars(old);
        if (_moving is null) _movingYMax = TargetYMax(old);
        // When bars merge, keep the narrow ones until they're equally high. When they split, start from the wide ones.
        var merges = before.Length > 1 && before[^1].To - before[^1].From < (now.Edges[^1] - now.Edges[^2]) * 0.99;
        IEnumerable<Bar> bars = merges ? before.Concat(Bars(now).Where(b => b.To <= before[0].From || b.From >= before[^1].To)).OrderBy(b => b.From) : Bars(now);
        _moving = [.. bars.Select(b => b with { Height = BarAt(before, (b.From + b.To) / 2)?.Height ?? b.Height, Baseline = BarAt(before, (b.From + b.To) / 2)?.Baseline ?? b.Baseline })];
        RequestFrame();
    }

    private static Bar[] Bars(Histogram h) => [.. h.Counts.Select((_, i) => new Bar(h.Edges[i], h.Edges[i + 1], h.HeightOf(i), h.BaselineHeightOf(i)))];

    private static Bar? BarAt(Bar[] bars, double value)
    {
        int low = 0, high = bars.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (value < bars[middle].From) high = middle - 1;
            else if (value >= bars[middle].To) low = middle + 1;
            else return bars[middle];
        }
        return null;
    }

    private void RequestFrame()
    {
        if (_frameRequested || TopLevel.GetTopLevel(this) is not { } top) return;
        _frameRequested = true;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan now)
    {
        _frameRequested = false;
        InvalidateVisual();
        if (_moving is null || Histogram is not { } h) { _lastFrame = null; return; }
        // The first frame after a rest has nothing to measure from.
        var seconds = _lastFrame is { } last ? Math.Clamp((now - last).TotalSeconds, 0, 0.1) : 1 / 60.0;
        _lastFrame = now;
        var share = 1 - Math.Exp(-seconds / EaseSeconds);
        var isClose = true;
        double Ease(double from, double to)
        {
            if (Math.Abs(to - from) > 0.004 * TargetYMax(h)) isClose = false;
            return from + (to - from) * share;
        }
        _movingYMax = Ease(_movingYMax, TargetYMax(h));
        _moving = [.. _moving.Select(b => h.BinOf((b.From + b.To) / 2) is { } bin
            ? b with { Height = Ease(b.Height, h.HeightOf(bin)), Baseline = Ease(b.Baseline, h.BaselineHeightOf(bin)) } : b)];
        if (!isClose) { RequestFrame(); return; }
        (_moving, _lastFrame) = (null, null);
    }

    private static double YMaxOf(Histogram h, double share) => Math.Max(h.BaselineCounts is null ? 1 : 0.01, h.TallestHeight * share) * 1.05;
    private double TargetYMax(Histogram h) => YMaxOf(h, HeightShare);
    private double YMax => _moving is null ? TargetYMax(Histogram!) : _movingYMax;
    private double BlockHeight => Plot.Height / YMax;

    // In a bar with many calls, several share each row so that they're tall enough to click. This doesn't depend on the
    // zoom or on the animation, so that blocks stay where they are in their bar.
    private int Columns => (int)Math.Ceiling(MinBlockHeight * TargetYMax(Histogram!) / Plot.Height);

    /// <summary>
    /// Space between the blocks in a bar, or 0 if they're too narrow to draw apart. It opens up gradually, so that
    /// zooming doesn't suddenly change a bar into blocks.
    /// </summary>
    private double BlockGap(double barWidth) => Histogram!.BaselineCounts is not null ? 0 : Columns == 1 ? 1 : Math.Clamp((barWidth / Columns - 4) / 4, 0, 1);

    private int Rows(int calls) => Math.Max(1, (int)Math.Round((double)calls / Columns));

    /// <summary>
    /// Where a call is in its bar. The blocks fill the bar exactly, so a bar is as high with them as without. They line
    /// up in columns, except in the top row, which has whatever is left.
    /// </summary>
    private Rect Block((double Left, double Width) bar, double height, int calls, int index)
    {
        long rows = Rows(calls), row = Math.Min(index / Columns, rows - 1);
        long first = FirstInRow(row, rows, calls), inRow = FirstInRow(row + 1, rows, calls) - first;
        double width = bar.Width / inRow, rowHeight = height / rows, gap = Math.Min(BlockGap(bar.Width), rowHeight / 2);
        return new Rect(bar.Left + (index - first) * width, Plot.Bottom - (row + 1) * rowHeight + gap, width - (inRow > 1 ? gap : 0), rowHeight - gap);
    }

    private long FirstInRow(long row, long rows, long calls) => row == rows ? calls : row * Columns;

    /// <summary>The calls in each visible bin, shortest first.</summary>
    private List<CallRow>?[] CallsByBin()
    {
        if (_callsByBin is not null) return _callsByBin;
        var bins = new List<CallRow>?[Histogram!.Counts.Length];
        foreach (var call in Calls ?? [])
            if (Histogram.BinOf(call.DurationMs) is { } bin) (bins[bin] ??= []).Add(call);
        foreach (var bin in bins) bin?.Sort((a, b) => a.DurationMs.CompareTo(b.DurationMs));
        return _callsByBin = bins;
    }

    private double XOf(double ms) => Plot.Left + Histogram!.PositionOf(ms) * Plot.Width;

    private int? BinAt(double x)
    {
        if (Histogram is not { } h || Plot.Width <= 0) return null;
        var value = h.ValueAt(Math.Clamp((x - Plot.Left) / Plot.Width, 0, 1));
        return h.BinOf(value) ?? (value < h.Edges[0] ? 0 : h.Counts.Length - 1);
    }

    /// <summary>The single call under the pointer, if calls are drawn separately there.</summary>
    private CallRow? CallAt(Point p)
    {
        if (Histogram is not { } h || !Plot.Contains(p) || BinAt(p.X) is not { } bin || h.BaselineCounts is not null || CallsByBin()[bin] is not { } calls) return null;
        if (calls.Count == 1 && h.Counts[bin] == 1) return calls[0];
        var bar = BarX(h, bin);
        if (BlockGap(bar.Width) <= 0) return null;
        var rows = Rows(calls.Count);
        var row = (long)((Plot.Bottom - p.Y) / (calls.Count * BlockHeight) * rows);
        if (row >= rows) return null;
        long first = FirstInRow(row, rows, calls.Count), inRow = FirstInRow(row + 1, rows, calls.Count) - first;
        return calls[(int)(first + Math.Clamp((long)((p.X - bar.Left) / bar.Width * inRow), 0, inRow - 1))];
    }

    private void ZoomBy(double factor, double x, double shift = 0)
    {
        if (Histogram is not { } h || Plot.Width <= 0) return;
        var view = h.Zoom(factor, Math.Clamp((x - Plot.Left) / Plot.Width, 0, 1), shift);
        View = view is { } v ? new DurationRange(v.From, v.To) : null;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Histogram is null) return;
        var (dx, dy) = (e.Delta.X, e.Delta.Y);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && dx == 0) (dx, dy) = (dy, 0);
        // Trackpads report a little of both directions, so follow only the main one.
        if (Math.Abs(dx) > Math.Abs(dy)) ZoomBy(1, e.GetPosition(this).X, -dx * 0.08);
        else ZoomBy(Math.Pow(1.25, dy), e.GetPosition(this).X);
        e.Handled = true;
    }

    private void OnMagnify(object? sender, PointerDeltaEventArgs e)
    {
        ZoomBy(Math.Exp(Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y), e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Histogram is not { } h || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var x = e.GetPosition(this).X;
        if (e.ClickCount == 2 && BinAt(x) is { } bin)
        {
            // Leave some space on both sides, so the bar's neighbours stay in view.
            double left = h.PositionOf(h.Edges[bin]), right = h.PositionOf(h.Edges[bin + 1]), width = right - left;
            ZoomBy(1 / (width * 2), Plot.Left, left - width / 2);
            // The first click selected the bar, but zooming to it isn't meant to hide the other calls.
            Selection = null;
            _dragStart = null;
            return;
        }
        _dragStart = x;
        _dragged = false;
        _moveFrom = h.IsZoomed && !IsOnAxis(e.GetPosition(this)) ? h : null;
        e.Pointer.Capture(this);
    }

    private bool IsOnAxis(Point p) => p.Y > Plot.Bottom;

    /// <summary>Whether the selection has any calls in view, in either recording. Without any, all other views would be empty.</summary>
    private bool SelectionHasCalls() => Histogram is { } h && Selection is { } range && Enumerable.Range(0, h.Counts.Length).Any(i =>
        (h.Counts[i] > 0 || h.BaselineCounts?[i] > 0) && range.Contains((h.Edges[i] + h.Edges[i + 1]) / 2));

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragStart is null) Cursor = Histogram is not null && IsOnAxis(e.GetPosition(this)) ? RangeCursor : null;
        var x = e.GetPosition(this).X;
        if (_dragStart is not { } start || (!_dragged && Math.Abs(x - start) <= 3)) return;
        _dragged = true;
        if (_moveFrom is not { } from) Select(start, x);
        else if (Plot.Width > 0 && from.Zoom(1, 0, (start - x) / Plot.Width) is { } view) View = new DurationRange(view.From, view.To);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragStart is not null && !_dragged)
        {
            var position = e.GetPosition(this);
            if (CallAt(position) is { } call)
            {
                // Selecting a call outside the selected range wouldn't show it in the list.
                if (Selection?.Contains(call.DurationMs) == false) Selection = null;
                Selected = call;
            }
            else if (Plot.Contains(position) && BinAt(position.X) is { } bin && (Histogram!.Counts[bin] > 0 || Histogram.BaselineCounts?[bin] > 0))
            {
                // Clicking the same bar again clears the selection.
                var range = RangeOf(bin, bin);
                Selection = range == Selection ? null : range;
            }
            else Selection = null;
        }
        else if (_dragStart is not null && _moveFrom is null && !SelectionHasCalls()) Selection = null;
        _dragStart = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragStart = null;
    }

    private void Select(double x1, double x2)
    {
        if (BinAt(Math.Min(x1, x2)) is not { } first || BinAt(Math.Max(x1, x2)) is not { } last) return;
        var range = RangeOf(first, last);
        if (range != Selection) Selection = range;
    }

    private DurationRange RangeOf(int firstBin, int lastBin)
    {
        var h = Histogram!;
        // At the ends of the full range, include values that rounding left just outside the edges.
        return new DurationRange(
            h.Edges[firstBin] <= h.FullFrom ? 0 : h.Edges[firstBin],
            h.Edges[lastBin + 1] >= h.FullTo ? double.PositiveInfinity : h.Edges[lastBin + 1]);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var plot = Plot;
        if (Histogram is not { } h || plot.Width <= 0 || plot.Height <= 0) return;

        if (h.BaselineCounts is null) DrawYAxis(context, YMax, v => v.ToString("N0"), minStep: 1);
        else DrawYAxis(context, YMax, v => $"{v:0.##}%");
        DrawXAxis(context, h);
        if (h.TallestInView <= 0)
        {
            var empty = Text("No calls in this range", size: 12);
            context.DrawText(empty, new Point(plot.Center.X - empty.Width / 2, plot.Center.Y - empty.Height / 2));
            return;
        }

        using (context.PushClip(plot))
        {
            if (Selection is { } range)
            {
                DrawBars(context, h, Brush("InactiveBrush"));
                double left = Math.Max(plot.Left, XOf(range.FromMs));
                double right = double.IsPositiveInfinity(range.ToMs) ? plot.Right : Math.Min(plot.Right, XOf(range.ToMs));
                if (right > left)
                    using (context.PushClip(new Rect(left, plot.Top, right - left, plot.Height)))
                        DrawBars(context, h, Brush("SeriesBrush"));
            }
            else DrawBars(context, h, Brush("SeriesBrush"));
            if (h.BaselineCounts is not null) DrawBaseline(context, h);
            DrawSelectedCall(context, h);
        }
        DrawHover(context, h);
    }

    private (double Left, double Width) BarX(Histogram h, int bin) => BarX(h.Edges[bin], h.Edges[bin + 1]);

    private (double Left, double Width) BarX(double from, double to)
    {
        double left = XOf(from), width = XOf(to) - left;
        var gap = width > 6 ? 2 : width > 3 ? 1 : 0;
        return (left + gap / 2.0, Math.Max(1, width - gap));
    }

    private void DrawBars(DrawingContext context, Histogram h, IBrush brush)
    {
        foreach (var bar in _moving ?? Bars(h))
        {
            if (bar.Height <= 0 || bar.Height < 0.01 && h.BaselineCounts is null) continue;
            var (left, width) = BarX(bar.From, bar.To);
            if (left > Plot.Right || left + width < Plot.Left) continue;
            var calls = (int)Math.Ceiling(bar.Height);
            var gap = BlockGap(width);
            if (gap > 0)
            {
                // While moving, a bar can have part of a call.
                for (var i = 0; i < calls; i++)
                {
                    var block = Block((left, width), Math.Max(2, bar.Height * BlockHeight), calls, i);
                    if (block.Right >= Plot.Left && block.Left <= Plot.Right) context.DrawRectangle(brush, null, block, 2 * gap, 2 * gap);
                }
                continue;
            }
            // Keep a bin with a single slow call visible next to one with thousands.
            var barHeight = Math.Max(h.BaselineCounts is null ? Math.Min(2, 2 * bar.Height) : 2, bar.Height * BlockHeight);
            var radius = Math.Min(Math.Min(4, width / 2), barHeight);
            context.DrawRectangle(brush, null, new RoundedRect(new Rect(left, Plot.Bottom - barHeight, width, barHeight), radius, radius, 0, 0));
        }
    }

    /// <summary>Draws one line along the tops of the baseline's bars. Where there are none, it stays out of the way.</summary>
    private void DrawBaseline(DrawingContext context, Histogram h)
    {
        var bars = _moving ?? Bars(h);
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            var isOpen = false;
            foreach (var bar in bars)
            {
                if (bar.Baseline <= 0)
                {
                    if (isOpen) { path.LineTo(new Point(XOf(bar.From), Plot.Bottom)); path.EndFigure(false); }
                    isOpen = false;
                    continue;
                }
                if (!isOpen) path.BeginFigure(new Point(XOf(bar.From), Plot.Bottom), false);
                isOpen = true;
                var y = Plot.Bottom - Math.Max(2, bar.Baseline * BlockHeight);
                path.LineTo(new Point(XOf(bar.From), y));
                path.LineTo(new Point(XOf(bar.To), y));
            }
            if (isOpen) { path.LineTo(new Point(XOf(bars[^1].To), Plot.Bottom)); path.EndFigure(false); }
        }
        context.DrawGeometry(null, new Pen(Brush("InkBrush"), 1.5, lineJoin: PenLineJoin.Round), shape);
    }

    private void DrawSelectedCall(DrawingContext context, Histogram h)
    {
        if (Selected is not { } call || h.BinOf(call.DurationMs) is not { } bin || CallsByBin()[bin] is not { } calls) return;
        var row = calls.IndexOf(call);
        if (row < 0) return;
        var (left, width) = BarX(h, bin);
        if (BlockGap(width) > 0) context.DrawRectangle(Brush("HighlightBrush"), null, Block((left, width), Math.Max(2, calls.Count * BlockHeight), calls.Count, row), 2, 2);
        else
        {
            context.FillRectangle(Brush("HighlightBrush"), new Rect(left, Plot.Bottom - 4, width, 4));
        }
    }

    private void DrawXAxis(DrawingContext context, Histogram h)
    {
        var lastRight = double.NegativeInfinity;
        if (h.IsLog && h.To / h.From > 5)
        {
            for (var decade = Math.Pow(10, Math.Floor(Math.Log10(h.From))); decade <= h.To; decade *= 10)
                foreach (var digit in (int[])[1, 2, 5])
                    if (decade * digit >= h.From && decade * digit <= h.To)
                        DrawXLabel(context, XOf(decade * digit), DurationFormat.Format(decade * digit, decade), ref lastRight);
            return;
        }
        var step = Histogram.NiceStep((h.To - h.From) / Math.Max(2, Plot.Width / 90));
        for (var i = (long)Math.Ceiling(h.From / step - 1e-9); i * step <= h.To + step * 1e-9; i++)
            DrawXLabel(context, XOf(i * step), DurationFormat.Format(i * step, step), ref lastRight);
    }

    private void DrawHover(DrawingContext context, Histogram h)
    {
        if (_dragStart is null && Pointer is { } below && IsOnAxis(below))
            DrawTooltip(context, below - new Vector(0, 50), "Drag to select a range of durations", "The other views then only show those calls.");
        if (_dragStart is not null && _moveFrom is not null && _dragged) return;
        if (Pointer is not { } p || !Plot.Contains(p) || BinAt(p.X) is not { } bin) return;
        var binWidth = h.Edges[bin + 1] - h.Edges[bin];
        if (CallAt(p) is { } call)
        {
            var row = CallsByBin()[bin]!.IndexOf(call);
            var (x, barWidth) = BarX(h, bin);
            if (BlockGap(barWidth) > 0) context.DrawRectangle(null, new Pen(Brush("InkBrush"), 1.5), Block((x, barWidth), Math.Max(2, h.Counts[bin] * BlockHeight), h.Counts[bin], row), 2, 2);
            DrawTooltip(context, p, DurationFormat.Format(call.DurationMs, Math.Min(binWidth, call.DurationMs / 100)),
                $"at {call.Start}, {call.Thread}");
            return;
        }
        if (h.Counts[bin] == 0 && h.BaselineCounts?[bin] is null or 0) return;
        var (left, width) = BarX(h, bin);
        context.DrawRectangle(null, new Pen(Brush("MutedInkBrush"), 0.5), new Rect(left, Plot.Top, width, Plot.Height).Intersect(Plot));
        if (h.BaselineCounts is { } baseline)
        {
            DrawTooltip(context, p, $"{h.HeightOf(bin):0.#}% of calls ({h.Counts[bin]:N0}), baseline {h.BaselineHeightOf(bin):0.#}% ({baseline[bin]:N0})",
                $"{DurationFormat.Format(h.Edges[bin], binWidth)} to {DurationFormat.Format(h.Edges[bin + 1], binWidth)}");
            return;
        }
        DrawTooltip(context, p,
            $"{h.Counts[bin]:N0} {(h.Counts[bin] == 1 ? "call" : "calls")} ({100.0 * h.Counts[bin] / Math.Max(1, Calls?.Count ?? 0):0.#}%)",
            $"{DurationFormat.Format(h.Edges[bin], binWidth)} to {DurationFormat.Format(h.Edges[bin + 1], binWidth)}");
    }
}
