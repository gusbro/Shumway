using Shumway.Compiler.Ast;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Embedding;

// ADR-041, clause selection amendment: a quiet dynamic predicate's calls go
// through the index a static predicate with its heads would have, built over
// the clauses its chain already holds.
internal sealed partial class DynamicCodePatcher
{
    /// <summary>Off (<c>SHUMWAY_DYN_SNAPSHOT=0</c>), no snapshot is built and
    /// every call is selected on the chain. For measuring, and for the tests
    /// that check a snapshot's answers against the chain's.</summary>
    internal static bool SnapshotsOn =
        System.Environment.GetEnvironmentVariable("SHUMWAY_DYN_SNAPSHOT") != "0";

    /// <summary>K: a snapshot is built once the selector has offered calls K
    /// times the predicate's clauses since the chain last changed.</summary>
    internal static int SnapshotFactor =
        int.TryParse(System.Environment.GetEnvironmentVariable("SHUMWAY_DYN_SNAPSHOT_K"), out int k) && k > 0 ? k : 16;

    /// <summary>A chain this short is left to the selector.</summary>
    internal const int SnapshotMinClauses = 8;

    /// <summary>Counted only while <see cref="DynSelDiag"/> is on, like the
    /// selector's tallies: snapshots built, calls sent into one, snapshots
    /// retired.</summary>
    internal static long SnapBuilt, SnapCalls, SnapRetired;

    /// <summary>Builds <paramref name="state"/>'s snapshot, for the call
    /// <paramref name="engine"/> is entering. Null when it cannot have one:
    /// for good (until the chain changes) when the chain's shape or its heads
    /// rule it out, and for another round of calls when only this activation
    /// does.</summary>
    private DynChainSnapshot? TryBuildSnapshot(Activation engine, DynChainTable table,
        DynChainState state, int fid, byte[] prog)
    {
        state.Offered = 0;
        if (!state.SelectsByKey || state.LiveCount < SnapshotMinClauses)
        {
            state.SnapshotRefused = true;
            return null;
        }
        // Its bytes go in the host's buffer and its tables in fixed slots of
        // the program: only the activation that owns the buffer can lay it.
        if (!EngineOwnsHostBuffer(engine) || engine.SwitchTables is not { } tables
            || E.DynamicSnapshotsBlocked)
            return null;

        long view = engine.CurrentViewGen;
        var clauses = new List<Clause>(state.LiveCount);
        var targets = new List<int>(state.LiveCount);
        for (var e = state.FirstLive; e is not null; e = e.NextLive)
        {
            int entry = e.EntryAddr;
            if (entry < 0 || entry + 9 > prog.Length) { state.SnapshotRefused = true; return null; }
            var op = (Opcode)prog[entry];
            if (op != Opcode.TryMeElse && op != Opcode.RetryMeElse) { state.SnapshotRefused = true; return null; }
            // Where the selector enters a clause: its check_visible.
            int at = entry + ChainEntryHeaderSize(prog, entry);
            if (at + OpcodeTable.Get(Opcode.CheckVisible).Size > prog.Length
                || (Opcode)prog[at] != Opcode.CheckVisible)
            {
                state.SnapshotRefused = true;
                return null;
            }
            if (!DynChainState.VisibleAt(e, view, prog)) continue;
            clauses.Add(e.Clause);
            targets.Add(at);
        }
        if (clauses.Count < SnapshotMinClauses) return null;

        int arity = FunctorTable.Lookup(fid).Arity;
        // ADR-015: under arity_compat the first argument alone says which
        // clause a call tries next, so the index reads no other. It puts a
        // clause with a float among the candidates of every call, which the
        // chain does not: such a predicate has no index.
        bool firstOnly = engine.ImmediateView;
        if (firstOnly && state.HasFloatKeys)
        {
            state.SnapshotRefused = true;
            return null;
        }
        uint unindexed = state.UnseenArgs(fid);
        // No call that binds another argument has it built again.
        if (firstOnly) unindexed &= 1;
        var index = PredicateCompiler.CompileIndexOver(clauses, targets, fid, arity, state.BoundArgs, firstOnly);
        if (index is null)
        {
            state.SnapshotRefused = true;
            return null;
        }

        // Past every slot a table of the program holds, so that a later query
        // keeps them where this one put them (ADR-015, amendment on adopted
        // code).
        // In the slots a retired index left, when it left enough: a predicate
        // that is swept and indexed again for the life of a goal would keep
        // every table it ever had in the list.
        int tableBase = E.TakeFreeSnapshotTables(index.SwitchTables.Count, tables);
        if (tableBase < 0) tableBase = E.SnapshotTableBase(tables.Count);
        var link = new Linker().Link(new[] { index }, engine.ProgramLength,
            externalSymbols: null, switchTableIdBase: tableBase);
        int start = engine.AppendCode(link.Bytecode);
        while (tables.Count < tableBase + link.SwitchTables.Count) tables.Add(null!);
        for (int i = 0; i < link.SwitchTables.Count; i++) tables[tableBase + i] = link.SwitchTables[i];
        var placed = new List<SwitchTable>(link.SwitchTables);
        for (int i = 0; i < placed.Count; i++) E._adoptedTables.Add((tableBase + i, placed[i]));
        SyncOrInvalidateAfterMutation(engine, ownedHostBuffer: true);
        engine.BumpProgramGeneration();

        int[] atoms = CodeAtoms.Of(index).Ids;
        E.RetainCode(atoms);
        var host = E;
        DynChainSnapshot? released = null;
        // Once nothing runs the index: its slots are free for the next one.
        void Forget()
        {
            if (released is not null) state.Retired?.Remove(released);
            if (placed.Count == 0) return;
            host._adoptedTables.RemoveAll(t => placed.Contains(t.Table));
            for (int i = 0; i < placed.Count; i++)
                if (tableBase + i < tables.Count && ReferenceEquals(tables[tableBase + i], placed[i]))
                    tables[tableBase + i] = null!;
            host.FreeSnapshotTables(tableBase, placed.Count);
        }
        var snapshot = new DynChainSnapshot(host, table, start, start + link.Bytecode.Length,
            tableBase, placed.Count > 0 ? placed[0] : null, atoms, Forget, unindexed, firstOnly);
        released = snapshot;
        state.SnapshotBuilt(snapshot);
        if (DynSelDiag && (SelDiagFid == 0 || fid == SelDiagFid)) SnapBuilt++;
        return snapshot;
    }

