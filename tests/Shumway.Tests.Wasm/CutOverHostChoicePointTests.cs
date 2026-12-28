using Shumway.Builtins;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>A cut in a module passes the choice points builtins left on the
/// host's side stack, which the module cannot write: they are dropped at the
/// next sync, before a builtin pushes another one on top of them. The builtin
/// after the cut is one that finds its end on a retry that fails, which leaves
/// what is under it for the next backtrack to read.</summary>
public sealed class CutOverHostChoicePointTests
{
    private const string Corpus = """
        :- dynamic(dd/1).
        dd(1). dd(2).
        k(1). k(2). k(3).
        g1(X) :- between(1, 3, X).
        ga :- atom_concat(_, _, ab).
        gc :- clause(dd(_), true).
        boom :- throw(oops).
        kk(X) :- k(X).
        pa :- g1(X), X >= 1, !, ga.
        pc :- g1(X), X >= 1, !, gc.
        pk(Y) :- g1(X), X >= 1, !, kk(Y), Y > 1.
        px :- g1(X), X >= 1, !, boom.
        ps :- g1(X), X >= 1, !, side.
        side :- '$note_side_stack_wasm'.
        cc(G, N) :- findall(x, G, L), length(L, N).
        """;

    private static readonly string[] Goals =
    {
        "( between(1, 2, _), pa, fail ; R = none )",
        "( between(1, 2, _), pc, fail ; R = none )",
        "cc((between(1, 2, _), pa), R)",
        "cc((between(1, 2, _), pc), R)",
        "findall(X-Y, (between(1, 2, X), pk(Y)), R)",
        "findall(X, (between(1, 3, X), catch(px, _, true)), R)",
        "findall(X, (between(1, 3, X), catch(pc, _, true)), R)",
    };

    // The fault ends the query with a success, before what follows the goal: the
    // answer is read from outside, not compared by the query.
    private static string Answer(PrologEngine engine, string goal)
    {
        var answer = engine.Query(goal + ", with_output_to(atom(A), writeq(R)).");
        Assert.True(answer.Success, goal);
        return answer.Bindings["A"].ToString()!;
    }

    private static int _depth;

    static CutOverHostChoicePointTests()
    {
        StandardBuiltins.EnsureRegistered();
        BuiltinsRegistry.Register("$note_side_stack_wasm", 0, engine =>
        {
            _depth = engine.SideStackDepth;
            return true;
        });
    }

    [Fact]
    public void TheAnswersAreTheInterpreters()
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, members) = TieredEngine.Build(Corpus);
        for (int round = 0; round < 4; round++)
            foreach (string goal in Goals)
                Assert.Equal((goal, Answer(plain, goal)), (goal, Answer(tiered, goal)));
        string installed = string.Join(" ", members.Select(m => Indicator(m.Predicate.FunctorId)));
        foreach (string name in new[] { "pa/0", "pc/0", "pk/1", "px/0" })
            Assert.Contains(" " + name + " ", " " + installed + " ");
    }

    [Fact]
    public void TheBuiltinAfterTheCutFindsTheSideStackClean()
    {
        var (tiered, _) = TieredEngine.Build(Corpus);
        for (int round = 0; round < 3; round++)
        {
            _depth = -1;
            Assert.True(tiered.Query("ps.").Success);
            Assert.Equal(0, _depth);
        }
    }

    private static string Indicator(int functorId)
    {
        var (atom, arity) = Shumway.Core.FunctorTable.Lookup(functorId);
        string name = Shumway.Core.AtomTable.GetById(atom)!.Name;
        return name[(name.LastIndexOf('$') + 1)..] + "/" + arity;
    }
}
