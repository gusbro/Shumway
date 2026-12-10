using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendment of 2026-12-10: a pointer variable of a block,
/// other than a reftype, is an address, an integer to the program. Given a
/// char array it is the address of its memory: <c>make_c_string/4</c> writes
/// there, <c>make_prolog_string/2</c> reads there, and a <c>char*</c> or
/// <c>void*</c> parameter gets it as it is. Being an integer, it crosses
/// predicates and the database. The functions are those of the platform's C
/// library; the blocks run interpreted, compiled, and from Tier-1 code.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class NativePointerAddressTests
{
    // Methods of the interop class: they have no memory, so their text is
    // the atom.
    private static class Interop
    {
        public static int width(string s) => s.Length;
        public static long handle_of(int n) => 1000L + n;
        public static string? label_of(int n) => n != 0 ? "label" : null;
    }

    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- public address/1, filled/2, seen_by_c/2, written_by_c/2, side_by_side/2.
        :- public handed/2, kept/2, bounded/3, through/3, in_place/3, length_at/2.
        :- public exponent_into/2, read_back/2, rewritten/4, nothing_in/1.
        :- public counted/2, handle/2, label/2, through_local/2, fill_at/2.
        :- dynamic pointer_kept/1.
        :- c.
        typedef char *pchar;
        typedef void *pvoid;
        typedef int *pint;
        char area[24];
        int strlen(const char*);
        char *strcpy(char*, const char*);
        void *memchr(const void*, int, size_t);
        double frexp(double, int*);
        int width(const char*);
        void *handle_of(int);
        char *label_of(int);
        :- prolog.
        address(P) :- { P: pchar; P is area }.
        filled(T, N) :- atom(T), { P: pchar; P is area }, make_c_string(P, 24, T, _),
            { L: int; L is 'strlen'(P) }, N = L.
        seen_by_c(T, N) :- atom(T), { P: pchar; P is area }, make_c_string(P, 24, T, _),
            { L: int; L is 'strlen'(area) }, N = L.
        written_by_c(T, S) :- atom(T), { 'strcpy'(area, T) }, { P: pchar; P is area },
            make_prolog_string(P, S).
        side_by_side(T, N) :- atom(T), { 'strcpy'(area, T) }, { P: pchar; P is area },
            { L: int; L is 'strlen'(P) }, N = L.
        length_at(P, N) :- { L: int; L is 'strlen'(P) }, N = L.
        handed(T, N) :- atom(T), address(P), make_c_string(P, 24, T, _), length_at(P, N).
        kept(T, N) :- atom(T), address(P), retractall(pointer_kept(_)), assertz(pointer_kept(P)),
            make_c_string(P, 24, T, _), pointer_kept(Q), length_at(Q, N).
        bounded(T, W, N) :- atom(T), address(P), make_c_string(P, 4, T, W), length_at(P, N).
        through(T, C, N) :- atom(T), integer(C),
            { 'strcpy'(area, T); Q: pvoid; Q is 'memchr'(area, C, 24) }, Q \= 0, length_at(Q, N).
        in_place(T, N, S) :- atom(T),
            { P: pchar; P is area; 'MakeCString'(P, 24, &T); L: int; L is 'strlen'(area) }, N = L,
            make_prolog_string(P, S).
        exponent_into(X, N) :- float(X),
            { P: pint; P is area; m: double; m = 'frexp'(X, P); L: int; L is 'strlen'(area) }, N = L.
        read_back(T, S) :- atom(T), { 'strcpy'(area, T) }, address(P), { P: pchar; S: pchar; 'MakePrologString'(P, &S) }.
        rewritten(A, B, S0, S) :- atom(A), atom(B), { 'strcpy'(area, A) },
            { 'MakePrologString'(area, &S0); P: pchar; P is area; 'MakeCString'(P, 24, &B); 'MakePrologString'(area, &S) }.
        nothing_in(S) :- { s: pchar; S: pchar; 'MakePrologString'(s, &S) }.
        counted(T, N) :- atom(T), address(P), make_c_string(P, 24, T, _), { L: int; L is 'width'(P) }, N = L.
        handle(N, H) :- integer(N), { H: pvoid; H is 'handle_of'(N) }.
        label(N, R) :- integer(N), { R is 'label_of'(N) }.
        fill_at(P, T) :- atom(T), { P: pchar; 'MakeCString'(P, 24, &T) }.
        through_local(T, S) :- atom(T), { q: pchar; q = area; 'strcpy'(q, T) }, address(P),
            make_prolog_string(P, S).
        ";

    private static PrologEngine Engine(string mode)
    {
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        e.UseNativeLibrary(SystemC);
        e.IlPromotion.Threshold = mode == "il" ? 1 : 0;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(Program);
        return e;
    }

    // Runs the queries the way asked, a few times over for Tier-1 code, and
    // checks that the blocks ran so: a block the compiler gives up on is
    // interpreted without a word, and would pass for the compiled one.
    private static void Each(string mode, int blocks, params string[] queries)
    {
        bool before = NativeBlockCompiler.ForceInterpreter;
        NativeBlockCompiler.ForceInterpreter = mode == "interpreter";
        try
        {
            // Tier-1 code holds a block in its own body, or calls the
            // compiled one.
            int had = NativeBlockCompiler.CompiledCount + Shumway.Compiler.Il.NativeBlockInliner.InlinedCount;
            var e = Engine(mode);
            for (int round = 0; round < (mode == "il" ? 4 : 1); round++)
                foreach (string q in queries)
                    Assert.True(e.Query(q).Success, $"{mode}: {q}");
            int made = NativeBlockCompiler.CompiledCount + Shumway.Compiler.Il.NativeBlockInliner.InlinedCount - had;
            if (mode == "interpreter") Assert.Equal(0, made);
            else Assert.True(made >= blocks, $"{made} blocks compiled of {blocks}");
        }
        finally
        {
            NativeBlockCompiler.ForceInterpreter = before;
        }
    }

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void AVariableGivenACharArray_IsItsAddress(string mode) => Each(mode, 1,
        @"address(P), integer(P), P =\= 0, address(Q), P == Q.");

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void TheTextGoesToTheMemory_WhereCReadsIt(string mode) => Each(mode, 4,
        "filled(hello, N), N == 5.",
        "seen_by_c(planet, N), N == 6.",
        "filled('', N), N == 0.");

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void WhatCWrites_IsWhatTheProgramReads(string mode) => Each(mode, 2,
        "written_by_c(abc, S), S == abc.",
        "written_by_c(longer_text, S), S == longer_text.");

    // Nothing between the blocks names the variable: it is the clause's.
    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void TwoBlocksSideBySide_ShareAVariable(string mode) => Each(mode, 3,
        "side_by_side(abcd, N), N == 4.");

    // length_at/2 declares nothing: the parameter it passes the variable to
    // says it is a pointer.
    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void APointerCrossesPredicates_AndTheDatabase(string mode) => Each(mode, 2,
        "handed(hello, N), N == 5.",
        "kept(abcdef, N), N == 6.");

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void MakeCString_KeepsWithinItsLength(string mode) => Each(mode, 2,
        "bounded(abcdef, W, N), W == 3, N == 3.");

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void AVoidPointer_IsPassedAsItIs(string mode) => Each(mode, 2,
        "through(hello, 0'l, N), N == 3.",
        @"\+ through(hello, 0'z, _).");

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void MakeCString_InTheBlock_GoesThroughThePointer(string mode) => Each(mode, 1,
        "in_place(xyz, N, S), N == 3, S == xyz.");

    // A pointer variable to a pointer parameter: the address it holds, and
    // what the function writes there is in the char array.
    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void APointerVariable_IsPassedAsItIs_ToAnyPointer(string mode) => Each(mode, 1,
        "exponent_into(8.0, N), N == 1.",
        "exponent_into(0.75, N), N == 0.");

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void MakePrologString_InTheBlock_ReadsThroughThePointer(string mode) => Each(mode, 3,
        "read_back(abc, S), S == abc.");

    // The pointer comes from outside the block.
    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void MakeCString_InTheBlock_WritesWhereThePointerPoints(string mode) => Each(mode, 3,
        "address(P), fill_at(P, abcde), length_at(P, N), N == 5.");

    // The block read the array before it wrote through the pointer: it reads
    // it again after.
    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void AWriteThroughThePointer_IsWhatTheArrayHoldsAfter(string mode) => Each(mode, 2,
        "rewritten(before, after, S0, S), S0 == before, S == after.");

    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void ANameWithNoText_IsSaid_IntoAPointerToo(string mode)
    {
        bool before = NativeBlockCompiler.ForceInterpreter;
        NativeBlockCompiler.ForceInterpreter = mode == "interpreter";
        try
        {
            var e = Engine(mode);
            for (int round = 0; round < (mode == "il" ? 4 : 1); round++)
            {
                var ex = Assert.ThrowsAny<System.Exception>(() => e.Query("nothing_in(S).").Success);
                Assert.Contains("'s' has no text", ex.ToString());
            }
        }
        finally
        {
            NativeBlockCompiler.ForceInterpreter = before;
        }
    }

    // A method of the interop class takes the text at the address, and gives
    // an address (an integer) or a text (the atom) to a pointer variable. The
    // blocks are inlined in the predicate's Tier-1 code.
    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void TheInteropClass_TakesAndGivesPointers(string mode)
    {
        int inlined = Shumway.Compiler.Il.NativeBlockInliner.InlinedCount;
        Each(mode, 3,
            "counted(hello, N), N == 5.",
            "handle(7, H), H == 1007.",
            "label(1, R), R == label.",
            "label(0, R), R == 0.");
        if (mode == "il")
            Assert.True(Shumway.Compiler.Il.NativeBlockInliner.InlinedCount >= inlined + 3,
                $"{Shumway.Compiler.Il.NativeBlockInliner.InlinedCount - inlined} blocks inlined of 3");
    }

    // A local of the block given the array is the array: what a function
    // writes through it is there after the block.
    [Theory]
    [InlineData("interpreter")]
    [InlineData("delegate")]
    [InlineData("il")]
    public void ALocalGivenTheArray_WritesTheArray(string mode) => Each(mode, 2,
        "through_local(written, S), S == written.",
        "through_local(again, S), S == again.");

    // A bundle without the source: the blocks are resolved against the
    // declarations it carries.
    [Fact]
    public void ABundle_KeepsThePointers()
    {
        var bytes = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(
                Program, "prog", ShmoBuildMode.Release) },
            EntryPoints = new[]
            {
                new PredicateRef("through_local", 2),
                new PredicateRef("rewritten", 4),
                new PredicateRef("handed", 2),
            },
            StripSource = true,
            BakePrelude = true,
        }).Bytes!;
        var e = new PrologEngine();
        e.UseNativeLibrary(SystemC);
        e.LoadBundle(BundleReader.FromBytes(bytes));
        Assert.True(e.Query("through_local(bundled, S), S == bundled.").Success);
        Assert.True(e.Query("rewritten(one, two, S0, S), S0 == one, S == two.").Success);
        Assert.True(e.Query("handed(hello, N), N == 5.").Success);
    }

    [Fact]
    public void ANullAddress_HasNoMemoryToWrite()
    {
        var e = Engine("delegate");
        Assert.False(e.Query("make_c_string(0, 24, abc, _).").Success);
    }
}
