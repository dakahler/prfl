using System.Diagnostics;
using System.Globalization;
using System.Text;
using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

/// <param name="TotalMs">Time in the selected range. The average and maximum use the full duration of each call.</param>
/// <param name="Change">The difference with another recording, or null if there's none to compare with.</param>
public sealed record FunctionRow(FunctionInfo Function, int Calls, double TotalMs, double AverageMs, double MaxMs, FunctionChange? Change = null)
{
    public string Name => Function.Name;
    public string Module => Function.Module;
    public string Total => DurationFormat.Format(TotalMs);
    public string Average => DurationFormat.Format(AverageMs);
    public string Max => DurationFormat.Format(MaxMs);
    public double ChangeShare => Change?.Relative(AverageMs) ?? 0;
    public string ChangeText => Change is null ? "" : MainViewModel.ShowChange(ChangeShare);
    public double DifferenceMs => Change is { IsNew: false } c ? c.DifferenceMs : -1;
    public string AverageBefore => Change is { IsNew: false } c ? DurationFormat.Format(c.AverageMs) : "–";
    public string Difference => Change is { IsNew: false } c ? DurationFormat.Format(c.DifferenceMs) : "";
}

public sealed class CallRow(Call call, string thread, bool isPartial = false)
{
    public Call Call => call;
    public double StartMs => call.StartMs;
    public double DurationMs => call.DurationMs;
    public double CpuMs => call.CpuMs ?? -1;
    public int Samples => call.Samples;
    public string Thread => thread;
    public string Start => $"{call.StartMs / 1000:0.0000} s";
    public string Duration => DurationFormat.Format(call.DurationMs);
    public string Cpu => call.CpuMs is { } cpu ? DurationFormat.Format(cpu) : "";
    public string Note => (call.IsTruncated, call.IsRecursive) switch
    {
        (true, _) => "Cut off by recording",
        _ when isPartial => "Partly outside range",
        (_, true) => "Recursive",
        _ => "",
    };
}

public sealed record ThreadChoice(string Name, int? ThreadId)
{
    public override string ToString() => Name;
}

public sealed partial class MainViewModel(RecentRecordings? recent = null, SourceSettings? source = null, SavedViews? views = null, AppSettings? settings = null) : ObservableObject
{
    /// <summary>Recordings that were recorded, opened or saved lately. Kept only in memory unless one is passed in.</summary>
    public RecentRecordings Recent { get; } = recent ?? new RecentRecordings();

    private const int MaxBins = 200;
    private Profile? _profile;
    private string _path = "";
    private List<FunctionRow> _allFunctions = [];
    private double[] _durations = [];
    private IRecording? _recording;
    private bool _stopEndsProgram;
    private int _stopRequests;
    private bool _loading;

    /// <summary>
    /// What the user last chose. Changing a filter can hide it, and changing the filter back shows it again,
    /// unless they chose something else in between.
    /// </summary>
    private sealed record Choice(FunctionInfo? Function = null, Call? Call = null, DurationRange? Range = null, DurationRange? Zoom = null)
    {
        // A range or zoom only makes sense for the calls it was chosen from.
        public (ThreadChoice? Thread, bool Recursive, DurationRange? Time) Filter { get; init; }
    }

    private Choice _choice = new();
    private bool _restoring;
    /// <summary>The lists are being rebuilt, and what was selected is being selected again.</summary>
    public bool IsReselecting => _restoring;

