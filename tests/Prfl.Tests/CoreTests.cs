using Prfl.Core;
using Xunit;

namespace Prfl.Tests;

public class ReconstructionTests
{
    private const int Main = 0, Work = 1, Inner = 2, Other = 3;

    private static StackEntry E(int function, long address, bool ends = true) => new(function, address, ends);

    private static List<Call> Run(double[] times, params StackEntry[][] stacks)
    {
        var calls = new List<Call>();
        CallReconstructor.Reconstruct(new ThreadSamples
        {
            TimesMs = times, Stacks = stacks, CpuDeltasMs = [.. times.Select(_ => 0.5)],
            StackIndexes = [.. stacks.Select((s, i) => s.Length == 0 ? -1 : i)],
        }, 0, 1, calls.Add);
        return calls;
    }

    [Fact]
    public void Same_function_in_consecutive_samples_is_one_call()
    {
        var calls = Run([0, 1, 2, 3, 4],
            [E(Main, 10)], [E(Main, 11), E(Work, 20)], [E(Main, 11), E(Work, 21)], [E(Main, 11), E(Work, 22)], [E(Main, 12)]);
        var work = Assert.Single(calls, c => c.FunctionId == Work);
        Assert.Equal(0.5, work.StartMs);
        Assert.Equal(3, work.DurationMs);
        Assert.Equal(3, work.Samples);
        Assert.Equal(1.5, work.CpuMs);
        Assert.False(work.IsTruncated);
        Assert.True(Assert.Single(calls, c => c.FunctionId == Main).IsTruncated);
    }

    [Fact]
    public void A_changed_call_site_starts_a_new_call()
    {
        var calls = Run([0, 1, 2, 3], [E(Main, 10)], [E(Main, 11), E(Work, 20)], [E(Main, 12), E(Work, 20)], [E(Main, 13)]);
        Assert.Equal(2, calls.Count(c => c.FunctionId == Work));
        Assert.Single(calls, c => c.FunctionId == Main);
    }

    [Fact]
    public void Moving_within_the_running_function_does_not_split_it()
    {
        var calls = Run([0, 1, 2], [E(Main, 11), E(Work, 20)], [E(Main, 11), E(Work, 25), E(Inner, 30)], [E(Main, 11), E(Work, 27)]);
        Assert.Single(calls, c => c.FunctionId == Work);
    }

    [Fact]
    public void Inlined_functions_are_separate_calls_inside_one_frame()
    {
        var calls = Run([0, 1, 2], [E(Main, 10)], [E(Main, 11, false), E(Inner, 11)], [E(Main, 12, false), E(Inner, 12)]);
        Assert.Single(calls, c => c.FunctionId == Main);
        Assert.Equal(2, Assert.Single(calls, c => c.FunctionId == Inner).Samples);
    }

    [Fact]
    public void Recursive_calls_are_marked()
    {
        var calls = Run([0, 1], [E(Main, 1), E(Work, 2), E(Work, 3)], [E(Main, 1)]);
        Assert.Equal([true, false], calls.Where(c => c.FunctionId == Work).Select(c => c.IsRecursive));
    }

    [Fact]
    public void A_single_broken_stack_does_not_split_calls()
    {
        var calls = Run([0, 1, 2], [E(Main, 11), E(Work, 20)], [E(Other, 99)], [E(Main, 11), E(Work, 20)]);
        Assert.Single(calls, c => c.FunctionId == Work);
        Assert.DoesNotContain(calls, c => c.FunctionId == Other);
    }

    [Fact]
    public void A_gap_with_the_same_stack_on_both_sides_counts_as_one_call()
    {
        var calls = Run([0, 1, 21, 22], [E(Main, 10)], [E(Main, 11), E(Work, 20)], [E(Main, 11), E(Work, 20)], [E(Main, 12)]);
        Assert.Equal(21, Assert.Single(calls, c => c.FunctionId == Work).DurationMs);
    }

    [Fact]
    public void A_gap_with_different_stacks_is_not_added_to_either_call()
    {
        var calls = Run([0, 1, 51, 52], [E(Main, 10)], [E(Main, 11), E(Work, 20)], [E(Main, 12), E(Other, 30)], [E(Main, 13)]);
        Assert.Equal(1, Assert.Single(calls, c => c.FunctionId == Work).DurationMs);
        Assert.Equal(1, Assert.Single(calls, c => c.FunctionId == Other).DurationMs);
    }
}

public class ProfileSummaryTests
{
    [Fact]
    public void Ranks_functions_by_their_own_time_and_credits_library_time_to_the_program()
    {
        const int main = 0, work = 1, library = 2, sleep = 3;
        static StackEntry[] Stack(params int[] functions) => [.. functions.Select(f => new StackEntry(f, f, true))];
        // "work" calls a library for 2 of its 3 ms of CPU time, then "main" sleeps. The fourth sample is a broken stack.
        var samples = CallReconstructor.Reconstruct(new ThreadSamples
        {
            TimesMs = [0, 1, 2, 3, 4, 5, 105], StackIndexes = [0, 1, 2, 3, 2, 4, 4],
            Stacks = [Stack(main), Stack(main, work), Stack(main, work, library), Stack(sleep), Stack(main, sleep)],
            CpuDeltasMs = [0, 1, 1, 0.5, 0.5, 0, 0.1],
        }, 0, 1, _ => { });
        static Profile Profile(ThreadSamples[] samples) => new()
        {
            Path = "", IntervalMs = 1, IsSymbolicated = true, CallsByFunction = [], Samples = samples,
            Functions = [new(0, "main", "App.exe"), new(1, "work", "app.exe"), new(2, "library", "lib.dll"), new(3, "sleep", "lib.dll")],
            Threads = [new ThreadInfo(0, "", "app", "", "", 7)],
        };
        var s = ProfileSummary.Build(Profile([samples]));
        Assert.Equal(105, s.LengthMs);
        Assert.Equal(3.1, s.CpuMs, 6);
        Assert.Equal([library, work, sleep, main], s.Functions.Select(f => f.Id));
        Assert.Equal(2, s.Functions[0].CpuMs, 6);
        Assert.Equal([work, main], s.OwnFunctions.Select(f => f.Id));
        Assert.Equal(3, s.OwnFunctions[0].CpuMs, 6);
        Assert.Equal(1, s.OwnFunctions.Sum(f => f.Share), 6);
        Assert.Equal(101, s.OwnFunctions[1].ElapsedMs, 6);
        Assert.Equal(105, s.Threads[0].ElapsedMs, 6);
        Assert.Equal(6, s.SampleCount); // Without the broken one.

        // Only the time in a range counts, also where a sample stands for time on both sides of its edge.
        var part = ProfileSummary.Build(Profile([samples]), new TimeRange(1.75, 25));
        Assert.Equal((23.25, 3, 2), (part.LengthMs, part.SampleCount, part.CpuMs));
        Assert.Equal(23.25, part.Threads[0].ElapsedMs, 6);
        // The library runs until 4.5, because the broken stack in between is ignored. Then the sleep starts.
        Assert.Equal(2.75, part.Functions.Single(f => f.Id == library).ElapsedMs, 6);
        Assert.Equal(20.5, part.Functions.Single(f => f.Id == sleep).ElapsedMs, 6);
    }
}

public class LoopFinderTests
{
    private const int Main = 0, Setup = 1, Run = 2, Wait = 3, Update = 4, Render = 5;

    // One sample per millisecond, each 1 ms of CPU time except while waiting.
    private static Profile Run_(params int[][] stacks)
    {
        var calls = Enumerable.Range(0, 6).Select(_ => new List<Call>()).ToArray();
        var lanes = new List<List<Call>>();
        var samples = CallReconstructor.Reconstruct(new ThreadSamples
        {
            TimesMs = [.. stacks.Select((_, i) => (double)i)], StackIndexes = [.. stacks.Select((_, i) => i)],
            Stacks = [.. stacks.Select(s => s.Select(f => new StackEntry(f, f, true)).ToArray())],
            CpuDeltasMs = [.. stacks.Select(s => s[^1] == Wait ? 0.01 : 1)],
        }, 0, 1, c =>
        {
            calls[c.FunctionId].Add(c);
            while (lanes.Count <= c.Depth) lanes.Add([]);
            lanes[c.Depth].Add(c);
        });
        return new Profile
        {
            Path = "", IntervalMs = 1, IsSymbolicated = true, Threads = [new ThreadInfo(0, "", "game", "", "", stacks.Length)],
            Functions = [.. Enumerable.Range(0, 6).Select(i => new FunctionInfo(i, $"{i}", i is Main or Update or Render ? OwnModule : "system"))],
            CallsByFunction = calls, Samples = [samples], Lanes = [lanes],
        };
    }

    private static string OwnModule = "game";

    private static IEnumerable<int[]> Repeat(int times, params int[][] stacks) => Enumerable.Repeat(stacks, times).SelectMany(s => s);