    /// <summary>Whether code of <paramref name="size"/> bytes that
    /// <paramref name="engine"/> adds to its program is at the same address in
    /// that of every other open query. Not when one began before a load, or
    /// before the program moved to a larger array, nor when it would move now.
    /// A module steps aside to an address, whoever called it.</summary>
    internal bool OpenQueriesHaveRoom(Activation engine, int size)
    {
        byte[] program = engine.CurrentProgram!;
        bool moves = size > program.Length - engine.ProgramLength;
        for (int i = _liveEngines.Count - 1; i >= 0; i--)
            if (_liveEngines[i].TryGetTarget(out var other) && !ReferenceEquals(other, engine)
                && (moves || !ReferenceEquals(other.CurrentProgram, program)))
                return false;
        return true;
    }

    /// <summary>The first switch-table slot free in every query open on
    /// <paramref name="engine"/>'s buffer and in the program's: tables put
    /// there have the same numbers in all of them.</summary>
    internal int SharedTableBase(Activation engine)
    {
        int at = E.SnapshotTableBase(engine.SwitchTables!.Count);
        foreach (var other in LiveActivations())
            if (ReferenceEquals(other.HostChainTable, engine.HostChainTable) && other.SwitchTables is { } theirs)
                at = Math.Max(at, theirs.Count);
        return at;
    }

    /// <summary>Puts <paramref name="tables"/> at <paramref name="tableBase"/>
    /// (<see cref="SharedTableBase"/>) in the list of every query open on
    /// <paramref name="engine"/>'s buffer and, with <paramref name="adopt"/>,
    /// of every query after.</summary>
    internal void ShareTables(Activation engine, IReadOnlyList<SwitchTable> tables, int tableBase, bool adopt)
    {
        if (tables.Count == 0) return;
        Put(engine);
        foreach (var other in LiveActivations())
            if (!ReferenceEquals(other, engine) && ReferenceEquals(other.HostChainTable, engine.HostChainTable))
                Put(other);
        if (adopt)
            for (int i = 0; i < tables.Count; i++) E._adoptedTables.Add((tableBase + i, tables[i]));

        void Put(Activation a)
        {
            if (a.SwitchTables is not { } list) return;
            while (list.Count < tableBase) list.Add(null!);
            list.AddRange(tables);
        }
    }

