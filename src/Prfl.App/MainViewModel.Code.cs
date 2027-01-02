using System.ComponentModel;
using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

public sealed partial class MainViewModel
{
    private const long MaxSourceBytes = 20_000_000;

    private SourceFileTimes? _codeTimes;
    private string? _codePath;
    private (int Function, string? Path) _codeShown;

    /// <summary>The selected function's source file, or null if it isn't shown.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsSource))] private string? _code;
    [ObservableProperty] private IReadOnlyDictionary<int, LineShare>? _codeShares;
    [ObservableProperty] private string? _codeTitle;
    /// <summary>What the percentages are a share of.</summary>
    [ObservableProperty] private string? _codeNote;
    /// <summary>A reason not to trust the lines.</summary>
    [ObservableProperty] private string? _codeWarning;
    /// <summary>Why there's no source code to show.</summary>
    [ObservableProperty] private string? _codeMessage;
    [ObservableProperty] private bool _canFindSource;
    [ObservableProperty] private bool _canRefreshLines;
    [ObservableProperty] private bool _hasCodeCpuTimes = true;
    [ObservableProperty] private Editor? _editor;
    [ObservableProperty] private IReadOnlyList<Editor> _editors = [];

    public SourceSettings Source { get; } = source ?? new SourceSettings();
    public bool ShowsSource => Code is not null;

    /// <summary>The choice in the list of times: 0 for CPU time, 1 for elapsed time.</summary>
    public int CodeTimeIndex
    {
        get;
        set { if (value >= 0 && SetProperty(ref field, value)) RebuildCode(); }
    }

    /// <summary>Asks where a source file is, given its recorded path. Set by the window.</summary>
    public Func<string, Task<string?>>? PickSourceFile { get; set; }

    /// <summary>A line of the source file should be scrolled into view.</summary>
    public event Action<int>? CodeLineRequested;

    partial void OnEditorChanged(Editor? value)
    {
        if (value is not null && value.Name != Source.Editor) Source.Editor = value.Name;
    }

