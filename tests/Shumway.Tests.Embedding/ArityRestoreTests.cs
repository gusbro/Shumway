using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>restore/0 with no save/0 before it goes back to the dynamic
/// database a bundle compiled under arity_compat loaded with, before its
/// initialization goals: in Arity/Prolog32 it is the program's initial
/// state. A save/0 still sets what restore/0 goes back to, and an engine
/// with no such bundle clears the database, as before.</summary>
public sealed class ArityRestoreTests
{
    private const string Program = @"
        :- visible p/1.
        p(1).
        p(2).
        :- public t/0, ps/1, add/1, keep/0.
        t :- restore.
        ps(L) :- findall(X, p(X), L).
        add(X) :- assertz(p(X)).
        keep :- save.
        :- initialization(add(9)).
        ";

    private static PrologEngine Linked()
    {
        var compiled = ShmoCompiler.TryCompileSource(Program, "prog", arityCompat: true);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new[] { new PredicateRef("t", 0), new PredicateRef("ps", 1),
                new PredicateRef("add", 1), new PredicateRef("keep", 0) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var engine = new PrologEngine();
        engine.LoadBundle(linked.Bundle!);
        return engine;
    }

    private static void Holds(PrologEngine e, string goal) => Assert.True(e.Query(goal).Success, goal);

    [Fact]
    public void WithNoSave_RestoreGoesBackToTheProgramAsLoaded()
    {
        var e = Linked();
        Holds(e, "ps(L), L == [1,2,9].");
        Holds(e, "add(3), t, ps(L), L == [1,2].");
        Holds(e, "t, ps(L), L == [1,2].");
    }

    [Fact]
    public void ASave_IsWhatRestoreGoesBackTo()
    {
        var e = Linked();
        Holds(e, "add(3), keep, add(4), t, ps(L), L == [1,2,9,3].");
    }

    [Fact]
    public void WithNoArityBundle_RestoreClearsAsBefore()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic p/1.\np(1).\np(2).\n");
        Holds(e, "restore, \\+ p(_).");
    }
}
