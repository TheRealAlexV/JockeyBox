using CommunityToolkit.Mvvm.ComponentModel;

namespace JockeyBox.ViewModels;

/// <summary>
/// One pad in a deck's cue bank: a slot number, the media position stored in it,
/// and the text the pad shows. The bank owns what pressing means; a pad is only
/// the state a button can bind to.
///
/// <para>Occupancy is never colour alone: an empty pad reads "—" and an occupied
/// one reads its position, so the two differ by shape and text as well as tint.</para>
/// </summary>
public partial class CueSlotViewModel : ObservableObject
{
    /// <summary>
    /// The quick cue's full name. One string for the pad face and the tooltip, so
    /// the abbreviation the waveform markers use cannot drift from it.
    /// </summary>
    public const string QuickCueName = "Quick cue";

    /// <param name="showFullName">
    /// Draw <see cref="QuickCueName"/> on the pad instead of "Q". The deck card asks
    /// for it; the compact pair bank (34 px pads) keeps the abbreviation.
    /// </param>
    public CueSlotViewModel(int slot, bool showFullName = false)
    {
        Slot = slot;
        ShowFullName = showFullName;
    }

    /// <summary>1..8 for a saved pad; <see cref="QuickSlot"/> for the quick cue.</summary>
    public int Slot { get; }

    /// <summary>True for the deck card's quick pad: its face reads the full name.</summary>
    public bool ShowFullName { get; }

    /// <summary>The slot number of the ephemeral quick cue.</summary>
    public const int QuickSlot = 0;

    public bool IsQuick => Slot == QuickSlot;

    /// <summary>Position in raw media milliseconds (see <c>DeckChannel.MediaPositionSeconds</c>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText))]
    [NotifyPropertyChangedFor(nameof(PadText))]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private long _positionMs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText))]
    [NotifyPropertyChangedFor(nameof(PadText))]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private bool _hasPosition;

    /// <summary>The label on the pad: the slot number, or "Q" for the quick cue.</summary>
    public string SlotText => IsQuick ? "Q" : Slot.ToString();

    /// <summary>
    /// The label the pad face draws. SlotText everywhere except a quick cue asked to
    /// show its full name; the waveform markers keep <see cref="SlotText"/> so a word
    /// never lands on the strip.
    /// </summary>
    public string FaceLabel => ShowFullName && IsQuick ? QuickCueName : SlotText;

    /// <summary>The position line on the pad; an em-free dash when the slot is empty.</summary>
    public string PositionText => HasPosition ? Format(PositionMs) : "\u2013";

    /// <summary>Both lines of the pad, for a screen reader and for the tests.</summary>
    public string PadText => $"{SlotText} {PositionText}";

    public string ToolTip => HasPosition
        ? (IsQuick ? QuickCueName : $"Cue {Slot}") + $" at {PositionText}: press to jump. Clear mode removes it."
        : (IsQuick
            ? $"{QuickCueName} (not saved): press to store the current position"
            : $"Cue {Slot} is empty: press to store the current position");

    internal void Set(long positionMs)
    {
        PositionMs = Math.Max(0, positionMs);
        HasPosition = true;
    }

    internal void Reset()
    {
        PositionMs = 0;
        HasPosition = false;
    }

    /// <summary>m:ss.d, the same shape the deck's time readout uses.</summary>
    private static string Format(long positionMs)
    {
        var t = TimeSpan.FromMilliseconds(positionMs);
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }
}
