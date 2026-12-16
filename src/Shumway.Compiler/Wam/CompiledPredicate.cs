using Shumway.Compiler.Lexer;
using Shumway.Core;

namespace Shumway.Compiler.Wam;

/// <summary>
/// The compiled bytecode for one predicate — all clauses with the same functor
/// and arity, wrapped (if there are two or more) by the WAM choice-point
/// dispatch instructions <c>try_me_else</c>, <c>retry_me_else</c>, and
/// <c>trust_me</c>. A single-clause predicate has no wrapping; its bytecode is
/// exactly its sole <see cref="CompiledClause"/>'s bytes.
///
/// <para><see cref="CallSites"/> contains every <c>call</c> / <c>execute</c>
/// instruction from any of the predicate's clauses, with offsets translated
/// from clause-local to predicate-local. A <see cref="Linker"/> then shifts
/// those once more when concatenating predicates into a program.</para>
/// </summary>
public sealed class CompiledPredicate
{
    public byte[] Bytecode { get; }

    private byte[]? _bytecodeUnfused;

    /// <summary>ADR-029 — <see cref="Bytecode"/> with every fused clause-epilogue
    /// opcode (<c>cut_deallocate_proceed</c> / <c>cut_proceed</c>) expanded back
    /// to its two components (<c>cut</c> + <c>deallocate_proceed</c> / <c>cut</c>
    /// + <c>proceed</c>). The fused forms are Nop-padded to the summed width, so
    /// this array is the same length and every recorded offset (CallSites,
    /// DispatchSites, clause ranges) stays valid against it. The Tier-1 IL
    /// describers / emitters read this, so they never encounter a fused opcode
    /// and need no per-opcode handling; the Tier-0 interpreter runs the fused
    /// <see cref="Bytecode"/>. Lazily computed; returns <see cref="Bytecode"/>
    /// itself when nothing is fused (fusion disabled, or a predicate with no
    /// cut-terminated clause). Benign init race — the result is content-identical
    /// and the reference write is atomic.</summary>
    public byte[] BytecodeUnfused
    {
        get
        {
            if (_bytecodeUnfused is not null) return _bytecodeUnfused;
            byte[]? copy = null;
            int pc = 0;
            while (pc < Bytecode.Length)
            {
                byte b = Bytecode[pc];
                int size = OpcodeTable.Get(b).Size;
                if (size == 0) break;
                var op = (Opcode)b;
                if (op is Opcode.CutDeallocateProceed or Opcode.CutProceed)
                {
                    copy ??= (byte[])Bytecode.Clone();
                    copy[pc] = (byte)Opcode.Cut;                 // operand (slot) at +1 unchanged
                    copy[pc + 5] = (byte)(op == Opcode.CutDeallocateProceed
                        ? Opcode.DeallocateProceed : Opcode.Proceed);
                }
                pc += size;
            }
            return _bytecodeUnfused = copy ?? Bytecode;
        }
    }
    public int FunctorId { get; }
    public int Arity { get; }
    public int ClauseCount { get; }
    public IReadOnlyList<CallSite> CallSites { get; }

    /// <summary>Byte offsets (inside <see cref="Bytecode"/>) of the four-byte BP
    /// operands embedded in <c>try_me_else</c>, <c>retry_me_else</c>,
    /// <c>try</c>, <c>retry</c>, <c>trust</c> and the four address operands of
    /// <c>switch_on_term</c>. Each site currently holds a predicate-local
    /// address; the linker shifts them by the predicate's base position so the
    /// runtime sees absolute program addresses.</summary>
    public IReadOnlyList<int> DispatchSites { get; }

    /// <summary>Switch tables introduced by this predicate's
    /// <c>switch_on_atom</c> / <c>switch_on_integer</c> /
    /// <c>switch_on_structure</c> instructions. The bytecode references each
    /// by its index in this list (predicate-local); the module-level linker
    /// rewrites the operands to module-level ids.</summary>
    public IReadOnlyList<SwitchTable> SwitchTables { get; }

    /// <summary>Byte offsets (inside <see cref="Bytecode"/>) of the four-byte
    /// table-id operand embedded in <c>switch_on_atom</c> /
    /// <c>switch_on_integer</c> / <c>switch_on_structure</c>. The linker adds
    /// the predicate's switch-table base offset to each.</summary>
    public IReadOnlyList<int> SwitchTableIdSites { get; }

