using System.Collections;

namespace Shumway.Embedding;

/// <summary>A list that takes and gives up elements at either end without
/// moving the others: a stack kept with asserta and a queue drained from its
/// head cost what one clause costs. Positions are those of a list, counted
/// from the first element.</summary>
internal class TwoEndedList<T> : IReadOnlyList<T>, ICollection<T>
{
    private T[] _items = Array.Empty<T>();
    private int _start, _count;

    public TwoEndedList() { }

    public TwoEndedList(IEnumerable<T> items) => AddRange(items);

    public int Count => _count;

    /// <summary>The place in the array of position 0, and the array's size:
    /// for a structure kept by place, which an element never changes until
    /// <see cref="Moved"/>.</summary>
    protected int Start => _start;
    protected int Capacity => _items.Length;

    /// <summary>The elements have changed places.</summary>
    protected virtual void Moved() { }

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count) ThrowIndex();
            return _items[_start + index];
        }
        set
        {
            if ((uint)index >= (uint)_count) ThrowIndex();
            _items[_start + index] = value;
        }
    }

    private static void ThrowIndex() => throw new ArgumentOutOfRangeException("index");

    public void Add(T item)
    {
        if (_start + _count == _items.Length) MakeRoomLast();
        _items[_start + _count++] = item;
    }

    public void AddFirst(T item)
    {
        if (_start == 0) MakeRoomFirst();
        _items[--_start] = item;
        _count++;
    }

    public void AddRange(IEnumerable<T> items)
    {
        foreach (T item in items) Add(item);
    }

    public void Insert(int index, T item)
    {
        if (index == 0) { AddFirst(item); return; }
        if ((uint)index > (uint)_count) ThrowIndex();
        Add(item);
        if (index == _count - 1) return;
        Array.Copy(_items, _start + index, _items, _start + index + 1, _count - 1 - index);
        _items[_start + index] = item;
        Moved();
    }

    public void RemoveFirst(int n)
    {
        Array.Clear(_items, _start, n);
        _start += n;
        _count -= n;
        if (_count == 0) _start = 0;
    }

    public void RemoveLast(int n)
    {
        _count -= n;
        Array.Clear(_items, _start + _count, n);
        if (_count == 0) _start = 0;
    }

    public void RemoveAt(int index)
    {
        if ((uint)index >= (uint)_count) ThrowIndex();
        if (index == 0) { RemoveFirst(1); return; }
        Array.Copy(_items, _start + index + 1, _items, _start + index, _count - 1 - index);
        RemoveLast(1);
        Moved();
    }

    public virtual void Clear()
    {
        Array.Clear(_items, _start, _count);
        _start = _count = 0;
    }

    // Each move leaves room, at the end that ran out, for elements in
    // proportion to those it moved, whatever the order of adds at both ends.
    private void MakeRoomLast()
    {
        // A queue's head has left the room its tail needs.
        if (_start > 0 && _start >= _count) Move(_items, 0);
        else Move(new T[_start + Math.Max(4, _count * 2)], _start);
    }

    private void MakeRoomFirst()
    {
        int free = _items.Length - _count;
        if (free > 0 && free >= _count) Move(_items, free - free / 2);
        else
        {
            int room = Math.Max(4, _count);
            Move(new T[room + _items.Length], room);
        }
    }

    private void Move(T[] to, int start)
    {
        Array.Copy(_items, _start, to, start, _count);
        if (ReferenceEquals(to, _items))
        {
            // What the move left behind, outside the new range.
            if (start < _start)
            {
                int from = Math.Max(_start, start + _count);
                Array.Clear(_items, from, _start + _count - from);
            }
            else Array.Clear(_items, _start, Math.Min(start, _start + _count) - _start);
        }
        _items = to;
        _start = start;
        Moved();
    }

    public int BinarySearch(T item)
    {
        int at = Array.BinarySearch(_items, _start, _count, item);
        return at >= 0 ? at - _start : ~(~at - _start);
    }

    public void CopyTo(T[] array, int arrayIndex) => Array.Copy(_items, _start, array, arrayIndex, _count);

    public T[] ToArray()
    {
        var copy = new T[_count];
        CopyTo(copy, 0);
        return copy;
    }

    bool ICollection<T>.IsReadOnly => false;
    bool ICollection<T>.Contains(T item) => Array.IndexOf(_items, item, _start, _count) >= 0;
    bool ICollection<T>.Remove(T item) => throw new NotSupportedException();

    public Enumerator GetEnumerator() => new(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>By position, as a loop over an index would go.</summary>
    public struct Enumerator : IEnumerator<T>
    {
        private readonly TwoEndedList<T> _list;
        private int _at;

        internal Enumerator(TwoEndedList<T> list) { _list = list; _at = -1; }

        public bool MoveNext() => ++_at < _list._count;
        public readonly T Current => _list[_at];
        readonly object? IEnumerator.Current => Current;
        public void Reset() => _at = -1;
        public readonly void Dispose() { }
    }
}
