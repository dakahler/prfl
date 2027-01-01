using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Prfl.Core;

namespace Prfl.App;

/// <summary>Plots each call by start time and duration. Click a point to select that call.</summary>
public sealed class CallsChart : ChartBase
{
    public static readonly StyledProperty<IReadOnlyList<CallRow>?> CallsProperty =
        AvaloniaProperty.Register<CallsChart, IReadOnlyList<CallRow>?>(nameof(Calls));
    public static readonly StyledProperty<CallRow?> SelectedProperty =
        AvaloniaProperty.Register<CallsChart, CallRow?>(nameof(Selected), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    private double _from, _to = 1, _max = 1;

    static CallsChart() => AffectsRender<CallsChart>(CallsProperty, SelectedProperty);

    public IReadOnlyList<CallRow>? Calls { get => GetValue(CallsProperty); set => SetValue(CallsProperty, value); }
    public CallRow? Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != CallsProperty || Calls is not { Count: > 0 } calls) return;
        _from = calls.Min(c => c.StartMs);
        _to = Math.Max(calls.Max(c => c.StartMs), _from + 100);
        _max = Math.Max(calls.Max(c => c.DurationMs) * 1.05, 1e-6);
    }

    private Point Position(CallRow c)
    {
        var plot = Plot;
        return new Point(plot.Left + (c.StartMs - _from) / (_to - _from) * plot.Width,
            plot.Bottom - c.DurationMs / _max * plot.Height);
    }

    private CallRow? Nearest(Point p)
    {
        CallRow? best = null;
        var bestDistance = 14.0 * 14.0;
        foreach (var c in Calls ?? [])
        {
            var d = Position(c) - p;
            var distance = d.X * d.X + d.Y * d.Y;
            if (distance < bestDistance) (best, bestDistance) = (c, distance);
        }
        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Nearest(e.GetPosition(this)) is { } call) Selected = call;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var plot = Plot;
        if (Calls is not { Count: > 0 } calls || plot.Width <= 0 || plot.Height <= 0) return;

        DrawYAxis(context, _max, DurationFormat.Format);
        var step = Histogram.NiceStep((_to - _from) / Math.Max(2, plot.Width / 110));
        var lastRight = double.NegativeInfinity;
        for (var t = Math.Ceiling(_from / step) * step; t <= _to; t += step)
            DrawXLabel(context, plot.Left + (t - _from) / (_to - _from) * plot.Width, DurationFormat.TimeInRecording(t, step), ref lastRight);

        // Draw at most one dot per 2x2 pixel cell, which keeps very large profiles responsive.
        var brush = Brush("SeriesBrush");
        var drawn = new HashSet<(int, int)>();
        using (context.PushOpacity(calls.Count > 200 ? 0.7 : 1))
            foreach (var c in calls)
            {
                var p = Position(c);
                if (drawn.Add(((int)p.X / 2, (int)p.Y / 2))) context.DrawEllipse(brush, null, p, 3, 3);
            }

        if (Selected is { } selected && calls.Contains(selected))
            context.DrawEllipse(Brush("HighlightBrush"), new Pen(Brush("SurfaceBrush"), 2), Position(selected), 6, 6);
        if (Pointer is { } pointer && Nearest(pointer) is { } hovered)
        {
            context.DrawEllipse(null, new Pen(Brush("InkBrush"), 1.5), Position(hovered), 6, 6);
            DrawTooltip(context, Position(hovered), DurationFormat.Format(hovered.DurationMs),
                $"at {hovered.StartMs / 1000:0.000} s, {hovered.Thread}");
        }
    }
}
