using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under <c>arity_compat</c>, <c>:- extrn p/N:interp</c> names a
/// predicate whose clauses exist only at run time, asserted or consulted:
/// it is declared dynamic, the same predicate for every module that names
/// it. Any other annotation leaves the directive a note for the reader.</summary>
public sealed class ArityInterpExtrnTests
{
    private const string Reader = @"
        :- public seen/1.
        :- extrn mark_i/2:interp, helper/1:far.
        seen(R) :- ( mark_i(1, V) -> R = V ; R = none ).
        ";

    private const string Writer = @"
        :- public note/1.
        :- extrn mark_i/2:interp.
        note(V) :- assertz(mark_i(1, V)).
        ";

    private static PrologEngine Linked()
    {
        var objects = new[] { ("reader", Reader), ("writer", Writer) }.Select(m =>
        {
            var r = ShmoCompiler.TryCompileSource(m.Item2, m.Item1, arityCompat: true);
            Assert.True(r.Success, string.Join("; ", r.Errors));
            return r.Object!;
        }).ToArray();
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = objects,
            EntryPoints = new[] { new PredicateRef("seen", 1), new PredicateRef("note", 1) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var engine = new PrologEngine();
        engine.LoadBundle(linked.Bundle!);
        return engine;
    }

    [Fact]
    public void InALinkedProgram_ThePredicateIsOneDynamicForItsModules()
    {
        var engine = Linked();
        Assert.True(engine.Query("predicate_property(mark_i(_, _), dynamic).").Success);
        Assert.True(engine.Query("seen(R), R == none.").Success);
        Assert.True(engine.Query("note(left), seen(R), R == left.").Success);
        Assert.True(engine.Query("retract(mark_i(1, _)), seen(R), R == none.").Success);
    }

    [Fact]
    public void Consulted_ThePredicateIsDynamic()
    {
        var engine = new PrologEngine();
        engine.ConsultString(@"
            :- set_prolog_flag(arity_compat, true).
            :- extrn mark_i/2:interp, helper/1:far.
            seen(R) :- ( mark_i(1, V) -> R = V ; R = none ).
            ");
        // Asked before anything is asserted: an unknown predicate fails under
        // the flag too, so a call does not tell the two apart.
        Assert.True(engine.Query("predicate_property(mark_i(_, _), dynamic).").Success);
        Assert.True(engine.Query("seen(R), R == none.").Success);
        Assert.True(engine.Query("assertz(mark_i(1, left)), seen(R), R == left.").Success);
        // The other annotation declares nothing.
        Assert.False(engine.Query("predicate_property(helper(_), _).").Success);
    }
}
