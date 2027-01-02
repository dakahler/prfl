using System.Text.Json.Nodes;
using Prfl.Core;
using Xunit;

namespace Prfl.Tests;

/// <summary>
/// Checks a recording of a real game: 16 seconds of a Mac port of Doom, which starts a level after 4 seconds. It
/// draws 60 frames per second from a callback deep inside AppKit's event loop, and uses several threads.
/// </summary>
public class DoomTests
{
    internal static readonly string RecordingPath = Path.Combine(AppContext.BaseDirectory, "fixtures", "doom.prfl");

    private static readonly Lazy<Task<Profile>> Loaded = new(() => ProfileLoader.LoadAsync(RecordingPath));

    private static IReadOnlyList<Call> CallsOf(Profile profile, string function) =>
        profile.CallsByFunction[profile.Functions.Single(f => f.Name == function).Id];

    [Fact]
    public async Task Loads_everything()
    {
        var p = await Loaded.Value;
        Assert.Equal((87_665, 18, "macOS 26.7.3"), (p.SampleCount, p.Threads.Count, p.System));
        Assert.Equal("MetalDoom", Assert.Single(p.Threads, t => t.IsMain).Name);
        Assert.False(p.LacksSamples || p.IsMostlyUnnamed || p.IsProgramUnnamed);
    }

    [Fact]
    public async Task Calls_are_inside_their_callers_and_dont_overlap()
    {
        const double rounding = 1e-6;
        var p = await Loaded.Value;
        foreach (var lanes in p.Lanes)
            for (var depth = 0; depth < lanes.Count; depth++)
                for (var i = 0; i < lanes[depth].Count; i++)
                {
                    var call = lanes[depth][i];
                    Assert.True(call.DurationMs > 0);
                    if (i > 0) Assert.True(call.StartMs >= lanes[depth][i - 1].StartMs + lanes[depth][i - 1].DurationMs - rounding);
                    if (depth == 0) continue;
                    var caller = CallLane.At(lanes[depth - 1], call.StartMs + call.DurationMs / 2);
                    Assert.NotNull(caller);
                    Assert.True(call.StartMs >= caller.Value.StartMs - rounding
                        && call.StartMs + call.DurationMs <= caller.Value.StartMs + caller.Value.DurationMs + rounding);
                }
    }

    [Fact]
    public async Task Own_calls_keep_their_order_without_libraries()
    {
        var p = await Loaded.Value;
        foreach (var thread in p.Threads)
        {
            var own = p.OwnCallsOf(thread.Id);
            Assert.Equal(p.Lanes[thread.Id].Sum(l => l.Count(c => p.IsOwnCode[c.FunctionId])), own.Lanes.Sum(l => l.Count));
            for (var lane = 0; lane < own.Lanes.Count; lane++)
                for (var i = 0; i < own.Lanes[lane].Count; i++)
                {
                    var call = own.Lanes[lane][i];
                    Assert.True(p.IsOwnCode[call.FunctionId]);
                    Assert.Equal(lane, own.LaneOf(call));
                    if (i > 0) Assert.True(call.StartMs >= own.Lanes[lane][i - 1].StartMs + own.Lanes[lane][i - 1].DurationMs - 1e-6);
                    if (lane > 0) Assert.True(CallLane.At(own.Lanes[lane - 1], call.StartMs + call.DurationMs / 2)?.Depth < call.Depth);
                }
        }
        // Called by the system deep inside its event loop, and by main through that.
        var frame = CallsOf(p, "D_RunFrame")[0];
        Assert.InRange(p.OwnCallsOf(frame.ThreadId).LaneOf(frame)!.Value, 1, frame.Depth - 5);

        var all = CallTree.Build(p, [frame]);
        var mine = CallTree.Build(p, [frame], onlyOwn: true);
        Assert.Equal(all.TotalMs, mine.TotalMs, 6);
        Assert.Equal(mine.TotalMs, Selfs(mine), 6);
        static double Selfs(CallTreeNode n) => n.SelfMs + n.Children.Sum(Selfs);
    }

    [Fact]
    public async Task Frames_follow_the_display()
    {
        var frames = CallsOf(await Loaded.Value, "D_RunFrame");
        Assert.Equal(597, frames.Count);
        // The display asks for a frame 60 times per second, so a merged, split or missed call would show here.
        var turns = frames.Zip(frames.Skip(1), (a, b) => (b.StartMs - a.StartMs) * 60 / 1000).ToList();
        Assert.InRange(turns.Count(t => Math.Abs(t - 1) > 0.1), 0, 5);

        var stats = DurationStats.From(frames.Select(c => c.DurationMs))!;
        Assert.Equal(8.18, stats.Median, 2);
        Assert.Equal(8.80, stats.P99, 2);
        Assert.Equal((6.10, 13.26), (Math.Round(stats.Min, 2), Math.Round(stats.Max, 2)));
    }