    [Fact]
    public void Finds_the_work_of_a_loop_and_not_its_waiting()
    {
        // Each turn of the game loop waits for 6 ms, updates for 3 and renders for 1. Setup repeats something only at the start.
        int[] wait = [Main, Run, Wait], update = [Main, Run, Update], render = [Main, Run, Render];
        var p = Run_([.. Repeat(10, [Main, Setup], [Main]), .. Repeat(20, wait, wait, wait, wait, wait, wait, update, update, update, render)]);
        var loops = LoopFinder.Find(p);
        Assert.Equal([Update, Render, Wait], loops.Select(l => l.FunctionId));
        Assert.Equal(20, loops[0].StartsMs.Count);
        Assert.Equal(10, loops[0].TypicalMs);
        Assert.Equal(25.5, loops[0].StartsMs[0]);
    }

    [Theory]
    [InlineData("game", Update)] // The program's own function for each frame.
    [InlineData("engine", Setup)] // Its code can't be recognized, so the first function that is called steadily.
    public void Finds_the_frames_inside_an_event_loop(string module, int expected)
    {
        // The system function Run waits for events and handles frames every 10 ms. It returns now and then, but not for each frame.
        int[] wait = [Main, Run, Wait], frame = [Main, Run, Setup, Update];
        int[][] turn = [wait, wait, wait, wait, wait, wait, wait, frame, frame, frame];
        int[] returnsAfter = [1, 1, 9, 2, 1, 14, 1, 3, 1, 8];
        OwnModule = module;
        try
        {
            var loop = LoopFinder.Find(Run_([.. returnsAfter.SelectMany(n => Repeat(n, turn).Append([Main]))]))[0];
            Assert.Equal((expected, returnsAfter.Sum()), (loop.FunctionId, loop.StartsMs.Count));
            Assert.Equal(10, loop.TypicalMs);
        }
        finally { OwnModule = "game"; }
    }

    [Fact]
    public void Finds_nothing_without_a_loop()
    {
        Assert.Empty(LoopFinder.Find(Run_([.. Enumerable.Repeat((int[])[Main, Update], 50), .. Enumerable.Repeat((int[])[Main, Render], 50)])));
        Assert.Empty(LoopFinder.Find(Run_([.. Repeat(20, [Main, Setup], [Main]), .. Enumerable.Repeat((int[])[Main, Render], 200)])));
    }

    [Fact]
    public void Any_function_can_be_used_as_the_loop()
    {
        var loop = LoopFinder.From(Run_([.. Repeat(3, [Main], [Main, Update], [Main, Update])]), Update, 0);
        Assert.Equal([0.5, 3.5, 6.5], loop.StartsMs);
    }
}

public class CallLaneTests
{
    private static Call At(double start, double duration) => new(0, 0, start, duration, 1, null, false, false, 0, 0);

    [Fact]
    public void Finds_the_call_at_a_time()
    {
        Call[] calls = [At(0, 1), At(1, 2), At(5, 0.01), At(10, 5)];
        Assert.Equal(calls[0], CallLane.At(calls, 0));
        Assert.Equal(calls[1], CallLane.At(calls, 1));
        Assert.Equal(calls[3], CallLane.At(calls, 14.9));
        Assert.Null(CallLane.At(calls, 4));
        Assert.Null(CallLane.At(calls, 15));
        // Short calls can be found from nearby, but a call right at the time comes first.
        Assert.Equal(calls[2], CallLane.At(calls, 4.9, 0.2));
        Assert.Equal(calls[1], CallLane.At(calls, 1.1, 0.2));
        Assert.Equal(2, CallLane.FirstEndingAfter(calls, 3));
        Assert.Equal(4, CallLane.FirstEndingAfter(calls, 99));
    }

    [Theory]
    [InlineData(1500, 500, "1.5 s")]
    [InlineData(1234, 1, "1.234 s")]
    [InlineData(0.25, 0.05, "0.00025 s")]
    public void Times_show_enough_decimals(double ms, double step, string expected) =>
        Assert.Equal(expected, DurationFormat.TimeInRecording(ms, step));
}

public class RecentRecordingsTests
{
    [Fact]
    public void Keeps_the_latest_first_without_repeats()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string At(string name) => Path.Combine(folder.FullName, name);
            // Recordings that already exist fill the list at first, but not after it has been cleared.
            File.WriteAllText(At("old.prfl"), "");
            File.SetLastWriteTimeUtc(At("old.prfl"), DateTime.UtcNow.AddDays(-1));
            File.WriteAllText(At("new.prfl"), "");
            File.WriteAllText(At("new.syms.json"), "");
            RecentRecordings Open() => new(At("sub/recent.json"), folder.FullName);
            Assert.Equal([At("new.prfl"), At("old.prfl")], Open().Load());
            Open().Add(At("old.prfl"));
            Assert.Equal([At("old.prfl"), At("new.prfl")], Open().Load());
            Open().Clear();
            Assert.Empty(Open().Load());

            for (var i = 0; i < 12; i++) Open().Add(At($"{i}.prfl"));
            Assert.Equal(10, Open().Load().Count);
            Assert.Equal(At("11.prfl"), Open().Load()[0]);
            Open().Remove(At("11.prfl"));
            Assert.Equal(At("10.prfl"), Open().Load()[0]);

            File.WriteAllText(At("sub/recent.json"), "damaged");
            Assert.Empty(Open().Load());
            Open().Add(At("a.prfl"));
            Assert.Equal([At("a.prfl")], Open().Load());
        }
        finally { folder.Delete(true); }
    }
}

public class SavedViewsTests
{
    private sealed record View(string Text, double Number);

    [Fact]
    public void Views_survive_restarts_and_damaged_files_are_ignored()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "views");
            Assert.Null(new SavedViews(path).Load<View>("a"));
            new SavedViews(path).Save("a", new View("x", double.PositiveInfinity));
            Assert.Equal(new View("x", double.PositiveInfinity), new SavedViews(path).Load<View>("a"));
            File.WriteAllText(Path.Combine(path, "a.json"), "{");
            Assert.Null(new SavedViews(path).Load<View>("a"));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Recordings_are_recognized_by_their_content()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string Name(string file, string content)
            {
                File.WriteAllText(Path.Combine(folder.FullName, file), content);
                return SavedViews.NameFor(Path.Combine(folder.FullName, file));
            }
            var large = new string('x', 200_000);
            Assert.Equal(Name("a", large + "1"), Name("b", large + "1"));
            Assert.NotEqual(Name("a", large + "1"), Name("b", large + "2"));
            Assert.NotEqual(Name("a", large), Name("b", large + "x"));
        }
        finally { folder.Delete(true); }
    }
}

public class ImportTests
{
    /// <summary>Calls "work" for 3 and 5 ms at 1 ms, each from its own place in "main". "helper" is inlined in it.</summary>
    private static string PerfText(string events = "cpu-clock:u", bool times = true)
    {
        var text = new System.Text.StringBuilder("# ========\n# captured on: today\n");
        for (var i = 0; i < 10; i++)
        {
            var (isWork, site) = (i is (>= 1 and < 4) or (>= 5), i < 4 ? "401100" : "401200");
            // perf pads names on the left. This one has a space, and "dd" looks like an address.
            var time = times ? $"[003] {100 + i / 1000.0:0.000000}:     " : "";
            text.Append($"         my dd  70/71 {time}1000000 {events}: \n");
            if (isWork) text.Append($"\t          40200{i} helper (inlined)\n\t          40200{i} work(int, char)+0x1{i} (/opt/app/prog (deleted))\n");
            text.Append($"\t          {site} main+0x20 (/opt/app/prog (deleted))\n\tffffffff8104f45a [unknown] ([kernel.kallsyms])\n\n");
            if (!times) continue;
            text.Append($"swapper     0 [000] {100 + i / 1000.0:0.000000}:     1000000 {events}: \n\tffffffff8104f45a idle ([kernel.kallsyms])\n\n");
            text.Append($"my dd  70/71 [003] {100 + i / 1000.0:0.000000}:     1 page-faults: \n\t          401100 other (/opt/app/prog)\n\n");
        }
        return text.ToString();
    }

    private static Task<ImportedProfile> Import(string source, string folder, string? samply = null) =>
        ProfileLoader.ImportAsync(source, folder, samply, cancel: TestContext.Current.CancellationToken);

    private static async Task InFolder(Func<Func<string, string>, Task> test)
    {
        var folder = Directory.CreateTempSubdirectory();
        try { await test(name => Path.Combine(folder.FullName, name)); }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("cpu-clock:u")]
    [InlineData("cpu_core/cycles/P")]
    public Task Text_from_perf_script_keeps_names_and_durations(string events) => InFolder(async at =>
    {
        await File.WriteAllTextAsync(at("profile.txt"), PerfText(events));
        var imported = await Import(at("profile.txt"), at("out"));
        Assert.Null(imported.Warning);
        Assert.Equal(at(Path.Combine("out", "profile.prfl")), imported.Path);
        var profile = await ProfileLoader.LoadAsync(imported.Path);

        var thread = Assert.Single(profile.Threads);
        Assert.Equal(("my dd", 10), (thread.Name, thread.SampleCount));
        Assert.Equal(1, profile.IntervalMs);
        Assert.False(profile.IsMostlyUnnamed);
        Assert.Equal(["0xffffffff8104f45a kernel", "helper prog", "main prog", "work(int, char) prog"], profile.Functions.Select(f => $"{f.Name} {f.Module}").Order(StringComparer.Ordinal));
        foreach (var name in new[] { "work(int, char)", "helper" })
        {
            var calls = profile.CallsByFunction[profile.Functions.Single(f => f.Name == name).Id];
            Assert.Equal([3, 5], calls.Select(c => c.Samples));
            Assert.Equal(3, calls[0].DurationMs, 0.01);
            Assert.Equal(3, calls[0].CpuMs!.Value, 0.01);
        }
    });

