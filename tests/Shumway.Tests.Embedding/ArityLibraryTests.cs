using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040, amendment of 2026-12-07: <c>library(arity_compat)</c> holds the
/// predicates of the dialect, and a program under <c>arity_compat</c> imports
/// it without asking. Its <c>string/1</c> is true of an atom, which is what a
/// <c>$text$</c> reads as there, and hides the builtin for the importers
/// alone: the engine and a program without the flag keep the builtin, which
/// is true of a list of characters or codes.</summary>
public sealed class ArityLibraryTests
{
    private const string Asks = @"
        :- public ask/2.
        :- extrn other/1:far.
        ask(static_atom, R) :- ( string($abc$) -> R = yes ; R = no ).
        ask(static_list, R) :- ( string(""abc"") -> R = yes ; R = no ).
        ask(static_number, R) :- ( string(12) -> R = yes ; R = no ).
        ask(meta_atom, R) :- G = string(abc), ( call(G) -> R = yes ; R = no ).
        ask(meta_list, R) :- G = string(""abc""), ( call(G) -> R = yes ; R = no ).
        ask(other_module, R) :- other(R).
        ask(engine, R) :- ( catch(must_be(text, ""abc""), _, fail) -> R = yes ; R = no ).
        ";

    private const string Other = @"
        :- public other/1.
        other(R) :- ( string(abc) -> R = yes ; R = no ).
        ";

    private static PrologEngine Linked(params (string Module, string Source)[] modules)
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
            EntryPoints = new[] { new PredicateRef("ask", 2) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var engine = new PrologEngine();
        engine.LoadBundle(linked.Bundle!);
        return engine;
    }

    private static string Ask(PrologEngine engine, string goal)
    {
        var answer = engine.Query(goal);
        Assert.True(answer.Success, goal);
        return answer.Bindings["R"].ToString()!;
    }

    [Theory]
    [InlineData("static_atom", "yes")]
    [InlineData("static_list", "no")]
    [InlineData("static_number", "no")]
    [InlineData("meta_atom", "yes")]
    [InlineData("meta_list", "no")]
    [InlineData("other_module", "yes")]
    [InlineData("engine", "yes")]
    public void InALinkedProgram_AStringIsAnAtom(string call, string expected)
        => Assert.Equal(expected, Ask(Linked(("asks", Asks), ("other", Other)), $"ask({call}, R)."));

    [Fact]
    public void AModuleCompiledUnderTheFlag_RecordsTheImport()
    {
        var compiled = ShmoCompiler.TryCompileSource(Other, "other", arityCompat: true);
        Assert.True(compiled.Success);
        Assert.Contains(compiled.Object!.Imports,
            i => i.Pred == new PredicateRef("string", 1) && i.Source == "arity_compat");
        Assert.Contains(compiled.Object!.LibraryDeps, d => d.LibName == "arity_compat" && d.Baked);
    }

    [Fact]
    public void AfterTheProgramIsLoaded_TheTopLevelMeansTheSame()
    {
        var engine = Linked(("asks", Asks), ("other", Other));
        Assert.True(engine.Query("string(abc).").Success);
        Assert.False(engine.Query("string(\"abc\").").Success);
    }

    [Fact]
    public void ConsultedUnderTheFlag_AStringIsAnAtom()
    {
        var engine = new PrologEngine();
        Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        engine.ConsultString("is_string(X) :- string(X).\n");
        Assert.True(engine.Query("is_string(abc).").Success);
        Assert.False(engine.Query("is_string(\"abc\").").Success);
        Assert.True(engine.Query("G = string(abc), call(G).").Success);
    }

    [Fact]
    public void WithoutTheFlag_TheBuiltinStands_UntilTheLibraryIsAskedFor()
    {
        var engine = new PrologEngine();
        engine.ConsultString("is_string(X) :- string(X).\n");
        Assert.False(engine.Query("is_string(abc).").Success);
        Assert.True(engine.Query("is_string(\"abc\").").Success);

        var asked = new PrologEngine();
        asked.ConsultString(":- use_module(library(arity_compat)).\nis_string(X) :- string(X).\n");
        Assert.True(asked.Query("is_string(abc).").Success);
        Assert.False(asked.Query("is_string(\"abc\").").Success);
    }

    // The file a program keeps its own compatibility predicates in is likely
    // to be called after the dialect.
    [Fact]
    public void AProgramModuleNamedAfterTheDialect_IsAModuleLikeAnyOther()
    {
        var engine = Linked(("asks", @"
            :- public ask/2.
            :- extrn text_of/2:far.
            ask(own, R) :- text_of(abc, R).
            "), ("arity", @"
            :- public text_of/2.
            text_of(X, R) :- ( string(X) -> R = text ; R = other ).
            "));
        Assert.Equal("text", Ask(engine, "ask(own, R)."));
    }

    // A module's own predicate comes before what it imports.
    [Fact]
    public void AModulesOwnString_ComesBeforeTheLibrarys()
    {
        var engine = Linked(("asks", @"
            :- public ask/2.
            ask(own, R) :- ( string(abc) -> R = librarys ; R = own ).
            string(_) :- fail.
            "));
        Assert.Equal("own", Ask(engine, "ask(own, R)."));
    }
}
