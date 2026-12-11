using System.Linq;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>ifthen/2</c> and <c>ifthenelse/3</c> are control constructs, as
/// <c>(C -&gt; T ; true)</c> and <c>(C -&gt; T ; E)</c> are: a cut in Then or
/// Else cuts the clause they are written in, in a clause, in a goal built at
/// run time, in an asserted clause, in a module and in a bundle, interpreted
/// or compiled. A cut in the condition stays in it, and a Then that is a
/// variable when the clause is compiled is a call/1. They were predicates of
/// the prelude, and a cut in Then or Else cut only them.</summary>
public sealed class IfThenCutTests
{
    private const string Program = @"
        :- public by_then/1, by_then_of_else/1, by_else/1, classify/2.
        :- public collected/1, built/1, built_else/1, nested/1.
        item(1). item(2). item(3).
        by_then(X) :- item(X), ifthen(X >= 2, !).
        by_then_of_else(X) :- item(X), ifthenelse(X >= 2, !, true).
        by_else(X) :- item(X), ifthenelse(X < 2, true, !).
        written_out(X) :- item(X), ( X >= 2 -> ! ; true ).
        classify(X, K) :- ifthenelse(X < 0, (!, K = negative), fail).
        classify(_, other).
        collected(L) :- findall(X, (item(X), ifthen(X >= 2, !)), L).
        built(L) :- G = (item(X), ifthen(X >= 2, !)), findall(X, G, L).
        built_else(L) :- G = (item(X), ifthenelse(X < 2, true, !)), findall(X, G, L).
        nested(L) :- findall(X, (item(X), ifthen(X >= 2, ifthenelse(X >= 3, true, !))), L).
        cut_in_condition(L) :- findall(X, (item(X), ifthen((member(_, [a, b]), !), true)), L).
        then_bound_later(L) :- findall(X, (T = !, item(X), ifthen(X >= 2, T)), L).
        ";

    private static readonly string[] Checks =
    {
        "findall(X, by_then(X), L), L == [1, 2].",
        "findall(X, by_then_of_else(X), L), L == [1, 2].",
        "findall(X, by_else(X), L), L == [1, 2].",
        "findall(X, written_out(X), L), L == [1, 2].",
        "findall(K, classify(-1, K), L), L == [negative].",
        "findall(K, classify(1, K), L), L == [other].",
        "collected(L), L == [1, 2].",
        "built(L), L == [1, 2].",
        "built_else(L), L == [1, 2].",
        "nested(L), L == [1, 2].",
        "cut_in_condition(L), L == [1, 2, 3].",
        "then_bound_later(L), L == [1, 2, 3].",
        "findall(X, (item(X), ifthen(X >= 2, !)), L), L == [1, 2].",
        "G = (item(X), ifthenelse(X >= 2, !, true)), findall(X, G, L), L == [1, 2].",
    };

    // The program's, and the prelude's that run a goal built at run time.
    private static readonly (string Name, int Arity)[] Predicates =
    {
        ("by_then", 1), ("by_then_of_else", 1), ("by_else", 1), ("classify", 2),
        ("collected", 1), ("built", 1), ("built_else", 1), ("nested", 1),
        ("$call_conj", 3), ("$call_ifthen", 3), ("$call_ifthenelse", 4),
    };

    private static void AllHold(PrologEngine e, string when)
    {
        foreach (string check in Checks)
            Assert.True(e.Query(check).Success, $"{check} ({when})");
    }

