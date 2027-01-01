using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Prfl.Core;

namespace Prfl.App;

/// <summary>Shared plot area, axes, text and tooltip drawing.</summary>
public abstract class ChartBase : Control
{
    /// <summary>Shown where dragging selects a range. Made when needed, because it can't be before the app has started.</summary>
    protected static Cursor RangeCursor => field ??= new(StandardCursorType.SizeWestEast);

    protected static readonly Thickness PlotMargin = new(64, 12, 16, 26);
    protected Point? Pointer { get; private set; }

    protected ChartBase()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    protected Rect Plot => new Rect(Bounds.Size).Deflate(PlotMargin);

    protected IBrush Brush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Pointer = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Pointer = null;
        InvalidateVisual();
    }

    protected FormattedText Text(string text, string brush = "MutedInkBrush", double size = 11) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, size, Brush(brush));

    protected void DrawYAxis(DrawingContext context, double max, Func<double, string> format, double minStep = 0)
    {
        var plot = Plot;
        var step = Histogram.NiceStep(Math.Max(max / 4, Math.Max(minStep, 1e-9)));
        var line = new Pen(Brush("LineBrush"));
        for (var v = 0.0; v <= max * 1.0001; v += step)
        {
            var y = Math.Round(plot.Bottom - v / max * plot.Height) + 0.5;
            context.DrawLine(line, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Text(format(v));
            context.DrawText(label, new Point(plot.Left - label.Width - 8, y - label.Height / 2));
        }
    }

    protected void DrawXLabel(DrawingContext context, double x, string text, ref double lastRight)
    {
        var label = Text(text);
        var left = Math.Clamp(x - label.Width / 2, 0, Math.Max(0, Bounds.Width - label.Width));
        if (left < lastRight + 10) return;
        context.DrawText(label, new Point(left, Plot.Bottom + 6));
        lastRight = left + label.Width;
    }

    protected void DrawTooltip(DrawingContext context, Point at, string title, string detail)
    {
        var a = Text(title, "InkBrush", 12);
        var b = Text(detail);
        var size = new Size(Math.Max(a.Width, b.Width) + 20, a.Height + b.Height + 14);
        var x = at.X + 14 + size.Width > Bounds.Width ? at.X - 14 - size.Width : at.X + 14;
        var y = Math.Clamp(at.Y - size.Height / 2, 0, Math.Max(0, Bounds.Height - size.Height));
        var box = new Rect(new Point(Math.Max(0, x), y), size);
        context.DrawRectangle(Brush("SurfaceBrush"), new Pen(Brush("MutedInkBrush"), 0.5), box, 4, 4);
        context.DrawText(a, box.Position + new Vector(10, 6));
        context.DrawText(b, box.Position + new Vector(10, 8 + a.Height));
    }
}