    [Fact]
    public Task Perf_samples_that_cannot_time_calls_are_explained() => InFolder(async at =>
    {
        await File.WriteAllTextAsync(at("a.txt"), PerfText(times: false));
        Assert.Contains("perf script again", (await Assert.ThrowsAsync<InvalidDataException>(() => Import(at("a.txt"), at("out")))).Message);
        await File.WriteAllTextAsync(at("b.txt"), PerfText("page-faults"));
        Assert.Contains("aren't reliable", (await Import(at("b.txt"), at("out"))).Warning);
        await File.WriteAllTextAsync(at("c.txt"), "Dear diary,\n\nnothing 12 happened: today\n");
        Assert.Contains("isn't a profile", (await Assert.ThrowsAsync<InvalidDataException>(() => Import(at("c.txt"), at("out")))).Message);
        Assert.Single(Directory.GetFiles(at("out")));
    });

    [Fact]
    public Task Windows_traces_and_VTune_totals_are_explained() => InFolder(async at =>
    {
        async Task<string> ErrorFor(string path) => (await Assert.ThrowsAsync<InvalidDataException>(() => Import(path, at("out"), "samply"))).Message;
        await File.WriteAllTextAsync(at("trace.etl"), "trace");
        if (!OperatingSystem.IsWindows()) Assert.Contains("only be imported on Windows", await ErrorFor(at("trace.etl")));
        Directory.CreateDirectory(at("r000hs/data.0"));
        Assert.Contains("isn't a VTune result", await ErrorFor(at("r000hs")));
        await File.WriteAllTextAsync(at("r000hs/r000hs.vtune"), "");
        Assert.Contains("VTune only exports totals", await ErrorFor(at("r000hs")));
        Assert.Contains("VTune only exports totals", await ErrorFor(at("r000hs/r000hs.vtune")));
        Assert.Contains("VTune only exports totals", await ErrorFor(at("x.tb7")));
    });

    /// <summary>samply's own reading of perf.data is replaced by a script.</summary>
    [Theory]
    [InlineData("perf.data", "perf.data", "perf")]
    [InlineData("r000ue/data.0/samples.perf", "r000ue", "r000ue")]
    [InlineData("r000ue/data.0/samples.perf", "r000ue/r000ue.vtune", "r000ue")]
    public Task Perf_data_is_read_by_samply(string file, string chosen, string name) => InFolder(async at =>
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a shell script.");
        Directory.CreateDirectory(Path.GetDirectoryName(at(file))!);
        await File.WriteAllTextAsync(at(file), "PERFILE2...");
        if (chosen != file) await File.WriteAllTextAsync(at("r000ue/r000ue.vtune"), "");
        await File.WriteAllTextAsync(at("text"), PerfText());
        var converted = (await Import(at("text"), at("converted"))).Path;
        await File.WriteAllTextAsync(at("samply"), $"#!/bin/sh\n[ \"$1\" = import ] && [ \"$2\" = '{at(file)}' ] && cp '{converted}' \"$5\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(at("samply"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var imported = await Import(at(chosen), at("out"), at("samply"));
        Assert.Equal(at($"out/{name}.prfl"), imported.Path);
        Assert.Contains("without function names", imported.Warning); // The script has no symbol server.
        Assert.Equal(await File.ReadAllTextAsync(converted), await File.ReadAllTextAsync(imported.Path));
        Assert.Contains("needs samply", (await Assert.ThrowsAsync<InvalidDataException>(() => Import(at(chosen), at("out")))).Message);
    });
}

public class CallTreeTests
{
    private const int Main = 0, Work = 1, Inner = 2, Other = 3;

    private static StackEntry E(int function, long address) => new(function, address, true);

    private static Profile Run(double[] times, params StackEntry[][] stacks)
    {
        var calls = Enumerable.Range(0, 4).Select(_ => new List<Call>()).ToArray();
        var samples = CallReconstructor.Reconstruct(
            new ThreadSamples { TimesMs = times, Stacks = stacks, StackIndexes = [.. stacks.Select((_, i) => i)] }, 0, 1, c => calls[c.FunctionId].Add(c));
        return new Profile { Path = "", IntervalMs = 1, IsSymbolicated = true, Functions = [], Threads = [], CallsByFunction = calls, Samples = [samples] };
    }

    private static string Show(CallTreeNode node) => string.Concat(node.Children.OrderBy(c => c.FunctionId).Select(c =>
        $"{c.FunctionId}{(c.IsTarget ? "*" : "")}:{c.TotalMs}/{c.SelfMs}({Show(c)})"));

    [Fact]
    public void Shows_callers_and_what_was_called_with_times()
    {
        // The third sample is a broken stack, which is left out.
        var p = Run([0, 1, 2, 3, 4, 5], [E(Main, 1)], [E(Main, 2), E(Work, 3)], [E(Other, 9)],
            [E(Main, 2), E(Work, 4), E(Inner, 5)], [E(Main, 2), E(Work, 6)], [E(Main, 1)]);
        Assert.Equal("0:4/0(1*:4/2.5(2:1.5/1.5()))", Show(CallTree.Build(p, p.CallsByFunction[Work])));
        Assert.Equal("0:1.5/0(1:1.5/0(2*:1.5/1.5()))", Show(CallTree.Build(p, p.CallsByFunction[Inner])));
        // "Work" ran from 0.5 to 4.5 and called "Inner" from 2 to 3.5. Functions without time in the range are left out.
        Assert.Equal("0:1.5/0(1*:1.5/1(2:0.5/0.5()))", Show(CallTree.Build(p, p.CallsByFunction[Work], new TimeRange(3, 9))));
        Assert.Equal("0:0.5/0(1*:0.5/0.5())", Show(CallTree.Build(p, p.CallsByFunction[Work], new TimeRange(4, 9))));
    }

    [Fact]
    public void Time_in_a_long_gap_goes_to_the_functions_running_on_both_sides()
    {
        var p = Run([0, 1, 11, 12], [E(Main, 1)], [E(Main, 2), E(Work, 3), E(Inner, 4)], [E(Main, 2), E(Work, 5), E(Other, 6)], [E(Main, 1)]);
        Assert.Equal("0:11/0(1*:11/9(2:1/1()3:1/1()))", Show(CallTree.Build(p, p.CallsByFunction[Work])));
    }

    [Fact]
    public void Nested_recursive_calls_are_counted_once()
    {
        var p = Run([0, 1, 2], [E(Main, 1)], [E(Main, 2), E(Work, 3), E(Work, 4)], [E(Main, 1)]);
        Assert.Equal(2, p.CallsByFunction[Work].Count);
        Assert.Equal("0:1/0(1*:1/0(1:1/1()))", Show(CallTree.Build(p, p.CallsByFunction[Work])));
        Assert.Equal("0:1/0(1:1/0(1*:1/1()))", Show(CallTree.Build(p, p.CallsByFunction[Work].Where(c => c.IsRecursive))));
    }
}

public class AppSettingsTests
{
    [Fact]
    public void Are_kept_and_survive_a_damaged_file()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "prfl", "settings.json");
            var defaults = new AppSettings(path);
            Assert.Equal((null, 8000, Appearance.System, false), (defaults.RecordingsFolder, defaults.Rate, defaults.Appearance, defaults.ReopensTabs));
            Assert.False(File.Exists(path)); // Only looking changes nothing.
            (defaults.RecordingsFolder, defaults.Rate, defaults.Appearance, defaults.ReopensTabs) = (folder.FullName, 4000, Appearance.Dark, true);
            var loaded = new AppSettings(path);
            Assert.Equal((folder.FullName, 4000, Appearance.Dark, true), (loaded.RecordingsFolder, loaded.Rate, loaded.Appearance, loaded.ReopensTabs));

            // Values from a newer version, or changed by hand, don't spoil the others.
            File.WriteAllText(path, """{"RecordingsFolder":"somewhere","Rate":3,"Appearance":"Sepia","ReopensTabs":true,"New":1}""");
            loaded = new AppSettings(path);
            Assert.Equal((null, 8000, Appearance.System, true), (loaded.RecordingsFolder, loaded.Rate, loaded.Appearance, loaded.ReopensTabs));
            File.WriteAllText(path, "{");
            Assert.Equal(8000, new AppSettings(path).Rate);
        }
        finally { folder.Delete(true); }
    }
}

