using System;
using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendment of 2026-12-07: a function with a prototype in
/// a <c>:- c</c> region is a native function without a <c>:- native</c>
/// declaration. The order a call resolves in does not change: a string
/// intrinsic, a method of the interop class, an export of a native library.</summary>
public sealed class NativePrototypeTests
{
    private static class Interop
    {
        // Rebuilds an integer term N as result(N + 1) in the snapshot it is handed.
        public static int bump_proto(Reftype r)
        {
            if (r.Ntype != Reftype.Codes.Integer) return 0;
            long v = r.Cint;
            r.Ntype = Reftype.Codes.Functor;
            r.Cstr = "result";
            r.Nelem = 1;
            r.Pars = new[] { new Reftype { Ntype = Reftype.Codes.Integer, Cint = v + 1 } };
            return 1;
        }

        public static int twice_proto(int x) => 2 * x;

        public static string banner_proto() => "text";
    }

    private const string Flag = ":- set_prolog_flag(arity_compat, true).\n";

    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        return e;
    }

    // As NativeDirectiveSnapshotTests, without the declaration.
    [Fact]
    public void AFunctionWithAPrototype_ReceivesItsSnapshot_WithoutBeingDeclared()
    {
        var e = Engine();
        e.ConsultString(Flag
            + ":- c.\nreftype par1ref;\nint bump_proto(reftype);\n:- prolog.\n"
            + "go(In, Out) :-\n"
            + "  { Ptr: preftype; Ptr is &par1ref },\n"
            + "  fill_par(In, Ptr),\n"
            + "  { ret: int; ret = 'bump_proto'(par1ref); Ret is ret },\n"
            + "  Ret =:= 1,\n"
            + "  reftype_term(Out, Ptr).\n");
        Assert.True(e.Query("go(10, Out), Out == result(11).").Success);
    }

    [Fact]
    public void AFunctionTheInteropClassProvides_ResolvesToIt()
    {
        var e = Engine();
        e.ConsultString(Flag
            + ":- c.\nint twice_proto(int);\n:- prolog.\n"
            + "twice(X, Y) :- integer(X), { r: int; r = 'twice_proto'(X); Y is r }.\n");
        Assert.True(e.Query("twice(21, Y), Y =:= 42.").Success);
    }

    // The header a program includes may give the intrinsics prototypes too.
    [Fact]
    public void AStringIntrinsicWithAPrototype_IsStillTheEngines()
    {
        var e = Engine();
        e.ConsultString(Flag
            + ":- c.\nconst char* banner_proto(void);\nvoid MakePrologString(char*, char**);\n:- prolog.\n"
            + "banner(Out) :- { 'MakePrologString'('banner_proto'(void), &Out) }.\n");
        Assert.True(e.Query("banner(Out), Out == text.").Success);
    }

    // abs/1 of the platform's C library: the interop class has no such method,
    // and nothing declares the function native.
    [Fact]
    public void AFunctionOnlyANativeLibraryHas_IsCalled_WithoutBeingDeclared()
    {
        var e = Engine();
        e.UseNativeLibrary(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
            : "libc.so.6");
        e.ConsultString(Flag
            + ":- c.\nint abs(int);\n:- prolog.\n"
            + "magnitude(X, Y) :- integer(X), { r: int; r = 'abs'(X); Y is r }.\n");
        Assert.True(e.Query("magnitude(-5, Y), Y =:= 5.").Success);
        Assert.True(e.Query("magnitude(7, Y), Y =:= 7.").Success);
    }

    // Neither the interop class nor a registered library has it.
    [Theory]
    [InlineData(":- c.\nint nowhere_proto(int);\n:- prolog.\n")]
    [InlineData("")]
    public void AFunctionNothingProvides_IsRefusedAtConsult(string region)
    {
        var e = Engine();
        var error = Assert.ThrowsAny<Exception>(() => e.ConsultString(Flag + region
            + "nowhere(X, Y) :- integer(X), { r: int; r = 'nowhere_proto'(X); Y is r }.\n"));
        Assert.Contains("nowhere_proto", error.ToString());
    }
}
