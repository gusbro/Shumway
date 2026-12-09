using System.Linq;
using System.Runtime.InteropServices;
using Shumway.Compiler.NativeC;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024: a prototype of a <c>:- c</c> region says how its function
/// is called. <c>_stdcall</c> or <c>__stdcall</c> between the type and the
/// name (and the Windows headers' names for it) makes the call a stdcall
/// one, where the function pops its arguments; the word was taken for the
/// function's name, and the prototype was dropped. It matters on x86: on
/// the 64-bit targets the two conventions are one.</summary>
public sealed class NativeCallingConventionTests
{
    private static CPrototype Proto(string text)
        => CParser.ParseDeclarations(text).OfType<CPrototype>().Single();

    [Theory]
    [InlineData("void _stdcall pause_ms(long);", "pause_ms", true)]
    [InlineData("int __stdcall mul_div(int, int, int);", "mul_div", true)]
    [InlineData("int WINAPI mul_div(int, int, int);", "mul_div", true)]
    [InlineData("char * __stdcall name_of(int);", "name_of", true)]
    [InlineData("int __cdecl plain(int);", "plain", false)]
    [InlineData("int plain(int);", "plain", false)]
    // The caller pops the arguments of a variadic function, whatever it says.
    [InlineData("int __stdcall print_all(char*, ...);", "print_all", false)]
    public void APrototypeSaysItsConvention(string text, string name, bool stdcall)
    {
        var proto = Proto(text);
        Assert.Equal(name, proto.Name);
        Assert.Equal(stdcall, proto.IsStdcall);
    }

    [Fact]
    public void TheCallIsMadeInThePrototypesConvention()
    {
        var none = new System.Collections.Generic.Dictionary<string, CType>();
        var std = NativeCall.FromPrototype(Proto("int __stdcall mul_div(int, int, int);"), none);
        var cdecl = NativeCall.FromPrototype(Proto("int mul_div(int, int, int);"), none);
        Assert.Equal(NativeCall.Convention.Stdcall, std.Convention);
        Assert.Equal(NativeCall.Convention.Cdecl, cdecl.Convention);
        // Two functions of one shape and two conventions do not share the
        // code that calls them.
        Assert.NotSame(std.Invoker, cdecl.Invoker);
        Assert.Same(std.Invoker, NativeCall.FromPrototype(Proto("int _stdcall other(int, int, int);"), none).Invoker);
    }

    // kernel32's functions are stdcall. Called many times: on x86 a call in
    // the wrong convention leaves the stack twelve bytes off each time.
    [Fact]
    public void AStdcallFunctionOfTheSystem_IsCalled()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        var e = new PrologEngine();
        e.UseNativeLibrary("kernel32.dll");
        e.ConsultString(@"
            :- set_prolog_flag(arity_compat, true).
            :- public scaled/4, many/1.
            :- c.
            int _stdcall MulDiv(int, int, int);
            :- prolog.
            scaled(A, B, C, R) :- integer(A), integer(B), integer(C), { R is 'MulDiv'(A, B, C) }.
            many(0) :- !.
            many(N) :- scaled(N, 6, 3, R), R =:= 2 * N, M is N - 1, many(M).
            ");
        Assert.True(e.Query("scaled(6, 7, 2, R), R =:= 21.").Success);
        Assert.True(e.Query("many(20000).").Success);
        Assert.Equal(NativeCall.Convention.Stdcall, e.ResolveNativeCall("MulDiv", 3).Signature!.Convention);
    }
}
