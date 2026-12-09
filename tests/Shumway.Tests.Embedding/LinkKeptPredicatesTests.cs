using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A module in a linked bundle is there whole, so whatever one of
/// its predicates calls must be there too, whether or not an entry reaches
/// that predicate: a goal built at run time may. The link walked from the
/// entries alone, kept the public predicates no entry reached, and dropped
/// the modules only they called: the call then failed in silence.</summary>
public sealed class LinkKeptPredicatesTests
{
    private static ShmoObject Compile(string source, string module)
        => ShmoCompiler.CompileSource(source, module);

    private static ShmoObject First => Compile(@"
        :- public shown/0.
        shown :- true.
        :- public asks/1.
        asks(X) :- answers(X).
        ", "first");

    private static ShmoObject Second => Compile(@"
        :- public answers/1.
        answers(X) :- deeper(X).
        ", "second");

    private static ShmoObject Third => Compile(@"
        :- public deeper/1.
        deeper(1).
        ", "third");

    private static PrologEngine Load(LinkResult result)
    {
        var engine = new PrologEngine();
        engine.LoadBundle(BundleReader.FromBytes(result.Bytes!));
        return engine;
    }

    [Fact]
    public void WhatAKeptPredicateCalls_StaysInTheBundle()
    {
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { First, Second, Third },
            EntryPoints = new[] { new PredicateRef("shown", 0) },
        });
        Assert.True(result.Success);
        // second is called by asks/1, which no entry reaches, and third by second.
        Assert.Contains("second", result.ReachedModules);
        Assert.Contains("third", result.ReachedModules);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "unreachable_module");

        var engine = Load(result);
        Assert.True(engine.Query("asks(X), X == 1.").Success);
        Assert.True(engine.Query("G = asks(X), call(G), X == 1.").Success);
    }

    // The same when the callee is in a library archive: its member is
    // pulled, and what that member's own predicates call after it. The
    // archive was searched for what the entries reach alone, and the callee
    // of a predicate no entry reaches was reported as defined nowhere.
    [Fact]
    public void WhatAKeptPredicateCalls_IsPulledFromALibrary()
    {
        var unused = Compile(@"
            :- public unused/0.
            unused.
            ", "unused");
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { First },
            Libraries = new[] { new LinkLibrary("parts.shum", new[] { unused, Third, Second }) },
            EntryPoints = new[] { new PredicateRef("shown", 0) },
        });
        Assert.True(result.Success);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "missing_predicate");
        Assert.Contains("second", result.ReachedModules);
        Assert.Contains("third", result.ReachedModules);
        // A member nothing calls is not pulled.
        Assert.DoesNotContain("unused", result.ReachedModules);

        var engine = Load(result);
        Assert.True(engine.Query("asks(X), X == 1.").Success);
    }

    // A module with initialization goals stays whatever reaches it, so what
    // its predicates call is pulled too.
    [Fact]
    public void WhatAModuleKeptForItsGoalsCalls_IsPulledFromALibrary()
    {
        // No entry and no kept predicate reaches starts: its goal keeps it.
        var starts = Compile(@"
            :- initialization(true).
            :- public later/1.
            later(X) :- only_for_later(X).
            ", "starts");
        var lonely = Compile(@"
            :- public only_for_later/1.
            only_for_later(2).
            ", "lonely");
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { First, starts },
            Libraries = new[] { new LinkLibrary("parts.shum", new[] { Second, Third, lonely }) },
            EntryPoints = new[] { new PredicateRef("shown", 0) },
        });
        Assert.True(result.Success);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "missing_predicate");
        Assert.Contains("lonely", result.ReachedModules);
        Assert.True(Load(result).Query("later(X), X == 2.").Success);
    }

    // A private predicate stays with its module too, and a goal the module
    // builds reaches it.
    [Fact]
    public void WhatAPrivatePredicateNoEntryReachesCalls_StaysToo()
    {
        var builds = Compile(@"
            :- public built/1.
            built(X) :- G =.. [inner, X], call(G).
            inner(X) :- deeper(X).
            ", "builds");
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { builds, Third },
            EntryPoints = new[] { new PredicateRef("built", 1) },
        });
        Assert.True(result.Success);
        Assert.Contains("third", result.ReachedModules);
        Assert.True(Load(result).Query("built(X), X == 1.").Success);
    }

    // A module nothing in the bundle calls is still dropped.
    [Fact]
    public void AModuleNothingKeptCalls_IsDropped()
    {
        var alone = Compile(@"
            :- public alone/0.
            alone.
            ", "alone");
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { First, Second, Third, alone },
            EntryPoints = new[] { new PredicateRef("shown", 0) },
        });
        Assert.True(result.Success);
        Assert.Contains("alone", result.UnreachableModules);
        Assert.Contains(result.Diagnostics, d => d.Code == "unreachable_module");
    }

    // What an entry reaches and nothing defines fails the link. What only a
    // predicate no entry reaches calls is said, and the link stands.
    [Fact]
    public void AnUndefinedCalleeOfAPredicateNoEntryReaches_IsAWarning()
    {
        var loose = Compile(@"
            :- public shown/0.
            shown :- true.
            :- public loose/1.
            loose(X) :- nowhere_defined(X).
            ", "loose");
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { loose },
            EntryPoints = new[] { new PredicateRef("shown", 0) },
        });
        Assert.True(result.Success);
        var said = result.Diagnostics.Single(d => d.Code == "missing_predicate");
        Assert.Equal(LinkSeverity.Warning, said.Severity);
        Assert.Contains("which no entry reaches", said.Message);

        var reached = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { loose },
            EntryPoints = new[] { new PredicateRef("loose", 1) },
        });
        Assert.False(reached.Success);
        Assert.Contains(reached.Diagnostics,
            d => d.Code == "missing_predicate" && d.Severity == LinkSeverity.Error);
    }
}
