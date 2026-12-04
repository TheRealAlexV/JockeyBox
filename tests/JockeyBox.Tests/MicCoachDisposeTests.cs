using System;
using System.Reflection;
using System.Threading;
using JockeyBox.Audio.Coach;
using JockeyBox.Dsp.Analysis;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// <see cref="MicCoachService.Dispose"/> must never join a worker that was created but not
/// started. The worker starts lazily on the first bind, so a service that never bound has no
/// worker at all, and the create/start window is the only place a thread can exist in the
/// unstarted state. Joining that thread throws <see cref="ThreadStateException"/> from the
/// dispose path, which is what turned a deck UI test into an intermittent failure.
/// </summary>
public sealed class MicCoachDisposeTests
{
    private const int Rate = 48_000;
    private const int Block = 480;

    [Fact]
    public void Dispose_twice_without_a_worker_does_not_throw()
    {
        var service = new MicCoachService(Rate, 1, Block);

        service.Dispose();
        service.Dispose();
    }

    [Fact]
    public void Dispose_does_not_join_a_worker_that_was_never_started()
    {
        var service = new MicCoachService(Rate, 1, Block);

        // Model the crash window exactly: the thread object exists but Start() has not run.
        var created = new Thread(() => { });
        WorkerField().SetValue(service, created);

        service.Dispose();
        service.Dispose();

        Assert.Equal(ThreadState.Unstarted, created.ThreadState);
    }

    [Fact]
    public void Dispose_stops_a_started_worker_and_is_idempotent()
    {
        var service = new MicCoachService(Rate, 1, Block);
        StripAnalysis analysis = service.Bind("dev").Analysis;

        // Let the worker actually drain a block, so we know it is running before dispose.
        Assert.True(analysis.Write(Tone(), 1), "the analysis ring should accept a block");
        long deadline = Environment.TickCount64 + 2_000;
        while (!analysis.TryRead(out _) && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(10);
        }

        Assert.True(analysis.TryRead(out _), "the worker never drained the bound strip");

        var worker = (Thread?)WorkerField().GetValue(service);
        Assert.NotNull(worker);
        Assert.True(worker!.IsAlive, "the worker should be running before dispose");

        service.Dispose();
        service.Dispose();

        Assert.False(worker.IsAlive, "dispose must join the worker thread");
        Assert.Null(WorkerField().GetValue(service));
    }

    private static FieldInfo WorkerField() =>
        typeof(MicCoachService).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("MicCoachService._worker field not found");

    private static float[] Tone()
    {
        var block = new float[Block];
        for (int i = 0; i < block.Length; i++)
        {
            block[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 6000 * i / Rate));
        }

        return block;
    }
}