    /// <summary>The source position of the predicate's first clause, or
    /// <see cref="SourcePosition.Start"/> when no position is available
    /// (e.g. synthetic predicates produced by the engine, or predicates
    /// reconstructed from a bundle blob). Used by the runtime stack
    /// trace path to point users back to the right source
    /// location.</summary>
    public SourcePosition SourcePosition { get; }

    /// <summary>memoized result of
    /// <see cref="ModuleCompiler.IsCachedPredicateReusable"/>. The bytecode
    /// is immutable once constructed, so the literal-pool scan is a pure
    /// function of this instance; query setup used to re-walk the whole
    /// predicate's bytecode per cached predicate per query. Encoding:
    /// 0 = not yet computed, 1 = false, 2 = true. An <c>int</c> (not
    /// <c>bool?</c>) so the lazy write is atomic — compiled predicates are
    /// shared across engines via the global caches.</summary>
    internal int PoolFreeMemo;

    /// <summary>The transient atoms the code names (<see cref="CodeAtoms.Of"/>),
    /// computed once: the bytecode and its switch tables are immutable.</summary>
    internal CodeAtoms? AtomsMemo;

    /// <summary>The <see cref="LiteralPools"/> instance this predicate's
    /// bytecode was compiled against, when the caller supplied a persistent
    /// (engine-lifetime) pool set — a literal id is stable there while code
    /// names it, so the predicate is skip-cache-reusable against the same pools
    /// even when its bytecode references pool literals (the pool-free test
    /// is only needed for a foreign-pool predicate, e.g. one decoded from a
    /// bundle). Null when compiled against a method-local pool set.</summary>
    public object? PoolsRef;

    /// <summary>The literals this predicate's bytecode names, frozen when it
    /// was built (<see cref="LiteralPools.ViewsFor"/>): set on a snapshot of
    /// a dynamic predicate, whose compile to IL may run on another thread
    /// while the pools are swept. Null for a predicate whose literals are
    /// pinned or referenced for as long as it exists.</summary>
    public LiteralViews? LiteralView;

    /// <summary>memoized Tier-1 IL shape analyses (the
    /// <see cref="PoolFreeMemo"/> precedent). Each slot holds the IL
    /// compiler's <c>IlShapeMemo</c> for one shape recogniser
    /// (indexed dispatch, try_me_else chain, switched chain,
    /// indexed-atom): the structural describe result — a pure function of
    /// the immutable bytecode / call sites / switch tables — plus the
    /// recorded <c>Call</c>-site callee fids whose calleeMap resolvability
    /// is re-checked per call, and the literal pools its opcodes read, which
    /// are asked of the emit per call too. <c>object</c>-typed because the result types
    /// live in <c>Shumway.Compiler.Il</c> (which sees these internals via
    /// InternalsVisibleTo). A reference write is atomic, so the lazy
    /// once-write is safe for predicates shared across engines (a benign
    /// race recomputes the same value).</summary>
    internal object? IlIndexedShapeMemo;
    /// <summary>See <see cref="IlIndexedShapeMemo"/>.</summary>
    internal object? IlTryMeElseShapeMemo;
    /// <summary>See <see cref="IlIndexedShapeMemo"/>.</summary>
    internal object? IlSwitchedChainShapeMemo;
    /// <summary>See <see cref="IlIndexedShapeMemo"/>.</summary>
    internal object? IlIndexedAtomShapeMemo;
    /// <summary>See <see cref="IlIndexedShapeMemo"/>.</summary>
    internal object? IlIndexedPartsShapeMemo;

    /// <summary>ADR-034 — this predicate is a STATIC-style snapshot of a
    /// dynamic predicate's clauses (ADR-023 <c>BuildDynamicSnapshot</c>): no
    /// <c>enter_dynamic</c>/<c>check_visible</c>, so it is structurally
    /// indistinguishable from a static predicate — but its truth can change
    /// at runtime (assert/retract). Callers must not inline it except through
    /// the ADR-034 checked-guard machinery (a clause-entry staleness test +
    /// un-inlined fallback); the predicate's own delegate is evictable
    /// (<c>IlPromotionStore.EvictDelegate</c>) so by-fid dispatch stays
    /// live.</summary>
    public bool IsDynamicSnapshot { get; set; }

