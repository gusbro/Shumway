using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-022: a scalar global of a <c>:- c</c> region declared with an
/// integer initialiser (<c>int n = 41;</c>) is declared, and starts at that
/// value: a block reads it, the host reads it, and a block that writes it
/// changes it as before.</summary>
public sealed class NativeGlobalInitializerTests
{
    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- c.
        int gen_number = 41;
        int below = -3;
        double ratio = 2;
        int plain;
        :- prolog.
        :- public g/1, h/1, r/1, p/1, bump/0.
        g(X) :- { A: int; A = gen_number; X is A }.
        h(X) :- { X is gen_number }.
        r(X) :- { D: double; D = ratio; X is D }.
        p(X) :- { X is plain }.
        bump :- { gen_number = gen_number + 1 }.
        n(X) :- { X is below }.
        ";

    private static void Holds(PrologEngine e, string goal) => Assert.True(e.Query(goal).Success, goal);

    [Fact]
    public void Consulted_TheGlobalStartsAtItsValue()
    {
        var e = new PrologEngine();
        e.ConsultString(Program);
        Holds(e, "g(X), X =:= 41.");
        Holds(e, "h(X), X =:= 41.");
        Holds(e, "n(X), X =:= -3.");
        Holds(e, "r(X), X =:= 2.0.");
        Holds(e, "p(X), X =:= 0.");
        Assert.Equal(41, e.GetNativeGlobalInt("gen_number"));
        Holds(e, "bump, g(X), X =:= 42.");
        Assert.Equal(42, e.GetNativeGlobalInt("gen_number"));
    }

    [Fact]
    public void Linked_TheHostReadsTheValueAtLoad()
    {
        var compiled = ShmoCompiler.TryCompileSource(Program, "gen", arityCompat: true);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new[] { new PredicateRef("g", 1), new PredicateRef("h", 1) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var e = new PrologEngine();
        e.LoadBundle(linked.Bundle!);
        Assert.Equal(41, e.GetNativeGlobalInt("gen_number"));
        Holds(e, "g(X), X =:= 41, h(Y), Y =:= 41.");
    }
}