    [ObservableProperty] private string _title = "prfl";
    [ObservableProperty] private string _status = "No recording open.";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<FunctionRow> _functions = [];
    [ObservableProperty] private IReadOnlyList<ThreadChoice> _threads = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShownThreadId))] private ThreadChoice? _selectedThread;
    [ObservableProperty] private IReadOnlyList<CallRow> _calls = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TimelineNote))] private CallRow? _selectedCall;
    /// <summary>The selected function's calls, including those outside the selected range of durations.</summary>
    [ObservableProperty] private IReadOnlyList<CallRow> _allCalls = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeightText))] [NotifyCanExecuteChangedFor(nameof(FitHeightCommand))]
    private Histogram? _histogram;
    /// <summary>How much of the tallest bar fits in the histogram. It only changes when asked, because bars that keep changing height are confusing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeightText))] [NotifyCanExecuteChangedFor(nameof(FitHeightCommand))]
    private double _heightShare = 1;
    [ObservableProperty] private DurationRange? _range;
    /// <summary>The range of durations the histogram is zoomed to, or null to show everything.</summary>
    [ObservableProperty] private DurationRange? _zoom;
    [ObservableProperty] private string? _zoomNote;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ScaleIndex))] private bool _logScale;
    [ObservableProperty] private bool _includeRecursive;
    [ObservableProperty] private DurationStats? _stats;
    [ObservableProperty] private string? _hint;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SaveAsCommand))] private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFunction), nameof(GridSelection), nameof(SelectedFunctionId), nameof(TimelineNote), nameof(ExportTip))]
    private FunctionRow? _selectedFunction;

    /// <summary>A recording is in progress, or its result is being loaded. Another can't start until that's done.</summary>
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private bool _canStop;

    /// <summary>The recording in progress. Stays until its result has been loaded.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsWorkspace))] private LiveRecording? _live;

    /// <summary>
    /// The selected row in the function list. The list clears its selection when a search hides the row,
    /// which must not clear the charts.
    /// </summary>
    public FunctionRow? GridSelection
    {
        get => SelectedFunction is { } f && Functions.Contains(f) ? f : null;
        set { if (value is not null) SelectedFunction = value; }
    }

    /// <summary>The choice in the histogram's scale list: 0 for linear, 1 for logarithmic.</summary>
    public int ScaleIndex { get => LogScale ? 1 : 0; set => LogScale = value == 1; }

    public bool HasFunction => SelectedFunction is not null;
    public bool HasProfile => _profile is not null;
    /// <summary>Another recording can be looked at in the meantime, but without one there's nothing to show.</summary>
    public bool ShowsWorkspace => Live is not { FillsWindow: true };
    public string StatCount => Stats is { } s ? s.Count.ToString("N0") : HasFunction ? "0" : "–";
    public string StatTotal => Stats is null ? "–" : DurationFormat.Format(Calls.Sum(c => TimeInRange(c.Call)));
    public string StatMean => Show(s => s.Mean);
    public string StatMedian => Show(s => s.Median);
    public string StatP90 => Show(s => s.P90);
    public string StatP99 => Show(s => s.P99);
    public string StatMin => Show(s => s.Min);
    public string StatMax => Show(s => s.Max);
    public string StatStdDev => Show(s => s.StdDev);
    public string RangeText => Range is not { } r ? "All calls"
        : double.IsPositiveInfinity(r.ToMs) ? $"Calls of {DurationFormat.Format(r.FromMs)} or more"
        : $"Calls from {DurationFormat.Format(r.FromMs)} to {DurationFormat.Format(r.ToMs)}";

    /// <summary>Where new recordings are saved, unless the user chose another folder.</summary>
    public static string RecordingsFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "prfl", "Recordings");

    /// <summary>Copies of Mac apps that can be profiled.</summary>
    public static string CopiesFolder { get; } = Path.Combine(Path.GetDirectoryName(RecordingsFolder)!, "Copies");

    /// <summary>Asks where to save a copy of the recording, given its current name. Set by the window.</summary>
    public Func<string, Task<string?>>? PickSavePath { get; set; }

    /// <summary>Asks where to save an export. Set by the window.</summary>
    public Func<string, Task<string?>>? PickExportPath { get; set; }

    private string Show(Func<DurationStats, double> pick) => Stats is { } s ? DurationFormat.Format(pick(s)) : "–";

    /// <summary>Opens a recording, or imports a profile from another tool.</summary>
    public Task OpenOrImportAsync(string path) => ProfileLoader.NeedsImport(path) ? ImportAsync(path) : OpenAsync(path);

    /// <summary>Makes a recording from a profile that another tool saved, and opens it.</summary>
    public async Task ImportAsync(string path)
    {
        Error = null;
        IsBusy = true;
        var oldStatus = Status;
        Status = $"Importing {Path.GetFileName(path)}…";
        var progress = new Progress<string>(text => { if (IsBusy) Status = text; });
        ImportedProfile imported;
        try { imported = await Task.Run(() => ProfileLoader.ImportAsync(path, SaveFolder, SamplyRunner.Find(), progress)); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Error = $"Couldn't import {Path.GetFileName(path)}. {e.Message}";
            Status = oldStatus;
            return;
        }
        finally { IsBusy = false; }

        if (await OpenAsync(imported.Path, saveSystemNames: true) && _profile is { } profile)
            Error = imported.Warning ?? (profile.IsMostlyUnnamed ? imported.NoNamesHelp : Error);
    }

    /// <summary>Opens a recording in a new tab, or shows its tab if it's open already.</summary>
    /// <param name="reload">Reads it again even if it's open.</param>
    /// <param name="into">A tab to use for it instead of a new one.</param>
    /// <returns>Whether it was opened. If not, <see cref="Error"/> says why.</returns>
    public async Task<bool> OpenAsync(string path, bool isNewRecording = false, bool saveSystemNames = false, bool reload = false, RecordingTab? into = null, bool isReopened = false)
    {
        path = ProfileLoader.ProfileFor(path);
        Error = null;
        // Without names, look again: the file with them may have been added since.
        if (!reload && FindTab(path) is { } open && open.Modified == File.GetLastWriteTimeUtc(path) && open.Profile.IsSymbolicated)
        {
            SelectedTab = open;
            Recent.Add(path);
            return true;
        }
        IsBusy = true;
        Status = $"Loading {Path.GetFileName(path)}…";
        try
        {
            var modified = File.GetLastWriteTimeUtc(path);
            var profile = await ProfileLoader.LoadAsync(path, isNewRecording || saveSystemNames);
            var (loops, summary) = await Task.Run(() => (LoopFinder.Find(profile), ProfileSummary.Build(profile)));
            var name = await Task.Run(() => SavedViews.NameFor(path));
            var baseline = await LoadSavedBaselineAsync(profile, name);
            // This may be a recording that's already open, and its view may have changed in the meantime.
            LeaveTab();
            var tab = FindTab(path) ?? (into is not null && Tabs.Contains(into) ? into : null)
                ?? new RecordingTab(path) { Profile = profile, Loops = loops, Summary = summary, ViewName = name, Modified = modified };
            (tab.Path, tab.Profile, tab.Loops, tab.Summary, tab.ViewName, tab.Modified) = (path, profile, loops, summary, name, modified);
            tab.Comparison = baseline;
            tab.View = Views.Load<RecordingView>(name);
            tab.Error = profile.IsSymbolicated ? null : "This recording has no function names. If it came from somewhere else, put its .syms.json file next to it.";
            // What was shown has been saved, and the tab may have another recording now.
            _tab = null;
            ShowTab(tab);
            // Make room for a recording that was opened while making another.
            if (!isNewRecording && Live is { FillsWindow: true } live)
            {
                live.FillsWindow = false;
                OnPropertyChanged(nameof(ShowsWorkspace));
            }
            // Starting the app doesn't make a recording more recent.
            if (!isReopened) Recent.Add(path);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            var isMissing = e is FileNotFoundException or DirectoryNotFoundException;
            if (isMissing) Recent.Remove(path);
            Error = $"Couldn't open {Path.GetFileName(path)}. {(isMissing ? "It was moved or deleted." : e.Message)}";
            Status = _profile is null ? "No recording open." : Describe(_profile);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Shows a recording with nothing selected, or the start page if there's none.</summary>
    private void SetProfile(RecordingTab? tab)
    {
        var profile = tab?.Profile;
        // Functions are numbered differently in each recording.
        SelectedFunction = null;
        _choice = new();
        _profile = profile;
        _loading = true;
        SetPath(tab?.Path ?? "");
        Status = profile is null ? "No recording open." : Describe(profile);
        Error = tab?.Error;
        Threads = profile is null ? [] : [new ThreadChoice("All threads", null),
            .. profile.Threads.OrderByDescending(t => t.SampleCount).Select(t => new ThreadChoice(t.Display, t.Id))];
        SelectedThread = Threads.FirstOrDefault();
        Search = "";
        TimelineRange = null;
        _loading = false;
        // Nothing is selected yet, so the histogram would be empty.
        TimelineView = null;
        SetBaseline(tab?.Comparison);
        PossibleLoops = tab?.Loops ?? [];
        Loop = PossibleLoops.FirstOrDefault();
        _summary = tab?.Summary;
        // Otherwise, restoring the view does these. They take a while for large recordings.
        var isNew = tab?.View is null;
        if (isNew) ShowSummary();
        ViewIndex = TimelineTab;
        OnPropertyChanged(nameof(HasProfile));
        foreach (var name in (string[])[nameof(KnowsOwnCode), nameof(HidesLibraries), nameof(ShowsAllHotSpots), nameof(JustMyCodeTip)]) OnPropertyChanged(name);
        OnPropertyChanged(nameof(Profile));
        ViewTimelineCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        SaveAsCommand.NotifyCanExecuteChanged();
        if (profile is null) (_allFunctions, Functions) = ([], []);
        else if (isNew) RebuildFunctions();
    }

    private void SetPath(string path)
    {
        _path = path;
        OnPropertyChanged(nameof(OwnName));
        Title = path.Length == 0 ? "prfl" : $"{Path.GetFileName(path)} – prfl";
    }

    private bool CanSave => HasProfile && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAs()
    {
        if (_tab is not { } tab || PickSavePath is null || await PickSavePath(Path.GetFileName(tab.Path)) is not { } destination) return;
        Error = null;
        IsBusy = true;
        try
        {
            await ProfileLoader.SaveCopyAsync(tab.Path, destination);
            // If the file that was replaced is open too, its tab would show something that no longer exists.
            if (FindTab(destination) is { } replaced && replaced != tab) CloseTab(replaced);
            tab.Path = destination;
            tab.Modified = File.GetLastWriteTimeUtc(destination);
            if (tab == _tab) SetPath(destination);
            Recent.Add(destination);
            Status = $"Saved to {destination}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Error = $"Couldn't save the recording. {e.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string Describe(Profile p) =>
        $"{p.SampleCount:N0} samples, {p.Threads.Count:N0} {(p.Threads.Count == 1 ? "thread" : "threads")}, one sample every {DurationFormat.Format(p.IntervalMs)}";

    private bool Includes(Call c) =>
        (SelectedThread?.ThreadId is not { } thread || c.ThreadId == thread) && (IncludeRecursive || !c.IsRecursive)
        && (TimelineRange is not { } range || range.ToTime().Includes(c));

    private void RebuildFunctions()
    {
        if (_profile is null || _loading) return;
        _allFunctions = [];
        var baselineCalls = BaselineCalls();
        foreach (var function in _profile.Functions)
        {
            if (RowOf(function, _profile.CallsByFunction[function.Id].Where(Includes), baselineCalls) is { } row) _allFunctions.Add(row);
        }
        _allFunctions.Sort((a, b) => b.TotalMs.CompareTo(a.TotalMs));
        _restoring = true;
        try
        {
            FilterFunctions(_choice.Function?.Id);
            if (SelectedFunction is not null)
            {
                if (_choice.Filter == (SelectedThread, IncludeRecursive, TimelineRange)) (Zoom, Range) = (_choice.Zoom, _choice.Range);
                if (_choice.Call is { } call) SelectedCall = Calls.FirstOrDefault(c => c.Call == call);
            }
        }
        finally { _restoring = false; }
        NotifyHidden();
    }

    private FunctionRow? RowOf(FunctionInfo function, IEnumerable<Call> calls, Func<FunctionInfo, double[]>? baselineCalls)
    {
        var durations = new List<double>();
        double total = 0;
        foreach (var c in calls)
        {
            durations.Add(c.DurationMs);
            total += TimeInRange(c);
        }
        if (durations.Count == 0) return null;
        FunctionChange? change = null;
        if (baselineCalls?.Invoke(function) is { } before)
            change = new FunctionChange(before, before.Length == 0 ? 0 : before.Average(), ProfileComparison.Difference(durations, before));
        return new FunctionRow(function, durations.Count, total, durations.Average(), durations.Max(), change);
    }

    /// <summary>The name of the chosen function, if it has no calls in the selected thread and time range.</summary>
    public string? HiddenFunction => SelectedFunction is null ? _choice.Function?.Name : null;
    public bool ShowsSelectHint => !HasFunction && HiddenFunction is null;

    public string HiddenReason => " has no calls in this " + (TimelineRange is null ? "thread" : SelectedThread?.ThreadId is null ? "time range" : "thread and time range");

    /// <summary>Returns to the thread where the hidden function was chosen, and shows the whole recording if the time range hides it.</summary>
    [RelayCommand]
    private void SwitchBack()
    {
        SelectedThread = _choice.Filter.Thread;
        if (HiddenFunction is not null) TimelineRange = null;
    }

    private void Remember(Choice choice)
    {
        if (!_restoring) _choice = choice with { Filter = (SelectedThread, IncludeRecursive, TimelineRange) };
    }

    private void FilterFunctions(int? selectedId)
    {
        var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Functions = [.. _allFunctions.Where(f => (!HidesLibraries || _profile!.IsOwnCode[f.Function.Id]) && words.All(w =>
            f.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || f.Module.Contains(w, StringComparison.OrdinalIgnoreCase)))];
        // Keep the charts on the chosen function while searching or hiding libraries, even if that hides its row.
        var match = Functions.FirstOrDefault(f => f.Function.Id == selectedId)
                    ?? _allFunctions.FirstOrDefault(f => f.Function.Id == selectedId);
        SelectedFunction = match;
        OnPropertyChanged(nameof(GridSelection));
        if (match is null) RebuildCalls();
    }

    private void RebuildCalls()
    {
        var calls = new List<CallRow>();
        if (_profile is not null && SelectedFunction is { } f)
            foreach (var c in _profile.CallsByFunction[f.Function.Id])
                if (Includes(c)) calls.Add(new CallRow(c, _profile.Threads[c.ThreadId].Display, TimeInRange(c) < c.DurationMs - 1e-6));
        _durations = [.. calls.Select(c => c.DurationMs)];
        _baselineDurations = SelectedFunction?.Change?.Baseline;
        OnPropertyChanged(nameof(CompareNote));
        AllCalls = calls;
        Hint = BuildHint();
        Zoom = null;
        Range = null;
        RebuildHistogram();
        ApplyRange();
    }

    /// <summary>The time between samples. When comparing, the longest, because both recordings share their bars.</summary>
    private double ResolutionMs => Math.Max(_profile!.IntervalMs, _comparison?.Baseline.IntervalMs ?? 0);

    private void RebuildHistogram()
    {
        Histogram = _profile is null ? null
            : Histogram.Build(_durations, MaxBins, LogScale, ResolutionMs, Zoom is { } z ? (z.FromMs, z.ToMs) : null, _baselineDurations);
        ZoomNote = Histogram is { IsZoomed: true } h && h.BinWidth < 0.999 * ResolutionMs
            ? $"Bars are narrower than the time between samples ({DurationFormat.Format(ResolutionMs)}), so small differences between them aren't reliable."
            : null;
    }

    private void ApplyRange()
    {
        Calls = Range is { } r ? [.. AllCalls.Where(c => r.Contains(c.DurationMs))] : AllCalls;
        _baselineStats = _baselineDurations is { } before ? DurationStats.From(before.Where(d => Range?.Contains(d) != false)) : null;
        Stats = DurationStats.From(Calls.Select(c => c.DurationMs));
        if (SelectedCall is not null && !Calls.Contains(SelectedCall)) SelectedCall = null;
        OnPropertyChanged(nameof(RangeText));
        OnPropertyChanged(nameof(StatItems));
        OnPropertyChanged(nameof(StatTotal));
        RebuildStack();
    }

    private string? BuildHint()
    {
        if (_profile is null || AllCalls.Count == 0) return null;
        var brief = AllCalls.Count(c => c.Samples <= 2 && c.DurationMs <= 3 * _profile.IntervalMs);
        return brief * 2 > AllCalls.Count
            ? $"Most of these calls were seen in only one or two samples. Calls shorter than {DurationFormat.Format(_profile.IntervalMs)} are often missed, so the real count is probably higher and typical durations shorter."
            : null;
    }

    partial void OnSearchChanged(string value) { if (!_loading) FilterFunctions(SelectedFunction?.Function.Id); }
    partial void OnSelectedThreadChanged(ThreadChoice? value) => RebuildFunctions();
    partial void OnIncludeRecursiveChanged(bool value) => RebuildFunctions();
    partial void OnSelectedFunctionChanged(FunctionRow? value)
    {
        // Choosing a function by name shows its histogram, unless the timeline or its code is open. Those follow the
        // selection. Changing a filter or clicking in the timeline doesn't show anything else.
        var isChosen = value is not null && !_restoring && !_pickingInTimeline;
        if (isChosen && !ShowsCode && !ShowsTimeline) ViewIndex = HistogramTab;
        var before = SelectedCall?.Call;
        Remember(new Choice(value?.Function));
        NotifyHidden();
        RebuildCalls();
        if (isChosen && ShowsTimeline) SelectCallNear(before);
    }

    private void NotifyHidden()
    {
        OnPropertyChanged(nameof(HiddenFunction));
        OnPropertyChanged(nameof(HiddenReason));
        OnPropertyChanged(nameof(ShowsSelectHint));
    }

    partial void OnLogScaleChanged(bool value)
    {
        HeightShare = 1;
        RebuildHistogram();
    }

    partial void OnSelectedCallChanged(CallRow? value)
    {
        if (_sorting) return;
        Remember(_choice with { Call = value?.Call, Range = Range, Zoom = Zoom });
        RebuildStack();
        if (value is null || Histogram is not { } histogram || histogram.IsInView(value.DurationMs)) return;
        Zoom = histogram.ViewAround(value.DurationMs, _durations) is { } view ? new DurationRange(view.From, view.To) : null;
    }

    partial void OnZoomChanged(DurationRange? value)
    {
        Remember(_choice with { Range = Range, Zoom = value });
        if (value is null) HeightShare = 1;
        RebuildHistogram();
    }

    partial void OnRangeChanged(DurationRange? value)
    {
        Remember(_choice with { Call = SelectedCall?.Call, Range = value, Zoom = Zoom });
        ApplyRange();
    }

    partial void OnStatsChanged(DurationStats? value)
    {
        foreach (var name in (string[])[nameof(StatCount), nameof(StatTotal), nameof(StatMean), nameof(StatMedian),
                     nameof(StatP90), nameof(StatP99), nameof(StatMin), nameof(StatMax), nameof(StatStdDev)])
            OnPropertyChanged(name);
    }

    /// <summary>The last recording that was started. Completes when its result has been loaded, or it has failed. False if it failed.</summary>
    public Task<bool> Recording { get; private set; } = Task.FromResult(false);

    public Task RecordAsync(RecordingOptions options) => IsRecording ? Recording : Recording = RecordNowAsync(options);

    private async Task<bool> RecordNowAsync(RecordingOptions options)
    {
        Error = null;
        if (SamplyRunner.Find() is not { } samply)
        {
            Error = "Couldn't find samply. Install it from github.com/mstange/samply, or set SAMPLY_PATH to its location.";
            return false;
        }
        try { Directory.CreateDirectory(SaveFolder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Error = $"Couldn't use the recordings folder, {SaveFolder}. {e.Message} You can choose another one in the settings.";
            return false;
        }
        using var watching = new CancellationTokenSource();
        try
        {
            var name = options.Program is { } program ? Path.GetFileNameWithoutExtension(program) : options.AttachName ?? $"pid-{options.AttachPid}";
            var fileName = string.Join('_', name.Split(Path.GetInvalidFileNameChars()));
            var output = Path.Combine(SaveFolder, $"{fileName}-{DateTime.Now:yyyyMMdd-HHmmss}{ProfileLoader.Extension}");
            var live = new LiveRecording(name) { FillsWindow = !HasProfile, Duration = options.Duration };
            _recording = Recorder.Start(samply, options, output, new Progress<string>(text => live.Status = text));
            IsRecording = CanStop = true;
            _stopRequests = 0;
            Live = live;
            // After a wait, prfl attaches to the program, although it also started it.
            var isAttached = options.AttachPid is not null || options.Delay > TimeSpan.Zero;
            _stopEndsProgram = !isAttached && !OperatingSystem.IsWindows();
            _ = WatchAsync(live, _recording, withChildren: !isAttached, watching.Token);
            if (options.Duration is { } length) _ = StopAfterAsync(live, _recording, length, watching.Token);
            var saved = await _recording.WaitAsync();
            CanStop = false;
            live.HasEnded = true;
            live.Status = "Loading the recording…";
            var warning = _recording.Warning;
            var isOpen = await OpenAsync(saved, isNewRecording: true);
            var problems = new List<string>();
            if (!isOpen) problems.Add(Error!);
            if (warning is not null) problems.Add(warning);
            if (isOpen && _profile is { } profile)
            {
                if (profile.LacksSamples)
                    problems.Add("This recording has far fewer samples than it should, so most calls are missing. This happens in virtual machines that don't support sampling.");
                // Without any names at all, looking them up failed, and the warning says why.
                if (profile.IsProgramUnnamed && (profile.IsSymbolicated || warning is null))
                    problems.Add($"No function names were found for {name}, so its functions show as addresses. Build it with debug information, and record it without moving or stripping it afterwards.");
            }
            if (problems.Count > 0) Error = string.Join("\n", problems);
            return true;
        }
        // The user stopped it before it started, so there's nothing to say or save.
        catch (OperationCanceledException) { return true; }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Error = $"Recording failed. {e.Message}";
            return false;
        }
        finally
        {
            watching.Cancel();
            IsRecording = CanStop = false;
            _recording = null;
            Live = null;
        }
    }

    private async Task StopAfterAsync(LiveRecording live, IRecording recording, TimeSpan duration, CancellationToken cancel)
    {
        try
        {
            await recording.Started.WaitAsync(cancel);
            await Task.Delay(duration, cancel);
        }
        catch (OperationCanceledException) { return; }
        // Stopping twice would insist that the program quits.
        if (!live.HasEnded && _stopRequests == 0) Stop();
    }

    private async Task WatchAsync(LiveRecording live, IRecording recording, bool withChildren, CancellationToken cancel)
    {
        if (!await live.WatchAsync(recording, withChildren, cancel) || live.HasEnded) return;
        live.HasEnded = true;
        if (!OperatingSystem.IsWindows()) live.Status = "Finishing the recording…"; // On Windows, the recording says so itself.
    }

    [RelayCommand]
    private void Stop()
    {
        _recording?.Stop();
        if (Live is not { } live) return;
        if (!_stopEndsProgram)
        {
            live.HasEnded = true;
            live.Status = live.IsWaiting ? "Canceling…" : "Finishing the recording…";
            return;
        }
        // A program that's asked to quit is recorded until it does. It may ignore that, or ask the user something first.
        _stopRequests++;
        live.Status = $"Waiting for {live.Name} to quit. If it doesn't, choose Stop recording again to {(_stopRequests == 1 ? "insist" : "force it")}.";
    }

    [RelayCommand]
    private void DismissError() => Error = null;

    [RelayCommand]
    private void ClearRange() => Range = null;

    [RelayCommand]
    private void ZoomToRange()
    {
        if (Range is { } r) Zoom = r;
    }

    [RelayCommand]
    private void ResetZoom() => Zoom = null;

    /// <summary>The height of the tallest bar in view, compared to the tallest of all.</summary>
    private double FittingShare => Histogram is { } h && h.TallestInView is > 0 and var tallest ? tallest / h.TallestHeight : 1;
    private bool IsFitted => HeightShare < 1 && Math.Abs(HeightShare - FittingShare) < 1e-9;
    public string HeightText => IsFitted ? "Full height" : "Fit height";
    private bool CanFitHeight => HeightShare < 1 || FittingShare < 1;

    /// <summary>Makes the bars in view as tall as possible. If they are already, goes back to the usual height.</summary>
    [RelayCommand(CanExecute = nameof(CanFitHeight))]
    private void FitHeight() => HeightShare = IsFitted ? 1 : FittingShare;

    [RelayCommand(CanExecute = nameof(HasProfile))]
    private void ViewTimeline()
    {
        if (SamplyRunner.Find() is not { } samply)
        {
            Error = "Firefox Profiler needs samply to open the recording. Install it from github.com/mstange/samply.";
            return;
        }
        CloseTimeline();
        _timeline = Process.Start(new ProcessStartInfo(samply) { ArgumentList = { "load", _path }, CreateNoWindow = true });
    }

    private Process? _timeline;

    /// <summary>Stops the local server that samply uses to show the timeline.</summary>
    public void CloseTimeline()
    {
        if (_timeline is { HasExited: false }) _timeline.Kill();
        _timeline?.Dispose();
        _timeline = null;
    }

    public string ExportTip => HasFunction ? "Save the calls in the list below the charts." : "Save the list of functions. To save individual calls, select a function first.";

    /// <summary>Saves the selected function's calls, or the list of functions if none is selected.</summary>
    [RelayCommand(CanExecute = nameof(HasProfile))]
    private async Task Export()
    {
        var (csv, name, what) = SelectedFunction is { } function
            ? (ToCsv(function.Name, Calls), "calls.csv", $"{Calls.Count:N0} {(Calls.Count == 1 ? "call" : "calls")}")
            : (ToCsv(Functions), "functions.csv", $"{Functions.Count:N0} {(Functions.Count == 1 ? "function" : "functions")}");
        if (PickExportPath is null || await PickExportPath(name) is not { } path) return;
        try
        {
            await File.WriteAllTextAsync(path, csv);
            Status = $"Exported {what} to {Path.GetFileName(path)}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Error = $"Couldn't export the file. {e.Message}";
        }
    }

    public static string ToCsv(IEnumerable<FunctionRow> functions)
    {
        var rows = functions.ToList();
        var compares = rows.Exists(f => f.Change is not null);
        var csv = new StringBuilder("function,module,calls,total_ms,average_ms,longest_ms" + (compares ? ",baseline_calls,baseline_average_ms,difference_ms" : "") + "\n");
        foreach (var f in rows)
        {
            csv.Append(CultureInfo.InvariantCulture,
                $"{Quote(f.Name)},{Quote(f.Module)},{f.Calls},{f.TotalMs:0.####},{f.AverageMs:0.####},{f.MaxMs:0.####}");
            if (f.Change is { IsNew: false } c) csv.Append(CultureInfo.InvariantCulture, $",{c.Baseline.Length},{c.AverageMs:0.####},{c.DifferenceMs:0.####}");
            else if (compares) csv.Append(",0,,");
            csv.Append('\n');
        }
        return csv.ToString();
    }

    public static string ToCsv(string function, IEnumerable<CallRow> calls)
    {
        var csv = new StringBuilder("function,start_ms,duration_ms,cpu_ms,samples,thread,note\n");
        foreach (var c in calls)
            csv.Append(CultureInfo.InvariantCulture,
                $"{Quote(function)},{c.StartMs:0.####},{c.DurationMs:0.####},{(c.CpuMs < 0 ? "" : c.CpuMs.ToString("0.####", CultureInfo.InvariantCulture))},{c.Samples},{Quote(c.Thread)},{Quote(c.Note)}\n");
        return csv.ToString();
    }

    private static string Quote(string s) => $"\"{s.Replace("\"", "\"\"")}\"";
}
