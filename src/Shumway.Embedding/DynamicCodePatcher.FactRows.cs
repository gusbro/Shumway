using System;
using System.Collections.Generic;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

// Fact tables: a call of a dynamic predicate is answered from a table of its
// clauses, a row a clause, with no clause code run for a fact. The table
// follows the chain change by change and holds no code, so nothing is
// compiled for it and nothing is dropped when the predicate changes.
internal sealed partial class DynamicCodePatcher
{
    private static readonly bool FactTablesDefault =
        Environment.GetEnvironmentVariable("SHUMWAY_FACT_TABLES") != "0";

    /// <summary>Off (<c>SHUMWAY_FACT_TABLES=0</c> for every engine), no call
    /// is answered from a table: every call runs the chain.</summary>
    internal bool FactTables = FactTablesDefault;

    /// <summary>Calls answered from a table, calls it found no row for, and
    /// calls it did not take.</summary>
    internal long FactCallsAnswered, FactCallsFailed, FactCallsDeclined;

    /// <summary>Times a query's dispatch was given a predicate's table as
    /// its entry (<see cref="FactDispatch"/>): once per predicate and query
    /// whose calls reach the dispatch, none for calls answered at a compiled
    /// caller's site.</summary>
    internal long FactDispatchEntries;

    // The calls a chain of WebAssembly modules answered or failed from tables
    // itself, and the solutions past a call's first it took from them.
    internal long FactCallsInModule, FactRowsResumedInModule;
    internal void NoteWasmFactAnswers(long answered, long failed, long resumed)
    {
        FactCallsAnswered += answered;
        FactCallsFailed += failed;
        FactCallsInModule += answered + failed;
        FactRowsResumedInModule += resumed;
    }

    /// <summary>The <c>Activation.DynFactCall</c> hook: the call of
    /// <paramref name="fid"/> in the registers, answered from its table. 1
    /// answered, 0 no clause matches, -1 not taken.</summary>
    internal int FactCallByFid(Activation engine, int fid)
    {
        if (!FactTables) return -1;
        // ADR-049: the site of a compiled caller is no goal boundary. The
        // goals a binding before it woke run where the call is dispatched,
        // ahead of any clause, and the call is asked again there.
        if (engine.HasPendingWakeups) return -1;
        var host = engine.HostChainTable;
        var cache = engine.HostDynCache as DynEntryCache;
        DynChainState? state;
        if (cache is not null && cache.ByFid[fid & DynEntryCache.Mask] is var known
            && known.Fid == fid && ReferenceEquals(known.Table, host)
            && known.State is { } remembered && remembered.IsAttachedTo(known.Table!))
            state = remembered;
        else
        {
            if (host is not DynChainTable table || !table.Chains.TryGetValue(fid, out state)) return -1;
            cache ??= (DynEntryCache)(engine.HostDynCache = new DynEntryCache());
            cache.ByFid[fid & DynEntryCache.Mask] = new DynEntryCache.Slot(0, fid, state, table);
        }
        if (!state.SelectsByKey) return -1;
        if (state.LiveCount == 0)
        {
            // A declared predicate with no clause fails where it is called.
            // One abolished, or known by the scan of a clause body alone, is
            // undefined: its call goes on to where the unknown flag decides.
            if (E._dynStore.Abolished.Contains(fid) || E._dynStore.IsImplicitOnly(fid)) return -1;
            FactCallsFailed++;
            return 0;
        }
        // Not taken: the chain's own selection does not ask again.
        if (TableFor(engine, state, fid) is not { TakesCalls: true } rows)
        {
            engine.FactNotTaken = fid;
            return -1;
        }
        int top = engine.StackTop;
        int answered = rows.Call(engine);
        if (rows.TookALiveChoicePoint()) Held(state, fid, top);
        if (answered > 0) FactCallsAnswered++;
        else if (answered == 0) FactCallsFailed++;
        else { FactCallsDeclined++; engine.FactNotTaken = fid; }
        return answered;
    }

    /// <summary>Whether the calls of a dynamic predicate from a WebAssembly
    /// module are its fact table's to answer, so that no snapshot of it is
    /// compiled (ADR-054, fact tables amendment): a predicate of facts
    /// alone whose table a module reads every row of, or whose table the
    /// host has not built yet. A table with a row that is the host's alone
    /// leaves the predicate its snapshot, which answers every call.</summary>
    internal bool FactTableAnswers(Activation engine, int fid)
    {
        // Under arity_compat no module reads a table (ADR-015): the
        // predicate keeps its snapshot, whose calls move to the chain.
        if (!FactTables || engine.ImmediateView) return false;
        if (engine.HostChainTable is not DynChainTable table || !table.Chains.TryGetValue(fid, out var state))
            return false;
        if (state.LiveRules != 0) return false;
        return state.Rows is not { } rows || rows.EveryRowInModule;
    }

    /// <summary>What the dispatch of a predicate of facts alone runs where
    /// another predicate has compiled code: the call answered from its
    /// table, as the site of a compiled caller asks it. Null for a
    /// predicate with a clause that has a body or with deterministic modes
    /// declared, whose snapshot is compiled (ADR-023).</summary>
    /// <param name="entry">The predicate's entry in the activation's code:
    /// a call the table does not take runs its chain from there.</param>
    internal Func<Activation, bool>? FactDispatch(Activation engine, int fid, int entry)
    {
        if (!FactTables) return null;
        if (engine.HostChainTable is not DynChainTable table || !table.Chains.TryGetValue(fid, out var state))
            return null;
        // An empty predicate keeps the dispatch's own answer: this would be a
        // step more in front of the chain that fails it.
        if (state.LiveCount == 0 || state.LiveRules != 0) return null;
        if (E.Modes.AllModesDeterministic(fid)) return null;
        FactDispatchEntries++;
        // Not a lambda here: its closure would be allocated when this method
        // is entered, at every dispatch of a predicate not compiled yet,
        // whether or not this line is reached. DispatchAllocationTests pins it.
        return DispatchToTable(fid, entry);
    }

    // The lambda FactDispatch must not hold (see its return).
    private Func<Activation, bool> DispatchToTable(int fid, int entry)
        => e =>
        {
            if (e.FactNotTaken != fid)
            {
                // A row's choice point comes back to where the call returns.
                e.BuiltinReturnPc = e.Cp;
                int answered = FactCallByFid(e, fid);
                if (answered >= 0) return answered > 0;
            }
            // The interpreter must run the entry: dispatched as a tail call
            // it would come back here.
            e.SetPc(entry);
            e.IlTailCallPending = true;
            e.SignalIlDeopt();
            return true;
        };

    // The chain's table; null while its calls since it last changed
    // wholesale are fewer than half its clauses: building one costs a pass
    // over them, which a predicate filled again and called a few times
    // would pay at every refill.
    private FactRowTable? TableFor(Activation engine, DynChainState state, int fid)
    {
        // A debugger stops at a clause, which a row has none of.
        if (engine.Debug is not null) return null;
        if (state.Rows is { } rows) return rows;
        if (++state.CallsWithoutTable * 2 < state.LiveCount) return null;
        state.CallsWithoutTable = 0;
        // The clause compiler specialises the clauses of a predicate with
        // deterministic modes declared: those run as their code.
        var built = state.Rows = E.Modes.AllModesDeterministic(fid) ? FactRowTable.NotATable() : FactRowTable.Build(state, fid);
        if (engine.HostChainTable is DynChainTable host) host.FactImage.Add(fid, state);
        return built;
    }

    // ADR-015: a call under arity_compat left a choice point over the
    // table, at or above `top`. A change to the predicate walks the stack
    // from the floor to move it onto the chain (MoveCallsToChain).
    private void Held(DynChainState state, int fid, int top)
    {
        state.TableCursors = true;
        (state.Floor ??= E.HeldFloorOf(fid)).Lower(top);
    }

    // The call at an enter_dynamic answered from the chain's table: the
    // address of a proceed to continue at, -1 for no clause, -2 when the
    // table does not take the call and the chain runs.
    private int TryAnswerFromTable(Activation engine, DynChainState state, int fid, byte[] prog)
    {
        if (!state.SelectsByKey) return -2;
        if (TableFor(engine, state, fid) is not { TakesCalls: true } rows) return -2;
        int done = state.ProceedAddr;
        if (done < 0 || done >= prog.Length || prog[done] != (byte)Opcode.Proceed)
        {
            done = ProceedOf(state, prog);
            if (done < 0) return -2;
            state.ProceedAddr = done;
        }
        // A row's choice point comes back to where the call returns.
        engine.BuiltinReturnPc = engine.Cp;
        int top = engine.StackTop;
        int answered = rows.Call(engine);
        if (rows.TookALiveChoicePoint()) Held(state, fid, top);
        if (answered > 0) { FactCallsAnswered++; return done; }
        if (answered == 0) { FactCallsFailed++; return -1; }
        FactCallsDeclined++;
        return -2;
    }

