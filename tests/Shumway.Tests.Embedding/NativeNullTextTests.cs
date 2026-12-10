using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendments of 2026-12-09 and 2026-12-10: a pointer
/// variable a native function gives a null pointer is the integer 0 to the
/// program, which tells the end of an iteration by <c>Ptr \= 0</c>, and any
/// other pointer is its address, read with <c>make_prolog_string/2</c>. A
/// method of the interop class has no memory: its text is the atom, its null
/// 0. The three ways a block runs agree.</summary>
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

    // strchr answers a pointer into the text of area, or null. label_of and
    // blank_of are methods of the interop class.
    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- public found/3, labelled/2, blank/2.
        :- c.
        typedef char *pchar;
        char area[16];
        char *strcpy(char*, const char*);
        char *strchr(const char*, int);
        char *label_of(int);
        char *blank_of(int);
        :- prolog.
        found(S, C, R) :- atom(S), integer(C), { 'strcpy'(area, S); Ptr:pchar; Ptr is 'strchr'(area, C) }, !,
            ( Ptr \= 0 -> integer(Ptr), make_prolog_string(Ptr, T), R = text(T) ; R = null(Ptr) ).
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
