using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using JockeyBox.Library;
using JockeyBox.Tools;

namespace JockeyBox.Lyrics;

/// <summary>
/// Shazam (unofficial). Shazam's own search service is gone; the working lookup
/// is <b>Apple Music's catalog</b> searched with a token that shazam.com hands
/// out, and a Shazam song id is that catalog id.
///
/// Step 1 - token (gated):    GET https://www.shazam.com/services/musickit/validate
///   The JWT arrives in the <c>x-shz-validation</c> response header, not the
///   body. The site sits behind an F5 Shape gate that escalates from a normal
///   page to a Client Challenge to a Varnish 405, so this is the one request
///   worth caching: the token lives 31 days and a cold fetch is budgeted at
///   roughly one per month. It is cached beside the lyrics cache with its
///   <c>exp</c> claim.
///
/// Step 2 - search (ungated): GET https://api.music.apple.com/v1/catalog/us/search
///   <c>Authorization: Bearer</c> plus <c>Origin: https://www.shazam.com</c>.
///   The Origin header is mandatory: without it Apple answers 401 with an empty
///   body, which is indistinguishable from "no results". <c>hasLyrics</c> is a
///   free pre-filter that saves the gated page fetch.
///
/// Step 3 - page (gated):     GET https://www.shazam.com/song/{id}/{slug}
///   Any non-empty slug routes; an empty one answers 204. Lyrics are in the
///   server-rendered HTML, either in the Next.js flight payload (timestamps) or
///   in JSON-LD (plain text, no timestamps).
///
/// Step 4 - canonical check: the edge sometimes serves a different song's page
///   under the requested URL, so <c>link[rel=canonical]</c> (or <c>og:url</c>)
///   must name the id that was requested; otherwise the response is a miss.
///
/// <para><b>Unproven end to end.</b> The probe that established these shapes
/// burned this host's gate budget, and the live path currently answers 405 from
/// here. The request shapes and parsers are tested offline against captured
/// bodies, but the full live lookup has not been exercised from this build. Do
/// not read a 405 as "Shazam has no lyrics": it is the gate, not the catalog.</para>
///
/// Line-level only: <c>Words</c> stays null, the load-time pass tiles lines.
/// </summary>
public partial class ShazamProvider : ILyricsProvider
{
    private const string ValidateEndpoint = "https://www.shazam.com/services/musickit/validate";
    private const string AppleSearchEndpoint = "https://api.music.apple.com/v1/catalog/us/search";
    private const string SongPageBase = "https://www.shazam.com/song/";
    private const string ShazamOrigin = "https://www.shazam.com";
    private const string TokenHeader = "x-shz-validation";
    private const string TokenFileName = "shazam-token.json";

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
        + "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    /// <summary>Challenge pages are small; real song pages are not.</summary>
    private const int ChallengePageMaxBytes = 6000;

    private readonly HttpClient _http;
    private readonly string _tokenCachePath;

    public ShazamProvider(HttpClient http)
        : this(http, Path.Combine(AppPaths.Home, "lyrics"))
    {
    }

    /// <summary>
    /// The token lives beside the lyric cache. Passing the directory in (rather
    /// than hardcoding %APPDATA%) keeps the token and the documents under the same
    /// test/embedding seam, so a redirected cache cannot leave the token behind.
    /// </summary>
    public ShazamProvider(HttpClient http, string cacheDir)
    {
        _http = http;
        _tokenCachePath = Path.Combine(cacheDir, TokenFileName);
    }

    public string Id => "shazam";

    public string Name => "Shazam (unofficial)";

    /// <summary>One catalog hit, reduced to what selection and the page fetch need.</summary>
    internal readonly record struct AppleHit(
        string Id, string Title, string Artist, TimeSpan Duration, bool HasLyrics);

    /// <summary>Lines from a song page, with whether any of them carried a real timestamp.</summary>
    internal readonly record struct PageLyrics(bool Synced, List<LyricLine> Lines);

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
            var token = await GetTokenAsync(logKey, ct);
            if (token is null) return null;

            var query = string.Join(' ',
                new[] { track.Artist, track.Title }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var searchJson = await GetJsonAsync(
                AppleSearchEndpoint
                    + $"?term={Uri.EscapeDataString(query)}&types=songs&limit=5",
                request =>
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    // Mandatory: validated against the token's root_https_origin claim.
                    request.Headers.TryAddWithoutValidation("Origin", ShazamOrigin);
                },
                logKey, ct);
            if (searchJson is null) return null;

