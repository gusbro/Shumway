using System.IO;
using Shumway.Builtins;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The upkeep of the dynamic database does not change an answer
/// nor cost in proportion to what it leaves alone: a sweep the program asks
/// for waits while a goal walks the predicate; a clause reference goes with
/// its clause; a call to an unknown predicate reads nothing of the store;
/// and a query's setup does not pass over a large predicate for one
/// retracted clause.</summary>
public sealed class DynamicDatabaseUpkeepTests
{
    // The images of the engine's pool and the bytes of the program, as the
    // running goal finds them.
    static DynamicDatabaseUpkeepTests()
        => BuiltinsRegistry.Register("$upkeep_size", 2, static a =>
            a.UnifyRegisterWithCell(0, Shumway.Core.Cell.Int(((PrologEngine)a.Host!)._literalPools.Images.Count))
            && a.UnifyRegisterWithCell(1, Shumway.Core.Cell.Int(a.ProgramLength)));

    private static PrologEngine Engine(string program, int threshold = 0)
    {
        var engine = new PrologEngine { Error = TextWriter.Null };
        engine.IlPromotion.BackgroundCompilation = false;
        engine.IlPromotion.Threshold = threshold;
        engine.ConsultString(program);
        return engine;
    }

    // A call that began before the retract still sees the clause, and the
    // sweep must not take it out of the chain the call is walking.
    [Theory]
    [InlineData(":- dynamic p/1. p(1). p(2). p(3).", "true", "garbage_collect_clauses")]
    [InlineData(":- dynamic p/1. p(1). p(2). p(3).", "true", "garbage_collect_clauses(p/1)")]
    [InlineData(":- dynamic p/1.", "assertz(p(1)), assertz(p(2)), assertz(p(3))", "garbage_collect_clauses")]
    [InlineData(":- dynamic p/1.", "assertz(p(1)), assertz(p(2)), assertz(p(3))", "garbage_collect_clauses(p/1)")]
    public void ASweepTheProgramAsksFor_WaitsWhileAGoalWalksThePredicate(string program, string setup, string sweep)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var engine = Engine(program, threshold);
            Assert.True(engine.Query(setup + ".").Success);
            Assert.True(engine.Query(
                $"findall(X, ( p(X), ( X == 1 -> retract(p(3)), {sweep} ; true ) ), L), L == [1,2,3].").Success);
            // Once the call is over the clause is gone, and the sweep is free to run.
            Assert.True(engine.Query($"{sweep}, findall(X, p(X), L), L == [1,2].").Success);
        }
    }

    [Fact]
    public void ASweepWithNoGoalInTheChain_StillRuns()
    {
        var engine = Engine(":- dynamic q/1.");
        Assert.True(engine.Query("assertz(q(1)), assertz(q(2)), assertz(q(3)), retract(q(1)), retract(q(2)).").Success);
        long before = engine.ChainRethreadLinks;
        Assert.True(engine.Query("garbage_collect_clauses(q/1), findall(X, q(X), L), L == [3].").Success);
        Assert.True(engine.ChainRethreadLinks > before, "the sweep replayed no link");
    }

    // assertz/2 and erase/1 used as a queue: a reference is kept while its
    // clause is in the store, and no longer.
    [Fact]
    public void AClauseReference_GoesWithItsClause()
    {
        var engine = Engine(@"
            :- dynamic job/1, kept/1.
            turn(0) :- !.
            turn(N) :- assertz(job(N), R), clause(job(M), true, R), M == N, erase(R), N1 is N - 1, turn(N1).
            ");
        Assert.True(engine.Query("assertz(kept(1), R), turn(2000), clause(kept(X), true, R), X == 1.").Success);
        Assert.Equal(1, engine.ClauseRefCount);
        // An erased clause's reference names nothing, and so does one of a
        // clause a retract or an abolish took.
        Assert.True(engine.Query(
            "assertz(job(a), R), erase(R), \\+ clause(_, _, R), "
            + "assertz(job(b), S), retract(job(b)), \\+ clause(_, _, S), "
            + "assertz(job(c), T), retractall(job(_)), \\+ clause(_, _, T).").Success);
        Assert.Equal(1, engine.ClauseRefCount);
        Assert.True(engine.Query("clause(kept(_), true, R), abolish(kept/1), \\+ clause(_, _, R).").Success);
        Assert.Equal(0, engine.ClauseRefCount);
    }

    // One retract from a large predicate for each query: the setup of the
    // next query must not close up the whole slot each time.
    [Fact]
    public void AQuerysSetup_DoesNotPassOverALargePredicateForOneRetractedClause()
    {
        var engine = Engine(@"
            :- dynamic big/2.
            fill(0) :- !.
            fill(N) :- assertz(big(N, N)), N1 is N - 1, fill(N1).
            ");
        Assert.True(engine.Query("fill(4000).").Success);
        long before = engine.ClauseSlotCompactions;
        for (int k = 1; k <= 200; k++)
            Assert.True(engine.Query($"retract(big({k}, _)).").Success);
        long passes = engine.ClauseSlotCompactions - before;
        Assert.True(passes <= 4, $"{passes} passes over the slot for 200 retracts");
        Assert.True(engine.Query("aggregate_all(count, big(_, _), N), N == 3800, \\+ big(7, _), big(4000, _).").Success);
        // A small predicate is closed up at the next setup, as before.
        Assert.True(engine.Query("assertz(small(1)), assertz(small(2)), assertz(small(3)), retract(small(2)).").Success);
        Assert.True(engine.Query("findall(X, small(X), L), L == [1,3].").Success);
    }

    // Under unknown = fail a program calls predicates that do not exist as a
    // matter of course; such a call must not read the store.
    [Fact]
    public void ACallToAnUnknownPredicate_AnswersTheSameWithALargeStore()
    {
        var engine = Engine(@"
            :- dynamic fact/1, rule/1.
            fill(0) :- !.
            fill(N) :- assertz(fact(N)), N1 is N - 1, fill(N1).
            rule(X) :- ( fact(X) -> true ; X = none ).
            ");
        Assert.True(engine.Query("fill(2000), rule(5), rule(Y), Y == 2000.").Success);
        Assert.True(engine.Query("set_prolog_flag(unknown, fail).").Success);
        Assert.True(engine.Query("\\+ no_such_predicate(1), \\+ no_such(_, _), rule(5).").Success);
        Assert.True(engine.Query("set_prolog_flag(unknown, error).").Success);
        Assert.True(engine.Query("catch(no_such_predicate(1), error(existence_error(procedure, no_such_predicate/1), _), true).").Success);
        // A rule with a control construct asserted in one query and called in
        // the next: its helper is still found.
        Assert.True(engine.Query("assertz((late(X) :- ( fact(X) -> true ; X = none ))).").Success);
        Assert.True(engine.Query("late(5), late(Z), Z == 2000.").Success);
    }

    // Single-sided rules of a dynamic predicate are clauses of its text, not
    // of the store. A plain clause asserted beside them was the only one the
    // predicate then ran: the assert is refused.
    [Theory]
    [InlineData("", "")]
    [InlineData(":- module(ssm, [s/2]).\n", "ssm:")]
    public void ADynamicPredicateOfSingleSidedRules_TakesNoAssertedClause(string header, string qualifier)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var engine = Engine(header
                + ":- dynamic(s/2).\n"
                + "s(X, S), X > 0 => ( X > 10 -> S = big ; S = small ).\n"
                + "s(0, S) => S = zero.\n", threshold);
            foreach (string assert in new[] { "assertz({0}s(99, asserted))", "asserta({0}s(99, asserted))", "assertz({0}s(99, asserted), _)" })
                Assert.True(engine.Query("catch(" + string.Format(assert, qualifier)
                    + ", error(permission_error(assert, procedure, s/2), _), true), "
                    + "s(99, S), S == big, s(3, T), T == small, s(0, Z), Z == zero.").Success, assert);
            Assert.True(engine.Query("catch(s(-1, _), error(existence_error(matching_rule, _), _), true).").Success);
            // A dynamic predicate of plain clauses takes them as ever.
            Assert.True(engine.Query("assertz(plain(1)), asserta(plain(0)), findall(X, plain(X), L), L == [0,1].").Success);
        }
    }

    // The same predicate in a linked program: its rules run, and the mark
    // that refuses the assert comes with the bundle.
    [Theory]
    [InlineData(ShmoBuildMode.Release)]
    [InlineData(ShmoBuildMode.Debug)]
    public void InALinkedProgram_ItsRulesRun_AndTheAssertIsRefused(ShmoBuildMode mode)
    {
        const string program =
            ":- public go/1.\n"
            + ":- dynamic(s/2).\n"
            + "s(X, S), X > 0 => ( X > 10 -> S = big ; S = small ).\n"
            + "s(0, S) => S = zero.\n"
            + ":- dynamic(plain/1).\n"
            + "plain(1).\n"
            + "go(r(A, B, C, D, E)) :- s(99, A), s(0, B),\n"
            + "    catch(s(-1, _), error(existence_error(matching_rule, _), _), C = no_rule),\n"
            + "    catch(assertz(s(99, asserted)), error(permission_error(assert, procedure, s/2), _), D = refused),\n"
            + "    assertz(plain(2)), findall(X, plain(X), E).\n";
        byte[] bytes = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(program, "ssl", mode) },
            EntryPoints = new[] { new PredicateRef("go", 1) },
            BakePrelude = true,
        }).Bytes!;
        var engine = PrologEngine.FromBundle(BundleReader.FromBytes(bytes));
        for (int round = 0; round < 2; round++)
            Assert.True(engine.Query("go(R), R = r(big, zero, no_rule, refused, [1|_]), s(3, S), S == small.").Success,
                $"round {round}");
    }

    // A handler that starts by abolishing its scratch predicate: the program
    // must not be laid out again for each abolish.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Abolish_DoesNotLayTheProgramOutAgain(int threshold)
    {
        var engine = Engine(@"
            :- dynamic tmp/1.
            tmp(0).
            handle(N, L) :- abolish(tmp/1), assertz(tmp(N)), M is N + 1, assertz(tmp(M)), findall(X, tmp(X), L).
            probe(R) :- catch(( tmp(_) -> R = yes ; R = no ), error(existence_error(procedure, tmp/1), _), R = unknown).
            ", threshold);
        Assert.True(engine.Query("handle(1, L), L == [1,2].").Success);
        Assert.True(engine.Query("handle(1, L), L == [1,2].").Success);
        long before = engine.PersistentInvalidations;
        long builds = engine.ProgramProductBuilds;
        for (int n = 2; n < 60; n++)
            Assert.True(engine.Query($"handle({n}, L), L == [{n},{n + 1}].").Success, $"query {n}");
        Assert.Equal(before, engine.PersistentInvalidations);
        Assert.Equal(builds, engine.ProgramProductBuilds);
        // From the program's own code too, before and after.
        for (int round = 0; round < 3; round++)
        {
            Assert.True(engine.Query("probe(R), R == yes.").Success);
            Assert.True(engine.Query("abolish(tmp/1), probe(R), R == unknown.").Success);
            Assert.True(engine.Query("probe(R), R == unknown.").Success);
            Assert.True(engine.Query("assertz(tmp(5)), probe(R), R == yes.").Success);
        }
        Assert.Equal(before, engine.PersistentInvalidations);

        // Abolished, it is unknown, in the query that abolishes it and after;
        // and an assert makes it again.
        Assert.True(engine.Query("abolish(tmp/1), catch(tmp(_), error(existence_error(procedure, tmp/1), _), true).").Success);
        Assert.True(engine.Query("catch(tmp(_), error(existence_error(procedure, tmp/1), _), true), \\+ predicate_property(tmp(_), _).").Success);
        Assert.True(engine.Query("assertz(tmp(7)), findall(X, tmp(X), L), L == [7].").Success);
        Assert.True(engine.Query("findall(X, tmp(X), L), L == [7], predicate_property(tmp(_), dynamic).").Success);
        // After a load, and after the program is laid out again, it is as it was.
        engine.ConsultString("other(1).");
        Assert.True(engine.Query("findall(X, tmp(X), L), L == [7], other(1), abolish(tmp/1).").Success);
        engine.ConsultString("again(1).");
        Assert.True(engine.Query("catch(tmp(_), error(existence_error(procedure, tmp/1), _), true), again(1).").Success);
        Assert.True(engine.Query("compact_dynamic_buffer.").Success);
        Assert.True(engine.Query("probe(R), R == unknown, \\+ predicate_property(tmp(_), _).").Success);
        Assert.True(engine.Query("assertz(tmp(8)), compact_dynamic_buffer.").Success);
        Assert.True(engine.Query("probe(R), R == yes, findall(X, tmp(X), L), L == [8].").Success);
    }

    // A goal that is walking the predicate when it is abolished stops there.
    [Fact]
    public void Abolish_UnderAGoalThatWalksThePredicate()
    {
        var engine = Engine(":- dynamic w/1. w(1). w(2). w(3).");
        Assert.True(engine.Query("findall(X, ( w(X), ( X == 1 -> abolish(w/1) ; true ) ), L), L = [1|_].").Success);
        Assert.True(engine.Query("catch(w(_), error(existence_error(procedure, w/1), _), true).").Success);
    }

    // Large or small: the clauses the program came with go in the goal that
    // abolishes them, which may never end.
    [Fact]
    public void Abolish_OfALargePredicate_DoesNotLayTheProgramOutAgain()
    {
        var text = new System.Text.StringBuilder(":- dynamic big/2.\n");
        for (int i = 0; i < 4000; i++) text.Append("big(").Append(i).Append(", row_").Append(i).Append(").\n");
        var engine = Engine(text.ToString());
        Assert.True(engine.Query("big(3999, row_3999).").Success);
        long before = engine.PersistentInvalidations;
        Assert.True(engine.Query("abolish(big/2).").Success);
        Assert.Equal(before, engine.PersistentInvalidations);
        Assert.True(engine.Query("catch(big(_, _), error(existence_error(procedure, big/2), _), true).").Success);
    }

    // A goal walking a predicate that is abolished sees the clauses it had
    // when the goal began, whatever is asserted into the room meanwhile.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Abolish_LeavesAWalkingGoalItsClauses(int threshold)
    {
        var engine = Engine(@"
            :- dynamic w/2, v/2.
            w(1, f(a, 1)). w(2, f(b, 2)). w(3, f(c, 3)). w(4, f(d, 4)). w(5, f(e, 5)).
            fill(0) :- !.
            fill(N) :- assertz(v(N, g(x, N))), M is N - 1, fill(M).
            walk(L) :- findall(X-Y, ( w(X, Y), ( X == 2 -> abolish(w/2), fill(50) ; true ) ), L).
            ", threshold);
        Assert.True(engine.Query(
            "walk(L), L == [1-f(a,1), 2-f(b,2), 3-f(c,3), 4-f(d,4), 5-f(e,5)].").Success);
        Assert.True(engine.Query("findall(X, v(X, g(x, X)), L), length(L, 50).").Success);
    }

    // The clauses a program came with are released by the goal that removes
    // them, literals and bytes, with no query after it.
    [Theory]
    [InlineData("abolish(big/2)")]
    [InlineData("retractall(big(_, _))")]
    [InlineData("( retract(big(_, _)), fail ; true )")]
    public void ClausesOfTheText_AreReleasedByTheGoalThatRemovesThem(string remove)
    {
        const int n = 1000;
        var text = new System.Text.StringBuilder(":- dynamic big/2, new/2.\n");
        for (int i = 0; i < n; i++)
            text.Append("big(").Append(i).Append(", f(g(a, ").Append(i).Append("), [x, y, z])).\n");
        text.Append(@"
            fill(0) :- !.
            fill(N) :- assertz(new(N, h(k(b, N), [x, y, z]))), M is N - 1, fill(M).
            ");
        var engine = Engine(text.ToString());
        // Without the release, as many images again and twice the bytes.
        Assert.True(engine.Query($"'$upkeep_size'(I0, B0), {remove}, fill({n}), '$upkeep_size'(I, B), "
            + $"I < I0 + {n / 2}, B < B0 + B0 // 4, findall(x, new(_, _), L), length(L, {n}).").Success);
    }

    // One goal that abolishes and asserts for ever keeps its size.
    [Fact]
    public void AGoalThatAbolishesForEver_KeepsItsSize()
    {
        var engine = Engine(@"
            :- dynamic tmp/2.
            tmp(0, f(zero)).
            turn(N) :- abolish(tmp/2), assertz(tmp(N, f(N))), M is N + 1, assertz(tmp(M, f(M))), tmp(M, f(M)).
            loop(N, N) :- !.
            loop(I, N) :- turn(I), J is I + 1, loop(J, N).
            ");
        Assert.True(engine.Query("loop(0, 500), '$upkeep_size'(_, B0), loop(500, 20000), "
            + "'$upkeep_size'(_, B), B < B0 + 20000.").Success);
    }

    private const string Walked = @"
        :- dynamic p/1, q/1.
        p(1). p(2). p(X) :- q(X). p(4).
        q(3).
        churn(0) :- !.
        churn(K) :- assertz(p(new(K))), retract(p(new(K))), K1 is K - 1, churn(K1).
        ";

    // A goal that walks a predicate while another part of the program adds
    // clauses to it and retracts them: none of those is the goal's to see,
    // so they leave the chain while its choice point rests there.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ClausesAGoalCannotSee_LeaveTheChainWhileItWalks(int threshold)
    {
        var engine = Engine(Walked, threshold);
        long before = engine.ChainReclaims;
        Assert.True(engine.Query("findall(X, ( p(X), churn(300) ), L), L == [1,2,3,4].").Success);
        Assert.True(engine.ChainReclaims > before, "no sweep ran under the resting choice point");
        Assert.True(engine.Query("findall(X, p(X), L), L == [1,2,3,4].").Success);
    }

    // The clauses it has yet to see stay: one retracted after the goal began
    // is still its to reach, whatever else comes and goes meanwhile.
    [Theory]
    [InlineData(0, "retract(p(2))", "[1,2,3,4]", "[1,3,4]")]
    [InlineData(1, "retract(p(2))", "[1,2,3,4]", "[1,3,4]")]
    [InlineData(0, "retract(p(4))", "[1,2,3,4]", "[1,2,3]")]
    [InlineData(1, "retract(p(4))", "[1,2,3,4]", "[1,2,3]")]
    [InlineData(0, "retract(q(3))", "[1,2,4]", "[1,2,4]")]
    [InlineData(0, "( retract(p(2)), retract(p(4)) )", "[1,2,3,4]", "[1,3]")]
    [InlineData(1, "( retract(p(2)), retract(p(4)) )", "[1,2,3,4]", "[1,3]")]
    public void AClauseRetractedUnderAGoal_IsStillItsToSee(int threshold, string change, string seen, string after)
    {
        var engine = Engine(Walked, threshold);
        Assert.True(engine.Query(
            $"findall(X, ( p(X), ( X == 1 -> {change} ; true ), churn(300) ), L), L == {seen}.").Success);
        Assert.True(engine.Query($"findall(X, p(X), L), L == {after}.").Success);
    }

    // Its choice point on a clause that came after it began, which is then
    // retracted: the goal ends where its own clauses end.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AGoalRestingOnALaterClause_EndsWhereItsOwnEnd(int threshold)
    {
        var engine = Engine(Walked, threshold);
        Assert.True(engine.Query(
            "findall(X, ( p(X), ( X == 4 -> assertz(p(9)), retract(p(9)), churn(300), assertz(p(10)) ; churn(20) ) ), L),"
            + " L == [1,2,3,4].").Success);
        Assert.True(engine.Query("findall(X, p(X), L), L == [1,2,3,4,10].").Success);
    }

    // Two goals at different places of the same predicate, each with its
    // own view.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TwoGoalsWalkingOnePredicate_EachSeesItsOwn(int threshold)
    {
        var engine = Engine(Walked, threshold);
        Assert.True(engine.Query(
            "findall(X-Ys, ( p(X), ( X == 2 -> retract(p(4)) ; true ), churn(100),"
            + " findall(Y, ( p(Y), churn(50) ), Ys) ), L),"
            + " L == [1-[1,2,3,4], 2-[1,2,3], 3-[1,2,3], 4-[1,2,3]].").Success);
    }

    // A predicate used as a queue by one long goal: the clauses it drops are
    // released as it goes, whatever the goal's saved heap tops read as. One
    // that read as an address inside a dead clause used to keep every clause
    // the queue held afterwards, and the program's code grew with the loop.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AQueueChurnedByOneGoal_DoesNotGrowTheProgram(int threshold)
    {
        var engine = Engine(@"
            :- dynamic q/1.
            fill(N, N) :- !.
            fill(I, N) :- assertz(q(I)), I1 is I + 1, fill(I1, N).
            churn(0) :- !.
            churn(N) :- retract(q(X)), !, Y is X + 100, assertz(q(Y)), N1 is N - 1, churn(N1).
            ", threshold);
        Assert.True(engine.Query("fill(0, 100).").Success);
        int before = engine._persistentLength;
        Assert.True(engine.Query("churn(60000).").Success);
        int grown = engine._persistentLength - before;
        Assert.True(grown < 300_000, $"the program grew by {grown} bytes over 60,000 turns of a queue of 100");
        Assert.True(engine.Query("findall(X, q(X), L), length(L, 100), msort(L, S), S = [60000|_].").Success);
    }
}
