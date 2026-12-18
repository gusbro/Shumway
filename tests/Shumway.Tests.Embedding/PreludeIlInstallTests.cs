using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Every predicate of the baked prelude installs its code at once
/// (<see cref="IlPromotionStore.PromoteOffers"/>). Exclusive: the install hands
/// each predicate to the compile workers in turn, and beside the parallel
/// lanes' compiles it can run past the per-test hang limit.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class PreludeIlInstallTests
{
    [Fact]
    [Trait("Category", "Slow")]
    [Trait("Area", "il")]
    [Trait("Area", "bundle")]
    public void EveryBakedPredicateInstalls()
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1;
        Assert.True(e.IlPromotion.HasOffers);
        e.IlPromotion.PromoteOffers();
        Assert.False(e.IlPromotion.HasOffers);
        Assert.True(e.IlPromotion.IsPromoted(FunctorTable.Intern(AtomTable.Intern("member").Id, 2)));
    }

    // ADR-011, clause selection amendment: the calls of each predicate are
    // linked to its code where it is installed, with no walk of the program
    // at the next setup.
    [Fact]
    public void CodeInstalledAtOnce_IsLinkedWithNoWalkAfter()
    {
        var e = new PrologEngine();
        e.IlPromotion.BackgroundCompilation = false;
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        long walks = e.CallSiteWalks;
        int compiled = e.CompiledCodeSlots().Count;
        e.IlPromotion.PromoteOffers();
        Assert.True(e.CompiledCodeSlots().Count > compiled, "no offer was installed: the test would show nothing");
        CallSiteRecord.SameAsAWalk(e, walks, CallSiteRecord.Whatever);
    }
}
