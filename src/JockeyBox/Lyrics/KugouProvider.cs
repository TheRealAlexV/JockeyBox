using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JockeyBox.Library;

namespace JockeyBox.Lyrics;

/// <summary>
/// Kugou Music (unofficial web API). Three GETs: signed song search, lyric
/// candidate lookup, then a base64 LRC download. Line-level only; tiling is the
/// load-time pass's job.
///
/// The signature is mandatory and covers every query parameter, including
/// <c>page</c>/<c>pagesize</c>. Kugou answers HTTP 200 with <c>total: 0</c> when
/// the URL and the signed string disagree, so the URL is always built from the
/// same dictionary that is signed.
///
/// Search:    GET https://complexsearch.kugou.com/v2/search/song?...
/// Candidate: GET https://krcs.kugou.com/search?ver=1&amp;man=yes&amp;client=mobi&amp;keyword=&amp;duration=&amp;hash=
/// Download:  GET https://lyrics.kugou.com/download?ver=1&amp;client=pc&amp;id=&amp;accesskey=&amp;fmt=lrc&amp;charset=utf8
///
/// <c>fmt=lrc</c> makes the server convert its obfuscated KRC to plain LRC;
/// <c>fmt=krc</c> would hand back a binary blob.
/// </summary>
public class KugouProvider : ILyricsProvider
{
    private const string SignatureKey = "NVPh5oo715z5DIWAeQlhMDsWXXQV4hwt";
    private const string SearchEndpoint = "https://complexsearch.kugou.com/v2/search/song";
    private const string CandidateEndpoint = "https://krcs.kugou.com/search";
    private const string DownloadEndpoint = "https://lyrics.kugou.com/download";

