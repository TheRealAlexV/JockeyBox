using System;
using System.IO;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// What survives a failed alignment: the sidecar's own <c>detail</c> in the
/// result, and its <c>output.json</c> plus captured stderr copied under
/// <c>&lt;home&gt;/logs/align-failures/</c> before the temp directory is deleted.
/// </summary>
[Collection(nameof(JockeyBoxHomeCollection))]
public sealed class MmsAlignmentFailureTests
{
    [Fact]
    public void ParseOutput_KeepsTheSidecarDetail()
    {
        var result = MmsAlignmentService.ParseOutput(
            "{\"status\":\"error\",\"reason\":\"no_model\",\"detail\":\"model download failed: HTTP 404\"}");

        Assert.False(result.Ok);
        Assert.Equal("no_model", result.Reason);
        Assert.Equal("model download failed: HTTP 404", result.Detail);
    }

    [Fact]
    public void ArchiveFailure_WritesOutputAndStderrUnderTheHomeLogs()
    {
        var home = Path.Combine(Path.GetTempPath(), "jb-align-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(home);
        using var lease = HomeLease.Enter(home, nameof(MmsAlignmentFailureTests));
        try
        {
            var tempDir = Path.Combine(home, "temp");
            Directory.CreateDirectory(tempDir);
            var output = Path.Combine(tempDir, "output.json");
            File.WriteAllText(output, "{\"status\":\"error\",\"reason\":\"no_model\"}");

            MmsAlignmentService.ArchiveFailure(
                "Sean Jacobs - Young", output, "no_model", "model missing",
                "Traceback: boom", new[] { "10% loading", "20% aligning" });

            var dir = Path.Combine(home, "logs", "align-failures");
            var json = Assert.Single(Directory.GetFiles(dir, "*.json"));
            var txt = Assert.Single(Directory.GetFiles(dir, "*.txt"));

            Assert.Contains("Sean Jacobs - Young", Path.GetFileName(json));
            Assert.Equal(File.ReadAllText(output), File.ReadAllText(json));

            var log = File.ReadAllText(txt);
            Assert.Contains("reason: no_model", log);
            Assert.Contains("detail: model missing", log);
            Assert.Contains("Traceback: boom", log);
            Assert.Contains("20% aligning", log);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch { /* temp folder */ }
        }
    }
}
