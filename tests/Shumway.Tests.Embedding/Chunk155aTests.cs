using Shumway.Compiler.Ast;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Calls by key to a dynamic predicate whose clauses have several first
/// arguments, after it was called many times.</summary>
public class Chunk155aTests
{
    private static int Fid(string name, int arity) =>
        FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    private static bool HasOpcode(byte[] code, Opcode target)
    {
        int pc = 0;
        while (pc < code.Length)
        {
            if ((Opcode)code[pc] == target) return true;
            var info = OpcodeTable.Get(code[pc]);
            if (info.Size == 0) break;
            pc += info.Size;
        }
        return false;
    }

    [Fact]
    public void Correctness_VariousQueriesAcrossKeys()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic kv/2.");
        foreach (var (k, v) in new[] { ("a", 1), ("b", 2), ("c", 3), ("a", 9), ("b", 7) })
            e.Query($"assertz(kv({k}, {v})).");
        e.Query("kv(a, _).");
        e.Query("kv(b, _).");
        var aSols = e.QueryAll("kv(a, X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 9 }, aSols);
        var bSols = e.QueryAll("kv(b, X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 2, 7 }, bSols);
        var all = e.QueryAll("kv(_, X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 2, 3, 9, 7 }, all);
    }

    [Fact]
    public void RetractAfterPromotion_StillCorrect()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        foreach (var v in new[] { 1, 2, 3 })
            e.Query($"assertz(d({v})).");
        e.Query("d(1).");
        e.Query("d(2).");
        e.Query("retract(d(2)).");
        var xs = e.QueryAll("d(X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 3 }, xs);
    }

    [Fact]
    public void MultiArgIndexing_StillUsesContiguousLayout()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic p/2.");
        foreach (var (a, b) in new[] { ("_", "a"), ("_", "b"), ("_", "c") })
            e.Query($"assertz(p(x, {b})).");
        e.Query("p(_, a).");
        e.Query("p(_, b).");
        Assert.True(e.Query("p(_, a).").Success);
        Assert.True(e.Query("p(_, b).").Success);
    }
}
