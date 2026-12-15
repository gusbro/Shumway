using Shumway.Compiler.Ast;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Embedding;

// ADR-015, amendment of 2026-12-07: under arity_compat a call sees each clause
// as it is when the call reaches it. A call in code that holds the clauses it
// began with (the index snapshot of ADR-041, a compiled snapshot of ADR-023 or
// ADR-054) moves to the live chain when its predicate changes.
internal sealed partial class DynamicCodePatcher
{
    /// <summary>Moves the choice points of the calls of <paramref name="fid"/>
    /// in such code onto the chain of <paramref name="engine"/>, each at the
    /// entry of the clause it would try next, or of the first live clause after
    /// it. <paramref name="code"/> is the compiled code of the predicate's
    /// snapshot, or null; the walk stops below <paramref name="floor"/>, and
    /// <paramref name="lowest"/> is lowered to each choice point of such code
    /// that stays. Answers how many moved.</summary>
    internal int MoveCallsToChain(Activation engine, int fid, List<Tier1Artifact>? code, int floor,
        ref int lowest)
    {
        if (engine.CurrentProgram is not { } prog || GetChainTable(engine) is not { } table
            || !table.Chains.TryGetValue(fid, out var chain))
            return 0;
        var indexes = IndexesOf(engine, chain);
        if (indexes is null && code is null) return 0;
        Dictionary<Clause, int>? positions = null;
        int stays = int.MaxValue;
        int moved = engine.RetargetChoicePoints((b, bp, del, cursor) =>
        {
            int at;
            if (del is null && !Activation.IsResumeMarker(bp))
            {
                if (!InAny(indexes, bp)) return (-1, -1);
                at = IndexAlternativeEntry(engine, prog, chain, bp);
            }
            else if (code is null || CompiledAlternative(engine, fid, code, del, bp, cursor, b, prog, chain,
                         ref positions) is not int found)
                return (-1, -1);
            else at = found;
            if (at < 0 && b < stays) stays = b;
            return (at, -1);
        }, tierZero: indexes is not null, viewGen: Cell.PayloadMask, floor: floor);
        if (stays < lowest) lowest = stays;
        return moved;
    }

    /// <summary>After the code of <paramref name="fid"/> was built again from
    /// the store: moves the choice points of the calls in its old code, which
    /// began at <paramref name="oldAddr"/> and <paramref name="old"/>
    /// describes, onto the new chain, in each open activation under
    /// arity_compat on the buffer of <paramref name="target"/>. The old code
    /// stays in the buffer with the clauses it had, so the walk runs now, over
    /// the whole stack.</summary>
    internal void MoveCallsOutOfOldCode(Activation target, int fid, DynChainState old, int oldAddr)
    {
        // Only the indexed layout is built again under a call: a plain chain
        // takes a change in place.
        if (!old.Indexed || target.CurrentProgram is not { } prog) return;
        // The bodies of the old code in clause order, a removed clause's
        // included: the chain of every clause still links its entry. Read
        // before the old entry point is overwritten.
        var bodies = new List<int>();
        int link = FindFinalVarChainHead(prog, oldAddr);
        for (int steps = 0; steps < 1_000_000; steps++)
        {
            int body = EntryBody(prog, link);
            if (body < 0) break;
            bodies.Add(body);
            link = BytecodeIO.ReadInt32(prog, link + 1);
        }
        if (bodies.Count == 0) return;
        var table = GetChainTable(target);
        foreach (var engine in LiveActivations())
            if (engine.ImmediateView && ReferenceEquals(GetChainTable(engine), table))
                MoveCallsOutOf(engine, fid, old, bodies);
    }

