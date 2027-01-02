using System.Collections.Immutable;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Interpreter;

namespace Shumway.Embedding;

/// <summary>
/// The dynamic-code patcher (extracted component): the per-buffer chain
/// tables, the live-engine registry, buffer-ownership / sync-after-mutation
/// logic, the corruption tripwire, the clause selection of ADR-041 and the
/// fact tables, and free-chunk reuse. First-stage
/// extraction: still back-references the owning engine (E) for the linked
/// buffers, generation clock, flags, clause store and the incremental-assert
/// helpers — the seam narrows in a later pass.
/// </summary>
internal sealed partial class DynamicCodePatcher
{
    private readonly PrologEngine E;

    /// <summary>The table describing the host's current persistent buffer.</summary>
    public DynChainTable Chains => _dynChainTable;

    /// <summary>Replaces the chain table outright — the persistent buffer was
    /// rebuilt or invalidated, so every recorded position is stale. The old
    /// table lives on for the activations still on its buffer; with none,
    /// its code is dead and its literals go.</summary>
    public void ResetChains()
    {
        var old = _dynChainTable;
        old.Current = false;
        _dynChainTable = new DynChainTable();
        if (old.Attached == 0) ReleaseTableUnits(old);
    }

    /// <summary>Associates <paramref name="engine"/> with the current chain
    /// table — every in-place mutation that engine performs resolves chain
    /// state through this association.</summary>
    public void AssociateEngineWithCurrentChains(Activation engine)
    {
        if (engine.HostChainTable is DynChainTable prev)
        {
            if (ReferenceEquals(prev, _dynChainTable)) return;
            engine.HostChainTable = null;
            Detach(prev);
        }
        _dynChainTable.Attached++;
        engine.HostChainTable = _dynChainTable;
        engine.WasmFactTables = _dynChainTable.FactImage;
    }

    // ----- the literals and atoms a buffer's code names -----
    //
    // A code unit appended to a buffer (the dynamic region linked at setup, a
    // clause chunk, an assert helper, a shadow snapshot) adds a reference per
    // literal operand, and claims the atoms it names (ADR-003), when it lands,
    // and gives both back when it dies: a clause chunk when the chain reclaim
    // bypasses it, the rest with the buffer, which dies when the host has
    // replaced its table and no activation runs on it.

    // An activation leaves the buffer: the code dropped from it that only this
    // activation reached goes, or all of it with the buffer.
    private void Detach(DynChainTable table)
    {
        if (--table.Attached == 0 && !table.Current) ReleaseTableUnits(table);
        else
        {
            // What its control stack held is free now, whatever the last pass kept.
            table.ReleaseAt = 0;
            ReleaseUnreached(table);
        }
    }

    private void ReleaseTableUnits(DynChainTable table)
    {
        if (table.LiteralUnits is { } units)
        {
            foreach (var code in units) E._literalPools.Release(code);
            table.LiteralUnits = null;
        }
        if (table.LiteralRanges is { } ranges)
        {
            foreach (var code in ranges) E._literalPools.Release(code.Array!, code.Offset, code.Count);
            table.LiteralRanges = null;
        }
        if (table.LiteralChunks is { } chunks)
        {
            foreach (var code in chunks.Values) E._literalPools.Release(code.Array!, code.Offset, code.Count);
            table.LiteralChunks = null;
        }
        if (table.AtomUnits is { } atomUnits)
        {
            foreach (var atoms in atomUnits) E.DropCode(atoms);
            table.AtomUnits = null;
        }
        if (table.AtomChunks is { } atomChunks)
        {
            foreach (var chunk in atomChunks.Values) E.DropCode(chunk.Atoms);
            table.AtomChunks = null;
        }
        if (table.Versions is { } versions)
        {
            foreach (var version in versions.Values)
            {
                if (version.Literals is { } code) E._literalPools.Release(code);
                E.DropCode(version.Atoms);
            }
            table.Versions = null;
            table.VersionsByStart = null;
        }
        if (table.Dropped is { } dropped)
        {
            foreach (var code in dropped) Release(table, code, recycle: false);
            table.Dropped = null;
        }
    }

    // ----- code dropped from a buffer -----
    //
    // A clause chunk the chain bypasses, or a version a later link replaces, has
    // no way in: the chain no longer offers it, and the old entry redirects. Only
    // an activation already running in it comes back to it, through a word of its
    // control state copied there (a continuation, a choice point's alternative, a
    // catch's recovery, the return of the builtin in progress). Once no activation
    // on the buffer holds one, nothing will run it again: its literals and its
    // atoms go, and a chunk's bytes are free for the next assert. Checked when code
    // is dropped and when an activation leaves the buffer.

    // The caller checks once after a batch: a pass walks every live
    // activation's stack.
    internal static void Drop(DynChainTable table, DroppedCode code)
        => (table.Dropped ??= new()).Add(code);

    /// <summary>Releases the code dropped from <paramref name="table"/>'s buffer
    /// that no activation on it reaches.</summary>
    internal void ReleaseUnreached(DynChainTable table)
    {
        E.IlPromotion.ReleaseRetiredUnreached();
        if (table.Dropped is not { Count: > 0 } dropped) return;
        // What a pass keeps it finds again at the next: a clause that goes on
        // running while it retracts the others keeps every one of them, and
        // so does any word of a control stack that reads as an address of
        // one. The next pass waits for the list to double, so the passes
        // cost in all what the list grew to; and for as many entries as the
        // control words it read over ReleaseScanRatio, or a retract under a
        // deep stack pays for the whole stack every few retracts.
        if (dropped.Count < table.ReleaseAt) return;
        dropped.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        int n = dropped.Count;
        ReleasePassEntries += n;
        if (_reachStarts.Length < n)
        {
            int size = System.Math.Max(n, _reachStarts.Length * 2);
            _reachStarts = new int[size];
            _reachEnds = new int[size];
            _reachFlags = new bool[size];
            _reachEntry = new bool[size];
        }
        var starts = _reachStarts.AsSpan(0, n);
        var ends = _reachEnds.AsSpan(0, n);
        var reached = _reachFlags.AsSpan(0, n);
        var atEntry = _reachEntry.AsSpan(0, n);
        reached.Clear();
        atEntry.Clear();
        for (int i = 0; i < n; i++)
        {
            starts[i] = dropped[i].Start;
            ends[i] = dropped[i].End;
        }
        byte[]? program = null;
        long scanned = 0;
        for (int i = _liveEngines.Count - 1; i >= 0; i--)
            if (_liveEngines[i].TryGetTarget(out var engine)
                && ReferenceEquals(engine.HostChainTable, table))
            {
                scanned += engine.MarkReachedCode(starts, ends, reached, atEntry);
                program ??= engine.CurrentProgram;
            }
        ReleasePassWords += scanned;
        // And the bytecode compiled code the activations may resume into was
        // compiled from: a resume of code a load retired continues there
        // (ADR-049, point 13). Only a load drops a version; a retract's chunks
        // pay nothing for this.
        bool versions = false;
        for (int i = 0; i < n && !versions; i++) versions = dropped[i].Version is not null;
        // A wasm module bakes pcs of the version it was compiled from and may
        // hand any of them back: with that tier a version stays. A clause, or
        // an index over the chain, is no module's source.
        if (versions && E.IlPromotion.Wasm is not null)
        {
            for (int i = 0; i < n; i++)
                if (dropped[i].Version is not null) reached[i] = true;
        }
        else if (versions && E.IlPromotion.ReachedSources() is { } sources)
            for (int i = 0; i < n; i++)
                if (dropped[i].Version is { } v && sources.Contains(v.Pred)) reached[i] = true;
        if (program is not null) ReachThroughCode(program, starts, ends, reached, atEntry, dropped);
        int kept = 0;
        for (int i = 0; i < n; i++)
        {
            if (reached[i]) dropped[kept++] = dropped[i];
            else Release(table, dropped[i], recycle: true, program ?? E._persistentProgram);
        }
        dropped.RemoveRange(kept, n - kept);
        table.ReleaseAt = (int)System.Math.Max(kept * 2L,
            System.Math.Min(int.MaxValue, scanned / ReleaseScanRatio));
    }

    // Control words a release pass may read per dropped entry it looks at.
    private const int ReleaseScanRatio = 8;

    // Dropped code an activation reaches reaches what it points into: a dead
    // chunk's <next> leads to the dead chunk after it, which a choice point
    // resuming into the first runs next. Followed to a fixpoint over the address
    // operands of the reached code.
    //
    // A chunk's <next> is followed only when the chunk is reached at its chain
    // instruction: a word into its body is a continuation, which runs the body
    // and never the link. Read as any other, a saved heap top that falls in
    // one dead chunk of a queue kept every clause the queue held afterwards.
    private static void ReachThroughCode(byte[] program, ReadOnlySpan<int> starts, ReadOnlySpan<int> ends,
        Span<bool> reached, Span<bool> atEntry, List<DroppedCode> dropped)
    {
        Stack<int>? work = null;
        for (int i = 0; i < reached.Length; i++)
            if (reached[i]) (work ??= new()).Push(i);
        while (work is { Count: > 0 })
        {
            int r = work.Pop();
            int end = System.Math.Min(ends[r], program.Length);
            bool skipLink = dropped[r].Chunk && !atEntry[r];
            for (int pc = starts[r]; pc < end;)
            {
                var info = Shumway.Core.OpcodeTable.Get(program[pc]);
                if (!info.IsDefined || info.Size == 0) break;
                if (skipLink && pc == starts[r])
                {
                    pc += info.Size;
                    continue;
                }
                if (info.OperandKinds is { } kinds)
                {
                    int at = pc + 1;
                    foreach (var kind in kinds)
                    {
                        if (kind == Shumway.Core.OperandKind.Address)
                        {
                            int target = Shumway.Core.BytecodeIO.ReadInt32(program, at);
                            int t = RangeAtOrBefore(starts, target);
                            if (t >= 0 && target < ends[t])
                            {
                                // Reached again at its entry: its link counts now.
                                bool entry = target - starts[t] < Activation.ChainEntrySpan && !atEntry[t];
                                if (entry) atEntry[t] = true;
                                if (!reached[t] || (entry && dropped[t].Chunk))
                                {
                                    reached[t] = true;
                                    work.Push(t);
                                }
                            }
                        }
                        at += kind == Shumway.Core.OperandKind.LongValue ? 8 : 4;
                    }
                }
                pc += info.Size;
            }
        }
    }

