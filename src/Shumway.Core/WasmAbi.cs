namespace Shumway.Core;

/// <summary>What a compiled predicate hands back when it returns. The wasm
/// never calls managed code: when it needs something only the engine can do,
/// it writes what it needs into the mailbox and returns one of these, and the
/// C# wrapper does it and re-enters at a continuation cursor.</summary>
public enum WasmVerdict
{
    /// <summary>The predicate failed. The wrapper backtracks.</summary>
    Fail = 0,

    /// <summary>It succeeded and there is nothing left to do.</summary>
    Success = 1,

    /// <summary>It succeeded into a tail call: <see cref="WasmAbi.Pc"/> holds
    /// the target, which the wrapper turns into a pending tail call the way
    /// the IL tier's resume markers already do.</summary>
    SuccessTailCall = 2,

    /// <summary>A builtin has to run: <see cref="WasmAbi.BuiltinId"/> says
    /// which, its arguments are in the registers (or, for
    /// <see cref="WasmAbi.UnifyCellsRequest"/>, in the mailbox), and
    /// <see cref="WasmAbi.Cursor"/> says where to come back.</summary>
    BuiltinRequest = 3,

    /// <summary>A choice point has to be pushed (ADR-031's delayed forms push
    /// mid-body, so the push is a boundary anyway).</summary>
    PushChoicePoint = 4,

    /// <summary>A safe point was reached with work pending: the heap crossed
    /// its watermark, or the flags word says a wakeup or an interrupt is
    /// waiting. The wrapper collects / drains and re-enters at the cursor.
    /// </summary>
    Safepoint = 5,

    /// <summary>The compiled code met something it does not handle -- an
    /// attributed variable, an operand past the small-integer lane, a full
    /// trail -- and stepped aside: every scalar is synced and
    /// <see cref="WasmAbi.Pc"/> holds the bytecode address of the very
    /// instruction that stepped, so the interpreter continues there as if the
    /// predicate had never been compiled. The state is the engine's own
    /// arrays, which is what makes deoptimising this cheap.</summary>
    Deopt = 6,
}

/// <summary>The one contract between a compiled wasm predicate and the engine:
/// a mailbox of 64-bit slots at a known address, and an exported function
/// <c>(mailbox: i32, cursor: i32) -&gt; i32</c> whose result is a
/// <see cref="WasmVerdict"/>.
///
/// <para>The module sees two things and no more: the memory it imports, which
/// in the browser is the runtime's own linear memory, and this mailbox inside
/// it. On every entry the wrapper writes fresh bases (the addresses of the
/// engine's pinned arrays) and the WAM scalars into the mailbox, calls, and
/// copies the scalars back. The arrays can only be replaced by managed code,
/// and managed code only runs once the wasm has returned, so a base cannot go
/// stale while the wasm holds it. That is the plan's D2, and it is what
/// answers the open question ADR-042 left about the heap being a managed
/// array.</para>
///
/// <para>Slots are 8 bytes each so a base, a scalar and a flags word all read
/// with one <c>i64.load</c>. A base is an address inside the imported memory:
/// 32 bits of it are meaningful today, and the slot is 64 wide so a future
/// memory64 needs no layout change.</para></summary>
public static class WasmAbi
{
    // ---- bases: where the engine's arrays start, this entry ----
    public const int HeapBase = 0;
    public const int StackBase = 1;
    public const int RegistersBase = 2;
    public const int BindingTrailBase = 3;
    public const int ExtraTrailBase = 4;

    // ---- the WAM scalars, in and out ----
    /// <summary>H — the first free heap cell.</summary>
    public const int HeapTop = 5;
    /// <summary>The heap index at which the wasm must stop and let the engine
    /// collect. Compared on every back edge.</summary>
    public const int HeapWatermark = 6;
    /// <summary>E — the environment (stack) top.</summary>
    public const int StackTop = 7;
    /// <summary>B — the choice-point top.</summary>
    public const int ChoiceTop = 8;
    /// <summary>HB — the heap top as of the youngest choice point.</summary>
    public const int HeapBacktrack = 9;
    /// <summary>TR — the binding trail top.</summary>
    public const int TrailTop = 10;

    // ---- the channel for a bail ----
    /// <summary>Wakeups, interrupts, a cancellation request: anything the
    /// engine wants the wasm to notice without a call. Non-zero means "come
    /// out at the next back edge" (ADR-049's concern: a long loop must not
    /// swallow them).</summary>
    public const int Flags = 11;
    /// <summary>The tail-call target for <see cref="WasmVerdict.SuccessTailCall"/>.
    /// </summary>
    public const int Pc = 12;
    /// <summary>Which builtin, for <see cref="WasmVerdict.BuiltinRequest"/>.</summary>
    public const int BuiltinId = 13;
    /// <summary>Where to re-enter after the wrapper has done what the verdict
    /// asked for. Zero is a fresh entry.</summary>
    public const int Cursor = 14;

