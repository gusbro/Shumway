namespace Shumway.Embedding.Debugging;

/// <summary>A stack that holds at most a number of entries: a push past it
/// drops the oldest one, at the cost of any other push.</summary>
internal sealed class BoundedStack<T>
{
    private readonly int _capacity;
    private T[] _items;
    private int _oldest;

    public BoundedStack(int capacity)
    {
        _capacity = capacity;
        _items = new T[Math.Min(16, capacity)];
    }

    public int Count { get; private set; }

    /// <summary>The entry at <paramref name="index"/>, from the oldest, 0, to
    /// the top, <see cref="Count"/> - 1.</summary>
    public ref T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            return ref _items[Slot(index)];
        }
    }

    // The entries wrap around only once the array has its full length.
    private int Slot(int index)
    {
        int at = _oldest + index;
        return at >= _items.Length ? at - _items.Length : at;
    }

    public void Push(T item)
    {
        if (Count == _capacity)
        {
            _items[_oldest] = item;
            _oldest = Slot(1);
            return;
        }
        if (Count == _items.Length)
        {
            var longer = new T[Math.Min(_capacity, _items.Length * 2)];
            for (int i = 0; i < Count; i++) longer[i] = _items[Slot(i)];
            _items = longer;
            _oldest = 0;
        }
        Count++;
        this[Count - 1] = item;
    }

    public void Pop()
    {
        // Not kept alive by a slot nothing reads.
        this[Count - 1] = default!;
        Count--;
    }
}
