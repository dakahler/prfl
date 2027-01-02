using Prfl.Core;

namespace Prfl.App;

public sealed partial class MainViewModel
{
    private const string OpenTabsName = "tabs";
    private bool _isReopening;

    private sealed record OpenTabs(string[] Paths, int Selected);

    public AppSettings Settings { get; } = settings ?? new AppSettings();

    /// <summary>Where new recordings and imports are saved.</summary>
    public string SaveFolder { get => field ?? Settings.RecordingsFolder ?? RecordingsFolder; set; }

    /// <summary>Remembers which recordings are open, to open them again the next time.</summary>
    public void SaveTabs()
    {
        // Until all of them are open again, the list isn't complete.
        if (Settings.ReopensTabs && !_isReopening)
            Views.Save(OpenTabsName, new OpenTabs([.. Tabs.Select(t => Path.GetFullPath(t.Path))], _tab is null ? 0 : Tabs.IndexOf(_tab)));
    }

    /// <summary>Opens the recordings that were open the last time, if the user wants that. Those that are gone are left out.</summary>
    public async Task ReopenTabsAsync()
    {
        if (!Settings.ReopensTabs || Views.Load<OpenTabs>(OpenTabsName) is not { Paths: { } paths } saved) return;
        _isReopening = true;
        try
        {
            foreach (var path in paths)
                if (File.Exists(path)) await OpenAsync(path, isReopened: true);
            if (saved.Selected >= 0 && saved.Selected < paths.Length && FindTab(paths[saved.Selected]) is { } tab) SelectedTab = tab;
        }
        finally { _isReopening = false; }
    }
}