    // ---- the rest of the WAM scalars (the backend's working set) ----
    /// <summary>E -- the current environment frame.</summary>
    public const int EnvTop = 15;
    /// <summary>CP -- the continuation (a bytecode address or a resume
    /// marker).</summary>
    public const int ContinuationPc = 16;
    /// <summary>First stack index that does not fit: a frame or choice point
    /// that would cross it makes the code step aside instead.</summary>
    public const int StackLimit = 17;
    /// <summary>First binding-trail index that does not fit.</summary>
    public const int TrailLimit = 18;
    /// <summary>The extra trail's top: saved into every choice point. The
    /// module never pushes extra entries, so a restore that would have to
    /// unwind it asks the host to (the '$unwind_cp_trails' request).</summary>
    public const int ExtraTrailTop = 19;
    /// <summary>The logical-update view generation, saved into choice points.</summary>
    public const int ViewGen = 20;
    /// <summary>B0 -- the cut barrier, saved into choice points.</summary>
    public const int CutBarrier = 21;
    /// <summary>The unify machine's mode: non-zero while building (write),
    /// zero while matching (read). Synced so a step-aside mid-sequence
    /// resumes exactly.</summary>
    public const int WriteMode = 22;
    /// <summary>S -- the unify pointer.</summary>
    public const int UnifyPointer = 23;
    /// <summary>Base of the functor table's mirror in linear memory: one
    /// i64 per functor id, packed <c>(atomId &lt;&lt; 32) | arity</c> exactly
    /// as FunctorTable keeps it. The table is managed state the module
    /// cannot reach, and the mirror is deliberately an exact copy rather
    /// than the arity alone: a wasm-side value that diverges can then be
    /// named (this functor, that atom) instead of only counted.
    ///
    /// <para>An id the host has not mirrored reads as zero, whose arity is
    /// zero: a structure walk enqueues nothing and a sub-index hop misses.
    /// Both are the safe direction.</para></summary>
    public const int FunctorTableBase = 24;

    /// <summary>Diagnostic scratch: a step-aside site may leave the two
    /// values it compared here, so the host can see why it stepped aside
    /// rather than only where. Never read by compiled code.</summary>
    public const int DiagA = 25;
    public const int DiagB = 26;

    /// <summary>Goals dispatched and heap cells claimed inside the module,
    /// added to the engine's own tallies when a chain closes. Without these
    /// the module is invisible to time/1: every call it makes and every cell
    /// it claims never reaches a managed counter, and a run that stays in
    /// wasm reports a handful of inferences for millions of goals. The heap
    /// count is allocations, not the top, so backtracking does not undo it.</summary>
    public const int GoalsRun = 27;
    public const int CellsClaimed = 28;

    /// <summary>Base of the resume table: one i64 per resume marker, indexed
    /// by <c>marker - Activation.ResumeMarkerBase</c>.
    ///
    /// <para>A marker is already a dense id — <c>EncodeResumeMarker</c> interns
    /// the (functor, address) pair and hands back <c>Base + denseId</c> — so
    /// resolving one is a subscript, not a search. That replaces a linear chain
    /// of baked <c>if (bp == const)</c> comparisons, one per choice-point site
    /// in the module.</para>
    ///
    /// <para>Row layout: <c>((moduleId + 1) &lt;&lt; 40) | (function &lt;&lt; 20) |
    /// cursor</c> (<see cref="WasmResumeTable"/>). Zero means the marker does
    /// not resolve here, which is the safe direction: the module returns the
    /// verdict and the host takes over, exactly as it did before there was a
    /// table.</para>
    ///
    /// <para>Per world, never global. Functor ids and the marker pool are
    /// process-wide, but bytecode addresses belong to each engine's code space:
    /// two engines running the same program mint the same markers for different
    /// code. Today that is safe only because resolution is per world, and a
    /// shared table would quietly lose it.</para></summary>
    public const int ResumeTableBase = 29;
    /// <summary>Rows in the resume table. A marker at or past this is newer
    /// than the table and resolves to the host.</summary>
    public const int ResumeTableLength = 30;
    /// <summary>Base of the attribute TABLE's image: two i64 per slot, key
    /// <c>((home + 1) &lt;&lt; 32) | module</c> then the attribute value's heap
    /// index. Key 0 is an empty slot and ends a probe; -1 is a tombstone and
    /// does not.
    ///
    /// <para>Zero here means there is no image and get_attr/3 exits to the
    /// host, which is what it did before there was one -- the same safe
    /// direction an unwritten slot gives every other base.</para>
    ///
    /// <para>The host is the only writer. The module reading a row the store
    /// no longer holds would be unsound, so every mutation goes through the
    /// funnel in Activation.Attrs.cs and the image is rebuilt, never patched,
    /// when the heap collector moves every index at once.</para></summary>
    public const int AttrTableBase = 31;
    /// <summary>Slots minus one: the image is a power of two, so a probe
    /// wraps with an and. Read only when the base is non-zero.</summary>
    public const int AttrTableMask = 33;

    /// <summary>Base of the moduleId -&gt; function-table index array the
    /// in-wasm hop reads: -1 for a module this thread has not registered.
    /// </summary>
    public const int ModuleIndexBase = 32;
    /// <summary>The module that produced the last verdict, written by every
    /// exit to the host and by nothing else. After in-wasm hops it is the only
    /// way the host can tell whose build space a pc is in.</summary>
    public const int CurrentModuleId = 34;

