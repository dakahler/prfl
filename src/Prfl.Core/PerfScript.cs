using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Prfl.Core;

/// <summary>
/// Reads the text that "perf script" writes on Linux, and saves it in samply's format. Unlike perf.data, it has the
/// function names, so it can be used on a computer that doesn't have the program.
/// </summary>
internal static partial class PerfScript
{
    private readonly record struct Frame(string Name, string Module, long? Address, int InlineDepth);
    private readonly record struct Sample(double TimeMs, int Event, int Stack);

    private sealed class PerfThread
    {
        public int? Pid;
        public string Name = "?";
        public readonly List<Sample> Samples = [];
    }

    /// <summary>Gives each different value a number.</summary>
    private sealed class Table<T> where T : notnull
    {
        private readonly Dictionary<T, int> _ids = [];
        public readonly List<T> Items = [];

        public int Add(T item)
        {
            if (_ids.TryGetValue(item, out var id)) return id;
            _ids.Add(item, id = Items.Count);
            Items.Add(item);
            return id;
        }
    }

    // Such as "my app  1234/1240 [003] 75695.008865:     250000 cpu-clock:u: ". Process, CPU, flags and period are optional.
    [GeneratedRegex(@"^\s*(?<comm>\S.*?)\s+(?:(?<pid>-?\d+)/)?(?<tid>-?\d+)\s+(?:\[(?<cpu>\d+)\]\s+)?(?:[A-Za-z.\d]{4,6}\s+)?(?<time>\d+\.\d+):\s+(?:\d+\s+)?(?<event>[^\s\d]\S*?):(?:\s+(?<rest>.*))?$", RegexOptions.ExplicitCapture)]
    private static partial Regex Header();

    [GeneratedRegex(@"^\s*\S.*?\s+(?:\d+/)?\d+\s+(?:\[\d+\]\s+)?(?:\d+\s+)?[a-z][\w:/,.=-]*:\s*$")]
    private static partial Regex HeaderWithoutTime();

    [GeneratedRegex(@"^\s*(?<address>[0-9a-f]+)\s+(?<name>\S.*)$", RegexOptions.ExplicitCapture)]
    private static partial Regex FrameLine();

    [GeneratedRegex(@"\+0x[0-9a-f]+$")]
    private static partial Regex Offset();

    // Events that fire at a steady rate while a thread runs. Others, such as page faults, say nothing about time.
    [GeneratedRegex(@"cycles|cpu-clock|task-clock")]
    private static partial Regex ClockEvent();

    /// <summary>Whether the start of a file looks like this format.</summary>
    public static bool Matches(string start) => start.Split('\n').Where(l => l.Trim().Length > 0 && l[0] != '#').Take(200)
        .Any(l => Header().IsMatch(l.TrimEnd('\r')) || HeaderWithoutTime().IsMatch(l.TrimEnd('\r')));

    /// <param name="recordedAt">When the recording was made, as far as is known. The text only has the time since the computer started.</param>
    /// <returns>A warning if the samples can't be used to time calls properly.</returns>
    public static async Task<string?> ConvertAsync(TextReader text, string destination, DateTimeOffset recordedAt, CancellationToken cancel = default)
    {
        var (events, frames, stacks) = (new Table<string>(), new Table<Frame>(), new Table<(int Parent, int Frame)>());
        var threads = new SortedDictionary<int, PerfThread>();
        PerfThread? current = null;
        var (time, eventId) = (0.0, 0);
        var lines = new List<string>();
        var missesTimes = false;

        while (await text.ReadLineAsync(cancel) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) { Finish(); continue; }
            if (current is not null && FrameLine().IsMatch(line)) { lines.Add(line); continue; }
            if (line[0] == '#' || Header().Match(line) is not { Success: true } header)
            {
                missesTimes |= current is null && HeaderWithoutTime().IsMatch(line);
                continue;
            }
            Finish();
            var tid = int.Parse(header.Groups["tid"].Value, CultureInfo.InvariantCulture);
            // Linux shows an idle processor as a thread with this number.
            if (tid <= 0) continue;
            if (!threads.TryGetValue(tid, out current)) threads.Add(tid, current = new PerfThread());
            current.Name = header.Groups["comm"].Value;
            if (header.Groups["pid"] is { Success: true } pid) current.Pid = int.Parse(pid.Value, CultureInfo.InvariantCulture);
            time = double.Parse(header.Groups["time"].Value, CultureInfo.InvariantCulture) * 1000;
            eventId = events.Add(BaseName(header.Groups["event"].Value));
            // Without stacks, perf puts the function on the same line.
            if (header.Groups["rest"].Value is { Length: > 0 } rest && FrameLine().IsMatch(rest))
            {
                lines.Add(rest);
                Finish();
            }
        }
        Finish();

