#if !NETFRAMEWORK   // the sizes are the .NET runtime's
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What predicate_property/2 allocates: the answers and the cursor
/// that gives them. Neither the head's arguments nor the property are built
/// as terms.</summary>
public sealed class PredicatePropertyAllocationTests
{
    private const string Program = """
        :- dynamic(d/1).
        s(_).
        small(0) :- !.
        small(N) :- predicate_property(d(_), dynamic), M is N - 1, small(M).
        big(_, 0) :- !.
        big(L, N) :- predicate_property(s(L), static), M is N - 1, big(L, M).
        """;

    private static long Allocated(PrologEngine e, string goal)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(e.Query(goal).Success, goal);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    // The bytes 1,800 more calls allocate, each: the difference of two runs
    // takes the query's own cost out.
    private static long PerCall(Func<int, string> goal)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Program);
        for (int i = 0; i < 3; i++)
        {
            Allocated(e, goal(2000));
            Allocated(e, goal(200));
        }
        long few = Allocated(e, goal(200));
        long many = Allocated(e, goal(2000));
        return (many - few) / 1800;
    }

    // Between what a call takes, 352 bytes, and what it takes with the
    // smallest part made anew each time, an array for the property atoms: 392.
    private const long Bound = 370;

    [Fact]
    public void AQuestion_AllocatesItsAnswersOnly()
    {
        long bytes = PerCall(n => $"small({n}).");
        Assert.True(bytes <= Bound, $"{bytes} bytes per call");
    }

    [Fact]
    public void AHeadsArguments_AreNotBuilt()
    {
        long bytes = PerCall(n => $"numlist(1, 2000, L), big(L, {n}).");
        Assert.True(bytes <= Bound, $"{bytes} bytes per call");
    }
}
#endif