    /// <summary>Scratch for the emitter's DebugLoopGuard (off by default): a
    /// dispatch counter, the last cursor, and a limit the host may set. Kept
    /// here rather than at hand-picked indexes, which is how they came to
    /// overlap the diagnostic tallies once already.</summary>
    public const int DebugGuardLimit = 35;
    public const int DebugGuardCount = 36;
    public const int DebugGuardCursor = 37;
    /// <summary>Hops taken inside wasm during the chain (a module tail-calling
    /// another through the table). The only witness that a crossing stayed in
    /// wasm: a hop that silently went out to the host instead is correct and
    /// slow, and no answer-comparing test can tell.</summary>
    public const int HopCount = 38;

    /// <summary>Base of the CALL marker table: one i32 per functor id, the
    /// resume marker of that functor's fresh entry, 0 for a functor no module
    /// covers. Zero base means no table, and a meta-call steps aside exactly
    /// as it did before there was one.
    ///
    /// <para>What it buys is the only thing a module could not do: call a
    /// goal whose functor it learns at run time. A marker is interned by the
    /// host, so it cannot be computed from a functor; with the marker in hand
    /// the module takes the ordinary resume probe.</para></summary>
    public const int CallMarkerBase = 39;
    /// <summary>Entries in the call-marker table. A functor id at or past
    /// this is newer than the table and steps aside.</summary>
    public const int CallMarkerLength = 40;

    /// <summary>Base of the meta-call inline cache: two i64 per slot, key
    /// <c>((moduleAtom + 1) &lt;&lt; 32) | goalFunctor</c> then the resolved
    /// functor. Zero base means no cache and a module-tagged meta-call steps
    /// aside, as it always did.
    ///
    /// <para>The resolved functor, not a marker: the module reads the marker
    /// from <see cref="CallMarkerBase"/> afterwards, so an eviction that
    /// zeroes that row invalidates this cache for free.</para></summary>
    public const int MetaCacheBase = 41;
    /// <summary>Slots minus one. Read only when the base is non-zero.</summary>
    public const int MetaCacheMask = 42;

    /// <summary>Base of the atom marker table: one i32 per atom id, the
    /// fresh-entry marker of the zero-arity predicate of that name. Zero
    /// base means none is staged and an atom goal steps aside.
    ///
    /// <para>It exists because a module can index but not search: a bare
    /// atom goal gives it an atom id, and (atom, 0) -&gt; functor is a
    /// lookup only the host can do.</para></summary>
    public const int AtomMarkerBase = 43;
    /// <summary>Entries in the atom marker table.</summary>
    public const int AtomMarkerLength = 44;

    /// <summary>How far a cut may go without reaching a
    /// setup_call_cleanup/3 handler: zero while none is live, else a cut to
    /// <c>barrier</c> reaches one when <c>barrier + 1</c> is below the value
    /// (Activation.WasmCleanupReach).
    ///
    /// <para>A cut that reaches a handler runs its cleanup before the next
    /// goal, and running a cleanup is meta-calling a goal from inside the
    /// cut -- host work. So the module's cut steps aside there, and its
    /// inline meta-call cut whenever any handler is live, the common case
    /// being none.</para>
    ///
    /// <para>A slot of its own rather than a Flags bit: Flags makes the code
    /// bail at the next safe point, and this must stop one emitted form, not
    /// the whole chain.</para></summary>
    public const int CleanupReach = 45;

    /// <summary>The thread's function table, as emscripten names it. Every
    /// module a thread registers lands in this one, which is what lets a
    /// module reach another without going out to the host.</summary>
    public const string TableModule = "env";
    public const string TableField = "__indirect_function_table";

    /// <summary>Base of the '$fd_dom' functor cells, indexed by interval
    /// count: entry k is the functor of a domain with k intervals, which has
    /// arity 2k (ADR-051). Zero means the table does not reach that far and
    /// the module exits to the host, the same safe direction an unwritten
    /// base gives everywhere else.
    ///
    /// <para>The module needs this because a domain's functor depends on how
    /// many intervals it ends up with, and interning one is the host's. A
    /// removal that splits an interval or empties one changes the count; the
    /// rest reuse the functor already on the heap and never read this.</para>
    /// </summary>
    public const int FdDomFunctorBase = 46;

    /// <summary>Entries in the table above: interval counts 0 through
    /// Length - 1. A domain more fragmented than that exits to the host.
    /// </summary>
    public const int FdDomFunctorLength = 47;

    /// <summary>Trace mode (diagnostic, off unless armed): a ring the
    /// module writes one i64 per traced event into, and the cursor and
    /// capacity that bound it. Zero base means do not trace.
    ///
    /// <para>It exists because the module commits and backtracks inside
    /// wasm without calling anything the engine can see, so no host-side
    /// instrument can compare those against Tier 0's. Writing to memory
    /// rather than calling out keeps the emitted code to a bounds check
    /// and two stores, and the host drains the ring whenever the chain
    /// comes out.</para>
    ///
    /// <para>An entry is (kind | payload &lt;&lt; 8): what happened and one
    /// number about it.</para></summary>
    public const int TraceBase = 48;
    public const int TraceTop = 49;
    public const int TraceLimit = 50;

