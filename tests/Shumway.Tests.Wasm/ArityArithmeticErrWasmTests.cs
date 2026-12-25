using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>Under <c>arity_compat</c> arithmetic that cannot be evaluated
/// answers the atom <c>err</c> on the wasm tier as on the others: is/2 binds
/// it and every comparison with it fails. Under <c>arithmetic_errors</c> set
/// to <c>error</c> each case raises.</summary>
public sealed class ArityArithmeticErrWasmTests
{
    private const string Corpus = """
        is_case(atom, X) :- X is foo.
        is_case(unbound, X) :- X is _ + 1.
        is_case(zero_divisor, X) :- D = 0, X is 7 // D.
        is_case(float_overflow, X) :- F = 1.0e308, X is F * 10.
        is_case(sequence_overflow, X) :- F = 1.0e308, X is F * 10 + 1.
        is_case(term_overflow, X) :- E = 1.0e308 * 10, X is E.
        is_case(type_integer, X) :- F = 1.5, X is F mod 2.
        is_case(middle, X) :- A = foo, X is 1 + A * 2.
        is_case(operator, X) :- D = 0, X is 1 + 2 // D * 3.
        is_case(unary, X) :- N = -4, X is sqrt(N) + 1.
        is_case(of_err, X) :- E = err, X is E + 1.
        is_case(meta, X) :- G = (X is foo), call(G).
        cmp_case(lt) :- A = wrong, 1 < A.
        cmp_case(gt) :- A = wrong, 1 > A.
        cmp_case(ne) :- A = wrong, 1 =\= A.
        cmp_case(left) :- A = wrong, B = 2, A + 1 < B * 3.
        cmp_case(right) :- B = 0, 1 < 2 // B.
        cmp_case(meta) :- G = (1 < wrong), call(G).
        after_err(Y, Z) :-
            A = foo, F = 1.5,
            _ is 1 + A * 2,
            Y is F + 1 * F,
            ( F + A < 3 -> true ; true ),
            Z is F * 2 + F.
        """;

    private static readonly string[] IsCases =
    {
        "atom", "unbound", "zero_divisor", "float_overflow", "sequence_overflow",
        "term_overflow", "type_integer", "middle", "operator", "unary", "of_err", "meta",
    };

    private static readonly string[] CmpCases = { "lt", "gt", "ne", "left", "right", "meta" };

    private static PrologEngine Tier()
    {
        var (tier, _, _) = TieredEngine.BuildWithWorld(Corpus, wasmThreshold: 1);
        Assert.True(tier.Query("set_prolog_flag(arity_compat, true).").Success);
        return tier;
    }

    // Twice: the second call runs the module the first one promoted.
    private static void HoldsTwice(PrologEngine e, string goal)
    {
        Assert.True(e.Query(goal).Success, $"first call: {goal}");
        Assert.True(e.Query(goal).Success, goal);
    }

    [Fact]
    public void IsAnswersErr_AndEveryComparisonWithItFails()
    {
        var e = Tier();
        foreach (string name in IsCases)
            HoldsTwice(e, $"is_case({name}, X), X == err.");
        foreach (string name in CmpCases)
            HoldsTwice(e, $@"\+ cmp_case({name}).");
        HoldsTwice(e, "after_err(Y, Z), Y == 3.0, Z == 4.5.");
    }

    [Fact]
    public void TheErrorSetting_Raises()
    {
        var e = Tier();
        Assert.True(e.Query("set_prolog_flag(arithmetic_errors, error).").Success);
        foreach (string name in IsCases)
            HoldsTwice(e, $"catch((is_case({name}, _), fail), error(_, _), true).");
        foreach (string name in CmpCases)
            HoldsTwice(e, $"catch((cmp_case({name}), fail), error(_, _), true).");
    }
}
