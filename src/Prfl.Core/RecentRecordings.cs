using System.Text.Json;

namespace Prfl.Core;

/// <summary>
/// The recordings used most recently, newest first. The list is only a convenience, so failing to read or save
/// it is never reported.
/// </summary>
/// <param name="storePath">The file that keeps the list, or null to forget it when the app closes.</param>
/// <param name="recordingsFolder">Recordings here fill the list the first time, before anything has been saved to it.</param>
public sealed class RecentRecordings(string? storePath = null, string? recordingsFolder = null)
{
    public const int MaxCount = 10;
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private List<string> _paths = [];

    /// <summary>Raised when this window changes the list.</summary>
    public event Action? Changed;

    /// <summary>Reads the list again, because another prfl window may have changed it.</summary>
    public IReadOnlyList<string> Load()
    {
        if (storePath is null) return _paths;
        try
        {
            if (File.Exists(storePath)) _paths = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(storePath)) ?? [];
            else if (Directory.Exists(recordingsFolder))
                _paths = [.. new DirectoryInfo(recordingsFolder).EnumerateFiles("*" + ProfileLoader.Extension)
                    .OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxCount).Select(f => f.FullName)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return _paths;
    }

    /// <summary>Puts a recording at the top of the list.</summary>
    public void Add(string path)
    {
        path = Path.GetFullPath(path);
        Save([path, .. Without(path).Take(MaxCount - 1)]);
    }

    public void Remove(string path) => Save([.. Without(Path.GetFullPath(path))]);

    public void Clear() => Save([]);

    private IEnumerable<string> Without(string path) => Load().Where(p => !PathComparer.Equals(p, path));

    private void Save(List<string> paths)
    {
        _paths = paths;
        Write(paths);
        Changed?.Invoke();
    }

    private void Write(List<string> paths)
    {
        if (storePath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            // Write to a second file first, so that a failure can't damage the list.
            var temporary = $"{storePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(paths));
            File.Move(temporary, storePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
