using Shumway.Compiler.Ast;

namespace Shumway.Compiler.Wam;

/// <summary>The stack of a walk over a clause's terms, kept from walk to
/// walk. A walk starts at the count it finds and goes on while the stack is
/// over it, so one stack serves a walk that starts inside another, and a walk
/// that ends early leaves its terms to <see cref="Reset"/>.</summary>
internal sealed class WalkStack<T>
{
    // Past this length the array is not kept: one wide term would hold it
    // for every clause after it.
    private const int KeptLength = 1024;

    private T[] _items = new T[16];

    public int Count { get; private set; }

    public void Push(T item)
    {
        if (Count == _items.Length) Array.Resize(ref _items, Count * 2);
        _items[Count++] = item;
    }

    // The slot is emptied: a term left in it would stay alive as long as the
    // compiler does.
    public T Pop()
    {
        T item = _items[--Count];
        _items[Count] = default!;
        return item;
    }

    public void Reset()
    {
        if (_items.Length > KeptLength) _items = new T[16];
        else Array.Clear(_items, 0, Count);
        Count = 0;
    }
}

public sealed partial class ClauseCompiler
{
    // A compile's working collections are kept for the next clause: the
    // clauses of a module go through one compiler. A collection emptied past
    // this size is made anew instead: emptying costs the size it once grew
    // to, and one large clause would charge every clause after it.
    private const int KeptEntries = 256;

    private static Dictionary<TKey, TValue> Emptied<TKey, TValue>(Dictionary<TKey, TValue> d)
        where TKey : notnull
    {
        if (d.Count > KeptEntries) return new Dictionary<TKey, TValue>(d.Comparer);
        d.Clear();
        return d;
    }

    private static HashSet<T> Emptied<T>(HashSet<T> set)
    {
        if (set.Count > KeptEntries) return new HashSet<T>(set.Comparer);
        set.Clear();
        return set;
    }

    private static List<T> Emptied<T>(List<T> list)
    {
        if (list.Capacity > KeptEntries) return new List<T>();
        list.Clear();
        return list;
    }

    // An array of at least n elements, its contents whatever the last use
    // left: the caller writes before it reads.
    private static T[] Sized<T>(ref T[]? array, int n)
    {
        if (array is null || array.Length < n || (array.Length > KeptEntries && n <= KeptEntries))
            array = new T[Math.Max(n, 8)];
        return array;
    }

    private readonly WalkStack<Term> _walk = new();
    private WalkStack<(Term Term, int Depth)>? _depthWalk;
    private CompileState? _state;

    // The clause being compiled.
    private List<Term> _goals = new();
    private Dictionary<string, int> _varChunk = new();
    private List<string> _varOrder = new();
    private List<string> _permanents = new();
    private List<int> _inlineItes = new();
    private Dictionary<string, int> _lastGoal = new();
    private int[]? _liveAfter;

    // Argument-register preferencing.
    private Dictionary<string, int> _bodyCount = new();
    private Dictionary<string, int> _headArgIndex = new();
    private HashSet<string> _headTopLevel = new();
    private HashSet<string> _seenInArg = new();
    private HashSet<string> _holeNames = new();

    // The first goal's argument schedule: the graph's successor lists one
    // after another in _succ, node i's from _succStart[i] to _succStart[i + 1].
    private Dictionary<int, string>? _homeToVar;
    private HashSet<string>? _forced;
    private List<(int Slot, int Seq, string Name)>? _forcedOrder;
    private List<int>? _reads;
    private List<int>? _succ;
    private int[]? _succStart;
    private bool[]? _writesDst;
    private int[]? _color;
    private int[]? _dfsNode;
    private int[]? _dfsNext;
    private int[]? _inDegree;
    private int[]? _argOrder;

    // A structural key's text, for a term CSE found alike another.
    private System.Text.StringBuilder? _keyBuilder;

    // Term images (ADR-063): the lists a layout works in, and the blocks of
    // a head image's parts.
    private TermImageBuilder.Scratch? _images;
    private Dictionary<CompoundTerm, int>? _blocks;

    // A head's image plan: where each variable is first met, the streams'
    // units, the parts.
    private Dictionary<string, (int Arg, int Kind, int Unit)>? _firstSites;
    private List<int>? _unitParent;
    private List<CompoundTerm>? _unitRoot;
    private List<(CompoundTerm Term, int Arg, int Unit)>? _parts;
    private Queue<(int Arg, CompoundTerm C, int ParentUnit)>? _deferredParts;
    private HashSet<CompoundTerm>? _seenCompounds;
}
