using System;
using System.IO;
using System.Text.Json;
using JockeyBox.Api;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The endpoint file is the mechanism that replaced "paste the token into the
/// plugin": the app writes the port it bound and the token it requires, atomically,
/// and removes only its own file.
/// </summary>
public sealed class ApiEndpointFileTests : IDisposable
{
    private readonly string _home = Path.Combine(
        Path.GetTempPath(), "jb-endpoint-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true); } catch { }
    }

    [Fact]
    public void Publish_reports_the_bound_port_and_the_required_token()
    {
        ApiEndpointFile.Publish(28100, "tok-123", _home);

        using var document = JsonDocument.Parse(File.ReadAllText(ApiEndpointFile.PathIn(_home)));
        var root = document.RootElement;

        Assert.Equal(28100, root.GetProperty("port").GetInt32());
        Assert.Equal("tok-123", root.GetProperty("token").GetString());
        Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("startedUtc").GetString()));
    }

    [Fact]
    public void A_tokenless_app_publishes_an_empty_token_not_a_stale_one()
    {
        ApiEndpointFile.Publish(17890, null, _home);

        using var document = JsonDocument.Parse(File.ReadAllText(ApiEndpointFile.PathIn(_home)));
        Assert.Equal(string.Empty, document.RootElement.GetProperty("token").GetString());
    }

    [Fact]
    public void Publishing_twice_leaves_no_temp_file_behind()
    {
        ApiEndpointFile.Publish(28100, "first", _home);
        ApiEndpointFile.Publish(28101, "second", _home);

        string[] files = Directory.GetFiles(_home);

        Assert.Equal(new[] { ApiEndpointFile.PathIn(_home) }, files);
        using var document = JsonDocument.Parse(File.ReadAllText(ApiEndpointFile.PathIn(_home)));
        Assert.Equal(28101, document.RootElement.GetProperty("port").GetInt32());
    }

    [Fact]
    public void The_file_is_readable_by_this_user_only_off_windows()
    {
        ApiEndpointFile.Publish(28100, "secret", _home);

        if (OperatingSystem.IsWindows()) return;    // %APPDATA% is already user-private

        UnixFileMode mode = File.GetUnixFileMode(ApiEndpointFile.PathIn(_home));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    [Fact]
    public void Remove_deletes_this_process_file_and_a_missing_file_is_fine()
    {
        ApiEndpointFile.Publish(28100, "secret", _home);
        ApiEndpointFile.Remove(_home, 28100);
        Assert.False(File.Exists(ApiEndpointFile.PathIn(_home)));

        ApiEndpointFile.Remove(_home, 28100);    // idempotent
    }

    [Fact]
    public void Remove_leaves_a_second_server_of_the_same_process_alone()
    {
        ApiEndpointFile.Publish(28101, "other", _home);

        ApiEndpointFile.Remove(_home, 28100);

        Assert.True(File.Exists(ApiEndpointFile.PathIn(_home)),
            "another server in this process published that file");
    }

    [Fact]
    public void Remove_leaves_another_process_file_alone()
    {
        string path = ApiEndpointFile.PathIn(_home);
        Directory.CreateDirectory(_home);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            port = 17890,
            token = "other",
            pid = Environment.ProcessId + 1,
        }));

        ApiEndpointFile.Remove(_home, 17890);

        Assert.True(File.Exists(path), "a stale file from a dead pid is the next start's to overwrite");
    }

    [Fact]
    public void The_staging_file_is_born_owner_only_off_windows()
    {
        if (OperatingSystem.IsWindows()) return;    // handle ACLs follow the profile

        Directory.CreateDirectory(_home);
        string temp = Path.Combine(_home, "staging.tmp");

        using (var stream = ApiEndpointFile.OpenTemp(temp))
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(temp));
        }
    }
}
