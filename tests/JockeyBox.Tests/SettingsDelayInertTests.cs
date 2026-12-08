using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using JockeyBox.Audio;
using JockeyBox.Settings;
using JockeyBox.Tools;
using JockeyBox.ViewModels;
using JockeyBox.Views;
using Xunit;
using static JockeyBox.Tests.SettingsWindowTestHarness;

namespace JockeyBox.Tests;

/// <summary>
/// While the deferred scan runs, Save deliberately skips the device-delay fields.
/// A live textbox whose edit will be thrown away is a trap, so the five delay boxes
/// are inert for exactly the same span as the routing combos.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class SettingsDelayInertTests
{
    [Fact]
    public void DelayBoxesAreInertWhileTheScanRunsAndLiveAgainAfterItLands()
    {
        string home = Path.Combine(Path.GetTempPath(), "jb-scanfail", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(home);
        string? previous = Environment.GetEnvironmentVariable(AppPaths.HomeVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, home);

            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var settings = new AppSettings();
            settings.Save();

            UiThread.Run(() =>
            {
                EnsureTheme();
                var window = new SettingsWindow(
                    settings,
                    outputDevices: () =>
                    {
                        entered.Set();
                        release.Wait(10000);
                        return Array.Empty<AudioDeviceInfo>();
                    },
                    asioDrivers: () => Array.Empty<AsioDriverInfo>(),
                    deferAudioScan: true);
                try
                {
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = -20000;
                    window.Top = -20000;
                    window.Show();
                    PumpUntil(() => entered.IsSet, 10000);

                    foreach (var name in new[]
                             {
                                 "MainOutputDelayBox", "KaraokeAidOutputDelayBox",
                                 "RecordingOutputDelayBox", "SoundboardOutputDelayBox",
                                 "MonitorOutputDelayBox",
                             })
                    {
                        var box = (TextBox)window.FindName(name)!;
                        Assert.False(box.IsEnabled,
                            $"{name} must be inert while Save would discard its value");
                    }

                    release.Set();
                    PumpUntil(() => window.MicListRendered, 10000);

                    var main = (TextBox)window.FindName("MainOutputDelayBox")!;
                    Assert.True(main.IsEnabled,
                        "a successful apply must hand the delay boxes back");
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, previous);
            try { Directory.Delete(home, recursive: true); } catch (IOException) { }
        }
    }
}
