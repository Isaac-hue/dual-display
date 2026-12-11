using System.IO;
using System.Text.Json;
using DualDisplay.Core.Diagnostics;

namespace DualDisplay.App;

/// <summary>
/// Persisted user preferences (logo path, quality preset, audio toggle, Mirror/Extend mode, and Lock mode)
/// stored as JSON next to remembered.json in %AppData%.
/// </summary>
public sealed class AppSettings
{
    private readonly string _path;

    public AppSettings(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dual Display", "settings.json");
        var loaded = Load(_path);
        LogoPath = loaded.LogoPath;
        QualityLabel = loaded.QualityLabel;
        AudioEnabled = loaded.AudioEnabled;
        IsExtend = loaded.IsExtend;
        LockMode = loaded.LockMode;
    }

    /// <summary>Full path to the logo image shown centred on the black screen, or null for a plain black screen.</summary>
    public string? LogoPath { get; set; }

    /// <summary>Label of the last chosen quality preset (e.g. "Balanced").</summary>
    public string? QualityLabel { get; set; }

    /// <summary>Whether system audio streaming was turned on.</summary>
    public bool AudioEnabled { get; set; }

    /// <summary>Whether Extend mode was selected rather than Mirror mode.</summary>
    public bool IsExtend { get; set; }

    /// <summary>Whether Lock mode (keep screen awake) was turned on.</summary>
    public bool LockMode { get; set; }

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, $".settings.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(new Stored(LogoPath, QualityLabel, AudioEnabled, IsExtend, LockMode)));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Warn("Could not save settings.json", ex);
        }
    }

    private static Stored Load(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Stored>(File.ReadAllText(path)) is { } stored)
                return stored;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            DiagnosticLog.Warn("Could not read settings.json; using defaults", ex);
        }
        return new Stored(null, null, false, false, false);
    }

    private sealed record Stored(
        string? LogoPath,
        string? QualityLabel = null,
        bool AudioEnabled = false,
        bool IsExtend = false,
        bool LockMode = false);
}
