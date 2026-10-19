using System.IO;
using System.Text.Json;

namespace DualDisplay.App;

/// <summary>
/// Small persisted settings that aren't the remembered TV list: currently the logo image shown on the black
/// screen. Stored as JSON next to remembered.json in %AppData%.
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
    }

    /// <summary>Full path to the logo image shown centred on the black screen, or null for a plain black screen.</summary>
    public string? LogoPath { get; set; }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(new Stored(LogoPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to persist a setting is not worth interrupting the user over.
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
            // A missing or corrupt file just means defaults.
        }
        return new Stored(null);
    }

    private sealed record Stored(string? LogoPath);
}
