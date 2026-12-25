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
        if (indexes is null && code is null && !chain.TableCursors) return 0;
        Dictionary<Clause, int>? positions = null;
        int stays = int.MaxValue;
        int moved = engine.RetargetChoicePoints((b, bp, del, cursor) =>
        {
            int at;
            // A call over a fact table goes on at the clause it had fixed as
            // its next. A clause of another predicate is not among this
            // chain's: its call stays.
            if (FactRowTable.FixedNextOf(del) is { } fixedNext)
            {
                if (positions is null)
                {
                    positions = new Dictionary<Clause, int>(ReferenceEqualityComparer.Instance);
                    for (int i = 0; i < chain.Entries.Count; i++) positions[chain.Entries[i].Clause] = i;
                }
                at = positions.TryGetValue(fixedNext.Clause, out int next)
                    ? LiveEntryFrom(engine, prog, chain, next) : -1;
                if (at < 0 && b < stays) stays = b;
                return (at, -1);
            }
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
                if (a.Baked is not null ? IlPromotionStore.IsBakedDelegate(a, del) : IlPromotionStore.OwnsDelegate(a, del))
                {
                    owner = a;
                    break;
                }
            if (owner is null) return null;
            // A bundle's code: the clause each choice point tries next is
            // the bundle's to say, the bytecode it read is not at hand.
            if (owner.Baked is { } baked)
                return baked.ClauseAfter(Shumway.Compiler.Il.IlPredicateCompiler.HeadFormOf(owner.Delegate, del, cursor))
                        is int next and >= 0
                    ? AlternativeEntry(engine, fid, prog, chain, baked.Clauses, next, b, ref positions)
                    : -1;
            if (owner.TryGetPointOf(del, cursor, out var point) && point is { Alt: true, Plain: true }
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
        int k = snap.ClauseEnteredAt(pc);
        int first = snap.ClauseCount - source.Store.Count;
        if (k < first || k >= snap.ClauseCount) return -1;
        return AlternativeEntry(engine, fid, prog, chain, source.Store, k - first, b, ref positions);
    }

    // Where the call of the choice point at b goes on in the chain, trying
    // the clause k of the store's clauses the snapshot was compiled from.
    private int AlternativeEntry(Activation engine, int fid, byte[] prog, DynChainState chain,
        IReadOnlyList<Clause> clauses, int k, int b, ref Dictionary<Clause, int>? positions)
    {
        var callKey = CallKey(engine, b, fid);
        return SnapshotAlternativeEntry(engine, prog, chain, clauses, k, callKey, ref positions);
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
