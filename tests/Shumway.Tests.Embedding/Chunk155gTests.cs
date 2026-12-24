using Shumway.Compiler.Ast;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Dynamic predicates whose clauses discriminate on more than one argument,
/// through assertz, asserta and retract.</summary>
public class Chunk155gTests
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
    public void MultiArgDynamic_AssertzCorrect_InPlace()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic shape/2.");
        e.Query("assertz(shape(circle, area)).");
        e.Query("assertz(shape(square, area)).");
        e.Query("shape(circle, area).");
        e.Query("shape(circle, area).");
        e.Query("assertz(shape(circle, perimeter)).");
        e.Query("assertz(shape(triangle, area)).");
        Assert.Equal(2, e.QueryAll("shape(circle, _).").Count());
        Assert.Single(e.QueryAll("shape(square, _)."));
        Assert.Single(e.QueryAll("shape(triangle, _)."));
        Assert.True(e.Query("shape(circle, perimeter).").Success);
        Assert.True(e.Query("shape(triangle, area).").Success);
        Assert.Equal(4, e.QueryAll("shape(_, _).").Count());
    }

    [Fact]
    public void MultiArgDynamic_RetractCorrect_InPlace()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic shape/2.");
        foreach (var v in new[] {
            "(circle, area)", "(square, area)", "(circle, perimeter)", "(triangle, area)"
        })
            e.Query($"assertz(shape{v}).");
        e.Query("shape(circle, area).");
        e.Query("shape(circle, area).");
        e.Query("retract(shape(square, area)).");
        e.Query("retract(shape(triangle, area)).");
        Assert.False(e.Query("shape(square, _).").Success);
        Assert.False(e.Query("shape(triangle, _).").Success);
        Assert.True(e.Query("shape(circle, area).").Success);
        Assert.True(e.Query("shape(circle, perimeter).").Success);
        Assert.Equal(2, e.QueryAll("shape(_, _).").Count());
    }

    [Fact]
    public void MultiArgDynamic_AssertaCorrect_InPlace()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic p/2.");
        e.Query("assertz(p(a, 1)).");
        e.Query("assertz(p(b, 2)).");
        e.Query("p(a, _).");
        e.Query("p(a, _).");
        e.Query("asserta(p(c, 3)).");
        var xs = e.QueryAll("p(X, _).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("c"), Atom("a"), Atom("b") }, xs);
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
        Assert.Equal(new long[] { 9, 1 }, aSols);   // asserta(a,9) then original (a,1)
        Assert.False(e.Query("kv(b, _).").Success);  // retracted
        Assert.True(e.Query("kv(c, 3).").Success);
        Assert.True(e.Query("kv(d, 4).").Success);
        var all = e.QueryAll("kv(_, _).").Count();
        Assert.Equal(4, all);
    }
}
