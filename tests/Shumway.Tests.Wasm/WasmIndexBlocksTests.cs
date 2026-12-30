using System.Text;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-007, amendment: an index in blocks, a chain whose entries are
/// switches. The answers are the clauses with the key and those with a
/// variable, in their order, whatever tier runs them.</summary>
public sealed class WasmIndexBlocksTests
{
    private const int Rows = 700;

    private static string Key(int row) => row % 3 == 0 ? "_" : row % 7 == 1 ? $"{row}" : $"k{row % 600}";
    private static string Atom(int row) => row % 3 == 0 ? "_" : $"k{row % 600}";

    [Fact]
    public void TheSolutionsAreTheClausesInOrder()
    {
        var text = new StringBuilder(":- public first/2.\n:- public inside/3.\n");
        for (int i = 0; i < Rows; i++) text.AppendLine($"first({Key(i)}, {i}).");
        for (int i = 0; i < Rows; i++) text.AppendLine($"inside(same, {Atom(i)}, {i}).");
        var (e, members) = TieredEngine.Build(text.ToString());
        foreach (string call in new[] { "k2", "k20", "k599", "k5", "22", "nokey", "-1", "f(x)", "[a]", "_" })
        {
            Check(e, $"first({call}, I)", i => Key(i) == "_" || call == "_" || Key(i) == call);
            Check(e, $"inside(same, {call}, I)", i => Atom(i) == "_" || call == "_" || Atom(i) == call);
        }
        // Anti-vacuity: the module has both.
        foreach (string name in new[] { "first", "inside" })
            Assert.Contains(members, m => AtomTable.GetById(FunctorTable.Lookup(m.Predicate.FunctorId).AtomId)!.Name == name);
    }

    private static void Check(PrologEngine e, string goal, Func<int, bool> matches)
    {
        var ids = new List<int>();
        for (int i = 0; i < Rows; i++) if (matches(i)) ids.Add(i);
        // Twice: the first call is what brings the module.
        for (int round = 0; round < 2; round++)
            Assert.True(e.Query($"findall(I, {goal}, L), L == [{string.Join(",", ids)}].").Success, goal);
    }
}
