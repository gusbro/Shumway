using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A module loaded by a goal: a clause of its dynamic predicate
/// calls the module's own predicates, in the query that loaded it and in the
/// ones after. The clause is compiled for the running query before the text's
/// static predicates are linked.</summary>
public sealed class ModuleLoadedByAGoalTests
{
    private const string Module = @"
        :- module(lm, [seen/1, more/1]).
        :- dynamic d/1.
        d(X) :- own(X).
        own(1).
        own(2).
        seen(L) :- findall(X, d(X), L).
        more(X) :- assertz((d(Y) :- own(Z), Y is Z + X)).
        ";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ADynamicClause_CallsTheModulesOwnPredicates(int threshold)
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-lm-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "lm.pl"), Module);
            string path = Path.Combine(dir, "lm.pl").Replace('\\', '/');
            var output = new StringWriter();
            var engine = new PrologEngine { Out = output, Error = TextWriter.Null };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = threshold;
            void Writes(string goal, string written)
            {
                output.GetStringBuilder().Clear();
                Assert.True(engine.Query(goal).Success, goal);
                Assert.Equal(written, output.ToString());
            }
            Writes($"consult('{path}'), seen(L), write(L).", "[1,2]");
            for (int query = 0; query < 3; query++) Writes("seen(L), write(L).", "[1,2]");
            Writes("more(10), seen(L), write(L).", "[1,2,11,12]");
            Writes("seen(L), write(L).", "[1,2,11,12]");
            Writes($"reconsult('{path}'), seen(L), write(L).", "[1,2]");
            Writes("seen(L), write(L).", "[1,2]");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // The same text loaded with no query running, for the answer the load by
    // a goal has to give.
    [Fact]
    public void TheSameModule_LoadedWithNoQueryRunning_AnswersTheSame()
    {
        var output = new StringWriter();
        var engine = new PrologEngine { Out = output, Error = TextWriter.Null };
        engine.ConsultString(Module);
        Assert.True(engine.Query("seen(L), write(L).").Success);
        Assert.Equal("[1,2]", output.ToString());
    }
}
