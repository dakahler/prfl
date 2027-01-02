using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Prfl.App;
using Prfl.Core;
using Xunit;

namespace Prfl.Tests;

public static class TestAppBuilder
{
    static TestAppBuilder() => HistogramChart.IsAnimated = false;

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>()
        .UseSkia().UseHarfBuzz().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Drives the real window on a small hand-made profile. Set PRFL_SCREENSHOTS to a folder to save images.</summary>
public class UiTests
{
    // Shared and never disposed: disposing it from a test deadlocks, because the test resumes on its UI thread.
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder)));

    // "main" calls "work", by default five times, taking 2, 2, 2, 2 and 20 samples at 1 ms, with "other" in between.
    private static string WriteProfile(string folder, int[]? lengths = null)
    {
        List<int> stacks = [0];
        foreach (var length in lengths ?? [2, 2, 2, 2, 20])
        {
            stacks.AddRange(Enumerable.Repeat(1, length));
            stacks.AddRange([2, 2]);
        }
        var path = Path.Combine(folder, "tiny.prfl");
        File.WriteAllText(path, $$$"""
            {"meta":{"interval":1,"symbolicated":true,"sampleUnits":{"threadCPUDelta":"µs"}},"libs":[],
             "threads":[{"name":"main","processName":"tiny","pid":"1","tid":2,
               "samples":{"stack":[{{{string.Join(',', stacks)}}}],"time":[{{{string.Join(',', stacks.Select((_, i) => i))}}}],
                          "threadCPUDelta":[{{{string.Join(',', stacks.Select(_ => 1000))}}}]},
               "stackTable":{"prefix":[null,0,0],"frame":[0,1,2]},
               "frameTable":{"address":[-1,-1,-1],"inlineDepth":[0,0,0],"func":[0,1,2]},
               "funcTable":{"name":[0,1,2],"resource":[-1,-1,-1]},
               "resourceTable":{"lib":[]},"stringArray":["main","work","other"]}]}
            """);
        return path;
    }

    private static async Task InApp(Func<MainWindow, Task> test, string? profile = null, int[]? lengths = null)
    {
        await Session.Value.Dispatch(async () =>
        {
            var window = new MainWindow();
            if (Environment.GetEnvironmentVariable("PRFL_FONT") is { } font) window.FontFamily = new Avalonia.Media.FontFamily(font);
            window.Show();
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                await window.ViewModel.OpenAsync(profile ?? WriteProfile(folder.FullName, lengths));
                Dispatcher.UIThread.RunJobs();
                await test(window);
            }
            finally
            {
                window.Close();
                folder.Delete(true);
            }
            return true;
        }, TestContext.Current.CancellationToken);
    }

    /// <summary>Selects a function and shows its histogram, unless its code is open.</summary>
    private static void Pick(MainWindow window, string function)
    {
        if (window.ViewModel.ShowsTimeline) window.ViewModel.ViewIndex = MainViewModel.HistogramTab;
        window.ViewModel.SelectedFunction = window.ViewModel.Functions.Single(f => f.Name == function);
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveScreenshot(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        if (Environment.GetEnvironmentVariable("PRFL_SCREENSHOTS") is { } folder)
            window.CaptureRenderedFrame()!.Save(Path.Combine(folder, name), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recording_shows_how_busy_the_program_is(bool stop)
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        Assert.SkipWhen(workload is null || Prfl.Core.SamplyRunner.Find() is null || OperatingSystem.IsWindows(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        await Session.Value.Dispatch(async () =>
        {
            var window = new MainWindow();
            var vm = window.ViewModel;
            var folder = Directory.CreateTempSubdirectory();
            vm.SaveFolder = folder.FullName;
            window.Show();
            try
            {
                var recording = vm.RecordAsync(new() { Program = workload, Arguments = stop ? "" : "quick" });
                var live = vm.Live!;
                Assert.False(vm.ShowsWorkspace);
                // The other case is the program ending by itself.
                if (stop)
                {
                    while (live.Points.Count < 5 && !recording.IsCompleted) await Task.Delay(50);
                    Assert.NotEqual("0:00", live.Clock);
                    Assert.Equal("1", live.Threads);
                    Assert.False(live.HasEnded);
                    SaveScreenshot(window, "live.png");
                    var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "StopButton");
                    Assert.True(button.IsEffectivelyVisible);
                    button.Command!.Execute(null);
                }
                await recording;
                Assert.Null(vm.Error);
                Assert.True(live.HasEnded);
                Assert.Null(vm.Live);
                Assert.True(vm is { HasProfile: true, ShowsWorkspace: true, CanStop: false });
                if (!stop) return true;
                // The samples should agree with what was shown.
                var recorded = vm.Profile!.Samples.Sum(s => s.CpuDeltasMs!.Sum()) / vm.Profile.Samples.Max(s => s.TimesMs[^1] - s.TimesMs[0]);
                Assert.Equal(recorded, double.Parse(live.AverageCpu.TrimEnd('%', ' ', '\u00a0')) / 100, 0.1);
            }
            finally
            {
                window.Close();
                folder.Delete(true);
            }
            return true;
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_recording_can_start_and_stop_by_itself()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        Assert.SkipWhen(workload is null || Prfl.Core.SamplyRunner.Find() is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        await Session.Value.Dispatch(async () =>
        {
            var form = new RecordingForm { Program = workload!, DurationSeconds = 0.5m };
            Assert.Equal((TimeSpan.Zero, TimeSpan.FromSeconds(0.5)), (form.ToOptions().Delay, form.ToOptions().Duration!.Value));
            var folder = Directory.CreateTempSubdirectory();
            var window = new MainWindow();
            var vm = window.ViewModel;
            vm.SaveFolder = folder.FullName;
            window.Show();
            var closed = false;
            window.Closed += (_, _) => closed = true;
            double Length() => vm.Profile!.Samples.Max(s => s.TimesMs[^1] - s.TimesMs[0]);
            try
            {
                await vm.RecordAsync(form.ToOptions());
                Assert.Null(vm.Error);
                Assert.InRange(Length(), 200, 900);

                form.DelaySeconds = 1.5m;
                var recording = vm.RecordAsync(form.ToOptions());
                var live = vm.Live!;
                while (!live.IsWaiting) await Task.Delay(20);
                Assert.Equal(("Starts in", "Cancel"), (live.ClockLabel, live.StopLabel));
                Assert.Contains(live.Clock, new[] { "0:01", "0:02" });
                await Settle();
                SaveScreenshot(window, "waiting.png");
                while (live is { IsWaiting: true }) await Task.Delay(20);
                Assert.Equal(("Time", "Stop recording"), (live.ClockLabel, live.StopLabel));
                await recording;
                Assert.Null(vm.Error);
                Assert.InRange(Length(), 400, 600); // samply would round up to a second.
                Assert.Equal(2, vm.Tabs.Count);

                // Closing the window during the wait has nothing to save, so it doesn't ask.
                form.DelaySeconds = 60;
                recording = vm.RecordAsync(form.ToOptions());
                live = vm.Live!;
                while (!live.IsWaiting) await Task.Delay(20);
                window.Close();
                Assert.Empty(window.OwnedWindows);
                await recording;
                await Settle();
                Assert.True(closed);
                Assert.Null(vm.Error);
                Assert.Equal(2, Directory.GetFiles(folder.FullName, "*.prfl").Length);
            }
            finally
            {
                if (!closed) window.Close();
                folder.Delete(true);
            }
            return true;
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Closing_the_window_asks_to_save_the_recording()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        Assert.SkipWhen(workload is null || Prfl.Core.SamplyRunner.Find() is null || OperatingSystem.IsWindows(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        await Session.Value.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory();
            var window = new MainWindow();
            var vm = window.ViewModel;
            vm.SaveFolder = folder.FullName;
            window.Show();
            var closed = false;
            window.Closed += (_, _) => closed = true;
            try
            {
                var recording = vm.RecordAsync(new() { Program = workload });
                Assert.Same(recording, vm.RecordAsync(new() { Program = workload })); // Only one at a time.
                while (vm.Live is { Points.Count: < 2 }) await Task.Delay(50);

                async Task Answer(bool stop)
                {
                    window.Close();
                    var question = Assert.IsType<StopWindow>(Assert.Single(window.OwnedWindows));
                    await Settle();
                    SaveScreenshot(question, "closing.png");
                    var button = question.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "StopButton" == stop);
                    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Settle();
                }
                await Answer(stop: false);
                Assert.False(closed);
                Assert.True(vm.CanStop);
                await Answer(stop: true);
                await recording;
                await Settle();
                Assert.True(closed);
                Assert.Single(Directory.GetFiles(folder.FullName, "*.prfl"));
                Assert.Single(Directory.GetFiles(folder.FullName, "*.syms.json"));
            }
            finally
            {
                if (!closed) window.Close();
                folder.Delete(true);
            }
            return true;
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task A_damaged_recording_leaves_the_open_one_alone() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "damaged.prfl");
            await File.WriteAllTextAsync(path, """{"meta":{"interval":1},"threads":[null]}""");
            var open = vm.Profile;
            Assert.False(await vm.OpenAsync(path));
            Assert.StartsWith("Couldn't open damaged.prfl.", vm.Error);
            Assert.Same(open, vm.Profile);
            Assert.False(vm.IsBusy);
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task The_open_recording_stays_visible_while_recording() => InApp(window =>
    {
        var vm = window.ViewModel;
        var live = new LiveRecording("a-game");
        vm.Live = live;
        // Two and a half cores, with a dip, for 80 seconds.
        for (var i = 0; i <= 320; i++)
            live.Add(i / 4.0, 0.25, new(TimeSpan.FromSeconds(0.25 * (i is > 200 and < 230 ? 0.3 : 2.5 + 0.3 * Math.Sin(i / 9.0))), 734_000_000, 23));
        Assert.Equal("1:20", live.Clock);
        Assert.Equal("734.0 MB", live.Memory);
        Assert.InRange(live.Points[0].Seconds, 18, 20);
        SaveScreenshot(window, "live-small.png");
        live.FillsWindow = true;
        vm.Live = null;
        vm.Live = live;
        Assert.False(vm.ShowsWorkspace);
        live.HasEnded = true;
        live.Status = "Finding function names…";
        SaveScreenshot(window, "live-full.png");
        live.FillsWindow = live.HasEnded = false;
        vm.Live = null;
        vm.Live = live;
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        SaveScreenshot(window, "live-dark.png");
        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        Assert.True(window.GetVisualDescendants().OfType<DataGrid>().First(g => g.Name == "FunctionGrid").IsEffectivelyVisible);

        live.Add(3661, 0.25, null);
        Assert.Equal("1:01:01", live.Clock);
        Assert.Equal("–", live.Cpu);
        Assert.NotNull(live.Note);
        vm.Live = null;
        return Task.CompletedTask;
    });

    [Fact]
    public Task Selecting_a_function_shows_its_calls() => InApp(window =>
    {
        var vm = window.ViewModel;
        Assert.Null(vm.Error);
        Assert.Equal(["main", "work", "other"], vm.Functions.Select(f => f.Name));
        Pick(window, "work");
        Assert.Equal([2, 2, 2, 2, 20], vm.Calls.Select(c => c.DurationMs));
        Assert.Equal(5, vm.Histogram!.Counts.Sum());
        Assert.Equal("2.00 ms", vm.StatMedian);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_real_game_can_be_explored() => InApp(async window =>
    {
        var vm = window.ViewModel;
        Assert.Null(vm.Error);
        Assert.Equal("-[DoomApp metalDisplayLink:needsUpdate:]", vm.LoopText);
        Assert.Equal("597 times, typically 16.7 ms apart", vm.LoopNote);

        // From a frame in the timeline to its histogram.
        vm.ViewIndex = MainViewModel.TimelineTab;
        var frame = vm.Profile!.CallsByFunction[vm.Functions.Single(f => f.Name == "D_RunFrame").Function.Id][100];
        vm.TimelineView = new(frame.StartMs - 20, frame.StartMs + 40);
        vm.SelectInTimeline(frame);
        SaveScreenshot(window, "doom-timeline.png");
        vm.ViewIndex = MainViewModel.HistogramTab;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("D_RunFrame", vm.SelectedFunction!.Name);
        Assert.Equal(frame, vm.SelectedCall!.Call);
        Assert.Equal("597", vm.StatCount);
        SaveScreenshot(window, "doom-frames.png");

        // The first calls start before 10 s, and the last ones after, which takes more space.
        vm.SelectedCall = vm.Calls[^1];
        for (var i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
        SaveScreenshot(window, "doom-last-frame.png");
        var start = window.FindControl<DataGrid>("CallGrid")!.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == vm.SelectedCall.Start);
        var cell = start.FindAncestorOfType<DataGridCell>()!;
        start.Measure(Size.Infinity);
        Assert.True(start.DesiredSize.Width <= cell.Bounds.Width, $"{start.DesiredSize.Width} doesn't fit in {cell.Bounds.Width}.");

        // Each block in a crowded bar is a call, including those in the top row.
        Pick(window, "R_ColumnLighting");
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        vm.Zoom = new(0.05, 0.3);
        Dispatcher.UIThread.RunJobs();
        double X(double ms) => 64 + vm.Histogram!.PositionOf(ms) * (chart.Bounds.Width - 80);
        // Selecting a call is slow without a screen, so this only clicks the top and bottom rows.
        CallRow? Click(double x, double y)
        {
            var point = chart.TranslatePoint(new Point(x, y), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            return vm.SelectedCall;
        }
        int InRow(double y) => Enumerable.Range(0, 30).Select(i => Click(X(0.065 + i * 0.12 / 30), y)).Distinct().Count();
        var top = 10.0;
        while (Click(X(0.07), top) is null) top += 3;
        int inTopRow = InRow(top), columns = InRow(chart.Bounds.Height - 30);
        Assert.InRange(columns, 2, 20);
        Assert.Equal(237, ((int)Math.Round(237.0 / columns) - 1) * columns + inTopRow);
        SaveScreenshot(window, "doom-blocks.png");

        // The source isn't on this computer, so the Code tab asks for it.
        Pick(window, "D_RunFrame");
        vm.ViewIndex = MainViewModel.CodeTab;
        await Task.Yield();
        Assert.True(vm.CanFindSource);
        Assert.Contains("d_main.c", vm.CodeMessage);
    }, DoomTests.RecordingPath);

    [Fact]
    public Task Choosing_a_function_moves_the_timeline_to_one_of_its_calls() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var timeline = window.GetVisualDescendants().OfType<TimelineChart>().Single();
        var grid = window.FindControl<DataGrid>("FunctionGrid")!;
        Assert.True(vm.ShowsTimeline);
        async Task Click(string name, int times = 1)
        {
            vm.Search = name;
            await Settle();
            var row = grid.GetVisualDescendants().OfType<DataGridRow>().Single(r => r.DataContext is FunctionRow f && f.Name == name);
            var point = row.TranslatePoint(new Point(40, row.Bounds.Height / 2), window)!.Value;
            for (var i = 0; i < times; i++)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            await Settle();
        }
        bool IsInView(Call c) => vm.TimelineView is not { } v || (c.StartMs < v.ToMs && c.StartMs + c.DurationMs > v.FromMs);
        double Width(Call c) => c.DurationMs / (vm.TimelineView is { } v ? v.ToMs - v.FromMs : 16042) * timeline.Bounds.Width;

        // With everything in view, it's the longest call, zoomed in enough to see it.
        await Click("D_RunFrame");
        Assert.True(vm.ShowsTimeline);
        var frame = vm.SelectedCall!.Call;
        Assert.Equal(vm.Calls.Max(c => c.DurationMs), frame.DurationMs);
        Assert.True(IsInView(frame));
        Assert.True(Width(frame) >= 24);
        SaveScreenshot(window, "choose-frame.png");

        // A function that ran during the selected call: the one in the same frame.
        await Click("D_Display");
        var display = vm.SelectedCall!.Call;
        Assert.InRange(display.StartMs, frame.StartMs, frame.StartMs + frame.DurationMs);
        Assert.True(vm.ShowsTimeline && IsInView(display));

        // One that didn't: the nearest to the view.
        vm.SelectedCall = null;
        vm.TimelineView = new(1000, 1010);
        await Click("R_ColumnLighting");
        Assert.Equal(vm.Calls.Min(c => c.StartMs), vm.SelectedCall!.Call.StartMs);
        Assert.True(IsInView(vm.SelectedCall.Call) && Width(vm.SelectedCall.Call) >= 24);
        SaveScreenshot(window, "choose-short.png");

        // Clicking it again goes back to it.
        vm.TimelineView = new(1000, 1010);
        await Task.Delay(600, TestContext.Current.CancellationToken); // Not a double-click.
        await Click("R_ColumnLighting");
        Assert.True(vm.ShowsTimeline && IsInView(vm.SelectedCall.Call));

        await Task.Delay(600, TestContext.Current.CancellationToken);
        await Click("D_RunFrame", times: 2);
        Assert.True(vm.ShowsHistogram);
        // From the other tabs, one click is enough.
        vm.ViewIndex = MainViewModel.SummaryTab;
        await Task.Delay(600, TestContext.Current.CancellationToken);
        await Click("D_Display");
        Assert.True(vm.ShowsHistogram);
    }, DoomTests.RecordingPath);

    [Fact]
    public Task Dragging_on_the_histogram_filters_the_calls() => InApp(window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        Point At(double x) => chart.TranslatePoint(new Point(chart.Bounds.Width * x, chart.Bounds.Height / 2), window)!.Value;
        window.MouseDown(At(0.6), MouseButton.Left);
        window.MouseMove(At(0.98));
        window.MouseUp(At(0.98), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(20, Assert.Single(vm.Calls).DurationMs);
        Assert.Equal("1", vm.StatCount);

        window.MouseDown(At(0.5), MouseButton.Left);
        window.MouseUp(At(0.5), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(5, vm.Calls.Count);

        // A range without any calls would leave all other views empty.
        window.MouseDown(At(0.5), MouseButton.Left);
        window.MouseMove(At(0.6));
        window.MouseUp(At(0.6), MouseButton.Left);
        Assert.Null(vm.Range);
        Assert.Equal(5, vm.Calls.Count);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Dragging_moves_the_histogram_when_zoomed_in(bool compare) => InApp(async window =>
    {
        var vm = window.ViewModel;
        if (compare) await vm.CompareAsync(vm.Profile!.Path);
        Pick(window, "work");
        vm.Zoom = new(4, 10);
        await Settle();
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        var width = chart.Bounds.Width - 80;
        void Drag(double from, double to, double y)
        {
            Point At(double x) => chart.TranslatePoint(new Point(64 + x * width, y), window)!.Value;
            window.MouseDown(At(from), MouseButton.Left);
            window.MouseMove(At((from + to) / 2));
            window.MouseMove(At(to));
            window.MouseUp(At(to), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        Drag(0.8, 0.3, 60);
        Assert.Equal((7, 13), (Math.Round(vm.Zoom!.FromMs, 6), Math.Round(vm.Zoom.ToMs, 6)));
        Assert.Null(vm.Range);
        Assert.Equal(5, vm.Calls.Count);
        // It stops at the end.
        Drag(0.1, 0.9, 60);
        Drag(0.2, 0.95, 60); // Not from the same place, which would be a double-click.
        Assert.Equal(6, vm.Zoom.ToMs - vm.Zoom.FromMs, 6);
        Assert.True(vm.Histogram!.IsInView(2));

        // Dragging along the axis selects, and doesn't move.
        var view = vm.Zoom;
        Drag(0, 0.5, chart.Bounds.Height - 8);
        Assert.Equal(view, vm.Zoom);
        Assert.Equal(4, vm.Calls.Count);
        Assert.Equal(compare ? "was 4" : null, vm.StatItems[0].Before);
        SaveScreenshot(window, $"drag-axis-{compare}.png");
    });

    [Fact]
    public Task Clicking_a_bar_shows_only_its_calls() => InApp(window =>
    {
        // Clicks above the bars, because a click on a block in a bar selects that call.
        var vm = window.ViewModel;
        Pick(window, "work");
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        Assert.Equal(300, vm.Calls.Count);
        var bounds = chart.Bounds;
        void Click(double ms)
        {
            var point = chart.TranslatePoint(new Point(
                64 + vm.Histogram!.PositionOf(ms) * (chart.Bounds.Width - 80), 15), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        Click(2);
        Assert.Equal(200, vm.Calls.Count);
        Assert.All(vm.Calls, c => Assert.Equal(2, c.DurationMs));
        Assert.Equal("200 calls combined", vm.StackNote);
        // The buttons for the selection don't push the chart down, or a double-click would miss.
        Assert.Equal(bounds, chart.Bounds);
        Click(5.3);
        Assert.Equal(100, vm.Calls.Count);
        // A different place in the same bar, far enough away not to count as a double-click.
        Click(4.7);
        Assert.Null(vm.Zoom);
        Assert.Equal(300, vm.Calls.Count);

        // An empty space clears the selection.
        Click(2);
        Assert.Equal(200, vm.Calls.Count);
        Click(3.5);
        Assert.Equal(300, vm.Calls.Count);

        // A double-click zooms in without leaving the other calls hidden.
        Click(2);
        Click(2);
        Assert.NotNull(vm.Zoom);
        Assert.Null(vm.Range);
        return Task.CompletedTask;
    }, lengths: [.. Enumerable.Range(0, 300).Select(i => i % 3 == 0 ? 5 : 2)]);

    // Two threads, each 60 functions deep, where the deepest one is called for 2, 2, 2, 2 and 20 ms.
    private static string WriteDeepProfile(string folder)
    {
        const int depth = 60;
        int[] stacks = [.. new[] { 2, 2, 2, 2, 20 }.SelectMany(n => Enumerable.Repeat(depth - 1, n).Append(depth - 2))];
        string Numbers(int count, Func<int, int> value) => string.Join(',', Enumerable.Range(0, count).Select(value));
        string Thread(int id) => $$$"""
            {"name":"thread {{{id}}}","processName":"deep","pid":"1","tid":{{{id}}},
             "samples":{"stack":[{{{string.Join(',', stacks)}}}],"time":[{{{Numbers(stacks.Length, i => i)}}}],"threadCPUDelta":[{{{Numbers(stacks.Length, _ => 1000)}}}]},
             "stackTable":{"prefix":[null,{{{Numbers(depth - 1, i => i)}}}],"frame":[{{{Numbers(depth, i => i)}}}]},
             "frameTable":{"address":[{{{Numbers(depth, _ => -1)}}}],"inlineDepth":[{{{Numbers(depth, _ => 0)}}}],"func":[{{{Numbers(depth, i => i)}}}]},
             "funcTable":{"name":[{{{Numbers(depth, i => i)}}}],"resource":[{{{Numbers(depth, _ => -1)}}}]},
             "resourceTable":{"lib":[]},"stringArray":[{{{string.Join(',', Enumerable.Range(0, depth).Select(i => $"\"f{i}\""))}}}]}
            """;
        var path = Path.Combine(folder, "deep.prfl");
        File.WriteAllText(path, $$$"""
            {"meta":{"interval":1,"symbolicated":true,"sampleUnits":{"threadCPUDelta":"µs"}},"libs":[],"threads":[{{{Thread(2)}}},{{{Thread(3)}}}]}
            """);
        return path;
    }

    private static async Task Settle()
    {
        for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
    }

    [Theory]
    [InlineData(MainViewModel.TimelineTab)]
    [InlineData(MainViewModel.HistogramTab)]
    public async Task A_recording_looks_the_same_when_opened_again(int tab) => await Session.Value.Dispatch(async () =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var views = Path.Combine(folder.FullName, "views");
        var path = WriteDeepProfile(folder.FullName);
        var other = Path.Combine(folder.FullName, "other.prfl");
        File.Copy(path, other);
        MainWindow Show()
        {
            var window = new MainWindow(null, null, new Prfl.Core.SavedViews(views));
            window.Show();
            return window;
        }
        var window = Show();
        T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
        try
        {
            var vm = window.ViewModel;
            await vm.OpenAsync(path);
            await Settle();
            Assert.Equal(MainViewModel.TimelineTab, vm.ViewIndex);
            window.Width = 1111;
            Get<Grid>("Workspace").ColumnDefinitions[0].Width = new GridLength(14, GridUnitType.Star);
            vm.SelectedThread = vm.Threads.Single(t => t.ThreadId == 1);
            vm.IncludeRecursive = true;
            vm.JustMyCode = true;
            vm.TimelineRange = new(2, 1000);
            await vm.CompareAsync(other);
            vm.Search = "f5";
            Pick(window, "f59");
            vm.LogScale = true;
            vm.Zoom = new(1, 9);
            vm.Range = new(1.5, double.PositiveInfinity);
            vm.HeightShare = 0.5;
            vm.SelectedCall = vm.Calls.First(c => c.DurationMs == 2);
            vm.UseSelectionAsLoop();
            vm.ShowsLoop = false;
            vm.CodeTimeIndex = 1;
            vm.ViewIndex = MainViewModel.TimelineTab;
            await Settle();
            vm.TimelineView = new(3, 30);
            Get<DataGrid>("FunctionGrid").Columns[0].Sort(System.ComponentModel.ListSortDirection.Descending);
            Get<DataGrid>("CallGrid").Columns[1].Sort(System.ComponentModel.ListSortDirection.Ascending);
            await Settle();
            Get<TimelineChart>("Timeline").Offset = 123;
            vm.ToggleStackRow(vm.StackRows.Last(r => r.HasChildren));
            vm.ViewIndex = tab;
            await Settle();

            object?[] State() => [vm.ViewIndex, vm.SelectedThread?.ThreadId, vm.IncludeRecursive, vm.Search, vm.SelectedFunction?.Name, vm.LogScale,
                vm.SelectedCall?.Call.StartMs, vm.Zoom, vm.Range, vm.HeightShare, string.Join(',', vm.StackRows.Select(r => r.IsExpanded)), vm.ShowsLoop, vm.SelectedStackRow?.Name,
                vm.CodeTimeIndex, vm.TimelineView, Get<TimelineChart>("Timeline").RestorableOffset, string.Join(',', vm.Functions.Select(f => f.Name)),
                Get<DataGrid>("FunctionGrid").CollectionView.SortDescriptions.Single().Direction, Get<DataGrid>("CallGrid").CollectionView.SortDescriptions.Single().PropertyPath,
                window.ClientSize.Width, Get<Grid>("Workspace").ColumnDefinitions[0].Width.Value, vm.LoopText, vm.TimelineRange, vm.BaselinePath, vm.Calls.Count, vm.JustMyCode];
            var before = State();
            Assert.Equal("f59", vm.LoopText);
            Assert.Equal((123.0, 1111.0, 0.5), (before[15], before[19], before[9]));
            Assert.NotNull(before[6]);
            Assert.Equal((new DurationRange(2, 1000), other), (before[22], before[23]));
            Assert.Contains(vm.StackRows, r => r.HasChildren && !r.IsExpanded);
            SaveScreenshot(window, $"view-before-{tab}.png");
            window.Close();

            // As after quitting, with the file renamed. Another recording is opened in between.
            var moved = Path.Combine(folder.FullName, "renamed.prfl");
            File.Move(path, moved);
            window = Show();
            vm = window.ViewModel;
            await vm.OpenAsync(WriteProfile(folder.FullName));
            await Settle();
            Assert.Equal((MainViewModel.TimelineTab, "", null, null), (vm.ViewIndex, vm.Search, vm.SelectedFunction, vm.Zoom));
            Assert.Equal((null, null), (vm.TimelineRange, vm.BaselinePath));
            await vm.OpenAsync(moved);
            await Settle();
            SaveScreenshot(window, $"view-after-{tab}.png");
            Assert.Equal(before, State());

            // Without closing the window, and when it's already open.
            vm.Search = "f59";
            await vm.OpenAsync(moved);
            await Settle();
            Assert.Equal(("f59", "f59"), (vm.Search, vm.SelectedFunction?.Name));

            vm.SelectedThread = vm.Threads[0];
            await Settle();
            Get<TimelineChart>("Timeline").Restore(0, [1]);
            await vm.OpenAsync(moved);
            await Settle();
            Assert.Equal([1], Get<TimelineChart>("Timeline").CollapsedThreads);
        }
        finally
        {
            window.Close();
            folder.Delete(true);
        }
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task The_start_page_opens_recent_recordings() => await Session.Value.Dispatch(async () =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var first = WriteProfile(folder.FullName);
        string Copy(string name) { var path = Path.Combine(folder.FullName, name + ".prfl"); File.Copy(first, path); return path; }
        var recent = new RecentRecordings();
        var window = new MainWindow(recent);
        window.Show();
        try
        {
            var vm = window.ViewModel;
            var page = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "StartPage");
            async Task Until(Func<bool> done)
            {
                for (var i = 0; i < 200 && !done(); i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
                Assert.True(done());
            }
            await Until(() => vm.HasNoRecentRows);
            SaveScreenshot(window, "start-empty.png");

            recent.Add(Copy("gone"));
            recent.Add(Copy("renamed by hand"));
            recent.Add(Copy($"my-game-{DateTime.Now.AddDays(-1):yyyyMMdd}-164125"));
            await Until(() => vm.RecentRows?.Count == 3);
            Assert.Equal(["my-game", "renamed by hand", "gone"], vm.RecentRows!.Select(r => r.Name));
            Assert.StartsWith("Yesterday, ", vm.RecentRows![0].When);
            Assert.StartsWith("Today, ", vm.RecentRows[1].When);
            SaveScreenshot(window, "start.png");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            SaveScreenshot(window, "start-dark.png");
            Application.Current.RequestedThemeVariant = ThemeVariant.Light;

            Button Row(string name) => page.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is RecentRow r && r.Name == name);
            void Click(Button row)
            {
                var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            // A recording that was deleted in the meantime leaves the list, and the page stays.
            File.Delete(vm.RecentRows[2].Path);
            Click(Row("gone"));
            await Until(() => vm.RecentRows!.Count == 2 && !vm.IsBusy);
            Assert.Contains("moved or deleted", vm.Error);
            Assert.True(page.IsVisible);

            // The rows can't be clicked while a recording loads, but they don't light up.
            vm.IsBusy = true;
            Dispatcher.UIThread.RunJobs();
            SaveScreenshot(window, "start-loading.png");
            var disabled = page.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("row") && !b.IsEffectivelyEnabled).ToList();
            Assert.Contains(Row("my-game"), disabled);
            Assert.All(disabled, b => Assert.Equal(Avalonia.Media.Brushes.Transparent.Color,
                (b.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First().Background as Avalonia.Media.ISolidColorBrush)?.Color));
            vm.IsBusy = false;
            Dispatcher.UIThread.RunJobs();

            Click(Row("my-game"));
            await Until(() => vm.HasProfile && !vm.IsBusy);
            Assert.StartsWith("my-game-", vm.Title);
            Assert.False(page.IsVisible);
        }
        finally
        {
            window.Close();
            folder.Delete(true);
        }
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task Several_recordings_can_be_open() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string Make(string name, params int[] lengths)
            {
                var made = Path.Combine(folder.FullName, name + ".prfl");
                File.Move(WriteProfile(folder.FullName, lengths), made);
                return made;
            }
            var tabs = Find<TabStrip>(window, "FileTabs");
            TabStripItem Tab(string name) => tabs.GetVisualDescendants().OfType<TabStripItem>().Single(t => ((RecordingTab)t.DataContext!).Name == name);
            string Names() => string.Join(' ', vm.Tabs.Select(t => t == vm.SelectedTab ? $"[{t.Name}]" : t.Name));
            async Task Click(string name, MouseButton button = MouseButton.Left, bool close = false)
            {
                Visual target = close ? Tab(name).GetVisualDescendants().OfType<Button>().Single() : Tab(name);
                var point = target.TranslatePoint(new Point(target.Bounds.Width * (close ? 0.5 : 0.3), target.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, button);
                window.MouseUp(point, button);
                await Settle();
            }
            // The first tab is left with a selection, a zoom and a sorted list.
            Assert.Equal("[tiny]", Names());
            Pick(window, "work");
            vm.Zoom = new(1, 9);
            vm.SelectedCall = vm.Calls[2];
            vm.TimelineRange = new(0, 30);
            Find<DataGrid>(window, "FunctionGrid").Columns[0].Sort(System.ComponentModel.ListSortDirection.Descending);
            await Settle();
            object?[] State() => [vm.Title, vm.SelectedFunction?.Name, vm.Zoom, vm.SelectedCall?.StartMs, vm.TimelineRange, vm.ViewIndex, vm.Calls.Count, vm.Error, vm.SummaryFacts[1].Value,
                Find<DataGrid>(window, "FunctionGrid").CollectionView.SortDescriptions.FirstOrDefault()?.Direction];
            var first = State();

            await vm.OpenAsync(Make("second", 2, 2, 7));
            await Settle();
            Assert.Equal("tiny [second]", Names());
            Assert.Equal(("second.prfl – prfl", null, null), (vm.Title, vm.SelectedFunction, vm.TimelineRange));
            vm.Error = "Something about the second.";
            await vm.CompareAsync(vm.Tabs[0].Path);
            vm.Error = "Something about the second.";
            Pick(window, "other");
            await Settle();
            var second = State();
            SaveScreenshot(window, "tabs.png");

            // Going back and forth changes nothing, and reads nothing.
            var profile = vm.Profile;
            await Click("tiny");
            Assert.Equal("[tiny] second", Names());
            Assert.Equal(first, State());
            Assert.False(vm.IsComparing);
            await Click("second");
            Assert.Equal(second, State());
            Assert.Equal((vm.Tabs[0].Path, profile), (vm.BaselinePath, vm.Profile));

            // Opening one that's open shows its tab, but a changed file is read again.
            await vm.OpenAsync(vm.Tabs[0].Path);
            Assert.Equal("[tiny] second", Names());
            Assert.Equal(first[..^1], State()[..^1]);
            var old = vm.Profile;
            File.SetLastWriteTimeUtc(vm.Tabs[0].Path, DateTime.UtcNow.AddMinutes(1));
            await vm.OpenAsync(vm.Tabs[0].Path);
            Assert.Equal("[tiny] second", Names());
            Assert.NotSame(old, vm.Profile);
            Assert.Equal("work", vm.SelectedFunction?.Name);

            // Closing another tab doesn't change what's shown.
            await vm.OpenAsync(Make("third", 3));
            await vm.OpenAsync(Make("fourth", 4));
            await Settle();
            Assert.Equal("tiny second third [fourth]", Names());
            await Click("second", MouseButton.Middle);
            Assert.Equal("tiny third [fourth]", Names());
            await Click("tiny", close: true);
            Assert.Equal("third [fourth]", Names());
            await vm.OpenAsync(Make("fifth", 5));
            await Click("fourth");
            // Closing the one that's shown goes to the next, or else the previous.
            await Click("fourth", close: true);
            Assert.Equal("third [fifth]", Names());
            var keys = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
            Assert.Equal("[third] fifth", Names());
            window.KeyPress(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab, null);
            Assert.Equal("third [fifth]", Names());
            window.KeyPress(Key.W, keys, PhysicalKey.W, "w");
            await Settle();
            Assert.Equal("[third]", Names());

            // Without any, the start page is back.
            Pick(window, "work");
            await Click("third", MouseButton.Middle);
            Assert.Equal(("", false, "prfl", 0, 0), (Names(), vm.HasProfile, vm.Title, vm.Functions.Count, vm.Calls.Count));
            Assert.True(Find<Border>(window, "StartPage").IsEffectivelyVisible);
            Assert.False(tabs.IsEffectivelyVisible);
            Assert.Contains("third", vm.RecentRows!.Select(r => r.Name));
            SaveScreenshot(window, "tabs-none.png");

            // Closing a tab saved how it was shown.
            await vm.OpenAsync(Path.Combine(folder.FullName, "third.prfl"));
            Assert.Equal(("[third]", "work"), (Names(), vm.SelectedFunction?.Name));
            for (var i = 0; i < 12; i++) await vm.OpenAsync(Make($"a-rather-long-name-{i}", 2));
            await Settle();
            SaveScreenshot(window, "tabs-many.png");
            Assert.All(tabs.GetVisualDescendants().OfType<TabStripItem>(), t =>
            {
                Assert.InRange(t.Bounds.Width, 60, 120);
                Assert.InRange(t.Bounds.Right, 60, tabs.Bounds.Width + 1); // Rounded to whole pixels.
            });
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task Settings_apply_at_once_and_are_kept() => InApp(async window =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var (vm, home) = (window.ViewModel, folder.FullName);
        try
        {
            Assert.Equal(MainViewModel.RecordingsFolder, vm.SaveFolder);
            Click(window, "SettingsButton");
            var dialog = Assert.IsType<SettingsWindow>(Assert.Single(window.OwnedWindows));
            await Settle();
            SaveScreenshot(dialog, "settings.png");
            var form = (SettingsForm)dialog.DataContext!;
            Assert.False(Find<Button>(dialog, "DefaultFolderButton").IsVisible);

            var chosen = Path.Combine(home, "My recordings");
            form.UseFolder(chosen + Path.DirectorySeparatorChar);
            Assert.Equal((chosen, null), (vm.SaveFolder, form.Problem));
            Assert.Empty(Directory.GetFileSystemEntries(chosen)); // Trying it out leaves nothing behind.
            Assert.Equal("Recordings folder", RecentRow.ShortFolder(Path.Combine(chosen, "a.prfl"), vm.SaveFolder));
            // A folder that can't be used is explained and not chosen.
            var file = Path.Combine(home, "file");
            await File.WriteAllTextAsync(file, "");
            form.UseFolder(Path.Combine(file, "inside"));
            Assert.StartsWith("prfl can't save files in ", form.Problem);
            Assert.Equal(chosen, vm.SaveFolder);

            Find<ComboBox>(dialog, "RateBox").SelectedItem = 2000;
            Find<ComboBox>(dialog, "AppearanceBox").SelectedIndex = 2;
            Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
            await Settle();
            SaveScreenshot(dialog, "settings-dark.png");
            Assert.Equal((2000, Prfl.Core.Appearance.Dark), (vm.Settings.Rate, vm.Settings.Appearance));
            Click(dialog, "DefaultFolderButton");
            Assert.Equal((MainViewModel.RecordingsFolder, null), (vm.SaveFolder, form.Problem));
            dialog.Close();
            await Settle();
            SaveScreenshot(window, "settings-after.png");

            // If the folder is gone when recording, the message says what to do.
            vm.Settings.RecordingsFolder = Path.Combine(file, "inside");
            if (Prfl.Core.SamplyRunner.Find() is not null)
            {
                await vm.RecordAsync(new() { Program = file });
                Assert.False(vm.IsRecording);
                Assert.Contains("choose another one in the settings", vm.Error);
            }
        }
        finally
        {
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            folder.Delete(true);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tabs_can_be_opened_again_at_the_next_start(bool wanted) => await Session.Value.Dispatch(async () =>
    {
        var folder = Directory.CreateTempSubdirectory();
        string In(string name) => Path.Combine(folder.FullName, name);
        MainWindow Show()
        {
            var window = new MainWindow(new Prfl.Core.RecentRecordings(In("recent.json")), null, new Prfl.Core.SavedViews(In("views")), new Prfl.Core.AppSettings(In("settings.json")));
            window.Show();
            return window;
        }
        var window = Show();
        try
        {
            window.ViewModel.Settings.ReopensTabs = wanted;
            foreach (var name in new[] { "a", "b", "c", "d" })
            {
                File.Move(WriteProfile(folder.FullName), In(name + ".prfl"));
                await window.ViewModel.OpenAsync(In(name + ".prfl"));
            }
            window.ViewModel.SelectedTab = window.ViewModel.Tabs[2];
            window.Close();
            File.Delete(In("b.prfl"));

            window = Show();
            var vm = window.ViewModel;
            var recent = vm.Recent.Load();
            await vm.ReopenTabsAsync();
            Assert.Equal(wanted ? ["a", "c", "d"] : [], vm.Tabs.Select(t => t.Name));
            Assert.Equal(wanted ? "c" : null, vm.SelectedTab?.Name);
            Assert.Null(vm.Error);
            Assert.Equal(recent, vm.Recent.Load());
        }
        finally
        {
            window.Close();
            folder.Delete(true);
        }
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task Just_my_code_hides_libraries() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var timeline = Find<TimelineChart>(window, "Timeline");
        var all = vm.Functions.Count;
        Assert.True(Find<CheckBox>(window, "JustMyCodeBox").IsEffectivelyEnabled);
        Pick(window, "D_RunFrame");
        vm.SelectedCall = vm.Calls[300];
        vm.ViewIndex = MainViewModel.TimelineTab;
        await Settle();
        var (calls, call, total) = (vm.Calls.Count, vm.SelectedCall, vm.SelectedFunction!.Total);
        var view = vm.TimelineView;
        string[] libraries = [.. vm.StackRows.Where(r => !r.IsLabel && !vm.Profile!.IsOwnCode[r.FunctionId]).Select(r => r.Name)];
        Assert.NotEmpty(libraries);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Find<CheckBox>(window, "JustMyCodeBox").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"Hid libraries in {clock.ElapsedMilliseconds} ms");
        await Settle();
        SaveScreenshot(window, "my-code-timeline.png");
        Assert.InRange(vm.Functions.Count, 10, all - 1);
        Assert.All(vm.Functions, f => Assert.True(vm.Profile!.IsOwnCode[f.Function.Id]));
        Assert.All(vm.StackRows, r => Assert.True(r.IsLabel || vm.Profile!.IsOwnCode[r.FunctionId]));
        // What was selected stays as it was, and so does the part of the timeline in view.
        Assert.Equal((calls, call, total, view), (vm.Calls.Count, vm.SelectedCall, vm.SelectedFunction!.Total, vm.TimelineView));
        Assert.Equal("100.0%", vm.StackRows.Single(r => r.IsTarget).Share);

        // A library function from the summary can still be looked at, with the program's functions around it.
        vm.ViewIndex = MainViewModel.SummaryTab;
        await Settle();
        SaveScreenshot(window, "my-code-summary.png");
        Assert.False(vm.ShowsAllHotSpots);
        var library = vm.HotSpots.First(h => !vm.Profile!.IsOwnCode[h.FunctionId!.Value]);
        vm.OpenHotSpot(library);
        await Settle();
        Assert.Equal(library.Name, vm.SelectedFunction!.Name);
        Assert.Null(vm.GridSelection);
        Assert.Contains(vm.StackRows, r => r.IsTarget);

        vm.JustMyCode = false;
        await Settle();
        Assert.Equal(all, vm.Functions.Count);
        Assert.Equal(library.Name, vm.SelectedFunction!.Name);
    }, DoomTests.RecordingPath);

    [Fact]
    public Task Just_my_code_needs_to_know_the_program() => InApp(async window =>
    {
        // This recording has no modules, so nothing may be hidden.
        window.ViewModel.JustMyCode = true;
        await Settle();
        Assert.False(Find<CheckBox>(window, "JustMyCodeBox").IsEffectivelyEnabled);
        Assert.Equal(3, window.ViewModel.Functions.Count);
        Assert.NotEmpty(Find<TimelineChart>(window, "Timeline").Profile!.Lanes);
    });

    [Fact]
    public Task Switching_tabs_is_quick() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            await vm.CompareAsync(DoomTests.RecordingPath);
            await vm.OpenAsync(WriteProfile(folder.FullName));
            vm.SelectedTab = vm.Tabs[0];
            vm.SelectedTab = vm.Tabs[1];
            var clock = System.Diagnostics.Stopwatch.StartNew();
            vm.SelectedTab = vm.Tabs[0];
            Console.WriteLine($"Switched in {clock.ElapsedMilliseconds} ms");
            Assert.True(vm.IsComparing);
            Assert.InRange(clock.ElapsedMilliseconds, 0, 2000);
        }
        finally { folder.Delete(true); }
    }, DoomTests.RecordingPath);

    [Fact]
    public Task Recent_recordings_can_be_reopened() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var first = vm.Recent.Load()[0];
            var second = Path.Combine(folder.FullName, "second.prfl");
            File.Copy(first, second);
            await vm.OpenAsync(second);
            Assert.Equal([second, first], vm.Recent.Load());

            var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RecentButton");
            List<MenuItem> Items()
            {
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                return [.. ((MenuFlyout)Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(button)!).Items.OfType<MenuItem>()];
            }
            async Task Click(MenuItem item)
            {
                item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(button)!.Hide();
                for (var i = 0; i < 100 && vm.IsBusy; i++) await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            var items = Items();
            Assert.Equal(3, items.Count);
            await Task.Delay(500); // The menu slides open.
            Dispatcher.UIThread.RunJobs();
            Assert.All(items, i => Assert.True(i.Bounds is { Width: > 100, Height: > 20 }));
            var open = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Open…");
            Assert.Equal(open.Bounds.Height, button.Bounds.Height, 1.0);
            if (Environment.GetEnvironmentVariable("PRFL_SCREENSHOTS") is { } shots)
                window.CaptureRenderedFrame()!.Save(Path.Combine(shots, "recent.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            await Click(items[1]);
            Assert.StartsWith("tiny.prfl", vm.Title);
            Assert.Equal([first, second], vm.Recent.Load());

            // A recording that's gone is explained and leaves the list.
            File.Delete(second);
            await Click(Items()[1]);
            Assert.Contains("moved or deleted", vm.Error);
            Assert.StartsWith("tiny.prfl", vm.Title);
            Assert.Equal([first], vm.Recent.Load());

            await Click(Items()[^1]);
            Assert.Empty(vm.Recent.Load());
            Assert.True(File.Exists(first));
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task The_timeline_leads_to_the_histogram() => InApp(window =>
    {
        var vm = window.ViewModel;
        var chart = window.GetVisualDescendants().OfType<TimelineChart>().Single();
        // A new recording opens in the timeline, because nothing is selected for the histogram.
        Assert.True(vm.ShowsTimeline);
        Assert.True(chart.IsEffectivelyVisible);

        // The recording is 38 ms long. Rows are 18 pixels high, below the ruler and the thread's name.
        Point At(double ms, int depth) => chart.TranslatePoint(new Point(
            (ms - (vm.TimelineView?.FromMs ?? 0)) / (vm.TimelineView is { } v ? v.ToMs - v.FromMs : 38) * chart.Bounds.Width,
            44 + depth * 18 + 9), window)!.Value;
        void Click(Point p)
        {
            window.MouseDown(p, MouseButton.Left);
            window.MouseUp(p, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        Click(At(25, 1));
        Assert.Equal("work", vm.SelectedFunction?.Name);
        Assert.Equal(20, vm.SelectedCall?.DurationMs);
        Assert.True(vm.ShowsTimeline);
        Assert.Null(vm.TimelineView);

        // A double-click opens the histogram with that call selected.
        Click(At(3.5, 1));
        Assert.Equal("other", vm.SelectedFunction?.Name);
        Assert.True(vm.ShowsTimeline);
        window.MouseDown(At(3.5, 1), MouseButton.Left);
        window.MouseUp(At(3.5, 1), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.ShowsHistogram);
        Assert.Equal("other", vm.SelectedFunction?.Name);
        Assert.NotNull(vm.SelectedCall);

        // So does clicking a function in the list from the summary, even the one that's already selected.
        var list = window.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == "FunctionGrid");
        foreach (var name in (string[])["work", "work"])
        {
            vm.ViewIndex = MainViewModel.SummaryTab;
            Dispatcher.UIThread.RunJobs();
            var cell = list.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == name);
            Click(cell.TranslatePoint(new Point(5, 5), window)!.Value);
            Assert.True(vm.ShowsHistogram);
            Assert.Equal(name, vm.SelectedFunction?.Name);
        }

        // Scrolling zooms in around the pointer, and dragging moves.
        vm.ViewIndex = MainViewModel.TimelineTab;
        Dispatcher.UIThread.RunJobs();
        for (var i = 0; i < 8; i++) window.MouseWheel(At(30, 1), new Vector(0, 1));
        var zoomed = vm.TimelineView!;
        Assert.InRange(30, zoomed.FromMs, zoomed.ToMs);
        window.MouseDown(At(30, 1), MouseButton.Left);
        window.MouseMove(At(30, 1) + new Vector(80, 0));
        window.MouseUp(At(30, 1) + new Vector(80, 0), MouseButton.Left);
        Assert.True(vm.TimelineView!.FromMs < zoomed.FromMs);
        Assert.Equal(zoomed.ToMs - zoomed.FromMs, vm.TimelineView.ToMs - vm.TimelineView.FromMs, 6);

        // Selecting a call in the list brings it into view.
        vm.SelectedCall = vm.Calls[0];
        Assert.InRange(vm.Calls[0].StartMs, vm.TimelineView.FromMs, vm.TimelineView.ToMs);
        vm.ResetTimelineCommand.Execute(null);
        Assert.Null(vm.TimelineView);
        return Task.CompletedTask;
    });

    private static T Find<T>(Window window, string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void Click(Window window, string button)
    {
        var target = Find<Button>(window, button);
        Assert.True(target.IsEffectivelyVisible && target.IsEffectivelyEnabled, button);
        var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public Task A_time_range_limits_all_views() => InApp(window =>
    {
        // "work" runs from 0.5 to 2.5, from 4.5 to 6.5, from 8.5 to 10.5, from 12.5 to 14.5 and from 16.5 to 36.5.
        var vm = window.ViewModel;
        var chart = window.GetVisualDescendants().OfType<TimelineChart>().Single();
        Point At(double ms, double y = 10) => chart.TranslatePoint(new Point(
            (ms - (vm.TimelineView?.FromMs ?? 0)) / (vm.TimelineView is { } v ? v.ToMs - v.FromMs : 38) * chart.Bounds.Width, y), window)!.Value;
        void Drag(double from, double to)
        {
            window.MouseDown(At(from), MouseButton.Left);
            window.MouseMove(At((from + to) / 2));
            window.MouseMove(At(to));
            window.MouseUp(At(to), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        vm.SelectedFunction = vm.Functions.Single(f => f.Name == "work");
        vm.SelectedCall = vm.Calls[3];
        vm.TimelineView = null;
        Drag(21.5, 9.5);
        Assert.Equal((9.5, 21.5), (Math.Round(vm.TimelineRange!.FromMs, 6), Math.Round(vm.TimelineRange.ToMs, 6)));
        Assert.Null(vm.TimelineView); // The timeline didn't move.
        SaveScreenshot(window, "range.png");

        // Calls keep their durations, and added up times only count the range: 1 + 2 + 5.
        Assert.Equal([2.0, 2, 20], vm.Calls.Select(c => c.DurationMs));
        Assert.Equal(["Partly outside range", "", "Partly outside range"], vm.Calls.Select(c => c.Note));
        Assert.Equal(12.5, vm.SelectedCall?.StartMs);
        Assert.Equal((3, 8.0, 8.0, "8.00 ms"), (vm.SelectedFunction!.Calls, Math.Round(vm.SelectedFunction.TotalMs, 6), vm.SelectedFunction.AverageMs, vm.StatTotal));
        Assert.Equal(3, vm.Histogram!.Counts.Sum());
        vm.SelectedCall = null;
        Assert.Equal("8.00 ms", vm.StackRows.Single(r => r.IsTarget).Total);
        Assert.Equal("12.0 ms", vm.SummaryFacts.Single(f => f.Label == "Length").Value);
        Assert.Equal("12", vm.SummaryFacts.Single(f => f.Label == "Samples").Value);

        // Calls outside the range can't be clicked.
        window.MouseDown(At(5.5, 22 + 20 + 27), MouseButton.Left);
        window.MouseUp(At(5.5, 22 + 20 + 27), MouseButton.Left);
        Assert.Null(vm.SelectedCall);
        window.MouseDown(At(13.5, 22 + 20 + 27), MouseButton.Left);
        window.MouseUp(At(13.5, 22 + 20 + 27), MouseButton.Left);
        Assert.Equal(12.5, vm.SelectedCall?.StartMs);

        // An end can be moved. A click on the time scale shows everything again.
        Drag(vm.TimelineRange.FromMs, 11.5);
        Assert.Equal((11.5, 21.5), (Math.Round(vm.TimelineRange!.FromMs, 6), Math.Round(vm.TimelineRange.ToMs, 6)));
        Assert.Equal(2, vm.Calls.Count);
        window.MouseDown(At(15), MouseButton.Left);
        window.MouseUp(At(15), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(vm.TimelineRange);
        Assert.Equal(5, vm.Calls.Count);

        // Zooming in offers the same. A function that isn't in the range is remembered.
        vm.TimelineView = new(3, 4);
        Dispatcher.UIThread.RunJobs();
        Click(window, "LimitButton");
        Assert.Equal(vm.TimelineView, vm.TimelineRange);
        Assert.Equal(("work", " has no calls in this time range"), (vm.HiddenFunction, vm.HiddenReason));
        vm.ViewIndex = MainViewModel.HistogramTab;
        SaveScreenshot(window, "range-hidden.png");
        vm.SwitchBackCommand.Execute(null);
        Assert.Null(vm.TimelineRange);
        Assert.Equal(("work", 12.5), (vm.SelectedFunction?.Name, vm.SelectedCall?.StartMs));
        vm.TimelineRange = new(0, 8);
        Dispatcher.UIThread.RunJobs();
        Click(window, "ClearRangeButton");
        Assert.Null(vm.TimelineRange);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_recording_can_be_compared_with_another() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var baseline = Path.Combine(folder.FullName, "before.prfl");
            File.Move(WriteProfile(folder.FullName, [2, 2, 2, 2, 2, 2, 5, 5, 5, 5]), baseline);
            Pick(window, "work");
            vm.Zoom = new(1, 9);
            await vm.CompareAsync(baseline);
            await Settle();
            Assert.Null(vm.Error);
            Assert.Equal(("work", new DurationRange(1, 9), "before"), (vm.SelectedFunction?.Name, vm.Zoom, vm.BaselineName));
            vm.Zoom = null;
            Assert.Equal((5, 10), (vm.Histogram!.Counts.Sum(), vm.Histogram.BaselineCounts!.Sum()));
            Assert.Equal(new StatItem("Average", "5.60 ms", "was 3.20 ms (+75.0%)", null), vm.StatItems.Single(s => s.Label == "Average"));
            Assert.Equal("was 10", vm.StatItems[0].Before);
            Assert.Equal(("+75.0%", "3.60 ms"), (vm.SelectedFunction!.ChangeText, vm.SelectedFunction.Difference));
            Assert.Equal("−2.6%", vm.Functions.Single(f => f.Name == "other").ChangeText);
            var grid = Find<DataGrid>(window, "FunctionGrid");
            Assert.Equal(["Function", "Calls", "Total", "Average", "Change", "Difference"], grid.Columns.Where(c => c.IsVisible).Select(c => (string)c.Header));
            SaveScreenshot(window, "compare-small.png");

            // The summary compares too. "main" has only one call, which says little.
            vm.ViewIndex = MainViewModel.SummaryTab;
            await Settle();
            Assert.Equal(("38.0 ms", "was 52.0 ms"), vm.SummaryFacts.Single(f => f.Label == "Length") is var length ? (length.Value, length.Before) : default);
            Assert.All(vm.SummaryFacts.Where(f => f.Label is "Sampling" or "Program"), f => Assert.Null(f.Before));
            Assert.Equal(["work", "other"], vm.ChangedFunctions.Select(f => f.Name));
            Assert.Equal(("3.20 ms", "+75.0%"), (vm.ChangedFunctions[0].AverageBefore, vm.ChangedFunctions[0].ChangeText));
            Assert.Equal(32 / 52.0, vm.HotSpots.Single(h => h.Name == "work").ShareBefore!.Value, 6);
            Assert.Equal("100.0%", Assert.Single(vm.BusyThreads).BeforeText);
            Assert.True(Find<StackPanel>(window, "ChangedList").IsEffectivelyVisible);
            SaveScreenshot(window, "summary-small.png");
            vm.OpenFromSummary(vm.ChangedFunctions[1].Function.Id);
            Assert.Equal(("other", true), (vm.SelectedFunction?.Name, vm.ShowsHistogram));
            Pick(window, "work");

            // Choosing durations applies to both.
            vm.Range = new(4, 30);
            Assert.Equal("was 4", vm.StatItems[0].Before);
            vm.Range = null;

            vm.FitHeightCommand.Execute(null);
            grid.Columns[^1].Sort(System.ComponentModel.ListSortDirection.Descending);
            await Settle();
            Assert.Contains("baseline_average_ms", MainViewModel.ToCsv(vm.Functions));
            var open = vm.Profile!.Path;
            await vm.SwapAsync();
            await Settle();
            Assert.Equal((baseline, open, "work"), (vm.Profile!.Path, vm.BaselinePath, vm.SelectedFunction?.Name));
            Assert.Equal("−42.9%", vm.SelectedFunction!.ChangeText);

            grid.Columns[^1].Sort(System.ComponentModel.ListSortDirection.Descending);
            await Settle();
            Click(window, "StopComparingButton");
            Assert.False(vm.IsComparing);
            Assert.Null(vm.Histogram!.BaselineCounts);
            Assert.Null(vm.StatItems[0].Before);
            Assert.Empty(vm.ChangedFunctions);
            Assert.All(vm.SummaryFacts, f => Assert.Null(f.Before));
            Assert.All(vm.HotSpots, h => Assert.False(h.HasBefore));
            Assert.Empty(grid.CollectionView.SortDescriptions);

            await vm.CompareAsync(Path.Combine(folder.FullName, "gone.prfl"));
            Assert.Equal("Couldn't open gone.prfl. It was moved or deleted.", vm.Error);
            Assert.False(vm.IsComparing || vm.IsBusy);
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task Changing_a_filter_leaves_the_timeline_where_it_is() => InApp(async window =>
    {
        var vm = window.ViewModel;
        vm.SelectedFunction = vm.Functions.Single(f => f.Name == "D_RunFrame");
        vm.SelectedCall = vm.Calls[10];
        await Settle();
        // Zoomed out so far that choosing this call would zoom in to it.
        var start = vm.SelectedCall!.StartMs;
        var view = vm.TimelineView = new(start - 500, start + 1500);
        var timeline = Find<TimelineChart>(window, "Timeline");
        var offset = timeline.Offset;
        async Task Check(string what)
        {
            await Settle();
            Assert.True(view == vm.TimelineView, what);
            Assert.Equal(start, vm.SelectedCall?.StartMs);
        }
        vm.TimelineRange = new(start - 100, start + 200);
        await Check("selecting a range");
        Click(window, "ClearRangeButton");
        await Check("clearing the range");
        vm.IncludeRecursive = true;
        await Check("recursive calls");
        await vm.CompareAsync(DoomTests.RecordingPath);
        await Check("comparing");
        Click(window, "StopComparingButton");
        await Check("no longer comparing");
        Assert.Equal(offset, timeline.Offset);
        vm.SelectedThread = vm.Threads.Single(t => t.ThreadId == vm.SelectedCall!.Call.ThreadId);
        await Check("another thread filter");

        // Choosing another call still goes there.
        vm.SelectedCall = vm.Calls[500];
        Assert.NotEqual(view, vm.TimelineView);
    }, DoomTests.RecordingPath);

    /// <summary>Draws the comparison of two real recordings, given in PRFL_COMPARE with a colon in between.</summary>
    [Fact]
    public async Task Real_recordings_can_be_compared()
    {
        var paths = Environment.GetEnvironmentVariable("PRFL_COMPARE")?.Split(':');
        Assert.SkipWhen(paths is null, "Needs PRFL_COMPARE.");
        await InApp(async window =>
        {
            var vm = window.ViewModel;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await vm.CompareAsync(paths![1]);
            TestContext.Current.SendDiagnosticMessage($"Compared in {clock.ElapsedMilliseconds} ms");
            Console.WriteLine($"Compared in {clock.ElapsedMilliseconds} ms");
            Pick(window, "D_RunFrame");
            await Settle();
            SaveScreenshot(window, "compare.png");
            vm.ViewIndex = MainViewModel.SummaryTab;
            SaveScreenshot(window, "compare-summary.png");
            vm.ViewIndex = MainViewModel.HistogramTab;
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            clock.Restart();
            vm.TimelineRange = new(5000, 9000);
            Console.WriteLine($"Range in {clock.ElapsedMilliseconds} ms");
            await Settle();
            SaveScreenshot(window, "compare-dark.png");
            vm.ViewIndex = MainViewModel.TimelineTab;
            SaveScreenshot(window, "range-dark.png");
            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            window.Width = window.MinWidth;
            await Settle();
            SaveScreenshot(window, "range-narrow.png");
            vm.ViewIndex = MainViewModel.HistogramTab;
            SaveScreenshot(window, "compare-narrow.png");
            vm.ViewIndex = MainViewModel.SummaryTab;
            SaveScreenshot(window, "range-summary.png");
        }, paths![0]);
    }

    [Fact]
    public Task One_frame_of_the_main_loop_can_be_selected() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var chart = Find<TimelineChart>(window, "Timeline");
        var loop = vm.Loop!;
        DurationRange Frame(int i) => new(loop.StartsMs[i], loop.StartsMs[i + 1]);
        vm.SelectedFunction = vm.Functions.Single(f => f.Name == "D_RunFrame");
        vm.SelectedCall = vm.Calls[300];
        vm.TimelineView = new(loop.StartsMs[297], loop.StartsMs[306]);
        await Settle();
        SaveScreenshot(window, "frame-before.png");

        // The frame of the selected call, without moving.
        var view = vm.TimelineView;
        Click(window, "FrameButton");
        Assert.Equal((Frame(300), view), (vm.TimelineRange!, vm.TimelineView));
        Assert.Equal("Frame 301 of 597", vm.RangeChipText);
        Assert.Equal(300, loop.StartsMs.ToList().IndexOf(vm.SelectedCall!.StartMs));
        Assert.Single(vm.Calls);
        Assert.False(Find<Button>(window, "FrameButton").IsVisible);
        SaveScreenshot(window, "frame.png");

        // Stepping works from every tab. The timeline only moves if it has to, and keeps its zoom.
        vm.ViewIndex = MainViewModel.HistogramTab;
        await Settle();
        Click(window, "NextFrameButton");
        Assert.Equal((Frame(301), view, "D_RunFrame"), (vm.TimelineRange!, vm.TimelineView, vm.SelectedFunction?.Name));
        SaveScreenshot(window, "frame-histogram.png");
        for (var i = 0; i < 5; i++) Click(window, "PreviousFrameButton");
        Assert.Equal(Frame(296), vm.TimelineRange);
        Assert.Equal(view!.ToMs - view.FromMs, vm.TimelineView!.ToMs - vm.TimelineView.FromMs, 6);
        Assert.True(vm.TimelineView.FromMs < Frame(296).FromMs && vm.TimelineView.ToMs > Frame(296).ToMs);

        // Double-clicking the time scale selects the frame there, and zooms in if it would be too narrow to see.
        vm.ViewIndex = MainViewModel.TimelineTab;
        vm.TimelineView = null;
        await Settle();
        var point = chart.TranslatePoint(new Point((loop.StartsMs[100] + 5) / (vm.Profile!.Samples.Max(s => s.TimesMs[^1])) * chart.Bounds.Width, 10), window)!.Value;
        for (var i = 0; i < 2; i++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
        await Settle();
        var frame = loop.FrameAt(vm.TimelineRange!.FromMs)!.Value;
        Assert.InRange(frame, 98, 102); // A pixel is more than a frame wide.
        Assert.Equal(Frame(frame), vm.TimelineRange);
        Assert.Equal(2 * (Frame(frame).ToMs - Frame(frame).FromMs), vm.TimelineView!.ToMs - vm.TimelineView.FromMs, 6);

        // The ends, and a range that isn't a frame.
        vm.SelectFrameAt(0);
        Assert.Equal((Frame(0), false, true), (vm.TimelineRange!, vm.PreviousFrameCommand.CanExecute(null), vm.NextFrameCommand.CanExecute(null)));
        vm.SelectFrameAt(1e9);
        Assert.Equal(("Frame 597 of 597", false), (vm.RangeChipText, vm.NextFrameCommand.CanExecute(null)));
        Assert.Single(vm.Functions, f => f.Name == "D_RunFrame" && f.Calls == 1);
        vm.TimelineRange = new(5000, 6000);
        Assert.Equal(("5.00 s to 6.00 s", true, false), (vm.RangeChipText, vm.CanSelectFrame, vm.HasFrame));
        vm.ShowsLoop = false;
        Assert.False(vm.CanSelectFrame);
        window.Width = window.MinWidth;
        vm.ShowsLoop = true;
        await Settle();
        SaveScreenshot(window, "frame-narrow.png");
    }, DoomTests.RecordingPath);

    [Fact]
    public Task The_main_loop_is_marked_and_can_be_changed() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var chart = window.GetVisualDescendants().OfType<TimelineChart>().Single();
        Assert.Equal("work", vm.LoopText);
        Assert.Equal("200 times, typically 5.00 ms apart", vm.LoopNote);
        // The lines are too close together until zoomed in.
        Assert.True(chart.HidesLoop);
        vm.TimelineView = new DurationRange(100, 200);
        Assert.False(chart.HidesLoop);
        vm.TimelineView = new DurationRange(100, 300);
        Assert.True(chart.HidesLoop);
        vm.TimelineView = new DurationRange(100, 200);

        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "LoopButton");
        async Task Choose(string text)
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(300); // The menu slides open.
            Dispatcher.UIThread.RunJobs();
            var menu = (MenuFlyout)Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(button)!;
            var item = menu.Items.OfType<MenuItem>().Single(i => ((TextBlock)((StackPanel)i.Header!).Children[0]).Text == text);
            Assert.True(item.Bounds.Width > 100);
            if (text == "Use other" && Environment.GetEnvironmentVariable("PRFL_SCREENSHOTS") is { } shots)
                window.CaptureRenderedFrame()!.Save(Path.Combine(shots, "loop.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            Dispatcher.UIThread.RunJobs();
        }
        var box = window.GetVisualDescendants().OfType<CheckBox>().Single(b => b.Name == "LoopBox");
        Assert.NotNull(chart.Loop);
        box.IsChecked = false;
        Assert.Null(chart.Loop);
        Dispatcher.UIThread.RunJobs();
        Assert.False(button.IsVisible);
        box.IsChecked = true;
        Assert.NotNull(chart.Loop);
        Pick(window, "other");
        vm.ViewIndex = MainViewModel.TimelineTab;
        await Choose("Use other");
        Assert.Equal("other", vm.LoopText);
        await Choose("work (best guess)");
        Assert.Equal("work", vm.LoopText);
    }, lengths: [.. Enumerable.Repeat(3, 200)]);

    [Fact]
    public Task Export_saves_the_functions_until_one_is_selected() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            vm.PickExportPath = name => Task.FromResult<string?>(Path.Combine(folder.FullName, name));
            Assert.Null(vm.SelectedFunction);
            Assert.True(vm.ExportCommand.CanExecute(null));
            await vm.ExportCommand.ExecuteAsync(null);
            var functions = File.ReadAllLines(Path.Combine(folder.FullName, "functions.csv"));
            Assert.Equal("function,module,calls,total_ms,average_ms,longest_ms", functions[0]);
            Assert.Equal(1 + vm.Functions.Count, functions.Length);
            Assert.Contains(functions, l => l.StartsWith("\"work\",\"\",5,28,5.6,20"));

            Pick(window, "work");
            await vm.ExportCommand.ExecuteAsync(null);
            Assert.Equal(1 + 5, File.ReadAllLines(Path.Combine(folder.FullName, "calls.csv")).Length);
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task Each_tab_shows_its_own_view() => InApp(window =>
    {
        var vm = window.ViewModel;
        var tabs = window.GetVisualDescendants().OfType<TabStrip>().Single(t => t.Name == "ViewTabs");
        Assert.Equal(["Summary", "Timeline", "Histogram", "Code"], tabs.Items.Cast<TabStripItem>().Select(t => (string)t.Content!));
        Assert.True(vm.ShowsTimeline);
        tabs.SelectedIndex = 0;
        Assert.True(vm.ShowsSummary);
        tabs.SelectedIndex = 2;
        Assert.True(vm.ShowsHistogram);
        tabs.SelectedIndex = 3;
        Assert.True(vm.ShowsCode);
        return Task.CompletedTask;
    });

    // "work" is called from line 2 of main. It spends 3 samples on line 5, and 1 on line 6, where it calls "helper".
    // samply's own symbol files have one entry for each function, which makes the lines unreliable.
    private static string WriteProfileWithLines(string folder, string source, bool asSamplyWould = false)
    {
        var path = Path.Combine(folder, "lines.prfl");
        File.WriteAllText(path, """
            {"meta":{"interval":1,"startTime":4000000000000,"sampleUnits":{"threadCPUDelta":"µs"}},"libs":[{"name":"tiny","debugName":"tiny","codeId":"AB"}],
             "threads":[{"name":"main","processName":"tiny","pid":"1","tid":2,
               "samples":{"stack":[0,1,1,1,3,0],"time":[0,1,2,3,4,5],"threadCPUDelta":[0,1000,1000,0,1000,1000]},
               "stackTable":{"prefix":[null,0,0,2],"frame":[0,1,2,3]},
               "frameTable":{"address":[10,20,21,30],"inlineDepth":[0,0,0,0],"func":[0,1,2,3]},
               "funcTable":{"name":[0,0,0,0],"resource":[0,0,0,0]},
               "resourceTable":{"lib":[0]},"stringArray":["0x0"]}]}
            """);
        var file = System.Text.Json.JsonSerializer.Serialize(source);
        string Symbol(int name, int line) => $$"""{"rva":0,"symbol":{{name}},"frames":[{"function":{{name}},"file":4,"line":{{line}}}]}""";
        File.WriteAllText(Path.ChangeExtension(path, ".syms.json"), $$"""
            {"string_table":["UNKNOWN","main","work","helper",{{file}}],"data":[{"debug_name":"tiny","debug_id":"","code_id":"AB",
             "symbol_table":[{{Symbol(1, 2)}},{{Symbol(2, 5)}},{{Symbol(2, 6)}},{{Symbol(3, 9)}}],
             "known_addresses":[[10,0],[20,1],[21,{{(asSamplyWould ? 1 : 2)}}],[30,3]]}]}
            """);
        return path;
    }

    private static async Task InAppWithLines(Func<MainWindow, string, Task> test, string? recordedSource = null, bool asSamplyWould = false)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(folder.FullName, "tiny.c");
            File.WriteAllText(source, string.Join('\n', Enumerable.Range(1, 200).Select(i => $"// line {i}")));
            await InApp(window => test(window, source), WriteProfileWithLines(folder.FullName, recordedSource ?? source, asSamplyWould));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public Task The_code_tab_shows_the_time_on_each_line() => InAppWithLines((window, source) =>
    {
        var vm = window.ViewModel;
        vm.ViewIndex = MainViewModel.CodeTab;
        Assert.Contains("Select a function", vm.CodeMessage);

        // Selecting a function keeps the code open.
        Pick(window, "work");
        Assert.True(vm.ShowsCode);
        Assert.Null(vm.CodeWarning);
        Assert.StartsWith("// line 1", vm.Code);
        Assert.Equal([5, 6], vm.CodeShares!.Keys.Order());
        // Of 3 ms CPU time, 2 were on line 5. The other was in the function that line 6 called.
        Assert.Equal((2 / 3.0, 2 / 3.0), (vm.CodeShares[5].Self, vm.CodeShares[5].Total));
        Assert.Equal((0, 1 / 3.0), (vm.CodeShares[6].Self, vm.CodeShares[6].Total));
        vm.CodeTimeIndex = 1;
        Assert.Equal((0.75, 0.75), (vm.CodeShares[5].Self, vm.CodeShares[5].Total));
        Assert.Equal((0, 0.25), (vm.CodeShares[6].Self, vm.CodeShares[6].Total));

        Pick(window, "main");
        Assert.Equal(1, vm.CodeShares![2].Total, 9);
        File.SetLastWriteTimeUtc(source, new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Pick(window, "work");
        Assert.Contains("has changed", vm.CodeWarning);
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_code_stays_where_it_was_scrolled() => InAppWithLines(async (window, _) =>
    {
        var vm = window.ViewModel;
        vm.ViewIndex = MainViewModel.CodeTab;
        Pick(window, "work");
        var code = window.FindControl<SourceView>("SourceCode")!;
        await Settle();
        code.ScrollDownTo(700);
        await Settle();
        Assert.Equal(700, code.VerticalOffset);
        await vm.OpenAsync(vm.Profile!.Path);
        await Settle();
        Assert.True(vm.ShowsSource);
        Assert.Equal(700, code.VerticalOffset);
    });

    [Fact]
    public Task Double_clicking_a_line_opens_it_in_the_editor() => InAppWithLines((window, source) =>
    {
        var vm = window.ViewModel;
        vm.ViewIndex = MainViewModel.CodeTab;
        Pick(window, "work");
        var opened = new List<(string, int)>();
        vm.Editors = [new Editor("Test", "test-editor-that-does-not-exist", (path, line) => { opened.Add((path, line)); return []; })];
        vm.Editor = vm.Editors[0];
        Assert.Equal("Test", vm.Source.Editor);
        var view = window.GetVisualDescendants().OfType<AvaloniaEdit.Rendering.TextView>().Single();
        var target = view.GetVisualLine(6)!;
        var point = view.TranslatePoint(new Point(30, target.VisualTop - view.VerticalOffset + target.Height / 2), window)!.Value;
        for (var i = 0; i < 2; i++) { window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); }
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([(source, 6)], opened);
        Assert.Contains("Couldn't start Test", vm.Error);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_missing_source_file_can_be_found() => InAppWithLines(async (window, source) =>
    {
        var vm = window.ViewModel;
        vm.ViewIndex = MainViewModel.CodeTab;
        Pick(window, "work");
        Assert.False(vm.ShowsSource);
        Assert.Contains(@"C:\build\tiny.c", vm.CodeMessage);
        if (Environment.GetEnvironmentVariable("PRFL_SCREENSHOTS") is { } shots) window.CaptureRenderedFrame()!.Save(Path.Combine(shots, "code-missing.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        vm.PickSourceFile = asked => { Assert.Equal(@"C:\build\tiny.c", asked); return Task.FromResult<string?>(source); };
        await vm.FindSourceCommand.ExecuteAsync(null);
        Assert.True(vm.ShowsSource);
        Assert.False(vm.CanFindSource);
    }, recordedSource: @"C:\build\tiny.c");

    [Fact]
    public Task Unreliable_lines_are_not_shown() => InAppWithLines((window, _) =>
    {
        var vm = window.ViewModel;
        vm.ViewIndex = MainViewModel.CodeTab;
        Pick(window, "work");
        Assert.False(vm.ShowsSource);
        Assert.True(vm.CanRefreshLines);
        return Task.CompletedTask;
    }, asSamplyWould: true);

    [Fact]
    public async Task Looking_up_lines_again_shows_the_code()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        var samply = Prfl.Core.SamplyRunner.Find();
        Assert.SkipWhen(workload is null || samply is null || OperatingSystem.IsWindows(), "Needs PRFL_WORKLOAD and samply, on macOS or Linux.");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "old.prfl");
            using (var process = Process.Start(samply!, ["record", "--save-only", "--unstable-presymbolicate", "--rate", "8000", "--output", path, "--", workload!, "quick"]))
                await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            await InApp(async window =>
            {
                var vm = window.ViewModel;
                vm.ViewIndex = MainViewModel.CodeTab;
                Pick(window, "slow_and_fast_lines");
                Assert.True(vm.CanRefreshLines);
                await vm.RefreshLinesCommand.ExecuteAsync(null);
                Assert.Null(vm.Error);
                Assert.Equal("slow_and_fast_lines", vm.SelectedFunction?.Name);
                Assert.True(vm.ShowsCode && vm.ShowsSource);
                Assert.Contains("spin(9 * MS);", vm.Code);
            }, path);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public Task The_summary_leads_to_hot_spots() => InAppWithTwoThreads((window, switchTo) =>
    {
        var vm = window.ViewModel;
        // The hot spot isn't in this thread, so opening it shows all threads again.
        switchTo(3);
        vm.ViewIndex = MainViewModel.SummaryTab;
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(vm.SummaryFacts, f => f is { Label: "Program", Value: "tiny (1)" });
        Assert.Contains(vm.SummaryFacts, f => f is { Label: "Threads", Value: "2" });
        Assert.Equal("work", vm.HotSpots[0].Name);
        var row = window.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.DataContext is HotSpotRow);
        var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.ShowsHistogram);
        Assert.Equal("work", vm.SelectedFunction?.Name);
        Assert.Null(vm.SelectedThread?.ThreadId);
    });

    [Fact]
    public Task The_scale_can_be_changed() => InApp(window =>
    {
        Pick(window, "work");
        var box = window.GetVisualDescendants().OfType<ComboBox>().Single(b => b.Name == "ScaleBox");
        Assert.Equal(0, box.SelectedIndex);
        Assert.False(window.ViewModel.Histogram!.IsLog);
        box.SelectedIndex = 1;
        Assert.True(window.ViewModel.Histogram!.IsLog);
        box.SelectedIndex = 0;
        Assert.False(window.ViewModel.Histogram!.IsLog);
        return Task.CompletedTask;
    });

    // A second thread, where "main" calls "other" but never "work".
    private static async Task InAppWithTwoThreads(Action<MainWindow, Action<int>> test)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = WriteProfile(folder.FullName);
            var profile = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            var second = profile["threads"]![0]!.DeepClone();
            second["tid"] = 3;
            second["samples"] = System.Text.Json.Nodes.JsonNode.Parse("""{"stack":[0,2,2,2,0],"time":[0,1,2,3,4],"threadCPUDelta":[0,0,0,0,0]}""");
            profile["threads"]!.AsArray().Add(second);
            await File.WriteAllTextAsync(path, profile.ToJsonString());
            await InApp(window =>
            {
                var vm = window.ViewModel;
                test(window, tid =>
                {
                    vm.SelectedThread = vm.Threads.Single(t => t.Name.Contains($"({tid})"));
                    Dispatcher.UIThread.RunJobs();
                });
                return Task.CompletedTask;
            }, path);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public Task Switching_threads_and_back_restores_the_selection() => InAppWithTwoThreads((window, switchTo) =>
    {
        var vm = window.ViewModel;
        switchTo(2);
        Pick(window, "work");
        vm.Zoom = new DurationRange(15, 20.5);
        vm.SelectedCall = vm.Calls[4];
        Dispatcher.UIThread.RunJobs();

        switchTo(3);
        Assert.Null(vm.SelectedFunction);
        Assert.Null(vm.SelectedCall);
        Assert.Equal("work", vm.HiddenFunction);
        Assert.False(vm.ShowsSelectHint);
        if (Environment.GetEnvironmentVariable("PRFL_SCREENSHOTS") is { } folder)
            window.CaptureRenderedFrame()!.Save(Path.Combine(folder, "hidden.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        var link = window.GetVisualDescendants().OfType<HyperlinkButton>().Single(b => b.Content as string == "switch back");
        var point = link.TranslatePoint(new Point(link.Bounds.Width / 2, link.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("(2)", vm.SelectedThread?.Name);
        Assert.Null(vm.HiddenFunction);
        Assert.Equal("work", vm.SelectedFunction?.Name);
        Assert.Equal(20, vm.SelectedCall?.DurationMs);
        Assert.Equal(new DurationRange(15, 20.5), vm.Zoom);

        vm.SelectedCall = null;
        vm.Range = new DurationRange(0, 5);
        switchTo(3);
        switchTo(2);
        Assert.Equal(4, vm.Calls.Count);
        Assert.Null(vm.SelectedCall);
    });

    [Fact]
    public Task A_new_selection_in_another_thread_replaces_the_old_one() => InAppWithTwoThreads((window, switchTo) =>
    {
        var vm = window.ViewModel;
        switchTo(2);
        vm.SelectedFunction = vm.Functions.Single(f => f.Name == "work");
        vm.SelectedCall = vm.Calls[4];
        switchTo(3);
        vm.SelectedFunction = vm.Functions.Single(f => f.Name == "other");
        vm.SelectedCall = vm.Calls[0];
        switchTo(2);
        Assert.Equal("other", vm.SelectedFunction?.Name);
        Assert.Null(vm.SelectedCall);
        switchTo(3);
        Assert.Equal(3, vm.SelectedCall?.DurationMs);
    });

    [Fact]
    public Task Zooming_in_and_clicking_a_block_selects_that_call() => InApp(window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        // The plot area starts 64 pixels in and ends 16 from the right. 26 pixels at the bottom hold the axis.
        Point At(double ms, double up) => chart.TranslatePoint(new Point(
            64 + vm.Histogram!.PositionOf(ms) * (chart.Bounds.Width - 80), chart.Bounds.Height - 26 - up), window)!.Value;

        for (var i = 0; i < 5; i++)
        {
            window.MouseWheel(At(2.01, 20), new Vector(0, 1));
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(vm.Histogram!.IsZoomed);
        Assert.Equal(4, vm.Histogram.Counts.Sum());
        Assert.Equal(5, vm.Calls.Count);

        window.MouseDown(At(2.01, 5), MouseButton.Left);
        window.MouseUp(At(2.01, 5), MouseButton.Left);
        var bottom = vm.SelectedCall;
        window.MouseDown(At(2.01, chart.Bounds.Height * 0.7), MouseButton.Left);
        window.MouseUp(At(2.01, chart.Bounds.Height * 0.7), MouseButton.Left);
        Assert.Equal(2, bottom?.DurationMs);
        Assert.Equal(2, vm.SelectedCall?.DurationMs);
        Assert.NotSame(bottom, vm.SelectedCall);

        Pick(window, "other");
        Assert.Null(vm.Zoom);
        Pick(window, "work");
        vm.Range = new DurationRange(10, 30);
        vm.ZoomToRangeCommand.Execute(null);
        Assert.Equal(1, vm.Histogram.Counts.Sum());
        vm.ResetZoomCommand.Execute(null);
        Assert.Equal(5, vm.Histogram.Counts.Sum());
        return Task.CompletedTask;
    });

    [Fact]
    public Task Calls_in_a_crowded_bar_can_be_clicked() => InApp(window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        vm.Zoom = new DurationRange(1.2, 2.8);
        Dispatcher.UIThread.RunJobs();
        var h = vm.Histogram!;
        double X(double ms) => 64 + h.PositionOf(ms) * (chart.Bounds.Width - 80);
        CallRow? Click(double ms, double y)
        {
            var point = chart.TranslatePoint(new Point(X(ms), y), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            return vm.SelectedCall;
        }
        // Blocks are at least 6 pixels high, so how many of the 150 calls share a row depends on the height of the plot,
        // and that on the system's font. On a Mac, it's 5. There is 5% of empty space above the tallest bar.
        var plot = chart.Bounds.Height - 38;
        var rows = (int)Math.Round(150 / Math.Ceiling(6 * 150 * 1.05 / plot));
        Assert.InRange(rows, 15, 50);
        var bottom = chart.Bounds.Height - 29;
        Assert.Equal(5, new[] { 1.6, 1.8, 2, 2.2, 2.4 }.Select(ms => Click(ms, bottom)).Distinct().Count());
        Assert.Equal(rows, Enumerable.Range(0, rows).Select(i => Click(2, chart.Bounds.Height - 26 - (i + 0.5) * plot / 1.05 / rows)).Distinct().Count());
        SaveScreenshot(window, "crowded.png");
        return Task.CompletedTask;
    }, lengths: [.. Enumerable.Range(0, 200).Select(i => i % 4 == 0 ? 5 : 2)]);

    [Fact]
    public Task The_height_can_be_fitted_to_the_bars_in_view() => InApp(window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "FitButton");
        Assert.False(button.IsEffectivelyVisible);
        vm.Zoom = new DurationRange(8, 14);
        Dispatcher.UIThread.RunJobs();
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.Equal(1, vm.HeightShare);
        SaveScreenshot(window, "fit-before.png");
        button.Command!.Execute(null);
        // The tallest bar in view has 2 calls, and the tallest of all has 40.
        Assert.Equal(0.05, vm.HeightShare, 9);
        Assert.Equal("Full height", button.Content);
        // An empty place has no outline or tooltip.
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        Assert.Equal(0.05, chart.HeightShare, 9);
        window.MouseMove(chart.TranslatePoint(new Point(chart.Bounds.Width * 0.55, 60), window)!.Value);
        SaveScreenshot(window, "fit.png");

        // Moving around doesn't change the height, but another click fits it to what's there now.
        vm.Zoom = new DurationRange(1.5, 7);
        Assert.Equal(0.05, vm.HeightShare, 9);
        Assert.Equal("Fit height", vm.HeightText);
        vm.FitHeightCommand.Execute(null);
        Assert.Equal(1, vm.HeightShare);
        Assert.False(vm.FitHeightCommand.CanExecute(null));

        // A second click goes back, and so does resetting the zoom.
        vm.Zoom = new DurationRange(8, 14);
        vm.FitHeightCommand.Execute(null);
        vm.FitHeightCommand.Execute(null);
        Assert.Equal(1, vm.HeightShare);
        vm.FitHeightCommand.Execute(null);
        vm.ResetZoomCommand.Execute(null);
        Assert.Equal(1, vm.HeightShare);
        return Task.CompletedTask;
    }, lengths: [.. Enumerable.Repeat(2, 40), 9, 9, 10, 13, 20]);

    [Fact]
    public Task Bars_move_smoothly_when_they_split() => InApp(async window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
        HistogramChart.IsAnimated = true;
        try
        {
            async Task Settle(int atLeast = 3)
            {
                Assert.True(chart.IsMoving);
                var frames = 0;
                for (; chart.IsMoving && frames < 200; frames++)
                {
                    await Task.Delay(5);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();
                    if (frames == 4) SaveScreenshot(window, "moving.png");
                }
                Assert.InRange(frames, atLeast, 199);
            }
            var wide = vm.Histogram!.BinWidth;
            vm.Zoom = new DurationRange(100, 210);
            Assert.Equal(wide / 2, vm.Histogram!.BinWidth, 6);
            await Settle();
            // Moving sideways changes no heights.
            vm.Zoom = new DurationRange(100, 160);
            await Settle(atLeast: 1);
            vm.FitHeightCommand.Execute(null);
            await Settle();
            vm.Zoom = null;
            await Settle();
            // Another function isn't a zoom.
            Pick(window, "other");
            Assert.False(chart.IsMoving);
        }
        finally { HistogramChart.IsAnimated = false; }
    }, lengths: [2, 3, 2, 110, 130, 150, 150, 151, 199, 200, 200, 200, 201, 202, 205, 210, 300]);

    [Fact]
    public Task Selecting_a_call_outside_the_zoomed_histogram_shows_it() => InApp(window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        vm.Zoom = new DurationRange(4, 5);
        var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == "CallGrid");
        grid.SelectedItem = vm.Calls[4];
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.Histogram!.IsInView(20));
        Assert.Equal(5, vm.Histogram.Counts.Sum());

        vm.Zoom = new DurationRange(4, 5);
        // The first point on the chart of calls over time is at its left edge, near the bottom.
        var chart = window.GetVisualDescendants().OfType<CallsChart>().Single();
        var first = chart.TranslatePoint(new Point(64, 12 + (chart.Bounds.Height - 38) * (1 - 2 / 21.0)), window)!.Value;
        window.MouseDown(first, MouseButton.Left);
        window.MouseUp(first, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(vm.Calls[0], vm.SelectedCall);
        Assert.True(vm.Histogram!.IsInView(2));

        // A call that's already visible doesn't move the view.
        var before = vm.Zoom = new DurationRange(vm.Calls[1].DurationMs - 0.5, vm.Calls[1].DurationMs + 0.5);
        vm.SelectedCall = vm.Calls[1];
        Assert.Equal(before, vm.Zoom);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Function_and_module_cells_show_their_full_text_in_a_tooltip() => InApp(window =>
    {
        void Check()
        {
            Dispatcher.UIThread.RunJobs();
            var cells = window.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == "FunctionGrid")
                .GetVisualDescendants().OfType<DataGridCell>().Where(c => c.IsEffectivelyVisible && c.DataContext is FunctionRow).ToList();
            var names = cells.Where(c => c.Classes.Contains("name")).ToList();
            Assert.NotEmpty(names);
            Assert.All(names, c => Assert.Equal(((FunctionRow)c.DataContext!).Name, ToolTip.GetTip(c)));
            Assert.All(cells.Where(c => c.Classes.Contains("module")), c => Assert.Equal(((FunctionRow)c.DataContext!).Module, ToolTip.GetTip(c)));
        }
        Check();
        // Rows are reused when the list changes.
        window.ViewModel.Search = "oth";
        Check();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_call_stack_follows_the_selection() => InApp(window =>
    {
        var vm = window.ViewModel;
        string Rows() => string.Join(", ", vm.StackRows.Select(r => $"{r.Name} {r.Total}".Trim()));
        Assert.Empty(vm.StackRows);
        Pick(window, "work");
        Assert.Equal("main 28.0 ms, ↑ Called by, work 28.0 ms", Rows());
        Assert.Equal("work", vm.SelectedStackRow?.Name);
        vm.SelectedCall = vm.Calls[4];
        Assert.Equal("main 20.0 ms, ↑ Called by, work 20.0 ms", Rows());
        vm.ShowAllStacksCommand.Execute(null);
        Assert.Equal("main 28.0 ms, ↑ Called by, work 28.0 ms", Rows());
        vm.Range = new DurationRange(0, 5);
        Assert.Equal("main 8.00 ms, ↑ Called by, work 8.00 ms", Rows());
        Dispatcher.UIThread.RunJobs();

        // Double-clicking a function selects it.
        var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == "StackGrid");
        Point At(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;
        var name = At(grid.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "main"));
        for (var i = 0; i < 2; i++) { window.MouseDown(name, MouseButton.Left); window.MouseUp(name, MouseButton.Left); }
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("main", vm.SelectedFunction?.Name);
        Assert.Equal(["main", "↓ Calls", "work", "other"], vm.StackRows.Select(r => r.Name));

        // The arrow hides and shows what a function called.
        void ClickArrow()
        {
            var arrow = At(grid.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.Classes.Contains("expander")));
            window.MouseDown(arrow, MouseButton.Left);
            window.MouseUp(arrow, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        ClickArrow();
        Assert.Equal(["main"], vm.StackRows.Select(r => r.Name));
        ClickArrow();
        Assert.Equal(["main", "↓ Calls", "work", "other"], vm.StackRows.Select(r => r.Name));
        return Task.CompletedTask;
    });

    [Fact]
    public async Task A_deep_call_stack_scrolls_to_the_selected_function()
    {
        // f0 calls f1, which calls f2, and so on.
        const int depth = 60;
        static string Join(Func<int, object> value) => string.Join(',', Enumerable.Range(0, depth).Select(value));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "deep.prfl");
            await File.WriteAllTextAsync(path, $$$"""
                {"meta":{"interval":1,"symbolicated":true},"libs":[],
                 "threads":[{"name":"main","processName":"deep","pid":"1","tid":2,
                   "samples":{"stack":[0,{{{depth - 1}}},{{{depth - 1}}},0],"time":[0,1,2,3]},
                   "stackTable":{"prefix":[{{{Join(i => i == 0 ? "null" : i - 1)}}}],"frame":[{{{Join(i => i)}}}]},
                   "frameTable":{"func":[{{{Join(i => i)}}}]},"funcTable":{"name":[{{{Join(i => i)}}}]},
                   "stringArray":[{{{Join(i => $"\"f{i}\"")}}}]}]}
                """, TestContext.Current.CancellationToken);
            await InApp(window =>
            {
                var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == "StackGrid");
                bool IsShown(string name) => grid.GetVisualDescendants().OfType<DataGridRow>().Any(r =>
                    r.IsEffectivelyVisible && r.DataContext is StackRow s && s.Name == name
                    && r.TranslatePoint(new Point(0, r.Bounds.Height), grid) is { } p && p.Y > 28 && p.Y <= grid.Bounds.Height);
                foreach (var name in (string[])["f40", "f5", "f59", "f0"])
                {
                    Pick(window, name);
                    Assert.True(IsShown(name), name);
                }
                // What it called shows too, and so does its caller.
                Pick(window, "f30");
                Assert.True(IsShown("f29") && IsShown("f32"));
                window.ViewModel.SelectedCall = window.ViewModel.Calls[0];
                Dispatcher.UIThread.RunJobs();
                Assert.True(IsShown("f30"));
                return Task.CompletedTask;
            }, path);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public Task Opening_another_recording_clears_the_selection() => InApp(async window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        vm.SelectedCall = vm.Calls[4];
        var folder = Directory.CreateTempSubdirectory();
        try { await vm.OpenAsync(WriteProfile(folder.FullName, [2, 2, 2, 2, 21])); }
        finally { folder.Delete(true); }
        Assert.Null(vm.Error);
        Assert.Null(vm.SelectedFunction);
        Assert.Null(vm.SelectedCall);
        Assert.Empty(vm.StackRows);
    });

    [Fact]
    public Task Searching_keeps_the_selected_function() => InApp(window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        vm.Search = "oth";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("other", Assert.Single(vm.Functions).Name);
        Assert.Equal("work", vm.SelectedFunction?.Name);
        vm.Search = "";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("work", vm.SelectedFunction?.Name);
        Assert.Equal(5, vm.Calls.Count);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Changing_filters_keeps_the_selected_function() => InApp(window =>
    {
        var vm = window.ViewModel;
        Pick(window, "work");
        vm.SelectedThread = vm.Threads[1];
        vm.IncludeRecursive = true;
        vm.LogScale = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("work", vm.SelectedFunction?.Name);
        Assert.Equal(5, vm.Histogram!.Counts.Sum());
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_bad_file_shows_an_error_and_keeps_the_open_profile() => InApp(async window =>
    {
        var path = Path.GetTempFileName();
        await window.ViewModel.OpenAsync(path);
        File.Delete(path);
        Assert.NotNull(window.ViewModel.Error);
        Assert.Equal(3, window.ViewModel.Functions.Count);
    });

    [Fact]
    public Task Saving_copies_the_recording_with_its_names() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = WriteProfile(folder.FullName);
            const string names = """{"string_table":["names"],"data":[]}""";
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "tiny.syms.json"), names);
            // Choosing the names file opens the recording it belongs to.
            await vm.OpenAsync(Path.Combine(folder.FullName, "tiny.syms.json"));
            Assert.Null(vm.Error);
            Pick(window, "work");

            var destination = Path.Combine(folder.FullName, "saved.prfl");
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "saved.syms.json"), "left over from a replaced recording");
            vm.PickSavePath = name => { Assert.Equal("tiny.prfl", name); return Task.FromResult<string?>(destination); };
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.Null(vm.Error);
            Assert.StartsWith("saved.prfl", vm.Title);
            Assert.Equal("work", vm.SelectedFunction?.Name);
            Assert.Equal(await File.ReadAllTextAsync(source), await File.ReadAllTextAsync(destination));
            Assert.Equal(names, await File.ReadAllTextAsync(Path.Combine(folder.FullName, "saved.syms.json")));

            // Saving over itself changes nothing, and a failed save is reported.
            vm.PickSavePath = _ => Task.FromResult<string?>(destination);
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.Null(vm.Error);
            vm.PickSavePath = _ => Task.FromResult<string?>(Path.Combine(folder.FullName, "missing", "x.prfl"));
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.NotNull(vm.Error);
            Assert.StartsWith("saved.prfl", vm.Title);
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task Only_files_with_the_recording_extension_open_or_save() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var title = vm.Title;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var json = Path.Combine(folder.FullName, "other.json");
            File.Copy(WriteProfile(folder.FullName), json);
            await vm.OpenAsync(json);
            Assert.Contains("use Import", vm.Error);
            Assert.Equal(title, vm.Title);

            var destination = Path.Combine(folder.FullName, "saved.json");
            vm.PickSavePath = _ => Task.FromResult<string?>(destination);
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.Contains(".prfl", vm.Error);
            Assert.False(File.Exists(destination));
        }
        finally { folder.Delete(true); }
    });

    [Theory]
    // How samply names its files, then zipped or unzipped afterwards.
    [InlineData("app.json", "app.syms.json", "app.json")]
    [InlineData("app.json.gz", "app.json.syms.json", "app.json.gz")]
    [InlineData("app.json.gz", "app.syms.json", "app.json.gz")]
    [InlineData("app.json", "app.json.syms.json", "app.json")]
    [InlineData("app.json.gz", "app.json.syms.json", "app.json.syms.json")]
    [InlineData("app.json", "app.syms.json", "app.syms.json")]
    public Task Profiles_from_samply_can_be_imported(string profile, string symbols, string chosen) => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string In(string name) => Path.Combine(folder.FullName, name);
            vm.SaveFolder = In("Recordings");
            void Write(string content)
            {
                using Stream file = File.Create(In(profile));
                using var stream = profile.EndsWith(".gz") ? new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest) : file;
                stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
            }
            var content = await File.ReadAllTextAsync(WriteProfile(folder.FullName));
            Write(content);
            const string names = """{"string_table":["names"],"data":[]}""";
            await File.WriteAllTextAsync(In(symbols), names);

            await vm.OpenOrImportAsync(In(chosen));
            Assert.Null(vm.Error);
            Assert.StartsWith("app.prfl", vm.Title);
            Assert.Equal(content, await File.ReadAllTextAsync(In("Recordings/app.prfl")));
            Assert.Equal(names, await File.ReadAllTextAsync(In("Recordings/app.syms.json")));
            Assert.Equal(In(Path.Combine("Recordings", "app.prfl")), Path.GetFullPath(vm.Recent.Load()[0]));
            SaveScreenshot(window, "import.png");

            // The same profile isn't copied twice, but another one with the same name is.
            await vm.ImportAsync(In(chosen));
            Assert.Equal(2, Directory.GetFiles(In("Recordings")).Length);
            Write(content + " ");
            await vm.ImportAsync(In(chosen));
            Assert.StartsWith("app-2.prfl", vm.Title);
            Assert.Equal(4, Directory.GetFiles(In("Recordings")).Length);

            // Other JSON leaves nothing behind.
            Write("""{"name":"not a profile"}""");
            await vm.ImportAsync(In(chosen));
            Assert.Contains("isn't a samply profile", vm.Error);
            Assert.StartsWith("app-2.prfl", vm.Title);
            Assert.Equal(4, Directory.GetFiles(In("Recordings")).Length);
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task Perf_text_opens_and_missing_names_are_explained() => InApp(async window =>
    {
        var vm = window.ViewModel;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            vm.SaveFolder = Path.Combine(folder.FullName, "Recordings");
            var path = Path.Combine(folder.FullName, "profile.txt");
            string Text(string name) => string.Concat(Enumerable.Range(0, 20).Select(i =>
                $"app 7/7 {5 + i / 1000.0:0.000000}: 1 cycles: \n\t 40{i:00} {(i % 5 == 0 ? "[unknown]" : name)} (/opt/app)\n\t 1234 {name}_caller (/opt/app)\n\n"));
            await File.WriteAllTextAsync(path, Text("work"));
            await vm.OpenOrImportAsync(path);
            Assert.StartsWith("profile.prfl", vm.Title);
            Assert.DoesNotContain("names", vm.Error ?? "");
            Pick(window, "work");
            SaveScreenshot(window, "perf.png");
            Assert.Equal(4, vm.Calls.Count);

            await File.WriteAllTextAsync(path, Text("[unknown]").Replace("[unknown]_caller", "[unknown]"));
            await vm.OpenOrImportAsync(path);
            Assert.StartsWith("profile-2.prfl", vm.Title);
            Assert.Contains("Most functions have no names", vm.Error);
            await vm.OpenOrImportAsync(folder.FullName);
            Assert.Contains("isn't a VTune result", vm.Error);
            Assert.StartsWith("profile-2.prfl", vm.Title);
        }
        finally { folder.Delete(true); }
    });

    [Fact]
    public Task A_running_process_can_be_found_and_selected() => InApp(async window =>
    {
        using var child = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") { CreateNoWindow = true } : new ProcessStartInfo("sleep", "60"))!;
        var form = new RecordingForm { ShowSystemProcesses = true };
        var dialog = new RecordWindow { DataContext = form };
        dialog.Show();
        try
        {
            form.Attach = true;
            await form.RefreshProcessesCommand.ExecutionTask!;
            Assert.DoesNotContain(form.Processes, p => p.Id == Environment.ProcessId);
            Assert.False(form.Validate());

            form.ProcessSearch = child.Id.ToString();
            SelectChild();
            Dispatcher.UIThread.RunJobs();
            Assert.True(form.Validate());
            Assert.Equal(child.Id, form.ToOptions().AttachPid);

            form.ProcessSearch = "no such process";
            Dispatcher.UIThread.RunJobs();
            Assert.Null(form.SelectedProcess);

            form.ProcessSearch = child.Id.ToString();
            SelectChild();
            child.Kill();
            child.WaitForExit();
            Assert.False(form.Validate());
            Assert.Contains("no longer running", form.Problem);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            dialog.Close();
        }

        void SelectChild()
        {
            // macOS protects its own "sleep" program, so pretend it's an ordinary one, then check the protected case too.
            var process = form.Processes.Single(p => p.Id == child.Id);
            form.Processes = [process with { IsProtected = true }];
            form.SelectedProcess = form.Processes[0];
            Assert.False(form.Validate());
            Assert.Contains("hardened runtime", form.Problem);
            form.Processes = [process with { IsProtected = false }];
            form.SelectedProcess = form.Processes[0];
        }
    });

    [Fact]
    public Task A_protected_app_can_be_recorded_from_a_copy() => InApp(async _ =>
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(workload is null || samply is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        var cancel = TestContext.Current.CancellationToken;
        // macOS has two paths for its temporary folder, and processes have the long one.
        var folder = "/private" + Directory.CreateTempSubdirectory().FullName;
        var app = Path.Combine(folder, "Protected game.app");
        var program = Path.Combine(app, "Contents", "MacOS", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(program)!);
        File.Copy(workload, program);
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict><key>CFBundleExecutable</key><string>game</string><key>CFBundleIdentifier</key><string>com.example.prfl-test</string>
            <key>CFBundlePackageType</key><string>APPL</string><key>LSUIElement</key><true/></dict></plist>
            """);
        using (var sign = Process.Start("codesign", ["--force", "--options", "runtime", "--sign", "-", app])) await sign.WaitForExitAsync(cancel);
        using var original = Process.Start(program);
        int? copy = null;
        var form = new RecordingForm { CopiesFolder = Path.Combine(folder, "copies"), Attach = true };
        var dialog = new RecordWindow { DataContext = form };
        dialog.Show();
        try
        {
            await form.RefreshProcessesCommand.ExecutionTask!;
            Assert.Null(form.CopyText);
            form.SelectedProcess = form.Processes.Single(p => p.Id == original.Id);
            Assert.True(form.SelectedProcess.IsProtected);
            Assert.False(form.Validate());
            Assert.Contains("Open a copy", form.Problem);
            form.ProcessSearch = "game";
            SaveScreenshot(dialog, "copy.png");
            // As the window asks for. The list still has it.
            original.Kill();
            await original.WaitForExitAsync(cancel);

            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CopyButton").Command!.Execute(null);
            await form.OpenCopyCommand.ExecutionTask!;
            Assert.Null(form.Problem);
            copy = form.SelectedProcess?.Id;
            Assert.NotNull(copy);
            Assert.Equal(Path.Combine(folder, "copies", "Protected game.app", "Contents", "MacOS", "game"), RunningProcess.PathOf(copy.Value));
            Assert.Null(form.CopyText);
            Assert.True(form.Validate());
            SaveScreenshot(dialog, "copy-open.png");

            var recording = Recorder.Start(samply, form.ToOptions(), Path.Combine(folder, "a.prfl"));
            await recording.Started;
            await Task.Delay(500, cancel);
            recording.Stop();
            var profile = await ProfileLoader.LoadAsync(await recording.WaitAsync(), cancel: cancel);
            Assert.Contains(profile.Functions, f => f is { Name: "spin", Module: "game" });
            // The original keeps its protection.
            using var check = Process.Start(new ProcessStartInfo("codesign", ["-dv", app]) { RedirectStandardError = true })!;
            Assert.Contains("runtime", await check.StandardError.ReadToEndAsync(cancel));
        }
        finally
        {
            dialog.Close();
            if (!original.HasExited) original.Kill();
            if (copy is { } id) Process.GetProcessById(id).Kill();
            Directory.Delete(folder, true);
        }
    });

    [Fact]
    public async Task Screenshots()
    {
        var folder = Environment.GetEnvironmentVariable("PRFL_SCREENSHOTS");
        var profile = Environment.GetEnvironmentVariable("PRFL_KEEP");
        Assert.SkipWhen(folder is null || !File.Exists(profile), "Needs PRFL_SCREENSHOTS and a recording in PRFL_KEEP.");
        await InApp(async window =>
        {
            void Save(string name) { Dispatcher.UIThread.RunJobs(); window.CaptureRenderedFrame()!.Save(Path.Combine(folder!, name), new Avalonia.Media.Imaging.PngBitmapEncoderOptions()); }
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Save("empty.png");
            Pick(window, "mixed_speed");
            window.ViewModel.SelectedCall = window.ViewModel.Calls[9];
            Save("light.png");
            window.ViewModel.Zoom = new DurationRange(4.95, 5.05);
            window.ViewModel.SelectedCall = window.ViewModel.Calls[3];
            Save("zoomed.png");
            Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
            Pick(window, "very_short");
            window.ViewModel.LogScale = true;
            var h = window.ViewModel.Histogram!;
            window.ViewModel.Range = new DurationRange(0, h.Edges[h.Edges.Length / 2]);
            var chart = window.GetVisualDescendants().OfType<HistogramChart>().Single();
            window.MouseMove(chart.TranslatePoint(new Point(chart.Bounds.Width * 0.4, chart.Bounds.Height / 2), window)!.Value);
            Save("dark.png");
            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            window.ViewModel.LogScale = false;
            window.ViewModel.ViewIndex = MainViewModel.CodeTab;
            Pick(window, "slow_and_fast_lines");
            Save("code.png");
            Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
            Save("code-dark.png");
            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            var dialog = new RecordWindow { DataContext = new RecordingForm() };
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            dialog.CaptureRenderedFrame()!.Save(Path.Combine(folder!, "record.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            var form = (RecordingForm)dialog.DataContext;
            form.Attach = true;
            await form.RefreshProcessesCommand.ExecutionTask!;
            // Use made-up processes, so that screenshots don't show what is running on this computer.
            form.Processes = [new(4211, "my-game", "", DateTime.Now, false), new(803, "renderer", "", DateTime.Now.AddDays(-2), false) { IsProtected = true }];
            form.SelectedProcess = form.Processes[1];
            form.Validate();
            Dispatcher.UIThread.RunJobs();
            dialog.CaptureRenderedFrame()!.Save(Path.Combine(folder!, "attach.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            dialog.Close();
        }, profile);
    }
}

/// <summary>The UI tests share one Avalonia application, and the recording test needs a quiet machine.</summary>
[CollectionDefinition("Serial", DisableParallelization = true)]
public class SerialCollection;
