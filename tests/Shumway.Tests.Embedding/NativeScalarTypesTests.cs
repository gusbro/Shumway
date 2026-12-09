using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Shumway.Compiler.NativeC;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendment of 2026-12-09: a native prototype may name any
/// integer type of C, signed or unsigned, as a parameter, a result or the
/// cell of an out-pointer, and each is marshalled at its own width and sign.
/// A <c>char</c> parameter, an <c>unsigned int</c> or <c>size_t</c> one and
/// an <c>unsigned long</c> result were refused, and a <c>char</c> or
/// <c>short</c> result was read as a whole register: the value with whatever
/// the register held above it.</summary>
public sealed class NativeScalarTypesTests
{
    private readonly ITestOutputHelper _output;
    public NativeScalarTypesTests(ITestOutputHelper output) => _output = output;

    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    private static PrologEngine Engine(string prototypes, string clauses)
    {
        var e = new PrologEngine();
        e.UseNativeLibrary(SystemC);
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n:- c.\n" + prototypes + "\n:- prolog.\n" + clauses);
        return e;
    }

    // abs/1 answers an int. Declared with a narrower result, the prototype
    // says how much of the register is the function's: the rest is what a
    // function that really returns that type leaves there.
    [Theory]
    [InlineData("char", -850, 82)]              // 0x352: the low byte
    [InlineData("char", -200, -56)]             // 0xC8, signed
    [InlineData("unsigned char", -200, 200)]
    [InlineData("short", -70000, 4464)]         // 0x11170: the low 16 bits
    [InlineData("short", -65529, -7)]           // 0xFFF9, signed
    [InlineData("unsigned short", -65529, 65529)]
    [InlineData("int", -70000, 70000)]
    public void AResultIsReadAtItsOwnWidthAndSign(string type, int given, int expected)
    {
        var e = Engine($"{type} abs(int);", "magnitude(X, R) :- integer(X), { r:int; r = 'abs'(X); R is r }.");
        Assert.True(e.Query($"magnitude({given}, R), R =:= {expected}.").Success, $"{type} abs({given})");
    }

    // toupper/1 takes an int: a char argument reaches it whole.
    [Fact]
    public void ACharParameterIsPassedByValue()
    {
        var e = Engine("int toupper(char);", "upper(C, R) :- integer(C), { r:int; r = 'toupper'(C); R is r }.");
        Assert.True(e.Query("upper(0'a, R), R =:= 0'A.").Success);
    }

    // strncmp/3 takes a size_t, strtoul/3 answers an unsigned long, and
    // srand/1 takes an unsigned int.
    [Fact]
    public void UnsignedAndSizeTypesAreTaken()
    {
        var e = Engine(
            "typedef char *pchar;\n"
            + "int strncmp(const char*, const char*, size_t);\n"
            + "unsigned long strtoul(const char*, char**, int);\n"
            + "void srand(unsigned int);\nint rand(void);",
            "same_start(A, B, N) :- atom(A), atom(B), integer(N), { r:int; r = 'strncmp'(A, B, N); R is r }, R =:= 0.\n"
            + "number_of(A, N) :- atom(A), { End:pchar; n:long; n = 'strtoul'(A, &End, 10); N is n }.\n"
            + "first_after(Seed, R) :- integer(Seed), { 'srand'(Seed); r:int; r = 'rand'(); R is r }.\n");
        Assert.True(e.Query("same_start(abcdef, abcxyz, 3).").Success);
        Assert.False(e.Query("same_start(abcdef, abcxyz, 4).").Success);
        // Above the largest signed 32-bit number: unsigned, not negative.
        Assert.True(e.Query("number_of('4000000000', N), N =:= 4000000000.").Success);
        Assert.True(e.Query("first_after(7, A), first_after(7, B), A =:= B, first_after(8, C), C =\\= A.").Success);
    }

    [Fact]
    public void EachTypeIsMarshalledAtItsWidth()
    {
        var none = new Dictionary<string, CType>();
        NativeCall.Signature Of(string text)
            => NativeCall.FromPrototype(CParser.ParseDeclarations(text).OfType<CPrototype>().Single(), none);

        var sig = Of("unsigned short f(char, unsigned char, short, unsigned short, int, unsigned int, unsigned, long long, unsigned long long);");
        Assert.Equal(typeof(ushort), sig.ReturnType);
        Assert.Equal(new[]
        {
            typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(uint),
            typeof(long), typeof(ulong),
        }, sig.ParamClrTypes);

        // A long, and its unsigned, are the platform's; a size is a pointer's.
        var wide = Of("unsigned long g(long, unsigned long int, size_t, long unsigned);");
        Assert.Equal(NativeCall.CULong, wide.ReturnType);
        Assert.Equal(new[]
        {
            NativeCall.CLong, NativeCall.CULong, IntPtr.Size == 4 ? typeof(uint) : typeof(ulong), NativeCall.CULong,
        }, wide.ParamClrTypes);
        Assert.Equal(NativeCall.CLong == typeof(int) ? typeof(uint) : typeof(ulong), NativeCall.CULong);

        // A pointer to one is an out-parameter of that width; a pointer to a
        // character type is text.
        var outs = Of("int h(size_t*, unsigned char*, unsigned short*, char*);");
        Assert.Equal(new[]
        {
            NativeCall.Kind.OutScalar, NativeCall.Kind.StringIn, NativeCall.Kind.OutScalar, NativeCall.Kind.StringIn,
        }, outs.ParamKinds);
        Assert.Equal(IntPtr.Size == 4 ? typeof(uint) : typeof(ulong), outs.ParamElemTypes[0]);
        Assert.Equal(typeof(ushort), outs.ParamElemTypes[2]);
    }

