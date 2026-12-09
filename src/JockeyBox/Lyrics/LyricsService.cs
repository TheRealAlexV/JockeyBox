using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JockeyBox.Library;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Lyrics;

/// <summary>
/// Orchestrates the provider chain and caches successful results on disk so a
/// track only ever hits the network once.
///
/// The chain and its order are exactly the list in
/// <see cref="BuildDefaultProviders"/>. It runs in tiers: the user's own .lrc
/// sidecar first (it is authoritative), then the word-capable services, then
/// the line-level fallbacks, and last the unofficial scraped sources, which
/// only fire when every licensed and community source has missed. The
/// membership of each tier lives in that list, not here, so it cannot drift.
///
/// Order within a tier is deliberate: each service is placed where its inputs
/// and timing quality put it (artist/title coverage for Spotify imports, Apple
/// syllable timings, a YouTube id from the download ledger), so reordering them
/// changes which source wins.
///
/// Results are cached per provider id, so the user can switch a track to a
/// different source without the old document winning the race.
/// </summary>
public class LyricsService
{
    /// <summary>
    /// A user-pinned query for one track (null keeps the file tag). Providers are
    /// keyed on artist+title, so a cover credited to another artist can only be
    /// resolved by searching the tags of the song the operator actually means.
    /// </summary>
    public sealed record LyricsQuery(string? Title, string? Artist);

    /// <summary>
    /// Result of one lookup. <see cref="Status"/> is null on a hit (the caller keeps
    /// its existing success wording) and describes what was searched on a miss.
    /// </summary>
    public sealed record LyricsLookup(LyricsDocument? Document, string? MissStatus);

    /// <summary>Provider id of the local .lrc sidecar (never cached - users edit it live).</summary>
    public const string SidecarSourceId = "lrc";

    private static List<ILyricsProvider> BuildDefaultProviders(
        HttpClient http, AppSettings settings, string cacheDir)
    {
        var providers = new List<ILyricsProvider>
        {
            new LrcSidecarProvider(),
            new LrcmuxProvider(http),
            new BetterLyricsProvider(http),
            new UnisonProvider(http),
            new SpotifyColorLyricsProvider(http, settings),
            new SpotifyLyricsApiProvider(http, settings),
            new LrclibProvider(http),
        };

        // The three scraped sources are opt-out, not opt-in: the operator asked for
        // them, so they stay on by default. This setting is the single escape hatch.
        if (settings.AllowUnofficialLyricSources)
        {
            providers.Add(new NetEaseProvider(http));
            providers.Add(new KugouProvider(http));
            providers.Add(new ShazamProvider(http, cacheDir));
        }

        return providers;
    }

    private readonly List<ILyricsProvider> _providers;
    private readonly AppSettings _settings;
    private readonly string _cacheDir;

    /// <summary>Scraped providers: cached entries from these never outrank a live licensed hit.</summary>
    private static readonly HashSet<string> UnofficialSourceIds =
        new(StringComparer.OrdinalIgnoreCase) { "netease", "kugou", "shazam" };

    private static readonly TimeSpan MissCacheTtl = TimeSpan.FromHours(2);

    private readonly Dictionary<string, DateTimeOffset> _recentMisses =
        new(StringComparer.Ordinal);

    private readonly object _missGate = new();

    public LyricsService(AppSettings settings)
        : this(settings, cacheDir: null, providers: null)
    {
    }

    /// <summary>
    /// Test/embedding seam: an explicit provider list and cache directory. Passing
    /// null for either keeps the production default (the compile-time chain in
    /// <see cref="BuildDefaultProviders"/>, cache under %APPDATA%).
    /// </summary>
    internal LyricsService(
        AppSettings settings,
        string? cacheDir = null,
        IReadOnlyList<ILyricsProvider>? providers = null)
    {
        _settings = settings;
        var http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
            // Cap responses so a hostile/misconfigured endpoint can't exhaust memory.
            MaxResponseContentBufferSize = 5 * 1024 * 1024,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("JockeyBox/1.0 (karaoke player)");

        _cacheDir = cacheDir ?? Path.Combine(AppPaths.Home, "lyrics");
        Directory.CreateDirectory(_cacheDir);

        _providers = providers?.ToList() ?? BuildDefaultProviders(http, settings, _cacheDir);

        SourceNames = _providers.Select(p => p.Name).ToArray();
        SourceIds = _providers.Select(p => p.Id).ToArray();
    }

