using System.Text.RegularExpressions;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>:- include(File)</c> is textual inclusion (ISO 7.4.2.7): a
/// text with the directive is the program the text with File's content in
/// its place is. A consult read the whole including file before running any
/// of its directives, so the operators an earlier <c>:- use_module</c>
/// imports reached neither the included file nor the rest of the including
/// one, and a directive under a false <c>:- if</c> still read its file.
/// <c>shumway-compile</c> read the same way.</summary>
public sealed class IncludeLiveTextTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_inclive_" + Guid.NewGuid().ToString("N"));

    public IncludeLiveTextTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Write(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private const string ArrowModule = @"
:- module(arrow_ops, [op(700, xfx, ===>), (===>)/2]).
X ===> Y :- Y is X + 1.
";

    /// <summary>Consults <paramref name="root"/> and requires that no clause
    /// of it was skipped: a test here passes only if the text parsed.</summary>
    private static PrologEngine Consulted(string root)
    {
        var warnings = new StringWriter();
        var e = new PrologEngine { Out = new StringWriter(), Warnings = warnings };
        e.ConsultFile(root);
        Assert.Equal("", warnings.ToString());
        return e;
    }

    [Fact]
    public void AnIncludedFileReadsWithTheOperatorsImportedBeforeIt()
    {
        Write("arrow_ops.pl", ArrowModule);
        Write("part.pl", @"
p(X, Y) :- X ===> Y.
");
        string root = Write("root.pl", @"
:- use_module(arrow_ops).
:- include('part.pl').
");
        var e = Consulted(root);
        Assert.True(e.Query("p(1, Y), Y =:= 2.").Success);
    }

    [Fact]
    public void TheTextAfterAnIncludeReadsWithTheOperatorsImportedBeforeIt()
    {
        Write("arrow_ops.pl", ArrowModule);
        Write("facts.pl", @"
r(1).
");
        string root = Write("root.pl", @"
:- use_module(arrow_ops).
:- include('facts.pl').
p(X, Y) :- X ===> Y.
");
        var e = Consulted(root);
        Assert.True(e.Query("r(X), p(X, Y), Y =:= 2.").Success);
    }

    [Fact]
    public void TheTextAfterAnIncludeReadsWithTheOperatorsOfTheIncludedFile()
    {
        Write("ops.pl", @"
:- op(700, xfx, ===>).
a(1 ===> 2).
");
        string root = Write("root.pl", @"
:- include('ops.pl').
b(3 ===> 4).
");
        var e = Consulted(root);
        Assert.True(e.Query("a(T), T =.. [===>, 1, 2], b(U), U =.. [===>, 3, 4].").Success);
    }

    [Fact]
    public void AnIncludedFileImportsOperatorsForTheTextAfterIt()
    {
        Write("arrow_ops.pl", ArrowModule);
        Write("imports.pl", @"
:- use_module(arrow_ops).
");
        Write("inner.pl", @"
:- include('imports.pl').
q(X, Y) :- X ===> Y.
");
        string root = Write("root.pl", @"
:- include('inner.pl').
p(X, Y) :- X ===> Y.
");
        var e = Consulted(root);
        Assert.True(e.Query("q(1, A), A =:= 2, p(5, B), B =:= 6.").Success);
    }

    [Fact]
    public void AFlagSetInAnIncludedFileHoldsForTheTextAfterIt()
    {
        Write("flag.pl", @"
:- set_prolog_flag(double_quotes, atom).
t(""ab"").
");
        string root = Write("root.pl", @"
:- include('flag.pl').
s(""cd"").
");
        var e = Consulted(root);
        Assert.True(e.Query("t(X), atom(X), s(Y), atom(Y).").Success);
    }

    [Fact]
    public void AnIncludeUnderAFalseConditionReadsNoFile()
    {
        string root = Write("root.pl", @"
:- if(fail).
:- include('no_such_file.pl').
:- endif.
z(1).
");
        var e = Consulted(root);
        Assert.True(e.Query("z(1).").Success);
    }

    [Fact]
    public void ARelativeNameInAnIncludedFileIsRelativeToThatFile()
    {
        Write("sub/mid.pl", @"
n(2).
:- include('deep.pl').
n(4).
");
        Write("sub/deep.pl", @"
n(3).
");
        string root = Write("root.pl", @"
n(1).
:- include('sub/mid.pl').
n(5).
");
        var e = Consulted(root);
        Assert.True(e.Query("findall(X, n(X), L), L == [1, 2, 3, 4, 5].").Success);
    }

    [Fact]
    public void ALibraryIsIncludedFromTheSearchPath()
    {
        Write("libs/shared_facts.pl", @"
lib_fact(1).
");
        string root = Write("root.pl", @"
:- include(library(shared_facts)).
");
        var e = new PrologEngine { Out = new StringWriter(), Warnings = new StringWriter() };
        e.AddLibraryDirectory(Path.Combine(_dir, "libs"));
        e.ConsultFile(root);
        Assert.True(e.Query("lib_fact(1).").Success);
    }

    [Theory]
    [InlineData(@":- include('no_such_file.pl').", "existence_error(source_sink, 'no_such_file.pl')")]
    [InlineData(@":- include(foo(bar)).", "domain_error(source_sink, foo(bar))")]
    [InlineData(@":- include(_).", "instantiation_error")]
    [InlineData(@":- include('root.pl').", "permission_error(input, source_sink, 'root.pl')")]
    public void AFileThatCannotBeIncludedIsReportedAndTheLoadGoesOn(string directive, string formal)
    {
        string root = Write("root.pl", directive + "\nafter(1).\n");
        var warnings = new StringWriter();
        var e = new PrologEngine { Out = new StringWriter(), Warnings = warnings };
        e.ConsultFile(root);
        Assert.Contains($"error({formal}, include/1)", warnings.ToString());
        Assert.True(e.Query("after(1).").Success);
    }

    [Fact]
    public void ASyntaxErrorInAnIncludedFileIsSkippedAsInTheIncludingOne()
    {
        Write("bad.pl", @"p(1).
p(2) :- .
p(3).
");
        string root = Write("root.pl", @"
:- include('bad.pl').
q(1).
");
        var warnings = new StringWriter();
        var e = new PrologEngine { Out = new StringWriter(), Warnings = warnings };
        e.ConsultFile(root);
        string bad = Path.Combine(_dir, "bad.pl");
        Assert.Contains($"syntax error: {bad}:2:9:", warnings.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(e.Query("findall(X, p(X), L), L == [1, 3], q(1).").Success);
    }

    [Fact]
    public void AStrictConsultRaisesASyntaxErrorOfAnIncludedFileNamingIt()
    {
        Write("bad.pl", "p(1).\np(2) :- .\n");
        string root = Write("root.pl", ":- include(bad).\n");
        var e = new PrologEngine { Out = new StringWriter(), StrictConsultSyntax = true };
        var ex = Assert.ThrowsAny<Exception>(() => e.ConsultFile(root));
        Assert.Contains($"{Path.Combine(_dir, "bad.pl")}:2:9:", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- The criterion itself: a text with includes is the text with the
    // files written in place of their directives. Each case is consulted, and
    // compiled, both ways.

    /// <summary>The text of <paramref name="file"/> with each include of a
    /// quoted file, alone on its line, replaced by that file's text.</summary>
    private static string Flattened(string file)
    {
        string dir = Path.GetDirectoryName(file)!;
        return Regex.Replace(File.ReadAllText(file), @"^:- include\('([^']+)'\)\.\r?$",
            m => Flattened(Path.Combine(dir, m.Groups[1].Value)).TrimEnd() + "\n",
            RegexOptions.Multiline);
    }

    private static string Listing(PrologEngine e, string predicates)
    {
        var sol = e.Query($"with_output_to(string(S), forall(member(P, [{predicates}]), listing(P))).");
        Assert.True(sol.Success);
        return sol["S"]?.ToString() ?? "";
    }

    private static (string Program, int SyntaxErrors, string? Failure) Consult(string file, string predicates)
    {
        var warnings = new StringWriter();
        var e = new PrologEngine { Out = new StringWriter(), Warnings = warnings };
        string? failure = null;
        try { e.ConsultFile(file); }
        catch (Exception ex) { failure = Regex.Replace(ex.Message, @"[A-Za-z]:\\\S*|/\S*", "<file>"); }
        int syntaxErrors = Regex.Matches(warnings.ToString(), "syntax error:").Count;
        return (Listing(e, predicates), syntaxErrors, failure is null ? null : Regex.Replace(failure, @"\d+:\d+", "<pos>"));
    }

    public static TheoryData<string, string[], string> Texts() => new()
    {
        {
            "operators imported before the include",
            new[]
            {
                "arrow_ops.pl", ArrowModule,
                "part.pl", "p(X, Y) :- X ===> Y.\nr(a ===> b).\n",
                "root.pl", ":- use_module(arrow_ops).\n:- include('part.pl').\ns(c ===> d).\n",
            },
            "p/2, r/1, s/1"
        },
        {
            "an operator and a flag of the included file",
            new[]
            {
                "inc.pl", ":- op(200, xfy, ::>).\n:- set_prolog_flag(double_quotes, codes).\na(x ::> y, \"ab\").\n",
                "root.pl", "b(1).\n:- include('inc.pl').\nc(p ::> q, \"cd\").\n",
            },
            "a/2, b/1, c/2"
        },
        {
            "conditional compilation across the files",
            new[]
            {
                // An if is its file's: an included file chooses among its own
                // text, and an include in a skipped branch is not read.
                "chooses.pl", ":- if(true).\nyes(1).\n:- else.\nno(1).\n:- endif.\n",
                "skipped.pl", "never(1).\n",
                "root.pl", ":- include('chooses.pl').\n"
                    + ":- if(fail).\n:- include('skipped.pl').\n:- endif.\nyes(2).\n",
            },
            "yes/1"
        },
        {
            "nested includes keep the order of the text",
            new[]
            {
                "deep.pl", "n(3).\nm(3).\n",
                "mid.pl", "n(2).\n:- include('deep.pl').\nn(4).\n",
                "root.pl", ":- discontiguous n/1.\nn(1).\n:- include('mid.pl').\nn(5).\n",
            },
            "n/1, m/1"
        },
        {
            "a declaration in the included file and clauses after it",
            new[]
            {
                "decl.pl", ":- dynamic(counter/1).\n:- discontiguous(item/1).\nitem(1).\n",
                "root.pl", ":- include('decl.pl').\nother(1).\nitem(2).\ncounter(0).\n",
            },
            "counter/1, item/1, other/1"
        },
        {
            "a syntax error at the end of the included file",
            new[]
            {
                "bad.pl", "ok(1).\nb(:- .\n",
                "root.pl", ":- discontiguous ok/1.\nok(0).\n:- include('bad.pl').\nok(2).\nok(3).\n",
            },
            "ok/1, b/1"
        },
        {
            "clauses that are not together across the files",
            new[]
            {
                "split.pl", "h(1).\ng(3).\n",
                "root.pl", "g(1).\n:- include('split.pl').\ng(2).\n",
            },
            "g/1, h/1"
        },
    };

    [Theory]
    [MemberData(nameof(Texts))]
    public void AConsultReadsTheTextWithTheFileInPlaceOfItsInclude(string what, string[] files, string predicates)
    {
        var (root, flat) = WriteCase(files);

        var included = Consult(root, predicates);
        var inPlace = Consult(flat, predicates);

        Assert.True(inPlace.Failure is not null || inPlace.Program.Length > 0, what);   // not vacuous
        Assert.Equal(inPlace, included);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public void ACompileReadsTheTextWithTheFileInPlaceOfItsInclude(string what, string[] files, string predicates)
    {
        _ = predicates;
        var (root, flat) = WriteCase(files);

        var included = ShmoCompiler.TryCompileFile(root, ShmoBuildMode.Release);
        var inPlace = ShmoCompiler.TryCompileFile(flat, ShmoBuildMode.Release);

        Assert.Equal(inPlace.Errors.Count, included.Errors.Count);
        Assert.Equal(inPlace.Success, included.Success);
        if (!inPlace.Success) return;
        Assert.True(inPlace.Object!.Defined.Count > 0, what);   // not vacuous
        Assert.Equal(
            inPlace.Object.Defined.Select(d => d.Indicator.ToString()).OrderBy(s => s),
            included.Object!.Defined.Select(d => d.Indicator.ToString()).OrderBy(s => s));
        // The clauses as read; the bytecode carries each clause's line, which
        // is the included file's own.
        Assert.Equal(inPlace.Object.ClauseTerms.Count, included.Object.ClauseTerms.Count);
        for (int i = 0; i < inPlace.Object.ClauseTerms.Count; i++)
            Assert.Equal(inPlace.Object.ClauseTerms[i], included.Object.ClauseTerms[i]);
        Assert.Equal(inPlace.Object.DynamicSeeds.Count, included.Object.DynamicSeeds.Count);
    }

    /// <summary>The case's files twice: as written, and in another directory
    /// with the last file, of the same name, flattened. The files beside it
    /// stay, for what the text loads apart from its includes.</summary>
    private (string Root, string Flat) WriteCase(string[] files)
    {
        string root = "", flat = "";
        for (int i = 0; i < files.Length; i += 2)
        {
            root = Write(Path.Combine("included", files[i]), files[i + 1]);
            flat = Write(Path.Combine("in_place", files[i]), files[i + 1]);
        }
        File.WriteAllText(flat, Flattened(root));
        Assert.DoesNotContain(":- include('", File.ReadAllText(flat));
        return (root, flat);
    }

    [Fact]
    public void ACompileSkipsAnIncludeUnderAFalseCondition()
    {
        string root = Write("root.pl", @"
:- if(fail).
:- include('no_such_file.pl').
:- endif.
z(1).
");
        var res = ShmoCompiler.TryCompileFile(root, ShmoBuildMode.Release);
        Assert.Empty(res.Errors);
        Assert.True(res.Success);
    }

    [Fact]
    public void ACompileReportsAFileThatCannotBeIncludedWhereItsDirectiveIs()
    {
        Write("mid.pl", "m(1).\n:- include(missing).\n");
        string root = Write("root.pl", ":- include(mid).\n");
        var res = ShmoCompiler.TryCompileFile(root, ShmoBuildMode.Release);
        var err = Assert.Single(res.Errors);
        Assert.Equal(Path.Combine(_dir, "mid.pl"), err.File, ignoreCase: true);
        Assert.Equal(2, err.Line);
        Assert.Contains("existence_error(source_sink, missing)", err.Message);
    }

    [Fact]
    public void ACompileRefusesAFileThatIncludesItself()
    {
        string root = Write("root.pl", ":- include(loop).\n");
        Write("loop.pl", ":- include(root).\n");
        var res = ShmoCompiler.TryCompileFile(root, ShmoBuildMode.Release);
        var err = Assert.Single(res.Errors);
        Assert.Contains("permission_error(input, source_sink, root)", err.Message);
    }
}
