using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

// Where no code can be generated at run time (Native AOT), the typed interop
// converts an element whose type is known only at run time by that type,
// without making ToTerm<T> or FromTerm<T> for it. These classes run the tests
// of the composite and generated converters that way under the JIT: both ways
// must answer the same. The switch is static, so they run alone. Native AOT
// is checked apart (`tests/gate.ps1 -Level aot`, and the Native AOT
// workflow): Category=Aot keeps these out of every other run.

[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
[Trait("Category", "Aot")]
public sealed class CompositeConvertersByTypeTests : Chunk239Tests, IDisposable
{
    public CompositeConvertersByTypeTests() => PrologEngine.ConvertsByType = true;

    public void Dispose() => PrologEngine.ConvertsByType = false;

    private readonly record struct OnlyHere(int N);

    [Fact]
    public void AnElementGoesByTypeWithNoGenericBridge()
    {
        var engine = new PrologEngine();
        engine.RegisterConverter<OnlyHere>(
            (_, v) => new IntTerm(v.N), t => new OnlyHere((int)((IntTerm)t).Value));
        var back = engine.FromTerm<List<OnlyHere>>(engine.ToTerm(new List<OnlyHere> { new(1), new(2) }));
        Assert.Equal(new[] { new OnlyHere(1), new OnlyHere(2) }, back);
        Assert.False(PrologEngine.BridgeMadeFor(typeof(OnlyHere)));
    }
}

[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
[Trait("Category", "Aot")]
public sealed class GeneratedConvertersByTypeTests : Chunk241Tests, IDisposable
{
    public GeneratedConvertersByTypeTests() => PrologEngine.ConvertsByType = true;

    public void Dispose() => PrologEngine.ConvertsByType = false;
}

[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
[Trait("Category", "Aot")]
public sealed class GeneratedCollectionsByTypeTests : Chunk244Tests, IDisposable
{
    public GeneratedCollectionsByTypeTests() => PrologEngine.ConvertsByType = true;

    public void Dispose() => PrologEngine.ConvertsByType = false;
}
