using System.Globalization;
using System.Text;

namespace DualDisplay.Core.Diagnostics;

/// <summary>
/// Thread-safe rolling text log stored under <c>%LocalAppData%\Dual Display\logs\dualdisplay.log</c>
/// so field issues during a live service leave an actionable trail without growing without bound.
/// </summary>
public static class DiagnosticLog
{
    private const long DefaultMaxBytes = 2 * 1024 * 1024; // 2 MiB active log + 1 rotated backup

    private static readonly object Sync = new();
    private static string _logPath = DefaultLogPath();

    public static string LogFilePath { get { lock (Sync) return _logPath; } }

    public static string LogDirectory => Path.GetDirectoryName(LogFilePath)!;

    /// <summary>Redirects log output (used by unit tests).</summary>
    internal static void Configure(string logFilePath)
    {
        lock (Sync) _logPath = logFilePath;
    }

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? exception = null) => Write("WARN", message, exception);

    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    internal static void Write(string level, string message, Exception? exception, long maxBytes = DefaultMaxBytes)
    {
        try
        {
            var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
            var line = exception is null
                ? $"{timestamp} [{level}] {message}{Environment.NewLine}"
                : $"{timestamp} [{level}] {message}: {exception.GetType().Name}: {exception.Message}{Environment.NewLine}{exception.StackTrace}{Environment.NewLine}";

            lock (Sync)
            {
                var directory = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                if (File.Exists(_logPath) && new FileInfo(_logPath).Length >= maxBytes)
                {
                    var backup = _logPath + ".1";
                    File.Move(_logPath, backup, overwrite: true);
                }

                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Logging must never crash or interrupt mirroring.
        }
    }

    private static string DefaultLogPath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
        return Path.Combine(root, "Dual Display", "logs", "dualdisplay.log");
    }
}
