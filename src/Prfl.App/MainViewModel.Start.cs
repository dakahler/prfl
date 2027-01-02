using System.Globalization;
using System.Text.RegularExpressions;
using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Prfl.App;

/// <summary>A recording on the start page.</summary>
public sealed partial record RecentRow(string Path, string Name, string Folder, string When)
{
    public static RecentRow For(string path, DateTime modified, DateTime now, string recordingsFolder)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        // New recordings are named after the program and the time. The time is easier to read as a date.
        if (TimeInName().Match(name) is { Success: true } match
            && DateTime.TryParseExact(match.Groups[2].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var recorded))
            (name, modified) = (match.Groups[1].Value, recorded);
        var day = modified.Date == now.Date ? "Today" : modified.Date == now.Date.AddDays(-1) ? "Yesterday" : modified.ToString("d MMM yyyy");
        return new RecentRow(path, name, ShortFolder(path, recordingsFolder), $"{day}, {modified:t}");
    }

    public static string ShortFolder(string path, string recordingsFolder)
    {
        var folder = System.IO.Path.GetDirectoryName(path) ?? "";
        if (folder == recordingsFolder) return "Recordings folder";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !OperatingSystem.IsWindows() && folder.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + folder[home.Length..] : folder;
    }

    [GeneratedRegex(@"^(.+)-(\d{8}-\d{6})$")]
    private static partial Regex TimeInName();
}

/// <summary>The start page, shown until a recording is open.</summary>
public partial class MainViewModel
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasNoRecentRows))] private IReadOnlyList<RecentRow>? _recentRows;
    [ObservableProperty] private bool _needsSamply;
    private int _startRefresh;

    /// <summary>False until the list has been read, so that the page doesn't claim to be empty at first.</summary>
    public bool HasNoRecentRows => RecentRows is { Count: 0 };

    /// <summary>Lists the recent recordings that still exist, and checks whether recording is possible.</summary>
    public async Task RefreshStartAsync()
    {
        if (HasProfile) return;
        var refresh = ++_startRefresh;
        var paths = Recent.Load().ToArray();
        var recordingsFolder = SaveFolder;
        // A network drive can take a while to answer.
        var (rows, found) = await Task.Run(() => (
            paths.Where(File.Exists).Select(p => RecentRow.For(p, File.GetLastWriteTime(p), DateTime.Now, recordingsFolder)).ToArray(), SamplyRunner.Find() is not null));
        // Recordings added in quick succession start several of these, and an older one can finish last.
        if (refresh != _startRefresh) return;
        NeedsSamply = !found;
        // Replacing the rows would take the keyboard focus away from them.
        if (RecentRows is null || !RecentRows.SequenceEqual(rows)) RecentRows = rows;
    }
}
