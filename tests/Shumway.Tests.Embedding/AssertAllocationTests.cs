#if !NETFRAMEWORK   // the sizes are the .NET runtime's
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What asserting a fact allocates: the clause the store keeps, its
/// code, and what the chain and the buffer record of it. The scratch of the
/// compile is the engine's, used again for the next clause.</summary>
public sealed class AssertAllocationTests
{
    private const string Program = """
        :- dynamic(small/2). :- dynamic(row/5). :- dynamic(big/1).
        big(N) :- numlist(1, N, L), assertz(big(L)).
        small(0) :- !.
        small(N) :- assertz(small(N, a)), M is N - 1, small(M).
        row(0) :- !.
        row(N) :- assertz(row(N, foo(bar, N), [a-1, b-2, c-3], lines(N, N), 'some/file/name')),
                  M is N - 1, row(M).
        clear :- retractall(small(_, _)), retractall(row(_, _, _, _, _)).
        """;

    private static long Allocated(PrologEngine e, string goal)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(e.Query(goal).Success, goal);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    // The bytes 1,800 more asserts allocate, each: the difference of two runs
    // takes the query's own cost out.
    private static long PerAssert(string fill)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Program);
        // The engine's own areas reach their size first.
        for (int i = 0; i < 3; i++)
        {
            Allocated(e, $"{fill}(2000), clear.");
            Allocated(e, $"{fill}(200), clear.");
        }
        long few = Allocated(e, $"{fill}(200).");
        Assert.True(e.Query("clear.").Success);
        long many = Allocated(e, $"{fill}(2000).");
        return (many - few) / 1800;
    }

    // The bounds sit between what a fact takes with the scratch kept (1,378
    // and 3,436 bytes) and with any part of it made anew at each assert: the
    // set of the other activations' tables (1,554 and 3,611), the chunk's
    // emitter (1,530 and 3,803), the compile's collections (2,002 and 5,427).
    [Theory]
    [InlineData("small", 1_450)]
    [InlineData("row", 3_520)]
    public void AssertingAFact_AllocatesNoScratchOfItsOwn(string fill, int bound)
    {
        long each = PerAssert(fill);
        Assert.True(each < bound, $"asserting a fact of {fill} allocated {each} bytes, bound {bound}");
    }

    private static double Seconds(PrologEngine e, string goal)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(e.Query(goal).Success, goal);
        return watch.Elapsed.TotalSeconds;
    }

    // What the compile keeps for the next fact is emptied at no cost that
    // grows with the largest fact it has seen: a set or a dictionary kept
    // that way is cleared at the cost of its capacity, at every compile.
    [Fact]
    public void AfterAVeryLargeFact_AFactCompilesAsFastAsBefore()
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Program);
        for (int i = 0; i < 3; i++) Seconds(e, "row(2000), clear.");
        double before = System.Math.Min(Seconds(e, "row(4000), clear."), Seconds(e, "row(4000), clear."));
        Assert.True(e.Query("big(300000).").Success);
        double after = System.Math.Min(Seconds(e, "row(4000), clear."), Seconds(e, "row(4000), clear."));
        Assert.True(after < before * 4 + 0.05,
            $"4,000 facts took {before * 1000:F0} ms, and {after * 1000:F0} ms after a fact of 300,000 elements");
    }
}
#endif
