using System.Text.Json;

namespace Prfl.Core;

public enum Appearance { System, Light, Dark }

/// <summary>What the user chose in the settings window.</summary>
/// <param name="storePath">The file that keeps them, or null to forget them when the app closes.</param>
public sealed class AppSettings(string? storePath = null)
{
    public static IReadOnlyList<int> Rates { get; } = [1000, 2000, 4000, 8000];

    private sealed record Stored
    {
        public string? RecordingsFolder { get; init; }
        public int Rate { get; init; } = 8000;
        public string? Appearance { get; init; }
        public bool ReopensTabs { get; init; }
    }

    private Stored? _stored;

    /// <summary>Where new recordings are saved, or null for the usual folder.</summary>
    public string? RecordingsFolder
    {
        get => Load().RecordingsFolder is { } folder && Path.IsPathFullyQualified(folder) ? folder : null;
        set => Save(Load() with { RecordingsFolder = value });
    }

    /// <summary>Samples per second, unless another rate is chosen for a recording.</summary>
    public int Rate
    {
        get => Rates.Contains(Load().Rate) ? Load().Rate : 8000;
        set => Save(Load() with { Rate = value });
    }

    // By name, so that the file stays readable, and a value from a newer version doesn't spoil the rest.
    public Appearance Appearance
    {
        get => Enum.TryParse<Appearance>(Load().Appearance, out var value) && Enum.IsDefined(value) ? value : Appearance.System;
        set => Save(Load() with { Appearance = value.ToString() });
    }

    /// <summary>Whether the recordings that were open are opened again when the app starts.</summary>
    public bool ReopensTabs
    {
        get => Load().ReopensTabs;
        set => Save(Load() with { ReopensTabs = value });
    }

    private Stored Load()
    {
        if (_stored is not null) return _stored;
        try
        {
            if (storePath is not null && File.Exists(storePath)) _stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(storePath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return _stored ??= new Stored();
    }

    private void Save(Stored stored)
    {
        if (stored == Load()) return;
        _stored = stored;
        if (storePath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            var temporary = $"{storePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(stored));
            File.Move(temporary, storePath, overwrite: true);
        }
        // They still apply until the app closes.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
