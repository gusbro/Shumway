using System.Linq;
using System.Runtime.InteropServices;
using Shumway.Compiler.NativeC;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendment of 2026-12-09: a prototype of a <c>:- c</c>
/// region that names no result type (<c>count_rows(int table);</c>) answers
/// an <c>int</c>. The line was dropped without a word, the function was no
/// native one, and a block that called it failed when it ran.</summary>
public sealed class NativeUntypedPrototypeTests
{
    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    // atoi/1 answers an int: a negative number is one only when the result
    // is read as 32 bits with its sign.
    [Fact]
    public void AFunctionWithNoResultType_IsNativeAndAnswersAnInt()
    {
        var e = new PrologEngine();
        e.UseNativeLibrary(SystemC);
        e.ConsultString(@"
            :- set_prolog_flag(arity_compat, true).
            :- c.
            atoi(const char *text);
            int abs(int n);
            :- prolog.
            number_in(A, N) :- atom(A), { n:int; n = 'atoi'(A); N is n }.
            size_of(X, N) :- integer(X), { n:int; n = 'abs'(X); N is n }.
            ");
        Assert.True(e.Query("number_in('-42', N), N =:= -42.").Success);
        Assert.True(e.Query("number_in('1234567', N), N =:= 1234567.").Success);
        // The typed one beside it, as before.
        Assert.True(e.Query("size_of(-9, N), N =:= 9.").Success);
    }

    private static CPrototype[] Prototypes(string text)
        => CParser.ParseDeclarations(text).OfType<CPrototype>().ToArray();

    [Fact]
    public void TheLineIsAPrototypeWhoseResultIsInt()
    {
        var read = Prototypes("first(int a);\nint second(int a);\nthird(void);\nfourth(char *s, short n, ...);");
        Assert.Equal(new[] { "first", "second", "third", "fourth" }, read.Select(p => p.Name).ToArray());
        Assert.All(read, p => Assert.Equal(new CType("int"), p.ReturnType));
        Assert.Equal(new[] { 1, 1, 0, 2 }, read.Select(p => p.Params.Count).ToArray());
        Assert.True(read[3].IsVariadic);
    }

    // extern and a calling convention stand before the name as they stand
    // before a typed one.
    [Fact]
    public void ExternAndAConvention_StandBeforeTheName()
    {
        var read = Prototypes(
            "extern outside(int a);\n_stdcall pauses(long ms);\n__cdecl plain(int a);\n_stdcall many(int a, ...);");
        Assert.Equal(new[] { "outside", "pauses", "plain", "many" }, read.Select(p => p.Name).ToArray());
        // A variadic function's caller pops its arguments: cdecl whatever it says.
        Assert.Equal(new[] { false, true, false, false }, read.Select(p => p.IsStdcall).ToArray());
        Assert.All(read, p => Assert.Equal(new CType("int"), p.ReturnType));
    }

    // What is no prototype stays what it was.
    [Fact]
    public void AGlobalOrATypedef_IsNotTakenForOne()
    {
        var decls = CParser.ParseDeclarations(
            "typedef char *pchar;\nint counter;\nchar buffer[16];\nextern char *shared;\nlast(int a);\n"
            + "open(int a;");
        // A line that opens a parameter list and does not close it is no
        // prototype, and no error: a region is read past what it cannot be.
        Assert.Equal(new[] { "CTypedef", "CGlobalVar", "CGlobalVar", "CGlobalVar", "CPrototype" },
            decls.Select(d => d.GetType().Name).ToArray());
    }
}
