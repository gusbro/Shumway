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

    /// <summary>The tables of a predicate whose miss is not their default: the
    /// nested switches. A table the index reaches only with its argument bound
    /// has one address for both.</summary>
    private static List<SwitchTable> NestedTables(CompiledPredicate pred)
        => pred.SwitchTables.Where(t => t.MissAddress != t.DefaultAddress).ToList();

    /// <summary>A switch inside a bucket has two fall-backs. An argument that
    /// is not bound yet runs the whole bucket. A bound one the table has no
    /// entry for can match only the clauses with a variable there: none here,
    /// so it fails.</summary>
    [Theory]
    [InlineData("v(a, f(1)).\nv(a, g(2)).\nv(a, h(3)).\nv(b, f(1)).\n")]         // a compound, by its functor
    [InlineData("v(a, x, 1).\nv(a, y, 2).\nv(a, z, 3).\nv(b, w, 9).\n")]         // an atom
    [InlineData("v(a, 1).\nv(a, 2).\nv(a, 3).\nv(b, 9).\n")]                     // an integer
    [InlineData("v([a|T], T).\nv([b|T], T).\nv([c|T], T).\n")]                    // the head of a list
    [InlineData("v([p(X)|T], X-T).\nv([q(X)|T], X-T).\nv([r(X)|T], X-T).\n")]     // its functor
    public void InsideABucket_AMissFails_AndAnUnboundArgumentRunsTheBucket(string source)
    {
        var pred = Compile(source);
        int fail = Assert.Single(AddressesOf(pred.Bytecode, Opcode.Fail));
        var nested = Assert.Single(NestedTables(pred));
        Assert.Equal(fail, nested.MissAddress);
        // The default is the chain of the bucket's three clauses.
        Assert.Equal((byte)Opcode.Try, pred.Bytecode[nested.DefaultAddress]);
        Assert.Equal(3, ChainLength(pred.Bytecode, nested.DefaultAddress));
    }

    /// <summary>With one clause of the bucket that has a variable there, a
    /// miss goes to that clause. With two, to a chain of the two.</summary>
    [Fact]
    public void InsideABucket_AMissGoesToTheVariableClauses()
    {
        var one = Compile("v(a, f(1)).\nv(a, _).\nv(a, g(2)).\nv(b, k).\n");
        var t1 = Assert.Single(NestedTables(one));
        Assert.NotEqual((byte)Opcode.Fail, one.Bytecode[t1.MissAddress]);
        Assert.NotEqual((byte)Opcode.Try, one.Bytecode[t1.MissAddress]);
        Assert.Equal(3, ChainLength(one.Bytecode, t1.DefaultAddress));

        var two = Compile("v(a, f(1)).\nv(a, _).\nv(a, g(2)).\nv(a, _).\nv(b, k).\n");
        var t2 = Assert.Single(NestedTables(two));
        Assert.Equal(2, ChainLength(two.Bytecode, t2.MissAddress));
        Assert.Equal(4, ChainLength(two.Bytecode, t2.DefaultAddress));
    }

    /// <summary>Anti-vacuity for the two above: a table of the first level has
    /// one address for both.</summary>
    [Fact]
    public void ATableOfTheFirstLevelHasOneFallBack()
    {
        var pred = Compile("t(a).\nt(b).\nt(c).\n");
        Assert.NotEmpty(pred.SwitchTables);
        Assert.Empty(NestedTables(pred));
    }

    /// <summary>The nodes of the try/retry/trust chain that starts at an address.</summary>
    private static int ChainLength(byte[] code, int at)
    {
        Assert.Equal((byte)Opcode.Try, code[at]);
        int n = 1;
        for (int pc = at + OpcodeTable.Get(code[at]).Size; ; pc += OpcodeTable.Get(code[pc]).Size)
        {
            if ((Opcode)code[pc] == Opcode.Retry) { n++; continue; }
            Assert.Equal((byte)Opcode.Trust, code[pc]);
            return n + 1;
        }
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
