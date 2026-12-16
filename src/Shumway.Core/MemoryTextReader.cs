using System.IO;

namespace Shumway.Core;

/// <summary>A reader over a text held in memory that can be moved to any of
/// its characters, which is what lets a stream over it be repositioned at no
/// cost in the distance.</summary>
public sealed class MemoryTextReader : TextReader
{
    private readonly string _text;
    private int _at;
    // The index of each line end, in order; built at the first question about a line.
    private int[]? _lineEnds;

    public MemoryTextReader(string text)
        => _text = text ?? throw new ArgumentNullException(nameof(text));

    /// <summary>Characters handed out so far, repeated ones counted again.</summary>
    public long CharsRead { get; private set; }

    /// <summary>The next read is the character at <paramref name="at"/>, taken
    /// into the text: its start for a place before it, its end for one past it.
    /// Returns the place taken.</summary>
    public int Seek(long at) => _at = (int)Math.Max(0, Math.Min(at, _text.Length));

    /// <summary>The line the character at <paramref name="at"/> is on, counting from 1.</summary>
    public long LineAt(int at)
    {
        int[] ends = _lineEnds ??= LineEnds();
        int lo = 0, hi = ends.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (ends[mid] < at) lo = mid + 1;
            else hi = mid;
        }
        return lo + 1;
    }

    private int[] LineEnds()
    {
        int n = 0;
        for (int i = 0; i < _text.Length; i++)
            if (_text[i] == '\n') n++;
        int[] ends = new int[n];
        for (int i = 0, k = 0; i < _text.Length; i++)
            if (_text[i] == '\n') ends[k++] = i;
        return ends;
    }

    public override int Peek() => _at < _text.Length ? _text[_at] : -1;

    public override int Read()
    {
        if (_at >= _text.Length) return -1;
        CharsRead++;
        return _text[_at++];
    }

    public override int Read(char[] buffer, int index, int count)
    {
        int n = Math.Min(count, _text.Length - _at);
        _text.CopyTo(_at, buffer, index, n);
        _at += n;
        CharsRead += n;
        return n;
    }
}
