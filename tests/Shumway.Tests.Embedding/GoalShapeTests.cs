using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><see cref="GoalShapeCases"/> on the interpreter and compiled at the
/// first call.</summary>
public sealed class GoalShapeTests
{
    public static TheoryData<int, bool> Batches()
    {
        var data = new TheoryData<int, bool>();
        for (int batch = 0; batch < 8; batch++) { data.Add(batch, false); data.Add(batch, true); }
        return data;
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public void ABody_AnswersAsTheStandardSays(int batch, bool compiled)
        => GoalShapeCases.Compare(batch, 12, program =>
        {
            var engine = new PrologEngine { Error = TextWriter.Null, Warnings = TextWriter.Null };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = compiled ? 1 : 0;
            engine.ConsultString(program);
            return engine;
        });
}