    // The address of a proceed in the chain's code, which a call answered
    // from the table continues at; -1 when its first clause has none.
    private static int ProceedOf(DynChainState state, byte[] prog)
    {
        if (state.FirstLive is not { } e) return -1;
        int pc = e.ChunkAddr, end = pc + e.ChunkLength, proceed = -1;
        if (pc < 0 || end > prog.Length) return -1;
        while (pc < end)
        {
            int size = OpcodeTable.Get((Opcode)prog[pc]).Size;
            if (size <= 0) return -1;
            if (prog[pc] == (byte)Opcode.Proceed) proceed = pc;
            pc += size;
        }
        return proceed;
    }
}

/// <summary>The chain of each dynamic entry point an activation has called,
/// by the entry point's address in its program, and by functor id for a call
/// that names its predicate.</summary>
internal sealed class DynEntryCache
{
    public const int Mask = 63;
    public readonly record struct Slot(int Pc, int Fid, DynChainState? State, DynChainTable? Table);
    public readonly Slot[] Slots = new Slot[Mask + 1];
    public readonly Slot[] ByFid = new Slot[Mask + 1];
}

/// <summary>The clauses of a dynamic chain as rows, and a hash of them for
/// each argument a call has come bound in.
///
/// <para>A fact's argument is keyed by its cell when it is an atom or an
/// integer, and by a hash of the whole term when it is a ground structure or
/// list; a call whose argument is not ground goes by the term's functor. An
/// argument with a variable in it has no key of the whole term, and a
/// variable, a float or a string none at all: those rows are candidates of
/// every key. A clause with a body, and a fact no image carries (a big
/// integer, a rational), is a row with the keys of its head, never answered
/// from: its clause runs.</para>
///
/// <para>Rows are stored in the order they arrive and chained in clause
/// order, which asserta makes differ. A row is stamped when retracted, so a
/// call sees the rows below the count it began with whose stamp is past its
/// view (the logical update view). When the dead rows outnumber the live
/// ones the chain drops the table and builds another; the calls in flight go
/// on in the one they began in.</para></summary>
internal sealed class FactRowTable
{
    private bool _usable, _atomic = true;
    private int _arity, _count, _entered, _dead, _codeRows;
    // A call under arity_compat left a choice point since this was last asked.
    private bool _tookLive;

    internal bool TookALiveChoicePoint()
    {
        if (!_tookLive) return false;
        _tookLive = false;
        return true;
    }
    // The live rows in place, and those of them that are clauses with a
    // body whose head keys nothing: such a clause may match any call.
    private int _live, _anyCall;

    // Per row.
    private DynChainEntry[] _entries = Array.Empty<DynChainEntry>();
    private long[] _died = Array.Empty<long>();
    private long[] _seq = Array.Empty<long>();          // clause order
    private bool[] _first = Array.Empty<bool>();        // added by asserta
    private uint[] _compound = Array.Empty<uint>();     // the arguments that are structures or lists
    private TermImage?[] _images = Array.Empty<TermImage?>();
    // Unified from its head with each variable one term for the call: it
    // has a variable or a string, or an argument that is a float.
    private bool[] _open = Array.Empty<bool>();
    // Unified from a copy of its whole head: a term of it is not one run of
    // the image's cells (two places share a part of it, or a string goes on
    // in another block), so no part of it can be copied or matched alone.
    private bool[] _whole = Array.Empty<bool>();
    private bool[] _code = Array.Empty<bool>();         // answered by its clause

    /// <summary>The image a WebAssembly module reads the table through and
    /// the chain it is the table of, told of every change to it; null while
    /// it has none.</summary>
    internal FactTableImage? Image;
    internal DynChainState? ImageState;
    /// <summary>What a module knows the table by: no other table has it.</summary>
    internal int ImageId;
    // Each row's chain instruction, for the image alone: filled when it is asked for.
    private int[] _entryAddr = Array.Empty<int>();
    private int _addressed;
    // Per row and argument: the key of the whole term, and of its functor.
    private long[] _deep = Array.Empty<long>();
    private long[] _shallow = Array.Empty<long>();

    // Clause order: every entered row, and per argument the rows with no
    // key of the whole term and with none at all.
    private readonly RowChain _all = new();
    private RowChain[] _wildDeep = Array.Empty<RowChain>();
    private RowChain[] _wildShallow = Array.Empty<RowChain>();
    private ArgHash?[] _byDeep = Array.Empty<ArgHash?>();
    private ArgHash?[] _byShallow = Array.Empty<ArgHash?>();
    // A third key by row and argument, for a call whose argument is a
    // structure or a list with variables and a first argument that is an
    // atom or an integer: the functor and that argument together
    // (InnerKey). A row whose own first argument is a variable has no
    // key, and is a candidate of every such call; one whose first argument
    // is anything else has its functor, which no call's key is. Empty
    // while every row is of atoms and integers: OpenInner.
    private long[] _inner = Array.Empty<long>();
    private RowChain[] _wildInner = Array.Empty<RowChain>();
    private ArgHash?[] _byInner = Array.Empty<ArgHash?>();
    private long _lastSeq, _firstSeq;

    private static readonly long ListKey = Cell.Lis(0).Data;
    private const long NoKey = 0;
    private const int MaxDepth = WasmAbi.FactMaxDepth;
    private const int Unhashable = 1, HasVariable = 2, Scattered = 4, HasString = 8;

    // The heads of facts read from source, which the store keeps as terms.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Clause, TermImage>
        SourceImages = new();

    public bool Usable => _usable;

    /// <summary>False for a table no call is answered from: it is not the
    /// chain's, or every clause in it has a body.</summary>
    public bool TakesCalls => _usable && (_codeRows == 0 || _codeRows != _live);

    // Rows in clause order: a row added by assertz goes last, by asserta first.
    private sealed class RowChain
    {
        public int Head = -1, Tail = -1;
        public int Count;       // live rows
        public int Code;        // live rows that are clauses with a body
        public int[] Next = Array.Empty<int>();

        public void Add(int row, bool first)
        {
            if (Head < 0) { Head = Tail = row; Next[row] = -1; }
            else if (first) { Next[row] = Head; Head = row; }
            else { Next[row] = -1; Next[Tail] = row; Tail = row; }
        }
    }

    private sealed class ArgHash
    {
        public long[] Keys = Array.Empty<long>();
        public int[] Head = Array.Empty<int>();     // first row of the key, -1 for an empty slot
        public int[] Tail = Array.Empty<int>();     // the key's last row
        public int[] Rows = Array.Empty<int>();     // how many live rows the key has
        public int[] Code = Array.Empty<int>();     // how many of them are clauses with a body
        public int[] Next = Array.Empty<int>();     // the key's next row, by row
        public int Shift, Used;

        public int Find(long key)
        {
            int mask = Head.Length - 1;
            int slot = (int)(((ulong)key * 11400714819323198485UL) >> Shift);
            while (true)
            {
                if (Head[slot] < 0) return -1;
                if (Keys[slot] == key) return slot;
                slot = (slot + 1) & mask;
            }
        }

        // False when the hash has no room: it is built again at its next use.
        public bool Add(long key, int row, bool code, bool first)
        {
            if (row >= Next.Length || (Used + 1) * 2 > Head.Length) return false;
            int mask = Head.Length - 1;
            int slot = (int)(((ulong)key * 11400714819323198485UL) >> Shift);
            while (Head[slot] >= 0 && Keys[slot] != key) slot = (slot + 1) & mask;
            if (Head[slot] < 0)
            {
                Keys[slot] = key;
                Head[slot] = Tail[slot] = row;
                Next[row] = -1;
                Used++;
            }
            else if (first)
            {
                Next[row] = Head[slot];
                Head[slot] = row;
            }
            else
            {
                Next[row] = -1;
                Next[Tail[slot]] = row;
                Tail[slot] = row;
            }
            Rows[slot]++;
            if (code) Code[slot]++;
            return true;
        }

        public void Drop(long key, bool code)
        {
            int slot = Find(key);
            if (slot < 0) return;
            if (Rows[slot] > 0) Rows[slot]--;
            if (code && Code[slot] > 0) Code[slot]--;
        }
    }