    /// <summary>Provider display names, in the priority order the chain tries them.</summary>
    public IReadOnlyList<string> SourceNames { get; }

    /// <summary>Stable provider ids matching <see cref="SourceNames"/> one-for-one (same order).</summary>
    public IReadOnlyList<string> SourceIds { get; }

    /// <summary>
    /// Resolve lyrics for a track; <c>Document</c> is null if no provider had
    /// anything, and <c>MissStatus</c> then names the query and the providers tried.
    /// </summary>
    /// <param name="preferredSourceId">
    /// Optional provider id (see <see cref="SourceIds"/>) to try on its own first.
    /// That lookup deliberately bypasses the disk cache so a document from another
    /// provider can never be returned for an explicit choice; a fresh hit is cached
    /// under its own source id. If the preferred provider yields nothing the normal
    /// chain runs and the fallback is visible as
    /// <c>document.SourceId != preferredSourceId</c>.
    /// </param>
    /// <param name="query">
    /// User-pinned title/artist (see <see cref="LyricsQuery"/>). When set, every
    /// provider is asked with those strings instead of the file tags and the cache
    /// is keyed on them too: the whole point is that the file-tag cache entry is
    /// the wrong answer, so it must not win.
    /// </param>
    public async Task<LyricsLookup> GetLyricsAsync(
        TrackEntry track,
        CancellationToken ct,
        string? preferredSourceId = null,
        LyricsQuery? query = null)
    {
        using var trace = LyricsTrace.Begin();

        var effective = ApplyQuery(track, query);

        // An explicit source choice must be honoured before anything cached.
        var preferred = FindProvider(preferredSourceId);
        if (preferred != null)
        {
            var chosen = await SafeGetAsync(preferred, effective, ct);
            if (chosen != null)
            {
                if (FitsFile(chosen, effective.Duration, "preferred", out _))
                {
                    if (preferred.Id != SidecarSourceId) WriteCache(effective, chosen);
                    return new LyricsLookup(chosen, null);
                }
                // The pinned source returned another edit's timeline: let the chain
                // look for one that fits rather than showing this one.
            }
            // Preferred source had nothing: fall through to the normal chain.
        }

        var (doc, caveat) = await ResolveDefaultChainAsync(effective, ct);
        if (doc != null)
        {
            // OpenSing's rank pass, at the point the chain's winner is resolved:
            // the hit is still returned, but a non-Latin result is surfaced on the
            // status line instead of being chosen silently. Other rejections are
            // already covered by the chain's own fit check; GetCandidatesAsync is
            // where several live candidates compete for the order.
            var score = LyricsRank.Rank(CandidateFor(effective, doc), effective.Duration);
            if (score.Rejection == LyricsRejection.NonLatin && score.Reason is { } reason)
                caveat = caveat == null ? reason : $"{caveat}; {reason}";
            return new LyricsLookup(doc, caveat);
        }

        var miss = DescribeMiss(track, query, trace.Notes);
        // A refusal still carries the reason: the operator has to see which
        // candidate was rejected and by how much, not just "no lyrics".
        var note = caveat == null ? miss : $"{caveat}; {miss}";
        ProviderLog.WarnOnce(
            "miss|" + MissKey(track, query),
            $"lyrics miss: title=\"{effective.Title}\" artist=\"{effective.Artist}\" "
            + $"album=\"{track.Album}\" duration={(int)track.Duration.TotalSeconds}s "
            + $"source={preferredSourceId ?? "auto"} -> {DescribeNotes(trace.Notes)}");
        return new LyricsLookup(null, note);
    }

