using System.Runtime.InteropServices;

namespace Prfl.Core;

public sealed record DurationStats(
    int Count, double Total, double Min, double Max, double Mean, double Median, double P90, double P99, double StdDev)
{
    public static DurationStats? From(IEnumerable<double> durations)
    {
        var sorted = durations.ToArray();
        if (sorted.Length == 0) return null;
        Array.Sort(sorted);
        var total = sorted.Sum();
        var mean = total / sorted.Length;
        var variance = sorted.Sum(d => (d - mean) * (d - mean)) / sorted.Length;
        return new DurationStats(sorted.Length, total, sorted[0], sorted[^1], mean,
            Percentile(sorted, 0.5), Percentile(sorted, 0.9), Percentile(sorted, 0.99), Math.Sqrt(variance));
    }

    private static double Percentile(double[] sorted, double p)
    {
        var position = p * (sorted.Length - 1);
        var low = (int)position;
        var high = Math.Min(low + 1, sorted.Length - 1);
        return sorted[low] + (sorted[high] - sorted[low]) * (position - low);
    }
}

/// <summary>
/// Bin edges and counts for the visible range of durations. There is one more edge than there are bins. The
/// outer bins can extend past the visible range.
/// </summary>
/// <param name="From">Start of the visible range.</param>
/// <param name="FullFrom">Start of the range that shows every value.</param>
public sealed record Histogram(
    double[] Edges, int[] Counts, bool IsLog, double From, double To, double FullFrom, double FullTo)
{
    private const double LogBinWidth = 0.05;
    // If all calls took about the same time, show empty space around them. A single bar would fill the whole chart.
    private const int MinFullBins = 16;

    public bool IsZoomed => From > FullFrom || To < FullTo;

    /// <summary>Zooming in stops here, because it would only show part of a bar. In powers of ten on a log scale.</summary>
    public double MinSpan { get; init; }

    /// <summary>The most values in any bin of this width, in view or not. Keeps the scale still while moving around.</summary>
    public int TallestBin { get; init; }

    /// <summary>
    /// How many values of the baseline are in each bin, if two sets are compared. Heights are then shares in percent,
    /// because one set can have many more values than the other.
    /// </summary>
    public int[]? BaselineCounts { get; init; }
    public int Total { get; init; }
    public int BaselineTotal { get; init; }

    /// <summary>The height of a bar: a number of values, or a share in percent when comparing.</summary>
    public double HeightOf(int bin) => BaselineCounts is null ? Counts[bin] : Share(Counts[bin], Total);
    public double BaselineHeightOf(int bin) => BaselineCounts is null ? 0 : Share(BaselineCounts[bin], BaselineTotal);
    /// <summary>The highest bar for any bin of this width, in view or not.</summary>
    public double TallestHeight { get; init; }
    public double TallestInView => Enumerable.Range(0, Counts.Length).Max(i => Math.Max(HeightOf(i), BaselineHeightOf(i)));

    private static double Share(int count, int total) => total == 0 ? 0 : 100.0 * count / total;

    /// <summary>The narrowest bin. The first bin of a linear scale is left out, since it can be cut off at zero.</summary>
    public double BinWidth => IsLog ? Edges[1] - Edges[0] : Edges[^1] - Edges[^2];

    /// <summary>
    /// Builds evenly spaced bins (evenly spaced in log space if <paramref name="log"/> is set). Zooming in with
    /// <paramref name="view"/> keeps the same bins for as long as possible, so that the shape doesn't change. When
    /// they do get narrower, each one splits into two halves.
    /// <para>
    /// Durations are close to multiples of <paramref name="resolution"/>, the time between samples. So that bins don't
    /// show patterns that come from sampling, their widths are multiples of it, and their edges are halfway between.
    /// They're never narrower than it.
    /// </para>
    /// </summary>
    /// <param name="baseline">Another set to compare with, or null. The bins cover both.</param>
    public static Histogram? Build(IReadOnlyCollection<double> values, int maxBins, bool log, double resolution,
        (double From, double To)? view = null, IReadOnlyCollection<double>? baseline = null)
    {
        if (values.Count == 0) return null;
        double min = values.Min(), max = values.Max();
        if (baseline is { Count: > 0 }) (min, max) = (Math.Min(min, baseline.Min()), Math.Max(max, baseline.Max()));
        // A log scale can't show zero, so anything shorter than half a sample goes in the first bin.
        var floor = resolution / 2;
        if (log) (min, max) = (Math.Max(min, floor), Math.Max(max, floor));
        double Scale(double v) => log ? Math.Log10(Math.Max(v, floor)) : v;
        double Unscale(double v) => log ? Math.Pow(10, v) : Math.Max(0, v);

        var (finest, offset) = log ? (LogBinWidth, 0) : (resolution, floor);
        var fullWidth = finest * PowerOfTwo(Math.Ceiling(Math.Log2(Math.Max(1, (Scale(max) - Scale(min)) / maxBins / finest))));
        var full = FullEdges();

        double from = Math.Max(view?.From ?? full[0], full[0]), to = Math.Min(view?.To ?? full[^1], full[^1]);
        var edges = full;
        var width = fullWidth;
        if (from >= to) (from, to) = (full[0], full[^1]);
        else if (from > full[0] || to < full[^1])
        {
            var span = Scale(to) - Scale(from);
            width = Math.Max(finest, fullWidth * PowerOfTwo(Math.Ceiling(Math.Log2(span / (Scale(full[^1]) - Scale(full[0]))))));
            edges = Edges(Scale(from), Scale(to), width);
        }

        var histogram = new Histogram(edges, new int[edges.Length - 1], log, from, to, full[0], full[^1])
        {
            MinSpan = 1.5 * finest,
            TallestBin = Tallest(values, width), Total = values.Count,
            BaselineCounts = baseline is null ? null : new int[edges.Length - 1], BaselineTotal = baseline?.Count ?? 0,
        };
        histogram = histogram with
        {
            TallestHeight = baseline is null ? histogram.TallestBin
                : Math.Max(Share(histogram.TallestBin, values.Count), baseline.Count == 0 ? 0 : Share(Tallest(baseline, width), baseline.Count)),
        };
        foreach (var v in baseline ?? [])
            if (histogram.BinOf(v) is { } bin) histogram.BaselineCounts![bin]++;
        foreach (var v in values)
            if (histogram.BinOf(v) is { } bin) histogram.Counts[bin]++;
        return histogram;

        double[] FullEdges()
        {
            long first = Index(Scale(min), fullWidth), missing = MinFullBins - (Index(Scale(max), fullWidth) - first + 1);
            if (missing <= 0) return Edges(Scale(min), Scale(max), fullWidth);
            // There's nothing below zero, or below the floor of a log scale.
            first = Math.Max(Math.Min(first, Index(Scale(0), fullWidth)), first - missing / 2);
            return EdgesFrom(first, MinFullBins, fullWidth);
        }

        int Tallest(IReadOnlyCollection<double> values, double width)
        {
            var counts = new Dictionary<long, int>();
            foreach (var v in values)
                CollectionsMarshal.GetValueRefOrAddDefault(counts, Index(Scale(v), width), out _)++;
            return counts.Values.Max();
        }

        static double PowerOfTwo(double exponent) => Math.Pow(2, exponent);

        double[] Edges(double low, double high, double width)
        {
            var first = Index(low, width);
            return EdgesFrom(first, (int)(Math.Max(first, Index(high, width)) - first) + 1, width);
        }

        long Index(double scaled, double width) => (long)Math.Floor((scaled - offset) / width);

        double[] EdgesFrom(long first, int bins, double width) =>
            [.. Enumerable.Range(0, bins + 1).Select(i => Unscale(offset + (first + i) * width))];
    }

    /// <summary>The bin that holds a value, or null if it's outside the visible bins.</summary>
    public int? BinOf(double value)
    {
        // Rounding, and the floor of a log scale, can put values just outside the full range.
        if (value < Edges[0]) return Edges[0] <= FullFrom ? 0 : null;
        if (value >= Edges[^1]) return Edges[^1] >= FullTo ? Counts.Length - 1 : null;
        var i = Array.BinarySearch(Edges, value);
        return i >= 0 ? i : ~i - 1;
    }

    /// <summary>Position of a value in the visible range, from 0 to 1. Values outside it give positions outside 0 to 1.</summary>
    public double PositionOf(double value) => IsLog
        ? Math.Log(Math.Max(value, FullFrom) / From) / Math.Log(To / From)
        : (value - From) / (To - From);

    /// <summary>The inverse of <see cref="PositionOf"/>.</summary>
    public double ValueAt(double position) => IsLog ? From * Math.Pow(To / From, position) : From + position * (To - From);

    public bool IsInView(double value) => !IsZoomed || PositionOf(value) is >= 0 and <= 1;

    /// <summary>
    /// A range with a value in the middle, or as near as the ends allow, and enough around it to compare it with:
    /// at least a quarter of the full range and ten of the values. It's never narrower than the visible range.
    /// Returns null if that shows everything.
    /// </summary>
    public (double From, double To)? ViewAround(double value, IReadOnlyCollection<double> values)
    {
        const double minShare = 0.25, growth = 1.2;
        var needed = Math.Min(10, values.Count);
        var width = Math.Max(1, (PositionOf(FullTo) - PositionOf(FullFrom)) * minShare);
        while (true)
        {
            if (Zoom(1 / width, 0.5, PositionOf(value) - 0.5) is not { } view) return null;
            if (values.Count(v => v >= view.From && v <= view.To) >= needed) return view;
            width *= growth;
        }
    }

    /// <summary>
    /// The visible range after zooming around a position and moving sideways by a fraction of the width, or
    /// null if that shows everything. A factor above 1 zooms in.
    /// </summary>
    public (double From, double To)? Zoom(double factor, double around, double shift = 0)
    {
        var width = 1 / factor;
        var start = around - around * width + shift;
        double low = PositionOf(FullFrom), high = PositionOf(FullTo);
        if (width >= (high - low) * 0.999) return null;
        start = Math.Clamp(start, low, high - width);
        // Use the exact ends, since rounding could leave the shortest or longest call just outside.
        var from = start <= low ? FullFrom : ValueAt(start);
        var to = start >= high - width ? FullTo : ValueAt(start + width);
        if ((IsLog ? Math.Log10(to / from) : to - from) < MinSpan && factor > 1) return IsZoomed ? (From, To) : null;
        return (from, to);
    }

    /// <summary>Rounds up to 1, 2 or 5 times a power of ten.</summary>
    public static double NiceStep(double raw)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var fraction = raw / magnitude;
        return magnitude * (fraction <= 1.0001 ? 1 : fraction <= 2.0001 ? 2 : fraction <= 5.0001 ? 5 : 10);
    }
}

