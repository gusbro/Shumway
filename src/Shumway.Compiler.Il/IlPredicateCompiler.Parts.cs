using System.Runtime.CompilerServices;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Compiler.Il;

// An indexed predicate too large for one method, in several: a head that
// decides the index and parts that hold the clauses. A part is a method of
// its own, with its own cursors, within the JIT's limits. A choice point
// names a delegate and a cursor, so an alternative in a part is retried
// there, without the head. Design: docs/design/region-jit-limits.md.
public sealed partial class IlPredicateCompiler
{
    /// <summary>Whether an indexed predicate past the limits of one method is
    /// compiled as a head and parts. Off (<c>SHUMWAY_IL_PARTS=0</c>): it keeps
    /// the method it had, or stays on the interpreter.</summary>
    public static bool CompileInParts { get; set; }
        = Environment.GetEnvironmentVariable("SHUMWAY_IL_PARTS") != "0";

    /// <summary>For tests: the parts of the last predicate compiled in parts.</summary>
    internal static int LastPartCount;

    /// <summary>For tests: whether those parts were of a chain with no index.</summary>
    internal static bool LastPartsWereAChain;

    private const int MaxParts = 256;

    // A cut that leaves a part past a limit is tried again with more parts.
    private const int PartAttempts = 3;

    // The share of a limit a part is cut to fill: the clauses are cut by
    // their bytecode, which follows their IL only roughly.
    private const double PartFill = 0.7;

    // A cursor of a part as the head takes it: the part, counted from 1, in
    // the bits from this one up, and the part's own cursor below. A resume
    // marker names a predicate and a cursor, and the predicate's delegate is
    // the head: a part's resume, wake and else points are minted with this
    // form, and the head hands each to its part. A part's own cursors stay
    // under 1 << 18 (the wake points start there) plus its wake points.
    private const int PartCursorShift = 20;
    private const int PartCursorMask = (1 << PartCursorShift) - 1;

    private static int HeadCursor(int part, int cursor) => ((part + 1) << PartCursorShift) | cursor;

    // While a part is emitted: its HeadCursor base. 0 otherwise.
    private static int _emitPartCursorBase;

    /// <summary>The cursor a resume marker of <paramref name="functorId"/>
    /// carries. In a part, a point of the predicate being emitted takes the
    /// head's form. Cursor 0 is a call to the predicate, itself included, and
    /// stays 0: no point of a part is its cursor 0.</summary>
    private static int PartCursor(int functorId, int cursor)
        => _emitPartCursorBase != 0 && functorId == _emitOwnerFid && cursor != 0
            ? _emitPartCursorBase | cursor
            : cursor;

    /// <summary>What a part's emission needs from the predicate around it.</summary>
    internal sealed class IndexedPart
    {
        /// <summary>Loads the head's delegate.</summary>
        public required SelfDelegateEmitter Head { get; init; }
    }

    /// <summary>What the emission of a part of a chain of clauses needs.</summary>
    internal sealed class ChainPart
    {
        /// <summary>Loads the delegate of the next part; null in the last.</summary>
        public SelfDelegateEmitter? Next { get; init; }
    }

    // Runtime methods only: a persisted method cannot name a holder slot.
    private static bool PartsApply
        => CompileInParts && IlJitLimits.DeclineWhenExceeded
           && _persistPatches is null && !CpsEmitting && !WamCps;

    /// <summary>The indexed model of a predicate past the cursor budget of one
    /// method, when it can be compiled in parts.</summary>
    private static bool TryDescribeIndexedForParts(CompiledPredicate predicate,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap,
        out IlIndexedDispatchInfo? info)
    {
        info = null;
        if (!PartsApply) return false;
        if (predicate.IlIndexedPartsShapeMemo is not IlShapeMemo memo)
        {
            var callFids = new List<int>();
            IlIndexedDispatch.TryDescribePastCursorBudget(predicate,
                (op, pc) => IsClauseBodyOpcodeStructural(op, predicate, pc, callFids),
                out var raw);
            memo = new IlShapeMemo(raw, callFids);
            predicate.IlIndexedPartsShapeMemo = memo;
        }
        return memo.Resolve(calleeMap, out info);
    }

    /// <summary>How many times over the limits of one method the emitted
    /// predicate is: the largest of its ratios to them.</summary>
    private static double MethodLoad(IlEmit emit, IlIndexedDispatchInfo info)
        => Math.Max(MethodLoad(emit), (double)info.Nodes.Count / Activation.ResumeMarkerCursorStride);

