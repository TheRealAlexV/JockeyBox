using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace JockeyBox.Tests;

/// <summary>
/// Shared plumbing for the tests that drive a real <c>SettingsWindow</c>: the theme
/// it expects, a dispatcher pump that lets the deferred scan finish, and a way to
/// press the actual Save button without a pointer.
/// </summary>
internal static class SettingsWindowTestHarness
{
    public static void EnsureTheme()
    {
        var app = Application.Current!;
        if (app.Resources.MergedDictionaries.Count == 0)
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/JockeyBox;component/Themes/Dark.xaml", UriKind.Relative),
            });
    }

    public static void PumpUntil(Func<bool> done, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.ElapsedMilliseconds < timeoutMs)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(10),
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        if (!done()) throw new TimeoutException($"condition not met within {timeoutMs} ms");
    }

    /// <summary>The real Save button, so the test does not need a test-only hook.</summary>
    public static void ClickSave(Window window)
    {
        var button = Descendants(window)
            .OfType<Button>()
            .First(candidate => candidate.Content as string == "Save");
        try
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("DialogResult"))
        {
            // OnSave finishes by closing the dialog (DialogResult), which a modeless
            // Show() cannot do. The merge and the file write happen before that line,
            // so the state under test is already written when this is thrown.
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject node)
            {
                yield return node;
                foreach (var descendant in Descendants(node)) yield return descendant;
            }
        }
    }
}
