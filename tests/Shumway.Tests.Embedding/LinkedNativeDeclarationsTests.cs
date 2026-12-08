using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A module the linker compiles again, for a cut it found redundant
/// or a call it unfolded, starts from its clauses: what its directives
/// declared has to come from the object. The functions it named
/// <c>:- native</c> and the prototypes of its <c>:- c</c> regions do.</summary>
public sealed class LinkedNativeDeclarationsTests
{
    // The cut that ends positive/1 prunes nothing: the linker, which looks
    // at every module's clauses for such cuts, compiles the module again
    // without it.
    private const string Module = @"
        :- native twice/1.
        :- c.
        int twice(int);
        :- prolog.
        :- public go/2.
        go(In, Out) :- integer(In), positive(In), { r: int; r = 'twice'(In); Out is r }.
        positive(X) :- X > 0, !.
        ";

    [Fact]
    public void AModuleTheLinkerCompilesAgain_KeepsItsNativeDeclarations()
    {
        var compiled = ShmoCompiler.TryCompileSource(Module, "nat", arityCompat: true);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors));
        Assert.Contains(new PredicateRef("twice", 1), compiled.Object!.NativeFunctions);

        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new[] { new PredicateRef("go", 2) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var entry = linked.Bundle!.Entries.Single(e => e.ModuleName == "nat");
        // Compiled again, or the rest says nothing.
        Assert.Contains(linked.Diagnostics, d => d.Code == "lto_cut_elision");

        Assert.Contains(new PredicateRef("twice", 1), entry.NativeFunctions);
        Assert.False(string.IsNullOrEmpty(entry.NativeDecls), "the prototypes of the :- c region");
    }
}