            // A hit without lyrics would only burn the gated page fetch.
            var allHits = ParseHits(searchJson);
            var requireArtist = allHits.Count > 1;
            var hits = allHits.Where(h => h.HasLyrics).ToList();
            if (hits.Count == 0)
            {
                LyricsTrace.Note(Id, "no hit with lyrics");
                return null;
            }

            var candidates = hits
                .Select(h => new LyricsCandidate(h.Title, h.Artist, h.Duration))
                .ToList();
            var index = LyricsMatch.SelectBest(candidates, track, requireArtist);
            if (index < 0)
            {
                LyricsTrace.Note(Id, $"no matching song ({hits.Count} hits)");
                return null;
            }

            var hit = hits[index];
            var page = await FetchPageAsync(hit.Id, hit.Title, logKey, ct);
            if (page is null) return null;

            var canonicalId = CanonicalSongId(page);
            if (!string.Equals(canonicalId, hit.Id, StringComparison.Ordinal))
            {
                ProviderLog.WarnOnce(logKey,
                    $"shazam: canonical id '{canonicalId ?? "missing"}' disagrees with requested "
                    + $"id '{hit.Id}'; discarding the page");
                LyricsTrace.Note(Id, $"canonical mismatch ({canonicalId ?? "none"} != {hit.Id})");
                return null;
            }

            var lyrics = ExtractLyrics(page);
            if (lyrics is null)
            {
                ProviderLog.WarnOnce(logKey, "shazam: page had neither flight lyrics nor JSON-LD text");
                LyricsTrace.Note(Id, "no lyrics on page");
                return null;
            }

