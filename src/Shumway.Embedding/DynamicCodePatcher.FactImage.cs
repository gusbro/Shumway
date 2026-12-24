using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>ADR-054, fact tables amendment: the fact tables of one chain
/// table as a WebAssembly module reads them. A table a module can answer
/// from has a descriptor with the addresses of its arrays, found through a
/// directory keyed by its predicate's call marker. Nothing here is read while
/// a module runs: a change moves <see cref="Version"/> and names its chain,
/// and the next staging takes that chain's table again.</summary>
internal sealed class FactTableImage : IWasmFactTables
{
    private readonly List<(int Fid, DynChainState State)> _states = new();
    // The places of chains that left their chain table, each the next
    // chain's: a consult gives every chain another, so places are reused.
    private readonly List<int> _free = new();
    private static readonly DynChainState Gone = new();
    // The chains changed since the pinned image was last brought up to date.
    private readonly List<int> _changed = new();

    private static long _versions;
    private static int _tables;

    public long Version { get; private set; } = System.Threading.Interlocked.Increment(ref _versions);

    /// <summary>The chain's table changed, or the chain has another, or none.</summary>
    internal void Touch(DynChainState state)
    {
        Version = System.Threading.Interlocked.Increment(ref _versions);
        if (state.FactImageChanged) return;
        state.FactImageChanged = true;
        _changed.Add(state.FactImageSlot);
    }

    internal void Add(int fid, DynChainState state)
    {
        if (!ReferenceEquals(state.FactImage, this))
        {
            state.FactImage = this;
            state.FactImageChanged = false;
            if (_free.Count == 0)
            {
                state.FactImageSlot = _states.Count;
                _states.Add((fid, state));
            }
            else
            {
                state.FactImageSlot = _free[^1];
                _free.RemoveAt(_free.Count - 1);
                _states[state.FactImageSlot] = (fid, state);
            }
        }
        if (state.Rows is { } rows)
        {
            (rows.Image, rows.ImageState) = (this, state);
            rows.ImageId = System.Threading.Interlocked.Increment(ref _tables);
        }
        Touch(state);
    }

    /// <summary>The chain left its chain table, which has another in its
    /// place or none: its table is no module's to read.</summary>
    internal void Forget(DynChainState state)
    {
        Touch(state);
        _states[state.FactImageSlot] = (0, Gone);
        _free.Add(state.FactImageSlot);
    }

    /// <summary>How many places the image has had chains in at once.</summary>
    internal int Places => _states.Count;

    // The table a module answers the chain's calls from, if it has one. Every
    // clause has a chain instruction of its own, as for the host's table: a
    // call with rows left rests its choice point on one.
    private static FactRowTable? Offered(DynChainState state)
        => state.SelectsByKey && state.Rows is { InModule: true } table ? table : null;

    private static int DirectoryRows(int tables)
    {
        int rows = 8;
        while (rows < tables * 2) rows <<= 1;
        return rows;
    }

    // The directory's row of a marker, as WasmPredicateCompiler's helper computes it.
    private static int Slot(int marker, int mask)
    {
        uint h = (uint)marker * 2654435761u;
        h ^= h >> 15;
        return (int)(h & (uint)mask);
    }

    private static void Enter(int[] directory, int mask, int fid, int descriptor)
    {
        int marker = Activation.EncodeResumeMarker(fid, 0);
        int slot = Slot(marker, mask);
        while (directory[slot * 2] != 0) slot = (slot + 1) & mask;
        directory[slot * 2] = marker;
        directory[slot * 2 + 1] = descriptor;
    }

    private static int Aligned(int bytes) => (bytes + 7) & ~7;

    private static int DescriptorInts(int arity) => Aligned(WasmAbi.FactArgs + arity * WasmAbi.FactArgBytes) / 4;

    // Where a module finds an array of a table: its own, pinned, or a copy.
    private interface IPlace
    {
        int Of(long[] array, int count, int which);
        int Of(int[] array, int count, int which);
    }

    // The arrays of one table, numbered: nine of its own, then five a hash
    // (its four and the next of the rows with no key), two hashes an argument.
    private const int OwnArrays = 9;
    private static int ArrayCount(int arity) => OwnArrays + 5 * WasmAbi.FactArgKinds * arity;