    private static long Mix(long h, long x)
    {
        ulong v = ((ulong)h ^ (ulong)x) * 11400714819323198485UL;
        return (long)((v << 29) | (v >> 35));
    }

    private static long CompoundKey(long hash)
        => (hash & Cell.PayloadMask) | ((long)Tag.Str << Cell.TagShift);

    private static long InnerKey(long functor, long first) => CompoundKey(Mix(Mix(0, functor), first));

    // The inner key of a row's argument from its first argument's cell, as
    // the image has it.
    private static long InnerKeyOf(ReadOnlySpan<Cell> cells, long functor, Cell first)
    {
        while (first.Tag == Tag.Ref)
        {
            Cell named = cells[first.AsHeapIndex];
            if (named.Data == first.Data) return NoKey;
            first = named;
        }
        return first.Tag is Tag.Atom or Tag.Int ? InnerKey(functor, first.Data) : functor;
    }

    // The inner keys start with the first row that is not of atoms and
    // integers, before any of its keys is laid. Every row before it has
    // its cells for keys: none is among the rows with no key, and a
    // retract must not take one from their count.
    private void OpenInner(int row)
    {
        if (_inner.Length != 0) return;
        _inner = new long[_deep.Length];
        Array.Copy(_deep, _inner, row * _arity);
        for (int i = 0; i < _arity; i++) Array.Resize(ref _wildInner[i].Next, _died.Length);
    }

    // The hash of the term an image cell names. Flags: Unhashable for a
    // term with a variable, a float or a string in it, or too deep;
    // HasVariable for one with a variable; Scattered for one no part of
    // which can be copied alone: a term in it names a cell before its own
    // block (`lo`), as the second of two places that share a term does, or
    // past the argument's run (`hi`), or it holds a string with more than
    // its own block.
    private static long HashImage(ReadOnlySpan<Cell> cells, ReadOnlySpan<int> arities, Cell ic, ref int flags,
        int depth, int lo, int hi)
    {
        long h = 0;
        while (true)
        {
            switch (ic.Tag)
            {
                case Tag.Atom:
                case Tag.Int:
                    return Mix(h, ic.Data);
                case Tag.Str:
                {
                    if (depth > MaxDepth) { flags |= Unhashable | HasVariable | Scattered; return 0; }
                    int p = ic.AsHeapIndex;
                    if (p < lo || p >= hi) flags |= Scattered;
                    h = Mix(h, cells[p].Data);
                    int n = arities[p];
                    for (int j = 0; j < n; j++)
                        h = Mix(h, HashImage(cells, arities, cells[p + 1 + j], ref flags, depth + 1, p, hi));
                    return h;
                }
                case Tag.Lis:
                {
                    if (depth > MaxDepth) { flags |= Unhashable | HasVariable | Scattered; return 0; }
                    int p = ic.AsHeapIndex;
                    if (p < lo || p >= hi) flags |= Scattered;
                    h = Mix(Mix(h, ListKey), HashImage(cells, arities, cells[p], ref flags, depth + 1, p, hi));
                    ic = cells[p + 1];
                    lo = p;
                    continue;
                }
                case Tag.Ref:
                {
                    flags |= Unhashable;
                    int p = ic.AsHeapIndex;
                    Cell t = cells[p];
                    if (t.Tag == Tag.Float)
                    {
                        if (p < lo || p + 2 > hi) flags |= Scattered;
                    }
                    else if (t.Tag == Tag.Pstr)
                    {
                        flags |= HasString;
                        if (!IsOneBlock(cells, p, t) || p < lo || TermImage.PstrBlockEnd(p, t) > hi) flags |= Scattered;
                    }
                    else flags |= HasVariable;
                    return 0;
                }
                default:
                    flags |= Unhashable | HasVariable | Scattered;
                    return 0;
            }
        }
    }

    // A string whose text ends in its own block: the cell after its units
    // is the atom that ends a list, not another segment or a variable.
    private static bool IsOneBlock(ReadOnlySpan<Cell> cells, int header, Cell headerCell)
        => cells[TermImage.PstrBlockEnd(header, headerCell) - 1].Tag == Tag.Atom;

    // The same hash of a term on the heap; ground false when it holds a
    // variable or anything the rows key nothing by.
    private static long HashHeap(Activation engine, Cell c, ref bool ground, int depth)
    {
        long h = 0;
        while (true)
        {
            if (c.Tag == Tag.Ref)
            {
                c = engine.GetHeap(engine.Deref(c.AsHeapIndex));
                if (c.Tag == Tag.Ref) { ground = false; return 0; }
            }
            switch (c.Tag)
            {
                case Tag.Atom:
                case Tag.Int:
                    return Mix(h, c.Data);
                case Tag.Str:
                {
                    if (depth > MaxDepth) { ground = false; return 0; }
                    int p = c.AsHeapIndex;
                    Cell f = engine.GetHeap(p);
                    h = Mix(h, f.Data);
                    int n = FunctorTable.Lookup(f.AsFunctorId).Arity;
                    for (int j = 0; j < n && ground; j++)
                        h = Mix(h, HashHeap(engine, engine.GetHeap(p + 1 + j), ref ground, depth + 1));
                    return h;
                }
                case Tag.Lis:
                {
                    if (depth > MaxDepth) { ground = false; return 0; }
                    int p = c.AsHeapIndex;
                    h = Mix(Mix(h, ListKey), HashHeap(engine, engine.GetHeap(p), ref ground, depth + 1));
                    if (!ground) return 0;
                    c = engine.GetHeap(p + 1);
                    continue;
                }
                default:
                    ground = false;
                    return 0;
            }
        }
    }

    // False when the heap term cannot unify with the image's; a variable on
    // either side matches anything, and nothing is bound here. The heap term
    // is one the rows are keyed by (HashHeap): with no variable, float or
    // string in it, true is then a match, but for a row left open.
    private static bool MayMatch(Activation engine, ReadOnlySpan<Cell> cells, ReadOnlySpan<int> arities, Cell ic, Cell c, int depth)
    {
        while (true)
        {
            if (c.Tag == Tag.Ref)
            {
                c = engine.GetHeap(engine.Deref(c.AsHeapIndex));
                if (c.Tag == Tag.Ref) return true;
            }
            if (c.Tag is not (Tag.Atom or Tag.Int or Tag.Str or Tag.Lis)) return true;   // unification decides
            switch (ic.Tag)
            {
                case Tag.Atom:
                case Tag.Int:
                    return c.Data == ic.Data;
                case Tag.Str:
                {
                    if (c.Tag != Tag.Str) return false;
                    int p = ic.AsHeapIndex, at = c.AsHeapIndex;
                    if (cells[p].Data != engine.GetHeap(at).Data) return false;
                    if (depth > MaxDepth) return true;
                    int n = arities[p];
                    for (int j = 0; j < n; j++)
                        if (!MayMatch(engine, cells, arities, cells[p + 1 + j], engine.GetHeap(at + 1 + j), depth + 1)) return false;
                    return true;
                }
                case Tag.Lis:
                {
                    if (c.Tag != Tag.Lis) return false;
                    int p = ic.AsHeapIndex, at = c.AsHeapIndex;
                    if (depth > MaxDepth) return true;
                    if (!MayMatch(engine, cells, arities, cells[p], engine.GetHeap(at), depth + 1)) return false;
                    ic = cells[p + 1];
                    c = engine.GetHeap(at + 1);
                    continue;
                }
                case Tag.Ref:
                    // A float is none of the terms c can be here, a string
                    // may be the list.
                    return cells[ic.AsHeapIndex].Tag switch
                    {
                        Tag.Float => false,
                        Tag.Pstr => c.Tag == Tag.Lis,
                        _ => true,
                    };
                default:
                    return true;
            }
        }
    }

    /// <summary>The table of a chain whose clauses run as their code.</summary>
    public static FactRowTable NotATable() => new();

    public static FactRowTable Build(DynChainState state, int fid)
    {
        int arity = FunctorTable.Lookup(fid).Arity;
        var t = new FactRowTable { _arity = arity };
        if (arity == 0 || arity > 32) return t;
        t._byDeep = new ArgHash?[arity];
        t._byShallow = new ArgHash?[arity];
        t._wildDeep = new RowChain[arity];
        t._wildShallow = new RowChain[arity];
        t._byInner = new ArgHash?[arity];
        t._wildInner = new RowChain[arity];
        for (int i = 0; i < arity; i++)
        {
            t._wildDeep[i] = new RowChain();
            t._wildShallow[i] = new RowChain();
            t._wildInner[i] = new RowChain();
        }
        t.Grow(Math.Max(16, state.LiveCount * 2));
        t._usable = true;
        for (var e = state.FirstLive; e is not null; e = e.NextLive)
            if (!t.Append(e, first: false)) break;
        return t;
    }

