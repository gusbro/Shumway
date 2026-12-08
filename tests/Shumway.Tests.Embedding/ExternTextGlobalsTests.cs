using System;
using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-022, amendment of 2026-12-07: an <c>extern</c> char array or
/// char pointer of a <c>:- c</c> region is native memory, which C reads and
/// writes too: the export of a registered native library, or, for an array
/// no library exports, a buffer of the engine's. <c>MakeCString</c> writes the
/// text there, a native function receives its address, and
/// <c>MakePrologString</c> reads what is there. A block that names one runs in
/// the interpreter, whatever the tier its predicate runs on.</summary>
public sealed class ExternTextGlobalsTests
{
    private readonly ITestOutputHelper _output;
    public ExternTextGlobalsTests(ITestOutputHelper output) => _output = output;

    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    private static PrologEngine Engine(string path, string library)
    {
        var e = new PrologEngine();
        e.UseNativeLibrary(library);
        if (path == "tier0") e.IlPromotion.Threshold = 0;
        if (path == "tier1") { e.IlPromotion.Threshold = 1; e.IlPromotion.BackgroundCompilation = false; }
        return e;
    }

    private static void Holds(PrologEngine e, string path, string goal)
    {
        for (int i = 0; i < (path == "tier1" ? 4 : 1); i++)
            Assert.True(e.Query(goal).Success, $"{path}: {goal}");
    }

    // strcat writes into the buffer it is given: the engine's, since the
    // system library exports no such name.
    private const string Joins = @"
        :- set_prolog_flag(arity_compat, true).
        :- public join/3, keep_text/1, kept_text/1.
        :- c.
        extern char xbuf[];
        extern char small[8];
        char* strcat(char*, char*);
        :- prolog.
        join(A, B, C) :- atom(B), { 'MakeCString'(xbuf, 100, &A); 'strcat'(xbuf, B); 'MakePrologString'(xbuf, &C) }.
        keep_text(A) :- { 'MakeCString'(small, 100, &A) }.
        kept_text(C) :- { 'MakePrologString'(small, &C) }.
        ";

    [Theory]
    [InlineData("default")]
    [InlineData("tier0")]
    [InlineData("tier1")]
    public void AFunctionWritesIntoTheBuffer_AndTheBlockReadsIt(string path)
    {
        var e = Engine(path, SystemC);
        e.ConsultString(Joins);
        Holds(e, path, "join(abc, def, C), C == abcdef.");
    }

    [Fact]
    public void TheBufferKeepsItsText_AndItsSize()
    {
        var e = Engine("default", SystemC);
        e.ConsultString(Joins);
        Holds(e, "default", "keep_text(abcdefghijk).");
        Holds(e, "default", "kept_text(C), C == abcdefg.");
    }

    private const string CSource = """
        __declspec(dllexport) char gtext[64];
        __declspec(dllexport) char *gptr;
        static char pointed[32] = "pointed to";
        __declspec(dllexport) int fill_globals(int n) {
            const char *s = "written by C";
            int i = 0;
            for (; s[i]; i++) gtext[i] = s[i];
            gtext[i] = 0;
            gptr = pointed;
            return n;
        }
        __declspec(dllexport) int upcase(char *p) {
            int i = 0;
            for (; p[i]; i++) if (p[i] >= 'a' && p[i] <= 'z') p[i] = (char)(p[i] - 32);
            return i;
        }
        """;

    private const string Exported = @"
        :- set_prolog_flag(arity_compat, true).
        :- public read_globals/2, up/2.
        :- c.
        extern char gtext[];
        extern char *gptr;
        int fill_globals(int);
        int upcase(char*);
        :- prolog.
        read_globals(T, P) :- { 'fill_globals'(1); 'MakePrologString'(gtext, &T); 'MakePrologString'(gptr, &P) }.
        up(In, Out) :- { 'MakeCString'(gtext, 64, &In); 'upcase'(gtext); 'MakePrologString'(gtext, &Out) }.
        ";

    [Theory]
    [InlineData("default")]
    [InlineData("tier0")]
    [InlineData("tier1")]
    public void TheLibrarysOwnGlobals_AreReadAndWritten(string path)
    {
        string? dll = NativeTestDll.TryBuild(CSource, "externtext", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED: " + note + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        var e = Engine(path, dll);
        e.ConsultString(Exported);
        Holds(e, path, "read_globals(T, P), T == 'written by C', P == 'pointed to'.");
        Holds(e, path, "up(abc, Out), Out == 'ABC'.");
    }

    // One module names it extern, another defines it: the program's own, as
    // a global defined in a :- c region is, whichever loads first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnExternTheProgramDefines_IsTheProgramsOwn(bool definitionFirst)
    {
        const string Names = @"
            :- set_prolog_flag(arity_compat, true).
            :- c.
            extern char shared_text[];
            :- prolog.
            uses(A) :- atom(A), { 'MakeCString'(shared_text, 16, &A) }.
            ";
        const string Defines = @"
            :- set_prolog_flag(arity_compat, true).
            :- c.
            char shared_text[64];
            :- prolog.
            ";
        var e = Engine("default", SystemC);
        foreach (var text in definitionFirst ? new[] { Defines, Names } : new[] { Names, Defines })
            e.ConsultString(text);
        Assert.Null(e.ExternTextOf("shared_text"));
        var named = Engine("default", SystemC);
        named.ConsultString(Names);
        Assert.NotNull(named.ExternTextOf("shared_text"));
    }
}
