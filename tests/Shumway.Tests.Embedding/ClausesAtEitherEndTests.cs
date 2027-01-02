using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A clause added or removed at either end of a dynamic predicate
/// moves none of the others: a stack kept with asserta and a queue drained
/// from its head cost the same whatever they hold.</summary>
public sealed class ClausesAtEitherEndTests
{
    private const string Program = @"
        :- dynamic(q/1).
        fill(0) :- !.
        fill(N) :- assertz(q(N)), M is N - 1, fill(M).
        front(0) :- !.
        front(N) :- asserta(q(N)), M is N - 1, front(M).
        stack(0) :- !.
        stack(N) :- asserta(q(top)), retract(q(top)), M is N - 1, stack(M).
        pop_any(0) :- !.
        pop_any(N) :- asserta(q(top)), retract(q(X)), !, X == top, M is N - 1, pop_any(M).
        queue(0) :- !.
        queue(N) :- assertz(q(N)), retract(q(_)), !, M is N - 1, queue(M).
        last(0) :- !.
        last(N) :- assertz(q(end)), retract(q(end)), M is N - 1, last(M).
        sum(S) :- findall(X, q(X), L), length(L, S).
        ";

    private static PrologEngine Engine(int threshold)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = threshold;
        e.ConsultString(Program);
        return e;
    }

    /// <summary>No tombstone is left behind, so nothing compacts and no retract
    /// walks the places of the ones before it.</summary>
    [Theory]
    [InlineData(0, "stack")]
    [InlineData(1, "stack")]
    [InlineData(0, "pop_any")]
    [InlineData(1, "pop_any")]
    [InlineData(0, "queue")]
    [InlineData(1, "queue")]
    [InlineData(0, "last")]
    public void AStackOrAQueueLeavesNoEmptySlot(int threshold, string loop)
    {
        var e = Engine(threshold);
        Assert.True(e.Query("fill(500).").Success);
        // The index of the first argument follows.
        Assert.True(e.Query("retract(q(250)), assertz(q(250)).").Success);
        long compactions = e.ClauseSlotCompactions;
        Assert.True(e.Query($"{loop}(2000), sum(500).").Success);
        // One: the slot of q(250), in the middle.
        Assert.True(e.ClauseSlotCompactions - compactions <= 1, $"{e.ClauseSlotCompactions - compactions} compactions");
        Assert.Equal(0, e.ClauseIndexRebuilds);
        Assert.True(e.Query(loop == "queue" ? "q(1), q(500), \\+ q(501)." : "q(1), q(500), \\+ q(top), \\+ q(end).").Success);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ClausesAddedAtTheFrontAnswerInOrder(int threshold)
    {
        var e = Engine(threshold);
        Assert.True(e.Query("front(300), findall(X, q(X), L), numlist(1, 300, L).").Success);
        // By key, with an index built before and after the front clauses.
        Assert.True(e.Query("retract(q(150)), asserta(q(150)), asserta(q(a)), q(150), retract(q(150)), \\+ q(150).").Success);
        Assert.True(e.Query("findall(X, q(X), [a, 1, 2|T]), length(T, 297).").Success);
    }

    /// <summary>A retract half way through its clauses keeps its place while
    /// others take clauses from both ends and add them.</summary>
    [Theory]
    [InlineData("retract(q(X)), ( X == 3 -> asserta(q(0)), assertz(q(9)) ; true )", "[1,2,3,4,5,6]", "[0,9]")]
    [InlineData("retract(q(X)), ( X == 1 -> retract(q(2)) ; true ), X \\== 2", "[1,3,4,5,6]", "[]")]
    [InlineData("retract(q(X)), asserta(q(0)), once(retract(q(_)))", "[1,2,3,4,5,6]", "[]")]
    [InlineData("member(X, [1,6,2,5]), retract(q(X))", "[1,6,2,5]", "[3,4]")]
    [InlineData("clause(q(X), true), ( X == 2 -> retract(q(1)), retract(q(2)) ; true )", "[1,2,3,4,5,6]", "[3,4,5,6]")]
    public void AnEnumerationKeepsItsPlace(string goal, string solutions, string left)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = Engine(threshold);
            Assert.True(e.Query("forall(member(X, [1,2,3,4,5,6]), assertz(q(X))).").Success);
            Assert.True(e.Query($"findall(X, ({goal}), L), L == {solutions}.").Success, $"solutions of {goal}");
            Assert.True(e.Query($"findall(X, q(X), L), L == {left}.").Success, $"left by {goal}");
        }
    }

    [Fact]
    public void TheListIsAListWithRoomAtBothEnds()
    {
        var random = new System.Random(20270101);
        for (int run = 0; run < 60; run++)
        {
            var model = new List<long>();
            var list = new TwoEndedList<long>();
            for (int step = 0; step < 600; step++)
            {
                int n = model.Count == 0 ? 0 : random.Next(model.Count + 1) / 4;
                switch (random.Next(run % 3 == 0 ? 9 : 6))
                {
                    case 0: case 1: model.Add(step); list.Add(step); break;
                    case 2: case 3: model.Insert(0, step); list.AddFirst(step); break;
                    case 4: model.RemoveRange(0, n); list.RemoveFirst(n); break;
                    case 5: model.RemoveRange(model.Count - n, n); list.RemoveLast(n); break;
                    case 6: { int at = random.Next(model.Count + 1); model.Insert(at, step); list.Insert(at, step); break; }
                    case 7 when model.Count > 0: { int at = random.Next(model.Count); model.RemoveAt(at); list.RemoveAt(at); break; }
                    case 8 when random.Next(40) == 0: model.Clear(); list.Clear(); break;
                }
                Assert.Equal(model.Count, list.Count);
            }
            Assert.Equal(model, list.ToArray());
            Assert.Equal(model, list);
        }
    }

    [Fact]
    public void TheCountOfEmptySlotsFollowsEveryMove()
    {
        var random = new System.Random(4);
        for (int run = 0; run < 60; run++)
        {
            var model = new List<Clause>();
            var list = new ClauseList();
            for (int step = 0; step < 400; step++)
            {
                switch (random.Next(7))
                {
                    case 0: case 1: { var c = Clause.From(new AtomTerm("a")); model.Add(c); list.Add(c); break; }
                    case 2: case 3: { var c = Clause.From(new AtomTerm("b")); model.Insert(0, c); list.AddFirst(c); break; }
                    case 4:
                    case 5:
                        if (model.Count == 0) break;
                        int at = random.Next(model.Count);
                        if (ReferenceEquals(model[at], DynamicClauseStore.Tombstone)) break;
                        model[at] = DynamicClauseStore.Tombstone;
                        list.Bury(at);
                        break;
                    default:
                        if (random.Next(4) == 0)
                        {
                            model.RemoveAll(c => ReferenceEquals(c, DynamicClauseStore.Tombstone));
                            list.Compact();
                            break;
                        }
                        var (first, last) = list.EmptyEnds();
                        list.DropEnds(first, last);
                        while (model.Count > 0 && ReferenceEquals(model[0], DynamicClauseStore.Tombstone)) model.RemoveAt(0);
                        while (model.Count > 0 && ReferenceEquals(model[^1], DynamicClauseStore.Tombstone)) model.RemoveAt(model.Count - 1);
                        break;
                }
                Assert.Equal(model.Count, list.Count);
                int before = 0;
                for (int i = 0; i < model.Count; i++)
                {
                    Assert.Same(model[i], list[i]);
                    Assert.Equal(before, list.TombstonesBefore(i));
                    if (ReferenceEquals(model[i], DynamicClauseStore.Tombstone)) before++;
                }
                Assert.Equal(before, list.TombstonesBefore(model.Count));
                Assert.Equal(before, list.Tombstones);
            }
        }
    }
}
