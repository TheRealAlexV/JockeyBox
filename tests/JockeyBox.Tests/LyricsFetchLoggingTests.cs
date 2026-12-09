using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Playback;
using JockeyBox.Settings;
using JockeyBox.Tools;
using JockeyBox.ViewModels;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// A lyric lookup used to fail in complete silence: the state reset sat outside
/// the try, the cancellation catch was empty and the catch-all only wrote a
/// status string, so a deck load that never fetched was indistinguishable from a
/// healthy one. These tests pin the four lines that make a fetch observable -
/// start, ok, miss and cancelled - plus the deck-load line that answers "was a
/// track even played?".
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class LyricsFetchLoggingTests
{
    [Fact]
    public async Task ThrownProviderException_LogsErrorWithTrackAndExceptionType()
    {
        var (vm, cache) = NewVm(new ThrowingProvider());
        try
        {
            using var log = new LogCapture();
            var track = Track("throw/one", "The Artist", "The Song");

            var task = UiThread.Run(() => (Task)Invoke(vm, "FetchLyricsAsync", track, null)!);
            await task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains(log.Lines, line =>
                line.Contains("[ERROR]")
                && line.Contains("The Artist - The Song")
                && line.Contains(nameof(InvalidOperationException)));
        }
        finally
        {
            DisposeVm(vm);
            TryDelete(cache);
        }
    }

    [Fact]
    public async Task Cancellation_LogsCancelled_NotMiss()
    {
        var blocking = new BlockingProvider();
        var (vm, cache) = NewVm(blocking);
        try
        {
            using var log = new LogCapture();
            var slow = Track("slow", "The Artist", "Blocked");
            var quick = Track("quick", "The Artist", "Quick");

            var slowTask = UiThread.Run(() => (Task)Invoke(vm, "FetchLyricsAsync", slow, null)!);
            // The second fetch cancels the first token, the way a deck load
            // supersedes the fetch still in flight.
            var quickTask = UiThread.Run(() => (Task)Invoke(vm, "FetchLyricsAsync", quick, null)!);

            await quickTask.WaitAsync(TimeSpan.FromSeconds(10));
            await slowTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains(log.Lines, line => line.Contains("lyrics: fetch cancelled The Artist - Blocked"));
            Assert.DoesNotContain(log.Lines, line => line.Contains("lyrics: miss The Artist - Blocked"));
        }
        finally
        {
            DisposeVm(vm);
            TryDelete(cache);
        }
    }

    [Fact]
    public async Task Success_LogsSourceLineCountAndDuration()
    {
        var (vm, cache) = NewVm(new FixedProvider(SyncedDocument()));
        try
        {
            using var log = new LogCapture();
            var track = Track("ok/one", "The Artist", "The Song");

            var task = UiThread.Run(() => (Task)Invoke(vm, "FetchLyricsAsync", track, null)!);
            await task.WaitAsync(TimeSpan.FromSeconds(10));

            var line = Assert.Single(log.Lines.Where(l => l.Contains("lyrics: fetch ok The Artist - The Song")));
            Assert.Contains("via fake", line);
            Assert.Contains("2 lines", line);
            Assert.Contains("3 word-timed", line);
            Assert.Matches(@"in \d+ ms", line);
        }
        finally
        {
            DisposeVm(vm);
            TryDelete(cache);
        }
    }

    [Fact]
    public async Task ProviderReturnsNothing_LogsMissAtInfo()
    {
        var (vm, cache) = NewVm(new FixedProvider(null));
        try
        {
            using var log = new LogCapture();
            var track = Track("miss/one", "The Artist", "The Song");

            var task = UiThread.Run(() => (Task)Invoke(vm, "FetchLyricsAsync", track, null)!);
            await task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains(log.Lines, line =>
                line.Contains("[INFO ]") && line.Contains("lyrics: miss The Artist - The Song"));
        }
        finally
        {
            DisposeVm(vm);
            TryDelete(cache);
        }
    }

    [Fact]
    public void LoadTrack_WritesDeckLoadLine()
    {
        string music = TestAudio.WriteConstantWav(0.20f);
        var (vm, cache) = NewVm(new FixedProvider(null));
        try
        {
            using var log = new LogCapture();
            var track = Track("deck/one", "The Artist", "The Song", music);

            UiThread.Run(() => Invoke(vm, "LoadTrack", track, false, (PlaybackDeck?)null, true));
            WaitFor(vm, () => log.Lines.Any(line => line.Contains($": load {music}")));

            Assert.Contains(log.Lines, line => line.Contains($"[INFO ] deck ") && line.Contains($": load {music}"));
        }
        finally
        {
            DisposeVm(vm);
            TestAudio.TryDelete(music);
            TryDelete(cache);
        }
    }

    // ---- helpers ------------------------------------------------------------

    private sealed class LogCapture : IDisposable
    {
        private readonly List<string> _lines = new();
        private readonly object _gate = new();

        public LogCapture() => Log.LineWritten += OnLine;

        public IReadOnlyList<string> Lines
        {
            get { lock (_gate) return _lines.ToList(); }
        }

        private void OnLine(string line)
        {
            lock (_gate) _lines.Add(line);
        }

        public void Dispose() => Log.LineWritten -= OnLine;
    }

    private sealed class FixedProvider : ILyricsProvider
    {
        private readonly LyricsDocument? _document;
        public FixedProvider(LyricsDocument? document) => _document = document;

        public string Id => "fake";
        public string Name => "Fake Provider";

        public Task<LyricsDocument?> GetLyricsAsync(TrackEntry track, CancellationToken ct)
            => Task.FromResult(_document);
    }

    private sealed class ThrowingProvider : ILyricsProvider
    {
        public string Id => "fake";
        public string Name => "Fake Provider";

        public Task<LyricsDocument?> GetLyricsAsync(TrackEntry track, CancellationToken ct)
            => throw new InvalidOperationException("provider blew up");
    }

    /// <summary>Blocks on the "Blocked" track until its token is cancelled.</summary>
    private sealed class BlockingProvider : ILyricsProvider
    {
        public string Id => "fake";
        public string Name => "Fake Provider";

        public async Task<LyricsDocument?> GetLyricsAsync(TrackEntry track, CancellationToken ct)
        {
            if (track.Title == "Blocked")
                await Task.Delay(Timeout.Infinite, ct);
            return SyncedDocument();
        }
    }

    private static LyricsDocument SyncedDocument() => new()
    {
        Synced = true,
        Source = "Fake Provider",
        SourceId = "fake",
        Lines = new List<LyricLine>
        {
            new(TimeSpan.Zero, "one two three")
            {
                Words = new List<LyricWord>
                {
                    new(TimeSpan.Zero, TimeSpan.FromMilliseconds(100), "one", false),
                    new(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), "two", false),
                    new(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300), "three", false),
                },
            },
            new(TimeSpan.FromMilliseconds(1000), "four"),
        },
    };

    private static TrackEntry Track(string key, string artist, string title, string? music = null) => new()
    {
        RelativeKey = key,
        RelativePath = music ?? key,
        Title = title,
        Artist = artist,
        MusicPath = music,
    };

    private static (MainViewModel Vm, string Cache) NewVm(ILyricsProvider provider)
    {
        var vm = UiThread.Run(() => new MainViewModel());
        TestAudio.PrimeOutput(vm);
        var cache = Path.Combine(Path.GetTempPath(), "jb-lyrics-logging", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(cache);
        var service = new LyricsService(new AppSettings(), cache, new ILyricsProvider[] { provider });
        typeof(MainViewModel)
            .GetField("_lyricsService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, service);
        return (vm, cache);
    }

    private static void DisposeVm(MainViewModel vm) => UiThread.Run(() => vm.Dispose());

    private static object? Invoke(MainViewModel vm, string name, params object?[] args) =>
        typeof(MainViewModel)
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, args.Length == 0 ? null : args);

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* test cleanup */ }
    }

    private static bool WaitFor(MainViewModel vm, Func<bool> until, int milliseconds = 5000)
    {
        for (int i = 0; i < milliseconds / 5; i++)
        {
            PumpDecks(vm);
            if (until()) return true;
            Thread.Sleep(5);
        }

        PumpDecks(vm);
        return until();
    }

    private static void PumpDecks(MainViewModel vm)
    {
        vm.Transport.DeckA.SetOutputAvailable(true);
        vm.Transport.DeckB.SetOutputAvailable(true);
        vm.Transport.Engine.DeckA.Commands.Drain();
        vm.Transport.Engine.DeckB.Commands.Drain();
    }
}
