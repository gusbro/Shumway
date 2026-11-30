using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Compiler.Wam;

/// <summary>ADR-007, amendment: where an index sends a call whose key the
/// predicate has no clause for. Only the clauses with a variable at that
/// argument can match such a call. With none, the call goes to a <c>fail</c>
/// and tries no clause.
///
/// <para>Pinned on the bytecode because nothing else shows it: the call fails
/// either way, after trying every clause or none.</para></summary>
public class IndexMissTests
{
    private static CompiledPredicate Compile(string source)
        => new PredicateCompiler().Compile(new ClauseReader(source).ReadAll().ToList());

    /// <summary>The addresses of every instruction with this opcode.</summary>
    private static List<int> AddressesOf(byte[] code, Opcode target)
    {
        var found = new List<int>();
        for (int pc = 0; pc < code.Length;)
        {
            if ((Opcode)code[pc] == target) found.Add(pc);
            int size = (Opcode)code[pc] == Opcode.Meta ? 6 : OpcodeTable.Get(code[pc]).Size;
            if (size <= 0) break;
            pc += size;
        }
        return found;
    }

    private static int Operand(byte[] code, int at) => BytecodeIO.ReadInt32(code, at);

    [Fact]
    public void WithNoVariableClause_AMissGoesToFail()
    {
        var pred = Compile("t(a).\nt(b).\nt(c).\n");
        int fail = Assert.Single(AddressesOf(pred.Bytecode, Opcode.Fail));
        int term = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnTerm));
        // A list and a compound: no clause has one.
        Assert.Equal(fail, Operand(pred.Bytecode, term + 9));
        Assert.Equal(fail, Operand(pred.Bytecode, term + 13));
        // An atom the table does not have.
        int atoms = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnAtom));
        Assert.Equal(fail, pred.SwitchTables[Operand(pred.Bytecode, atoms + 1)].DefaultAddress);
        // An unbound argument still runs every clause.
        Assert.Equal((byte)Opcode.Try, pred.Bytecode[Operand(pred.Bytecode, term + 1)]);
    }

    [Fact]
    public void AnAtomMissedGoesThroughTheIntegersToFail()
    {
        var pred = Compile("k(a).\nk(1).\nk(b).\nk(2).\n");
        int fail = Assert.Single(AddressesOf(pred.Bytecode, Opcode.Fail));
        int atoms = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnAtom));
        int ints = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnInteger));
        // The constant is looked up as an atom, then as an integer.
        Assert.Equal(ints, pred.SwitchTables[Operand(pred.Bytecode, atoms + 1)].DefaultAddress);
        Assert.Equal(fail, pred.SwitchTables[Operand(pred.Bytecode, ints + 1)].DefaultAddress);
    }

    /// <summary>Anti-vacuity: a clause with a variable there matches any key,
    /// so a miss goes to it and the predicate has no <c>fail</c>.</summary>
    [Theory]
    [InlineData("u(a).\nu(b).\nu(_).\n")]
    [InlineData("u(a).\nu(_).\nu(b).\nu(_).\n")]
    public void WithAVariableClause_AMissGoesToIt(string source)
    {
        var pred = Compile(source);
        Assert.Empty(AddressesOf(pred.Bytecode, Opcode.Fail));
        int term = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnTerm));
        int atoms = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnAtom));
        // An atom it has no clause for, a list, a compound: each goes to
        // the variable clauses, a chain of them or the only one.
        foreach (int miss in new[]
                 {
                     pred.SwitchTables[Operand(pred.Bytecode, atoms + 1)].DefaultAddress,
                     Operand(pred.Bytecode, term + 9), Operand(pred.Bytecode, term + 13),
                 })
            Assert.NotEqual((byte)Opcode.Fail, pred.Bytecode[miss]);
    }

    [Fact]
    public void WithTwoIndexedArguments_EachMissGoesToFail()
    {
        var pred = Compile("w(a, 1).\nw(b, 2).\nw(c, 3).\n");
        int fail = Assert.Single(AddressesOf(pred.Bytecode, Opcode.Fail));
        int first = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnTerm));
        int second = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnArg));
        // The first argument unbound: the second is looked up.
        Assert.Equal(second, Operand(pred.Bytecode, first + 1));
        Assert.Equal(fail, Operand(pred.Bytecode, first + 9));
        Assert.Equal(fail, Operand(pred.Bytecode, first + 13));
        // The second argument: a list, a compound, an integer it has no clause for.
        Assert.Equal(fail, Operand(pred.Bytecode, second + 13));
        Assert.Equal(fail, Operand(pred.Bytecode, second + 17));
        int ints = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnIntegerArg));
        Assert.Equal(fail, pred.SwitchTables[Operand(pred.Bytecode, ints + 5)].DefaultAddress);
    }

    /// <summary>The first argument has a variable clause and the second has
    /// none: a miss on the first goes on to look the second up, and a miss on
    /// the second fails.</summary>
    [Fact]
    public void AMissFailsOnlyAtTheArgumentWithNoVariableClause()
    {
        var pred = Compile("m(a, 1).\nm(_, 2).\nm(b, 3).\n");
        int fail = Assert.Single(AddressesOf(pred.Bytecode, Opcode.Fail));
        int first = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnTerm));
        int second = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnArg));
        // A list can match the variable clause alone, and goes to it.
        Assert.NotEqual(fail, Operand(pred.Bytecode, first + 9));
        Assert.Equal(second, Operand(pred.Bytecode, first + 13));
        int atoms = Assert.Single(AddressesOf(pred.Bytecode, Opcode.SwitchOnAtom));
        Assert.Equal(second, pred.SwitchTables[Operand(pred.Bytecode, atoms + 1)].DefaultAddress);
        Assert.Equal(fail, Operand(pred.Bytecode, second + 13));
        Assert.Equal(fail, Operand(pred.Bytecode, second + 17));
    }

    /// <summary>The <c>fail</c> sits with the index, before the first clause:
    /// the last clause still runs to the end of the predicate.</summary>
    [Fact]
    public void TheFailIsLaidOutBeforeTheClauses()
    {
        var pred = Compile("t(a).\nt(b).\nt(c).\n");
        int fail = Assert.Single(AddressesOf(pred.Bytecode, Opcode.Fail));
        int firstClause = AddressesOf(pred.Bytecode, Opcode.Try)
            .Min(at => Operand(pred.Bytecode, at + 1));
        Assert.True(fail < firstClause, $"fail at {fail}, first clause at {firstClause}");
    }
}
