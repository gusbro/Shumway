using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040, amendment of 2026-12-07: library(arity_compat)'s
/// database. assert/2 adds a clause at a position; recorded/3 and
/// recorded_tro/3 walk the terms recorded under a key and then the clauses of
/// the dynamic predicate with the key's name and arity, whose references go
/// to replace/2 and erase/1; hard_erase/1 is erase/1.</summary>
public sealed class ArityDatabaseTests
{
    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- visible p/1, f/1, q/1.
        p(a). p(b). p(c).
        f(1). f(2). f(3).
        ps(L) :- findall(X, p(X), L).
        fs(L) :- findall(X, f(X), L).
        ";

    private static PrologEngine Engine()
    {
        var engine = new PrologEngine();
        engine.ConsultString(Program);
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    [Theory]
    [InlineData("assert(p(x), 2)", "[a,x,b,c]")]
    [InlineData("assert(p(x), 1)", "[x,a,b,c]")]
    [InlineData("assert(p(x), 0)", "[x,a,b,c]")]
    [InlineData("assert(p(x), -5)", "[x,a,b,c]")]
    [InlineData("assert(p(x), 3)", "[a,b,x,c]")]
    [InlineData("assert(p(x), 4)", "[a,b,c,x]")]
    [InlineData("assert(p(x), 99)", "[a,b,c,x]")]
    public void Assert2_PutsTheClauseAtItsPosition(string assert, string expected)
        => Holds(Engine(), $"{assert}, ps(L), L == {expected}.");

    [Fact]
    public void Assert2_TakesARule()
        => Holds(Engine(), @"assert((q(X) :- X > 1), 1), assert(q(0), 2),
            findall(B, clause(q(_), B), [Rule, true]), Rule = (_ > 1), q(5), q(0), \+ q(1).");

    [Fact]
    public void Assert2_IsNotSeenByAGoalAlreadyRunning()
        => Holds(Engine(), @"findall(X, (p(X), ( X == a -> assert(p(n), 2) ; true )), During),
            During == [a,b,c], ps(After), After == [a,n,b,c].");

    [Theory]
    [InlineData(@"catch(assert(p(x), _), error(instantiation_error, _), true).")]
    [InlineData(@"catch(assert(p(x), two), error(type_error(integer, two), _), true).")]
    public void Assert2_WithoutAnIntegerPosition_IsAnError(string goal) => Holds(Engine(), goal);

    [Fact]
    public void RecordedTro_WalksTheFacts_AndReplacePutsEachBack()
        => Holds(Engine(), @"( recorded_tro(f(_), F, Ref), F = f(N), M is N * 10, replace(Ref, f(M)), fail ; true ),
            fs(L), L == [10,20,30].");

    [Fact]
    public void Recorded_GivesAReference_EraseTakes()
        => Holds(Engine(), @"recorded(f(2), f(2), Ref), hard_erase(Ref), fs(L), L == [1,3].");

    [Fact]
    public void Recorded_GivesARuleAsHeadAndBody()
        => Holds(Engine(), @"assert((q(X) :- X > 1), 1), findall(T, recorded(q(_), T, _), [T1]), T1 = (q(_) :- _ > 1).");

    [Fact]
    public void Recorded_StillWalksTheRecordedTerms()
        => Holds(Engine(), @"recordz(k, v1), recordz(k, v2), findall(V, recorded(k, V, _), L), L == [v1,v2],
            catch(recorded(_, _, _), error(instantiation_error, _), true).");

    [Fact]
    public void Recorded_OfAPredicateThatIsNotDynamic_GivesNothing()
    {
        var engine = Engine();
        engine.ConsultString("st(1).\n");
        Holds(engine, @"\+ recorded(st(_), _, _), \+ recorded(nothing(_), _, _).");
    }

    // A module that owns its dynamic predicates and imports the library asks
    // about its own: the key and the clause come qualified with the caller.
    [Fact]
    public void AModuleThatOwnsItsDynamics_WalksAndAssertsItsOwn()
    {
        var engine = new PrologEngine();
        engine.ConsultString(@"
            :- module(owner, [run/1]).
            :- use_module(library(arity_compat)).
            :- dynamic f/1.
            f(1). f(2).
            run(L) :- assert(f(0), 1), findall(T, recorded(f(_), T, _), L).
            ");
        Holds(engine, "owner:run(L), L == [f(0),f(1),f(2)].");
        Holds(engine, @"\+ catch(user:f(_), _, fail).");
    }

    // In a linked program the call comes from a module, whose database is
    // the program's: the clauses are the global dynamic predicate's.
    [Fact]
    public void InALinkedProgram_TheModulesShareTheClauses()
    {
        const string Facts = @"
            :- public seen/1.
            :- visible g/1.
            g(1). g(2). g(3).
            seen(L) :- findall(X, g(X), L).
            ";
        const string Changes = @"
            :- public change/0.
            :- extrn seen/1:far.
            change :-
                assert(g(x), 2),
                ( recorded_tro(g(_), g(N), Ref), integer(N), M is N * 10, replace(Ref, g(M)), fail ; true ),
                recorded(g(x), g(x), Erase), hard_erase(Erase).
            ";
        var objects = new[] { ("facts", Facts), ("changes", Changes) }.Select(m =>
        {
            var r = ShmoCompiler.TryCompileSource(m.Item2, m.Item1, arityCompat: true);
            Assert.True(r.Success, string.Join("; ", r.Errors));
            return r.Object!;
        }).ToArray();
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = objects,
            EntryPoints = new[] { new PredicateRef("seen", 1), new PredicateRef("change", 0) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var engine = new PrologEngine();
        engine.LoadBundle(linked.Bundle!);
        Holds(engine, "change.");
        Holds(engine, "seen(L), L == [10,20,30].");
    }
}
