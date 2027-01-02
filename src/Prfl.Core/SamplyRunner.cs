using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Prfl.Core;

public sealed record RecordingOptions
{
    public string? Program { get; init; }
    public string Arguments { get; init; } = "";
    public string? WorkingDirectory { get; init; }
    public int? AttachPid { get; init; }
    public string? AttachName { get; init; }
    public int RateHz { get; init; } = 8000;
    /// <summary>How long the program runs before recording starts.</summary>
    public TimeSpan Delay { get; init; }
    /// <summary>
    /// How long to record, or null for no limit. Whoever starts the recording has to stop it after this time. samply
    /// only notices that once per second when it's attached, so it also gets the limit.
    /// </summary>
    public TimeSpan? Duration { get; init; }
    /// <summary>Downloads symbols for Windows system libraries from Microsoft. Only used on Windows.</summary>
    public bool UseMicrosoftSymbolServer { get; init; }
}

/// <summary>Finds the samply command-line profiler, and records with it on macOS and Linux.</summary>
public sealed partial class SamplyRunner : IRecording
{
    private readonly Process _process;
    private readonly RecordingOptions _options;
    private readonly string _outputPath;
    private readonly IProgress<string>? _status;
    private readonly StringBuilder _log = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stops;
    private string? _programPath;

    private SamplyRunner(Process process, RecordingOptions options, string outputPath, IProgress<string>? status) =>
        (_process, _options, _outputPath, _status) = (process, options, outputPath, status);

    /// <summary>Where a published app keeps its own copy of samply.</summary>
    private static string BundledFolder => Path.Combine(AppContext.BaseDirectory, "samply");

    /// <summary>The app's own copy of samply will be used. On macOS, that copy is already signed for attaching.</summary>
    public static bool IsBundled => Find() is { } path && Path.GetDirectoryName(path) == BundledFolder;

    public static string? Find()
    {
        var name = OperatingSystem.IsWindows() ? "samply.exe" : "samply";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Prepend(AppContext.BaseDirectory)
            .Prepend(BundledFolder)
            .Append(Path.Combine(home, ".cargo", "bin"))
            .Append(Path.Combine(home, ".local", "bin"))
            .Append("/opt/homebrew/bin").Append("/usr/local/bin");
        return Environment.GetEnvironmentVariable("SAMPLY_PATH") is { Length: > 0 } configured && File.Exists(configured)
            ? configured
            : folders.Select(f => Path.Combine(f, name)).FirstOrDefault(File.Exists);
    }

    public static List<string> BuildArguments(RecordingOptions options, string outputPath)
    {
        List<string> args =
        [
            "record", "--save-only", "--rate", options.RateHz.ToString(), "--output", outputPath,
        ];
        if (options.AttachPid is { } pid)
        {
            args.AddRange(["--pid", pid.ToString()]);
            // samply takes no more samples then, but still waits to be stopped. When it starts the program itself, its
            // time begins before the program does, so the recording would be too short.
            if (options.Duration is { } duration) args.AddRange(["--duration", duration.TotalSeconds.ToString(CultureInfo.InvariantCulture)]);
        }
        else
            args.AddRange(["--", options.Program ?? throw new ArgumentException("No program to record."),
                .. SplitArguments(options.Arguments)]);
        return args;
    }

    public static SamplyRunner Start(string samplyPath, RecordingOptions options, string outputPath, IProgress<string>? status = null)
    {
        var info = new ProcessStartInfo(samplyPath, BuildArguments(options, outputPath))
        {
            RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = options.WorkingDirectory ?? "",
        };
        var runner = new SamplyRunner(new Process { StartInfo = info }, options, outputPath, status);
        runner.ReadProgramPath();
        runner._process.ErrorDataReceived += runner.OnOutput;
        runner._process.OutputDataReceived += runner.OnOutput;
        runner._process.Start();
        runner._process.BeginErrorReadLine();
        runner._process.BeginOutputReadLine();
        _ = runner.WatchStartAsync();
        return runner;
    }

