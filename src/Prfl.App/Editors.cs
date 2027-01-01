using System.ComponentModel;
using System.Diagnostics;

namespace Prfl.App;

/// <summary>A program that can show a source file.</summary>
public sealed record Editor(string Name, string Program, Func<string, int, string[]> Arguments)
{
    public void Open(string path, int line) =>
        Process.Start(new ProcessStartInfo(Program, Arguments(path, line)) { CreateNoWindow = true })?.Dispose();

    public override string ToString() => Name;
}

public static class Editors
{
    /// <summary>The editors on this computer. The last one is always there, but can't go to a line.</summary>
    public static IReadOnlyList<Editor> Find()
    {
        var editors = new List<Editor>();
        if (FindVisualStudioCode() is { } code)
            editors.Add(new Editor("Visual Studio Code", code, (path, line) => ["--goto", $"{path}:{line}"]));
        if (FindVisualStudio() is { } studio)
            editors.Add(new Editor("Visual Studio", studio, (path, line) => ["/Edit", path, "/Command", $"Edit.GoTo {line}"]));
        // Name the editor. Just opening the file could run it, if it's a script.
        editors.Add(OperatingSystem.IsWindows() ? new Editor("Notepad", "notepad.exe", (path, _) => [path])
            : OperatingSystem.IsMacOS() ? new Editor("Default text editor", "/usr/bin/open", (path, _) => ["-t", path])
            : new Editor("Default editor", "xdg-open", (path, _) => [path]));
        return editors;
    }

    private static string? FindVisualStudioCode()
    {
        string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        const string inMacApp = "Visual Studio Code.app/Contents/Resources/app/bin/code";
        string[] places = OperatingSystem.IsWindows()
            ? [Path.Combine(Folder(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe"),
                Path.Combine(Folder(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "Code.exe")]
            : [Path.Combine("/Applications", inMacApp), Path.Combine(Folder(Environment.SpecialFolder.UserProfile), "Applications", inMacApp),
                "/usr/local/bin/code", "/opt/homebrew/bin/code", "/usr/bin/code"];
        return places.FirstOrDefault(File.Exists);
    }

    private static string? FindVisualStudio()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var finder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(finder)) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(finder, ["-latest", "-property", "productPath"]) { RedirectStandardOutput = true, CreateNoWindow = true })!;
            var path = process.StandardOutput.ReadToEnd().Trim();
            return File.Exists(path) ? path : null;
        }
        catch (Win32Exception) { return null; }
    }
}
