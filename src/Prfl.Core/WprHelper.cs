using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;

namespace Prfl.Core;

/// <summary>
/// Controls wpr, the recorder that comes with Windows. It needs administrator rights, so this runs in a second copy
/// of prfl. The two talk over a named pipe: after "start", the helper sends "ready", and after "stop", "done". If
/// the pipe closes early, it throws the recording away.
/// </summary>
public static class WprHelper
{
    /// <summary>The command-line argument that starts prfl as a helper.</summary>
    public const string Argument = "--wpr-helper";

    internal const string Start = "start", Ready = "ready", ReadyAtDefaultRate = "ready-default-rate", Stop = "stop", Done = "done", Failed = "error ";

    // The same events that samply records with xperf: samples and thread switches, each with a call stack.
    internal const string RecordingProfile = """
        <?xml version="1.0" encoding="utf-8"?>
        <WindowsPerformanceRecorder Version="1.0" Author="prfl">
          <Profiles>
            <SystemCollector Id="SystemCollector" Name="NT Kernel Logger">
              <BufferSize Value="1024" />
              <Buffers Value="256" />
            </SystemCollector>
            <SystemProvider Id="SystemProvider">
              <Keywords>
                <Keyword Value="ProcessThread" />
                <Keyword Value="Loader" />
                <Keyword Value="SampledProfile" />
                <Keyword Value="CSwitch" />
              </Keywords>
              <Stacks>
                <Stack Value="SampledProfile" />
                <Stack Value="CSwitch" />
              </Stacks>
            </SystemProvider>
            <Profile Id="prfl.Verbose.File" Name="prfl" DetailLevel="Verbose" LoggingMode="File" Description="Call durations">
              <Collectors>
                <SystemCollectorId Value="SystemCollector">
                  <SystemProviderId Value="SystemProvider" />
                </SystemCollectorId>
              </Collectors>
            </Profile>
          </Profiles>
        </WindowsPerformanceRecorder>
        """;

    internal static string[] Arguments(string pipe, string tracePath, int rateHz) =>
        [Argument, pipe, tracePath, rateHz.ToString(CultureInfo.InvariantCulture)];

    /// <summary>Runs the helper if the arguments ask for it. Otherwise returns null.</summary>
    public static int? RunIfRequested(string[] args)
    {
        if (args is not [Argument, var pipe, var tracePath, var rate]) return null;
        // Use the full path, so that an administrator never runs another program of the same name.
        RunAsync(pipe, tracePath, int.Parse(rate, CultureInfo.InvariantCulture), Path.Combine(Environment.SystemDirectory, "wpr.exe"))
            .GetAwaiter().GetResult();
        return 0;
    }

    internal static async Task RunAsync(string pipeName, string tracePath, int rateHz, string wprPath)
    {
        // The other side has fewer rights, so don't let it act as this user.
        await using var pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(10_000);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };

        if (await reader.ReadLineAsync() != Start) return;

        var profilePath = Path.Combine(Path.GetTempPath(), $"prfl-{Guid.NewGuid():N}.wprp");
        var recording = false;
        var changedRate = false;
        try
        {
            await File.WriteAllTextAsync(profilePath, RecordingProfile);
            // The interval is in units of 100 ns, and Windows accepts 1221 or more.
            var interval = Math.Max(1221, 10_000_000 / rateHz);
            changedRate = (await Wpr("-setprofint", interval.ToString(CultureInfo.InvariantCulture))).ExitCode == 0;
            await Require("-start", $"{profilePath}!prfl", "-filemode");
            recording = true;
            await writer.WriteLineAsync(changedRate ? Ready : ReadyAtDefaultRate);

            if (await reader.ReadLineAsync() != Stop) return;
            // Without this option, wpr also collects symbols for .NET, which takes long. Older versions don't have it.
            if ((await Wpr("-stop", tracePath, "-skipPdbGen")).ExitCode != 0) await Require("-stop", tracePath);
            recording = false;
            await writer.WriteLineAsync(Done);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            try { await writer.WriteLineAsync(Failed + e.Message.ReplaceLineEndings(" ")); }
            catch (IOException) { /* The other side has gone, so nobody is waiting for the message. */ }
        }
        finally
        {
            if (recording) await Wpr("-cancel");
            if (changedRate) await Wpr("-resetprofint");
            File.Delete(profilePath);
        }

        async Task Require(params string[] arguments)
        {
            var (code, output) = await Wpr(arguments);
            if (code != 0) throw new InvalidOperationException($"wpr {arguments[0]} failed (0x{code:x8}). {output}");
        }

        async Task<(int ExitCode, string Output)> Wpr(params string[] arguments)
        {
            using var process = Process.Start(new ProcessStartInfo(wprPath, arguments)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            })!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, $"{await output} {await errors}".Replace("\0", "").Trim());
        }
    }
}
