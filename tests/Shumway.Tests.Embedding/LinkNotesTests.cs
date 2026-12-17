using System;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What a link did that is no problem (a module pulled from a
/// library, a predicate linked as dynamic, a module recompiled) is a note:
/// <c>shumway-link</c> prints warnings and errors, the notes with
/// <c>--verbose</c>, and the map records them always. A link of a large
/// program printed hundreds of them, and the warnings were lost among
/// them. Under arity_compat a predicate the program asserts clauses to is
/// not reported as undeclared.</summary>
public sealed class LinkNotesTests
{
    private static ShmoObject Arity(string source, string module)
    {
        var r = ShmoCompiler.TryCompileSource(source, module, ShmoBuildMode.Release, arityCompat: true);
        Assert.True(r.Success, string.Join("; ", r.Errors.Select(e => e.Message)));
        return r.Object!;
    }

    private const string Reads = @"
        :- public reads/1.
        reads(X) :- call(kept_i(X)), call(lone_i(X)).
        ";

    // In another module, and under a control construct and a meta-call: the
    // assert is found wherever it is written.
    private const string Fills = @"
        :- public fills/1.
        fills(X) :- ( X > 0 -> findall(X, assertz(kept_i(X)), _) ; true ).
        ";

    [Fact]
    public void APredicateTheProgramAsserts_IsNotReportedAsUndeclared()
    {
        var objects = new[] { Arity(Reads, "reads"), Arity(Fills, "fills") };
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = objects,
            EntryPoints = new[] { new PredicateRef("reads", 1), new PredicateRef("fills", 1) },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var notes = result.Diagnostics.Where(d => d.Code == "arity_implicit_dynamic").ToList();
        Assert.Equal(2, notes.Count);
        Assert.All(notes, n => Assert.Equal(LinkSeverity.Info, n.Severity));

        string kept = notes.Single(n => n.Message.Contains("kept_i/1")).Message;
        Assert.DoesNotContain("undeclared", kept);
        Assert.Contains("asserted in 'fills'", kept);
        // Nothing in the program gives this one a clause.
        Assert.Contains("undeclared", notes.Single(n => n.Message.Contains("lone_i/1")).Message);

        // Both are in the map, under what they are.
        string map = ShmoBundleMap.GenerateText(result.LinkedObjects, new[] { new PredicateRef("reads", 1) }, result);
        Assert.Contains("### Predicates with no clauses in the sources, linked as dynamic (2)", map);
        Assert.Contains("kept_i/1", map);
        Assert.Contains("lone_i/1", map);

        var engine = new PrologEngine();
        engine.LoadBundle(BundleReader.FromBytes(result.Bytes!));
        Assert.False(engine.Query("reads(1).").Success);
        Assert.True(engine.Query("fills(1), assertz(lone_i(1)), reads(1).").Success);
    }

    // What a module asserts is in its object: each form of assert, a rule
    // as a fact, and it is read back from the object's bytes.
    [Fact]
    public void WhatAModuleAsserts_IsInItsObject()
    {
        var obj = Arity(@"
            :- public adds/1.
            adds(X) :- assert(first_i(X)), assertz(first_i(X, X)), asserta(second_i), assertz((third_i(X, Y) :- Y is X + 1)),
                assert(fourth_i(X), 0), \+ assertz(fifth_i(X)), retract(only_retracted_i(X)),
                assertz(X), assertz(other:sixth_i(X)).
            ", "adds");
        var expected = new[] { "fifth_i/1", "first_i/1", "first_i/2", "fourth_i/1", "second_i/0", "third_i/2" };
        Assert.Equal(expected, obj.Asserted.Select(p => p.ToString()).ToArray());
        var read = ShmoReader.FromBytes(ShmoWriter.ToBytes(obj));
        Assert.Equal(expected, read.Asserted.Select(p => p.ToString()).ToArray());
        // The copies the tools make of an object keep it.
        Assert.Equal(expected, obj.WithRecipe(BundleRecipe.Host).Asserted.Select(p => p.ToString()).ToArray());
        Assert.Equal(expected,
            obj.WithInitializationGoal(new Shumway.Compiler.Ast.AtomTerm("true")).Asserted.Select(p => p.ToString()).ToArray());
    }

    // A clause of a dynamic predicate asserts too.
    [Fact]
    public void AnAssertInADynamicClause_IsInTheObject()
    {
        var obj = Arity(@"
            :- dynamic note_rule/1.
            note_rule(X) :- assertz(from_note_rule(X)).
            ", "rules");
        Assert.Equal(new[] { "from_note_rule/1" }, obj.Asserted.Select(p => p.ToString()).ToArray());
    }

    // The three kinds of note a large link has by the hundred, each under
    // its own heading in the map. The module is compiled again for its
    // trailing cut, and what it asserts is still known after that.
    [Fact]
    public void TheMapNamesEachKindOfNote()
    {
        var main = Arity(@"
            :- public reads/1.
            reads(X) :- call(kept_i(X)), sure(X), from_part(X), assertz(kept_i(X)).
            sure(X) :- X > 0, !.
            ", "main");
        var part = Arity(@"
            :- public from_part/1.
            from_part(_).
            ", "part");
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { main },
            Libraries = new[] { new LinkLibrary("parts.shum", new[] { part }) },
            EntryPoints = new[] { new PredicateRef("reads", 1) },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        string map = ShmoBundleMap.GenerateText(result.LinkedObjects, new[] { new PredicateRef("reads", 1) }, result);
        Assert.Contains("### Predicates with no clauses in the sources, linked as dynamic (1)", map);
        Assert.Contains("asserted in 'main'", map);
        Assert.Contains("### Modules pulled from library archives (1)", map);
        Assert.Contains("pulled module 'part' from library 'parts.shum'", map);
        Assert.Contains("### Modules recompiled without their redundant trailing cuts (1)", map);
        // A kind with no name of its own goes under its code.
        Assert.Contains("### prune_seeds (1)", map);
    }

    // A module that does not stay in the bundle asserts nothing in it.
    [Fact]
    public void AnAssertInADroppedModule_DoesNotCount()
    {
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { Arity(Reads, "reads"), Arity(Fills, "fills") },
            EntryPoints = new[] { new PredicateRef("reads", 1) },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Contains("fills", result.UnreachableModules);
        var kept = Assert.Single(result.Diagnostics,
            d => d.Code == "arity_implicit_dynamic" && d.Message.Contains("kept_i/1"));
        Assert.Contains("undeclared", kept.Message);

        // A warning is no note: the tool prints it, and the map has it
        // where it had it.
        Assert.Contains(result.Diagnostics, d => d.Code == "unreachable_module" && d.Severity == LinkSeverity.Warning);
        string map = ShmoBundleMap.GenerateText(result.LinkedObjects, new[] { new PredicateRef("reads", 1) }, result);
        Assert.Contains("## Notes of the link", map);
        Assert.DoesNotContain("### unreachable_module", map);
    }
}