    /// <summary>ADR-015, amendment of 2026-12-07: the clause the instruction at
    /// <paramref name="pc"/> of <see cref="Bytecode"/> enters, by its place
    /// among the clauses: a chain instruction's own clause, or the target of
    /// an index bucket's. -1 for any other instruction.</summary>
    public int ClauseEnteredAt(int pc)
    {
        byte[] code = Bytecode;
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

    /// <summary>ADR-034 — the snapshot's clause set contains rule clauses
    /// (bodies). The practical Arity model: a dynamic that ships rules
    /// (<c>:- visible</c> for findall/setof meta-call visibility) is
    /// mutation-cold and eligible for checked caller-inlining; a fact-only
    /// dynamic is a real assert/retract target and is never
    /// caller-inlined.</summary>
    public bool SnapshotHasRules { get; set; }

    /// <summary>One <see cref="SourcePosition"/> per clause, in source
    /// order. Aligned with the <c>Meta(DbgInfo, clauseIndex)</c> opcodes
    /// the predicate compiler emits at each clause boundary:
    /// the entry id encoded in the Meta payload is the clause's index
    /// into this list. The stack-trace path scans backward from the
    /// error PC for the most recent Meta opcode and reads its
    /// payload to look up the precise clause position. Empty for
    /// predicates with no usable position data (e.g. ones rebuilt from
    /// a bundle blob with no position table).</summary>
    public IReadOnlyList<SourcePosition> ClauseSourcePositions { get; }

    /// <summary>ADR-035 — the places a debugger may stop inside this predicate,
    /// with offsets already shifted from clause-local to predicate-local (the
    /// linker shifts them once more, by the predicate's base, when it lays the
    /// program out). Empty unless the predicate was compiled debuggable.
    /// A settable property rather than a constructor parameter because the four
    /// assembly paths already thread nine of those.</summary>
    public IReadOnlyList<DebugStop> DebugStops { get; set; } = Array.Empty<DebugStop>();

    /// <summary>ADR-035 — one entry per clause: the span of bytecode it occupies, and
    /// the variables in its frame. What a debugger reads to answer "which clause is
    /// this address in, and what are its variables called". Offsets are predicate-local
    /// and get the same second shift, by the predicate's base, that
    /// <see cref="DebugStops"/> do. Empty unless compiled debuggable.</summary>
    public IReadOnlyList<DebugClauseFrame> DebugFrames { get; set; }
        = Array.Empty<DebugClauseFrame>();

    /// <summary>ADR-035 — compiled debuggable: a debugger may stop inside it,
    /// which it can only do on the interpreter (a breakpoint is a byte
    /// patched into the bytecode), so no tier promotes it.</summary>
    public bool IsDebuggable => DebugFrames.Count > 0;

    public CompiledPredicate(
        byte[] bytecode,
        int functorId,
        int arity,
        int clauseCount,
        IReadOnlyList<CallSite> callSites,
        IReadOnlyList<int> dispatchSites)
        : this(bytecode, functorId, arity, clauseCount, callSites, dispatchSites,
               Array.Empty<SwitchTable>(), Array.Empty<int>())
    {
    }

    public CompiledPredicate(
        byte[] bytecode,
        int functorId,
        int arity,
        int clauseCount,
        IReadOnlyList<CallSite> callSites,
        IReadOnlyList<int> dispatchSites,
        IReadOnlyList<SwitchTable> switchTables,
        IReadOnlyList<int> switchTableIdSites)
        : this(bytecode, functorId, arity, clauseCount, callSites, dispatchSites,
               switchTables, switchTableIdSites, SourcePosition.Start)
    {
    }

    public CompiledPredicate(
        byte[] bytecode,
        int functorId,
        int arity,
        int clauseCount,
        IReadOnlyList<CallSite> callSites,
        IReadOnlyList<int> dispatchSites,
        IReadOnlyList<SwitchTable> switchTables,
        IReadOnlyList<int> switchTableIdSites,
        SourcePosition sourcePosition)
        : this(bytecode, functorId, arity, clauseCount, callSites, dispatchSites,
               switchTables, switchTableIdSites, sourcePosition,
               Array.Empty<SourcePosition>())
    {
    }

    public CompiledPredicate(
        byte[] bytecode,
        int functorId,
        int arity,
        int clauseCount,
        IReadOnlyList<CallSite> callSites,
        IReadOnlyList<int> dispatchSites,
        IReadOnlyList<SwitchTable> switchTables,
        IReadOnlyList<int> switchTableIdSites,
        SourcePosition sourcePosition,
        IReadOnlyList<SourcePosition> clauseSourcePositions)
    {
        Bytecode = bytecode;
        FunctorId = functorId;
        Arity = arity;
        ClauseCount = clauseCount;
        CallSites = callSites;
        DispatchSites = dispatchSites;
        SwitchTables = switchTables;
        SwitchTableIdSites = switchTableIdSites;
        SourcePosition = sourcePosition;
        ClauseSourcePositions = clauseSourcePositions;
    }
}
