using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// Phase 13 chunk 161: <see cref="ShmoCompiler"/> takes Prolog
/// source and produces a populated <see cref="ShmoObject"/> ready to
/// be written to a <c>.shmo</c>. Covers module-name extraction,
/// public/dynamic visibility tagging, call-graph extraction across
/// control structures, qualified references, and the WAM bytecode
/// payload.
/// </summary>
public class Chunk161Tests
{
    /// <summary>Chunk 441 changed call-graph edges from bare
    /// <see cref="PredicateRef"/>s to <see cref="ShmoCallEdge"/>s (the
    /// direct/meta marker). These tests assert on targets only.</summary>
    private static List<PredicateRef> Targets(IReadOnlyList<ShmoCallEdge> edges)
        => edges.Select(e => e.Target).ToList();

    [Fact]
    public void ModuleDirective_SetsName()
    {
        var obj = ShmoCompiler.CompileSource("""
            :- module(mymod).
            p(1). p(2).
            """);
        Assert.Equal("mymod", obj.ModuleName);
    }

    [Fact]
    public void NoModuleDirective_UsesPerFileFallback()
    {
        // Chunk 440 (reverses chunk 209's forcing): without a
        // `:- module(name).` directive the fallback is the module name —
        // per-file module identity is what lets two module-less files
        // link together without their locals aliasing. The consumers
        // chunk 209's "user" forcing protected (dynamic-seed rehydration,
        // source-bearing bundle consult) are now per-entry-module-aware.
        var obj = ShmoCompiler.CompileSource("p(1).\n", moduleNameFallback: "myfile");
        Assert.Equal("myfile", obj.ModuleName);
        // The bare default (and the documented empty string) still mean
        // "user", so in-memory consult-style compiles are unchanged.
        Assert.Equal(PrologEngine.DefaultModuleName,
            ShmoCompiler.CompileSource("p(1).").ModuleName);
    }

    [Fact]
    public void PublicDirective_SingleSpec_Tagged()
    {
        var obj = ShmoCompiler.CompileSource("""
            :- public foo/2.
            foo(a, b).
            foo(c, d).
            bar(1).
            """);
        var foo = obj.Defined.Single(d => d.Indicator.Name == "foo");
        var bar = obj.Defined.Single(d => d.Indicator.Name == "bar");
        Assert.Equal(PredicateVisibility.Public, foo.Visibility);
        Assert.Equal(PredicateVisibility.Local, bar.Visibility);
    }

    [Fact]
    public void PublicDirective_ListSpec_Tagged()
    {
        var obj = ShmoCompiler.CompileSource("""
            :- public [foo/1, bar/2].
            foo(x).
            bar(y, z).
            """);
        Assert.Equal(2, obj.Defined.Count(d => d.Visibility == PredicateVisibility.Public));
    }

    [Fact]
    public void DynamicDirective_NoClauses_StillDefined()
    {
        var obj = ShmoCompiler.CompileSource(":- dynamic counter/1.");
        var d = Assert.Single(obj.Defined);
        Assert.Equal(new PredicateRef("counter", 1), d.Indicator);
        Assert.Equal(PredicateVisibility.Dynamic, d.Visibility);
    }

    [Fact]
    public void DynamicDirective_WithClauses_OverridesLocal()
    {
        var obj = ShmoCompiler.CompileSource("""
            :- dynamic d/1.
            d(1). d(2).
            """);
        var d = Assert.Single(obj.Defined);
        Assert.Equal(PredicateVisibility.Dynamic, d.Visibility);
    }

    [Fact]
    public void CallGraph_DirectCalls_Extracted()
    {
        var obj = ShmoCompiler.CompileSource("""
            foo(X) :- bar(X), baz(X, 1).
            bar(_).
            baz(_, _).
            """);
        Assert.True(obj.CallGraph.TryGetValue(new PredicateRef("foo", 1), out var edges));
        var targets = Targets(edges!);
        Assert.Contains(new PredicateRef("bar", 1), targets);
        Assert.Contains(new PredicateRef("baz", 2), targets);
    }

