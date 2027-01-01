using Avalonia;
using Avalonia.Media;

namespace Prfl.App;

/// <summary>CPU use over the last minute of a recording in progress.</summary>
public sealed class CpuChart : ChartBase
{
    public static readonly StyledProperty<IReadOnlyList<CpuPoint>?> PointsProperty =
        AvaloniaProperty.Register<CpuChart, IReadOnlyList<CpuPoint>?>(nameof(Points));

    static CpuChart() => AffectsRender<CpuChart>(PointsProperty);

    public IReadOnlyList<CpuPoint>? Points { get => GetValue(PointsProperty); set => SetValue(PointsProperty, value); }

    public override void Render(DrawingContext context)
    {
        // Without a background, the pointer doesn't notice the empty parts.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var plot = Plot;
        if (plot.Width <= 0 || plot.Height <= 0) return;
        var points = Points ?? [];
        // At least one core, so that an idle program looks idle.
        var max = Math.Max(1, points.Select(p => p.Cpu).DefaultIfEmpty().Max()) * 1.05;
        DrawYAxis(context, max, v => $"{v:0%}", 0.25);

        var from = points.Count > 0 ? Math.Max(0, points[^1].Seconds - LiveRecording.GraphSeconds) : 0;
        double X(double seconds) => plot.Left + (seconds - from) / LiveRecording.GraphSeconds * plot.Width;
        double Y(double cpu) => plot.Bottom - cpu / max * plot.Height;
        var lastRight = double.NegativeInfinity;
        for (var t = Math.Ceiling(from / 10) * 10; t <= from + LiveRecording.GraphSeconds; t += 10)
            DrawXLabel(context, X(t), $"{(int)t / 60}:{(int)t % 60:00}", ref lastRight);
        if (points.Count == 0) return;

        var brush = Brush("SeriesBrush");
        using (context.PushClip(plot.Inflate(new Thickness(0, 2))))
        {
            var (line, area) = (new StreamGeometry(), new StreamGeometry());
            using (var l = line.Open())
            using (var a = area.Open())
            {
                l.BeginFigure(new Point(X(points[0].Seconds), Y(points[0].Cpu)), false);
                a.BeginFigure(new Point(X(points[0].Seconds), plot.Bottom), true);
                foreach (var p in points)
                {
                    l.LineTo(new Point(X(p.Seconds), Y(p.Cpu)));
                    a.LineTo(new Point(X(p.Seconds), Y(p.Cpu)));
                }
                a.LineTo(new Point(X(points[^1].Seconds), plot.Bottom));
                l.EndFigure(false);
                a.EndFigure(true);
            }
            using (context.PushOpacity(0.15)) context.DrawGeometry(brush, null, area);
            context.DrawGeometry(null, new Pen(brush, 2, lineJoin: PenLineJoin.Round), line);
        }
        if (Pointer is not { } pointer || !plot.Contains(pointer))
        {
            context.DrawEllipse(brush, new Pen(Brush("SurfaceBrush"), 2), new Point(X(points[^1].Seconds), Y(points[^1].Cpu)), 5, 5);
            return;
        }
        var near = points.MinBy(p => Math.Abs(X(p.Seconds) - pointer.X));
        if (Math.Abs(X(near.Seconds) - pointer.X) > 20) return;
        var at = new Point(X(near.Seconds), Y(near.Cpu));
        context.DrawLine(new Pen(Brush("MutedInkBrush")), new Point(at.X, plot.Top), new Point(at.X, plot.Bottom));
        context.DrawEllipse(brush, new Pen(Brush("SurfaceBrush"), 2), at, 5, 5);
        DrawTooltip(context, at, $"{near.Cpu:0%} CPU", $"at {(int)near.Seconds / 60}:{near.Seconds % 60:00.0}");
    }
}