public static class DurationFormat
{
    /// <summary>Formats with enough decimals to tell apart values that differ by <paramref name="step"/>.</summary>
    public static string Format(double ms, double step)
    {
        var (unit, scale) = Math.Abs(ms) >= 1000 ? ("s", 0.001) : Math.Abs(ms) >= 1 ? ("ms", 1.0) : ("µs", 1000.0);
        var decimals = Math.Clamp((int)Math.Ceiling(-Math.Log10(step * scale) - 1e-9), 0, 6);
        return ms == 0 ? "0" : $"{(ms * scale).ToString($"F{decimals}")} {unit}";
    }

    /// <summary>A time since the start of the recording, with enough decimals for a given step.</summary>
    public static string TimeInRecording(double ms, double stepMs) =>
        $"{(ms / 1000).ToString($"F{Math.Clamp((int)Math.Ceiling(-Math.Log10(stepMs / 1000) - 1e-9), 0, 7)}")} s";

    public static string Format(double ms) => ms switch
    {
        0 => "0",
        >= 10_000 => $"{ms / 1000:0.0} s",
        >= 1000 => $"{ms / 1000:0.00} s",
        >= 100 => $"{ms:0} ms",
        >= 10 => $"{ms:0.0} ms",
        >= 1 => $"{ms:0.00} ms",
        >= 0.01 => $"{ms * 1000:0} µs",
        _ => $"{ms * 1000:0.0} µs",
    };
}