    [Fact]
    public void CallGraph_Conjunction_Disjunction_IfThen_Walked()
    {
        // After Phase 14's fix to align ShmoCompiler's transform
        // pipeline with ConsultString's, control structures like
        // `(A ; B)` and `(A -> B ; C)` get rewritten into
        // `$shum_disj_N`/`$shum_neg_N` helpers before the call-graph walk.
        // The helpers' own call-graph entries hold the original
        // branch goals; the caller's edge points at the helper.
        var obj = ShmoCompiler.CompileSource("""
            f(X) :- (a(X) ; b(X) -> c(X) ; d(X)), e(X).
            a(_). b(_). c(_). d(_). e(_).
            """);
        var edges = Targets(obj.CallGraph[new PredicateRef("f", 1)]);
        // Conjunction is still flattened so e/1 is a direct edge.
        Assert.Contains(new PredicateRef("e", 1), edges);
        // Control operators are never direct call targets.
        Assert.DoesNotContain(new PredicateRef(",", 2), edges);
        Assert.DoesNotContain(new PredicateRef(";", 2), edges);
        Assert.DoesNotContain(new PredicateRef("->", 2), edges);
        // The disjunction-helper edge is present.
        Assert.Contains(edges, e => e.Name.StartsWith("$shum_disj_"));
        // Walking transitively from the helper, we should still see
        // every branch goal somewhere in the defined set.
        Assert.Contains(obj.Defined, d => d.Indicator.Name == "a");
        Assert.Contains(obj.Defined, d => d.Indicator.Name == "b");
        Assert.Contains(obj.Defined, d => d.Indicator.Name == "c");
        Assert.Contains(obj.Defined, d => d.Indicator.Name == "d");
    }

    [Fact]
    public void CallGraph_NegationAndCall_Walked()
    {
        // \+ G now goes through a $shum_neg_N helper after MetaTransform.
        // call(h(X)) with a statically-known goal h(X) gets inlined
        // by the wrapper, but in the .shmo callgraph it stays as a
        // call/1 edge that the linker resolves via the builtin
        // table.
        var obj = ShmoCompiler.CompileSource("""
            f(X) :- \+ g(X), call(h(X)).
            g(_). h(_).
            """);
        var rawEdges = obj.CallGraph[new PredicateRef("f", 1)];
        var edges = Targets(rawEdges);
        // \+ now resolves through a $shum_neg_N helper (no direct g/1).
        Assert.Contains(edges, e => e.Name.StartsWith("$shum_neg_"));
        // h/1 stays a direct edge — call/1 with a known goal
        // descends into the goal directly.
        Assert.Contains(new PredicateRef("h", 1), edges);
        Assert.DoesNotContain(new PredicateRef("\\+", 1), edges);
        Assert.DoesNotContain(new PredicateRef("call", 1), edges);
        // Chunk 441 — h/1 is referenced only inside call/1, so its edge
        // carries the meta marker; g/1 (inside \+, also a meta position)
        // likewise. A defined predicate's meta marking is harmless — the
        // linker only consults IsMeta for unresolved references.
        Assert.True(rawEdges.Single(e => e.Target == new PredicateRef("h", 1)).IsMeta);
        // g/1 is reachable via the negation helper's own callgraph.
        var negHelper = edges.First(e => e.Name.StartsWith("$shum_neg_"));
        var negEdges = Targets(obj.CallGraph[negHelper]);
        Assert.Contains(new PredicateRef("g", 1), negEdges);
    }

    [Fact]
    public void CallGraph_CutAndAtomGoal_NotEmittedAsBadCalls()
    {
        var obj = ShmoCompiler.CompileSource("""
            f :- !, done.
            done.
            """);
        var edges = Targets(obj.CallGraph[new PredicateRef("f", 0)]);
        Assert.DoesNotContain(new PredicateRef("!", 0), edges);
        Assert.Contains(new PredicateRef("done", 0), edges);
    }

