using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>The clauses of one dynamic predicate, with the slots that
/// retracts have emptied among them (<see cref="DynamicClauseStore.Tombstone"/>).
/// An emptied slot at either end goes at once (<see cref="DropEnds"/>); the
/// ones between clauses wait for a compaction.</summary>
internal sealed class ClauseList : TwoEndedList<Clause>
{
    // Fenwick tree over the places of the array that hold a tombstone; null
    // until there is one. By place: a clause added at the front moves every
    // position and no place. Every other structure counts positions without
    // the tombstones, and scanning to translate one would be a walk per
    // retract.
    private int[]? _rank;

    public ClauseList() { }
    public ClauseList(IEnumerable<Clause> clauses) : base(clauses) { }

    public int Tombstones { get; private set; }

    public int IndexOf(Clause clause)
    {
        for (int i = 0; i < Count; i++)
            if (ReferenceEquals(this[i], clause)) return i;
        return -1;
    }

    /// <summary>Empties the slot at <paramref name="index"/>. No position
    /// moves.</summary>
    public void Bury(int index)
    {
        this[index] = DynamicClauseStore.Tombstone;
        Tombstones++;
        if (_rank is null) Moved();
        else Mark(Start + index, 1);
    }

    /// <summary>The slots at each end that hold no clause, one at
    /// <paramref name="buried"/> counted as one of them.</summary>
    public (int First, int Last) EmptyEnds(int buried = -1)
    {
        int first = 0, last = 0;
        while (first < Count && (first == buried || IsEmpty(first))) first++;
        if (first < Count)
            while (Count - 1 - last == buried || IsEmpty(Count - 1 - last)) last++;
        return (first, last);
    }

    private bool IsEmpty(int index) => ReferenceEquals(this[index], DynamicClauseStore.Tombstone);

    /// <summary>Takes out the slots <see cref="EmptyEnds"/> counted. The
    /// positions above those at the front fall by as many.</summary>
    public void DropEnds(int first, int last)
    {
        for (int i = 0; i < first; i++) Unmark(i);
        for (int i = Count - last; i < Count; i++) Unmark(i);
        if (last > 0) RemoveLast(last);
        if (first > 0) RemoveFirst(first);
    }

    private void Unmark(int index)
    {
        if (!IsEmpty(index)) return;
        Tombstones--;
        if (_rank is not null) Mark(Start + index, -1);
    }

    /// <summary>Tombstones at positions strictly below
    /// <paramref name="index"/>: what turns a position here into one among
    /// the clauses alone.</summary>
    public int TombstonesBefore(int index)
    {
        if (Tombstones == 0 || _rank is null) return 0;
        int sum = 0;
        for (int i = Start + Math.Min(index, Count); i > 0; i -= i & -i) sum += _rank[i];
        return sum;
    }

    /// <summary>Closes up every tombstone, in place.</summary>
    public void Compact()
    {
        if (Tombstones == 0) return;
        int w = 0;
        for (int r = 0; r < Count; r++)
            if (!IsEmpty(r)) this[w++] = this[r];
        RemoveLast(Count - w);
        Tombstones = 0;
        _rank = null;
    }

    public override void Clear()
    {
        base.Clear();
        Tombstones = 0;
        _rank = null;
    }

    private void Mark(int place, int by)
    {
        for (int i = place + 1; i < _rank!.Length; i += i & -i) _rank[i] += by;
    }

    protected override void Moved()
    {
        if (Tombstones == 0) { _rank = null; return; }
        _rank = new int[Capacity + 1];
        for (int i = 0; i < Count; i++)
            if (IsEmpty(i)) Mark(Start + i, 1);
    }
}
