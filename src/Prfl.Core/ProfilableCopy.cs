using System.ComponentModel;
using System.Diagnostics;

namespace Prfl.Core;

/// <summary>
/// Makes copies of Mac apps that can be profiled. Most downloaded apps use the hardened runtime, which keeps profilers
/// out. It's part of the app's signature, so a copy with a new signature doesn't have it. The original isn't changed.
/// </summary>
public static class ProfilableCopy
{
    /// <summary>
    /// The app that a program belongs to, such as /Applications/Example.app, or null if it can't be copied. Programs
    /// can be in an app inside another, and then this is the outer one. Apps that come with macOS are protected in
    /// other ways too.
    /// </summary>
    public static string? AppOf(string programPath)
    {
        if (!OperatingSystem.IsMacOS() || programPath.StartsWith("/System/", StringComparison.Ordinal)) return null;
        var end = programPath.IndexOf(".app/", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? null : programPath[..(end + 4)];
    }

    /// <summary>Copies the app that a program belongs to, replacing an earlier copy unless that is running.</summary>
    /// <returns>The path of the same program in the copy.</returns>
    public static async Task<string> CreateAsync(string programPath, string folder, CancellationToken cancel = default)
    {
        var app = AppOf(programPath) ?? throw new InvalidOperationException("Only Mac apps can be copied.");
        var copy = Path.Combine(folder, Path.GetFileName(app));
        // The program may be in a copy already, if that was signed again in some other way.
        if (app == copy) throw new InvalidOperationException("This is already a copy.");
        var program = copy + programPath[app.Length..];
        if (await Task.Run(() => FindRunning(copy + "/") is not null, cancel)) return program;

        // Made under another name first, so that a copy is never half finished.
        Directory.CreateDirectory(folder);
        var unfinished = Directory.CreateDirectory(Path.Combine(folder, $".{Guid.NewGuid():N}")).FullName;
        try
        {
            var temporary = Path.Combine(unfinished, Path.GetFileName(app));
            // -c shares the data with the original where the disk can do that, which is quick and takes no space.
            await Run("/bin/cp", ["-Rc", app, temporary], cancel);
            await Run("/usr/bin/codesign", ["--force", "--deep", "--sign", "-", temporary], cancel);
            if (Directory.Exists(copy)) await Task.Run(() => Directory.Delete(copy, recursive: true), cancel);
            Directory.Move(temporary, copy);
        }
        finally { await Task.Run(() => Directory.Delete(unfinished, recursive: true), CancellationToken.None); }
        return program;
    }

    /// <summary>Opens the app that a program belongs to, and waits until that program runs.</summary>
    /// <returns>The ID of the process, or null if it doesn't start or ends right away.</returns>
    public static async Task<int?> OpenAsync(string programPath, CancellationToken cancel = default)
    {
        if (await Find() is { } running) return running;
        // -n, because macOS would otherwise switch to the original if that is still open.
        await Run("/usr/bin/open", ["-n", AppOf(programPath)!], cancel);
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(250, cancel);
            if (await Find() is not { } id) continue;
            // Some apps hand over to one that's already open, and end.
            await Task.Delay(1500, cancel);
            return RunningProcess.IsRunning(id) ? id : await Find();
        }
        return null;

        Task<int?> Find() => Task.Run(() => FindRunning(programPath), cancel);
    }

    /// <param name="path">The path of a program, or a folder ending in a slash.</param>
    private static int? FindRunning(string path)
    {
        foreach (var process in Process.GetProcesses())
            using (process)
                if (RunningProcess.PathOf(process.Id) is { } program && (path.EndsWith('/') ? program.StartsWith(path, StringComparison.Ordinal) : program == path))
                    return process.Id;
        return null;
    }

    private static async Task Run(string tool, string[] arguments, CancellationToken cancel)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(tool, arguments) { RedirectStandardError = true, RedirectStandardOutput = true })!;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(cancel);
                var errors = (await process.StandardError.ReadToEndAsync(cancel)).Trim();
                await output;
                await process.WaitForExitAsync(cancel);
                // The last line says what went wrong, after one for each file.
                if (process.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(tool)}: {errors.Split('\n')[^1]}");
            }
            finally { if (!process.HasExited) process.Kill(); }
        }
        catch (Win32Exception e) { throw new InvalidOperationException(e.Message, e); }
    }
}
