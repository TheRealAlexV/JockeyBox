using CommunityToolkit.Mvvm.ComponentModel;

namespace JockeyBox.Library;

public enum SeparationState { None, Queued, Running, Failed }

/// <summary>
/// One logical track in the unified browser list: the music file plus, when it
/// exists, its karaoke partner.
///
/// In the merged one-root library the partner sits beside the original and is
/// named "Song.karaoke.ext" (see <see cref="KaraokeNaming"/>); in a split library
/// it mirrors the relative path under the karaoke root. Either way the pair is
/// matched on the base relative path - the extension and the marker are ignored
/// when pairing - so a row keeps one identity across the migration.
/// Observable so the browser row updates live while karaoke tracks are
/// generated in the background.
/// </summary>
public partial class TrackEntry : ObservableObject
{
    /// <summary>
    /// Pairing key: relative path with the extension and any ".karaoke" marker
    /// stripped (case-insensitive matching). The instrumental of "a/b/song.mp3"
    /// carries the key "a/b/song" as well, so playlists, the queue and settings
    /// never see a second identity for one song.
    /// </summary>
    public required string RelativeKey { get; init; }

    /// <summary>Library-relative path (for display): the music file when present, otherwise the karaoke file.</summary>
    public required string RelativePath { get; init; }

    /// <summary>Absolute path of the full music file (Deck B), if present.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KaraokeStatus), nameof(NeedsKaraoke))]
    private string? _musicPath;

    /// <summary>
    /// Absolute path of the instrumental file (Deck A), if present: either the
    /// merged-layout sibling "Song.karaoke.ext" or, for an unmerged library, the
    /// copy under the karaoke root.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KaraokeStatus), nameof(NeedsKaraoke))]
    private string? _karaokePath;

    /// <summary>Background vocal-removal state for this track.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KaraokeStatus), nameof(NeedsKaraoke))]
    private SeparationState _separation = SeparationState.None;

    /// <summary>Progress 0-100 while Separation == Running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KaraokeStatus))]
    private int _separationProgress;

    // Metadata (read from the Music file - it carries the cleanest tags for
    // lyrics lookup - otherwise from the Karaoke file).
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";

    /// <summary>
    /// The name a flat row shows: the tagged title, or the file name when the
    /// file carries none, so a row is never blank. "Track name" orders on
    /// <see cref="Title"/>, so the first column and that order name the same thing.
    /// </summary>
    public string DisplayTitle => Title.Length > 0
        ? Title
        : System.IO.Path.GetFileName(RelativePath.Replace('\\', '/'));
    /// <summary>
    /// Musical key as the file's tag states it ("8A", "Am", "F#m"), or the
    /// analysed estimate when the file has no key tag. Null when neither exists,
    /// so the row shows its em-dash fallback rather than a guessed key.
    /// Observable because analysis often finishes after the row is on screen.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyText))]
    private string? _key;

    /// <summary>
    /// True when <see cref="Key"/> is the analyser's chroma estimate rather than
    /// the file's own TKEY tag. Observable with <see cref="Key"/>: a row analysed
    /// after it was on screen gains an estimate, not an authored key, and has to
    /// say so. Sorting ignores this - <see cref="ViewModels.TrackSortComparer"/>
    /// orders on <see cref="Key"/> itself.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyText))]
    private bool _keyEstimated;

    /// <summary>Key column text: see <see cref="KeyNotation.Display"/> ("8A", "~8A", or the em dash).</summary>
    public string KeyText => KeyNotation.Display(Key, KeyEstimated);

    /// <summary>
    /// Tempo as the file's TBPM tag states it, or the analysed estimate when the
    /// file has no tempo tag. 0 when neither exists, so the row shows its em-dash
    /// fallback rather than a guessed tempo. Observable for the same reason as
    /// <see cref="Key"/>: analysis often finishes after the row is on screen.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BpmText))]
    private double _bpm;

    public TimeSpan Duration { get; set; }

