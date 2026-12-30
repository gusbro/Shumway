using System.Numerics;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under <c>arity_compat</c> arithmetic that cannot be evaluated
/// answers the atom <c>err</c>, as in Arity: <c>is/2</c> binds it, an
/// expression with <c>err</c> in it is <c>err</c>, and every comparison with
/// it fails. The <c>arithmetic_errors</c> flag, which exists under the mode
/// only, set to <c>error</c> keeps the standard's errors. In each tier, from
/// compiled code and through a meta-call.</summary>
public sealed class ArityArithmeticErrTests
{
    private const string Program = @"
        % X is what is/2 answered. The operands come from unifications, so
        % the compiler cannot fold the expression.
        is_case(atom, X) :- X is foo.
        is_case(unbound, X) :- X is _ + 1.
        is_case(zero_divisor, X) :- D = 0, X is 7 // D.
        is_case(float_overflow, X) :- F = 1.0e308, X is F * 10.
        is_case(sequence_overflow, X) :- F = 1.0e308, X is F * 10 + 1.
        is_case(term_overflow, X) :- E = 1.0e308 * 10, X is E.
        is_case(type_integer, X) :- F = 1.5, X is F mod 2.
        is_case(undefined, X) :- N = -1, X is log(N).
        is_case(middle, X) :- A = foo, X is 1 + A * 2.
        is_case(operator, X) :- D = 0, X is 1 + 2 // D * 3.
        is_case(unary, X) :- N = -4, X is sqrt(N) + 1.
        is_case(of_err, X) :- E = err, X is E + 1.
        is_case(too_big, X) :- N = 3000000000, X is 1 << N.
        is_case(first, X) :- Y is foo, X = Y.
        is_case(permanent, X) :- Y is foo, id(_), X = Y.
        is_case(meta, X) :- G = (X is foo), call(G).
        id(_).

        cmp_case(lt) :- A = wrong, 1 < A.
        cmp_case(gt) :- A = wrong, 1 > A.
        cmp_case(eq) :- A = wrong, 1 =:= A.
        cmp_case(ne) :- A = wrong, 1 =\= A.
        cmp_case(le) :- A = wrong, 1 =< A.
        cmp_case(ge) :- A = wrong, 1 >= A.
        cmp_case(left) :- A = wrong, B = 2, A + 1 < B * 3.
        cmp_case(right) :- B = 0, 1 < 2 // B.
        cmp_case(of_err) :- E = err, E =:= E.
        cmp_case(meta) :- G = (1 < wrong), call(G).
        cmp_case(meta_ne) :- G = (1 =\= wrong), call(G).

        % is/2 unifies err with a bound target.
        bound(R) :- X = err, ( X is foo -> R = yes ; R = no ).
        bound_other(R) :- X = 1, ( X is foo -> R = yes ; R = no ).

        % An err answer leaves nothing behind: the arithmetic after it, on
        % floats, is evaluated.
        after_err(Y, Z) :-
            A = foo, F = 1.5,
            _ is 1 + A * 2,
            Y is F + 1 * F,
            ( F + A < 3 -> true ; true ),
            Z is F * 2 + F.
        ";

    private static readonly string[] IsCases =
    {
        "atom", "unbound", "zero_divisor", "float_overflow", "sequence_overflow", "term_overflow",
        "type_integer", "undefined", "middle", "operator", "unary", "of_err", "too_big", "first",
        "permanent", "meta",
    };

    private static readonly string[] CmpCases =
    {
        "lt", "gt", "eq", "ne", "le", "ge", "left", "right", "of_err", "meta", "meta_ne",
    };

    public static IEnumerable<object[]> Tiers()
    {
        foreach (string tier in new[] { "default", "tier0", "tier1" })
            yield return new object[] { tier };
    }