    /// <summary>
    /// The track with any pinned query applied. Duration is dropped: the file's
    /// length belongs to the cover, not to the song being searched, and every
    /// provider that filters on duration would reject the right answer for it.
    /// The audio paths go too, so the local .lrc sidecar cannot shadow the search.
    /// </summary>
    private static TrackEntry ApplyQuery(TrackEntry track, LyricsQuery? query)
    {
        if (query == null) return track;

        var title = string.IsNullOrWhiteSpace(query.Title) ? track.Title : query.Title!.Trim();
        var artist = string.IsNullOrWhiteSpace(query.Artist) ? track.Artist : query.Artist!.Trim();
        if (title == track.Title && artist == track.Artist) return track;

        return new TrackEntry
        {
            RelativeKey = track.RelativeKey,
            RelativePath = track.RelativePath,
            Title = title,
            Artist = artist,
            Album = "",
        };
    }

    /// <summary>Short name shown in the status line, e.g. "lrcmux", "Spotify", "LRCLIB".</summary>
    internal static string DisplayName(string providerId) => providerId switch
    {
        "lrc" => "local .lrc",
        "lrcmux" => "lrcmux",
        "betterlyrics" => "Better Lyrics",
        "unison" => "Unison",
        "spotify-color" => "Spotify",
        "spotify-api" => "Spotify API",
        "lrclib" => "LRCLIB",
        _ => providerId,
    };

    private static string DescribeNotes(IReadOnlyList<(string Provider, string Outcome)> notes)
    {
        if (notes.Count == 0) return "no provider answered";
        return string.Join(", ", notes.Select(n => $"{DisplayName(n.Provider)}: {n.Outcome}"));
    }

    /// <summary>"Providers that were actually asked", for the status line.</summary>
    private static string DescribeTried(IReadOnlyList<(string Provider, string Outcome)> notes)
    {
        var names = notes.Count > 0
            ? notes.Select(n => DisplayName(n.Provider)).ToArray()
            : new[] { "lrcmux", "Better Lyrics", "Unison", "Spotify", "LRCLIB" };
        return string.Join(", ", names);
    }

    private static string DescribeMiss(
        TrackEntry track, LyricsQuery? query, IReadOnlyList<(string Provider, string Outcome)> notes)
    {
        var title = string.IsNullOrWhiteSpace(query?.Title) ? track.Title : query!.Title!.Trim();
        var artist = string.IsNullOrWhiteSpace(query?.Artist) ? track.Artist : query!.Artist!.Trim();

        var who = string.IsNullOrWhiteSpace(artist) ? $"\"{title}\"" : $"\"{title}\" by {artist}";
        return $"No lyrics for {who} (also tried: {DescribeTried(notes)})";
    }

    private static string MissKey(TrackEntry track, LyricsQuery? query) =>
        $"{query?.Artist ?? track.Artist}|{query?.Title ?? track.Title}|{track.RelativeKey}";

    /// <summary>
    /// Ask every provider once and report what each said, without the cache and
    /// without the priority chain stopping at the first hit. This is the live
    /// network evidence for "which source has Sweater Weather": the candidate
    /// list hides the misses, and the miss log only exists when everything fails.
    /// </summary>
    internal async Task<IReadOnlyList<(string Provider, string Outcome)>> ProbeAsync(
        TrackEntry track, CancellationToken ct)
    {
        var results = new List<(string Provider, string Outcome)>();
        foreach (var provider in _providers)
        {
            ct.ThrowIfCancellationRequested();
            using var trace = LyricsTrace.Begin();
            var doc = await SafeGetAsync(provider, track, ct);

            string outcome;
            if (doc != null)
                outcome = $"found ({doc.Lines.Count} lines, {(doc.Synced ? "synced" : "unsynced")})";
            else if (trace.Notes.Count > 0)
                outcome = trace.Notes[0].Outcome;
            else
                outcome = "returned nothing";

            results.Add((provider.Name, outcome));
        }
        return results;
    }

    /// <summary>
    /// Every provider that has something for this track, in priority order
    /// (non-null only). Used by the lyrics panel's "pick another source" picker;
    /// results are live network calls, so call it on demand rather than on every
    /// track change.
    /// </summary>
    public async Task<IReadOnlyList<LyricsDocument>> GetCandidatesAsync(
        TrackEntry track,
        CancellationToken ct,
        LyricsQuery? query = null)
    {
        var effective = ApplyQuery(track, query);
        var results = new List<LyricsDocument>();
        foreach (var provider in _providers)
        {
            ct.ThrowIfCancellationRequested();
            var doc = await SafeGetAsync(provider, effective, ct);
            if (doc == null) continue;

            results.Add(doc);
            // Sidecar files are live/editable, so they are never cached.
            if (provider.Id != SidecarSourceId) WriteCache(effective, doc);
        }
        return OrderByRank(effective, results);
    }

