using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>Under arity_compat <c>mod</c>, <c>log</c> and <c>ln</c> mean on the
/// wasm tier what they mean interpreted: compiled into a module, and in an
/// expression built as the program runs, which the module leaves to the
/// engine. A whole result of <c>is/2</c> is an integer there, and the standard
/// order compares numbers by value.</summary>
public sealed class ArityArithmeticNamesWasmTests
{
    private const string Program = """
        calc(mod_neg, X) :- A = -7, X is A mod 2.
        calc(mod_folded, X) :- X is -7 mod 2.
        calc(log, X) :- A = 100, Y is log(A), X is round(Y).
        calc(ln, X) :- A = 1, Y is ln(A), X is round(Y).
        calc(compare, X) :- A = -7, ( A mod 2 =:= -1 -> X = yes ; X = no ).
        calc(built, X) :- E = (-7 mod 2), X is E.
        calc(built_log, X) :- F = log, E =.. [F, 100], Y is E, X is round(Y).
        calc(called, X) :- G = (X is -7 mod 2), call(G).
        """;

    private static string Calc(PrologEngine e, string which)
    {
        string answer = "";
        // More than once: the second call runs the module the first promoted.
        for (int round = 0; round < 3; round++)
        {
            // Written by the engine: 6 and 6.0 are told apart.
            var r = e.Query($"calc({which}, X), with_output_to(atom(T), writeq(X)).");
            answer = r.Success ? r["T"]!.ToString()!.Trim('\'') : "no";
        }
        return answer;
    }

    [Theory]
    [InlineData("mod_neg", "-1", "1")]
    [InlineData("mod_folded", "-1", "1")]
    [InlineData("log", "2", "5")]
    [InlineData("compare", "yes", "no")]
    [InlineData("built", "-1", "1")]
    [InlineData("built_log", "2", "5")]
    [InlineData("called", "-1", "1")]
    public void AName_MeansWhatTheDialectSays(string which, string underTheMode, string standard)
    {
        var arity = TieredEngine.Build(":- set_prolog_flag(arity_compat, true).\n" + Program).Engine;
        Assert.Equal(underTheMode, Calc(arity, which));
        Assert.Equal(standard, Calc(TieredEngine.Build(Program).Engine, which));
    }

    [Fact]
    public void Ln_IsTheNaturalLogarithmUnderTheMode()
        => Assert.Equal("0", Calc(TieredEngine.Build(":- set_prolog_flag(arity_compat, true).\n" + Program).Engine, "ln"));

    private const string Whole = """
        calc(divide, X) :- A = 12, X is A / 2.
        calc(divide_fused, X) :- A = 12, B = 2, X is A / B.
        calc(times, X) :- A = 2.5, X is A * 2.
        calc(sum, X) :- A = 1.5, B = 2.5, X is A + B.
        calc(half, X) :- A = 7, X is A / 2.
        calc(built, X) :- E = 12 / 2, X is E.
        calc(order, X) :- msort([3.5, 2, 10, 0.5], X).
        """;

    // A whole result of is/2 is an integer under the mode: the module leaves
    // a float result to the engine.
    [Theory]
    [InlineData("divide", "6", "6.0")]
    [InlineData("divide_fused", "6", "6.0")]
    [InlineData("times", "5", "5.0")]
    [InlineData("sum", "4", "4.0")]
    [InlineData("half", "3.5", "3.5")]
    [InlineData("built", "6", "6.0")]
    public void AWholeResult_IsAnInteger(string which, string underTheMode, string standard)
    {
        var arity = TieredEngine.Build(":- set_prolog_flag(arity_compat, true).\n" + Whole).Engine;
        Assert.Equal(underTheMode, Calc(arity, which));
        Assert.Equal(standard, Calc(TieredEngine.Build(Whole).Engine, which));
    }

    [Fact]
    public void TheStandardOrder_ComparesNumbersByValue()
    {
        var arity = TieredEngine.Build(":- set_prolog_flag(arity_compat, true).\n" + Whole).Engine;
        Assert.True(arity.Query("calc(order, L), L == [0.5, 2, 3.5, 10].").Success);
        Assert.True(TieredEngine.Build(Whole).Engine.Query("calc(order, L), L == [0.5, 3.5, 2, 10].").Success);
    }
}
