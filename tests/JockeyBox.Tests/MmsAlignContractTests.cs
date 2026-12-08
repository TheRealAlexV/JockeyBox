using System;
using System.IO;
using System.Linq;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The contract between <c>mms_align.py</c> and <see cref="MmsAlignmentService"/>:
/// the exact JSON it writes, the typed failure reasons, and the progress lines it
/// prints. The fixtures below are captured sidecar output, embedded so the test
/// needs no Python and no model.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class MmsAlignContractTests
{
    private const string GoodOutput = """
        {
          "status": "ok",
          "model": "mms_fa",
          "mean_score": 0.83,
          "lines": [
            {
              "text": "I figure it's out",
              "words": [
                { "start_ms": 12150, "end_ms": 12300, "text": "I", "score": 0.91 },
                { "start_ms": 12310, "end_ms": 12520, "text": "figure", "score": 0.75 }
              ]
            },
            { "text": "of your hands", "words": [] }
          ]
        }
        """;

    [Fact]
    public void ParsesGoodOutput()
    {
        var result = MmsAlignmentService.ParseOutput(GoodOutput);

        Assert.True(result.Ok);
        Assert.Null(result.Reason);
        Assert.Equal(0.83, result.MeanScore, 3);
        Assert.NotNull(result.Lines);
        Assert.Equal(2, result.Lines!.Count);

        var words = result.Lines[0].Words!;
        Assert.Equal(2, words.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(12_150), words[0].Start);
        Assert.Equal(TimeSpan.FromMilliseconds(12_300), words[0].End);
        Assert.Equal("I", words[0].Text);
        Assert.False(words[0].IsSynthetic);
        Assert.Equal(TimeSpan.FromMilliseconds(12_150), result.Lines[0].Time);

        // An aligned line that heard no words carries no timings, never an empty list.
        Assert.Null(result.Lines[1].Words);
    }

    [Theory]
    [InlineData("no_model")]
    [InlineData("no_audio")]
    [InlineData("empty_input")]
    [InlineData("align_failed")]
    public void ParsesTypedErrorReasons(string reason)
    {
        var json = $$"""
            { "status": "error", "reason": "{{reason}}", "detail": "captured failure" }
            """;

        var result = MmsAlignmentService.ParseOutput(json);

        Assert.False(result.Ok);
        Assert.Equal(reason, result.Reason);
        Assert.Null(result.Lines);
        Assert.Equal(0, result.MeanScore);
    }

    [Fact]
    public void UnknownReasonFallsBackToAlignFailed()
    {
        var result = MmsAlignmentService.ParseOutput(
            """{ "status": "error", "reason": "kaboom" }""");

        Assert.False(result.Ok);
        Assert.Equal("align_failed", result.Reason);
    }

    [Fact]
    public void MalformedOutputIsBadOutput()
    {
        var result = MmsAlignmentService.ParseOutput("not json at all");

        Assert.False(result.Ok);
        Assert.Equal("bad_output", result.Reason);
    }

    [Fact]
    public void ParsesProgressLineSequence()
    {
        // Captured stdout: only progress lines, then the run ends.
        var captured = new[]
        {
            "progress 0 input",
            "progress 5 model",
            "progress 42 align",
            "progress 82 place",
            "progress 100 done",
        };

        var seen = captured
            .Select(line => MmsAlignmentService.TryParseProgress(line, out var percent, out var stage)
                ? (ok: true, percent, stage)
                : (ok: false, percent, stage))
            .ToList();

        Assert.All(seen, s => Assert.True(s.ok));
        Assert.Equal(new[] { 0, 5, 42, 82, 100 }, seen.Select(s => s.percent));
        Assert.Equal(new[] { "input", "model", "align", "place", "done" }, seen.Select(s => s.stage));
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("")]
    [InlineData("progress")]
    [InlineData("progress 101 align")]
    [InlineData("progress nope align")]
    [InlineData("progress 50 ")]
    public void RejectsNonProgressLines(string line)
    {
        Assert.False(MmsAlignmentService.TryParseProgress(line, out _, out _));
    }

    [Fact]
    public void SidecarExistsAndKeepsTheContractMarkers()
    {
        var script = FindSidecar();

        Assert.True(File.Exists(script), $"sidecar missing at {script}");
        var text = File.ReadAllText(script);
        Assert.Contains("forced_align", text);
        Assert.Contains("utf-8-sig", text);
    }

    private static string FindSidecar()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName, "src", "JockeyBox", "AnalysisScripts", "analysis", "mms_align.py");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return "<not found>";
    }
}
