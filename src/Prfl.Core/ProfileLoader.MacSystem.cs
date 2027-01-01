using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Prfl.Core;

/// <summary>
/// Names functions in Apple's system libraries. They live in one large shared cache rather than in separate
/// files, and samply can't read most of their names from it. Apple's atos tool can, but only on a Mac with the
/// same version of macOS that the recording was made on.
/// </summary>
public static partial class ProfileLoader
{
    private const int AddressesPerRun = 500;

    /// <summary>Adds missing names to <paramref name="symbols"/>. Returns whether it added any.</summary>
    private static async Task<bool> AddMacSystemNames(RawProfile raw, RawSymbols symbols, CancellationToken cancel)
    {
        if (!OperatingSystem.IsMacOS() || raw.Libs is not { } libraries) return false;
        var named = symbols.Data.Select(l => Key(l.DebugName, l.CodeId)).ToHashSet();
        var missing = UsedAddresses(raw)
            .Where(l => libraries[l.Key] is { Path: { } path, CodeId: not null, Arch: not null } library
                && (path.StartsWith("/usr/lib/") || path.StartsWith("/System/")) && !File.Exists(path)
                && !named.Contains(Key(library.DebugName, library.CodeId)))
            .ToList();
        if (missing.Count == 0 || !IsSameMacOS(libraries) || !await HasDeveloperTools(cancel)) return false;

        var results = new ConcurrentBag<(RawLib Library, List<(long Address, long Start, string Name)> Names)>();
        var work = missing.SelectMany(l => l.Value.Order().Chunk(AddressesPerRun).Select(a => (Library: libraries[l.Key], Addresses: a)));
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancel },
            async (item, token) => results.Add((item.Library, await RunAtos(item.Library, item.Addresses, token))));

        var strings = symbols.StringTable.ToList();
        var stringIds = new Dictionary<string, int>();
        var added = new List<RawLibrarySymbols>();
        foreach (var group in results.GroupBy(r => r.Library))
        {
            var table = new List<RawSymbol>();
            var known = new List<long[]>();
            foreach (var function in group.SelectMany(r => r.Names).GroupBy(n => (n.Start, n.Name)).OrderBy(f => f.Key.Start))
            {
                if (!stringIds.TryGetValue(function.Key.Name, out var id))
                {
                    id = stringIds[function.Key.Name] = strings.Count;
                    strings.Add(function.Key.Name);
                }
                known.AddRange(function.Select(n => (long[])[n.Address, table.Count]));
                table.Add(new RawSymbol { Rva = function.Key.Start, Symbol = id });
            }
            if (table.Count == 0) continue;
            added.Add(new RawLibrarySymbols
            {
                DebugName = group.Key.DebugName, CodeId = group.Key.CodeId, DebugId = Guid.Parse(group.Key.CodeId!).ToString("D"),
                SymbolTable = [.. table], KnownAddresses = [.. known.OrderBy(k => k[0])],
            });
        }
        symbols.StringTable = [.. strings];
        symbols.Data = [.. symbols.Data, .. added];
        return added.Count > 0;
    }

    /// <summary>Code addresses that appear in the profile, for each library index.</summary>
    private static Dictionary<int, HashSet<long>> UsedAddresses(RawProfile raw)
    {
        var result = new Dictionary<int, HashSet<long>>();
        foreach (var thread in raw.Threads!)
        {
            var frames = thread.FrameTable ?? raw.Shared?.FrameTable;
            var functions = thread.FuncTable ?? raw.Shared?.FuncTable;
            var resources = thread.ResourceTable ?? raw.Shared?.ResourceTable;
            if (frames?.Address is null || functions?.Resource is null || resources is null) continue;
            for (var i = 0; i < frames.Func.Length; i++)
            {
                if (frames.Address[i] is not { } address || address < 0) continue;
                if (functions.Resource[frames.Func[i]] is not { } resource || resource < 0 || resources.Lib[resource] is not { } library) continue;
                if (!result.TryGetValue(library, out var addresses)) result[library] = addresses = [];
                addresses.Add(address);
            }
        }
        return result;
    }

    private static async Task<List<(long, long, string)>> RunAtos(RawLib library, long[] addresses, CancellationToken cancel)
    {
        string[] arguments = ["-o", library.Path!, "-arch", library.Arch!, "-offset", .. addresses.Select(a => $"0x{a:x}")];
        var (exitCode, output) = await Run("/usr/bin/atos", arguments, cancel);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // Each address gives one line. If that ever isn't so, we can't tell which name belongs to which address.
        if (exitCode != 0 || lines.Length != addresses.Length) return [];
        var names = new List<(long, long, string)>();
        for (var i = 0; i < lines.Length; i++)
            if (AtosLine().Match(lines[i]) is { Success: true } match)
                names.Add((addresses[i], addresses[i] - long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), CleanName(match.Groups[1].Value)));
        return names;
    }

    /// <summary>Stubs are tiny functions that jump to the real one in another library.</summary>
    private static string CleanName(string name)
    {
        const string stub = "DYLD-STUB$$";
        return name.StartsWith(stub) ? $"{name[stub.Length..]} (stub)" : name;
    }

    // For example: "nanosleep (in libsystem_c.dylib) + 219"
    [GeneratedRegex(@"^(.+) \(in [^()]+\) \+ (\d+)\s*$")]
    private static partial Regex AtosLine();

    /// <summary>Without Apple's command line tools, running atos would only show a dialog offering to install them.</summary>
    private static async Task<bool> HasDeveloperTools(CancellationToken cancel) =>
        (await Run("/usr/bin/xcode-select", ["-p"], cancel)).ExitCode == 0;

    private static async Task<(int ExitCode, string Output)> Run(string program, IEnumerable<string> arguments, CancellationToken cancel)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true },
        };
        process.ErrorDataReceived += (_, _) => { };
        process.Start();
        process.BeginErrorReadLine();
        var output = await process.StandardOutput.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel);
        return (process.ExitCode, output);
    }

    /// <summary>
    /// Compares the IDs of system libraries in the recording with those loaded in this app. The shared cache is
    /// built as a whole, so if these match, the rest do too.
    /// </summary>
    private static bool IsSameMacOS(List<RawLib> libraries)
    {
        var recorded = libraries.Where(l => l is { Path: not null, CodeId: not null }).GroupBy(l => l.Path!).ToDictionary(g => g.Key, g => g.First().CodeId!);
        var matches = 0;
        var id = new byte[16];
        for (uint i = 0; i < ImageCount(); i++)
        {
            if (Marshal.PtrToStringUTF8(ImageName(i)) is not { } path || !path.StartsWith("/usr/lib/system/")
                || !recorded.TryGetValue(path, out var codeId) || !ImageId(ImageHeader(i), id)) continue;
            if (!Convert.ToHexString(id).Equals(codeId, StringComparison.OrdinalIgnoreCase)) return false;
            matches++;
        }
        return matches > 0;
    }

    [LibraryImport("libSystem.dylib", EntryPoint = "_dyld_image_count")]
    private static partial uint ImageCount();
    [LibraryImport("libSystem.dylib", EntryPoint = "_dyld_get_image_name")]
    private static partial nint ImageName(uint index);
    [LibraryImport("libSystem.dylib", EntryPoint = "_dyld_get_image_header")]
    private static partial nint ImageHeader(uint index);
    [LibraryImport("libSystem.dylib", EntryPoint = "_dyld_get_image_uuid")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool ImageId(nint header, [Out] byte[] id);
}