    private void RebuildCode()
    {
        if (!ShowsCode) return;
        if (Editors.Count == 0)
        {
            Editors = global::Prfl.App.Editors.Find();
            Editor = Editors.FirstOrDefault(e => e.Name == Source.Editor) ?? Editors[0];
        }

        (_codeTimes, _codePath) = (null, null);
        (CodeWarning, CodeMessage, CanFindSource, CanRefreshLines) = (null, null, false, false);
        if (_profile is null || SelectedFunction is not { } function || Calls.Count == 0)
        {
            Hide(HiddenFunction is { } hidden ? $"{hidden}{HiddenReason}." : "Select a function to see the time spent on each line of its source code.");
            CodeTitle = CodeNote = null;
            return;
        }

        var times = LineTimes.Build(_profile, SelectedCall is { } one ? [one.Call] : Calls.Select(c => c.Call), TimelineRange?.ToTime());
        HasCodeCpuTimes = times.HasCpuTimes;
        var useCpu = times.HasCpuTimes && CodeTimeIndex == 0;
        var total = useCpu ? times.TotalCpuMs : times.TotalMs;
        CodeTitle = function.Name;
        CodeNote = $"% of {DurationFormat.Format(total)} {(useCpu ? "CPU time" : "elapsed time")} in "
            + (SelectedCall is not null ? "the selected call" : Calls.Count == 1 ? "1 call" : $"{Calls.Count:N0} calls");

        if (times.HasUnreliableLines)
        {
            CanRefreshLines = true;
            Hide("This recording's line numbers aren't reliable, because samply saved them in a way that mixes up lines. If the program is still on this computer and hasn't changed, they can be looked up again.");
            return;
        }
        if (times.Files is not [var main, ..])
        {
            Hide("This function has no line numbers. Build the program with debug information and record it again. Most system functions don't have any.");
            return;
        }
        _codeTimes = main;
        if (Source.Find(main.Path) is not { } path)
        {
            CanFindSource = true;
            Hide($"This source file isn't at its original location:\n{main.Path}");
            return;
        }

        string text;
        DateTimeOffset changed;
        try
        {
            var file = new FileInfo(path);
            if (file.Length > MaxSourceBytes) throw new IOException("It's too large.");
            changed = file.LastWriteTimeUtc;
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            CanFindSource = true;
            Hide($"Couldn't read {path}. {e.Message}");
            return;
        }

        _codePath = path;
        CodeShares = main.Lines.ToDictionary(l => l.Key, l => Share(l.Value));
        Code = text;
        var lineCount = text.AsSpan().Count('\n') + 1;
        if (changed > _profile.RecordedAt || main.Lines.Keys.Max() > lineCount)
            CodeWarning = "This file has changed since the recording, so the times may be next to the wrong lines.";
        else if (times.TotalMs - main.TotalMs > 0.01 * times.TotalMs)
            CodeWarning = $"{100 * (1 - main.TotalMs / times.TotalMs):0}% of the elapsed time isn't shown, because it's in {(times.Files.Count > 1 ? "another file" : "code without line numbers")}.";

        // Stay in place while the user compares calls of the same function.
        if (_codeShown != (function.Function.Id, path)) CodeLineRequested?.Invoke(main.Lines.MaxBy(l => useCpu ? l.Value.TotalCpuMs : l.Value.TotalMs).Key);
        _codeShown = (function.Function.Id, path);

        LineShare Share(LineTime t) => new(
            total > 0 ? (useCpu ? t.SelfCpuMs : t.SelfMs) / total : 0, total > 0 ? (useCpu ? t.TotalCpuMs : t.TotalMs) / total : 0,
            (times.HasCpuTimes ? $"CPU time: {DurationFormat.Format(t.SelfCpuMs)} on the line itself, {DurationFormat.Format(t.TotalCpuMs)} with the functions it called\n" : "")
            + $"Elapsed: {DurationFormat.Format(t.SelfMs)} on the line itself, {DurationFormat.Format(t.TotalMs)} with the functions it called\n"
            + $"{t.Samples:N0} {(t.Samples == 1 ? "sample" : "samples")}{(t.Samples < 20 ? ", so this is a rough estimate" : "")}");

        void Hide(string message)
        {
            (Code, CodeShares, CodeMessage, _codeShown) = (null, null, message, default);
        }
    }

    [RelayCommand]
    private async Task FindSource()
    {
        if (_codeTimes is not { } times || PickSourceFile is null || await PickSourceFile(times.Path) is not { } path) return;
        Source.Learn(times.Path, path);
        RebuildCode();
    }

    [RelayCommand]
    private async Task RefreshLines()
    {
        if (_profile is null || SelectedFunction?.Function is not { } function) return;
        if (SamplyRunner.Find() is not { } samply)
        {
            Error = "Looking up lines needs samply. Install it from github.com/mstange/samply, or set SAMPLY_PATH to its location.";
            return;
        }
        var path = _path;
        IsBusy = true;
        Status = "Looking up names and lines…";
        try
        {
            await ProfileLoader.RefreshNamesAsync(samply, path);
            if (path != _path) return; // Another recording is shown by now.
            await OpenAsync(path, reload: true);
            SelectedFunction = _allFunctions.FirstOrDefault(f => (f.Name, f.Module) == (function.Name, function.Module));
            ViewIndex = CodeTab;
            if (CanRefreshLines) Error = "The line numbers couldn't be looked up, because the program was moved or has changed since the recording.";
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or HttpRequestException or IOException or Win32Exception or UnauthorizedAccessException)
        {
            Error = $"Couldn't look up the line numbers. {e.Message}";
            Status = Describe(_profile);
        }
        finally { IsBusy = false; }
    }

    /// <summary>Opens the source file in the chosen editor.</summary>
    public void OpenInEditor(int line)
    {
        if (_codePath is not { } path || Editor is not { } editor) return;
        try { editor.Open(path, line); }
        catch (Exception e) when (e is Win32Exception or IOException) { Error = $"Couldn't start {editor.Name}. {e.Message}"; }
    }
}