    /// <summary>An LRC timestamp at the head of a line: [mm:ss], [mm:ss.xx], [mm:ss:xxx].</summary>
    private static readonly Regex LrcTimestampRegex =
        new(@"\[\d{1,3}:\d{2}(?:[.:]\d{1,3})?\]", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly TimeSpan _betweenCalls;

    public KugouProvider(HttpClient http) : this(http, TimeSpan.FromSeconds(1))
    {
    }

    /// <summary>Test seam: the search-to-candidate gap is etiquette, not protocol.</summary>
    internal KugouProvider(HttpClient http, TimeSpan betweenCalls)
    {
        _http = http;
        _betweenCalls = betweenCalls;
    }

    public string Id => "kugou";

    public string Name => "酷狗音乐 / Kugou";

    /// <summary>One search hit and the ids the later calls need.</summary>
    internal readonly record struct SongHit(string Id, string Hash, string Title, string Artist, TimeSpan Duration);

    /// <summary>One lyric candidate from krcs.kugou.com.</summary>
    internal readonly record struct LyricCandidate(string Id, string AccessKey, double Score, bool Official);

    public async Task<LyricsDocument?> GetLyricsAsync(TrackEntry track, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(track.Title))
        {
            LyricsTrace.Note(Id, "no title");
            return null;
        }

        var logKey = ProviderLog.Key(Id, track.Artist, track.Title);

        try
        {
            var keyword = string.IsNullOrWhiteSpace(track.Artist)
                ? track.Title
                : $"{track.Artist} - {track.Title}";
            var epochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var hits = await SearchWithRetryAsync(keyword, epochMs, logKey, ct);
            if (hits is null) return null;

            var candidates = hits.Select(h => new LyricsCandidate(h.Title, h.Artist, h.Duration)).ToList();
            var index = LyricsMatch.SelectBest(candidates, track);
            if (index < 0)
            {
                LyricsTrace.Note(Id, $"no matching song ({hits.Count} hits)");
                return null;
            }

            var song = hits[index];

            // Etiquette: Kugou dislikes the candidate call in the same breath as
            // the search. Cancellation-aware so a track change does not wait it out.
            if (_betweenCalls > TimeSpan.Zero) await Task.Delay(_betweenCalls, ct);

            var candidateUrl = CandidateEndpoint
                + "?ver=1&man=yes&client=mobi"
                + $"&keyword={Uri.EscapeDataString($"{song.Artist} - {song.Title}")}"
                + $"&duration={(int)Math.Round(song.Duration.TotalSeconds)}"
                + $"&hash={Uri.EscapeDataString(song.Hash)}";

            var (candidateJson, _) = await GetAsync(candidateUrl, logKey, "candidate", ct);
            if (candidateJson is null) return null;

            var lyricCandidate = PickCandidate(candidateJson);
            if (lyricCandidate is not { } candidate)
            {
                LyricsTrace.Note(Id, "no lyric candidate");
                return null;
            }

            var downloadUrl = DownloadEndpoint
                + "?ver=1&client=pc"
                + $"&id={Uri.EscapeDataString(candidate.Id)}"
                + $"&accesskey={Uri.EscapeDataString(candidate.AccessKey)}"
                + "&fmt=lrc&charset=utf8";

            var (downloadJson, _) = await GetAsync(downloadUrl, logKey, "download", ct);
            if (downloadJson is null) return null;

            var lrc = DecodeLyric(downloadJson);
            if (lrc is null)
            {
                LyricsTrace.Note(Id, "payload was not LRC");
                return null;
            }

            var doc = LrcParser.Parse(lrc, Name, Id);
            if (doc is null)
            {
                LyricsTrace.Note(Id, "unusable LRC");
                return null;
            }

            return doc;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ProviderLog.WarnOnce(logKey, $"kugou: lookup failed for '{track.Artist} - {track.Title}': {ex.Message}");
            LyricsTrace.Note(Id, "error: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Song-search URL built from the exact dictionary that is signed, so the
    /// query string and the signature cannot drift.
    /// </summary>
    internal static string BuildSearchUrl(long epochMs, string keyword)
    {
        var parameters = SearchParameters(epochMs, keyword);
        var signature = Sign(parameters);
        var query = string.Join("&",
            parameters.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));
        return SearchEndpoint + "?" + query + "&signature=" + signature;
    }

    /// <summary>The signed parameter set, for both the URL and the signature.</summary>
    internal static SortedDictionary<string, string> SearchParameters(long epochMs, string keyword)
    {
        var stamp = epochMs.ToString(CultureInfo.InvariantCulture);
        return new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["bitrate"] = "0",
            ["clienttime"] = stamp,
            ["clientver"] = "2000",
            ["dfid"] = "-",
            ["inputtype"] = "0",
            ["iscorrection"] = "1",
            ["isfuzzy"] = "0",
            ["keyword"] = keyword,
            ["mid"] = stamp,
            ["page"] = "1",
            ["pagesize"] = "30",
            ["platform"] = "WebFilter",
            ["privilege_filter"] = "0",
            ["srcappid"] = "2919",
            ["tag"] = "em",
            ["userid"] = "-1",
            ["uuid"] = stamp,
        };
    }

    /// <summary>md5(KEY + sorted "k=v" concatenation + KEY), lowercase hex.</summary>
    internal static string Sign(IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var concat = string.Concat(parameters
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value));

        var bytes = Encoding.UTF8.GetBytes(SignatureKey + concat + SignatureKey);
        return Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    }

    internal static (int Total, List<SongHit> Hits) ParseSearch(string json)
    {
        var hits = new List<SongHit>();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return (0, hits);

        var total = Int(data, "total");
        if (!data.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array)
            return (total, hits);

        foreach (var song in lists.EnumerateArray())
        {
            var hash = Str(song, "FileHash");
            var id = Str(song, "ID");
            if (hash.Length == 0) continue;

            var title = Str(song, "SongName");
            if (title.Length == 0) title = Str(song, "FileName");

            hits.Add(new SongHit(
                id,
                hash,
                title,
                Str(song, "SingerName"),
                TimeSpan.FromSeconds(Int(song, "Duration"))));
        }

        return (total, hits);
    }