    /// <summary>
    /// The rank pass over a multi-provider fetch: the same ordering OpenSing uses,
    /// applied only here where more than one candidate actually exists. It never
    /// reorders the provider tiers (each candidate is already fetched) and writes
    /// nothing; a rejected candidate keeps its place behind the accepted ones so
    /// its reason is still available to the caller's trace.
    /// </summary>
    private static IReadOnlyList<LyricsDocument> OrderByRank(
        TrackEntry track, List<LyricsDocument> docs)
    {
        if (docs.Count < 2) return docs;

        var scored = docs
            .Select((doc, index) => (
                Doc: doc,
                Index: index,
                Score: LyricsRank.Rank(CandidateFor(track, doc), track.Duration)))
            .ToList();

        foreach (var item in scored.Where(s => s.Score.Rejected))
            LyricsTrace.Note(item.Doc.SourceId, $"rank rejected: {item.Score.Reason}");

        return scored
            .OrderByDescending(s => s.Score, Comparer<LyricsRankScore>.Create(LyricsRank.Compare))
            .ThenBy(s => s.Index)
            .Select(s => s.Doc)
            .ToList();
    }

    /// <summary>
    /// The ranker's view of a document. Names and length come from the effective
    /// track (the source being searched); lyric text is the only thing the
    /// document carries itself.
    /// </summary>
    private static RankedLyricsCandidate CandidateFor(TrackEntry track, LyricsDocument doc) => new(
        track.Title,
        track.Artist,
        track.Album,
        track.Duration,
        doc.Synced,
        string.Join("\n", doc.Lines.Select(l => l.Text)));

