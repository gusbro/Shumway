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
    public void EveryBakedPredicateInstalls()
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1;
        Assert.True(e.IlPromotion.HasOffers);
        e.IlPromotion.PromoteOffers();
        Assert.False(e.IlPromotion.HasOffers);
        Assert.True(e.IlPromotion.IsPromoted(FunctorTable.Intern(AtomTable.Intern("member").Id, 2)));
    }
}
