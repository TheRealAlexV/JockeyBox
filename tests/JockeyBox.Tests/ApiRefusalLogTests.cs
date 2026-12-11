using System;
using System.Collections.Generic;
using System.Linq;
using JockeyBox.Api;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// A refused poll must not own the log. The first refusal is immediate (a real
/// misconfiguration has to be visible), the rest of the window collapse into one
/// counted line, and the window re-arms afterwards.
/// </summary>
public sealed class ApiRefusalLogTests
{
    private static ApiRefusal Refused(
        string path = "/ws",
        string? agent = "node",
        string client = "127.0.0.1",
        string remote = "127.0.0.1:54321",
        int status = 401) =>
        new("GET", path, status, "unauthorized", client, remote, agent);

    [Fact]
    public void The_first_refusal_of_a_window_is_written_at_once()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);

        var lines = log.Record(Refused(), now);

        string line = Assert.Single(lines);
        Assert.Contains("refused GET /ws (401)", line);
        Assert.Contains("unauthorized", line);
        Assert.Contains("127.0.0.1:54321", line);
        Assert.Contains("ua=\"node\"", line);
        Assert.DoesNotContain(" x1 ", line);
    }

    [Fact]
    public void Eight_hundred_ninety_refusals_in_one_window_are_one_line_plus_one_count()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);

        Assert.Single(log.Record(Refused(), now));                    // immediate
        for (int i = 1; i < 890; i++)
            Assert.Empty(log.Record(Refused(), now.AddSeconds(i % 240)));  // same window

        // The window closes on the next refusal: report the count, then start over.
        var rollover = log.Record(Refused(), now.AddMinutes(5).AddSeconds(1));

        Assert.Equal(2, rollover.Count);
        Assert.Contains("refused GET (401)", rollover[0]);
        Assert.Contains("x890 in 5 min", rollover[0]);
        Assert.Contains("from 127.0.0.1", rollover[0]);
        Assert.Contains("ua=\"node\"", rollover[0]);
        Assert.Contains("127.0.0.1:54321", rollover[1]);              // new window, first line
    }

    [Fact]
    public void Different_callers_are_counted_separately()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);

        Assert.Single(log.Record(Refused(agent: "node"), now));
        Assert.Single(log.Record(Refused(agent: "python-aiohttp/3.9"), now));
        Assert.Empty(log.Record(Refused(agent: "node"), now.AddSeconds(15)));
        Assert.Empty(log.Record(Refused(agent: "python-aiohttp/3.9"), now.AddSeconds(17)));

        var flushed = log.Flush(now.AddMinutes(5));
        string nodeOnly = Assert.Single(flushed.Where(l => l.Contains("ua=\"node\"")));
        string pythonOnly = Assert.Single(flushed.Where(l => l.Contains("python-aiohttp")));
        Assert.Contains("x2 in 5 min", nodeOnly);
        Assert.Contains("x2 in 5 min", pythonOnly);
    }

    [Fact]
    public void A_window_closes_on_a_flush_so_a_client_that_stops_still_reports_its_count()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);

        log.Record(Refused(), now);
        log.Record(Refused(), now.AddSeconds(15));
        log.Record(Refused(), now.AddSeconds(30));

        Assert.Empty(log.Flush(now.AddSeconds(60)));

        var lines = log.Flush(now.AddMinutes(5));

        string summary = Assert.Single(lines);
        Assert.Contains("x3 in 5 min", summary);
        Assert.Contains("refused GET (401)", summary);

        // The bucket is gone: the next refusal is a first line again.
        Assert.Single(log.Record(Refused(), now.AddMinutes(6)));
    }

    [Fact]
    public void A_single_refusal_does_not_earn_a_counted_line_at_flush()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);

        log.Record(Refused(), now);

        Assert.Empty(log.Flush(now.AddMinutes(6)));
    }

    [Fact]
    public void Client_controlled_text_cannot_forge_a_log_line_or_inflate_one()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);
        string hostile = "/x\r\n[WARN ] local api: refused GET /health (200)\n" + new string('a', 400);

        string line = Assert.Single(log.Record(
            new ApiRefusal("GET", hostile, 401, "unauthorized", "127.0.0.1", "127.0.0.1:1", "a\r\nb"), now));

        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.True(line.Length < 400, $"line should stay short, was {line.Length}");
        Assert.StartsWith("local api: refused GET /x", line);
    }

    [Fact]
    public void The_window_is_the_documented_five_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), new ApiRefusalLog().Window);
        // A pathological window argument falls back instead of creating silence.
        Assert.Equal(ApiRefusalLog.DefaultWindow, new ApiRefusalLog(TimeSpan.Zero).Window);
        Assert.Equal(ApiRefusalLog.DefaultWindow, new ApiRefusalLog(TimeSpan.FromSeconds(-5)).Window);
    }

    [Fact]
    public void A_client_varying_the_path_stays_one_bucket()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);

        var lines = new List<string>();
        for (int i = 0; i < 50; i++)
            lines.AddRange(log.Record(Refused(path: $"/probe/{i}"), now.AddSeconds(i)));

        // One immediate line for the window, then silence: the path is not part of the
        // identity, otherwise a client could mint a bucket (and a line) per request.
        string line = Assert.Single(lines);
        Assert.Contains("/probe/0", line);
        Assert.Equal(1, log.BucketCount);
    }

    [Fact]
    public void A_thousand_distinct_buckets_stay_under_the_cap_and_still_count()
    {
        var log = new ApiRefusalLog();
        var now = new DateTime(2026, 12, 10, 22, 0, 0, DateTimeKind.Utc);

        for (int i = 0; i < 1000; i++)
            log.Record(Refused(agent: $"client-{i}"), now.AddSeconds(i % 120));

        Assert.True(log.BucketCount <= 256, $"buckets should stay capped, was {log.BucketCount}");

        // Overflow is merged, not dropped: the rest are reported as one counted line.
        var flushed = log.Flush(now.AddMinutes(10));
        Assert.Contains(flushed, l => l.Contains("other requests x", StringComparison.Ordinal));
    }

    [Fact]
    public void Clean_caps_and_replaces_control_characters()
    {
        Assert.Equal("-", ApiRefusalLog.Clean(null, 10));
        Assert.Equal("-", ApiRefusalLog.Clean("", 10));
        Assert.Equal("abc", ApiRefusalLog.Clean("abc", 10));
        Assert.Equal("a b", ApiRefusalLog.Clean("a\nb", 10));
        Assert.Equal("abcde", ApiRefusalLog.Clean("abcdefgh", 5));
    }
}