    private void Grow(int capacity)
    {
        int arity = _arity;
        Array.Resize(ref _entries, capacity);
        Array.Resize(ref _died, capacity);
        Array.Resize(ref _seq, capacity);
        Array.Resize(ref _first, capacity);
        Array.Resize(ref _compound, capacity);
        Array.Resize(ref _images, capacity);
        Array.Resize(ref _open, capacity);
        Array.Resize(ref _whole, capacity);
        Array.Resize(ref _code, capacity);
        Array.Resize(ref _deep, capacity * arity);
        Array.Resize(ref _shallow, capacity * arity);
        if (_inner.Length != 0) Array.Resize(ref _inner, capacity * arity);
        Array.Resize(ref _all.Next, capacity);
        for (int i = 0; i < arity; i++)
        {
            Array.Resize(ref _wildDeep[i].Next, capacity);
            Array.Resize(ref _wildShallow[i].Next, capacity);
            if (_inner.Length != 0) Array.Resize(ref _wildInner[i].Next, capacity);
        }
    }

    /// <summary>The entry's clause as a row, last in clause order or, with
    /// <paramref name="first"/>, first. A fact read from source whose
    /// arguments are not all atoms and integers needs the heap to be laid
    /// on: its row, and the rows after it, take their place at the
    /// predicate's next call. False when the rows do not take the clause,
    /// and the table is no longer the chain's.</summary>
    public bool Append(DynChainEntry e, bool first)
    {
        if (!_usable) return false;
        int row = _count;
        if (row == _died.Length) Grow(row * 2);
        _entries[row] = e;
        _died[row] = long.MaxValue;
        _first[row] = first;
        e.RowIndex = row;
        e.RowOwner = this;
        _count = row + 1;
        Image?.Touch(ImageState!);
        if (_entered != row) return true;
        switch (Lay(row, null))
        {
            case Laid.Row:
                Enter(row);
                _entered = row + 1;
                return true;
            case Laid.NeedsHeap:
                return true;
            default:
                return _usable = false;
        }
    }

    // The rows waiting for a heap take their place; false when one is no
    // row, and the table is no longer the chain's.
    private bool EnterWaiting(Activation engine)
    {
        while (_entered < _count)
        {
            if (Lay(_entered, engine) != Laid.Row) return _usable = false;
            Enter(_entered++);
        }
        return true;
    }

    private enum Laid { Row, NeedsHeap, No }

    // The row's keys and what it is unified from.
    private Laid Lay(int row, Activation? engine)
    {
        var clause = _entries[row].Clause;
        int arity = _arity;
        if (clause.Kind != ClauseKind.Fact)
            return clause.Term is CompoundTerm { Functor: ":-", Args: [CompoundTerm ruleHead, _] }
                && LayCode(row, ruleHead) ? Laid.Row : Laid.No;
        TermImage? image = clause.HeadImage;
        if (image is null)
        {
            if (clause.Term is not CompoundTerm head || head.Args.Length != arity) return Laid.No;
            if (LayAtoms(row, head)) return Laid.Row;
            if (!SourceImages.TryGetValue(clause, out image))
            {
                if (engine is null) return Laid.NeedsHeap;
                image = TermImageCopier.FromHeap(engine, Materializer.MaterializeAsCell(engine, head));
                // A fact no image carries (a big integer, a rational): its
                // clause answers, as a rule's does.
                if (image is null) return LayCode(row, head) ? Laid.Row : Laid.No;
                SourceImages.AddOrUpdate(clause, image);
            }
        }
        var cells = image.Cells;
        uint compound = 0;
        bool open = false, whole = false, plain = true;
        if (_inner.Length == 0)
            for (int i = 0; i < arity; i++)
                if (cells[i + 1].Tag is not (Tag.Atom or Tag.Int)) { OpenInner(row); break; }
        for (int i = 0; i < arity; i++)
        {
            Cell ic = cells[i + 1];
            int at = row * arity + i;
            if (ic.Tag is Tag.Atom or Tag.Int)
            {
                _deep[at] = _shallow[at] = ic.Data;
                if (_inner.Length != 0) _inner[at] = ic.Data;
                continue;
            }
            plain = false;
            if (ic.Tag is Tag.Str or Tag.Lis)
            {
                int flags = 0;
                // The image works its blocks out the first time they are asked for.
                int root = ic.AsHeapIndex;
                long h = HashImage(cells, image.BlockArities, ic, ref flags, 0, root, image.BlockEnd(root));
                _deep[at] = (flags & Unhashable) != 0 ? NoKey : CompoundKey(h);
                _shallow[at] = ic.Tag == Tag.Str ? cells[root].Data : ListKey;
                _inner[at] = InnerKeyOf(cells, _shallow[at], cells[ic.Tag == Tag.Str ? root + 1 : root]);
                if ((flags & (HasVariable | HasString)) != 0) open = true;
                if ((flags & Scattered) != 0) whole = true;
                compound |= 1u << i;
            }
            else if (ic.Tag == Tag.Ref)
            {
                // A variable, a float or a string.
                _deep[at] = _shallow[at] = _inner[at] = NoKey;
                open = true;
                Cell t = cells[ic.AsHeapIndex];
                if (t.Tag == Tag.Pstr && !IsOneBlock(cells, ic.AsHeapIndex, t)) whole = true;
            }
            else return Laid.No;
        }
        _compound[row] = compound;
        _images[row] = plain ? null : image;
        _open[row] = open;
        _whole[row] = whole;
        _code[row] = false;
        if (!plain) _atomic = false;
        return Laid.Row;
    }

    // A fact from source whose arguments are all atoms and integers: its
    // cells are its keys, and it needs no image.
    private bool LayAtoms(int row, CompoundTerm head)
    {
        int arity = _arity;
        for (int i = 0; i < arity; i++)
        {
            long key;
            switch (head.Args[i])
            {
                case AtomTerm a:
                    key = Cell.Atom(AtomTable.Intern(a.Name).Id).Data;
                    break;
                case IntTerm n when n.Value >= Cell.MinInt60 && n.Value <= Cell.MaxInt60:
                    key = Cell.Int(n.Value).Data;
                    break;
                default:
                    return false;
            }
            _deep[row * arity + i] = _shallow[row * arity + i] = key;
            if (_inner.Length != 0) _inner[row * arity + i] = key;
        }
        _compound[row] = 0;
        _images[row] = null;
        _open[row] = false;
        _whole[row] = false;
        _code[row] = false;
        return true;
    }

    // A clause that answers as its code, one with a body or a fact no image
    // carries: the keys its head gives each argument. An atom or an integer
    // keys it whole; a structure or a list by its functor alone; anything
    // else not at all.
    private bool LayCode(int row, CompoundTerm head)
    {
        if (head.Args.Length != _arity) return false;
        int arity = _arity;
        OpenInner(row);
        for (int i = 0; i < arity; i++)
        {
            int at = row * arity + i;
            switch (head.Args[i])
            {
                case AtomTerm a:
                    _deep[at] = _shallow[at] = _inner[at] = Cell.Atom(AtomTable.Intern(a.Name).Id).Data;
                    break;
                case IntTerm n when n.Value >= Cell.MinInt60 && n.Value <= Cell.MaxInt60:
                    _deep[at] = _shallow[at] = _inner[at] = Cell.Int(n.Value).Data;
                    break;
                case CompoundTerm { Functor: ".", Args.Length: 2 } l:
                    _deep[at] = NoKey;
                    _shallow[at] = ListKey;
                    _inner[at] = InnerKeyOf(ListKey, l.Args[0]);
                    break;
                case CompoundTerm c:
                    _deep[at] = NoKey;
                    _shallow[at] = Cell.Functor(FunctorTable.Intern(AtomTable.Intern(c.Functor).Id, c.Args.Length)).Data;
                    _inner[at] = c.Args.Length == 0 ? _shallow[at] : InnerKeyOf(_shallow[at], c.Args[0]);
                    break;
                default:
                    _deep[at] = _shallow[at] = _inner[at] = NoKey;
                    break;
            }
        }
        _compound[row] = 0;
        _images[row] = null;
        _open[row] = false;
        _whole[row] = false;
        _code[row] = true;
        _atomic = false;
        return true;
    }

    // The inner key of a clause head's argument from its first argument.
    private static long InnerKeyOf(long functor, Term first) => first switch
    {
        AtomTerm a => InnerKey(functor, Cell.Atom(AtomTable.Intern(a.Name).Id).Data),
        IntTerm n when n.Value >= Cell.MinInt60 && n.Value <= Cell.MaxInt60 => InnerKey(functor, Cell.Int(n.Value).Data),
        VarTerm => NoKey,
        _ => functor,
    };

