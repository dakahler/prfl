using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Prfl.Core;

/// <summary>
/// Records on Windows. wpr records the whole computer, then samply picks out the one program and turns it into a
/// profile. samply 0.13.1 can only name the functions of its own recordings, so that's a separate step.
/// </summary>
internal sealed class WprRecording : IRecording
{
    private const int PermissionDenied = 1223, NeedsAdministrator = 740;

    private readonly string _samply;
    private readonly RecordingOptions _options;
    private readonly string _outputPath;
    private readonly IProgress<string>? _status;
    private readonly Func<string[], Task> _startHelper;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task<string> _work;

    /// <param name="startHelper">Starts a <see cref="WprHelper"/> with these arguments. The task completes when it exits.</param>
    public WprRecording(string samply, RecordingOptions options, string outputPath, IProgress<string>? status, Func<string[], Task> startHelper)
    {
        (_samply, _options, _outputPath, _status, _startHelper) = (samply, options, outputPath, status, startHelper);
        _work = Task.Run(RunAsync);
    }

    public Task Started => _started.Task;
    public int? ProcessId { get; private set; }
    public string? Warning { get; private set; }
    public Task<string> WaitAsync() => _work;
    public void Stop() => _stop.TrySetResult();

    public static Task StartElevatedHelper(string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "prfl.exe"), arguments)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
        };
        try { return Process.Start(info)!.WaitForExitAsync(); }
        catch (Win32Exception e) when (e.NativeErrorCode == PermissionDenied)
        {
            throw new InvalidOperationException("Windows only lets administrators record. Try again and choose Yes when Windows asks.");
        }
    }

    /// <summary>
    /// Windows can't take samples in a virtual machine on an ARM processor, such as Parallels on a Mac with Apple silicon.
    /// </summary>
    public static bool CannotSample()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.Arm64) return false;
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return IsVirtual($"{key?.GetValue("SystemManufacturer")} {key?.GetValue("SystemProductName")}");
    }

    internal static bool IsVirtual(string computer) =>
        new[] { "virtual", "parallels", "vmware", "qemu" }.Any(n => computer.Contains(n, StringComparison.OrdinalIgnoreCase));

    private async Task<string> RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("prfl-");
        var tracePath = Path.Combine(folder.FullName, "recording.etl");
        var keepTrace = false;
        try
        {
            var (pid, startTime) = await RecordTrace(tracePath);
            _status?.Report("Reading the recording…");
            keepTrace = true;
            await Import(tracePath, pid);
            keepTrace = false;
            ProfileLoader.SetStartTime(_outputPath, startTime);
        }
        finally
        {
            _started.TrySetResult();
            // The trace covers every program and can be huge, so only keep it if it couldn't be read.
            try { if (!keepTrace) folder.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Warning = $"Couldn't delete the temporary files in {folder.FullName}. {e.Message}"; }
        }

        _status?.Report("Finding function names…");
        Warning = await ProfileLoader.TryAddNamesAsync(_samply, _outputPath, _options.UseMicrosoftSymbolServer) ?? Warning;
        return _outputPath;
    }

    private async Task<(int Pid, DateTimeOffset StartTime)> RecordTrace(string tracePath)
    {
        var pipeName = $"prfl-{Guid.NewGuid():N}";
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _status?.Report("Waiting for permission to record…");
        var helper = _startHelper(WprHelper.Arguments(pipeName, tracePath, _options.RateHz));

        using var abandon = new CancellationTokenSource();
        var connected = pipe.WaitForConnectionAsync(abandon.Token);
        if (await Task.WhenAny(connected, helper) != connected)
        {
            await abandon.CancelAsync();
            await helper;
            throw new InvalidOperationException("The recording helper closed unexpectedly.");
        }
        await connected;
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };

        var atDefaultRate = await Reply(reader.ReadLineAsync()) == WprHelper.ReadyAtDefaultRate;
        // Leaving this method closes the pipe, and the helper then throws the recording away.
        if (_stop.Task.IsCompleted) throw new InvalidOperationException("It was stopped before it had started.");

        var startTime = DateTimeOffset.Now;
        using var target = _options.AttachPid is { } attachPid ? Find(attachPid) : Launch();
        _status?.Report(atDefaultRate
            ? "Recording at 1,000 samples per second, because this version of Windows can't go faster…" : "Recording…");
        ProcessId = target.Id;
        _started.TrySetResult();

        var reply = reader.ReadLineAsync();
        await Task.WhenAny(_stop.Task, Exit(target), reply);
        if (!reply.IsCompleted)
        {
            _status?.Report("Finishing the recording…");
            await writer.WriteLineAsync(WprHelper.Stop);
        }
        await Reply(reply);
        await helper;
        return (target.Id, startTime);

        static async Task<string> Reply(Task<string?> line) => await line switch
        {
            null => throw new InvalidOperationException("The recording helper closed unexpectedly."),
            var text when text.StartsWith(WprHelper.Failed, StringComparison.Ordinal) => throw new InvalidOperationException(text[WprHelper.Failed.Length..]),
            var text => text,
        };

        static async Task Exit(Process process)
        {
            try { await process.WaitForExitAsync(); }
            // Windows doesn't let us watch programs with more rights. Those are recorded until Stop is pressed.
            catch (Win32Exception) { await Task.Delay(Timeout.Infinite); }
        }
    }

    private static Process Find(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { throw new InvalidOperationException("The program is no longer running."); }
    }

    private Process Launch()
    {
        var info = new ProcessStartInfo(_options.Program ?? throw new ArgumentException("No program to record."), SamplyRunner.SplitArguments(_options.Arguments))
        {
            WorkingDirectory = _options.WorkingDirectory ?? "",
        };
        try { return Process.Start(info)!; }
        catch (Win32Exception e) when (e.NativeErrorCode == NeedsAdministrator)
        {
            throw new InvalidOperationException("This program needs administrator rights. Start it yourself, then attach to it.");
        }
    }

    private async Task Import(string tracePath, int pid)
    {
        var log = await SamplyRunner.ConvertAsync(_samply, ImportArguments(tracePath, _outputPath, pid));
        if (!File.Exists(_outputPath))
            throw new InvalidOperationException($"samply couldn't read the recording. The original is still in {tracePath}.\n{log}".Trim());
    }

    internal static string[] ImportArguments(string tracePath, string outputPath, int pid) =>
        ["import", tracePath, "--save-only", "--output", outputPath, "--pid", pid.ToString()];
}
