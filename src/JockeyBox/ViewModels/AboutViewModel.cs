using System;
using System.Reflection;

namespace JockeyBox.ViewModels;

/// <summary>
/// The About window's whole data surface: the running build's identity, read from the
/// one attribute the app already stamps (see <see cref="DiagnosticsViewModel"/>), and
/// the project link. Nothing here touches the audio engine, settings or the network -
/// the window must be openable mid-set without changing a thing about what is playing.
///
/// <para>It exists as its own view model because an About window is a window: it is
/// not a child of the main window's tree, so it inherits no DataContext and would
/// otherwise render its bindings empty. The VM is constructed by the window itself,
/// which keeps that true whether the window was opened from the rail, the Help menu
/// or a capture harness.</para>
/// </summary>
public sealed class AboutViewModel
{
    /// <summary>The project page, and the text that stands for it on screen.</summary>
    public string LinkText => "github.com/TheRealAlexV/JockeyBox";

    public string LinkUrl => "https://github.com/TheRealAlexV/JockeyBox";

    public AboutViewModel()
    {
        Assembly asm = Assembly.GetEntryAssembly() ?? typeof(AboutViewModel).Assembly;
        string informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                               ?? "unknown";

        // Same split Diagnostics makes: the product version is the milestone part
        // ("2.2.0-m1") and the source revision follows the '+'. Nothing is hardcoded,
        // so the About window and the Diagnostics window cannot drift apart.
        int plus = informational.IndexOf('+');
        ProductVersion = plus > 0 ? informational[..plus] : informational;
        InformationalVersion = informational;

        string revision = plus > 0 ? informational[(plus + 1)..] : string.Empty;
        Commit = revision.Length > 8 ? revision[..8] : revision;

        BuildLine = Commit.Length == 0
            ? $"version {ProductVersion} \u00b7 commit unknown"
            : $"version {ProductVersion} \u00b7 commit {Commit}";
    }

    /// <summary>"2.2.0-m1" - the milestone the exe was published as.</summary>
    public string ProductVersion { get; }

    /// <summary>The full stamp behind <see cref="BuildLine"/>, shown in the tooltip.</summary>
    public string InformationalVersion { get; }

    /// <summary>The source revision, abbreviated; empty when the build carries none.</summary>
    public string Commit { get; }

    /// <summary>"version 2.2.0-m1 · commit b4328c5" - the window's identity line.</summary>
    public string BuildLine { get; }
}
