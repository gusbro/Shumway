using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-022: the text a block reads from a string variable. A block
/// is code compiled under arity_compat, where <c>[]</c> is an atom like any
/// other, so a block gets its two characters, in each of the three ways a
/// block runs.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class ArityNativeTextInputTests
{
    private static class Interop
    {
        public static int text_len(string s) => s.Length;
    }

    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- public rt/2, len/2.
        :- c.
        char nbuf[64];
        int text_len(char*);
        :- prolog.
        rt(S, R) :- nonvar(S), { 'MakeCString'(nbuf, 64, &S); 'MakePrologString'(nbuf, &R) }.
        len(S, N) :- nonvar(S), { N is 'text_len'(S) }.
        ";

    [Theory]
    [InlineData("delegate")]
    [InlineData("il")]
    [InlineData("interpreter")]
    public void TheEmptyList_IsItsTwoCharacters(string way)
    {
        int compiled = NativeBlockCompiler.CompiledCount;
        int inlined = Shumway.Compiler.Il.NativeBlockInliner.InlinedCount;
        NativeBlockCompiler.ForceInterpreter = way == "interpreter";
        try
        {
            var e = new PrologEngine();
            e.UseNativeInterop(typeof(Interop));
            e.IlPromotion.Threshold = way == "il" ? 1 : 0;
            e.IlPromotion.BackgroundCompilation = false;
            e.ConsultString(Program);
            // Several times over: with a threshold of 1 the first calls put
            // the blocks into their predicates' IL.
            for (int i = 0; i < 4; i++)
                foreach (string goal in new[]
                {
                    @"rt([], R), R == '[]', atom_length(R, 2).",
                    @"rt('[]', R), R == '[]'.",
                    @"len([], 2), len('[]', 2).",
                    @"rt(abc, R), R == abc, len(abc, 3).",
                })
                    Assert.True(e.Query(goal).Success, goal);
        }
        finally { NativeBlockCompiler.ForceInterpreter = false; }
        if (way == "delegate") Assert.True(NativeBlockCompiler.CompiledCount > compiled, "no block compiled");
        if (way == "il")
            Assert.True(Shumway.Compiler.Il.NativeBlockInliner.InlinedCount > inlined, "no block inlined");
    }
}
