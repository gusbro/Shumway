using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-022, amendment of 2026-12-09: a block that names a char array
/// is compiled as any other, to a delegate and into its predicate's IL, and
/// the three ways a block runs agree on what the array holds. The text a
/// block writes is kept as it is until the array's address is first handed
/// to a native function; from then on every write goes to the memory.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class NativeTextBlockTests
{
    private static class Interop
    {
        public static PrologEngine? Engine;
        public static int same_text(string a, string b) => a == b ? 1 : 0;
        // Writes the array behind the block's back, as a native function does.
        public static int poke(int x)
        {
            Engine!.WriteNativeTextGlobal("tbuf", "poked", 0);
            return x;
        }
    }

    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- public same/2, after_poke/2, kept/1, len/1.
        :- c.
        char tbuf[32];
        char ubuf[32];
        int same_text(char*, char*);
        int poke(int);
        int strlen(const char*);
        :- prolog.
        same(A, B) :- atom(A), atom(B), { 'MakeCString'(tbuf, 32, &A); 'MakeCString'(ubuf, 32, &B); R : int; R is 'same_text'(tbuf, ubuf); 'APC$SUCCFAIL'(R) }.
        after_poke(A, T) :- atom(A), { 'MakeCString'(tbuf, 32, &A); 'poke'(1); 'MakePrologString'(tbuf, &T) }.
        kept(T) :- { 'MakePrologString'(tbuf, &T) }.
        len(N) :- { N is 'strlen'(tbuf) }.
        ";

    private static PrologEngine Engine(int threshold)
    {
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        e.UseNativeLibrary(SystemC);
        e.IlPromotion.Threshold = threshold;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(Program);
        Interop.Engine = e;
        return e;
    }

    private static void Agree(PrologEngine e)
    {
        Assert.True(e.Query("same(abc, abc).").Success);
        Assert.False(e.Query("same(abc, abd).").Success);
        Assert.True(e.Query("kept(T), T == abc.").Success);
        // What a call wrote is what the block reads after it.
        Assert.True(e.Query("after_poke(mine, T), T == poked.").Success);
        Assert.True(e.Query("kept(T), T == poked.").Success);
    }

    [Fact]
    public void TheDelegateABlockCompilesTo()
    {
        int compiled = NativeBlockCompiler.CompiledCount;
        var e = Engine(threshold: 0);   // the predicates stay on the interpreter
        Agree(e);
        Assert.True(NativeBlockCompiler.CompiledCount >= compiled + 3,
            $"{NativeBlockCompiler.CompiledCount - compiled} blocks compiled of 3");
    }

    [Fact]
    public void TheBlockInlinedInItsPredicatesIl()
    {
        int inlined = Shumway.Compiler.Il.NativeBlockInliner.InlinedCount;
        var e = Engine(threshold: 1);
        for (int i = 0; i < 4; i++) Agree(e);
        Assert.True(Shumway.Compiler.Il.NativeBlockInliner.InlinedCount >= inlined + 3,
            $"{Shumway.Compiler.Il.NativeBlockInliner.InlinedCount - inlined} blocks inlined of 3");
    }

    [Fact]
    public void TheInterpreterOfBlocks()
    {
        NativeBlockCompiler.ForceInterpreter = true;
        try { Agree(Engine(threshold: 0)); }
        finally { NativeBlockCompiler.ForceInterpreter = false; }
    }

    /// <summary>Until a native function is handed the array, nothing but the
    /// engine sees its memory: the text is kept and the memory is not
    /// written. The first function to receive the address finds the text
    /// there, and from then on a write goes to the memory at once.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TheMemoryIsWrittenWhenItsAddressFirstLeaves(int threshold)
    {
        var e = Engine(threshold);
        for (int i = 0; i < 3; i++) Assert.True(e.Query("same(abc, abc).").Success);
        var owned = e.NativeTextOf("tbuf")!.Owned!;
        Assert.False(owned.Exposed);
        Assert.Equal(0, Marshal.ReadByte(owned.Pointer));
        Assert.True(e.Query("kept(T), T == abc.").Success);

        // strlen is the system library's: it reads the memory.
        for (int i = 0; i < 3; i++) Assert.True(e.Query("len(N), N =:= 3.").Success);
        Assert.True(owned.Exposed);
        Assert.Equal((byte)'a', Marshal.ReadByte(owned.Pointer));

        Assert.True(e.Query("same(xyzw, xyzw).").Success);
        Assert.Equal((byte)'x', Marshal.ReadByte(owned.Pointer));
        Assert.True(e.Query("len(N), N =:= 4.").Success);
    }

    /// <summary>A text that does not fit, or that the encoding may read back
    /// as another, is written to the memory at once: what the block reads is
    /// what the memory holds.</summary>
    [Fact]
    public void ATextTheMemoryWouldChange_IsWrittenAtOnce()
    {
        var e = Engine(threshold: 0);
        string longer = new string('k', 40);
        Assert.False(e.Query($"same({longer}, {longer}), kept(T), T == {longer}.").Success);
        Assert.True(e.Query($"kept(T), atom_length(T, 31).").Success);
        Assert.True(e.Query("same('ma\\u00F1ana', 'ma\\u00F1ana'), kept(T), T == 'ma\\u00F1ana'.").Success);
        Assert.False(e.NativeTextOf("tbuf")!.Owned!.Exposed);
        Assert.NotEqual(0, Marshal.ReadByte(e.NativeTextOf("tbuf")!.Owned!.Pointer));
    }
}