    [Fact]
    public async Task The_main_loop_is_the_games_frame_callback()
    {
        var p = await Loaded.Value;
        var loop = LoopFinder.Find(p)[0];
        Assert.Equal("-[DoomApp metalDisplayLink:needsUpdate:]", p.Functions[loop.FunctionId].Name);
        Assert.True(p.Threads[loop.ThreadId].IsMain);
        Assert.Equal(597, loop.StartsMs.Count);
        Assert.Equal(1000 / 60.0, loop.TypicalMs, 0.1);
    }

    [Fact]
    public async Task The_histogram_of_frames_has_one_peak_and_keeps_its_bars_when_zooming()
    {
        var p = await Loaded.Value;
        double[] durations = [.. CallsOf(p, "D_RunFrame").Select(c => c.DurationMs)];
        var full = Histogram.Build(durations, 80, false, p.IntervalMs)!;
        Assert.Equal(durations.Length, full.Counts.Sum());
        Assert.Equal(p.IntervalMs, full.BinWidth, 9);
        Assert.InRange(full.Edges[Array.IndexOf(full.Counts, full.Counts.Max())], 8, 8.3);

        var h = full;
        for (var i = 0; i < 15; i++)
        {
            h = Histogram.Build(durations, 80, false, p.IntervalMs, h.Zoom(1.1, h.PositionOf(8.2)))!;
            var first = Array.FindIndex(full.Edges, e => Math.Abs(e - h.Edges[0]) < 1e-9);
            Assert.Equal(full.Counts.Skip(first).Take(h.Counts.Length), h.Counts);
            Assert.Equal(full.TallestBin, h.TallestBin);
        }
    }

    [Fact]
    public async Task Calls_seen_in_one_sample_make_one_bar_with_space_around_it()
    {
        var p = await Loaded.Value;
        var calls = CallsOf(p, "R_ColumnLighting");
        Assert.All(calls, c => Assert.Equal(1, c.Samples));
        var h = Histogram.Build([.. calls.Select(c => c.DurationMs)], 80, false, p.IntervalMs)!;
        Assert.Equal(237, Assert.Single(h.Counts, c => c > 0));
        Assert.True(h.Counts.Length >= 16);
    }

    [Fact]
    public async Task Hot_spots_are_the_games_drawing_functions()
    {
        var p = await Loaded.Value;
        var summary = ProfileSummary.Build(p);
        Assert.Equal(["R_RunSpan", "R_Relief", "R_ShadePixel"], summary.OwnFunctions.Take(3).Select(f => p.Functions[f.Id].Name));
        Assert.Equal(0.28, summary.OwnFunctions[0].Share, 2);
        Assert.True(p.Threads[summary.Threads[0].Id].IsMain);
    }

    [Fact]
    public async Task Time_is_found_for_the_lines_of_a_frame()
    {
        var p = await Loaded.Value;
        var frames = CallsOf(p, "D_RunFrame");
        var times = LineTimes.Build(p, frames);
        Assert.False(times.HasUnreliableLines);
        Assert.Equal(frames.Sum(c => c.DurationMs), times.TotalMs, 6);
        var file = times.Files[0];
        Assert.EndsWith("/src/doom/d_main.c", file.Path);
        // In the source, the function covers these lines. Line 367 draws the frame.
        Assert.All(file.Lines.Keys, line => Assert.InRange(line, 357, 374));
        Assert.Equal(367, file.Lines.MaxBy(l => l.Value.TotalMs).Key);
    }

    [Fact]
    public async Task A_program_without_names_is_noticed_although_its_libraries_have_them()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var cancel = TestContext.Current.CancellationToken;
            var path = Path.Combine(folder.FullName, "doom.prfl");
            File.Copy(RecordingPath, path);
            JsonNode symbols;
            await using (var file = File.OpenRead(Path.ChangeExtension(RecordingPath, ".syms.json")))
                symbols = (await JsonNode.ParseAsync(file, cancellationToken: cancel))!;
            Assert.Equal(1, symbols["data"]!.AsArray().RemoveAll(l => (string?)l!["debug_name"] == "MetalDoom"));
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".syms.json"), symbols.ToJsonString(), cancel);

            var p = await ProfileLoader.LoadAsync(path, cancel: cancel);
            Assert.True(p.IsProgramUnnamed);
            Assert.False(p.IsMostlyUnnamed);
        }
        finally { folder.Delete(true); }
    }
}
