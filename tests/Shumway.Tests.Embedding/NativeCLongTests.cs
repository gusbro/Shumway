using System.Linq;
using System.Runtime.InteropServices;
using Shumway.Compiler.NativeC;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendment of 2026-12-09: a C <c>long</c> of a native
/// function is as wide as the platform makes it, 32 bits on Windows and 64 on
/// the 64-bit Unix targets. It was read as 64 bits everywhere: on Windows a
/// function that returned a negative <c>long</c> gave a large positive
/// number.</summary>
public sealed class NativeCLongTests
{
    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.UseNativeLibrary(SystemC);
        e.ConsultString(@"
            :- set_prolog_flag(arity_compat, true).
            :- public number_of/2, magnitude/2.
            :- c.
            long atol(const char*);
            long labs(long);
            :- prolog.
            number_of(A, R) :- atom(A), { R is 'atol'(A) }.
            magnitude(X, R) :- integer(X), { R is 'labs'(X) }.
            ");
        return e;
    }

    [Fact]
    public void ANegativeLongAFunctionReturns_IsNegative()
    {
        var e = Engine();
        Assert.True(e.Query("number_of('-5', R), R =:= -5.").Success);
        Assert.True(e.Query("number_of('7', R), R =:= 7.").Success);
        Assert.True(e.Query("magnitude(-9, R), R =:= 9.").Success);
    }

    // As in C: where a long is 32 bits, the function receives the low 32.
    [Fact]
    public void AnIntegerWiderThanALong_KeepsItsLowBits()
    {
        long expected = NativeCall.CLong == typeof(int) ? 5 : 4294967301;
        Assert.True(Engine().Query($"magnitude(4294967301, R), R =:= {expected}.").Success);
    }

    [Fact]
    public void TheWidthIsThePlatforms_AndLongLongIs64Bits()
    {
        var none = new System.Collections.Generic.Dictionary<string, CType>();
        CPrototype Proto(string text) => CParser.ParseDeclarations(text).OfType<CPrototype>().Single();
        bool is32 = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || System.IntPtr.Size == 4;
        Assert.Equal(is32 ? typeof(int) : typeof(long), NativeCall.CLong);
        var plain = NativeCall.FromPrototype(Proto("long f(long);"), none);
        Assert.Equal(NativeCall.CLong, plain.ReturnType);
        Assert.Equal(NativeCall.CLong, plain.ParamClrTypes[0]);
        var wide = NativeCall.FromPrototype(Proto("long long g(long long, int64_t);"), none);
        Assert.Equal(typeof(long), wide.ReturnType);
        Assert.Equal(new[] { typeof(long), typeof(long) }, wide.ParamClrTypes);
    }
}
