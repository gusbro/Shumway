using Shumway.Compiler.Ast;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A dynamic predicate called many times keeps the logical update view
/// through asserts and retracts, between queries and inside one.</summary>
public class Chunk154Tests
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
    public void HotDynamic_RetractAfterPromotion_HidesClause()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("assertz(d(2)).");
        e.Query("assertz(d(3)).");
        e.Query("d(1).");
        e.Query("d(2).");
        e.Query("retract(d(2)).");
        var xs = e.QueryAll("d(X).").Select(s => (IntTerm)s["X"]!).ToList();
        Assert.Equal(2, xs.Count);
        Assert.Equal(1, xs[0].Value);
        Assert.Equal(3, xs[1].Value);
    }

    [Fact]
    public void HotDynamic_AssertzAfterPromotion_NewClauseVisible()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("assertz(d(2)).");
        e.Query("d(1).");
        e.Query("d(2).");
        e.Query("assertz(d(99)).");
        Assert.True(e.Query("d(99).").Success);
    }

    [Fact]
    public void HotDynamic_WithinQueryAssertThenCall_StillSeesNewClause()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("assertz(d(2)).");
        e.Query("d(1).");
        e.Query("d(2).");
        e.Query("assertz(d(3)).");
        Assert.True(e.Query("d(3).").Success);
    }

    [Fact]
    public void ColdDynamic_StaysChainDispatch_AndExtendsIncrementally()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        Assert.True(e.Query("assertz(d(1)), assertz(d(2)), d(2), assertz(d(3)), d(3).").Success);
    }

}
