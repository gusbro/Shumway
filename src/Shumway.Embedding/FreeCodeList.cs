using System.Collections;

namespace Shumway.Embedding;

/// <summary>The holes of a code buffer, ascending by address. A freed range
/// merges with the holes next to it, so the bytes of versions dropped together
/// make one hole a whole link fits. A request takes the first hole that fits,
/// cut to size.
///
/// <para>The holes are kept in blocks, each with the length of its longest
/// hole. Under assert/retract churn most holes are too small for most
/// requests, cut down by the requests before: a request reads the blocks'
/// longest and enters only one that can serve it, not every hole in front of
/// the one it takes.</para></summary>
internal sealed class FreeCodeList : IEnumerable<(int Addr, int Length)>
{
    /// <summary>The holes a block holds before it splits in two.</summary>
    internal const int BlockSize = 64;

    private sealed class Block
    {
        public readonly int[] Addr = new int[BlockSize];
        public readonly int[] Length = new int[BlockSize];
        public int Count;
        // Exact, not a bound: a request enters the block on it.
        public int Longest;

        public void FindLongest()
        {
            int longest = 0;
            for (int i = 0; i < Count; i++)
                if (Length[i] > longest) longest = Length[i];
            Longest = longest;
        }
    }

    private readonly List<Block> _blocks = new();

    /// <summary>How many holes there are.</summary>
    public int Count { get; private set; }

    /// <summary>The bytes in all the holes.</summary>
    public long FreeBytes { get; private set; }

    /// <summary>Blocks and holes the requests looked at. For tests.</summary>
    internal long Looked;

    /// <summary>Whether a hole of at least <paramref name="bytes"/> exists.</summary>
    public bool HasHole(int bytes)
    {
        foreach (var block in _blocks)
            if (block.Longest >= bytes) return true;
        return false;
    }

    /// <summary>Makes [<paramref name="addr"/>, + <paramref name="length"/>)
    /// a hole, merged with the holes it touches.</summary>
    public void Free(int addr, int length)
    {
        if (length <= 0) return;
        FreeBytes += length;
        int end = addr + length;

        // The first hole at or after the range: block b, place i.
        int lo = 0, hi = _blocks.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            var at = _blocks[mid];
            if (at.Addr[at.Count - 1] < addr) lo = mid + 1;
            else hi = mid;
        }
        int b = lo, i = 0;
        if (b < _blocks.Count)
        {
            var block = _blocks[b];
            int l = 0, h = block.Count;
            while (l < h)
            {
                int mid = (l + h) >>> 1;
                if (block.Addr[mid] < addr) l = mid + 1;
                else h = mid;
            }
            i = l;
            // It starts where the range ends: one hole with it.
            if (block.Addr[i] == end)
            {
                end += block.Length[i];
                RemoveAt(ref b, ref i);
            }
        }

        // The hole before the range: the one before place i, in this block
        // or at the end of the block before.
        int pb = b, pi = i - 1;
        if (pb >= _blocks.Count || pi < 0)
        {
            pb = Math.Min(b, _blocks.Count) - 1;
            pi = pb >= 0 ? _blocks[pb].Count - 1 : -1;
        }
        if (pb < 0)
        {
            InsertAt(0, 0, addr, end - addr);
            return;
        }
        var before = _blocks[pb];
        if (before.Addr[pi] + before.Length[pi] == addr)
        {
            int merged = end - before.Addr[pi];
            before.Length[pi] = merged;
            if (merged > before.Longest) before.Longest = merged;
            return;
        }
        InsertAt(pb, pi + 1, addr, end - addr);
    }

    /// <summary>The address of <paramref name="needed"/> bytes taken from the
    /// first hole that fits, or -1 when no hole is big enough.</summary>
    public int Take(int needed)
    {
        for (int b = 0; b < _blocks.Count; b++)
        {
            Looked++;
            var block = _blocks[b];
            if (block.Longest < needed) continue;
            for (int i = 0; i < block.Count; i++)
            {
                Looked++;
                int length = block.Length[i];
                if (length < needed) continue;
                int addr = block.Addr[i];
                if (length > needed)
                {
                    block.Addr[i] = addr + needed;
                    block.Length[i] = length - needed;
                    if (length == block.Longest) block.FindLongest();
                }
                else
                {
                    RemoveAt(ref b, ref i);
                }
                FreeBytes -= needed;
                return addr;
            }
        }
        return -1;
    }

    private void InsertAt(int b, int i, int addr, int length)
    {
        if (b == _blocks.Count) _blocks.Add(new Block());
        var block = _blocks[b];
        if (block.Count == BlockSize)
        {
            // Full: the upper half goes to a block of its own.
            var upper = new Block();
            int half = BlockSize / 2;
            Array.Copy(block.Addr, half, upper.Addr, 0, BlockSize - half);
            Array.Copy(block.Length, half, upper.Length, 0, BlockSize - half);
            upper.Count = BlockSize - half;
            block.Count = half;
            block.FindLongest();
            upper.FindLongest();
            _blocks.Insert(b + 1, upper);
            if (i > half)
            {
                block = upper;
                i -= half;
            }
        }
        Array.Copy(block.Addr, i, block.Addr, i + 1, block.Count - i);
        Array.Copy(block.Length, i, block.Length, i + 1, block.Count - i);
        block.Addr[i] = addr;
        block.Length[i] = length;
        block.Count++;
        if (length > block.Longest) block.Longest = length;
        Count++;
    }

    // Removes hole i of block b, and leaves in b and i the place of the hole
    // that came after it. A block left empty goes, and one left nearly empty
    // joins the block before it when both fit in most of one: holes taken one
    // by one would leave a block for each survivor, and a request would read
    // as many blocks as there are holes.
    private void RemoveAt(ref int b, ref int i)
    {
        var block = _blocks[b];
        int length = block.Length[i];
        Array.Copy(block.Addr, i + 1, block.Addr, i, block.Count - i - 1);
        Array.Copy(block.Length, i + 1, block.Length, i, block.Count - i - 1);
        block.Count--;
        Count--;
        if (block.Count == 0)
        {
            _blocks.RemoveAt(b);
            i = 0;
            return;
        }
        if (length == block.Longest) block.FindLongest();
        if (block.Count < BlockSize / 4 && b > 0
            && _blocks[b - 1].Count + block.Count <= BlockSize * 3 / 4)
        {
            var before = _blocks[b - 1];
            Array.Copy(block.Addr, 0, before.Addr, before.Count, block.Count);
            Array.Copy(block.Length, 0, before.Length, before.Count, block.Count);
            i += before.Count;
            before.Count += block.Count;
            if (block.Longest > before.Longest) before.Longest = block.Longest;
            _blocks.RemoveAt(b);
            b--;
        }
        if (i == _blocks[b].Count)
        {
            b++;
            i = 0;
        }
    }

    public IEnumerator<(int Addr, int Length)> GetEnumerator()
    {
        foreach (var block in _blocks)
            for (int i = 0; i < block.Count; i++)
                yield return (block.Addr[i], block.Length[i]);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
