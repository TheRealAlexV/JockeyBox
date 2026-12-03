using System.Net.Http;
using System.Text.Json;
using JockeyBox.Library;

namespace JockeyBox.Lyrics;

/// <summary>
/// NetEase Cloud Music (unofficial web API, no key). Two GETs: search by
/// artist+title, then the lyric for the chosen song id. Line-level LRC only -
/// word tiling belongs to the load-time pass.
///
/// Search:  GET https://music.163.com/api/search/get?s=&lt;artist title&gt;&amp;type=1&amp;limit=30
/// Lyric:   GET https://music.163.com/api/song/lyric?id=&lt;id&gt;&amp;lv=-1&amp;kv=-1&amp;tv=-1
///
/// The lyric endpoint answers <c>code: 200</c> with an HTML 404 body when the
/// song has none; that shape is detected before parsing and logged as a plain
/// miss. Instrumentals are NOT marked by <c>qfy</c> on this endpoint: live probes
/// returned <c>qfy: false</c> for two known piano instrumentals while setting
/// <c>pureMusic: true</c> and a "纯音乐" placeholder lyric. An empty lyric, a
/// <c>pureMusic</c> flag, <c>nolyric</c>, <c>uncollected</c> or a non-200 code is
/// a miss, not an empty document.
/// </summary>
public class NetEaseProvider : ILyricsProvider
{
    private const string SearchEndpoint = "https://music.163.com/api/search/get";
    private const string LyricEndpoint = "https://music.163.com/api/song/lyric";

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
        + "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private readonly HttpClient _http;

    public NetEaseProvider(HttpClient http) => _http = http;

    public string Id => "netease";

    public string Name => "网易云音乐 / NetEase Cloud Music";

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
            var query = string.Join(' ',
                new[] { track.Artist, track.Title }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var searchUrl = SearchEndpoint + $"?s={Uri.EscapeDataString(query)}&type=1&limit=30";

            var searchJson = await GetAsync(searchUrl, logKey, ct);
            if (searchJson is null) return null;

            var (hits, ids) = ParseSearch(searchJson);
            var index = LyricsMatch.SelectBest(hits, track);
            if (index < 0)
            {
                LyricsTrace.Note(Id, $"no matching song ({hits.Count} hits)");
                return null;
            }

            var lyricUrl = LyricEndpoint + $"?id={Uri.EscapeDataString(ids[index])}&lv=-1&kv=-1&tv=-1";
            var lyricJson = await GetAsync(lyricUrl, logKey, ct);
            if (lyricJson is null) return null;

            if (!LooksLikeJson(lyricJson))
            {
                // Documented shape: HTTP 200 with an HTML "not found" page.
                LyricsTrace.Note(Id, "no lyric (non-JSON response)");
                return null;
            }

            var lrc = ReadLyric(lyricJson);
            if (lrc is null)
            {
                LyricsTrace.Note(Id, "no lyric for song");
                return null;
            }

            var doc = LrcParser.Parse(lrc, Name, Id);
            if (doc is null)
            {
                LyricsTrace.Note(Id, "unusable LRC");
                return null;
            }

            // No word spans here: the load-time pass tiles lines.
            return doc;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ProviderLog.WarnOnce(logKey, $"netease: lookup failed for '{track.Artist} - {track.Title}': {ex.Message}");
            LyricsTrace.Note(Id, "error: " + ex.Message);
            return null;
        }
    }

    /// <summary>Search hits plus the song ids they belong to (same order).</summary>
    internal static (List<LyricsCandidate> Hits, List<string> Ids) ParseSearch(string json)
    {
        var hits = new List<LyricsCandidate>();
        var ids = new List<string>();

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("result", out var result)) return (hits, ids);
        if (!result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array)
            return (hits, ids);

        foreach (var song in songs.EnumerateArray())
        {
            if (!song.TryGetProperty("id", out var idElement)) continue;
            var id = idElement.ValueKind == JsonValueKind.Number
                ? idElement.GetInt64().ToString()
                : idElement.GetString() ?? "";
            if (id.Length == 0) continue;

            var name = Str(song, "name");
            var duration = song.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number
                ? TimeSpan.FromMilliseconds(d.GetDouble())
                : TimeSpan.Zero;

            var artists = new List<string>();
            if (song.TryGetProperty("artists", out var artistArray) && artistArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var artist in artistArray.EnumerateArray())
                {
                    var artistName = Str(artist, "name");
                    if (artistName.Length > 0) artists.Add(artistName);
                }
            }

            hits.Add(new LyricsCandidate(name, string.Join("/", artists), duration));
            ids.Add(id);
        }

        return (hits, ids);
    }

    /// <summary>
    /// The LRC body from a lyric response, or null for every documented no-lyric
    /// shape: a non-JSON body, <c>code != 200</c>, <c>nolyric</c>,
    /// <c>uncollected</c>, <c>pureMusic</c>, or an empty <c>lrc.lyric</c>.
    /// </summary>
    internal static string? ReadLyric(string json)
    {
        if (!LooksLikeJson(json)) return null;

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.Number
            && code.GetInt32() != 200) return null;

        if (Flag(root, "nolyric") || Flag(root, "uncollected") || Flag(root, "pureMusic"))
            return null;

        if (!root.TryGetProperty("lrc", out var lrc)) return null;
        var text = Str(lrc, "lyric");
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    internal static bool LooksLikeJson(string body)
    {
        foreach (var c in body)
        {
            if (char.IsWhiteSpace(c)) continue;
            return c == '{' || c == '[';
        }
        return false;
    }

    private async Task<string?> GetAsync(string url, string logKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);

        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            ProviderLog.WarnOnce(logKey, $"netease: HTTP {(int)response.StatusCode} for '{url}'");
            LyricsTrace.Note(Id, $"HTTP {(int)response.StatusCode}");
            return null;
        }

        return await response.Content.ReadAsStringAsync(ct);
    }

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
