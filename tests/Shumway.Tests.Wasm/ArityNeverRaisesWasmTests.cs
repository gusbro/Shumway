using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>Arity has no exceptions (ADR-040), on the wasm tier as on the
/// others: under <c>arity_compat</c> a predicate of Arity's called from a
/// module fails where the standard has it raise an error for an argument it
/// cannot take, the failure takes the choice point before it, and
/// arithmetic under <c>arithmetic_errors</c> set to <c>error</c> still
/// raises.</summary>
public sealed class ArityNeverRaisesWasmTests
{
    private const string Corpus = """
        mem(X, [X|_]).
        mem(X, [_|T]) :- mem(X, T).
        t(arg) :- arg(x, f(a), _).
        t(functor) :- functor(_, _, _).
        t(univ) :- _ =.. _.
        t(name) :- name(_, _).
        t(assert) :- assert(_).
        t(sort) :- sort(a, _).
        t(cp_bad) :- current_predicate(3).
        named :- current_predicate(mem).
        handle :- write(1, ''), nl(2).
        after(X) :- mem(X, [1, 2, 3]), ( X < 3 -> functor(_, _, _) ; true ).
        guarded :- catch(arg(x, f(a), _), _, true).
        arithmetic :- _ is foo + 1.
        """;

    private static PrologEngine Tier(bool arity)
    {
        var (tier, _, _) = TieredEngine.BuildWithWorld(Corpus, wasmThreshold: 1);
        if (arity) Assert.True(tier.Query("set_prolog_flag(arity_compat, true).").Success);
        return tier;
    }

    // Twice: the second call runs the module the first one promoted.
    private static void HoldsTwice(PrologEngine e, string goal)
    {
        Assert.True(e.Query(goal).Success, $"first call: {goal}");
        Assert.True(e.Query(goal).Success, goal);
    }

    [Theory]
    [InlineData("arg")]
    [InlineData("functor")]
    [InlineData("univ")]
    [InlineData("name")]
    [InlineData("assert")]
    [InlineData("sort")]
    [InlineData("cp_bad")]
    public void APredicateOfArity_FailsOnAnArgumentItCannotTake(string name)
    {
        HoldsTwice(Tier(arity: true), $@"\+ t({name}).");
        // Without the mode the same call raises.
        HoldsTwice(Tier(arity: false), $"catch((t({name}), fail), error(_, _), true).");
    }

    [Fact]
    public void TheFailure_IsAFailure_AndArithmeticUnderTheErrorSettingRaises()
    {
        var e = Tier(arity: true);
        HoldsTwice(e, "findall(X, after(X), L), L == [3].");
        HoldsTwice(e, @"\+ guarded.");
        Assert.True(e.Query("set_prolog_flag(arithmetic_errors, error).").Success);
        HoldsTwice(e, "catch((arithmetic, fail), error(type_error(evaluable, _), _), true).");
    }

    // Arity's names: a predicate's name alone, and the handles of the
    // standard streams.
    [Fact]
    public void ANameAlone_AndTheStandardHandles()
    {
        HoldsTwice(Tier(arity: true), "named, handle.");
        HoldsTwice(Tier(arity: false), "catch((named, fail), error(type_error(_, _), _), true).");
        HoldsTwice(Tier(arity: false), "catch((handle, fail), error(domain_error(_, _), _), true).");
    }
}
