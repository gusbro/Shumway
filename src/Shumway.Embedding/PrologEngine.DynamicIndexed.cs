using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    /// <summary>The dynamic-code patcher (extracted component) — see
    /// <see cref="DynamicCodePatcher"/>. Lazy so construction needs no
    /// ctor edit; the engine forwards the surface below.</summary>
    private DynamicCodePatcher? _chainPatcher;
    private DynamicCodePatcher ChainPatcher => _chainPatcher ??= new DynamicCodePatcher(this);

    internal DynChainTable? GetChainTable(Activation engine) => ChainPatcher.GetChainTable(engine);
    internal long ReleasePassEntries => ChainPatcher.ReleasePassEntries;
    internal long ReleasePassWords => ChainPatcher.ReleasePassWords;
    internal DynChainTable GetOrCreateChainTable(Activation engine) => ChainPatcher.GetOrCreateChainTable(engine);
    internal void RegisterLiveEngine(Activation engine) => ChainPatcher.RegisterLiveEngine(engine);
    internal void UnregisterLiveEngine(Activation engine) => ChainPatcher.UnregisterLiveEngine(engine);

    /// <summary>Dynamic mutations broadcast to suspended activations.</summary>
    internal long BroadcastTargets
    {
        get => ChainPatcher.BroadcastTargets;
        set => ChainPatcher.BroadcastTargets = value;
    }
    internal List<Activation>? OtherLiveEnginesByTable(Activation except) => ChainPatcher.OtherLiveEnginesByTable(except);
    internal bool EngineOwnsHostBuffer(Activation engine) => ChainPatcher.EngineOwnsHostBuffer(engine);
    internal void SyncOrInvalidateAfterMutation(Activation engine, bool ownedHostBuffer)
        => ChainPatcher.SyncOrInvalidateAfterMutation(engine, ownedHostBuffer);
    internal void SyncPersistentFromEngine(Activation engine) => ChainPatcher.SyncPersistentFromEngine(engine);
    internal void ResyncOwnerAppendPosition(Activation engine) => ChainPatcher.ResyncOwnerAppendPosition(engine);
    internal void ChainCorruptionRecover(string site, Activation engine, int functorId, string detail)
        => ChainPatcher.ChainCorruptionRecover(site, engine, functorId, detail);
    internal bool IsExtensibleIndexedLayout(Activation engine, int functorId)
        => ChainPatcher.IsExtensibleIndexedLayout(engine, functorId);
    internal int FindFinalVarChainHead(Activation engine, int predAddr)
        => ChainPatcher.FindFinalVarChainHead(engine, predAddr);
    internal bool TryAppendToIndexedDynamic(Activation engine, int functorId, Clause clause)
        => ChainPatcher.TryAppendToIndexedDynamic(engine, functorId, clause);
    internal bool TryPrependToIndexedDynamic(Activation engine, int functorId, Clause clause)
        => ChainPatcher.TryPrependToIndexedDynamic(engine, functorId, clause);
    internal long IndexedSweeps => ChainPatcher.IndexedSweeps;
    internal long IndexedRetracts => ChainPatcher.IndexedRetracts;
    internal long IndexedPatchSteps => ChainPatcher.IndexedPatchSteps;
    internal long IndexedVarEntryMisses => ChainPatcher.IndexedVarEntryMisses;
    internal bool IndexedVarRecordOff
    {
        get => ChainPatcher.IndexedVarRecordOff;
        set => ChainPatcher.IndexedVarRecordOff = value;
    }
    internal bool TryPatchDiedInAllIndexedChains(
        Activation engine, int functorId, int bodyAddr, Clause clause, int varEntryDiedAddr)
        => ChainPatcher.TryPatchDiedInAllIndexedChains(engine, functorId, bodyAddr, clause, varEntryDiedAddr);
    internal int FindBodyAddrForClauseIndex(
        Activation engine, int functorId, int clauseIndex, out int varEntryDiedAddr)
        => ChainPatcher.FindBodyAddrForClauseIndex(engine, functorId, clauseIndex, out varEntryDiedAddr);
    internal void MirrorSwitchTableIntoDynamicLink(int mergedTableId, SwitchTable newTable)
        => ChainPatcher.MirrorSwitchTableIntoDynamicLink(mergedTableId, newTable);
    internal int? PeekDiedAddr(int functorId, int clauseIndex) => ChainPatcher.PeekDiedAddr(functorId, clauseIndex);
    internal int? PeekNextAddr(int functorId, int clauseIndex) => ChainPatcher.PeekNextAddr(functorId, clauseIndex);

    /// <summary>The chain table for the current persistent buffer (owned by
    /// the patcher component).</summary>
    internal DynChainTable DynChains => ChainPatcher.Chains;
    internal void ResetDynChains() => ChainPatcher.ResetChains();
    internal void AssociateEngineWithCurrentChains(Activation engine)
        => ChainPatcher.AssociateEngineWithCurrentChains(engine);

    internal static int TryReuseFreeChunk(FreeCodeList freeChunks, int needed)
        => DynamicCodePatcher.TryReuseFreeChunk(freeChunks, needed);
}
