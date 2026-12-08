using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024: a native library function that returns a <c>char*</c>
/// hands the block an address; where the block makes text of it (a
/// <c>pchar</c> local, <c>MakePrologString</c>, a Prolog variable), the text is
/// the C string at that address. <c>strerror</c> of the platform's C library
/// stands for the program's function.</summary>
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
    [InlineData("runner", "{ Ptr: pchar; Ptr = 'strerror'(X); N is Ptr }")]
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
