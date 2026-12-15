using Shumway.Compiler.Ast;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Embedding;

// ADR-015 (amendment of 2026-12-07): a dynamic clause placed at a position,
// and one replaced where it stands, while a query runs. Both are a removal and
// an insertion under the logical update view: a goal that began before sees
// the predicate as it was, one that begins after sees the new clause where
// the old one stood.
public sealed partial class PrologEngine
{
    /// <summary>Adds <paramref name="clause"/> to <paramref name="fid"/>'s
    /// dynamic predicate as its clause number <paramref name="position"/>,
    /// counted from 1. A position of 1 or less puts it first, one past the last
    /// or more puts it last: asserta and assertz.</summary>
    internal void AssertDynamicClauseAt(Activation engine, int fid, Clause clause, long position)
    {
        InstallPendingClauses(engine, fid);
        clause = ClauseBodyConversion.Convert(clause);
        int count = _dynStore.TryGetClauses(fid, out var clauses) ? clauses.Count : 0;
        if (position <= 1)
        {
            Asserta(clause, fid);
            PrependDynamicClauseIncremental(engine, fid, clause);
        }
        else if (position > count)
        {
            Assertz(clause, fid);
            AppendDynamicClauseIncremental(engine, fid, clause);
        }
        else
        {
            Clause before = clauses![(int)position - 1];
            EnsureDynamic(fid);
            _dynStore.InsertClauseAt(fid, (int)position - 1, clause);
            InvalidateDynamicCache(fid);
            InsertDynamicClauseBefore(engine, fid, clause, before);
        }
    }

    /// <summary>Replaces the clause the reference <paramref name="refId"/> names
    /// with <paramref name="replacement"/>, at its position. The reference names
    /// the replacement from then on. False when the reference no longer names a
    /// clause, or <paramref name="replacement"/> is not one of the same
    /// predicate.</summary>
    internal bool ReplaceDynamicClause(Activation engine, long refId, Clause replacement)
    {
        if (!TryGetClauseByRef(refId, out int fid, out Clause old)) return false;
        if (!SameHead(old.Term, replacement.Term)) return false;
        InstallPendingClauses(engine, fid);
        replacement = ClauseBodyConversion.Convert(replacement);
        var clauses = _dynStore[fid];
        int index = -1;
        for (int i = 0; i < clauses.Count; i++)
            if (ReferenceEquals(clauses[i], old)) { index = i; break; }
        if (index < 0) return false;
        bool last = index == clauses.Count - 1;

        RemoveDynamicByReference(engine, fid, old, index);
        if (index == 0)
        {
            Asserta(replacement, fid);
            PrependDynamicClauseIncremental(engine, fid, replacement);
        }
        else if (last)
        {
            Assertz(replacement, fid);
            AppendDynamicClauseIncremental(engine, fid, replacement);
        }
        else
        {
            Clause before = _dynStore[fid][index];
            _dynStore.InsertClauseAt(fid, index, replacement);
            InvalidateDynamicCache(fid);
            InsertDynamicClauseBefore(engine, fid, replacement, before);
        }

        _clauseRefIds.Remove(old);
        _clauseRefIds[replacement] = refId;
        _clauseRefsById[refId] = (fid, replacement);
        return true;
    }

    /// <summary>The code side of a clause the store already holds in front of
    /// <paramref name="anchor"/>, in each live engine: linked into the chain in
    /// place, or, where the code is not a chain this can follow, rebuilt from
    /// the store.</summary>
    private void InsertDynamicClauseBefore(Activation engine, int fid, Clause clause, Clause anchor)
    {
        if (!TryInsertBeforeInPlace(engine, fid, clause, anchor))
            RebuildDynamicView(engine, fid);
        if (OtherLiveEnginesByTable(engine) is { } others)
            foreach (var other in others)
                if (!TryInsertBeforeInPlace(other, fid, clause, anchor))
                    RebuildDynamicView(other, fid);
    }

    // A goal already in the predicate keeps the code it is in, which has the
    // clauses it began with; the redirected entry point leads every later call
    // to the rebuilt code. Under arity_compat the rebuild moves the goal too
    // (ADR-015, amendment of 2026-12-07).
    private void RebuildDynamicView(Activation engine, int fid)
    {
        ClausesInsertedByRebuild++;
        if (_jitIndexProfile.IsHot(fid)) InvalidatePersistent();
        RebuildEngineFidChainView(engine, fid);
    }

    /// <summary>Insertions the chain could not take in place.</summary>
    internal long ClausesInsertedByRebuild;

