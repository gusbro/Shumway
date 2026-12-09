using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>library(arity_compat)'s code worlds: a world just created has no
/// clauses for any dynamic predicate, the clauses of the world left are kept
/// for it and come back with it, and what is not code (static predicates, the
/// recorded database, the hash tables) is the same in every world.</summary>
public sealed class ArityCodeWorldTests
{
    private static PrologEngine Engine()
    {
        var engine = new PrologEngine { Warnings = new StringWriter() };
        Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        engine.ConsultString(":- dynamic(p/1).\np(1).\np(2).\ns(x).\n");
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    [Fact]
    public void ANewWorld_HasNoClauses_AndTheWorldLeftComesBackWithItsOwn()
    {
        var engine = Engine();
        Holds(engine, @"create_world(w), code_world(O, w), O == main,
                        \+ p(_), s(x), assertz(p(9)), findall(X, p(X), L), L == [9].");
        Holds(engine, "code_world(w, main), findall(X, p(X), L), L == [1, 2].");
        Holds(engine, @"retract(p(1)), code_world(main, w), findall(X, p(X), L), L == [9],
                        code_world(w, main), findall(Y, p(Y), M), M == [2].");
        Holds(engine, @"delete_world(w), findall(W, what_worlds(W), Ws), Ws == [main],
                        code_world(C, C), C == main.");
        // A world created again under the name of one deleted starts empty.
        Holds(engine, @"create_world(w), code_world(_, w), \+ p(_), code_world(_, main).");
    }

    [Fact]
    public void TheWorlds_AreListedInTheOrderTheyWereCreated()
        => Holds(Engine(), "create_world(a), create_world(b), findall(W, what_worlds(W), Ws), Ws == [main, a, b].");

    [Fact]
    public void WhatIsNotCode_IsTheSameInEveryWorld()
        => Holds(Engine(), @"recordh(t, k, v), recorda(key, val, _), create_world(w), code_world(_, w),
                             retrieveh(t, k, V), V == v, recorded(key, R, _), R == val, s(x).");

    [Theory]
    [InlineData(@"\+ code_world(_, nope).")]
    [InlineData(@"\+ create_world(main).")]
    [InlineData(@"\+ delete_world(main).")]
    [InlineData(@"\+ delete_world(nope).")]
    [InlineData(@"\+ create_world(_).")]
    public void AWorldThatCannotBe_Fails(string goal) => Holds(Engine(), goal);

    // A world's name is an atom: no other term names one, and an unbound
    // one is not taken for the first world there is.
    [Theory]
    [InlineData(@"\+ create_world(1), \+ create_world(f(x)), findall(W, what_worlds(W), Ws), Ws == [main].")]
    [InlineData(@"create_world(w), \+ code_world(_, _), code_world(C, C), C == main.")]
    [InlineData(@"create_world(w), \+ delete_world(_), findall(W, what_worlds(W), Ws), Ws == [main, w].")]
    public void AWorldsName_IsAnAtom(string goal) => Holds(Engine(), goal);
}