    // The row takes its place in clause order: among all, in each hash
    // already built, and among the rows with no key of the arguments it has
    // none for. A row retracted while it waited takes its place dead.
    private void Enter(int row)
    {
        int arity = _arity;
        bool first = _first[row], code = _code[row], live = _died[row] == long.MaxValue;
        _seq[row] = first ? --_firstSeq : ++_lastSeq;
        _all.Add(row, first);
        if (live)
        {
            _live++;
            if (code) { _codeRows++; if (KeysNothing(row)) _anyCall++; }
        }
        // A hash with no room for the row is built again at its next use.
        for (int i = 0; i < arity; i++)
        {
            long d = _deep[row * arity + i], sh = _shallow[row * arity + i];
            if (d == NoKey) EnterWild(_wildDeep[i], row, first, code, live);
            else if (_byDeep[i] is { } hd)
            {
                if (!hd.Add(d, row, code, first)) _byDeep[i] = null;
                else if (!live) hd.Drop(d, code);
            }
            if (sh == NoKey) EnterWild(_wildShallow[i], row, first, code, live);
            else if (_byShallow[i] is { } hs)
            {
                if (!hs.Add(sh, row, code, first)) _byShallow[i] = null;
                else if (!live) hs.Drop(sh, code);
            }
            if (_inner.Length == 0) continue;
            long inner = _inner[row * arity + i];
            if (inner == NoKey) EnterWild(_wildInner[i], row, first, code, live);
            else if (_byInner[i] is { } hi)
            {
                if (!hi.Add(inner, row, code, first)) _byInner[i] = null;
                else if (!live) hi.Drop(inner, code);
            }
        }
    }

    private bool KeysNothing(int row)
    {
        int arity = _arity;
        for (int i = 0; i < arity; i++)
            if (_shallow[row * arity + i] != NoKey) return false;
        return true;
    }

    private static void EnterWild(RowChain chain, int row, bool first, bool code, bool live)
    {
        chain.Add(row, first);
        if (!live) return;
        chain.Count++;
        if (code) chain.Code++;
    }

    /// <summary>The entry's row retracted at <paramref name="died"/>; false
    /// when the dead rows outnumber the live ones, and the table is to be
    /// built again. The calls in flight go on in this one.</summary>
    public bool Retire(DynChainEntry e, long died)
    {
        Image?.Touch(ImageState!);
        if (!_usable) return false;
        if (!ReferenceEquals(e.RowOwner, this) || died == long.MaxValue) return false;
        int row = e.RowIndex;
        if (_died[row] != long.MaxValue) return true;
        _died[row] = died;
        _dead++;
        if (row < _entered)
        {
            bool code = _code[row];
            _live--;
            if (code) { _codeRows--; if (KeysNothing(row)) _anyCall--; }
            int arity = _arity;
            for (int i = 0; i < arity; i++)
            {
                long d = _deep[row * arity + i], sh = _shallow[row * arity + i];
                if (d != NoKey) _byDeep[i]?.Drop(d, code);
                else { _wildDeep[i].Count--; if (code) _wildDeep[i].Code--; }
                if (sh != NoKey) _byShallow[i]?.Drop(sh, code);
                else { _wildShallow[i].Count--; if (code) _wildShallow[i].Code--; }
                if (_inner.Length == 0) continue;
                long inner = _inner[row * arity + i];
                if (inner != NoKey) _byInner[i]?.Drop(inner, code);
                else { _wildInner[i].Count--; if (code) _wildInner[i].Code--; }
            }
        }
        return _dead <= 32 || _dead * 2 <= _count;
    }

    // Built in clause order, over the rows entered so far.
    private ArgHash HashOf(long[] keys, ArgHash?[] into, int arg)
    {
        int size = 16, bits = 4;
        while (size < _entered * 4) { size <<= 1; bits++; }
        var h = new ArgHash
        {
            Keys = new long[size], Head = new int[size], Tail = new int[size], Rows = new int[size],
            Code = new int[size], Next = new int[_died.Length],
            Shift = 64 - bits,
        };
        Array.Fill(h.Head, -1);
        for (int row = _all.Head; row >= 0; row = _all.Next[row])
        {
            long key = keys[row * _arity + arg];
            if (key == NoKey) continue;
            h.Add(key, row, _code[row], first: false);
            if (_died[row] != long.MaxValue) h.Drop(key, _code[row]);
        }
        Image?.Touch(ImageState!);
        return into[arg] = h;
    }

    /// <summary>Whether a module answers calls of the table itself: no row
    /// waits for its place. In a table with other rows than of atoms and
    /// integers a module reads the rows it can, and leaves a call that
    /// comes to another to the host (ADR-054, fact tables amendment).</summary>
    internal bool InModule
    {
        get
        {
            if (!_usable || _entered != _count) return false;
            if (!_atomic) ReadByModules();
            return true;
        }
    }

    // What a module reads of a table with structures or floats, for the
    // image alone and filled when it is asked for: the cells of each such
    // row's image, relocated into one array; by row and argument the cell
    // a variable takes, the argument's own or the root of its term there,
    // and where that term's block ends.
    private long[] _terms = Array.Empty<long>();
    private long[] _values = Array.Empty<long>();
    private int[] _ends = Array.Empty<int>();
    private int[] _reads = Array.Empty<int>();          // by row: a module reads it
    private int _termCells, _valued, _unread, _openRead;

    internal bool Structured => !_atomic;
    internal long[] Values => _values;
    internal int[] Ends => _ends;
    internal long[] Terms => _terms;
    internal int TermCells => _termCells;
    internal int[] Reads => _reads;
    /// <summary>Whether some row is one no module reads, or one with a
    /// variable: a call's rows are then taken one at a time in clause
    /// order, those with no key in its argument among them.</summary>
    internal bool Mixed => _unread != 0 || _openRead != 0;
    /// <summary>Whether a module reads every row of the table: none is the
    /// host's alone.</summary>
    internal bool EveryRowInModule => InModule && _unread == 0;
    internal long[] Sequence => _seq;

    // A row is read by a module when its terms are of atoms, integers,
    // floats, strings and variables, each variable once in the head: not
    // a clause's. What a module is told of it (WasmAbi.FactFlags): that it
    // reads it (1); that it has a string (2), which a module reads for a
    // call that compares none; and that it is copied whole (4), with where
    // its image starts above those bits, when an argument's term is not
    // one block of its own. A row is looked at once.
    private void ReadByModules()
    {
        int arity = _arity;
        if (_values.Length != _deep.Length)
        {
            Array.Resize(ref _values, _deep.Length);
            Array.Resize(ref _ends, _deep.Length);
            Array.Resize(ref _reads, _died.Length);
        }
        for (; _valued < _count; _valued++)
        {
            int row = _valued, at = row * arity;
            _reads[row] = 0;
            var image = _images[row];
            bool open = false, text = false, whole = _whole[row];
            if (_code[row] || (image is not null && !ReadsHead(image, arity, out open, out text)))
            {
                _unread++;
                continue;
            }
            _reads[row] = text ? 3 : 1;
            if (open || whole) _openRead++;
            if (image is null)
            {
                Array.Copy(_deep, at, _values, at, arity);
                continue;
            }
            int length = image.Length, home = _termCells;
            if (home + length > _terms.Length)
                Array.Resize(ref _terms, Math.Max(256, Math.Max(_terms.Length * 2, home + length)));
            image.CopyTo(_terms, home);
            _termCells = home + length;
            if (whole) _reads[row] |= 4 | (home << 3);
            var cells = image.Cells;
            for (int i = 0; i < arity; i++)
            {
                Cell ic = cells[i + 1];
                Cell named = ic.Tag == Tag.Ref ? cells[ic.AsHeapIndex] : default;
                // A variable: no value, which takes any term of a call.
                if (ic.Tag == Tag.Ref && named.Tag == Tag.Ref)
                {
                    _values[at + i] = 0;
                    _ends[at + i] = 0;
                    continue;
                }
                _values[at + i] = _terms[home + i + 1];
                _ends[at + i] = ic.Tag switch
                {
                    // Copied whole: every term of the row ends where its image does.
                    Tag.Str or Tag.Lis or Tag.Ref when whole => home + length,
                    Tag.Str or Tag.Lis => home + image.BlockEnd(ic.AsHeapIndex),
                    Tag.Ref when named.Tag == Tag.Pstr => home + TermImage.PstrBlockEnd(ic.AsHeapIndex, named),
                    Tag.Ref => home + ic.AsHeapIndex + 2,       // a float's two cells
                    _ => 0,
                };
            }
        }
    }

