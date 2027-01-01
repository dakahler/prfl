using System.Diagnostics;
using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Prfl.App;

/// <param name="Seconds">Time since the recording began.</param>
/// <param name="Cpu">CPU use, where 1 is one core fully busy.</param>
public readonly record struct CpuPoint(double Seconds, double Cpu);

/// <summary>What's shown while a recording is in progress.</summary>
public sealed partial class LiveRecording(string name) : ObservableObject
{
    /// <summary>How much of the recording the graph shows.</summary>
    public const double GraphSeconds = 60;
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    private double _cpuSeconds, _cpuFrom = double.NaN;

    public string Name => name;
    public int RowSpan => FillsWindow ? 2 : 1;
    public double Height => FillsWindow ? double.NaN : 260;

    /// <summary>There's no other recording to look at in the meantime.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RowSpan), nameof(Height))] private bool _fillsWindow;
    [ObservableProperty] private string _status = "Recording…";
    [ObservableProperty] private string _clock = "0:00";
    [ObservableProperty] private string _cpu = "–";
    [ObservableProperty] private string _averageCpu = "–";
    [ObservableProperty] private string _memory = "–";
    [ObservableProperty] private string _threads = "–";
    [ObservableProperty] private string? _note;
    [ObservableProperty] private IReadOnlyList<CpuPoint> _points = [];
    /// <summary>Nothing more is being recorded, and the result is being saved or loaded.</summary>
    [ObservableProperty] private bool _hasEnded;

    /// <summary>Updates the numbers until the program ends or <see cref="HasEnded"/> is set. Returns whether the program ended.</summary>
    public async Task<bool> WatchAsync(IRecording recording, bool withChildren, CancellationToken cancel)
    {
        using var timer = new PeriodicTimer(Interval);
        ProcessActivity? activity = null;
        var clock = new Stopwatch();
        var last = 0.0;
        try
        {
            while (await timer.WaitForNextTickAsync(cancel) && !HasEnded)
            {
                if (activity is null)
                {
                    if (recording.ProcessId is not { } id) continue;
                    activity = new ProcessActivity(id, withChildren);
                    clock.Start();
                }
                var (reading, now) = await Task.Run(() => (activity.Read(), clock.Elapsed.TotalSeconds), cancel);
                if (HasEnded) return false;
                if (activity.HasExited) return true;
                Add(now, now - last, reading);
                last = now;
            }
        }
        catch (OperationCanceledException) { }
        finally { activity?.Dispose(); }
        return false;
    }

    /// <param name="seconds">Time since the recording began.</param>
    /// <param name="interval">Time since the previous reading.</param>
    public void Add(double seconds, double interval, ActivityReading? reading)
    {
        var time = TimeSpan.FromSeconds(seconds);
        Clock = time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time:mm\\:ss}" : $"{time:m\\:ss}";
        if (reading is not { } r)
        {
            Note = "The system doesn't let prfl see how busy this program is. It's still being recorded.";
            (Cpu, Memory, Threads) = ("–", "–", "–");
            return;
        }
        Note = null;
        Memory = r.MemoryBytes >= 1_000_000_000 ? $"{r.MemoryBytes / 1e9:0.00} GB" : $"{r.MemoryBytes / 1e6:0.0} MB";
        Threads = r.Threads.ToString("N0");
        // The first reading is only the start of the first interval.
        if (double.IsNaN(_cpuFrom)) { _cpuFrom = seconds; return; }
        if (interval <= 0) return;
        _cpuSeconds += r.Cpu.TotalSeconds;
        var cpu = r.Cpu.TotalSeconds / interval;
        Cpu = $"{cpu:0%}";
        AverageCpu = $"{_cpuSeconds / (seconds - _cpuFrom):0%}";
        Points = [.. Points.Where(p => p.Seconds >= seconds - GraphSeconds - 1), new CpuPoint(seconds, cpu)];
    }
}
