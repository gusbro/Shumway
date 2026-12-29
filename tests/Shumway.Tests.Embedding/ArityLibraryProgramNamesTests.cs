using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040, Arity amendment: a name the program defines
/// public or dynamic is the program's, not <c>library(arity_compat)</c>'s:
/// in the module that defines it, in the others, in a meta-call and at the
/// top level. The names it does not define stay the library's.</summary>
public sealed class ArityLibraryProgramNamesTests
{
    // ctr_inc/2 of the library gives an integer; this one gives an atom.
    private const string Definer = @"
        :- public ctr_inc/2.
        :- public ask_definer/2.
        ctr_inc(_, programs).
        ask_definer(static, V) :- ctr_inc(1, V).
        ask_definer(meta, V) :- G = ctr_inc(1, V), call(G).
        ";

    private const string Caller = @"
        :- public ask/2.
        :- extrn ask_definer/2:far.
        ask(static, V) :- ctr_inc(1, V).
        ask(meta, V) :- G = ctr_inc(1, V), call(G).
        ask(definer_static, V) :- ask_definer(static, V).
        ask(definer_meta, V) :- ask_definer(meta, V).
        ask(librarys, V) :- ctr_set(2, 40), ctr_dec(2, _), ctr_is(2, V).
        ";

    private static (PrologEngine Engine, LinkResult Linked) Link()
    {
        var objects = new[] { ("definer", Definer), ("caller", Caller) }.Select(m =>
        {
            var r = ShmoCompiler.TryCompileSource(m.Item2, m.Item1, arityCompat: true);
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
        return (engine, linked);
    }

    [Theory]
    [InlineData("static")]
    [InlineData("meta")]
    [InlineData("definer_static")]
    [InlineData("definer_meta")]
    public void InALinkedProgram_ItsDefinitionRuns(string from)
    {
        var (engine, _) = Link();
        Assert.True(engine.Query($"ask({from}, V), V == programs.").Success);
    }

    [Fact]
    public void InALinkedProgram_TheTopLevelRunsItToo()
    {
        var (engine, _) = Link();
        Assert.True(engine.Query("ctr_inc(1, V), V == programs.").Success);
    }

    // A restore loads the program again.
    [Theory]
    [InlineData("static")]
    [InlineData("definer_meta")]
    public void AfterARestoredState_ItsDefinitionRunsStill(string from)
    {
        var (engine, _) = Link();
        byte[] state = engine.SaveStateToBytes();
        engine.RestoreStateFromBytes(state);
        Assert.True(engine.Query($"ask({from}, V), V == programs.").Success);
        Assert.True(engine.Query("ctr_inc(1, V), V == programs.").Success);
        Assert.True(engine.Query("ask(librarys, V), V =:= 39.").Success);
    }

    [Fact]
    public void TheNamesItDoesNotDefine_StayTheLibrarys()
    {
        var (engine, _) = Link();
        Assert.True(engine.Query("ask(librarys, V), V =:= 39.").Success);
        Assert.True(engine.Query("ctr_is(2, V), V =:= 39.").Success);
    }

    // The linker has nothing to compile again for the module that defines
    // the name, and an object loaded without it calls its own.
    [Fact]
    public void TheModuleThatDefinesIt_DoesNotImportIt()
    {
        var compiled = ShmoCompiler.TryCompileSource(Definer, "definer", arityCompat: true);
        Assert.True(compiled.Success);
        Assert.DoesNotContain(compiled.Object!.Imports, i => i.Pred == new PredicateRef("ctr_inc", 2));
        Assert.Contains(compiled.Object!.Imports,
            i => i.Pred == new PredicateRef("ctr_dec", 2) && i.Source == "arity_compat");
    }

    [Fact]
    public void TheLinkerSaysWhichDefinitionRuns()
    {
        var (_, linked) = Link();
        var note = Assert.Single(linked.Diagnostics, d => d.Code == "program_keeps_library_name");
        Assert.Contains("ctr_inc/2", note.Message);
        Assert.Contains("'definer'", note.Message);
    }

    [Theory]
    [InlineData("probe(static, V)")]
    [InlineData("probe(meta, V)")]
    [InlineData("ctr_inc(1, V)")]
    public void Consulted_ItsPublicDefinitionRuns(string goal)
    {
        var engine = new PrologEngine();
        engine.ConsultString(@"
            :- set_prolog_flag(arity_compat, true).
            :- public ctr_inc/2.
            ctr_inc(_, programs).
            probe(static, V) :- ctr_inc(1, V).
            probe(meta, V) :- G = ctr_inc(1, V), call(G).
            ");
        Assert.True(engine.Query(goal + ", V == programs.").Success);
        Assert.True(engine.Query("ctr_set(2, 40), ctr_dec(2, _), ctr_is(2, W), W =:= 39.").Success);
    }

    // The text consulted next does not declare the name, and imports the
    // library as every text under the flag does.
    [Fact]
    public void TextConsultedAfterTheDefinition_RunsItToo()
    {
        var engine = new PrologEngine();
        engine.ConsultString(@"
            :- set_prolog_flag(arity_compat, true).
            :- public ctr_inc/2.
            ctr_inc(_, programs).
            ");
        engine.ConsultString(@"
            later(static, V) :- ctr_inc(1, V).
            later(meta, V) :- G = ctr_inc(1, V), call(G).
            ");
        Assert.True(engine.Query("later(static, V), V == programs.").Success);
        Assert.True(engine.Query("later(meta, V), V == programs.").Success);
        Assert.True(engine.Query("ctr_inc(1, V), V == programs.").Success);
    }
}