    /// <summary>The rows with no key in an argument, of the whole term or
    /// of none at all: the first in clause order, each one's next, and how
    /// many are live.</summary>
    // `kind`: 0 the hash by the whole term, 1 by the functor,
    // WasmAbi.FactInnerKind by the functor and the first argument.
    internal void WildOfArgument(int arg, int kind, out int head, out int[] next, out int count)
    {
        var wild = (kind == 0 ? _wildDeep : kind == 1 ? _wildShallow : _wildInner)[arg];
        (head, next, count) = (wild.Head, wild.Next, wild.Count);
    }

    // Whether a module reads a head: no variable twice, and no term deeper
    // than MaxDepth, which the comparison follows. A part of the head may
    // be reached twice (two arguments share it): a variable in such a part
    // is one variable twice. A variable and a string are behind a REF cell,
    // as a float is; a string's tail is a cell of the head like another.
    // `open` when it has a variable or a string, which key nothing, and
    // `text` when a string.
    private static bool ReadsHead(TermImage image, int arity, out bool open, out bool text)
    {
        int n = image.Cells.Length;
        var walk = new HeadWalk
        {
            Cells = image.Cells, Arities = image.BlockArities,
            Height = new int[n], Holds = new bool[n], Met = new bool[n],
            At = new int[16], Done = new int[16], High = new int[16], Found = new bool[16],
        };
        Array.Fill(walk.Height, -1);
        bool reads = walk.Run(arity);
        open = walk.Open;
        text = walk.Text;
        return reads;
    }

    private ref struct HeadWalk
    {
        public ReadOnlySpan<Cell> Cells;
        public ReadOnlySpan<int> Arities;
        // By block start: its height once walked, -1 before and -2 while it
        // is; whether it holds a variable; and the variables met.
        public int[] Height;
        public bool[] Holds, Met;
        // The blocks being walked: where each starts, how many of its cells
        // are done, its height so far and whether a variable was found.
        public int[] At, Done, High;
        public bool[] Found;
        public bool Open, Text;
        private int _top, _h;
        private bool _v;

        public bool Run(int arity)
        {
            int deepest = 0;
            for (int i = 1; i <= arity; i++)
            {
                if (Look(Cells[i]) == -1) return false;
                while (_top > 0)
                {
                    int q = At[_top - 1];
                    Cell block = Cells[q];
                    // A structure's arguments, a list's two cells, a string's tail.
                    bool list = block.Tag != Tag.Functor && block.Tag != Tag.Pstr;
                    int count = block.Tag == Tag.Pstr ? 1 : list ? 2 : Arities[q];
                    if (Done[_top - 1] == count)
                    {
                        Height[q] = _h = High[_top - 1];
                        Holds[q] = _v = Found[_top - 1];
                        if (--_top > 0) Merge();
                        continue;
                    }
                    int k = Done[_top - 1]++;
                    int child = block.Tag == Tag.Pstr ? TermImage.PstrBlockEnd(q, block) - 1 : list ? q + k : q + 1 + k;
                    int looked = Look(Cells[child]);
                    if (looked == -1) return false;
                    if (looked == 1) Merge();
                }
                if (_h > deepest) deepest = _h;
            }
            return deepest <= MaxDepth;
        }

        // The cell's height and whether it holds a variable (1); or its
        // block entered (0); or a head no module reads (-1).
        private int Look(Cell x)
        {
            _h = 0;
            _v = false;
            int q;
            switch (x.Tag)
            {
                case Tag.Atom:
                case Tag.Int:
                    return 1;
                case Tag.Str:
                case Tag.Lis:
                    q = x.AsHeapIndex;
                    break;
                case Tag.Ref:
                    q = x.AsHeapIndex;
                    Tag named = Cells[q].Tag;
                    if (named == Tag.Float) return 1;
                    if (named == Tag.Pstr) { Open = Text = true; break; }
                    if (named != Tag.Ref || Met[q]) return -1;
                    Met[q] = true;
                    Open = _v = true;
                    return 1;
                default:
                    return -1;
            }
            if (Height[q] == -2) return -1;
            if (Height[q] >= 0)
            {
                if (Holds[q]) return -1;
                _h = Height[q];
                return 1;
            }
            if (_top == At.Length)
            {
                Array.Resize(ref At, _top * 2);
                Array.Resize(ref Done, _top * 2);
                Array.Resize(ref High, _top * 2);
                Array.Resize(ref Found, _top * 2);
            }
            Height[q] = -2;
            At[_top] = q;
            Done[_top] = 0;
            High[_top] = 0;
            Found[_top++] = false;
            return 0;
        }

        // The cell just done, into the block it is of: a level deeper, but
        // for a list's tail and a string's, which go on at the same level.
        private void Merge()
        {
            Cell block = Cells[At[_top - 1]];
            bool level = block.Tag == Tag.Functor || (block.Tag != Tag.Pstr && Done[_top - 1] == 1);
            int up = level ? _h + 1 : _h;
            if (up > High[_top - 1]) High[_top - 1] = up;
            if (_v) Found[_top - 1] = true;
        }
    }

    internal int Arity => _arity;
    internal int RowCount => _count;
    internal int FirstRow => _all.Head;
    internal long[] Cells => _deep;
    internal long[] Died => _died;
    internal int[] NextRows => _all.Next;

    /// <summary>The address of each row's chain instruction, where a choice
    /// point resumes its clause. An entry's address is its own for good, so
    /// only the rows added since the last time are looked at.</summary>
    internal int[] EntryAddresses()
    {
        if (_entryAddr.Length != _died.Length) Array.Resize(ref _entryAddr, _died.Length);
        for (; _addressed < _count; _addressed++) _entryAddr[_addressed] = _entries[_addressed].EntryAddr;
        return _entryAddr;
    }

    /// <summary>The hash of the rows by an argument, by the whole term or
    /// by its functor, when it is built.</summary>
    internal bool HashOfArgument(int arg, int kind, out long[] keys, out int[] head, out int[] rows, out int[] next, out int shift)
    {
        if ((kind == 0 ? _byDeep : kind == 1 ? _byShallow : _byInner)[arg] is { } h)
        {
            (keys, head, rows, next, shift) = (h.Keys, h.Head, h.Rows, h.Next, h.Shift);
            return true;
        }
        (keys, head, rows, next, shift) = (Array.Empty<long>(), Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(), 0);
        return false;
    }

    // What a call asks of the rows: the arguments keyed by the whole term,
    // keyed by the functor alone, bound to a structure or a list, bound to
    // what keys nothing (a float, a string), and still to unify with the
    // row; and where it is among its candidates, which are the rows of the
    // chosen argument's key and that argument's rows with no key, in clause
    // order, or every row when no argument is keyed.
    internal struct Probe
    {
        public uint Whole, Functor, Inner, Structured, Unkeyed, Unify;
        public object? Index;       // the chosen argument's hash
        public object? Wild;        // and its rows with no key
        public int ChainRow, WildRow;
        public bool Every;
        public int Limit;           // the rows the table had when the call began
        public long View;           // the generation the call began at
    }

    /// <summary>A solution of the call, its arguments unified with the row:
    /// with another row left, a choice point that comes back for it. 1
    /// answered, 0 no clause, -1 a call the rows do not take: the table is
    /// not of clauses they hold, or the first clause the call may match is
    /// answered by its code.
    ///
    /// <para>A call with a clause with a body among its candidates is
    /// answered from its first row, and the rest of its candidates are the
    /// chain's: the choice point it leaves is at the chain entry of the
    /// second, as dispatch-time selection leaves it (ADR-041).</para></summary>
    public int Call(Activation engine)
    {
        if (!_usable || !EnterWaiting(engine)) return -1;
        if (_count == 0) return 0;
        // Every clause has a body, or the first one may match any call.
        if (_codeRows != 0 && (_codeRows == _live || LeadsWithAnyCall())) return -1;
        return Answer(engine);
    }

