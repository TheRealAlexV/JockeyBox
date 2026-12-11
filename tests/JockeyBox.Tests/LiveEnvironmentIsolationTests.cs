using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JockeyBox.Api;
using JockeyBox.Tools;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The assertions that the suite cannot reach the operator's machine again.
///
/// <para><b>Why these exist as tests.</b> Two failures were observed on the live
/// host and neither was a flake: a test host owned <c>127.0.0.1:17890</c> and
/// answered the operator's Stream Deck plugin in place of their app, and a test
/// class built the real <c>MainViewModel</c>, which runs the shutdown teardown
/// against whatever <see cref="AppPaths.Home"/> resolves - <c>%APPDATA%\JockeyBox</c>
/// when nothing redirects it. Both are decided once, by
/// <see cref="TestEnvironment"/>, and these tests fail if that setup stops
/// working, so the hermeticity is pinned rather than assumed.</para>
/// </summary>
[Collection(nameof(JockeyBoxHomeCollection))]
public sealed class LiveEnvironmentIsolationTests
{
    private static LocalApiServer NewServer()
    {
        var server = new LocalApiServer();
        server.Configure(
            token: string.Empty,
            padSource: () => Array.Empty<ApiPad>(),
            playPad: _ => { },
            stopAll: () => { },
            stateSource: () => new ApiState());
        return server;
    }

    /// <summary>
    /// Two servers started at once take two ports the OS chose. The real subject is
    /// the range: 17890 is the app's, 17891-17900 are its walk-up, and a test host on
    /// any of them answers the operator's plugin with 401 in place of their app.
    /// </summary>
    [Fact]
    public async Task Two_test_servers_at_once_take_distinct_ports_outside_the_operator_range()
    {
        using var first = NewServer();
        using var second = NewServer();

        Task<bool>[] starts =
        {
            Task.Run(() => first.Start(0)),
            Task.Run(() => second.Start(0)),
        };
        bool[] results = await Task.WhenAll(starts);

        Assert.All(results, Assert.True);
        Assert.NotEqual(0, first.Port);
        Assert.NotEqual(0, second.Port);
        Assert.NotEqual(first.Port, second.Port);
        Assert.False(LocalApiServer.IsOperatorPort(first.Port),
            $"the suite bound {first.Port}, which is the operator's port range");
        Assert.False(LocalApiServer.IsOperatorPort(second.Port),
            $"the suite bound {second.Port}, which is the operator's port range");
    }

    /// <summary>Asking for the operator's port is a loud failure, not a bind.</summary>
    [Theory]
    [InlineData(17890)]
    [InlineData(17895)]
    [InlineData(17900)]
    public void A_test_that_asks_for_the_operator_port_fails_instead_of_binding(int port)
    {
        Assert.True(LocalApiServer.RefuseOperatorPorts,
            "TestEnvironment did not arm the port guard; a test host could bind 17890");

        using var server = NewServer();
        var error = Assert.Throws<InvalidOperationException>(() => server.Start(port));

        Assert.Contains(port.ToString(), error.Message);
        Assert.Contains("17890-17900", error.Message);
        Assert.False(server.IsRunning);
    }

    /// <summary>
    /// The home every test resolves, and the lease, mutex, pid file and endpoint file
    /// derived from it, are all the suite's temp directory - never the live ones. This
    /// is the assertion that would have caught the teardown that wrote
    /// <c>settings.json</c> and <c>library.json</c> into the operator's profile.
    /// </summary>
    [Fact]
    public void The_lease_and_lock_paths_the_tests_use_are_not_the_production_paths()
    {
        string home = AppPaths.Home;
        string live = AppPaths.LiveHome;

        Assert.NotEqual(live, home);
        Assert.Contains("jb-tests", home);
        Assert.NotEqual(
            SingleInstance.PidFile(live),
            SingleInstance.PidFile(home));
        Assert.NotEqual(SingleInstance.MutexName(live), SingleInstance.MutexName(home));
        Assert.NotEqual(ApiEndpointFile.PathIn(live), ApiEndpointFile.PathIn(home));

        // The names also carry the suite's suffix, so even a test that resolved the
        // live home could not open the running app's mutex or activation event.
        Assert.False(string.IsNullOrEmpty(SingleInstance.NameSuffix),
            "TestEnvironment did not suffix the single-instance names");
        Assert.NotEqual(
            SingleInstance.MutexName(live),
            $@"Local\JockeyBox-{SingleInstance.KeyFor(live)}");
    }

    /// <summary>
    /// The view-model path, which is how every one of those tests reached the live
    /// machine: <c>MainViewModel.StartLocalApi</c> asks this for its port.
    /// </summary>
    [Fact]
    public void The_view_models_default_api_port_is_ephemeral_in_the_suite()
    {
        ApiPortOption.Resolution resolution = ApiPortOption.Resolve();

        Assert.Equal(0, resolution.Port);
        Assert.NotEqual(LocalApiServer.DefaultPort, resolution.Port);
    }

    /// <summary>
    /// The endpoint file is how the plugin learns the port and token. A test that
    /// published into the live home pointed the plugin at itself, which is the 401
    /// flood that followed the port takeover.
    /// </summary>
    [Fact]
    public void A_test_that_tries_to_publish_the_endpoint_into_the_live_home_fails_loudly()
    {
        using var server = new LocalApiServer();

        var error = Assert.Throws<InvalidOperationException>(() => server.Configure(
            token: string.Empty,
            padSource: () => Array.Empty<ApiPad>(),
            playPad: _ => { },
            stopAll: () => { },
            stateSource: () => new ApiState(),
            endpointDirectory: AppPaths.LiveHome));

        Assert.Contains("live home", error.Message);
    }

    /// <summary>
    /// A guard against a future fixture that redirects the home but leaves the log
    /// behind: the log directory is derived from the same home as everything else.
    /// </summary>
    [Fact]
    public void The_log_directory_the_suite_writes_is_under_its_temp_home()
    {
        string home = AppPaths.Home.TrimEnd(Path.DirectorySeparatorChar);
        string logDirectory = Log.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar);

        Assert.StartsWith(home, logDirectory);
        Assert.NotEqual(AppPaths.LiveHome, Path.GetDirectoryName(logDirectory));
    }
}
