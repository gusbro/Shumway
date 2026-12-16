using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>After a retract two questions walk the stack. Whether the code of
/// the clauses taken out can be freed reads every word of every activation's
/// control stack; whether they can be unlinked from the predicate walks every
/// choice point. Asked every few retracts, under a recursion that retracts
/// once per level, each is quadratic in the depth. Each now waits for a
/// number of retracts in proportion to what it walked the last time.</summary>
public sealed class RetractUnderADeepStackTests
{
    private const string Program = @"
        :- dynamic(pend/2).
        da(0) :- !.
        da(N) :- M is N - 1, assertz(pend(N, x)), da(M), retract(pend(N, _)).
        dk(0) :- !.
        dk(N) :- M is N - 1, assertz(pend(N, x)), ( dk(M) ; true ), retract(pend(N, _)).
        ";

    private static PrologEngine Engine()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString(Program);
        return e;
    }

    /// <summary>Counted, not timed: four times the depth reads about four
    /// times the words, where every few retracts reading the whole stack
    /// read sixteen.</summary>
    [Fact]
    public void FreeingRetractedCodeReadsTheStackInProportionToTheDepth()
    {
        long Words(int n)
        {
            var e = Engine();
            long words = e.ReleasePassWords, entries = e.ReleasePassEntries;
            Assert.True(e.Query($"da({n}).").Success);
            // Anti-vacuity: the passes ran and freed code, and every clause went.
            Assert.True(e.ReleasePassEntries - entries > n / 2, $"passes looked at {e.ReleasePassEntries - entries}");
            Assert.False(e.Query("pend(_, _).").Success);
            return e.ReleasePassWords - words;
        }

        long small = Words(2_000), large = Words(8_000);
        Assert.True(small > 0);
        Assert.True(large < small * 6, $"{small} words at 2,000 deep, {large} at 8,000");
    }

    /// <summary>The same for the choice points: each level leaves one, so
    /// every attempt to unlink walks them all.</summary>
    [Fact]
    public void UnlinkingRetractedClausesWalksTheChoicePointsInProportionToTheDepth()
    {
        long Walked(int n)
        {
            var e = Engine();
            long walked = e.ReclaimChoicePointsWalked, reclaims = e.ChainReclaims;
            Assert.True(e.Query($"dk({n}).").Success);
            // Anti-vacuity: the chain really was unlinked, many times.
            Assert.True(e.ChainReclaims - reclaims > 10, $"only {e.ChainReclaims - reclaims} sweeps");
            Assert.False(e.Query("pend(_, _).").Success);
            return e.ReclaimChoicePointsWalked - walked;
        }

        long small = Walked(2_000), large = Walked(8_000);
        Assert.True(small > 0);
        Assert.True(large < small * 6, $"{small} choice points at 2,000 deep, {large} at 8,000");
    }
}