    // The last range starting at or before target, -1 when none does.
    private static int RangeAtOrBefore(ReadOnlySpan<int> starts, int target)
    {
        int lo = 0, hi = starts.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (starts[mid] <= target) lo = mid + 1;
            else hi = mid - 1;
        }
        return hi;
    }

    /// <summary>The dropped ranges the release passes looked at, summed: what
    /// the passes cost.</summary>
    internal long ReleasePassEntries;

    /// <summary>The control words the release passes read, summed: what
    /// walking the activations' stacks cost them.</summary>
    internal long ReleasePassWords;

    // Reused across checks: a chain reclaim checks every few retracts.
    private int[] _reachStarts = System.Array.Empty<int>();
    private int[] _reachEnds = System.Array.Empty<int>();
    private bool[] _reachFlags = System.Array.Empty<bool>();
    private bool[] _reachEntry = System.Array.Empty<bool>();

    // A breakpoint patched into recycled bytes would restore its old byte over
    // new code: with a debug session, the bytes stay.
    private void Release(DynChainTable table, in DroppedCode code, bool recycle, byte[]? program = null)
    {
        if (code.Literals.Array is { } literals)
            E._literalPools.Release(literals, code.Literals.Offset, code.Literals.Count);
        E.DropCode(code.Atoms);
        code.Forget?.Invoke();
        if (recycle && code.Recycle && E.DebugSession is null && !NoRecycle)
        {
            // Under the trace, freed bytes hold the invalid opcode: whatever
            // still runs them stops there, with the PC ring saying where from.
            if (TraceFree && program is not null && code.End <= program.Length)
                System.Array.Clear(program, code.Start, code.End - code.Start);
            FreeBytes(table.FreeChunks, code.Start, code.End - code.Start);
        }
    }

    // Triage of recycled code. SHUMWAY_FREE_TRACE=1 reports every free and
    // reuse of bytes with the frames that made it, a range freed twice with the
    // stack that frees it again, the free list's growth, and fills freed bytes
    // with the invalid opcode so that whatever still runs them stops there (the
    // PC ring, SHUMWAY_PC_RING=1, says where from). SHUMWAY_NO_RECYCLE=1 never
    // hands dropped bytes out again: a corruption that goes with it is one.
    private static readonly bool TraceFree = System.Environment.GetEnvironmentVariable("SHUMWAY_FREE_TRACE") == "1";
    private static readonly bool NoRecycle = System.Environment.GetEnvironmentVariable("SHUMWAY_NO_RECYCLE") == "1";

    /// <summary>Puts [<paramref name="addr"/>, + <paramref name="length"/>) on
    /// the free list, merged with the free ranges next to it: kept ascending, so
    /// the bytes of versions dropped together make one hole a whole link fits.</summary>
    internal static void FreeBytes(FreeCodeList freeChunks, int addr, int length)
    {
        if (TraceFree)
        {
            foreach (var (fa, fl) in freeChunks)
                if (addr < fa + fl && fa < addr + length)
                    System.Console.Error.WriteLine($"[FREE-OVERLAP] freeing {addr}+{length} overlaps free {fa}+{fl}\n{System.Environment.StackTrace}");
            System.Console.Error.WriteLine($"[FREE] 0x{addr:X}+{length}{TraceFrames()}");
        }
        freeChunks.Free(addr, length);
        if (TraceFree && (freeChunks.Count & (freeChunks.Count - 1)) == 0 && freeChunks.Count >= 1024)
            System.Console.Error.WriteLine($"[FREE-LIST] {freeChunks.Count} fragments");
    }

    /// <summary>A code unit appended to <paramref name="table"/>'s buffer for
    /// the buffer's life, naming <paramref name="atoms"/>.</summary>
    internal void NoteCodeUnit(DynChainTable table, byte[] code, int[] atoms)
    {
        if (E._literalPools.AddRefs(code)) (table.LiteralUnits ??= new()).Add(code);
        if (atoms.Length == 0) return;
        E.RetainCode(atoms);
        (table.AtomUnits ??= new()).Add(atoms);
    }

    /// <summary>The predicates of a link laid into <paramref name="table"/>'s
    /// buffer whole (the static region at setup, a live link): each version claims
    /// its atoms while it is the one the buffer runs, and a live link's version
    /// its literals too (the static region's are pinned). A version a later link
    /// replaces is dropped, but for the trampoline its entry became.</summary>
    internal void NoteLinkedVersions(DynChainTable table, Shumway.Compiler.Wam.Linker.LinkResult link,
        bool literals = false, List<Shumway.Core.SwitchTable>? tables = null, int tableBase = 0,
        PrologEngine.LinkedProgram? host = null, Func<int, VersionSource?>? sourceOf = null)
    {
        var versions = table.Versions ??= new();
        var preds = new List<KeyValuePair<int, Shumway.Compiler.Wam.CompiledPredicate>>(link.PredicatesByAddress);
        preds.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        int tableAt = tableBase;
        foreach (var (addr, pred) in preds)
        {
            int[] atoms = Shumway.Compiler.Wam.CodeAtoms.Of(pred).Ids;
            E.RetainCode(atoms);
            byte[]? code = literals && E._literalPools.AddRefs(pred.Bytecode) ? pred.Bytecode : null;
            if (versions.TryGetValue(pred.FunctorId, out var old))
            {
                bool trampoline = table.StableEntries is { } stable
                    && stable.TryGetValue(pred.FunctorId, out int stub) && stub == old.Start;
                // The version's forward references, pending by position in the
                // buffer's list: patched once their callee links, they would write
                // into whatever the bytes hold by then.
                if (table.LiveConsultUnresolved is { Count: > 0 } pending)
                    pending.RemoveAll(site => site.AbsPos >= old.Start && site.AbsPos < old.End);
                // And the ones the static region's link lists, by range.
                if (ReferenceEquals(table, Chains))
                {
                    E.NoteStaticCodeGone(old.Start, old.End);
                    // And the ones a setup recorded to link once their callee
                    // is compiled.
                    E.ForgetCallSitesOf(old.Pred, old.Start);
                }
                Drop(table, new DroppedCode(trampoline ? old.Start + TrampolineSize : old.Start,
                    old.End, old.Literals is { } held ? new ArraySegment<byte>(held) : default, old.Atoms,
                    recycle: true, Forget(old, trampoline), old));
                table.RemoveByStart(old);
            }
            var version = new LinkedVersion(addr, addr + pred.Bytecode.Length, atoms, code,
                tables, tableAt, pred.SwitchTables.Count, host, pred, sourceOf?.Invoke(pred.FunctorId));
            versions[pred.FunctorId] = version;
            table.AddByStart(version);
            tableAt += pred.SwitchTables.Count;
        }
        ReleaseUnreached(table);
    }

    // What a dropped version leaves to forget once nothing runs it: its switch
    // tables' slots, free for a later link, and its entry in the address map,
    // unless the entry is the trampoline, which names the version it leads to.
    private static Action? Forget(LinkedVersion old, bool trampoline)
    {
        if (old.Tables is null && (old.Host is null || trampoline)) return null;
        return () =>
        {
            if (old.Tables is { } list)
                for (int i = old.TableStart; i < old.TableStart + old.TableCount && i < list.Count; i++)
                    list[i] = null!;
            if (!trampoline) old.Host?.ForgetLinked(old.Start);
        };
    }

    // `execute <address>`: what a reloaded predicate's first entry becomes.
    private const int TrampolineSize = 5;

    /// <summary>A clause's chunk the buffer was built with: its atoms, released
    /// as an appended chunk's are.</summary>
    internal void NoteChunkAtoms(DynChainTable table, int chunkAddr, int end, int[] atoms)
    {
        if (atoms.Length == 0) return;
        E.RetainCode(atoms);
        (table.AtomChunks ??= new())[chunkAddr] = (end, atoms);
    }

    /// <summary>Code of the buffer that claims its atoms for the buffer's life.</summary>
    internal void NoteAtomUnit(DynChainTable table, int[] atoms)
    {
        if (atoms.Length == 0) return;
        E.RetainCode(atoms);
        (table.AtomUnits ??= new()).Add(atoms);
    }

    /// <summary>A clause's chunk of <paramref name="length"/> bytes at
    /// <paramref name="chunkAddr"/>, whose body is <paramref name="body"/>:
    /// released when the chain bypasses it and nothing runs it
    /// (<see cref="DropChunk"/>), else with the buffer.</summary>
    internal void NoteClauseChunk(DynChainTable table, int chunkAddr, int length, byte[] body, int[] atoms)
    {
        if (E._literalPools.AddRefs(body))
            (table.LiteralChunks ??= new())[chunkAddr] = new ArraySegment<byte>(body);
        if (atoms.Length == 0) return;
        E.RetainCode(atoms);
        (table.AtomChunks ??= new())[chunkAddr] = (chunkAddr + length, atoms);
    }

    /// <summary>Claims the literals of the dynamic region a buffer is built
    /// with, <paramref name="code"/> laid at <paramref name="at"/>. Each
    /// clause's are its chunk's, released when the chain drops it; the rest of
    /// the region's are the buffer's. Not one unit: a goal that never ends
    /// gets no new buffer, and would keep the literals of every clause the
    /// program came with.</summary>
    internal void NoteLaidOutRegion(DynChainTable table, byte[] code, int at)
    {
        var chunks = new List<(int Start, int Length)>();
        foreach (var chain in table.Chains.Values)
            foreach (var e in chain.Entries)
                if (e.ChunkAddr >= at && e.ChunkLength > 0 && e.ChunkAddr + e.ChunkLength <= at + code.Length)
                    chunks.Add((e.ChunkAddr - at, e.ChunkLength));
        chunks.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        int from = 0;
        foreach (var (start, length) in chunks)
        {
            ClaimRange(table, code, from, start - from);
            if (E._literalPools.AddRefs(code, start, length))
                (table.LiteralChunks ??= new())[at + start] = new ArraySegment<byte>(code, start, length);
            from = start + length;
        }
        ClaimRange(table, code, from, code.Length - from);
    }

    private void ClaimRange(DynChainTable table, byte[] code, int start, int length)
    {
        if (length > 0 && E._literalPools.AddRefs(code, start, length))
            (table.LiteralRanges ??= new()).Add(new ArraySegment<byte>(code, start, length));
    }

    /// <summary>The chain bypasses the chunk of <paramref name="length"/> bytes at
    /// <paramref name="chunkAddr"/>. Its bytes are recycled once nothing runs it,
    /// unless <paramref name="recycle"/> is false: the chain's head, which the
    /// trampoline enters. Released by the <see cref="ReleaseUnreached"/> that
    /// follows the batch.</summary>
    internal void DropChunk(DynChainTable table, int chunkAddr, int length, bool recycle)
    {
        ArraySegment<byte> body = default;
        if (table.LiteralChunks is { } chunks) chunks.Remove(chunkAddr, out body);
        int[] atoms = System.Array.Empty<int>();
        if (table.AtomChunks is { } atomChunks && atomChunks.Remove(chunkAddr, out var chunk))
            atoms = chunk.Atoms;
        Drop(table, new DroppedCode(chunkAddr, chunkAddr + length, body, atoms, recycle, chunk: true));
    }

    /// <summary>The code of an open query (its transient region), released
    /// when the query ends; kept on its activation.</summary>
    private static QueryUnits UnitsOf(Activation engine)
    {
        if (engine.HostQueryUnits is QueryUnits units) return units;
        var fresh = new QueryUnits();
        engine.HostQueryUnits = fresh;
        return fresh;
    }

    private sealed class QueryUnits
    {
        public readonly List<byte[]> Literals = new();
        public readonly List<int[]> Atoms = new();
    }

    internal void NoteQueryUnit(Activation engine, byte[] code, int[] atoms)
    {
        if (E._literalPools.AddRefs(code)) UnitsOf(engine).Literals.Add(code);
        if (atoms.Length == 0) return;
        E.RetainCode(atoms);
        UnitsOf(engine).Atoms.Add(atoms);
    }
    public DynamicCodePatcher(PrologEngine engine) => E = engine;

    /// <summary>returns <c>true</c> when the chain
    /// entry at <paramref name="entryAddr"/> sits in a 9-byte
    /// chain-instruction slot (the original try_me_else footprint,
    /// possibly demoted to retry_me_else + 4 nops by an asserta).
    /// In that case the entry's check_visible / jump live at the
    /// head offsets (+9 / +26); for a native non-head 5-byte slot
    /// they live at +5 / +22. The distinguisher is the byte at
    /// entry+5: <c>Nop</c> for a demoted-head slot, anything else
    /// (start of check_visible) for a native non-head.</summary>
    private static int ChainEntryHeaderSize(byte[] prog, int entryAddr)
    {
        // try_me_else (9-byte) head: opcode TryMeElse.
        if (entryAddr + 1 <= prog.Length
            && prog[entryAddr] == (byte)Shumway.Core.Opcode.TryMeElse)
            return 9;
        // retry_me_else: 5-byte native or 9-byte demoted-from-head.
        // Demoted has Nop at offset +5; native has CheckVisible.
        if (entryAddr + 6 <= prog.Length
            && prog[entryAddr + 5] == (byte)Shumway.Core.Opcode.Nop)
            return 9;
        return 5;
    }

    /// <summary>A clause's code placed at <paramref name="codeStart"/>: its
    /// address operands (<see cref="Shumway.Compiler.Wam.CompiledClause.DispatchSites"/>,
    /// relative to the clause; a <c>get_blit</c>'s skip is one) made absolute.</summary>
    internal static void RelocateDispatchSites(byte[] prog, Shumway.Compiler.Wam.CompiledClause clause, int codeStart)
    {
        foreach (int siteRel in clause.DispatchSites)
        {
            int pos = codeStart + siteRel;
            Shumway.Core.BytecodeIO.WriteInt32(prog, pos, codeStart + Shumway.Core.BytecodeIO.ReadInt32(prog, pos));
        }
    }


    /// <summary>The other open activations that run on
    /// <paramref name="engine"/>'s buffer: a query nested in another starts
    /// on the buffer the suspended one is on. Null for none, the ordinary
    /// case. A goal of theirs may be walking a chain the running activation
    /// is about to relink.</summary>
    internal List<Activation>? OthersOnBuffer(Activation engine)
    {
        List<Activation>? result = null;
        for (int i = _liveEngines.Count - 1; i >= 0; i--)
            if (_liveEngines[i].TryGetTarget(out var other) && !ReferenceEquals(other, engine)
                && ReferenceEquals(other.CurrentProgram, engine.CurrentProgram))
                (result ??= new List<Activation>()).Add(other);
        return result;
    }

    /// <summary>Pulls the first free chunk whose
    /// length is at least <paramref name="needed"/> off the chain
    /// table's free-list and returns its address; the chunk's tail
    /// (beyond <paramref name="needed"/> bytes) goes back on the list.
    /// Returns -1 when no fit is available, meaning the caller should
    /// fall back to <c>engine.AppendCode</c>. The free-list lives on the
    /// per-buffer <see cref="DynChainTable"/> (its addresses
    /// are buffer-relative), so chunks freed in one query are reusable
    /// by the next while that buffer is reused.</summary>
    private static string TraceFrames()
    {
        var sb = new System.Text.StringBuilder();
        int n = 0;
        foreach (string line in System.Environment.StackTrace.Split('\n'))
            if (line.Contains("Shumway.") && !line.Contains("TraceFrames()") && !line.Contains("FreeBytes") && !line.Contains("TryReuseFreeChunk") && n++ < 7)
                sb.Append(" <- ").Append(line.Trim().Replace("at Shumway.Embedding.", "").Split(" in ")[0]);
        return sb.ToString();
    }

    internal static int TryReuseFreeChunk(FreeCodeList freeChunks, int needed)
    {
        int addr = freeChunks.Take(needed);
        if (TraceFree && addr >= 0) System.Console.Error.WriteLine($"[REUSE] 0x{addr:X}+{needed}{TraceFrames()}");
        return addr;
    }

    /// <summary>Test hook: returns the absolute byte offset of clause
    /// <paramref name="clauseIndex"/>'s died slot in the running program,
    /// or <c>null</c> when no chain state exists. Used by tests
    /// to verify <c>retract</c> patches the slot.</summary>
    internal int? PeekDiedAddr(int functorId, int clauseIndex)
    {
        if (!_dynChainTable.Chains.TryGetValue(functorId, out var chain)) return null;
        if (clauseIndex < 0 || clauseIndex >= chain.Entries.Count) return null;
        return chain.Entries[clauseIndex].DiedOperandAddr;
    }

    /// <summary>Test hook: returns the absolute byte offset of clause
    /// <paramref name="clauseIndex"/>'s chain-instruction <c>&lt;next&gt;</c>
    /// operand in the running program, or <c>null</c> when no chain state
    /// exists. -1 when the clause was emitted without a chain instruction
    /// in front of it.</summary>
    internal int? PeekNextAddr(int functorId, int clauseIndex)
    {
        if (!_dynChainTable.Chains.TryGetValue(functorId, out var chain)) return null;
        if (clauseIndex < 0 || clauseIndex >= chain.Entries.Count) return null;
        return chain.Entries[clauseIndex].NextOperandAddr;
    }


    /// <summary>The table describing the host's current persistent buffer
    /// (<see cref="E._persistentProgram"/>). Reused across queries while the
    /// buffer is; replaced whenever the buffer is rebuilt or
    /// invalidated.</summary>
    private DynChainTable _dynChainTable = new();

    /// <summary>The chain table for the buffer <paramref name="engine"/> runs
    /// on, registered at query setup and kept on the activation, so a finished
    /// query's activation (and, once unshared, its table) is collectable.</summary>
    internal DynChainTable? GetChainTable(Activation engine)
        => engine.HostChainTable as DynChainTable;

    /// <summary>ADR-041 — dispatch-time clause selection for a
    /// dynamic chain (the <c>Activation.DynChainSelect</c> hook). Inspects the
    /// call's dereferenced first argument against the chain entries'
    /// first-argument keys. Returns an absolute jump address (exactly one
    /// candidate — the caller jumps there with no choice point), -1 (zero
    /// candidates — fail without walking the chain), or -2 (no selection).
    /// Selection includes logically-dead entries as candidates: their
    /// <c>check_visible</c> still runs at the jump target, and a sole-but-dead
    /// candidate correctly fails the call.</summary>
    /// <summary>Settable so a test can ask what the selector decided. The
    /// cost this guards is C# work per call, which no Prolog-level counter
    /// (inferences, heap cells) can see -- measuring it by the clock is
    /// measuring the machine, so the verdict itself is the observable.</summary>
    internal static bool DynSelDiag =
        System.Environment.GetEnvironmentVariable("SHUMWAY_DYNSEL_DIAG") == "1";

    /// <summary>Verdict tallies, counted only while <see cref="DynSelDiag"/>
    /// is on: a sole candidate jumped to, a call ruled out without walking,
    /// and a call handed back to the chain. Not interlocked -- diagnostic
    /// only, and an activation dispatches on one thread.</summary>
    internal static long SelSole, SelNone, SelDeclined;

    /// <summary>ADR-041, amendment, counted the same way: a call entered at
    /// the first of several candidates, a choice point moved on to the next
    /// candidate, and one that found none left.</summary>
    internal static long SelMany, SelNext, SelLast;

    /// <summary>Resumptions whose entry was found in the table's map, not
    /// as the one the selection last sent a choice point to.</summary>
    internal static long SelLookups;

    /// <summary>ADR-041, amendment: off (<c>SHUMWAY_DYNSEL_CANDIDATES=0</c>),
    /// a call with several candidates runs the chain from its head, as it
    /// did before. For measuring one against the other, and for tests.</summary>
    internal static bool IterateCandidates =
        System.Environment.GetEnvironmentVariable("SHUMWAY_DYNSEL_CANDIDATES") != "0";

    /// <summary>When nonzero, only this functor is tallied. The tallies are
    /// process-wide and a query dispatches more dynamic predicates than the
    /// one under test -- whatever a previously loaded library left in the
    /// prelude counts too, which is ambient and not reproducible.</summary>
    internal static int SelDiagFid;

    internal static void ResetSelCounters(int fid = 0)
    {
        SelSole = SelNone = SelDeclined = 0;
        SelMany = SelNext = SelLast = 0;
        SelLookups = 0;
        SnapBuilt = SnapCalls = SnapRetired = 0;
        SelDiagFid = fid;
    }

    private static int SelDiag(int fid, int result, string reason)
    {
        if (DynSelDiag)
        {
            if (SelDiagFid == 0 || fid == SelDiagFid)
            {
                if (result == -1) SelNone++; else SelDeclined++;
            }
            string name = "?";
            if (fid != 0)
            {
                var (atomId, ar) = FunctorTable.Lookup(fid);
                name = $"{AtomTable.GetById(atomId)?.Name}/{ar}";
            }
            Console.Error.WriteLine($"[dynsel] {name} -> {result} ({reason})");
        }
        return result;
    }

    internal int SelectDynChainCandidate(
        Activation engine, int trampolinePc,
        System.Collections.Generic.IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? predsByAddr)
    {
        var table = GetChainTable(engine);
        if (table is null) return SelDiag(0, -2, "no-table");
        // Fact tables: an entry point's chain, remembered for the
        // activation. Its program only grows while it runs, so an address
        // names one predicate for as long as the chain table is the same.
        var remembered = engine.HostDynCache as DynEntryCache;
        int fid;
        DynChainState? state;
        bool known = false;
        if (FactTables && remembered is not null
            && remembered.Slots[(trampolinePc >> 1) & DynEntryCache.Mask] is var slot
            && slot.Pc == trampolinePc && ReferenceEquals(slot.Table, table)
            && slot.State is { LiveCount: > 0 } slotState && slotState.IsAttachedTo(table))
        {
            fid = slot.Fid;
            state = slotState;
            known = true;
        }
        else
        {
            if (predsByAddr is not null
                && predsByAddr.TryGetValue(trampolinePc, out var pred))
                fid = pred.FunctorId;
            else if (!table.TrampolineFids.TryGetValue(trampolinePc, out fid))
                return SelDiag(0, -2, $"unknown-trampoline@{trampolinePc}");
            table.Chains.TryGetValue(fid, out state);
        }
        if (state is null || state.LiveCount == 0)
        {
            // ISO abolish/1: once abolished the predicate is undefined — a
            // new call (this dispatch) is an undefined-procedure call, so
            // it goes through the `unknown` flag exactly like any other
            // (error → existence_error; fail → plain failure, the
            // DEC-10/Arity behaviour abolish-then-call sources rely on).
            // Only tombstoned fids divert — declared-but-empty dynamics
            // and late helpers keep failing. Tombstone probe only on this
            // cold empty path, never on the per-call fast path. LUV holds:
            // older calls' live choice points re-check born/died against
            // their own view generation, not this entry point.
            if (E._dynStore.Abolished.Contains(fid)
                && Shumway.Core.UnknownProcedure.Fails(engine, fid))
                return SelDiag(fid, -1, "abolished");
            // Marked dynamic only by the implicit_dynamic scan: the linker
            // needed a trampoline, but nothing has declared or asserted this
            // predicate, so it is still undefined — the `unknown` flag decides
            // (error by default, fail under arity_compat). A really-declared
            // dynamic with an empty chain keeps failing, per ISO.
            if (E._dynStore.IsImplicitOnly(fid)
                && Shumway.Core.UnknownProcedure.Fails(engine, fid))
                return SelDiag(fid, -1, "implicit-only");
            return SelDiag(fid, -2, state is null ? "no-chain" : "empty-chain");
        }
        var entries = state.Entries;
        // Note: a 1-entry chain is not det by itself — its try_me_else points
        // at the fail-stub and that choice point survives a successful call
        // (Logtalk's freshly-asserted send-cache entries made every second
        // send report non-deterministic). A single entry is selected CP-free
        // below regardless of the first argument.
        var prog = engine.CurrentProgram;
        if (prog is null) return -2;

        // The call answered from the chain's table of facts, when it takes it.
        if (FactTables)
        {
            if (!known)
            {
                remembered ??= (DynEntryCache)(engine.HostDynCache = new DynEntryCache());
                remembered.Slots[(trampolinePc >> 1) & DynEntryCache.Mask] = new DynEntryCache.Slot(trampolinePc, fid, state, table);
            }
            // Asked already where the call was dispatched, and not taken.
            if (engine.FactNotTaken == fid) engine.FactNotTaken = -1;
            else if (TryAnswerFromTable(engine, state, fid, prog) is var fromTable and not -2) return fromTable;
        }

        // ADR-041, clause selection amendment: a predicate's calls go through the index
        // built over its chain, but for a call that may match a clause added
        // since: the snapshot does not hold it, and the call is selected on
        // the chain.
        var snapshot = state.Snapshot;
        // ADR-015: an index built for the other view reads other arguments.
        if (snapshot is not null && snapshot.FirstOnly != engine.ImmediateView)
        {
            state.RetireSnapshot();
            state.SnapshotRefused = false;
            snapshot = null;
        }
        bool usable = snapshot is not null && snapshot.UsableBy(engine);
        if (usable && (state.Outside == 0 || !MayMatchOutside(engine, state)))
        {
            uint wider = snapshot!.Unindexed == 0 ? 0 : BoundAmong(engine, snapshot.Unindexed);
            if (wider == 0)
            {
                if (DynSelDiag && (SelDiagFid == 0 || fid == SelDiagFid)) SnapCalls++;
                return Entered(engine, state, fid, snapshot.Entry);
            }
            // The call binds an argument the snapshot does not index. It is
            // built again with that one too: once per argument at most, since
            // the arguments calls bind are never forgotten.
            state.BoundArgs |= wider;
            state.RetireSnapshot();
            if (TryBuildSnapshot(engine, table, state, fid, prog) is { } rebuilt && rebuilt.UsableBy(engine))
            {
                if (DynSelDiag && (SelDiagFid == 0 || fid == SelDiagFid)) SnapCalls++;
                return Entered(engine, state, fid, rebuilt.Entry);
            }
        }
        else if (SnapshotsOn && state.LiveCount >= SnapshotMinClauses && (snapshot is null || usable))
        {
            // The snapshot indexes the arguments calls bind (a chain refused
            // for having no key among them gets another try with one more).
            if (state.UnseenArgs(fid) is var unseen and not 0
                && BoundAmong(engine, unseen) is var bound and not 0)
            {
                state.BoundArgs |= bound;
                state.SnapshotRefused = false;
            }
            // Built, or built again over the clauses added since the last one.
            if (state.Offered >= (long)SnapshotFactor * state.LiveCount && !state.SnapshotRefused)
            {
                state.RetireSnapshot();
                if (TryBuildSnapshot(engine, table, state, fid, prog) is { } built && built.UsableBy(engine))
                {
                    if (DynSelDiag && (SelDiagFid == 0 || fid == SelDiagFid)) SnapCalls++;
                    return Entered(engine, state, fid, built.Entry);
                }
            }
        }

        // A dynamic predicate's entry point is `enter_dynamic; execute <head>`,
        // and its head a chain instruction.
        if (trampolinePc + 6 > prog.Length) return SelDiag(fid, -2, "short-prog");
        int chainHead = Shumway.Core.BytecodeIO.ReadInt32(prog, trampolinePc + 2);
        if (chainHead < 0 || chainHead >= prog.Length) return SelDiag(fid, -2, "bad-head");
        var headOp = (Shumway.Core.Opcode)prog[chainHead];
        if (headOp != Shumway.Core.Opcode.TryMeElse) return SelDiag(fid, -2, $"head-op={headOp}");

        DynChainEntry? match;
        if (state.LiveCount == 1)
        {
            // Sole live clause: always the sole candidate, first arg
            // irrelevant. Retired entries may still sit in the list, which
            // is why this is the live head and not entries[0].
            match = state.FirstLive!;
        }
        else
        {
            // Call's first argument, dereferenced. Unbound → every clause is
            // a candidate → no selection.
            Cell a0 = engine.GetRegister(0);
            if (a0.Tag == Tag.Ref)
            {
                a0 = engine.GetHeap(engine.Deref(a0.AsHeapIndex));
                if (a0.Tag == Tag.Ref)
                {
                    state.Offered += state.LiveCount - 1;
                    return SelDiag(fid, -2, "unbound-a0");
                }
            }
            // A tag that keys nothing -- a float, a bigint -- cannot rule any
            // clause out, so every entry stays a candidate and there is more
            // than one of them (the sole-entry case returned above).
            if (DynFirstArgKey.OfCall(engine, a0) is not { } callKey)
            {
                state.Offered += state.LiveCount - 1;
                return SelDiag(fid, -2, "unkeyed-a0");
            }
            if (!state.SelectsByKey || !IterateCandidates)
            {
                if (state.NoCandidate(callKey)) return SelDiag(fid, -1, "no-candidate");
                if (!state.TrySoleCandidate(callKey, out match))
                    return SelDiag(fid, -2, "multi-candidate");
            }
            else
            {
                // Amendment: the candidates the call can see, in clause
                // order. None fails; one is entered with no choice point;
                // with more, the choice point's alternative is the second.
                long view = engine.CurrentViewGen;
                match = state.NextCandidate(callKey, null, view, prog);
                if (match is null) return SelDiag(fid, -1, "no-candidate");
                if (state.NextCandidate(callKey, match, view, prog) is { } second)
                {
                    int first = match.EntryAddr, alt = second.EntryAddr;
                    if (first < 0 || first >= prog.Length || alt < 0 || alt >= prog.Length)
                        return SelDiag(fid, -2, "bad-addr");
                    var firstOp = (Shumway.Core.Opcode)prog[first];
                    if (firstOp != Shumway.Core.Opcode.TryMeElse
                        && firstOp != Shumway.Core.Opcode.RetryMeElse)
                        return SelDiag(fid, -2, $"entry-op={firstOp}");
                    // Resumed there, the alternative moves the choice point
                    // on; a try_me_else would push another.
                    if ((Shumway.Core.Opcode)prog[alt] != Shumway.Core.Opcode.RetryMeElse)
                        return SelDiag(fid, -2, "alt-op");
                    engine.PushChoicePoint(FunctorTable.Lookup(fid).Arity, alt);
                    table.ResumeAt = second;
                    if (DynSelDiag && (SelDiagFid == 0 || fid == SelDiagFid)) SelMany++;
                    return first + ChainEntryHeaderSize(prog, first);
                }
            }
        }
        // Sole candidate. Its chunk must start with a chain instruction we
        // can skip (try_me_else / retry_me_else, incl. the 155f demoted-head
        // form); anything else (single-emission shapes) bails.
        int addr = match!.ChunkAddr >= 0 ? match.ChunkAddr : match.EntryAddr;
        if (addr < 0 || addr >= prog.Length) return SelDiag(fid, -2, "bad-addr");
        var op = (Shumway.Core.Opcode)prog[addr];
        if (op != Shumway.Core.Opcode.TryMeElse
            && op != Shumway.Core.Opcode.RetryMeElse) return SelDiag(fid, -2, $"entry-op={op}");
        if (DynSelDiag && (SelDiagFid == 0 || fid == SelDiagFid)) SelSole++;
        return addr + ChainEntryHeaderSize(prog, addr);
    }

    /// <summary>ADR-041, amendment (the <c>Activation.DynChainNext</c>
    /// hook): the entry a choice point resumed at <paramref name="entryPc"/>
    /// goes to next. Anything the index does not know answers
    /// <paramref name="physicalNext"/>, the entry's own link: the chain then
    /// runs as it always did, which is right and only slower.</summary>
    internal int NextDynChainCandidate(Activation engine, int entryPc, int physicalNext)
    {
        if (!IterateCandidates
            || GetChainTable(engine) is not { } table
            || engine.CurrentProgram is not { } prog)
            return physicalNext;
        DynChainEntry? entry = table.ResumeAt;
        bool remembered = entry is not null && entry.EntryAddr == entryPc
            && entry.Owner is { } owner && owner.IsAttachedTo(table);
        if (!remembered && !table.EntryAt.TryGetValue(entryPc, out entry)) return physicalNext;
        if (entry!.Owner is not { SelectsByKey: true } state) return physicalNext;
        Cell a0 = engine.GetRegister(0);
        if (a0.Tag == Tag.Ref) a0 = engine.GetHeap(engine.Deref(a0.AsHeapIndex));
        if (a0.Tag == Tag.Ref || DynFirstArgKey.OfCall(engine, a0) is not { } callKey)
            return physicalNext;
        bool tally = DynSelDiag && (SelDiagFid == 0 || state.DiagFid == SelDiagFid);
        if (tally && !remembered) SelLookups++;
        if (state.NextCandidate(callKey, entry, engine.CurrentViewGen, prog) is not { } next)
        {
            if (engine.DynamicFailStubAddr <= 0) return physicalNext;
            if (tally) SelLast++;
            return engine.DynamicFailStubAddr;
        }
        int addr = next.EntryAddr;
        if (addr < 0 || addr >= prog.Length
            || (Shumway.Core.Opcode)prog[addr] != Shumway.Core.Opcode.RetryMeElse)
            return physicalNext;
        if (tally) SelNext++;
        table.ResumeAt = next;
        return addr;
    }

    internal DynChainTable GetOrCreateChainTable(Activation engine)
    {
        if (engine.HostChainTable is DynChainTable table) return table;
        var fresh = new DynChainTable { Current = false, Attached = 1 };
        engine.HostChainTable = fresh;
        engine.WasmFactTables = fresh.FactImage;
        return fresh;
    }

    /// <summary>every engine born via SetupQueryFromTerm, weakly
    /// held (in birth order). Backs the dynamic-mutation broadcast: with
    /// nested queries (Logtalk's deferred <c>:- initialization</c> chains)
    /// several engines are suspended mid-execution at once, each on its own
    /// buffer; a mutation applied only to the mutating engine's buffer is
    /// invisible to the others when they resume (a parent never sees a
    /// child's <c>$lgt_loaded_file_</c> assert; a child baked a
    /// <c>$lgt_file_loading_stack_</c> entry the parent later retracts).
    /// SWI/GProlog get this for free from their single mutable code space;
    /// broadcasting to every live engine's buffer is the equivalent for our
    /// snapshot-per-query model. Collected engines are pruned as the list
    /// is walked; finished-but-uncollected engines receive harmless writes
    /// (and keep a to-be-reused buffer current).</summary>
    private readonly List<WeakReference<Activation>> _liveEngines = new();

    /// <summary>Activations a mutation has been broadcast to. One per
    /// mutation per suspended activation; zero when nothing is suspended,
    /// which is the ordinary case and used to be one per finished-but-
    /// uncollected query instead.</summary>
    internal long BroadcastTargets;

    internal void RegisterLiveEngine(Activation engine)
    {
        for (int i = _liveEngines.Count - 1; i >= 0; i--)
            if (!_liveEngines[i].TryGetTarget(out _)) _liveEngines.RemoveAt(i);
        _liveEngines.Add(new WeakReference<Activation>(engine));
    }

    /// <summary>The open activations of this engine: what may still resume
    /// into code the engine dropped or retired.</summary>
    internal IEnumerable<Activation> LiveActivations()
    {
        for (int i = _liveEngines.Count - 1; i >= 0; i--)
            if (_liveEngines[i].TryGetTarget(out var engine)) yield return engine;
    }

    /// <summary>Drops <paramref name="engine"/> when its query ends, so the
    /// list holds only open activations — and therefore, minus whichever one
    /// is running, exactly the suspended ones the broadcast is for.
    ///
    /// <para>Without this the list kept every finished-but-uncollected
    /// activation, and each of them took a full chain patch on every
    /// mutation: in a retract loop that was one wasted O(chain) walk per
    /// retract, for a query that had already returned and can never resume.
    /// The entries stay weak so a query whose enumerator is abandoned rather
    /// than disposed can still be collected.</para></summary>
    internal void UnregisterLiveEngine(Activation engine)
    {
        for (int i = _liveEngines.Count - 1; i >= 0; i--)
        {
            if (!_liveEngines[i].TryGetTarget(out var e) || ReferenceEquals(e, engine))
                _liveEngines.RemoveAt(i);
        }
        // Compiled code only this activation could resume into goes with it,
        // and so does the query's own code.
        E.IlPromotion.ReleaseRetiredUnreached();
        E.ReleaseQueryCode(engine);
        // Its code is dead: the query's region, and the buffer when it was
        // the last activation on a table the host has replaced.
        if (engine.HostQueryUnits is QueryUnits units)
        {
            engine.HostQueryUnits = null;
            foreach (var code in units.Literals) E._literalPools.Release(code);
            foreach (var atoms in units.Atoms) E.DropCode(atoms);
        }
        if (engine.HostChainTable is DynChainTable table)
        {
            engine.HostChainTable = null;
            engine.WasmFactTables = null;
            Detach(table);
        }
        E._literalPools.SweepIfDue();
    }

    /// <summary>Live engines other than <paramref name="except"/>, at most
    /// one per distinct chain table (two engines sharing a reused buffer
    /// share its table — the mutation must be applied once). Newest first.
    /// Returns null instead of an empty list on the common single-engine
    /// path so callers skip broadcast work entirely.</summary>
    internal List<Activation>? OtherLiveEnginesByTable(Activation except)
    {
        List<Activation>? result = null;
        // Made for the second table: every mutation asks, and a query alone
        // on its buffer finds none.
        HashSet<DynChainTable>? seen = null;
        var exceptTable = GetChainTable(except);
        for (int i = _liveEngines.Count - 1; i >= 0; i--)
        {
            if (!_liveEngines[i].TryGetTarget(out var e))
            {
                _liveEngines.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(e, except)) continue;
            if (GetChainTable(e) is not { } t || ReferenceEquals(t, exceptTable)
                || !(seen ??= new HashSet<DynChainTable>()).Add(t))
                continue;
            (result ??= new List<Activation>()).Add(e);
            BroadcastTargets++;
        }
        return result;
    }

    /// <summary>True when <paramref name="engine"/>'s program buffer is
    /// the host's current persistent buffer — i.e. no nested query rebuilt
    /// it since this engine's setup. Capture before any
    /// <c>engine.AppendCode</c> (growth reallocation changes the engine's
    /// reference; for an owner the post-growth sync keeps host and engine
    /// aligned). A mutation by a non-owner engine still patches the
    /// engine's own buffer (self-visibility — the Logtalk compiler must
    /// see its own asserts), but the host buffer misses it, so the caller
    /// must invalidate instead of syncing.</summary>
    internal bool EngineOwnsHostBuffer(Activation engine)
        => engine.CurrentProgram is not null
           && ReferenceEquals(engine.CurrentProgram, E._persistentProgram);

    /// <summary>Post-mutation buffer bookkeeping: an owner engine's growth
    /// is synced back to the host; a non-owner (stale) engine
    /// instead marks the host buffer for rebuild — the store already holds
    /// the mutation, and the next setup re-derives dispatch from it.</summary>
    internal void SyncOrInvalidateAfterMutation(Activation engine, bool ownedHostBuffer)
    {
        if (ownedHostBuffer) SyncPersistentFromEngine(engine);
        // The host's buffer does not hold it: laid out again from the store.
        // No clause of a module changed, so the derivation stays.
        else E.InvalidateLayout(statics: false, "mutation by a non-owner");
    }

    /// <summary>synchronises <see cref="E._persistentProgram"/>
    /// back from the running engine after a mid-query
    /// <see cref="Activation.AppendCode"/> may have reallocated and grown
    /// the buffer. PrologEngine holds its own reference to the buffer
    /// for the next query's two-buffer view; without this, that
    /// reference would be left pointing at the pre-grow stale buffer.
    /// Only valid for an engine that owns the host buffer — non-owner
    /// callers go through <see cref="SyncOrInvalidateAfterMutation"/>.
    /// </summary>
    internal void SyncPersistentFromEngine(Activation engine)
    {
        if (engine.CurrentProgram is null) return;
        if (E._persistentProgram is { } was && !ReferenceEquals(was, engine.CurrentProgram))
            E.CallSitesMoved(was, engine.CurrentProgram);
        E._persistentProgram = engine.CurrentProgram;
        E._persistentEnd = engine.ProgramEnd ?? new CodeEnd { Length = engine.ProgramLength };
    }

    /// <summary>Corruption tripwire — an in-place dynamic-chain patch was
    /// about to write through addresses that don't fit the live buffer's
    /// content (a stale chain record, a stale append position, or a reused
    /// chunk swallowing a live slot). Writing would splice the chain into
    /// itself — the self-pointing <c>retry_me_else</c> observed as an
    /// unbreakable dispatch/walk cycle. Report loudly (this is a
    /// should-never-happen event worth a bug report) and rebuild the
    /// predicate's dispatch from the clause store, which is authoritative
    /// — the running query then sees the correct clause set.</summary>
    internal void ChainCorruptionRecover(
        string site, Activation engine, int functorId, string detail)
    {
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(functorId);
        Console.Error.WriteLine(
            $"shumway: dynamic-chain tripwire at {site} for "
            + $"{Shumway.Core.AtomTable.GetById(atomId)?.Name}/{arity} ({detail}); "
            + "rebuilding the predicate's dispatch from the clause store.");
        if (E._inFidViewRebuild) return;   // already repairing this view
        E.InvalidatePersistent();
        E.RebuildEngineFidChainView(engine, functorId);
    }
}

