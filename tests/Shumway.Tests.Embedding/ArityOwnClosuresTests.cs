using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-059, amendment of 2026-12-07: under <c>arity_compat</c> a call
/// to a predicate the module defines passes its closures as written. The
/// module's clauses run its own predicate, public or not, and a
/// <c>meta_predicate</c> template the prelude declared for its predicate of
/// the name does not describe the program's: the program's
/// <c>maplist/3</c> takes the atom it is given. Nor does
/// <c>predicate_property/2</c> report that template.</summary>
public sealed class ArityOwnClosuresTests
{
    private const string Defines = @"
        :- public maplist/3.
        :- visible maplist/3.
        maplist(P, I, O) :- T =.. [P, I, O], call(T).
        :- public t/1.
        t(X) :- maplist(foo, 1, X).
        foo(1, one).
        ";

    private const string Calls = @"
        :- public tx/1.
        :- extrn maplist/3:far.
        tx(X) :- maplist(pub, 1, X).
        :- public pub/2.
        pub(1, one).
        ";

    private const string UsesTheEngines = @"
        :- public te/1.
        te(L) :- maplist(loc, [1, 2], L).
        loc(1, uno).
        loc(2, dos).
        ";

    private static PrologEngine Linked(string[] entries, params (string Module, string Source)[] modules)
    {
        var objects = modules.Select(m =>
        {
            var r = ShmoCompiler.TryCompileSource(m.Source, m.Module, arityCompat: true);
            Assert.True(r.Success, string.Join("; ", r.Errors));
            return r.Object!;
        }).ToArray();
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = objects,
            EntryPoints = entries.Select(e => new PredicateRef(e.Split('/')[0], int.Parse(e.Split('/')[1]))).ToArray(),
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var engine = new PrologEngine();
        engine.LoadBundle(linked.Bundle!);
        return engine;
    }

    [Fact]
    public void InTheModuleThatDefinesIt_TheClosureIsTheAtom()
    {
        var engine = Linked(new[] { "t/1", "tx/1" }, ("m", Defines), ("x", Calls));
        Assert.True(engine.Query("t(X), X == one.").Success);
        Assert.True(engine.Query("tx(X), X == one.").Success);
    }

    [Fact]
    public void TheEnginesTemplate_IsNotReportedForTheProgramsPredicate()
    {
        var engine = Linked(new[] { "t/1" }, ("m", Defines));
        Assert.False(engine.Query("predicate_property(maplist(_, _, _), meta_predicate(_)).").Success);

        var consulted = new PrologEngine();
        consulted.ConsultString(":- set_prolog_flag(arity_compat, true).\n" + Defines);
        Assert.True(consulted.Query("t(X), X == one.").Success);
        Assert.False(consulted.Query("predicate_property(maplist(_, _, _), meta_predicate(_)).").Success);
    }

    // A program that does not define maplist/3 calls the engine's, which
    // finds a closure local to the caller's module.
    [Fact]
    public void TheEnginesMaplist_StillFindsALocalClosure()
    {
        var engine = Linked(new[] { "te/1" }, ("e", UsesTheEngines));
        Assert.True(engine.Query("te(L), L == [uno, dos].").Success);
        Assert.True(engine.Query("predicate_property(maplist(_, _, _), meta_predicate(_)).").Success);
    }
}