    private static void Describe<TPlace>(FactRowTable t, int[] d, ref TPlace place) where TPlace : IPlace
    {
        int rows = t.RowCount, arity = t.Arity;
        d[WasmAbi.FactArity / 4] = arity;
        d[WasmAbi.FactAllHead / 4] = t.FirstRow;
        d[WasmAbi.FactCells / 4] = place.Of(t.Cells, rows * arity, 0);
        d[WasmAbi.FactDied / 4] = place.Of(t.Died, rows, 1);
        d[WasmAbi.FactAllNext / 4] = place.Of(t.NextRows, rows, 2);
        d[WasmAbi.FactId / 4] = t.ImageId;
        d[WasmAbi.FactCount / 4] = rows;
        d[WasmAbi.FactEntries / 4] = place.Of(t.EntryAddresses(), rows, 3);
        bool structured = t.Structured;
        d[WasmAbi.FactValues / 4] = structured ? place.Of(t.Values, rows * arity, 4) : 0;
        d[WasmAbi.FactEnds / 4] = structured ? place.Of(t.Ends, rows * arity, 5) : 0;
        d[WasmAbi.FactTerms / 4] = structured ? place.Of(t.Terms, t.TermCells, 6) : 0;
        bool mixed = structured && t.Mixed;
        d[WasmAbi.FactFlags / 4] = mixed ? place.Of(t.Reads, rows, 7) : 0;
        d[WasmAbi.FactSeq / 4] = mixed ? place.Of(t.Sequence, rows, 8) : 0;
        for (int i = 0; i < arity; i++)
        {
            for (int f = 0; f < WasmAbi.FactArgKinds; f++)
            {
                int arg = (WasmAbi.FactArgs + i * WasmAbi.FactArgBytes + f * WasmAbi.FactArgFunctors) / 4;
                int which = OwnArrays + 5 * WasmAbi.FactArgKinds * i + 5 * f;
                // Asked of a table with a row no module reads alone.
                d[arg + WasmAbi.FactArgWildHead / 4] = -1;
                d[arg + WasmAbi.FactArgWildCount / 4] = 0;
                if (mixed)
                {
                    t.WildOfArgument(i, f, out int wildHead, out int[] wildNext, out int wildCount);
                    d[arg + WasmAbi.FactArgWildHead / 4] = wildHead;
                    d[arg + WasmAbi.FactArgWildNext / 4] = place.Of(wildNext, rows, which + 4);
                    d[arg + WasmAbi.FactArgWildCount / 4] = wildCount;
                }
                if (!t.HashOfArgument(i, f, out long[] keys, out int[] head, out int[] live, out int[] chain, out int shift))
                {
                    d[arg + WasmAbi.FactArgKeys / 4] = 0;
                    continue;
                }
                d[arg + WasmAbi.FactArgKeys / 4] = place.Of(keys, keys.Length, which);
                d[arg + WasmAbi.FactArgHead / 4] = place.Of(head, head.Length, which + 1);
                d[arg + WasmAbi.FactArgRows / 4] = place.Of(live, live.Length, which + 2);
                d[arg + WasmAbi.FactArgNext / 4] = place.Of(chain, rows, which + 3);
                d[arg + WasmAbi.FactArgShift / 4] = shift;
                d[arg + WasmAbi.FactArgMask / 4] = keys.Length - 1;
            }
        }
    }

    // ---- a copy, for a world with a memory of its own ----

    private struct Copy(IntPtr at, long address, int next) : IPlace
    {
        public int Next = next;

        public int Of(long[] array, int count, int which)
        {
            int here = Next;
            Marshal.Copy(array, 0, at + here, count);
            Next += count * 8;
            return (int)(address + here);
        }

        public int Of(int[] array, int count, int which)
        {
            int here = Next;
            Marshal.Copy(array, 0, at + here, count);
            Next += Aligned(count * 4);
            return (int)(address + here);
        }
    }

    public int ImageBytes
    {
        get
        {
            int tables = 0, bytes = 0;
            foreach (var (_, state) in _states)
            {
                if (Offered(state) is not { } t) continue;
                tables++;
                int rows = t.RowCount, arity = t.Arity;
                bytes += DescriptorInts(arity) * 4 + rows * arity * 8 + rows * 8 + 2 * Aligned(rows * 4);
                if (t.Structured) bytes += rows * arity * 8 + Aligned(rows * arity * 4) + t.TermCells * 8;
                if (t.Structured && t.Mixed)
                    bytes += Aligned(rows * 4) + rows * 8 + WasmAbi.FactArgKinds * arity * Aligned(rows * 4);
                for (int i = 0; i < WasmAbi.FactArgKinds * arity; i++)
                    if (t.HashOfArgument(i / WasmAbi.FactArgKinds, i % WasmAbi.FactArgKinds, out long[] keys, out _, out _, out _, out _))
                        bytes += keys.Length * 8 + 2 * Aligned(keys.Length * 4) + Aligned(rows * 4);
            }
            return bytes + DirectoryRows(tables) * 8;
        }
    }

    public void CopyImage(IntPtr at, long address, out long directoryBase, out int directoryMask)
    {
        int tables = 0;
        foreach (var (_, state) in _states)
            if (Offered(state) is not null) tables++;
        int dirRows = DirectoryRows(tables), mask = dirRows - 1;
        var directory = new int[dirRows * 2];
        var copy = new Copy(at, address, dirRows * 8);
        foreach (var (fid, state) in _states)
        {
            if (Offered(state) is not { } t) continue;
            var d = new int[DescriptorInts(t.Arity)];
            int descriptor = copy.Next;
            copy.Next += d.Length * 4;
            Describe(t, d, ref copy);
            Marshal.Copy(d, 0, at + descriptor, d.Length);
            Enter(directory, mask, fid, (int)(address + descriptor));
        }
        Marshal.Copy(directory, 0, at, directory.Length);
        directoryBase = address;
        directoryMask = mask;
    }