    /// <summary>The attribute trail log's home column, one i32 per record,
    /// and how many records there are.
    ///
    /// <para>A cut's compaction judges an AttrModify entry by the RECORD's
    /// home, not by anything in the entry, and the record lives in a managed
    /// list. That one read is why the tier's cut hands the whole walk to the
    /// host: measured on clp(Z), 717 of 784 walks read it. The image is the
    /// same shape as the functor mirror -- the host writes, the module only
    /// reads -- so the list stays the single source of truth.</para>
    ///
    /// <para>A record the compaction orphaned reads as int.MinValue, which is
    /// below every floor and so survives every test; that is the same answer
    /// the managed list gives, because a cleared record is (int.MinValue, 0,
    /// 0).</para></summary>
    public const int AttrLogBase = 51;
    public const int AttrLogLength = 52;

    /// <summary>The survival floor an active catch frame imposes: the highest
    /// SnapHeapTop among them, or 0 when there is none.
    ///
    /// <para>A cut drops trail entries that any outer backtrack would make
    /// moot, but a throw is a second unwind consumer that truncates only to
    /// its own snapshot, so every mutation of a cell older than that must
    /// survive. One number, and it cannot change inside a chain: a catch
    /// frame is pushed by '$catch_begin'/2, which is a builtin, and a builtin
    /// ends the chain.</para></summary>
    public const int CatchHeapFloor = 53;

    /// <summary>The highest trail snapshot any catch frame holds, binding and
    /// extra. A compaction that leaves both tops at or above these clipped
    /// nothing, and clipping is control state the module cannot write.
    /// Measured on clp(Z), exactly one walk in 784 had to clip.</summary>
    public const int CatchSnapBindingMax = 54;
    public const int CatchSnapExtraMax = 55;

    /// <summary>Whether the attribute store holds any record at all. A cut
    /// that drops a ValueChange entry may have to drop a dead record with it,
    /// and with an empty store it never does.</summary>
    public const int AttrRecordCount = 56;

    /// <summary>One extra-trail entry as it lies in the shared image:
    /// twenty bytes, a byte of Type then three four-byte fields, one of
    /// which is an eight-byte cell sitting at a four-byte boundary.
    ///
    /// <para>Unaligned on purpose and harmless: a wasm i64.load's align
    /// immediate is a hint, not a constraint. These are asserted against the
    /// managed struct by a test, because a module bakes them and a silent
    /// layout change would have it read the wrong field rather than
    /// fail.</para></summary>
    public const int ExtraTrailEntryBytes = 20;
    public const int ExtraTrailTypeOffset = 0;
    public const int ExtraTrailHeapIdxOffset = 4;
    public const int ExtraTrailOldValueOffset = 8;
    public const int ExtraTrailMarkerOffset = 16;

    /// <summary>Where a compaction parks the attribute records it
    /// orphaned, for the host to clear when the chain comes out.
    ///
    /// <para>A dropped AttrModify entry was the only reference into its
    /// record, and leaving the record standing roots its home and its old
    /// value against the heap GC forever. Clearing it is the fix, and it is
    /// a write into a managed list -- which is why a cut that dropped one
    /// used to hand the whole compaction back, 300 times in one clp(Z) goal
    /// and 47% of everything the module deopted for.</para>
    ///
    /// <para>It is deferrable because it is hygiene and not semantics: the
    /// record is dead the moment its entry is dropped, nothing reads it
    /// again, and clearing it one chain later costs one chain of retention.
    /// A garbage collection in between marks it and moves on, which is the
    /// same thing it did before the compaction existed.</para>
    ///
    /// <para>A full ring is not a correctness problem, only a missed
    /// compaction: the module checks for room in its first pass and declines
    /// exactly as it would for a write it cannot defer.</para></summary>
    public const int AttrOrphanBase = 57;
    public const int AttrOrphanTop = 58;
    public const int AttrOrphanLimit = 59;

    /// <summary>Which functors an arithmetic evaluation may apply, one
    /// i32 per functor id: 0 not evaluable, else (arity &lt;&lt; 8) | op.
    ///
    /// <para>A module cannot compare strings, so the question arrives as a
    /// number, and the table is derived from the evaluator's own name
    /// resolvers so the two cannot disagree. A zero base means an arithmetic
    /// operand that is a compound steps aside, which is what it did before
    /// this existed.</para></summary>
    public const int ArithTableBase = 60;
    public const int ArithTableLength = 61;

    /// <summary>The two cells a get_value hands the host when their pair is
    /// one only the engine's unifier decides, an attributed variable above
    /// all: a builtin request whose id is <see cref="UnifyCellsRequest"/>,
    /// with the operands here and not in the registers, which the head
    /// still needs. The host unifies them and the interpreter goes on at
    /// the cursor, where a wake the bind queued fires at the next goal
    /// boundary: the exit a =/2 site takes, and not the deopt a clause
    /// compiled with the unification in its head took before.</summary>
    public const int UnifyLeft = 62;
    public const int UnifyRight = 63;

    /// <summary>The id of that request in <see cref="BuiltinId"/>: no
    /// registered builtin has it.</summary>
    public const int UnifyCellsRequest = 0x7FFFFFF0;

    /// <summary>A builtin request asking for ADR-049's interrupt at a goal
    /// boundary with a parked wakeup: the high half of <see cref="BuiltinId"/>
    /// is how many argument registers are live, <see cref="Pc"/> the resume
    /// marker (-1: the continuation in CP).</summary>
    public const int WakeRequest = 0x7FFFFFF1;

