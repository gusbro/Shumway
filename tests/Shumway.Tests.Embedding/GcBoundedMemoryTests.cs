using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// Bounded memory on long deterministic runs — the two retention root causes
/// the heap-gc-stack-roots arc found and fixed:
///
/// <list type="bullet">
/// <item>Dead choice points under LCO-reused frames: a clause selected via
///   try_me_else whose cut discards the CP left its slots below the frame
///   forever (~15 stack slots per iteration on a lazy DCG). Deallocate now
///   reclaims down to max(E-chain top, B-chain top).</item>
/// <item>Orphaned attr-trail-log records: a cut's trail compaction dropped
///   young AttrModify entries but left their side-log records, and the GC
///   rooted every record's Home/OldValue — a lazy phrase_from_file retained
///   its entire consumed input (one orphan per chunk). Dropped entries now
///   dead-mark their records.</item>
/// </list>
/// </summary>
public class GcBoundedMemoryTests : IDisposable
{
    private readonly string _tmp;

    public GcBoundedMemoryTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(),
            "shumway_gcbound_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { }
    }

    [Fact]
    public void DeterministicLcoLoop_KeepsTheControlStackFlat()
    {
        // count/1's clauses need a try/trust chain (0 vs var first args do not
        // discriminate for a var call pattern... they do for ints — force the
        // undiscriminated shape with a var head arg + guard), so every
        // iteration pushes a CP that the cut discards. 50k iterations must
        // not grow the stack by 50k dead CPs.
        var e = new PrologEngine();
        e.ConsultString(
            "dummy(_).\n"
            + "cnt(N, _) :- N =< 0, !.\n"
            + "cnt(N, Max) :- dummy(N), N1 is N - 1, cnt(N1, Max).\n"
            + "probe(T) :- '$stack_top'(T).\n");
        Assert.True(e.Query(
            "cnt(50000, m), probe(T), T < 2000.").Success);
    }

    [Fact]
    public void LazyPhraseFromFile_DoesNotRetainConsumedInput()
    {
        // ~240KB of newline-separated junk; the parse consumes it through
        // phrase_from_file's freeze-chunked lazy list. Retaining the consumed
        // input would keep ~80k+ cells live (240K chars, packed 3/cell);
        // bounded behaviour leaves only the tail machinery.
        string data = Path.Combine(_tmp, "data.txt").Replace('\\', '/');
        var line = new string('x', 59) + "\n";
        File.WriteAllText(data, string.Concat(Enumerable.Repeat(line, 4000)));

        var e = new PrologEngine();
        e.ConsultString(
            "lines(N0, N) --> line, !, { N1 is N0 + 1 }, lines(N1, N).\n"
            + "lines(N, N) --> [].\n"
            + "line --> ['\\n'], !.\n"
            + "line --> [_], line.\n");
        Assert.True(e.Query(
            $"phrase_from_file(lines(0, N), '{data}'), N =:= 4000, "
            + "'$heap_live'(Live, _, _), Live < 20000.").Success);
    }

    // Asked while the parse runs: what the input holds after it is not what it
    // holds during it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LazyPhraseFromFile_ReleasesTheInputWhileItParses(bool tier1)
    {
        string data = Path.Combine(_tmp, "during.txt").Replace('\\', '/');
        var line = new string('x', 59) + "\n";
        File.WriteAllText(data, string.Concat(Enumerable.Repeat(line, 4000)));

        var e = new PrologEngine();
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(
            "lines(N0, N) --> line, !, { N1 is N0 + 1, probe(N1) }, lines(N1, N).\n"
            + "lines(N, N) --> [].\n"
            + "line --> ['\\n'], !.\n"
            + "line --> [_], line.\n"
            + "probe(N) :- ( N =:= 3500 -> '$heap_live'(Live, _, _), nb_setval(during, Live) ; true ).\n");
        Assert.True(e.Query(
            $"phrase_from_file(lines(0, N), '{data}'), N =:= 4000, "
            + "nb_getval(during, Live), Live < 20000.").Success);
    }

    // A clause with a frame whose last goal is a variable gives the frame back
    // before the goal runs, whatever the goal is called through.
    [Theory]
    [InlineData(true, "G = down(M), call(G)")]
    [InlineData(false, "G = down(M), call(G)")]
    [InlineData(true, "G = down, call(G, M)")]
    [InlineData(false, "G = down, call(G, M)")]
    [InlineData(true, "G = (true, down(M)), call(G)")]
    [InlineData(false, "G = (true, down(M)), call(G)")]
    [InlineData(true, "G = user:down(M), call(G)")]
    [InlineData(true, "( M > -1 -> true ; dummy(M) ), G = down(M), call(G)")]
    [InlineData(false, "( M > -1 -> true ; dummy(M) ), G = down(M), call(G)")]
    public void ALastGoalHeldInAVariable_RunsInConstantStack(bool tier1, string last)
    {
        var e = new PrologEngine();
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(
            "dummy(_).\n"
            + "down(0) :- !, '$stack_top'(T), nb_setval(deepest, T).\n"
            + $"down(N) :- M is N - 1, dummy(M), {last}.\n");
        for (int i = 0; i < 3; i++)
            Assert.True(e.Query("down(50000), nb_getval(deepest, T), T < 2000.").Success, last);
    }

    // The goal's choice points and the clause's own keep the frame they need.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALastGoalHeldInAVariable_KeepsWhatBacktrackingNeeds(bool tier1)
    {
        var e = new PrologEngine();
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(
            "one(1). one(2).\n"
            + "two(X, Y) :- one(X), one(_), G = one(Y), call(G).\n"
            + "bi(X, Y) :- one(X), one(_), G = append(Y, _, [a]), call(G).\n"
            + "after(L) :- findall(X-Y, two(X, Y), L).\n");
        for (int i = 0; i < 3; i++)
            Assert.True(e.Query(
                "after(L), L == [1-1, 1-2, 1-1, 1-2, 2-1, 2-2, 2-1, 2-2], "
                + "findall(X-Y, bi(X, Y), M), length(M, 8), nth1(2, M, 1-[a]).").Success);
    }

    [Fact]
    public void CutCompaction_DoesNotOrphanAttrLogRecords()
    {
        // The direct shape of root cause 2: attribute mutations inside a
        // once/1 (its commit compacts the trail) must not leave GC-rooted
        // log records behind. 300 rounds of freeze + bind inside once, then
        // the frozen goals' terms must be collectable.
        var e = new PrologEngine();
        e.Query("use_module(library(coroutining)).");
        e.ConsultString(
            "big(_).\n"
            + "round(0) :- !.\n"
            + "round(N) :- once(( freeze(V, big(V)), V = [N|_] )), "
            + "N1 is N - 1, round(N1).\n");
        Assert.True(e.Query(
            "round(300), '$heap_live'(Live, _, _), Live < 5000.").Success);
    }
}
