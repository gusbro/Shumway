using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Before extending a dynamic chain in place, assertz validated
/// every entry's cached byte offsets against the live buffer -- the
/// last-line-of-defense staleness check, run in full on every append. So
/// growing a predicate was quadratic in its own size: 512,000 facts did not
/// finish in five minutes, and the cost was nothing but re-checking entries
/// that had already been checked.
///
/// <para>The check is now the same incremental one reclamation uses: an
/// entry's offsets cannot move while the buffer is the same array object and
/// content never shrinks on it, so a previous verdict stands and only the
/// entries added since need looking at. What the check defends is untouched
/// -- a chain describing a rebuilt buffer still fails the buffer-identity
/// test and still falls back to the store.</para></summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class AssertChainVerificationTests
{
    /// <summary>The same count for a predicate grown at the front, or at
    /// both ends by turns. An asserta puts its entry first, and the entries
    /// validated were counted from the first: it left none validated, and
    /// every asserta had the whole chain looked at again, 32 million entries
    /// for 8,000 facts. Each entry is looked at once it is there, so the
    /// count is not under one a fact either.</summary>
    [Theory]
    [InlineData("asserta(g(N))", 1)]
    [InlineData("( 0 is N mod 2 -> asserta(g(N)) ; assertz(g(N)) )", 2)]
    public void GrowingAPredicateAtTheFront_VerifiesEachEntryABoundedNumberOfTimes(string add, int first)
    {
        foreach (int n in new[] { 2_000, 8_000 })
        {
            var e = new PrologEngine { Out = new StringWriter() };
            e.ConsultString($@"
                :- dynamic(g/1).
                mk(0) :- !.
                mk(N) :- {add}, M is N - 1, mk(M).
                ");
            PrologEngine.ChainEntriesVerified = 0;
            e.ConsultString($":- mk({n}).");
            long verified = PrologEngine.ChainEntriesVerified;
            Assert.True(verified < 40L * n, $"{verified} entries verified building {n}");
            Assert.True(verified >= n - 1, $"{verified} entries verified building {n}: fewer than one a fact");
            // Anti-vacuity: they all landed, the last one added at the front first.
            Assert.Equal(n, e.QueryAll("g(_).").Count());
            Assert.Equal($"{first}", $"{e.Query("g(X).")["X"]}");
        }
    }

    private static DynChainEntry Entry(int number)
        => new(Shumway.Compiler.Ast.Clause.From(new Shumway.Compiler.Ast.CompoundTerm("g",
                new Shumway.Compiler.Ast.Term[] { new Shumway.Compiler.Ast.IntTerm(number) })),
            died: 100 * number + 14, next: 100 * number + 1, chunkAddr: 100 * number, chunkLength: 30);

    /// <summary>The validated entries are a range of the chain. An entry
    /// added in front moves it up by one, one added at the end leaves it,
    /// and what a compaction keeps of it is still a range: the kept ones
    /// before it stay before it.</summary>
    [Fact]
    public void TheValidatedRange_FollowsTheEntriesItNames()
    {
        var chain = new DynChainState();
        var entries = new List<DynChainEntry>();
        for (int i = 0; i < 10; i++)
        {
            entries.Add(Entry(i + 1));
            chain.AppendEntry(entries[i]);
        }
        chain.VerifiedProgram = new byte[1];
        chain.VerifiedFrom = 3;
        chain.VerifiedCount = 8;

        chain.AppendEntry(Entry(11));
        Assert.Equal((3, 8), (chain.VerifiedFrom, chain.VerifiedCount));
        chain.PrependEntry(Entry(12), oldHeadAddr: -1);
        Assert.Equal((4, 9), (chain.VerifiedFrom, chain.VerifiedCount));

        // Of the four before the range two go, of the five in it one goes,
        // and one after it.
        foreach (int gone in new[] { 0, 2, 5, 8 }) chain.RetireEntry(entries[gone]);
        chain.PendingBypass.Clear();
        chain.CompactEntries();
        Assert.Equal(8, chain.Entries.Count);
        Assert.Equal((2, 6), (chain.VerifiedFrom, chain.VerifiedCount));
        for (int i = chain.VerifiedFrom; i < chain.VerifiedCount; i++)
            Assert.Contains(chain.Entries[i], new[] { entries[3], entries[4], entries[6], entries[7] });

        // With nothing validated a prepend has nothing to move.
        chain.ResetVerification();
        Assert.Equal((0, 0), (chain.VerifiedFrom, chain.VerifiedCount));
        Assert.Null(chain.VerifiedProgram);
        chain.PrependEntry(Entry(13), oldHeadAddr: -1);
        Assert.Equal((0, 0), (chain.VerifiedFrom, chain.VerifiedCount));
    }

    /// <summary>Counted, not timed: building n facts verifies O(n) entries in
    /// total, not n(n-1)/2 -- which is 1,999,000 at 2,000, so the bound has
    /// two orders of magnitude of air under it. It is a multiple rather than
    /// an equality because a buffer reallocation legitimately re-verifies the
    /// whole chain once (a new array is a new identity), and how many times
    /// the buffer reallocates while growing depends on what capacity the
    /// pool hands the engine -- which varies with the tests that ran before
    /// in the same process (observed 7n to 16n on the x86 lane).</summary>
    [Fact]
    public void GrowingAPredicateVerifiesEachEntryABoundedNumberOfTimes()
    {
        foreach (int n in new[] { 2_000, 8_000 })
        {
            var e = new PrologEngine { Out = new StringWriter() };
            e.ConsultString("""
                :- dynamic(g/1).
                mk(0) :- !.
                mk(N) :- assertz(g(N)), M is N - 1, mk(M).
                """);
            PrologEngine.ChainEntriesVerified = 0;
            e.ConsultString($":- mk({n}).");
            Assert.True(PrologEngine.ChainEntriesVerified < 40L * n,
                $"{PrologEngine.ChainEntriesVerified} entries verified building {n}");
            // Anti-vacuity: they all landed, in order, and dispatch sees them.
            Assert.Equal(n, e.QueryAll("g(_).").Count());
            Assert.True(e.Query($"g({n}).").Success);
            Assert.True(e.Query("g(1).").Success);
        }
    }

    /// <summary>What the check exists for, still caught: clauses keep landing
    /// and answering across buffer growth (many reallocations at these
    /// sizes), interleaved with retracts that dirty the chain between
    /// appends.</summary>
    [Fact]
    public void GrowthAcrossReallocationsAndRetractsStaysCoherent()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString("""
            :- dynamic(h/1).
            churn(0) :- !.
            churn(N) :- assertz(h(N)),
                        ( 0 is N mod 3 -> retract(h(N)) ; true ),
                        M is N - 1, churn(M).
            """);
        e.ConsultString(":- churn(3000).");
        var left = e.QueryAll("h(N).")
            .Select(s => ((Shumway.Compiler.Ast.IntTerm)s["N"]!).Value).ToList();
        Assert.Equal(3000 - 1000, left.Count);
        Assert.True(left.SequenceEqual(left.OrderByDescending(x => x)),
            "clause order broke under growth churn");
        Assert.False(e.Query("h(3).").Success);
        Assert.True(e.Query("h(2).").Success);
    }
}
