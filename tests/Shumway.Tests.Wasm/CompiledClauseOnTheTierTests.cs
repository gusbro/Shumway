using Shumway.Tests.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary><see cref="CompiledClauseCases"/> with every predicate a wasm module at
/// its first call.</summary>
public sealed class CompiledClauseOnTheTierTests
{
    [Fact]
    public void ABuiltinFindsItsCaller()
        => CompiledClauseCases.FindTheirCaller(() => TieredEngine.Build("").Engine);

    [Fact]
    public void AClauseGoesOnInTheProgramItChanges()
        => CompiledClauseCases.GoOnInTheProgramTheyChange(() => TieredEngine.Build("").Engine);

    [Fact]
    public void ATraceNamesWhatRaises()
        => CompiledClauseCases.NameWhatRaises(() => TieredEngine.Build("").Engine);
}
