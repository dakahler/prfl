using System.Security.Cryptography;

namespace Prfl.Core;

/// <param name="Path">The new recording.</param>
/// <param name="Warning">What went wrong, if the recording can still be used.</param>
/// <param name="NoNamesHelp">What to tell the user if most functions turn out to have no name.</param>
public sealed record ImportedProfile(string Path, string? Warning, string NoNamesHelp);

public static partial class ProfileLoader
{
    private static readonly string[] SamplyExtensions = [".json.gz", ".json"];

    private enum ImportKind { Samply, PerfData, PerfScript, Etl }

    /// <summary>Whether this has to be imported. Recordings, and the files with their names, can just be opened.</summary>
    public static bool NeedsImport(string path) => !IsRecording(ProfileFor(path));

    /// <summary>
    /// Makes a recording in the given folder from a profile that another tool saved. Importing the same profile again
    /// gives the same recording.
    /// </summary>
    /// <param name="source">
    /// A profile from samply or the file with its function names, a perf.data file, the text from perf script, a Windows
    /// trace (.etl), or a VTune result.
    /// </param>
    /// <param name="samply">The path of samply, which reads perf.data files and Windows traces.</param>
    public static async Task<ImportedProfile> ImportAsync(
        string source, string folder, string? samply = null, IProgress<string>? status = null, CancellationToken cancel = default)
    {
        string name;
        if (VTuneResultOf(source) is { } result)
        {
            name = Path.GetFileName(result);
            source = PerfFileIn(result) ?? throw new InvalidDataException(
                Directory.EnumerateFiles(result, "*.vtune").Any() ? NoVTuneSamples : "This folder isn't a VTune result.");
        }
        else
        {
            source = SamplyProfileFor(source);
            name = StemOf(source);
        }
        var kind = await Identify(source, cancel);
        if (kind is ImportKind.PerfData or ImportKind.Etl && samply is null)
            throw new InvalidDataException("This needs samply. Install it from github.com/mstange/samply, or set SAMPLY_PATH to its location.");

        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            var recordedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(source));
            string? warning = null;
            switch (kind)
            {
                case ImportKind.Samply:
                    await CopyUnzipped(source, temporary, cancel);
                    break;
                case ImportKind.PerfScript:
                    using (var reader = new StreamReader(OpenMaybeGzip(source))) warning = await PerfScript.ConvertAsync(reader, temporary, recordedAt, cancel);
                    break;
                default:
                    await ConvertWithSamply(samply!, source, temporary, cancel);
                    break;
            }
            var length = TimeSpan.Zero;
            // Any program can write JSON, so check before keeping a copy.
            await using (var stream = File.OpenRead(temporary))
            {
                if (await ReadJson<RawProfile>(stream, source, cancel) is not { Threads: { } threads, Meta: not null })
                    throw new InvalidDataException("This isn't a samply profile: it has no threads.");
                if (kind != ImportKind.Samply && threads.All(t => t.Samples?.Stack is not { Length: > 0 })) throw new InvalidDataException("It has no samples.");
                if (kind == ImportKind.Etl) length = LengthOf(threads);
            }
            // samply puts the time of the import there. Windows last changed the file when the recording ended.
            if (kind == ImportKind.Etl) SetStartTime(temporary, recordedAt - length);

            var destination = Path.Combine(folder, name + Extension);
            for (var i = 2; File.Exists(destination) && !await HaveSameContent(temporary, destination, cancel); i++)
                destination = Path.Combine(folder, $"{name}-{i}{Extension}");

            var isNew = !File.Exists(destination);
            // Keep names that were added to an earlier import. But names left over from a deleted recording would be wrong.
            if (isNew) File.Delete(SymbolPath(destination));
            if (kind == ImportKind.Samply && FindSymbolFile(destination) is null && SamplySymbolsOf(source) is { } symbols)
            {
                var temporarySymbols = temporary + SymbolExtension;
                try
                {
                    await CopyUnzipped(symbols, temporarySymbols, cancel);
                    File.Move(temporarySymbols, SymbolPath(destination));
                }
                finally { File.Delete(temporarySymbols); }
            }
            if (isNew) File.Move(temporary, destination);

