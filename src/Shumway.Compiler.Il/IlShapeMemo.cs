using Shumway.Compiler.Wam;

namespace Shumway.Compiler.Il;

/// <summary>
/// Memoized result of one Tier-1 IL shape analysis
/// (<c>TryDescribeIndexed</c> / <c>TryDescribeTryMeElseChain</c> /
/// <c>TryDescribeSwitchedChain</c> / <c>TryDescribeIndexedAtomPredicate</c>)
/// for one immutable <see cref="CompiledPredicate"/>, stored on the
/// predicate's cache slots (same pattern as <c>PoolFreeMemo</c>).
///
/// <para>The describers were recomputed up to ~8× per predicate across
/// promotion (CanCompile then Compile), the region pipeline
/// (IsRegionMemberEligible / RegionMemberOk / the planner's indexNodeCount /
/// RegionBuiltinResumePcs / EmitRegionInto) and the persisted build
/// (CanPersist / EmitPersistedMethod / BuildPersistableIndexGraph /
/// UsesWamBackedIndexedDispatch) — each a full bytecode walk with ~10+
/// collection allocations.</para>
///
/// <para>The analyses take a <c>calleeMap</c>, but its only influence on the
/// result is conjunctive: <c>IsClauseBodyOpcode</c> rejects a <c>Call</c>
/// opcode whose callee fid is missing from the map (or has no call-site
/// metadata, or when the map is null). So the memo stores the
/// <em>structural</em> describe result — computed with every <c>Call</c>
/// accepted and its callee fid recorded — and <see cref="Resolve{T}"/>
/// re-applies the map-dependent part per call: the memoized info is returned
/// iff every recorded fid resolves in the caller's map. This is exactly
/// equivalent to the unmemoized check, because the describers only ever use
/// the body-opcode predicate as an accept/reject filter (never to branch
/// between result shapes).</para>
///
/// <para>The literal pools are the same: they are the emit's, set on its
/// thread, not the predicate's. The walk accepts an opcode that reads one
/// and records the pool, and <see cref="Resolve{T}"/> asks for it, so a memo
/// made before the pools are set does not refuse the shape to the emit that
/// has them.</para>
/// </summary>
internal sealed class IlShapeMemo
{
    /// <summary>The structural describe result, or null when the bytecode
    /// does not match the shape under any calleeMap.</summary>
    private readonly object? _info;

    /// <summary>The callee fid of every <c>Call</c> opcode the structural
    /// walk validated, in walk order. Empty → the result is
    /// calleeMap-independent. An entry of <c>-1</c> (a Call with no
    /// call-site metadata) can never resolve.</summary>
    private readonly int[] _callFids;

    /// <summary>The literal pools the walk's opcodes read.</summary>
    private readonly IlPools _pools;

    internal IlShapeMemo(object? info, IlShapeDeps deps)
    {
        _info = info;
        _callFids = deps.CallFids.ToArray();
        _pools = deps.Pools;
    }

    /// <summary>Re-applies the calleeMap- and pool-dependent half of the
    /// analysis: returns the memoized describe result iff the shape matched
    /// structurally, every recorded <c>Call</c> callee resolves in
    /// <paramref name="calleeMap"/>, and the emit on this thread has the
    /// pools.</summary>
    internal bool Resolve<T>(
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap, out T? info)
        where T : class
    {
        info = null;
        if (_info is null) return false;
        if (_callFids.Length > 0)
        {
            if (calleeMap is null) return false;
            foreach (int fid in _callFids)
                if (fid < 0 || !calleeMap.ContainsKey(fid)) return false;
        }
        if (!IlPredicateCompiler.HasPools(_pools)) return false;
        info = (T)_info;
        return true;
    }
}

/// <summary>What a structural walk's acceptance rests on besides the
/// predicate: the callee of each <c>Call</c> it accepted and the literal
/// pools its opcodes read.</summary>
internal sealed class IlShapeDeps
{
    internal readonly List<int> CallFids = new();
    internal IlPools Pools;
}

/// <summary>The literal pools an emit reads.</summary>
[System.Flags]
internal enum IlPools
{
    None = 0,
    Floats = 1,
    Strings = 2,
    Images = 4,
}