        var all = threads.Values.SelectMany(t => t.Samples).ToList();
        if (all.Count == 0)
            throw new InvalidDataException(missesTimes
                ? "It doesn't say when each sample was taken, so calls can't be timed. Run perf script again with -F +pid,+time."
                : "It has no samples.");
        // The same moment can be recorded for several events, so keep only one.
        var chosen = all.CountBy(s => s.Event).OrderByDescending(e => ClockEvent().IsMatch(events.Items[e.Key])).ThenByDescending(e => e.Value).First().Key;
        foreach (var thread in threads.Values)
        {
            var kept = thread.Samples.Where(s => s.Event == chosen).OrderBy(s => s.TimeMs).ToList();
            thread.Samples.Clear();
            thread.Samples.AddRange(kept);
        }
        foreach (var tid in threads.Where(t => t.Value.Samples.Count == 0).Select(t => t.Key).ToList()) threads.Remove(tid);
        var isClock = ClockEvent().IsMatch(events.Items[chosen]);
        await Save(destination, threads, frames.Items, stacks.Items, isClock, recordedAt, cancel);
        return isClock ? null : $"These samples were taken at each \"{events.Items[chosen]}\" event and not at regular times, so the durations of calls aren't reliable. Record with perf record -e cpu-clock to time calls.";

