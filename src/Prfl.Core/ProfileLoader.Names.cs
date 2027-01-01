using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Prfl.Core;

public static partial class ProfileLoader
{
    private const string MicrosoftSymbolServer = "https://msdl.microsoft.com/download/symbols";

    /// <summary>
    /// Looks up the function names for a recording that has none, and saves them next to it. samply does the looking
    /// up, through the local server that it normally runs for Firefox Profiler.
    /// </summary>
    public static async Task AddNamesAsync(string samply, string path, bool useMicrosoftSymbolServer = false, CancellationToken cancel = default)
    {
        RawProfile raw;
        await using (var stream = OpenMaybeGzip(path)) raw = await ReadJson<RawProfile>(stream, path, cancel);
        var addresses = UsedAddresses(raw);

        var info = new ProcessStartInfo(samply) { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in (string[])["load", path, "--no-open"]) info.ArgumentList.Add(argument);
        if (useMicrosoftSymbolServer)
        {
            info.ArgumentList.Add("--windows-symbol-server");
            info.ArgumentList.Add(MicrosoftSymbolServer);
        }
        using var server = Process.Start(info)!;
        try
        {
            var errors = server.StandardError.ReadToEndAsync(cancel);
            // samply prints the address of a web page, which includes the address of its symbol server.
            var page = await server.StandardOutput.ReadLineAsync(cancel);
            if (page is null || SymbolServerPattern().Match(page) is not { Success: true } match)
                throw new InvalidOperationException($"samply's symbol server didn't start. {(page is null ? await errors : page)}".Trim());
            // Nothing else it prints matters, but it would stop if nobody read that.
            _ = server.StandardOutput.ReadToEndAsync(cancel);
            var url = Uri.UnescapeDataString(match.Groups[1].Value) + "/symbolicate/v5";

            // Downloading symbols can take minutes, so there's no time limit.
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
            var strings = new StringIndex();
            var libraries = new List<RawLibrarySymbols>();
            foreach (var (library, used) in addresses)
                if (await NameLibrary(http, url, raw.Libs![library], used, strings, cancel) is { KnownAddresses.Length: > 0 } named)
                    libraries.Add(named);
            await SaveSymbols(new RawSymbols { StringTable = [.. strings.Strings], Data = [.. libraries] }, SymbolPath(path), cancel);
        }
        finally
        {
            if (!server.HasExited) server.Kill();
        }
    }

    /// <summary>
    /// Looks up the names and lines of an older recording again. Libraries that can't be found any more, or that have
    /// changed, keep what they had.
    /// </summary>
    public static async Task RefreshNamesAsync(string samply, string path, CancellationToken cancel = default)
    {
        // samply would use the existing symbol file instead of looking anything up, so give it a copy without one.
        var folder = Directory.CreateTempSubdirectory("prfl-");
        try
        {
            var copy = Path.Combine(folder.FullName, "recording" + Extension);
            File.Copy(path, copy);
            await AddNamesAsync(samply, copy, cancel: cancel);
            var fresh = await ReadSymbols(SymbolPath(copy));
            var old = FindSymbolFile(path) is { } existing ? await ReadSymbols(existing) : new RawSymbols();

            var offset = old.StringTable.Length;
            foreach (var symbol in fresh.Data.SelectMany(l => l.SymbolTable))
            {
                symbol.Symbol += offset;
                foreach (var frame in symbol.Frames ?? []) (frame.Function, frame.File) = (frame.Function + offset, frame.File + offset);
            }
            var found = fresh.Data.Select(l => Key(l.DebugName, l.CodeId)).ToHashSet();
            await SaveSymbols(new RawSymbols
            {
                StringTable = [.. old.StringTable, .. fresh.StringTable],
                Data = [.. fresh.Data, .. old.Data.Where(l => !found.Contains(Key(l.DebugName, l.CodeId)))],
            }, SymbolPath(path), cancel);
        }
        finally { folder.Delete(recursive: true); }

        async Task<RawSymbols> ReadSymbols(string file)
        {
            await using var stream = OpenMaybeGzip(file);
            return await ReadJson<RawSymbols>(stream, file, cancel);
        }
    }

    /// <summary>Adds function names to a new recording. If that fails, returns a message about it.</summary>
    internal static async Task<string?> TryAddNamesAsync(string samply, string path, bool useMicrosoftSymbolServer = false)
    {
        try
        {
            await AddNamesAsync(samply, path, useMicrosoftSymbolServer);
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or HttpRequestException or IOException or Win32Exception)
        {
            return $"The recording was saved, but without function names. {e.Message}";
        }
    }

    [GeneratedRegex("[?&]symbolServer=([^&]+)")]
    private static partial Regex SymbolServerPattern();