    /// <summary>Default chain: sidecar, then cache, then live providers in priority order.</summary>
    private async Task<(LyricsDocument? Document, string? Caveat)> ResolveDefaultChainAsync(
        TrackEntry track, CancellationToken ct)
    {
        var duration = track.Duration;
        // Documents whose timeline runs past the end of the audio, kept so the
        // closest one can be shown if nothing fits.
        var overrunning = new List<(LyricsDocument Document, TimeSpan Overrun)>();

        // Returns the document when its timeline can belong to this file; otherwise
        // records how far past the end it runs and returns null.
        LyricsDocument? Accept(LyricsDocument document, string origin)
        {
            if (FitsFile(document, duration, origin, out var overrun)) return document;

            overrunning.Add((document, overrun));
            return null;
        }

        // 1. Sidecar files are intentionally NOT cached: users edit them live.
        var sidecarProvider = FindProvider(SidecarSourceId);
        if (sidecarProvider != null)
        {
            var sidecar = await SafeGetAsync(sidecarProvider, track, ct);
            if (sidecar != null && Accept(sidecar, "sidecar") is { } fittingSidecar)
                return (fittingSidecar, null);
        }

        // Bounded negative cache: a track that just missed every provider is not
        // re-walked (network included) on every play. Two hours is short enough
        // that a provider recovering is noticed within a session, and the entry
        // is in-memory only, so a restart retries immediately.
        var missKey = CacheKey(track.Artist, track.Title, track.Duration, sourceId: null);
        if (IsRecentMiss(missKey))
        {
            LyricsTrace.Note("cache", "recent miss; chain not re-walked");
            return (null, null);
        }

        // 2. Per-source cached entries, highest-priority provider first. A
        //    source-specific entry beats the source-less legacy key below: every
        //    build wrote the legacy key for whichever provider answered first, so it
        //    can hold a different provider's document.
        //
        //    CACHE POLICY: a cache hit only wins inside its own tier. Licensed and
        //    community sources are consulted here first because they are
        //    authoritative; a scraped unofficial entry is held back until every
        //    live licensed provider has had its chance, so a one-off scrape can
        //    never outrank a licensed result forever. Repeat plays still avoid the
        //    network for the same tier (the held-back entry is returned below).
        foreach (var provider in _providers)
        {
            if (provider.Id == SidecarSourceId || IsUnofficialSource(provider.Id)) continue;
            var cached = ReadCache(track, provider.Id);
            if (cached != null && !ShouldBypassCache(cached)
                && Accept(cached, "cache") is { } fittingCached)
                return (fittingCached, null);
        }

        // 3. Source-less cache entry: this build still writes one alongside the
        //    per-source key, so a document stays reachable when its provider id
        //    changes. Entries written by builds before the key version bump are
        //    not addressable at all (see CacheKeyVersion). Licensed-only, same rule
        //    as above; an unofficial legacy entry is handled in step 5.
        var legacy = ReadCache(track, sourceId: null);
        if (legacy != null && !IsUnofficialSource(legacy.SourceId)
            && !ShouldBypassCache(legacy) && Accept(legacy, "legacy cache") is { } fittingLegacy)
            return (fittingLegacy, null);

        // 4. Live chain, licensed/community tier only.
        foreach (var provider in _providers)
        {
            if (provider.Id == SidecarSourceId || IsUnofficialSource(provider.Id)) continue;
            ct.ThrowIfCancellationRequested();
            var doc = await SafeGetAsync(provider, track, ct);
            if (doc == null) continue;
            if (Accept(doc, "live") is not { } fitting) continue;

            WriteCache(track, fitting);
            // Keep the source-less key populated as well: it is the fallback when
            // the provider id is unknown or empty on a later read.
            WriteCache(track, fitting, legacyKey: true);
            return (fitting, null);
        }

        // 5. Cached unofficial entries, now that no live licensed source answered.
        //    This is what keeps a repeat play offline.
        foreach (var provider in _providers)
        {
            if (!IsUnofficialSource(provider.Id)) continue;
            var cached = ReadCache(track, provider.Id);
            if (cached != null && !ShouldBypassCache(cached)
                && Accept(cached, "cache") is { } fittingCached)
                return (fittingCached, null);
        }

        if (legacy != null && IsUnofficialSource(legacy.SourceId)
            && !ShouldBypassCache(legacy) && Accept(legacy, "legacy cache") is { } fittingUnofficialLegacy)
            return (fittingUnofficialLegacy, null);

        // 6. Live unofficial chain, last.
        foreach (var provider in _providers)
        {
            if (!IsUnofficialSource(provider.Id)) continue;
            ct.ThrowIfCancellationRequested();
            var doc = await SafeGetAsync(provider, track, ct);
            if (doc == null) continue;
            if (Accept(doc, "live") is not { } fitting) continue;

            WriteCache(track, fitting);
            WriteCache(track, fitting, legacyKey: true);
            return (fitting, null);
        }

        // Nothing fits. A timeline that runs past the end of the audio is worse
        // than no timeline at all here: these lyrics are read aloud on stage, so
        // refuse the document and let the status line say what was rejected and
        // by how much.
        if (overrunning.Count > 0)
        {
            var (document, overrun) = overrunning.OrderBy(c => c.Overrun).First();
            var caveat =
                $"timings run {overrun.TotalSeconds:0.#}s past the end of this file "
                + $"({LastLineTime(document).TotalSeconds:0.#}s of lyrics on a "
                + $"{duration.TotalSeconds:0.#}s track)";
            Log.Warn($"lyrics: no candidate fits the {duration.TotalSeconds:0.#}s file; "
                + $"refusing the closest ({document.SourceId}, +{overrun.TotalSeconds:0.#}s) - {caveat}");
            return (null, caveat);
        }

        RememberMiss(missKey);
        return (null, null);
    }

