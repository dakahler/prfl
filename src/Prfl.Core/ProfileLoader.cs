using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Prfl.Core;

/// <summary>
/// Loads recordings: profiles saved by samply (Firefox Profiler "processed" JSON) under prfl's own file
/// extension, plus the .syms.json file with function names next to them.
/// </summary>
public static partial class ProfileLoader
{
    /// <summary>The file extension of recordings.</summary>
    public const string Extension = ".prfl";

    // samply always gives its symbol file this extension.
    private const string SymbolExtension = ".syms.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <param name="saveSystemNames">
    /// On macOS, also save the names of system functions next to the profile. They can't be found again once
    /// macOS is updated, or on another computer.
    /// </param>
    public static async Task<Profile> LoadAsync(string path, bool saveSystemNames = false, CancellationToken cancel = default)
    {
        if (!IsRecording(path))
            throw new InvalidDataException($"prfl only opens {Extension} files. If samply made this file, use Import.");
        try
        {
            var (raw, rawSymbols) = await ReadFiles(path, saveSystemNames, cancel);
            return await Task.Run(() => Build(path, raw, rawSymbols is null ? null : IndexSymbols(rawSymbols), cancel), cancel);
        }
        // The tables refer to each other by number, and any of those can be wrong in a damaged file.
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or NullReferenceException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException("The file is damaged, or a version of samply made it that prfl doesn't support.", e);
        }
    }

    private static async Task<(RawProfile Profile, RawSymbols? Symbols)> ReadFiles(string path, bool saveSystemNames, CancellationToken cancel)
    {
        RawProfile raw;
        await using (var stream = OpenMaybeGzip(path))
            raw = await ReadJson<RawProfile>(stream, path, cancel);
        if (raw.Threads is null || raw.Meta is null)
            throw new InvalidDataException("This isn't a samply profile: it has no threads.");

        if (FindSymbolFile(path) is not { } symbolPath) return (raw, null);
        RawSymbols symbols;
        await using (var stream = OpenMaybeGzip(symbolPath))
            symbols = await ReadJson<RawSymbols>(stream, symbolPath, cancel);
        if (await AddMacSystemNames(raw, symbols, cancel) && saveSystemNames)
            await SaveSymbols(symbols, symbolPath, cancel);
        return (raw, symbols);
    }

    /// <summary>
    /// Copies a profile and its symbol file, replacing any profile already there. On macOS, the copy also gets
    /// the names of system functions, if the original doesn't have them.
    /// </summary>
    public static async Task SaveCopyAsync(string source, string destination, CancellationToken cancel = default)
    {
        if (!IsRecording(destination)) throw new InvalidDataException($"The file name must end in {Extension}.");
        if (IsSameFile(source, destination)) return;
        var oldSymbols = FindSymbolFile(destination);
        await Task.Run(() =>
        {
            File.Copy(source, destination, overwrite: true);
            // Symbols that belonged to a replaced profile would give wrong names.
            if (oldSymbols is not null) File.Delete(oldSymbols);
            if (FindSymbolFile(source) is { } symbols) File.Copy(symbols, SymbolPath(destination), overwrite: true);
        }, cancel);
        if (OperatingSystem.IsMacOS()) await ReadFiles(destination, saveSystemNames: true, cancel);
    }

    /// <summary>Most Mac and Windows disks ignore case in names, but not all.</summary>
    public static bool IsSameFile(string a, string b)
    {
        (a, b) = (Path.GetFullPath(a), Path.GetFullPath(b));
        if (a == b) return true;
        if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || !File.Exists(b)) return false;
        // If the disk tells them apart, both are in the folder.
        return Path.GetDirectoryName(a) != Path.GetDirectoryName(b)
            || Directory.EnumerateFiles(Path.GetDirectoryName(b)!).Count(f => string.Equals(Path.GetFileName(f), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase)) == 1;
    }

    private static bool IsRecording(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>If the path is a symbol file, returns the recording it belongs to. Otherwise returns the path unchanged.</summary>
    public static string ProfileFor(string path)
    {
        if (!path.EndsWith(SymbolExtension, StringComparison.OrdinalIgnoreCase)) return path;
        var recording = path[..^SymbolExtension.Length] + Extension;
        return File.Exists(recording) ? recording : path;
    }

    public static string? FindSymbolFile(string profilePath) =>
        SymbolPath(profilePath) is var path && File.Exists(path) ? path : null;

    /// <summary>Where samply saves the symbol file for a profile.</summary>
    private static string SymbolPath(string profilePath) => Path.ChangeExtension(profilePath, SymbolExtension);

    private static async Task SaveSymbols(RawSymbols symbols, string path, CancellationToken cancel)
    {
        // Write to a second file first, so that a failure can't damage the original.
        var temporary = path + ".tmp";
        await using (var stream = File.Create(temporary))
            await JsonSerializer.SerializeAsync(stream, symbols, Options, cancel);
        File.Move(temporary, path, overwrite: true);
    }

    private static Stream OpenMaybeGzip(string path)
    {
        var file = File.OpenRead(path);
        var isGzip = file.ReadByte() == 0x1f && file.ReadByte() == 0x8b;
        file.Position = 0;
        return isGzip ? new GZipStream(file, CompressionMode.Decompress) : file;
    }

    private static async Task<T> ReadJson<T>(Stream stream, string path, CancellationToken cancel)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(stream, Options, cancel)
                   ?? throw new InvalidDataException($"{Path.GetFileName(path)} is empty.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} isn't a JSON profile this app can read: {e.Message}", e);
        }
    }

    private static Profile Build(
        string path, RawProfile raw, Dictionary<string, LibrarySymbols>? symbols, CancellationToken cancel)
    {
        var functions = new List<FunctionInfo>();
        var functionIds = new Dictionary<(string, string, string?), int>();
        var files = new List<string>();
        var fileIds = new Dictionary<string, int>();
        var calls = new List<List<Call>>();
        var threads = new List<ThreadInfo>();
        var samples = new List<ThreadSamples>();
        var lanes = new List<List<List<Call>>>();
        var interval = raw.Meta!.Interval > 0 ? raw.Meta.Interval : 1;
        var cpuScale = raw.Meta.SampleUnits?.ThreadCPUDelta switch { "ns" => 1e-6, "µs" => 1e-3, "ms" => 1.0, _ => 0 };
        var libraries = raw.Libs ?? [];
        var librarySymbols = libraries
            .Select(l => symbols?.GetValueOrDefault(Key(l.DebugName, l.CodeId)) ?? symbols?.GetValueOrDefault(Key(l.DebugName, null)))
            .ToArray();
        var namesakes = FindNamesakes(libraries, librarySymbols);

        var timesPerThread = raw.Threads!.Select(t => SampleTimes(t.Samples)).ToArray();
        var origin = timesPerThread.Where(t => t.Length > 0).Select(t => t[0]).DefaultIfEmpty(0).Min();

        for (var ti = 0; ti < raw.Threads!.Count; ti++)
        {
            cancel.ThrowIfCancellationRequested();
            var thread = raw.Threads[ti];
            var times = timesPerThread[ti];
            if (times.Length == 0) continue;
            for (var i = 0; i < times.Length; i++) times[i] -= origin;

            var threadId = threads.Count;
            threads.Add(new ThreadInfo(threadId, thread.Name ?? "?", thread.ProcessName ?? "?",
                thread.Pid.ToString(), thread.Tid.ToString(), times.Length) { IsMain = thread.IsMainThread });

            var stackColumn = thread.Samples!.Stack ?? [];
            var stackIndexes = new int[times.Length];
            for (var i = 0; i < times.Length; i++) stackIndexes[i] = stackColumn[i] ?? -1;

            double[]? cpu = null;
            if (cpuScale > 0 && thread.Samples.ThreadCPUDelta is { } deltas)
                // The first value counts from when the thread started, which can be long before the recording.
                cpu = [.. deltas.Select((d, i) => i == 0 ? 0 : (d ?? 0) * cpuScale)];

            var threadLanes = new List<List<Call>>();
            lanes.Add(threadLanes);
            samples.Add(CallReconstructor.Reconstruct(
                new ThreadSamples
                {
                    TimesMs = times, StackIndexes = stackIndexes, CpuDeltasMs = cpu,
                    Stacks = ExpandStacks(thread, raw.Shared, stackIndexes),
                },
                threadId, interval, call =>
                {
                    calls[call.FunctionId].Add(call);
                    // Calls at one depth never overlap, so they arrive in order.
                    while (threadLanes.Count <= call.Depth) threadLanes.Add([]);
                    threadLanes[call.Depth].Add(call);
                }));
        }

        return new Profile
        {
            Path = path, IntervalMs = interval, Functions = functions, Threads = threads, CallsByFunction = calls, Samples = samples, Lanes = lanes, SourceFiles = files, System = raw.Meta.Oscpu,
            OwnLibraries = FindOwnLibraries(threads, libraries, librarySymbols),
            RecordedAt = raw.Meta.StartTime is > 0 and < 1e14 and var ms ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null,
            IsSymbolicated = symbols is not null || raw.Meta.Symbolicated == true,
        };

        // The file is only needed for a function that shares its name with another one.
        int FunctionId(string name, string module, string? file = null)
        {
            string? label = null;
            if (namesakes.GetValueOrDefault((name, module)) is { } sameName && (file is null || !sameName.TryGetValue(file, out label)))
                (file, label) = sameName.First();
            else if (label is null) file = null;
            if (functionIds.TryGetValue((name, module, file), out var id)) return id;
            id = functions.Count;
            functionIds.Add((name, module, file), id);
            functions.Add(new FunctionInfo(id, SwiftNames.Decode(name) + (label is null ? "" : $" ({label})"), module));
            calls.Add([]);
            return id;
        }

        int FileId(string? path)
        {
            if (path is null) return -1;
            if (!fileIds.TryGetValue(path, out var id))
            {
                fileIds.Add(path, id = files.Count);
                files.Add(path);
            }
            return id;
        }

        StackEntry[]?[] ExpandStacks(RawThread thread, RawShared? shared, int[] used)
        {
            var stackTable = thread.StackTable ?? shared?.StackTable ?? throw Missing("stackTable");
            var frameTable = thread.FrameTable ?? shared?.FrameTable ?? throw Missing("frameTable");
            var funcTable = thread.FuncTable ?? shared?.FuncTable ?? throw Missing("funcTable");
            var resources = thread.ResourceTable ?? shared?.ResourceTable;
            var strings = thread.StringArray ?? shared?.StringArray ?? throw Missing("stringArray");

            var frames = new StackEntry[frameTable.Func.Length][];
            var result = new StackEntry[stackTable.Frame.Length][];
            var chain = new List<int>();
            foreach (var index in used)
            {
                if (index < 0 || result[index] is not null) continue;
                chain.Clear();
                for (int? s = index; s is { } node; s = stackTable.Prefix[node])
                {
                    if (chain.Count == stackTable.Frame.Length) throw new InvalidDataException("The file is damaged: a call stack never ends.");
                    chain.Add(stackTable.Frame[node]);
                }
                var entries = new List<StackEntry>(chain.Count + 8);
                for (var i = chain.Count - 1; i >= 0; i--)
                {
                    var frame = chain[i];
                    // If samply already expanded inlining, the next frame in may belong to this physical frame.
                    var continues = i > 0 && frameTable.InlineDepth?[chain[i - 1]] > 0;
                    foreach (var entry in frames[frame] ??= ResolveFrame(frame))
                        entries.Add(continues ? entry with { EndsPhysicalFrame = false } : entry);
                }
                result[index] = [.. entries];
            }
            return result;

            StackEntry[] ResolveFrame(int frame)
            {
                var func = frameTable.Func[frame];
                var address = frameTable.Address?[frame] ?? -1;
                var library = -1;
                if (resources is not null && funcTable.Resource?[func] is { } resource and >= 0)
                    library = resources.Lib[resource] ?? -1;
                var module = library >= 0 ? libraries[library].Name ?? "" : "";

                if (library >= 0 && address >= 0 && librarySymbols[library]?.Lookup(address) is { Length: > 0 } names)
                {
                    // Symbol files list the innermost inlined function first.
                    var entries = new StackEntry[names.Length];
                    for (var i = 0; i < names.Length; i++)
                    {
                        var (name, file, line) = names[names.Length - 1 - i];
                        // The code of a function can come from another file, so go by where most of it is from.
                        var home = i == 0 ? librarySymbols[library]!.HomeOf(address) : file;
                        entries[i] = new StackEntry(FunctionId(name, module, home), address, i == names.Length - 1, FileId(file), line);
                    }
                    return entries;
                }
                // Frames without an address (JIT labels, for example) use the frame itself as the call site.
                return [new StackEntry(FunctionId(strings[funcTable.Name[func]], module), address >= 0 ? address : -2 - frame, true)];
            }
        }

        static InvalidDataException Missing(string table) => new($"The profile has no {table}. It may come from an unsupported samply version.");
    }

    /// <summary>
    /// Finds different functions with the same name in one module, such as static functions in C. They start at
    /// different addresses, and most of their code comes from different files. Only one of these isn't enough: a compiler
    /// can make several copies of a function, and inlined code can come from anywhere.
    /// </summary>
    /// <returns>For each such name, the files of its functions, and a short form of each that tells them apart.</returns>
    private static Dictionary<(string Name, string Module), SortedDictionary<string, string>> FindNamesakes(List<RawLib> libraries, LibrarySymbols?[] symbols)
    {
        var result = new Dictionary<(string, string), SortedDictionary<string, string>>();
        var homes = symbols.SelectMany((s, i) => (s?.Functions ?? []).Select(f => (f.Name, Module: libraries[i].Name ?? "", f.Home)));
        foreach (var group in homes.GroupBy(f => (f.Name, f.Module)))
        {
            var files = group.Select(f => f.Home).Distinct().ToList();
            if (files.Count < 2) continue;
            var parts = files.Select(f => f.Split('/', '\\')).ToList();
            var length = 1;
            while (length < parts.Max(p => p.Length) && parts.Select(p => Tail(p, length)).Distinct().Count() < files.Count) length++;
            result[group.Key] = new(files.Select((f, i) => (f, i)).ToDictionary(f => f.f, f => Tail(parts[f.i], length)), StringComparer.Ordinal);
        }
        return result;

        static string Tail(string[] parts, int length) => string.Join('/', parts.TakeLast(length));
    }

    /// <summary>
    /// Finds libraries that were built with the program. Being in its folder isn't enough, because libraries from others
    /// are often there too, but those rarely come with the names of their source files.
    /// </summary>
    private static HashSet<string> FindOwnLibraries(List<ThreadInfo> threads, List<RawLib> libraries, LibrarySymbols?[] symbols)
    {
        var programs = threads.Select(t => t.ProcessName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = libraries.Where(l => l.Path is not null && l.Name is { } name && (programs.Contains(name) || programs.Contains(Path.GetFileNameWithoutExtension(name))))
            .Select(l => FolderOf(l.Path!)).Where(f => f.Length > 1).ToHashSet();
        return [.. libraries.Where((l, i) => l is { Name: not null, Path: { } path } && symbols[i]?.Functions.Any() == true
            && folders.Any(f => Plain(path).StartsWith(f, StringComparison.OrdinalIgnoreCase))).Select(l => l.Name!)];

        // The recording may come from another operating system, so accept both separators. macOS has two names for its
        // temporary folders, and samply uses either.
        static string Plain(string path) => path.StartsWith("/private/", StringComparison.Ordinal) ? path[8..] : path.Replace('\\', '/');

        // An app on a Mac is a folder.
        static string FolderOf(string path)
        {
            path = Plain(path);
            var app = path.IndexOf(".app/Contents/", StringComparison.Ordinal);
            return app >= 0 ? path[..(app + 5)] : path[..(path.LastIndexOf('/') + 1)];
        }
    }

    private static double[] SampleTimes(RawSamples? samples)
    {
        if (samples?.Time is { } time) return [.. time];
        if (samples?.TimeDeltas is not { } deltas) return [];
        var result = new double[deltas.Length];
        var t = 0.0;
        for (var i = 0; i < deltas.Length; i++) result[i] = t += deltas[i];
        return result;
    }

    private static string Key(string? debugName, string? codeId) => $"{debugName}|{codeId?.ToUpperInvariant()}";

    private static Dictionary<string, LibrarySymbols> IndexSymbols(RawSymbols raw)
    {
        var result = new Dictionary<string, LibrarySymbols>();
        foreach (var library in raw.Data)
        {
            var symbols = new LibrarySymbols(raw.StringTable, library);
            result[Key(library.DebugName, library.CodeId)] = symbols;
            result.TryAdd(Key(library.DebugName, null), symbols);
        }
        return result;
    }

    private sealed class LibrarySymbols
    {
        private readonly Dictionary<long, (string Function, string? File, int Line)[]> _names = [];
        private readonly Dictionary<long, long> _starts = [];
        private readonly Dictionary<long, (string Name, string Home)> _functions = [];

        public LibrarySymbols(string[] strings, RawLibrarySymbols raw)
        {
            // Files written by samply itself have one entry for each function, with the lines of whichever address
            // came first. Files written by prfl have one for each address.
            var shared = raw.KnownAddresses.CountBy(k => k[1]).Where(c => c.Value > 1).Select(c => c.Key).ToHashSet();
            foreach (var pair in raw.KnownAddresses)
            {
                var symbol = raw.SymbolTable[(int)pair[1]];
                var isShared = shared.Contains(pair[1]);
                _names[pair[0]] = symbol.Frames is { Length: > 0 } frames
                    ? [.. frames.Select(f => (strings[f.Function ?? symbol.Symbol], isShared || f.File is not { } file ? null : strings[file],
                        f.Line is null ? 0 : isShared ? StackEntry.UnreliableLine : (int)f.Line))]
                    : [(strings[symbol.Symbol], null, 0)];
                _starts[pair[0]] = symbol.Rva;
            }
            foreach (var function in _names.GroupBy(n => _starts[n.Key]))
                if (function.Select(n => n.Value[^1]).Where(f => f.File is not null).GroupBy(f => (f.Function, File: f.File!))
                        .OrderByDescending(f => f.Count()).ThenBy(f => f.Key.File, StringComparer.Ordinal).FirstOrDefault() is { } most)
                    _functions[function.Key] = most.Key;
        }

        /// <summary>Functions that aren't inlined, with the file that most of their code comes from, if that's known.</summary>
        public IEnumerable<(string Name, string Home)> Functions => _functions.Values;

        public string? HomeOf(long address) => _starts.TryGetValue(address, out var start) && _functions.TryGetValue(start, out var function) ? function.Home : null;

        public (string Function, string? File, int Line)[]? Lookup(long address) => _names.GetValueOrDefault(address);
    }

    private sealed class RawProfile
    {
        public RawMeta? Meta { get; set; }
        public List<RawLib>? Libs { get; set; }
        public List<RawThread>? Threads { get; set; }
        public RawShared? Shared { get; set; }
    }

    private sealed class RawMeta
    {
        public double Interval { get; set; }
        public double? StartTime { get; set; }
        public string? Oscpu { get; set; }
        public bool? Symbolicated { get; set; }
        public RawUnits? SampleUnits { get; set; }
    }

    private sealed class RawUnits
    {
        [JsonPropertyName("threadCPUDelta")] public string? ThreadCPUDelta { get; set; }
    }

    private sealed class RawLib
    {
        public string? Name { get; set; }
        public string? Path { get; set; }
        public string? DebugName { get; set; }
        public string? CodeId { get; set; }
        public string? BreakpadId { get; set; }
        public string? Arch { get; set; }
    }

    private class RawShared
    {
        public RawStackTable? StackTable { get; set; }
        public RawFrameTable? FrameTable { get; set; }
        public RawFuncTable? FuncTable { get; set; }
        public RawResourceTable? ResourceTable { get; set; }
        public string[]? StringArray { get; set; }
    }

    private sealed class RawThread : RawShared
    {
        public string? Name { get; set; }
        public string? ProcessName { get; set; }
        public bool IsMainThread { get; set; }
        public JsonElement Pid { get; set; }
        public JsonElement Tid { get; set; }
        public RawSamples? Samples { get; set; }
    }

    private sealed class RawSamples
    {
        public int?[]? Stack { get; set; }
        public double[]? Time { get; set; }
        public double[]? TimeDeltas { get; set; }
        [JsonPropertyName("threadCPUDelta")] public double?[]? ThreadCPUDelta { get; set; }
    }

    private sealed class RawStackTable
    {
        public int?[] Prefix { get; set; } = [];
        public int[] Frame { get; set; } = [];
    }

    private sealed class RawFrameTable
    {
        public long?[]? Address { get; set; }
        public int[]? InlineDepth { get; set; }
        public int[] Func { get; set; } = [];
    }

    private sealed class RawFuncTable
    {
        public int[] Name { get; set; } = [];
        public int?[]? Resource { get; set; }
    }

    private sealed class RawResourceTable
    {
        public int?[] Lib { get; set; } = [];
    }

    private sealed class RawSymbols
    {
        [JsonPropertyName("string_table")] public string[] StringTable { get; set; } = [];
        public RawLibrarySymbols[] Data { get; set; } = [];
    }

    private sealed class RawLibrarySymbols
    {
        [JsonPropertyName("debug_name")] public string? DebugName { get; set; }
        [JsonPropertyName("debug_id")] public string? DebugId { get; set; }
        [JsonPropertyName("code_id")] public string? CodeId { get; set; }
        [JsonPropertyName("symbol_table")] public RawSymbol[] SymbolTable { get; set; } = [];
        /// <summary>Pairs of [address, index into the symbol table].</summary>
        [JsonPropertyName("known_addresses")] public long[][] KnownAddresses { get; set; } = [];
    }

    private sealed class RawSymbol
    {
        public long Rva { get; set; }
        public long? Size { get; set; }
        public int Symbol { get; set; }
        public RawSymbolFrame[]? Frames { get; set; }
    }

    private sealed class RawSymbolFrame
    {
        public int? Function { get; set; }
        public int? File { get; set; }
        public long? Line { get; set; }
    }
}