internal sealed class DynChainState
{
    /// <summary>The chain in order. Read everywhere and indexed positionally
    /// (a clause index is a position here), so it stays a plain list; the
    /// buckets beside it are maintained by the mutators below and must be
    /// the only way it changes.</summary>
    public readonly TwoEndedList<DynChainEntry> Entries = new();

    // Dispatch-time selection asks "which clauses could match this first
    // argument", once per call. Answering it by walking the chain made that
    // O(clauses) per call, so a predicate grown and queried inside one query
    // -- which never gets the indexed recompile, since that happens at query
    // setup -- was quadratic. These give the answer in a lookup.
    //
    // ADR-041, amendment: a group holds its entries in clause order, and
    // keeps a retired one until the sweep takes it out of the chain: a call
    // that began before the retract still sees that clause, and a group
    // that dropped it at the retract would make the call skip it. A call
    // that began after every retract of its group goes by the live entries
    // alone, each one step from the last: a chain the sweep never reaches
    // keeps its retired entries for good, and a call must not walk them.
    private readonly Dictionary<DynFirstArgKey, DynKeyGroup> _byKey = new();
    private readonly DynKeyGroup _matchAnything = new();
    private readonly List<DynChainEntry> _retiredInGroups = new();

    /// <summary>ADR-041, clause selection amendment: the index the predicate's calls go
    /// through, and the clauses the selector has offered calls past each
    /// call's first since one was last built, which decide when to build the
    /// next. Refused: the chain's shape or its heads rule one out until it
    /// changes.</summary>
    public DynChainSnapshot? Snapshot;
    public long Offered;
    public bool SnapshotRefused;

