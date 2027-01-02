using System.Diagnostics;

namespace Prfl.Core;

/// <summary>
/// Waits before recording on macOS and Linux. The program runs in the meantime, and then samply attaches to it, because
/// samply records a program that it starts itself from the beginning.
/// </summary>
internal sealed class DelayedRecording : IRecording
{
    private readonly RecordingOptions _options;
    private readonly Process _target;
    private readonly Countdown _countdown;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task<string> _work;
    private volatile SamplyRunner? _runner;

    public DelayedRecording(string samply, RecordingOptions options, string outputPath, IProgress<string>? status)
    {
        _options = options;
        _target = Recorder.FindOrLaunch(options);
        ProcessId = _target.Id;
        _countdown = new Countdown(options.Delay);
        _work = Task.Run(() => RunAsync(samply, outputPath, status));
    }

    public Task Started => _started.Task;
    public TimeSpan? StartsIn => _started.Task.IsCompleted ? null : _countdown.Remaining;
    public int? ProcessId { get; }
    public string? Warning => _runner?.Warning;
    public Task<string> WaitAsync() => _work;

    public void Stop()
    {
        _stop.TrySetResult();
        _runner?.Stop();
    }

    private async Task<string> RunAsync(string samply, string outputPath, IProgress<string>? status)
    {
        try
        {
            await _countdown.WaitAsync(_target, _stop.Task);
            _runner = SamplyRunner.Start(samply, _options with { Program = null, AttachPid = _target.Id }, outputPath, status);
            // It may have been stopped while samply was starting.
            if (_stop.Task.IsCompleted) _runner.Stop();
            await _runner.Started;
            _started.TrySetResult();
            return await _runner.WaitAsync();
        }
        finally
        {
            _started.TrySetResult();
            // The same as without a delay: stopping also asks a program that prfl started to quit.
            if (_stop.Task.IsCompleted && _options.AttachPid is null && !_target.HasExited) SamplyRunner.Interrupt(_target.Id);
            _target.Dispose();
        }
    }
}

/// <summary>The time until a recording starts.</summary>
internal sealed class Countdown(TimeSpan length)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public TimeSpan Remaining => length > _clock.Elapsed ? length - _clock.Elapsed : TimeSpan.Zero;

    /// <exception cref="OperationCanceledException">It was stopped first.</exception>
    public async Task WaitAsync(Process target, Task stop)
    {
        using var done = new CancellationTokenSource();
        var exit = Recorder.WaitForExitAsync(target, done.Token);
        var first = await Task.WhenAny(stop, exit, Task.Delay(Remaining, done.Token));
        await done.CancelAsync();
        if (stop.IsCompleted) throw new OperationCanceledException();
        if (first == exit) throw new InvalidOperationException("The program ended before recording started. Choose a shorter wait.");
    }
}
