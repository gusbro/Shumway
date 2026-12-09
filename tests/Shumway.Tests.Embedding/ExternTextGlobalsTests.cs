using System;
using System.Runtime.InteropServices;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-022, amendments of 2026-12-07 and 2026-12-09: a char array
/// of a <c>:- c</c> region, and an <c>extern</c> char pointer, is native
/// memory, which C reads and writes too. An array the program defines is a
/// buffer of the engine's; an <c>extern</c> one is the export of a registered
/// native library, or, for an array no library exports, a buffer of the
/// engine's. <c>MakeCString</c> writes the text there, a native function
/// receives its address, and <c>MakePrologString</c> reads what is there. A
/// block that names one runs in the interpreter, whatever the tier its
/// predicate runs on.</summary>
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

    // One module defines the array and another names it extern: one buffer
    // of the engine's, of the size the definition gives, whichever loads
    // first. A function called from either module writes into it, and both
    // read what is there.
    private const string NamesShared = @"
        :- set_prolog_flag(arity_compat, true).
        :- public far_join/3, far_read/1.
        :- c.
        extern char shared_text[];
        char* strcat(char*, char*);
        :- prolog.
        far_join(A, B, C) :- atom(B), { 'MakeCString'(shared_text, 100, &A); 'strcat'(shared_text, B); 'MakePrologString'(shared_text, &C) }.
        far_read(C) :- { 'MakePrologString'(shared_text, &C) }.
        ";

    private const string DefinesShared = @"
        :- set_prolog_flag(arity_compat, true).
        :- public near_join/3, near_read/1, near_keep/1.
        :- c.
        char shared_text[12];
        char* strcat(char*, char*);
        :- prolog.
        near_join(A, B, C) :- atom(B), { 'MakeCString'(shared_text, 100, &A); 'strcat'(shared_text, B); 'MakePrologString'(shared_text, &C) }.
        near_read(C) :- { 'MakePrologString'(shared_text, &C) }.
        near_keep(A) :- { 'MakeCString'(shared_text, 100, &A) }.
        ";

    [Theory]
    [InlineData("default", true)]
    [InlineData("default", false)]
    [InlineData("tier0", true)]
    [InlineData("tier1", true)]
    [InlineData("tier1", false)]
    public void AnArrayTheProgramDefines_IsOneBufferForEveryModule(string path, bool definitionFirst)
    {
        var e = Engine(path, SystemC);
        foreach (var text in definitionFirst ? new[] { DefinesShared, NamesShared } : new[] { NamesShared, DefinesShared })
            e.ConsultString(text);
        Assert.Equal(12, e.NativeTextOf("shared_text")!.Capacity);
        // The function's own writing stays, where the module defines the
        // array and where it names it.
        Holds(e, path, "near_join(abc, def, C), C == abcdef.");
        Holds(e, path, "far_read(C), C == abcdef.");
        Holds(e, path, "far_join(xy, z, C), C == xyz.");
        Holds(e, path, "near_read(C), C == xyz.");
        // Of the definition's size: eleven characters and the NUL.
        Holds(e, path, "near_keep(abcdefghijklmnop), far_read(C), C == abcdefghijk.");
    }

    // The module that names the array loads and writes before the one that
    // defines it: the text is still there, and the size is the definition's.
    [Fact]
    public void TextWrittenBeforeTheDefinitionLoads_Stays()
    {
        var e = Engine("default", SystemC);
        e.ConsultString(NamesShared);
        Holds(e, "default", "far_join(ab, cd, C), C == abcd.");
        e.ConsultString(DefinesShared);
        Assert.Equal(12, e.NativeTextOf("shared_text")!.Capacity);
        Holds(e, "default", "near_read(C), C == abcd.");
        Holds(e, "default", "far_read(C), C == abcd.");
        // The block that ran before the definition writes within its size now.
        Holds(e, "default", "far_join(abcdefghijklmn, x, C), C == abcdefghijkx.");
    }

    // A library's export of the same name is not the program's array: the
    // system library exports an atoi, which is a function's code.
    [Fact]
    public void AnArrayTheProgramDefines_IsNotTheLibrarysExport()
    {
        const string Defines = @"
            :- set_prolog_flag(arity_compat, true).
            :- public own_text/2.
            :- c.
            char atoi[16];
            :- prolog.
            own_text(A, T) :- { 'MakeCString'(atoi, 16, &A); 'MakePrologString'(atoi, &T) }.
            ";
        var e = Engine("default", SystemC);
        e.ConsultString(Defines);
        Holds(e, "default", "own_text(mine, T), T == mine.");
        Assert.NotNull(e.NativeTextOf("atoi")!.Owned);

        // The same name declared extern is the library's.
        var named = Engine("default", SystemC);
        named.ConsultString(Defines.Replace("char atoi[16];", "extern char atoi[16];").Replace("own_text(A, T) :- {", "own_text(A, T) :- fail, {"));
        Assert.Null(named.NativeTextOf("atoi")!.Owned);
    }

    // Nothing to make a string of: the error names what the block read. It
    // was a null deep in the engine, with no name in it.
    [Fact]
    public void ReadingATextNothingWrote_SaysWhichName()
    {
        const string Reads = @"
            :- set_prolog_flag(arity_compat, true).
            :- public unset/1.
            :- c.
            char *loose;
            :- prolog.
            unset(S) :- { 'MakePrologString'(loose, &S) }.
            ";
        var e = Engine("default", SystemC);
        e.ConsultString(Reads);
        var ex = Assert.ThrowsAny<Exception>(() => e.Query("unset(S).").Success);
        Assert.Contains("'loose' has no text", ex.ToString());
        Assert.DoesNotContain("ArgumentNullException", ex.ToString());
    }
}
