using System.Linq;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

// ADR-023 — a read-hot, mutation-cold `:- dynamic` predicate is promoted to
// Tier-1 IL as a snapshot of its visible clauses; any mutation evicts the
// snapshot (back to the in-place-patched Tier-0 bytecode); past the churn limit it
// is pinned to Tier 0. The logical update view (ADR-015) is preserved.
public sealed class DynamicIlPromotionTests
{
    private static int Fid(string name, int arity) =>
        FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    private static PrologEngine Activation(string program, int threshold = 1)
    {
        var e = new PrologEngine();
        // The snapshot of a predicate of facts is the subject: with the fact
        // tables on, its dispatch answers from the table and compiles none.
        e.FactTables = false;
        e.IlPromotion.Threshold = threshold;
        // Deterministic promotion: with the background worker, whether a
        // delegate is installed by the time a mutation evicts depends on
        // compile timing — and EvictDelegate counts churn only when a delegate
        // was actually present. Under a cold JIT (standalone run) or CPU
        // contention (parallel gate) the install could miss the round, the
        // eviction went uncounted, and the churn-pin assertions flaked.
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(program);
        return e;
    }

    [Fact]
    public void ReadHotDynamic_PromotesToIl_AndRunsCorrectly()
    {
        var e = Activation("""
            :- dynamic color/1.
            color(red).
            color(green).
            color(blue).
            """);
        int fid = Fid("color", 1);

        for (int i = 0; i < 5; i++)
            Assert.True(e.Query("color(green).").Success);

        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));                 // promoted as a snapshot
        Assert.True(e.Query("findall(X, color(X), L), length(L, N), N == 3.").Success);
        Assert.False(e.Query("color(yellow).").Success);
    }

    [Fact]
    public void Mutation_EvictsSnapshot_AndReflectsNewState()
    {
        var e = Activation("""
            :- dynamic color/1.
            color(red).
            color(green).
            color(blue).
            """);
        int fid = Fid("color", 1);

        for (int i = 0; i < 5; i++) Assert.True(e.Query("color(green).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));

        Assert.True(e.Query("assertz(color(yellow)).").Success);    // mutation
        Assert.False(e.IlPromotion.IsPromoted(fid));               // snapshot evicted

        // Tier-0 bytecode (patched in place) reflects the new clause.
        Assert.True(e.Query("color(yellow).").Success);
        Assert.True(e.Query("findall(X, color(X), L), length(L, N), N == 4.").Success);

        // Re-warms and re-promotes the new snapshot.
        for (int i = 0; i < 5; i++) Assert.True(e.Query("color(yellow).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));
    }

    // The stamp tells a dispatcher that what it holds by address is stale:
    // it clears all of it, and asks again for every predicate it calls.
    [Fact]
    public void Mutation_OfAPredicateWithNoCompiledCode_LeavesTheEvictionStamp()
    {
        var e = Activation("""
            :- dynamic seen/1.
            seen(0).
            note(0) :- !.
            note(N) :- assertz(seen(N)), retract(seen(N)), M is N - 1, note(M).
            """, threshold: 1_000_000);
        int before = e.IlPromotion.EvictionStamp;

        Assert.True(e.Query("note(200).").Success);

        Assert.Equal(before, e.IlPromotion.EvictionStamp);
    }

    [Fact]
    public void Mutation_OfAPromotedPredicate_MovesTheEvictionStamp()
    {
        var e = Activation("""
            :- dynamic color/1.
            color(red).
            color(green).
            """);
        for (int i = 0; i < 5; i++) Assert.True(e.Query("color(green).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(Fid("color", 1)));
        int before = e.IlPromotion.EvictionStamp;

        Assert.True(e.Query("assertz(color(blue)).").Success);

        Assert.NotEqual(before, e.IlPromotion.EvictionStamp);
    }

    [Fact]
    public void Retract_EvictsAndReflectsRemoval()
    {
        var e = Activation("""
            :- dynamic n/1.
            n(1).
            n(2).
            n(3).
            """);
        int fid = Fid("n", 1);
        for (int i = 0; i < 5; i++) Assert.True(e.Query("n(2).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));

        Assert.True(e.Query("retract(n(2)).").Success);
        Assert.False(e.IlPromotion.IsPromoted(fid));
        Assert.False(e.Query("n(2).").Success);                    // gone
        Assert.True(e.Query("findall(X, n(X), L), L == [1, 3].").Success);
    }

    [Fact]
    public void ChurnGuard_PinsToTier0AfterRepeatedMutation()
    {
        var e = Activation("""
            :- dynamic d/1.
            d(0).
            """);
        int fid = Fid("d", 1);
        // each round: warm to promotion, then mutate to evict. Past the churn
        // limit (3) the predicate stays on Tier 0 even when hot. (Phase 33 L5:
        // the pin is expressed by the eviction count — re-armable — rather than
        // the permanent _unpromotable set; keep the read stretch below
        // ChurnRearmCalls so it stays pinned here.)
        for (int round = 0; round < 6; round++)
        {
            for (int i = 0; i < 5; i++) Assert.True(e.Query("d(0).").Success);
            Assert.True(e.Query("assertz(d(0)).").Success);
        }
        for (int i = 0; i < 10; i++) Assert.True(e.Query("d(0).").Success);
        Assert.False(e.IlPromotion.IsPromoted(fid));               // pinned to Tier 0
    }

    [Fact]
    public void ChurnGuard_RearmsAfterMutationFreeStretch()
    {
        // Phase 33 L5 — the Arity load-mutate-then-read-forever profile: a
        // predicate churn-pinned during its startup mutation phase re-arms after
        // a long mutation-free read stretch and earns IL again.
        var e = Activation("""
            :- dynamic d/1.
            d(0).
            """);
        e.IlPromotion.ChurnRearmCalls = 20;   // short streak for the test
        int fid = Fid("d", 1);
        for (int round = 0; round < 6; round++)
        {
            for (int i = 0; i < 5; i++) Assert.True(e.Query("d(0).").Success);
            Assert.True(e.Query("assertz(d(0)).").Success);
        }
        Assert.False(e.IlPromotion.IsPromoted(fid));   // pinned by churn
        // Mutation-free reads: pin re-arms after ChurnRearmCalls, then the
        // (primed) predicate re-promotes; results stay correct throughout.
        for (int i = 0; i < 60; i++) Assert.True(e.Query("d(0).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));
        Assert.True(e.Query("findall(X, d(X), L), length(L, N), N == 7.").Success);
        // A returning mutation phase evicts + one more churn re-pins quickly.
        Assert.True(e.Query("assertz(d(9)).").Success);
        Assert.False(e.IlPromotion.IsPromoted(fid));
        Assert.True(e.Query("d(9).").Success);
    }

    [Fact]
    public void DeclaredDynamicWithClauses_PrimesOnFirstCall()
    {
        // ADR-023 priming — a `:- dynamic` (or `:- visible`) predicate declared
        // with clauses promotes to its IL snapshot on the first call, even under a
        // far-away warm-up threshold (other predicates would need `threshold`
        // calls). It stays fully mutable + evictable.
        var e = new PrologEngine();
        // The snapshot of a predicate of facts is the subject: with the fact
        // tables on, its dispatch answers from the table and compiles none.
        e.FactTables = false;
        e.IlPromotion.Threshold = 1000;   // promotion on, normal warm-up far away
        e.ConsultString("""
            :- dynamic color/1.
            color(red).
            color(green).
            color(blue).
            """);
        int fid = Fid("color", 1);
        Assert.False(e.IlPromotion.IsPromoted(fid));
        Assert.True(e.Query("color(green).").Success);   // One call
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));       // primed → already IL
        // unchanged mutability: a mutation evicts the snapshot, new state is live.
        Assert.True(e.Query("assertz(color(yellow)).").Success);
        Assert.False(e.IlPromotion.IsPromoted(fid));
        Assert.True(e.Query("color(yellow).").Success);
    }

    [Fact]
    public void RuntimeOnlyDynamic_NotPrimed_WarmsNormally()
    {
        // A dynamic predicate with no source clauses (populated only by runtime
        // assertz) is not primed — under a high threshold one call won't promote it.
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1000;
        e.ConsultString(":- dynamic t/1.");
        Assert.True(e.Query("assertz(t(1)).").Success);
        int fid = Fid("t", 1);
        Assert.True(e.Query("t(1).").Success);
        Assert.False(e.IlPromotion.IsPromoted(fid));
    }

    [Fact]
    public void DynamicWithClauses_GetsBuildTimeSnapshotModule()
    {
        // ShmoCompiler bakes a static-style WAM snapshot of a dynamic predicate's
        // clauses so --dump-wam / --dump-il can show them (their clauses live in
        // DynamicSeeds, leaving the static module empty for them).
        var obj = ShmoCompiler.CompileSource(
            ":- dynamic d/1.\nd(1).\nd(2).\n", "m", ShmoBuildMode.Debug);
        Assert.NotNull(obj.DynamicSnapshotBytecode);
        var snap = CompiledModuleCodec.Decode(obj.DynamicSnapshotBytecode!);
        Assert.Contains(snap.Predicates, p => p.Arity == 1);   // d/1 snapshot present
    }

    // A predicate declared dynamic in a module keeps its source clauses in
    // the module, not in the dynamic store; its snapshot is taken from them
    // (and from what the store holds since). An assert lands in the store:
    // until the next setup the module's clauses alone would make a snapshot
    // without it, so none is taken, and a call later in the same query must
    // still find the new clause.
    [Fact]
    public void ModuleDeclaredDynamic_PromotesAndSeesAnAssertInTheSameQuery()
    {
        var e = Activation("""
            :- module(mdi, [mc/1, mcs/1]).
            :- dynamic(mc/1).
            mc(red).
            mc(green).
            mcs(L) :- findall(X, mc(X), L).
            """);
        // The module's dynamic is its own, under its mangled name (ADR-038,
        // amendment); user reaches it through the import of the export.
        int fid = Fid("mdi$mc", 1);
        for (int i = 0; i < 5; i++)
            Assert.True(e.Query("mc(green).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid), "a module's dynamic predicate was not promoted");
        Assert.True(e.Query("assertz(mc(blue)), mc(green), mc(red), mcs(L), L == [red, green, blue].").Success);
        Assert.True(e.Query("retract(mc(red)), mc(green), mcs(L), L == [green, blue].").Success);
        Assert.True(e.Query("mcs(L), L == [green, blue].").Success);
    }

    [Fact]
    public void LogicalUpdateView_HoldsThroughIlSnapshot()
    {
        // d/1 is IL-promoted; a goal that backtracks over d/1 and asserts a new
        // clause mid-iteration must still see only the snapshot as of when its goal
        // began (ADR-015) — the in-progress call finishes on the snapshot delegate;
        // the assert evicts it only for future calls.
        var e = Activation("""
            :- dynamic d/1.
            d(1).
            d(2).
            d(3).
            iter(L) :- findall(X, (d(X), (X =:= 2 -> assertz(d(99)) ; true)), L).
            """);
        int fid = Fid("d", 1);
        for (int i = 0; i < 5; i++) Assert.True(e.Query("d(2).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));                // snapshot active

        // iter sees [1,2,3] — not 99 (asserted during the iteration).
        Assert.True(e.Query("iter(L), L == [1, 2, 3].").Success);
        // but the assert did take effect for later calls.
        Assert.True(e.Query("d(99).").Success);
    }

    // A self tail call is a new call: it sees a clause its caller added,
    // though the snapshot the caller runs in does not have it.
    [Fact]
    public void SelfTailCall_AfterAMutation_SeesTheMutation()
    {
        var e = Activation(@"
            :- dynamic loop/2.
            loop(0, done).
            loop(N, R) :- N > 0, N1 is N - 1, ( N1 =:= 0, nb_getval(go, true) -> asserta(loop(0, new)) ; true ), loop(N1, R).
            ");
        int fid = Fid("loop", 2);
        for (int i = 0; i < 5; i++)
            Assert.True(e.Query("nb_setval(go, false), loop(3, R), R == done.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));

        Assert.True(e.Query("nb_setval(go, true), loop(3, R), R == new.").Success);
    }

    // The same for a call that is not the last of its clause.
    [Fact]
    public void SelfCall_AfterAMutation_SeesTheMutation()
    {
        var e = Activation(@"
            :- dynamic walk/2.
            walk(0, done).
            walk(N, R) :- N > 0, N1 is N - 1, ( N1 =:= 0, nb_getval(go, true) -> asserta(walk(0, new)) ; true ), walk(N1, R0), R = R0.
            ");
        int fid = Fid("walk", 2);
        for (int i = 0; i < 5; i++)
            Assert.True(e.Query("nb_setval(go, false), walk(3, R), R == done.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));

        Assert.True(e.Query("nb_setval(go, true), walk(3, R), R == new.").Success);
    }

    // A call that began before the mutation goes on to its next clause in
    // the snapshot, and the self tail call that clause makes is a new call.
    [Theory]
    [InlineData(@"alt(X), ( X == a, nb_getval(go, true) -> nb_setval(go, false), asserta(alt(new)), fail ; true )")]
    [InlineData(@"probe(X)")]
    public void SelfTailCall_FromAClauseResumedAfterAMutation_SeesTheMutation(string goal)
    {
        var e = Activation(@"
            :- dynamic alt/1.
            alt(a).
            alt(X) :- nb_getval(k, K), K > 0, K1 is K - 1, nb_setval(k, K1), alt(X).
            probe(X) :- alt(X), ( X == a, nb_getval(go, true) -> nb_setval(go, false), asserta(alt(new)), fail ; true ).
            ");
        int fid = Fid("alt", 1);
        for (int i = 0; i < 5; i++)
            Assert.True(e.Query("nb_setval(k, 1), nb_setval(go, false), " + goal + ", X == a.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(fid));

        Assert.True(e.Query("nb_setval(k, 1), nb_setval(go, true), " + goal + ", X == new.").Success);
    }

    // The safe points an evicted snapshot keeps due stop once nothing runs it,
    // with no other mutation to say so, in a loop that stays in its own code:
    // compiled; on Tier-0 through the dispatch loop; on Tier-0 calling itself
    // by address, as a predicate never to be compiled does.
    [Theory]
    [InlineData("compiled")]
    [InlineData("dispatched")]
    [InlineData("linked")]
    public void AnEvictedSnapshotNothingRunsAnyMore_StopsKeepingTheSafePointsDue(string loop)
    {
        const string spin = @"
            spin(0) :- !.
            spin(N) :- N1 is N - 1, spin(N1).
            ";
        var e = Activation(@"
            :- dynamic loop/2.
            loop(0, done).
            loop(N, R) :- N > 0, N1 is N - 1, ( N1 =:= 0, nb_getval(go, true) -> asserta(loop(0, new)) ; true ), loop(N1, R).
            " + (loop == "linked" ? "" : spin));
        e.RegisterPredicates<StaleSnapshotProbe>();
        // Compiled first, or nothing compiled after: an install walks the
        // stack and would clear the mark itself.
        string warm = loop == "compiled" ? ", spin(20000)" : "";
        for (int i = 0; i < 5; i++)
            Assert.True(e.Query($"nb_setval(go, false), loop(3, R), R == done{warm}.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(Fid("loop", 2)));
        if (loop != "compiled") e.IlPromotion.PromotionsSuspended = true;
        if (loop == "linked")
        {
            e.IlPromotion.MaxIlPromotionBytecodeBytes = 1;
            e.ConsultString(spin);
        }

        // ANTI-VACUITY: the snapshot was in use when the clause was added.
        Assert.True(e.Query(@"nb_setval(go, true), loop(3, _), evicted_snapshot_in_use, spin(20000), \+ evicted_snapshot_in_use.").Success);
    }
}

/// <summary><c>evicted_snapshot_in_use/0</c>: whether the activation still
/// counts an evicted snapshot of a dynamic predicate as running.</summary>
public sealed partial class StaleSnapshotProbe
{
    [PrologPredicate("evicted_snapshot_in_use/0")]
    public static bool InUse(Activation engine) => engine.StaleSnapshotReached;
}
