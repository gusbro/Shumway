using System.Linq;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-059: which system predicates a program may define, in the
/// global module and in a named module, what the load reports, and what the
/// introspection shows afterwards.</summary>
public sealed class RedefinitionRulesTests
{
    private static (PrologEngine Engine, string Warnings) Load(string source)
    {
        var warnings = new System.IO.StringWriter();
        var e = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
        e.ConsultString(source);
        return (e, warnings.ToString());
    }

    private static bool Refused(string warnings, string pi)
        => warnings.Contains($"no permission to modify static procedure ({pi.Replace("/", ")/")}");

    [Theory]
    [InlineData("call(_) :- true.", "call/1")]            // control
    [InlineData("atom_length(_, 42).", "atom_length/2")]  // ISO, C#
    [InlineData("findall(_, _, []).", "findall/3")]        // ISO, prelude
    [InlineData("between(_, _, 1).", "between/3")]         // engine, C#
    [InlineData("length(_, 42).", "length/2")]             // engine, prelude
    public void TheGlobalModuleCannotDefineASystemPredicate(string clause, string pi)
    {
        var (e, w) = Load(clause);
        Assert.True(Refused(w, pi), $"no error for {pi}: {w}");
        Assert.False(e.Query("predicate_property(" + pi.Split('/')[0]
            + "(" + string.Join(",", Enumerable.Repeat("_", int.Parse(pi.Split('/')[1])))
            + "), redefined).").Success);
    }

    [Theory]
    [InlineData("member(mine, _).", "member/2", "findall(X, member(X, [a]), L), L == [mine].")]
    [InlineData("append(_, _, mine).", "append/3", "append([a], [b], L), L == mine.")]
    public void TheGlobalModuleRedefinesALibraryPredicateWithAWarning(
        string clause, string pi, string check)
    {
        var (e, w) = Load(clause);
        Assert.Contains($"% {pi}: the definition in ", w);
        Assert.Contains("overrides the library predicate", w);
        Assert.True(e.Query(check).Success, check);
    }

    [Fact]
    public void AModuleDefinesEngineAndLibraryPredicatesSilentlyButNeverIso()
    {
        var (e, w) = Load("""
            :- module(m, [t/3]).
            between(_, _, own).
            member(own, _).
            atom_length(_, 42).
            t(B, M, N) :- between(1, 2, B), member(M, [a]), atom_length(abc, N).
            """);
        Assert.True(Refused(w, "atom_length/2"), w);
        Assert.DoesNotContain("between", w);
        Assert.DoesNotContain("overrides", w);
        Assert.True(e.Query("m:t(B, M, N), B == own, M == own, N == 3.").Success);
        // Outside the module the system's predicates are untouched.
        Assert.True(e.Query("between(1, 2, X), X == 1, member(Y, [a]), Y == a.").Success);
    }

    [Fact]
    public void TheIntrospectionShowsTheProgramsDefinition()
    {
        var (e, _) = Load("member(mine, _).");
        var sw = new System.IO.StringWriter();
        e.Out = sw;
        Assert.True(e.Query("listing(member/2).").Success);
        Assert.Contains("member(mine, _)", sw.ToString());
        Assert.True(e.Query("findall(P, predicate_property(member(_, _), P), L), "
                            + "L == [static, defined, redefined].").Success);
        Assert.True(e.Query("current_predicate(member/2).").Success);
        Assert.True(e.Query("predicate_property(atom_length(_, _), built_in), "
                            + "predicate_property(atom_length(_, _), iso).").Success);
    }

    [Fact]
    public void TheLibraryKeepsItsOwnDefinitions()
    {
        // nonmember/2 calls member/2: the library's, not the program's.
        var (e, _) = Load("member(mine, _).");
        Assert.True(e.Query("nonmember(mine, [a]).").Success);
    }

    [Fact]
    public void ADialectLibraryKeepsTheSystemsIsoPredicatesWithoutAReport()
    {
        // Another system's library implementing a standard predicate in Prolog
        // (Scryer's dcgs defines phrase/2,3): the clauses go, ours stays, and the
        // load is clean. The same file without a dialect is a program's text.
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "shumway-adr059-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "mydcgs.pl"),
                ":- module(mydcgs, [phrase/2, greet//0]).\n"
                + "phrase(_, [broken]).\n"
                + "greet --> [hi].\n");
            var warnings = new System.IO.StringWriter();
            var e = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
            e.AddLibraryDirectory(dir, "scryer");
            Assert.True(e.Query("use_module(library(mydcgs)).").Success);
            Assert.DoesNotContain("permission", warnings.ToString());
            Assert.True(e.Query("phrase(greet, [hi]).").Success);

            var (_, w) = Load(System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "mydcgs.pl")));
            Assert.True(Refused(w, "phrase/2"), w);
        }
        finally { System.IO.Directory.Delete(dir, recursive: true); }
    }

    /// <summary>ISO 13211-1 section 8 with Cor.2, and 13211-3 8.18, by name and arity. The engine
    /// must classify exactly these as ISO: one missing is a predicate a module
    /// could redefine against the standard, one extra is a predicate of ours
    /// the standard does not freeze.</summary>
    private static readonly string[] IsoBuiltins =
    {
        "=/2", "unify_with_occurs_check/2", "\\=/2",
        "var/1", "atom/1", "integer/1", "float/1", "atomic/1", "compound/1", "nonvar/1",
        "number/1", "callable/1", "ground/1",
        "@=</2", "==/2", "\\==/2", "@</2", "@>/2", "@>=/2", "compare/3",
        "functor/3", "arg/3", "=../2", "copy_term/2", "term_variables/2", "subsumes_term/2",
        "acyclic_term/1",
        "is/2", "=:=/2", "=\\=/2", "</2", "=</2", ">/2", ">=/2",
        "clause/2", "current_predicate/1",
        "asserta/1", "assertz/1", "retract/1", "abolish/1", "retractall/1",
        "findall/3", "bagof/3", "setof/3",
        "current_input/1", "current_output/1", "set_input/1", "set_output/1",
        "open/3", "open/4", "close/1", "close/2", "flush_output/0", "flush_output/1",
        "stream_property/2", "at_end_of_stream/0", "at_end_of_stream/1", "set_stream_position/2",
        "get_char/1", "get_char/2", "get_code/1", "get_code/2", "peek_char/1", "peek_char/2",
        "peek_code/1", "peek_code/2", "put_char/1", "put_char/2", "put_code/1", "put_code/2",
        "nl/0", "nl/1",
        "get_byte/1", "get_byte/2", "peek_byte/1", "peek_byte/2", "put_byte/1", "put_byte/2",
        "read_term/2", "read_term/3", "read/1", "read/2", "write_term/2", "write_term/3",
        "write/1", "write/2", "writeq/1", "writeq/2", "write_canonical/1", "write_canonical/2",
        "op/3", "current_op/3", "char_conversion/2", "current_char_conversion/2",
        "\\+/1", "once/1", "repeat/0", "false/0",
        "call/2", "call/3", "call/4", "call/5", "call/6", "call/7", "call/8",
        "atom_length/2", "atom_concat/3", "sub_atom/5", "atom_chars/2", "atom_codes/2",
        "char_code/2", "number_chars/2", "number_codes/2",
        "set_prolog_flag/2", "current_prolog_flag/2", "halt/0", "halt/1",
        "sort/2", "keysort/2",
        "phrase/2", "phrase/3",
    };

    private static readonly string[] ControlConstructs =
        { ",/2", ";/2", "->/2", "!/0", "call/1", "true/0", "fail/0", "catch/3", "throw/1" };

    private static int Fid(string pi)
    {
        int slash = pi.LastIndexOf('/');
        return FunctorTable.Intern(AtomTable.Intern(pi[..slash], permanent: true).Id,
                                   int.Parse(pi[(slash + 1)..]));
    }

    [Fact]
    public void TheIsoCategoryIsExactlyTheStandards()
    {
        var e = new PrologEngine();
        e.Query("true.");
        foreach (string pi in IsoBuiltins)
            Assert.True(e.SystemKindOf(Fid(pi)) == PredicateKind.Iso,
                $"{pi} is {e.SystemKindOf(Fid(pi))?.ToString() ?? "unknown"}, not iso");
        foreach (string pi in ControlConstructs)
            Assert.True(e.SystemKindOf(Fid(pi)) == PredicateKind.Control,
                $"{pi} is {e.SystemKindOf(Fid(pi))?.ToString() ?? "unknown"}, not control");

        var declared = new HashSet<string>();
        foreach (var b in BuiltinsRegistry.AllEntries())
            if (b.Kind == PredicateKind.Iso) declared.Add($"{b.Name}/{b.Arity}");
        foreach (var d in PredicateDoc.Entries())
            if (d.Kind == PredicateKind.Iso) declared.Add($"{d.Name}/{d.Arity}");
        declared.ExceptWith(IsoBuiltins);
        Assert.True(declared.Count == 0, "declared iso but not in the standard: "
            + string.Join(", ", declared));
    }

    // A declaration is part of a definition: public, dynamic or multifile, a
    // name the text may not define is refused as its clauses are, the load
    // goes on, and assert adds nothing to the predicate.
    private const string AssertRefused =
        "catch((assertz(H), fail), error(permission_error(modify, static_procedure, _), _), true).";

    [Theory]
    [InlineData(":- dynamic call/1.", "call/1", "call(a)")]                         // control
    [InlineData(":- dynamic atom_length/2.", "atom_length/2", "atom_length(a, b)")] // ISO, C#
    [InlineData(":- multifile findall/3.", "findall/3", "findall(a, b, c)")]        // ISO, prelude
    [InlineData(":- dynamic between/3.", "between/3", "between(a, b, c)")]          // engine, C#
    [InlineData(":- multifile length/2.", "length/2", "length(a, b)")]              // engine, prelude
    [InlineData(":- public length/2.\nlength(_, 42).", "length/2", "length(a, b)")]
    public void TheGlobalModuleCannotDeclareASystemPredicate(string declaration, string pi, string head)
    {
        var (e, w) = Load(declaration + "\nprobe.");
        Assert.True(Refused(w, pi), $"no error for {pi}: {w}");
        Assert.True(e.Query("probe.").Success);
        Assert.True(e.Query("H = " + head + ", " + AssertRefused).Success, $"assertz({head})");
    }

    [Fact]
    public void AModuleDeclaresEngineAndLibraryPredicatesButNeverIso()
    {
        var (e, w) = Load("""
            :- module(m, [t/1]).
            :- dynamic between/3, member/2, atom_length/2.
            t(R) :- assertz(between(a, b, c)), assertz(member(a, b)), findall(X-Y, (clause(between(X, _, _), true), clause(member(Y, _), true)), R).
            """);
        Assert.True(Refused(w, "atom_length/2"), w);
        Assert.DoesNotContain("between", w);
        Assert.DoesNotContain("member", w);
        Assert.True(e.Query("m:t(R), R == [a-a].").Success);
        Assert.True(e.Query("H = atom_length(a, b), " + AssertRefused).Success);
    }

    // A goal the compiler lowers has no clauses to be static by; assert
    // leaves it alone all the same, from a query and from a clause.
    [Fact]
    public void AGoalTheCompilerLowers_TakesNoAssert()
    {
        var (e, _) = Load("t :- assertz(not(a)).");
        Assert.True(e.Query("H = not(a), " + AssertRefused).Success);
        Assert.True(e.Query(
            "catch((t, fail), error(permission_error(modify, static_procedure, _), _), true).").Success);
    }

    // What assert refuses, retract, retractall and abolish refuse too, with
    // the error and not a failure: not/1, the control constructs and \+/1,
    // none with clauses of its own.
    [Theory]
    [InlineData("retract(not(a))", "not/1")]
    [InlineData("retractall(not(_))", "not/1")]
    [InlineData("abolish(not/1)", "not/1")]
    [InlineData("retract((a, b))", "(',')/2")]
    [InlineData("retractall((_ ; _))", "(;)/2")]
    [InlineData("abolish((',')/2)", "(',')/2")]
    [InlineData("retract(\\+ a)", "(\\+)/1")]
    public void WhatAssertRefuses_RetractAndAbolishRefuse(string goal, string pi)
    {
        var (e, _) = Load($"t :- {goal}.");
        const string catcher = "error(permission_error(modify, static_procedure, PI), _)";
        Assert.True(e.Query($"catch(({goal}, fail), {catcher}, PI == {pi}).").Success, goal);
        Assert.True(e.Query($"catch((t, fail), {catcher}, PI == {pi}).").Success, "t :- " + goal);
    }

    [Theory]
    [InlineData(":- dynamic atom_length/2.", "atom_length", "atom_length(a, b)")]
    [InlineData(":- multifile call/1.", "call", "call(a)")]
    [InlineData(":- dynamic between/3.", "between", "between(a, b, c)")]
    [InlineData(":- public length/2.", "length", "length(a, b)")]
    public void ABundleCannotDeclareASystemPredicate(string declaration, string name, string head)
    {
        var r = ShmoCompiler.TryCompileSource(":- public probe/0.\n" + declaration + "\nprobe.\n", "decl");
        Assert.True(r.Success, string.Join("; ", r.Errors));
        Assert.Contains(r.Warnings, w => w.Message.Contains($"static procedure ({name})/"));
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { r.Object! },
            EntryPoints = new[] { new PredicateRef("probe", 0) },
        });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        var e = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = new System.IO.StringWriter() };
        e.LoadBundle(BundleReader.FromBytes(link.Bytes!));
        Assert.True(e.Query("probe.").Success);
        Assert.True(e.Query("H = " + head + ", " + AssertRefused).Success, $"assertz({head})");
    }

    // A clause for what no module defines goes from a bundle too; one for
    // an engine builtin is the module's own there.
    [Fact]
    public void ABundleCannotDefineAControlConstructOrAnIsoBuiltin()
    {
        var r = ShmoCompiler.TryCompileSource(
            ":- public probe/0.\nprobe.\natom_length(_, 42).\nbetween(_, _, own).\n", "decl");
        Assert.True(r.Success, string.Join("; ", r.Errors));
        Assert.Contains(r.Warnings, w => w.Message.Contains("static procedure (atom_length)/2"));
        Assert.DoesNotContain(r.Warnings, w => w.Message.Contains("between"));
        var defined = r.Object!.Defined.Select(d => d.Indicator).ToList();
        Assert.DoesNotContain(new PredicateRef("atom_length", 2), defined);
        Assert.Contains(new PredicateRef("between", 3), defined);
    }
}
