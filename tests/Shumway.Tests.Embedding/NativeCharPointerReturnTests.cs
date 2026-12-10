using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024: a native library function that returns a <c>char*</c>
/// hands the block an address; where the block or the program makes text of
/// it (<c>MakePrologString</c>, <c>make_prolog_string/2</c>), the text is the
/// C string at that address. A Prolog variable it is given holds the address.
/// <c>strerror</c> of the platform's C library stands for the program's
/// function.</summary>
public sealed class NativeCharPointerReturnTests
{
    private const string Decls = ":- c.\ntypedef char *pchar;\nchar* strerror(int);\n:- prolog.\n";

    private static PrologEngine Engine(string path)
    {
        var e = new PrologEngine();
        e.UseNativeLibrary(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
            : "libc.so.6");
        if (path == "delegate") e.IlPromotion.Threshold = 0;
        if (path == "il") { e.IlPromotion.Threshold = 1; e.IlPromotion.BackgroundCompilation = false; }
        return e;
    }

    // ENOENT is 2 on every platform the engine runs on.
    [Theory]
    [InlineData("runner", "{ Ptr: pchar; Ptr = 'strerror'(X); 'MakePrologString'(Ptr, &N) }")]
    [InlineData("delegate", "{ Ptr: pchar; Ptr = 'strerror'(X); 'MakePrologString'(Ptr, &N) }")]
    [InlineData("il", "{ Ptr: pchar; Ptr = 'strerror'(X); 'MakePrologString'(Ptr, &N) }")]
    [InlineData("runner", "{ 'MakePrologString'('strerror'(X), &N) }")]
    [InlineData("delegate", "{ 'MakePrologString'('strerror'(X), &N) }")]
    [InlineData("il", "{ 'MakePrologString'('strerror'(X), &N) }")]
    // A pointer given to a variable of the clause is its address (ADR-024,
    // amendment of 2026-12-10).
    [InlineData("runner", "{ Ptr: pchar; Ptr = 'strerror'(X); P is Ptr }, integer(P), make_prolog_string(P, N)")]
    [InlineData("delegate", "{ Ptr: pchar; Ptr is 'strerror'(X) }, integer(Ptr), make_prolog_string(Ptr, N)")]
    [InlineData("il", "{ Ptr: pchar; Ptr is 'strerror'(X) }, integer(Ptr), make_prolog_string(Ptr, N)")]
    public void TheTextIsTheCStringAtTheAddress(string path, string block)
    {
        var e = Engine(path);
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n:- public message/2.\n" + Decls
            + "message(X, N) :- integer(X), " + block + ".\n");
        for (int i = 0; i < (path == "il" ? 4 : 1); i++)
        {
            var answer = e.Query("message(2, N), atom(N), atom_length(N, L), L > 5.");
            Assert.True(answer.Success, block);
            Assert.Contains("file", answer.Bindings["N"]!.ToString());
        }
    }
}
