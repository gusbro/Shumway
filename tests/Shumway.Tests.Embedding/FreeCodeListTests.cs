using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

// The holes of a code buffer: a freed range merges with its neighbours, and a
// request takes the first hole that fits.
public sealed class FreeCodeListTests
{
    private static (int Addr, int Length)[] Holes(FreeCodeList list) => list.ToArray();

    [Fact]
    public void A_freed_range_merges_with_the_holes_on_both_sides()
    {
        var list = new FreeCodeList();
        list.Free(100, 10);
        list.Free(120, 10);
        Assert.Equal(2, list.Count);

        list.Free(110, 10);

        Assert.Equal(new[] { (100, 30) }, Holes(list));
        Assert.Equal(30, list.FreeBytes);
    }

    [Fact]
    public void Holes_stay_in_address_order_and_apart_when_they_do_not_touch()
    {
        var list = new FreeCodeList();
        list.Free(300, 10);
        list.Free(100, 10);
        list.Free(111, 10);

        Assert.Equal(new[] { (100, 10), (111, 10), (300, 10) }, Holes(list));
    }

    [Fact]
    public void A_request_takes_the_first_hole_that_fits()
    {
        var list = new FreeCodeList();
        list.Free(0, 10);
        list.Free(100, 50);
        list.Free(200, 20);

        Assert.Equal(100, list.Take(15));

        Assert.Equal(new[] { (0, 10), (115, 35), (200, 20) }, Holes(list));
        Assert.Equal(65, list.FreeBytes);
    }

    [Fact]
    public void A_hole_taken_whole_leaves_the_list()
    {
        var list = new FreeCodeList();
        list.Free(100, 8);
        list.Free(200, 8);

        Assert.Equal(100, list.Take(8));
        Assert.Equal(200, list.Take(8));
        Assert.Equal(0, list.Count);
        Assert.Equal(0, list.FreeBytes);
    }

    [Fact]
    public void No_hole_big_enough_gives_minus_one_and_changes_nothing()
    {
        var list = new FreeCodeList();
        for (int i = 0; i < 1000; i++) list.Free(i * 10, 5);

        Assert.False(list.HasHole(6));
        Assert.Equal(-1, list.Take(6));
        Assert.Equal(1000, list.Count);
        Assert.True(list.HasHole(5));
        Assert.Equal(0, list.Take(5));
    }

    [Fact]
    public void A_request_that_failed_succeeds_once_a_big_enough_hole_is_freed()
    {
        var list = new FreeCodeList();
        list.Free(0, 4);
        Assert.Equal(-1, list.Take(8));

        list.Free(100, 8);
        Assert.Equal(100, list.Take(8));

        // A merge makes the longer hole.
        list.Free(200, 4);
        list.Free(204, 4);
        Assert.Equal(200, list.Take(8));
    }

    [Fact]
    public void A_hole_cut_by_a_request_merges_again_when_the_bytes_come_back()
    {
        var list = new FreeCodeList();
        list.Free(0, 40);
        int at = list.Take(16);
        Assert.Equal(0, at);
        Assert.Equal(new[] { (16, 24) }, Holes(list));

        list.Free(at, 16);

        Assert.Equal(new[] { (0, 40) }, Holes(list));
    }

    [Fact]
    public void An_empty_range_is_not_a_hole()
    {
        var list = new FreeCodeList();
        list.Free(10, 0);

        Assert.Equal(0, list.Count);
        Assert.Equal(-1, list.Take(1));
    }
}