    /// <summary>
    /// True when the document's timeline can belong to a file of this length. Logs
    /// the measured span either way and traces a rejection, so a wrong-edition
    /// timeline shows up whichever path produced it (sidecar, cache, live chain or
    /// the preferred provider's early return).
    /// </summary>
    private static bool FitsFile(
        LyricsDocument document, TimeSpan duration, string origin, out TimeSpan overrun)
    {
        var first = document.Lines.Count == 0 ? TimeSpan.Zero : document.Lines[0].Time;
        var last = LastLineTime(document);
        overrun = last - duration;
        // Zero duration means "unknown" (a pinned query drops it, see ApplyQuery),
        // so there is nothing to measure against and the document passes.
        var fits = duration <= TimeSpan.Zero || overrun <= OverrunTolerance(duration);

        Log.Info($"lyrics candidate: origin={origin} source={document.SourceId} "
            + $"span={Span(first)}-{Span(last)} duration={duration.TotalSeconds:0.###}s "
            + $"overrun={overrun.TotalSeconds:+0.###;-0.###;0}s {(fits ? "fits" : "REJECTED")}");

        if (!fits)
        {
            // Feeds the "lyrics miss" line, which used to name the source and never
            // its span: that omission is why a wrong-edit timeline looked like an
            // offset problem for two rounds of investigation.
            LyricsTrace.Note(
                string.IsNullOrWhiteSpace(document.SourceId) ? "cache" : document.SourceId,
                $"timeline {Span(first)}-{Span(last)} runs {overrun.TotalSeconds:0.#}s "
                + $"past the {duration.TotalSeconds:0.#}s file");
        }

        return fits;
    }

    /// <summary>
    /// Smallest overrun that still counts as a different edit of the song. A
    /// trailing credit line or a slightly different master legitimately lands a
    /// second or two past the audio, and rejecting those would be worse than the
    /// bug this guards against: 5% of the track (and never less than 5 s) covers
    /// that slack while 46 s on a 172 s file does not come close.
    /// </summary>
    internal static TimeSpan OverrunTolerance(TimeSpan duration) => TimeSpan.FromTicks(
        Math.Max(TimeSpan.FromSeconds(5).Ticks, (long)(duration.Ticks * 0.05)));

    /// <summary>Latest line time in the document (zero when it has no lines).</summary>
    internal static TimeSpan LastLineTime(LyricsDocument document)
    {
        var last = TimeSpan.Zero;
        foreach (var line in document.Lines)
            if (line.Time > last) last = line.Time;
        return last;
    }

    private static string Span(TimeSpan time) =>
        time.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    /// <summary>
    /// A cached fallback (LRCLIB) result must not permanently shadow the
    /// Spotify pipeline once the user configures it; re-run the chain in that
    /// case (a fresh result overwrites the cache entry).
    /// </summary>
    private bool ShouldBypassCache(LyricsDocument cached)
    {
        // Only the settings fields matter here: constructing SpotifyOAuthService
        // per cached candidate allocated an undisposed HttpClient ten times per
        // track change just to read these two strings.
        bool spotifyConfigured = !string.IsNullOrWhiteSpace(_settings.SpotifyAccessToken)
            || !string.IsNullOrWhiteSpace(_settings.SpotifyRefreshToken)
            || !string.IsNullOrWhiteSpace(_settings.LyricsApiBaseUrl);
        bool isLrclib = string.Equals(cached.SourceId, "lrclib", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cached.Source, "LRCLIB", StringComparison.OrdinalIgnoreCase);
        return spotifyConfigured && isLrclib;
    }

    /// <summary>True for the three scraped providers (netease, kugou, shazam).</summary>
    internal static bool IsUnofficialSource(string? sourceId) =>
        !string.IsNullOrWhiteSpace(sourceId) && UnofficialSourceIds.Contains(sourceId);

    private bool IsRecentMiss(string key)
    {
        lock (_missGate)
        {
            if (!_recentMisses.TryGetValue(key, out var until)) return false;
            if (until > DateTimeOffset.UtcNow) return true;
            _recentMisses.Remove(key);
            return false;
        }
    }

