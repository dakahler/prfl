using System.Collections.ObjectModel;
using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

/// <summary>An open recording. While another tab is shown, this keeps everything that's needed to show it again.</summary>
public sealed partial class RecordingTab(string path) : ObservableObject
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Name))] private string _path = path;
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    public required Profile Profile { get; set; }
    public required IReadOnlyList<ProgramLoop> Loops { get; set; }
    public required ProfileSummary Summary { get; set; }
    /// <summary>The name under which its view is saved.</summary>
    public required string ViewName { get; set; }
    /// <summary>When the file was last changed, to notice that it's another recording now.</summary>
    public required DateTime Modified { get; set; }
    public ProfileComparison? Comparison { get; set; }
    /// <summary>How it was shown, or null if it never was.</summary>
    public RecordingView? View { get; set; }
    public string? Error { get; set; }
}

public sealed partial class MainViewModel
{
    private RecordingTab? _tab;

    /// <summary>The open recordings, in the order in which they were opened.</summary>
    public ObservableCollection<RecordingTab> Tabs { get; } = [];
    public bool HasTabs => Tabs.Count > 0;

    /// <summary>The tab that's shown, or null if nothing is open.</summary>
    public RecordingTab? SelectedTab
    {
        get => _tab;
        // The list of tabs also sets this to null while it changes.
        set { if (value is not null && value != _tab) ShowTab(value); }
    }

    private RecordingTab? FindTab(string path) => Tabs.FirstOrDefault(t => ProfileLoader.IsSameFile(t.Path, path));

    /// <summary>Shows a tab the way it was left.</summary>
    private void ShowTab(RecordingTab tab)
    {
        LeaveTab();
        if (!Tabs.Contains(tab)) Tabs.Add(tab);
        _tab = tab;
        SetProfile(tab);
        if (tab.View is { } view) RestoreView(tab.Profile, view);
        OnPropertyChanged(nameof(SelectedTab));
        OnPropertyChanged(nameof(HasTabs));
    }

    private void LeaveTab()
    {
        SaveView();
        if (_tab is not null) _tab.Error = Error;
    }

    [RelayCommand]
    private void CloseTab(RecordingTab? tab)
    {
        tab ??= _tab;
        if (tab is null || Tabs.IndexOf(tab) is not (>= 0 and var index)) return;
        if (tab == _tab)
        {
            // Show another before removing this one, or the list of tabs would choose one itself.
            if (Tabs.Count > 1) ShowTab(Tabs[index + 1 < Tabs.Count ? index + 1 : index - 1]);
            else
            {
                LeaveTab();
                _tab = null;
                SetProfile(null);
            }
        }
        Tabs.Remove(tab);
        OnPropertyChanged(nameof(SelectedTab));
        OnPropertyChanged(nameof(HasTabs));
        if (_tab is null) _ = RefreshStartAsync();
    }

    /// <summary>Goes to the next or previous tab, and around at the ends.</summary>
    public void StepTab(int step)
    {
        if (_tab is null || Tabs.Count < 2) return;
        SelectedTab = Tabs[(Tabs.IndexOf(_tab) + step + Tabs.Count) % Tabs.Count];
    }
}