    /// <summary>Where the expression evaluator leaves its answer: the value
    /// (a 60-bit integer, or the bits of a double) and which of the two it
    /// is. It is a function, so it cannot write the caller's locals.
    /// </summary>
    public const int ArithValue = 62;
    public const int ArithKind = 63;

    /// <summary>Where a module parks an attribute it wrote, for the host
    /// to put in the store when the chain comes out. Entries are four i32:
    /// home, module, the value that was there, the value now.
    ///
    /// <para>The module writes the image and the trail itself, because both
    /// are in linear memory and both are order-sensitive: the trail entry
    /// has to sit between whatever else the chain trails, and a later read
    /// in the same chain has to see the new value. What it cannot write is
    /// the store and the attribute log, and those are what this carries.
    /// Between the write and the drain the image leads the store, which is
    /// sound only because managed code never runs in between: every builtin
    /// request syncs first, and the drain is part of that sync.</para>
    ///
    /// <para>Updates only. An insert would have to place a new key in an
    /// open-addressed table and keep its load factor, and a module that got
    /// that wrong would leave a table that never rebuilds.</para></summary>
    /// <summary>One parked attribute write, six i32 and two of padding.
    ///
    /// <para>Named fields rather than a sign-encoded value: the module makes
    /// four different changes now -- set a value, promote a plain variable
    /// and set one, remove a row, remove the last row and demote the cell --
    /// and telling them apart by the sign of the old value stopped being
    /// something a reader could check.</para></summary>
    public const int AttrWriteEntryInts = 8;
    public const int AttrWriteOp = 0;
    public const int AttrWriteHome = 1;
    public const int AttrWriteModule = 2;
    public const int AttrWriteOld = 3;
    public const int AttrWriteNew = 4;
    /// <summary>1 when the module took a fresh slot in the image, which is
    /// occupancy the host has to count because its own put will not.
    /// </summary>
    public const int AttrWriteFresh = 5;

    /// <summary>Set a value on a row that exists, or on one the module
    /// placed.</summary>
    public const int AttrOpSet = 0;
    /// <summary>The same, on a variable the module promoted: the cell and
    /// its value change are already written and trailed, the record is
    /// not.</summary>
    public const int AttrOpPromote = 1;
    /// <summary>Take a row away; the record keeps others.</summary>
    public const int AttrOpRemove = 2;
    /// <summary>Take the last row away. The module has already demoted the
    /// cell and trailed it.</summary>
    public const int AttrOpRemoveLast = 3;

    public const int AttrWriteBase = 64;
    public const int AttrWriteTop = 65;
    public const int AttrWriteLimit = 66;

    /// <summary>How many entries the extra trail can hold. It was never
    /// needed while the module only ever read the trail.</summary>
    public const int ExtraTrailLimit = 67;

    /// <summary>How many rows the module may still insert into the
    /// attribute image before it has to hand one back.
    ///
    /// <para>An insert into an open-addressed table is only dangerous
    /// because of what it does to the load factor: cross it and the table
    /// has to be rebuilt, which is not a thing a module can do. So the host
    /// says up front how much room there is to the threshold, and the module
    /// spends it. When it runs out it declines one call, the host inserts
    /// that one and rebuilds if it must, and the next staging hands over a
    /// fresh budget.</para>
    ///
    /// <para>Only a fresh slot costs budget. Reusing a tombstone lengthens
    /// no probe that was not already long, and the host's own insert does
    /// not count it either -- the two have to agree about this or the
    /// table's occupancy drifts.</para></summary>
    /// <summary>Where a compaction parks the homes whose attribute record
    /// the engine has to drop.
    ///
    /// <para>A cut that drops a binding entry owes a record with it when the
    /// cell at that home stopped being an attributed variable -- the record
    /// is dead, and leaving it roots everything it points at. It is a write
    /// into the store, so the compaction used to hand the whole walk back
    /// for it: 67 deopts in one clp(Z) goal.</para>
    ///
    /// <para>Deferrable for the reason the orphan clearing is: the record is
    /// unreachable from the moment the cell stops being attributed, since
    /// every read of one starts by checking that. A ring of its own rather
    /// than the write ring, because a write reserves a log index and this
    /// reserves nothing -- sharing would make the k-th write's index depend
    /// on how many drops came before it.</para></summary>
    /// <summary>Base and mask of the reverse functor table: a name and an
    /// arity give the id a Str cell carries.
    ///
    /// <para>What lets a module put a term together. The forward mirror
    /// answers the other direction, which is all taking one apart needs; a
    /// zero base means =../2's composing mode steps aside, as it did before
    /// this existed.</para></summary>
    public const int FunctorReverseBase = 72;
    public const int FunctorReverseMask = 73;

    public const int AttrDropBase = 69;
    public const int AttrDropTop = 70;
    public const int AttrDropLimit = 71;

    public const int AttrMirrorBudget = 68;

    /// <summary>Base and pair count of the global-variable image: (atom id,
    /// cell) pairs, one per key the host would answer a read of -- a live
    /// cell as itself, a snapshot the host re-emits as
    /// <see cref="GlobalVarPayloadSentinel"/>. The image is complete, so a
    /// key it lacks is unset and the module fails the read itself; it is
    /// rewritten at every host boundary, which is where every write
    /// happens. A zero base or a negative count (the pairs did not fit)
    /// means every read goes to the host.</summary>
    public const int GlobalVarBase = 74;
    public const int GlobalVarCount = 75;

