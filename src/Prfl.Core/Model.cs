namespace Prfl.Core;

public sealed record FunctionInfo(int Id, string Name, string Module);

public sealed record ThreadInfo(int Id, string Name, string ProcessName, string Pid, string Tid, int SampleCount)
{
    public bool IsMain { get; init; }
    public string Display => $"{ProcessName} / {Name} ({Tid})";
}

/// <summary>One function call inferred from consecutive samples. Times are in milliseconds.</summary>
/// <param name="StartMs">Start, relative to the first sample in the profile.</param>
/// <param name="CpuMs">Estimated on-CPU time, or null if the profile has no usable CPU deltas.</param>
/// <param name="IsRecursive">The same function was already active further up the stack.</param>
/// <param name="IsTruncated">The call was already running at the thread's first sample, or still running at its last.</param>
/// <param name="FirstSample">Index of the call's first sample in <see cref="Profile.Samples"/> for its thread.</param>
/// <param name="Depth">How many functions were above it on the stack.</param>
public readonly record struct Call(
    int FunctionId, int ThreadId, double StartMs, double DurationMs,
    int Samples, double? CpuMs, bool IsRecursive, bool IsTruncated, int FirstSample, int Depth);

public sealed class Profile
{
    public required string Path { get; init; }
    public required double IntervalMs { get; init; }
    public required bool IsSymbolicated { get; init; }
    /// <summary>More than half of the places in the stacks only have an address. Counting functions would exaggerate, because each address is one.</summary>
    public bool IsMostlyUnnamed
    {
        get
        {
            var entries = Samples.SelectMany(t => t.Stacks).OfType<StackEntry[]>().SelectMany(s => s).ToList();
            return !IsSymbolicated || entries.Count(e => Functions[e.FunctionId].Name.StartsWith("0x", StringComparison.Ordinal)) * 2 > entries.Count;
        }
    }
    /// <summary>The same, but only for the program itself. System libraries usually have names, which hides that the program has none.</summary>
    public bool IsProgramUnnamed
    {
        get
        {
            var entries = Samples.SelectMany(t => t.Stacks).OfType<StackEntry[]>().SelectMany(s => s).Where(e => IsOwnCode[e.FunctionId]).ToList();
            return entries.Count(e => Functions[e.FunctionId].Name.StartsWith("0x", StringComparison.Ordinal)) * 2 > entries.Count;
        }
    }
    public required IReadOnlyList<FunctionInfo> Functions { get; init; }
    public required IReadOnlyList<ThreadInfo> Threads { get; init; }
    /// <summary>Calls for each function, indexed by function ID and ordered by start time within each thread.</summary>
    public required IReadOnlyList<IReadOnlyList<Call>> CallsByFunction { get; init; }
    /// <summary>The samples that the calls were worked out from, indexed by thread ID.</summary>
    public required IReadOnlyList<ThreadSamples> Samples { get; init; }
    /// <summary>Calls by thread ID, then by depth on the stack, ordered by start time.</summary>
    public IReadOnlyList<IReadOnlyList<IReadOnlyList<Call>>> Lanes { get; init; } = [];
    /// <summary>Paths of source files, as they were when the program was built.</summary>
    public IReadOnlyList<string> SourceFiles { get; init; } = [];
    public DateTimeOffset? RecordedAt { get; init; }
    /// <summary>The operating system it was recorded on.</summary>
    public string? System { get; init; }

    /// <summary>Names of libraries that seem to be part of the program: they're next to it or in its app, and their source files are known.</summary>
    public IReadOnlySet<string> OwnLibraries { get; init; } = new HashSet<string>();

    /// <summary>For each function ID, whether it belongs to the recorded program itself and not to a library of the system or someone else.</summary>
    public IReadOnlyList<bool> IsOwnCode => field ??= FindOwnCode();

    private bool[] FindOwnCode()
    {
        var programs = Threads.Select(t => global::System.IO.Path.GetFileNameWithoutExtension(t.ProcessName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. Functions.Select(f => f.Module.Length > 0
            && (programs.Contains(f.Module) || OwnLibraries.Contains(f.Module) || programs.Contains(global::System.IO.Path.GetFileNameWithoutExtension(f.Module))))];
    }

    /// <summary>The calls of a thread without those of library functions.</summary>
    public OwnCalls OwnCallsOf(int threadId) => (_ownCalls ??= new OwnCalls?[Lanes.Count])[threadId] ??= new OwnCalls(Lanes[threadId], IsOwnCode);
    private OwnCalls?[]? _ownCalls;

    public int SampleCount => Threads.Sum(t => t.SampleCount);

    /// <summary>The program used much more CPU time than the samples cover.</summary>
    public bool LacksSamples => SampleCount == 0
        || Samples.Sum(s => s.CpuDeltasMs?.Sum() ?? 0) is > 100 and var cpu && SampleCount * IntervalMs < cpu / 4;
}