    private void RememberMiss(string key)
    {
        lock (_missGate)
        {
            _recentMisses[key] = DateTimeOffset.UtcNow + MissCacheTtl;

            // Bound the map even if the process long outlives any single expiry.
            if (_recentMisses.Count > 512)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var stale in _recentMisses.Where(p => p.Value <= now).Select(p => p.Key).ToList())
                    _recentMisses.Remove(stale);
            }
        }
    }

    /// <summary>Provider lookup by stable id; null for unknown/absent ids.</summary>
    private ILyricsProvider? FindProvider(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _providers.FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// One provider, one chance: any failure returns null so the chain continues.
    /// Real cancellation still propagates; an HttpClient timeout (which surfaces
    /// as TaskCanceledException) does not abort the remaining providers.
    /// </summary>
    private static async Task<LyricsDocument?> SafeGetAsync(
        ILyricsProvider provider, TrackEntry track, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return await provider.GetLyricsAsync(track, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller cancelled - stop the whole lookup
        }
        catch (Exception ex)
        {
            // A broken/unreachable provider must not break the chain, but it must
            // not vanish either: without this line a track that failed every
            // source looks exactly like one that has no lyrics.
            Log.Error($"lyrics: provider {provider.Id} failed for {track.Artist} - {track.Title}", ex);
            if (ex.StackTrace is { } stack)
                Log.Error($"lyrics: provider {provider.Id} stack: {stack}");
            return null;
        }
    }

    /// <summary>
    /// Version segment of the cache key. Bump it whenever the document contract
    /// changes in a way that makes entries written by an older build wrong: the
    /// old files stay on disk, they simply stop being addressable.
    /// <para>
    /// v2: providers stopped tiling word spans at fetch time, so every entry
    /// written before this segment could hold words stretched to the next lyric
    /// line instead of to the instrumental marker.
    /// </para>
    /// </summary>
    private const string CacheKeyVersion = "v2";

    /// <summary>
    /// Text that is hashed into a cache file name. Internal so tests seed the
    /// same entry the service reads instead of reproducing the format.
    /// </summary>
    internal static string CacheKey(string? artist, string? title, TimeSpan duration, string? sourceId)
    {
        var key = $"{CacheKeyVersion}|{artist}|{title}|{(int)duration.TotalSeconds}".ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(sourceId))
            key += "|" + sourceId.Trim().ToLowerInvariant();
        return key;
    }

    /// <summary>
    /// Cache file for a track, optionally scoped to one provider.
    /// </summary>
    private string CachePath(TrackEntry track, string? sourceId)
    {
        var key = CacheKey(track.Artist, track.Title, track.Duration, sourceId);
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(_cacheDir, hash + ".json");
    }

    private LyricsDocument? ReadCache(TrackEntry track, string? sourceId)
    {
        try
        {
            var path = CachePath(track, sourceId);
            if (!File.Exists(path)) return null;
            var doc = JsonSerializer.Deserialize<LyricsDocument>(File.ReadAllText(path));
            return doc == null ? null : BackfillSourceId(doc);
        }
        catch { return null; }
    }

    /// <summary>Explicitly cache a document for a track under its source id.</summary>
    public void CacheDocument(TrackEntry track, LyricsDocument doc)
    {
        WriteCache(track, doc);
    }

    private void WriteCache(TrackEntry track, LyricsDocument doc, bool legacyKey = false)
    {
        // An unsynced scrape would pin the slot with no way for a later synced
        // result to win, and the operator gets no hint that "Align Lyrics" could
        // rescue it. Licensed/community unsynced results are still cached: some
        // sources only ever provide plain text.
        if (!doc.Synced && IsUnofficialSource(doc.SourceId)) return;

        try
        {
            doc.FetchedAt = DateTimeOffset.UtcNow;
            var sourceId = legacyKey ? null : (string.IsNullOrWhiteSpace(doc.SourceId) ? null : doc.SourceId);
            if (!legacyKey && sourceId == null) return; // cannot key it safely
            File.WriteAllText(CachePath(track, sourceId), JsonSerializer.Serialize(doc));
        }
        catch { /* cache is best-effort */ }
    }

    /// <summary>
    /// Cache files written before per-source ids existed carry only the display
    /// name; recover the id so callers can compare against <see cref="SourceIds"/>.
    /// </summary>
    private LyricsDocument BackfillSourceId(LyricsDocument doc)
    {
        if (!string.IsNullOrWhiteSpace(doc.SourceId)) return doc;

        var match = _providers.FirstOrDefault(
            p => string.Equals(p.Name, doc.Source, StringComparison.OrdinalIgnoreCase));
        if (match == null) return doc;

        return new LyricsDocument
        {
            Synced = doc.Synced,
            Lines = doc.Lines,
            Source = doc.Source,
            SourceId = match.Id,
        };
    }
}