    /// <summary>The image's cell for a key whose value is a snapshot: a
    /// functor cell is never a term's value, so no live cell reads as one.
    /// </summary>
    public const long GlobalVarPayloadSentinel = (long)Tag.Functor << Cell.TagShift;

    /// <summary>The cut compaction's watermark: the barrier and parent tops
    /// the last compaction was made against, and the tops it left. A cut to
    /// the same parent over a trail that only grew since walks from the
    /// compacted tops, not from the parent's: the entries below were judged
    /// already, and re-judging them made a run of backtrackable global
    /// writes quadratic. Shared with the host, which keeps the same mark.
    /// </summary>
    public const int CompactBarrier = 76;
    public const int CompactParentBinding = 77;
    public const int CompactParentExtra = 78;
    public const int CompactedBinding = 79;
    public const int CompactedExtra = 80;

    /// <summary>Diagnostic (WasmPredicateCompiler.CountTransfers): dispatches
    /// through a function's loop, and transfers between functions, during
    /// the chain. Zero in a module compiled without the switch.</summary>
    public const int DispatchCount = 81;
    public const int TransferCount = 82;

    /// <summary>The engine's BacktrackFloor (-1 outside a nested driver). A
    /// nested driver's sub-goal, a drained wakeup say, owns only the choice
    /// points above it, so the fail case returns a failure at or below it to
    /// the host instead of resuming the choice point in-chain.</summary>
    public const int BacktrackFloor = 83;

    /// <summary>Where a module parks the wakeups of the attributed variables
    /// it binds, <see cref="WakeEntryInts"/> i32 each: module, the attribute
    /// value, the term bound to, the variable's home. ADR-049: a binding
    /// queues its wakeups and the next goal boundary runs them; the queue is
    /// the host's, so the module parks them, sets
    /// <see cref="FlagWakeupPending"/>, and the host takes them in order when
    /// the chain returns, before it restores or interrupts. A zero base means
    /// binding an attributed variable steps aside.</summary>
    public const int WakeRingBase = 84;
    public const int WakeRingTop = 85;
    public const int WakeRingLimit = 86;
    public const int WakeEntryInts = 4;

    /// <summary>Base and count of the attribute modules the store has seen,
    /// one i32 module id each: the keys a module probes the attribute image
    /// with to learn which modules a variable carries. A variable with more
    /// than one steps aside, so the order of its wakeups stays the record's.
    /// The area holds <see cref="AttrModuleCapacity"/> ids, then two i32 per
    /// module at <see cref="AttrHookOffset"/>: its <c>verify_attributes/4</c>
    /// hook's functor (<see cref="AttrHookIsVerify3"/> when the module has a
    /// /3 hook, <see cref="AttrHookNone"/> when it has none) and the module
    /// the hook's goals run in.</summary>
    public const int AttrModuleBase = 87;
    public const int AttrModuleCount = 88;
    public const int AttrModuleCapacity = 16;
    public const int AttrHookOffset = AttrModuleCapacity * 4;
    public const int AttrHookIsVerify3 = -1;
    public const int AttrHookNone = -2;

    /// <summary>Where a module parks what findall's collect loop hands the
    /// solution buffers, one i64 each: a functor cell opens a buffer
    /// ('$findall_push'), its payload how many of the cells after the ring
    /// held terms then (<see cref="FindallImageTop"/>); an atom or integer
    /// cell, or the cell that names a term laid there, is a solution
    /// ('$findall_record_s'). The buffers are the host's, so the host takes
    /// the entries in order when the chain returns, before any builtin runs.
    /// A zero base means both are requested.</summary>
    public const int FindallRingBase = 89;
    public const int FindallRingTop = 90;
    public const int FindallRingLimit = 91;
    /// <summary>The ring's entries, and the cells after them in the same
    /// area where a module lays the solutions that are terms. A solution
    /// of structures, lists, atoms, integers and floats with no variable
    /// is copied there with its heap indexes counted from the cells'
    /// start, and its entry in the ring is the cell that names the copy:
    /// a structure, a list or a float cell. The collect loop copies a
    /// call's terms back to the heap. Any other solution is requested. The
    /// area has one cell more than these, where the first cell of a term
    /// lands when the cells are full.</summary>
    public const int FindallRingEntries = 256;
    public const int FindallImageCells = 2048;

    /// <summary>Where a module parks the backtrackable global writes it made
    /// in the global-variable image (b_setval/2, Scryer's bb_b_put/2),
    /// <see cref="GlobalWriteEntryLongs"/> i64 each: the key's atom id, the
    /// new cell, the old one. The store and the external trail log are the
    /// host's; the module writes the image row and the MutableSet trail entry,
    /// whose log index is <see cref="ExternalTrailLogLength"/> plus the
    /// entry's place in the ring, and the host appends the log record and
    /// sets the store in that order. A zero base means the write is
    /// requested.</summary>
    public const int GlobalWriteBase = 92;
    public const int GlobalWriteTop = 93;
    public const int GlobalWriteLimit = 94;
    public const int GlobalWriteEntryLongs = 3;
    /// <summary>The external trail log's length as staged.</summary>
    public const int ExternalTrailLogLength = 95;

