using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A variable that is the first goal of an argument compiled in
/// place (ISO 7.6.2), in a module and in a linked program: when it does not
/// convert, the error names the whole argument, which a helper of the clause
/// builds.</summary>
public sealed class FirstGoalVariableRunTests
{
    private const string Program = @"
        :- public t/2.
        own(1). own(2).
        first(X) :- \+ (X, own(3)).
        all(X, L) :- findall(Y, (X, own(Y)), L).
        t(G, W) :- catch(( G -> W = yes ; W = no ), error(type_error(callable, C), _),
                         W = culprit(C)).
        ";

    [Theory]
    [InlineData("first(1)", "culprit((1, own(3)))")]
    [InlineData("first(own(_))", "yes")]
    [InlineData("first(fail)", "yes")]
    [InlineData("all(1, _)", "culprit((1, own(_)))")]
    [InlineData("( all(own(_), L), L == [1,2,1,2] )", "yes")]
    public void InAModule_ThePrivateGoalsAreItsOwn(string goal, string expected)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var engine = new PrologEngine { Error = TextWriter.Null };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = threshold;
            engine.ConsultString(":- module(m, [t/2]).\n" + Program);
            for (int round = 0; round < 2; round++)
            {
                var answer = engine.Query($"t({goal}, W), W =@= {expected}.");
                Assert.True(answer.Success, $"{goal} at threshold {threshold}");
            }
        }
    }

    [Theory]
    [InlineData(ShmoBuildMode.Release, false)]
    [InlineData(ShmoBuildMode.Release, true)]
    [InlineData(ShmoBuildMode.Debug, false)]
    public void InALinkedProgram_TheHelperIsLinked(ShmoBuildMode mode, bool il)
    {
        byte[] bytes = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(Program, "firstgoal", mode) },
            EntryPoints = new[] { new PredicateRef("t", 2) },
            BakePrelude = true,
            IncludeCompiledIl = il,
            StripWam = false,
        }).Bytes!;
        var engine = PrologEngine.FromBundle(BundleReader.FromBytes(bytes));
        Assert.True(engine.Query("t(first(1), W), W == culprit((1, own(3))).").Success);
        Assert.True(engine.Query("t(first(own(_)), W), W == yes.").Success);
        Assert.True(engine.Query("t(all(1, _), W), W =@= culprit((1, own(_))).").Success);
        Assert.True(engine.Query("t(all(own(_), L), W), W == yes, L == [1,2,1,2].").Success);
    }
}