    // ---- the tables' own arrays, for a world that shares the engine's memory ----

    // One table's pins. An array is pinned once, and again only when the
    // table has another in its place: a table grows by replacing its arrays.
    private sealed class Pinned(FactRowTable table) : IPlace
    {
        public readonly FactRowTable Table = table;
        public readonly int[] Descriptor = new int[DescriptorInts(table.Arity)];
        public int Address;
        private GCHandle _self;
        private readonly object?[] _arrays = new object?[ArrayCount(table.Arity)];
        private readonly GCHandle[] _handles = new GCHandle[ArrayCount(table.Arity)];

        public void PinSelf()
        {
            _self = GCHandle.Alloc(Descriptor, GCHandleType.Pinned);
            Address = (int)_self.AddrOfPinnedObject();
        }

        public int Of(long[] array, int count, int which) => Pin(array, which);

        public int Of(int[] array, int count, int which) => Pin(array, which);

        private int Pin(object array, int which)
        {
            if (!ReferenceEquals(_arrays[which], array))
            {
                if (_arrays[which] is not null) _handles[which].Free();
                _handles[which] = GCHandle.Alloc(array, GCHandleType.Pinned);
                _arrays[which] = array;
            }
            return (int)_handles[which].AddrOfPinnedObject();
        }

        public void Release()
        {
            _self.Free();
            for (int i = 0; i < _arrays.Length; i++)
                if (_arrays[i] is not null) { _handles[i].Free(); _arrays[i] = null; }
        }
    }

    private Pinned?[] _pinned = Array.Empty<Pinned?>();     // by a chain's slot
    private int _pinnedCount;
    private int[] _directory = Array.Empty<int>();
    private GCHandle _directoryPin;
    private int _pinnedMask;
    private long _pinnedBase, _pinnedAt = -1;
    private bool _released = true;

    // The pins are the image's and outlive every chain staged from it: a
    // pinned handle is a root of its own, so an image dropped with its engine
    // frees them here, or the arrays would stay pinned for good.
    public FactTableImage() => GC.SuppressFinalize(this);

    ~FactTableImage() => ReleasePins();

    public void PinImage(out long directoryBase, out int directoryMask)
    {
        if (_pinnedAt != Version || _released)
        {
            if (_released) GC.ReRegisterForFinalize(this);
            if (_pinned.Length < _states.Count) Array.Resize(ref _pinned, Math.Max(8, _states.Count * 2));
            bool members = _released;
            if (_released)
            {
                for (int slot = 0; slot < _states.Count; slot++) members |= Bring(slot);
                _released = false;
            }
            else
                foreach (int slot in _changed) members |= Bring(slot);
            foreach (int slot in _changed) _states[slot].State.FactImageChanged = false;
            _changed.Clear();
            if (members) Direct();
            _pinnedAt = Version;
        }
        directoryBase = _pinnedBase;
        directoryMask = _pinnedMask;
    }

    // The pinned table of a chain brought up to date; true when the chain
    // has another table than the one pinned, or one where it had none.
    private bool Bring(int slot)
    {
        FactRowTable? now = Offered(_states[slot].State);
        Pinned? was = _pinned[slot];
        if (now is null && was is null) return false;
        if (was is { } same && ReferenceEquals(same.Table, now))
        {
            Describe(now, same.Descriptor, ref same);
            return false;
        }
        if (was is not null) { was.Release(); _pinned[slot] = null; _pinnedCount--; }
        if (now is not null)
        {
            var pinned = _pinned[slot] = new Pinned(now);
            _pinnedCount++;
            pinned.PinSelf();
            Describe(now, pinned.Descriptor, ref pinned);
        }
        return true;
    }

    private void Direct()
    {
        int dirRows = DirectoryRows(_pinnedCount);
        if (_directory.Length != dirRows * 2)
        {
            if (_directoryPin.IsAllocated) _directoryPin.Free();
            _directory = new int[dirRows * 2];
            _directoryPin = GCHandle.Alloc(_directory, GCHandleType.Pinned);
            _pinnedBase = (long)_directoryPin.AddrOfPinnedObject();
        }
        else Array.Clear(_directory, 0, _directory.Length);
        _pinnedMask = dirRows - 1;
        for (int slot = 0; slot < _states.Count; slot++)
            if (_pinned[slot] is { } pinned) Enter(_directory, _pinnedMask, _states[slot].Fid, pinned.Address);
    }

    private void ReleasePins()
    {
        for (int slot = 0; slot < _pinned.Length; slot++)
            if (_pinned[slot] is { } pinned) { pinned.Release(); _pinned[slot] = null; }
        _pinnedCount = 0;
        if (_directoryPin.IsAllocated) _directoryPin.Free();
        _directory = Array.Empty<int>();
        if (!_released) GC.SuppressFinalize(this);
        _released = true;
    }
}
