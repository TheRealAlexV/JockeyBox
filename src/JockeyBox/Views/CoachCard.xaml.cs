using System.Windows.Controls;
using System.Windows.Input;
using JockeyBox.ViewModels;

namespace JockeyBox.Views;

/// <summary>
/// The card's only behaviour of its own: Escape dismisses the suggestion on screen, but
/// only while focus is inside the card. The mixer has no Escape handling of its own, so
/// this cannot shadow a panel shortcut; a press anywhere else is untouched.
/// </summary>
public partial class CoachCard : UserControl
{
    public CoachCard()
    {
        InitializeComponent();

        // Preview, so a child that handles Escape first cannot swallow it.
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (DataContext is not CoachCardViewModel coach || !coach.IsProposalMode) return;

        coach.DismissCommand.Execute(null);
        e.Handled = true;
    }
}
