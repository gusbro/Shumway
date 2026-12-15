using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// A bundle linked from Arity-compiled modules must keep Arity CALL
/// semantics at runtime: a call to an undefined (or abolished) predicate
/// fails. The <c>.shmo</c> carries a per-module ArityCompat bit; the
/// linker ORs it into <see cref="Bundle.ArityCompat"/>, both bundle
/// writers persist it, and <see cref="PrologEngine.LoadBundle(Bundle)"/>
/// sets <c>unknown=fail</c> and turns <c>arity_compat</c> on: the program
/// reads at run time the text its sources are written in (ADR-040).
/// </summary>
public class ArityBundleSemanticsTests
{
    private static Bundle LinkArityProgram()
    {
        var r1 = ShmoCompiler.TryCompileSource(
            ":- dynamic f/1.\n"
            + ":- public main/0.\n"
            + "main :- assertz(f(1)), abolish(f/1).\n",
            "am1", arityCompat: true);
        Assert.True(r1.Success, string.Join("; ", r1.Errors));
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { r1.Object! },
            EntryPoints = new[] { new PredicateRef("main", 0) },
        });
        Assert.True(result.Success);
        return result.Bundle!;
    }

    [Fact]
    public void ArityBit_SurvivesTheLink()
    {
        Assert.True(LinkArityProgram().ArityCompat);
    }

    [Fact]
    public void ArityBit_RoundTripsThroughBundleBytes()
    {
        byte[] bytes = BundleWriter.ToBytes(LinkArityProgram());
        Assert.True(BundleReader.FromBytes(bytes).ArityCompat);
    }

    [Fact]
    public void LoadedArityBundle_UndefinedAndAbolishedCallsFail()
    {
        var engine = new PrologEngine();
        engine.LoadBundle(LinkArityProgram());
        // unknown=fail and the mode came from the bundle: a text of the
        // program's is read as its sources were.
        Assert.True(engine.Query(
            "current_prolog_flag(unknown, fail), "
            + "current_prolog_flag(arity_compat, true).").Success);
        Assert.True(engine.Query(
            "atom_codes(S, [102,40,36,97,32,98,36,41]), term_to_atom(T, S), T == f('a b').").Success);
        // A host that goes on with standard text says so.
        Assert.True(engine.Query(
            "set_prolog_flag(arity_compat, false), atom_codes(S, [102,40,36,97,32,98,36,41]), "
            + "catch((term_to_atom(_, S), fail), error(syntax_error(_), _), true), "
            + "set_prolog_flag(arity_compat, true).").Success);
        // main asserts then abolishes f/1 — the subsequent call fails
        // (Arity semantics), and a plain undefined call fails too.
        Assert.True(engine.Query("main.").Success);
        Assert.False(engine.Query("f(_).").Success);
        Assert.False(engine.Query("totally_undefined_xyz(1).").Success);
        // Re-assert revives the predicate.
        Assert.True(engine.Query("assertz(f(9)), f(X), X == 9.").Success);
    }

    [Fact]
    public void NonArityBundle_KeepsIsoUnknownError()
    {
        var obj = ShmoCompiler.CompileSource(
            ":- public main/0.\nmain.\n", "pm");
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj },
            EntryPoints = new[] { new PredicateRef("main", 0) },
        });
        Assert.True(result.Success);
        Assert.False(result.Bundle!.ArityCompat);
        var engine = new PrologEngine();
        engine.LoadBundle(result.Bundle!);
        Assert.True(engine.Query("current_prolog_flag(unknown, error).").Success);
    }

    // ---- the defaults of the mode: double-quoted text is codes ----

    private static PrologEngine LoadProgram(string source, bool arityCompat, bool startFromIt)
    {
        var r = ShmoCompiler.TryCompileSource(source, "dq", arityCompat: arityCompat);
        Assert.True(r.Success, string.Join("; ", r.Errors));
        var result = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { r.Object! },
            EntryPoints = new[] { new PredicateRef("dq", 1) },
        });
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var bundle = BundleReader.FromBytes(BundleWriter.ToBytes(result.Bundle!));
        if (startFromIt) return PrologEngine.FromBundle(bundle);
        var engine = new PrologEngine();
        engine.LoadBundle(bundle);
        return engine;
    }

    // Compiled with the mode on, by the option or by the file's directive, a
    // literal is a code list; the file's own double_quotes still decides.
    [Theory]
    [InlineData(true, ":- public dq/1.\ndq(\"R\").", "[82]")]
    [InlineData(false, ":- set_prolog_flag(arity_compat, true).\n:- public dq/1.\ndq(\"R\").", "[82]")]
    [InlineData(true, ":- set_prolog_flag(double_quotes, chars).\n:- public dq/1.\ndq(\"R\").", "['R']")]
    public void ADoubleQuotedLiteral_CompiledUnderTheMode_IsACodeList(
        bool arityCompat, string source, string expected)
    {
        foreach (bool startFromIt in new[] { false, true })
        {
            var engine = LoadProgram(source, arityCompat, startFromIt);
            Assert.True(engine.Query($"dq(X), X == {expected}.").Success,
                startFromIt ? "started from the bundle" : "loaded");
        }
    }

    // What the program reads at run time, a query, a consult and a stream,
    // follows the defaults of the mode, as after set_prolog_flag(arity_compat, true).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnArityBundle_RunsWithTheDefaultsOfTheMode(bool startFromIt)
    {
        var engine = LoadProgram(":- public dq/1.\ndq(\"R\").", arityCompat: true, startFromIt);
        Assert.True(engine.Query("current_prolog_flag(double_quotes, codes).").Success, "the flag");
        Assert.True(engine.Query("X = \"ab\", X == [97, 98].").Success, "a query");
        engine.ConsultString("more(\"ab\").");
        Assert.True(engine.Query("more(X), X == [97, 98].").Success, "a consult");
        string file = System.IO.Path.GetTempFileName();
        try
        {
            string path = file.Replace('\\', '/');
            Assert.True(engine.Query($"open('{path}', read, S), stream_property(S, eof_action(A)), "
                + "close(S), A == eof_code.").Success, "a stream");
        }
        finally { System.IO.File.Delete(file); }
    }

    // A program compiled for the mode gets atom_string/2 from the mode's
    // library: a string is an atom there, so the atom is its own string, and
    // a number has none, which leaves the clause after it to be tried.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnArityProgram_RelatesAnAtomToItsString(bool startFromIt)
    {
        var engine = LoadProgram(@"
            :- public dq/1.
            dq(t(Name, Text, Number)) :-
                concat($E$, $11$, Joined), atom_string(Name, Joined),
                atom_string(abc, Text),
                text_of(41, Number).
            text_of(Atom, Text) :- atom_string(Atom, Text).
            text_of(Number, Text) :- int_text(Number, Text).
            ", arityCompat: true, startFromIt);
        Assert.True(engine.Query("dq(T), T == t('E11', abc, '41').").Success);
    }

    // `[]` is an atom like any other to a program compiled for the mode: its
    // text has two characters.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnArityProgram_MeasuresTheEmptyListAsTwoCharacters(bool startFromIt)
    {
        var engine = LoadProgram(@"
            :- public dq/1.
            dq(t(Nil, Empty)) :- string_length([], Nil), string_length($$, Empty).
            ", arityCompat: true, startFromIt);
        Assert.True(engine.Query("dq(T), T == t(2, 0).").Success);
    }
}