    /// <summary>Base and mask of the fact-table directory (ADR-054, fact
    /// tables amendment): an open-addressed table of rows of two i32, the
    /// call marker of a dynamic predicate and the address of its table's
    /// descriptor, a zero marker an empty row. The host is its only writer,
    /// and writes while no module runs. A zero base means a call of a
    /// dynamic predicate with no module leaves for the host.</summary>
    public const int FactDirBase = 96;
    public const int FactDirMask = 97;
    /// <summary>The generation of the dynamic database as staged, which a
    /// call that begins in the module sees (ADR-015).</summary>
    public const int DbGeneration = 98;
    /// <summary>The calls the chain's modules answered from a fact table,
    /// and the ones they failed from one.</summary>
    public const int FactAnswered = 99;
    public const int FactFailed = 100;
    /// <summary>The solutions past a call's first that the chain's modules
    /// took from a fact table.</summary>
    public const int FactResumed = 101;
    /// <summary>What a module's match and hash functions are handed
    /// besides their arguments: the address of the terms of the table a
    /// match is asked of; and the hash a hashing answers with.</summary>
    public const int FactTermsAt = 102;
    public const int FactScratch = 103;
    /// <summary>For the match function: zero to compare; to bind, how far
    /// the row's block was moved to its copy, shifted left once, with the
    /// low bit set. And the variables a comparison met whose binding is
    /// trailed under the heap's backtrack mark in the mailbox.</summary>
    public const int FactBind = 104;
    public const int FactOpen = 105;

    // A fact table's descriptor, i32 fields at these byte offsets: its
    // arity, the first row in clause order, and the addresses of its
    // arrays: each row's argument cells (i64, arity a row), the generation
    // each row died at (i64) and the next row in clause order (i32).
    public const int FactArity = 0;
    public const int FactAllHead = 4;
    public const int FactCells = 8;
    public const int FactDied = 12;
    public const int FactAllNext = 16;
    /// <summary>What a call with more than one row left goes on by: the
    /// table's identity, which no other table has, how many rows it holds,
    /// and the address of each row's chain instruction (i32), where the
    /// host resumes the call.</summary>
    public const int FactId = 20;
    public const int FactCount = 24;
    public const int FactEntries = 28;
    /// <summary>For a table with structures or floats in its rows, zero
    /// for one of atoms and integers: by row and argument the cell a
    /// variable takes (i64), the argument's own or the root of its term,
    /// and the end of that term's block (i32, zero for a cell); and the
    /// cells the terms are in (i64), which the roots and the ends index.
    /// A block copied to the heap is relocated as an image is
    /// (TermImage.CopyBlockTo).</summary>
    public const int FactValues = 32;
    public const int FactEnds = 36;
    public const int FactTerms = 40;
    /// <summary>For a table with a row no module reads (a clause with a
    /// body), or one read another way than by its ground blocks, zero for
    /// another table: by row, what a module is told of it (i32, the bits
    /// below; zero for a row it does not read), and its place in clause
    /// order (i64), which a call's candidates are taken in.</summary>
    public const int FactFlags = 44;
    public const int FactSeq = 48;
    /// <summary>A row's flags: it has a string, which a module reads for a
    /// call that compares none; it is copied whole, an argument's term
    /// being no block of its own; and, shifted, where its image starts in
    /// the terms.</summary>
    public const int FactRowText = 2;
    public const int FactRowWhole = 4;
    public const int FactRowImage = 3;
    /// <summary>Then, an argument each, the hash of the rows by that
    /// argument: the addresses of its keys (i64), of each key's first row
    /// (i32, -1 an empty slot), of how many live rows it has (i32) and of
    /// each row's next under its key (i32), its shift and its mask. Zero
    /// keys: the host has not built that hash, and a call bound in the
    /// argument leaves for it. Then, in a table with a row no module
    /// reads, the rows with no key in the argument, candidates under every
    /// key: the first in clause order, the address of each one's next
    /// (i32) and how many are live.</summary>
    public const int FactArgs = 52;
    public const int FactArgBytes = 108;
    public const int FactArgKeys = 0;
    public const int FactArgHead = 4;
    public const int FactArgRows = 8;
    public const int FactArgNext = 12;
    public const int FactArgShift = 16;
    public const int FactArgMask = 20;
    public const int FactArgWildHead = 24;
    public const int FactArgWildNext = 28;
    public const int FactArgWildCount = 32;
    /// <summary>And after them the same nine of the argument's hash by the
    /// functor alone, which a term with a variable is looked up in; and
    /// after those the nine of its hash by the functor and the first
    /// argument together, for a term with a variable whose first argument
    /// is an atom or an integer (<see cref="FactInnerKind"/>).</summary>
    public const int FactArgFunctors = 36;
    public const int FactArgKinds = 3;
    public const int FactInnerKind = 2;

    /// <summary>How deep a term is hashed and compared; past it a term
    /// keys nothing and may match (FactRowTable).</summary>
    public const int FactMaxDepth = 64;

    /// <summary>What a module's match function answers of a row's term
    /// and the call's: they cannot unify; they are the same term; they
    /// may unify, the call's holding a variable; the call's holds what
    /// only the host compares.</summary>
    public const int FactMatchNo = 0;
    public const int FactMatchSame = 1;
    public const int FactMatchOpen = 2;
    public const int FactMatchHosts = 3;