    public bool HasBoth => KaraokePath != null && MusicPath != null;

    /// <summary>
    /// True when a karaoke version still needs to be generated. False for a
    /// derived vocals-only row: that file is the output of a separation and a
    /// derived track is not a source to render karaoke from.
    /// </summary>
    public bool NeedsKaraoke => MusicPath != null && KaraokePath == null
                                && Separation is SeparationState.None or SeparationState.Failed
                                && !DerivedVocals.IsVocalsFile(MusicPath);

    /// <summary>Browser icon: generation state or pairing status.</summary>
    public string KaraokeStatus => Separation switch
    {
        SeparationState.Queued => "\u23F3 queued",
        SeparationState.Running => $"\u2699 {SeparationProgress}%",
        SeparationState.Failed => "\u2716 failed",
        _ when HasBoth => "\u2713",
        // A derived vocals row is not an offer to render anything: it has no
        // karaoke state of its own to show (Library/DerivedVocals).
        _ when DerivedVocals.IsVocalsFile(MusicPath) => "",
        _ when KaraokePath == null => "\u2b55 needed",
        _ => "no music",
    };

    /// <summary>
    /// Which takes this track has, read from disk on access through
    /// <see cref="KaraokeNaming.DiscoverVariants"/>. No cache on purpose: a render
    /// that lands while the row is on screen must show up, and a second copy of
    /// the file list is exactly the kind of state that drifts out of date.
    /// </summary>
    public VariantAvailability Variants => VariantAvailability.From(MusicPath);

    /// <summary>
    /// The take this row's own file is, read from its name
    /// (<see cref="KaraokeNaming.VariantOf"/>). A render is also a row of its own,
    /// so "Song.vocals.mp3" is a <see cref="AudioVariant.Vocals"/> row rather than
    /// the original of itself. Derived, never stored: the name is the record.
    /// </summary>
    public AudioVariant PrimaryVariant => KaraokeNaming.VariantOf(MusicPath);

    /// <summary>
    /// Raise the variant properties after a render lands. Callers on the
    /// separation path own no part of the model, so they ring this one bell
    /// instead of writing a path and hoping a dependent property was notified.
    /// </summary>
    public void NotifyVariantsChanged()
    {
        OnPropertyChanged(nameof(Variants));
        OnPropertyChanged(nameof(HasBoth));
        OnPropertyChanged(nameof(NeedsKaraoke));
        OnPropertyChanged(nameof(KaraokeStatus));
    }

    public string DurationText => Duration.TotalHours >= 1
        ? Duration.ToString(@"h\:mm\:ss")
        : Duration.ToString(@"m\:ss");

    public string BpmText => Bpm > 0 ? Bpm.ToString("0.#") : "";
}

/// <summary>
/// One take of a track, the way a menu or a row wants to show it: the variant,
/// the operator-facing label, whether its file is on disk, and the glyph that
/// stands for it.
///
/// <para><b>Icon is a string, not art.</b> <see cref="VariantGlyphs"/> owns the
/// four characters. The design lane replaces those constants (and may add a
/// separate "absent" glyph); nothing else has to change, because every menu item
/// and row badge binds <see cref="Icon"/>.</para>
/// </summary>
public sealed record VariantSlot(AudioVariant Variant, string Label, string Icon, bool Exists);

/// <summary>
/// The variant ledger for one track, in the stable menu order Original,
/// Karaoke, Backing, Vocals. Built from disk every time it is asked for
/// (<see cref="KaraokeNaming.DiscoverVariants"/>), so a render that lands while
/// the row is on screen appears without anyone having to invalidate a cache.
///
/// <para>The deck's stem readers hold one instrumental at a time. Use
/// <see cref="All"/> with its <see cref="VariantSlot.Exists"/> flag for a menu
/// that keeps a fixed order and disables what is missing, and
/// <see cref="Present"/> for a row badge strip that must not draw empty slots.</para>
/// </summary>
public sealed class VariantAvailability
{
    /// <summary>A track with no file: every slot absent.</summary>
    public static VariantAvailability None { get; } = new(Array.Empty<VariantSlot>(), null);

