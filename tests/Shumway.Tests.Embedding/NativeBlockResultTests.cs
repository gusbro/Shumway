using System.Collections.Generic;
using System.Linq;
using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Compiler.NativeC;
using Shumway.Compiler.Parsing;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-022, amendment of 2026-12-07: <c>'APC$SUCCFAIL'(E)</c> in a
/// native block fails the block there when E is zero: the statements after it
/// do not run, and nothing later in the block takes the failure back. Any
/// other value goes on. The three ways a block runs agree: the interpreter of
/// blocks, the delegate a block compiles to, and the block inlined in its
/// predicate's IL.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class NativeBlockResultTests
{
    private static class Interop
    {
        public static int Noted;
        public static int positive_r(int x) => x > 0 ? 1 : 0;
        public static int note_r(int x) { Noted++; return 2 * x; }
    }

    private const string Decls = "int positive_r(int);\nint note_r(int);\n";

    // check/1 fails for what is not positive; after/2 has a call past the
    // statement; first/1 has a second one that would let the block through.
    private const string Check =
        "check(X) :- integer(X), { Bool : int; Bool is 'positive_r'(X); 'APC$SUCCFAIL'(Bool) }.\n";
    private const string After =
        "after(X, Y) :- integer(X), { Bool : int; Bool is 'positive_r'(X); 'APC$SUCCFAIL'(Bool); "
        + "r : int; r = 'note_r'(X); Y is r }.\n";
    private const string First =
        "first(X) :- integer(X), { Bool : int; Bool is 'positive_r'(X); 'APC$SUCCFAIL'(Bool); 'APC$SUCCFAIL'(1) }.\n";

    private static void Agree(PrologEngine e, string prefix = "")
    {
        Assert.True(e.Query($"{prefix}check(5).").Success);
        Assert.False(e.Query($"{prefix}check(0).").Success);

        Assert.True(e.Query($"{prefix}after(5, Y), Y =:= 10.").Success);
        int noted = Interop.Noted;
        Assert.False(e.Query($"{prefix}after(0, _).").Success);
        Assert.Equal(noted, Interop.Noted);   // the call after it did not run

        Assert.True(e.Query($"{prefix}first(5).").Success);
        Assert.False(e.Query($"{prefix}first(0).").Success);
    }

    [Fact]
    public void TheDelegateABlockCompilesTo()
    {
        int compiled = NativeBlockCompiler.CompiledCount;
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        e.IlPromotion.Threshold = 0;   // the predicates stay on the interpreter
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n:- c.\n" + Decls + ":- prolog.\n"
            + Check + After + First);
        Agree(e);
        // Compiled, or the delegate was never what ran.
        Assert.True(NativeBlockCompiler.CompiledCount >= compiled + 3,
            $"{NativeBlockCompiler.CompiledCount - compiled} blocks compiled of 3");
    }

    [Fact]
    public void TheBlockInlinedInItsPredicatesIl()
    {
        int inlined = Shumway.Compiler.Il.NativeBlockInliner.InlinedCount;
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        e.IlPromotion.Threshold = 1;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n"
            + ":- public check/1, after/2, first/1.\n:- c.\n" + Decls + ":- prolog.\n"
            + Check + After + First);
        for (int i = 0; i < 4; i++) Agree(e);
        Assert.True(Shumway.Compiler.Il.NativeBlockInliner.InlinedCount >= inlined + 3,
            $"{Shumway.Compiler.Il.NativeBlockInliner.InlinedCount - inlined} blocks inlined of 3");
    }

    // The interpreter of blocks, built directly as NativeBlockRunnerTests does.
    [Fact]
    public void TheInterpreterOfBlocks()
    {
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        Register(Check, "check");
        Register(After, "after");
        Register(First, "first");
        Assert.True(e.Query("integer(5), nbres_check(5).").Success);
        Assert.False(e.Query("nbres_check(0).").Success);
        Assert.True(e.Query("nbres_after(5, Y), Y =:= 10.").Success);
        int noted = Interop.Noted;
        Assert.False(e.Query("nbres_after(0, _).").Success);
        Assert.Equal(noted, Interop.Noted);
        Assert.True(e.Query("nbres_first(5).").Success);
        Assert.False(e.Query("nbres_first(0).").Success);
    }

    private static void Register(string clause, string name)
    {
        var rule = new ClauseReader(new Shumway.Compiler.Lexer.Lexer(clause),
                OperatorTable.Default(), new PrologFlags { ArityCompat = true })
            .ReadAll().First(c => c.Kind is ClauseKind.Rule);
        var goal = Find(rule.Term, "$native_goal", 1).First();
        var stmts = CParser.ParseStatements(((StringTerm)goal.Args[0]).Content);
        var info = NativeInference.Analyze(rule.Term, stmts, CParser.ParseDeclarations(Decls));
        Assert.Empty(info.Diagnostics);
        BuiltinsRegistry.Register("nbres_" + name, info.PrologVars.Count,
            NativeBlockRunner.Build(info.PrologVars, stmts));
    }

    private static IEnumerable<CompoundTerm> Find(Term t, string f, int a)
    {
        if (t is not CompoundTerm c) yield break;
        if (c.Functor == f && c.Args.Length == a) yield return c;
        foreach (var x in c.Args)
            foreach (var m in Find(x, f, a)) yield return m;
    }

    // Nothing else in the clause says what X is: the statement does.
    [Fact]
    public void ItsArgument_IsAnInteger()
    {
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n" + "flag(X) :- { 'APC$SUCCFAIL'(X) }.\n");
        Assert.True(e.Query("flag(1).").Success);
        Assert.False(e.Query("flag(0).").Success);
    }

    [Fact]
    public void AProgramCalledSo_IsNotAskedOfTheInteropClass()
    {
        // The interop class has no method of that name: consulting would refuse the block.
        var e = new PrologEngine();
        e.UseNativeInterop(typeof(Interop));
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n" + "always :- { 'APC$SUCCFAIL'(1) }.\n"
            + "never :- { 'APC$SUCCFAIL'(0) }.\n");
        Assert.True(e.Query("always.").Success);
        Assert.False(e.Query("never.").Success);
    }
}
