using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat a result of <c>is/2</c> that is a whole number
/// of 32 bits is an integer, whatever computed it, and the standard order
/// compares numbers by value. Without the mode a float stays a float and
/// every float comes before every integer.</summary>
public sealed class ArityWholeNumbersTests
{
    private const string Program = @"
        :- public calc/2.
        calc(divide, X) :- A = 12, X is A / 2.
        calc(divide_folded, X) :- X is 12 / 2.
        calc(divide_fused, X) :- A = 12, B = 2, X is A / B.
        calc(times, X) :- A = 2.5, X is A * 2.
        calc(times_folded, X) :- X is 2.5 * 2.
        calc(root, X) :- A = 16, X is sqrt(A).
        calc(literal, X) :- X is 3.0.
        calc(built, X) :- E = 12 / 2, X is E.
        calc(called, X) :- G = (X is 12 / 2), call(G).
        calc(half, X) :- A = 7, X is A / 2.
        calc(large, X) :- A = 3.0e9, X is A * 2.
        calc(then_integer, X) :- A = 12, Q is A / 2, X is Q // 2.
        calc(then_argument, X) :- A = 6, N is A / 2, arg(N, f(a, b, c), X).
        calc(then_fact, X) :- A = 4, N is A / 2, ( N == 2 -> X = same ; X = other ).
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
            try
            {
                var r = e.Query($"calc({which}, X), with_output_to(atom(T), writeq(X)).");
                answer = r.Success ? r["T"]!.ToString()!.Trim('\'') : "no";
            }
            catch (ShumwayPrologException) { answer = "error"; }
        }
        return answer;
    }

    [Theory]
    [InlineData("divide", "6", "6.0")]
    [InlineData("divide_folded", "6", "6.0")]
    [InlineData("divide_fused", "6", "6.0")]
    [InlineData("times", "5", "5.0")]
    [InlineData("times_folded", "5", "5.0")]
    [InlineData("root", "4", "4.0")]
    [InlineData("literal", "3", "3.0")]
    [InlineData("built", "6", "6.0")]
    [InlineData("called", "6", "6.0")]
    // A fraction, and a whole number past 32 bits, stay floats.
    [InlineData("half", "3.5", "3.5")]
    [InlineData("large", "6000000000.0", "6000000000.0")]
    // Without the mode arg/3 refuses a float as its position.
    [InlineData("then_argument", "c", "error")]
    [InlineData("then_fact", "same", "other")]
    public void AWholeResult_IsAnInteger(string which, string underTheMode, string standard)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            Assert.Equal(underTheMode, Calc(Engine(Arity + Program, threshold), which));
            Assert.Equal(standard, Calc(Engine(Program, threshold), which));
        }
    }

    [Fact]
    public void TheQuotientGoesOnAsAnInteger()
    {
        Assert.Equal("3", Calc(Engine(Arity + Program, 0), "then_integer"));
        Assert.Equal("3", Calc(Engine(Arity + Program, 1), "then_integer"));
    }

    [Fact]
    public void ACompiledObject_GivesTheSame()
    {
        var compiled = ShmoCompiler.TryCompileSource(Program, arityCompat: true);
        Assert.True(compiled.Success);
        var link = ShmoLinker.Link(new LinkConfig { Objects = new[] { compiled.Object! }, Library = true });
        Assert.True(link.Success);
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(link.Bytes!));
        Assert.Equal("6", Calc(e, "divide"));
        Assert.Equal("5", Calc(e, "times_folded"));
        Assert.Equal("3.5", Calc(e, "half"));
    }

    [Theory]
    [InlineData("sort([3.5, 2, 10, 0.5], L)", "[0.5,2,3.5,10]", "[0.5,3.5,2,10]")]
    [InlineData("msort([3.5, 2, 10, 0.5], L)", "[0.5,2,3.5,10]", "[0.5,3.5,2,10]")]
    [InlineData("keysort([3.5-a, 2-b, 10-c], L)", "[2 - b,3.5 - a,10 - c]", "[3.5-a,2-b,10-c]")]
    [InlineData("setof(X, member(X, [3.5, 2, 10, 0.5]), L)", "[0.5,2,3.5,10]", "[0.5,3.5,2,10]")]
    [InlineData("( 2 @< 3.5 -> L = less ; L = not_less )", "less", "not_less")]
    [InlineData("compare(L, 2, 1.5)", ">", ">")]
    // Equal in value: the float first, in both.
    [InlineData("compare(L, 1, 1.0)", ">", ">")]
    [InlineData("sort([2, 1.0, 1, 2.0, 1.5], L)", "[1.0,1,1.5,2.0,2]", "[1.0,1.5,2.0,1,2]")]
    public void TheStandardOrder_ComparesNumbersByValue(string goal, string underTheMode, string standard)
    {
        foreach (bool arity in new[] { true, false })
        {
            var e = Engine(arity ? Arity : "", 0);
            var r = e.Query(goal + ", with_output_to(atom(T), write(L)).");
            Assert.True(r.Success, goal);
            Assert.Equal(arity ? underTheMode : standard, r["T"]!.ToString()!.Trim('\''));
        }
    }
}
