using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What the integer functions do with a rational (ADR-039): a type
/// error naming it, or, for the sign and the integer parts, the exact
/// value; an integer operand of an integer part is given back as it is.</summary>
public class RationalIntegerFunctionsTests
{
    private const string Program = @"
half(H) :- H is 1 rdiv 2.
s(X) :- half(H), X is sign(H).
m(X) :- half(H), X is 7 mod H.
warm(0) :- !.
warm(N) :- s(1), catch(m(_), error(type_error(integer, _), _), true), N1 is N - 1, warm(N1).
";

    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.ConsultString(Program);
        return e;
    }

    [Theory]
    [InlineData("sign(1 rdiv 2)", "1")]
    [InlineData("sign(-1 rdiv 2)", "-1")]
    [InlineData("floor(7 rdiv 2)", "3")]
    [InlineData("floor(-7 rdiv 2)", "-4")]
    [InlineData("ceiling(7 rdiv 2)", "4")]
    [InlineData("ceiling(-7 rdiv 2)", "-3")]
    [InlineData("truncate(7 rdiv 2)", "3")]
    [InlineData("truncate(-7 rdiv 2)", "-3")]
    [InlineData("round(7 rdiv 2)", "4")]
    [InlineData("round(-7 rdiv 2)", "-3")]
    [InlineData("round(1 rdiv 3)", "0")]
    [InlineData("round(5 rdiv 3)", "2")]
    [InlineData("integer(7 rdiv 2)", "3")]
    [InlineData("integer(-7 rdiv 2)", "-3")]
    [InlineData("truncate((10^30 + 1) rdiv 2)", "500000000000000000000000000000")]
    [InlineData("floor((2^59 - 1) rdiv 2)", "288230376151711743")]
    [InlineData("truncate(9007199254740993)", "9007199254740993")]
    [InlineData("round(576460752303423487)", "576460752303423487")]
    [InlineData("floor(2^200 + 1) - 2^200", "1")]
    [InlineData("ceiling(2^1024) - 2^1024", "0")]
    [InlineData("floor(-2.5)", "-3")]
    [InlineData("round(-3.5)", "-3")]
    [InlineData("integer(2.5)", "2")]
    [InlineData("numerator(6 rdiv 4) * denominator(6 rdiv 4)", "6")]
    [InlineData("(1 rdiv 2) rdiv (1 rdiv 4)", "2")]
    public void TheValue_IsExact(string expression, string value)
        => Assert.True(Engine().Query($"X is {expression}, X == {value}.").Success, expression);

    [Theory]
    [InlineData("7 mod H")]
    [InlineData("H mod 7")]
    [InlineData("(7 rdiv 2) rem 2")]
    [InlineData("H // 1")]
    [InlineData("H div 1")]
    [InlineData("1 // H")]
    [InlineData("\\ H")]
    [InlineData("xor(1, H)")]
    [InlineData("H /\\ 1")]
    [InlineData("1 \\/ H")]
    [InlineData("1 << H")]
    [InlineData("H >> 1")]
    [InlineData("gcd(4, H)")]
    [InlineData("gcd(2^100, H)")]
    [InlineData("(2^100) mod H")]
    [InlineData("popcount(H)")]
    [InlineData("msb(H)")]
    public void AnIntegerFunction_NamesTheRational(string expression)
    {
        var e = Engine();
        Assert.True(e.Query($"half(H), catch(_ is {expression}, error(type_error(integer, R), _), true), "
            + "rational(R), \\+ integer(R).").Success, expression);
    }

    [Fact]
    public void CompiledCode_AnswersTheSame()
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = Engine();
            e.IlPromotion.Threshold = threshold;
            Assert.True(e.Query("warm(300).").Success);
        }
    }

    [Theory]
    [InlineData("~d")]
    [InlineData("~D")]
    [InlineData("~8r")]
    public void Format_WantsAnInteger(string directive)
    {
        var e = Engine();
        Assert.True(e.Query($"half(H), catch(format('{directive}', [H]), error(type_error(integer, _), _), true).").Success);
        Assert.True(e.Query($"catch(format('{directive}', [1 rdiv 2]), error(E, _), true), E = type_error(integer, _).").Success);
        Assert.True(e.Query($"with_output_to(atom(_), format('{directive}', [4 rdiv 2])).").Success);
    }
}