    /// <summary>The chain's clauses as rows a call is answered from
    /// (<see cref="FactRowTable"/>); null while it has none.</summary>
    public FactRowTable? Rows;
    /// <summary>The image the chain's table is read through, once it has
    /// had one, the chain's place in it, and whether the image knows the
    /// table changed since it last read it.</summary>
    public FactTableImage? FactImage;
    public int FactImageSlot;
    public bool FactImageChanged;
    // Calls since the chain last had no table: one is built when they are
    // worth its rows.
    public int CallsWithoutTable;
    // The address of a proceed in the chain's code, where a call answered
    // from the rows continues; -1 when not looked for.
    public int ProceedAddr = -1;

    /// <summary>The arguments calls have come bound in, one bit each, kept
    /// when the chain changes: the snapshot indexes these alone. A predicate
    /// of more than 32 arguments has every bit.</summary>
    public uint BoundArgs;
    private uint _argBits;

    /// <summary>The arguments of <paramref name="fid"/> no call has bound yet.</summary>
    public uint UnseenArgs(int fid)
    {
        if (_argBits == 0)
        {
            int arity = FunctorTable.Lookup(fid).Arity;
            _argBits = arity >= 32 ? uint.MaxValue : (1u << arity) - 1;
            if (arity > 32) BoundArgs = uint.MaxValue;
        }
        return _argBits & ~BoundArgs;
    }

