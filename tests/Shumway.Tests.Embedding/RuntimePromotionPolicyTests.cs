using System;
using System.IO;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-061: a predicate promoted at run time is compiled when its
/// calls have paid for the compile, as a bundle's code is taken. The first
/// bytes of IL are free past the threshold; past them a predicate waits, and
/// its calls are counted by its address.</summary>
public sealed class RuntimePromotionPolicyTests
{
    static RuntimePromotionPolicyTests()
        => BuiltinsRegistry.Register("$waiting_ticks", 1, a => a.UnifyRegisterWithCell(0,
            Cell.Int(((PrologEngine)a.Host!).IlPromotion.WaitingTicks)));

    private const string Program = @"
        p(_).
        loop(0) :- !.
        loop(N) :- p(N), N1 is N - 1, loop(N1).
        :- dynamic(q/1).
        qq(0) :- !.
        qq(N) :- q(N), N1 is N - 1, qq(N1).
        ";

    // A static predicate of user's is linked under its module's name.
    private static int UserFid(string name, int arity)
        => ModuleQualify.Mangle(AtomTable.Intern("user", permanent: true).Id,
            AtomTable.Intern(name, permanent: true).Id, arity);

    private static PrologEngine Engine(int freeBytes, int callsPerByte)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = 32;
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.PersistedFreeBytes = freeBytes;
        e.IlPromotion.PromotionCallsPerByte = callsPerByte;
        e.ConsultString(Program);
        return e;
    }

    private static void Run(PrologEngine e, string goal) => Assert.True(e.Query(goal + ".").Success, goal);

    [Fact]
    public void TheDefault_IsFourCallsPerByte()
    {
        Assert.Equal(4, IlPromotionStore.ReadPromotionCallsPerByte(null));
        Assert.Equal(4, IlPromotionStore.ReadPromotionCallsPerByte("32"));
        Assert.Equal(9, IlPromotionStore.ReadPromotionCallsPerByte("32,9"));
        Assert.Equal(0, IlPromotionStore.ReadPromotionCallsPerByte(",0"));
        Assert.Equal(4, IlPromotionStore.ReadPromotionCallsPerByte("32,x"));
        Assert.Equal(32, IlPromotionStore.ReadPromotionThreshold("32,9"));
        Assert.Equal(0, IlPromotionStore.ReadPromotionThreshold("0"));
        Assert.Null(IlPromotionStore.ReadPromotionThreshold(",9"));
        Assert.Null(IlPromotionStore.ReadPromotionThreshold(null));
        // An engine of a host that sets nothing: the value this suite's
        // initializer found before it replaced it.
        if (Environment.GetEnvironmentVariable("SHUMWAY_IL_PROMOTE") is null)
            Assert.Equal(4, BundleCodeAtLoad.ProductCallsPerByte);
    }

    [Fact]
    public void PastTheFreeBytes_APredicateWaitsUntilItsCallsPayForItsCode()
    {
        var e = Engine(freeBytes: 0, callsPerByte: 8);
        int p = UserFid("p", 1);
        Run(e, "loop(100)");
        var waits = e.IlPromotion.TryGetWaiting(p);
        Assert.True(waits is not null, "p/1 does not wait past the threshold");
        Assert.Null(e.IlPromotion.TryGet(p));
        long owed = (long)waits!.Cost * 8;
        Assert.True(owed > 200, $"p/1 owes {owed} calls: the test needs more than it has made");
        Run(e, $"loop({owed / 2 - 100})");
        Assert.Null(e.IlPromotion.TryGet(p));
        Run(e, $"loop({owed / 2 + 10})");
        Assert.NotNull(e.IlPromotion.TryGet(p));
        Assert.Null(e.IlPromotion.TryGetWaiting(p));
    }

    [Fact]
    public void WithinTheFreeBytes_APredicateIsCompiledAtTheThreshold()
    {
        var e = Engine(freeBytes: 1_000_000, callsPerByte: 1_000_000);
        Run(e, "loop(100)");
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("p", 1)));
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("loop", 1)));
    }

    // a/1 reaches the threshold in the first query, b/1 in the second.
    private const string TwoPredicates = @"
        a(_).
        b(_).
        ";

    [Fact]
    public void WhatIsCompiled_SpendsTheFreeBytes()
    {
        // What each is taken to cost.
        var probe = Engine(freeBytes: 0, callsPerByte: 1_000_000);
        probe.ConsultString(TwoPredicates);
        Run(probe, "forall(between(1, 100, _), a(1))");
        Run(probe, "forall(between(1, 100, _), b(1))");
        int costA = probe.IlPromotion.TryGetWaiting(UserFid("a", 1))!.Cost;
        int costB = probe.IlPromotion.TryGetWaiting(UserFid("b", 1))!.Cost;
        Assert.True(costA > 0 && costB > 0);

        // Room for either, not for both.
        var e = Engine(freeBytes: Math.Max(costA, costB), callsPerByte: 1_000_000);
        e.ConsultString(TwoPredicates);
        Run(e, "forall(between(1, 100, _), a(1))");
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("a", 1)));
        Run(e, "forall(between(1, 100, _), b(1))");
        Assert.Null(e.IlPromotion.TryGet(UserFid("b", 1)));
        Assert.NotNull(e.IlPromotion.TryGetWaiting(UserFid("b", 1)));
    }

    [Fact]
    public void AtZeroCallsPerByte_EveryPredicateIsCompiledAtTheThreshold()
    {
        var e = Engine(freeBytes: 0, callsPerByte: 0);
        Run(e, "loop(100)");
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("p", 1)));
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("loop", 1)));
    }

    [Fact]
    public void AWaitingPredicate_IsCountedByItsAddress()
    {
        const int Calls = 20000;
        var e = Engine(freeBytes: 0, callsPerByte: 1_000_000);
        long records = e.IlPromotion.WaitingRecords, ticks = e.IlPromotion.WaitingTicks;
        Run(e, $"loop({Calls})");
        long asked = e.IlPromotion.WaitingRecords - records;
        long counted = e.IlPromotion.WaitingTicks - ticks;
        Assert.True(counted >= 2 * Calls - 200, $"{counted} calls of {2 * Calls} counted by address");
        Assert.True(asked < 200, $"{asked} calls of {2 * Calls} went through the whole dispatcher");
        Assert.True(e.IlPromotion.CountFor(UserFid("p", 1)) >= Calls,
            $"{e.IlPromotion.CountFor(UserFid("p", 1))} calls of p/1 counted of {Calls}");
    }

    // loop/1 waits, p/1 has its code: every call of p/1 comes from loop/1's
    // bytecode, and counts for loop/1 by the site it is made from.
    [Fact]
    public void AWaitingCallerOfCompiledCode_IsCountedByItsSite()
    {
        const int Calls = 20000;
        var probe = Engine(freeBytes: 0, callsPerByte: 1_000_000);
        Run(probe, "loop(100)");
        int costP = probe.IlPromotion.TryGetWaiting(UserFid("p", 1))!.Cost;

        var e = Engine(freeBytes: costP, callsPerByte: 1_000_000);
        Run(e, "loop(100)");
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("p", 1)));
        Assert.NotNull(e.IlPromotion.TryGetWaiting(UserFid("loop", 1)));
        long records = e.IlPromotion.WaitingRecords, ticks = e.IlPromotion.WaitingTicks;
        Run(e, $"loop({Calls})");
        long asked = e.IlPromotion.WaitingRecords - records;
        long counted = e.IlPromotion.WaitingTicks - ticks;
        Assert.True(counted >= 2 * Calls - 200, $"{counted} calls counted for loop/1 of {2 * Calls}");
        Assert.True(asked < 200, $"{asked} calls went through the whole dispatcher");
    }

    // The clause asserted after the compile calls p/1 from a site nothing has
    // patched, in the query that has p/1 waiting by its address.
    [Fact]
    public void AWaitingPredicateCompiledSomeOtherWay_StopsWaiting()
    {
        var e = Engine(freeBytes: 0, callsPerByte: 1_000_000);
        var r = e.Query("loop(100), compile_all, assertz((q(X) :- p(X))), '$waiting_ticks'(T), qq(1000).");
        Assert.True(r.Success);
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("p", 1)));
        Assert.Equal(0, e.IlPromotion.WaitingTicks - long.Parse(r.Bindings["T"].ToString()!));
        Assert.Null(e.IlPromotion.TryGetWaiting(UserFid("p", 1)));
    }

    [Fact]
    public void AWaitingDynamicPredicate_IsMeasuredOnce()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        // The snapshot of a predicate of facts is the subject: with the fact
        // tables on, its dispatch answers from the table and compiles none.
        e.FactTables = false;
        e.IlPromotion.Threshold = 32;
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.PersistedFreeBytes = 0;
        e.IlPromotion.PromotionCallsPerByte = 1_000_000;
        e.ConsultString(@"
            :- dynamic(d/2).
            d(1, a). d(2, b). d(3, c). d(4, d). d(5, e). d(6, f).
            ");
        int snapshots = 0;
        var build = e.IlPromotion.DynamicSnapshotProvider!;
        e.IlPromotion.DynamicSnapshotProvider = fid => { snapshots++; return build(fid); };
        // Meta-calls, which find d/2 by its name every time.
        for (int i = 0; i < 60; i++) Run(e, "G = d(3, _), call(G), H = d(4, _), call(H)");
        Assert.True(snapshots >= 1, "d/2 never came to its compile: the count below says nothing");
        Assert.True(snapshots <= 2, $"{snapshots} snapshots of d/2 built while it waits");
    }
}