    // Apart from Call: its frame is not paid for by a call turned away.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private int Answer(Activation engine)
    {
        int arity = _arity;
        Span<long> key = stackalloc long[arity];
        var probe = new Probe { Limit = _count, View = engine.DbGenerationBox is { } box ? box.Value : long.MaxValue - 1 };
        if (_atomic)
        {
            int some = ClassifyAtomic(engine, key, ref probe);
            if (some <= 0) return some;
            int row = NextMatch(engine, key, ref probe, test: false);
            if (row < 0) return 0;
            int after = NextMatch(engine, key, ref probe, test: false);
            if (engine.ImmediateView) ArmLive(engine, in probe, key, row, after);
            else if (after >= 0) Arm(engine, in probe, key, after);
            return UnifyRow(engine, in probe, row, tested: true) ? 1 : 0;
        }
        int any = Classify(engine, key, ref probe);
        if (any <= 0) return any;
        // By their keys alone first: a call with one candidate unifies with
        // it and is done, with no test of it before.
        Probe start = probe;
        int first = NextMatch(engine, key, ref probe, test: false);
        if (first < 0) return 0;
        if (_code[first]) return -1;
        if (engine.ImmediateView) return AnswerLive(engine, key, ref probe, in start, first);
        int second = NextMatch(engine, key, ref probe, test: false);
        if (second < 0) return UnifyRow(engine, in probe, first, tested: false) ? 1 : 0;
        if (_codeRows != 0)
        {
            // The second candidate is past the chain's head, so its chain
            // instruction is a retry_me_else: resumed there, it moves this
            // choice point on.
            engine.CurrentViewGen = probe.View;
            engine.PushChoicePoint(arity, _entries[second].EntryAddr);
            return UnifyRow(engine, in probe, first, tested: false) ? 1 : 0;
        }
        // Several rows: each is tested, binding nothing, before it is the
        // call's next.
        probe = start;
        first = NextMatch(engine, key, ref probe, test: true);
        if (first < 0) return 0;
        second = NextMatch(engine, key, ref probe, test: true);
        if (second >= 0) Arm(engine, in probe, key, second);
        return UnifyRow(engine, in probe, first, tested: true) ? 1 : 0;
    }

    // ADR-015, under arity_compat. Whether the call leaves a choice point is
    // the chain's rule and not the table's: one stays when a later clause can
    // match the call's first argument, whatever the other arguments say, and
    // the clause is fixed as the call enters this one. With a clause with a
    // body in the table the choice point is on the chain at that clause;
    // with facts alone it is a cursor over the rows, which a change to the
    // predicate moves onto the chain there (MoveCallsToChain).
    private int AnswerLive(Activation engine, ReadOnlySpan<long> key, ref Probe probe, in Probe start, int first)
    {
        if (_codeRows != 0)
        {
            if (FixedNext(engine, first) is { } rest)
            {
                engine.CurrentViewGen = Cell.PayloadMask;
                engine.PushChoicePoint(_arity, rest.EntryAddr);
            }
            return UnifyRow(engine, in probe, first, tested: false) ? 1 : 0;
        }
        probe = start;
        first = NextMatch(engine, key, ref probe, test: true);
        if (first < 0) return 0;
        int second = NextMatch(engine, key, ref probe, test: true);
        ArmLive(engine, in probe, key, first, second);
        return UnifyRow(engine, in probe, first, tested: true) ? 1 : 0;
    }

    // The clause a call under arity_compat tries after the one of `row`: the
    // next live one that can match the call's first argument, as the chain's
    // selection names it (DynChainState.NextCandidate). Asked before the row
    // is unified, with the first argument as the call has it.
    private DynChainEntry? FixedNext(Activation engine, int row)
    {
        var entry = _entries[row];
        if (entry.Owner is not { } chain || engine.CurrentProgram is not { } prog) return entry.NextLive;
        Cell a0 = engine.GetRegister(0);
        if (a0.Tag == Tag.Ref) a0 = engine.GetHeap(engine.Deref(a0.AsHeapIndex));
        if (a0.Tag == Tag.Ref || DynFirstArgKey.OfCall(engine, a0) is not { } callKey) return entry.NextLive;
        return chain.NextCandidate(callKey, entry, Cell.PayloadMask, prog);
    }

    private void ArmLive(Activation engine, in Probe probe, ReadOnlySpan<long> key, int row, int next)
    {
        if (FixedNext(engine, row) is not { } fixedNext) return;
        var cursor = new RowCursor(this, probe, key.ToArray(), next, engine.BuiltinReturnPc) { Fixed = fixedNext };
        engine.ArmBuiltinChoicePoint(cursor.Resume, _arity, more: true, isResume: false);
        _tookLive = true;
    }

    private void Arm(Activation engine, in Probe probe, ReadOnlySpan<long> key, int next)
    {
        var cursor = new RowCursor(this, probe, key.ToArray(), next, engine.BuiltinReturnPc);
        engine.ArmBuiltinChoicePoint(cursor.Resume, _arity, more: true, isResume: false);
    }

    // The first clause in clause order is one with a body that may match
    // any call: no call has a row before it.
    private bool LeadsWithAnyCall()
    {
        if (_anyCall == 0) return false;
        for (int row = _all.Head; row >= 0; row = _all.Next[row])
        {
            if (_died[row] != long.MaxValue) continue;
            return _code[row] && KeysNothing(row);
        }
        return false;
    }

    /// <summary>A call's place among its candidates: the choice point a call
    /// with more than one leaves comes back through <see cref="Resume"/>.</summary>
    internal sealed class RowCursor : IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly FactRowTable _table;
        private Probe _probe;
        private readonly long[] _key;
        private readonly int _returnPc;
        private int _next;
        public readonly Func<Activation, int, bool> Resume;

        internal RowCursor(FactRowTable table, in Probe probe, long[] key, int next, int returnPc)
        {
            _table = table;
            _probe = probe;
            _key = key;
            _next = next;
            _returnPc = returnPc;
            Resume = Step;
        }

        /// <summary>The clause the call tries next: for a host that moves a
        /// call in flight onto the chain.</summary>
        internal DynChainEntry NextClause => _table._entries[_next];

        /// <summary>Under arity_compat (ADR-015), the clause the call had
        /// fixed as its next when it entered the row it is in; null for a
        /// call under the logical view.</summary>
        internal DynChainEntry? Fixed;

        private bool Step(Activation engine, int _)
        {
            if (Fixed is not null) return StepLive(engine);
            int row = _next;
            _next = _table.NextMatch(engine, _key, ref _probe, test: true);
            engine.ArmBuiltinChoicePoint(Resume, _table._arity, more: _next >= 0, isResume: true);
            if (!_table.UnifyRow(engine, in _probe, row, tested: true)) return false;
            engine.ResumeAtReturnPc(_returnPc);
            return true;
        }

