using Shumway.Compiler.Ast;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Dynamic predicates whose clauses discriminate on more than one argument:
/// each mutation is seen by the calls that key on either argument.</summary>
public class Chunk156Tests
{
    private static AtomTerm Atom(string n) => new(n);
    private static IntTerm Int(long v) => new(v);
    private static int Fid(string n, int arity) =>
        FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, arity);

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
    public void MultiArgDynamic_AssertzSameKey_VisibleNextQuery()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic kv/2.");
        e.Query("assertz(kv(a, 1)).");
        e.Query("assertz(kv(b, 2)).");
        e.Query("kv(a, _).");
        e.Query("kv(a, _).");
        e.Query("assertz(kv(a, 9)).");
        var aSols = e.QueryAll("kv(a, X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 9 }, aSols);
        var all = e.QueryAll("kv(_, _).").Count();
        Assert.Equal(3, all);
    }

    [Fact]
    public void MultiArgDynamic_AssertzNewKey_CreatesBucketAtLevel0()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic kv/2.");
        e.Query("assertz(kv(a, 1)).");
        e.Query("assertz(kv(b, 2)).");
        e.Query("kv(a, _).");
        e.Query("kv(a, _).");
        e.Query("assertz(kv(c, 3)).");
        Assert.True(e.Query("kv(c, 3).").Success);
        Assert.True(e.Query("kv(a, 1).").Success);  // existing keys untouched
        Assert.True(e.Query("kv(b, 2).").Success);
    }

    [Fact]
    public void MultiArgDynamic_Retract_PatchesAllReachableChains()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic kv/2.");
        e.Query("assertz(kv(a, 1)).");
        e.Query("assertz(kv(b, 2)).");
        e.Query("assertz(kv(a, 9)).");
        e.Query("kv(a, _).");
        e.Query("kv(a, _).");
        e.Query("retract(kv(a, 1)).");
        Assert.True(e.Query("kv(a, 9).").Success);
        Assert.False(e.Query("kv(a, 1).").Success);
        Assert.True(e.Query("kv(b, 2).").Success);
    }

    [Fact]
    public void MultiArgDynamic_Asserta_DemotesAcrossLevels()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic kv/2.");
        e.Query("assertz(kv(a, 1)).");
        e.Query("assertz(kv(b, 2)).");
        e.Query("kv(a, _).");
        e.Query("kv(a, _).");
        e.Query("asserta(kv(c, 3)).");
        Assert.True(e.Query("kv(c, 3).").Success);
        var all = e.QueryAll("kv(X, _).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("c"), Atom("a"), Atom("b") }, all);
    }

    [Fact]
    public void MultiArgDynamic_VarArgAt0_ExtendsAllChainsAcrossLevels()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic p/2.");
        e.Query("assertz(p(a, 1)).");
        e.Query("assertz(p(b, 2)).");
        e.Query("p(a, _).");
        e.Query("p(a, _).");
        e.Query("assertz(p(_, generic)).");
        var aSols = e.QueryAll("p(a, X).").Select(s => s["X"]).ToList();
        Assert.Contains(Int(1), aSols);
        Assert.Contains(Atom("generic"), aSols);
        var bSols = e.QueryAll("p(b, X).").Select(s => s["X"]).ToList();
        Assert.Contains(Int(2), bSols);
        Assert.Contains(Atom("generic"), bSols);
    }

    [Fact]
    public void MultiArgDynamic_MixedMutations_StayConsistent()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic kv/2.");
        e.Query("assertz(kv(a, 1)).");
        e.Query("assertz(kv(b, 2)).");
        e.Query("kv(a, _).");
        e.Query("kv(a, _).");
        e.Query("assertz(kv(c, 3)).");
        e.Query("asserta(kv(a, 9)).");
        e.Query("retract(kv(b, 2)).");
        e.Query("assertz(kv(d, 4)).");
        var aSols = e.QueryAll("kv(a, X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 9, 1 }, aSols);
        Assert.False(e.Query("kv(b, _).").Success);
        Assert.True(e.Query("kv(c, 3).").Success);
        Assert.True(e.Query("kv(d, 4).").Success);
        Assert.Equal(4, e.QueryAll("kv(_, _).").Count());
    }
}
