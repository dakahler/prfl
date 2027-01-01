using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Prfl.Core;

/// <summary>
/// Remembers how things looked, such as what was selected in each recording. This is only a convenience, so failing to
/// read or save it is never reported.
/// </summary>
/// <param name="folder">Where to keep one file for each name, or null to forget everything when the app closes.</param>
public sealed class SavedViews(string? folder = null)
{
    private const int MaxFiles = 500;
    private static readonly JsonSerializerOptions Options = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private readonly Dictionary<string, string> _known = [];

    /// <summary>
    /// A name for a recording that depends only on its content, so that it's recognized after being moved, renamed or
    /// copied. Recordings can be large, so this reads only the start and the end.
    /// </summary>
    public static string NameFor(string recordingPath)
    {
        const int part = 65536;
        using var file = File.OpenRead(recordingPath);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(file.Length));
        var buffer = new byte[part];
        hash.AppendData(buffer, 0, file.ReadAtLeast(buffer, part, throwOnEndOfStream: false));
        file.Position = Math.Max(0, file.Length - part);
        hash.AppendData(buffer, 0, file.ReadAtLeast(buffer, part, throwOnEndOfStream: false));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..32];
    }

    public T? Load<T>(string name) where T : class
    {
        try
        {
            // Another prfl window may have changed it.
            if (folder is not null && File.Exists(PathOf(name))) _known[name] = File.ReadAllText(PathOf(name));
            return _known.TryGetValue(name, out var json) ? JsonSerializer.Deserialize<T>(json, Options) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Does nothing if it's the same as last time, so this can be called often.</summary>
    public void Save<T>(string name, T view) where T : class
    {
        var json = JsonSerializer.Serialize(view, Options);
        if (_known.TryGetValue(name, out var old) && old == json) return;
        var isNew = old is null;
        _known[name] = json;
        if (folder is null) return;
        try
        {
            Directory.CreateDirectory(folder);
            // Write to a second file first, so that a failure can't damage what's there.
            var temporary = $"{PathOf(name)}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, PathOf(name), overwrite: true);
            if (isNew)
                foreach (var file in new DirectoryInfo(folder).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(MaxFiles)) file.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private string PathOf(string name) => Path.Combine(folder!, name + ".json");
}