    /// <summary>Has samply turn another tool's file into a profile. Whether that worked shows in whether the profile exists.</summary>
    /// <returns>What samply printed.</returns>
    internal static async Task<string> ConvertAsync(string samply, string[] arguments, CancellationToken cancel = default)
    {
        var info = new ProcessStartInfo(samply, arguments) { RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        using var process = Process.Start(info)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancel);
            var log = await process.StandardError.ReadToEndAsync(cancel) + await output;
            await process.WaitForExitAsync(cancel);
            return (process.ExitCode == 0 ? log : $"{log}\n(exit code {process.ExitCode})").Trim();
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    public Task Started => _started.Task;
    public TimeSpan? StartsIn => null;
    // samply starts the program itself, and doesn't say which process it is.
    public int? ProcessId => _options.AttachPid ?? (ProcessActivity.Children(_process.Id) is [var child, ..] ? child : null);
    public string? Warning { get; private set; }

    /// <summary>Waits for samply to finish and returns the path of the saved profile.</summary>
    public async Task<string> WaitAsync()
    {
        await _process.WaitForExitAsync();
        // samply passes on the recorded program's exit code, so the saved file is what shows success.
        if (File.Exists(_outputPath))
        {
            _status?.Report("Finding function names…");
            if (_programPath is not null) ProfileLoader.CompletePaths(_outputPath, _programPath);
            // samply can also save names itself, but it mixes up inlined functions: it keeps one list for each function,
            // although the list depends on the address.
            Warning = await ProfileLoader.TryAddNamesAsync(_process.StartInfo.FileName, _outputPath);
            return _outputPath;
        }
        string log;
        lock (_log) log = _log.ToString().Trim();
        // Interrupted before it has started recording, samply either exits with 130 or gives unrelated advice about system commands.
        if (_process.ExitCode == 130 || _stops > 0 && log.Contains("Could not obtain the root task"))
            throw new InvalidOperationException("It was stopped before samply had started recording."
                + (OperatingSystem.IsMacOS() ? " If macOS asks for permission to control another process, allow it and try again." : ""));
        // 128 + SIGKILL. samply as signed by "samply setup" lacks an entitlement that the published app's copy has.
        if (OperatingSystem.IsMacOS() && _process.ExitCode == 137)
            throw new InvalidOperationException("macOS stopped samply. This happens if the recorded program changes its own code while it runs, as some plugins and copy protection do, "
                + "and samply isn't signed to allow that. The README explains how to sign it, under “Set up”.");
        throw new InvalidOperationException(log.Length > 0
            ? $"samply didn't save a profile.\n{log}"
            : $"samply didn't save a profile (exit code {_process.ExitCode}).");
    }

    /// <summary>
    /// Stops recording and lets samply save what it has. If samply started the program, this asks the program to quit.
    /// Calling it again insists, and a third time ends the program without asking.
    /// </summary>
    public void Stop()
    {
        if (_process.HasExited) return;
        _stops++;
        ReadProgramPath();
        // samply ignores Ctrl+C while a program it launched is running, so interrupt that program instead.
        if (_options.AttachPid is null)
            Process.Start(new ProcessStartInfo("pkill") { ArgumentList = { _stops switch { 1 => "-INT", 2 => "-TERM", _ => "-KILL" }, "-P", _process.Id.ToString() } })?.Dispose();
        else
            Interrupt(_process.Id);
    }

    /// <summary>Asks a program to quit, like Ctrl+C.</summary>
    internal static void Interrupt(int pid) => _ = Kill(pid, 2);

    // When attaching, samply says that it has begun. Before that, macOS may be asking the user for permission.
    private async Task WatchStartAsync()
    {
        var exit = _process.WaitForExitAsync();
        while (!exit.IsCompleted && !_started.Task.IsCompleted)
        {
            if (_options.AttachPid is null && ProcessId is not null) break;
            await Task.WhenAny(exit, _started.Task, Task.Delay(20));
        }
        _started.TrySetResult();
    }

    /// <summary>
    /// Finds the full path of the program that samply attaches to, while it's running. The path can change, because a
    /// script that starts a program can turn into it.
    /// </summary>
    private void ReadProgramPath()
    {
        if (_options.AttachPid is { } pid && RunningProcess.PathOf(pid) is { } path) _programPath = path;
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;
        ReadProgramPath(); // samply says when it has attached.
        if (_options.AttachPid is not null && e.Data.StartsWith("Profiling ", StringComparison.Ordinal)) _started.TrySetResult();
        lock (_log)
        {
            _log.AppendLine(e.Data);
            if (_log.Length > 8000) _log.Remove(0, _log.Length - 4000);
        }
    }

    /// <summary>Splits on spaces. Double quotes group words, and \" is a literal quote.</summary>
    public static List<string> SplitArguments(string text)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool quoted = false, started = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '"') { current.Append('"'); i++; started = true; }
            else if (c == '"') { quoted = !quoted; started = true; }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (started) result.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else { current.Append(c); started = true; }
        }
        if (started) result.Add(current.ToString());
        return result;
    }

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int Kill(int pid, int signal);
}
