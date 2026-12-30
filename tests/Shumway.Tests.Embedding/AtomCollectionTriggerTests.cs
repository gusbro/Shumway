using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-003: a collection of atoms starts by itself once the names made
/// take enough bytes, inside a query that never ends as well as between
/// queries.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class AtomCollectionTriggerTests
{
    private const string Program = @"
        :- public rec/1, retry/1, kept/2, big/1.
        name(P, N, A) :- number_codes(N, C), atom_codes(X, C), atom_concat(P, X, A).
        rec(0) :- !.
        rec(N) :- name(act_r, N, A), atom_length(A, _), M is N - 1, rec(M).
        retry(N) :- repeat, nb_getval(act_k, K), K1 is K + 1, nb_setval(act_k, K1),
            name(act_f, K1, A), atom_length(A, _), K1 >= N, !.
        kept(N, L) :- name(act_kept, N, A), nb_setval(act_g, A), assertz(act_fact(A)),
            rec(N), nb_getval(act_g, G), act_fact(F), L = [A, G, F].
        big(0) :- !.
        big(N) :- length(L, 100000), fill(L), number_codes(N, C), append(C, L, D),
            atom_codes(A, D), atom_length(A, _), M is N - 1, big(M).
        fill([]).
        fill([0'x|T]) :- fill(T).
        :- dynamic act_fact/1.
        ";

    private static void With(long threshold, bool tier1, System.Action<PrologEngine> body)
    {
        bool enabled = AtomTable.CollectionEnabled, poisoned = AtomTable.PoisonDeadIds;
        long before = AtomTable.CollectionThreshold;
        AtomTable.CollectionEnabled = true;
        AtomTable.PoisonDeadIds = true;
        AtomTable.CollectionThreshold = threshold;
        try
        {
            // The threshold holds from the next collection on.
            AtomTable.RequestCollection();
            var e = new PrologEngine { Out = new StringWriter() };
            if (!tier1) e.IlPromotion.Threshold = 0;
            e.ConsultString(Program);
            body(e);
        }
        finally
        {
            AtomTable.CollectionThreshold = before;
            AtomTable.RequestCollection();
            AtomTable.CollectionEnabled = enabled;
            AtomTable.PoisonDeadIds = poisoned;
        }
    }

    [Theory]
    [InlineData("rec(60000)", false)]
    [InlineData("rec(60000)", true)]
    [InlineData("nb_setval(act_k, 0), retry(60000)", false)]
    [InlineData("nb_setval(act_k, 0), retry(60000)", true)]
    public void OneQueryThatMakesNames_IsCollectedWhileItRuns(string goal, bool tier1)
        => With(1 << 20, tier1, e =>
        {
            if (tier1) e.Query("rec(100), nb_setval(act_k, 0), retry(100).");
            long swept = AtomTable.SweptAtoms;
            // Asked inside the query: nothing it reads comes from its end.
            var s = e.Query($"{goal}, '$act_probe'.");
            Assert.True(s.Success);
            Assert.True(ProbeSwept - swept > 40000, $"{ProbeSwept - swept} swept");
        });

    [Fact]
    public void ALongNameCountsAsWhatItTakes()
        => With(4 << 20, false, e =>
        {
            long swept = AtomTable.SweptAtoms;
            // 100 names of 200 KB: far fewer than a count of atoms would wait for.
            Assert.True(e.Query("big(100), '$act_probe'.").Success);
            Assert.True(ProbeSwept - swept > 50, $"{ProbeSwept - swept} swept");
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatTheQueryHolds_Stays(bool tier1)
        => With(1 << 20, tier1, e =>
        {
            long swept = AtomTable.SweptAtoms;
            var s = e.Query("kept(60000, [X, X, X]), atom_length(X, 13).");
            Assert.True(s.Success);
            Assert.Equal("act_kept60000", s["X"]!.ToString());
            Assert.True(AtomTable.SweptAtoms - swept > 40000);
        });

    [Fact]
    public void AToolAtWork_HoldsTheCollection()
        => With(1 << 20, false, e =>
        {
            long swept = AtomTable.SweptAtoms;
            using (AtomTable.HoldCollections())
            {
                Assert.True(e.Query("rec(20000).").Success);
                Assert.Equal(swept, AtomTable.SweptAtoms);
            }
            Assert.True(AtomTable.SweptAtoms > swept);
        });

    private static long ProbeSwept;

    static AtomCollectionTriggerTests()
        => Shumway.Builtins.BuiltinsRegistry.Register("$act_probe", 0, _ =>
        {
            ProbeSwept = AtomTable.SweptAtoms;
            return true;
        });
}
