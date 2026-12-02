using System.Collections;

namespace Shumway.Embedding;

/// <summary>The holes of a code buffer, ascending by address. A freed range
/// merges with the holes next to it, so the bytes of versions dropped together
/// make one hole a whole link fits. A request takes the first hole that fits,
/// cut to size.</summary>
internal sealed class FreeCodeList : IEnumerable<(int Addr, int Length)>
{
    private readonly List<(int Addr, int Length)> _holes = new();

    // At least the length of the longest hole, exact after a walk that found
    // no fit. Under assert/retract churn most holes are too small for most
    // requests: without the bound each such request walked them all.
    private int _longestBound;

    /// <summary>How many holes there are.</summary>
    public int Count => _holes.Count;

    /// <summary>The bytes in all the holes.</summary>
    public long FreeBytes { get; private set; }

    /// <summary>Whether a hole of at least <paramref name="bytes"/> exists.</summary>
    public bool HasHole(int bytes)
    {
        if (bytes > _longestBound) return false;
        foreach (var (_, length) in _holes)
            if (length >= bytes) return true;
        return false;
    }

    /// <summary>Makes [<paramref name="addr"/>, + <paramref name="length"/>)
    /// a hole, merged with the holes it touches.</summary>
    public void Free(int addr, int length)
    {
        if (length <= 0) return;
        FreeBytes += length;
        int lo = 0, hi = _holes.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_holes[mid].Addr < addr) lo = mid + 1;
            else hi = mid;
        }
        int i = lo;
        int end = addr + length;
        if (i < _holes.Count && _holes[i].Addr == end)
        {
            end += _holes[i].Length;
            _holes.RemoveAt(i);
        }
        if (i > 0 && _holes[i - 1].Addr + _holes[i - 1].Length == addr)
        {
            addr = _holes[i - 1].Addr;
            _holes.RemoveAt(--i);
        }
        _holes.Insert(i, (addr, end - addr));
        if (end - addr > _longestBound) _longestBound = end - addr;
    }

    /// <summary>The address of <paramref name="needed"/> bytes taken from the
    /// first hole that fits, or -1 when no hole is big enough.</summary>
    public int Take(int needed)
    {
        if (needed > _longestBound) return -1;
        int longest = 0;
        for (int i = 0; i < _holes.Count; i++)
        {
            var (addr, length) = _holes[i];
            if (length < needed)
            {
                if (length > longest) longest = length;
                continue;
            }
            int leftover = length - needed;
            if (leftover > 0) _holes[i] = (addr + needed, leftover);
            else _holes.RemoveAt(i);
            FreeBytes -= needed;
            return addr;
        }
        _longestBound = longest;
        return -1;
    }

    public IEnumerator<(int Addr, int Length)> GetEnumerator() => _holes.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
