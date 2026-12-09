using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.ViewModels;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The Spotify tab's account/playlist fetch is a network wait, and Spotify
/// answers a rate limit with up to 20 s of Retry-After. It must run on the thread
/// pool: the UI watchdog kills a process whose dispatcher stalls, and that would
/// turn a network delay into a crash at boot.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class SpotifyBackgroundLoadTests
{
    [Fact]
    public async Task AccountLoad_StartsOffTheUiThread_AndReturnsAtOnce()
    {
        var loadRanOnUiThread = true;
        var completedBeforeItCouldRun = false;
        long elapsedMs = 0;

        var load = UiThread.Run(() =>
        {
            var uiThread = Thread.CurrentThread.ManagedThreadId;

            var watch = Stopwatch.StartNew();
            var task = SpotifyViewModel.OffUiThreadAsync(async () =>
            {
                loadRanOnUiThread = Thread.CurrentThread.ManagedThreadId == uiThread;
                await Task.Delay(300);
                return 42;
            });
            watch.Stop();

            elapsedMs = watch.ElapsedMilliseconds;
            completedBeforeItCouldRun = task.IsCompleted;
            return task;
        });

        // Awaiting (not blocking) also proves the result crosses back cleanly.
        var value = await load;

        Assert.False(loadRanOnUiThread, "the account load ran on the UI thread");
        Assert.False(completedBeforeItCouldRun, "the load ran inline, not on the pool");
        Assert.True(elapsedMs < 100, $"the call held the UI thread for {elapsedMs} ms");
        Assert.Equal(42, value);
    }
}
