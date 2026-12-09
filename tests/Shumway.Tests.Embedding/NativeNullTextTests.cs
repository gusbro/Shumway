using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendment of 2026-12-09: a text variable a block gives
/// no text, a <c>char*</c> function's null result above all, is the integer
/// 0 to the program, which tells the end of an iteration by
/// <c>Ptr \= 0</c>. It was the empty atom, which is a text a function may
/// return too. The three ways a block runs agree.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class NativeNullTextTests
{
    private static class Interop
    {
        public static string? label_of(int n) => n != 0 ? "label" : null;
        public static string? blank_of(int n) => "";
    }

    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    // strchr answers a pointer into its text, or null. label_of and blank_of
    // are methods of the interop class.
    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- public found/3, labelled/2, blank/2.
        :- c.
        typedef char *pchar;
        char *strchr(const char*, int);
        char *label_of(int);
        char *blank_of(int);
        :- prolog.
        found(S, C, R) :- atom(S), integer(C), { Ptr:pchar; Ptr is 'strchr'(S, C) }, !,
            ( Ptr \= 0 -> R = text(Ptr) ; R = null(Ptr) ).
        labelled(N, R) :- integer(N), { Ptr:pchar; Ptr is 'label_of'(N) }, !,
            ( Ptr \= 0 -> R = text(Ptr) ; R = null(Ptr) ).
        blank(N, R) :- integer(N), { Ptr:pchar; Ptr is 'blank_of'(N) }, !,
            ( Ptr \= 0 -> R = text(Ptr) ; R = null(Ptr) ).
        ";

    private static PrologEngine Engine(int threshold)
    {
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        e.UseNativeLibrary(SystemC);
        e.IlPromotion.Threshold = threshold;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(Program);
        return e;
    }

    private static void Agree(PrologEngine e)
    {
        // A native function: a pointer is its text, null is 0.
        Assert.True(e.Query("found(abcd, 0'c, R), R == text(cd).").Success);
        Assert.True(e.Query("found(abcd, 0'z, R), R == null(0).").Success);
        // A method of the interop class: the same.
        Assert.True(e.Query("labelled(1, R), R == text(label).").Success);
        Assert.True(e.Query("labelled(0, R), R == null(0).").Success);
        // An empty text is a text, not a null.
        Assert.True(e.Query("blank(1, R), R == text('').").Success);
    }

    [Fact]
    public void TheDelegateABlockCompilesTo()
    {
        Agree(Engine(threshold: 0));
    }

    [Fact]
    public void TheBlockInlinedInItsPredicatesIl()
    {
        int inlined = Shumway.Compiler.Il.NativeBlockInliner.InlinedCount;
        var e = Engine(threshold: 1);
        for (int i = 0; i < 4; i++) Agree(e);
        // labelled/2 and blank/2 call the interop class alone.
        Assert.True(Shumway.Compiler.Il.NativeBlockInliner.InlinedCount >= inlined + 2,
            $"{Shumway.Compiler.Il.NativeBlockInliner.InlinedCount - inlined} blocks inlined of 2");
    }

    [Fact]
    public void TheInterpreterOfBlocks()
    {
        NativeBlockCompiler.ForceInterpreter = true;
        try { Agree(Engine(threshold: 0)); }
        finally { NativeBlockCompiler.ForceInterpreter = false; }
    }
}
