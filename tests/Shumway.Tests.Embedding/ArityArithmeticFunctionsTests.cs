using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040: what <c>is/2</c> gives under <c>arity_compat</c> for the
/// functions and operators the dialect reads its own way: <c>round/2</c>,
/// <c>min</c> and <c>max</c> of any number of arguments, <c>ifthenelse/3</c>,
/// the logical <c>not</c>, <c>and</c> and <c>or</c>, a list of one element, a
/// power with a negative exponent, the integer operators on floats, shifts of
/// 32 bits and a comparison as a function. Each answer is the one of
/// Arity/Prolog32, as its writer prints it.</summary>
public sealed class ArityArithmeticFunctionsTests
{
    private static readonly (string Expression, string Printed)[] Rows =
    {
        (@"random*0", @"0"),
        (@"round(3.14159,2)", @"3.14"),
        (@"round(2.5,0)", @"2"),
        (@"round(3.5,0)", @"4"),
        (@"round(-2.5,0)", @"-2"),
        (@"round(-2.55,1)", @"-2.5"),
        (@"round(2.345,2)", @"2.35"),
        (@"round(7,2)", @"7"),
        (@"round(1234,-2)", @"1200"),
        (@"round(1234.5,-2)", @"1200"),
        (@"round(1.25,1)", @"1.2"),
        (@"round(1.5,foo)", @"err"),
        (@"round(3.14159,2.7)", @"err"),
        (@"min(3,1,2)", @"1"),
        (@"max(3,1,2)", @"3"),
        (@"min(4)", @"4"),
        (@"min(3,1.0)", @"1"),
        (@"min(3,2.5,4,1.5)", @"1.5"),
        (@"max(1,1.0)", @"1"),
        (@"ifthenelse(0,10,20)", @"20"),
        (@"ifthenelse(2,10,20)", @"10"),
        (@"ifthenelse(0.0,10,20)", @"20"),
        (@"ifthenelse(0,1/0,20)", @"20"),
        (@"ifthenelse(1,1/0,20)", @"err"),
        (@"ifthenelse(0,foo,20)", @"20"),
        (@"not(0)", @"1"),
        (@"not(3)", @"0"),
        (@"not(0.5)", @"0"),
        (@"not(0.0)", @"1"),
        (@"1 and 0", @"0"),
        (@"1 and 2", @"1"),
        (@"6 and 1.5", @"1"),
        (@"0 or 5", @"1"),
        (@"0 or 0", @"0"),
        (@"0 or 0.5", @"1"),
        (@"5 \+/ 3", @"6"),
        (@"5.0 \+/ 3", @"6"),
        (@"5.5 \+/ 3", @"6"),
        (@"[5]", @"5"),
        (@"[2+3]", @"5"),
        (@"[5,6]", @"err"),
        (@"""a""", @"97"),
        (@"""ab""", @"err"),
        (@"2^(-1)", @"0.5"),
        (@"2^(-2)", @"0.25"),
        (@"0^(-1)", @"err"),
        (@"2^3", @"8"),
        (@"2^0.5", @"1.4142135624"),
        (@"2.0^3", @"8"),
        (@"0^0", @"err"),
        (@"0.0^0", @"err"),
        (@"0^0.0", @"err"),
        (@"1^0", @"1"),
        (@"(-8)^(-1)", @"-0.125"),
        (@"7.9//2", @"3"),
        (@"7//2.0", @"3"),
        (@"7.9//0.5", @"err"),
        (@"(-7.9)//2", @"-3"),
        (@"7//0.9", @"err"),
        (@"7//0", @"err"),
        (@"7.5 mod 2", @"1.5"),
        (@"7 mod 2.0", @"1"),
        (@"-7.5 mod 2", @"-1.5"),
        (@"7 mod 0", @"err"),
        (@"5.0 /\ 3", @"1"),
        (@"5.7 /\ 3", @"1"),
        (@"5.7 \/ 8", @"13"),
        (@"\ 5.7", @"err"),
        (@"\ 5", @"-6"),
        (@"1<<32", @"1"),
        (@"1<<31", @"-2147483648"),
        (@"1<<33", @"2"),
        (@"1<<(-1)", @"-2147483648"),
        (@"3<<30", @"-1073741824"),
        (@"1.9<<2", @"4"),
        (@"-16>>2", @"-4"),
        (@"-1>>31", @"-1"),
        (@"-1>>1", @"-1"),
        (@"1>>32", @"1"),
        (@"1=:=1.0", @"1"),
        (@"1<2", @"0"),
        (@"2>1", @"0"),
        (@"1=<1", @"1"),
        (@"1>=2", @"1"),
        (@"1=\=2", @"1"),
        (@"1==1", @"err"),
        (@"abs(-3)", @"3"),
        (@"abs(-3.5)", @"3.5"),
        (@"integer(2.5)", @"2"),
        (@"integer(-2.5)", @"-2"),
        (@"integer(2.7)", @"2"),
        (@"integer(3)", @"3"),
        (@"float(3)", @"3"),
        (@"pi", @"3.1415926536"),
        (@"exp(1)", @"2.7182818285"),
        (@"ln(2)", @"0.69314718056"),
        (@"log(100)", @"2"),
        (@"sin(0)", @"0"),
        (@"acos(2)", @"err"),
        (@"sqrt(-1)", @"err"),
        (@"ln(0)", @"err"),
        (@"10/4", @"2.5"),
        (@"10/5", @"2"),
        (@"7/0", @"err"),
        (@"7/0.0", @"err"),
        (@"-(3)", @"-3"),
        (@"+(3)", @"3"),
        (@"-3", @"-3"),
        (@"'5'", @"err"),
        (@"'5'+1", @"err"),
        (@"$5$", @"err"),
        (@"$5$+1", @"err"),
        (@"$a$", @"err"),
        (@"a", @"err"),
        (@"atan(1)", @"0.7853981634"),
        (@"min(a,1)", @"err"),
        (@"1+(2 and 3)", @"2"),
        (@"1 and 1 or 0", @"1"),
        (@"0 and 0 or 1", @"1"),
        (@"1 or 1 and 0", @"1"),
        (@"not 0", @"1")
    };