    /// <summary>The choice point of a call with more than one row left is
    /// the chain's own, at the chain instruction of the call's next row,
    /// with these cells after the arguments it saves: the predicate's call
    /// marker, its table's identity, the next row, how many rows the table
    /// had when the call began, the arguments the call came bound in as
    /// bits, the argument whose hash the rows are followed by, -1 for
    /// every row, and the rows after the next one, under the key and
    /// among those with no key. A module that finds the row's chain
    /// instruction in the choice point goes on from the table; the host,
    /// and a module that does not, from the chain.</summary>
    public const int FactCursorCells = 8;
    public const int FactCursorMarker = 0;
    public const int FactCursorTable = 1;
    public const int FactCursorRow = 2;
    public const int FactCursorLimit = 3;
    public const int FactCursorBound = 4;
    public const int FactCursorArgument = 5;
    public const int FactCursorChain = 6;
    public const int FactCursorWild = 7;
    /// <summary>Above the argument in its cell, which hash is followed:
    /// by the whole term (0), by the functor (1), by the functor and the
    /// first argument (<see cref="FactInnerKind"/>).</summary>
    public const int FactCursorByFunctor = 0x100;

    /// <summary>Where the world's fact module sits in this thread's function
    /// table: one module for every module of the world, with the code that
    /// reads a fact table. Its run is at the index and takes the fail
    /// pseudo-cursor <see cref="FactsFailCursor"/>, for a choice point no
    /// module pushed, which may be a table call's; the function a call site
    /// calls is <see cref="FactsCallFunction"/> after it. A world registers
    /// it before any module of its own.</summary>
    public const int FactsModule = 106;
    public const int FactsFailCursor = 0;
    public const int FactsCallFunction = 1;
    /// <summary>The module id the fact module is compiled with, which no
    /// row of the resume table names: -1 is a row with no module.</summary>
    public const int FactsModuleId = -2;
    /// <summary>The export of the fact module's call function, which a
    /// world registers right after run.</summary>
    public const string FactsCallExport = "f1";

    /// <summary>How many of the cells after findall's ring hold terms
    /// (<see cref="FindallImageCells"/>).</summary>
    public const int FindallImageTop = 107;

    /// <summary>As <see cref="CleanupReach"/>, for a cut that owes the host
    /// anything: a cleanup, or a choice point of the host's side stack to
    /// drop. The module's cut tests this one, and looks at which of the two it
    /// is only when it reaches it.</summary>
    public const int CutReach = 108;

    /// <summary>The lowest barrier a cut of the module reached with a choice
    /// point of the side stack above it, staged as int.MaxValue. The host drops
    /// the entries above it at the next sync
    /// (Activation.ReconcileIlChoicePointsToB).</summary>
    public const int LowestCut = 109;

    /// <summary>Non-zero under arity_compat, where a float result of is/2 that
    /// is a whole number is an integer: the module leaves a float result to
    /// the engine.</summary>
    public const int WholeFloats = 110;

    public const int SlotCount = 111;
    public const int SlotSize = 8;
    public const int ByteSize = SlotCount * SlotSize;

    /// <summary>The byte offset of a slot from the mailbox address.</summary>
    public static uint ByteOffset(int slot) => (uint)(slot * SlotSize);

    // ---- flag bits ----
    public const long FlagWakeupPending = 1L << 0;
    public const long FlagInterrupt = 1L << 1;

    // ---- names on the wire ----
    /// <summary>The import module name for the memory the runtime owns.</summary>
    public const string MemoryModule = "env";
    public const string MemoryField = "memory";
    /// <summary>The exported entry point of every compiled predicate.</summary>
    public const string EntryExport = "run";

    /// <summary>A fingerprint of this mailbox layout: every constant above,
    /// by name and value, plus the verdict codes. A baked wasm module reads
    /// mailbox slots by the numbers that were constants at bake time, so a
    /// module loaded into an engine whose layout moved reads the wrong slots
    /// and nothing else would notice -- no trap, no bad verdict, just wrong
    /// addresses. The stamp travels with every relocatable module and is
    /// compared on read. Computed, not hand-bumped: forgetting the bump was
    /// the failure mode.</summary>
    public static readonly ulong Fingerprint = ComputeFingerprint();

    private static ulong ComputeFingerprint()
    {
        const ulong prime = 1099511628211UL;
        ulong h = 14695981039346656037UL;
        void Mix(string name, long value)
        {
            foreach (char c in name) { h ^= c; h *= prime; }
            h ^= (ulong)value; h *= prime;
        }
        // Reflection order is unspecified: sort so the stamp is a function
        // of the layout alone, identical across runtimes and builds.
        var fields = typeof(WasmAbi).GetFields(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        System.Array.Sort(fields, (x, y) => string.CompareOrdinal(x.Name, y.Name));
        foreach (var f in fields)
        {
            if (!f.IsLiteral) continue;
            if (f.FieldType == typeof(int)) Mix(f.Name, (int)f.GetRawConstantValue()!);
            else if (f.FieldType == typeof(long)) Mix(f.Name, (long)f.GetRawConstantValue()!);
        }
        foreach (var name in System.Enum.GetNames(typeof(WasmVerdict)))
            Mix(name, (int)System.Enum.Parse(typeof(WasmVerdict), name));
        return h;
    }
}