    private static double MethodLoad(IlEmit emit)
    {
        double load = (double)emit.LocalRefCount / IlJitLimits.LocalRefs;
        load = Math.Max(load, (double)emit.Size / IlJitLimits.IlBytes);
        load = Math.Max(load, (double)emit.InstructionCount / IlJitLimits.Instructions);
        load = Math.Max(load, (double)(emit.LocalCount + 2) / IlJitLimits.Locals);
        load = Math.Max(load, (double)emit.BlockCount / IlJitLimits.BasicBlocks);
        // Not a limit of Exceeded: past it the method is optimized, but the
        // JIT inlines no helper more into it, and a clause is mostly helpers.
        // A part is cut to stay under it, as a region is planned to.
        int target = IlRegionCost.LocalsTarget;
        return target <= 0 ? load
            : Math.Max(load, (double)IlRegionCost.Locals(emit.LocalCount, emit.InlineCount) / target);
    }

    private IlEmit EmitWholeIndexed(CompiledPredicate predicate, IlIndexedDispatchInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap, int holderKey)
    {
        var emit = NewPredicateEmit($"ShumwayIl_idx_{predicate.FunctorId}");
        AttachRegisterFile(emit);   // ADR-060
        EmitIndexedDispatchBody(emit, predicate, info, calleeMap, SelfFromHolder(holderKey),
            typeof(Func<Activation, int, bool>));   // runtime path: SelfFromHolder → Func
        EmitRegionTail(emit);
        return emit;
    }

    /// <summary>A predicate past the cursor budget: in parts, or not at all.
    /// The whole predicate is emitted once for its size and dropped.</summary>
    private PredicateDelegate CompileIndexedPastCursorBudget(
        CompiledPredicate predicate, IlIndexedDispatchInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap)
    {
        lock (IndexedDelegateHolder.RegistrationLock)
        {
            int headKey = _nextHolderKey;
            var whole = EmitWholeIndexed(predicate, info, calleeMap, headKey);
            return CompileIndexedInParts(predicate, info, calleeMap, headKey, MethodLoad(whole, info))
                ?? throw new IlJitLimitsException("no cut of its clauses fits a method");
        }
    }

    /// <summary>Emits the predicate as a head and parts and registers them.
    /// Null when no cut tried leaves every part within the limits. The caller
    /// holds the registration lock and owns <paramref name="headKey"/>.</summary>
    private PredicateDelegate? CompileIndexedInParts(
        CompiledPredicate predicate, IlIndexedDispatchInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap, int headKey, double load)
    {
        IndexGraph? graph = IlIndexGraph.Build(info);
        if (graph is null) return null;
        int clauses = info.Clauses.Count;
        int parts = Math.Max(2, (int)Math.Ceiling(load / PartFill));
        int nextKey = Math.Max(_nextHolderKey, headKey + 1);
        try
        {
            for (int attempt = 0; attempt < PartAttempts; attempt++)
            {
                parts = Math.Min(parts, clauses);
                if (parts > MaxParts) return null;
                var plan = CutIndexedParts(info, parts);
                int baseKey = nextKey;
                nextKey += plan.Parts.Length;
                var delegates = EmitIndexedParts(predicate, plan, calleeMap, headKey, baseKey);
                if (delegates is null)
                {
                    if (parts == clauses) return null;   // a clause alone is past a limit
                    parts = parts * 3 / 2 + 1;
                    continue;
                }
                for (int j = 0; j < delegates.Length; j++)
                {
                    // Compiled here, with the head, and not at a part's first call.
                    RuntimeHelpers.PrepareDelegate(delegates[j]);
                    IndexedDelegateHolder.Register(baseKey + j, delegates[j]);
                }
                PredicateDelegate head =
                    new PartsHead(delegates, graph, plan.PartOfNode, plan.CursorOfNode).Run;
                NoteArtifactDelegate(head, Array.Empty<object>());
                IndexedDelegateHolder.Register(headKey, head);
                LastPartCount = delegates.Length;
                LastPartsWereAChain = false;
                return head;
            }
            return null;
        }
        finally { _nextHolderKey = nextKey; }
    }

    private PredicateDelegate[]? EmitIndexedParts(
        CompiledPredicate predicate, IndexedPartPlan plan,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap, int headKey, int baseKey)
    {
        var part = new IndexedPart { Head = SelfFromHolder(headKey) };
        var delegates = new PredicateDelegate[plan.Parts.Length];
        for (int j = 0; j < delegates.Length; j++)
        {
            var emit = NewPredicateEmit($"ShumwayIl_idx_{predicate.FunctorId}_part{j}");
            AttachRegisterFile(emit);   // ADR-060
            _emitPartCursorBase = HeadCursor(j, 0);
            try
            {
                EmitIndexedDispatchBody(emit, predicate, plan.Parts[j], calleeMap,
                    SelfFromHolder(baseKey + j), typeof(Func<Activation, int, bool>), part);
                EmitRegionTail(emit);
            }
            finally { _emitPartCursorBase = 0; }
            if (IlJitLimits.Exceeded(emit, out _)) return null;
            delegates[j] = FinishEmit(emit,
                $"compile fid={predicate.FunctorId} {FidName(predicate.FunctorId)}/{predicate.Arity}"
                + $" part {j + 1}/{delegates.Length} clauses={plan.Parts[j].Clauses.Count}",
                regionTailDone: true);
        }
        return delegates;
    }

