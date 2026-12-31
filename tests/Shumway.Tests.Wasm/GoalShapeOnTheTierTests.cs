using Shumway.Tests.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary><see cref="GoalShapeCases"/> with every predicate a wasm module at its
/// first call.</summary>
public sealed class GoalShapeOnTheTierTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void ABody_AnswersAsTheStandardSays(int batch)
        => GoalShapeCases.Compare(batch, 4, program => TieredEngine.Build(program).Engine);
}
