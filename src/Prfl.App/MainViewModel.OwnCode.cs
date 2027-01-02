using CommunityToolkit.Mvvm.ComponentModel;

namespace Prfl.App;

public sealed partial class MainViewModel
{
    /// <summary>
    /// Leaves library functions out of the function list, timeline, call stack and summary. Durations don't change, and
    /// time in a library counts toward the function of the program that called it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HidesLibraries), nameof(ShowsAllHotSpots))]
    private bool _justMyCode;

    /// <summary>Some imported recordings don't say which code is the program's. Everything would be hidden then.</summary>
    public bool KnowsOwnCode => _profile?.IsOwnCode.Contains(true) == true;
    public bool HidesLibraries => JustMyCode && KnowsOwnCode;
    public bool ShowsAllHotSpots => HotSpots.Count > 0 && !HidesLibraries;
    public string JustMyCodeTip => KnowsOwnCode ? "Hide functions of the system and other libraries. Their time still counts toward your functions that called them."
        : "This recording doesn't say which functions belong to the program.";

    partial void OnJustMyCodeChanged(bool value)
    {
        if (_loading || _profile is null) return;
        FilterFunctions(SelectedFunction?.Function.Id);
        RebuildStack();
    }
}