    /// <summary>Links a chunk for <paramref name="clause"/> into the chain of
    /// <paramref name="engine"/>'s buffer, right before the live entry of
    /// <paramref name="anchor"/>. The chunk is placed behind the last link
    /// that leads to the anchor: between the anchor's live predecessor and the
    /// anchor there may be retired entries whose bypass is still pending, and
    /// the sweep re-makes those links by reading the <c>next</c> of the last
    /// one, which then names the new chunk. Its born generation is the
    /// current one: a goal that entered the predicate before skips it, and a
    /// choice point already past the patched link never reaches it.</summary>
    private bool TryInsertBeforeInPlace(Activation engine, int fid, Clause clause, Clause anchor)
    {
        if (engine.CurrentProgram is null || engine.DynamicFailStubAddr <= 0) return false;
        if (IsExtensibleIndexedLayout(engine, fid)) return false;
        if (GetChainTable(engine) is not { } table || !table.Chains.TryGetValue(fid, out var chain))
            return false;
        if (chain.TailNextAddr < 0
            || DynChainStaleIncremental(engine.CurrentProgram, engine.ProgramLength, chain,
                engine.DynamicFailStubAddr))
            return false;
        if (chain.LiveEntryOf(anchor) is not { PrevLive: { } predecessor } after
            || after.NextOperandAddr <= 0)
            return false;

        var entries = chain.Entries;
        int from = entries.IndexOf(predecessor), to = entries.IndexOf(after);
        if (from < 0 || to <= from) return false;
        int target = after.NextOperandAddr - 1;
        byte[] program = engine.CurrentProgram;
        DynChainEntry link = predecessor;
        int linkIndex = from;
        while (true)
        {
            if (link.NextOperandAddr <= 0 || !IsChainInstructionAt(program, link.NextOperandAddr - 1))
                return false;
            int next = BytecodeIO.ReadInt32(program, link.NextOperandAddr);
            if (next == target) break;
            int j = linkIndex + 1;
            while (j < to && entries[j].NextOperandAddr - 1 != next) j++;
            if (j >= to) return false;
            link = entries[j];
            linkIndex = j;
        }

        // Its place in the chain's clause order (ADR-041): none to be had
        // builds the chain again.
        if (!chain.MakeRoomAt(linkIndex + 1)) return false;

        bool ownsHost = EngineOwnsHostBuffer(engine);
        ResyncOwnerAppendPosition(engine);
        var compiled = CompileRuntimeAssertClause(engine, fid, clause);
        if (compiled is null) return false;

        // As assertz builds its chunk, with the anchor for <next>.
        var emitter = new BytecodeEmitter();
        emitter.EmitRetryMeElse(target);
        const int NextOperandLocal = 1;
        emitter.EmitCheckVisible(born: _dbGeneration.Value, died: long.MaxValue);
        const int DiedOperandLocal = 5 + 9;
        int bodyStartLocal = emitter.Position;
        emitter.AppendBytes(compiled.Bytecode);
        byte[] chunk = emitter.ToBytes();

        int chunkAddr = TryReuseFreeChunk(table.FreeChunks, chunk.Length);
        if (chunkAddr >= 0
            && link.NextOperandAddr >= chunkAddr && link.NextOperandAddr < chunkAddr + chunk.Length)
        {
            ChainCorruptionRecover("insert-chain-reuse", engine, fid,
                $"reused chunk [{chunkAddr}..{chunkAddr + chunk.Length}) contains link slot {link.NextOperandAddr}");
            return true;
        }
        if (chunkAddr >= 0) Array.Copy(chunk, 0, engine.CurrentProgram!, chunkAddr, chunk.Length);
        else chunkAddr = engine.AppendCode(chunk);
        foreach (var site in compiled.CallSites)
            BytecodeIO.WriteInt32(engine.CurrentProgram!, chunkAddr + bodyStartLocal + site.OpcodeOffset + 1,
                OutlivingCallTarget(engine, site.CalleeFunctorId));
        program = engine.CurrentProgram!;   // placing the chunk or a helper may have grown it
        DynamicCodePatcher.RelocateDispatchSites(program, compiled, chunkAddr + bodyStartLocal);

        BytecodeIO.WriteInt32(program, link.NextOperandAddr, chunkAddr);
        chain.InsertEntry(linkIndex + 1,
            new DynChainEntry(clause, died: chunkAddr + DiedOperandLocal, next: chunkAddr + NextOperandLocal,
                chunkAddr: chunkAddr, chunkLength: chunk.Length),
            predecessor, after);
        ChainPatcher.NoteClauseChunk(table, chunkAddr, chunk.Length, compiled.Bytecode,
            CodeAtoms.Of(compiled).Ids);
        SyncOrInvalidateAfterMutation(engine, ownsHost);
        RefreshLiteralPoolsIfChanged(engine);
        return true;
    }

    private static bool SameHead(Term a, Term b)
    {
        static Term HeadOf(Term t) => t is CompoundTerm { Functor: ":-", Args.Length: 2 } rule ? rule.Args[0] : t;
        return (HeadOf(a), HeadOf(b)) switch
        {
            (AtomTerm x, AtomTerm y) => x.Name == y.Name,
            (CompoundTerm x, CompoundTerm y) => x.Functor == y.Functor && x.Args.Length == y.Args.Length,
            _ => false,
        };
    }
}