            return new LyricsDocument
            {
                Synced = lyrics.Value.Synced,
                Lines = lyrics.Value.Lines,
                Source = Name,
                SourceId = Id,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ProviderLog.WarnOnce(logKey, $"shazam: {ex.GetType().Name}: {ex.Message}");
            LyricsTrace.Note(Id, "request failed");
            return null;
        }
    }

    // ---------------------------------------------------------------- token

    private readonly record struct CachedToken(string Value, DateTimeOffset ExpiresAtUtc);

    /// <summary>
    /// The cached token when it is still valid; otherwise one gated fetch. The
    /// cache is only written when the fetch really produced a token with an
    /// <c>exp</c> claim, so a block leaves an older good cache alone.
    /// </summary>
    private async Task<string?> GetTokenAsync(string logKey, CancellationToken ct)
    {
        var cached = ReadCachedToken();
        if (cached is { } c && c.ExpiresAtUtc > DateTimeOffset.UtcNow)
            return c.Value;

        using var request = new HttpRequestMessage(HttpMethod.Get, ValidateEndpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);

        using var response = await _http.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            // 405/403 here is the bot gate; retrying only spends the monthly budget.
            ProviderLog.WarnOnce(logKey,
                $"shazam: token endpoint returned HTTP {(int)response.StatusCode}; not retrying");
            LyricsTrace.Note(Id, $"token blocked (HTTP {(int)response.StatusCode})");
            return null;
        }

        if (!response.Headers.TryGetValues(TokenHeader, out var values))
        {
            ProviderLog.WarnOnce(logKey, $"shazam: token response had no {TokenHeader} header");
            LyricsTrace.Note(Id, "token blocked (no x-shz-validation)");
            return null;
        }

        var token = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
        {
            LyricsTrace.Note(Id, "token blocked (empty x-shz-validation)");
            return null;
        }

        var expiresAt = ReadJwtExpiry(token);
        if (expiresAt is null)
        {
            // No exp claim: usable now, but not cacheable without a lie about its life.
            ProviderLog.WarnOnce(logKey, "shazam: token without an exp claim; not cached");
            return token;
        }

        SaveCachedToken(token, expiresAt.Value);
        return token;
    }

    private CachedToken? ReadCachedToken()
    {
        try
        {
            if (!File.Exists(_tokenCachePath)) return null;

            using var document = JsonDocument.Parse(File.ReadAllText(_tokenCachePath));
            var root = document.RootElement;
            if (!root.TryGetProperty("token", out var tokenElement)
                || !root.TryGetProperty("exp", out var expElement)) return null;

            var token = tokenElement.GetString();
            if (string.IsNullOrWhiteSpace(token)) return null;

            return new CachedToken(token, DateTimeOffset.FromUnixTimeSeconds(expElement.GetInt64()));
        }
        catch (Exception)
        {
            // A damaged cache costs one gated fetch, never a failed lookup.
            return null;
        }
    }

    private void SaveCachedToken(string token, DateTimeOffset expiresAtUtc)
    {
        try
        {
            var directory = Path.GetDirectoryName(_tokenCachePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // Write beside the target and rename: a crash mid-write then leaves a
            // stray .tmp, never a truncated token file that every launch would
            // treat as absent and revalidate (one gated fetch per launch).
            var tmp = _tokenCachePath + ".tmp";
            File.WriteAllText(tmp,
                JsonSerializer.Serialize(new
                {
                    token,
                    exp = expiresAtUtc.ToUnixTimeSeconds(),
                }));
            File.Move(tmp, _tokenCachePath, overwrite: true);
        }
        catch (Exception)
        {
            // Losing the cache costs budget, not correctness.
        }
    }

    private void TryDeleteTokenCache()
    {
        try
        {
            if (File.Exists(_tokenCachePath)) File.Delete(_tokenCachePath);
        }
        catch (Exception)
        {
            // A failed delete just means the next lookup may hit the 401 again.
        }
    }

    /// <summary>The JWT <c>exp</c> claim, or null when the token cannot be read.</summary>
    internal static DateTimeOffset? ReadJwtExpiry(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;

        try
        {
            var payload = Base64UrlDecode(parts[1]);
            using var document = JsonDocument.Parse(payload);
            if (!document.RootElement.TryGetProperty("exp", out var exp)) return null;
            return exp.ValueKind switch
            {
                JsonValueKind.Number => DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()),
                JsonValueKind.String when long.TryParse(
                    exp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                    => DateTimeOffset.FromUnixTimeSeconds(seconds),
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }

        return Convert.FromBase64String(padded);
    }

    // --------------------------------------------------------------- search

    /// <summary>Catalog hits in server order; empty when the shape is not the documented one.</summary>
    internal static List<AppleHit> ParseHits(string json)
    {
        var hits = new List<AppleHit>();
        using var document = JsonDocument.Parse(json);

        if (!document.RootElement.TryGetProperty("results", out var results)
            || !results.TryGetProperty("songs", out var songs)
            || !songs.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array) return hits;

        foreach (var song in data.EnumerateArray())
        {
            var id = Str(song, "id");
            if (id.Length == 0) continue;
            if (!song.TryGetProperty("attributes", out var attributes)) continue;

            var duration = attributes.TryGetProperty("durationInMillis", out var millis)
                && millis.TryGetDouble(out var ms)
                ? TimeSpan.FromMilliseconds(ms)
                : TimeSpan.Zero;

            var hasLyrics = attributes.TryGetProperty("hasLyrics", out var has)
                && has.ValueKind == JsonValueKind.True;

            hits.Add(new AppleHit(
                id, Str(attributes, "name"), Str(attributes, "artistName"), duration, hasLyrics));
        }

        return hits;
    }

    // ----------------------------------------------------------------- page

    /// <summary>
    /// The song page HTML, or null for every documented block shape. The gate is
    /// never retried: each attempt spends the same monthly budget as a real lookup.
    /// </summary>
    private async Task<string?> FetchPageAsync(
        string id, string title, string logKey, CancellationToken ct)
    {
        var url = SongPageBase + Uri.EscapeDataString(id) + "/" + Uri.EscapeDataString(Slugify(title));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");

        using var response = await _http.SendAsync(request, ct);

        if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden)
        {
            ProviderLog.WarnOnce(logKey, $"shazam: song page blocked (HTTP {(int)response.StatusCode})");
            LyricsTrace.Note(Id, $"blocked (HTTP {(int)response.StatusCode})");
            return null;
        }

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            ProviderLog.WarnOnce(logKey, "shazam: song page answered 204 (empty slug or no route)");
            LyricsTrace.Note(Id, "blocked (204 empty)");
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            ProviderLog.WarnOnce(logKey, $"shazam: song page HTTP {(int)response.StatusCode}");
            LyricsTrace.Note(Id, $"HTTP {(int)response.StatusCode}");
            return null;
        }

        var html = await response.Content.ReadAsStringAsync(ct);
        if (LooksLikeChallenge(html))
        {
            ProviderLog.WarnOnce(logKey, "shazam: song page answered the F5 client challenge");
            LyricsTrace.Note(Id, "blocked (client challenge)");
            return null;
        }

        return html;
    }

    internal static bool LooksLikeChallenge(string html)
    {
        if (html.Length > ChallengePageMaxBytes) return false;

        if (html.Contains("/_fs-ch-1T1wmsGaOgGaSxcX/", StringComparison.Ordinal)) return true;

        var title = HtmlTitleRegex().Match(html);
        return title.Success
            && title.Groups[1].Value.Trim().Equals("Client Challenge", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The numeric id the page claims to be, taken from <c>link[rel=canonical]</c>
    /// or <c>og:url</c>. Null when the page carries neither, which is a miss: an
    /// unverified page may be another song.
    /// </summary>
    internal static string? CanonicalSongId(string html)
    {
        foreach (Match match in CanonicalLinkRegex().Matches(html))
        {
            var href = HrefAttributeRegex().Match(match.Value);
            if (!href.Success) continue;
            var id = SongIdInUrl(href.Groups[1].Value);
            if (id is not null) return id;
        }

        foreach (Match match in OgUrlMetaRegex().Matches(html))
        {
            var content = ContentAttributeRegex().Match(match.Value);
            if (!content.Success) continue;
            var id = SongIdInUrl(content.Groups[1].Value);
            if (id is not null) return id;
        }

        return null;
    }

    private static string? SongIdInUrl(string url)
    {
        var match = SongIdInUrlRegex().Match(url);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// Flight payload first (it has timestamps), JSON-LD second (plain text). A
    /// flight payload whose timestamps are all empty is not synced, so the
    /// plain-text copy wins; null only when neither source yields a line.
    /// </summary>
    internal static PageLyrics? ExtractLyrics(string html)
    {
        var (anyTimed, flightLines) = ReadFlightLyrics(html);
        if (anyTimed && flightLines.Count > 0) return new PageLyrics(true, flightLines);

        var plain = ReadJsonLdLyrics(html);
        if (plain is not null)
        {
            var lines = plain
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .Select(line => new LyricLine(TimeSpan.Zero, line))
                .ToList();

            if (lines.Count > 0) return new PageLyrics(false, lines);
        }

        if (flightLines.Count > 0) return new PageLyrics(false, flightLines);
        return null;
    }

    /// <summary>
    /// Lines from the RSC flight payload. Chunks are unescaped individually, then
    /// concatenated before the <c>lyricLines</c> array is located, because a chunk
    /// boundary can fall inside the object.
    /// </summary>
    private static (bool AnyTimed, List<LyricLine> Lines) ReadFlightLyrics(string html)
    {
        var lines = new List<LyricLine>();
        var builder = new System.Text.StringBuilder();

        foreach (Match match in FlightChunkRegex().Matches(html))
        {
            try
            {
                builder.Append(JsonSerializer.Deserialize<string>(match.Groups[1].Value));
            }
            catch (JsonException)
            {
                // A malformed chunk is not fatal; the rest of the payload still parses.
            }
        }

        var payload = builder.ToString();
        var marker = payload.IndexOf("\"lyricLines\":[", StringComparison.Ordinal);
        if (marker < 0) return (false, lines);

        var inner = SliceBalancedArray(payload, marker + "\"lyricLines\":".Length);
        if (inner is null) return (false, lines);

        try
        {
            using var array = JsonDocument.Parse("[" + inner + "]");
            var anyTimed = false;

            foreach (var line in array.RootElement.EnumerateArray())
            {
                if (line.ValueKind != JsonValueKind.Object) continue;

                var content = Str(line, "content");
                if (string.IsNullOrWhiteSpace(content)) continue;

                var time = ParseSeconds(StrOrNumber(line, "startTimeInSeconds"));
                if (time > TimeSpan.Zero) anyTimed = true;

                lines.Add(new LyricLine(time, content));
            }

            return (anyTimed, lines);
        }
        catch (JsonException)
        {
            return (false, lines);
        }
    }

    /// <summary>
    /// The text inside the array that starts at <paramref name="bracketIndex"/>,
    /// found by depth-matching so nested objects and escaped quotes are safe.
    /// </summary>
    private static string? SliceBalancedArray(string text, int bracketIndex)
    {
        if (bracketIndex >= text.Length || text[bracketIndex] != '[') return null;

        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var i = bracketIndex; i < text.Length; i++)
        {
            var c = text[i];

            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            if (c == '"') inString = true;
            else if (c == '[') depth++;
            else if (c == ']' && --depth == 0) return text[(bracketIndex + 1)..i];
        }

        return null;
    }

    /// <summary>The plain lyric text from the page's JSON-LD, if it carries one.</summary>
    private static string? ReadJsonLdLyrics(string html)
    {
        foreach (Match match in JsonLdScriptRegex().Matches(html))
        {
            try
            {
                using var document = JsonDocument.Parse(match.Groups[1].Value);
                var text = FindJsonLdText(document.RootElement);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (JsonException)
            {
                // Not every ld+json block is valid or relevant.
            }
        }

        return null;
    }

    private static string? FindJsonLdText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("lyrics", out var lyrics)
                    && lyrics.ValueKind == JsonValueKind.Object
                    && lyrics.TryGetProperty("text", out var text)
                    && text.ValueKind == JsonValueKind.String)
                {
                    return text.GetString();
                }

                foreach (var property in element.EnumerateObject())
                {
                    var nested = FindJsonLdText(property.Value);
                    if (nested is not null) return nested;
                }

                return null;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var nested = FindJsonLdText(item);
                    if (nested is not null) return nested;
                }

                return null;

            default:
                return null;
        }
    }

    // --------------------------------------------------------------- helpers

    private static TimeSpan ParseSeconds(string value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
           && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.Zero;

    /// <summary>Always non-empty: an empty slug answers 204 instead of the page.</summary>
    internal static string Slugify(string title)
    {
        var slug = NonSlugCharRegex().Replace(title.ToLowerInvariant(), "-").Trim('-');
        return slug.Length == 0 ? "song" : slug;
    }

    private async Task<string?> GetJsonAsync(
        string url,
        Action<HttpRequestMessage> configure,
        string logKey,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
        request.Headers.Accept.ParseAdd("application/json");
        configure(request);

        using var response = await _http.SendAsync(request, ct);

        // A 401 means the cached bearer token was revoked or rotated before its
        // exp claim. Drop the cache so the next lookup revalidates instead of
        // failing every search for the token's remaining (up to 31-day) life.
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            TryDeleteTokenCache();
            ProviderLog.WarnOnce(logKey, "shazam: search rejected the cached token (HTTP 401); clearing it");
            LyricsTrace.Note(Id, "search HTTP 401 (token cleared)");
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            ProviderLog.WarnOnce(logKey,
                $"shazam: Apple catalog search returned HTTP {(int)response.StatusCode}");
            LyricsTrace.Note(Id, $"search HTTP {(int)response.StatusCode}");
            return null;
        }

        return await response.Content.ReadAsStringAsync(ct);
    }

    private static string Str(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>
    /// A string or a JSON number as its raw text. Apple's flight payload has
    /// emitted <c>startTimeInSeconds</c> both ways; reading only strings silently
    /// zeroed every timestamp and downgraded a synced page to an unsynced fallback.
    /// </summary>
    private static string StrOrNumber(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
    }

    [GeneratedRegex(@"self\.__next_f\.push\(\[1,(""(?:[^""\\]|\\.)*"")\]\)")]
    private static partial Regex FlightChunkRegex();

    [GeneratedRegex(@"<script[^>]*\btype\s*=\s*[""']application/ld\+json[""'][^>]*>(.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JsonLdScriptRegex();

    [GeneratedRegex(@"<link[^>]*\brel\s*=\s*[""']canonical[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CanonicalLinkRegex();

    [GeneratedRegex(@"<meta[^>]*\bproperty\s*=\s*[""']og:url[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OgUrlMetaRegex();

    [GeneratedRegex(@"\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex HrefAttributeRegex();

    [GeneratedRegex(@"\bcontent\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ContentAttributeRegex();

    [GeneratedRegex(@"/song/(\d+)")]
    private static partial Regex SongIdInUrlRegex();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlTitleRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonSlugCharRegex();
}
