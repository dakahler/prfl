namespace Prfl.Core;

/// <summary>A recording in progress.</summary>
public interface IRecording
{
    /// <summary>Completes when recording has begun, or has failed to begin.</summary>
    Task Started { get; }

    /// <summary>The program being recorded, or null if it hasn't started or can't be found.</summary>
    int? ProcessId { get; }

    /// <summary>A problem that didn't stop the recording from being saved. Set by the time it has finished.</summary>
    string? Warning { get; }

    /// <summary>Waits for the recording to finish and returns the path of the saved file.</summary>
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
            : SamplyRunner.Start(samplyPath, options, outputPath, status);
}