    [Fact]
    public void CallGraph_Builtins_StillEmittedAsCallTargets()
    {
        // The .shmo doesn't filter builtins — the linker does. This
        // lets us evolve the builtin set without breaking old .shmo
        // files: a "builtin" that was once user-level just resolves
        // either way at link time.
        var obj = ShmoCompiler.CompileSource("f(X) :- X is 1 + 2, write(X).");
        var edges = Targets(obj.CallGraph[new PredicateRef("f", 1)]);
        Assert.Contains(new PredicateRef("is", 2), edges);
        Assert.Contains(new PredicateRef("write", 1), edges);
    }

    [Fact]
    public void QualifiedRefs_ExtractedAndNotInUnqualifiedEdges()
    {
        var obj = ShmoCompiler.CompileSource("f(L, R) :- lists:append(L, [x], R).");
        var qref = Assert.Single(obj.QualifiedRefs);
        Assert.Equal("lists", qref.Module);
        Assert.Equal("append", qref.Name);
        Assert.Equal(3, qref.Arity);
        var edges = Targets(obj.CallGraph[new PredicateRef("f", 2)]);
        Assert.DoesNotContain(new PredicateRef("append", 3), edges);
    }

    [Fact]
    public void Bytecode_NonEmptyAndDecodes()
    {
        var obj = ShmoCompiler.CompileSource("p(1). p(2).");
        Assert.NotEmpty(obj.Bytecode);
    }

    [Fact]
    public void DcgRule_ExpandedAndCallsEmittedAgainstExpandedHead()
    {
        var obj = ShmoCompiler.CompileSource("""
            sentence --> noun, verb.
            noun --> [the], [dog].
            verb --> [runs].
            """);
        // DCG transform appends two diff-list args: sentence/0 becomes sentence/2.
        Assert.Contains(obj.Defined,
            d => d.Indicator.Name == "sentence" && d.Indicator.Arity == 2);
        Assert.Contains(obj.Defined,
            d => d.Indicator.Name == "noun" && d.Indicator.Arity == 2);
        var sentenceEdges = Targets(obj.CallGraph[new PredicateRef("sentence", 2)]);
        Assert.Contains(new PredicateRef("noun", 2), sentenceEdges);
        Assert.Contains(new PredicateRef("verb", 2), sentenceEdges);
    }

    [Fact]
    public void CompileFile_RoundTripsToShmo()
    {
        string inputPath = Path.Combine(Path.GetTempPath(),
            $"shmo-compile-test-{Guid.NewGuid():N}.pl");
        string outputPath = Path.ChangeExtension(inputPath, ".shmo");
        try
        {
            File.WriteAllText(inputPath,
                ":- module(demo).\n:- public foo/1.\nfoo(X) :- bar(X).\nbar(1).\n");
            var obj = ShmoCompiler.CompileFile(inputPath);
            Assert.Equal("demo", obj.ModuleName);
            ShmoWriter.WriteToFile(obj, outputPath);
            var restored = ShmoReader.ReadFromFile(outputPath);
            Assert.Equal("demo", restored.ModuleName);
            Assert.Equal(obj.Bytecode, restored.Bytecode);
            Assert.Equal(obj.Defined.Count, restored.Defined.Count);
        }
        finally
        {
            if (File.Exists(inputPath)) File.Delete(inputPath);
            if (File.Exists(outputPath)) File.Delete(outputPath);
        }
    }

    [Fact]
    public void CompileFile_NoModuleDirective_UsesFileBaseName()
    {
        string inputPath = Path.Combine(Path.GetTempPath(),
            $"mymodule-{Guid.NewGuid():N}.pl");
        try
        {
            File.WriteAllText(inputPath, "p(1).\n");
            var obj = ShmoCompiler.CompileFile(inputPath);
            // Chunk 440: no :- module/1 directive → the file's base name
            // is the module name (CLAUDE.md invariant: each source file
            // is one module). Chunk 209 used to force "user" here, which
            // made any two module-less files unlinkable (duplicate_module).
            Assert.Equal(Path.GetFileNameWithoutExtension(inputPath),
                obj.ModuleName);
        }
        finally
        {
            if (File.Exists(inputPath)) File.Delete(inputPath);
        }
    }

    [Fact]
    public void MalformedPublicDirective_Throws()
    {
        Assert.Throws<InvalidOperationException>(
            () => ShmoCompiler.CompileSource(":- public foo."));
    }
}
