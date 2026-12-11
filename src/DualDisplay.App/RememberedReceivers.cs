using System.IO;
using System.Text.Json;
using DualDisplay.Core.Diagnostics;

namespace DualDisplay.App;

/// <summary>
/// Remembers which screens the user last mirrored to, so the same TVs (e.g. the two at church) reconnect
/// on their own each time instead of being picked by hand. Stored as a small JSON file in %AppData%.
/// </summary>
public sealed class RememberedReceivers
{
    private readonly string _path;
    private readonly object _lock = new();
    private HashSet<string> _ids;

    public RememberedReceivers(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dual Display", "remembered.json");
        _ids = Load(_path);
    }

    public bool Contains(string id) { lock (_lock) return _ids.Contains(id); }

    public IReadOnlyCollection<string> Ids { get { lock (_lock) return [.. _ids]; } }

    public void Remember(string id)
    {
        lock (_lock)
        {
            if (!_ids.Add(id)) return;
            Save();
        }
    }

    public void Forget(string id)
    {
        lock (_lock)
        {
            if (!_ids.Remove(id)) return;
            Save();
        }
    }

    private static HashSet<string> Load(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) is { } ids)
                return new HashSet<string>(ids, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            DiagnosticLog.Warn("Could not read remembered.json; starting empty", ex);
        }
        return new HashSet<string>(StringComparer.Ordinal);
    }

    private void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, $".remembered.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(_ids.ToArray()));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Warn("Could not save remembered.json", ex);
        }
    }
}
