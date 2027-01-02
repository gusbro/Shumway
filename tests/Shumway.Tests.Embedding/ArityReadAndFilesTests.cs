using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040: what a program under <c>arity_compat</c> reads and writes
/// as it runs. A term that does not read is reported and the read goes on, or
/// fails under <c>syntaxerrors</c> off; <c>get/1</c> gives the next printing
/// character; the handles 0 and 1 are the input and the output of the moment;
/// a file is one byte a character; <c>listing/1</c> writes clauses and nothing
/// else. The answers are those of Arity/Prolog32.</summary>
public sealed class ArityReadAndFilesTests : IDisposable
{
    // Not Directory.CreateTempSubdirectory: the suite builds for .NET Framework too.
    private readonly string _dir = NewDir();

    private static string NewDir()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shum-arity-io" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Path(string name) => System.IO.Path.Combine(_dir, name).Replace('\\', '/');

    private string FileOf(string name, byte[] bytes)
    {
        File.WriteAllBytes(System.IO.Path.Combine(_dir, name), bytes);
        return Path(name);
    }

    private string FileOf(string name, string text)
        => FileOf(name, System.Text.Encoding.ASCII.GetBytes(text));

    private static (PrologEngine Engine, StringWriter Out, StringWriter Errors) Engine(bool arity = true)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var e = new PrologEngine { Out = output, Error = errors };
        if (arity)
        {
            Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
            e.ConsultString("loaded.\n");
        }
        return (e, output, errors);
    }

    private static void Holds(PrologEngine e, string goal) => Assert.True(e.Query(goal).Success, goal);

    [Fact]
    public void ATermThatDoesNotRead_IsReportedAndTheReadGoesOn()
    {
        string f = FileOf("bad.txt", "foo(1). bar( . baz(2). qux(3");
        var (e, _, errors) = Engine();
        Holds(e, $"open(H, '{f}', r), read(H, A), read(H, B), read(H, C), read(H, D), close(H), "
            + "A == foo(1), B == baz(2), C == end_of_file, D == end_of_file.");
        // One report for each of the two terms.
        Assert.Equal(2, errors.ToString().Split('\n').Count(line => line.StartsWith("syntax error:")));
        Holds(e, "errcode(E, E), E =:= 1.");

        string g = FileOf("seen.txt", "foo(1).\nbar(a b).\nbaz(2).\n");
        Holds(e, $"see('{g}'), read(A), read(B), read(C), seen, A == foo(1), B == baz(2), C == end_of_file.");
    }

    [Fact]
    public void UnderSyntaxErrorsOff_TheReadOfThatTermFails()
    {
        string f = FileOf("bad.txt", "foo(1). bar( . baz(2). qux(3");
        var (e, _, errors) = Engine();
        Holds(e, $"syntaxerrors(_, off), open(H, '{f}', r), read(H, A), \\+ read(H, _), read(H, C), "
            + "\\+ read(H, _), read(H, E), close(H), A == foo(1), C == baz(2), E == end_of_file.");
        Assert.Equal("", errors.ToString());
        Holds(e, "errcode(E, E), E =:= 1.");
    }

    [Fact]
    public void ATextThatIsNoTerm_FailsInStringTermWithoutAWord()
    {
        var (e, _, errors) = Engine();
        Holds(e, @"\+ string_term($1 +$, _), errcode(E, E), E =:= 1.");
        Holds(e, @"\+ string_termq($f(a$, _), \+ string_term($a b$, _).");
        Holds(e, "string_term($$, T), T == end_of_file, string_term($  $, U), U == end_of_file.");
        Holds(e, "string_term($foo(X, Y)$, T), T = foo(A, B), var(A), var(B), A \\== B.");
        Assert.Equal("", errors.ToString());
    }

    [Fact]
    public void WithoutTheMode_ASyntaxErrorIsRaised()
    {
        string f = FileOf("bad.txt", "foo(1). bar( . baz(2).");
        var (e, _, _) = Engine(arity: false);
        Holds(e, $"open('{f}', read, S), read(S, _), catch(read(S, _), error(syntax_error(_), _), true), close(S).");
    }

    // A space, a control character and a delete are no printing character.
    [Fact]
    public void Get_GivesTheNextPrintingCharacter()
    {
        string f = FileOf("chars.txt", new byte[] { (byte)'a', 0x7f, (byte)'b', (byte)' ', 0x01, (byte)'c', 0xff, (byte)'d', (byte)'\n' });
        var (e, _, _) = Engine();
        Holds(e, $"open(H, '{f}', r), get(H, A), get(H, B), get(H, C), get(H, D), get(H, E), \\+ get(H, _), "
            + "close(H), [A, B, C, D, E] == [97, 98, 99, 255, 100].");
        Holds(e, $"see('{f}'), get(A), get(B), get(C), seen, [A, B, C] == [97, 98, 99].");
        var (s, _, _) = Engine(arity: false);
        Holds(s, $"open('{FileOf("plain.txt", "a b")}', read, S), get(S, A), get(S, B), close(S), [A, B] == [97, 98].");
    }

    [Fact]
    public void TheHandles0And1_AreTheInputAndTheOutputOfTheMoment()
    {
        string lines = FileOf("lines.txt", "line one\nline two\n");
        string written = Path("written.txt");
        var (e, output, _) = Engine();
        Holds(e, $"see('{lines}'), read_line(0, L), read_line(0, M), seen, L == 'line one', M == 'line two'.");
        Holds(e, $"tell('{written}'), write(1, tofile), nl(1), told.");
        Assert.Equal("tofile\n", File.ReadAllText(written));
        Assert.Equal("", output.ToString());
        // With nothing seen or told they are the standard ones.
        Holds(e, "write(1, shown).");
        Assert.Equal("shown", output.ToString());
    }

    [Fact]
    public void AFile_IsOneByteACharacter()
    {
        // acc('caf' + byte E9 + ').
        byte[] source = System.Text.Encoding.ASCII.GetBytes("acc('caf").Append((byte)0xE9)
            .Concat(System.Text.Encoding.ASCII.GetBytes("').\n")).ToArray();
        string f = FileOf("latin.ari", source);
        string written = Path("put.txt");
        var (e, _, _) = Engine();
        Holds(e, $"consult('{f}'), acc(X), atom_codes(X, [0'c, 0'a, 0'f, 233]).");
        Holds(e, $"tell('{written}'), put(233), told.");
        Assert.Equal(new byte[] { 0xE9 }, File.ReadAllBytes(written));
        Holds(e, $"open(H, '{f}', r), read(H, T), close(H), T = acc(A), atom_length(A, 4).");
        Holds(e, "current_prolog_flag(encoding, E), E == 'ISO-8859-1'.");

        // An encoding the program sets is the one used.
        Holds(e, $"set_prolog_flag(encoding, utf8), tell('{written}'), put(233), told.");
        Assert.Equal(new byte[] { 0xC3, 0xA9 }, File.ReadAllBytes(written));

        // Without the mode a file is UTF-8, and it is again when the mode goes off.
        var (s, _, _) = Engine(arity: false);
        Holds(s, $"tell('{written}'), put(233), told.");
        Assert.Equal(new byte[] { 0xC3, 0xA9 }, File.ReadAllBytes(written));
        var (t, _, _) = Engine();
        Holds(t, $"set_prolog_flag(arity_compat, false), tell('{written}'), put(233), told.");
        Assert.Equal(new byte[] { 0xC3, 0xA9 }, File.ReadAllBytes(written));
    }

    [Fact]
    public void ASourceCompiledUnderTheMode_IsOneByteACharacter()
    {
        byte[] source = System.Text.Encoding.ASCII.GetBytes("acc('caf").Append((byte)0xE9)
            .Concat(System.Text.Encoding.ASCII.GetBytes("').\ngo :- acc(X), atom_codes(X, [0'c, 0'a, 0'f, 233]).\n")).ToArray();
        string f = FileOf("latin.ari", source);
        var compiled = ShmoCompiler.TryCompileFile(f, ShmoBuildMode.Release, arityCompat: true);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new PredicateRef[] { new("go", 0) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(linked.Bytes!));
        Holds(e, "go.");

        // The encoding given to the compiler is the one used.
        string utf8 = FileOf("utf8.ari", System.Text.Encoding.UTF8.GetBytes("acc('caf\u00e9').\n"));
        var asUtf8 = ShmoCompiler.TryCompileFile(utf8, ShmoBuildMode.Release, arityCompat: true, sourceEncoding: "utf8");
        Assert.True(asUtf8.Success, string.Join("; ", asUtf8.Errors.Select(x => x.Message)));
    }

    [Fact]
    public void Listing_WritesTheClausesAndNothingElse()
    {
        var (e, output, _) = Engine();
        Holds(e, @"assertz(lf('A b', ""str"", 1.5, [a, b], f(X, Y))), listing(lf/5).");
        Assert.Equal("lf('A b',[ 115,116,114 ],1.5,[ a,b ],f(A,B)).\n", output.ToString().Replace("\r", ""));
        output.GetStringBuilder().Clear();
        Holds(e, "assertz((r(X, Y) :- s(X), t(Y, Z), u(Z), X = 'Foo bar', W is - X + 3 * (Y - 1))), listing(r).");
        Assert.Equal(
            "r(A,B) :-\n    s(A),\n    t(B,C),\n    u(C),\n    A = 'Foo bar',\n    D is - A + 3 * (B - 1).\n",
            output.ToString().Replace("\r", ""));
        output.GetStringBuilder().Clear();
        // A predicate that is not there: no word, which would go to a file.
        Holds(e, "listing(nosuch), listing(nosuch/3).");
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void WithoutTheMode_ListingSaysWhatItDoesNotFind()
    {
        var (e, output, _) = Engine(arity: false);
        Holds(e, "assertz(lf(a, 1.5)), listing(lf/2), listing(nosuch).");
        string text = output.ToString().Replace("\r", "");
        Assert.Contains(":- dynamic lf/2.", text);
        Assert.Contains("lf(a, 1.5).", text);
        Assert.Contains("nosuch", text);
    }
}