    // A library compiled for the test, when a C compiler is at hand. The two
    // functions declared `char` and `short` in the prototypes return an int
    // with the high bits set: what a register holds above a narrow result.
    private const string CSource = @"
        #include <stddef.h>
        #ifdef _MSC_VER
        #define EXPORT __declspec(dllexport)
        #else
        #define EXPORT __attribute__((visibility(""default"")))
        #endif
        EXPORT int w_between(int a, char c, int b) { return a * 1000 + c * 10 + b; }
        EXPORT int w_unsigned(unsigned int u, size_t s) { return (u == 3000000000u) + 2 * (s == 70000); }
        EXPORT unsigned long w_wide_unsigned(long x) { return 3000000000ul + (unsigned long)x; }
        EXPORT int w_narrow_char(int x) { (void)x; return (int)0x12345642; }
        EXPORT int w_narrow_short(int x) { (void)x; return (int)0x1234FFF9; }
        EXPORT int w_outs(size_t *big, unsigned short *small) { *big = 70000; *small = 60000; return 1; }
        EXPORT int w_long_then_int(long a, int b) { return (a == -3) * 10 + (b == 4); }
        EXPORT long w_negative_long(void) { return -3; }
        ";

    private const string CProgram = @"
        :- set_prolog_flag(arity_compat, true).
        :- c.
        int w_between(int a, char c, int b);
        int w_unsigned(unsigned int u, size_t s);
        unsigned long w_wide_unsigned(long x);
        char w_narrow_char(int);
        short w_narrow_short(int);
        int w_outs(size_t*, unsigned short*);
        int w_long_then_int(long, int);
        long w_negative_long(void);
        :- prolog.
        charin(A, C, B, R) :- integer(A), integer(C), integer(B), { r:int; r = 'w_between'(A, C, B); R is r }.
        uint(U, S, R) :- integer(U), integer(S), { r:int; r = 'w_unsigned'(U, S); R is r }.
        ulong(X, R) :- integer(X), { r:long; r = 'w_wide_unsigned'(X); R is r }.
        retchar(X, R) :- integer(X), { r:int; r = 'w_narrow_char'(X); R is r }.
        retshort(X, R) :- integer(X), { r:int; r = 'w_narrow_short'(X); R is r }.
        outs(Big, Small) :- { b:long; s:int; r:int; b = 0; s = 0; r = 'w_outs'(&b, &s); Big is b; Small is s }.
        long_then_int(A, B, R) :- integer(A), integer(B), { r:int; r = 'w_long_then_int'(A, B); R is r }.
        neglong(R) :- { r:long; r = 'w_negative_long'(); R is r }.
        ";

    [Fact]
    public void ALibraryCompiledForTheTest_AgreesOnEveryType()
    {
        string? dll = NativeTestDll.TryBuild(CSource, "scalartypes", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED: " + note + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        var e = new PrologEngine();
        e.UseNativeLibrary(dll);
        e.ConsultString(CProgram);
        // A char between two ints: each lands where the function reads it.
        Assert.True(e.Query("charin(2, 66, 5, R), R =:= 2665.").Success);
        Assert.True(e.Query("uint(3000000000, 70000, R), R =:= 3.").Success);
        Assert.True(e.Query("ulong(9, R), R =:= 3000000009.").Success);
        Assert.True(e.Query("retchar(0, R), R =:= 66.").Success);
        Assert.True(e.Query("retshort(0, R), R =:= -7.").Success);
        Assert.True(e.Query("outs(Big, Small), Big =:= 70000, Small =:= 60000.").Success);
        // A long before an int: the int is not read from the long's high half.
        Assert.True(e.Query("long_then_int(-3, 4, R), R =:= 11.").Success);
        Assert.True(e.Query("neglong(R), R =:= -3.").Success);
    }

    // _controlfp_s writes the floating-point control word through an
    // unsigned int pointer, and takes two unsigned ints.
    [Fact]
    public void AnUnsignedOutParameterIsWrittenThrough()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        var e = Engine("int _controlfp_s(unsigned int*, unsigned int, unsigned int);",
            "control_word(W, R) :- { w:int; r:int; w = 0; r = '_controlfp_s'(&w, 0, 0); W is w; R is r }.");
        Assert.True(e.Query("control_word(W, R), R =:= 0, W > 0.").Success);
    }
}
