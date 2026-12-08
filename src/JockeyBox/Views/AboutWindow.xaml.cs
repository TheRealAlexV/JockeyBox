using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using JockeyBox.Tools;
using JockeyBox.ViewModels;

namespace JockeyBox.Views;

/// <summary>
/// The About window: name, the running build's version and commit, the bio, the
/// project link and the credits.
///
/// <para><b>It changes nothing.</b> The window is non-modal and owns no timer, no
/// engine handle and no settings write, so it can be opened mid-set and closed again
/// without touching the transport underneath. Opening it makes no network call: the
/// only network action in the window is the browser the link click starts.</para>
///
/// <para><b>It carries its own DataContext.</b> A window is not part of the main
/// window's tree, so it inherits nothing; the view model is constructed here, which
/// makes the rail button, the Help menu, and a capture harness all equally valid
/// ways to open it.</para>
/// </summary>
public partial class AboutWindow : Window
{
    private readonly AboutViewModel _vm = new();

    public AboutWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        // The one thing nobody can know before the dispatcher runs: the link's
        // template has been applied and laid out. Queued at Loaded priority, the
        // same way the Settings dialog stamps its rendered flag, so a capture has a
        // state to wait on instead of a sleep.
        Dispatcher.BeginInvoke(() => LinkRendered = true, DispatcherPriority.Loaded);
    }

    /// <summary>True once the window's post-layout pass has run. Read by the capture harness.</summary>
    internal bool LinkRendered { get; private set; }

    /// <summary>
    /// Hands the project page to the default browser. Shell-launched on purpose: the
    /// app never opens an HTTP client for this, so a failed launch is a log line, not
    /// a hung window.
    /// </summary>
    private void OnLinkClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_vm.LinkUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("about: opening the project page failed", ex);
        }
    }
}