    private void MoveCallsOutOf(Activation engine, int fid, DynChainState old, List<int> bodies)
    {
        // Built again as a plain chain: its entries are the clauses in order.
        if (engine.CurrentProgram is not { } prog || GetChainTable(engine) is not { } table
            || !table.Chains.TryGetValue(fid, out var chain) || chain.Indexed)
            return;
        var positions = new Dictionary<Clause, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < chain.Entries.Count; i++) positions[chain.Entries[i].Clause] = i;
        var clauseOf = new Dictionary<int, Clause>();
        foreach (var (clause, died) in old.IndexedVarEntries)
            if (died + 13 <= prog.Length && (Opcode)prog[died + 8] == Opcode.Jump)
                clauseOf[BytecodeIO.ReadInt32(prog, died + 9)] = clause;
        // Where a choice point about to try each body goes on: at its clause's
        // entry; for a removed clause, past the last clause before it still
        // there, as from its own entry on a chain.
        var goesOn = new Dictionary<int, int>(bodies.Count);
        int next = 0;
        foreach (int body in bodies)
            if (clauseOf.TryGetValue(body, out var c) && positions.TryGetValue(c, out int at))
            {
                goesOn[body] = at;
                next = at + 1;
            }
            else goesOn[body] = next;
        // Every entry of the old code, in a bucket as in the chain of every
        // clause, jumps to its clause's body.
        engine.RetargetChoicePoints((_, bp, del, _) =>
        {
            if (del is not null || Activation.IsResumeMarker(bp)) return (-1, -1);
            int body = EntryBody(prog, bp);
            return body >= 0 && goesOn.TryGetValue(body, out int at)
                ? (LiveEntryFrom(engine, prog, chain, at), -1)
                : (-1, -1);
        }, tierZero: true, viewGen: Cell.PayloadMask);
    }

    // The body the entry of the indexed layout at link jumps to, past its
    // check_visible; -1 for any other code.
    private static int EntryBody(byte[] prog, int link)
    {
        if (link <= 0 || link + 31 > prog.Length) return -1;
        var op = (Opcode)prog[link];
        if (op != Opcode.TryMeElse && op != Opcode.RetryMeElse) return -1;
        int check = link + ChainEntryHeaderSize(prog, link);
        return (Opcode)prog[check] == Opcode.CheckVisible && (Opcode)prog[check + 17] == Opcode.Jump
            ? BytecodeIO.ReadInt32(prog, check + 18)
            : -1;
    }

    /// <summary>Called as a call enters the index snapshot at
    /// <paramref name="entry"/>: under arity_compat its choice points lie above
    /// the stack's top now.</summary>
    private int Entered(Activation engine, DynChainState state, int fid, int entry)
    {
        if (engine.ImmediateView) (state.Floor ??= E.HeldFloorOf(fid)).Lower(engine.StackTop);
        return entry;
    }

    // The index snapshots a call of the chain may be in, the current one and
    // those retired whose code is not released; null with none.
    private static List<DynChainSnapshot>? IndexesOf(Activation engine, DynChainState chain)
    {
        // The index of ADR-041 is over the flat chain only.
        if (chain.Indexed) return null;
        List<DynChainSnapshot>? indexes = null;
        if (chain.Snapshot is { } current && current.UsableBy(engine)) (indexes ??= new()).Add(current);
        if (chain.Retired is { } retired)
            foreach (var old in retired)
                if (old.UsableBy(engine)) (indexes ??= new()).Add(old);
        return indexes;
    }

    private static bool InAny(List<DynChainSnapshot>? indexes, int bp)
    {
        if (indexes is null) return false;
        foreach (var index in indexes)
            if (bp >= index.Entry && bp < index.End) return true;
        return false;
    }

    // Where the choice point of compiled code of the snapshot goes on in the
    // chain, -1 when it cannot; null when the choice point is not of that code.
    private int? CompiledAlternative(Activation engine, int fid, List<Tier1Artifact> code,
        Func<Activation, int, bool>? del, int bp, int cursor, int b, byte[] prog, DynChainState chain,
        ref Dictionary<Clause, int>? positions)
    {
        Tier1Artifact? owner = null;
        int pc = -1;
        if (del is not null)
        {
            foreach (var a in code)
                if (IlPromotionStore.OwnsDelegate(a, del))
                {
                    owner = a;
                    break;
                }
            if (owner is null) return null;
            if (owner.TryGetPoint(cursor, out var point) && point is { Alt: true, Plain: true }
                && point.CodeFid == fid)
                pc = point.Pc;
        }
        else
        {
            var (markerFid, address) = Activation.DecodeResumeMarker(bp);
            if (markerFid != fid) return null;
            foreach (var a in code)
                if (a.BuildBase >= 0)
                {
                    owner = a;
                    pc = address - a.BuildBase;
                    break;
                }
            if (owner is null) return null;
        }
        if (pc < 0 || owner.Sources is not { } sources || !sources.TryGetValue(fid, out var snap)
            || E.SnapshotSourceOf(snap) is not { } source)
            return -1;
        int k = SnapshotClauseAt(snap.Bytecode, pc);
        int first = snap.ClauseCount - source.Store.Count;
        if (k < first || k >= snap.ClauseCount) return -1;
        var callKey = CallKey(engine, b, fid);
        return chain.Indexed
            ? IndexedAlternativeEntry(engine, prog, chain, E.PhysicalClausesFor(fid), source.Store, k - first,
                callKey, ref positions)
            : SnapshotAlternativeEntry(engine, prog, chain, source.Store, k - first, callKey, ref positions);
    }

    // The alternative of the index snapshot at bp, a bucket's `retry L` or
    // `trust L` or a link of its chain, tries a leaf, `jump C`: the clause
    // whose check_visible is C.
    private static int IndexAlternativeEntry(Activation engine, byte[] prog, DynChainState chain, int bp)
    {
        var op = (Opcode)prog[bp];
        int leaf = op switch
        {
            Opcode.Retry or Opcode.Trust => BytecodeIO.ReadInt32(prog, bp + 1),
            Opcode.RetryMeElse or Opcode.TrustMe => bp + OpcodeTable.Get(op).Size,
            _ => -1,
        };
        if (leaf < 0 || leaf + 5 > prog.Length || (Opcode)prog[leaf] != Opcode.Jump) return -1;
        int clauseAt = BytecodeIO.ReadInt32(prog, leaf + 1);
        var entries = chain.Entries;
        for (int i = 0; i < entries.Count; i++)
        {
            int at = entries[i].EntryAddr;
            if (at > 0 && at + ChainEntryHeaderSize(prog, at) == clauseAt)
                return LiveEntryFrom(engine, prog, chain, i);
        }
        return -1;
    }

    // The clause the call tries next: the first of the snapshot's from k on
    // that is still in the predicate and that its first argument may match;
    // with none, the first added after the snapshot's last.
    private static int SnapshotAlternativeEntry(Activation engine, byte[] prog, DynChainState chain,
        IReadOnlyList<Clause> clauses, int k, DynFirstArgKey? callKey, ref Dictionary<Clause, int>? positions)
    {
        if (positions is null)
        {
            positions = new Dictionary<Clause, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < chain.Entries.Count; i++) positions[chain.Entries[i].Clause] = i;
        }
        int at = NextPosition(clauses, k, callKey, positions);
        return at < 0 ? -1 : LiveEntryFrom(engine, prog, chain, at);
    }

    // The same over the indexed layout, in its chain of every clause; the
    // positions are the store's.
    private static int IndexedAlternativeEntry(Activation engine, byte[] prog, DynChainState chain,
        List<Clause> store, IReadOnlyList<Clause> clauses, int k, DynFirstArgKey? callKey,
        ref Dictionary<Clause, int>? positions)
    {
        if (positions is null)
        {
            positions = new Dictionary<Clause, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < store.Count; i++)
                if (!ReferenceEquals(store[i], DynamicClauseStore.Tombstone)) positions[store[i]] = i;
        }
        // The clause a retract removes now, when the call tries it next: its
        // entry stays linked and leads to what follows it, as it does for a
        // call already in the chain.
        if (chain.Removing is { Clause: { } removing, Died: var removingDied })
            for (int j = k; j < clauses.Count; j++)
            {
                if (callKey is { } key && DynFirstArgKey.Of(clauses[j]) is var clauseKey
                    && !clauseKey.MatchesEverything && clauseKey != key)
                    continue;
                if (ReferenceEquals(clauses[j], removing)) return VarChainLink(prog, removingDied);
                if (positions.ContainsKey(clauses[j])) break;
            }
        int at = NextPosition(clauses, k, callKey, positions);
        if (at < 0) return -1;
        for (; at < store.Count; at++)
        {
            if (ReferenceEquals(store[at], DynamicClauseStore.Tombstone)) continue;
            if (!chain.IndexedVarEntries.TryGetValue(store[at], out int died)) return -1;
            return VarChainLink(prog, died);
        }
        int stub = engine.DynamicFailStubAddr;
        return stub > 0 && stub < prog.Length && (Opcode)prog[stub] == Opcode.TrustMe ? stub : -1;
    }

    // The link of the entry in the chain of every clause whose died slot is
    // died: before its check_visible's opcode and born slot, in a slot of 5
    // bytes or of 9 (a demoted head). -1 when the code is not of that shape.
    private static int VarChainLink(byte[] prog, int died)
    {
        int check = died - 9;
        if (check < 9 || check >= prog.Length || (Opcode)prog[check] != Opcode.CheckVisible) return -1;
        for (int link = check - 5; link >= check - 9; link -= 4)
            if ((Opcode)prog[link] == Opcode.RetryMeElse && link + ChainEntryHeaderSize(prog, link) == check)
                return link;
        return -1;
    }

    // The position the call goes on at: that of the first clause of the
    // snapshot from k on still there that the key may match, else the one
    // past the snapshot's last still there; -1 with none of them there.
    private static int NextPosition(IReadOnlyList<Clause> clauses, int k, DynFirstArgKey? callKey,
        Dictionary<Clause, int> positions)
    {
        for (int j = k; j < clauses.Count; j++)
        {
            if (callKey is { } key && DynFirstArgKey.Of(clauses[j]) is var clauseKey
                && !clauseKey.MatchesEverything && clauseKey != key)
                continue;
            if (positions.TryGetValue(clauses[j], out int at)) return at;
        }
        for (int j = clauses.Count - 1; j >= 0; j--)
            if (positions.TryGetValue(clauses[j], out int at)) return at + 1;
        return -1;
    }

    // The first live entry from position i of the chain, where a choice
    // point resumes it; the fail stub past the last. -1 when the chain cannot
    // take the choice point there.
    private static int LiveEntryFrom(Activation engine, byte[] prog, DynChainState chain, int i)
    {
        var entries = chain.Entries;
        while (i < entries.Count && entries[i].Retired) i++;
        int at = i < entries.Count ? entries[i].EntryAddr : engine.DynamicFailStubAddr;
        if (at <= 0 || at >= prog.Length) return -1;
        var op = (Opcode)prog[at];
        return op == Opcode.RetryMeElse || i == entries.Count && op == Opcode.TrustMe ? at : -1;
    }

    // The key of the first argument the choice point at b saved; null when it
    // keys nothing.
    private static DynFirstArgKey? CallKey(Activation engine, int b, int fid)
    {
        if (FunctorTable.Lookup(fid).Arity == 0) return null;
        Cell a0 = engine.ChoicePointArgument(b, 0);
        return a0.Tag == Tag.Ref ? null : DynFirstArgKey.OfCall(engine, a0);
    }

    // The clause of a snapshot's bytecode the instruction at pc enters, by its
    // place among the clauses: a chain instruction's own clause, or the
    // target of an index bucket's. -1 for any other instruction.
    private static int SnapshotClauseAt(byte[] code, int pc)
    {
        if (pc < 0 || pc >= code.Length) return -1;
        var op = (Opcode)code[pc];
        int body = op switch
        {
            Opcode.TryMeElse or Opcode.RetryMeElse or Opcode.TrustMe => pc + OpcodeTable.Get(op).Size,
            Opcode.Try or Opcode.Retry or Opcode.Trust => BytecodeIO.ReadInt32(code, pc + 1),
            _ => -1,
        };
        if (body < 0) return -1;
        // The clauses in order: what a call with its first argument unbound
        // walks, a chain of clauses or a bucket of every one.
        int at = 0;
        for (int hops = 0; hops < 8 && at >= 0 && at < code.Length; hops++)
        {
            var sw = (Opcode)code[at];
            if (sw == Opcode.SwitchOnTerm) at = BytecodeIO.ReadInt32(code, at + 1);
            else if (sw == Opcode.SwitchOnArg) at = BytecodeIO.ReadInt32(code, at + 5);
            else break;
        }
        for (int k = 0; at >= 0 && at < code.Length; k++)
        {
            var link = (Opcode)code[at];
            switch (link)
            {
                case Opcode.TryMeElse or Opcode.RetryMeElse or Opcode.TrustMe:
                    if (at + OpcodeTable.Get(link).Size == body) return k;
                    if (link == Opcode.TrustMe) return -1;
                    at = BytecodeIO.ReadInt32(code, at + 1);
                    break;
                case Opcode.Try or Opcode.Retry or Opcode.Trust:
                    if (BytecodeIO.ReadInt32(code, at + 1) == body) return k;
                    if (link == Opcode.Trust) return -1;
                    at += OpcodeTable.Get(link).Size;
                    break;
                default:
                    return -1;
            }
        }
        return -1;
    }
}

/// <summary>ADR-015, amendment of 2026-12-07: the lowest base of the stack a
/// choice point of a call of one dynamic predicate can have while the call is
/// in code that holds the clauses it began with; none at all at its largest.
/// An entry to such code lowers it to the stack's top, and a move of the calls
/// raises it to the lowest of those that stay.</summary>
internal sealed class HeldFloor
{
    public int Value = int.MaxValue;

    public void Lower(int top)
    {
        if (top < Value) Value = top;
    }
}
