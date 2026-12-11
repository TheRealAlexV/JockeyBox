using System;
using System.IO;
using System.Runtime.CompilerServices;
using JockeyBox.Api;
using JockeyBox.Tools;

namespace JockeyBox.Tests;

/// <summary>
/// The whole assembly runs against a temp home and an ephemeral API port, decided
/// once before any test can resolve either.
///
/// <para><b>Why a module initializer and not a fixture.</b> The two leaks that hit
/// the operator's machine were both process-wide defaults, not per-test mistakes:
/// every test that built a <c>MainViewModel</c> started the loopback API on
/// <see cref="LocalApiServer.DefaultPort"/> and, on teardown, wrote
/// <c>settings.json</c>/<c>library.json</c>/<c>library.db</c> into whatever
/// <see cref="AppPaths.Home"/> resolved to. xUnit has no "before the assembly"
/// hook that also covers a class that never opts into a fixture, so the default
/// itself has to be changed once, here, before the first test runs. Opting out of
/// this is not a per-class decision: a class that wants a home still sets
/// <c>JOCKEYBOX_HOME</c> through <see cref="HomeLease"/>, and restores it to the
/// suite home afterwards.</para>
///
/// <para><b>What it does not do.</b> It does not delete anything at exit: a failed
/// run leaves its directory for inspection, exactly like the other temp fixtures,
/// and <c>%TEMP%</c> cleanup owns it.</para>
/// </summary>
internal static class TestEnvironment
{
    /// <summary>The temp home every test resolves unless it claims its own.</summary>
    internal static string SuiteHome { get; private set; } = string.Empty;

    [ModuleInitializer]
    internal static void IsolateFromTheLiveMachine()
    {
        SuiteHome = Path.Combine(
            Path.GetTempPath(), "jb-tests", "suite-home-" + Environment.ProcessId);
        Directory.CreateDirectory(SuiteHome);

        // Roaming and local home both point at the temp root, so no store, log,
        // library, endpoint file or lease can reach %APPDATA%\JockeyBox.
        Environment.SetEnvironmentVariable(AppPaths.HomeVariable, SuiteHome);
        Environment.SetEnvironmentVariable(AppPaths.LocalHomeVariable, SuiteHome);

        // 0 = the OS picks. MainViewModel asks ApiPortOption.Resolve() for its port,
        // so this is what keeps every test server off 17890 without touching the
        // view model or a single call site.
        Environment.SetEnvironmentVariable(ApiPortOption.Variable, "0");

        // Belt to the env-var braces: even a resolved 17890 now throws instead of
        // binding, and a walk-up never strays into 17890-17900.
        LocalApiServer.RefuseOperatorPorts = true;

        // A test process must also be unable to find the live app's single-instance
        // mutex and activation event, whatever home it resolved.
        SingleInstance.NameSuffix = "-tests-" + Environment.ProcessId;
    }
}