    private static async Task<RawLibrarySymbols> NameLibrary(
        HttpClient http, string url, RawLib library, HashSet<long> addresses, StringIndex strings, CancellationToken cancel)
    {
        var request = new
        {
            memoryMap = new[] { new[] { library.DebugName, library.BreakpadId } },
            stacks = new[] { addresses.Select(a => new[] { 0, a }).ToArray() },
        };
        using var response = await http.PostAsJsonAsync(url, request, cancel);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancel), cancellationToken: cancel);
        if (!json.RootElement.TryGetProperty("results", out var results))
            throw new InvalidDataException($"samply's symbol server answered: {json.RootElement}");

        var symbols = new List<RawSymbol>();
        var known = new List<long[]>();
        foreach (var frame in results[0].GetProperty("stacks")[0].EnumerateArray())
        {
            // Addresses without a name are left out, as samply does.
            if (Text(frame, "function") is not { } function) continue;
            var address = Hex(frame, "module_offset")!.Value;
            var frames = new List<RawSymbolFrame>();
            if (frame.TryGetProperty("inlines", out var inlines)) frames.AddRange(inlines.EnumerateArray().Select(f => Frame(f, Text(f, "function"))));
            if (frames.Count > 0 || frame.TryGetProperty("file", out _)) frames.Add(Frame(frame, function));
            known.Add([address, symbols.Count]);
            symbols.Add(new RawSymbol
            {
                Rva = address - (Hex(frame, "function_offset") ?? 0), Size = Hex(frame, "function_size"),
                Symbol = strings.Add(function), Frames = frames.Count > 0 ? [.. frames] : null,
            });
        }
        return new RawLibrarySymbols
        {
            DebugName = library.DebugName, DebugId = DebugId(library.BreakpadId), CodeId = library.CodeId ?? "",
            SymbolTable = [.. symbols], KnownAddresses = [.. known],
        };

        RawSymbolFrame Frame(JsonElement e, string? function) => new()
        {
            Function = function is null ? null : strings.Add(function),
            File = Text(e, "file") is { } file ? strings.Add(file) : null,
            Line = e.TryGetProperty("line", out var line) ? line.GetInt64() : null,
        };

        static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var value) ? value.GetString() : null;
        static long? Hex(JsonElement e, string name) => Text(e, name) is { } text ? Convert.ToInt64(text, 16) : null;
    }

    /// <summary>Changes a Breakpad ID (32 digits and an age, without separators) to the form in samply's symbol files.</summary>
    internal static string? DebugId(string? breakpadId)
    {
        if (breakpadId is null || !Guid.TryParseExact(breakpadId.AsSpan(0, Math.Min(32, breakpadId.Length)), "N", out var guid)) return breakpadId;
        var age = breakpadId[32..].TrimStart('0').ToLowerInvariant();
        return age.Length > 0 ? $"{guid:D}-{age}" : guid.ToString("D");
    }

    /// <summary>
    /// A program started with a relative path, such as ./game, is recorded with that path. Only its own folder would
    /// make sense of it, so this puts full paths there instead. Otherwise its functions wouldn't get names.
    /// </summary>
    /// <param name="programPath">The full path of the program.</param>
    internal static void CompletePaths(string path, string programPath)
    {
        try
        {
            var text = File.ReadAllText(path);
            var relative = LibraryPath().Matches(text).Select(m => JsonSerializer.Deserialize<string>(m.Groups[1].Value)!)
                .Where(p => p.Length > 0 && !Path.IsPathRooted(p) && p.Contains('/')).Distinct().ToList();
            if (relative.FirstOrDefault(p => Path.GetFileName(p) == Path.GetFileName(programPath)) is not { } program) return;
            // The program's libraries can be relative to the same folder.
            var end = "/" + (program.StartsWith("./", StringComparison.Ordinal) ? program[2..] : program);
            var folder = programPath.EndsWith(end, StringComparison.Ordinal) ? programPath[..^end.Length] + "/" : null;
            foreach (var old in relative)
                if ((old == program ? programPath : folder is null ? null : Path.GetFullPath(old, folder)) is { } full)
                    foreach (var name in (string[])["path", "debugPath"])
                        text = text.Replace($"\"{name}\":{Json(old)}", $"\"{name}\":{Json(full)}");
            // In two steps, so that the recording isn't lost if this is interrupted.
            File.WriteAllText(path + ".tmp", text);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        // The recording is still good without this.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or OutOfMemoryException) { }

        static string Json(string value) => JsonSerializer.Serialize(value, PlainJson);
    }

    // Writes text the way samply does, without escaping more than it has to.
    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"""path"":(""(?:[^""\\]|\\.)*"")")]
    private static partial Regex LibraryPath();

    /// <summary>
    /// Corrects the time of a recording that samply has imported, because samply puts the time of the import there.
    /// Only changes a few characters near the start of the file.
    /// </summary>
    internal static void SetStartTime(string path, DateTimeOffset time)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        var start = new byte[Math.Min(file.Length, 65536)];
        file.ReadExactly(start);
        var match = Regex.Match(Encoding.Latin1.GetString(start), "\"startTime\":([0-9.eE+]+)");
        var text = time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        if (!match.Success || text.Length > match.Groups[1].Length) return;
        file.Position = match.Groups[1].Index;
        // Spaces after a number are allowed.
        file.Write(Encoding.ASCII.GetBytes(text.PadRight(match.Groups[1].Length)));
    }

    private sealed class StringIndex
    {
        private readonly Dictionary<string, int> _indexes = [];
        public List<string> Strings { get; } = [];

        public StringIndex() => Add("UNKNOWN");

        public int Add(string text)
        {
            if (!_indexes.TryGetValue(text, out var index))
            {
                _indexes.Add(text, index = Strings.Count);
                Strings.Add(text);
            }
            return index;
        }
    }
}
