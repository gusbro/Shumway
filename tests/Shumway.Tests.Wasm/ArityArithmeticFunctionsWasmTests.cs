using System.Collections.Generic;
using System.IO;
using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-040: what <c>is/2</c> gives under <c>arity_compat</c> for the
/// functions and operators the dialect reads its own way, on the wasm tier.
/// The rows are those of the other tiers' test, and each answer is the one of
/// Arity/Prolog32.</summary>
public sealed class ArityArithmeticFunctionsWasmTests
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

    private static string Corpus()
    {
        var text = new StringBuilder(":- set_prolog_flag(arity_compat, true).\n");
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

    [Theory]
    [InlineData("go")]
    [InlineData("term")]
    public void AnExpression_GivesWhatTheDialectGives(string entry)
    {
        var (tier, _, _) = TieredEngine.BuildWithWorld(Corpus(), wasmThreshold: 1);
        Assert.True(tier.Query("current_prolog_flag(arity_compat, true).").Success);
        var wrong = new List<string>();
        for (int i = 0; i < Rows.Length; i++)
            // Twice: the second call runs the module the first one promoted.
            for (int round = 0; round < 2; round++)
            {
                var output = new StringWriter();
                tier.Out = output;
                bool ran = tier.Query($"{entry}({i}).").Success;
                string printed = ran ? output.ToString() : "(fails)";
                if (printed != Rows[i].Printed)
                    wrong.Add($"{Rows[i].Expression}, call {round + 1}: {printed}, not {Rows[i].Printed}");
            }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}