        void Finish()
        {
            if (current is null) return;
            var stack = -1;
            // perf lists the innermost function first. Inlined functions come before the one they're in.
            var (inlined, parsed) = (0, new Frame[lines.Count]);
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                var (frame, isInlined) = ParseFrame(lines[i]);
                inlined = isInlined ? inlined + 1 : 0;
                parsed[i] = isInlined && i + 1 < lines.Count ? frame with { Module = parsed[i + 1].Module, InlineDepth = inlined } : frame;
                stack = stacks.Add((stack, frames.Add(parsed[i])));
            }
            current.Samples.Add(new Sample(time, eventId, stack));
            lines.Clear();
            current = null;
        }
    }

    // "cpu_core/cycles/Pu" and "cycles:u" both count cycles.
    private static string BaseName(string name)
    {
        var parts = name.Split('/');
        if (parts.Length >= 3) return parts[1];
        // The name of a tracepoint has a colon too, as in "sched:sched_switch".
        return name.LastIndexOf(':') is > 0 and var colon && name[(colon + 1)..].All(c => "ukhpPGHSDIWeb".Contains(c)) ? name[..colon] : name;
    }

    private static (Frame Frame, bool IsInlined) ParseFrame(string line)
    {
        var match = FrameLine().Match(line);
        var (address, name, module) = (match.Groups["address"].Value, match.Groups["name"].Value.TrimEnd(), "");
        if (name.EndsWith(')'))
        {
            // The last group is the library. It can contain others, as in "(/tmp/app (deleted))".
            var depth = 0;
            for (var i = name.Length - 1; i >= 0; i--)
            {
                if (name[i] == ')') depth++;
                else if (name[i] == '(' && --depth == 0)
                {
                    if (i > 0 && name[i - 1] == ' ') (module, name) = (name[(i + 1)..^1], name[..(i - 1)].TrimEnd());
                    break;
                }
            }
        }
        var isInlined = module == "inlined";
        module = module.Replace(" (deleted)", "") switch
        {
            "inlined" or "[unknown]" => "",
            var kernel when kernel.StartsWith("[kernel", StringComparison.Ordinal) || kernel.StartsWith("[guest.kernel", StringComparison.Ordinal) => "kernel",
            var path => path[(path.LastIndexOf('/') + 1)..],
        };
        name = Offset().Replace(name, "");
        // Addresses in the kernel don't fit. The loader then tells call sites apart by frame.
        long? number = ulong.TryParse(address, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) && value <= 1UL << 53 ? (long)value : null;
        return (new Frame(name is "[unknown]" or "" ? "0x" + address : name, module, number, 0), isInlined);
    }

    private static async Task Save(string destination, SortedDictionary<int, PerfThread> threads, List<Frame> frames, List<(int Parent, int Frame)> stacks,
        bool isClock, DateTimeOffset recordedAt, CancellationToken cancel)
    {
        var gaps = threads.Values.SelectMany(t => t.Samples.Zip(t.Samples.Skip(1), (a, b) => b.TimeMs - a.TimeMs)).Where(g => g > 0).Order().ToList();
        var interval = gaps.Count > 0 ? Math.Round(gaps[gaps.Count / 2], 4) : 1;
        if (interval <= 0) interval = 1;
        var start = threads.Values.Min(t => t.Samples[0].TimeMs);
        var libraries = new Table<string>();
        foreach (var frame in frames) if (frame.Module.Length > 0) libraries.Add(frame.Module);

        var profile = new
        {
            meta = new
            {
                categories = new object[]
                {
                    new { name = "Other", color = "grey", subcategories = new[] { "Other" } },
                    new { name = "User", color = "yellow", subcategories = new[] { "Other" } },
                },
                debug = false, extensions = new { baseURL = Array.Empty<string>(), id = Array.Empty<string>(), length = 0, name = Array.Empty<string>() },
                interval, preprocessedProfileVersion = 49, processType = 0, product = threads.Values.MaxBy(t => t.Samples.Count)!.Name, oscpu = "Linux",
                sampleUnits = new { eventDelay = "ms", threadCPUDelta = "µs", time = "ms" },
                startTime = (double)recordedAt.ToUnixTimeMilliseconds(), symbolicated = true, pausedRanges = Array.Empty<object>(), version = 24,
                usesOnlyOneStackType = true, doesNotUseFrameImplementation = true, sourceCodeIsNotOnSearchfox = true, markerSchema = Array.Empty<object>(),
            },
            libs = libraries.Items.Select(l => new { name = l, path = l, debugName = l, debugPath = l, breakpadId = "", codeId = (string?)null, arch = (string?)null }),
            threads = threads.Select(t => Thread(t.Key, t.Value)).ToList(),
            pages = Array.Empty<object>(), profilerOverhead = Array.Empty<object>(), counters = Array.Empty<object>(),
        };
        await using var file = File.Create(destination);
        await JsonSerializer.SerializeAsync(file, profile, cancellationToken: cancel);

        object Thread(int tid, PerfThread thread)
        {
            var (strings, functions, usedFrames, usedStacks, resources) =
                (new Table<string>(), new Table<(int Name, int Resource)>(), new Table<int>(), new Table<int>(), new Table<int>());
            var parents = new List<int?>();
            int? Stack(int id)
            {
                // Add callers first, because a stack can only refer to earlier ones.
                var chain = new Stack<int>();
                for (var s = id; s >= 0; s = stacks[s].Parent) chain.Push(s);
                int? result = null;
                while (chain.TryPop(out var s))
                {
                    var index = usedStacks.Add(s);
                    if (index == parents.Count) parents.Add(result);
                    result = index;
                }
                return result;
            }
            var samples = thread.Samples;
            var sampleStacks = samples.Select(s => Stack(s.Stack)).ToList();
            var stackFrames = usedStacks.Items.Select(s => usedFrames.Add(stacks[s].Frame)).ToList();
            var used = usedFrames.Items.Select(f => frames[f]).ToList();
            var frameFunctions = used.Select(f => functions.Add((strings.Add(f.Name), f.Module.Length > 0 ? resources.Add(libraries.Add(f.Module)) : -1))).ToList();
            var resourceNames = resources.Items.Select(l => strings.Add(libraries.Items[l])).ToList();
            var pid = thread.Pid ?? tid;
            var end = samples[^1].TimeMs - start;
            static T[] Fill<T>(T value, int count) => [.. Enumerable.Repeat(value, count)];
            var (frameCount, functionCount, stackCount) = (used.Count, functions.Items.Count, usedStacks.Items.Count);
            return new
            {
                frameTable = new
                {
                    length = frameCount, address = used.Select(f => f.Address ?? -1), inlineDepth = used.Select(f => f.InlineDepth), category = Fill(1, frameCount), subcategory = Fill(0, frameCount),
                    func = frameFunctions, nativeSymbol = Fill((int?)null, frameCount), innerWindowID = Fill((int?)null, frameCount), implementation = Fill((int?)null, frameCount),
                    line = Fill((int?)null, frameCount), column = Fill((int?)null, frameCount),
                },
                funcTable = new
                {
                    length = functionCount, name = functions.Items.Select(f => f.Name), isJS = Fill(false, functionCount), relevantForJS = Fill(false, functionCount),
                    resource = functions.Items.Select(f => f.Resource), fileName = Fill((int?)null, functionCount), lineNumber = Fill((int?)null, functionCount), columnNumber = Fill((int?)null, functionCount),
                },
                markers = new { length = 0, category = Array.Empty<int>(), data = Array.Empty<int>(), endTime = Array.Empty<int>(), name = Array.Empty<int>(), phase = Array.Empty<int>(), startTime = Array.Empty<int>() },
                name = thread.Name, isMainThread = pid == tid,
                nativeSymbols = new { length = 0, address = Array.Empty<int>(), functionSize = Array.Empty<int>(), libIndex = Array.Empty<int>(), name = Array.Empty<int>() },
                pausedRanges = Array.Empty<object>(), pid = pid.ToString(CultureInfo.InvariantCulture), processName = threads.TryGetValue(pid, out var main) ? main.Name : thread.Name,
                processShutdownTime = (double?)null, processStartupTime = 0.0, processType = "default", registerTime = 0.0,
                resourceTable = new { length = resources.Items.Count, lib = resources.Items, name = resourceNames, host = Fill((int?)null, resources.Items.Count), type = Fill(1, resources.Items.Count) },
                samples = new
                {
                    length = samples.Count, weightType = "samples", stack = sampleStacks, time = samples.Select(s => Math.Round(s.TimeMs - start, 4)), weight = Fill(1, samples.Count),
                    // A steady clock only ticks while the thread runs, so a longer gap means that it was waiting.
                    threadCPUDelta = samples.Select((s, i) => !isClock ? (double?)null : i == 0 ? 0 : Math.Round(Math.Min(s.TimeMs - samples[i - 1].TimeMs, interval) * 1000, 1)),
                },
                stackTable = new { length = stackCount, prefix = parents, frame = stackFrames, category = Fill(1, stackCount), subcategory = Fill(0, stackCount) },
                stringArray = strings.Items, tid = tid.ToString(CultureInfo.InvariantCulture), unregisterTime = (double?)end, showMarkersInTimeline = false,
            };
        }
    }
}