    private readonly IReadOnlyList<VariantSlot> _all;
    private readonly IReadOnlyList<VariantSlot> _present;
    private readonly VariantSlot[] _badges;
    private readonly string? _source;

    private VariantAvailability(IReadOnlyList<VariantSlot> all, string? source)
    {
        _all = all;
        _present = all.Where(slot => slot.Exists).ToArray();
        Primary = KaraokeNaming.VariantOf(source);
        _badges = BuildBadges(_present, Primary);
        _source = source;
    }

    /// <summary>
    /// The marks a row strip draws: the row's own take first, then every render
    /// it also has. "Original" is left out of the tail because the primary mark
    /// already stands for this row's file - on a "Song.karaoke.mp3" row the first
    /// mark is the karaoke diamond, not a square claiming a plain original that
    /// is not there. A row with no file draws nothing (the strip shows its own
    /// absent glyph instead).
    /// </summary>
    private static VariantSlot[] BuildBadges(IReadOnlyList<VariantSlot> present, AudioVariant primary)
    {
        if (present.Count == 0) return Array.Empty<VariantSlot>();

        var badges = new List<VariantSlot>(present.Count)
        {
            primary == AudioVariant.Original
                ? present[0]
                : new VariantSlot(primary, KaraokeNaming.DisplayName(primary),
                                  VariantGlyphs.For(primary), true),
        };

        foreach (var slot in present)
            if (slot.Variant != AudioVariant.Original && slot.Variant != primary)
                badges.Add(slot);

        return badges.ToArray();
    }

    /// <summary>The take this track's own file is (see <see cref="KaraokeNaming.VariantOf"/>).</summary>
    public AudioVariant Primary { get; }

    /// <summary>Every variant in stable order, absent ones included and flagged.</summary>
    public IReadOnlyList<VariantSlot> All => _all;

    /// <summary>Only the variants whose file exists, for a badge strip.</summary>
    public IReadOnlyList<VariantSlot> Present => _present;

    /// <summary>
    /// The marks a row strip draws, in order: this row's own take, then the
    /// renders it also has. See <see cref="BuildBadges"/>.
    /// </summary>
    public IReadOnlyList<VariantSlot> Badges => _badges;

    /// <summary>How many variants this track actually has.</summary>
    public int Count => _present.Count;

    public bool Has(AudioVariant variant) =>
        _all.Any(slot => slot.Variant == variant && slot.Exists);

    /// <summary>The file for one variant, or null when it is not on disk.</summary>
    public string? PathFor(AudioVariant variant) =>
        Has(variant) ? KaraokeNaming.VariantPathFor(_source, variant) : null;

    public static readonly IReadOnlyList<AudioVariant> MenuVariants = new[]
    {
        AudioVariant.Original,
        AudioVariant.Karaoke,
        AudioVariant.Backing,
        AudioVariant.Vocals,
    };

    /// <summary>Read the ledger for a track's source file.</summary>
    public static VariantAvailability From(string? musicPath)
    {
        if (string.IsNullOrWhiteSpace(musicPath)) return None;

        var present = KaraokeNaming.DiscoverVariants(musicPath);
        var all = new List<VariantSlot>(4);
        foreach (var variant in MenuVariants)
        {
            var exists = present.Contains(variant);
            all.Add(new VariantSlot(
                variant,
                KaraokeNaming.DisplayName(variant),
                exists ? VariantGlyphs.For(variant) : "",
                exists));
        }

        return new VariantAvailability(all, musicPath);
    }
}