    [Theory]
    [InlineData(0)]   // the interpreter
    [InlineData(1)]   // compiled from the second call on
    public void ACutInThenOrElse_CutsTheClause(int threshold)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = threshold;
        e.IlPromotion.BackgroundCompilation = false;
        if (threshold > 0)
        {
            // The prelude's compiled code too, once it is hot.
            e.IlPromotion.PersistedThreshold = 1;
            e.IlPromotion.PersistedCallsPerByte = 0;
        }
        e.ConsultString(Program);
        for (int i = 0; i < 5; i++) AllHold(e, $"call {i}");
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        AllHold(e, "after the promotions");
        foreach (var (name, arity) in Predicates)
        {
            int fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
            Assert.True(e.IlPromotion.IsPromoted(fid) == (threshold > 0),
                $"{name}/{arity} promoted: {e.IlPromotion.IsPromoted(fid)}");
        }
    }

    [Fact]
    public void InAnAssertedClause_TheCutCutsIt()
    {
        var e = new PrologEngine();
        e.ConsultString("item(1). item(2). item(3).");
        Assert.True(e.Query("assertz((later(X) :- item(X), ifthen(X >= 2, !))).").Success);
        Assert.True(e.Query("assertz((later_else(X) :- item(X), ifthenelse(X < 2, true, !))).").Success);
        Assert.True(e.Query("findall(X, later(X), L), L == [1, 2].").Success);
        Assert.True(e.Query("findall(X, later_else(X), L), L == [1, 2].").Success);
    }

    [Fact]
    public void InAModule_TheCutCutsTheClause()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- module(cuts, [written/1, built/1]).
            piece(1). piece(2). piece(3).
            written(L) :- findall(X, (piece(X), ifthen(X >= 2, !)), L).
            built(L) :- G = (piece(X), ifthenelse(X < 2, true, !)), findall(X, G, L).
            """);
        Assert.True(e.Query("cuts:written(L), L == [1, 2].").Success);
        Assert.True(e.Query("cuts:built(L), L == [1, 2].").Success);
    }

    // A control construct is no program's to define: where a definition of
    // another system predicate is refused it is refused, and under
    // arity_compat, where the program's would win, it is dropped with the
    // warning of a builtin. Either way the construct runs.
    [Theory]
    [InlineData(false, "no permission to modify static procedure (ifthen)/2")]
    [InlineData(true, "redefinition of builtin ifthen/2 ignored")]
    public void AProgramsOwnDefinition_IsNotTaken(bool arity, string warning)
    {
        var warnings = new System.IO.StringWriter();
        var e = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString("""
            ifthen(C, T) :- write(own), C, !, T.
            ifthen(_, _).
            item(1). item(2). item(3).
            by_then(X) :- item(X), ifthen(X >= 2, !).
            """);
        Assert.Contains(warning, warnings.ToString());
        Assert.True(e.Query("findall(X, by_then(X), L), L == [1, 2].").Success);
        Assert.DoesNotContain("own", e.Out.ToString());
    }

    [Fact]
    public void AModulesOwnDefinition_IsRefused()
    {
        var warnings = new System.IO.StringWriter();
        var e = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
        e.ConsultString("""
            :- module(owns, [by_then/1]).
            ifthenelse(_, _, _) :- write(own).
            item(1). item(2). item(3).
            by_then(L) :- findall(X, (item(X), ifthenelse(X >= 2, !, true)), L).
            """);
        Assert.Contains("no permission to modify static procedure (ifthenelse)/3", warnings.ToString());
        Assert.True(e.Query("owns:by_then(L), L == [1, 2].").Success);
    }

    [Fact]
    public void InABundle_TheCutCutsTheClause()
    {
        var r = ShmoCompiler.TryCompileSource(Program, "cuts");
        Assert.True(r.Success, string.Join("; ", r.Errors));
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { r.Object! },
            EntryPoints = new[]
            {
                new PredicateRef("by_then", 1), new PredicateRef("built", 1),
                new PredicateRef("built_else", 1), new PredicateRef("collected", 1),
            },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(result.Bytes!));
        Assert.True(e.Query("findall(X, by_then(X), L), L == [1, 2].").Success);
        Assert.True(e.Query("built(L), L == [1, 2].").Success);
        Assert.True(e.Query("built_else(L), L == [1, 2].").Success);
        Assert.True(e.Query("collected(L), L == [1, 2].").Success);
    }

    // An engine that starts from the bundle runs on the prelude it carries,
    // pruned to what the program reaches: the helpers a goal built at run
    // time goes to are kept, though nothing calls them by name.
    [Fact]
    public void InABundleWithThePreludePruned_AGoalBuiltAtRunTimeCutsTheClause()
    {
        var r = ShmoCompiler.TryCompileSource(Program, "cuts");
        Assert.True(r.Success, string.Join("; ", r.Errors));
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { r.Object! },
            EntryPoints = new[] { new PredicateRef("built", 1), new PredicateRef("built_else", 1) },
            BakePrelude = true,
            PrunePrelude = true,
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(BundleWriter.ToBytes(result.Bundle!)));
        Assert.True(e.Query("built(L), L == [1, 2].").Success);
        Assert.True(e.Query("built_else(L), L == [1, 2].").Success);
    }

    // Nothing a program declares makes them its own: not dynamic, where
    // assert would add to them; not public, where the prelude's is the
    // other public of the name.
    private const string Declared = """
        item(1). item(2). item(3).
        by_then(L) :- findall(X, (item(X), ifthen(X >= 2, !)), L).
        """;

    private const string NothingAdded =
        @"\+ catch(assertz(ifthen(c, d)), _, fail), \+ catch(assertz(ifthenelse(c, d, e)), _, fail),"
        + @" \+ catch(retract(ifthen(_, _)), _, fail), by_then(L), L == [1, 2].";

    [Theory]
    [InlineData(false, ":- dynamic ifthen/2, ifthenelse/3.")]
    [InlineData(true, ":- dynamic ifthen/2, ifthenelse/3.")]
    [InlineData(false, ":- multifile ifthen/2, ifthenelse/3.")]
    [InlineData(true, ":- multifile ifthen/2, ifthenelse/3.")]
    [InlineData(false, ":- public ifthen/2.\nifthen(c, d).")]
    [InlineData(true, ":- public ifthen/2.")]
    [InlineData(true, ":- visible ifthenelse/3.\nifthenelse(c, d, e).")]
    public void ADeclarationOfTheirs_IsRefused(bool arity, string declaration)
    {
        var warnings = new System.IO.StringWriter();
        var e = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(declaration + "\n" + Declared);
        Assert.Contains(arity ? "redefinition of builtin" : "no permission to modify static procedure",
            warnings.ToString());
        // One report per name and kind: a declaration and the clauses after it
        // under arity_compat are one redefinition.
        var lines = warnings.ToString().Split('\n', System.StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(lines.Length, lines.Distinct().Count());
        Assert.True(e.Query(NothingAdded).Success);
    }

    [Fact]
    public void ADeclarationOfTheirs_InATextConsultedUnderArity_IsRefused()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ifthen-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            string file = System.IO.Path.Combine(dir, "decl.pl").Replace('\\', '/');
            System.IO.File.WriteAllText(file, ":- dynamic ifthen/2.\nifthen(x, y).\n");
            var warnings = new System.IO.StringWriter();
            var e = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
            Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
            e.ConsultString(Declared);
            Assert.True(e.Query($"reconsult('{file}').").Success);
            Assert.Contains("redefinition of builtin ifthen/2 ignored", warnings.ToString());
            Assert.True(e.Query(NothingAdded).Success);
        }
        finally { System.IO.Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeclarationOfTheirs_InABundle_IsRefused(bool arity)
    {
        var r = ShmoCompiler.TryCompileSource(
            ":- public by_then/1.\n:- dynamic ifthen/2.\n:- public ifthenelse/3.\nifthenelse(c, d, e).\n" + Declared,
            "decl", arityCompat: arity);
        Assert.True(r.Success, string.Join("; ", r.Errors));
        Assert.Contains(r.Warnings, w => w.Message.Contains(
            arity ? "redefinition of builtin ifthen/2" : "static procedure (ifthen)/2"));
        Assert.Contains(r.Warnings, w => w.Message.Contains(
            arity ? "redefinition of builtin ifthenelse/3" : "static procedure (ifthenelse)/3"));
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { r.Object! },
            EntryPoints = new[] { new PredicateRef("by_then", 1) },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.DoesNotContain(result.Diagnostics, d => d.Message.Contains("ifthen"));
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(result.Bytes!));
        Assert.True(e.Query(NothingAdded).Success);
    }
}
