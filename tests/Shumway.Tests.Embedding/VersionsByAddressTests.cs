using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The versions of the predicates in a buffer are kept by ascending
/// address, so that the version holding an address is found by bisection.
/// New code mostly lands after the code there is; code laid in a hole takes
/// its place among the others, and a version a load replaces leaves.</summary>
public sealed class VersionsByAddressTests
{
    private static LinkedVersion At(int start, int end)
        => new(start, end, System.Array.Empty<int>(), null, null, 0, 0, null, null!, null);

    [Fact]
    public void CodeLaidInAHole_IsFoundAtItsAddress()
    {
        var table = new DynChainTable();
        var first = At(100, 150);
        var last = At(400, 480);
        var inAHole = At(200, 260);
        table.AddByStart(first);
        table.AddByStart(last);
        table.AddByStart(inAHole);

        var sorted = table.VersionsByStart!;
        Assert.Same(first, DynChainTable.Holding(sorted, 100));
        Assert.Same(first, DynChainTable.Holding(sorted, 149));
        Assert.Same(inAHole, DynChainTable.Holding(sorted, 200));
        Assert.Same(inAHole, DynChainTable.Holding(sorted, 259));
        Assert.Same(last, DynChainTable.Holding(sorted, 479));
        Assert.Null(DynChainTable.Holding(sorted, 99));
        Assert.Null(DynChainTable.Holding(sorted, 150));
        Assert.Null(DynChainTable.Holding(sorted, 300));
        Assert.Null(DynChainTable.Holding(sorted, 480));
    }

    [Fact]
    public void AReplacedVersion_Leaves_AndItsBytesCanHoldAnother()
    {
        var table = new DynChainTable();
        var first = At(100, 150);
        var replaced = At(200, 260);
        var last = At(400, 480);
        table.AddByStart(first);
        table.AddByStart(replaced);
        table.AddByStart(last);

        table.RemoveByStart(replaced);
        var sorted = table.VersionsByStart!;
        Assert.Null(DynChainTable.Holding(sorted, 230));
        Assert.Equal(2, sorted.Count);

        // Other code takes the bytes: a shorter predicate, and one after it.
        var recycled = At(200, 220);
        var next = At(220, 260);
        table.AddByStart(recycled);
        table.AddByStart(next);
        Assert.Same(recycled, DynChainTable.Holding(sorted, 210));
        Assert.Same(next, DynChainTable.Holding(sorted, 230));
        Assert.Same(first, DynChainTable.Holding(sorted, 120));
        Assert.Same(last, DynChainTable.Holding(sorted, 400));

        // Another version at an address an entry had is not that entry.
        table.RemoveByStart(At(400, 480));
        Assert.Same(last, DynChainTable.Holding(sorted, 400));
    }
}
