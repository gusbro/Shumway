using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat <c>mod</c> is the remainder of the truncating
/// division, <c>log</c> the base 10 logarithm and <c>ln</c> the natural one,
/// in the program's clauses and in an expression built as it runs. The
/// prelude and a module with module/2 keep the standard's names.</summary>
public sealed class ArityArithmeticNamesTests
{
    private const string Program = @"
        :- public calc/2.
        calc(mod_neg, X) :- A = -7, X is A mod 2.
        calc(mod_pos, X) :- A = 7, X is A mod -2.
        calc(mod_folded, X) :- X is -7 mod 2.
        calc(mod_fused, X) :- A = -7, B = 2, X is A mod B.
        calc(log, X) :- A = 100, Y is log(A), X is round(Y).
        calc(log_folded, X) :- Y is log(1000), X is round(Y).
        calc(ln, X) :- A = 1, Y is ln(A), X is round(Y).
        calc(compare, X) :- A = -7, ( A mod 2 =:= -1 -> X = yes ; X = no ).
        calc(built, X) :- E = (-7 mod 2), X is E.
        calc(built_log, X) :- F = log, E =.. [F, 100], Y is E, X is round(Y).
        calc(called, X) :- G = (X is -7 mod 2), call(G).
        ";

    private const string Arity = ":- set_prolog_flag(arity_compat, true).\n";

    private static PrologEngine Engine(string source, int threshold)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.Threshold = threshold;
        e.ConsultString(source);
        return e;
    }

    private static string Calc(PrologEngine e, string which)
    {
        string answer = "";
        for (int round = 0; round < 3; round++)
        {
            var r = e.Query($"calc({which}, X).");
            answer = r.Success ? r["X"]!.ToString()! : "no";
        }
        return answer;
    }

    [Theory]
    [InlineData("mod_neg", "-1", "1")]
    [InlineData("mod_pos", "1", "-1")]
    [InlineData("mod_folded", "-1", "1")]
    [InlineData("mod_fused", "-1", "1")]
    [InlineData("log", "2", "5")]
    [InlineData("log_folded", "3", "7")]
    [InlineData("compare", "yes", "no")]
    [InlineData("built", "-1", "1")]
    [InlineData("built_log", "2", "5")]
    [InlineData("called", "-1", "1")]
    public void AName_MeansWhatTheDialectSays(string which, string underTheMode, string standard)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            Assert.Equal(underTheMode, Calc(Engine(Arity + Program, threshold), which));
            Assert.Equal(standard, Calc(Engine(Program, threshold), which));
        }
    }

    [Fact]
    public void Ln_IsTheNaturalLogarithmUnderTheMode()
    {
        Assert.Equal("0", Calc(Engine(Arity + Program, 0), "ln"));
        Assert.Equal("0", Calc(Engine(Arity + Program, 1), "ln"));
        var standard = Engine(Program, 0);
        Assert.True(standard.Query("catch(calc(ln, _), error(type_error(evaluable, ln/1), _), true).").Success);
    }

    [Fact]
    public void ACompiledObject_HasTheNamesInItsCode()
    {
        var compiled = ShmoCompiler.TryCompileSource(Program, arityCompat: true);
        Assert.True(compiled.Success);
        var link = ShmoLinker.Link(new LinkConfig { Objects = new[] { compiled.Object! }, Library = true });
        Assert.True(link.Success);
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(link.Bytes!));
        Assert.Equal("-1", Calc(e, "mod_neg"));
        Assert.Equal("2", Calc(e, "log"));
        Assert.Equal("0", Calc(e, "ln"));
        Assert.Equal("-1", Calc(e, "built"));
    }

    [Fact]
    public void AModuleWithModule2_KeepsTheStandardsNames()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-arity-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "std.pl"),
                ":- module(std, [std_mod/1, std_log/1]).\nstd_mod(X) :- A = -7, X is A mod 2.\n"
                + "std_log(X) :- A = 100, Y is log(A), X is round(Y).\n");
            var e = Engine(Arity + Program, 0);
            e.ConsultFile(Path.Combine(dir, "std.pl").Replace('\\', '/'));
            Assert.True(e.Query("std_mod(M), M == 1, std_log(L), L == 5, calc(mod_neg, P), P == -1.").Success);
            // The prelude's own arithmetic is the standard's: between/3 and length/2 count as before.
            Assert.True(e.Query("findall(X, between(-3, 3, X), L), length(L, 7), msort([3, 1, 2], [1, 2, 3]).").Success);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // rem/2, and mod under the mode, run on the integer lane of every tier:
    // the sign of the dividend, and a zero divisor is the evaluator's error.
    [Theory]
    [InlineData("A = -7, B = 2, X is A rem B", "-1")]
    [InlineData("A = 7, B = -2, X is A rem B", "1")]
    [InlineData("A = -7, X is A rem 2 + 10", "9")]
    [InlineData("A = 7, B = 0, catch(X is A rem B, error(E, _), X = E)", "evaluation_error(zero_divisor)")]
    [InlineData("A = 1.5, catch(X is A rem 2, error(type_error(T, _), _), X = T)", "integer")]
    public void TheRemainder_IsTheSameOnEveryTier(string body, string expected)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = Engine($":- public rem_case/1.\nrem_case(X) :- {body}.\n", threshold);
            for (int round = 0; round < 3; round++)
            {
                var r = e.Query("rem_case(X), with_output_to(atom(T), write(X)).");
                Assert.True(r.Success, body);
                Assert.Equal(expected, r["T"]!.ToString()!.Trim('\''));
            }
        }
    }
}
