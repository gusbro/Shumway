using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat a backslash is a character of a quoted atom
/// and of a string, and <c>$...$</c> is a quoted token: <c>read/1</c> cuts a
/// text into terms where the lexer ends its tokens.</summary>
public sealed class ArityReaderTextTests
{
    private static PrologEngine Arity()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        return e;
    }

    private static string InAFile(string text, Func<string, string> test)
    {
        string path = Path.Combine(Path.GetTempPath(), "shumway-arity-read-" + Guid.NewGuid().ToString("N") + ".ari");
        File.WriteAllText(path, text);
        try { return test(path.Replace('\\', '/')); }
        finally { File.Delete(path); }
    }

    [Theory]
    // A path that ends in a backslash: the quote after it closes the atom.
    [InlineData(@"p('C:\dir\').", @"p('C:\dir\')")]
    // An apostrophe, and an end dot, inside $...$.
    [InlineData(@"p($it's$).", @"p('it''s')")]
    [InlineData(@"p($a. b$).", @"p('a. b')")]
    [InlineData(@"p($cost $$5$, `', 1).", @"p('cost $5',39,1)")]
    [InlineData("p(\"C:\\dir\\\").", @"p([ 67,58,92,100,105,114,92 ])")]
    public void ReadTakesTheTermAndTheOneAfterIt(string first, string written)
    {
        string answer = InAFile(first + "\nq(2).\n", path =>
        {
            var e = Arity();
            var r = e.Query($"see('{path}'), read(A), read(B), read(C), seen, B == q(2), C == end_of_file, "
                + "telling(_), with_output_to(atom(T), writeq(A)).");
            return r.Success ? r["T"]!.ToString()! : "no";
        });
        Assert.Equal(written, answer.Trim('\''));
    }

    [Fact]
    public void ABackslashInAString_IsACharacterOfIt()
    {
        string answer = InAFile("pth(\"C:\\dir\\new.txt\").\npth_after(1).\ntab(\"a\\tb\").\n", path =>
        {
            var e = Arity();
            e.ConsultFile(path);
            var r = e.Query("pth(P), pth_after(1), tab(T), atom_codes(A, P), atom_codes(B, T), atom_length(B, N).");
            return r.Success ? r["A"] + " " + r["N"] : "no";
        });
        Assert.Equal(@"C:\dir\new.txt 4", answer.Replace("'", ""));
    }

    // Without the mode the standard's escapes stand.
    [Fact]
    public void WithoutTheMode_ABackslashEscapes()
    {
        var e = new PrologEngine();
        Assert.True(e.Query("atom_codes('a\\tb', [0'a, 9, 0'b]), X = \"a\\tb\", length(X, 3).").Success);
    }
}
