using System.IO;
using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015: a load in a goal links again the code the goal still
/// runs. Which code that is comes from the words of the goal's control
/// state, each looked up by its address among the versions in the buffer:
/// the load reads the versions the goal runs, not every version of the
/// program.</summary>
public sealed class RunningCodeLookupTests : LoadInAGoalBase
{
    [Fact]
    public void ALoadReadsTheVersionsItsGoalRuns_NotThoseOfTheProgram()
    {
        Directory.CreateDirectory(CaseDir);
        var program = new StringBuilder();
        for (int i = 0; i < 400; i++) program.Append("f_").Append(i).AppendLine("(X) :- X > 0.");
        program.AppendLine("run(F, X) :- step(F), late(X).");
        program.AppendLine("step(F) :- consult(F).");
        WriteFiles(new[] { "base.pl", program.ToString(), "late.pl", "late(7)." });
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Probe);
        e.ConsultFile(Path.Combine(CaseDir, "base.pl"));
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);

        long read = e.RunningCodeVersionsRead, layouts = e.PersistentInvalidations;
        // run/2 is running when the load defines late/1, which it calls next.
        Assert.True(e.Query($"run('{Dir}/late.pl', X), X == 7.").Success);
        long reads = e.RunningCodeVersionsRead - read;
        Assert.True(reads > 0, "the load read no running code: the test would show nothing");
        Assert.True(reads < 20, $"the load read {reads} versions");
        Assert.True(e.Query($"run('{Dir}/late.pl', X), X == 7.").Success);
        Assert.Equal(layouts, e.PersistentInvalidations);
    }
}
