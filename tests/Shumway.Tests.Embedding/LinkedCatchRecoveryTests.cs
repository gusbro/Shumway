using System.Linq;
using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// The recovery goal of a catch/3 is a helper of its clause, held as a term
/// until something is thrown. Each file numbers its helpers from one, so the
/// term has to name its module: a bare name ran the helper of that number of
/// another module of the program, or of the prelude, which is a linked
/// module as well.
/// </summary>
public sealed class LinkedCatchRecoveryTests
{
    private static PrologEngine Load(bool compiledIl, PredicateRef entry, params (string Name, string Text)[] files)
    {
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = files.Select(f => ShmoCompiler.CompileSource(f.Text, f.Name)).ToArray(),
            EntryPoints = new[] { entry },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics));
        byte[] bytes = BundleWriter.ToBytes(result.Bundle!, includeCompiledBytecode: true, includeCompiledIl: compiledIl);
        var engine = new PrologEngine();
        engine.LoadBundle(BundleReader.FromBytes(bytes));
        return engine;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachModule_RunsItsOwnRecovery(bool compiledIl)
    {
        const string text = @"
            :- module(NAME, [pNAME/2]).
            pNAME(X, Y) :- catch(fails_with(X), err(V), Y is V + ADD).
            fails_with(X) :- throw(err(X)).";
        var engine = Load(compiledIl, new PredicateRef("run", 1),
            ("main", @"
                :- module(main, [run/1]).
                :- use_module(a, [pa/2]).
                :- use_module(b, [pb/2]).
                run(X-Y) :- pa(5, X), pb(5, Y)."),
            ("a", text.Replace("NAME", "a").Replace("ADD", "100")),
            ("b", text.Replace("NAME", "b").Replace("ADD", "200")));
        Assert.True(engine.Query("run(P), P == 105-205.").Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FilesWithoutAModuleLine_RunTheirOwnRecovery(bool compiledIl)
    {
        const string text = @"
            :- public(pNAME/2).
            pNAME(X, Y) :- catch(NAME_fails_with(X), err(V), Y is V + ADD).
            NAME_fails_with(X) :- throw(err(X)).";
        var engine = Load(compiledIl, new PredicateRef("run", 1),
            ("main", @":- public(run/1). run(X-Y) :- pa(5, X), pb(5, Y)."),
            ("a", text.Replace("NAME", "a").Replace("ADD", "100")),
            ("b", text.Replace("NAME", "b").Replace("ADD", "200")));
        Assert.True(engine.Query("run(P), P == 105-205.").Success);
    }

    // One file is enough: the prelude's catch/3 goals have numbers too, and
    // `fail` for a recovery. The clauses go past every number it has.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoRecoveryOfAFile_IsThePreludes(bool compiledIl)
    {
        Assert.NotNull(LibraryBundles.BakedPrelude);
        var text = new StringBuilder(":- public(wrong/1).\n");
        for (int i = 1; i <= 600; i++)
            text.Append("c(").Append(i).Append(") :- catch(throw(e), e, true).\n");
        text.Append("wrong(L) :- findall(I, ( between(1, 600, I), \\+ c(I) ), L).\n");
        var engine = Load(compiledIl, new PredicateRef("wrong", 1), ("one", text.ToString()));
        Assert.True(engine.Query("wrong(L), L == [].").Success);
    }

    // The clauses of a dynamic predicate keep their bare head, and so do the
    // helpers the engine makes for them: the two have to agree there as well.
    [Fact]
    public void ClausesOfADynamicPredicate_RunTheirOwnRecovery()
    {
        const string text = @"
            :- public(sNAME/1).
            :- dynamic(dNAME/1).
            dNAME(X) :- catch(throw(e), e, X = NAME).
            sNAME(X) :- dNAME(X).
            sNAME(X) :- assertz((dNAME(Y) :- catch(throw(f), f, Y = new_NAME))),
                        findall(Z, dNAME(Z), X).";
        var engine = Load(false, new PredicateRef("run", 1),
            ("main", @":- public(run/1). run([A, B, C, D]) :- findall(X, sa(X), [A, C]), findall(X, sb(X), [B, D])."),
            ("a", text.Replace("NAME", "a")),
            ("b", text.Replace("NAME", "b")));
        Assert.True(engine.Query("run(P), P == [a, b, [a,new_a], [b,new_b]].").Success);
    }
}
