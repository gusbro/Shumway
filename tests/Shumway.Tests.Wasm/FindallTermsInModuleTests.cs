using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-054: a findall/3 whose solutions are terms with no variable
/// is collected inside the module that runs it. A solution is laid in the
/// cells beside the ring of parked entries and the list is copied from
/// there, so the host opens no buffer for the call. Every answer here is the
/// one Tier-0 gives.</summary>
public sealed class FindallTermsInModuleTests
{
    private const string Corpus = """
        from(I, N, I) :- I =< N.
        from(I, N, X) :- I < N, I1 is I + 1, from(I1, N, X).
        nest(0, z) :- !.
        nest(I, s(T)) :- I1 is I - 1, nest(I1, T).
        pick(I, T) :- M is I mod 4, pick(M, I, T).
        pick(0, I, I).
        pick(1, _, atom).
        pick(2, I, f(I, [I])).
        pick(3, I, X) :- X is I * 0.25.
        pairs(N, L) :- findall(I-J, (from(1, N, I), J is I * 2), L).
        deep(N, L) :- findall(T, (from(1, N, I), nest(I, T)), L).
        lists(N, L) :- findall([I, a, [I, b]], from(1, N, I), L).
        floats(N, L) :- findall(X, (from(1, N, I), X is I * 0.5), L).
        inside(N, L) :- findall(p(I, q(X)), (from(1, N, I), X is I * 0.5), L).
        mixed(N, L) :- findall(T, (from(1, N, I), pick(I, T)), L).
        nested(N, L) :- findall(K-Ms, (from(1, N, K), findall(m(K, J), from(1, K, J), Ms)), L).
        shared(N, L) :- findall(g(T, T), (from(1, N, I), T = h(I, [I])), L).
        none(N, L) :- findall(k(I), (from(1, N, I), I > N), L).
        loose(N, L) :- findall(f(I, _), from(1, N, I), L).
        bound(N, L) :- findall(f(I, V), (from(1, N, I), V = v(I)), L).
        given(N, V, L) :- findall(V-I, from(1, N, I), L).
        wide(N, L) :- findall(T, (from(1, N, I), row(I, T)), L).
        row(I, T) :- T = r(I, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20]).
        cyclic(L) :- findall(T, (T = c(T)), L0), L0 = [c(X)], L = X.
        size([], 0).
        size([_|T], N) :- size(T, M), N is M + 1.
        many(L) :- findall(N, (from(1, 60, _), inside(30, L0), size(L0, N)), L).
        run(N) :- from(1, N, _), inside(3, L), size(L, 3), fail.
        run(_).
        hogs(0, []) :- !.
        hogs(N, [L|Ls]) :- wide(30, L), N1 is N - 1, hogs(N1, Ls).
        total([], 0).
        total([L|Ls], S) :- size(L, A), total(Ls, B), S is A + B.
        """;

    private static (PrologEngine Plain, PrologEngine Tiered) Both()
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, _) = TieredEngine.Build(Corpus);
        return (plain, tiered);
    }

    // The goal's list on both engines, the same; and how many solution
    // buffers the host opened for the tier's run of it, once it is warm.
    private static long Opened(PrologEngine plain, PrologEngine tiered, string goal)
    {
        string expected = plain.Query(goal).Bindings["L"].ToString()!;
        for (int i = 0; i < 2; i++)
            Assert.Equal(expected, tiered.Query(goal).Bindings["L"].ToString());
        long before = Activation.SolutionBuffersPushed;
        Assert.Equal(expected, tiered.Query(goal).Bindings["L"].ToString());
        return Activation.SolutionBuffersPushed - before;
    }

    [Theory]
    [InlineData("pairs(40, L).")]
    [InlineData("deep(12, L).")]
    [InlineData("lists(30, L).")]
    [InlineData("floats(40, L).")]
    [InlineData("inside(40, L).")]
    [InlineData("mixed(40, L).")]
    [InlineData("shared(20, L).")]
    [InlineData("bound(30, L).")]
    [InlineData("none(10, L).")]
    [InlineData("V = k(a, [b]), given(10, V, L).")]
    public void SolutionsThatAreTerms_AreCollectedInsideTheModule(string goal)
    {
        var (plain, tiered) = Both();
        Assert.Equal(0, Opened(plain, tiered, goal));
    }

    // A call inside another's goal: its terms come after the outer call's
    // and leave with it, and the outer call's entries keep naming theirs.
    [Fact]
    public void ACallInsideAnother_KeepsItsTermsApart()
    {
        var (plain, tiered) = Both();
        Assert.Equal(0, Opened(plain, tiered, "nested(9, L)."));
    }

    // A solution with a variable, a string or an integer past a cell is
    // the host's: the answers are still the ones Tier-0 gives. The last two
    // come in an argument, so nothing but the solution leaves the module.
    [Theory]
    [InlineData("loose(10, L).")]
    [InlineData(@"V = ""abc"", given(10, V, L).")]
    [InlineData("V = 1208925819614629174706176, given(10, V, L).")]
    public void ASolutionTheModuleDoesNotLay_IsTheHosts(string goal)
    {
        var (plain, tiered) = Both();
        Assert.True(Opened(plain, tiered, goal) > 0, "the host opened no buffer");
    }

    // More terms than the cells beside the ring hold: the host takes what
    // was laid and the call goes on, with every solution in its place.
    [Fact]
    public void MoreTermsThanTheCellsHold_GoOnThroughTheHost()
    {
        var (plain, tiered) = Both();
        Assert.True(Opened(plain, tiered, "wide(120, L).") > 0, "the host opened no buffer");
        // And a call after it starts from empty cells again.
        Assert.Equal(0, Opened(plain, tiered, "pairs(40, L)."));
    }

    // A long run of calls with no exit between them, each undone by the
    // failure that drives the loop: every call gives back all the cells its
    // terms took, so the cells never fill.
    [Fact]
    public void ALongRunOfCalls_LeavesNoCellBehind()
    {
        var (_, tiered) = Both();
        for (int i = 0; i < 2; i++) Assert.True(tiered.Query("run(10).").Success);
        long before = Activation.SolutionBuffersPushed;
        Assert.True(tiered.Query("run(3000).").Success);
        Assert.Equal(0, Activation.SolutionBuffersPushed - before);
    }

    // A call whose list and terms have no room on the heap is the host's,
    // which grows it; the calls with room are still the module's.
    [Fact]
    public void ACallWithNoRoomForItsTerms_IsTheHosts()
    {
        var (plain, tiered) = Both();
        const string goal = "hogs(400, Ls), total(Ls, S), S =:= 12000.";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        Assert.True(tiered.Query("hogs(50, Ls), total(Ls, S), S =:= 1500.").Success, "the tier");
        long before = Activation.SolutionBuffersPushed;
        Assert.True(tiered.Query(goal).Success, "the tier");
        long opened = Activation.SolutionBuffersPushed - before;
        Assert.True(opened is > 0 and < 200, $"the host opened {opened} buffers, of 400 calls");
    }

    // A term with a cycle never ends: it runs out of cells and is the host's.
    [Fact]
    public void ACyclicSolution_IsTheHosts()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("cyclic(L), L = c(_).").Success);
    }

    // The terms of many calls in a row: each call gives its cells back.
    [Fact]
    public void ManyCallsInARow_EachStartFromTheCellsTheLastGaveBack()
    {
        var (plain, tiered) = Both();
        Assert.Equal(0, Opened(plain, tiered, "many(L)."));
    }
}
