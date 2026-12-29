using System;
using System.Runtime.CompilerServices;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

public partial class ChainRepairHost
{
    [PrologPredicate("repair_req/0")]
    public static bool Repair(Activation engine)
    {
        int req = FunctorTable.Intern(AtomTable.Intern("req").Id, 1);
        ((PrologEngine)engine.Host!).RebuildEngineFidChainView(engine, req);
        return true;
    }
}

/// <summary>Laying the clauses of a dynamic predicate out again is no load of
/// its callers: a call that runs goes on in its compiled code.</summary>
public sealed class ChainRepairIsNoLoadTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void ACallThatRuns_GoesOnAfterEachRepair(int ilThreshold)
    {
        var e = new PrologEngine();
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.Threshold = ilThreshold;
        e.RegisterPredicates(new ChainRepairHost());
        e.ConsultString("""
            :- dynamic req/1.
            db(N, S) :- assertz(req(N)), repair_req, findall(X, req(X), L), sum_list(L, S), retractall(req(_)).
            """);
        for (int i = 0; i < 6; i++) Assert.Equal("7", e.Query("db(7, S).")["S"]!.ToString());
        // Set up before a repair by another query, and run after it: its own
        // repair finds the entry that one left behind.
        var before = e.QueryAll("db(8, S).").GetEnumerator();
        Assert.Equal("7", e.Query("db(7, S).")["S"]!.ToString());
        Assert.True(before.MoveNext());
        Assert.Equal("8", before.Current["S"]!.ToString());
        before.Dispose();
        Assert.False(e.Query("req(_).").Success);
        Assert.Equal(0, e.StaticEntriesRedirected);
    }

    [Fact]
    public void ARequest_IsNotToldAboutALoadItDidNotMeet()
    {
        var e = new PrologEngine();
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString("""
            :- dynamic req/1.
            db(N, S) :- assertz(req(N)), findall(X, req(X), L), sum_list(L, S), retractall(req(_)).
            work(N, S) :- numlist(1, N, L), sum_list(L, S).
            """);
        void Db(int times)
        {
            for (int i = 0; i < times; i++) Assert.Equal("7", e.Query("db(7, S).")["S"]!.ToString());
        }
        Db(21);
        SetUpAndDrop(e);
        Collect();
        Db(3);
        e.ConsultString("extra(1).");
        var open = e.QueryAll("member(X, [1, 2, 3]), Y = X.").GetEnumerator();
        open.MoveNext();
        SetUpAndDrop(e);
        Db(2);
        Collect();
        Db(6);
        GC.KeepAlive(open);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetUpAndDrop(PrologEngine e) => _ = e.QueryAll("work(3, S).");

    private static void Collect() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
}