            if (kind is ImportKind.PerfData or ImportKind.Etl && FindSymbolFile(destination) is null)
            {
                status?.Report("Finding function names…");
                warning = await TryAddNamesAsync(samply!, destination);
            }
            return new ImportedProfile(destination, warning, kind switch
            {
                ImportKind.Samply => "This profile has no function names. samply saves them in a .syms.json file when it runs with --unstable-presymbolicate. Put that file next to the original, then import it again.",
                ImportKind.PerfData => "Most functions have no names, because a perf.data file doesn't contain them and this computer doesn't have the same programs. On the computer where it was recorded, run: perf script -F +pid > profile.txt. Then import profile.txt instead.",
                ImportKind.Etl => "Most functions have no names. They come from PDB files, which have to be where the program was built.",
                _ => "Most functions have no names. Build the program with symbols, and record it again.",
            });
        }
        finally { File.Delete(temporary); }
    }

    private static TimeSpan LengthOf(List<RawThread> threads)
    {
        var times = threads.Select(t => SampleTimes(t.Samples)).Where(t => t.Length > 0).ToList();
        return times.Count == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(times.Max(t => t[^1]) - times.Min(t => t[0]));
    }

    private static async Task<ImportKind> Identify(string path, CancellationToken cancel)
    {
        // Windows traces have no clear marking at the start. samply goes by the extension too.
        if (path.EndsWith(".etl", StringComparison.OrdinalIgnoreCase))
            return OperatingSystem.IsWindows() ? ImportKind.Etl
                : throw new InvalidDataException("Windows traces can only be imported on Windows. Import it in prfl there, then copy the .prfl and .syms.json files to this computer.");
        var start = new byte[65536];
        await using var stream = OpenMaybeGzip(path);
        var length = await stream.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, cancel);
        if (IsPerfData(start.AsSpan(0, length))) return ImportKind.PerfData;
        var text = System.Text.Encoding.UTF8.GetString(start, 0, length);
        if (text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith('{')) return ImportKind.Samply;
        if (PerfScript.Matches(text)) return ImportKind.PerfScript;
        throw new InvalidDataException("It isn't a profile that prfl can read. It can import profiles from samply, perf.data files, the text from perf script, Windows traces (.etl), and VTune results that were recorded with perf.");
    }

    private static bool IsPerfData(ReadOnlySpan<byte> start) => start.StartsWith("PERFILE2"u8) || start.StartsWith("2ELIFREP"u8);

    private static async Task ConvertWithSamply(string samply, string source, string destination, CancellationToken cancel)
    {
        // samply can't read zipped files.
        var unzipped = destination + ".data";
        try
        {
            bool isZipped;
            await using (var stream = File.OpenRead(source)) isZipped = stream.ReadByte() == 0x1f && stream.ReadByte() == 0x8b;
            if (isZipped)
            {
                await CopyUnzipped(source, unzipped, cancel);
                File.SetLastWriteTimeUtc(unzipped, File.GetLastWriteTimeUtc(source));
            }
            var log = await SamplyRunner.ConvertAsync(samply, ["import", isZipped ? unzipped : source, "--save-only", "--output", destination], cancel);
            if (!File.Exists(destination)) throw new InvalidDataException($"samply couldn't read it.\n{log}".Trim());
        }
        finally { File.Delete(unzipped); }
    }

    private const string NoVTuneSamples = "This VTune result has no perf file in it. prfl needs the time and stack of every sample, and VTune only exports totals. "
        + "On Linux, VTune records with perf if its own driver isn't installed, and prfl looks for that file. Or record the program with prfl, samply or perf instead.";

    /// <summary>The folder of a VTune result, if this is one or the .vtune file inside it. Exported reports and raw driver files have none.</summary>
    private static string? VTuneResultOf(string path)
    {
        if (Directory.Exists(path)) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (path.EndsWith(".vtune", StringComparison.OrdinalIgnoreCase)) return Path.GetDirectoryName(Path.GetFullPath(path));
        if (path.EndsWith(".tb6", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tb7", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(NoVTuneSamples);
        return null;
    }

    private static string? PerfFileIn(string folder)
    {
        return new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3 })
            .OrderByDescending(f => f.Length).FirstOrDefault(StartsLikePerf)?.FullName;

        static bool StartsLikePerf(FileInfo file)
        {
            var start = new byte[8];
            using var stream = file.OpenRead();
            return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && IsPerfData(start);
        }
    }

    private static string StemOf(string path)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        return Path.GetFileNameWithoutExtension(name) is { Length: > 0 } stem ? stem : name;
    }

    // samply names the symbols of profile.json "profile.syms.json", but those of profile.json.gz "profile.json.syms.json".
    // Accept either, because the profile may have been zipped or unzipped since.
    private static string? SamplySymbolsOf(string profile)
    {
        var stem = Path.Combine(Path.GetDirectoryName(profile) ?? "", StemOf(profile));
        string[] names = [stem + SymbolExtension, stem + ".json" + SymbolExtension];
        if (profile.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) Array.Reverse(names);
        return names.FirstOrDefault(File.Exists);
    }

    private static string SamplyProfileFor(string path)
    {
        if (!path.EndsWith(SymbolExtension, StringComparison.OrdinalIgnoreCase)) return path;
        var stem = path[..^SymbolExtension.Length];
        // For "profile.json.syms.json", the stem already ends in ".json".
        return new[] { stem + ".gz", stem, stem + ".json", stem + ".json.gz" }.FirstOrDefault(p => SamplyExtensions.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && File.Exists(p))
            ?? throw new InvalidDataException("This file only has function names. Choose the profile it belongs to.");
    }

    private static async Task CopyUnzipped(string source, string destination, CancellationToken cancel)
    {
        await using var from = OpenMaybeGzip(source);
        await using var to = File.Create(destination);
        await from.CopyToAsync(to, cancel);
    }

    private static async Task<bool> HaveSameContent(string a, string b, CancellationToken cancel)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        await using var first = File.OpenRead(a);
        await using var second = File.OpenRead(b);
        return Convert.ToHexString(await SHA256.HashDataAsync(first, cancel)) == Convert.ToHexString(await SHA256.HashDataAsync(second, cancel));
    }
}
