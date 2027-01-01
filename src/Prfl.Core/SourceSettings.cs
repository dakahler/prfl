using System.Text.Json;

namespace Prfl.Core;

/// <summary>
/// Finds source files, and remembers where the user said they are. A recording has the paths from the computer that
/// built the program, so they may not exist here.
/// </summary>
/// <param name="storePath">The file that keeps the settings, or null to forget them when the app closes.</param>
public sealed class SourceSettings(string? storePath = null)
{
    private const int MaxMoves = 50;

    /// <summary>Files under one folder are now under another. Also used for single files.</summary>
    public sealed record Move(string From, string To);

    private sealed record Stored(List<Move> Moves, string? Editor);

    private Stored? _stored;

    /// <summary>The name of the editor to open files in.</summary>
    public string? Editor
    {
        get => Load().Editor;
        set => Save(Load() with { Editor = value });
    }

    /// <summary>Returns where the file is on this computer, or null if it can't be found.</summary>
    public string? Find(string recordedPath)
    {
        if (Path.IsPathFullyQualified(recordedPath) && File.Exists(recordedPath)) return recordedPath;
        var parts = Split(recordedPath);
        foreach (var move in Load().Moves)
        {
            var from = Split(move.From);
            // Only a path without a root can be relative to a folder that the user chose.
            if (move.From.Length == 0) { if (IsRooted(recordedPath)) continue; from = []; }
            if (from.Length > parts.Length || !from.SequenceEqual(parts[..from.Length], StringComparer.OrdinalIgnoreCase)) continue;
            var path = Join([.. Split(move.To), .. parts[from.Length..]]);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>
    /// Remembers that a file is somewhere else. Other files are then found too, by the part of the two paths that differs.
    /// </summary>
    public void Learn(string recordedPath, string actualPath)
    {
        string[] from = Split(recordedPath), to = Split(Path.GetFullPath(actualPath));
        var same = 0;
        // Keep the root of the actual path, so that the result is always a full path.
        while (same < from.Length && same < to.Length - 1 && from[^(same + 1)].Length > 0
               && string.Equals(from[^(same + 1)], to[^(same + 1)], StringComparison.OrdinalIgnoreCase)) same++;
        var move = new Move(string.Join('/', from[..^same]), Join(to[..^same]));
        var stored = Load();
        Save(stored with { Moves = [move, .. stored.Moves.Where(m => m.From != move.From).Take(MaxMoves - 1)] });
    }

    private static bool IsRooted(string path) => path.Length > 0 && (path[0] is '/' or '\\' || path.Length > 1 && path[1] == ':');

    // The recording may come from another operating system, so accept both separators.
    private static string[] Split(string path) => path.Split('/', '\\');
    private static string Join(string[] parts) => string.Join(Path.DirectorySeparatorChar, parts);

    private Stored Load()
    {
        if (_stored is not null) return _stored;
        try
        {
            if (storePath is not null && File.Exists(storePath)) _stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(storePath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return _stored = _stored is { Moves: not null } ? _stored : new Stored([], _stored?.Editor);
    }

    private void Save(Stored stored)
    {
        _stored = stored;
        if (storePath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            var temporary = $"{storePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(stored));
            File.Move(temporary, storePath, overwrite: true);
        }
        // Not being able to remember this is only a small annoyance.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