    /// <summary>Whether the call <paramref name="engine"/> is entering may
    /// match a clause added to the chain since its snapshot was built: one
    /// keyed as its first argument, or one that matches any.</summary>
    private static bool MayMatchOutside(Activation engine, DynChainState state)
    {
        Cell a0 = engine.GetRegister(0);
        if (a0.Tag == Tag.Ref) a0 = engine.GetHeap(engine.Deref(a0.AsHeapIndex));
        if (a0.Tag == Tag.Ref || DynFirstArgKey.OfCall(engine, a0) is not { } callKey) return true;
        return state.HasOutside(callKey, engine.CurrentViewGen);
    }

    /// <summary>Those of <paramref name="args"/>, one bit per argument, that
    /// the call <paramref name="engine"/> is entering has bound.</summary>
    private static uint BoundAmong(Activation engine, uint args)
    {
        uint bound = 0;
        for (int k = 0; args != 0; k++, args >>= 1)
        {
            if ((args & 1) == 0) continue;
            Cell c = engine.GetRegister(k);
            if (c.Tag == Tag.Ref) c = engine.GetHeap(engine.Deref(c.AsHeapIndex));
            if (c.Tag != Tag.Ref && c.Tag != Tag.AttVar) bound |= 1u << k;
        }
        return bound;
    }
}

/// <summary>ADR-041, clause selection amendment: the index a dynamic predicate's
/// calls go through while its chain does not change. It holds no clause code:
/// its leaves jump to the clauses' entries in the chain, onto their
/// <c>check_visible</c>.</summary>
internal sealed class DynChainSnapshot
{
    private readonly PrologEngine _host;
    private readonly DynChainTable _table;
    private readonly int[] _atoms;
    private readonly System.Action _forget;
    private readonly int _tableBase;
    private readonly SwitchTable? _firstTable;

    /// <summary>The index's first instruction, where a call enters it.</summary>
    public readonly int Entry;

    /// <summary>The end of its bytes.</summary>
    public readonly int End;

    /// <summary>The arguments it does not index, no call having bound them
    /// when it was built: a call that binds one has it built again.</summary>
    public readonly uint Unindexed;

    /// <summary>ADR-015: built for a call under arity_compat, it indexes the
    /// first argument alone.</summary>
    public readonly bool FirstOnly;

    public DynChainSnapshot(PrologEngine host, DynChainTable table, int entry, int end,
        int tableBase, SwitchTable? firstTable, int[] atoms, System.Action forget, uint unindexed,
        bool firstOnly)
    {
        Unindexed = unindexed;
        FirstOnly = firstOnly;
        _host = host;
        _table = table;
        Entry = entry;
        End = end;
        _tableBase = tableBase;
        _firstTable = firstTable;
        _atoms = atoms;
        _forget = forget;
    }

    /// <summary>Whether <paramref name="engine"/> runs a program that holds
    /// the snapshot: the host's buffer, as long as the snapshot, with its
    /// tables in their slots. An activation set up before it was built (a
    /// query a nested one interrupted) has other tables there, and keeps
    /// selecting on the chain.</summary>
    public bool UsableBy(Activation engine)
    {
        if (engine.ProgramLength < End
            || !ReferenceEquals(engine.CurrentProgram, _host._persistentProgram))
            return false;
        if (_firstTable is null) return true;
        var tables = engine.SwitchTables;
        return tables is not null && _tableBase < tables.Count
            && ReferenceEquals(tables[_tableBase], _firstTable);
    }

    /// <summary>No new call enters it. A call already in it goes on through
    /// its choice points: the snapshot is dropped code, released once no
    /// activation reaches it, and what it reaches, the clause chunks its
    /// leaves jump to, is kept with it.</summary>
    public void Retire()
        => DynamicCodePatcher.Drop(_table, new DroppedCode(Entry, End, default, _atoms, recycle: true, _forget));
}
