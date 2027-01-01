using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Prfl.Core;

namespace Prfl.App;

public partial class MainWindow : Window
{
    private static readonly FilePickerFileType RecordingFiles = new("prfl recordings") { Patterns = ["*" + ProfileLoader.Extension] };
    private RecordingForm _lastRecording = new();

    /// <summary>Hides something without moving what's around it.</summary>
    public static readonly FuncValueConverter<bool, double> VisibleOpacity = new(visible => visible ? 1 : 0);

    public MainWindow() : this(null) { }

    public MainWindow(RecentRecordings? recent, SourceSettings? source = null, SavedViews? views = null)
    {
        ViewModel = new MainViewModel(recent, source, views);
        InitializeComponent();
        DataContext = ViewModel;
        ViewModel.PickExportPath = PickExportPath;
        ViewModel.PickSavePath = PickSavePath;
        ViewModel.PickSourceFile = PickSourceFile;
        ViewModel.CaptureWindow = CaptureWindow;
        ViewModel.RestoreWindow = RestoreWindow;
        RestoreLayout();
        // Saving every few seconds means that little is lost if the app is stopped or crashes.
        var autosave = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => SaveViews());
        autosave.Start();
        Closing += (_, _) => SaveViews();
        Closing += OnClosingWhileRecording;
        Closed += (_, _) => autosave.Stop();
        ViewModel.CodeLineRequested += SourceCode.ShowLine;
        SourceCode.LineOpened += ViewModel.OpenInEditor;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedCall) && ViewModel.SelectedCall is { } call)
                CallGrid.ScrollIntoView(call, null);
            if (e.PropertyName == nameof(MainViewModel.SelectedStackRow) && ViewModel.SelectedStackRow is { IsTarget: true } row)
                Dispatcher.UIThread.Post(() => ShowInStack(row), DispatcherPriority.Background); // Once the new rows are laid out.
        };
        Timeline.CallPicked += ViewModel.SelectInTimeline;
        Timeline.CallOpened += _ => ViewModel.ViewIndex = MainViewModel.HistogramTab;
        AddHandler(DragDrop.DropEvent, OnDrop);
        ViewModel.Recent.Changed += () => _ = ViewModel.RefreshStartAsync();
        // Recordings may have been deleted, or samply installed, while another app was in front.
        Activated += (_, _) => _ = ViewModel.RefreshStartAsync();
        _ = ViewModel.RefreshStartAsync();
        Closed += (_, _) => ViewModel.CloseTimeline();
    }

    public MainViewModel ViewModel { get; }

    private bool _closesAfterRecording;

    // Without this, the recorded program and samply would keep running, and a recording on Windows would be lost.
    private async void OnClosingWhileRecording(object? sender, WindowClosingEventArgs e)
    {
        if (!ViewModel.CanStop) return;
        // Someone who closes the window again doesn't want to wait. Nor does a computer that's shutting down.
        if (_closesAfterRecording || e.CloseReason == WindowCloseReason.OSShutdown)
        {
            ViewModel.StopCommand.Execute(null);
            return;
        }
        e.Cancel = true;
        if (OwnedWindows.OfType<StopWindow>().Any()) return;
        if (!await new StopWindow().ShowDialog<bool>(this)) return;
        _closesAfterRecording = true;
        try
        {
            if (ViewModel.CanStop) ViewModel.StopCommand.Execute(null);
            // If it couldn't be saved, stay open to say so.
            if (await ViewModel.Recording) Close();
        }
        finally { _closesAfterRecording = false; }
    }

    private async void OnOpen(object? sender, RoutedEventArgs e)
    {
        // The picker can only start in a folder that exists.
        try { Directory.CreateDirectory(MainViewModel.RecordingsFolder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a recording",
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(MainViewModel.RecordingsFolder),
            FileTypeFilter = [RecordingFiles],
        });
        if (files is [var file] && file.TryGetLocalPath() is { } path) await ViewModel.OpenAsync(path);
    }

    private async void OnImport(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a profile",
            // perf.data files often have been renamed, so allow anything.
            FileTypeFilter = [new FilePickerFileType("Profiles") { Patterns = ["*.json", "*.gz", "*.data", "*.perf", "*.txt", "*.etl", "*.vtune"] }, FilePickerFileTypes.All],
        });
        if (files is [var file] && file.TryGetLocalPath() is { } path) await ViewModel.ImportAsync(path);
    }

    private void OnRecent(object? sender, RoutedEventArgs e)
    {
        // Filling an existing menu while it opens leaves it blank, so make a new one.
        var menu = BuildRecentMenu();
        FlyoutBase.SetAttachedFlyout(RecentButton, menu);
        menu.ShowAt(RecentButton);
    }

    private MenuFlyout BuildRecentMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var path in ViewModel.Recent.Load())
        {
            var header = new StackPanel { Children = {
                new TextBlock { Text = Path.GetFileNameWithoutExtension(path) },
                new TextBlock { Text = RecentRow.ShortFolder(path), Classes = { "caption" }, MaxWidth = 420, TextTrimming = TextTrimming.PathSegmentEllipsis, HorizontalAlignment = HorizontalAlignment.Left } } };
            var item = new MenuItem { Header = header };
            ToolTip.SetTip(item, path);
            item.Click += async (_, _) => await ViewModel.OpenAsync(path);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No recent recordings", IsEnabled = false });
            return menu;
        }
        menu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear this list" };
        ToolTip.SetTip(clear, "Your recordings aren't deleted.");
        clear.Click += (_, _) => ViewModel.Recent.Clear();
        menu.Items.Add(clear);
        return menu;
    }

    private void OnLoop(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Add(string text, string detail, bool isChecked, bool isEnabled, Action choose)
        {
            var header = new StackPanel { Children = { new TextBlock { Text = text, MaxWidth = 460, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Left } } };
            header.Children.Add(new TextBlock { Text = detail, Classes = { "caption" }, MaxWidth = 460, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Left });
            var item = new MenuItem { Header = header, IsEnabled = isEnabled, ToggleType = MenuItemToggleType.Radio, IsChecked = isChecked };
            item.Click += (_, _) => choose();
            menu.Items.Add(item);
        }

        var vm = ViewModel;
        var best = vm.PossibleLoops.FirstOrDefault();
        foreach (var loop in vm.PossibleLoops.Take(6))
            Add(vm.LoopName(loop) + (loop == best ? " (best guess)" : ""),
                $"{loop.StartsMs.Count:N0} times, typically {DurationFormat.Format(loop.TypicalMs)} apart, in {vm.Profile!.Threads[loop.ThreadId].Display}",
                vm.Loop == loop, true, () => vm.Loop = loop);
        if (vm.Loop is { } current && !vm.PossibleLoops.Contains(current)) Add(vm.LoopName(current), vm.LoopNote, true, true, () => { });
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        Add(vm.SelectedFunction is { } f ? $"Use {f.Name}" : "Use the selected function", vm.HasFunction ? "The selected function" : "Select a function first",
            false, vm.HasFunction, vm.UseSelectionAsLoop);
        FlyoutBase.SetAttachedFlyout(LoopButton, menu);
        menu.ShowAt(LoopButton);
    }

    private void ShowInStack(StackRow row)
    {
        var rows = ViewModel.StackRows;
        var index = rows.IndexOf(row);
        if (index < 0) return;
        // Scrolling up from the end puts the function near the top, below its nearest callers.
        StackGrid.ScrollIntoView(rows[^1], null);
        StackGrid.UpdateLayout();
        StackGrid.ScrollIntoView(rows[Math.Max(0, index - 4)], null);
    }

    private void OnToggleStackRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: StackRow row }) ViewModel.ToggleStackRow(row);
    }

    // For a click or double-click on a function, or a double-click on a call. Clicking the function that's already
    // selected doesn't change the selection, but should still show it. The code stays open, and follows the selection.
    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true) is null || ViewModel.ShowsCode) return;
        if (ViewModel.ShowsTimeline && e.RoutedEvent == TappedEvent)
        {
            if (ViewModel.SelectedCall is null) ViewModel.SelectCallNear();
            Timeline.Reveal();
        }
        else ViewModel.ViewIndex = MainViewModel.HistogramTab;
    }

    private void OnHotSpot(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: HotSpotRow row }) ViewModel.OpenHotSpot(row);
    }

    private void OnStackDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Clicking an arrow twice quickly isn't a double-click on the function.
        if (e.Source is not Visual source || source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (source.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext is StackRow row) ViewModel.GoToFunction(row);
    }

    private async void OnRecentRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecentRow row }) await ViewModel.OpenAsync(row.Path);
    }

    private async void OnShowFolder(object? sender, RoutedEventArgs e)
    {
        try { await Launcher.LaunchDirectoryInfoAsync(Directory.CreateDirectory(MainViewModel.RecordingsFolder)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ViewModel.Error = $"Couldn't open the recordings folder. {error.Message}"; }
    }

    private void OnRecordProgram(object? sender, RoutedEventArgs e)
    {
        _lastRecording.Attach = false;
        OnRecord(sender, e);
    }

    private void OnAttach(object? sender, RoutedEventArgs e)
    {
        _lastRecording.Attach = true;
        OnRecord(sender, e);
    }

    private async void OnRecord(object? sender, RoutedEventArgs e)
    {
        var dialog = new RecordWindow { DataContext = _lastRecording };
        if (!await dialog.ShowDialog<bool>(this)) return;
        await ViewModel.RecordAsync(_lastRecording.ToOptions());
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath() is { } path) await ViewModel.OpenOrImportAsync(path);
    }

    private async Task<string?> PickSourceFile(string recordedPath)
    {
        var name = recordedPath.Split('/', '\\')[^1];
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Find {name}", SuggestedFileName = name,
            FileTypeFilter = [new FilePickerFileType(name) { Patterns = [name] }, FilePickerFileTypes.All],
        });
        return files is [var file] ? file.TryGetLocalPath() : null;
    }

    private async Task<string?> PickSavePath(string currentName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save recording as", SuggestedFileName = currentName, DefaultExtension = ProfileLoader.Extension[1..],
            FileTypeChoices = [RecordingFiles],
        });
        return file?.TryGetLocalPath();
    }

    private async Task<string?> PickExportPath(string suggestedName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export CSV", SuggestedFileName = suggestedName, DefaultExtension = "csv",
        });
        return file?.TryGetLocalPath();
    }
}
