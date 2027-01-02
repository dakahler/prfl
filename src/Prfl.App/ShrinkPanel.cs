using Avalonia;
using Avalonia.Controls;

namespace Prfl.App;

/// <summary>Puts its children in a row, and makes them narrower when they don't fit, so that all tabs stay in view.</summary>
public sealed class ShrinkPanel : Panel
{
    private const double MaxChildWidth = 260;

    protected override Size MeasureOverride(Size available)
    {
        double height = 0, width = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(MaxChildWidth, available.Height));
            width += child.DesiredSize.Width;
        }
        // Only the widest give up space.
        var limit = Limit(available.Width);
        foreach (var child in Children)
        {
            if (child.DesiredSize.Width > limit) child.Measure(new Size(limit, available.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(Math.Min(width, available.Width), height);
    }

    private double Limit(double available)
    {
        var left = Children.Count;
        foreach (var width in Children.Select(c => c.DesiredSize.Width).Order())
        {
            if (width * left > available) return available / left;
            available -= width;
            left--;
        }
        return double.PositiveInfinity;
    }

    protected override Size ArrangeOverride(Size size)
    {
        var limit = Limit(size.Width);
        double x = 0;
        foreach (var child in Children)
        {
            var width = Math.Min(child.DesiredSize.Width, limit);
            child.Arrange(new Rect(x, 0, width, size.Height));
            x += width;
        }
        return size;
    }
}
