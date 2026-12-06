using System;
using System.IO;
using System.Linq;
using System.Windows;
using JockeyBox.Audio;
using JockeyBox.Settings;
using JockeyBox.Tools;
using JockeyBox.ViewModels;
using JockeyBox.Views;
using Xunit;
using static JockeyBox.Tests.SettingsWindowTestHarness;

namespace JockeyBox.Tests;

/// <summary>
/// The deferred audio scan is allowed to fail - a broken audio service, a driver that
/// throws - but a failure must never be saved as an edit. The handler clears the mic
/// rows and fills the routing boxes from a list it could not read; before this was
/// pinned, the next Save wrote that emptiness over the stored settings while the
/// message claimed every route stayed as saved.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class SettingsScanFailureTests
{
    [Fact]
    public void FailedScanThenSave_LeavesStoredMicsAndRoutingDecisionAlone()
    {
        string home = Path.Combine(Path.GetTempPath(), "jb-scanfail", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(home);
        string? previous = Environment.GetEnvironmentVariable(AppPaths.HomeVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, home);

            var settings = new AppSettings();
            settings.MicDevices.Add(new AppSettings.MicDeviceSettings
            {
                DeviceId = "saved-mic-01",
                Volume = 1f,
            });
            settings.MicAutoSelected = false;
            settings.AudioRoutingConfigured = false;
            settings.Save();

            UiThread.Run(() =>
            {
                EnsureTheme();
                var window = new SettingsWindow(
                    settings,
                    outputDevices: () => throw new InvalidOperationException("audio service down"),
                    asioDrivers: () => Array.Empty<AsioDriverInfo>(),
                    deferAudioScan: true);
                try
                {
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = -20000;
                    window.Top = -20000;
                    window.Show();
                    PumpUntil(() => window.MicListRendered, 10000);

                    ClickSave(window);
                }
                finally
                {
                    window.Close();
                }
            });

            var stored = AppSettings.TryLoad();
            Assert.NotNull(stored);
            Assert.Contains(stored!.MicDevices,
                mic => string.Equals(mic.DeviceId, "saved-mic-01", StringComparison.OrdinalIgnoreCase));
            Assert.False(stored.MicAutoSelected,
                "a failed scan must not mark the mic list as auto-selected");
            Assert.False(stored.AudioRoutingConfigured,
                "a failed scan plus Save must not claim routing was configured");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.HomeVariable, previous);
            try { Directory.Delete(home, recursive: true); } catch (IOException) { }
        }
    }
}
