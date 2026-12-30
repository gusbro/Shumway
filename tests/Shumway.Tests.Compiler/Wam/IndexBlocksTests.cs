using System.Text;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Compiler.Wam;

/// <summary>ADR-007, amendment: the size of an index is that of the clauses,
/// also when clauses with a variable stand among many keys. The answers are in
/// <c>Shumway.Tests.Embedding.IndexBlocksTests</c>.</summary>
public class IndexBlocksTests
{
    private static CompiledPredicate Compile(int rows, Func<int, string> row)
    {
        var text = new StringBuilder();
        for (int i = 0; i < rows; i++) text.AppendLine(row(i));
        return new PredicateCompiler().Compile(new ClauseReader(text.ToString()).ReadAll().ToList());
    }

    public static TheoryData<string> Tables => new()
    {
        "second", "first", "every", "nested", "path", "single", "kinds",
    };

    private static string Row(string table, int i)
    {
        string half = i % 2 == 0 ? "_" : $"k{i}", few = i % 20 == 0 ? "_" : $"k{i}";
        return table switch
        {
            "second" => $"p(r{i}, {half}, {i}).",
            "first" => $"p({few}, x, {i}).",
            "every" => $"p({few}, {(i % 20 == 7 ? "_" : $"m{i}")}, {(i % 20 == 3 ? "_" : $"n{i}")}).",
            "nested" => $"p(same, {half}, {i}).",
            "path" => $"p([t({half})|_], {i}).",
            "single" => $"p({half}).",
            _ => $"p({(i % 4) switch { 0 => "_", 1 => $"k{i}", 2 => $"{i}", _ => $"f{i}(x)" }}, {i}).",
        };
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void TheIndexGrowsWithTheClauses(string table)
    {
        int small = Compile(2000, i => Row(table, i)).Bytecode.Length;
        int large = Compile(8000, i => Row(table, i)).Bytecode.Length;
        Assert.True(large < 5 * small, $"{table}: {small:N0} for 2,000 clauses, {large:N0} for 8,000");
        Assert.True(large < 8000 * 600, $"{table}: {large:N0} for 8,000");
    }

    /// <summary>A predicate the budget is enough for keeps one chain per key:
    /// one choice point for a call, and code the compiled tiers take.</summary>
    [Fact]
    public void ASmallIndexHasNoBlocks()
    {
        var pred = Compile(200, i => Row("second", i));
        byte[] code = pred.Bytecode;
        var switches = 0;
        for (int pc = 0; pc < code.Length;)
        {
            if ((Opcode)code[pc] is Opcode.SwitchOnTerm or Opcode.SwitchOnArg) switches++;
            pc += (Opcode)code[pc] == Opcode.Meta ? 6 : OpcodeTable.Get(code[pc]).Size;
        }
        Assert.Equal(3, switches);
    }
}