    /// <summary>Clauses added to the chain since the snapshot was built. It
    /// does not hold them: a call that may match one is selected on the
    /// chain.</summary>
    public int Outside;

    // The clause order the snapshot holds: what the chain held when it was built.
    private long _snapLo, _snapHi;

    public void SnapshotBuilt(DynChainSnapshot snapshot)
    {
        Snapshot = snapshot;
        Outside = 0;
        _snapLo = _firstSeq;
        _snapHi = _lastSeq;
    }

    /// <summary>Whether a call keyed <paramref name="callKey"/>, with this
    /// view, may match a clause added since the snapshot was built.</summary>
    /// <summary>ADR-015: whether a clause of the chain has a float for its
    /// first argument, which the index of compiled code cannot tell from a
    /// variable.</summary>
    public bool HasFloatKeys => _byKey.ContainsKey(DynFirstArgKey.AFloat);

    public bool HasOutside(DynFirstArgKey callKey, long view)
        => (_byKey.TryGetValue(callKey, out var keyed) && keyed.HasOutside(_snapLo, _snapHi, view))
           || _matchAnything.HasOutside(_snapLo, _snapHi, view);

    // The sweep, the chain cleared or detached. A retracted clause stays a
    // leaf of the snapshot, and its check_visible turns away the calls that
    // see the retract.
    private void ChainChanged()
    {
        Offered = 0;
        SnapshotRefused = false;
        RetireSnapshot();
    }

    // An assertz or an asserta: the snapshot stays, for the calls that cannot
    // match the new clause.
    private void ChainGrew()
    {
        SnapshotRefused = false;
        if (Snapshot is not null) Outside++;
    }

    /// <summary>ADR-015, amendment of 2026-12-07: snapshots retired whose code
    /// is not released yet, which a call may still be in; and the floor of the
    /// calls of the predicate in code that holds its clauses.</summary>
    public List<DynChainSnapshot>? Retired;
    public HeldFloor? Floor;
    /// <summary>ADR-015: a call under arity_compat has left a choice point
    /// over this chain's fact table at some time.</summary>
    public bool TableCursors;

    public void RetireSnapshot()
    {
        if (Snapshot is not { } snapshot) return;
        Snapshot = null;
        (Retired ??= new()).Add(snapshot);
        snapshot.Retire();
        if (DynamicCodePatcher.DynSelDiag
            && (DynamicCodePatcher.SelDiagFid == 0 || DiagFid == DynamicCodePatcher.SelDiagFid))
            DynamicCodePatcher.SnapRetired++;
    }
    // Clause order: an append counts up, a prepend down, each by a stride
    // that leaves room for the clauses linked in between two others.
    private long _lastSeq, _firstSeq = 1;
    private const long SeqStride = 1L << 20;
    // Each entry of this chain by the address of its chain instruction: the
    // table's map, once the chain is registered in it.
    private Dictionary<int, DynChainEntry>? _entryAt;
    // Entries with no chain instruction of their own to resume at.
    private int _unaddressed;

    /// <summary>For the selector's tallies only.</summary>
    public int DiagFid;

    /// <summary>Whether a choice point can be sent from one candidate to the
    /// next: the flat chain, every entry with an address to resume at.</summary>
    public bool SelectsByKey => _unaddressed == 0;

    /// <summary>Whether the chain is registered in <paramref name="table"/>:
    /// then each entry still in its groups is in the table's map, at its
    /// own address.</summary>
    public bool IsAttachedTo(DynChainTable table) => ReferenceEquals(_entryAt, table.EntryAt);

    public void Attach(Dictionary<int, DynChainEntry> entryAt)
    {
        _entryAt = entryAt;
        foreach (var e in Entries)
            if (e.Owner == this && e.EntryAddr >= 0) entryAt[e.EntryAddr] = e;
        foreach (var e in _retiredInGroups)
            if (e.EntryAddr >= 0) entryAt[e.EntryAddr] = e;
    }

    public void Detach()
    {
        ChainChanged();
        if (_entryAt is not { } map) return;
        FactImage?.Forget(this);
        foreach (var e in Entries) Forget(map, e);
        foreach (var e in _retiredInGroups) Forget(map, e);
        _entryAt = null;
    }

    private static void Forget(Dictionary<int, DynChainEntry> map, DynChainEntry e)
    {
        if (e.EntryAddr >= 0 && map.TryGetValue(e.EntryAddr, out var known) && ReferenceEquals(known, e))
            map.Remove(e.EntryAddr);
    }

    /// <summary>Whether a call whose view of the database is
    /// <paramref name="view"/> sees a clause retracted since the last sweep.</summary>
    public bool HoldsRetiredVisibleAt(long view, byte[] prog)
    {
        foreach (var e in _retiredInGroups)
            if (VisibleAt(e, view, prog)) return true;
        return false;
    }

    /// <summary>Whether <paramref name="addr"/> is where a live clause's
    /// chunk starts.</summary>
    public bool IsLiveEntryAt(int addr)
    {
        foreach (var e in Entries)
            if (!e.Retired && e.ChunkAddr == addr) return true;
        return false;
    }

    /// <summary>The entries the sweep has just taken out of the chain leave
    /// the groups: no choice point can be among them any more.</summary>
    public void DropSwept()
    {
        ChainChanged();
        foreach (var e in _retiredInGroups)
        {
            if (e.Owner != this) continue;
            var group = e.Key.MatchesEverything ? _matchAnything
                : _byKey.TryGetValue(e.Key, out var g) ? g : null;
            if (group is not null)
            {
                group.Drop(e);
                if (group.Count == 0 && !e.Key.MatchesEverything) _byKey.Remove(e.Key);
            }
            if (e.EntryAddr < 0) _unaddressed--;
            else if (_entryAt is { } map) Forget(map, e);
            e.Owner = null;
            e.Group = null;
        }
        _retiredInGroups.Clear();
    }

    /// <summary>The first entry after <paramref name="afterSeq"/> in clause
    /// order that a call keyed <paramref name="callKey"/> could match and
    /// that the call's view of the database holds; null for none.</summary>
    public DynChainEntry? NextCandidate(DynFirstArgKey callKey, DynChainEntry? after, long view, byte[] prog)
    {
        // A call walking its candidates resumes at one keyed as it is: that
        // entry's group is the call's, with no lookup.
        DynKeyGroup? keyed = after is not null && after.Key == callKey ? after.Group : null;
        if (keyed is null) _byKey.TryGetValue(callKey, out keyed);
        if (after is null && (keyed?.Live ?? 0) + _matchAnything.Live is > 1 and var offered)
            Offered += offered - 1;
        var a = keyed is null ? default
            : keyed.After(after, view, mine: after is not null && after.Key == callKey);
        var b = _matchAnything.Count == 0 ? default
            : _matchAnything.After(after, view, mine: after is not null && after.Key.MatchesEverything);
        while (true)
        {
            DynChainEntry? x = a.Current, y = b.Current;
            if (x is null && y is null) return null;
            DynChainEntry e;
            if (y is null || (x is not null && x.Seq < y.Seq)) { e = x!; a.MoveNext(); }
            else { e = y; b.MoveNext(); }
            if (VisibleAt(e, view, prog)) return e;
        }
    }

    // What the entry's check_visible would decide. Where its stamps cannot
    // be read it counts as visible, and its own check has the last word.
    internal static bool VisibleAt(DynChainEntry e, long view, byte[] prog)
    {
        int died = e.DiedOperandAddr;
        if (died < sizeof(long) || died + sizeof(long) > prog.Length) return true;
        return Shumway.Core.BytecodeIO.ReadInt64(prog, died - sizeof(long)) <= view
            && Shumway.Core.BytecodeIO.ReadInt64(prog, died) > view;
    }

    // Dead-chain reclamation asks "is any choice point sitting inside this
    // chain". It answered that by building a set of every chunk address in
    // the chain, per fire -- O(clauses) of allocation and hashing to answer a
    // question that is almost always no, which was the single biggest cost of
    // a drain. These bounds, maintained as entries come and go, let the CP
    // scan reject an address without touching the chain at all; only an
    // address that falls inside the range needs the exact set. They are a
    // conservative envelope (other predicates' chunks can lie between ours),
    // never a verdict.
    public int MinChunkAddr = int.MaxValue;
    public int MaxChunkAddr = int.MinValue;

    /// <summary>Brings an address into the envelope. The live entries do this
    /// themselves; the head and the dead chunks are added by the caller that
    /// records them.</summary>
    // Reclamation refuses a chain holding any clause emitted inside a source
    // block, because such a chunk is not individually relocatable. Answering
    // that by walking every entry, on every sweep, was O(clauses) per four
    // retracts -- invisible under 32,000 clauses and 64% of a 128,000-clause
    // drain. It is a count.
    public int SourceBlockEntries;

    // The dead clauses the next reclaim attempt waits for
    // (PrologEngine.TryReclaimDeadDynamicChain).
    public int ReclaimAt;

    public void WidenBounds(int addr)
    {
        if (addr < 0) return;
        if (addr < MinChunkAddr) MinChunkAddr = addr;
        if (addr > MaxChunkAddr) MaxChunkAddr = addr;
    }

    // Retracting patches the died slot of every entry holding the retracted
    // clause, which meant walking the whole chain per retract. Knowing how
    // many entries hold a clause is enough to skip that walk: exactly one
    // means a position hint can be trusted outright, because there is nothing
    // else to find.
    private readonly Dictionary<Clause, int> _entriesPerClause = new();

    // Bypassing a retired entry in the bytecode must wait for the sweep (a
    // live choice point may still resume into it), so each retirement records
    // the one link that will need re-making: the address of the nearest live
    // predecessor's <next> operand, captured while the live list still knows
    // it, and the address of the retired chunk's own. The sweep replays the
    // records in order, reading the retired chunk's <next> slot for the
    // continuation -- reading it at replay time is what keeps a chunk
    // appended after the retirement connected, because the append patched
    // exactly that slot.
    public DynChainEntry? FirstLive, LastLive;
    public int LiveCount;
    // The live entries whose clause has a body.
    public int LiveRules;

    // The live entries change in AppendEntry, PrependEntry, InsertEntry,
    // RetireEntry and ClearEntries alone, and each counts here. With the store's stamp it
    // says whether the chain still holds what it was last compared with.
    public int LiveChanges;
    private long _sameAsStoreAt = -1;
    private int _sameAsStoreLive = -1;

    /// <summary>Whether the chain was found to hold the store's clauses at
    /// <paramref name="storeStamp"/> and its live entries are the ones it
    /// had then.</summary>
    public bool KnownSameAsStore(long storeStamp)
        => _sameAsStoreAt == storeStamp && _sameAsStoreLive == LiveChanges;

    public void NoteSameAsStore(long storeStamp)
    {
        _sameAsStoreAt = storeStamp;
        _sameAsStoreLive = LiveChanges;
    }

    /// <summary>The chain has just taken or retired the entry of
    /// <paramref name="clause"/>. When that is the store's last change, and
    /// the chain held the store's clauses before it and changed in nothing
    /// else, it holds them still: a predicate a goal keeps changing is not
    /// compared whole after every load.</summary>
    public void FollowStore(DynamicClauseStore.Change last, Clause clause, bool added)
    {
        if (last.Added == added && ReferenceEquals(last.Clause, clause)
            && _sameAsStoreAt == last.Before && _sameAsStoreLive == LiveChanges - 1)
            NoteSameAsStore(last.At);
    }
    public int RetiredCount;
    public readonly List<(int PrevAddr, int NextAddr)> PendingBypass = new();

    /// <summary>The single live entry holding a clause, or nothing while the
    /// clause has none or has ever had more than one -- the walk decides
    /// those. It is what lets a retract retire its entry without scanning
    /// the chain for it.</summary>
    // Keyed by the clause itself: a Clause is equal only to itself.
    private readonly Dictionary<Clause, DynChainEntry?> _byClause = new();

    public bool TryGetSoleEntry(Clause c, out DynChainEntry? sole)
    {
        sole = null;
        if (!_byClause.TryGetValue(c, out var e) || e is null || e.Retired)
            return false;
        sole = e;
        return true;
    }

