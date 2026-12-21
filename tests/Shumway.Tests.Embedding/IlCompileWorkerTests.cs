using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The process's IL compile workers. A caller that waits for its
/// compile (a synchronous promotion, a warm-up) is not queued behind the
/// background compiles every engine has asked for: the next free worker takes
/// it first. How many workers the process may run follows the processors it may
/// use. The compiles of an engine nobody holds any more are skipped.</summary>
// Exclusive: the test holds the process's workers while it queues.
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class IlCompileWorkerTests
{
    [Fact]
    public void AWaitingCallerGoesBeforeTheBackgroundQueue()
    {
        var order = new ConcurrentQueue<string>();
        var held = IlCompileWorker.Hold();
        Thread caller;
        var clock = Stopwatch.StartNew();
        const int background = 20;
        try
        {
            for (int i = 0; i < background; i++)
            {
                string name = $"background {i}";
                IlCompileWorker.RunAsync(() => { order.Enqueue(name); return null; }, (_, _) => { });
            }
            caller = new Thread(() => IlCompileWorker.RunSync(() => { order.Enqueue("waiting"); return 0; }));
            caller.Start();
            while (IlCompileWorker.WaitingCallers == 0)
            {
                Assert.True(clock.ElapsedMilliseconds < 60_000, "the waiting caller never queued");
                Thread.Sleep(1);
            }
            Assert.Empty(order);
            // One worker free: what it takes first is the waiting caller's item.
            held.ReleaseOne();
            Assert.True(caller.Join(60_000), "the waiting caller did not return");
        }
        finally { held.Dispose(); }

        while (order.Count < background + 1)
        {
            Assert.True(clock.ElapsedMilliseconds < 120_000, "the background queue did not drain");
            Thread.Sleep(1);
        }
        var ran = order.ToArray();
        Assert.Equal("waiting", ran[0]);
        var expected = new List<string>();
        for (int i = 0; i < background; i++) expected.Add($"background {i}");
        Assert.Equal(expected.OrderBy(s => s, StringComparer.Ordinal),
            ran.Skip(1).OrderBy(s => s, StringComparer.Ordinal));
    }

    // ---- an engine nobody holds ----

    private const int Queued = 6;

    // Each p_i promotes alone: called through call/3, none is a member of
    // another's region.
    private static string DroppedProgram()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < Queued; i++) sb.Append($"p{i}(X, Y) :- Y is X + {i}.\n");
        sb.Append("go(L) :- findall(Y, (member(P, [");
        for (int i = 0; i < Queued; i++) sb.Append(i == 0 ? "" : ", ").Append($"p{i}");
        sb.Append("]), call(P, 1, Y)), L).\n");
        return sb.ToString();
    }

    private const string Colors = ":- public color/1.\ncolor(red).\ncolor(green).\ncolor(blue).\ncolor(yellow).\n";

    private static PrologEngine Dropped(string program)
    {
        var e = new PrologEngine();
        e.ConsultString(program);
        return e;
    }

    private static bool Collected(WeakReference engine)
    {
        for (int i = 0; i < 5 && engine.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        return !engine.IsAlive;
    }

    // Behind what was queued before: the low queue waits for the other.
    private static void Drain()
    {
        using var drained = new ManualResetEventSlim(false);
        IlCompileWorker.RunAsync(() => null, (_, _) => drained.Set(), lowPriority: true);
        Assert.True(drained.Wait(60_000), IlCompileWorker.Describe());
    }

    // In methods of their own: nothing of the engine outlives the call but
    // what the workers hold.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference QueueCompilesAndDrop()
    {
        var e = Dropped(DroppedProgram());
        e.IlPromotion.Threshold = 1;
        Assert.True(e.Query("go(L).").Success);
        Assert.True(e.IlPromotion.HasPendingPromotions, "no compile was queued");
        return new WeakReference(e);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference CompileAndDrop()
    {
        var e = Dropped(DroppedProgram());
        e.IlPromotion.Threshold = 1;
        Assert.True(e.Query("go(L).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.PromotedCount > 0, "nothing was compiled");
        return new WeakReference(e);
    }

    // The profiled recompile of color/1 queued, the workers held.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference QueueProfiledCompileAndDrop(out int profileKey, out IlCompileWorker.Held held)
    {
        var e = Dropped(Colors);
        int fid = Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern("color", permanent: true).Id, 1);
        e.IlPromotion.Threshold = 1;
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.PgoSampleThreshold = 4;
        Assert.True(e.Query("color(red).").Success);
        profileKey = e.IlPromotion.ProfileKeyOf(fid);
        Assert.True(profileKey >= 0, "color/1 was not compiled with a profile");
        e.IlPromotion.BackgroundCompilation = true;
        held = IlCompileWorker.Hold();
        for (int i = 0; i < 16 && e.IlPromotion.IsPgoInstrumented(fid); i++)
            Assert.True(e.Query("color(blue).").Success);
        Assert.False(e.IlPromotion.IsPgoInstrumented(fid), "the profiled recompile was not queued");
        Assert.NotNull(Shumway.Compiler.Il.IlProfileCounters.Get(profileKey));
        return new WeakReference(e);
    }

    // The engine that links a program first: the process keeps the link, for
    // the next engine that loads the same program.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference LinkFirstAndDrop()
    {
        var e = Dropped(":- public probe/1.\nprobe(X) :- X = f(\"text\", 1.5, 123456789012345678901234567890).\n");
        e.IlPromotion.Threshold = 0;
        Assert.True(e.Query("probe(X).").Success);
        Assert.False(e.LastStaticLinkWasSharedHit, "another engine linked the program");
        return new WeakReference(e);
    }

    // A compile fails one way, whichever mode asked for it: what the work
    // threw, whatever it is, goes to the caller that waits as it goes to a
    // background item's completion, and the worker runs the next item.
    [Fact]
    public void WhatACompileThrows_GoesToTheCallerThatWaitsAsToACompletion()
    {
        var thrown = new InvalidOperationException("not a limit of the JIT");
        object? result = IlCompileWorker.TryRunSync<object?>(() => throw thrown, out var waited);
        Assert.Null(result);
        Assert.Same(thrown, waited);
        Assert.Same(thrown, Assert.Throws<InvalidOperationException>(
            () => IlCompileWorker.RunSync<object?>(() => throw thrown)));

        Exception? completed = null;
        using var done = new ManualResetEventSlim(false);
        IlCompileWorker.RunAsync(() => throw thrown, (_, error) => { completed = error; done.Set(); });
        Assert.True(done.Wait(60_000), "the background item did not complete");
        Assert.Same(thrown, completed);
        Assert.Equal(7, IlCompileWorker.RunSync(() => 7));
    }

    [Fact]
    public void AnEngineThatLinkedAProgram_GoesWhenDropped()
        => Assert.True(Collected(LinkFirstAndDrop()), "the program's link keeps the engine that made it");

    [Fact]
    public void TheCompilesOfADroppedEngine_AreSkipped()
    {
        long before = IlCompileWorker.Dropped;
        var held = IlCompileWorker.Hold();
        try
        {
            Assert.True(Collected(QueueCompilesAndDrop()), "the queued compiles keep the engine");
        }
        finally { held.Dispose(); }
        Drain();
        Assert.True(IlCompileWorker.Dropped - before >= Queued,
            $"{IlCompileWorker.Dropped - before} skipped: {IlCompileWorker.Describe()}");
    }

    [Fact]
    public void AWorkerWaitingForWork_HoldsNoEngine()
    {
        var engine = CompileAndDrop();
        Drain();
        Assert.True(Collected(engine), "an idle worker keeps the engine it compiled for");
    }

    // The counters of a profile are the process's: the recompile releases
    // them, and so does skipping it.
    [Fact]
    public void AProfiledCompileSkipped_ReleasesItsCounters()
    {
        IlCompileWorker.Held? held = null;
        int profileKey;
        try
        {
            var engine = QueueProfiledCompileAndDrop(out profileKey, out held);
            Assert.True(Collected(engine), "the queued compile keeps the engine");
        }
        finally { held?.Dispose(); }
        Drain();
        Assert.Null(Shumway.Compiler.Il.IlProfileCounters.Get(profileKey));
    }

    [Theory]
    [InlineData(1, null, 1)]
    [InlineData(2, null, 1)]
    [InlineData(3, null, 1)]
    [InlineData(4, null, 2)]
    [InlineData(6, null, 3)]
    [InlineData(8, null, 4)]
    [InlineData(16, null, 4)]
    [InlineData(64, null, 4)]
    [InlineData(8, "3", 3)]
    [InlineData(2, "6", 6)]
    [InlineData(8, "0", 4)]
    [InlineData(8, "x", 4)]
    public void TheWorkersFollowTheProcessorsOrTheSetting(int processors, string? setting, int workers)
        => Assert.Equal(workers, IlCompileWorker.WorkersFor(processors, setting));
}