public class ComparisonTests
{
    [Theory]
    [InlineData(new double[] { 1, 2, 3 }, new double[] { 3, 2, 1 }, 0)]
    [InlineData(new double[] { 1, 2, 3 }, new double[] { 2, 3, 4 }, 1)]
    // The average is the same, but every call changed.
    [InlineData(new double[] { 5, 5 }, new double[] { 1, 9 }, 4)]
    // Twice as many calls make no difference, and the numbers don't need to divide evenly.
    [InlineData(new double[] { 1, 1, 7, 7 }, new double[] { 1, 7 }, 0)]
    [InlineData(new double[] { 1, 1, 4 }, new double[] { 1, 4 }, 0.5)]
    [InlineData(new double[] { 1 }, new double[0], 0)]
    public void Measures_how_far_apart_histograms_are(double[] a, double[] b, double expected)
    {
        Assert.Equal(expected, ProfileComparison.Difference(a, b), 9);
        Assert.Equal(expected, ProfileComparison.Difference(b, a), 9);
    }

    private static Profile Make(string program, string[] functions, params ThreadInfo[] threads) => new()
    {
        Path = "", IntervalMs = 1, IsSymbolicated = true, CallsByFunction = [], Samples = [], Threads = threads,
        Functions = [.. functions.Select((f, i) => new FunctionInfo(i, f, f.StartsWith("lib") ? "lib.so" : program))],
    };

    private static ThreadInfo Thread(int id, string name, string process, string pid, string tid) => new(id, name, process, pid, tid, 1);

