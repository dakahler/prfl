using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

public sealed partial class RecordingForm : ObservableObject
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NeedsSamplySetup))] private bool _attach;
    [ObservableProperty] private string _program = "";
    [ObservableProperty] private string _arguments = "";
    [ObservableProperty] private string _workingDirectory = "";
    [ObservableProperty] private string _processSearch = "";
    [ObservableProperty] private bool _showSystemProcesses;
    [ObservableProperty] private IReadOnlyList<RunningProcess> _processes = [];
    [ObservableProperty] private RunningProcess? _selectedProcess;
    [ObservableProperty] private int _rate = 8000;
    /// <summary>Seconds to wait before recording, and to record. Empty or 0 means no wait and no limit.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NeedsSamplySetup))] private decimal? _delaySeconds;
    [ObservableProperty] private decimal? _durationSeconds;
    [ObservableProperty] private bool _useSymbolServer;
    [ObservableProperty] private string? _problem;

    public IReadOnlyList<int> Rates => AppSettings.Rates;
    public bool IsWindows => OperatingSystem.IsWindows();
    private static readonly bool UsesOwnSamply = OperatingSystem.IsMacOS() && !SamplyRunner.IsBundled;
    // After a wait, samply attaches to the program.
    public bool NeedsSamplySetup => UsesOwnSamply && (Attach || Delay > TimeSpan.Zero);

    private TimeSpan Delay => TimeSpan.FromSeconds((double)(DelaySeconds ?? 0));
    private TimeSpan? Duration => DurationSeconds is > 0 and { } seconds ? TimeSpan.FromSeconds((double)seconds) : null;
    public bool CannotSample { get; init; } = Recorder.CannotSample;

    /// <summary>Where copies of protected apps go.</summary>
    public string CopiesFolder { get; init; } = MainViewModel.CopiesFolder;
    /// <summary>What to know before opening a copy of the selected process, or null if it doesn't need one or can't have one.</summary>
    [ObservableProperty] private string? _copyText;
    /// <summary>What is happening with the copy.</summary>
    [ObservableProperty] private string? _copyStatus;

    private List<RunningProcess> _allProcesses = [];
    // Kept from when it was selected, because the user is asked to quit the app before opening a copy.
    private string? _pathToCopy;

    partial void OnSelectedProcessChanged(RunningProcess? value)
    {
        if (OpenCopyCommand.IsRunning) return;
        CopyStatus = null;
        _pathToCopy = value is { IsProtected: true } && RunningProcess.PathOf(value.Id) is { } path && ProfilableCopy.AppOf(path) is not null ? path : null;
        CopyText = _pathToCopy is null ? null
            : $"macOS doesn't allow profiling {value!.Name}, but prfl can open a copy that allows it. {value.Name} itself isn't changed. "
            + "The copy may ask for permissions again, and some features may not work in it, such as iCloud and saved passwords.\n"
            + $"Quit {value.Name} first, because many apps can't be open twice.";
    }

    /// <summary>Opens a copy of the selected app that can be profiled, and selects it.</summary>
    [RelayCommand]
    private async Task OpenCopy(CancellationToken cancel)
    {
        if (_pathToCopy is not { } path) return;
        Problem = null;
        try
        {
            CopyStatus = "Making a copy…";
            var copy = await ProfilableCopy.CreateAsync(path, CopiesFolder, cancel);
            CopyStatus = "Opening the copy…";
            if (await ProfilableCopy.OpenAsync(copy, cancel) is not { } id)
            {
                CopyStatus = null;
                Problem = "The copy didn't start, or closed right away. If the original is still open, quit it and try again. Some apps check their signature and can't be copied.";
                return;
            }
            await RefreshProcesses();
            if (Processes.All(p => p.Id != id)) ProcessSearch = "";
            SelectedProcess = Processes.FirstOrDefault(p => p.Id == id);
            (CopyText, _pathToCopy) = (null, null);
            CopyStatus = "The copy is open and selected. Start recording when you're ready.";
        }
        catch (OperationCanceledException) { CopyStatus = null; }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            CopyStatus = null;
            Problem = $"Couldn't make a copy. {e.Message}";
        }
    }

    [RelayCommand]
    public async Task RefreshProcesses()
    {
        _allProcesses = await Task.Run(RunningProcess.List);
        FilterProcesses();
    }

    private void FilterProcesses()
    {
        var selected = SelectedProcess;
        var words = ProcessSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Processes = [.. _allProcesses.Where(p => (ShowSystemProcesses || !p.IsSystem) && words.All(w => p.Id.ToString() == w
            || p.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || p.WindowTitle.Contains(w, StringComparison.OrdinalIgnoreCase)))];
        // Only a process that is visible in the list can be selected, so it's always clear what will be recorded.
        SelectedProcess = Processes.FirstOrDefault(p => p == selected);
    }

    partial void OnProcessSearchChanged(string value) => FilterProcesses();
    partial void OnShowSystemProcessesChanged(bool value) => FilterProcesses();
    partial void OnAttachChanged(bool value) { if (value) RefreshProcessesCommand.Execute(null); }

    public bool Validate()
    {
        Problem = Attach
            ? SelectedProcess is not { } process ? "Choose a process to record."
                : process.IsProtected ? $"macOS doesn't allow profiling {process.Name}, because it was signed with the hardened runtime. "
                    + (CopyText is null ? "Use a development build instead." : "Open a copy instead.")
                : RunningProcess.IsRunning(process.Id) ? null : $"{process.Name} is no longer running. Refresh the list and choose again."
            : !File.Exists(Program) ? "Choose a program to record."
            : WorkingDirectory.Length > 0 && !Directory.Exists(WorkingDirectory) ? "That working folder doesn't exist."
            : null;
        return Problem is null;
    }

    public RecordingOptions ToOptions() => Attach
        ? new RecordingOptions { AttachPid = SelectedProcess!.Id, AttachName = SelectedProcess.Name, Delay = Delay, Duration = Duration, RateHz = Rate, UseMicrosoftSymbolServer = UseSymbolServer }
        : new RecordingOptions
        {
            Program = Path.GetFullPath(Program), Arguments = Arguments, Delay = Delay, Duration = Duration, RateHz = Rate, UseMicrosoftSymbolServer = UseSymbolServer,
            WorkingDirectory = WorkingDirectory.Length > 0 ? WorkingDirectory : Path.GetDirectoryName(Path.GetFullPath(Program)),
        };
}

public partial class RecordWindow : Window
{
    public RecordWindow()
    {
        InitializeComponent();
        // Window titles are only available on Windows.
        ProcessGrid.Columns[1].IsVisible = OperatingSystem.IsWindows();
        ProcessGrid.Columns[4].IsVisible = OperatingSystem.IsMacOS();
    }

    private RecordingForm Form => (RecordingForm)DataContext!;

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose a program" });
        if (files is [var file] && file.TryGetLocalPath() is { } path) Form.Program = path;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The form remembers the last recording, so its process list may be out of date.
        if (Form.Attach) Form.RefreshProcessesCommand.Execute(null);
    }

    private void OnProcessDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true) is not null) OnStart(sender, e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        // Don't open an app after the user has given up on it.
        (DataContext as RecordingForm)?.OpenCopyCommand.Cancel();
    }

    private void OnStart(object? sender, RoutedEventArgs e) { if (Form.Validate()) Close(true); }
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
