using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A goal the host runs for a builtin, reached when compiled code goes
/// on for the next answer of a query.</summary>
public sealed class SolveAfterAnAnswerTests
{
    private const string Program = @"
        portray(p(X)) :- write(portrayed(X)).
        next(1).
        next(2) :- print(p(7)).
        next(3) :- print(p(8)), next(1).
        ";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ThePortrayHook(int threshold)
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output };
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.Threshold = threshold;
        e.ConsultString(Program);
        for (int round = 0; round < 3; round++)
        {
            output.GetStringBuilder().Clear();
            Assert.Equal(3, e.QueryAll("next(X).").Count());
            Assert.Equal("portrayed(7)portrayed(8)", output.ToString());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AnErrorOfTheHookIsTheProgramsToCatch(int threshold)
    {
        var e = new PrologEngine { Out = TextWriter.Null };
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.Threshold = threshold;
        e.ConsultString(@"
            portray(p(X)) :- throw(at(X)).
            next(1).
            next(X) :- catch(print(p(7)), at(X), true).
            ");
        for (int round = 0; round < 3; round++)
            Assert.Equal(new[] { "1", "7" }, e.QueryAll("next(X).").Select(s => s["X"]!.ToString()));
    }
}