    private sealed class IndexedPartPlan
    {
        /// <summary>The model of each part: its clauses, their nodes with
        /// cursors of the part, and a bridge node for each chain that goes on
        /// in another part.</summary>
        public required IlIndexedDispatchInfo[] Parts { get; init; }

        /// <summary>By node of the whole predicate: the part that has it.</summary>
        public required int[] PartOfNode { get; init; }

        /// <summary>By node of the whole predicate: its cursor in that part.</summary>
        public required int[] CursorOfNode { get; init; }
    }

    /// <summary>Cuts the clauses, in source order, into at most
    /// <paramref name="parts"/> runs of about the same bytecode. A node goes
    /// with its clause.</summary>
    private static IndexedPartPlan CutIndexedParts(IlIndexedDispatchInfo info, int parts)
    {
        int clauseCount = info.Clauses.Count, nodeCount = info.Nodes.Count;
        int[] partOfClause = CutClauses(info.Clauses, parts);
        int partCount = partOfClause[clauseCount - 1] + 1;

        var clausesOf = new List<(int Start, int End)>[partCount];
        var nodesOf = new List<ChainNode>[partCount];
        for (int p = 0; p < partCount; p++)
        {
            clausesOf[p] = new List<(int, int)>();
            nodesOf[p] = new List<ChainNode>();
        }
        var clauseInPart = new int[clauseCount];
        for (int i = 0; i < clauseCount; i++)
        {
            clauseInPart[i] = clausesOf[partOfClause[i]].Count;
            clausesOf[partOfClause[i]].Add(info.Clauses[i]);
        }

        var partOfNode = new int[nodeCount];
        var indexInPart = new int[nodeCount];
        for (int g = 0; g < nodeCount; g++)
        {
            int clause = info.Nodes[g].ClauseIndex;
            int p = partOfNode[g] = partOfClause[clause];
            indexInPart[g] = nodesOf[p].Count;
            nodesOf[p].Add(new ChainNode(clauseInPart[clause], NextCursor: -1));
        }
        var bridges = new Dictionary<(int Part, int Node), int>();
        for (int g = 0; g < nodeCount; g++)
        {
            int next = info.Nodes[g].NextCursor;
            if (next < 0) continue;
            int p = partOfNode[g];
            int nextInPart;
            if (partOfNode[next] == p) nextInPart = indexInPart[next];
            else if (!bridges.TryGetValue((p, next), out nextInPart))
            {
                nextInPart = nodesOf[p].Count;
                nodesOf[p].Add(new ChainNode(ClauseIndex: -1, NextCursor: -1,
                    Bridge: HeadCursor(partOfNode[next], indexInPart[next] + 1)));
                bridges.Add((p, next), nextInPart);
            }
            nodesOf[p][indexInPart[g]] = nodesOf[p][indexInPart[g]] with { NextCursor = nextInPart };
        }

        var models = new IlIndexedDispatchInfo[partCount];
        var noEntries = new Dictionary<int, int>();
        for (int p = 0; p < partCount; p++)
            models[p] = new IlIndexedDispatchInfo
            {
                Clauses = clausesOf[p],
                Nodes = nodesOf[p],
                AddrToEntryCursor = noEntries,   // a part decides no index
                SwitchTables = info.SwitchTables,
                Bytecode = info.Bytecode,
                EntryAddress = info.EntryAddress,
            };
        var cursorOfNode = new int[nodeCount];
        for (int g = 0; g < nodeCount; g++) cursorOfNode[g] = indexInPart[g] + 1;
        return new IndexedPartPlan { Parts = models, PartOfNode = partOfNode, CursorOfNode = cursorOfNode };
    }

    /// <summary>The part of each clause: the clauses, in source order, in at
    /// most <paramref name="parts"/> runs of about the same bytecode.</summary>
    private static int[] CutClauses(IReadOnlyList<(int Start, int End)> clauses, int parts)
    {
        long total = 0;
        foreach (var (s, e) in clauses) total += e - s;
        var partOfClause = new int[clauses.Count];
        long seen = 0;
        int last = 0;
        for (int i = 0; i < clauses.Count; i++)
        {
            int p = total == 0 ? 0 : (int)Math.Min(parts - 1, seen * parts / total);
            // A long clause skips no part: the parts stay dense.
            last = i == 0 ? 0 : Math.Min(p, last + 1);
            partOfClause[i] = last;
            seen += clauses[i].End - clauses[i].Start;
        }
        return partOfClause;
    }

