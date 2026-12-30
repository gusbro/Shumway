using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>Under arity_compat <c>mod</c>, <c>log</c> and <c>ln</c> mean on the
/// wasm tier what they mean interpreted: compiled into a module, and in an
/// expression built as the program runs, which the module leaves to the
/// engine.</summary>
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
            var r = e.Query($"calc({which}, X).");
            answer = r.Success ? r["X"]!.ToString()! : "no";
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
}