    /// <summary>Marks <paramref name="e"/> retired in place. No position
    /// moves; the entry leaves the live list, the buckets, and the sole-entry
    /// map, and the link that fed it is recorded for the sweep.</summary>
    /// <param name="died">The generation the retract stamped the clause
    /// with: a call that began at it or later does not see the clause.</param>
    public void RetireEntry(DynChainEntry e, long died = long.MaxValue)
    {
        if (e.Retired) return;
        e.Retired = true;
        // With no table, a clause leaving takes a call back: a predicate
        // emptied and filled again between a few calls never earns one.
        if (Rows is { } rowsOnRetire)
        {
            if (!rowsOnRetire.Retire(e, died)) { Rows = null; CallsWithoutTable = 0; }
        }
        else if (CallsWithoutTable > 0) CallsWithoutTable--;
        LiveChanges++;
        RetiredCount++;
        CountDown(e.Clause);
        if (e.ChunkAddr < 0) SourceBlockEntries--;
        if (_byClause.TryGetValue(e.Clause, out var known)
            && ReferenceEquals(known, e))
            _byClause.Remove(e.Clause);
        // It stays in its group until the sweep (DropSwept).
        if (e.Key.MatchesEverything) _matchAnything.Retire(e, died);
        else if (_byKey.TryGetValue(e.Key, out var bucket)) bucket.Retire(e, died);
        _retiredInGroups.Add(e);
        int prevAddr = e.PrevLive is { } pl ? pl.NextOperandAddr
            : HeadClauseAddr >= 0 ? HeadClauseAddr + 1 : -1;
        PendingBypass.Add((prevAddr, e.NextOperandAddr));
        if (e.PrevLive is { } pv) pv.NextLive = e.NextLive; else FirstLive = e.NextLive;
        if (e.NextLive is { } nx) nx.PrevLive = e.PrevLive; else LastLive = e.PrevLive;
        e.PrevLive = e.NextLive = null;
        LiveCount--;
        if (e.Clause.Kind != ClauseKind.Fact) LiveRules--;
    }

    /// <summary>Drops the retired entries once they reach half the list --
    /// proportional, so each pass pays for the retirements that caused it.
    /// Only with no bypass pending: the records reference entries, and the
    /// verification watermark is positional.</summary>
    public void CompactEntries()
    {
        if (RetiredCount == 0 || PendingBypass.Count > 0) return;
        int w = 0, keptBefore = 0, verifiedKept = 0;
        for (int r = 0; r < Entries.Count; r++)
        {
            if (Entries[r].Retired) continue;
            // Verification is per entry and position-independent, so a
            // survivor of the verified range is still verified at its new
            // position -- resetting to zero here made every compaction force
            // a full re-verify at the next sweep.
            if (r < VerifiedFrom) keptBefore++;
            else if (r < VerifiedCount) verifiedKept++;
            Entries[w++] = Entries[r];
        }
        Entries.RemoveLast(Entries.Count - w);
        RetiredCount = 0;
        VerifiedFrom = keptBefore;
        VerifiedCount = keptBefore + verifiedKept;
    }

    // Reclamation validates every entry's cached byte offsets against the live
    // buffer before touching it. An entry's offsets cannot move while the
    // buffer is the same array object -- growing it reallocates, and an
    // in-place patch writes bytes without moving anything -- so entries
    // already validated against this buffer stay valid, and only the ones
    // added since need looking at. Checking all of them per sweep was
    // O(clauses) on every fourth retract.
    //
    // The validated entries are those from VerifiedFrom up to VerifiedCount:
    // a range, not a count from the first, because an entry is added at
    // either end. One added in front moves the range up by one; counted from
    // the first, it left none validated, and every asserta had the whole
    // chain looked at again.
    public byte[]? VerifiedProgram;
    public int VerifiedFrom;
    public int VerifiedCount;

    public void ResetVerification() { VerifiedProgram = null; VerifiedFrom = 0; VerifiedCount = 0; }

    public int EntriesHolding(Clause c)
        => _entriesPerClause.TryGetValue(c, out int n) ? n : 0;

    private void CountUp(Clause c)
        => _entriesPerClause[c] = EntriesHolding(c) + 1;

    private void CountDown(Clause c)
    {
        int n = EntriesHolding(c) - 1;
        if (n <= 0) _entriesPerClause.Remove(c);
        else _entriesPerClause[c] = n;
    }

    /// <summary>Appending patches the old tail's link itself, so it leaves no
    /// stale link behind it.</summary>
    public void AppendEntry(DynChainEntry e)
    {
        ChainGrew();
        if (Rows is { } rowsOnAppend && !rowsOnAppend.Append(e, first: false)) Rows = null;
        Entries.Add(e); Index(e, first: false); WidenBounds(e.ChunkAddr); CountUp(e.Clause);
        if (e.ChunkAddr < 0) SourceBlockEntries++;
        if (!_byClause.TryAdd(e.Clause, e)) _byClause[e.Clause] = null;
        e.PrevLive = LastLive;
        if (LastLive is { } t) t.NextLive = e; else FirstLive = e;
        LastLive = e;
        LiveCount++;
        if (e.Clause.Kind != ClauseKind.Fact) LiveRules++;
        LiveChanges++;
    }

    /// <summary>Prepending shifts every position up by one, and patches the
    /// head link itself. <paramref name="oldHeadAddr"/>: the chunk the chain
    /// started at, which now follows this one; -1 for none.</summary>
    public void PrependEntry(DynChainEntry e, int oldHeadAddr)
    {
        ChainGrew();
        if (Rows is { } rowsOnPrepend && !rowsOnPrepend.Append(e, first: true)) Rows = null;
        // A head that holds no live clause (the empty stub, or a retired
        // entry: a head retires in place, its record bypasses nothing) is
        // now behind this entry, where every dispatch would walk it. The
        // record goes after the pending ones, which settle its <next> first.
        // Without it a stack kept with asserta and retract grows the chain
        // by a dead clause per pop. A first live entry with no address
        // known counts as the head: linking past a live clause loses it.
        bool oldHeadLive = FirstLive is { } first
            && (first.ChunkAddr == oldHeadAddr || first.NextOperandAddr - 1 == oldHeadAddr
                || (first.ChunkAddr < 0 && first.NextOperandAddr <= 0));
        if (oldHeadAddr >= 0 && !oldHeadLive && e.NextOperandAddr > 0)
        {
            PendingBypass.Add((e.NextOperandAddr, oldHeadAddr + 1));
            // Still in the chain until the sweep: a choice point may rest on it.
            WidenBounds(oldHeadAddr);
        }
        Entries.AddFirst(e); Index(e, first: true); WidenBounds(e.ChunkAddr); CountUp(e.Clause);
        if (e.ChunkAddr < 0) SourceBlockEntries++;
        if (!_byClause.TryAdd(e.Clause, e)) _byClause[e.Clause] = null;
        e.NextLive = FirstLive;
        if (FirstLive is { } h) h.PrevLive = e; else LastLive = e;
        FirstLive = e;
        LiveCount++;
        if (e.Clause.Kind != ClauseKind.Fact) LiveRules++;
        LiveChanges++;
        // The new entry is at 0 and the validated ones are each one place up.
        if (VerifiedCount > VerifiedFrom)
        {
            VerifiedFrom++;
            VerifiedCount++;
        }
    }

    /// <summary>A clause linked in between two live entries (ADR-015,
    /// amendment of 2026-12-07). <paramref name="position"/> is right after
    /// the entry whose <c>next</c> now names it.
    /// The caller has made room for it (<see cref="MakeRoomAt"/>).</summary>
    public void InsertEntry(int position, DynChainEntry e, DynChainEntry prevLive, DynChainEntry nextLive)
    {
        // A snapshot holds a range of clause order, and this clause is inside it.
        ChainChanged();
        // So does the table of facts, whose rows are in clause order.
        Rows = null;
        // Between its neighbours in the chain, the retired ones included:
        // they are still in their groups, in this order.
        long before = Entries[position - 1].Seq;
        e.Owner = this;
        e.Seq = before + (Entries[position].Seq - before) / 2;
        Entries.Insert(position, e);
        DynKeyGroup group = GroupOf(e);
        group.Insert(e);
        EntryIndexed(e, group);
        WidenBounds(e.ChunkAddr); CountUp(e.Clause);
        if (e.ChunkAddr < 0) SourceBlockEntries++;
        if (!_byClause.TryAdd(e.Clause, e)) _byClause[e.Clause] = null;
        e.PrevLive = prevLive;
        e.NextLive = nextLive;
        prevLive.NextLive = e;
        nextLive.PrevLive = e;
        LiveCount++;
        if (e.Clause.Kind != ClauseKind.Fact) LiveRules++;
        LiveChanges++;
        if (VerifiedCount > position) VerifiedCount = position;
    }

    /// <summary>Whether a clause can take a place in clause order between
    /// the entries at <paramref name="position"/> - 1 and
    /// <paramref name="position"/>. With no number left between theirs the
    /// chain is numbered again, which keeps every group in its order. False
    /// when a group holds an entry the list does not, which this cannot
    /// number: the caller builds the chain again.</summary>
    public bool MakeRoomAt(int position)
    {
        if (position <= 0 || position >= Entries.Count) return false;
        if (Entries[position].Seq - Entries[position - 1].Seq >= 2) return true;
        int grouped = _matchAnything.Count, listed = 0;
        foreach (DynKeyGroup group in _byKey.Values) grouped += group.Count;
        foreach (DynChainEntry x in Entries)
            if (x.Owner == this) listed++;
        if (grouped != listed) return false;
        // The snapshot's range is in the old numbers, and the caller may
        // give up before it links the clause.
        ChainChanged();
        long seq = 0;
        foreach (DynChainEntry x in Entries) x.Seq = seq += SeqStride;
        _firstSeq = SeqStride;
        _lastSeq = seq;
        return true;
    }

    /// <summary>The live entry holding <paramref name="c"/>; null when it has
    /// none, or more than one.</summary>
    public DynChainEntry? LiveEntryOf(Clause c)
    {
        if (TryGetSoleEntry(c, out var sole)) return sole;
        DynChainEntry? found = null;
        for (var e = FirstLive; e is not null; e = e.NextLive)
            if (ReferenceEquals(e.Clause, c))
            {
                if (found is not null) return null;
                found = e;
            }
        return found;
    }

    public void ClearEntries()
    {
        ChainChanged();
        Rows = null;
        FactImage?.Touch(this);
        CallsWithoutTable = 0;
        if (_entryAt is { } map)
        {
            foreach (var e in Entries) Forget(map, e);
            foreach (var e in _retiredInGroups) Forget(map, e);
        }
        foreach (var e in Entries) { e.Owner = null; e.Group = null; }
        foreach (var e in _retiredInGroups) { e.Owner = null; e.Group = null; }
        _retiredInGroups.Clear();
        _unaddressed = 0;
        _lastSeq = 0;
        _firstSeq = 1;
        Entries.Clear();
        _entriesPerClause.Clear();
        _byClause.Clear();
        SourceBlockEntries = 0;
        FirstLive = LastLive = null;
        LiveCount = 0;
        LiveRules = 0;
        LiveChanges++;
        RetiredCount = 0;
        PendingBypass.Clear();
        ResetVerification();
        MinChunkAddr = int.MaxValue;
        MaxChunkAddr = int.MinValue;
        _byKey.Clear();
        _matchAnything.Clear();
    }

    private void Index(DynChainEntry e, bool first)
    {
        e.Owner = this;
        e.Seq = first ? (_firstSeq -= SeqStride) : (_lastSeq += SeqStride);
        DynKeyGroup group = GroupOf(e);
        if (first) group.AddFirst(e); else group.AddLast(e);
        EntryIndexed(e, group);
    }

    private DynKeyGroup GroupOf(DynChainEntry e)
    {
        DynKeyGroup group = _matchAnything;
        if (!e.Key.MatchesEverything && !_byKey.TryGetValue(e.Key, out group!))
            _byKey[e.Key] = group = new DynKeyGroup();
        return group;
    }

    private void EntryIndexed(DynChainEntry e, DynKeyGroup group)
    {
        e.Group = group;
        if (e.EntryAddr < 0) _unaddressed++;
        else if (_entryAt is { } map) map[e.EntryAddr] = e;
    }

    /// <summary>The live clauses a call with this key could match: the ones
    /// keyed the same, plus the ones that match anything. Returns false when
    /// there is not exactly one. For a chain that does not select by key
    /// (<see cref="SelectsByKey"/>): zero means fail outright, more than one
    /// means let the chain run.</summary>
    public bool TrySoleCandidate(DynFirstArgKey callKey, out DynChainEntry? sole)
    {
        _byKey.TryGetValue(callKey, out var bucket);
        int keyed = bucket?.Live ?? 0;
        if (keyed + _matchAnything.Live != 1) { sole = null; return false; }
        sole = keyed == 1 ? bucket!.FirstLive : _matchAnything.FirstLive;
        return sole is not null;
    }

    /// <summary>True when no live clause could match -- the call fails without
    /// touching the chain.</summary>
    public bool NoCandidate(DynFirstArgKey callKey)
        => _matchAnything.Live == 0 && !(_byKey.TryGetValue(callKey, out var bucket) && bucket.Live > 0);
    /// <summary>Absolute byte position of the operand at the bytecode
    /// tail of this predicate's chain — the <c>&lt;next&gt;</c> of
    /// either the latest-appended clause's <c>retry_me_else</c>, or
    /// (for never-asserted dynamic predicates) the empty-stub clause's
    /// <c>try_me_else</c>. <c>assertz</c> writes the new clause's
    /// chunk address here to link it onto the chain, then updates
    /// this to point at the new clause's own <c>&lt;next&gt;</c>
    /// operand. -1 when the predicate's last instruction is
    /// <c>trust_me</c> (paso-3 emission without a fail-stub) — those
    /// predicates fall back to the chunk-C recompile path.</summary>
    public int TailNextAddr = -1;
    /// <summary>Absolute byte position of the trampoline's
    /// <c>execute &lt;chain-head&gt;</c> operand — the 4-byte address
    /// asserta patches to install a new chain head. -1 when there is
    /// no trampoline.</summary>
    public int TrampolineExecuteOperandAddr = -1;
    /// <summary>Absolute byte position of the current chain head's
    /// chain instruction (a <c>try_me_else</c>). asserta in-place
    /// rewrites this byte from <c>try_me_else</c> (9 bytes) to
    /// <c>retry_me_else &lt;same-next&gt;</c> (5 bytes) + 4 nops,
    /// demoting the old head into a regular middle clause without
    /// shifting anything.</summary>
    public int HeadClauseAddr = -1;

