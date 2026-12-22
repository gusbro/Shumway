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

    /// <summary>Whether calls of dynamic predicates are answered from their
    /// fact tables (ADR-041, fact tables amendment).</summary>
    internal bool FactTables
    {
        get => ChainPatcher.FactTables;
        set => ChainPatcher.FactTables = value;
    }
    internal long FactCallsAnswered => ChainPatcher.FactCallsAnswered;
    internal long FactCallsInModule => ChainPatcher.FactCallsInModule;
    internal long FactRowsResumedInModule => ChainPatcher.FactRowsResumedInModule;
    internal long FactCallsFailed => ChainPatcher.FactCallsFailed;
    internal long FactCallsDeclined => ChainPatcher.FactCallsDeclined;
    internal long FactDispatchEntries => ChainPatcher.FactDispatchEntries;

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