    private IlEmit EmitWholeChain(CompiledPredicate predicate, TryMeElseChainInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap, int holderKey)
    {
        var emit = NewPredicateEmit($"ShumwayIl_tryelse_{predicate.FunctorId}");
        AttachRegisterFile(emit);   // ADR-060
        EmitTryMeElseChainBody(emit, predicate, info, calleeMap, SelfFromHolder(holderKey),
            typeof(Func<Activation, int, bool>));   // runtime path: SelfFromHolder → Func
        EmitRegionTail(emit);
        return emit;
    }

    /// <summary>A chain of clauses with no index, as parts: each a run of
    /// consecutive clauses, the last of them followed by a bridge to the
    /// first clause of the next part. The head runs a call in the first part
    /// and a part's own points in that part. Null when no cut tried leaves every part within the limits. The
    /// caller holds the registration lock and owns <paramref name="headKey"/>.</summary>
    private PredicateDelegate? CompileChainInParts(
        CompiledPredicate predicate, TryMeElseChainInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap, int headKey, double load)
    {
        int clauses = info.Clauses.Count;
        int parts = Math.Max(2, (int)Math.Ceiling(load / PartFill));
        int nextKey = Math.Max(_nextHolderKey, headKey + 1);
        try
        {
            for (int attempt = 0; attempt < PartAttempts; attempt++)
            {
                parts = Math.Min(parts, clauses);
                if (parts > MaxParts) return null;
                int[] partOfClause = CutClauses(info.Clauses, parts);
                int count = partOfClause[clauses - 1] + 1;
                int baseKey = nextKey;
                nextKey += count;
                int Key(int j) => baseKey + j;

                var delegates = new PredicateDelegate[count];
                bool fits = true;
                for (int j = 0, from = 0; j < count; j++)
                {
                    var run = new List<(int Start, int End)>();
                    for (; from < clauses && partOfClause[from] == j; from++) run.Add(info.Clauses[from]);
                    var emit = NewPredicateEmit($"ShumwayIl_tryelse_{predicate.FunctorId}_part{j}");
                    AttachRegisterFile(emit);   // ADR-060
                    _emitPartCursorBase = HeadCursor(j, 0);
                    try
                    {
                        EmitTryMeElseChainBody(emit, predicate, new TryMeElseChainInfo { Clauses = run },
                            calleeMap, SelfFromHolder(Key(j)), typeof(Func<Activation, int, bool>),
                            new ChainPart { Next = j + 1 < count ? SelfFromHolder(Key(j + 1)) : null });
                        EmitRegionTail(emit);
                    }
                    finally { _emitPartCursorBase = 0; }
                    if (IlJitLimits.Exceeded(emit, out _)) { fits = false; break; }
                    delegates[j] = FinishEmit(emit,
                        $"compile fid={predicate.FunctorId} {FidName(predicate.FunctorId)}/{predicate.Arity}"
                        + $" part {j + 1}/{count} clauses={run.Count}",
                        regionTailDone: true);
                }
                if (!fits)
                {
                    if (parts == clauses) return null;   // a clause alone is past a limit
                    parts = parts * 3 / 2 + 1;
                    continue;
                }
                for (int j = 0; j < count; j++)
                {
                    // Compiled here, and not at a part's first call.
                    RuntimeHelpers.PrepareDelegate(delegates[j]);
                    IndexedDelegateHolder.Register(Key(j), delegates[j]);
                }
                PredicateDelegate head = new PartsHead(delegates, null, null, null).Run;
                NoteArtifactDelegate(head, Array.Empty<object>());
                IndexedDelegateHolder.Register(headKey, head);
                LastPartCount = count;
                LastPartsWereAChain = true;
                return head;
            }
            return null;
        }
        finally { _nextHolderKey = nextKey; }
    }

    /// <summary>The delegate callers run. Cursor 0 is a call: the index picks
    /// the node, a dictionary lookup for a node of many keys, and the part
    /// that has the node runs it; a chain with no index starts at its first
    /// part. Any other cursor is a point of a part in the head's form
    /// (<see cref="HeadCursor"/>): a bridge from another part, or where a
    /// call, a wake or an else branch of the part comes back.</summary>
    private sealed class PartsHead(
        PredicateDelegate[] parts, IndexGraph? graph, int[]? partOfNode, int[]? cursorOfNode)
    {
        public bool Run(Activation engine, int cursor)
        {
            if (cursor != 0)
                return parts[(cursor >> PartCursorShift) - 1](engine, cursor & PartCursorMask);
            if (graph is null) return parts[0](engine, 0);
            int node = IlIndexGraph.Resolve(engine, graph);
            if (node < 0) return false;   // IlIndexedDispatch.FailCursor: no clause can match
            return parts[partOfNode![node]](engine, cursorOfNode![node]);
        }
    }
}
