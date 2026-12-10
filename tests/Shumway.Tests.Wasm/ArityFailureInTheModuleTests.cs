using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>Under arity_compat a predicate of Arity/Prolog32 given an
/// argument it cannot take fails where the standard has it raise an error,
/// and what the predicate around it does next is what it does in the
/// interpreter: the next clause, the else of a condition. The mirror of the
/// IL tier's <c>ArityFailureInCompiledCodeTests</c>, where compiled code
/// lost that; in a module the failure goes back to a choice point, and
/// nothing was lost. Tier-0 is the oracle.</summary>
public sealed class ArityFailureInTheModuleTests
{
    private const string Corpus = """
        :- set_prolog_flag(arity_compat, true).
        part_of(Which, Term, Part) :- arg(Which, Term, Part).
        part_of(Which, Term, Which-Parts) :- Term =.. [_|Parts].
        part_or_whole(Which, Term, Part) :- arg(Which, Term, Part), !.
        part_or_whole(_, Term, Term).
        under_condition(X, T) :- ( arg(X, pair(left, right), A) -> T = got(A) ; T = other ).
        negated(X) :- \+ arg(X, pair(left, right), _).
        by_goal(X, T) :- G = arg(X, pair(left, right), A), ( call(G) -> T = got(A) ; T = none ).
        """;

    private static readonly string[] Goals =
    {
        "part_of(first, pair(left, right), P), P == first-[left, right].",
        "part_of(2, pair(left, right), P), P == right.",
        "part_or_whole(first, pair(left, right), P), P == pair(left, right).",
        "under_condition(nowhere, T), T == other.",
        "under_condition(2, T), T == got(right).",
        "negated(nowhere).",
        "by_goal(nowhere, T), T == none.",
        "by_goal(1, T), T == got(left).",
    };

    [Fact]
    public void TheCallFailsWhereItStands_InTheModule()
    {
        var oracle = new PrologEngine();
        oracle.IlPromotion.Threshold = 0;
        oracle.ConsultString(Corpus);
        foreach (string goal in Goals) Assert.True(oracle.Query(goal).Success, "Tier-0: " + goal);
        Assert.False(oracle.Query("negated(1).").Success);

        var (engine, members) = TieredEngine.Build(Corpus);
        for (int i = 0; i < 5; i++)
        {
            foreach (string goal in Goals) Assert.True(engine.Query(goal).Success, $"{goal} (round {i})");
            Assert.False(engine.Query("negated(1).").Success, $"negated(1) (round {i})");
        }
        // The predicates ran in the module, or the test says nothing of it.
        Assert.True(members.Count >= 5, $"{members.Count} predicates promoted of 5");
    }
}
