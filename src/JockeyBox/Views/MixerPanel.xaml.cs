using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using JockeyBox.ViewModels;

namespace JockeyBox.Views;

/// <summary>
/// The mixer surface: channel strips and the master EQ, the soundboard and the cue
/// bank, on three pages behind one segmented strip.
///
/// <para><b>Why the page radios are not surface switches.</b> A surface is a place in
/// the shell - the rail's MIX button opens and closes it, and the dock gives it a
/// width, a pop-out and a memory of its own. A page is one of three things inside that
/// place, so choosing SOUNDBOARD must not move the panel or change its width.</para>
///
/// <para>The activity console used to be the fourth page here. It is a pane of its own
/// now (<see cref="ActivityPanel"/>), reachable from the rail, so the jobs feed, the
/// downloads list and the log are not duplicated inside MIX.</para>
/// </summary>
public partial class MixerPanel : UserControl
{
    public MixerPanel()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Bring one page to the front: <c>strips</c> (the default), <c>soundboard</c> or
    /// <c>cues</c>. The capture harness asks by name, so an unknown name lands on the
    /// strips rather than nowhere.
    /// </summary>
    public void SelectPage(string page)
    {
        (page switch
        {
            "soundboard" => DockTabSoundboard,
            "cues" => DockTabCues,
            _ => DockTabMixer,
        }).IsChecked = true;
    }

    // ---- strip row gain -----------------------------------------------------
    // The value is the view model's; these three know only which button was used and
    // which direction it means, so the row's XAML stays the only place the layout is.

    private void GainNudge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MicChannelStripViewModel strip } element
            && StepOf(element.Tag) is { } step)
        {
            strip.NudgeGain(step);
        }
    }

    /// <summary>
    /// The nudge buttons are the pointer's shortcut: Tab reaches them, and up and down
    /// step the same 0.5 dB there so a keyboard user never needs the mouse.
    /// </summary>
    private void GainNudge_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MicChannelStripViewModel strip } element) return;

        double direction = e.Key switch
        {
            Key.Up => 1,
            Key.Down => -1,
            _ => 0,
        };
        if (direction == 0) return;

        if (StepOf(element.Tag) is { } step) strip.NudgeGain(Math.Abs(step) * direction);
        e.Handled = true;
    }

    /// <summary>A wheel over the value is the same step, and it does not scroll the dock.</summary>
    private void GainCell_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MicChannelStripViewModel strip }) return;
        double direction = e.Delta > 0 ? 1 : -1;
        strip.NudgeGain(direction * 0.5);
        e.Handled = true;
    }

    private static double? StepOf(object? tag) => tag is string text
        && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double step)
            ? Math.Abs(step)
            : null;
}
