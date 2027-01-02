using System.ComponentModel;
using System.Diagnostics;

namespace Prfl.Core;

/// <summary>A recording in progress.</summary>
public interface IRecording
{
    /// <summary>Completes when recording has begun, or has failed to begin.</summary>
    Task Started { get; }

    /// <summary>The time left before recording starts, if the user asked for a wait and it's running. Otherwise null.</summary>
    TimeSpan? StartsIn { get; }

    /// <summary>The program being recorded, or null if it hasn't started or can't be found.</summary>
    int? ProcessId { get; }

    /// <summary>A problem that didn't stop the recording from being saved. Set by the time it has finished.</summary>
    string? Warning { get; }

    /// <summary>Waits for the recording to finish and returns the path of the saved file.</summary>
    /// <exception cref="OperationCanceledException">It was stopped before it started.</exception>
    Task<string> WaitAsync();

    /// <summary>Stops recording and saves what there is. Calling it again can help if the program doesn't quit.</summary>
    void Stop();
}

public static class Recorder
{
    /// <summary>This computer can't take samples, so recordings will be nearly empty.</summary>
    public static bool CannotSample { get; } = WprRecording.CannotSample();

    /// <param name="status">Receives a description of each step that takes a while.</param>
    public static IRecording Start(string samplyPath, RecordingOptions options, string outputPath, IProgress<string>? status = null) =>
        OperatingSystem.IsWindows()
            ? new WprRecording(samplyPath, options, outputPath, status, WprRecording.StartElevatedHelper)
            : options.Delay > TimeSpan.Zero ? new DelayedRecording(samplyPath, options, outputPath, status)
            : SamplyRunner.Start(samplyPath, options, outputPath, status);

    private const int NeedsAdministrator = 740;

    /// <summary>Finds the program to attach to, or starts the one to record.</summary>
    internal static Process FindOrLaunch(RecordingOptions options)
    {
        if (options.AttachPid is { } pid)
        {
            try { return Process.GetProcessById(pid); }
            catch (ArgumentException) { throw new InvalidOperationException("The program is no longer running."); }
        }
        var info = new ProcessStartInfo(options.Program ?? throw new ArgumentException("No program to record."), SamplyRunner.SplitArguments(options.Arguments))
        {
            WorkingDirectory = options.WorkingDirectory ?? "",
        };
        try { return Process.Start(info)!; }
        catch (Win32Exception e) when (OperatingSystem.IsWindows() && e.NativeErrorCode == NeedsAdministrator)
        {
            throw new InvalidOperationException("This program needs administrator rights. Start it yourself, then attach to it.");
        }
    }

    internal static async Task WaitForExitAsync(Process process, CancellationToken cancel = default)
    {
        try { await process.WaitForExitAsync(cancel); }
        // Windows doesn't let us watch programs with more rights. Those are recorded until Stop is pressed.
        catch (Win32Exception) { await Task.Delay(Timeout.Infinite, cancel); }
    }
}
