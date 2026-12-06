using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using JockeyBox.Settings;
using JockeyBox.Tools;
using JockeyBox.Views.Shell;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Keyboard resize is a stated feature of the seams, so it must land in settings the
/// same way a completed drag does. The key path used to apply the size and return;
/// the window looked right until restart and then forgot the position.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class ShellSplitterKeyboardTests
{
    [Fact]
    public void ArrowKeyMove_IsStoredAndSurvivesAReload()
    {
        string home = Path.Combine(Path.GetTempPath(), "jb-seam-key", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(home);
        string? previous = Environment.GetEnvironmentVariable(AppPaths.HomeVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, home);

            var settings = new AppSettings();
            const string seam = "review.keyboard";
            const double start = 300;
            const double step = 8;

            UiThread.Run(() =>
            {
                var app = Application.Current!;
                if (app.Resources.MergedDictionaries.Count == 0)
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("/JockeyBox;component/Themes/Dark.xaml", UriKind.Relative),
                    });

                var grid = new Grid();
                var row = new RowDefinition { Height = new GridLength(start) };
                grid.RowDefinitions.Add(row);
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var splitter = new ShellSplitter();
                splitter.BindRow(row, 120, 500, seam, "Test seam", settings);
                Grid.SetRow(splitter, 2);
                grid.Children.Add(splitter);

                var window = new Window
                {
                    Width = 600,
                    Height = 800,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                    Content = grid,
                };
                try
                {
                    window.Show();
                    window.UpdateLayout();

                    Assert.Equal(0, settings.Seam(seam));

                    var handle = (Thumb)splitter.FindName("Handle")!;
                    handle.RaiseEvent(new KeyEventArgs(
                        Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(handle),
                        0,
                        Key.Down)
                    {
                        RoutedEvent = Keyboard.KeyDownEvent,
                    });
                }
                finally
                {
                    window.Close();
                }
            });

            // The splitter's Apply() has not been laid out at this point, so the
            // number to assert is the one the write path used: the applied size.
            var reloaded = AppSettings.TryLoad();
            Assert.NotNull(reloaded);
            Assert.Equal(start + step, reloaded!.Seam(seam));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, previous);
            try { Directory.Delete(home, recursive: true); } catch (IOException) { }
        }
    }
}
