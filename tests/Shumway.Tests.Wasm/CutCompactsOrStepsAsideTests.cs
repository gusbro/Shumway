using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Wasm;

/// <summary>A cut owes the trails a compaction, and the module pays what it
/// can.
///
/// <para>The interpreter's Cut lowers B and then compacts, dropping trail
/// entries the cut has made unreachable. The module does the same walk in
/// place. What it cannot do is write the managed state a dropped entry
/// sometimes owes -- an orphaned attribute record cleared, a dead record
/// dropped from the store, a catch frame's snapshot clipped -- so a first
/// pass decides whether any of that is coming and the walk only runs when
/// the answer is no.</para>
///
/// <para>This file holds the clp(FD) end of it, where the entries are real
/// domain narrowings rather than a synthetic attribute. <see
/// cref="CutCompactsInPlaceTests"/> holds the halves in isolation.</para>
///
/// <para>Why the guard existed at all, which is worth keeping: before the
/// module weighed anything, an AttrModify entry the interpreter drops
/// survived, sat below a later choice point, and was unwound at the end of
/// the goal -- putting twenty-five cells back to ATTVAR and leaving six
/// attributed variables in an answer that should have had none. On
/// send+more that was the difference between not finishing in 180 seconds
/// and 868 ms.</para></summary>
public sealed class CutCompactsOrStepsAsideTests(ITestOutputHelper o, CutCompactsEngines shared)
    : IClassFixture<CutCompactsEngines>
{
    /// <summary>Every reason the cut's compaction declines: no image, a
    /// dropped attribute entry, a dropped binding whose record must go, a
    /// snapshot to clip, an index past the image.</summary>
    private static readonly int[] DeclineGuards = [28, 30, 31, 32, 33];

    internal const string Corpus = """
        :- use_module(library(clpfd)).
        % Narrowing a domain writes an AttrModify entry; the cut then has
        % something on the extra trail to weigh.
        narrow(X) :- X #< 5, !.
        trailed(R) :- X in 1..9, narrow(X), ( X #= 3 -> R = yes ; R = no ).
        % Nothing trailed since the barrier, so the cut has nothing to owe
        % and must NOT decline: the anti-vacuity half, without which a guard
        % that fired on every cut would pass the test above.
        plain(R) :- p(R).
        p(R) :- q(R), !.
        q(yes).
        """;

    /// <summary>A narrowing's entries are dropped by the cut, which orphans
    /// a record and kills another, and the module does the whole walk
    /// anyway: both of those are writes it parks for the host rather than
    /// hands the walk back for.
    ///
    /// <para>Pinned from both sides, because "no declines" alone would pass
    /// for a goal that never cut at all: the interpreter running the same
    /// goal does walk, and the tier leaves the host nothing to walk.</para>
    /// </summary>
    [DiagFact]
    [Trait("Category", "Slow")]
    [Trait("Area", "wasm")]
    public void ACutWhoseDropsOweAWriteCompactsAnyway()
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        Shumway.Core.Diagnostics.CompactCensus.Reset();
        Assert.True(plain.Query("trailed(R), R == yes.").Success);
        long onTier0 = Shumway.Core.Diagnostics.CompactCensus.Walks;
        o.WriteLine($"interpreter walks={onTier0}");
        Assert.True(onTier0 > 0, "the goal never cut with anything trailed");

        var (tiered, _) = TieredEngine.Build(Corpus);
        Assert.True(tiered.Query("trailed(R), R == yes.").Success);
        Shumway.Core.Diagnostics.CompactCensus.Reset();
        Assert.True(tiered.Query("trailed(R), R == yes.").Success);
        o.WriteLine($"tier: host walks={Shumway.Core.Diagnostics.CompactCensus.Walks}"
            + $" declines={DeclineTotal()}");
        Assert.Equal(0L, DeclineTotal());
    }

    private static long DeclineTotal()
    {
        long n = 0;
        foreach (int g in DeclineGuards) n += WasmTierDelegate.DiagMetaGuardHist[g];
        return n;
    }

    [DiagFact]
    public void ACutWithNothingTrailedDoesNotDeclineEither()
    {
        Assert.Equal(0L, DeclinesOf("plain(R), R == yes."));
    }

    /// <summary>The answer itself, against the interpreter's. A compaction
    /// that drops an entry it should have kept shows up here and nowhere
    /// else: the goal still succeeds, with the wrong residue.</summary>
    [Theory]
    [InlineData("trailed(R), R == yes.")]
    [InlineData("plain(R), R == yes.")]
    // The narrowing really happened and really stuck: 3 is still in
    // the domain, 7 is not.
    [InlineData("X in 1..9, narrow(X), X #= 3.")]
    [InlineData(@"X in 1..9, narrow(X), \+ X #= 7.")]
    public void TheTierAnswersWhatTheInterpreterAnswers(string goal)
    {
        Assert.True(shared.Plain.Value.Query(goal).Success,
            "the interpreter's own answer moved");
        Assert.True(shared.Tier.Value.Query(goal).Success, $"the tier disagrees on {goal}");
    }

    private long DeclinesOf(string goal)
    {
        var (tiered, _) = TieredEngine.Build(Corpus);
        Assert.True(tiered.Query(goal).Success);
        WasmTierDelegate.ResetDiag();
        Assert.True(tiered.Query(goal).Success, "the answer moved");
        long total = 0;
        foreach (int g in DeclineGuards)
        {
            long h = WasmTierDelegate.DiagMetaGuardHist[g];
            if (h > 0) o.WriteLine($"{goal} -> guard {g} = {h}");
            total += h;
        }
        o.WriteLine($"{goal} -> declines={total}");
        return total;
    }
}

/// <summary>The corpus on Tier-0 and on the tier, built once for the class:
/// loading clpfd into both, and compiling what the goals reach, is what a
/// case of the answers cost. Safe to share because those cases only ask.
/// The census cases keep engines of their own: they count what one goal
/// does.</summary>
public sealed class CutCompactsEngines
{
    internal Lazy<PrologEngine> Plain { get; } = new(() =>
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(CutCompactsOrStepsAsideTests.Corpus);
        return plain;
    });

    internal Lazy<PrologEngine> Tier { get; } = new(() =>
        TieredEngine.Build(CutCompactsOrStepsAsideTests.Corpus).Engine);
}
