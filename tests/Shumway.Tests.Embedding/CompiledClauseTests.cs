using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><see cref="CompiledClauseCases"/> interpreted, and with every
/// predicate IL at its first call.</summary>
public sealed class CompiledClauseTests
{
    private static PrologEngine New(int threshold)
    {
        var engine = new PrologEngine();
        engine.IlPromotion.BackgroundCompilation = false;
        engine.IlPromotion.Threshold = threshold;
        return engine;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ABuiltinFindsItsCaller(int threshold)
        => CompiledClauseCases.FindTheirCaller(() => New(threshold));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AClauseGoesOnInTheProgramItChanges(int threshold)
        => CompiledClauseCases.GoOnInTheProgramTheyChange(() => New(threshold));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ATraceNamesWhatRaises(int threshold)
        => CompiledClauseCases.NameWhatRaises(() => New(threshold));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AnEmbeddedBlockRaisesTheSameError(int threshold)
        => CompiledClauseCases.RaiseFromAnEmbeddedBlock(() => New(threshold));
}