    private static PrologEngine Engine(string tier, bool arity)
    {
        var e = new PrologEngine { Warnings = new StringWriter(), Out = TextWriter.Null };
        if (tier == "tier0") e.IlPromotion.Threshold = 0;
        if (tier == "tier1") { e.IlPromotion.Threshold = 1; e.IlPromotion.BackgroundCompilation = false; }
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Program);
        return e;
    }

    // Several times over: under tier1 the first calls promote the clause.
    private static void HoldsEachTime(PrologEngine e, string goal)
    {
        for (int i = 0; i < 4; i++) Assert.True(e.Query(goal).Success, goal);
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void IsAnswersErr_WhereTheExpressionCannotBeEvaluated(string tier)
    {
        var e = Engine(tier, arity: true);
        foreach (string name in IsCases)
            HoldsEachTime(e, $"is_case({name}, X), X == err.");
        // Nothing is raised for a catch/3 to see.
        HoldsEachTime(e, "catch(is_case(atom, X), _, fail), X == err.");
        HoldsEachTime(e, "bound(R), R == yes, bound_other(S), S == no.");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void EveryComparisonWithErr_Fails(string tier)
    {
        var e = Engine(tier, arity: true);
        foreach (string name in CmpCases)
            HoldsEachTime(e, $@"\+ cmp_case({name}).");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void AnErrAnswer_LeavesTheArithmeticAfterItAlone(string tier)
    {
        var e = Engine(tier, arity: true);
        // A whole result is an integer under the mode.
        HoldsEachTime(e, "after_err(Y, Z), Y == 3, Z == 4.5.");
    }

    // Under error, and without the mode, each case raises: it is one of an
    // error.
    [Theory]
    [MemberData(nameof(Tiers))]
    public void TheErrorSetting_AndNoMode_Raise(string tier)
    {
        var withError = Engine(tier, arity: true);
        Assert.True(withError.Query("set_prolog_flag(arithmetic_errors, error).").Success);
        var standard = Engine(tier, arity: false);
        foreach (var e in new[] { withError, standard })
        {
            foreach (string name in IsCases)
                HoldsEachTime(e, $"catch((is_case({name}, _), fail), error(_, _), true).");
            foreach (string name in CmpCases)
                HoldsEachTime(e, $"catch((cmp_case({name}), fail), error(_, _), true).");
            HoldsEachTime(e, "catch((is_case(atom, _), fail), error(type_error(evaluable, foo/0), _), true).");
        }
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void TheSetting_TakesEffectInTheRunningQuery(string tier)
    {
        var e = Engine(tier, arity: true);
        HoldsEachTime(e,
            "set_prolog_flag(arithmetic_errors, error), "
            + "catch((is_case(atom, _), fail), error(type_error(evaluable, foo/0), _), true), "
            + "set_prolog_flag(arithmetic_errors, err), is_case(atom, X), X == err.");
        HoldsEachTime(e,
            "set_prolog_flag(arity_compat, false), "
            + "catch((is_case(atom, _), fail), error(type_error(evaluable, foo/0), _), true), "
            + "set_prolog_flag(arity_compat, true), is_case(atom, X), X == err.");
    }

    [Fact]
    public void TheFlag_ExistsUnderTheModeOnly()
    {
        var e = Engine("default", arity: true);
        Assert.True(e.Query("current_prolog_flag(arithmetic_errors, err).").Success);
        Assert.True(e.Query("findall(F, current_prolog_flag(F, _), Fs), memberchk(arithmetic_errors, Fs).").Success);
        Assert.True(e.Query(
            "catch((set_prolog_flag(arithmetic_errors, maybe), fail), "
            + "error(domain_error(flag_value, arithmetic_errors+maybe), _), true).").Success);
        Assert.True(e.Query(
            "set_prolog_flag(arithmetic_errors, error), current_prolog_flag(arithmetic_errors, error).").Success);
        // Turning the mode on gives its defaults, err among them.
        Assert.True(e.Query(
            "set_prolog_flag(arity_compat, true), current_prolog_flag(arithmetic_errors, err).").Success);

        var standard = Engine("default", arity: false);
        Assert.True(standard.Query(
            "catch((current_prolog_flag(arithmetic_errors, _), fail), "
            + "error(domain_error(prolog_flag, arithmetic_errors), _), true).").Success);
        Assert.True(standard.Query(
            "catch((set_prolog_flag(arithmetic_errors, err), fail), "
            + "error(domain_error(prolog_flag, arithmetic_errors), _), true).").Success);
        Assert.True(standard.Query(
            @"findall(F, current_prolog_flag(F, _), Fs), \+ memberchk(arithmetic_errors, Fs).").Success);
    }

    // What is the machine's and not the expression's still raises: here a
    // heap that cannot grow to hold the result, which the operands fit in.
    [Fact]
    public void AHeapThatCannotGrow_StillRaises()
    {
        var engine = new Activation(new ActivationConfig { InitialHeapSize = 600, MaxHeapSize = 600 })
        {
            ArithmeticAnswersErr = true,
        };
        Cell big = engine.MakeBigInt(BigInteger.Pow(3, 9000));
        engine.SetRegister(0, big);
        engine.SetRegister(1, big);
        var fused = Assert.Throws<PrologRuntimeException>(() => ArithEvalStack.FusedBin(
            engine, (int)ArithmeticEvaluator.BinOp.Mul, 3, 0, 3, 1, 5, 2));
        Assert.Equal("resource_error", fused.Kind);

        ArithEvalStack.Push(new Number(BigInteger.Pow(3, 18000)));
        var stacked = Assert.Throws<PrologRuntimeException>(() => ArithEvalStack.SetReg(engine, 2));
        Assert.Equal("resource_error", stacked.Kind);
        Assert.True(ArithEvalStack.IsEmpty);
    }

    // tab/1 counts its spaces down with arithmetic: a count that answers err
    // makes it fail, and does not keep it writing.
    [Theory]
    [MemberData(nameof(Tiers))]
    public void Tab_FailsOnACountThatAnswersErr(string tier)
    {
        var e = Engine(tier, arity: true);
        HoldsEachTime(e, @"time_out(\+ tab(foo), 10000, R), R == success.");
        HoldsEachTime(e, "with_output_to(atom(A), tab(1 + 2)), A == '   '.");
        HoldsEachTime(Engine(tier, arity: false),
            "catch((tab(foo), fail), error(type_error(evaluable, foo/0), _), true).");
    }
}