        // The predicate has not changed since the call took its last row,
        // or the call would be on the chain: the row the table looked ahead
        // to is its next, and with none the choice point was the chain's
        // rule alone.
        private bool StepLive(Activation engine)
        {
            int row = _next;
            if (row < 0)
            {
                engine.ArmBuiltinChoicePoint(Resume, _table._arity, more: false, isResume: true);
                return false;
            }
            _next = _table.NextMatch(engine, _key, ref _probe, test: true);
            var fixedNext = _table.FixedNext(engine, row);
            engine.ArmBuiltinChoicePoint(Resume, _table._arity, more: fixedNext is not null, isResume: true);
            if (fixedNext is not null) Fixed = fixedNext;
            if (!_table.UnifyRow(engine, in _probe, row, tested: true)) return false;
            engine.ResumeAtReturnPc(_returnPc);
            return true;
        }
    }

    /// <summary>ADR-015: for the choice point of a call under arity_compat
    /// that retries through <paramref name="retry"/> over a fact table, the
    /// clause it had fixed as its next; null for any other.</summary>
    internal static DynChainEntry? FixedNextOf(Delegate? retry)
        => retry?.Target is RowCursor cursor ? cursor.Fixed : null;

    /// <summary>The clause the call whose choice point retries through
    /// <paramref name="retry"/> tries next; null when the choice point is
    /// not a table's.</summary>
    internal static DynChainEntry? NextClauseOf(Delegate? retry)
        => retry?.Target is RowCursor cursor ? cursor.NextClause : null;

    // The next of the call's candidates in clause order, -1 for none.
    private int NextCandidate(ref Probe probe)
    {
        int a = probe.ChainRow;
        if (probe.Every)
        {
            if (a >= 0) probe.ChainRow = _all.Next[a];
            return a;
        }
        int b = probe.WildRow;
        if (a < 0 && b < 0) return -1;
        if (b < 0 || (a >= 0 && _seq[a] < _seq[b]))
        {
            probe.ChainRow = ((ArgHash)probe.Index!).Next[a];
            return a;
        }
        probe.WildRow = ((RowChain)probe.Wild!).Next[b];
        return b;
    }

    // A table of atoms and integers: an argument bound to anything else
    // matches no row. 1 with candidates, 0 when no row can match.
    private int ClassifyAtomic(Activation engine, Span<long> key, ref Probe probe)
    {
        int bestRows = int.MaxValue;
        probe.ChainRow = -1;
        probe.WildRow = -1;
        for (int i = 0; i < _arity; i++)
        {
            Cell c = engine.GetRegister(i);
            if (c.Tag == Tag.Ref) c = engine.GetHeap(engine.Deref(c.AsHeapIndex));
            if (c.Tag is Tag.Ref or Tag.AttVar) { probe.Unify |= 1u << i; continue; }
            if (c.Tag is not (Tag.Atom or Tag.Int)) return 0;
            key[i] = c.Data;
            probe.Whole |= 1u << i;
            var h = _byDeep[i] ?? HashOf(_deep, _byDeep, i);
            int slot = h.Find(c.Data);
            if (slot < 0) return 0;
            if (h.Rows[slot] < bestRows) { probe.Index = h; probe.ChainRow = h.Head[slot]; bestRows = h.Rows[slot]; }
        }
        if (probe.Index is null) { probe.Every = true; probe.ChainRow = _all.Head; }
        return 1;
    }

    private int Classify(Activation engine, Span<long> key, ref Probe probe)
    {
        int bestRows = int.MaxValue;
        probe.ChainRow = -1;
        probe.WildRow = -1;
        bool keyed = false;
        for (int i = 0; i < _arity; i++)
        {
            uint bit = 1u << i;
            Cell c = engine.GetRegister(i);
            if (c.Tag == Tag.Ref) c = engine.GetHeap(engine.Deref(c.AsHeapIndex));
            // One argument has brought the candidates down to a row: the
            // others are compared with it, and no hash is asked for them.
            bool pick = bestRows > 1;
            ArgHash h;
            RowChain wild;
            switch (c.Tag)
            {
                case Tag.Ref:
                case Tag.AttVar:
                    probe.Unify |= bit;
                    continue;
                case Tag.Atom:
                case Tag.Int:
                    key[i] = c.Data;
                    probe.Whole |= bit;
                    if (!pick) continue;
                    h = _byDeep[i] ?? HashOf(_deep, _byDeep, i);
                    wild = _wildDeep[i];
                    break;
                case Tag.Str:
                case Tag.Lis:
                {
                    probe.Structured |= bit;
                    if (!pick) { probe.Unify |= bit; continue; }
                    bool ground = true;
                    long hash = HashHeap(engine, c, ref ground, 0);
                    if (ground)
                    {
                        key[i] = CompoundKey(hash);
                        probe.Whole |= bit;
                        h = _byDeep[i] ?? HashOf(_deep, _byDeep, i);
                        wild = _wildDeep[i];
                    }
                    else
                    {
                        long functor = c.Tag == Tag.Str ? engine.GetHeap(c.AsHeapIndex).Data : ListKey;
                        probe.Unify |= bit;
                        // By the functor and the first argument when that is
                        // an atom or an integer, by the functor alone when
                        // it is not.
                        Cell first = engine.GetHeap(c.Tag == Tag.Str ? c.AsHeapIndex + 1 : c.AsHeapIndex);
                        if (first.Tag == Tag.Ref) first = engine.GetHeap(engine.Deref(first.AsHeapIndex));
                        if (_inner.Length != 0 && first.Tag is Tag.Atom or Tag.Int)
                        {
                            key[i] = InnerKey(functor, first.Data);
                            probe.Inner |= bit;
                            h = _byInner[i] ?? HashOf(_inner, _byInner, i);
                            wild = _wildInner[i];
                        }
                        else
                        {
                            key[i] = functor;
                            probe.Functor |= bit;
                            h = _byShallow[i] ?? HashOf(_shallow, _byShallow, i);
                            wild = _wildShallow[i];
                        }
                    }
                    break;
                }
                default:
                    probe.Unkeyed |= bit;
                    continue;
            }
            int slot = h.Find(key[i]);
            int rows = (slot >= 0 ? h.Rows[slot] : 0) + wild.Count;
            if (rows == 0) return 0;
            if (rows < bestRows)
            {
                probe.Index = h;
                probe.ChainRow = slot >= 0 ? h.Head[slot] : -1;
                probe.Wild = wild;
                probe.WildRow = wild.Head;
                bestRows = rows;
                keyed = true;
            }
        }
        if (!keyed) { probe.Every = true; probe.ChainRow = _all.Head; }
        return 1;
    }

    // The next candidate the call sees whose keys are the call's; with
    // `test`, one that is a row whose structures the call's may unify
    // with, compared binding nothing. -1 for none.
    private int NextMatch(Activation engine, ReadOnlySpan<long> key, ref Probe probe, bool test)
    {
        int arity = _arity;
        long[] deep = _deep, gone = _died;
        if (_atomic)
        {
            uint whole = probe.Whole;
            while (true)
            {
                int row = NextCandidate(ref probe);
                if (row < 0) return -1;
                if (row >= probe.Limit || gone[row] <= probe.View) continue;
                int at = row * arity;
                bool matches = true;
                for (int i = 0; i < arity; i++)
                    if ((whole & (1u << i)) != 0 && deep[at + i] != key[i]) { matches = false; break; }
                if (matches) return row;
            }
        }
        long[] shallow = _shallow;
        while (true)
        {
            int row = NextCandidate(ref probe);
            if (row < 0) return -1;
            if (row >= probe.Limit || gone[row] <= probe.View) continue;
            int at = row * arity;
            uint rowCompound = _compound[row];
            bool matches = true;
            for (int i = 0; i < arity && matches; i++)
            {
                uint bit = 1u << i;
                if ((probe.Whole & bit) != 0)
                {
                    long d = deep[at + i];
                    // No key: a variable takes anything; a structure with a
                    // variable in it takes no atom.
                    matches = d == key[i]
                        || (d == NoKey && ((rowCompound & bit) == 0 || (probe.Structured & bit) != 0));
                }
                else if ((probe.Functor & bit) != 0)
                {
                    long sh = shallow[at + i];
                    matches = sh == key[i] || sh == NoKey;
                }
                else if ((probe.Inner & bit) != 0)
                {
                    long inner = _inner[at + i];
                    matches = inner == key[i] || inner == NoKey;
                }
            }
            if (!matches) continue;
            if (!test) return row;
            if (_code[row]) continue;
            var image = _images[row];
            // A hash is not the term.
            if ((probe.Structured & rowCompound) != 0)
            {
                var cells = image!.Cells;
                var arities = image.BlockArities;
                for (int i = 0; i < arity && matches; i++)
                    if ((probe.Structured & rowCompound & (1u << i)) != 0)
                        matches = MayMatch(engine, cells, arities, cells[i + 1], engine.GetRegister(i), 0);
                if (!matches) continue;
            }
            // Bound to what keys nothing: unifying it with a ground
            // argument binds nothing.
            if (probe.Unkeyed != 0 && !_open[row] && !_whole[row])
                for (int i = 0; i < arity && matches; i++)
                    if ((probe.Unkeyed & (1u << i)) != 0)
                        matches = (rowCompound & (1u << i)) != 0
                            ? engine.UnifyRegisterWithImageBlock(image!, i + 1, i)
                            : engine.UnifyRegisterWithCell(i, new Cell(deep[at + i]));
            if (matches) return row;
        }
    }

    // `tested`: the row came through NextMatch's test, so only what the
    // test did not settle is left; otherwise every argument the keys did
    // not settle is unified.
    private bool UnifyRow(Activation engine, in Probe probe, int row, bool tested)
    {
        int arity = _arity, at = row * arity;
        if (_whole[row])
        {
            // A copy of the whole head, as the engine makes one of any image.
            int head = engine.BuildImage(_images[row]!).AsHeapIndex;
            for (int i = 0; i < arity; i++)
                if (!engine.UnifyRegisterWithHeapAt(i, head + 1 + i)) return false;
            return true;
        }
        // A row with variables: each is one term for the whole call.
        if (_open[row]) return engine.UnifyArgsWithOpenHead(_images[row]!, arity);
        uint unify = tested ? probe.Unify : probe.Unify | probe.Structured | probe.Unkeyed;
        if (unify == 0) return true;
        uint rowCompound = _compound[row];
        for (int i = 0; i < arity; i++)
        {
            uint bit = 1u << i;
            if ((unify & bit) == 0) continue;
            bool done = (rowCompound & bit) != 0
                ? engine.UnifyRegisterWithImageBlock(_images[row]!, i + 1, i)
                : engine.UnifyRegisterWithCell(i, new Cell(_deep[at + i]));
            if (!done) return false;
        }
        return true;
    }
}