    /// <summary>Chunk-150 free-list staging: the bytecode regions
    /// of clauses that have been retracted or abolished and so are
    /// candidates for the engine-wide free list. Populated by
    /// <c>retract</c> / <c>abolish</c>; drained by
    /// <c>garbage_collect_clauses</c> into the engine-wide
    /// free-list (persistent across queries) where the
    /// next <c>assertz</c> / <c>asserta</c> can reuse the bytes
    /// instead of extending the program buffer.</summary>
    public readonly List<(int Addr, int Length)> DeadChunks = new();

    /// <summary>The dead clause a sweep left because it is the chain's head; the
    /// first sweep after another head takes its place frees its bytes.</summary>
    public (int Addr, int Length)? DeadHead;
}
/// <summary>dynamic-chain metadata,
/// one table per persistent buffer. Chain state records absolute byte
/// offsets into one specific buffer, but nested queries (a deferred
/// <c>:- initialization</c> goal running QueryAll from inside a
/// mid-query consult — Logtalk's loader files nest these many levels
/// deep) rebuild the persistent buffer while outer engines are still
/// executing on their older buffers. A single host-level table would
/// describe only the newest buffer — a resumed outer engine's assertz
/// would then patch new-buffer offsets into its old buffer (the
/// 0xCF / ArgumentOutOfRange corruption family), or, with the
/// staleness guards, skip the patch and lose same-query visibility of
/// its own assert (the Logtalk conditional-compilation failure). So
/// each Activation is associated at query setup with the table describing
/// its buffer, and every in-place mutation resolves chain state
/// through the engine performing it. The free-chunk list rides along
/// because its addresses are equally buffer-relative. SWI / GProlog
/// sidestep all of this with a single mutable code space; the
/// per-engine table is the equivalent alignment for our
/// snapshot-per-query model, with <see cref="_dynamicClauses"/> as
/// the authoritative store bridging buffer generations.</summary>
internal sealed class DynChainTable
{
    public readonly Dictionary<int, DynChainState> Chains = new();

    /// <summary>ADR-054, fact tables amendment: the tables of these chains
    /// as a WebAssembly module reads them.</summary>
    public readonly FactTableImage FactImage = new();

    /// <summary>ADR-049 (point 17): the copies of dynamic predicates' snapshots
    /// in this table's buffer, a wasm tier's shadow region or one a load laid
    /// for compiled code running in a snapshot, with the snapshot each holds.</summary>
    public List<SnapshotCopy>? SnapshotCopies;

    /// <summary>ADR-041, amendment: every entry of the chains of this table
    /// by the address of its chain instruction, which is what a choice point
    /// inside a chain holds. Each chain keeps its own entries in it
    /// (<see cref="DynChainState.Attach"/>).</summary>
    public readonly Dictionary<int, DynChainEntry> EntryAt = new();

    /// <summary>The entry the selection last sent a choice point to. A call
    /// walking its candidates resumes exactly there next, and this finds it
    /// without <see cref="EntryAt"/>: it counts only while the entry is in
    /// its chain's groups and the chain is this table's, which is when the
    /// map holds it at that address.</summary>
    public DynChainEntry? ResumeAt;

    public void Register(int functorId, DynChainState chain)
    {
        Drop(functorId);
        Chains[functorId] = chain;
        chain.DiagFid = functorId;
        chain.Attach(EntryAt);
    }

    public void Drop(int functorId)
    {
        if (Chains.Remove(functorId, out var old)) old.Detach();
    }

    public void DropAll()
    {
        foreach (var chain in Chains.Values) chain.Detach();
        Chains.Clear();
    }

    /// <summary>The holes of dead code in this table's buffer.
    /// <c>garbage_collect_clauses</c> moves a predicate's
    /// <see cref="DynChainState.DeadChunks"/> here; the next <c>assertz</c> /
    /// <c>asserta</c> takes a hole that fits instead of extending the program
    /// buffer via <c>engine.AppendCode</c>.</summary>
    public readonly FreeCodeList FreeChunks = new();

    /// <summary>live-linked static
    /// predicates' unresolved call sites (absolute operand position in
    /// this table's buffer, callee fid), accumulated across the consult
    /// batches linked into it so a forward reference (batch N calls a
    /// predicate a later batch M&gt;N defines) is re-patched once M
    /// links. Per-buffer because the positions are buffer offsets —
    /// with the consult broadcast, batches land in several engines'
    /// buffers, each with its own positions.</summary>
    public List<(int AbsPos, int FunctorId)>? LiveConsultUnresolved;

    /// <summary>ADR-015 (amendment of 2026-12-03): the calls a load in a goal
    /// rewrote in running code: where the instruction that makes the call is,
    /// whether it is a last call, and the functor it called before.</summary>
    public List<(int At, bool Last, int OldFid)>? PatchedCalls;

    /// <summary>The copies of rule helpers linked into this buffer while a
    /// query ran, with the compile each came from: a query whose setup linked
    /// the helper into its own code calls the copy from what it asserts
    /// (PrologEngine.TryMaterializeAssertHelper).</summary>
    public Dictionary<int, (Shumway.Compiler.Wam.CompiledPredicate Pred, int Addr)>? HelperCopies;

    /// <summary>ADR-041 — trampolines materialised mid-query (live consult /
    /// runtime auto-promotion): absolute <c>enter_dynamic</c> address → functor
    /// id. Setup-emitted trampolines resolve through the per-query
    /// PredicatesByAddress map; these are appended after setup, so the clause
    /// selector needs its own lookup.</summary>
    public readonly Dictionary<int, int> TrampolineFids = new();

    /// <summary>The code units of this buffer that name pool literals, the
    /// clause chunks by address (DynamicCodePatcher.NoteCodeUnit).</summary>
    public List<byte[]>? LiteralUnits;
    public Dictionary<int, ArraySegment<byte>>? LiteralChunks;
    /// <summary>The parts of a laid-out region outside its clauses' chunks.</summary>
    public List<ArraySegment<byte>>? LiteralRanges;
    /// <summary>The atoms the code units of this buffer claim (ADR-003), the
    /// clause chunks by address with their end.</summary>
    public List<int[]>? AtomUnits;
    public Dictionary<int, (int End, int[] Atoms)>? AtomChunks;

    /// <summary>The version of each predicate laid in whole (NoteLinkedVersions).</summary>
    public Dictionary<int, LinkedVersion>? Versions;

    /// <summary>The versions of <see cref="Versions"/> by ascending address,
    /// kept by the link that records each: which version holds an address is
    /// a bisection, with no pass over the versions of the buffer.</summary>
    public List<LinkedVersion>? VersionsByStart;

    // New code mostly goes after the code there is: an append. Code laid in
    // a hole is inserted at its place.
    public void AddByStart(LinkedVersion version)
    {
        var list = VersionsByStart ??= new List<LinkedVersion>();
        if (list.Count == 0 || list[list.Count - 1].Start < version.Start)
        {
            list.Add(version);
            return;
        }
        int at = FirstFrom(list, version.Start);
        list.Insert(at, version);
    }

    public void RemoveByStart(LinkedVersion version)
    {
        if (VersionsByStart is not { } list) return;
        int at = FirstFrom(list, version.Start);
        if (at < list.Count && ReferenceEquals(list[at], version)) list.RemoveAt(at);
    }

    // The first index whose version starts at or after start.
    private static int FirstFrom(List<LinkedVersion> list, int start)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (list[mid].Start < start) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>The version of <paramref name="sorted"/>, ascending by
    /// address, whose code holds <paramref name="address"/>, or null.</summary>
    public static LinkedVersion? Holding(List<LinkedVersion> sorted, int address)
    {
        int lo = 0, hi = sorted.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var v = sorted[mid];
            if (address < v.Start) hi = mid - 1;
            else if (address >= v.End) lo = mid + 1;
            else return v;
        }
        return null;
    }

    /// <summary>The trampoline each predicate reloaded while the buffer runs
    /// enters through: its first entry, retargeted at every reload.</summary>
    public Dictionary<int, int>? StableEntries;

    /// <summary>The entries of static predicates a load removed while a goal
    /// ran on this buffer, each an <c>execute</c> of the undefined predicate,
    /// and their functors: no resolution of an undefined call takes them
    /// (PrologEngine.UnlinkStaticLive).</summary>
    public HashSet<int>? UnlinkedEntries;
    public HashSet<int>? UnlinkedFids;

    /// <summary>Code dropped from this buffer that an activation on it may still
    /// run (DynamicCodePatcher.ReleaseUnreached).</summary>
    public List<DroppedCode>? Dropped;

    /// <summary>How long <see cref="Dropped"/> must be for the next release
    /// pass: twice what the last one kept.</summary>
    public int ReleaseAt;

    /// <summary>Activations running on this buffer, and whether the host
    /// still starts queries on it: with neither, the buffer is dead.</summary>
    public int Attached;
    public bool Current = true;
}

/// <summary>ADR-015 chunk C step 4: per-dynamic-functor chain state
/// — one entry per clause currently in <see cref="_dynamicClauses"/>,
/// in the same order, carrying the absolute byte position of the
/// clause's <c>check_visible</c> died-slot in
/// <see cref="Activation.CurrentProgram"/>. <c>retract</c> patches the
/// 8-byte died slot in place; the next call's
/// <c>check_visible</c> sees the new value and skips the clause.
/// Populated after every query setup / dynamic-predicate
/// recompile.</summary>
/// <summary>Code dropped from a buffer: its range, the code whose literals it
/// references, the atoms it claims, whether its bytes go to the free list, and
/// what else it leaves to forget.</summary>
internal readonly struct DroppedCode
{
    public readonly int Start, End;
    public readonly ArraySegment<byte> Literals;
    public readonly int[] Atoms;
    public readonly bool Recycle;
    public readonly Action? Forget;
    /// <summary>The version a later link replaced, when the code is one.</summary>
    public readonly LinkedVersion? Version;
    /// <summary>A clause's chunk: its first instruction is its link in the
    /// chain, which only one that enters the chunk there follows.</summary>
    public readonly bool Chunk;

    public DroppedCode(int start, int end, ArraySegment<byte> literals, int[] atoms, bool recycle, Action? forget = null,
        LinkedVersion? version = null, bool chunk = false)
    {
        Chunk = chunk;
        Start = start;
        End = end;
        Literals = literals;
        Atoms = atoms;
        Recycle = recycle;
        Forget = forget;
        Version = version;
    }
}

/// <summary>A version of a predicate laid into a buffer whole: its range, the
/// atoms it claims, the code whose literals it references (a live link's), and
/// the switch-table slots and address-map entry it holds in the activation that
/// linked it.</summary>
internal sealed class LinkedVersion
{
    public readonly int Start, End;
    public readonly int[] Atoms;
    public readonly byte[]? Literals;
    public readonly List<Shumway.Core.SwitchTable>? Tables;
    public readonly int TableStart, TableCount;
    public readonly PrologEngine.LinkedProgram? Host;
    /// <summary>The compile laid there, and the clauses it came from when known
    /// (ADR-015, amendment of 2026-12-03).</summary>
    public readonly Shumway.Compiler.Wam.CompiledPredicate Pred;
    public readonly VersionSource? Source;

    public LinkedVersion(int start, int end, int[] atoms, byte[]? literals,
        List<Shumway.Core.SwitchTable>? tables, int tableStart, int tableCount, PrologEngine.LinkedProgram? host,
        Shumway.Compiler.Wam.CompiledPredicate pred, VersionSource? source)
    {
        Pred = pred;
        Source = source;
        Start = start;
        End = end;
        Atoms = atoms;
        Literals = literals;
        Tables = tables;
        TableStart = tableStart;
        TableCount = tableCount;
        Host = host;
    }
}

/// <summary>ADR-041, amendment: the entries of a chain with one
/// first-argument key, in clause order (by <see cref="DynChainEntry.Seq"/>).
/// An assertz adds at the end and an asserta at the front, both without
/// moving the rest. Held twice: every entry still in the chain, retired or
/// not, in a sequence searched by halving, for a call that began before a
/// retract of the group; and the live ones linked one to the next, for every
/// other call.</summary>
internal sealed class DynKeyGroup
{
    private DynChainEntry[] _items = new DynChainEntry[4];
    private int _start, _count;

    /// <summary>The entries not retired, and the first and last of them.</summary>
    public int Live;
    public DynChainEntry? FirstLive, LastLive;

    // The generation of the latest retract among the entries still here: a
    // call that began at it or later sees none of the retired ones.
    private long _lastRetired = long.MinValue;

    public int Count => _count;

    public void AddLast(DynChainEntry e)
    {
        if (_start + _count == _items.Length) Grow(front: 0);
        _items[_start + _count++] = e;
        e.PrevLiveInGroup = LastLive;
        e.NextLiveInGroup = null;
        if (LastLive is { } last) last.NextLiveInGroup = e; else FirstLive = e;
        LastLive = e;
        Live++;
    }

    public void AddFirst(DynChainEntry e)
    {
        // An empty group takes its first entry at the end of its room, and
        // the ones an asserta adds after it go before it: growing for the
        // first was an array more for every clause with a key of its own.
        if (_count == 0) _start = _items.Length;
        else if (_start == 0) Grow(front: Math.Max(4, _count));
        _items[--_start] = e;
        _count++;
        e.NextLiveInGroup = FirstLive;
        e.PrevLiveInGroup = null;
        if (FirstLive is { } first) first.PrevLiveInGroup = e; else LastLive = e;
        FirstLive = e;
        Live++;
    }