/// <summary>
/// The characters that stand for each variant. Placeholders on purpose: the
/// design lane owns the visual vocabulary and replaces these four values (and
/// the row layout that binds them) without touching the model or the menus.
/// </summary>
/// <remarks>
/// <para>Four silhouettes, each one a different shape, so the column reads by
/// outline at 12 px instead of by fill or by a dot that disappears. Every mark
/// is a solid glyph, so "font is present but light" can never be mistaken for
/// "this take is missing" - a missing take is the absence of its mark, not a
/// hollow version of it.</para>
///
/// <list type="bullet">
/// <item><b>Original ■</b> - one solid block: the whole recording, nothing
/// removed. Keeps the row's long-standing square-means-the-file meaning, so the
/// operator learns nothing new for the take they use most.</item>
/// <item><b>Karaoke ◆</b> - the diamond the product already used for
/// karaoke-ready. Drawn in the accent colour, it is the only mark that answers
/// "can I start this one now".</item>
/// <item><b>Backing ◐</b> - a disc cut in half: the voices kept, the music bed
/// gone. Half a shape for half a mix; unlike ◑ it has no mirror twin to be
/// confused with, unlike ◇ it cannot read as "missing".</item>
/// <item><b>Vocals ♪</b> - the one mark that is not a geometric block: the sung
/// part on its own. Thin where the others are heavy, so it is unmistakable in a
/// row of four.</item>
/// </list>
///
/// <para>All four come from the DOS/CP437 repertoire that Consolas draws
/// natively, so they share one advance width in the monospace slot and never
/// pull in a fallback font with a different weight.</para>
/// </remarks>
public static class VariantGlyphs
{
    public const string Original = "\u25A0"; // ■ whole recording
    public const string Karaoke = "\u25C6";  // ◆ instrumental, the accent mark
    public const string Backing = "\u25D0";  // ◐ voices kept, bed removed
    public const string Vocals = "\u266A";   // ♪ the sung part alone

    /// <summary>The Studio's marked render: a mix with holes cut in the vocal.</summary>
    public const string Gated = "\u25E7";    // ◧ half-filled block

    /// <summary>
    /// The view's "nothing here" mark: a row whose primary file is gone has no
    /// variant at all, and the badge strip still has to say so rather than sit
    /// empty and look like a row nobody has scanned yet.
    /// </summary>
    public const string Absent = "\u2014";

    public static string For(AudioVariant variant) => variant switch
    {
        AudioVariant.Karaoke => Karaoke,
        AudioVariant.Backing => Backing,
        AudioVariant.Vocals => Vocals,
        AudioVariant.Gated => Gated,
        _ => Original,
    };
}

/// <summary>
/// One "Make Karaoke Version" mode as a menu row: the take it renders, the label
/// the operator reads, and the mark that stands for that take.
///
/// <para>These are fixed rows, not per-track data, so the shared
/// <c>VariantMenuItemHeader</c> template can draw them: it binds Icon, Header and
/// Variant, which is exactly what <see cref="JockeyBox.ViewModels.TrackVariantItem"/>
/// carries for the Play and Add to Queue submenus. One template therefore serves
/// every marked menu row.</para>
/// </summary>
public sealed record KaraokeModeMenuItem(AudioVariant Variant, string Header, string Icon)
{
    /// <summary>All vocals out: produces the instrumental, the karaoke diamond.</summary>
    public static KaraokeModeMenuItem AllVocalsOut { get; } =
        new(AudioVariant.Karaoke, "Instrumental (all vocals out)", VariantGlyphs.Karaoke);

    /// <summary>Keeps the backing voices, removes the bed.</summary>
    public static KaraokeModeMenuItem KeepBacking { get; } =
        new(AudioVariant.Backing, "Instrumental (keep backing vocals)", VariantGlyphs.Backing);

    public static KaraokeModeMenuItem VocalsOnly { get; } =
        new(AudioVariant.Vocals, "Vocals only", VariantGlyphs.Vocals);

    /// <summary>
    /// The single-gesture item for a surface with no mode choice: it renders the
    /// all-vocals-out bed, so it carries that mode's mark.
    /// </summary>
    public static KaraokeModeMenuItem Direct { get; } =
        new(AudioVariant.Karaoke, "Make Karaoke Version", VariantGlyphs.Karaoke);
}
