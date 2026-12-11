using DualDisplay.Core.Diagnostics;
using Xunit;

namespace DualDisplay.Core.Tests;

public class DiagnosticsTests
{
    [Fact]
    public void DiagnosticLog_WritesEntriesAndRotatesAtSizeLimit()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dualdisplay-logs-{Guid.NewGuid():N}");
        var logPath = Path.Combine(dir, "dualdisplay.log");
        var previousPath = DiagnosticLog.LogFilePath;
        try
        {
            DiagnosticLog.Configure(logPath);

            DiagnosticLog.Write("INFO", new string('A', 120), exception: null, maxBytes: 200);
            Assert.True(File.Exists(logPath));
            Assert.False(File.Exists(logPath + ".1"));

            // Next entry pushes the active log past 200 bytes on the following write, triggering rotation.
            DiagnosticLog.Write("WARN", new string('B', 120), new InvalidOperationException("boom"), maxBytes: 200);
            DiagnosticLog.Write("ERROR", "fresh active entry", exception: null, maxBytes: 200);

            Assert.True(File.Exists(logPath + ".1"));
            var rotated = File.ReadAllText(logPath + ".1");
            var active = File.ReadAllText(logPath);
            Assert.Contains("InvalidOperationException: boom", rotated);
            Assert.Contains("[ERROR] fresh active entry", active);
        }
        finally
        {
            DiagnosticLog.Configure(previousPath);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
