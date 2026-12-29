using System.Collections.Generic;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// Regression tests for the suspended-activation stale-append-position
/// corruption (found via a Chunk117 suite hang, 2026-07-11): an activation
/// suspended mid-enumeration shares the persistent buffer with a nested
/// query; when the nested query extends a dynamic chain in place and the
/// suspended activation then resumes and asserts too, its stale append
/// position landed on the sibling's entries — the tail patch wrote a
/// retry_me_else whose &lt;next&gt; pointed at itself, hanging every later
/// walk/dispatch of the chain. The end of the code is one for the buffer,
/// whoever appends to it, also after a load left the buffer to the queries on it;
/// tripwires + walk cycle guards make the corrupting write impossible even
/// if a new producer of the shape appears.
/// </summary>
public class SuspendedActivationAssertTests
{
    [Fact]
    public void SuspendedEnumeration_AssertsInterleavedWithNestedQuery_NoCorruption()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- dynamic k/1.
            seed(1).
            seed(2).
            seed(3).
            """);
        // A1 asserts one k/1 fact per solution and suspends between them.
        using var it = e.QueryAll("seed(X), assertz(k(X)).").GetEnumerator();
        Assert.True(it.MoveNext());              // A1: assertz(k(1)), suspended
        // A2 (nested, same shared buffer) extends the same chain.
        Assert.True(e.Query("assertz(k(10)).").Success);
        Assert.True(it.MoveNext());              // A1 resumes: assertz(k(2))
        Assert.True(e.Query("assertz(k(20)).").Success);
        Assert.True(it.MoveNext());              // A1: assertz(k(3))
        Assert.False(it.MoveNext());
        // Pre-fix this either hung the next walk (self-pointing entry) or
        // silently lost the sibling's clauses (overwritten chunks).
        Assert.True(e.Query("findall(X, k(X), L), L == [1, 10, 2, 20, 3].").Success);
        // And the chain stays extensible + walkable afterwards.
        Assert.True(e.Query("assertz(k(99)), k(99).").Success);
        Assert.Equal(6, e.QueryAll("k(X).").Count());
    }

    [Fact]
    public void SuspendedEnumeration_ManyInterleavedAsserts_ChainStaysSound()
    {
        // A static predicate calling a growing dynamic one, under deliberate
        // interleaving.
        var e = new PrologEngine();
        e.ConsultString("""
            :- dynamic d/1.
            uses(X) :- d(X).
            seed(1).
            seed(2).
            """);
        for (int i = 1; i <= 15; i++)
        {
            using var it = e.QueryAll("seed(S), assertz(d(S)).").GetEnumerator();
            Assert.True(it.MoveNext());          // suspended after one assert
            Assert.True(e.Query($"assertz(d({100 + i})).").Success);
            Assert.True(it.MoveNext());          // resumes, asserts again
            Assert.True(e.Query($"uses({100 + i}).").Success);
        }
        // 15 rounds × (2 seeds + 1 nested) = 45 clauses, all reachable.
        Assert.Equal(45, e.QueryAll("uses(X).").Count());
    }

    // A load leaves the buffer to the two queries open on it. An assert by a
    // third query makes room in it; the next one must not write there.
    [Theory]
    [InlineData("assertz(a({0})).", false)]
    [InlineData("add_a({0}).", false)]
    [InlineData("add_a({0}).", true)]
    public void AfterALoad_AnOpenQueryKeepsItsClauses(string add, bool firstEnds)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = new PrologEngine();
            e.IlPromotion.Threshold = threshold;
            e.ConsultString(":- dynamic a/1.\nadd_a(X) :- assertz(a(X)).");
            void Add(int x) => Assert.True(e.Query(string.Format(add, x)).Success);
            Add(8);
            using var one = e.QueryAll("a(X).").GetEnumerator();
            Assert.True(one.MoveNext());
            e.ConsultString("extra(1).");
            Add(8);
            Add(9);
            using var two = e.QueryAll("a(X).").GetEnumerator();
            Assert.True(two.MoveNext());
            Add(1);
            Assert.True(two.MoveNext());
            Assert.True(two.MoveNext());
            if (firstEnds) one.Dispose();
            Add(5);
            Assert.False(two.MoveNext());
            Assert.Equal(0, e.ChainViewRebuilds);
            Assert.Equal(new[] { "8", "8", "9", "1", "5" }, e.QueryAll("a(X).").Select(s => s["X"]!.ToString()!));
        }
    }

    // Asserts, retracts, loads and up to three open queries in a random order,
    // against a list for each predicate.
    [Theory]
    [InlineData(0, 40)]
    [InlineData(1, 40)]
    public void RandomChangesWithOpenQueries_GiveWhatAListGives(int threshold, int runs)
    {
        for (int seed = 0; seed < runs; seed++)
        {
            var r = new System.Random(seed);
            var e = new PrologEngine();
            e.IlPromotion.Threshold = threshold;
            e.ConsultString("""
                :- dynamic a/1, b/1.
                add_a(X) :- assertz(a(X)).
                add_b(X) :- asserta(b(X)).
                del_a(X) :- retract(a(X)), !.
                del_b(X) :- retract(b(X)), !.
                all_a(L) :- findall(X, a(X), L).
                all_b(L) :- findall(X, b(X), L).
                swap(X) :- a(X), retract(a(X)), !, assertz(a(X)).
                """);
            var a = new List<int>();
            var b = new List<int>();
            var open = new List<(IEnumerator<Solution> It, List<int> Left)>();
            for (int step = 0; step < 300; step++)
            {
                string at = $"seed {seed}, step {step}";
                int v = r.Next(12);
                switch (r.Next(12))
                {
                    case 0: case 1: a.Add(v); Assert.True(e.Query($"add_a({v}).").Success, at); break;
                    case 2: case 3: b.Insert(0, v); Assert.True(e.Query($"add_b({v}).").Success, at); break;
                    case 4: Assert.True(a.Remove(v) == e.Query($"del_a({v}).").Success, at); break;
                    case 5: Assert.True(b.Remove(v) == e.Query($"del_b({v}).").Success, at); break;
                    case 6:
                        bool had = a.Remove(v);
                        if (had) a.Add(v);
                        Assert.True(had == e.Query($"swap({v}).").Success, at);
                        break;
                    case 7: e.ConsultString($"extra{step % 3}({step})."); break;
                    case 8 when open.Count < 3:
                        bool isA = r.Next(2) == 0;
                        open.Add((e.QueryAll(isA ? "a(X)." : "b(X).").GetEnumerator(), new(isA ? a : b)));
                        Step(open.Count - 1, at);
                        break;
                    case 9 when open.Count > 0: open[0].It.Dispose(); open.RemoveAt(0); break;
                    default: if (open.Count > 0) Step(r.Next(open.Count), at); break;
                }
                if (step % 5 != 0) continue;
                Assert.True(e.Query($"all_a(L), L == [{string.Join(",", a)}].").Success, at);
                Assert.True(e.Query($"all_b(L), L == [{string.Join(",", b)}].").Success, at);
            }
            foreach (var q in open) q.It.Dispose();
            Assert.Equal(0, e.ChainViewRebuilds);

            // One answer more of an open query: the next clause there was when it began.
            void Step(int k, string at)
            {
                var (it, left) = open[k];
                bool more = it.MoveNext();
                Assert.True(more == left.Count > 0, at);
                if (more)
                {
                    Assert.True(it.Current["X"]!.ToString() == left[0].ToString(), at);
                    left.RemoveAt(0);
                    return;
                }
                it.Dispose();
                open.RemoveAt(k);
            }
        }
    }
}