    /// <summary>An entry linked in between two others, at its place in
    /// clause order.</summary>
    public void Insert(DynChainEntry e)
    {
        int at = FirstAfter(e.Seq);
        if (at == _count) { AddLast(e); return; }
        if (at == 0) { AddFirst(e); return; }
        if (_start + _count == _items.Length) Grow(front: _start);
        Array.Copy(_items, _start + at, _items, _start + at + 1, _count - at);
        _items[_start + at] = e;
        _count++;
        DynChainEntry? prev = null, next = null;
        for (int i = at - 1; i >= 0 && prev is null; i--)
            if (!_items[_start + i].Retired) prev = _items[_start + i];
        for (int i = at + 1; i < _count && next is null; i++)
            if (!_items[_start + i].Retired) next = _items[_start + i];
        e.PrevLiveInGroup = prev;
        e.NextLiveInGroup = next;
        if (prev is not null) prev.NextLiveInGroup = e; else FirstLive = e;
        if (next is not null) next.PrevLiveInGroup = e; else LastLive = e;
        Live++;
    }

    private void Grow(int front)
    {
        var grown = new DynChainEntry[front + Math.Max(8, _count * 2)];
        Array.Copy(_items, _start, grown, front, _count);
        _items = grown;
        _start = front;
    }

    /// <summary>The entry leaves the live ones and stays in the sequence.</summary>
    public void Retire(DynChainEntry e, long died)
    {
        if (e.PrevLiveInGroup is { } p) p.NextLiveInGroup = e.NextLiveInGroup; else FirstLive = e.NextLiveInGroup;
        if (e.NextLiveInGroup is { } n) n.PrevLiveInGroup = e.PrevLiveInGroup; else LastLive = e.PrevLiveInGroup;
        e.PrevLiveInGroup = e.NextLiveInGroup = null;
        Live--;
        if (died > _lastRetired) _lastRetired = died;
    }

    /// <summary>A retired entry the sweep unlinked leaves the sequence.</summary>
    public void Drop(DynChainEntry e)
    {
        int at = FirstAfter(e.Seq - 1);
        if (at >= _count || !ReferenceEquals(_items[_start + at], e)) return;
        if (at == 0) { _items[_start++] = null!; _count--; }
        else
        {
            Array.Copy(_items, _start + at + 1, _items, _start + at, _count - at - 1);
            _items[_start + --_count] = null!;
        }
        // With no retired entry left, every call goes by the live ones.
        if (_count == Live) _lastRetired = long.MinValue;
    }

    /// <summary>Whether a call with this view may see an entry here whose
    /// place in clause order is outside <paramref name="lo"/> to
    /// <paramref name="hi"/>.</summary>
    public bool HasOutside(long lo, long hi, long view)
    {
        if (_count == 0) return false;
        if (view < _lastRetired)
            return _items[_start].Seq < lo || _items[_start + _count - 1].Seq > hi;
        return FirstLive is { } first && (first.Seq < lo || LastLive!.Seq > hi);
    }

    // The position of the first entry after seq; _count for none.
    private int FirstAfter(long seq)
    {
        int lo = 0, hi = _count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (_items[_start + mid].Seq <= seq) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>The entries after <paramref name="after"/> in clause order
    /// (from the first for null) that a call with this view may see: the
    /// live ones, or every one when the call began before a retract here.
    /// <paramref name="mine"/>: the entry is one of this group's.</summary>
    public Cursor After(DynChainEntry? after, long view, bool mine)
    {
        if (view < _lastRetired)
            return new Cursor(this, after is null ? 0 : FirstAfter(after.Seq), null);
        if (after is null) return new Cursor(null, 0, FirstLive);
        // One step from a live entry of this group.
        if (mine && !after.Retired) return new Cursor(null, 0, after.NextLiveInGroup);
        int at = FirstAfter(after.Seq);
        while (at < _count && _items[_start + at].Retired) at++;
        return new Cursor(null, 0, at < _count ? _items[_start + at] : null);
    }

    public void Clear()
    {
        Array.Clear(_items, 0, _items.Length);
        _start = _count = 0;
        Live = 0;
        FirstLive = LastLive = null;
        _lastRetired = long.MinValue;
    }

    /// <summary>A place in a group: over the live links, or over the whole
    /// sequence.</summary>
    public struct Cursor
    {
        private readonly DynKeyGroup? _all;
        private int _at;
        private DynChainEntry? _live;

        public Cursor(DynKeyGroup? all, int at, DynChainEntry? live)
        {
            _all = all;
            _at = at;
            _live = live;
        }

        public readonly DynChainEntry? Current
            => _all is null ? _live : _at < _all._count ? _all._items[_all._start + _at] : null;

        public void MoveNext()
        {
            if (_all is null) _live = _live?.NextLiveInGroup;
            else _at++;
        }
    }
}

/// <summary>A snapshot of <see cref="Fid"/> laid at [<see cref="Start"/>,
/// <see cref="End"/>) of a buffer (<see cref="DynChainTable.SnapshotCopies"/>).
/// The snapshot is held by the code compiled from it: the copy outlives it, and
/// a buffer may hold one per promotion until it is built again.</summary>
internal readonly record struct SnapshotCopy(int Start, int End, int Fid,
    WeakReference<Shumway.Compiler.Wam.CompiledPredicate> Snapshot)
{
    public bool Holds(Shumway.Compiler.Wam.CompiledPredicate pred)
        => Snapshot.TryGetTarget(out var held) && ReferenceEquals(held, pred);
}

internal sealed class DynChainEntry
{
    public readonly Clause Clause;
    /// <summary>Absolute byte position of this clause's
    /// <c>check_visible</c> died slot (8 bytes). <c>retract</c>
    /// patches it in place to mark the clause logically gone.</summary>
    public int DiedOperandAddr;
    /// <summary>Absolute byte position of this clause's chain
    /// instruction's <c>&lt;next&gt;</c> address operand (4 bytes) —
    /// where its <c>try_me_else</c> or <c>retry_me_else</c> says to
    /// jump on backtrack. The last clause's points at the fail-stub;
    /// <c>assertz</c> will patch the previous-last's slot in place to
    /// link a freshly compiled clause into the chain. -1 when the
    /// clause has no chain instruction in front of it (paso-3 single-
    /// clause emission without a fail-stub address — those predicates
    /// fall back to the chunk-C recompile path).</summary>
    public int NextOperandAddr;
    /// <summary>The absolute start of this clause's bytecode chunk
    /// in the program buffer (the chain-instruction address) and
    /// the chunk's total length. Tracked so the chain
    /// GC can reclaim the bytes of dead clauses into a per-engine
    /// free-list for reuse by subsequent <c>assertz</c> /
    /// <c>asserta</c>.</summary>
    public int ChunkAddr;
    public int ChunkLength;

    /// <summary>Marked instead of removed: taking an entry out of the list
    /// shifts every position above it, which made a drain quadratic a third
    /// time, in a third structure. A retired entry keeps its slot until the
    /// list compacts, and only <see cref="DynChainState.RetireEntry"/> sets
    /// this.</summary>
    public bool Retired;

    /// <summary>The doubly linked list of live entries, in chain order. It is
    /// what makes retiring O(1): the nearest live predecessor -- whose
    /// <c>next</c> operand is the one link the sweep will have to re-make --
    /// is one hop away at the moment of retirement, instead of a walk away
    /// at the moment of the sweep.</summary>
    public DynChainEntry? PrevLive, NextLive;

    /// <summary>ADR-041, amendment: the entry's place in clause order, and
    /// the chain whose groups hold it (null once it has left them).</summary>
    public long Seq;
    public DynChainState? Owner;
    /// <summary>The group of <see cref="Owner"/> the entry is in, while it is.</summary>
    public DynKeyGroup? Group;

    /// <summary>The live entries of the entry's group before and after it,
    /// in clause order; null at the ends, and both once it is retired.</summary>
    public DynChainEntry? PrevLiveInGroup, NextLiveInGroup;

    /// <summary>The address of the entry's chain instruction, where a choice
    /// point resumes it; -1 when it has none of its own.</summary>
    public int EntryAddr => NextOperandAddr > 0 ? NextOperandAddr - 1 : -1;

    public DynChainEntry(Clause c, int died, int next, int chunkAddr, int chunkLength)
    {
        Clause = c;
        DiedOperandAddr = died;
        NextOperandAddr = next;
        ChunkAddr = chunkAddr;
        ChunkLength = chunkLength;
        Key = DynFirstArgKey.Of(c);
    }

    /// <summary>The clause's first-argument key, decided once here rather
    /// than re-derived on every dispatch -- interning the head atom per entry
    /// per call was most of what the selection cost.</summary>
    public readonly DynFirstArgKey Key;

    // The entry's row in the table of facts that holds it.
    public int RowIndex = -1;
    public FactRowTable? RowOwner;
}

/// <summary>A dynamic clause's first argument, reduced to what dispatch-time
/// selection needs: enough to prove a call cannot match, and
/// <see cref="Anything"/> for every shape that cannot prove it. The kinds
/// mirror ADR-041's cases exactly; adding one that is not provable would make
/// the selection wrong, not just slower.</summary>
internal readonly record struct DynFirstArgKey(byte Kind, long Value)
{
    public const byte AnythingKind = 0, AtomKind = 1, IntKind = 2,
                      ListKind = 3, StructKind = 4, FloatKind = 5;

    /// <summary>Every float: one unifies with a float or a variable alone,
    /// and which float is not told apart.</summary>
    public static readonly DynFirstArgKey AFloat = new(FloatKind, 0);

    public static readonly DynFirstArgKey Anything = new(AnythingKind, 0);
    public bool MatchesEverything => Kind == AnythingKind;

    /// <summary>The key of a clause's head first argument.</summary>
    /// <remarks>Every shape that cannot prove a mismatch must map to
    /// <see cref="Anything"/>. Getting that wrong makes the selection wrong,
    /// not merely slower: a clause left out of a call's candidates is a
    /// solution that never runs.</remarks>
    public static DynFirstArgKey Of(Clause c)
    {
        if (c.HeadImage is { } image) return OfImage(image);
        Term head = c.Term is CompoundTerm { Functor: ":-", Args: [var h, _] }
            ? h : c.Term;
        if (head is not CompoundTerm hc || hc.Args.Length == 0) return Anything;
        switch (hc.Args[0])
        {
            case AtomTerm a:
                return new(AtomKind, AtomTable.Intern(a.Name).Id);
            case IntTerm i:
                return new(IntKind, i.Value);
            case FloatTerm:
                return AFloat;
            case CompoundTerm { Functor: ".", Args.Length: 2 }:
                return new(ListKind, 0);
            case CompoundTerm cc:
                // Functor and arity, not just "some compound": Logtalk's
                // per-entity `_def` tables are chains keyed by distinct goal
                // templates (precision(_), order(_), ...), and keying them
                // together would leave the whole chain multi-candidate.
                return new(StructKind,
                    ((long)AtomTable.Intern(cc.Functor).Id << 32)
                    | (uint)cc.Args.Length);
            default:
                return Anything;    // var / bigint / unkeyed head shapes
        }
    }

    /// <summary>The key of a fact kept as the image of its head (ADR-063), from
    /// the cell of its first argument: the cases of <see cref="OfCall"/>, a
    /// packed string keyed as the list it is.</summary>
    private static DynFirstArgKey OfImage(Shumway.Core.TermImage image)
    {
        var cells = image.Cells;
        if (cells.Length < 2 || FunctorTable.Lookup(cells[0].AsFunctorId).Arity == 0) return Anything;
        Cell a = cells[1];
        switch (a.Tag)
        {
            case Tag.Atom:
                return new(AtomKind, a.AsAtomId);
            case Tag.Int:
                return new(IntKind, a.AsInt);
            case Tag.Lis:
                return new(ListKind, 0);
            case Tag.Str:
            {
                var (aid, ar) = FunctorTable.Lookup(cells[a.AsHeapIndex].AsFunctorId);
                return new(StructKind, ((long)aid << 32) | (uint)ar);
            }
            case Tag.Ref:
                // A variable keys nothing; a packed string is a list.
                return cells[a.AsHeapIndex].Tag switch
                {
                    Tag.Pstr => new(ListKind, 0),
                    Tag.Float => AFloat,
                    _ => Anything,
                };
            default:
                return Anything;
        }
    }

    /// <summary>The key a CALL's first argument selects, or null when the
    /// argument's tag proves nothing -- a bigint keys no clause, so every
    /// entry stays a candidate and the selection has to decline.</summary>
    public static DynFirstArgKey? OfCall(Activation engine, Cell callArg)
        => callArg.Tag switch
        {
            Tag.Atom => new DynFirstArgKey(AtomKind, callArg.AsAtomId),
            Tag.Int => new DynFirstArgKey(IntKind, callArg.AsInt),
            Tag.Float => AFloat,
            Tag.Lis => new DynFirstArgKey(ListKind, 0),
            // An empty packed string is [], an atom to a clause: no key says so.
            Tag.Pstr when callArg.AsPstrLength > 0 => new DynFirstArgKey(ListKind, 0),
            Tag.Str => StructCallKey(engine, callArg),
            _ => null,
        };

    private static DynFirstArgKey StructCallKey(Activation engine, Cell callArg)
    {
        var (aid, ar) = FunctorTable.Lookup(
            engine.GetHeap(callArg.AsHeapIndex).AsFunctorId);
        return new DynFirstArgKey(StructKind, ((long)aid << 32) | (uint)ar);
    }
}
