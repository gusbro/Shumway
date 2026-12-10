using System.Runtime.InteropServices;
using Shumway.Compiler.NativeC;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-024, amendment of 2026-12-09: a local of a block pointed at a
/// variable (<c>pe = &amp;e</c>) and handed to a native function is that
/// variable's address, as <c>&amp;e</c> written in the call is. The pointer
/// was given a reftype cursor instead, and the call failed converting the
/// cursor to a number. Each test runs the block both ways it can run with a
/// native call in it: interpreted, and compiled to a delegate.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class NativePointerLocalTests
{
    private readonly ITestOutputHelper _output;
    public NativePointerLocalTests(ITestOutputHelper output) => _output = output;

    private static string SystemC
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ucrtbase.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libSystem.B.dylib"
        : "libc.so.6";

    private const string Types = @"
        typedef int *pint;
        typedef short *pshort;
        typedef double *pdouble;
        typedef char *pchar;
        typedef char **ppchar;
        ";

    private const string Program = @"
        int exp_kept;
        pchar rest_kept;
        char tbuf[16];
        int strlen(const char*);
        double frexp(double, int*);
        double modf(double, double*);
        char *strcpy(char*, const char*);
        long strtol(const char*, char**, int);
        :- prolog.
        direct(X, M, E) :- float(X), { m:double; e:int; m = 'frexp'(X, &e); M is m; E is e }.
        through(X, M, E) :- float(X), { m:double; e:int; pe:pint; pe = &e; m = 'frexp'(X, pe); M is m; E is e }.
        whole(X, F, I) :- float(X), { f:double; i:double; pi:pdouble; pi = &i; f = 'modf'(X, pi); F is f; I is i }.
        first_char(A, C) :- atom(A), { c:char; pc:pchar; pc = &c; 'strcpy'(pc, A); C is c }.
        number_and_rest(A, N, Rest) :- atom(A), { n:long; rest:pchar; prest:ppchar; prest = &rest; n = 'strtol'(A, prest, 10); N is n; 'MakePrologString'(rest, &Rest) }.
        to_global(X) :- float(X), { m:double; pg:pint; pg = &exp_kept; m = 'frexp'(X, pg) }.
        global(E) :- { E is exp_kept }.
        rest_bound(A, N, Rest) :- atom(A), { Restp : ppchar; Restp is &rest_kept; N : long; N is 'strtol'(A, Restp, 10); 'MakePrologString'(rest_kept, &Rest) }.
        rest_assigned(A, N, Rest) :- atom(A), { restp:ppchar; restp = &rest_kept; n:long; n = 'strtol'(A, restp, 10); N is n; 'MakePrologString'(rest_kept, &Rest) }.
        rest_direct(A, N, Rest) :- atom(A), { n:long; n = 'strtol'(A, &rest_kept, 10); N is n; 'MakePrologString'(rest_kept, &Rest) }.
        to_global_in_sum(X) :- float(X), { m:double; pg:pint; pg = &exp_kept; m = 'frexp'(X, pg) + 1 }.
        to_global_bound(X, M) :- float(X), { pg:pint; pg = &exp_kept; M is 'frexp'(X, pg) }.
        to_global_called(X) :- float(X), { pg:pint; pg = &exp_kept; 'frexp'(X, pg) }.
        by_address(A, N) :- atom(A), { 'MakeCString'(tbuf, 16, &A); n:int; n = 'strlen'(&tbuf); N is n }.
        ";

    private static PrologEngine Engine(string library, string program)
    {
        var e = new PrologEngine();
        e.UseNativeLibrary(library);
        e.IlPromotion.Threshold = 0;   // the predicates stay on the interpreter
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n:- c.\n" + Types + program);
        return e;
    }

    // Runs `body` with the blocks interpreted or compiled, and checks that
    // they ran the way asked: a block the compiler gives up on is interpreted
    // without a word, and would pass for the compiled one.
    private static void Each(bool compiled, int blocks, System.Action body)
    {
        bool before = NativeBlockCompiler.ForceInterpreter;
        NativeBlockCompiler.ForceInterpreter = !compiled;
        try
        {
            int had = NativeBlockCompiler.CompiledCount;
            body();
            int made = NativeBlockCompiler.CompiledCount - had;
            if (compiled) Assert.True(made >= blocks, $"{made} blocks compiled of {blocks}");
            else Assert.Equal(0, made);
        }
        finally
        {
            NativeBlockCompiler.ForceInterpreter = before;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APointerLocal_IsTheAddressItWasGiven(bool compiled) => Each(compiled, blocks: 3, () =>
    {
        var e = Engine(SystemC, Program);
        Assert.True(e.Query("direct(8.0, M, E), M =:= 0.5, E =:= 4.").Success);
        Assert.True(e.Query("through(8.0, M, E), M =:= 0.5, E =:= 4.").Success);
        Assert.True(e.Query("through(0.75, M, E), M =:= 0.75, E =:= 0.").Success);
        // A pointer to a double.
        Assert.True(e.Query("whole(3.25, F, I), F =:= 0.25, I =:= 3.0.").Success);
    });

    // A char* a function writes one character through, given the address of
    // a char local.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APointerToACharLocal_TakesOneCharacter(bool compiled) => Each(compiled, blocks: 1, () =>
    {
        var e = Engine(SystemC, Program);
        Assert.True(e.Query("first_char('K', C), C =:= 0'K.").Success);
        Assert.True(e.Query("first_char(z, C), C =:= 0'z.").Success);
    });

    // The cell is of the parameter's own character type: the first byte of a
    // two-byte character is negative as a char, and above 127 unsigned.
    [Theory]
    [InlineData("char", -61, false)]
    [InlineData("char", -61, true)]
    [InlineData("unsigned char", 195, false)]
    [InlineData("unsigned char", 195, true)]
    public void TheCharacterCell_HasTheSignOfItsParameter(string type, int expected, bool compiled)
        => Each(compiled, blocks: 1, () =>
        {
            var e = Engine(SystemC, $@"
                char *strcpy({type}*, const char*);
                :- prolog.
                lead(A, C) :- atom(A), {{ c:char; pc:pchar; pc = &c; 'strcpy'(pc, A); C is c }}.
                ");
            Assert.True(e.Query($"atom_codes(A, [233]), lead(A, C), C =:= {expected}.").Success);
        });

    // A pointer to a char* local: the function leaves a pointer there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APointerToATextLocal_TakesTheText(bool compiled) => Each(compiled, blocks: 1, () =>
    {
        var e = Engine(SystemC, Program);
        Assert.True(e.Query("number_and_rest('42abc', N, Rest), N =:= 42, Rest == abc.").Success);
    });

    // A pointer at a char pointer of the program, bound with `is` or
    // assigned: the function leaves a text there, and the block reads it
    // from the global by its name, as when the address is written in the
    // call.
    [Fact]
    public void APointerAtACharPointerOfTheProgram_TakesTheText()
    {
        var e = Engine(SystemC, Program);
        Assert.True(e.Query("rest_direct('12tail', N, Rest), N =:= 12, Rest == tail.").Success);
        Assert.True(e.Query("rest_bound('34other', N, Rest), N =:= 34, Rest == other.").Success);
        Assert.True(e.Query("rest_assigned('56more', N, Rest), N =:= 56, Rest == more.").Success);
    }

    // The address of a scalar global: what the function writes is the
    // global's value for the blocks and the queries after it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APointerToAScalarGlobal_WritesTheGlobal(bool compiled) => Each(compiled, blocks: 5, () =>
    {
        var e = Engine(SystemC, Program);
        Assert.True(e.Query("global(E), E =:= 0.").Success);
        Assert.True(e.Query("to_global(32.0).").Success);
        Assert.True(e.Query("global(E), E =:= 6.").Success);
        Assert.True(e.Query("to_global(0.25), global(E), E =:= -1.").Success);
        // Wherever the call stands in its statement.
        Assert.True(e.Query("to_global_in_sum(16.0), global(E), E =:= 5.").Success);
        Assert.True(e.Query("to_global_bound(4.0, M), M =:= 0.5, global(E), E =:= 3.").Success);
        Assert.True(e.Query("to_global_called(2.0), global(E), E =:= 2.").Success);
    });

    // A char array of the program by its address is the array: the same
    // memory as by its name.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheAddressOfACharArray_IsTheArray(bool compiled) => Each(compiled, blocks: 1, () =>
    {
        var e = Engine(SystemC, Program);
        Assert.True(e.Query("by_address(seven, N), N =:= 5.").Success);
        Assert.True(e.Query("by_address(ab, N), N =:= 2.").Success);
    });

    private static string Shape(CStmt[] stmts, params NativeVar[] vars)
    {
        var text = new System.Text.StringBuilder();
        foreach (var st in NativePointerLocals.Resolve(stmts, vars))
            text.Append(st switch
            {
                CVarDeclStmt d => $"decl {d.Var};",
                CAssignStmt { Target: CIdentExpr t } a => $"{t.Name} = {Shape(a.Value)};",
                CBindStmt b => $"{b.Var} is {Shape(b.Value)};",
                CCallStmt c => Shape(c.Call) + ";",
                _ => "?;",
            });
        return text.ToString();
    }

    private static string Shape(CExpr e) => e switch
    {
        CIdentExpr id => id.Name,
        CIntExpr n => n.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        CAddrOfExpr a => "&" + Shape(a.Operand),
        CCallExpr c => c.Name + "(" + string.Join(",", System.Linq.Enumerable.Select(c.Args, Shape)) + ")",
        CBinaryExpr b => "(" + Shape(b.Left) + b.Op + Shape(b.Right) + ")",
        _ => "?",
    };

    // What is left alone: a variable declared a reftype, whose value is a
    // cursor, a pointer given another value, a name the block does not
    // declare, and the arguments of the string intrinsics.
    [Fact]
    public void OnlyAPointerTheBlockDeclares_IsResolved()
    {
        Assert.Equal("decl w;decl pw;r = f(1,&w);",
            Shape(CParser.ParseStatements("w:int; pw:pint; pw = &w; r = 'f'(1, pw)").ToArray()));
        // A call inside a call.
        Assert.Equal("decl w;decl pw;R is f(g(&w));",
            Shape(CParser.ParseStatements("w:int; pw:pint; pw = &w; R is 'f'('g'(pw))").ToArray()));
        Assert.Equal("decl w;decl pw;r = (f(&w)+1);",
            Shape(CParser.ParseStatements("w:int; pw:pint; pw = &w; r = 'f'(pw) + 1").ToArray()));
        // A reftype the block declares: its address is its cursor too.
        Assert.Equal("decl x;decl px;px = &x;r = f(px);",
            Shape(CParser.ParseStatements("x:reftype; px:preftype; px = &x; r = 'f'(px)").ToArray()));
        // At a global: a name the block does not declare.
        Assert.Equal("decl pw;r = f(&held);",
            Shape(CParser.ParseStatements("pw:pint; pw = &held; r = 'f'(pw)").ToArray()));
        // Bound with `is`, as a Prolog variable of the clause is.
        Assert.Equal("decl w;decl Pw;r = f(&w);",
            Shape(CParser.ParseStatements("w:int; Pw:pint; Pw is &w; r = 'f'(Pw)").ToArray()));
        Assert.Equal("decl Ptr;Ptr is &held;r = f(Ptr);",
            Shape(CParser.ParseStatements("Ptr:preftype; Ptr is &held; r = 'f'(Ptr)").ToArray()));
        // A reftype through a typedef: the kind the block's analysis gave
        // the variable says so, where the type's name does not.
        var through = CParser.ParseStatements("Ptr:holder; Ptr is &held; r = 'f'(Ptr)").ToArray();
        Assert.Equal("decl Ptr;Ptr is &held;r = f(Ptr);",
            Shape(through, new NativeVar("Ptr", NativeKind.Reftype, NativeMode.Output)));
        Assert.Equal("decl Ptr;r = f(&held);",
            Shape(through, new NativeVar("Ptr", NativeKind.String, NativeMode.Output)));
        Assert.Equal("decl w;decl pw;pw = 5;r = f(pw);",
            Shape(CParser.ParseStatements("w:int; pw:pint; pw = &w; pw = 5; r = 'f'(pw)").ToArray()));
        Assert.Equal("decl w;decl pw;MakeCString(pw,10,&w);",
            Shape(CParser.ParseStatements("w:int; pw:pint; pw = &w; 'MakeCString'(pw, 10, &w)").ToArray()));
        Assert.Equal("decl w;decl pw;pw is 3;r = f(pw);",
            Shape(CParser.ParseStatements("w:int; pw:pint; pw = &w; pw is 3; r = 'f'(pw)").ToArray()));
        // A name the block does not declare is no pointer of the block.
        Assert.Equal("decl w;q = &w;r = f(q);",
            Shape(CParser.ParseStatements("w:int; q = &w; r = 'f'(q)").ToArray()));
        // A block with no pointer in it is the block as it was.
        var plain = CParser.ParseStatements("w:int; r = 'f'(&w)").ToArray();
        Assert.Same(plain, NativePointerLocals.Resolve(plain, System.Array.Empty<NativeVar>()));
    }

    // The pass descends a bounded number of calls: past it the pointer is
    // left as written.
    [Theory]
    [InlineData(20, "&w")]
    [InlineData(80, "pw")]
    public void ACallInsideCalls_IsReachedToABoundedDepth(int depth, string innermost)
    {
        CExpr call = new CIdentExpr("pw");
        for (int i = 0; i < depth; i++) call = new CCallExpr("f", new[] { call });
        var stmts = new CStmt[]
        {
            new CVarDeclStmt("w", new CType("int", 0)), new CVarDeclStmt("pw", new CType("pint", 0)),
            new CAssignStmt(new CIdentExpr("pw"), new CAddrOfExpr(new CIdentExpr("w"))),
            new CCallStmt(call),
        };
        string expected = innermost;
        for (int i = 0; i < depth; i++) expected = "f(" + expected + ")";
        Assert.Equal("decl w;decl pw;" + expected + ";", Shape(stmts));
    }

    // A library compiled for the test, when a C compiler is at hand: an int,
    // a short and a character written through three pointer locals.
    private const string CSource = @"
        #ifdef _MSC_VER
        #define EXPORT __declspec(dllexport)
        #else
        #define EXPORT __attribute__((visibility(""default"")))
        #endif
        EXPORT int w_spread(int a, int *wide, short *narrow, char *letter)
        {
            *wide = a * 300; *narrow = (short)(-a - 2); *letter = (char)('a' + a); return a + 5;
        }
        ";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALibraryCompiledForTheTest_WritesThroughEachPointer(bool compiled)
    {
        string? dll = NativeTestDll.TryBuild(CSource, "pointerlocals", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED: " + note + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        Each(compiled, blocks: 1, () =>
        {
            var e = Engine(dll, @"
                int w_spread(int a, int *wide, short *narrow, char *letter);
                :- prolog.
                spread(A, R, W, N, L) :- integer(A), { r:int; w:int; pw:pint; pw = &w; n:short; pn:pshort; pn = &n;
                    l:char; pl:pchar; pl = &l; r = 'w_spread'(A, pw, pn, pl); R is r; W is w; N is n; L is l }.
                ");
            Assert.True(e.Query("spread(4, R, W, N, L), R =:= 9, W =:= 1200, N =:= -6, L =:= 0'e.").Success);
        });
    }
}
