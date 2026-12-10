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

    // The holes as one sorted list, the first that fits found by reading
    // them all: what the blocks must answer as.
    private sealed class Reference
    {
        public readonly System.Collections.Generic.List<(int Addr, int Length)> Holes = new();

        public void Free(int addr, int length)
        {
            int i = 0;
            while (i < Holes.Count && Holes[i].Addr < addr) i++;
            int end = addr + length;
            if (i < Holes.Count && Holes[i].Addr == end) { end += Holes[i].Length; Holes.RemoveAt(i); }
            if (i > 0 && Holes[i - 1].Addr + Holes[i - 1].Length == addr) { addr = Holes[i - 1].Addr; Holes.RemoveAt(--i); }
            Holes.Insert(i, (addr, end - addr));
        }

        public int Take(int needed)
        {
            for (int i = 0; i < Holes.Count; i++)
            {
                var (addr, length) = Holes[i];
                if (length < needed) continue;
                if (length > needed) Holes[i] = (addr + needed, length - needed);
                else Holes.RemoveAt(i);
                return addr;
            }
            return -1;
        }
    }

    // Thousands of frees and requests, so that blocks split, empty and join:
    // the same holes and the same answers as the sorted list, at every step.
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(2026)]
    public void Many_frees_and_requests_agree_with_one_sorted_list(int seed)
    {
        var random = new System.Random(seed);
        var list = new FreeCodeList();
        var reference = new Reference();
        // The buffer as ranges in use, each freed once.
        var used = new System.Collections.Generic.List<(int Addr, int Length)>();
        int top = 0;
        for (int i = 0; i < 4000; i++) { int length = 8 + random.Next(40); used.Add((top, length)); top += length; }
        for (int step = 0; step < 20000; step++)
        {
            bool free = used.Count > 0 && (random.Next(100) < 55 || list.Count == 0);
            if (free)
            {
                int k = random.Next(used.Count);
                var (addr, length) = used[k];
                used[k] = used[^1];
                used.RemoveAt(used.Count - 1);
                list.Free(addr, length);
                reference.Free(addr, length);
            }
            else
            {
                int needed = 4 + random.Next(60);
                int at = list.Take(needed);
                Assert.Equal(reference.Take(needed), at);
                if (at >= 0) used.Add((at, needed));
            }
            if (step % 97 == 0 || step > 19900)
            {
                Assert.Equal(reference.Holes, Holes(list));
                Assert.Equal(reference.Holes.Count, list.Count);
                Assert.Equal(reference.Holes.Sum(h => (long)h.Length), list.FreeBytes);
                Assert.Equal(reference.Holes.Any(h => h.Length >= 48), list.HasHole(48));
            }
        }
        Assert.True(list.Count > 2 * FreeCodeList.BlockSize, $"{list.Count} holes: the test never filled a block");
    }

    // Ten thousand holes too short for the request and one that fits, last:
    // the request reads the blocks' longest, not the ten thousand.
    [Fact]
    public void A_request_does_not_read_the_holes_too_short_for_it()
    {
        var list = new FreeCodeList();
        for (int i = 0; i < 10_000; i++) list.Free(i * 16, 8);
        list.Free(1_000_000, 64);

        long before = list.Looked;
        Assert.Equal(1_000_000, list.Take(32));
        long looked = list.Looked - before;

        Assert.True(looked <= 10_000 / (FreeCodeList.BlockSize / 2) + FreeCodeList.BlockSize + 2,
            $"the request looked at {looked} blocks and holes for 10,001 holes");
        Assert.True(looked > 2, "the request looked at nothing");
    }

    // Holes taken one by one from all over leave a few in each block. The
    // blocks join then, or a request reads a block for every hole left.
    [Fact]
    public void Blocks_left_nearly_empty_join()
    {
        var list = new FreeCodeList();
        // One hole in 32 is too short for the requests and stays.
        const int holes = 6400, kept = holes / 32;
        for (int i = 0; i < holes; i++) list.Free(i * 32, i % 32 == 0 ? 4 : 8);
        for (int i = 0; i < holes - kept; i++) Assert.True(list.Take(8) >= 0);
        Assert.Equal(kept, list.Count);

        long before = list.Looked;
        Assert.Equal(-1, list.Take(100));
        long looked = list.Looked - before;

        Assert.True(looked <= kept / (FreeCodeList.BlockSize / 4) + 2,
            $"the request looked at {looked} blocks for {kept} holes");
        Assert.True(looked >= 1, "the request looked at nothing");
    }
}
