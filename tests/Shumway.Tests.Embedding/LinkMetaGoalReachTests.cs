using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The link follows the goals a predicate hands to a predicate the
/// prelude declares with <c>meta_predicate</c>, as it follows those under
/// <c>call/1</c> or <c>findall/3</c>: <c>ifthenelse/3</c>, <c>ifthen/2</c>,
/// <c>setup_call_cleanup/3</c>. They were not followed, so a predicate
/// called only there was not reached from the entries. And the list of what
/// the native library exports is of every predicate that stays in the
/// bundle: a goal built at run time is in no call graph.</summary>
public sealed class LinkMetaGoalReachTests
{
    private static ShmoObject Compile(string source, string module, bool arity = false)
    {
        var r = ShmoCompiler.TryCompileSource(source, module, arityCompat: arity);
        Assert.True(r.Success, string.Join("; ", r.Errors));
        return r.Object!;
    }

    private static PrologEngine Load(LinkResult result)
    {
        var engine = new PrologEngine();
        engine.LoadBundle(BundleReader.FromBytes(result.Bytes!));
        return engine;
    }

    private static ShmoObject Asks => Compile(@"
        :- public shown/2, guarded/1.
        shown(X, R) :- ifthenelse(X > 0, above(X, R), below(X, R)).
        guarded(R) :- ifthen(true, setup_call_cleanup(opened, worked(R), closed)).
        ", "asks");

    private static ShmoObject Part(string module, string clauses)
        => Compile(clauses, module);

    // Each goal lives in a module of its own, which stays only if the link
    // follows the goal there.
    [Fact]
    public void AGoalGivenToAMetaPredicateOfThePrelude_IsReached()
    {
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[]
            {
                Asks,
                Part("m_above", ":- public above/2.\nabove(X, R) :- R is X + 100.\n"),
                Part("m_below", ":- public below/2.\nbelow(X, R) :- R is X - 100.\n"),
                Part("m_opened", ":- public opened/0.\nopened.\n"),
                Part("m_worked", ":- public worked/1.\nworked(done).\n"),
                Part("m_closed", ":- public closed/0.\nclosed.\n"),
                Part("m_other", ":- public other/0.\nother.\n"),
            },
            EntryPoints = new[] { new PredicateRef("shown", 2), new PredicateRef("guarded", 1) },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        foreach (string module in new[] { "m_above", "m_below", "m_opened", "m_worked", "m_closed" })
            Assert.Contains(module, result.ReachedModules);
        Assert.Contains("m_other", result.UnreachableModules);

        var engine = Load(result);
        Assert.True(engine.Query("shown(5, R), R =:= 105.").Success);
        Assert.True(engine.Query("shown(-5, R), R =:= -105.").Success);
        Assert.True(engine.Query("guarded(R), R == done.").Success);
    }

    // A goal there is a meta-call: under arity_compat a predicate with no
    // clauses in the sources that is called only so links as an empty
    // dynamic one, as under call/1.
    [Fact]
    public void AGoalThereIsAMetaCall_UnderArity()
    {
        var obj = Compile(@"
            :- public picks/1.
            picks(X) :- ifthenelse(X > 0, later_fact(X), true).
            ", "picks", arity: true);
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj },
            EntryPoints = new[] { new PredicateRef("picks", 1) },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var note = Assert.Single(result.Diagnostics, d => d.Code == "arity_implicit_dynamic");
        Assert.Contains("later_fact/1", note.Message);

        var engine = Load(result);
        Assert.False(engine.Query("picks(1).").Success);
        Assert.True(engine.Query("assertz(later_fact(1)), picks(1).").Success);
    }

    private const string Blocks = @"
        :- c.
        int h_first(int);
        int h_second(int);
        int h_third(int);
        :- prolog.
        :- public chosen/1, third/1.
        chosen(X) :- ifthenelse(X > 0, first(X), second(X)), G = third(X), call(G).
        first(X) :- { r:int; r = 'h_first'(1); X is r }.
        second(X) :- { r:int; r = 'h_second'(1); X is r }.
        third(X) :- { r:int; r = 'h_third'(1); X is r }.
        ";

    // The functions of the blocks: of the two predicates called under
    // ifthenelse/3, and of the one only a goal built at run time calls.
    [Fact]
    public void TheNativeExports_AreOfEveryPredicateInTheBundle()
    {
        var obj = Compile(Blocks, "blocks", arity: true);
        string path = Path.Combine(Path.GetTempPath(), "shumway-exports-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var result = ShmoLinker.Link(new LinkConfig
            {
                Objects = new[] { obj },
                EntryPoints = new[] { new PredicateRef("chosen", 1) },
                NativeExportsPath = path,
            });
            Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            var lines = File.ReadAllLines(path).Where(l => !l.StartsWith(';')).ToArray();
            Assert.Equal(new[] { "h_first", "h_second", "h_third" }, lines);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