    /// <summary>Highest score wins; the official flag breaks a tie.</summary>
    internal static LyricCandidate? PickCandidate(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
            return null;

        LyricCandidate? best = null;
        foreach (var candidate in candidates.EnumerateArray())
        {
            var id = Str(candidate, "id");
            var accessKey = Str(candidate, "accesskey");
            if (id.Length == 0 || accessKey.Length == 0) continue;

            var current = new LyricCandidate(
                id,
                accessKey,
                Number(candidate, "score"),
                Str(candidate, "product_from") == "官方推荐歌词");

            if (best is not { } previous
                || current.Score > previous.Score
                || (current.Score == previous.Score && current.Official && !previous.Official))
            {
                best = current;
            }
        }

        return best;
    }

    /// <summary>Download response: base64 of plain UTF-8 LRC.</summary>
    internal static string? DecodeLyric(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.TryGetProperty("info", out var info)
            && info.ValueKind == JsonValueKind.String
            && info.GetString() is { Length: > 0 } status
            && status != "OK")
        {
            return null;
        }

        var base64 = Str(root, "content");
        if (string.IsNullOrWhiteSpace(base64)) return null;

        var text = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        return LooksLikeLrc(text) ? text : null;
    }

    /// <summary>
    /// True when the decoded bytes are real LRC text. A binary KRC body or a GBK
    /// payload decodes to replacement characters/control bytes and sometimes no
    /// timestamps at all; <see cref="LrcParser"/> would otherwise accept that
    /// mojibake as untimed plain text and cache it with no TTL.
    /// </summary>
    internal static bool LooksLikeLrc(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        foreach (var c in text)
        {
            if (c == '\uFFFD') return false;
            if (char.IsControl(c) && c != '\t' && c != '\r' && c != '\n') return false;
        }

        return LrcTimestampRegex.IsMatch(text);
    }

    /// <summary>
    /// One search. Only transport failures and 5xx/429 are retried: a 200 with
    /// <c>total: 0</c> is a deterministic signature mismatch, and retrying it just
    /// re-sends the same URL and signature to fail identically.
    /// </summary>
    private async Task<List<SongHit>?> SearchWithRetryAsync(
        string keyword, long epochMs, string logKey, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var (json, retryable) = await GetAsync(
                BuildSearchUrl(epochMs, keyword), logKey, "search", ct);
            if (json is null)
            {
                if (retryable && attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
                return null;
            }

            var (total, hits) = ParseSearch(json);
            if (total > 0 && hits.Count > 0) return hits;

            // total == 0: the deterministic miss. Retrying cannot change it.
            LyricsTrace.Note(Id, "empty search result");
            return null;
        }

        return null;
    }

    private async Task<(string? Json, bool Retryable)> GetAsync(
        string url, string logKey, string stage, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            ProviderLog.WarnOnce(logKey, $"kugou: transport failure on {stage}: {ex.Message}");
            LyricsTrace.Note(Id, $"transport failure ({stage})");
            return (null, true);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                ProviderLog.WarnOnce(logKey, "kugou: rate limited; will retry once");
                LyricsTrace.Note(Id, "429 rate limited");
                return (null, true);
            }

            if ((int)response.StatusCode >= 500)
            {
                ProviderLog.WarnOnce(logKey, $"kugou: HTTP {(int)response.StatusCode} on {stage}");
                LyricsTrace.Note(Id, $"HTTP {(int)response.StatusCode} ({stage})");
                return (null, true);
            }

            if (!response.IsSuccessStatusCode)
            {
                ProviderLog.WarnOnce(logKey, $"kugou: HTTP {(int)response.StatusCode} on {stage}");
                LyricsTrace.Note(Id, $"HTTP {(int)response.StatusCode} ({stage})");
                return (null, false);
            }

            return (await response.Content.ReadAsStringAsync(ct), false);
        }
    }

    private static string Str(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
    }

    private static int Int(JsonElement element, string name) => (int)Number(element, name);

    private static double Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String => double.TryParse(value.GetString(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
            _ => 0,
        };
    }
}
