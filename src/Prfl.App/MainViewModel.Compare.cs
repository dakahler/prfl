using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

/// <summary>How a function's calls differ from those in the recording it's compared with.</summary>
/// <param name="Baseline">Durations of the calls there. Empty if the function has none.</param>
public sealed record FunctionChange(double[] Baseline, double AverageMs, double DifferenceMs)
{
    public bool IsNew => Baseline.Length == 0;
    /// <summary>The change of the average, as a part of what it was. New functions come after all others.</summary>
    public double Relative(double averageMs) => IsNew ? double.PositiveInfinity : AverageMs > 0 ? averageMs / AverageMs - 1 : 0;
}

/// <summary>One of the numbers above the histogram.</summary>
/// <param name="Before">The same number for the recording it's compared with, and how much it changed. Null if there's none.</param>
public sealed record StatItem(string Label, string Value, string? Before, string? Tip);

public sealed partial class MainViewModel
{
    private ProfileComparison? _comparison;
    private double[]? _baselineDurations;
    private DurationStats? _baselineStats;

    /// <summary>The recording that the open one is compared with, or null.</summary>
    public string? BaselinePath { get; private set; }
    public bool IsComparing => _comparison is not null;
    public string? BaselineName => BaselinePath is { } path ? Path.GetFileNameWithoutExtension(path) : null;
    public string CompareText => BaselineName is { } name ? $"vs. {name}" : "Compare with";
    public string CompareTip => IsComparing ? $"The open recording is compared with {BaselinePath}." : "See what changed since another recording of this program.";
    public string HistogramTitle => IsComparing ? "Share of calls by duration" : "Number of calls by duration";
    public string OwnName => Path.GetFileNameWithoutExtension(_path);
    /// <summary>Says so if the selected function can't be compared.</summary>
    public string? CompareNote => _baselineDurations is not { Length: 0 } || SelectedFunction is not { } f ? null
        : $"{BaselineName} has no calls of this function" + (SelectedThread?.ThreadId is null ? "." : " in a thread with this name.");

    /// <summary>Compares the open recording with another, which becomes the baseline.</summary>
    public async Task CompareAsync(string path)
    {
        if (_tab is not { } tab || IsBusy) return;
        var profile = tab.Profile;
        path = ProfileLoader.ProfileFor(path);
        var loaded = FindTab(path)?.Profile;
        Error = null;
        IsBusy = true;
        var oldStatus = Status;
        Status = $"Loading {Path.GetFileName(path)}…";
        try
        {
            var comparison = await Task.Run(async () => new ProfileComparison(profile, loaded ?? await ProfileLoader.LoadAsync(path, false), path));
            tab.Comparison = comparison;
            if (_profile != profile) return; // Its tab will show it.
            SetBaseline(comparison);
            RebuildFunctions();
            ShowSummary();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Error = $"Couldn't open {Path.GetFileName(path)}. {(e is FileNotFoundException or DirectoryNotFoundException ? "It was moved or deleted." : e.Message)}";
        }
        finally
        {
            IsBusy = false;
            if (_profile == profile) Status = oldStatus;
        }
    }

    [RelayCommand]
    private void StopComparing()
    {
        if (_tab is not null) _tab.Comparison = null;
        SetBaseline(null);
        RebuildFunctions();
        ShowSummary();
    }

    /// <summary>Shows the baseline in this tab, and compares it with the recording that was there. If it has a tab already, goes there.</summary>
    public async Task SwapAsync()
    {
        if (BaselinePath is not { } baseline || IsBusy) return;
        var old = _path;
        var function = SelectedFunction?.Function;
        if (!await OpenAsync(baseline, into: _tab)) return;
        await CompareAsync(old);
        // Keep looking at the same function.
        if (function is not null && _allFunctions.FirstOrDefault(f => f.Name == function.Name && f.Module == function.Module) is { } same) SelectedFunction = same;
    }

    private void SetBaseline(ProfileComparison? comparison)
    {
        _comparison = comparison;
        BaselinePath = comparison?.BaselinePath;
        // Bars are as high as their share of calls while comparing, so this was chosen for another chart.
        HeightShare = 1;
        foreach (var name in (string[])[nameof(IsComparing), nameof(BaselineName), nameof(BaselinePath), nameof(CompareText), nameof(CompareTip), nameof(HistogramTitle), nameof(OwnName)])
            OnPropertyChanged(name);
    }

    /// <summary>The baseline's calls of each function, with the same filters. Its times are its own, so a time range doesn't apply to it.</summary>
    private Func<FunctionInfo, double[]>? BaselineCalls() => BaselineCalls(SelectedThread?.ThreadId, IncludeRecursive);

    private Func<FunctionInfo, double[]>? BaselineCalls(int? thread, bool recursive)
    {
        if (_comparison is not { } comparison) return null;
        var threads = thread is { } id ? comparison.FindThreads(id) : null;
        return f => comparison.FindFunction(f.Id) is not { } match ? []
            : [.. comparison.Baseline.CallsByFunction[match].Where(c => (threads is null || threads.Contains(c.ThreadId)) && (recursive || !c.IsRecursive)).Select(c => c.DurationMs)];
    }

    public IReadOnlyList<StatItem> StatItems
    {
        get
        {
            StatItem Of(string label, string value, Func<DurationStats, double> pick, bool showsChange = true) =>
                new(label, value, Before(pick, showsChange, DurationFormat.Format), null);
            string? Before(Func<DurationStats, double> pick, bool showsChange, Func<double, string> format)
            {
                if (!IsComparing) return null;
                if (_baselineStats is not { } before) return "was –";
                var old = pick(before);
                return $"was {format(old)}" + (showsChange && old > 0 && Stats is { } now ? $" ({ShowChange(pick(now) / old - 1)})" : "");
            }
            return [
                new("Calls seen", StatCount, Before(s => s.Count, false, v => v.ToString("N0")), null),
                Of("Median", StatMedian, s => s.Median), Of("Average", StatMean, s => s.Mean),
                Of("90th percentile", StatP90, s => s.P90), Of("99th percentile", StatP99, s => s.P99),
                Of("Min", StatMin, s => s.Min), Of("Max", StatMax, s => s.Max), Of("Std. deviation", StatStdDev, s => s.StdDev),
                // The recordings can have different lengths, so a percentage would mislead.
                Of("Total", StatTotal, s => s.Total, showsChange: false) with { Tip = TimelineRange is null ? null : "Only counts time in the selected range. The other numbers use the full duration of each call." },
            ];
        }
    }

    public static string ShowChange(double relative) => double.IsPositiveInfinity(relative) ? "new"
        : Math.Abs(relative) < 0.0005 ? "0%" : relative >= 10 ? $"{relative + 1:N0}×" : $"{(relative > 0 ? "+" : "−")}{100 * Math.Abs(relative):0.0}%";
}