    [Fact]
    public void Finds_functions_by_name_and_threads_by_role()
    {
        var now = Make("game", ["lib_a", "work", "added"], Thread(0, "game", "game", "7", "7"), Thread(1, "audio", "game", "7", "8"));
        var before = Make("game", ["work", "gone", "lib_a"], Thread(0, "audio", "game", "3", "4"), Thread(1, "game", "game", "3", "3"), Thread(2, "audio", "game", "3", "5"));
        var c = new ProfileComparison(now, before);
        Assert.Equal([2, 0, null], new[] { 0, 1, 2 }.Select(i => c.FindFunction(i)));
        Assert.Equal([0, 2], c.FindThreads(1).Order());

        // A program built under another name still matches, but a library's function doesn't match the program's.
        var renamed = Make("game-old", ["work", "lib_a"], Thread(0, "game-old", "game-old", "3", "3"));
        Assert.Equal([1, 0, null], new[] { 0, 1, 2 }.Select(i => new ProfileComparison(now, renamed).FindFunction(i)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_sets_share_their_bins_and_show_shares(bool log)
    {
        double[] now = [2, 2, 2, 10], before = [4, 4, 4, 4, 4, 4, 4, 4, 30, 30];
        var h = Histogram.Build(now, 200, log, 1, null, before)!;
        Assert.Equal((4, 10), (h.Counts.Sum(), h.BaselineCounts!.Sum()));
        Assert.Equal((75, 0), (h.HeightOf(h.BinOf(2)!.Value), h.BaselineHeightOf(h.BinOf(2)!.Value)));
        Assert.Equal((0, 20), (h.HeightOf(h.BinOf(30)!.Value), h.BaselineHeightOf(h.BinOf(30)!.Value)));
        Assert.Equal(80, h.TallestHeight);

        // Zooming doesn't change the scale.
        var zoomed = Histogram.Build(now, 200, log, 1, (20, 40), before)!;
        Assert.Equal((80, 20), (zoomed.TallestHeight, zoomed.TallestInView));
        var alone = Histogram.Build(now, 200, log, 1, null, [])!;
        Assert.Equal((75, 0), (alone.TallestHeight, alone.BaselineCounts!.Sum()));
    }

    [Fact]
    public void A_range_includes_calls_that_ran_partly_in_it()
    {
        var range = new TimeRange(10, 20);
        Call At(double start, double duration) => new() { StartMs = start, DurationMs = duration };
        Assert.Equal([false, true, true, true, false], new[] { At(5, 5 + 1e-9), At(5, 6), At(12, 1), At(5, 50), At(20, 1) }.Select(range.Includes));
        Assert.Equal(1, range.Overlap(At(5, 6)));
    }
}

public class HistogramTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_value_lands_in_its_bin(bool log)
    {
        double[] values = [0.05, 1, 1.9, 2, 5, 5, 40, 192.8];
        var h = Histogram.Build(values, 50, log, 0.125)!;
        Assert.Equal(values.Length, h.Counts.Sum());
        for (var i = 1; i < h.Counts.Length - 1; i++)
            Assert.Equal(values.Count(v => v >= h.Edges[i] && v < h.Edges[i + 1]), h.Counts[i]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Identical_values_work(bool log) =>
        Assert.Equal(3, Histogram.Build([5, 5, 5], 50, log, 1)!.Counts.Sum());

    [Theory]
    [InlineData(false, 0.125)]
    [InlineData(true, 0.125)]
    [InlineData(false, 50)]
    [InlineData(true, 50)]
    public void Calls_that_all_took_about_as_long_dont_fill_the_chart(bool log, double ms)
    {
        double[] values = [ms * 0.99, ms, ms * 1.01];
        var h = Histogram.Build(values, 80, log, 0.125)!;
        Assert.False(h.IsZoomed);
        Assert.Equal(3, h.Counts.Sum());
        Assert.True(h.Counts.Length >= 16);
        Assert.True(h.From >= 0 && h.Edges.Zip(h.Edges.Skip(1)).All(e => e.First < e.Second));
        // Zooming works in the empty space too.
        var zoomed = Histogram.Build(values, 80, log, 0.125, h.Zoom(2, 0))!;
        Assert.Equal(h.From, zoomed.From, 9);
        Assert.Equal(h.Edges[0], zoomed.Edges[0], 9);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Zooming_in_stops_at_one_bar_and_zooming_out_returns(bool log)
    {
        double[] values = [0.5, .. Enumerable.Repeat(1.0, 100), 5, 5.001, 5.002, 40];
        var h = Histogram.Build(values, 80, log, 0.125)!;
        Assert.False(h.IsZoomed);
        for (var i = 0; i < 60; i++)
        {
            h = Histogram.Build(values, 80, log, 0.125, h.Zoom(1.25, h.PositionOf(5)))!;
            Assert.InRange(h.PositionOf(5), 0, 1);
            Assert.InRange(h.Counts.Length, 1, 200);
        }
        Assert.InRange(h.Counts.Length, 1, 3);
        Assert.Equal(3, h.Counts.Max());

        for (var i = 0; i < 100 && h.IsZoomed; i++) h = Histogram.Build(values, 80, log, 0.125, h.Zoom(0.8, 0.5))!;
        Assert.False(h.IsZoomed);
        Assert.Equal(values.Length, h.Counts.Sum());
    }

    [Fact]
    public void Zooming_keeps_the_same_bars()
    {
        // Durations near multiples of the time between samples, as in real recordings.
        double[] values = [.. Enumerable.Range(0, 250).Select(i => 0.125 * (1 + i % 18) + 0.004 * Math.Sin(i))];
        var full = Histogram.Build(values, 80, false, 0.125)!;
        Assert.Equal(18, full.Counts.Length - (full.Counts[^1] == 0 ? 1 : 0));
        Assert.All(full.Counts.Take(18), c => Assert.InRange(c, 13, 14));
        var h = full;
        for (var i = 0; i < 60; i++)
        {
            h = Histogram.Build(values, 80, false, 0.125, h.Zoom(1.1, 0.4))!;
            var first = Array.FindIndex(full.Edges, e => Math.Abs(e - h.Edges[0]) < 1e-9);
            Assert.True(first >= 0);
            for (var bin = 0; bin < h.Counts.Length && first + bin < full.Counts.Length; bin++) Assert.Equal(full.Counts[first + bin], h.Counts[bin]);
        }
        // Zooming stops once a single bar would fill the chart.
        Assert.InRange(h.To - h.From, 0.125, 0.25);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 200)]
    [InlineData(true, 200)]
    public void Bars_only_split_into_halves(bool log, int repeats)
    {
        double[] values = [.. Enumerable.Range(1, 300).Select(i => 0.125 * i * i / 30), .. Enumerable.Repeat(20.0, repeats)];
        var h = Histogram.Build(values, 80, log, 0.125)!;
        for (var i = 0; i < 80; i++)
        {
            var before = h;
            h = Histogram.Build(values, 80, log, 0.125, h.Zoom(1.1, h.PositionOf(20)))!;
            // Every old edge in view is still there.
            foreach (var edge in before.Edges.Where(e => e > h.Edges[0] && e < h.Edges[^1]))
                Assert.Contains(h.Edges, e => Math.Abs(e - edge) < 1e-9 * edge);
            Assert.InRange(h.Counts.Length, 1, 90);
        }
        // However many calls are in a bar, it never gets narrower than the time between samples.
        if (!log) Assert.Equal(0.125, h.BinWidth, 9);
    }

    [Fact]
    public void The_tallest_bar_out_of_view_still_sets_the_scale()
    {
        double[] values = [.. Enumerable.Repeat(1.0, 40), 2, 2, 3];
        var h = Histogram.Build(values, 80, false, 0.125, (1.8, 3.1))!;
        Assert.Equal(2, h.Counts.Max());
        Assert.Equal(40, h.TallestBin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Moving_sideways_stops_at_the_ends(bool log)
    {
        double[] values = [1, 10, 100];
        var h = Histogram.Build(values, 80, log, 0.125)!;
        h = Histogram.Build(values, 80, log, 0.125, h.Zoom(4, 0.5))!;
        for (var i = 0; i < 20; i++) h = Histogram.Build(values, 80, log, 0.125, h.Zoom(1, 0.5, 0.3))!;
        Assert.Equal(h.FullTo, h.To, 6);
        Assert.Equal(1, h.Counts.Sum());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_value_outside_the_view_is_shown_with_others_around_it(bool log)
    {
        // Most calls are short, a few are longer, and one is far from the rest.
        double[] values = [.. Enumerable.Range(0, 300).Select(i => 0.2 + i * 0.005), 2.5, 2.76, 3, 3.05, 3.13, 3.37, 4, 9.89];
        Histogram Build((double, double)? view) => Histogram.Build(values, 80, log, 0.125, view)!;
        Assert.True(Build(null).IsInView(3));
        var h = Build((3.04, 3.06));
        Assert.True(h.IsInView(3.05));
        foreach (var value in (double[])[3, 9.89, 0.2])
        {
            Assert.False(h.IsInView(value));
            var moved = Build(h.ViewAround(value, values)!.Value);
            Assert.True(moved.IsZoomed && moved.IsInView(value));
            Assert.True(values.Count(moved.IsInView) >= 10);
            Assert.True(moved.PositionOf(moved.FullTo) - moved.PositionOf(moved.FullFrom) <= 4.001);
        }

        // A wider view keeps its width, and too few calls to fill a view shows them all.
        var wide = Build((4, 9));
        var shifted = wide.ViewAround(3.9, values)!.Value;
        if (!log) Assert.Equal(5, shifted.To - shifted.From, 6);
        Assert.Null(Histogram.Build([1, 5, 20], 80, log, 0.125, (4, 6))!.ViewAround(20, [1, 5, 20]));
    }

    [Theory]
    [InlineData(5.0012, 0.0001, "5.0012 ms")]
    [InlineData(0.867, 0.1, "867 µs")]
    [InlineData(2, 0.5, "2.0 ms")]
    public void Durations_show_enough_decimals(double ms, double step, string expected) =>
        Assert.Equal(expected, DurationFormat.Format(ms, step));

    [Fact]
    public void Statistics_are_correct()
    {
        var s = DurationStats.From([4, 1, 3, 2])!;
        Assert.Equal((4, 10, 1, 4, 2.5, 2.5), (s.Count, s.Total, s.Min, s.Max, s.Mean, s.Median));
    }
}

public class SwiftNameTests
{
    [Fact]
    public void Swift_names_are_readable()
    {
        Assert.SkipUnless(SwiftNames.CanDecode, "Needs Xcode or its command line tools.");
        Assert.Equal("TouchHandler.touchCallback()",
            SwiftNames.Decode("$s11MiddleClick12TouchHandlerC13touchCallback33_B11639EE924F7CB2DBACA508413508DCLLyyF"));
    }

    [Theory]
    [InlineData("specialized closure #1 in variable initialization expression of TouchHandler.touchCallback", "TouchHandler.touchCallback (closure 1, specialized)")]
    [InlineData("specialized @objc closure #1 in variable initialization expression of static A.b", "static A.b (closure 1, specialized, @objc)")]
    [InlineData("partial apply for closure #2 in closure #1 in foo()", "foo() (closure 2 in closure 1, partial apply)")]
    [InlineData("default argument 0 of static A.b(_:)", "static A.b(_:) (default argument 0)")]
    [InlineData("variable initialization expression of A.x", "A.x (initial value)")]
    [InlineData("TouchHandler.handleTouchEnd()", "TouchHandler.handleTouchEnd()")]
    [InlineData("outlined destroy of Date?", "outlined destroy of Date?")]
    public void The_name_comes_before_its_description(string decoded, string expected) =>
        Assert.Equal(expected, SwiftNames.PutNameFirst(decoded));

    [Theory]
    [InlineData("main")]
    [InlineData("$safe_name")]
    [InlineData("std::vector<int>::push_back(int&&)")]
    public void Other_names_are_unchanged(string name) => Assert.Equal(name, SwiftNames.Decode(name));
}

public class SamplyTests
{
    [Fact]
    public void The_Windows_recording_profile_is_consistent()
    {
        var root = System.Xml.Linq.XDocument.Parse(WprHelper.RecordingProfile).Root!;
        var profile = root.Descendants("Profile").Single();
        // wpr requires the ID to be made up of these parts.
        Assert.Equal($"{profile.Attribute("Name")!.Value}.{profile.Attribute("DetailLevel")!.Value}.{profile.Attribute("LoggingMode")!.Value}", profile.Attribute("Id")!.Value);
        Assert.Equal(root.Descendants("SystemCollector").Single().Attribute("Id")!.Value, root.Descendants("SystemCollectorId").Single().Attribute("Value")!.Value);
        Assert.Equal(root.Descendants("SystemProvider").Single().Attribute("Id")!.Value, root.Descendants("SystemProviderId").Single().Attribute("Value")!.Value);
    }

    [Theory]
    [InlineData("57F1A7F8ABCD3A6B9A5E0123456789AB0", "57f1a7f8-abcd-3a6b-9a5e-0123456789ab")]
    [InlineData("57F1A7F8ABCD3A6B9A5E0123456789AB1F", "57f1a7f8-abcd-3a6b-9a5e-0123456789ab-1f")]
    public void Library_IDs_are_converted(string breakpad, string expected) => Assert.Equal(expected, ProfileLoader.DebugId(breakpad));

    [Theory]
    [InlineData("Parallels International GmbH. Parallels ARM Virtual Machine", true)]
    [InlineData("Microsoft Corporation Virtual Machine", true)]
    [InlineData("Microsoft Corporation Surface Pro, 11th Edition", false)]
    public void Virtual_machines_are_recognized(string computer, bool expected) => Assert.Equal(expected, WprRecording.IsVirtual(computer));

    [Fact]
    public void Every_library_has_a_license_notice()
    {
        var root = Path.GetFullPath(Path.Combine(ThisFolder(), "..", ".."));
        using var assets = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src", "Prfl.App", "obj", "project.assets.json")));
        var notices = File.ReadAllLines(Path.Combine(root, "third-party", "THIRD-PARTY-NOTICES.txt"));
        var missing = assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(l => l.Value.GetProperty("type").GetString() == "package")
            .Select(l => l.Name.Replace('/', ' ')).Where(name => !notices.Any(n => n.StartsWith(name + ":")));
        // If this fails, run third-party/make-notices.py.
        Assert.Empty(missing);

        static string ThisFolder([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
    }

    [Fact]
    public void Source_files_are_found_after_the_folder_moved()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string Make(params string[] parts)
            {
                var path = Path.Combine([folder.FullName, .. parts]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
                return path;
            }
            var (main, util, other) = (Make("game", "src", "main.cpp"), Make("game", "src", "util", "math.cpp"), Make("elsewhere", "renamed.cpp"));
            var store = Path.Combine(folder.FullName, "settings", "source.json");
            var settings = new SourceSettings(store);
            Assert.Equal(main, settings.Find(main));
            Assert.Null(settings.Find(@"D:\ci\game\src\main.cpp"));
            settings.Learn(@"D:\ci\game\src\main.cpp", main);
            Assert.Equal(main, settings.Find(@"D:\ci\game\src\main.cpp"));
            // Other files from the same build are found too, after restarting.
            settings = new SourceSettings(store);
            Assert.Equal(util, settings.Find(@"d:\ci\game\src\util\math.cpp"));
            Assert.Null(settings.Find(@"D:\ci\game\src\missing.cpp"));
            Assert.Null(settings.Find(@"D:\other\game\src\main.cpp"));

            // A file with another name only replaces that file.
            settings.Learn("/home/me/old.cpp", other);
            Assert.Equal(other, settings.Find("/home/me/old.cpp"));
            // A relative path.
            settings.Learn("src/main.cpp", main);
            Assert.Equal(util, settings.Find("src/util/math.cpp"));
            Assert.Null(settings.Find("/src/util/math.cpp"));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Activity_includes_programs_it_started()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only needed on macOS.");
        using var shell = System.Diagnostics.Process.Start("/bin/sh", ["-c", "/bin/sh -c 'while :; do :; done' & wait"]);
        try
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            using var alone = new ProcessActivity(shell.Id, withChildren: false);
            using var both = new ProcessActivity(shell.Id, withChildren: true);
            Assert.Equal(TimeSpan.Zero, both.Read()!.Value.Cpu);
            alone.Read();
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.InRange(both.Read()!.Value.Cpu.TotalSeconds, 0.18, 0.4);
            Assert.InRange(alone.Read()!.Value.Cpu.TotalSeconds, 0, 0.1);
            Assert.False(both.HasExited);
            shell.Kill(entireProcessTree: true);
            await shell.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Null(both.Read());
            Assert.True(both.HasExited);
        }
        finally { if (!shell.HasExited) shell.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void Arguments_are_split_like_a_shell() =>
        Assert.Equal(["-a", "two words", "", "q\"q"], SamplyRunner.SplitArguments("-a \"two words\"  \"\" q\\\"q"));

    [Fact]
    public async Task Other_files_give_a_clear_error()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "{}", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() => ProfileLoader.LoadAsync(path, cancel: TestContext.Current.CancellationToken));
            await File.WriteAllTextAsync(path, "nope", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() => ProfileLoader.LoadAsync(path, cancel: TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }
}

/// <summary>
/// Records the workload with samply and compares the result with its known durations. Skipped unless
/// PRFL_WORKLOAD points at the compiled workload and samply is installed.
/// </summary>
[Collection("Serial")]
public class RealRecordingTests
{
    [Fact]
    public async Task Recorded_calls_match_known_durations()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(workload is null || samply is null, "Needs PRFL_WORKLOAD and samply.");

        var output = Environment.GetEnvironmentVariable("PRFL_KEEP") ?? Path.Combine(Directory.CreateTempSubdirectory().FullName, "profile.prfl");
        // samply sometimes takes no samples for 2 to 20 ms, which can hide the gap between two calls or cut off an end.
        // That's bad luck and not a bug, so try again. A bug would fail every time.
        for (var attempt = 1; ; attempt++)
        {
            try { await RecordAndCheck(samply!, workload!, output); return; }
            catch (Xunit.Sdk.XunitException e) when (attempt < 3) { TestContext.Current.TestOutputHelper!.WriteLine($"Attempt {attempt} failed: {e.Message}"); }
        }
    }

    private static async Task RecordAndCheck(string samply, string workload, string output)
    {
        await Recorder.Start(samply, new RecordingOptions { Program = workload }, output).WaitAsync();
        var profile = await ProfileLoader.LoadAsync(output, saveSystemNames: true, TestContext.Current.CancellationToken);

        List<Call> Calls(string name) => [.. profile.Functions.Where(f => f.Name == name).SelectMany(f => profile.CallsByFunction[f.Id])];
        var log = TestContext.Current.TestOutputHelper!;
        foreach (var name in (string[])["mixed_speed", "mostly_sleeping", "two_call_sites", "one_call_site", "very_short", "main"])
            log.WriteLine($"{name}: {Calls(name).Count} calls; ms (rounded) x count: " + string.Join(", ", Calls(name)
                .GroupBy(c => Math.Round(c.DurationMs, c.DurationMs < 1 ? 1 : 0)).OrderBy(g => g.Key).Select(g => $"{g.Key}x{g.Count()}"))
                + $"; CPU total {Calls(name).Sum(c => c.CpuMs):0} ms");

        // Upper ends are loose because a busy machine can delay any call.
        Assert.Equal(100, Calls("mixed_speed").Count);
        Assert.Equal(10, Calls("mixed_speed").Count(c => c.DurationMs > 39));
        Assert.InRange(DurationStats.From(Calls("mixed_speed").Select(c => c.DurationMs))!.Median, 4.8, 5.4);
        Assert.InRange(Calls("mostly_sleeping").Count, 19, 20);
        Assert.All(Calls("mostly_sleeping"), c => Assert.InRange(c.DurationMs, 21.5, 60));
        Assert.InRange(Calls("two_call_sites").Count, 98, 102);
        Assert.InRange(Calls("very_short").Count, 950, 1000);
        Assert.Single(Calls("main"));
        // The compiler builds this function into mostly_sleeping, and they share instructions, so a call can look split.
        Assert.InRange(Calls("rest").Count, 29, 33);

        // Lines of slow_and_fast_lines. They take 9, 3 and 12 ms, and the last one only waits.
        Assert.Equal(10, Calls("slow_and_fast_lines").Count);
        var lines = LineTimes.Build(profile, Calls("slow_and_fast_lines"));
        Assert.False(lines.HasUnreliableLines);
        var file = Assert.Single(lines.Files);
        Assert.Equal("workload.c", file.Path.Split('/', '\\')[^1]);
        var source = await File.ReadAllLinesAsync(file.Path, TestContext.Current.CancellationToken);
        LineTime At(string code) => file.Lines.GetValueOrDefault(Array.FindIndex(source, l => l.Trim() == code) + 1);
        log.WriteLine("Lines: " + string.Join(", ", file.Lines.OrderBy(l => l.Key).Select(l => $"{l.Key}: {l.Value}")));
        Assert.InRange(At("spin(9 * MS);").TotalMs, 85, 110);
        Assert.InRange(At("spin(3 * MS);").TotalMs, 28, 40);
        Assert.InRange(At("rest(12 * MS);").TotalMs, 115, 200);
        Assert.InRange(At("spin(9 * MS);").TotalCpuMs / lines.TotalCpuMs, 0.68, 0.8);
        Assert.InRange(At("rest(12 * MS);").TotalCpuMs / lines.TotalCpuMs, 0, 0.06);
        Assert.Equal(Calls("slow_and_fast_lines").Sum(c => c.DurationMs), lines.TotalMs, 3);
        Assert.Equal(Calls("slow_and_fast_lines").Sum(c => c.CpuMs!.Value), lines.TotalCpuMs, 3);

        // The timeline relies on calls at one depth being in order, without overlapping.
        Assert.Equal(profile.CallsByFunction.Sum(c => c.Count), profile.Lanes.Sum(t => t.Sum(l => l.Count)));
        foreach (var lane in profile.Lanes.SelectMany(t => t))
            for (var i = 1; i < lane.Count; i++)
                Assert.True(lane[i].StartMs >= lane[i - 1].StartMs + lane[i - 1].DurationMs - 1e-6);

        if (!OperatingSystem.IsMacOS()) return;
        // The workload sleeps by calling this system function. Its name was saved, and its calls aren't split up.
        Assert.InRange(Calls("nanosleep").Count, 29, 30);
        Assert.Contains("\"nanosleep\"", await File.ReadAllTextAsync(ProfileLoader.FindSymbolFile(output)!, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("./build/My \u00e9 game", "/work/build/My \u00e9 game", "/work/libs/helper.so")]
    [InlineData("../other/My \u00e9 game", "/other/My \u00e9 game", "libs/helper.so")] // The starting folder can't be known.
    public void Relative_library_paths_become_full_paths(string program, string full, string helper)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows always gives full paths.");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            static string Libs(string program, string helper) =>
                $$"""{"libs":[{"path":"{{program}}","debugPath":"{{program}}"},{"path":"{{helper}}","debugPath":"{{helper}}"},{"path":"/usr/lib/a","debugPath":"/usr/lib/a"}],"strings":["{{program}}"]}""";
            var path = Path.Combine(folder.FullName, "a.prfl");
            File.WriteAllText(path, Libs(program, "libs/helper.so"));
            ProfileLoader.CompletePaths(path, full);
            Assert.Equal(Libs(full, helper).Replace($"[\"{full}\"]", $"[\"{program}\"]"), File.ReadAllText(path));
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Attaching_records_until_stopped()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(workload is null || samply is null, "Needs PRFL_WORKLOAD and samply.");

        var folder = Directory.CreateTempSubdirectory();
        // Started with a relative path, as from a terminal. Its functions should still get names. This needs zsh,
        // because sh makes it a full path.
        using var target = !OperatingSystem.IsMacOS() ? System.Diagnostics.Process.Start(workload!)
            : System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/zsh", ["-c", $"exec bin/{Path.GetFileName(workload)}"])
                { WorkingDirectory = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(workload!))) })!;
        try
        {
            var recording = Recorder.Start(samply!, new RecordingOptions { AttachPid = target.Id }, Path.Combine(folder.FullName, "profile.prfl"));
            await recording.Started;
            await Task.Delay(500, TestContext.Current.CancellationToken);
            recording.Stop();
            string path;
            try { path = await recording.WaitAsync(); }
            catch (InvalidOperationException e) when (e.Message.Contains("samply setup")) { Assert.Skip("Needs \"samply setup\"."); return; }
            Assert.False(target.HasExited);
            var profile = await ProfileLoader.LoadAsync(path, cancel: TestContext.Current.CancellationToken);
            var calls = profile.Functions.Where(f => f.Name == "mixed_speed").SelectMany(f => profile.CallsByFunction[f.Id]).ToList();
            Assert.InRange(calls.Count, 10, 100);
            Assert.InRange(DurationStats.From(calls.Select(c => c.DurationMs))!.Median, 4.8, 5.4);
        }
        finally
        {
            if (!target.HasExited) target.Kill();
            folder.Delete(true);
        }
    }
}

/// <summary>Recordings whose durations don't matter, so they can run at the same time as other tests.</summary>
public class RecordingStepTests
{
    [Theory]
    [InlineData("\"stack\":[0,1,1]", "\"stack\":[0]")]
    [InlineData("\"frame\":[0,1]", "\"frame\":[0,9]")]
    [InlineData("\"prefix\":[null,0]", "\"prefix\":[1,0]")]
    [InlineData("\"resource\":[-1,-1]", "\"resource\":[7,7]")]
    [InlineData("\"threads\":[", "\"threads\":[null,")]
    public async Task Damaged_files_are_refused(string part, string damage)
    {
        const string good = """
            {"meta":{"interval":1,"symbolicated":true},"libs":[],"threads":[{"name":"main","processName":"tiny","pid":"1","tid":2,
             "samples":{"stack":[0,1,1],"time":[0,1,2]},"stackTable":{"prefix":[null,0],"frame":[0,1]},
             "frameTable":{"address":[-1,-1],"inlineDepth":[0,0],"func":[0,1]},"funcTable":{"name":[0,1],"resource":[-1,-1]},
             "resourceTable":{"lib":[]},"stringArray":["main","work"]}]}
            """;
        Assert.Contains(part, good);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "a.prfl");
            await File.WriteAllTextAsync(path, good, TestContext.Current.CancellationToken);
            await ProfileLoader.LoadAsync(path, cancel: TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(path, good.Replace(part, damage), TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() => ProfileLoader.LoadAsync(path, cancel: TestContext.Current.CancellationToken));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Saving_under_the_same_name_in_other_capitals_changes_nothing()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string In(string name) => Path.Combine(folder.FullName, name);
            await File.WriteAllTextAsync(In("a.prfl"), "content", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(In("a.syms.json"), "names", TestContext.Current.CancellationToken);
            Assert.SkipWhen(!File.Exists(In("A.prfl")), "This disk tells capitals apart.");
            await ProfileLoader.SaveCopyAsync(In("a.prfl"), In("A.prfl"), TestContext.Current.CancellationToken);
            Assert.Equal("content", await File.ReadAllTextAsync(In("a.prfl"), TestContext.Current.CancellationToken));
            Assert.Equal("names", await File.ReadAllTextAsync(In("a.syms.json"), TestContext.Current.CancellationToken));
        }
        finally { folder.Delete(true); }
    }

    /// <summary>Builds a small C program from files with the given content.</summary>
    private static string Compile(string folder, params (string Name, string Code)[] files)
    {
        foreach (var (name, code) in files) File.WriteAllText(Path.Combine(folder, name), code);
        // In two steps, because macOS needs the object files for the names.
        var start = new System.Diagnostics.ProcessStartInfo("sh", ["-c", "cc -g -O1 -c *.c && cc *.o -o program"]) { WorkingDirectory = folder };
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return Path.Combine(folder, "program");
    }

    [Fact]
    public async Task Libraries_built_with_the_program_are_its_own_code()
    {
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(Environment.GetEnvironmentVariable("PRFL_WORKLOAD") is null || samply is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            void Run(string command)
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sh", ["-c", command]) { WorkingDirectory = folder.FullName })!;
                process.WaitForExit();
                Assert.Equal(0, process.ExitCode);
            }
            string Code(string name) => $"void {name}(void) {{ for (volatile int i = 0; i < 100000000; i++); }}";
            foreach (var name in new[] { "mine", "theirs" }) File.WriteAllText(Path.Combine(folder.FullName, name + ".c"), Code(name));
            File.WriteAllText(Path.Combine(folder.FullName, "main.c"), "void mine(void); void theirs(void); int main(void) { mine(); theirs(); }");
            Run("cc -g -O1 -c mine.c main.c && cc -O1 -c theirs.c && for l in mine theirs; do cc -dynamiclib $l.o -o lib$l.dylib -install_name @executable_path/lib$l.dylib; done "
                + "&& cc main.o libmine.dylib libtheirs.dylib -o program");
            var recording = Recorder.Start(samply!, new RecordingOptions { Program = Path.Combine(folder.FullName, "program") }, Path.Combine(folder.FullName, "a.prfl"));
            var profile = await ProfileLoader.LoadAsync(await recording.WaitAsync(), cancel: TestContext.Current.CancellationToken);
            bool IsOwn(string name) => profile.IsOwnCode[profile.Functions.Single(f => f.Name == name).Id];
            // The other one is in the same folder, but there's no sign that its source is the user's.
            Assert.Equal((true, true, false), (IsOwn("main"), IsOwn("mine"), IsOwn("theirs")));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Different_functions_with_the_same_name_are_kept_apart()
    {
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(Environment.GetEnvironmentVariable("PRFL_WORKLOAD") is null || samply is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            static string Code(string name, int turns) =>
                $"__attribute__((noinline)) static void helper(void) {{ for (volatile int i = 0; i < {turns}; i++); }}\nvoid {name}(void) {{ helper(); }}\n";
            var program = Compile(folder.FullName, ("quick.c", Code("quick", 3_000_000)), ("slow.c", Code("slow", 20_000_000)),
                ("main.c", "void quick(void); void slow(void); int main(void) { for (int i = 0; i < 8; i++) { quick(); slow(); } }"));
            var recording = Recorder.Start(samply!, new RecordingOptions { Program = program }, Path.Combine(folder.FullName, "a.prfl"));
            var profile = await ProfileLoader.LoadAsync(await recording.WaitAsync(), cancel: TestContext.Current.CancellationToken);
            double Median(string name) => profile.CallsByFunction[profile.Functions.Single(f => f.Name == name).Id].Select(c => c.DurationMs).Order().ElementAt(4);
            Assert.True(Median("helper (slow.c)") > 3 * Median("helper (quick.c)"));
            Assert.DoesNotContain(profile.Functions, f => f.Name == "helper");
            Assert.Single(profile.Functions, f => f.Name == "main");
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Stopping_again_ends_a_program_that_does_not_quit()
    {
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(Environment.GetEnvironmentVariable("PRFL_WORKLOAD") is null || samply is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            // It ends by itself after 20 seconds, in case this fails.
            var program = Compile(folder.FullName, ("main.c",
                "#include <signal.h>\n#include <unistd.h>\nint main(void) { signal(SIGINT, SIG_IGN); signal(SIGTERM, SIG_IGN); alarm(20); for (volatile int i = 0;; i = 1); }"));
            var recording = Recorder.Start(samply!, new RecordingOptions { Program = program }, Path.Combine(folder.FullName, "a.prfl"));
            var saved = recording.WaitAsync();
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            for (var i = 0; i < 2; i++)
            {
                recording.Stop();
                await Task.Delay(300, TestContext.Current.CancellationToken);
                Assert.False(saved.IsCompleted);
            }
            recording.Stop();
            var profile = await ProfileLoader.LoadAsync(await saved.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), cancel: TestContext.Current.CancellationToken);
            Assert.True(profile.SampleCount > 100);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Recording_can_start_after_a_wait()
    {
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(Environment.GetEnvironmentVariable("PRFL_WORKLOAD") is null || samply is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        var cancel = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var program = Compile(folder.FullName, ("main.c", """
                #include <time.h>
                #include <unistd.h>
                static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec / 1e9; }
                __attribute__((noinline)) void startup(double end) { while (now() < end) ; }
                __attribute__((noinline)) void work(double end) { while (now() < end) ; }
                int main(int argc, char **argv) { alarm(20); startup(now() + 0.4); if (argc > 1) return 0; for (;;) work(now() + 0.01); }
                """));
            IRecording Start(double seconds, string arguments = "") => Recorder.Start(samply!,
                new RecordingOptions { Program = program, Arguments = arguments, Delay = TimeSpan.FromSeconds(seconds) }, Path.Combine(folder.FullName, "a.prfl"));

            var recording = Start(1);
            Assert.InRange(recording.StartsIn!.Value.TotalSeconds, 0.1, 1);
            await recording.Started;
            Assert.Null(recording.StartsIn);
            await Task.Delay(500, cancel);
            recording.Stop();
            string path;
            try { path = await recording.WaitAsync(); }
            catch (InvalidOperationException e) when (e.Message.Contains("samply setup")) { Assert.Skip("Needs \"samply setup\"."); return; }
            var profile = await ProfileLoader.LoadAsync(path, cancel: cancel);
            Assert.Contains(profile.Functions, f => f.Name == "work");
            Assert.DoesNotContain(profile.Functions, f => f.Name == "startup");
            await HasQuit(recording);
            File.Delete(path);

            // Stopping during the wait records nothing, and also asks the program to quit.
            recording = Start(60);
            recording.Stop();
            await Assert.ThrowsAsync<OperationCanceledException>(recording.WaitAsync);
            await HasQuit(recording);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(Start(60, "quick").WaitAsync);
            Assert.Contains("ended before recording started", error.Message);
            Assert.False(File.Exists(path));
        }
        finally { folder.Delete(true); }

        async Task HasQuit(IRecording recording)
        {
            for (var i = 0; i < 40 && RunningProcess.IsRunning(recording.ProcessId!.Value); i++) await Task.Delay(50, cancel);
            Assert.False(RunningProcess.IsRunning(recording.ProcessId!.Value));
        }
    }

    [Fact]
    public async Task Stopping_early_still_saves_the_recording()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(workload is null || samply is null, "Needs PRFL_WORKLOAD and samply.");

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var recording = Recorder.Start(samply!, new RecordingOptions { Program = workload }, Path.Combine(folder.FullName, "profile.prfl"));
            await recording.Started;
            // On a busy Mac, it can take a while before samply lets the program run.
            for (var i = 0; OperatingSystem.IsMacOS() && i < 200 && !IsBusy(recording.ProcessId); i++)
                await Task.Delay(50, TestContext.Current.CancellationToken);
            await Task.Delay(400, TestContext.Current.CancellationToken);
            recording.Stop();
            var profile = await ProfileLoader.LoadAsync(await recording.WaitAsync(), cancel: TestContext.Current.CancellationToken);
            var main = profile.Functions.Single(f => f.Name == "main");
            Assert.InRange(Assert.Single(profile.CallsByFunction[main.Id]).DurationMs, 50, 2000);
        }
        finally { folder.Delete(true); }

        static bool IsBusy(int? id)
        {
            try
            {
                using var process = id is { } i ? System.Diagnostics.Process.GetProcessById(i) : null;
                return process?.TotalProcessorTime.TotalMilliseconds > 30;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
    }

    /// <summary>Everything in a Windows recording except wpr and samply's reading of its trace, which are replaced by scripts.</summary>
    [Fact]
    public async Task The_steps_of_a_Windows_recording_fit_together()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(workload is null || samply is null || OperatingSystem.IsWindows(), "Needs PRFL_WORKLOAD and samply, on macOS or Linux.");

        var cancel = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory();
        string At(string name) => Path.Combine(folder.FullName, name);
        try
        {
            // Without its symbol file, this is like the profiles samply makes when it reads a trace.
            await Recorder.Start(samply!, new RecordingOptions { Program = workload, Arguments = "quick" }, At("named.prfl")).WaitAsync();
            File.Copy(At("named.prfl"), At("plain.prfl"));
            var wpr = Script("wpr", $"""
                echo "$@" >> '{At("wpr.log")}'
                if [ "$1" = -start ]; then grep -q SampledProfile "${"{2%!*}"}" || exit 1; fi
                if [ "$1" = -stop ]; then
                  if [ -n "$3" ]; then echo "unknown option"; exit 1; fi
                  echo trace > "$2"
                fi
                """);
            var fakeSamply = Script("samply", $"""
                if [ "$1" != import ]; then exec '{samply}' "$@"; fi
                grep -q trace "$2" && cp '{At("plain.prfl")}' "$5"
                """);

            var steps = new List<string>();
            WprRecording Start(RecordingOptions options) => new(fakeSamply, options, At("result.prfl"), new Steps(steps),
                a => WprHelper.RunAsync(a[1], a[2], int.Parse(a[3]), wpr));

            var before = DateTimeOffset.Now.AddSeconds(-1);
            var recording = Start(new RecordingOptions { Program = workload });
            await recording.Started;
            recording.Stop();
            var profile = await ProfileLoader.LoadAsync(await recording.WaitAsync(), cancel: cancel);
            Assert.Null(recording.Warning);
            var log = await File.ReadAllLinesAsync(At("wpr.log"), cancel);
            Assert.Equal(["-setprofint 1250", "-start", "-stop", "-stop", "-resetprofint"], log.Select((l, i) => i == 0 ? l : l.Split(' ')[0]));
            Assert.EndsWith("!prfl -filemode", log[1]);
            Assert.Equal(["Waiting for permission to record…", "Recording…", "Finishing the recording…", "Reading the recording…", "Finding function names…"], steps);
            Assert.InRange(profile.RecordedAt!.Value, before, DateTimeOffset.Now);
            Assert.False(profile.LacksSamples);

            // Recording the usual way gives the same names and calls.
            var expected = await ProfileLoader.LoadAsync(At("named.prfl"), cancel: cancel);
            string[] Calls(Profile p) => [.. p.Functions.Select(f => $"{f.Module} {f.Name} {p.CallsByFunction[f.Id].Count}").Order()];
            Assert.Contains(profile.Functions, f => f.Name == "mixed_speed");
            Assert.Equal(Calls(expected), Calls(profile));

            // With a wait, wpr only starts after it. Stopping before that records nothing.
            File.Delete(At("wpr.log"));
            recording = Start(new RecordingOptions { Program = workload, Delay = TimeSpan.FromSeconds(0.5) });
            while (recording.StartsIn is null && !recording.Started.IsCompleted) await Task.Delay(10, cancel);
            Assert.NotNull(recording.ProcessId);
            Assert.False(File.Exists(At("wpr.log")));
            await recording.Started;
            Assert.Null(recording.StartsIn);
            Assert.Contains(await File.ReadAllLinesAsync(At("wpr.log"), cancel), l => l.StartsWith("-start"));
            recording.Stop();
            await recording.WaitAsync();
            File.Delete(At("wpr.log"));
            recording = Start(new RecordingOptions { Program = workload, Arguments = "quick", Delay = TimeSpan.FromMinutes(1) });
            while (recording.StartsIn is null) await Task.Delay(10, cancel);
            recording.Stop();
            await Assert.ThrowsAsync<OperationCanceledException>(recording.WaitAsync);
            Assert.False(File.Exists(At("wpr.log")));

            // A program that can't be started throws the recording away.
            File.Delete(At("wpr.log"));
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => Start(new RecordingOptions { Program = At("missing") }).WaitAsync());
            for (var i = 0; i < 50 && !File.ReadAllText(At("wpr.log")).Contains("-resetprofint"); i++) await Task.Delay(50, cancel);
            Assert.Contains("-cancel", await File.ReadAllLinesAsync(At("wpr.log"), cancel));

            // wpr's own explanation is passed on.
            wpr = Script("wpr-busy", "echo Already recording; [ $1 != -start ]");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Start(new RecordingOptions { Program = workload }).WaitAsync());
            Assert.Contains("Already recording", error.Message);
        }
        finally { folder.Delete(true); }

        string Script(string name, string text)
        {
            File.WriteAllText(At(name), "#!/bin/sh\n" + text + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(At(name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return At(name);
        }
    }

    private sealed class Steps(List<string> steps) : IProgress<string>
    {
        public void Report(string value) => steps.Add(value);
    }

    [Fact]
    public async Task A_program_that_changes_its_own_code_can_be_recorded()
    {
        var samply = SamplyRunner.Find();
        Assert.SkipWhen(Environment.GetEnvironmentVariable("PRFL_WORKLOAD") is null || samply is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD and samply, on macOS.");
        var files = Path.Combine(AppContext.BaseDirectory, "fixtures");
        var folder = Directory.CreateTempSubdirectory();
        string In(string name) => Path.Combine(folder.FullName, name);
        void Run(string tool, params string[] arguments)
        {
            using var process = System.Diagnostics.Process.Start(tool, arguments);
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        try
        {
            Run("cc", "-dynamiclib", "-DLIBRARY", Path.Combine(files, "changes_itself.c"), "-o", In("library"));
            Run("cc", "-O1", Path.Combine(files, "changes_itself.c"), "-o", In("program"));
            // Signed as in the published app.
            File.Copy(samply, In("samply"));
            Run("codesign", "--force", "--options", "runtime", "--sign", "-", "--entitlements", Path.Combine(files, "samply.entitlements"), In("samply"));
            using var target = System.Diagnostics.Process.Start(In("program"), [In("library")]);
            try
            {
                await Task.Delay(300, TestContext.Current.CancellationToken);
                var recording = Recorder.Start(In("samply"), new RecordingOptions { AttachPid = target.Id }, In("a.prfl"));
                await Task.Delay(700, TestContext.Current.CancellationToken);
                recording.Stop();
                var profile = await ProfileLoader.LoadAsync(await recording.WaitAsync(), cancel: TestContext.Current.CancellationToken);
                Assert.True(profile.SampleCount > 100);
                Assert.False(target.HasExited);
            }
            finally { if (!target.HasExited) target.Kill(); }
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("/Applications/A b.app/Contents/MacOS/A b", "/Applications/A b.app")]
    [InlineData("/Applications/A.app/Contents/Frameworks/Helper.app/Contents/MacOS/Helper", "/Applications/A.app")]
    [InlineData("/System/Applications/Notes.app/Contents/MacOS/Notes", null)]
    [InlineData("/usr/local/bin/tool", null)]
    public void The_app_of_a_program_is_found(string program, string? app)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only Mac apps can be copied.");
        Assert.Equal(app, ProfilableCopy.AppOf(program));
    }

    [Fact]
    public void Hardened_Mac_programs_are_marked_as_protected()
    {
        var workload = Environment.GetEnvironmentVariable("PRFL_WORKLOAD");
        Assert.SkipWhen(workload is null || !OperatingSystem.IsMacOS(), "Needs PRFL_WORKLOAD, on macOS.");

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var copy = Path.Combine(folder.FullName, "hardened");
            File.Copy(workload!, copy);
            Assert.False(IsProtected(copy));
            Sign("--options", "runtime");
            Assert.True(IsProtected(copy));
            Sign();
            Assert.False(IsProtected(copy));

            void Sign(params string[] options)
            {
                using var codesign = System.Diagnostics.Process.Start("codesign", ["--force", .. options, "--sign", "-", copy]);
                codesign.WaitForExit();
                Assert.Equal(0, codesign.ExitCode);
            }
        }
        finally { folder.Delete(true); }

        static bool IsProtected(string path)
        {
            using var process = System.Diagnostics.Process.Start(path);
            try { return RunningProcess.List().Single(p => p.Id == process.Id).IsProtected; }
            finally { process.Kill(); process.WaitForExit(); }
        }
    }
}