    // v/2 computes each row where it is written; w/2 from the expression as a term.
    private static string Clauses()
    {
        var text = new StringBuilder();
        for (int i = 0; i < Rows.Length; i++)
        {
            // In parentheses: an operator of the row may bind looser than `is`.
            text.Append("v(").Append(i).Append(", X) :- X is (").Append(Rows[i].Expression).Append(").\n");
            text.Append("e(").Append(i).Append(", (").Append(Rows[i].Expression).Append(")).\n");
        }
        text.Append("w(N, X) :- e(N, E), X is E.\n");
        text.Append("go(N) :- v(N, X), write(X).\n");
        text.Append("term(N) :- w(N, X), write(X).\n");
        return text.ToString();
    }

    private static (PrologEngine Engine, StringWriter Out) Engine(string tier)
    {
        var output = new StringWriter();
        if (tier == "bundle")
        {
            var compiled = ShmoCompiler.TryCompileSource(Clauses(), "arity_functions", ShmoBuildMode.Release,
                arityCompat: true);
            Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
            var linked = ShmoLinker.Link(new LinkConfig
            {
                Objects = new[] { compiled.Object! },
                EntryPoints = new PredicateRef[] { new("go", 1), new("term", 1) },
                IncludeCompiledIl = true,
            });
            Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
            var loaded = PrologEngine.FromBundle(BundleReader.FromBytes(linked.Bytes!));
            loaded.Out = output;
            return (loaded, output);
        }
        var e = new PrologEngine { Out = output };
        if (tier == "compiled")
        {
            e.IlPromotion.Threshold = 1;
            e.IlPromotion.BackgroundCompilation = false;
        }
        else e.IlPromotion.Threshold = 0;
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Clauses());
        return (e, output);
    }

    [Theory]
    [InlineData("interpreted", "go")]
    [InlineData("interpreted", "term")]
    [InlineData("compiled", "go")]
    [InlineData("compiled", "term")]
    [InlineData("bundle", "go")]
    [InlineData("bundle", "term")]
    public void AnExpression_GivesWhatTheDialectGives(string tier, string entry)
    {
        var (e, output) = Engine(tier);
        var wrong = new List<string>();
        for (int i = 0; i < Rows.Length; i++)
            // Twice: the second call runs what the first had compiled.
            for (int round = 0; round < 2; round++)
            {
                output.GetStringBuilder().Clear();
                bool ran = e.Query($"{entry}({i}).").Success;
                string printed = ran ? output.ToString() : "(fails)";
                if (printed != Rows[i].Printed)
                    wrong.Add($"{Rows[i].Expression}, call {round + 1}: {printed}, not {Rows[i].Printed}");
            }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // The same expressions typed as a query.
    [Fact]
    public void AnExpressionOfAQuery_GivesTheSame()
    {
        var (e, output) = Engine("interpreted");
        var wrong = new List<string>();
        foreach (var (expression, expected) in Rows)
        {
            output.GetStringBuilder().Clear();
            bool ran = e.Query($"X is ({expression}), write(X).").Success;
            string printed = ran ? output.ToString() : "(fails)";
            if (printed != expected) wrong.Add($"{expression}: {printed}, not {expected}");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // A module with module/2 is of the standard's world (ADR-040).
    [Fact]
    public void WithoutTheMode_TheStandardReadsThem()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        Assert.True(e.Query("X is 2 ** -1, X =:= 0.5.").Success);
        Assert.True(e.Query("X is 7 // 2, X =:= 3.").Success);
        Assert.True(e.Query("X is 1 << 33, X =:= 8589934592.").Success);
        Assert.True(e.Query("X is max(1, 2), X =:= 2.").Success);
        Assert.True(e.Query("catch(_ is min(3, 1, 2), error(type_error(evaluable, min/3), _), true).").Success);
    }
}
