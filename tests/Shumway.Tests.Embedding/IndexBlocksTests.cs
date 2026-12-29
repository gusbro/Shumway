using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-007, amendment: a predicate of many keys with many clauses
/// that have a variable among them is indexed in blocks. The solutions are
/// those of the clauses, in their order, for a key, for a value no clause has
/// and for an argument not bound. The size is pinned on the bytecode
/// (<c>Shumway.Tests.Compiler.Wam.IndexBlocksTests</c>).</summary>
public class IndexBlocksTests
{
    private const int Rows = 1200;

    // What the discriminating argument of a row is: a key of each kind, some
    // of them repeated, a float and a string (which no table has), a variable.
    private static string Value(int row) => (row % 12) switch
    {
        0 or 3 or 6 or 9 => "_",
        1 or 2 => $"k{row}",
        4 => $"{row}",
        5 => $"f{row}(z)",
        7 => $"k{row % 60}",
        8 => "[z]",
        10 => row % 24 == 10 ? "2.5" : "\"text\"",
        _ => $"g({row})",
    };

    // Keys of one kind: what a switch inside a bucket takes.
    private static string Atom(int row) => row % 3 == 0 ? "_" : $"k{row % 900}";

    private static string Program()
    {
        var text = new StringBuilder(":- public first/2, second/3, inside/3, path/2, single/2, once_of/2, both/3.\n");
        void All(Func<int, string> clause) { for (int i = 0; i < Rows; i++) text.AppendLine(clause(i)); }
        All(i => $"first({Value(i)}, {i}).");
        All(i => $"second(r{i}, {Value(i)}, {i}).");
        All(i => $"inside({(i < 1000 ? "same" : "last")}, {Atom(i)}, {i}).");
        All(i => $"path([tok({Atom(i)}, x)|_], {i}).");
        All(i => $"single({Value(i)}, X) :- X = {i}.");
        All(i => $"both({Value(i)}, {Value(i + 5)}, {i}).");
        text.AppendLine("once_of(V, I) :- first(V, I), I > 700, !.");
        return text.ToString();
    }

    private static bool Matches(string row, string call)
        => row == "_" || call == "_" || row == call;

    private static readonly string[] Calls =
    {
        "k1", "k2", "k7", "k55", "k1198", "4", "1192", "f5(z)", "f1193(z)", "[z]", "2.5", "\"text\"", "g(11)", "g(1199)",
        // No clause has these: the clauses with a variable.
        "nokey", "-3", "f5(y)", "f5", "[y]", "[]", "2.6", "g(12)", "100000000000000000000000", "k1(z)", "\"tex\"",
        "_",
    };

    public enum Mode { Tier0, Bundle, Tier1, Tier1StripWam }

    public static TheoryData<Mode> Modes => new() { Mode.Tier0, Mode.Bundle, Mode.Tier1, Mode.Tier1StripWam };

    private static PrologEngine Engine(Mode mode)
    {
        var e = new PrologEngine();
        if (mode == Mode.Tier0)
        {
            e.IlPromotion.Threshold = 0;
            e.ConsultString(Program());
            return e;
        }
        if (mode == Mode.Bundle) e.IlPromotion.Threshold = 0;
        e.LoadBundle(BundleReader.FromBytes(BundleWriter.ToBytes(
            new Bundle(new[] { new BundleEntry("indexblocks", Program()) }),
            includeCompiledBytecode: mode != Mode.Tier1StripWam,
            includeCompiledIl: mode != Mode.Bundle,
            stripWam: mode == Mode.Tier1StripWam)));
        return e;
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TheSolutionsAreTheClausesInOrder(Mode mode)
    {
        var e = Engine(mode);
        void Check(string goal, Func<int, bool> matches)
        {
            var ids = new List<int>();
            for (int i = 0; i < Rows; i++) if (matches(i)) ids.Add(i);
            string query = $"findall(I, {goal}, L), L == [{string.Join(",", ids)}].";
            Assert.True(e.Query(query).Success, goal);
        }
        foreach (string call in Calls)
        {
            Check($"first({call}, I)", i => Matches(Value(i), call));
            Check($"second(_, {call}, I)", i => Matches(Value(i), call));
            Check($"second(r17, {call}, I)", i => i == 17 && Matches(Value(i), call));
            Check($"inside(same, {call}, I)", i => i < 1000 && Matches(Atom(i), call));
            Check($"inside(last, {call}, I)", i => i >= 1000 && Matches(Atom(i), call));
            Check($"inside(_, {call}, I)", i => Matches(Atom(i), call));
            Check($"path([tok({call}, _)], I)", i => Matches(Atom(i), call));
            Check($"single({call}, I)", i => Matches(Value(i), call));
            Check($"both({call}, k12, I)", i => Matches(Value(i), call) && Matches(Value(i + 5), "k12"));
            Check($"both({call}, nokey, I)", i => Matches(Value(i), call) && Matches(Value(i + 5), "nokey"));
            Check($"both(nokey, {call}, I)", i => Matches(Value(i), "nokey") && Matches(Value(i + 5), call));
            Check($"both(_, {call}, I)", i => Matches(Value(i + 5), call));
            Check($"once_of({call}, I)", i => i == FirstPast(700, call));
        }
        Check("path(_, I)", _ => true);
        Check("path([tok(_, y)], I)", _ => false);
        Check("path([_|_], I)", _ => true);
        Check("inside(other, k1, I)", _ => false);
    }

    private static int FirstPast(int row, string call)
    {
        do row++; while (row < Rows && !Matches(Value(row), call));
        return row;
    }

    /// <summary>An attributed variable is not bound: every clause runs, and
    /// what the head binds wakes its goal.</summary>
    [Fact]
    public void AnAttributedVariableRunsEveryClause()
    {
        var e = Engine(Mode.Tier0);
        Assert.True(e.Query("use_module(library(coroutining)).").Success);
        Assert.True(e.Query("findall(I, (dif(V, k1), first(V, I), nonvar(V)), L), "
            + "\\+ memberchk(1, L), memberchk(2, L), length(L, 799).").Success);
        Assert.True(e.Query("findall(I, (dif(V, k1), inside(same, V, I), nonvar(V)), L), "
            + "\\+ memberchk(1, L), memberchk(2, L), length(L, 664).").Success);
    }

    [Fact]
    public void ACallWithOneClauseLeavesNoChoicePoint()
        => Assert.True(Engine(Mode.Tier0).Query(
            "call_cleanup(second(r17, _, I), Done = true), Done == true, I == 17.").Success);
}
