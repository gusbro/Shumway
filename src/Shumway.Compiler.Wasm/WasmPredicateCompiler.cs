using Shumway.Compiler.Wam;
using Shumway.Core;
using WebAssembly;
using WebAssembly.Instructions;
using SwitchTable = Shumway.Core.SwitchTable;
using Tag = Shumway.Core.Tag;

namespace Shumway.Compiler.Wasm;

/// <summary>WAM bytecode to a WebAssembly module (the plan's phase 1, first
/// slice: head matching, integer arithmetic, environment frames, choice
/// points, calls).
///
/// <para>The translation is against the ENGINE's own state: the module reads
/// its bases from the mailbox and manipulates the heap, stack, registers and
/// binding trail exactly as the interpreter would -- same frame layout, same
/// choice-point words, same trail rule -- so control can move between tiers
/// at any instruction boundary. Anything the compiled code cannot do (an
/// attributed variable, arithmetic past the small-integer lane, a full
/// trail) is a <see cref="WasmVerdict.Deopt"/>: sync the scalars, name the
/// bytecode address, and let the interpreter take over mid-clause.</para>
///
/// <para>Control flow is the classic dispatcher loop: every jump target gets
/// a cursor id, a <c>br_table</c> at the top routes to the current cursor's
/// block, and a block ends by setting the cursor and branching back (or
/// returning a verdict). The cursor is also the re-entry vocabulary: resume
/// markers and choice-point BPs name cursors, so a call's return and a
/// backtrack land on the same dispatch.</para></summary>
public static class WasmPredicateCompiler
{
    public static WasmEntry Compile(CompiledPredicate predicate, IWasmCompileEnv env,
                                    bool shared = false,
                                    IReadOnlyList<double>? floatLiterals = null,
                                    IReadOnlyList<TermImage>? imageLiterals = null)
    {
        var g = CompileGroup(
            new[] { new WasmGroupMember(predicate, 0, floatLiterals, imageLiterals) }, env, shared);
        return new WasmEntry(g.Module, predicate.FunctorId, predicate.Arity,
                             g.CursorByAddress, g.RegisterDemand);
    }

    /// <summary>Compiles a group of predicates into one module over a unified
    /// pc space: each member's bias (its linked base in the engine) offsets
    /// its bytecode addresses, so pcs never collide, a deopt pc needs no
    /// translation, and a cross-member call is an internal dispatch jump --
    /// the self-tail mechanism generalised. Cursors are global to the module;
    /// markers carry (fid, global cursor).</summary>
    /// <param name="moduleId">The id the installing world gave this module.
    /// Baked into the code, not read from the mailbox: after a hop the
    /// mailbox is still the chain's, and a module that took its identity
    /// from there would dispatch another module's cursors as its own.</param>
    /// <summary>Trace mode, off unless a diagnostic turns it on before the
    /// module is compiled. See EmitTraceRecord: an unarmed module is byte
    /// for byte the module it was before.</summary>
    public static bool TraceCommits;

    /// <summary>The fact module of a world (WasmAbi.FactsModule): the code
    /// that answers a call from a fact table and goes on over its rows,
    /// once for every module of the world. It holds no predicate and names
    /// nothing of an engine, so one compile serves every world of a
    /// process.</summary>
    /// <summary>The fact module's call function, by its index in the
    /// module: what its WasmAbi.FactsCallExport names.</summary>
    public const int FactsCallIndex = 10;

    public static byte[] CompileFactsModule(bool shared = false)
    {
        var c = new Compilation(Array.Empty<WasmGroupMember>(), new EngineWasmCompileEnv(),
                                WasmAbi.FactsModuleId, cps: false, WasmCpsGrain.EntryPoint);
        byte[] bytes = c.EmitFacts();
        return shared ? WasmSharedMemory.Patch(bytes) : bytes;
    }

    public static WasmGroupEntry CompileGroup(IReadOnlyList<WasmGroupMember> members,
                                              IWasmCompileEnv env, bool shared = false,
                                              int moduleId = 0, bool? cps = null,
                                              WasmCpsGrain? grain = null)
    {
        var c = new Compilation(members, env, moduleId, cps ?? CpsMode, grain ?? CpsGrain);
        c.RejectDispatchOnlyPredicates();
        c.Decode();
        c.RejectOversizeMembers();
        c.RejectIfCrossingsDominate();
        c.AssignCursors();
        byte[] bytes = c.Emit();
        if (shared) bytes = WasmSharedMemory.Patch(bytes);
        var entryCursors = new Dictionary<int, int>(members.Count);
        foreach (var m in members)
            entryCursors[m.Predicate.FunctorId] = c.CursorByAddress[m.Bias];
        return new WasmGroupEntry(bytes, entryCursors, c.CursorByAddress,
                                  c.RegisterDemand, c.CallSites, moduleId);
    }

    /// <summary>Why <paramref name="member"/>, compiled on its own, is refused
    /// before anything is emitted, or null: the phases of
    /// <see cref="CompileGroup"/> that find most refusals, without a module
    /// for each member. A refusal only emission finds still needs a compile.</summary>
    public static string? RefusalBeforeEmit(WasmGroupMember member, IWasmCompileEnv env,
                                            bool? cps = null, WasmCpsGrain? grain = null)
    {
        var c = new Compilation(new[] { member }, env, 0, cps ?? CpsMode, grain ?? CpsGrain);
        try
        {
            c.RejectDispatchOnlyPredicates();
            c.Decode();
            c.RejectOversizeMembers();
            c.RejectIfCrossingsDominate();
            return null;
        }
        catch (WasmCompileException e)
        {
            return e.Message;
        }
    }

    /// <summary>The largest function body a browser takes, in bytes: the
    /// limit the WebAssembly JavaScript interface gives its implementations.
    /// A module with a larger one is refused whole. A clause is in one
    /// function, so a member with a clause that large cannot be compiled.</summary>
    public static int MaxFunctionBytes { get; set; } = 7_654_321;

    /// <summary>A member with more instructions than this is refused before
    /// anything is emitted. No limit by default: a large member is cut into
    /// several functions (<see cref="MemberCutInstructions"/>), and a function
    /// that still comes out too large is found when it is written.</summary>
    public static int MaxMemberInstructions { get; set; } = int.MaxValue;

    /// <summary>A member with more instructions than this is cut into several
    /// functions, at the entries of its clauses and of its index, each of
    /// about the partition budget. One function holding it is one the
    /// browser compiles for minutes on every thread it has and never
    /// optimizes. A smaller member stays whole: a jump from its index to a
    /// clause is then a branch.</summary>
    public static int MemberCutInstructions { get; set; } = 2_000;

    /// <summary>A switch of more keys than this is searched by halving them;
    /// up to it they are compared in turn, which is the shorter code and as
    /// fast.</summary>
    public static int KeyScanLimit { get; set; } = 8;

    /// <summary>Diagnostic: emit a dispatch counter + loop breaker into the
    /// dispatcher (see the guard at the loop top). Off in production.</summary>
    public static bool DebugLoopGuard;

    /// <summary>ADR-061 stage 5, the wasm side of continuation methods:
    /// functions entered at their entry points (see <see cref="CpsGrain"/>),
    /// transfers as tail calls that carry the machine in their arguments, and
    /// resume rows that name the function. Off by default, like the IL
    /// tier's.</summary>
    public static bool CpsMode { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_IL_CPS") == "1";

    /// <summary>Under <see cref="CpsMode"/>, what a function holds: one entry
    /// point, or the leaders of whole members up to the partition budget,
    /// where a return or a backtrack between them is a branch.
    /// <c>SHUMWAY_WASM_CPS_GRAIN=budget</c>.</summary>
    /// <summary>Diagnostic, off: every dispatch through a function's loop
    /// and every transfer between functions (a tail call, a hop, a route
    /// through run) counts into the mailbox (WasmAbi.DispatchCount and
    /// TransferCount), so a test can say how a form moves control without a
    /// clock. Puts real instructions in every module compiled while on.</summary>
    public static bool CountTransfers;

    /// <summary>A run that ends by falling into the next case of its
    /// partition falls into it, where it went round the dispatch loop: the
    /// cases are nested blocks, so the end of one case's code is the start of
    /// the next one's. <c>SHUMWAY_WASM_FALLTHROUGH=0</c> turns it off, for
    /// measuring.</summary>
    public static bool FallThrough { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_WASM_FALLTHROUGH") != "0";

    /// <summary>A partition's verdicts tail-call one epilogue per module that
    /// spills the machine registers into the mailbox, where each one spilled
    /// them in place: the spill was a third of the code a module carries.
    /// <c>SHUMWAY_WASM_SHAREDEXIT=0</c> turns it off, for measuring.</summary>
    public static bool SharedExit { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_WASM_SHAREDEXIT") != "0";

    public static WasmCpsGrain CpsGrain { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_WASM_CPS_GRAIN") == "budget"
            ? WasmCpsGrain.Budget : WasmCpsGrain.EntryPoint;

    /// <summary>Emit the meta-call's guard stamps (which guard declined, and
    /// the functor id it saw) into DiagA/DiagB. Off: unlike the host-side
    /// tallies, this one puts real instructions in every compiled module, so
    /// it cannot ride on SHUMWAY_DIAG -- a stock module would carry a store
    /// per guard. Turned on by hand when a decline has to be explained.
    ///
    /// <para>It earned its keep once already: the inline meta-call declined
    /// every time and the counters said so, but only these stamps said why --
    /// the goal arrives wrapped in '$mqual'(Module, Goal), so the functor the
    /// module reads is the wrapper's, not the goal's.</para></summary>
    public static bool DebugMetaGuards
#if SHUMWAY_DIAG
        = true
#endif
        ;

    /// <summary>What a stamp means, kept beside the codes so the two
    /// cannot drift. 1-16 are the meta-call guards; 17 up are the deopt
    /// reasons every other step-aside site names. A number in a histogram
    /// says the module came out; only the name says whether that is a limit
    /// of the design, a table the host never staged, or work that belongs
    /// to the engine.</summary>
    public static string DeoptReasonName(int code) => code switch
    {
        // Every deopt site stamps a reason or declares that a guard
        // already did, so nothing this compiler emits reads zero. A zero
        // therefore means the module has no stamps at all: it was compiled
        // with DebugMetaGuards off, which is what a bundle baked at build
        // time by a non-diag build looks like.
        0 => "no stamp: a module compiled without stamps (a non-diag bake)",
        17 => "the host set a flag (a wakeup, an interrupt, a cancellation) "
              + "and the module came out at the next boundary",
        18 => "the callee is a builtin the module cannot request directly",
        19 => "the heap reached its watermark: the engine must collect",
        20 => "a packed string reached a dispatch the module hands back",
        21 => "a frame or choice point would cross the stack limit",
        22 => "the binding trail is full",
        23 => "a restore would have to unwind the extra trail",
        24 => "binding an attributed variable: the wakeup is the host's",
        25 => "a general unification only the engine's unifier can do",
        26 => "arithmetic: a shape or an error the evaluator hands to the host",
        29 => "functor/3 of a shape the module does not decompose",
        28 => "a cut with entries on the extra trail: the compaction is the engine's",
        1 => "no call-marker table staged",
        2 => "goal is neither a compound nor an atom",
        4 => "no module covers the goal's functor",
        5 => "goal arity is zero, or wider than the module takes",
        6 => "$mqual module is not a bound atom",
        7 => "$mqual goal is not a compound",
        8 => "no meta cache staged",
        9 => "meta cache has no row for this (module, goal)",
        10 => "meta cache probe found no row in a full pass",
        11 => "resolved arity disagrees with the goal's",
        12 => "the carried cut barrier is not an integer cell",
        13 => "no atom-marker table staged",
        14 => "atom id past the marker table",
        15 => "no module covers this zero-arity goal",
        16 => "a cut that reaches a setup_call_cleanup handler: the cleanup is the host's to run",
        34 => "an arithmetic expression the module does not evaluate",
        35 => "an arithmetic operand that is neither a number nor an expression",
        30 => "a cut dropped an attribute entry, which orphans its record",
        31 => "a cut dropped a binding whose dead record the engine must drop",
        32 => "a cut would leave a catch frame's snapshot to clip",
        33 => "an attribute entry indexes past both the log and the parked rows",
        36 => "a control construct with an if-then goal: the host distributes the module into it",
        37 => "call/1 of a control construct the host converts first: a variable, a qualifier, "
              + "a construct on the left or a goal that is not callable in it",
        // Why an attribute read or write went to the host as its builtin.
        40 => "attribute form: no attribute image staged",
        41 => "attribute form: the module is not a bound atom",
        42 => "attribute form: the variable is bound",
        43 => "attribute write: Attr is unbound",
        44 => "attribute write: Attr's functor is not mirrored",
        45 => "attribute write: no write ring staged",
        46 => "attribute write: the write ring is full",
        47 => "attribute write: no room on the extra trail",
        48 => "attribute write: promoting a variable an orphan record names",
        49 => "attribute write: promoting with fewer than two image slots in the budget",
        50 => "attribute write: the image insert budget is spent",
        51 => "attribute write: no heap room for the new list",
        _ => "unnamed",
    };

    // ---- locals (after the two i32 params: 0 mailbox, 1 entry cursor) ----
    private const uint LCur = 2;      // current cursor
    private const uint LHeapB = 3;    // byte base of the heap
    private const uint LStackB = 4;
    private const uint LRegsB = 5;
    private const uint LTrailB = 6;
    private const uint LH = 7;        // heap top (cell index)
    private const uint LTR = 8;       // binding trail top
    private const uint LE = 9;        // environment frame
    private const uint LB = 10;       // choice point
    private const uint LHB = 11;      // heap backtrack boundary
    private const uint LST = 12;      // stack top
    private const uint LCP = 13;      // continuation
    private const uint LT0 = 14;      // i32 scratch
    private const uint LT1 = 15;
    private const uint LT2 = 16;
    private const uint LDa = 17;      // deref: the last REF's home address
    private const uint LC0 = 18;      // i64 scratch (a cell)
    private const uint LC1 = 19;
    private const uint LC2 = 20;
    private const uint LMode = 21;    // i32: unify write mode
    private const uint LS = 22;       // i32: the unify pointer
    // i64 tallies, after the AEval bank (see EngineLocals): local 31 unused
    // (compiled code counts no inferences) and heap cells claimed, spilled
    // to the mailbox with the scalars.
    private const uint LCells = 32;

    private const long RawIntTag = (long)Tag.RawInt << Cell.TagShift;

    private sealed record Instr(int Pc, Opcode Op, int Size, int Section)
    {
        public int I0, I1, I2, I3, I4;
    }

    private sealed class Compilation(IReadOnlyList<WasmGroupMember> members,
                                     IWasmCompileEnv env, int moduleId, bool cps,
                                     WasmCpsGrain grain)
    {
        private readonly bool _cps = cps;
        private readonly WasmCpsGrain _grain = grain;
        private readonly IReadOnlyList<WasmGroupMember> _members = members;
        private readonly IWasmCompileEnv _env = env;
        private readonly int _moduleId = moduleId;
        private readonly List<Instr> _instrs = new();
        private readonly Dictionary<int, int> _byPc = new();
        private readonly SortedSet<int> _leaders = new();
        private readonly Dictionary<int, int> _cursorByAddr = new();
        private readonly Dictionary<int, int> _callee = new();   // call-site pc -> functor
        // fid -> entry address (the member's bias): the in-group call map.
        private readonly Dictionary<int, int> _entryByFid = new();
        // fid -> entry address of a dynamic predicate's snapshot, for its own
        // tail call alone.
        private readonly Dictionary<int, int> _snapshotEntryByFid = new();
        // fid -> the module of a library that defines it (WasmGroupMember.Module).
        private readonly Dictionary<int, string> _moduleByFid = new();
        // (callerFid, calleeFid) -> call sites between them, for the coupling
        // report. Filled by the cursor pass, which walks every instruction
        // anyway, so it costs nothing at run time and nothing extra to compile.
        private readonly Dictionary<(int, int), int> _callSites = new();
        public IReadOnlyDictionary<(int, int), int> CallSites => _callSites;

        private WasmGroupMember Sec(Instr ins) => _members[ins.Section];
        private int Bias(Instr ins) => _members[ins.Section].Bias;
        private int SelfFid(Instr ins) => _members[ins.Section].Predicate.FunctorId;

        // A call that jumps straight to the callee's entry. Between two
        // modules of a library it goes through the table instead, whose row
        // for the callee is there only once its module is in (ADR-075,
        // decision 12): a jump would run a member whose bytecode is not
        // linked.
        private bool InGroup(int caller, int callee, out int calleeEntry)
            => _entryByFid.TryGetValue(callee, out calleeEntry)
               && (!_moduleByFid.TryGetValue(caller, out var from)
                   || !_moduleByFid.TryGetValue(callee, out var to) || from == to);

        private int OwnerAt(int pc) => _members[_instrs[_byPc[pc]].Section].Predicate.FunctorId;

        public IReadOnlyDictionary<int, int> CursorByAddress => _cursorByAddr;
        private int _failCase;      // pseudo-cursor: backtrack (not re-enterable)
        private int _proceedCase;   // pseudo-cursor: full proceed resolution
        private int _caseCount;     // per partition while its body is emitted

        // Partitions of the cursor space, cut at member boundaries. One
        // function per partition: a single function holding the whole group
        // is over the JIT cliff (both RyuJIT and Liftoff) far below wasm's
        // validation limits — a 643k-instruction body compiles for minutes
        // where 634k takes seconds. Cursors are contiguous per member
        // (leaders are addresses, members' address ranges are disjoint), so
        // a partition is a cursor range [Lo, Hi).
        private readonly List<(int Lo, int Hi)> _parts = new();
        private (int Lo, int Hi) _curPart;
        // Where a large member may be cut: the entries of its clauses and the
        // instructions of its index. Never inside a clause.
        private readonly HashSet<int> _clauseCuts = new();
        // CPS: the function being emitted (1 + partition, K + 1 the resolver).
        private int _curFunction;
        // Emitting a partition's cases, whose blocks TryBrForward counts.
        private bool _inPartition;
        // A verdict tail-calls the module's epilogue (SharedExit), but for
        // the flags check's, which spills in place (_spillInPlace).
        private bool _sharedExit;
        private bool _spillInPlace;
        private bool _epilogueUsed;

        /// <summary>Partition budget in decoded WAM instructions (~40 wasm
        /// instructions each). Two ceilings, and the lower one rules. The
        /// browser's JIT has a cliff near 640k instructions per function,
        /// which a budget of 2,500 stayed far under; but its optimising
        /// tier never arrived for functions of that size either -- V8 tiers
        /// a function up by a per-function budget, and a 100k-instruction
        /// function ran clp(Z) in baseline code for whole benchmarks. With
        /// Liftoff disabled the same module ran 3.5x faster, so the budget
        /// is what small predicates compile to on their own: a function the
        /// optimiser reaches in milliseconds. A member above the budget
        /// alone still gets one function, up to MemberCutInstructions. See
        /// PartitionBudgetTests and LargeMemberCutTests.</summary>
        private const int PartitionBudgetWamInstrs = 300;

        private int UnifierIndex => _parts.Count + 2;   // 0 run, 1..K parts, K+1 resolver
        private int IdentityIndex => _parts.Count + 3;  // and K+3 the comparator
        private int ArithIndex => _parts.Count + 4;     // and K+4 the evaluator
        private int GroundIndex => _parts.Count + 5;    // and K+5 ground/1
        private int AcyclicIndex => _parts.Count + 6;   // and K+6 acyclic_term/1
        private int CompareIndex => _parts.Count + 7;   // and K+7 the standard order
        private int UnwindIndex => _parts.Count + 8;    // and K+8 the extra trail's unwind
        private int ParkIndex => _parts.Count + 9;      // and K+9 an attributed variable's binding
        // The world's fact module alone (WasmAbi.FactsModule): K+10 a call
        // answered from a fact table, K+11 a fact table's term against the
        // call's, K+12 the hash a fact table keys a term by, K+13 the call
        // answered from a table with terms, K+14 from one with a row no
        // module reads.
        private int FactIndex => _parts.Count + FactsCallIndex;
        private int MatchIndex => _parts.Count + 11;
        private int HashIndex => _parts.Count + 12;
        private int TermsIndex => _parts.Count + 13;
        private int MixedIndex => _parts.Count + 14;
        private const int FactHelpers = 5;
        // A module with members: K+10 a solution that is a term laid beside
        // findall's ring, K+11 a call's terms copied back to the heap.
        private int SolutionIndex => _parts.Count + 10;
        private int SolutionsBackIndex => _parts.Count + 11;
        private const int FindallHelpers = 2;
        private int HelperCount => 8 + (_facts ? FactHelpers : FindallHelpers);  // K+2 .. K+11, or .. K+14

        // What the fact code being emitted reads: a table of atoms and
        // integers, one with terms, or one with a row no module reads
        // (which has terms as far as this code goes). Each has code of its
        // own, so a table pays for nothing it has none of.
        private bool _factTerms, _factMixed;

        // The module being compiled is the world's fact module: no member,
        // the resolver and the helpers alone.
        private bool _facts;

        // The helpers the emitted code calls. A helper no call names keeps
        // its slot with a stub: the fixed cost of a module is what it uses
        // (IncrementalCompileCostTests gates it).
        private readonly bool[] _helperUsed = new bool[8 + FactHelpers];

        /// <summary>The index of a helper, which a call is about to name.</summary>
        private uint UseHelper(int index)
        {
            _helperUsed[index - UnifierIndex] = true;
            return (uint)index;
        }
        private int RouterIndex => _parts.Count + 2 + HelperCount;      // CPS only: the cursor router
        private int EpilogueIndex => _parts.Count + 2 + HelperCount;    // not CPS: the verdict epilogue

        /// <summary>CPS: the locals a transfer carries as arguments, 0 to
        /// <see cref="LCP"/>: the mailbox, the cursor (twice: the entry
        /// cursor and LCur), the four bases and the machine registers. The
        /// write mode and the unify pointer are dead at every leader; the
        /// cell tally's base stays in the mailbox.</summary>
        private const int CpsParams = (int)LCP + 1;

        // ------------------------------------------------------------------
        // Decode + census
        // ------------------------------------------------------------------

        public void Decode()
        {
            for (int sec = 0; sec < _members.Count; sec++)
            {
                var m = _members[sec];
                // A dynamic predicate's snapshot is never jumped to directly
                // by another member: its calls go through the entry row, which
                // a mutation clears (ADR-054), so a call that starts after the
                // mutation reaches the predicate as it is then. A baked jump
                // would run the old snapshot for it. Its last call to itself
                // is a jump, guarded as ADR-023 says.
                if (!m.Predicate.IsDynamicSnapshot)
                    _entryByFid[m.Predicate.FunctorId] = m.Bias;
                else
                    _snapshotEntryByFid[m.Predicate.FunctorId] = m.Bias;
                if (m.Module is { } module) _moduleByFid[m.Predicate.FunctorId] = module;
                foreach (var site in m.Predicate.CallSites)
                    _callee[m.Bias + site.OpcodeOffset] = site.CalleeFunctorId;
                DecodeSection(sec);
            }
        }

        // Instruction pcs are biased (linked-absolute); operand addresses
        // stay predicate-local and are biased at their use sites.
        private void DecodeSection(int sec)
        {
            var member = _members[sec];
            byte[] code = member.Predicate.Bytecode;
            int bias = member.Bias;
            int pc = 0;
            while (pc < code.Length)
            {
                var op = (Opcode)code[pc];
                // Meta carries compile-time metadata (DbgInfo) and runs as a
                // no-op; its size comes from its sub-opcode, not the table.
                if (op == Opcode.Meta)
                {
                    if (code[pc + 1] != 0)
                        throw new WasmCompileException($"meta sub-opcode {code[pc + 1]} at {pc}");
                    var meta = new Instr(bias + pc, op, 6, sec);
                    _byPc[bias + pc] = _instrs.Count;
                    _instrs.Add(meta);
                    pc += 6;
                    continue;
                }
                var info = OpcodeTable.Get(code[pc]);
                if (!info.IsDefined || info.Size <= 0)
                    throw new WasmCompileException($"undecodable opcode 0x{code[pc]:X2} at {pc}");
                var ins = new Instr(bias + pc, op, info.Size, sec);
                if (info.Size >= 5) ins.I0 = BytecodeIO.ReadInt32(code, pc + 1);
                if (info.Size >= 9) ins.I1 = BytecodeIO.ReadInt32(code, pc + 5);
                if (info.Size >= 13) ins.I2 = BytecodeIO.ReadInt32(code, pc + 9);
                if (info.Size >= 17) ins.I3 = BytecodeIO.ReadInt32(code, pc + 13);
                if (info.Size >= 21) ins.I4 = BytecodeIO.ReadInt32(code, pc + 17);
                _byPc[bias + pc] = _instrs.Count;
                _instrs.Add(ins);
                Census(ins);
                pc += info.Size;
            }
        }

        // Per-member (per-section) cost census, filled by Census during
        // Decode. sureExits are opcodes that always cross to the host when
        // run (a C# builtin with no inline form -- catch_begin/end, put_attr,
        // most of the registry); compilable are the ones that run inside the
        // module. A call to another predicate is neither: its cost belongs to
        // the callee, which promotes or not on its own (ADR: static promotion
        // census, 2026-09).
        private int[]? _sureExits;
        private int[]? _compilable;

        /// <summary>Refuses to promote a member whose guaranteed host
        /// crossings are not paid for by the work that runs in the module.
        ///
        /// <para>The shape this exists for is catch/3 around a call
        /// (deep3/perftest1.pl): $catch_begin and $catch_end are two host
        /// crossings per execution, the body is one `is`, and the recursion
        /// is a call whose cost is the callee's. Promoted, it ran 24x slower
        /// than Tier-0 in a desktop measurement -- 40,000 crossings for
        /// 20,000 levels. The census is a by-product of the decode pass that
        /// already visits every opcode, so it costs nothing at run time,
        /// which is the whole reason it is static and not measured: measuring
        /// would tax every module that runs well.</para>
        ///
        /// <para>The bar is deliberately low -- reject only when crossings
        /// equal or outnumber the compilable work -- so it catches the clear
        /// losers (deep3) without second-guessing predicates that gain today.
        /// A member with no crossings at all is never in question.</para>
        /// </summary>
        /// <summary>Some predicates are not what their clauses say they are.
        /// <c>':'/2</c> and <c>'$mqual'/2</c> carry a module and a goal, and
        /// the interpreter intercepts them inside its own dispatch: their
        /// clauses exist to have something to name, and running them as
        /// written does not do what calling them does.
        ///
        /// <para>So they cannot be compiled. On the tier <c>':'/2</c> ran
        /// its own body and a qualified goal came back as an
        /// existence_error on the module atom -- not even the goal -- while
        /// Tier 0 answered. Refusing them costs nothing: a call to one takes
        /// the ordinary path for an uncompiled callee and lands on its
        /// bytecode, which is where its meaning lives.</para></summary>
        public void RejectDispatchOnlyPredicates()
        {
            foreach (var m in _members)
            {
                int fid = m.Predicate.FunctorId;
                if (fid != _env.ColonFunctorId && fid != _env.MqualFunctorId)
                    continue;
                var (aid, ar) = Shumway.Core.FunctorTable.Lookup(fid);
                throw new WasmCompileException(
                    $"{Shumway.Core.AtomTable.GetById(aid)?.Name}/{ar} is "
                    + "dispatched by the interpreter, not run as written");
            }
        }

        public void RejectOversizeMembers()
        {
            var instructions = new int[_members.Count];
            foreach (var ins in _instrs) instructions[ins.Section]++;
            for (int sec = 0; sec < _members.Count; sec++)
            {
                if (instructions[sec] > MaxMemberInstructions)
                    throw Oversize(sec, $"{instructions[sec]} instructions -- its function "
                        + "would be larger than a browser takes");
                if (_members[sec].Predicate.IsDynamicSnapshot
                    && instructions[sec] > Shumway.Embedding.WasmPromotionStore.MaxSnapshotInstructions)
                    throw Oversize(sec, $"a snapshot of {instructions[sec]} instructions, over "
                        + $"{Shumway.Embedding.WasmPromotionStore.MaxSnapshotInstructions} -- the browser would compile it "
                        + "in the query that first calls it");
            }
        }

        private WasmOversizeException Oversize(int section, string why)
        {
            int fid = _members[section].Predicate.FunctorId;
            var (aid, ar) = Shumway.Core.FunctorTable.Lookup(fid);
            return new WasmOversizeException(fid,
                $"{Shumway.Core.AtomTable.GetById(aid)?.Name}/{ar}: {why}");
        }

        public void RejectIfCrossingsDominate()
        {
            if (_sureExits is null) return;
            for (int sec = 0; sec < _members.Count; sec++)
            {
                int exits = _sureExits[sec];
                // A single crossing never disqualifies. A one-line wrapper
                // over a C# builtin (clpfd_iv/3 and friends) crosses once
                // whether it is promoted or not -- promoted it exits mid-
                // chain, refused it closes and reopens the chain -- so
                // refusing it buys nothing and measured worse on queens_fd
                // (chains 1,459 -> 2,669 for 174 fewer exits). The damage
                // this census exists for starts at two crossings per pass,
                // which is what catch/3 costs.
                if (exits < 2) continue;
                // A body with real work in it is compiled whatever its
                // crossing count. That is what this census already says
                // it wants -- leave anything with real work alone -- and
                // a ratio cannot say it: a large predicate crosses more
                // in absolute terms simply by being large, so the ratio
                // rejects it on the same evidence that should acquit it.
                //
                // Measured, that is not hypothetical. clp(Z)'s get_atts/2
                // (96 crossings, 746 compilable ops) and put_atts/2 (59,
                // 458) were refused by 3%, and refusing them cost 1,208
                // chain closures in one goal -- every call from compiled
                // code to a refused callee ends a chain and pays a fresh
                // staging, a cost the ratio does not model because it
                // only weighs the callee's own crossings.
                //
                // The floor is where the two populations actually sit,
                // not a tuned margin: everything this census has ever
                // refused has 62 compilable ops or fewer, and the two it
                // should not have refused have 458 and 746.
                const int RealWorkFloor = 128;
                if (_compilable![sec] >= RealWorkFloor) continue;
                // What one host crossing costs, measured in compilable ops
                // it takes to pay for it. The honest number is in the
                // hundreds (a crossing is microseconds, an op's wasm gain is
                // nanoseconds), but the census counts text, not executions:
                // a hot loop re-runs its compilable ops thousands of times
                // per crossing elsewhere (clpfd does exactly that and wins
                // 5.6x with crossings in its text). So the weight stays low
                // on purpose: catch only the bodies whose text is dominated
                // by crossings -- deep3 and its catch helper -- and leave
                // anything with real work alone.
                const int CrossingWeight = 8;
                if (exits * CrossingWeight >= _compilable![sec])
                {
                    var (aid, ar) = Shumway.Core.FunctorTable.Lookup(
                        _members[sec].Predicate.FunctorId);
                    string name = Shumway.Core.AtomTable.GetById(aid)?.Name ?? "?";
                    throw new WasmCompileException(
                        $"{name}/{ar}: {exits} host crossings against "
                        + $"{_compilable[sec]} compilable ops -- promoting it "
                        + "would cross more than it runs");
                }
            }
        }

        /// <summary>Whether a builtin has a form the emitter runs inside the
        /// module rather than exiting to the host. The one place that answer
        /// lives: EmitCall dispatches on exactly these, and the census reads
        /// the same list, so the two cannot drift on which builtins stay in
        /// wasm.</summary>
        /// <summary>Classifies one instruction into the cost census. Called
        /// from Census, so it rides the decode pass. Default is compilable:
        /// the exits and the neutrals are enumerated, everything else runs in
        /// the module.</summary>
        private void CostCensus(Instr ins)
        {
            _sureExits ??= new int[_members.Count];
            _compilable ??= new int[_members.Count];
            int sec = ins.Section;
            switch (ins.Op)
            {
                // A call to another predicate: its work is the callee's, and
                // it reaches the callee by a local jump or an in-wasm hop, so
                // it is neither a crossing nor this member's compilable work.
                //
                // Except a call to this predicate's own '$shum_catchgoal_N' helper.
                // catch/3 in a body is rewritten to that call (MetaTransform.
                // RewriteCatch), and the helper's $catch_begin/$catch_end are
                // the CALLER's catch: two host crossings every time this body
                // runs, owned here even though the opcodes sit in the helper.
                // Counting them only in the helper let deep3 promote with
                // "zero" crossings and bounce wasm-host-wasm on every level.
                // Matching by name is the established contract for these
                // helpers (BundleWriter does the same).
                case Opcode.Call:
                case Opcode.Execute:
                case Opcode.DeallocateExecute:
                case Opcode.DeallocateProceed:
                case Opcode.Proceed:
                case Opcode.CutProceed:
                case Opcode.CutDeallocateProceed:
                // Frame and clause control: bookkeeping, not work that a
                // crossing has to be weighed against.
                case Opcode.Allocate:
                case Opcode.AllocateGetLevel:
                case Opcode.Deallocate:
                case Opcode.TryMeElse:
                case Opcode.RetryMeElse:
                case Opcode.TrustMe:
                case Opcode.Try:
                case Opcode.Retry:
                case Opcode.Trust:
                case Opcode.Fail:
                case Opcode.Jump:
                case Opcode.Meta:
                    if (ins.Op is Opcode.Call or Opcode.Execute or Opcode.DeallocateExecute
                        && _callee.TryGetValue(ins.Pc, out int callee))
                    {
                        var (aid, _) = Shumway.Core.FunctorTable.Lookup(callee);
                        string nm = Shumway.Core.AtomTable.GetById(aid)?.Name ?? "";
                        if (Shumway.Core.GeneratedNames.HelperKind(nm) == "catchgoal") _sureExits[sec] += 2;
                    }
                    return;
                case Opcode.GetBlit:
                case Opcode.PutBlit:
                    // ADR-063: the work of one store per cell, as the unify
                    // stream the image stands for; as one op, a body that
                    // copies its term reads as text dominated by crossings.
                    _compilable[sec] += Math.Max(1, Sec(ins).ImageLiterals?[ins.I0].Length ?? 1);
                    return;
                case Opcode.CallBuiltin:
                case Opcode.ExecuteBuiltin:
                    if (BuiltinHasInlineForm(ins.I0)) _compilable[sec]++;
                    else _sureExits[sec]++;      // a guaranteed host crossing
                    return;
                default:
                    _compilable[sec]++;          // runs in the module
                    return;
            }
        }

        private bool BuiltinHasInlineForm(int builtinId)
            => _env.IsInlineUnify(builtinId)
            || _env.IsInlineCompare(builtinId, out _)
            || (_env.TryGetInlineTypeTest(builtinId, out var t) && t != WasmTypeTest.None)
            || _env.IsInlineGetAttr(builtinId)
            || _env.IsInlineFunctor(builtinId)
            || _env.IsInlineGetFromAttrList(builtinId)
            || _env.IsInlineArg(builtinId)
            || _env.IsInlineTrivial(builtinId, out _)
            || _env.IsInlineAttrListWrite(builtinId, out _)
            || _env.IsInlineUniv(builtinId)
            || _env.IsInlineGround(builtinId)
            || _env.IsInlineGlobalFetch(builtinId)
            || _env.IsInlineAcyclic(builtinId)
            || _env.IsInlineSort(builtinId)
            || _env.IsInlineDomSame(builtinId)
            || _env.IsInlineDomEmpty(builtinId)
            || _env.IsInlineDomContains(builtinId)
            || _env.IsInlineDomDel(builtinId)
            || _env.IsInlineDomSingleton(builtinId)
            || _env.IsInlineMetaCall(builtinId)
            || _env.IsInlineBarrierCall(builtinId)
            || _env.WakeSupportOf(builtinId) != WasmWakeSupport.None
            || _env.IsInlineCompare3(builtinId)
            || _env.FindallFormOf(builtinId) != WasmFindallForm.None
            || _env.IsInlineGlobalStore(builtinId);

        /// <summary>The translatable set, and the reason when it is not.
        /// Everything else in the 57-opcode universe rejects the predicate:
        /// it stays on the tier it was on.</summary>
        private void Census(Instr ins)
        {
            CostCensus(ins);

            switch (ins.Op)
            {
                case Opcode.SwitchOnTerm:
                case Opcode.SwitchOnInteger:
                case Opcode.SwitchOnAtom:
                case Opcode.SwitchOnArg:
                case Opcode.SwitchOnIntegerArg:
                case Opcode.SwitchOnAtomArg:
                case Opcode.SwitchOnStructure:
                case Opcode.SwitchOnStructureArg:
                case Opcode.SwitchOnAtomSub:
                case Opcode.SwitchOnIntegerSub:
                case Opcode.SwitchOnStructureSub:
                case Opcode.Try:
                case Opcode.Retry:
                case Opcode.Trust:
                case Opcode.Allocate:
                case Opcode.Deallocate:
                case Opcode.DeallocateProceed:
                case Opcode.Proceed:
                case Opcode.GetVariableY:
                case Opcode.GetVariableX:
                case Opcode.GetValueY:
                case Opcode.GetValueX:
                case Opcode.PutValueY:
                case Opcode.PutVariableY:
                case Opcode.PutValueX:
                case Opcode.PutVariableX:
                case Opcode.PutInteger:
                case Opcode.PutAtom:
                case Opcode.PutNil:
                case Opcode.GetInteger:
                case Opcode.GetAtom:
                case Opcode.GetNil:
                case Opcode.Call:
                case Opcode.Execute:
                case Opcode.GetStructure:
                case Opcode.GetList:
                case Opcode.GetListA1:
                case Opcode.GetListA2:
                case Opcode.PutStructure:
                case Opcode.PutList:
                case Opcode.UnifyVariableX:
                case Opcode.UnifyVariableY:
                case Opcode.UnifyValueX:
                case Opcode.UnifyValueY:
                case Opcode.UnifyAtom:
                case Opcode.UnifyConstant:
                case Opcode.UnifyInteger:
                case Opcode.UnifyNil:
                case Opcode.UnifyVoid:
                case Opcode.UnifyStructure:
                case Opcode.UnifyList:
                case Opcode.GetConstantA1:
                case Opcode.GetConstantA2:
                case Opcode.PutConstantA1:
                case Opcode.PutConstantA2:
                case Opcode.DeallocateExecute:
                case Opcode.NeckCut:
                case Opcode.Cut:
                case Opcode.GetLevel:
                case Opcode.GetLevelB:
                case Opcode.AllocateGetLevel:
                case Opcode.CutProceed:
                case Opcode.CutDeallocateProceed:
                case Opcode.TryMeElse:
                case Opcode.RetryMeElse:
                case Opcode.TrustMe:
                case Opcode.Jump:
                case Opcode.CallBuiltin:
                case Opcode.ExecuteBuiltin:
                    return;
                case Opcode.GetFloat:
                case Opcode.PutFloat:
                    if (Sec(ins).FloatLiterals is null)
                        throw new WasmCompileException($"{ins.Op} without a float pool at {ins.Pc}");
                    return;
                case Opcode.PutBlit:   // ADR-063
                case Opcode.GetBlit:
                case Opcode.UnifyBlit:
                    if (Sec(ins).ImageLiterals is null)
                        throw new WasmCompileException($"{ins.Op} without an image pool at {ins.Pc}");
                    return;
                case Opcode.SkipIfCopied:
                    return;
                case Opcode.Fail:   // ADR-007, amendment
                case Opcode.AIntCmp:
                case Opcode.Meta:
                case Opcode.Nop:    // padding after the last instruction
                    return;
                case Opcode.PutStructureR:
                case Opcode.PutListR:
                    return;     // the region is validated during emission
                case Opcode.AEvalPush:
                case Opcode.AEvalBin:
                case Opcode.AEvalUn:
                case Opcode.AEvalCmp:
                    return;     // unsupported kinds/ops become deopts, not rejects
                case Opcode.AEvalIs:
                    if (ins.I0 is < 3 or > 6)
                        throw new WasmCompileException($"a_eval_is kind {ins.I0} at {ins.Pc}");
                    return;
                case Opcode.AIntBin:
                    int binOp = (ins.I0 >> 24) & 0xFF;
                    // Add Sub Mul IntDiv Mod Min Max. Refusing min and max
                    // cost the whole predicate: clp(Z)'s cis_min_/3 and
                    // cis_max_/3 were refused over one instruction each, and
                    // between them they were 171 of the 199 calls a compiled
                    // chain could not continue into.
                    if (binOp is not (0 or 1 or 2 or 4 or 5 or 7 or 8))
                        throw new WasmCompileException($"a_int_bin op {binOp} at {ins.Pc}");
                    return;
                default:
                    throw new WasmCompileException($"{ins.Op} at {ins.Pc}");
            }
        }

        // ------------------------------------------------------------------
        // Leaders and cursors
        // ------------------------------------------------------------------

        public void AssignCursors()
        {
            // Every member's entry is a leader (its bias); operand addresses
            // are member-local, so they are biased here at collection.
            foreach (var m in _members) _leaders.Add(m.Bias);
            foreach (var ins in _instrs)
            {
                int b = Bias(ins);
                switch (ins.Op)
                {
                    case Opcode.SwitchOnTerm:
                        _leaders.Add(b + ins.I0); _leaders.Add(b + ins.I1);
                        _leaders.Add(b + ins.I2); _leaders.Add(b + ins.I3);
                        _clauseCuts.Add(b + ins.I0); _clauseCuts.Add(b + ins.I1);
                        _clauseCuts.Add(b + ins.I2); _clauseCuts.Add(b + ins.I3);
                        break;
                    case Opcode.SwitchOnArg:
                        _leaders.Add(b + ins.I1); _leaders.Add(b + ins.I2);
                        _leaders.Add(b + ins.I3); _leaders.Add(b + ins.I4);
                        _clauseCuts.Add(b + ins.I1); _clauseCuts.Add(b + ins.I2);
                        _clauseCuts.Add(b + ins.I3); _clauseCuts.Add(b + ins.I4);
                        break;
                    case Opcode.SwitchOnInteger:
                    case Opcode.SwitchOnAtom:
                    case Opcode.SwitchOnStructure:
                    case Opcode.SwitchOnIntegerArg:
                    case Opcode.SwitchOnAtomArg:
                    case Opcode.SwitchOnStructureArg:
                    case Opcode.SwitchOnAtomSub:
                    case Opcode.SwitchOnIntegerSub:
                    case Opcode.SwitchOnStructureSub:
                    {
                        int tableId = ins.Op switch
                        {
                            Opcode.SwitchOnInteger or Opcode.SwitchOnAtom
                                or Opcode.SwitchOnStructure => ins.I0,
                            // (argIdx, sub0, sub1, tableId)
                            Opcode.SwitchOnAtomSub or Opcode.SwitchOnIntegerSub
                                or Opcode.SwitchOnStructureSub => ins.I3,
                            _ => ins.I1,
                        };
                        var table = Sec(ins).Predicate.SwitchTables[tableId];
                        foreach (int v in table.Values)
                        {
                            _leaders.Add(b + v);
                            _clauseCuts.Add(b + v);
                        }
                        _leaders.Add(b + table.DefaultAddress);
                        _leaders.Add(b + table.MissAddress);
                        _clauseCuts.Add(b + table.DefaultAddress);
                        _clauseCuts.Add(b + table.MissAddress);
                        break;
                    }
                    case Opcode.Try:
                        _leaders.Add(b + ins.I0); _leaders.Add(ins.Pc + 9);
                        _clauseCuts.Add(b + ins.I0); _clauseCuts.Add(ins.Pc + 9);
                        break;
                    case Opcode.Retry:
                        _leaders.Add(b + ins.I0); _leaders.Add(ins.Pc + 5);
                        _clauseCuts.Add(b + ins.I0); _clauseCuts.Add(ins.Pc + 5);
                        break;
                    case Opcode.Trust:
                        _leaders.Add(b + ins.I0);
                        _clauseCuts.Add(b + ins.I0);
                        break;
                    case Opcode.Call:
                    case Opcode.CallBuiltin:
                        _leaders.Add(ins.Pc + 9);   // the return cursor
                        break;
                    case Opcode.TryMeElse:
                    case Opcode.RetryMeElse:
                        _leaders.Add(b + ins.I0);   // the else chain
                        break;
                    case Opcode.Jump:
                        _leaders.Add(b + ins.I0);
                        _wakeJoins.Add(b + ins.I0);
                        break;
                    case Opcode.GetBlit:
                    case Opcode.UnifyBlit:
                        _leaders.Add(b + ins.I2);
                        _wakeJoins.Add(b + ins.I2);
                        break;
                    case Opcode.SkipIfCopied:
                        _leaders.Add(b + ins.I1);
                        _wakeJoins.Add(b + ins.I1);
                        break;
                }
            }
            // A member with no index: the chain of its clauses, each named by
            // the one before. An if-then-else inside a clause uses the same
            // instructions, and only the chain from the entry is clauses.
            foreach (var m in _members)
            {
                if (!_byPc.TryGetValue(m.Bias, out int at)) continue;
                while (at < _instrs.Count && _instrs[at].Op is Opcode.TryMeElse or Opcode.RetryMeElse)
                {
                    int elseAddr = m.Bias + _instrs[at].I0;
                    if (elseAddr <= _instrs[at].Pc || !_byPc.TryGetValue(elseAddr, out int elseAt)) break;
                    _clauseCuts.Add(elseAddr);
                    at = elseAt;
                }
            }
            FindWakeResumes();
            foreach (int addr in _leaders)
                if (!_byPc.ContainsKey(addr))
                    throw new WasmCompileException($"jump target {addr} is not an instruction boundary");
            if (_leaders.Count >= 1 << WasmResumeTable.CursorBits)
                throw new WasmCompileException(
                    $"{_leaders.Count} cursors: past a resume row's cursor field");

            // Cursor 0 is address 0 -- the fresh-entry convention resume
            // markers already use.
            int next = 0;
            foreach (int addr in _leaders)
                _cursorByAddr[addr] = next++;
            _failCase = next;
            _proceedCase = next + 1;

            if (_cps && _grain == WasmCpsGrain.EntryPoint) CutAtEntryPoints();
            else CutByBudget();
            if (_cps)
            {
                _partOfCursor = new int[_failCase];
                for (int p = 0; p < _parts.Count; p++)
                    for (int c = _parts[p].Lo; c < _parts[p].Hi; c++) _partOfCursor[c] = p;
            }

            // The proceed jump table: every in-group non-tail call bakes
            // Cp = marker(callerFid, resume cursor) as a constant; a proceed
            // whose Cp matches jumps straight to the caller's resume instead
            // of returning Success -- the interpreter's marker path, inside
            // the module. Foreign Cp values still return the verdict.
            foreach (var ins in _instrs)
            {
                if (ins.Op is not (Opcode.Call or Opcode.Execute)) continue;
                if (!_callee.TryGetValue(ins.Pc, out int callee)) continue;
                if (_env.TryGetBuiltin(callee, out _)) continue;
                // Who calls whom, counted at compile time: the caller's and
                // callee's functors, one entry per call site. Free (this pass
                // already walks every instruction) and it is the evidence for
                // whether a group could be split along some boundary without
                // putting a host round trip on a hot path.
                var edge = (SelfFid(ins), callee);
                _callSites.TryGetValue(edge, out int seen);
                _callSites[edge] = seen + 1;
            }
        }

        /// <summary>CPS: a partition starts at every entry point -- a member's
        /// entry and the return of a predicate call -- and holds the leaders
        /// up to the next one. The alternatives a choice point resumes stay
        /// with the code before them, so a predicate that backtracks into
        /// itself does it with a branch. A call to a builtin the module
        /// answers itself falls through, so its return does not start
        /// one.</summary>
        private void CutAtEntryPoints()
        {
            var entries = new HashSet<int>();
            foreach (var m in _members) entries.Add(m.Bias);
            foreach (var ins in _instrs)
            {
                if (ins.Op == Opcode.Call
                    && _callee.TryGetValue(ins.Pc, out int callee)
                    && !_env.TryGetBuiltin(callee, out _))
                    entries.Add(ins.Pc + 9);
            }
            var addrs = new List<int>(_leaders);
            int start = 0;
            for (int i = 1; i < addrs.Count; i++)
                if (entries.Contains(addrs[i])) { _parts.Add((start, i)); start = i; }
            _parts.Add((start, addrs.Count));
        }

        private int[] _partOfCursor = Array.Empty<int>();

        // Accumulate whole members until the budget is crossed. A member
        // above the budget alone still gets one partition, up to
        // MemberCutInstructions; a larger one is counted leader by leader and
        // cut at the entries of its clauses and of its index.
        private void CutByBudget()
        {
            var instrsPerSec = new int[_members.Count];
            foreach (var ins in _instrs) instrsPerSec[ins.Section]++;
            var addrs = new List<int>(_leaders);
            int start = 0; long cost = 0; int prevSec = -1;
            for (int i = 0; i < addrs.Count; i++)
            {
                int at = _byPc[addrs[i]];
                int sec = _instrs[at].Section;
                bool large = instrsPerSec[sec] > MemberCutInstructions;
                if (sec != prevSec)
                {
                    if (cost >= PartitionBudgetWamInstrs && i > start)
                    { _parts.Add((start, i)); start = i; cost = 0; }
                    if (!large) cost += instrsPerSec[sec];
                    prevSec = sec;
                }
                else if (large && cost >= PartitionBudgetWamInstrs && i > start
                         && _clauseCuts.Contains(addrs[i]))
                { _parts.Add((start, i)); start = i; cost = 0; }
                // The instructions up to the next leader.
                if (large) cost += (i + 1 < addrs.Count ? _byPc[addrs[i + 1]] : _instrs.Count) - at;
            }
            _parts.Add((start, addrs.Count));
        }

        private int CursorOf(int addr) => _cursorByAddr[addr];

        // ADR-049: the boundaries a parked wakeup can reach whose resume is
        // the instruction itself -- a cut, a builtin -- each made a leader so
        // the interrupt has a cursor to come back to. Found in a pass of its
        // own, before emission knows what it will park: a guess too wide
        // costs a leader the next run falls into, one too narrow a
        // step-aside, and neither changes an answer.
        private readonly HashSet<int> _wakeResumes = new();

        private void FindWakeResumes()
        {
            bool mayPend = false;
            int section = -1;
            foreach (var ins in _instrs)
            {
                if (ins.Section != section) { section = ins.Section; mayPend = false; }
                if (_wakeJoins.Contains(ins.Pc)) mayPend = true;
                switch (ins.Op)
                {
                    case Opcode.Try: case Opcode.Retry: case Opcode.Trust:
                    case Opcode.TryMeElse: case Opcode.RetryMeElse: case Opcode.TrustMe:
                    case Opcode.Proceed: case Opcode.DeallocateProceed: case Opcode.DeallocateExecute:
                        mayPend = false;
                        break;
                    case Opcode.NeckCut: case Opcode.Cut:
                    case Opcode.CutProceed: case Opcode.CutDeallocateProceed:
                        if (mayPend) AddWakeResume(ins.Pc);
                        mayPend = false;
                        break;
                    case Opcode.CallBuiltin: case Opcode.ExecuteBuiltin:
                        if (_env.IsInlineUnify(ins.I0)) break;
                        if (mayPend) AddWakeResume(ins.Pc);
                        mayPend = false;
                        break;
                    case Opcode.Call: case Opcode.Execute:
                        if (_callee.TryGetValue(ins.Pc, out int callee)
                            && _env.TryGetBuiltin(callee, out int builtinId))
                        {
                            if (_env.IsInlineUnify(builtinId)) break;
                            if (mayPend) AddWakeResume(ins.Pc);
                        }
                        mayPend = false;
                        break;
                    case Opcode.GetAtom: case Opcode.GetConstant:
                    case Opcode.GetConstantA1: case Opcode.GetConstantA2:
                    case Opcode.GetInteger: case Opcode.GetNil:
                    case Opcode.GetStructure: case Opcode.GetList:
                    case Opcode.GetListA1: case Opcode.GetListA2:
                    case Opcode.UnifyAtom: case Opcode.UnifyConstant:
                    case Opcode.UnifyInteger: case Opcode.UnifyNil:
                    case Opcode.UnifyStructure: case Opcode.UnifyList:
                        mayPend = true;
                        break;
                }
            }
        }

        private void AddWakeResume(int pc)
        {
            _wakeResumes.Add(pc);
            _leaders.Add(pc);
        }

        // The interrupts at a cut save every register the module uses: what
        // is live there is not computed, and the collector scans a saved
        // register conservatively, so one too many only retains. The count is
        // the module's, known when emission ends.
        private readonly List<Int64Constant> _liveAllPatches = new();
        private const int LiveAll = -1;

        // ------------------------------------------------------------------
        // Emission
        // ------------------------------------------------------------------

        private List<Instruction> _code = new();
        private int _extraDepth;    // If/Block/Loop opened inside the current case
        private int _caseIndex;     // which case body is being emitted

        private void Op(Instruction i) => _code.Add(i);
        private void OpenIf() { Op(new If(BlockType.Empty)); _extraDepth++; }
        private void OpenIf(BlockType t) { Op(new If(t)); _extraDepth++; }
        private void OpenElse() { Op(new Else()); }
        private void CloseNested() { Op(new End()); _extraDepth--; }
        private void OpenBlock() { Op(new Block(BlockType.Empty)); _extraDepth++; }
        private void OpenLoop() { Op(new Loop(BlockType.Empty)); _extraDepth++; }

        /// <summary>Branch back to the dispatcher loop (LCur must be set).</summary>
        private void BrDispatch()
            => Op(new Branch((uint)(_extraDepth + (_caseCount - 1 - _caseIndex))));

        /// <summary>CPS, in a partition: case <paramref name="k"/> of this
        /// function when it comes after the one being emitted. Its block
        /// encloses this case, so a branch to its end is a branch to its code,
        /// without the loop and its br_table. LCur still names it.</summary>
        private bool TryBrForward(int k, int cursor)
        {
            if (!_cps || !_inPartition || k <= _caseIndex) return false;
            Op(new Int32Constant(cursor));
            Op(new LocalSet(LCur));
            Op(new Branch((uint)(_extraDepth + (k - _caseIndex - 1))));
            return true;
        }

        /// <summary>CountTransfers: one more in the slot.</summary>
        private void Count(int slot)
        {
            if (!CountTransfers) return;
            StoreSlot64(slot, () =>
            {
                LoadSlot64(slot);
                Op(new Int64Constant(1));
                Op(new Int64Add());
            });
        }

        /// <summary>Resolves a resume marker through the resume table and, when
        /// it names this module, dispatches to its cursor. Leaves nothing on
        /// the stack and falls through when the marker resolves elsewhere or
        /// not at all — the caller then does whatever it did before there was
        /// a table.
        ///
        /// <para>A marker is already a dense id (EncodeResumeMarker interns the
        /// pair and returns Base + denseId), so this is a subscript rather than
        /// a search. What it replaces is a linear chain of baked comparisons,
        /// one per choice-point or return site in the module: on a big group
        /// that chain is long, and every failure walked it.</para>
        ///
        /// <para>Out-of-range is "not here", not a fault: a marker minted after
        /// this table was sized is newer than the module, and the host is the
        /// right place for it.</para></summary>
        private void EmitResumeProbe(uint markerLocal)
        {
            // i = marker - ResumeMarkerBase
            Op(new LocalGet(markerLocal));
            Op(new Int32Constant(Activation.ResumeMarkerBase));
            Op(new Int32Subtract());
            Op(new LocalSet(LT2));

            // if ((uint)i < length) { row = table[i]; ... }
            Op(new LocalGet(LT2));
            LoadSlot32(WasmAbi.ResumeTableLength);
            Op(new Int32LessThanUnsigned());
            OpenIf();
            {
                LoadSlot32(WasmAbi.ResumeTableBase);
                Op(new LocalGet(LT2));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new LocalSet(LC2));                  // row

                // The row's top bits are moduleId + 1, zero meaning no row;
                // then the function holding the cursor, then the cursor
                // (WasmResumeTable).
                Op(new LocalGet(LC2));
                Op(new Int64Constant(WasmResumeTable.CursorBits + WasmResumeTable.FunctionBits));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int32WrapInt64());
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LT0));                  // owner module id
                if (_cps)
                {
                    Op(new LocalGet(LC2));
                    Op(new Int64Constant(WasmResumeTable.CursorBits));
                    Op(new Int64ShiftRightUnsigned());
                    Op(new Int32WrapInt64());
                    Op(new Int32Constant((1 << WasmResumeTable.FunctionBits) - 1));
                    Op(new Int32And());
                    Op(new LocalSet(LT2));              // the function holding it
                }
                Op(new LocalGet(LT0));
                Op(new Int32Constant(_env.EncodeModuleId(_moduleId)));       // baked: see CompileGroup
                Op(new Int32Equal());
                OpenIf();
                {
                    // LCur only where the row resolves: a caller that falls
                    // through on a miss (a partition's fail case) still
                    // holds its pseudo-cursor there.
                    SetCursorFromRow();
                    if (_cps)
                    {
                        // ADR-061: another function of this module is a tail
                        // call through the table, the machine in the
                        // arguments; this one's own cursor is a branch.
                        Op(new LocalGet(LT2));
                        Op(new Int32Constant(_curFunction));
                        Op(new Int32NotEqual());
                        OpenIf();
                        {
                            LoadModuleTableIndex(() => Op(new Int32Constant(_env.EncodeModuleId(_moduleId))));
                            Op(new LocalGet(LT2));
                            Op(new Int32Add());
                            Op(new LocalSet(LT1));
                            EmitCpsIndirect(LT1);
                        }
                        CloseNested();
                    }
                    BrDispatch();
                }
                OpenElse();
                {
                    // Another module owns it. Look up where that module sits
                    // in this thread's function table and tail CALL it: the
                    // frame is replaced, not stacked, which is what lets a
                    // Prolog program cross modules millions of times. A plain
                    // call would grow the real stack per crossing.
                    //
                    // Measured: the hop is 6.1 ns and carrying the scalar set
                    // another 4.1, against the 4-15 us the same crossing costs
                    // going out to the host and back.
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant(0));
                    Op(new Int32GreaterThanOrEqualSigned());
                    OpenIf();
                    {
                        LoadModuleTableIndex(() => Op(new LocalGet(LT0)));
                        Op(new LocalSet(LT1));          // table index, -1 absent

                        // Slot 0 is a real slot: absence has to be -1, or the
                        // first module registered can never be reached.
                        Op(new LocalGet(LT1));
                        Op(new Int32Constant(0));
                        Op(new Int32GreaterThanOrEqualSigned());
                        OpenIf();
                        {
                            StoreSlot64(WasmAbi.HopCount, () =>
                            {
                                LoadSlot64(WasmAbi.HopCount);
                                Op(new Int64Constant(1));
                                Op(new Int64Add());
                            });
                            SetCursorFromRow();
                            if (_cps)
                            {
                                // A module of continuation functions takes
                                // the machine as this one hands it.
                                Op(new LocalGet(LT2));
                                OpenIf();
                                {
                                    Op(new LocalGet(LT1));
                                    Op(new LocalGet(LT2));
                                    Op(new Int32Add());
                                    Op(new LocalSet(LT1));
                                    EmitCpsIndirect(LT1);
                                }
                                CloseNested();
                            }
                            // The callee reloads the scalars in its prologue,
                            // so they have to be in the mailbox first.
                            Count(WasmAbi.TransferCount);
                            StoreScalars();
                            Op(new LocalGet(0));                // mailbox
                            Op(new LocalGet(LCur));             // its cursor
                            Op(new LocalGet(LT1));
                            Op(new ReturnCallIndirect(0));
                        }
                        CloseNested();
                    }
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        /// <summary>LCur = the cursor field of the row in LC2.</summary>
        private void SetCursorFromRow()
        {
            Op(new LocalGet(LC2));
            Op(new Int32WrapInt64());
            Op(new Int32Constant((1 << WasmResumeTable.CursorBits) - 1));
            Op(new Int32And());
            Op(new LocalSet(LCur));
        }

        /// <summary>Pushes the thread's table index of the module whose id
        /// <paramref name="moduleId"/> pushes (-1 where not registered).</summary>
        private void LoadModuleTableIndex(Action moduleId)
        {
            LoadSlot32(WasmAbi.ModuleIndexBase);
            moduleId();
            Op(new Int32Constant(2));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int32Load());
        }

        /// <summary>CPS: tail-call the table entry <paramref name="indexLocal"/>
        /// holds at LCur, the machine in the arguments.</summary>
        private void EmitCpsIndirect(uint indexLocal)
        {
            Count(WasmAbi.TransferCount);
            Op(new LocalGet(0));
            Op(new LocalGet(LCur));
            Op(new LocalGet(LCur));
            for (uint l = LHeapB; l <= LCP; l++) Op(new LocalGet(l));
            Op(new LocalGet(indexLocal));
            Op(new ReturnCallIndirect(3));
        }

        private void GoTo(int addr)
        {
            int cursor = CursorOf(addr);
            if (_cps && (cursor < _curPart.Lo || cursor >= _curPart.Hi))
            {
                EmitCpsTransfer((uint)(1 + _partOfCursor[cursor]), cursor);
                return;
            }
            if (TryBrForward(cursor - _curPart.Lo, cursor)) return;
            Op(new Int32Constant(cursor));
            Op(new LocalSet(LCur));
            BrDispatch();
            if (_extraDepth == 0) { _tailGoToAt = _code.Count; _tailGoToCursor = cursor; }
        }

        /// <summary>CPS: tail-call <paramref name="function"/> at
        /// <paramref name="cursor"/> (LCur when negative), the machine in the
        /// arguments and nothing in memory: the write mode and the unify
        /// pointer are dead at every leader, and the cell tally's base sits in
        /// the mailbox for the whole chain (see <see cref="EmitCpsPrologue"/>).</summary>
        private void EmitCpsTransfer(uint function, int cursor)
        {
            Count(WasmAbi.TransferCount);
            Op(new LocalGet(0));
            for (int k = 0; k < 2; k++)
                if (cursor >= 0) Op(new Int32Constant(cursor));
                else Op(new LocalGet(LCur));
            for (uint l = LHeapB; l <= LCP; l++) Op(new LocalGet(l));
            Op(new ReturnCall(function));
        }

        /// <summary>CPS: what a function reads at entry besides its
        /// arguments. Inside a chain the CellsClaimed slot holds the tally's
        /// base (claimed minus H): run stores it, a backtrack that banks a
        /// span stores it again, and StoreScalars, on every way out, puts the
        /// claimed count back.</summary>
        private void EmitCpsPrologue()
        {
            LoadSlot64(WasmAbi.CellsClaimed);
            Op(new LocalSet(LCells));
        }

        private void GoFail()
        {
            if (TryBrForward(_curPart.Hi - _curPart.Lo, _failCase)) return;
            Op(new Int32Constant(_failCase));
            Op(new LocalSet(LCur));
            BrDispatch();
        }

        /// <summary>The module with no member: its resolver, which takes
        /// the fail pseudo-cursor at WasmAbi.FactsFailCursor, and the
        /// helpers of the fact tables.</summary>
        public byte[] EmitFacts()
        {
            _facts = true;
            _failCase = WasmAbi.FactsFailCursor;
            _proceedCase = _failCase + 1;
            return Emit();
        }

        public byte[] Emit()
        {
            var module = new Module();
            module.Types.Add(new WebAssemblyType
            {
                Parameters = [WebAssemblyValueType.Int32, WebAssemblyValueType.Int32],
                Returns = [WebAssemblyValueType.Int32],
            });
            module.Imports.Add(new Import.Memory
            {
                Module = WasmAbi.MemoryModule,
                Field = WasmAbi.MemoryField,
                Type = new Memory(1, 65536),
            });
            // The thread's function table, where every module of this engine
            // is registered. A marker resolving to another module is reached
            // through it, inside wasm, instead of by returning a verdict and
            // letting the host re-dispatch. The memory import stays first:
            // WasmSharedMemory walks the import section for its limits byte.
            module.Imports.Add(new Import.Table(WasmAbi.TableModule,
                                               WasmAbi.TableField, 0, null));
            module.Types.Add(new WebAssemblyType
            {
                Parameters = [WebAssemblyValueType.Int64, WebAssemblyValueType.Int64,
                              WebAssemblyValueType.Int32],
                Returns = [WebAssemblyValueType.Int32],
            });
            // 0: run (the exported router); 1..K: partitions; K+1: the
            // fail/proceed resolver; K+2: the general unifier; K+3: term
            // identity; K+4: arithmetic evaluation; K+5: ground/1's walk;
            // K+6: acyclic_term/1's; K+7: the standard order of two terms;
            // K+8: the extra trail's unwind; K+9: the binding of an
            // attributed variable. All internal but run.
            module.Types.Add(new WebAssemblyType
            {
                Parameters = [WebAssemblyValueType.Int64, WebAssemblyValueType.Int32],
                Returns = [WebAssemblyValueType.Int32],
            });
            // 3 (CPS): a partition, the resolver and the router take the
            // machine as arguments.
            module.Types.Add(new WebAssemblyType
            {
                Parameters = Enumerable.Repeat(WebAssemblyValueType.Int32, CpsParams).ToArray(),
                Returns = [WebAssemblyValueType.Int32],
            });
            int k = _parts.Count;
            module.Functions.Add(new Function { Type = 0 });
            for (int f = 1; f <= k + 1; f++) module.Functions.Add(new Function { Type = _cps ? 3u : 0u });
            module.Functions.Add(new Function { Type = 1 });
            module.Functions.Add(new Function { Type = 1 });
            module.Functions.Add(new Function { Type = 2 });
            module.Functions.Add(new Function { Type = 2 });
            module.Functions.Add(new Function { Type = 2 });
            module.Functions.Add(new Function { Type = 1 });
            module.Functions.Add(new Function { Type = 2 });
            module.Functions.Add(new Function { Type = 3 });
            module.Exports.Add(new Export
            {
                Kind = ExternalKind.Function, Index = 0, Name = WasmAbi.EntryExport,
            });
            if (_facts)
            {
                module.Functions.Add(new Function { Type = 3 });
                module.Functions.Add(new Function { Type = 1 });
                module.Functions.Add(new Function { Type = 1 });
                module.Functions.Add(new Function { Type = 3 });
                module.Functions.Add(new Function { Type = 3 });
                module.Exports.Add(new Export
                {
                    Kind = ExternalKind.Function, Index = UseHelper(FactIndex), Name = WasmAbi.FactsCallExport,
                });
            }
            else
            {
                module.Functions.Add(new Function { Type = 2 });
                module.Functions.Add(new Function { Type = 1 });
            }
            if (_cps)
            {
                // The world registers these in its table right after run, at
                // the index a row's function field adds to the module's.
                for (int f = 1; f <= _parts.Count; f++)
                    module.Exports.Add(new Export
                    {
                        Kind = ExternalKind.Function, Index = (uint)f, Name = "f" + f,
                    });
                module.CustomSections.Add(WasmCpsLayout.Section(_failCase, _parts.Select(p => p.Lo)));
            }

            // A body is written out when it is built, and its instructions
            // are let go: held until the module was written, the bodies of a
            // large module took some thirty times the module's size.
            var bodies = new List<byte[]>(k + HelperCount + 3);
            bodies.Add(Written(BuildDispatcherBody()));
            var addrsInOrder = new List<int>(_leaders);
            foreach (var part in _parts)
            {
                byte[] function = Written(BuildPartitionBody(part, addrsInOrder));
                if (function.Length > MaxFunctionBytes)
                    throw Oversize(LargestMemberOf(part, addrsInOrder), $"{function.Length} bytes -- its function "
                        + "would be larger than a browser takes");
                bodies.Add(function);
            }
            bodies.Add(Written(BuildResolverBody()));
            // Every call into a helper is emitted by now. A helper's body is
            // built when a call names it, and a body that calls another marks
            // it in turn, until none is left; the others keep their slots
            // with a stub that traps, since nothing reaches it.
            var helpers = new byte[]?[HelperCount];
            for (bool more = true; more;)
            {
                more = false;
                for (int h = 0; h < HelperCount; h++)
                    if (_helperUsed[h] && helpers[h] is null)
                    {
                        helpers[h] = Written(BuildHelper(h));
                        more = true;
                    }
            }
            for (int h = 0; h < HelperCount; h++)
                bodies.Add(helpers[h]
                    ?? Written(new FunctionBody { Locals = [], Code = [new Unreachable(), new End()] }));
            if (_cps)
            {
                module.Functions.Add(new Function { Type = 3 });
                bodies.Add(Written(BuildCpsRouterBody()));
            }
            else if (_epilogueUsed)
            {
                // The mailbox, the machine registers, the verdict.
                var args = new List<WebAssemblyValueType> { WebAssemblyValueType.Int32 };
                foreach (uint l in EpilogueArgs)
                    args.Add(l == LCells ? WebAssemblyValueType.Int64 : WebAssemblyValueType.Int32);
                args.Add(WebAssemblyValueType.Int32);
                module.Types.Add(new WebAssemblyType { Parameters = args.ToArray(), Returns = [WebAssemblyValueType.Int32] });
                module.Functions.Add(new Function { Type = (uint)(module.Types.Count - 1) });
                bodies.Add(Written(BuildVerdictEpilogueBody()));
            }

            // A diagnostic build names its functions, so a browser profile
            // reads "p12:clpz$state/3" instead of "wasm-function[12]".
            if (DebugMetaGuards) module.CustomSections.Add(BuildNameSection(addrsInOrder));

            // ADR-063: the images, passive segments memory.init copies from,
            // known once every body is emitted.
            foreach (byte[] image in _images)
                module.Data.Add(new Data { Kind = DataKind.Passive, RawData = image });

            long liveAll = ((long)RegisterDemand << 32) | (uint)WasmAbi.WakeRequest;
            foreach (var (body, at) in _liveAllSites)
                WasmRelocatableModule.WritePaddedLeb(body, at, liveAll, LiveAllWidth);

            // Every section but the code, which is put in from the bodies.
            using var ms = new MemoryStream();
            module.WriteToBinary(ms);
            byte[] bytes = WithCode(ms.ToArray(), bodies);
            return _images.Count == 0 ? bytes : WithDataCount(bytes, _images.Count);
        }

        // The member with the most instructions among those the partition holds.
        private int LargestMemberOf((int Lo, int Hi) part, List<int> addrsInOrder)
        {
            var instructions = new int[_members.Count];
            foreach (var ins in _instrs) instructions[ins.Section]++;
            int largest = _instrs[_byPc[addrsInOrder[part.Lo]]].Section;
            for (int i = part.Lo + 1; i < part.Hi; i++)
            {
                int section = _instrs[_byPc[addrsInOrder[i]]].Section;
                if (instructions[section] > instructions[largest]) largest = section;
            }
            return largest;
        }

        // A request for every live register carries the module's register
        // demand, known once every body is built. A written body holds a
        // stand-in of full width where the request goes.
        private readonly List<(byte[] Body, int At)> _liveAllSites = new();
        private const long LiveAllStandIn = (0x7E00_0000L << 32) | (uint)WasmAbi.WakeRequest;
        private const int LiveAllWidth = 10;

        /// <summary>The body as its entry of the code section: its size and
        /// its bytes. The library writes instructions only as part of a
        /// module, so the body goes through a module of its own.</summary>
        private byte[] Written(FunctionBody body)
        {
            foreach (var live in _liveAllPatches) live.Value = LiveAllStandIn;
            byte[] entry = CodeEntry(body);
            if (_liveAllPatches.Count > 0)
            {
                // Where the stand-ins are: written again with another one,
                // the entry differs in one byte of each, the fifth.
                foreach (var live in _liveAllPatches) live.Value = LiveAllStandIn ^ (1L << 32);
                byte[] other = CodeEntry(body);
                int found = 0;
                for (int i = 0; i < entry.Length; i++)
                {
                    if (entry[i] == other[i]) continue;
                    _liveAllSites.Add((entry, i - 4));
                    found++;
                }
                if (other.Length != entry.Length || found != _liveAllPatches.Count)
                    throw new WasmCompileException("a request for every live register was not found in its body");
                _liveAllPatches.Clear();
            }
            return entry;
        }

        private static byte[] CodeEntry(FunctionBody body)
        {
            var alone = new Module();
            alone.Codes.Add(body);
            using var ms = new MemoryStream();
            alone.WriteToBinary(ms);
            // Magic and version, the section's id and size, one entry.
            if (!ms.TryGetBuffer(out ArraySegment<byte> written) || written.Array is null)
                throw new WasmCompileException("the body's bytes cannot be read");
            int at = written.Offset + 8;
            if (written.Array[at++] != 10)
                throw new WasmCompileException("a body did not come out as a code section");
            ReadLeb(written.Array, ref at);
            if (ReadLeb(written.Array, ref at) != 1)
                throw new WasmCompileException("a body did not come out as one entry");
            return written.Array.AsSpan(at, written.Offset + written.Count - at).ToArray();
        }

        /// <summary>The module with its code section, put where the library
        /// would have written it: before the data section, which is last.</summary>
        private static byte[] WithCode(byte[] module, List<byte[]> bodies)
        {
            long payload = 0;
            foreach (byte[] body in bodies) payload += body.Length;
            byte[] count = Leb(bodies.Count);
            payload += count.Length;
            byte[] size = Leb(checked((int)payload));
            int at = 8;                                     // magic and version
            while (at < module.Length && module[at] != 11)
            {
                int next = at + 1;
                int length = ReadLeb(module, ref next);
                at = next + length;
            }
            var whole = new byte[checked((int)(module.Length + 1 + size.Length + payload))];
            Array.Copy(module, 0, whole, 0, at);
            int to = at;
            whole[to++] = 10;
            size.CopyTo(whole, to); to += size.Length;
            count.CopyTo(whole, to); to += count.Length;
            foreach (byte[] body in bodies)
            {
                body.CopyTo(whole, to);
                to += body.Length;
            }
            Array.Copy(module, at, whole, to, module.Length - at);
            return whole;
        }

        private static int ReadLeb(byte[] bytes, ref int at)
        {
            int value = 0, shift = 0;
            while (true)
            {
                byte b = bytes[at++];
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
                shift += 7;
            }
        }

        private static byte[] Leb(int value)
        {
            var bytes = new List<byte>();
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                if (value != 0) b |= 0x80;
                bytes.Add(b);
            }
            while (value != 0);
            return bytes.ToArray();
        }

        /// <summary>The body of helper <paramref name="h"/>, counted from the
        /// unifier (<see cref="UnifierIndex"/>).</summary>
        private FunctionBody BuildHelper(int h) => h switch
        {
            0 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 12, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 4, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildUnifierBody(),
            },
            1 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 12, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 4, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildIdentityBody(),
            },
            2 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 11, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 4, Type = WebAssemblyValueType.Int64 },
                    new Local { Count = 2, Type = WebAssemblyValueType.Float64 },
                ],
                Code = BuildArithBody(),
            },
            3 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 8, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 2, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildGroundBody(),
            },
            4 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 9, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 3, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildAcyclicBody(),
            },
            5 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 11, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 5, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildCompareBody(),
            },
            6 => new FunctionBody
            {
                Locals = [new Local { Count = 10, Type = WebAssemblyValueType.Int32 }],
                Code = BuildUnwindExtraBody(),
            },
            7 => BuildParkAttvarBody(),
            8 when !_facts => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 10, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 2, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildSolutionBody(),
            },
            9 when !_facts => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 5, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 2, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildSolutionsBackBody(),
            },
            8 => BuildFactCallBody(terms: false, mixed: false),
            9 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 9, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 3, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildFactMatchBody(),
            },
            10 => new FunctionBody
            {
                Locals =
                [
                    new Local { Count = 5, Type = WebAssemblyValueType.Int32 },
                    new Local { Count = 2, Type = WebAssemblyValueType.Int64 },
                ],
                Code = BuildFactHashBody(),
            },
            11 => BuildFactCallBody(terms: true, mixed: false),
            _ => BuildFactCallBody(terms: true, mixed: true),
        };

        /// <summary>ADR-063: a module with passive data segments carries a
        /// data count section (id 12) before its code section, which a
        /// memory.init needs to validate; the library writes none, so it is
        /// inserted here. Sections are an id byte and a LEB128 size.</summary>
        private static byte[] WithDataCount(byte[] module, int count)
        {
            int pos = 8;   // magic and version
            while (pos < module.Length)
            {
                byte id = module[pos];
                if (id == 12) return module;
                if (id == 10)
                {
                    var payload = Leb(count);
                    var header = Leb(payload.Length);
                    var withCount = new byte[module.Length + 1 + header.Length + payload.Length];
                    Array.Copy(module, 0, withCount, 0, pos);
                    withCount[pos] = 12;
                    header.CopyTo(withCount, pos + 1);
                    payload.CopyTo(withCount, pos + 1 + header.Length);
                    Array.Copy(module, pos, withCount, pos + 1 + header.Length + payload.Length, module.Length - pos);
                    return withCount;
                }
                int at = pos + 1;
                int size = ReadLeb(module, ref at);
                pos = at + size;
            }
            return module;
        }

        /// <summary>run(mailbox, cursor): route the cursor to the partition
        /// owning it (ranges are ascending, so a chain of upper-bound tests;
        /// a pseudo-cursor goes to the resolver) with a tail call. Nothing
        /// of this function survives the transfer: a partition leaving for
        /// another partition tail-calls run again, and a hop to another
        /// module is a return_call_indirect from a partition, so the module
        /// holds one frame at any depth of backtracking. A plain call here
        /// would keep a run frame per hop and grow the stack with the
        /// choice-point chain.</summary>
        private FunctionBody BuildDispatcherBody()
        {
            _code = new List<Instruction>();
            if (_cps)
            {
                // run(mailbox, cursor): the machine out of the mailbox once,
                // then the router with it in the arguments.
                EmitPrologue();
                StoreSlot64(WasmAbi.CellsClaimed, () => Op(new LocalGet(LCells)));
                for (uint l = 0; l <= LCP; l++) Op(new LocalGet(l));
                Op(new ReturnCall((uint)RouterIndex));
                Op(new End());
                var cpsBody = new FunctionBody { Locals = EngineLocals(), Code = _code };
                _extraDepth = 0;
                return cpsBody;
            }
            if (_parts.Count == 0)
            {
                // The fact module: every cursor is a pseudo-cursor.
                Op(new LocalGet(0)); Op(new LocalGet(1));
                Op(new ReturnCall(1));
                Op(new End());
                _extraDepth = 0;
                return new FunctionBody { Locals = [], Code = _code };
            }
            Op(new LocalGet(1));
            Op(new Int32Constant(_failCase));
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            {
                Op(new LocalGet(0)); Op(new LocalGet(1));
                Op(new ReturnCall((uint)(_parts.Count + 1)));
            }
            CloseNested();
            RouteToPartition(0, _parts.Count - 1);
            Op(new End());                                  // the function
            var body = new FunctionBody { Locals = [], Code = _code };
            _extraDepth = 0;
            return body;
        }

        // The partition holding the cursor, among lo..hi, by halving: a
        // large member is many partitions, and a test a partition was a walk
        // of all of them at every transfer.
        private void RouteToPartition(int lo, int hi)
        {
            if (lo == hi)
            {
                Op(new LocalGet(0)); Op(new LocalGet(1));
                Op(new ReturnCall((uint)(1 + lo)));
                return;
            }
            int mid = lo + (hi - lo) / 2;
            Op(new LocalGet(1));
            Op(new Int32Constant(_parts[mid].Hi));
            Op(new Int32LessThanSigned());
            OpenIf();
            RouteToPartition(lo, mid);
            CloseNested();
            RouteToPartition(mid + 1, hi);
        }

        /// <summary>CPS: the router. A pseudo-cursor goes to the resolver,
        /// a cursor to the function holding it, by one br_table; the
        /// arguments pass through untouched.</summary>
        private FunctionBody BuildCpsRouterBody()
        {
            _code = new List<Instruction>();
            int k = _parts.Count;
            void PassOn(uint function)
            {
                for (uint l = 0; l <= LCP; l++) Op(new LocalGet(l));
                Op(new ReturnCall(function));
            }
            Op(new LocalGet(LCur));
            Op(new Int32Constant(_failCase));
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new If(BlockType.Empty));
            PassOn((uint)(k + 1));
            Op(new End());
            for (int j = 0; j < k; j++) Op(new Block(BlockType.Empty));
            Op(new LocalGet(LCur));
            var labels = new uint[_failCase];
            for (int c = 0; c < _failCase; c++) labels[c] = (uint)_partOfCursor[c];
            Op(new BranchTable((uint)(k - 1), labels));
            for (int j = 0; j < k; j++)
            {
                Op(new End());
                PassOn((uint)(1 + j));
            }
            Op(new End());                                  // the function
            return new FunctionBody { Locals = [], Code = _code };
        }

        /// <summary>CPS: <see cref="EngineLocals"/> less the ones the
        /// arguments are.</summary>
        private static Local[] CpsEngineLocals()
        {
            var locals = EngineLocals();
            locals[0] = new Local { Count = 16 - (CpsParams - 2), Type = WebAssemblyValueType.Int32 };
            return locals;
        }

        private static Local[] EngineLocals() =>
        [
            new Local { Count = 16, Type = WebAssemblyValueType.Int32 },
            new Local { Count = 3, Type = WebAssemblyValueType.Int64 },
            new Local { Count = 2, Type = WebAssemblyValueType.Int32 },
            new Local { Count = AEvalMaxDepth, Type = WebAssemblyValueType.Int64 },
            new Local { Count = 2, Type = WebAssemblyValueType.Int64 },
            // One kind per a_eval slot (0 = the 60-bit int lane, 1 = float
            // bits). Appended last: every index above is baked into emitted
            // code, so the bank can only grow at the end.
            new Local { Count = AEvalMaxDepth, Type = WebAssemblyValueType.Int32 },
            // The attribute probe's slot index and the value it found. Same
            // rule: appended after the kind bank, never before it.
            new Local { Count = 2, Type = WebAssemblyValueType.Int32 },
            new Local { Count = 1, Type = WebAssemblyValueType.Int64 },
            // The meta-call cache probe's base, its bound, and the goal's
            // own arity. Appended after the attribute probe's, same rule:
            // only at the end.
            new Local { Count = 3, Type = WebAssemblyValueType.Int32 },
            // Unused: '$call'/2's carried barrier was parked here before the
            // callee stopped taking it. Kept so the indices after it stand.
            new Local { Count = 1, Type = WebAssemblyValueType.Int64 },
            // The meta-called goal's heap base and its functor cell, in that
            // order. Appended last, same rule.
            new Local { Count = 1, Type = WebAssemblyValueType.Int32 },
            new Local { Count = 1, Type = WebAssemblyValueType.Int64 },
            // $dom_same's first cell, held across the second argument's
            // deref. Appended last, same rule.
            new Local { Count = 1, Type = WebAssemblyValueType.Int64 },
            // And its second. Appended last, same rule.
            new Local { Count = 1, Type = WebAssemblyValueType.Int64 },
            // The second domain's heap index, for the contents comparison.
            // Appended last, same rule.
            new Local { Count = 1, Type = WebAssemblyValueType.Int32 },
            // The copy cursor when a domain is rebuilt, and the two the
            // count-changing rebuild needs beside it. Appended last, same
            // rule.
            new Local { Count = 3, Type = WebAssemblyValueType.Int32 },
            // Whether the meta-called goal is an atom, which keys the
            // cache differently. Appended last, same rule.
            new Local { Count = 1, Type = WebAssemblyValueType.Int32 },
            // Two i64 scratch cells that survive EmitUnifyTwo. Appended
            // last, same rule.
            new Local { Count = 2, Type = WebAssemblyValueType.Int64 },
            // The cut compaction's bank, and the fourteen the attribute
            // write and =../2 need beside it. Appended last, same rule.
            new Local { Count = 30, Type = WebAssemblyValueType.Int32 },
            // sort/2's bank: the two arrays, the count, the merge width
            // and its cursors. Appended last, same rule.
            new Local { Count = 10, Type = WebAssemblyValueType.Int32 },
        ];

        /// <summary>One partition: prologue, dispatch loop, br_table over the
        /// partition's own cursors, a local fail case (this partition's CP
        /// sites only), and an $out case that spills the scalars and
        /// tail-calls run with the cursor to route — how a jump reaches
        /// another partition. In-partition jumps stay internal branches.</summary>
        /// <summary>The wasm "name" custom section (function names only):
        /// run, one entry per partition naming its first member and how
        /// many more it holds, then the shared helpers.</summary>
        private CustomSection BuildNameSection(List<int> addrsInOrder)
        {
            var names = new List<string> { "run" };
            for (int p = 0; p < _parts.Count; p++)
            {
                var (lo, hi) = _parts[p];
                int firstSec = _instrs[_byPc[addrsInOrder[lo]]].Section;
                int members = 1;
                for (int i = lo + 1; i < hi; i++)
                    if (_instrs[_byPc[addrsInOrder[i]]].Section != _instrs[_byPc[addrsInOrder[i - 1]]].Section)
                        members++;
                var (aid, ar) = FunctorTable.Lookup(_members[firstSec].Predicate.FunctorId);
                string first = (AtomTable.GetById(aid)?.Name ?? "?") + "/" + ar;
                names.Add($"p{p + 1}:{first}" + (members > 1 ? $"(+{members - 1})" : ""));
            }
            names.Add("resolver"); names.Add("unifier"); names.Add("identity");
            names.Add("arith"); names.Add("ground"); names.Add("acyclic");
            names.Add("compare"); names.Add("unwind"); names.Add("park");
            if (_facts) { names.Add("facts"); names.Add("match"); names.Add("hash"); names.Add("terms"); names.Add("mixed"); }
            if (_cps) names.Add("router");
            else if (_epilogueUsed) names.Add("epilogue");

            var payload = new List<byte>();
            static void Leb(List<byte> o, uint v)
            {
                do { byte b = (byte)(v & 0x7f); v >>= 7; if (v != 0) b |= 0x80; o.Add(b); } while (v != 0);
            }
            var map = new List<byte>();
            Leb(map, (uint)names.Count);
            for (int i = 0; i < names.Count; i++)
            {
                Leb(map, (uint)i);
                var bytes = System.Text.Encoding.UTF8.GetBytes(names[i]);
                Leb(map, (uint)bytes.Length);
                map.AddRange(bytes);
            }
            payload.Add(1);                                 // subsection: function names
            Leb(payload, (uint)map.Count);
            payload.AddRange(map);
            return new CustomSection { Name = "name", Content = payload };
        }

        private FunctionBody BuildPartitionBody((int Lo, int Hi) part,
                                                List<int> addrsInOrder)
        {
            _code = new List<Instruction>();
            _curPart = part;
            _curFunction = 1 + _parts.IndexOf(part);
            _inPartition = true;
            int n = part.Hi - part.Lo;
            _caseCount = n + 2;                             // + $fail + $out

            if (_cps) EmitCpsPrologue(); else EmitPrologue();
            _sharedExit = SharedExit && !_cps;
            OpenLoop();                                     // never popped via CloseNested
            _extraDepth--;                                  // accounted in BrDispatch instead
            if (DebugLoopGuard)
            {
                // Diagnostic (off by default): every dispatch records the
                // cursor in DebugGuardCursor and bumps DebugGuardCount; when
                // it passes DebugGuardLimit (10M when the host leaves it 0)
                // the run returns the impossible verdict 99. These had been
                // bare slot numbers, and the numbers had since been given to
                // the diagnostic tallies -- turning the guard on would have
                // corrupted them.
                // Turns an in-module infinite loop into a readable report,
                // and with a host-set limit it single-steps a run by
                // dispatch count.
                StoreSlot64(WasmAbi.DebugGuardCursor, () =>
                {
                    Op(new LocalGet(LCur));
                    Op(new Int64ExtendInt32Signed());
                });
                StoreSlot64(WasmAbi.DebugGuardCount, () =>
                {
                    LoadSlot64(WasmAbi.DebugGuardCount);
                    Op(new Int64Constant(1));
                    Op(new Int64Add());
                });
                LoadSlot64(WasmAbi.DebugGuardCount);
                LoadSlot64(WasmAbi.DebugGuardLimit);
                Op(new Int64Constant(0));
                Op(new Int64GreaterThanSigned());
                OpenIf(BlockType.Int64);
                LoadSlot64(WasmAbi.DebugGuardLimit);
                OpenElse();
                Op(new Int64Constant(10_000_000));
                CloseNested();
                Op(new Int64GreaterThanSigned());
                OpenIf();
                Op(new Int32Constant(99));
                Op(new Return());
                CloseNested();
            }
            for (int j = _caseCount - 1; j >= 0; j--) Op(new Block(BlockType.Empty));
            Count(WasmAbi.DispatchCount);
            if (_cps)
            {
                // ADR-061: a function dispatches only its own cursors and
                // FAIL (a cursor of another function is a transfer, and
                // PROCEED goes to the resolver), so FAIL is the br_table's
                // default and there is no range test.
                Op(new LocalGet(LCur));
                Op(new Int32Constant(part.Lo));
                Op(new Int32Subtract());
                var cpsLabels = new uint[n];
                for (uint j = 0; j < n; j++) cpsLabels[j] = j;
                Op(new BranchTable((uint)n, cpsLabels));    // default: $fail
            }
            else
            {
                // Route: FAIL pseudo-cursor -> local $fail; anything outside
                // [Lo, Hi) (the proceed pseudo-cursor included) -> $out; a
                // local cursor -> its case via br_table. Depths at this point,
                // innermost first: cases 0..n-1, $fail = n, $out = n+1 (+1
                // inside an If).
                Op(new LocalGet(LCur));
                Op(new Int32Constant(_failCase));
                Op(new Int32Equal());
                OpenIf();
                Op(new Branch((uint)(n + 1)));              // $fail
                CloseNested();
                Op(new LocalGet(LCur));
                Op(new Int32Constant(part.Lo));
                Op(new Int32Subtract());
                Op(new LocalTee(LT0));
                Op(new Int32Constant(n));
                Op(new Int32GreaterThanOrEqualUnsigned());  // negative wraps huge
                OpenIf();
                Op(new Branch((uint)(n + 2)));              // $out
                CloseNested();
                Op(new LocalGet(LT0));
                var labels = new uint[n];
                for (uint j = 0; j < n; j++) labels[j] = j;
                Op(new BranchTable((uint)(n + 1), labels)); // default unreachable
            }

            for (int j = 0; j < n; j++)
            {
                Op(new End());
                _caseIndex = j;
                EmitRun(addrsInOrder[part.Lo + j]);
            }
            Op(new End());
            _caseIndex = n;
            EmitFailCase();
            Op(new End());                                  // $out
            _caseIndex = n + 1;
            EmitContinueReturn();
            Op(new End());                                  // the loop
            _sharedExit = false;
            EmitReturn(WasmVerdict.Fail);                   // unreachable fallback
            Op(new End());                                  // the function
            _inPartition = false;
            var body = new FunctionBody
            {
                Locals = _cps ? CpsEngineLocals() : EngineLocals(), Code = _code,
            };
            _extraDepth = 0;
            return body;
        }

        /// <summary>The resolver: where a proceed that no partition resolved
        /// locally ends up. A failure reaches the resolver of the world's
        /// fact module alone (<see cref="EmitFailCase"/>).</summary>
        private FunctionBody BuildResolverBody()
        {
            _code = new List<Instruction>();
            _curPart = (0, 0);
            _curFunction = _parts.Count + 1;
            _caseCount = 3;                                 // $proceed, $fail, $out

            if (_cps) EmitCpsPrologue(); else EmitPrologue();
            OpenLoop();
            _extraDepth--;
            Op(new Block(BlockType.Empty));                 // $out
            Op(new Block(BlockType.Empty));                 // $fail
            Op(new Block(BlockType.Empty));                 // $proceed
            Op(new LocalGet(LCur));
            Op(new Int32Constant(_failCase));
            Op(new Int32Equal());
            OpenIf();
            Op(new Branch(2));                              // $fail
            CloseNested();
            Op(new LocalGet(LCur));
            Op(new Int32Constant(_proceedCase));
            Op(new Int32Equal());
            OpenIf();
            Op(new Branch(1));                              // $proceed
            CloseNested();
            Op(new Branch(2));                              // $out (a resolved cursor)
            Op(new End());                                  // $proceed
            _caseIndex = 0;
            EmitProceedResolve();
            Op(new End());                                  // $fail
            _caseIndex = 1;
            // No failure is handed to a module's resolver: a partition
            // resolves its own, and the fact module takes the rest.
            if (_facts) EmitFailCase();
            else Op(new Unreachable());
            Op(new End());                                  // $out
            _caseIndex = 2;
            EmitContinueReturn();
            Op(new End());                                  // the loop
            EmitReturn(WasmVerdict.Fail);                   // unreachable fallback
            Op(new End());                                  // the function
            var body = new FunctionBody
            {
                Locals = _cps ? CpsEngineLocals() : EngineLocals(), Code = _code,
            };
            _extraDepth = 0;
            return body;
        }

        /// <summary>The resolver's $proceed: the full marker chain. A hit
        /// jumps (via $out) to the resume cursor's partition; a miss is a
        /// genuinely foreign Cp — Success to the host, exactly the
        /// single-function module's answer.</summary>
        private void EmitProceedResolve()
        {
            // Identical to what a partition emits now. The resolver existed to
            // hold the one full copy of a chain no partition could afford to
            // carry; a table read is the same handful of instructions
            // everywhere, so there is no longer a full copy to hold. The
            // function stays because the dispatcher routes the pseudo-cursors
            // here, and removing it is a separate cleanup.
            Op(new LocalGet(LH));
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32LessThanSigned());
            OpenIf();
            EmitResumeProbe(LCP);
            CloseNested();
            EmitReturn(WasmVerdict.Success);
        }

        // ---- mailbox access ----

        private void LoadSlot64(int slot)
        { Op(new LocalGet(0)); Op(new Int64Load { Offset = WasmAbi.ByteOffset(slot) }); }

        private void LoadSlot32(int slot)
        { LoadSlot64(slot); Op(new Int32WrapInt64()); }

        /// <summary>mailbox[slot] = (i64) value pushed by <paramref name="value"/>.</summary>
        private void StoreSlot64(int slot, Action value)
        {
            Op(new LocalGet(0));
            value();
            Op(new Int64Store { Offset = WasmAbi.ByteOffset(slot) });
        }

        private void StoreSlotFromI32Local(int slot, uint local)
            => StoreSlot64(slot, () =>
            {
                Op(new LocalGet(local));
                Op(new Int64ExtendInt32Signed());
            });

        private void EmitPrologue()
        {
            Op(new LocalGet(1)); Op(new LocalSet(LCur));
            LoadSlot32(WasmAbi.HeapBase); Op(new LocalSet(LHeapB));
            LoadSlot32(WasmAbi.StackBase); Op(new LocalSet(LStackB));
            LoadSlot32(WasmAbi.RegistersBase); Op(new LocalSet(LRegsB));
            LoadSlot32(WasmAbi.BindingTrailBase); Op(new LocalSet(LTrailB));
            LoadSlot32(WasmAbi.HeapTop); Op(new LocalSet(LH));
            LoadSlot32(WasmAbi.TrailTop); Op(new LocalSet(LTR));
            LoadSlot32(WasmAbi.EnvTop); Op(new LocalSet(LE));
            LoadSlot32(WasmAbi.ChoiceTop); Op(new LocalSet(LB));
            LoadSlot32(WasmAbi.HeapBacktrack); Op(new LocalSet(LHB));
            LoadSlot32(WasmAbi.StackTop); Op(new LocalSet(LST));
            LoadSlot32(WasmAbi.ContinuationPc); Op(new LocalSet(LCP));
            LoadSlot32(WasmAbi.WriteMode); Op(new LocalSet(LMode));
            LoadSlot32(WasmAbi.UnifyPointer); Op(new LocalSet(LS));
            // Cells claimed = (H at exit - H at entry) + every span a
            // backtrack discarded. Seeding with -H here and adding H back in
            // the epilogue gives the first term with no extra local and no
            // per-allocation work: claiming a cell is still just H++.
            LoadSlot64(WasmAbi.CellsClaimed);
            LoadSlot32(WasmAbi.HeapTop); Op(new Int64ExtendInt32Signed());
            Op(new Int64Subtract());
            Op(new LocalSet(LCells));
        }

        private void StoreScalars() => StoreScalarsFrom(LH, LTR, LE, LB, LHB, LST, LCP, LMode, LS, LCells);

        private void StoreScalarsFrom(uint h, uint tr, uint e, uint b, uint hb, uint st, uint cp,
                                      uint mode, uint s, uint cells)
        {
            StoreSlot64(WasmAbi.CellsClaimed, () =>
            {
                Op(new LocalGet(cells));
                Op(new LocalGet(h)); Op(new Int64ExtendInt32Signed());
                Op(new Int64Add());
            });
            StoreSlotFromI32Local(WasmAbi.HeapTop, h);
            StoreSlotFromI32Local(WasmAbi.TrailTop, tr);
            StoreSlotFromI32Local(WasmAbi.EnvTop, e);
            StoreSlotFromI32Local(WasmAbi.ChoiceTop, b);
            StoreSlotFromI32Local(WasmAbi.HeapBacktrack, hb);
            StoreSlotFromI32Local(WasmAbi.StackTop, st);
            StoreSlotFromI32Local(WasmAbi.ContinuationPc, cp);
            StoreSlotFromI32Local(WasmAbi.WriteMode, mode);
            StoreSlotFromI32Local(WasmAbi.UnifyPointer, s);
        }

        private void EmitReturn(WasmVerdict v)
        {
            if (_sharedExit && !_spillInPlace)
            {
                // A tail call and not a branch to one epilogue block: a block
                // that every exit of a partition joins made V8's optimising
                // tier slower on the hot paths (tak 8%), exits never taken.
                Op(new LocalGet(0));
                foreach (uint l in EpilogueArgs) Op(new LocalGet(l));
                Op(new Int32Constant((int)v));
                Op(new ReturnCall((uint)EpilogueIndex));
                _epilogueUsed = true;
                return;
            }
            StoreScalars();
            EmitModuleIdStore();
            Op(new Int32Constant((int)v));
            Op(new Return());
        }

        // After in-wasm hops the host cannot know which module it is hearing
        // from, and a deopt pc or a builtin's return address is in that
        // module's build space. Every verdict says. Not on the hop path: a
        // hop reloads nothing from this slot.
        private void EmitModuleIdStore()
            => StoreSlot64(WasmAbi.CurrentModuleId, () => Op(new Int64Constant(_env.EncodeModuleId(_moduleId))));

        /// <summary>What a verdict passes the epilogue after the mailbox, in
        /// the order <see cref="StoreScalarsFrom"/> takes them; the verdict
        /// comes last.</summary>
        private static readonly uint[] EpilogueArgs = [LH, LTR, LE, LB, LHB, LST, LCP, LMode, LS, LCells];

        /// <summary>The verdict epilogue: the machine registers its caller
        /// passed spilled into the mailbox, and the verdict returned.</summary>
        private FunctionBody BuildVerdictEpilogueBody()
        {
            _code = new List<Instruction>();
            StoreScalarsFrom(1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
            EmitModuleIdStore();
            Op(new LocalGet((uint)EpilogueArgs.Length + 1));
            Op(new End());
            return new FunctionBody { Locals = [], Code = _code };
        }

        /// <summary>Spill the scalars and tail-call run with LCur: "not
        /// mine, continue at this cursor" — the cross-partition transfer.
        /// The next partition's prologue reloads what this stored. A tail
        /// call, so the transfer replaces this frame instead of stacking
        /// under a dispatcher loop.</summary>
        private void EmitContinueReturn()
        {
            if (_cps) { EmitCpsTransfer((uint)RouterIndex, -1); return; }
            Count(WasmAbi.TransferCount);
            StoreScalars();
            Op(new LocalGet(0));
            Op(new LocalGet(LCur));
            Op(new ReturnCall(0));
        }

        /// <summary>A deopt site that follows a MetaGuard: DiagA already
        /// carries the guard's code, and stamping here would overwrite the
        /// specific cause with a general one.</summary>
        private const int DeoptStamped = -1;

        /// <summary>The reason is required, and that is the point: every
        /// step-aside says why, in the same histogram the meta-call guards
        /// feed, or names <see cref="DeoptStamped"/> to say a guard already
        /// did. Half of clpr's deopts read as anonymous because sites were
        /// stamped one by one as each was suspected -- a parameter the
        /// compiler enforces cannot leave one out.</summary>
        private void EmitDeopt(int bytecodePc, int reason)
        {
            if (reason != DeoptStamped) MetaGuard(reason);
            StoreSlot64(WasmAbi.Pc, () => Op(new Int64Constant(_env.EncodeAddress(bytecodePc))));
            EmitReturn(WasmVerdict.Deopt);
        }

        // ---- cells ----

        /// <summary>Pushes the address of cell <c>area[indexLocal]</c>.</summary>
        private void CellAddr(uint baseLocal, uint indexLocal)
        {
            Op(new LocalGet(baseLocal));
            Op(new LocalGet(indexLocal));
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
        }

        /// <summary>Pushes cell <c>area[indexLocal + k]</c> (k a small constant).</summary>
        private void CellLoadDyn(uint baseLocal, uint indexLocal, int k = 0)
        {
            CellAddr(baseLocal, indexLocal);
            Op(new Int64Load { Offset = (uint)(k * 8) });
        }

        /// <summary><c>area[indexLocal + k] = value()</c>.</summary>
        private void CellStoreDyn(uint baseLocal, uint indexLocal, int k, Action value)
        {
            CellAddr(baseLocal, indexLocal);
            value();
            Op(new Int64Store { Offset = (uint)(k * 8) });
        }

        // Highest X register the module touches: the host must guarantee the
        // register area covers it before entering (the bank starts small and
        // an out-of-range wasm store corrupts whatever lies next).
        private int _maxRegister = -1;
        public int RegisterDemand
        {
            get
            {
                int d = _maxRegister + 1;
                foreach (var m in _members)
                    if (m.Predicate.Arity > d) d = m.Predicate.Arity;
                return d;
            }
        }

        private void RegLoad(int reg)
        {
            if (reg > _maxRegister) _maxRegister = reg;
            Op(new LocalGet(LRegsB)); Op(new Int64Load { Offset = (uint)(reg * 8) });
        }

        private void RegStore(int reg, Action value)
        {
            if (reg > _maxRegister) _maxRegister = reg;
            Op(new LocalGet(LRegsB));
            value();
            Op(new Int64Store { Offset = (uint)(reg * 8) });
        }

        /// <summary>Pushes the cell in Y[slot] of the current frame.</summary>
        private void YLoad(int slot)
        { CellAddr(LStackB, LE); Op(new Int64Load { Offset = (uint)((3 + slot) * 8) }); }

        private void YStore(int slot, Action value)
        {
            CellAddr(LStackB, LE);
            value();
            Op(new Int64Store { Offset = (uint)((3 + slot) * 8) });
        }

        /// <summary>Int(v), the Prolog integer, for an i32 pushed by
        /// <paramref name="value"/>.</summary>
        private void IntCell(Action value)
        {
            value();
            Op(new Int64ExtendInt32Signed());
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int64Constant((long)Tag.Int << Cell.TagShift));
            Op(new Int64Or());
        }

        /// <summary>RawInt(v) for an i32 pushed by <paramref name="value"/> --
        /// the control-word encoding frames and choice points use.</summary>
        private void RawInt(Action value)
        {
            value();
            Op(new Int64ExtendInt32Signed());
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int64Constant(RawIntTag));
            Op(new Int64Or());
        }

        // ---- deref ----

        /// <summary>Derefs LC0 in place; LDa ends at the last REF's home (the
        /// unbound address when LC0 comes out still a REF). A REF cell is its
        /// heap index (tag 0), which is what makes the self-reference test a
        /// plain i64 compare.</summary>
        private void Deref()
        {
            OpenBlock();                                    // $done
            OpenLoop();                                     // $follow
            Op(new LocalGet(LC0));
            Op(new Int64Constant(60));
            Op(new Int64ShiftRightUnsigned());
            Op(new Int64Constant(0));
            Op(new Int64NotEqual());
            Op(new BranchIf(1));                            // not a REF -> done
            Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LDa));
            CellLoadDyn(LHeapB, LDa);
            Op(new LocalSet(LC1));
            Op(new LocalGet(LC1)); Op(new LocalGet(LC0)); Op(new Int64Equal());
            Op(new BranchIf(1));                            // self-reference -> done
            Op(new LocalGet(LC1)); Op(new LocalSet(LC0));
            Op(new Branch(0));
            CloseNested();                                  // loop
            CloseNested();                                  // block
        }

        /// <summary>Pushes LC0's tag as i32.</summary>
        private void TagOfC0()
        {
            Op(new LocalGet(LC0));
            Op(new Int64Constant(60));
            Op(new Int64ShiftRightUnsigned());
            Op(new Int32WrapInt64());
        }

        // ---- unify a derefed LC0 against a constant cell ----

        /// <summary>LC0 has been derefed. Unifies it with the constant cell:
        /// falls through on success, branches to FAIL on mismatch, binds
        /// (with the young-to-old trail rule) when unbound, and binds an
        /// attributed variable through EmitParkAttvarBind.</summary>
        private void UnifyC0WithConst(long constCell, int pcForDeopt)
        {
            Op(new LocalGet(LC0));
            Op(new Int64Constant(constCell));
            Op(new Int64NotEqual());
            OpenIf();
            {
                TagOfC0();
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();                                   // unbound: bind it
                EmitBindDa(pcForDeopt, () => Op(new Int64Constant(constCell)));
                OpenElse();
                {
                    TagOfC0();
                    Op(new Int32Constant((int)Tag.AttVar));
                    Op(new Int32Equal());
                    OpenIf();
                    EmitParkAttvarBind(pcForDeopt, 1,
                        () => CellStoreDyn(LHeapB, LH, 0, () => Op(new Int64Constant(constCell))),
                        () => Op(new Int64Constant(constCell)));
                    OpenElse();
                    GoFail();
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        /// <summary>Binds the attributed variable LC0 holds to a value built
        /// at H, and parks its wakeup: ADR-049's binding, done the way
        /// UnifyAttVar does it -- the value's <paramref name="cells"/> at H
        /// (the term the hook is handed), the wakeup queued, the variable
        /// trailed with its attributed cell when it is older than HB and its
        /// record dropped when it is not, then the cell written. The queue
        /// is the host's, so the wakeup goes to a ring and the flags word
        /// says it is there: every goal boundary after this one hands the
        /// activation to the interpreter, which wakes there, and so does
        /// a backtrack, whose restore drops the wakeups it undid.
        ///
        /// <para>Steps aside, before writing anything, when the variable
        /// carries more than one module (the order of its wakeups is the
        /// record's), when its module is not on the host's list, or when a
        /// ring, the trail or the heap has no room.</para></summary>
        private void EmitParkAttvarBind(int pc, int cells, Action writeCells, Action pushBoundCell)
        {
            // An ATTVAR cell's payload is its home. LDa is not: a register
            // can hold the bare cell, which Deref does not follow.
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LAtHome));
            // The function takes the machine as a partition of continuation
            // functions does, in its arguments: the home where the entry
            // cursor goes, and the cells less one where LCur does.
            Op(new LocalGet(0));
            Op(new LocalGet(LAtHome));
            Op(new Int32Constant(cells - 1));
            for (uint l = LHeapB; l <= LCP; l++) Op(new LocalGet(l));
            Op(new WebAssembly.Instructions.Call(UseHelper(ParkIndex)));
            Op(new Int32EqualZero());
            OpenIf();
            EmitDeopt(pc, 24);
            CloseNested();
            // The term the variable is bound to, at H, and the binding.
            Op(new LocalGet(LH));
            Op(new LocalSet(LAtIns));
            writeCells();
            Op(new LocalGet(LH));
            Op(new Int32Constant(cells));
            Op(new Int32Add());
            Op(new LocalSet(LH));
            CellStoreDyn(LHeapB, LAtHome, 0, pushBoundCell);
            _wakeMayPend = true;
        }

        /// <summary>What <see cref="EmitParkAttvarBind"/> calls: everything
        /// of the binding but the term's cells and the cell that binds, which
        /// differ from site to site and are written there once this answers
        /// 1. It answers 0, with nothing written, to step aside. One copy in
        /// a module: inline it was a fifth of a large one, at sites a program
        /// with no attributed variable never runs.</summary>
        private FunctionBody BuildParkAttvarBody()
        {
            _code = new List<Instruction>();
            _extraDepth = 0;
            OpenBlock();                                    // $slow
            LoadSlot32(WasmAbi.WakeRingBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));
            LoadSlot32(WasmAbi.WakeRingTop);
            LoadSlot32(WasmAbi.WakeRingLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));
            LoadSlot32(WasmAbi.AttrTableBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));
            LoadSlot32(WasmAbi.AttrDropBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));
            LoadSlot32(WasmAbi.AttrDropTop);
            LoadSlot32(WasmAbi.AttrDropLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));
            LoadSlot32(WasmAbi.ExtraTrailBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new Int32Constant(1));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.ExtraTrailLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));
            Op(new LocalGet(LH));
            Op(new LocalGet(LCur));                         // the cells, less one
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));

            Op(new LocalGet(1));
            Op(new LocalSet(LAtHome));
            EmitAttrCountProbe();
            Op(new LocalGet(LAtCount));
            Op(new Int32Constant(1));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));

            // Which module: the listed ones, probed in turn.
            Op(new Int32Constant(0));
            Op(new LocalSet(LAtSlot));
            OpenBlock();                                    // $found
            OpenLoop();                                     // $next
            {
                Op(new LocalGet(LAtSlot));
                LoadSlot32(WasmAbi.AttrModuleCount);
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(2));                        // -> $slow
                LoadSlot32(WasmAbi.AttrModuleBase);
                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(2));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int32Load());
                Op(new LocalSet(LAtMod));
                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LAtSlot));
                EmitAttrValueProbe();
                Op(new LocalGet(LAtVal));
                Op(new Int32Constant(0));
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $found
                Op(new Branch(0));                          // -> $next
            }
            CloseNested();                                  // $next
            CloseNested();                                  // $found


            // Where the caller writes the term.
            Op(new LocalGet(LH));
            Op(new LocalSet(LAtIns));

            // The wakeup: module, value, the term, the home.
            LoadSlot32(WasmAbi.WakeRingBase);
            LoadSlot32(WasmAbi.WakeRingTop);
            Op(new Int32Constant(WasmAbi.WakeEntryInts * 4));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKH));
            Op(new LocalGet(LKH)); Op(new LocalGet(LAtMod)); Op(new Int32Store());
            Op(new LocalGet(LKH)); Op(new LocalGet(LAtVal)); Op(new Int32Store { Offset = 4 });
            Op(new LocalGet(LKH)); Op(new LocalGet(LAtIns)); Op(new Int32Store { Offset = 8 });
            Op(new LocalGet(LKH)); Op(new LocalGet(LAtHome)); Op(new Int32Store { Offset = 12 });
            StoreSlot64(WasmAbi.WakeRingTop, () =>
            {
                LoadSlot32(WasmAbi.WakeRingTop);
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int64ExtendInt32Signed());
            });

            // Young to old, as BindAttVarToValue: an older variable keeps its
            // record and is trailed with its attributed cell; a younger one
            // dies with the binding, so its record goes.
            Op(new LocalGet(LAtHome));
            Op(new LocalGet(LHB));
            Op(new Int32LessThanSigned());
            OpenIf();
            EmitTrailCellChange(LAtHome, () => CellLoadDyn(LHeapB, LAtHome));
            OpenElse();
            {
                LoadSlot32(WasmAbi.AttrDropBase);
                LoadSlot32(WasmAbi.AttrDropTop);
                Op(new Int32Constant(2));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalGet(LAtHome));
                Op(new Int32Store());
                StoreSlot64(WasmAbi.AttrDropTop, () =>
                {
                    LoadSlot32(WasmAbi.AttrDropTop);
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new Int64ExtendInt32Signed());
                });
            }
            CloseNested();
            StoreSlot64(WasmAbi.Flags, () =>
            {
                LoadSlot64(WasmAbi.Flags);
                Op(new Int64Constant(WasmAbi.FlagWakeupPending));
                Op(new Int64Or());
            });
            Op(new Int32Constant(1));
            Op(new Return());
            CloseNested();                                  // $slow
            Op(new Int32Constant(0));
            Op(new End());                                  // the function
            return new FunctionBody { Locals = CpsEngineLocals(), Code = _code };
        }

        /// <summary>The image row of (LAtHome, LAtMod): its value's heap
        /// index in LAtVal, or -1 when there is none. The host's hash, one
        /// pass over the table at most.</summary>
        private void EmitAttrValueProbe()
        {
            Op(new LocalGet(LAtHome));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new Int64ExtendInt32Signed());
            Op(new Int64Constant(32));
            Op(new Int64ShiftLeft());
            Op(new LocalGet(LAtMod));
            Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Or());
            Op(new LocalSet(LAtKey));

            Op(new LocalGet(LAtHome));
            Op(new Int32Constant(unchecked((int)2654435761u)));
            Op(new Int32Multiply());
            Op(new LocalGet(LAtMod));
            Op(new Int32Constant(unchecked((int)2246822519u)));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKT));
            Op(new LocalGet(LKT));
            Op(new LocalGet(LKT));
            Op(new Int32Constant(15));
            Op(new Int32ShiftRightUnsigned());
            Op(new Int32ExclusiveOr());
            LoadSlot32(WasmAbi.AttrTableMask);
            Op(new Int32And());
            Op(new LocalSet(LKT));                          // the slot
            LoadSlot32(WasmAbi.AttrTableMask);
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LKStop));                       // one pass, no more
            Op(new Int32Constant(-1));
            Op(new LocalSet(LAtVal));

            OpenBlock();                                    // $end
            OpenLoop();                                     // $probe
            {
                LoadSlot32(WasmAbi.AttrTableBase);
                Op(new LocalGet(LKT));
                Op(new Int32Constant(4));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalSet(LKH));                      // the row
                Op(new LocalGet(LKH));
                Op(new Int64Load());
                Op(new Int64EqualZero());
                Op(new BranchIf(1));                        // empty: a miss
                Op(new LocalGet(LKH));
                Op(new Int64Load());
                Op(new LocalGet(LAtKey));
                Op(new Int64Equal());
                OpenIf();
                {
                    Op(new LocalGet(LKH));
                    Op(new Int64Load { Offset = 8 });
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LAtVal));
                    Op(new Branch(2));                      // -> $end
                }
                CloseNested();
                LoadSlot32(WasmAbi.AttrTableMask);
                Op(new LocalGet(LKT));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int32And());
                Op(new LocalSet(LKT));
                Op(new LocalGet(LKStop));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalTee(LKStop));
                Op(new Int32EqualZero());
                Op(new BranchIf(1));                        // exhausted: a miss
                Op(new Branch(0));                          // -> $probe
            }
            CloseNested();                                  // $probe
            CloseNested();                                  // $end
        }

        /// <summary>Pushes LDa onto the binding trail (capacity checked).</summary>
        private void EmitTrailDa(int pcForDeopt)
        {
            Op(new LocalGet(LTR));
            LoadSlot32(WasmAbi.TrailLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            EmitDeopt(pcForDeopt, 22);
            CloseNested();
            // trail[TR] = da (a 4-byte entry); TR++
            Op(new LocalGet(LTrailB));
            Op(new LocalGet(LTR));
            Op(new Int32Constant(2));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new LocalGet(LDa));
            Op(new Int32Store());
            Op(new LocalGet(LTR)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LTR));
        }

        // ------------------------------------------------------------------
        // The FAIL case: local backtracking
        // ------------------------------------------------------------------

        /// <summary>No choice point of ours on top means the host backtracks;
        /// one of ours means its BP names a retry/trust cursor and the
        /// restore there does the rest. BP values are compared against this
        /// module's own encodings -- anything else is foreign.
        ///
        /// <para>A miss is a choice point no module pushed. A partition
        /// hands it to the world's fact module (WasmAbi.FactsModule), whose
        /// resolver goes on from a fact table when the choice point is a
        /// table call's, and answers the host when it is not. Straight
        /// from the partition: through the module's own resolver first,
        /// every row a table call goes on to paid a transfer more.</para></summary>
        private void EmitFailCase()
        {
            // At or below the floor the choice point is the outer
            // computation's (ADR-057's rule, which the IL tier keeps too):
            // resuming it here would run the rest of the outer clause inside
            // a nested driver's sub-goal. -1 outside one, so B < 0 as before.
            Op(new LocalGet(LB));
            LoadSlot32(WasmAbi.BacktrackFloor);
            Op(new Int32LessThanOrEqualSigned());
            OpenIf();
            EmitReturn(WasmVerdict.Fail);
            CloseNested();

            // bp = (i32)stack[B + 1 + arity + 3]
            CellLoadDyn(LStackB, LB);
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT0));                          // arity
            CellAddr(LStackB, LB);
            Op(new LocalGet(LT0));
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new LocalSet(LT2));                          // &stack[B + arity]
            // No extra-trail guard here: the retry/trust case this jumps to
            // opens with EmitRestoreCommon, which already steps aside when
            // the CP's extra-trail top differs from the live one (the module
            // can only unwind the binding trail). A guard here as well cost
            // 100x on the phase-B bench when it compared the raw ctl cell
            // (RawInt, tag bits included) against the plain mailbox top and
            // so fired on every failure.
            Op(new LocalGet(LT2));
            Op(new Int64Load { Offset = 4 * 8 });           // ctl[3] = BP (1+arity handled: base+arity*8, +1 cell +3 cells)
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // bp

            // A BP is a resume marker and a marker is a dense id, so the
            // probe is one indexed read. It dispatches to any cursor of this
            // module, one in another partition included (the br_table's
            // default hands those to the group dispatcher), and hops to the
            // module that owns any other.
            EmitResumeProbe(LT1);
            if (_facts)
            {
                EmitFactRetry();
                EmitReturn(WasmVerdict.Fail);                      // a foreign CP
                return;
            }
            // The callee reloads the machine registers from the mailbox.
            Count(WasmAbi.TransferCount);
            StoreScalars();
            Op(new LocalGet(0));
            Op(new Int32Constant(WasmAbi.FactsFailCursor));
            LoadSlot32(WasmAbi.FactsModule);
            Op(new ReturnCallIndirect(0));
        }

        // ------------------------------------------------------------------
        // A straight-line run from one leader to the next
        // ------------------------------------------------------------------

        private void EmitRun(int startAddr)
        {
            EmitRunBody(startAddr);
            DropTailDispatch();
        }

        private void EmitRunBody(int startAddr)
        {
            _aevalDepth = 0;
            _wakeMayPend = _wakeJoins.Contains(startAddr);
            _runsEmitted.Add(startAddr);
            int i = _byPc[startAddr];
            while (true)
            {
                var ins = _instrs[i];
                if (ins.Op is Opcode.PutStructureR or Opcode.PutListR)
                {
                    i = EmitReservedRegion(i);
                    if (i >= _instrs.Count)
                        throw new WasmCompileException($"fell off the end after a reserved build at {ins.Pc}");
                    int afterPc = _instrs[i].Pc;
                    if (_cursorByAddr.ContainsKey(afterPc)) { FallInto(afterPc); return; }
                    continue;
                }
                bool transferred = EmitInstr(ins);
                if (transferred)
                {
                    if (_aevalDepth != 0)
                        throw new WasmCompileException($"a_eval sequence cut by {ins.Op} at {ins.Pc}");
                    return;
                }
                i++;
                if (i >= _instrs.Count)
                    throw new WasmCompileException($"fell off the end after {ins.Op} at {ins.Pc}");
                int nextPc = _instrs[i].Pc;
                if (_cursorByAddr.ContainsKey(nextPc))
                {
                    // A leader is an external re-entry point: locals do not
                    // survive it, so an open RPN sequence cannot cross one.
                    if (_aevalDepth != 0)
                        throw new WasmCompileException($"a_eval sequence crosses leader {nextPc}");
                    FallInto(nextPc); return;
                }
            }
        }

        /// <summary>A run that falls into the next leader hands it what it
        /// knows of the wake queue. Runs are emitted in address order, so the
        /// leader has not been emitted yet; one that had would start from a
        /// guess, and that is refused rather than emitted.</summary>
        private void FallInto(int leader)
        {
            if (_wakeMayPend && _wakeJoins.Add(leader) && _runsEmitted.Contains(leader))
                throw new WasmCompileException($"a run falls back into leader {leader}");
            GoTo(leader);
        }

        // Where the last top-level jump of the case ended, and to what.
        private int _tailGoToAt = -1, _tailGoToCursor = -1;

        /// <summary>A case that ends jumping to the next case of its
        /// partition falls into it instead (<see cref="FallThrough"/>). Only
        /// the final branch goes: LCur still names the case, as the dispatch
        /// would leave it, and nothing follows the branch to make reachable.
        /// </summary>
        private void DropTailDispatch()
        {
            if (!FallThrough || _cps || !_inPartition || _tailGoToAt != _code.Count) return;
            if (_tailGoToCursor != _curPart.Lo + _caseIndex + 1 || _tailGoToCursor >= _curPart.Hi) return;
            _code.RemoveAt(_code.Count - 1);
            _tailGoToAt = -1;
        }

        /// <summary>Emits one instruction; true when it transferred control.</summary>
        /// <summary>Resume addresses at which an inline meta-call left a
        /// frame of its own to pop. Reached only by that meta-call's return:
        /// the site never exits to the host (its fallback is a step-aside,
        /// which continues in the interpreter and does not re-enter here), so
        /// there is no second path arriving without a frame.</summary>
        private readonly HashSet<int> _metaFrameResume = new();

        private bool EmitInstr(Instr ins)
        {
            // The meta-call's frame is popped where control comes back, which
            // is a dispatch case of its own -- CP and E are restored from it
            // before the clause continues.
            if (_metaFrameResume.Contains(ins.Pc)) EmitDeallocate();
            switch (ins.Op)
            {
                case Opcode.SwitchOnTerm:
                {
                    int b = Bias(ins);
                    EmitSwitchOnTerm(ins.Pc, 0,
                        b + ins.I0, b + ins.I1, b + ins.I2, b + ins.I3);
                    return true;
                }
                case Opcode.SwitchOnArg:
                {
                    int b = Bias(ins);
                    EmitSwitchOnTerm(ins.Pc, ins.I0,
                        b + ins.I1, b + ins.I2, b + ins.I3, b + ins.I4);
                    return true;
                }
                case Opcode.SwitchOnInteger: EmitSwitchOnInteger(ins, 0, ins.I0); return true;
                case Opcode.SwitchOnIntegerArg: EmitSwitchOnInteger(ins, ins.I0, ins.I1); return true;
                case Opcode.SwitchOnAtom: EmitSwitchOnAtom(ins, 0, ins.I0); return true;
                case Opcode.SwitchOnAtomArg: EmitSwitchOnAtom(ins, ins.I0, ins.I1); return true;
                case Opcode.SwitchOnStructure: EmitSwitchOnStructure(ins, 0, ins.I0); return true;
                case Opcode.SwitchOnStructureArg: EmitSwitchOnStructure(ins, ins.I0, ins.I1); return true;
                case Opcode.SwitchOnAtomSub: EmitSwitchOnConstSub(ins, atoms: true); return true;
                case Opcode.SwitchOnIntegerSub: EmitSwitchOnConstSub(ins, atoms: false); return true;
                case Opcode.SwitchOnStructureSub: EmitSwitchOnStructureSub(ins); return true;
                case Opcode.Try: EmitTry(ins); return true;
                case Opcode.Retry: EmitRetry(ins); return true;
                case Opcode.Trust: EmitTrust(ins); return true;
                case Opcode.Allocate: EmitAllocate(ins); return false;
                case Opcode.Deallocate: EmitDeallocate(); return false;
                case Opcode.DeallocateProceed:
                    EmitWakePoint(ins.Pc, 0, () => -1, EmitDeallocate);
                    EmitDeallocate();
                    EmitProceedReturn();
                    return true;
                case Opcode.Proceed: EmitProceed(ins); return true;
                case Opcode.GetVariableY:
                    YStore(ins.I0, () => RegLoad(ins.I1)); return false;
                case Opcode.GetValueY:
                    EmitUnifyTwo(() => YLoad(ins.I0), () => RegLoad(ins.I1), ins.Pc,
                        () => EmitUnifyCellsRequest(ins.Pc, () => YLoad(ins.I0), () => RegLoad(ins.I1)));
                    return false;
                case Opcode.GetValueX:
                    EmitUnifyTwo(() => RegLoad(ins.I0), () => RegLoad(ins.I1), ins.Pc,
                        () => EmitUnifyCellsRequest(ins.Pc, () => RegLoad(ins.I0), () => RegLoad(ins.I1)));
                    return false;
                case Opcode.GetVariableX:
                    RegStore(ins.I0, () => RegLoad(ins.I1)); return false;
                case Opcode.PutValueY:
                    RegStore(ins.I1, () => YLoad(ins.I0)); return false;
                case Opcode.PutValueX:
                    RegStore(ins.I1, () => RegLoad(ins.I0)); return false;
                case Opcode.PutVariableY: EmitPutVariableY(ins); return false;
                case Opcode.PutVariableX: EmitPutVariableX(ins); return false;
                case Opcode.PutInteger:
                    RegStore(ins.I1, () => Op(new Int64Constant(Cell.Int(ins.I0).Data)));
                    return false;
                case Opcode.PutAtom:
                    RegStore(ins.I1, () => Op(new Int64Constant(_env.AtomCell(ins.I0))));
                    return false;
                case Opcode.PutNil:
                    RegStore(ins.I0, () => Op(new Int64Constant(_env.AtomCell(AtomTable.EmptyListId))));
                    return false;
                case Opcode.GetInteger:
                    RegLoad(ins.I1); Op(new LocalSet(LC0)); Deref();
                    UnifyC0WithConst(Cell.Int(ins.I0).Data, ins.Pc);
                    return false;
                case Opcode.GetAtom:
                    RegLoad(ins.I1); Op(new LocalSet(LC0)); Deref();
                    UnifyC0WithConst(_env.AtomCell(ins.I0), ins.Pc);
                    return false;
                case Opcode.GetNil:
                    RegLoad(ins.I0); Op(new LocalSet(LC0)); Deref();
                    UnifyC0WithConst(_env.AtomCell(AtomTable.EmptyListId), ins.Pc);
                    return false;
                case Opcode.AIntCmp: EmitAIntCmp(ins); return false;
                case Opcode.Meta: return false;   // metadata; nothing runs
                case Opcode.GetStructure: EmitGetStructure(ins.I0, ins.I1, ins.Pc); return false;
                case Opcode.GetList: EmitGetList(ins.I0, ins.Pc); return false;
                case Opcode.GetListA1: EmitGetList(0, ins.Pc); return false;
                case Opcode.GetListA2: EmitGetList(1, ins.Pc); return false;
                case Opcode.PutStructure: EmitPutStructure(ins.I0, ins.I1, ins.Pc); return false;
                case Opcode.PutList:
                    // The register takes a LIS pointing at the next two heap
                    // cells; the two unify_* that follow write them.
                    RegStore(ins.I0, () =>
                    {
                        Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned());
                        Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                        Op(new Int64Or());
                    });
                    Op(new Int32Constant(1)); Op(new LocalSet(LMode));
                    Op(new LocalGet(LH)); Op(new LocalSet(LS));
                    return false;
                case Opcode.UnifyVariableX:
                    EmitUnifyVariable(ins.Pc, write: () => RegStore(ins.I0, () => Op(new LocalGet(LC0))),
                                      read: () => RegStore(ins.I0, () => Op(new LocalGet(LC0))));
                    return false;
                case Opcode.UnifyVariableY:
                    EmitUnifyVariable(ins.Pc, write: () => YStore(ins.I0, () => Op(new LocalGet(LC0))),
                                      read: () => YStore(ins.I0, () => Op(new LocalGet(LC0))));
                    return false;
                case Opcode.UnifyValueX:
                    EmitUnifyValue(ins.Pc, () => RegLoad(ins.I0));
                    return false;
                case Opcode.UnifyValueY:
                    EmitUnifyValue(ins.Pc, () => YLoad(ins.I0));
                    return false;
                case Opcode.UnifyAtom:
                case Opcode.UnifyConstant:
                    EmitUnifyConst(_env.AtomCell(ins.I0), ins.Pc); return false;
                case Opcode.UnifyInteger:
                    EmitUnifyConst(Cell.Int(ins.I0).Data, ins.Pc); return false;
                case Opcode.UnifyNil:
                    EmitUnifyConst(_env.AtomCell(AtomTable.EmptyListId), ins.Pc); return false;
                case Opcode.UnifyVoid: EmitUnifyVoid(ins.I0, ins.Pc); return false;
                case Opcode.UnifyStructure: EmitUnifyStructure(ins.I0, ins.Pc); return false;
                case Opcode.UnifyList: EmitUnifyList(ins.Pc); return false;
                case Opcode.GetConstantA1:
                    RegLoad(0); Op(new LocalSet(LC0)); Deref();
                    UnifyC0WithConst(_env.AtomCell(ins.I0), ins.Pc); return false;
                case Opcode.GetConstantA2:
                    RegLoad(1); Op(new LocalSet(LC0)); Deref();
                    UnifyC0WithConst(_env.AtomCell(ins.I0), ins.Pc); return false;
                case Opcode.PutConstantA1:
                    RegStore(0, () => Op(new Int64Constant(_env.AtomCell(ins.I0))));
                    return false;
                case Opcode.PutConstantA2:
                    RegStore(1, () => Op(new Int64Constant(_env.AtomCell(ins.I0))));
                    return false;
                case Opcode.DeallocateExecute:
                    EmitExecuteWakePoint(ins, EmitDeallocate);
                    EmitDeallocate();
                    EmitExecuteTail(ins.Pc);
                    return true;
                case Opcode.NeckCut:
                    EmitResumableWakePoint(ins, LiveAll);
                    EmitCut(() => LoadSlot32(WasmAbi.CutBarrier), ins.Pc);
                    return false;
                case Opcode.Cut:
                    EmitResumableWakePoint(ins, LiveAll);
                    EmitCut(() => { YLoad(ins.I0); Op(new Int32WrapInt64()); }, ins.Pc);
                    return false;
                case Opcode.GetLevel:
                    YStore(ins.I0, () => RawInt(() => LoadSlot32(WasmAbi.CutBarrier)));
                    return false;
                case Opcode.GetLevelB:
                    YStore(ins.I0, () => RawInt(() => Op(new LocalGet(LB))));
                    return false;
                case Opcode.AllocateGetLevel:
                    EmitAllocate(ins);   // I0 = count, same operand slot
                    YStore(ins.I1, () => RawInt(() => LoadSlot32(WasmAbi.CutBarrier)));
                    return false;
                case Opcode.CutProceed:
                    EmitResumableWakePoint(ins, LiveAll);
                    EmitCut(() => { YLoad(ins.I0); Op(new Int32WrapInt64()); }, ins.Pc);
                    EmitProceedReturn();
                    return true;
                case Opcode.CutDeallocateProceed:
                    EmitResumableWakePoint(ins, LiveAll);
                    EmitCut(() => { YLoad(ins.I0); Op(new Int32WrapInt64()); }, ins.Pc);
                    EmitDeallocate();
                    EmitProceedReturn();
                    return true;
                case Opcode.CallBuiltin:
                    // The id is the operand itself: the module compiler
                    // resolves builtins when the registry is loaded, exactly
                    // as the linker would. The env-trim count (I1) rides the
                    // high half of the id slot; -1 is the no-trim sentinel.
                    EmitWakeTestBeforeBuiltin(ins.I0, ins);
                    if (_env.IsInlineUnify(ins.I0))
                    {
                        // The escape is the site's own non-inline exit: a
                        // pair only the engine's unifier can decide -- an
                        // attributed variable above all -- runs as a leaf
                        // builtin request with the chain open, where the
                        // deopt it replaces closed the chain and left the
                        // rest of the clause to the interpreter. Measured
                        // after the hook migration, these sites were the
                        // remaining guard-25 population: the woken hook
                        // jumps now, and the bind that wakes it is clpr's
                        // own static V = C.
                        EmitInlineUnify(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(
                                _env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.TryGetInlineTypeTest(ins.I0, out var cbTest))
                    {
                        EmitInlineTypeTest(cbTest, ins.Pc);
                        return false;
                    }
                    if (_env.IsInlineFunctor(ins.I0))
                    {
                        EmitInlineFunctor(ins.Pc);
                        return false;           // falls through to the next goal
                    }
                    if (_env.IsInlineTrivial(ins.I0, out bool cbOk))
                    {
                        EmitFlagsCheck(ins.Pc);
                        if (!cbOk) GoFail();
                        return false;               // true/0: on to the next goal
                    }
                    if (TryEmitWakeSupport(ins.I0, ins.Pc,
                            () => EmitBuiltinRequest(ins.I0, ins.I1, ins.Pc + 9, ins.Pc)))
                        return false;
                    if (_env.IsInlineArg(ins.I0))
                    {
                        EmitInlineArg(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineAttrListWrite(ins.I0, out bool awDel3))
                    {
                        EmitInlineGetAttr(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        }, missIsFailure: false, onValue: () => EmitInlineAttrListWrite(ins.Pc, awDel3));
                        return false;
                    }
                    if (_env.IsInlineGround(ins.I0))
                    {
                        EmitInlineGround(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineGlobalFetch(ins.I0))
                    {
                        EmitInlineGlobalFetch(ins.Pc, _env.GlobalFetchFailsWhenUnset(ins.I0), () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineAcyclic(ins.I0))
                    {
                        EmitInlineWalk(AcyclicIndex, ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineSort(ins.I0))
                    {
                        EmitInlineSort(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineUniv(ins.I0))
                    {
                        EmitInlineUniv(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineGetFromAttrList(ins.I0))
                    {
                        EmitInlineGetAttr(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        }, onValue: () => EmitAttrListWalk(ins.Pc));
                        return false;
                    }
                    if (_env.IsInlineGetAttr(ins.I0))
                    {
                        EmitInlineGetAttr(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineDomSame(ins.I0))
                    {
                        EmitInlineDomSame(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineDomEmpty(ins.I0))
                    {
                        EmitInlineDomEmpty(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineDomContains(ins.I0))
                    {
                        EmitInlineDomContains(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineDomDel(ins.I0))
                    {
                        EmitInlineDomDel(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineDomSingleton(ins.I0))
                    {
                        EmitInlineDomSingleton(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineCompare(ins.I0, out bool cbNeg))
                    {
                        EmitInlineCompare(ins.Pc, cbNeg, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineAppend(ins.I0))
                    {
                        EmitInlineAppend(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, ins.I1))));
                            StoreSlot64(WasmAbi.Cursor,
                                () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        return false;
                    }
                    if (_env.IsInlineMetaCall(ins.I0))
                    {
                        EmitInlineMetaCall(ins.Pc, SelfFid(ins), envTrim: ins.I1);
                        return true;
                    }
                    if (_env.IsInlineBarrierCall(ins.I0))
                    {
                        EmitInlineMetaCall(ins.Pc, SelfFid(ins), barrierFromX1: true,
                                           envTrim: ins.I1);
                        return true;
                    }
                    // call/N for N >= 2. Until now every one of these
                    // fell through to the deopt below, because a
                    // meta-call builtin cannot be requested through the
                    // mailbox either. maplist/3 is call(G, X, Y), so a
                    // library built on maplist deopted once per element.
                    if (_env.IsInlineMetaCallN(ins.I0, out int appendedN))
                    {
                        EmitInlineMetaCall(ins.Pc, SelfFid(ins), envTrim: ins.I1,
                                           appended: appendedN);
                        return true;
                    }
                    EmitFlagsCheck(ins.Pc);
                    if (!_env.IsDirectBuiltin(ins.I0)) { MetaGuard(18); EmitDeopt(ins.Pc, DeoptStamped); return true; }
                    StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                        _env.EncodeBuiltinId(ins.I0, ins.I1))));
                    StoreSlot64(WasmAbi.Cursor,
                        () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                    EmitReturn(WasmVerdict.BuiltinRequest);
                    return true;
                case Opcode.ExecuteBuiltin:
                    EmitWakeTestBeforeBuiltin(ins.I0, ins);
                    if (_env.IsInlineUnify(ins.I0))
                    {
                        // Same escape, tail form: cursor -1, no trim.
                        EmitInlineUnify(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                                _env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.TryGetInlineTypeTest(ins.I0, out var ebTest))
                    {
                        EmitInlineTypeTest(ebTest, ins.Pc);
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineFunctor(ins.I0))
                    {
                        EmitInlineFunctor(ins.Pc);
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineTrivial(ins.I0, out bool ebOk))
                    {
                        EmitFlagsCheck(ins.Pc);
                        if (!ebOk) GoFail();
                        EmitProceedReturn();
                        return true;
                    }
                    if (TryEmitWakeSupport(ins.I0, ins.Pc,
                            () => EmitBuiltinRequest(ins.I0, 0, -1, ins.Pc)))
                    {
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineArg(ins.I0))
                    {
                        EmitInlineArg(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineAttrListWrite(ins.I0, out bool awDel2))
                    {
                        EmitInlineGetAttr(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        }, missIsFailure: false, onValue: () => EmitInlineAttrListWrite(ins.Pc, awDel2));
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineGround(ins.I0))
                    {
                        EmitInlineGround(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineGlobalFetch(ins.I0))
                    {
                        EmitInlineGlobalFetch(ins.Pc, _env.GlobalFetchFailsWhenUnset(ins.I0), () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineAcyclic(ins.I0))
                    {
                        EmitInlineWalk(AcyclicIndex, ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineSort(ins.I0))
                    {
                        EmitInlineSort(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineUniv(ins.I0))
                    {
                        EmitInlineUniv(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineGetFromAttrList(ins.I0))
                    {
                        EmitInlineGetAttr(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        }, onValue: () => EmitAttrListWalk(ins.Pc));
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineGetAttr(ins.I0))
                    {
                        EmitInlineGetAttr(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineDomSame(ins.I0))
                    {
                        EmitInlineDomSame(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineDomEmpty(ins.I0))
                    {
                        EmitInlineDomEmpty(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineDomContains(ins.I0))
                    {
                        EmitInlineDomContains(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineDomDel(ins.I0))
                    {
                        EmitInlineDomDel(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineDomSingleton(ins.I0))
                    {
                        EmitInlineDomSingleton(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineCompare(ins.I0, out bool ebNeg))
                    {
                        EmitInlineCompare(ins.Pc, ebNeg, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineAppend(ins.I0))
                    {
                        EmitInlineAppend(ins.Pc, () =>
                        {
                            StoreSlot64(WasmAbi.BuiltinId,
                                () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                            StoreTailRequest(ins.Pc);
                            EmitReturn(WasmVerdict.BuiltinRequest);
                        });
                        EmitProceedReturn();
                        return true;
                    }
                    if (_env.IsInlineMetaCall(ins.I0))
                    {
                        EmitInlineMetaCall(ins.Pc, 0, tail: true);
                        return true;
                    }
                    if (_env.IsInlineBarrierCall(ins.I0))
                    {
                        EmitInlineMetaCall(ins.Pc, 0, tail: true, barrierFromX1: true);
                        return true;
                    }
                    if (_env.IsInlineMetaCallN(ins.I0, out int appendedT))
                    {
                        EmitInlineMetaCall(ins.Pc, 0, tail: true,
                                           appended: appendedT);
                        return true;
                    }
                    EmitFlagsCheck(ins.Pc);
                    if (!_env.IsDirectBuiltin(ins.I0)) { MetaGuard(18); EmitDeopt(ins.Pc, DeoptStamped); return true; }
                    StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(_env.EncodeBuiltinId(ins.I0, 0))));
                    StoreTailRequest(ins.Pc);
                    EmitReturn(WasmVerdict.BuiltinRequest);
                    return true;
                case Opcode.GetFloat: EmitGetFloat(ins); return false;
                case Opcode.PutFloat: EmitPutFloat(ins); return false;
                case Opcode.PutBlit: EmitPutBlit(ins); return false;   // ADR-063
                case Opcode.GetBlit: EmitGetBlit(ins); return false;
                case Opcode.SkipIfCopied: EmitSkipIfCopied(ins); return false;
                case Opcode.UnifyBlit: EmitUnifyBlit(ins); return false;
                case Opcode.TryMeElse: EmitTryMeElse(ins); return false;
                case Opcode.RetryMeElse: EmitRetryMeElse(ins); return false;
                case Opcode.TrustMe: EmitTrustMe(ins); return false;
                // ADR-007, amendment: the index sent the call here; no clause can match.
                case Opcode.Fail: GoFail(); return true;
                case Opcode.Jump: GoTo(Bias(ins) + ins.I0); return true;
                case Opcode.AIntBin: EmitAIntBin(ins); return false;
                case Opcode.AEvalPush: EmitAEvalPush(ins); return false;
                case Opcode.AEvalBin: EmitAEvalBin(ins); return false;
                case Opcode.AEvalUn: EmitAEvalUn(ins); return false;
                case Opcode.AEvalIs: EmitAEvalIs(ins); return false;
                case Opcode.AEvalCmp: EmitAEvalCmp(ins); return false;
                case Opcode.Call: return EmitCall(ins);
                case Opcode.Execute: EmitExecute(ins); return true;
                default:
                    throw new WasmCompileException($"emit: {ins.Op} at {ins.Pc}");
            }
        }

        // ---- control ----

        /// <summary>The flags test in front of a builtin that may follow a
        /// parked wakeup. =/2 is a unification, part of the stretch, and
        /// does not wake (ADR-049 point 11).</summary>
        private void EmitWakeTestBeforeBuiltin(int builtinId, Instr ins)
        {
            if (!_wakeMayPend || _env.IsInlineUnify(builtinId)) return;
            EmitResumableWakePoint(ins, Shumway.Builtins.BuiltinsRegistry.GetById(builtinId).Arity);
        }

        /// <summary>The boundary of a cut or a builtin: with a resume point of
        /// its own the interrupt comes back to this instruction, which tests
        /// the flags word again and goes on; without one it steps aside.
        /// </summary>
        private void EmitResumableWakePoint(Instr ins, int arity)
        {
            if (_wakeMayPend && _wakeResumes.Contains(ins.Pc))
                EmitWakePoint(ins.Pc, arity, () => _env.EncodeReturnMarker(SelfFid(ins), ins.Pc));
            else
                EmitFlagsCheck(ins.Pc);
            _wakeMayPend = false;
        }

        /// <summary>A goal boundary's flags test, where a wakeup the module
        /// parked may be pending. The wakeup bit alone asks the host for
        /// ADR-049's interrupt instead of stepping aside: the driver runs,
        /// and the activation resumes at <paramref name="resumeMarker"/> (-1:
        /// the continuation in CP), so the rest of the clause stays here.
        /// <paramref name="arity"/> argument registers are live across it;
        /// <paramref name="beforeRequest"/> stages what the resume expects
        /// (a call's continuation, a frame popped). Any other bit steps
        /// aside as before.</summary>
        private void EmitWakePoint(int pc, int arity, Func<long> resumeMarker, Action? beforeRequest = null)
        {
            if (!_wakeMayPend) { EmitFlagsCheck(pc); return; }
            _wakeMayPend = false;
            LoadSlot64(WasmAbi.Flags);
            Op(new Int64Constant(0));
            Op(new Int64NotEqual());
            OpenIf();
            {
                LoadSlot64(WasmAbi.Flags);
                Op(new Int64Constant(WasmAbi.FlagWakeupPending));
                Op(new Int64Equal());
                OpenIf();
                {
                    beforeRequest?.Invoke();
                    StoreSlot64(WasmAbi.BuiltinId, () =>
                    {
                        var request = new Int64Constant(((long)arity << 32) | (uint)WasmAbi.WakeRequest);
                        if (arity == LiveAll) _liveAllPatches.Add(request);
                        Op(request);
                    });
                    // Asked for here and not by the caller: a relocating
                    // environment records every constant it hands out.
                    StoreSlot64(WasmAbi.Pc, () => Op(new Int64Constant(resumeMarker())));
                    EmitReturn(WasmVerdict.BuiltinRequest);
                }
                CloseNested();
                MetaGuard(17);
                EmitDeopt(pc, DeoptStamped);
            }
            CloseNested();
        }


        private void EmitFlagsCheck(int pc)
        {
            LoadSlot64(WasmAbi.Flags);
            Op(new Int64Constant(0));
            Op(new Int64NotEqual());
            OpenIf();
            // Stamped like a guard although it is not one: this is the first
            // thing a meta-call emits, so a meta-call that bails here leaves
            // no code and reads as anonymous. Measured, that is what half of
            // clpr's deopt sites were, and reading them as meta-call
            // declines would have sent the work to the wrong place.
            MetaGuard(17);
            // Spilled in place, not through the epilogue: this exit sits at
            // every goal boundary, and with it a tail call V8's optimising
            // tier ran tak 6% slower, though it is never taken.
            _spillInPlace = true;
            EmitDeopt(pc, DeoptStamped);
            _spillInPlace = false;
            CloseNested();
        }

        /// <summary>The compaction a cut owes the trails, done in place.
        ///
        /// <para>A cut drops the trail entries it has made unreachable: an
        /// entry whose target is younger than the parent choice point's heap
        /// top is truncated by any outer backtrack, so restoring it is moot.
        /// The tier used to hand the whole walk to the host, which closed the
        /// chain -- 766 times in one clp(Z) goal, the single largest reason
        /// the module left.</para>
        ///
        /// <para>Two passes, and the first one is the point. A walk can turn
        /// out to need a write into managed state the module cannot reach:
        /// an orphaned attribute record has to be cleared, a dead record
        /// dropped from the store, a catch frame's snapshot clipped. Finding
        /// that out halfway through is not an option, because a half-done
        /// compaction that leaves a record orphaned is a leak the engine
        /// already documents (a lazy phrase_from_file retained its entire
        /// consumed input through exactly those orphans). So the first pass
        /// decides without touching anything, and the second pass only runs
        /// when the answer is yes. Measured, that is 479 of 784 walks.</para>
        ///
        /// <para>The survival floor is the parent's heap top raised to the
        /// highest active catch frame's snapshot, and that raise is
        /// correctness, not caution: a throw truncates the heap only to its
        /// own snapshot, so a mutation of anything older must still be
        /// restorable when it fires.</para></summary>
        private void EmitCompactAtCut(int pc)
        {
            Op(new LocalGet(LT0));
            Op(new LocalSet(LKBar));
            Op(new LocalGet(LT1));
            Op(new LocalSet(LKPE));
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new LocalSet(LKETop));

            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            LoadSlot32(WasmAbi.ExtraTrailBase);
            Op(new LocalSet(LKEB));

            // The parent's tops, off the barrier's choice point. A barrier of
            // -1 has no choice point and implies zero for all three.
            Op(new LocalGet(LKBar));
            Op(new Int32Constant(0));
            Op(new Int32LessThanSigned());
            OpenIf();
            {
                Op(new Int32Constant(0)); Op(new LocalSet(LKPB));
                Op(new Int32Constant(0)); Op(new LocalSet(LKFloor));
            }
            OpenElse();
            {
                // stack[barrier] is the arity; the saved tops sit at
                // +arity+5 (binding), +arity+6 (extra), +arity+7 (heap).
                CellLoadDyn(LStackB, LKBar);
                Op(new Int32WrapInt64());
                Op(new LocalGet(LKBar));
                Op(new Int32Add());
                Op(new LocalSet(LKT));                      // barrier + arity
                Op(new LocalGet(LKT));
                Op(new Int32Constant(5));
                Op(new Int32Add());
                Op(new LocalSet(LKH));
                CellLoadDyn(LStackB, LKH);
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKPB));
                Op(new LocalGet(LKT));
                Op(new Int32Constant(7));
                Op(new Int32Add());
                Op(new LocalSet(LKH));
                CellLoadDyn(LStackB, LKH);
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKFloor));
            }
            CloseNested();

            // The watermark (WasmAbi.CompactBarrier): a cut to the same
            // parent over a trail that only grew since the last walk starts
            // where that walk stopped. The host keeps the same mark, so the
            // two walks continue each other. The parent's own tops are kept
            // aside: they are the key the mark is written under.
            Op(new LocalGet(LKPB)); Op(new LocalSet(LKPB0));
            Op(new LocalGet(LKPE)); Op(new LocalSet(LKPE0));
            LoadSlot32(WasmAbi.CompactBarrier);
            Op(new LocalGet(LKBar));
            Op(new Int32Equal());
            LoadSlot32(WasmAbi.CompactParentBinding);
            Op(new LocalGet(LKPB));
            Op(new Int32Equal());
            Op(new Int32And());
            LoadSlot32(WasmAbi.CompactParentExtra);
            Op(new LocalGet(LKPE));
            Op(new Int32Equal());
            Op(new Int32And());
            Op(new LocalGet(LTR));
            LoadSlot32(WasmAbi.CompactedBinding);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new Int32And());
            Op(new LocalGet(LKETop));
            LoadSlot32(WasmAbi.CompactedExtra);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new Int32And());
            OpenIf();
            {
                LoadSlot32(WasmAbi.CompactedBinding); Op(new LocalSet(LKPB));
                LoadSlot32(WasmAbi.CompactedExtra); Op(new LocalSet(LKPE));
            }
            CloseNested();

            // Nothing trailed since the start: both walks would be empty
            // and no catch snapshot can sit above an unchanged top, so the
            // whole thing is a no-op. This is the common case.
            Op(new LocalGet(LKPE));
            Op(new LocalGet(LKETop));
            Op(new Int32Equal());
            Op(new LocalGet(LKPB));
            Op(new LocalGet(LTR));
            Op(new Int32Equal());
            Op(new Int32And());
            Op(new BranchIf(1));                            // -> $done

            // No image, and something on the extra trail to judge: decline.
            // A cut that trailed only bindings needs no image at all, which
            // is why this is asked here and not before the no-op test. The
            // host withholds the base under a debug session, where the trail
            // is the debugger's history rather than an optimisation.
            Op(new LocalGet(LKEB));
            Op(new Int32EqualZero());
            Op(new LocalGet(LKPE));
            Op(new LocalGet(LKETop));
            Op(new Int32NotEqual());
            Op(new Int32And());
            OpenIf();
            MetaGuard(28);
            Op(new Branch(1));                              // -> $slow
            CloseNested();

            // The floor a live catch frame imposes.
            LoadSlot32(WasmAbi.CatchHeapFloor);
            Op(new LocalSet(LKT));
            Op(new LocalGet(LKT));
            Op(new LocalGet(LKFloor));
            Op(new Int32GreaterThanSigned());
            OpenIf();
            Op(new LocalGet(LKT));
            Op(new LocalSet(LKFloor));
            CloseNested();

            // ---- pass one: can this be done at all? ----
            LoadSlot32(WasmAbi.AttrOrphanTop);
            Op(new LocalSet(LKOrph));
            LoadSlot32(WasmAbi.AttrDropTop);
            Op(new LocalSet(LKOrph2));
            Op(new LocalGet(LKPE)); Op(new LocalSet(LKER));
            Op(new LocalGet(LKPE)); Op(new LocalSet(LKEW));
            OpenBlock();                                    // $scanned
            OpenLoop();                                     // $scan
            {
                Op(new LocalGet(LKER));
                Op(new LocalGet(LKETop));
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $scanned

                EmitEntryAddr(LKER);
                Op(new LocalSet(LKT));                      // the entry
                Op(new LocalGet(LKT));
                Op(new Int32Load8Unsigned
                    { Offset = (uint)WasmAbi.ExtraTrailTypeOffset });
                Op(new LocalSet(LKH));                      // its type, briefly
                Op(new LocalGet(LKT));
                Op(new Int32Load { Offset = (uint)WasmAbi.ExtraTrailHeapIdxOffset });
                Op(new LocalSet(LKT));                      // and its index

                EmitEntrySurvives(LKH, LKT, declineToSlow: true);
                OpenIf();
                {
                    Op(new LocalGet(LKEW));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new LocalSet(LKEW));
                }
                OpenElse();
                {
                    // A dropped AttrModify orphans its record, and clearing
                    // that record is a write into a managed list. It is
                    // hygiene rather than semantics -- the record is dead the
                    // moment the entry goes and nothing reads it again -- so
                    // the index is parked for the host to clear when the
                    // chain comes out, and only a full ring declines.
                    Op(new LocalGet(LKH));
                    Op(new Int32Constant((int)Shumway.Core.TrailType.AttrModify));
                    Op(new Int32Equal());
                    OpenIf();
                    {
                        Op(new LocalGet(LKOrph));
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new LocalSet(LKOrph));
                        Op(new LocalGet(LKOrph));
                        LoadSlot32(WasmAbi.AttrOrphanLimit);
                        Op(new Int32GreaterThanSigned());
                        OpenIf();
                        MetaGuard(30);
                        Op(new Branch(5));                  // -> $slow
                        CloseNested();
                    }
                    CloseNested();

                    // A dropped ValueChange may drop a dead record from the
                    // attribute store, and only when the cell at its home
                    // stopped being an attributed variable. That test the
                    // module can make exactly, so it declines only when the
                    // drop would really fire.
                    Op(new LocalGet(LKH));
                    Op(new Int32Constant((int)Shumway.Core.TrailType.ValueChange));
                    Op(new Int32Equal());
                    LoadSlot32(WasmAbi.AttrRecordCount);
                    Op(new Int32Constant(0));
                    Op(new Int32GreaterThanSigned());
                    Op(new Int32And());
                    OpenIf();
                    {
                        Op(new LocalGet(LKT));
                        Op(new LocalGet(LH));
                        Op(new Int32LessThanUnsigned());
                        OpenIf(BlockType.Int32);
                        {
                            CellLoadDyn(LHeapB, LKT);
                            Op(new Int64Constant(60));
                            Op(new Int64ShiftRightUnsigned());
                            Op(new Int32WrapInt64());
                            Op(new Int32Constant((int)Tag.AttVar));
                            Op(new Int32Equal());
                        }
                        OpenElse();
                        Op(new Int32Constant(0));
                        CloseNested();
                        Op(new Int32EqualZero());
                        OpenIf();
                        {
                            // The record is dead and has to go. Parked
                            // rather than handed back, for the reason the
                            // orphan clearing is: from the moment the cell
                            // stops being an attributed variable nothing
                            // can reach the record, because every read of
                            // one starts by checking exactly that. Only a
                            // full ring declines.
                            Op(new LocalGet(LKOrph2));
                            Op(new Int32Constant(1));
                            Op(new Int32Add());
                            Op(new LocalSet(LKOrph2));
                            Op(new LocalGet(LKOrph2));
                            LoadSlot32(WasmAbi.AttrDropLimit);
                            Op(new Int32GreaterThanSigned());
                            OpenIf();
                            MetaGuard(31);
                            Op(new Branch(6));              // -> $slow
                            CloseNested();
                        }
                        CloseNested();
                    }
                    CloseNested();
                }
                CloseNested();

                Op(new LocalGet(LKER));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKER));
                Op(new Branch(0));                          // -> $scan
            }
            CloseNested();                                  // $scan
            CloseNested();                                  // $scanned

            // The binding side drops nothing managed, so it only has to be
            // counted -- for the snapshot test below.
            Op(new LocalGet(LKPB)); Op(new LocalSet(LKBR));
            Op(new LocalGet(LKPB)); Op(new LocalSet(LKBW));
            EmitBindingScan(countOnly: true);

            // A compaction that leaves either top below a catch frame's
            // snapshot has to clip it, and that is control state the module
            // cannot write.
            LoadSlot32(WasmAbi.CatchSnapBindingMax);
            Op(new LocalGet(LKBW));
            Op(new Int32GreaterThanSigned());
            LoadSlot32(WasmAbi.CatchSnapExtraMax);
            Op(new LocalGet(LKEW));
            Op(new Int32GreaterThanSigned());
            Op(new Int32Or());
            OpenIf();
            MetaGuard(32);
            Op(new Branch(1));                              // -> $slow
            CloseNested();

            // ---- pass two: do it ----
            Op(new LocalGet(LKPB)); Op(new LocalSet(LKBR));
            Op(new LocalGet(LKPB)); Op(new LocalSet(LKBW));
            Op(new LocalGet(LKPE)); Op(new LocalSet(LKER));
            Op(new LocalGet(LKPE)); Op(new LocalSet(LKEW));
            OpenBlock();                                    // $compacted
            OpenLoop();                                     // $compact
            {
                Op(new LocalGet(LKER));
                Op(new LocalGet(LKETop));
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $compacted

                // Every binding entry that came before this extra entry, so
                // the marker rewritten below names the right position.
                EmitEntryAddr(LKER);
                Op(new LocalSet(LKT));
                Op(new LocalGet(LKT));
                Op(new Int32Load { Offset = (uint)WasmAbi.ExtraTrailMarkerOffset });
                Op(new LocalSet(LKStop));                   // the marker
                Op(new LocalGet(LKStop));
                Op(new LocalGet(LTR));
                Op(new Int32LessThanSigned());
                OpenIf(BlockType.Int32);
                Op(new LocalGet(LKStop));
                OpenElse();
                Op(new LocalGet(LTR));
                CloseNested();
                Op(new LocalSet(LKStop));                   // the stop
                EmitBindingRun(LKStop);

                EmitEntryAddr(LKER);
                Op(new LocalSet(LKT));
                Op(new LocalGet(LKT));
                Op(new Int32Load8Unsigned
                    { Offset = (uint)WasmAbi.ExtraTrailTypeOffset });
                Op(new LocalSet(LKH));
                Op(new LocalGet(LKT));
                Op(new Int32Load { Offset = (uint)WasmAbi.ExtraTrailHeapIdxOffset });
                Op(new LocalSet(LKT));

                EmitEntrySurvives(LKH, LKT, declineToSlow: false);
                Op(new LocalSet(LKStop));                   // the verdict, once
                Op(new LocalGet(LKStop));
                OpenIf();
                {
                    // Moved down over the entries dropped before it, and its
                    // marker rewritten to where the binding side now stands.
                    EmitEntryAddr(LKEW);
                    Op(new LocalSet(LKT));
                    Op(new LocalGet(LKT));
                    EmitEntryAddr(LKER);
                    Op(new Int64Load());
                    Op(new Int64Store());
                    Op(new LocalGet(LKT));
                    EmitEntryAddr(LKER);
                    Op(new Int64Load
                        { Offset = (uint)WasmAbi.ExtraTrailOldValueOffset });
                    Op(new Int64Store
                        { Offset = (uint)WasmAbi.ExtraTrailOldValueOffset });
                    Op(new LocalGet(LKT));
                    Op(new LocalGet(LKBW));
                    Op(new Int32Store
                        { Offset = (uint)WasmAbi.ExtraTrailMarkerOffset });
                    Op(new LocalGet(LKEW));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new LocalSet(LKEW));
                }
                OpenElse();
                {
                    // Dropped. An AttrModify leaves a record behind; the
                    // first pass already made room for its index.
                    // A dropped binding whose cell stopped being
                    // attributed leaves a dead record; the first pass
                    // already made room for it.
                    Op(new LocalGet(LKH));
                    Op(new Int32Constant((int)Shumway.Core.TrailType.ValueChange));
                    Op(new Int32Equal());
                    LoadSlot32(WasmAbi.AttrRecordCount);
                    Op(new Int32Constant(0));
                    Op(new Int32GreaterThanSigned());
                    Op(new Int32And());
                    OpenIf();
                    {
                        Op(new LocalGet(LKT));
                        Op(new LocalGet(LH));
                        Op(new Int32LessThanUnsigned());
                        OpenIf(BlockType.Int32);
                        {
                            CellLoadDyn(LHeapB, LKT);
                            Op(new Int64Constant(60));
                            Op(new Int64ShiftRightUnsigned());
                            Op(new Int32WrapInt64());
                            Op(new Int32Constant((int)Tag.AttVar));
                            Op(new Int32Equal());
                        }
                        OpenElse();
                        Op(new Int32Constant(0));
                        CloseNested();
                        Op(new Int32EqualZero());
                        OpenIf();
                        {
                            LoadSlot32(WasmAbi.AttrDropBase);
                            LoadSlot32(WasmAbi.AttrDropTop);
                            Op(new Int32Constant(2));
                            Op(new Int32ShiftLeft());
                            Op(new Int32Add());
                            Op(new LocalGet(LKT));
                            Op(new Int32Store());
                            StoreSlot64(WasmAbi.AttrDropTop, () =>
                            {
                                LoadSlot32(WasmAbi.AttrDropTop);
                                Op(new Int32Constant(1));
                                Op(new Int32Add());
                                Op(new Int64ExtendInt32Signed());
                            });
                        }
                        CloseNested();
                    }
                    CloseNested();

                    Op(new LocalGet(LKH));
                    Op(new Int32Constant((int)Shumway.Core.TrailType.AttrModify));
                    Op(new Int32Equal());
                    OpenIf();
                    {
                        LoadSlot32(WasmAbi.AttrOrphanBase);
                        LoadSlot32(WasmAbi.AttrOrphanTop);
                        Op(new Int32Constant(2));
                        Op(new Int32ShiftLeft());
                        Op(new Int32Add());
                        Op(new LocalGet(LKT));
                        Op(new Int32Store());
                        StoreSlot64(WasmAbi.AttrOrphanTop, () =>
                        {
                            LoadSlot32(WasmAbi.AttrOrphanTop);
                            Op(new Int32Constant(1));
                            Op(new Int32Add());
                            Op(new Int64ExtendInt32Signed());
                        });
                    }
                    CloseNested();
                }
                CloseNested();

                Op(new LocalGet(LKER));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKER));
                Op(new Branch(0));                          // -> $compact
            }
            CloseNested();                                  // $compact
            CloseNested();                                  // $compacted

            // Whatever binding entries came after the last extra entry.
            EmitBindingRun(LTR);

            Op(new LocalGet(LKBW));
            Op(new LocalSet(LTR));
            StoreSlot64(WasmAbi.ExtraTrailTop,
                        () => { Op(new LocalGet(LKEW)); Op(new Int64ExtendInt32Signed()); });
            // The mark this walk leaves, under the parent it was made against.
            StoreSlotFromI32Local(WasmAbi.CompactBarrier, LKBar);
            StoreSlotFromI32Local(WasmAbi.CompactParentBinding, LKPB0);
            StoreSlotFromI32Local(WasmAbi.CompactParentExtra, LKPE0);
            StoreSlotFromI32Local(WasmAbi.CompactedBinding, LKBW);
            StoreSlotFromI32Local(WasmAbi.CompactedExtra, LKEW);
            Op(new Branch(1));                              // -> $done

            CloseNested();                                  // $slow
            EmitDeopt(pc, DeoptStamped);
            CloseNested();                                  // $done
        }

        /// <summary>Pushes the byte address of extra-trail entry
        /// <paramref name="indexLocal"/>.</summary>
        private void EmitEntryAddr(uint indexLocal)
        {
            Op(new LocalGet(LKEB));
            Op(new LocalGet(indexLocal));
            Op(new Int32Constant(WasmAbi.ExtraTrailEntryBytes));
            Op(new Int32Multiply());
            Op(new Int32Add());
        }

        /// <summary>Pushes 1 when the entry survives the cut's compaction.
        ///
        /// <para>The kinds whose index is not a heap address each have their
        /// own answer, and every one of them is "keep": a side table is
        /// reclaimed only by its own entry, and control state is not a heap
        /// cell. The default rule is the young-cell rule -- an entry whose
        /// target is younger than the floor is dropped, because any outer
        /// backtrack truncates it anyway.</para>
        ///
        /// <para>AttrModify is the one that has to look somewhere else: its
        /// index names a record, not a cell, and the record's home is what
        /// the rule is about. That is the read the image exists for. An index
        /// past the image is not a question the module can answer, so with
        /// <paramref name="declineToSlow"/> it declines; the second pass
        /// never reaches this, because the first one already agreed.</para>
        /// </summary>
        private void EmitEntrySurvives(uint typeLocal, uint idxLocal,
                                       bool declineToSlow)
        {
            uint slow = declineToSlow ? 3u : 2u;

            Op(new LocalGet(typeLocal));
            Op(new Int32Constant((int)Shumway.Core.TrailType.AttrModify));
            Op(new Int32Equal());
            OpenIf(BlockType.Int32);
            {
                // An index past the image is one this chain reserved for a
                // write of its own, and the home it names is in the parked
                // row rather than in the log -- the log will not hold it
                // until the host drains. Reading it there is not a special
                // case so much as the same fact in the only place it yet
                // exists; declining instead cost 175 deopts, which was most
                // of what the compaction had just won.
                Op(new LocalGet(idxLocal));
                LoadSlot32(WasmAbi.AttrLogLength);
                Op(new Int32GreaterThanOrEqualSigned());
                OpenIf(BlockType.Int32);
                {
                    Op(new LocalGet(idxLocal));
                    LoadSlot32(WasmAbi.AttrLogLength);
                    Op(new Int32Subtract());
                    Op(new LocalSet(LKT0Alt));
                    if (declineToSlow)
                    {
                        Op(new LocalGet(LKT0Alt));
                        LoadSlot32(WasmAbi.AttrWriteTop);
                        Op(new Int32GreaterThanOrEqualUnsigned());
                        OpenIf();
                        MetaGuard(33);
                        Op(new Branch(slow + 2));           // -> $slow
                        CloseNested();
                    }
                    // The row's shape is the ABI's, and getting it from
                    // anywhere else is how this read went stale when the
                    // entry grew from four fields to eight: it was reading
                    // the OP where the home is, and judging entries on it.
                    LoadSlot32(WasmAbi.AttrWriteBase);
                    Op(new LocalGet(LKT0Alt));
                    Op(new Int32Constant(WasmAbi.AttrWriteEntryInts * 4));
                    Op(new Int32Multiply());
                    Op(new Int32Add());
                    Op(new Int32Load
                        { Offset = (uint)(WasmAbi.AttrWriteHome * 4) });
                }
                OpenElse();
                {
                    LoadSlot32(WasmAbi.AttrLogBase);
                    Op(new LocalGet(idxLocal));
                    Op(new Int32Constant(2));
                    Op(new Int32ShiftLeft());
                    Op(new Int32Add());
                    Op(new Int32Load());
                }
                CloseNested();
                Op(new LocalGet(LKFloor));
                Op(new Int32LessThanSigned());
            }
            OpenElse();
            {
                // Always kept: a side table nothing else trims, external
                // state, and the catch-frame stack.
                Op(new LocalGet(typeLocal));
                Op(new Int32Constant((int)Shumway.Core.TrailType.BigIntAlloc));
                Op(new Int32Equal());
                Op(new LocalGet(typeLocal));
                Op(new Int32Constant((int)Shumway.Core.TrailType.RationalAlloc));
                Op(new Int32Equal());
                Op(new Int32Or());
                Op(new LocalGet(typeLocal));
                Op(new Int32Constant((int)Shumway.Core.TrailType.MutableSet));
                Op(new Int32Equal());
                Op(new Int32Or());
                Op(new LocalGet(typeLocal));
                Op(new Int32Constant((int)Shumway.Core.TrailType.CatchFrame));
                Op(new Int32Equal());
                Op(new Int32Or());
                OpenIf(BlockType.Int32);
                Op(new Int32Constant(1));
                OpenElse();
                Op(new LocalGet(idxLocal));
                Op(new LocalGet(LKFloor));
                Op(new Int32LessThanSigned());
                CloseNested();
            }
            CloseNested();
        }

        /// <summary>Compacts binding entries up to <paramref name="stop"/>,
        /// moving the survivors down. The binding trail holds plain heap
        /// addresses, so the young-cell rule is the whole test.</summary>
        private void EmitBindingRun(uint stopLocal)
        {
            OpenBlock();
            OpenLoop();
            {
                Op(new LocalGet(LKBR));
                Op(new LocalGet(stopLocal));
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));
                Op(new LocalGet(LTrailB));
                Op(new LocalGet(LKBR));
                Op(new Int32Constant(2));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int32Load());
                Op(new LocalSet(LKH));
                Op(new LocalGet(LKH));
                Op(new LocalGet(LKFloor));
                Op(new Int32LessThanSigned());
                OpenIf();
                {
                    Op(new LocalGet(LTrailB));
                    Op(new LocalGet(LKBW));
                    Op(new Int32Constant(2));
                    Op(new Int32ShiftLeft());
                    Op(new Int32Add());
                    Op(new LocalGet(LKH));
                    Op(new Int32Store());
                    Op(new LocalGet(LKBW));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new LocalSet(LKBW));
                }
                CloseNested();
                Op(new LocalGet(LKBR));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKBR));
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>The same walk with the store left out: the first pass
        /// only needs to know how many survive.</summary>
        private void EmitBindingScan(bool countOnly)
        {
            OpenBlock();
            OpenLoop();
            {
                Op(new LocalGet(LKBR));
                Op(new LocalGet(LTR));
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));
                Op(new LocalGet(LTrailB));
                Op(new LocalGet(LKBR));
                Op(new Int32Constant(2));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int32Load());
                Op(new LocalGet(LKFloor));
                Op(new Int32LessThanSigned());
                OpenIf();
                {
                    Op(new LocalGet(LKBW));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new LocalSet(LKBW));
                }
                CloseNested();
                Op(new LocalGet(LKBR));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKBR));
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();
        }

        private void EmitProceed(Instr ins)
        {
            EmitWakePoint(ins.Pc, 0, () => -1);
            EmitProceedReturn();
        }

        /// <summary>Proceed semantics: if Cp matches an in-group call's baked
        /// marker, jump straight to that caller's resume cursor -- the
        /// interpreter's marker path, done inside the module. The watermark
        /// guard hands the interpreter its GC boundary exactly where the
        /// marker path would have collected. A foreign Cp (an IL caller's
        /// marker, a bytecode address) returns the Success verdict.</summary>
        private void EmitProceedReturn()
        {
            // No shortcut for a module without return sites of its own: the
            // table can still resolve a Cp to another module, and a plain
            // Success here would send every such return out through the host.
            //
            // The watermark guard comes first and still decides everything: at
            // or past it the module owes the host a collection, so it declines
            // to resume here no matter what the table says.
            //
            // Past the guard it is one indexed read. Note this resolves more
            // than the old chain did: that chain only knew the return sites of
            // in-group calls, while the table knows every re-entry point of the
            // module, so a Cp that lands on one of them now resumes in wasm
            // instead of going out and coming back. Same control flow, fewer
            // crossings.
            Op(new LocalGet(LH));
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32LessThanSigned());
            OpenIf();
            EmitResumeProbe(LCP);
            CloseNested();
            if (_cps) { EmitCpsTransfer((uint)(_parts.Count + 1), _proceedCase); return; }
            Op(new Int32Constant(_proceedCase));
            Op(new LocalSet(LCur));
            EmitContinueReturn();
        }

        /// <summary>A one-argument type test, answered here: deref A0 and
        /// compare its TAG. No heap, no binding, no host -- the whole builtin
        /// is a handful of comparisons, and stepping out to run it cost a
        /// chain exit each time (60% of clpr's exits, 39% of clpfd's).
        ///
        /// <para>The tag sets are the builtins' own (TypeBuiltins). The one
        /// that is easy to get wrong is variable: Ref or ATTVAR, because an
        /// attributed variable has attributes and no value -- and the
        /// libraries that call var/1 hardest are exactly the ones that make
        /// attributed variables.</para></summary>
        /// <param name="load0">Where the argument comes from. Null means X0,
        /// which is where a static call site left it. A meta-called goal
        /// passes a heap load instead, and must: this form hands the
        /// instruction back to the host on the paths it cannot decide, and
        /// the host re-reads the goal out of X0.</param>
        private void EmitInlineTypeTest(WasmTypeTest test, int pc, Action? load0 = null)
        {
            (load0 ?? (() => RegLoad(0)))();
            Op(new LocalSet(LC0));
            Deref();
            TagOfC0();
            Op(new LocalSet(LT0));

            void TagIsOneOf(params Tag[] tags)
            {
                for (int i = 0; i < tags.Length; i++)
                {
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant((int)tags[i]));
                    Op(new Int32Equal());
                    if (i > 0) Op(new Int32Or());
                }
            }

            switch (test)
            {
                case WasmTypeTest.Var: TagIsOneOf(Tag.Ref, Tag.AttVar); break;
                case WasmTypeTest.Nonvar:
                    TagIsOneOf(Tag.Ref, Tag.AttVar);
                    Op(new Int32Constant(0)); Op(new Int32Equal());
                    break;
                case WasmTypeTest.Integer: TagIsOneOf(Tag.Int, Tag.BigInt); break;
                case WasmTypeTest.Float: TagIsOneOf(Tag.Float); break;
                case WasmTypeTest.Number:
                    TagIsOneOf(Tag.Int, Tag.BigInt, Tag.Float, Tag.Rational); break;
                case WasmTypeTest.Atom: TagIsOneOf(Tag.Atom); break;
                case WasmTypeTest.Atomic:
                    TagIsOneOf(Tag.Atom, Tag.Int, Tag.BigInt, Tag.Rational, Tag.Float); break;
                case WasmTypeTest.Compound:
                    TagIsOneOf(Tag.Str, Tag.Lis, Tag.Pstr); break;
                default:
                    throw new WasmCompileException($"type test {test} at {pc}");
            }

            Op(new Int32Constant(0));
            Op(new Int32Equal());
            OpenIf();
            GoFail();
            CloseNested();
        }

        /// <summary>Leaves 1 on the wasm stack when the cell in <paramref
        /// name="cellLocal"/> is a non-empty domain, '$fd_dom'(...), and 0 for
        /// anything else including the empty domain's atom.
        ///
        /// <para>Recognised by the functor's atom, read out of the staged
        /// functor table, because the arity varies with the interval count and
        /// so the functor id does too. The atom travels as a relocatable cell
        /// (the cut's rule: ids are per process, and a baked module outlives
        /// the process that built it), so the id is rebuilt from the table's
        /// packed (atom, arity) word and compared as a cell.</para>
        ///
        /// <para>Checking this is what keeps the forms a speed change: a
        /// domain is an ordinary term over a reserved functor, so anyone can
        /// write one, and answering a call about `f(1)` would be answering a
        /// call that owes a type error.</para></summary>
        private void EmitIsDomainStr(uint cellLocal)
        {
            Op(new LocalGet(cellLocal));
            Op(new Int64Constant(60));
            Op(new Int64ShiftRightUnsigned());
            Op(new Int32WrapInt64());
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32Equal());
            OpenIf(BlockType.Int32);
            {
                // heap[base] is the functor cell; its payload is the id.
                CellLoadDyn(LHeapB, LT0Of(cellLocal));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));                  // functor id

                // functorTable[fid] is (atomId << 32) | arity.
                LoadSlot32(WasmAbi.FunctorTableBase);
                Op(new LocalGet(LT1));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new Int64Constant(32));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int64Constant((long)Tag.Atom << 60));
                Op(new Int64Or());                      // the atom, as a cell
                Op(new Int64Constant(_env.AtomCell(FdDomAtomId)));
                Op(new Int64Equal());
            }
            OpenElse();
            Op(new Int32Constant(0));
            CloseNested();
        }

        /// <summary>The heap index a Str cell points at, parked in LT0 so
        /// CellLoadDyn can index from it.</summary>
        private uint LT0Of(uint cellLocal)
        {
            Op(new LocalGet(cellLocal));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT0));
            return LT0;
        }

        /// <summary>$dom_same/2, by identity and then by contents.
        ///
        /// <para>Identical cells name one domain and settle it at once, which
        /// is the common case: $dom_del hands back the cell it was given when
        /// it removes nothing, and clpfd_narrow asks '$dom_same'(New, Old)
        /// precisely to learn whether anything was removed.</para>
        ///
        /// <para>Two different domains are compared bound for bound, as
        /// cells. That needs no knowledge of what a bound means, so it works
        /// for inf and sup as well as for integers: equal bounds are equal
        /// cells, and a domain is canonical (ascending, disjoint,
        /// non-adjacent), so equal contents and equal arity is equality.
        /// </para>
        ///
        /// <para>Branch depths inside the loop: 0 the loop, 1 $differ,
        /// 2 $slow, 3 $done.</para></summary>
        private void EmitInlineDomSame(int pc, Action emitBuiltinExit,
                                       Action? load0 = null, Action? load1 = null)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            (load0 ?? (() => RegLoad(0)))(); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LDomA));
            (load1 ?? (() => RegLoad(1)))(); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LDomB));

            // One domain, asked about itself.
            Op(new LocalGet(LDomA));
            Op(new LocalGet(LDomB));
            Op(new Int64Equal());
            OpenIf();
            {
                // Still has to be a domain: a reserved functor is a term
                // anyone can write, and f(1) owes a type error.
                EmitIsDomainStr(LDomA);
                OpenIf();
                Op(new Branch(3));                          // -> $done, true
                CloseNested();
                Op(new LocalGet(LDomA));
                Op(new Int64Constant(_env.AtomCell(FdDomEmptyAtomId)));
                Op(new Int64Equal());
                OpenIf();
                Op(new Branch(3));                          // -> $done, true
                CloseNested();
                Op(new Branch(1));                          // -> $slow
            }
            CloseNested();

            // Different cells. Both must be domains for anything to be said,
            // and the empty one is an atom, so "one empty, one not" is a
            // difference this can see.
            EmitIsDomainStr(LDomA);
            Op(new LocalSet(LT2));
            EmitIsDomainStr(LDomB);
            Op(new LocalSet(LT1));

            // Neither a domain nor the empty atom: the host's.
            void NotDomainGoesSlow(uint cell, uint isDom)
            {
                Op(new LocalGet(isDom));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();
                {
                    // Not a structure domain, so it has to be the empty
                    // atom. Inside the if, $slow is one block further out.
                    Op(new LocalGet(cell));
                    Op(new Int64Constant(_env.AtomCell(FdDomEmptyAtomId)));
                    Op(new Int64NotEqual());
                    Op(new BranchIf(1));                    // -> $slow
                }
                CloseNested();
            }
            NotDomainGoesSlow(LDomA, LT2);
            NotDomainGoesSlow(LDomB, LT1);

            // Exactly one of them empty: different, and no walk needed.
            Op(new LocalGet(LT2));
            Op(new LocalGet(LT1));
            Op(new Int32NotEqual());
            OpenIf();
            GoFail();
            CloseNested();

            // Both empty was the identical case above, so both are
            // structures here. Arity first.
            Op(new LocalGet(LDomA));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT0));
            Op(new LocalGet(LDomB));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LDomBase2));

            CellLoadDyn(LHeapB, LT0);
            Op(new LocalSet(LC1));
            CellLoadDyn(LHeapB, LDomBase2);
            Op(new LocalSet(LC2));
            Op(new LocalGet(LC1));
            Op(new LocalGet(LC2));
            Op(new Int64NotEqual());
            OpenIf();
            GoFail();                                       // different functor
            CloseNested();

            // Same functor means the same arity; read it once.
            Op(new LocalGet(LC1));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));
            LoadSlot32(WasmAbi.FunctorTableBase);
            Op(new LocalGet(LT1));
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int64Load());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // arity

            Op(new Int32Constant(1));
            Op(new LocalSet(LT2));                          // argument index

            OpenBlock();                                    // $differ
            OpenLoop();                                     // $cmp
            {
                Op(new LocalGet(LT2));
                Op(new LocalGet(LT1));
                Op(new Int32GreaterThanSigned());
                Op(new BranchIf(3));                        // all equal -> $done

                // Offset 1: the bases point at the functor cell, and the
                // arguments start after it. Loading at the base compares the
                // functors (already equal) and walks off the end one short,
                // so two domains differing only in their last bound would
                // read as equal.
                CellLoadDyn(LHeapB, LT0, 1);
                Op(new LocalSet(LC1));
                CellLoadDyn(LHeapB, LDomBase2, 1);
                Op(new LocalSet(LC2));
                Op(new LocalGet(LC1));
                Op(new LocalGet(LC2));
                Op(new Int64NotEqual());
                Op(new BranchIf(1));                        // -> $differ

                Op(new LocalGet(LT2));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LT2));
                // The bases move with the cursor so CellLoadDyn stays put.
                Op(new LocalGet(LT0));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LT0));
                Op(new LocalGet(LDomBase2));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LDomBase2));
                Op(new Branch(0));                          // -> $cmp
            }
            CloseNested();                                  // $cmp
            CloseNested();                                  // $differ
            GoFail();

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>$dom_empty/1: the empty domain is an atom of its own, so
        /// the test is a cell comparison. A non-empty domain answers false
        /// here rather than stepping aside, which is the half that matters --
        /// clpfd_narrow asks this on the path where the domain did change,
        /// and the answer is almost always no.</summary>
        private void EmitInlineDomEmpty(int pc, Action emitBuiltinExit,
                                        Action? load0 = null)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            (load0 ?? (() => RegLoad(0)))(); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LDomA));

            Op(new LocalGet(LDomA));
            Op(new Int64Constant(_env.AtomCell(FdDomEmptyAtomId)));
            Op(new Int64Equal());
            OpenIf();
            Op(new Branch(2));                              // empty -> $done, true
            CloseNested();

            EmitIsDomainStr(LDomA);
            OpenIf();
            GoFail();                                       // a domain, not empty
            CloseNested();

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>Walks a domain's intervals looking for an integer.
        ///
        /// <para>Emitted inside the $done/$slow pair the forms open, and it
        /// opens two more of its own, so from inside the loop the branch
        /// depths are: 0 the loop, 1 $found, 2 $absent, 3 $slow, 4 $done.
        /// Getting one of those wrong is a jump to the wrong arm, which is a
        /// wrong answer and not a crash, so they are written down.</para>
        ///
        /// <para>Every bound it compares must be an integer. inf and sup are
        /// atoms (ADR-051 D3) and an unbounded domain steps aside instead:
        /// the comparison would have to be three-way, and the domains this
        /// runs on are finite. Measured on queens_fd, no unbounded domain
        /// reaches it.</para>
        ///
        /// <para>The callbacks run outside the loop, where the depths are
        /// different again: in onFound they are 0 $absent, 1 $slow, 2 $done,
        /// and in onAbsent 0 $slow, 1 $done. Counting them as though $found
        /// were still open sends a found value down the absent arm, which
        /// answers the wrong thing and answers it quietly.</para>
        ///
        /// <para>Expects: LT0 the structure's heap index, LT1 its arity,
        /// LDomB the value. Spends LT2 as the cursor and LC1 as scratch
        /// (Deref spends LC1 too, so nothing is derefed inside).</para>
        /// </summary>
        private void EmitDomIntervalScan(Action onFound, Action onAbsent)
        {
            Op(new Int32Constant(0));
            Op(new LocalSet(LT2));                          // cursor

            OpenBlock();                                    // $absent
            OpenBlock();                                    // $found
            OpenLoop();                                     // $probe
            {
                // Past the last bound: not in any interval.
                Op(new LocalGet(LT2));
                Op(new LocalGet(LT1));
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(2));                        // -> $absent

                // lo = heap[base + 1 + i], an integer or this is not ours.
                CellLoadDyn(LHeapB, LT0, 1);
                Op(new LocalSet(LC1));
                Op(new LocalGet(LC1));
                Op(new Int64Constant(60));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int32WrapInt64());
                Op(new Int32Constant((int)Tag.Int));
                Op(new Int32NotEqual());
                Op(new BranchIf(3));                        // -> $slow

                // V < lo: the intervals ascend, so nothing further can hold it.
                Op(new LocalGet(LDomB));
                Op(new LocalGet(LC1));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                EmitSignExtend60();
                Op(new Int64LessThanSigned());
                Op(new BranchIf(2));                        // -> $absent

                // hi = heap[base + 2 + i].
                CellLoadDyn(LHeapB, LT0, 2);
                Op(new LocalSet(LC1));
                Op(new LocalGet(LC1));
                Op(new Int64Constant(60));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int32WrapInt64());
                Op(new Int32Constant((int)Tag.Int));
                Op(new Int32NotEqual());
                Op(new BranchIf(3));                        // -> $slow

                // V <= hi: inside this interval.
                Op(new LocalGet(LDomB));
                Op(new LocalGet(LC1));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                EmitSignExtend60();
                Op(new Int64LessThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $found

                // Next interval: the cursor counts bounds, and the base
                // moves with it so CellLoadDyn's +1/+2 stay put.
                Op(new LocalGet(LT2));
                Op(new Int32Constant(2));
                Op(new Int32Add());
                Op(new LocalSet(LT2));
                Op(new LocalGet(LT0));
                Op(new Int32Constant(2));
                Op(new Int32Add());
                Op(new LocalSet(LT0));
                Op(new Branch(0));                          // -> $probe
            }
            CloseNested();                                  // $probe
            CloseNested();                                  // $found
            onFound();
            CloseNested();                                  // $absent
            onAbsent();
        }

        /// <summary>Sign-extends a 60-bit payload on the stack to i64: an
        /// Int cell keeps its value in the payload, and a negative bound read
        /// as unsigned compares wrong against everything.</summary>
        private void EmitSignExtend60()
        {
            Op(new Int64Constant(4));
            Op(new Int64ShiftLeft());
            Op(new Int64Constant(4));
            Op(new Int64ShiftRightSigned());
        }

        /// <summary>Loads the domain in <paramref name="load"/> and its value
        /// argument, leaving LT0 at the structure, LT1 at the arity and LDomB
        /// at the value. Branches to $slow for anything that is not a
        /// non-empty domain and an integer.</summary>
        private void EmitDomAndIntSetup(Action load, Action loadValue)
        {
            load(); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LDomA));
            EmitIsDomainStr(LDomA);
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            Op(new BranchIf(0));                            // not a domain -> $slow

            loadValue(); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Int));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            EmitSignExtend60();
            Op(new LocalSet(LDomB));                        // the value

            // The structure's heap index, and its arity from the table.
            Op(new LocalGet(LDomA));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT0));
            CellLoadDyn(LHeapB, LT0);
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));
            LoadSlot32(WasmAbi.FunctorTableBase);
            Op(new LocalGet(LT1));
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int64Load());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // arity
        }

        /// <summary>$dom_singleton(+Dom, -V): one interval whose bounds are
        /// the same value. No walk needed, so this only wants the arity and
        /// the first two bounds.
        ///
        /// <para>clpfd_narrow asks it right after $dom_same says the domain
        /// changed, which is why it is worth answering even though the answer
        /// is usually no.</para></summary>
        private void EmitInlineDomSingleton(int pc, Action emitBuiltinExit,
                                            Action? load0 = null, Action? load1 = null)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            (load0 ?? (() => RegLoad(0)))(); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LDomA));

            // The empty domain is no singleton, and saying so needs nothing.
            Op(new LocalGet(LDomA));
            Op(new Int64Constant(_env.AtomCell(FdDomEmptyAtomId)));
            Op(new Int64Equal());
            OpenIf();
            GoFail();
            CloseNested();

            EmitIsDomainStr(LDomA);
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            Op(new BranchIf(0));                            // not a domain -> $slow

            Op(new LocalGet(LDomA));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT0));                          // the structure
            CellLoadDyn(LHeapB, LT0);
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));
            LoadSlot32(WasmAbi.FunctorTableBase);
            Op(new LocalGet(LT1));
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int64Load());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // arity

            // More than one interval: not a singleton.
            Op(new LocalGet(LT1));
            Op(new Int32Constant(2));
            Op(new Int32NotEqual());
            OpenIf();
            GoFail();
            CloseNested();

            CellLoadDyn(LHeapB, LT0, 1);
            Op(new LocalSet(LC1));
            CellLoadDyn(LHeapB, LT0, 2);
            Op(new LocalSet(LC2));

            // Both bounds integers, or this is an unbounded domain and the
            // host's business.
            Op(new LocalGet(LC1));
            Op(new Int64Constant(60));
            Op(new Int64ShiftRightUnsigned());
            Op(new Int32WrapInt64());
            Op(new Int32Constant((int)Tag.Int));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LC2));
            Op(new Int64Constant(60));
            Op(new Int64ShiftRightUnsigned());
            Op(new Int32WrapInt64());
            Op(new Int32Constant((int)Tag.Int));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // -> $slow

            // lo != hi: an interval, not a point.
            Op(new LocalGet(LC1));
            Op(new LocalGet(LC2));
            Op(new Int64NotEqual());
            OpenIf();
            GoFail();
            CloseNested();

            // The bound moves to a local of this form's own before the
            // unification: EmitUnifyTwo derefs its other operand, Deref
            // spends LC1, and the value would be read back as whatever the
            // deref left there. (Measured: the answers changed and clpfd
            // took longer paths, with nothing failing outright.)
            Op(new LocalGet(LC1));
            Op(new LocalSet(LDomB));
            EmitUnifyTwo(load1 ?? (() => RegLoad(1)),
                         () => Op(new LocalGet(LDomB)), pc);
            Op(new Branch(1));                              // -> $done

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>$dom_contains(+Dom, +V): the walk, and nothing else.
        /// </summary>
        private void EmitInlineDomContains(int pc, Action emitBuiltinExit,
                                           Action? load0 = null, Action? load1 = null)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            EmitDomAndIntSetup(load0 ?? (() => RegLoad(0)),
                               load1 ?? (() => RegLoad(1)));
            EmitDomIntervalScan(
                onFound: () => Op(new Branch(2)),           // -> $done, true
                onAbsent: GoFail);
            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>Writes the rebuilt domain and unifies it. The functor is
        /// in LC0, the resulting arity in LDomI, and the source is LDomBase2
        /// (the structure) with LT2 the offset of the low bound of the
        /// interval being changed.
        ///
        /// <para>Three spans: the bounds before the interval, what replaces
        /// it (nothing when it disappears, four bounds when it splits), and
        /// the bounds after. Written in that order into fresh heap.</para>
        /// </summary>
        private void EmitDomRebuildBody(int pc, int deltaIntervals, Action? load2)
        {
            // Room for the functor and every bound, before anything is
            // written. The count is a run-time value, so this is the dynamic
            // form of EmitHeapGuard.
            Op(new LocalGet(LH));
            Op(new LocalGet(LDomI));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            EmitDeopt(pc, 19);
            CloseNested();

            Op(new LocalGet(LH));
            Op(new LocalSet(LT0Alt));                       // the new structure

            CellStoreDyn(LHeapB, LH, 0, () => Op(new LocalGet(LC0)));
            Op(new LocalGet(LH));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LH));

            // The bounds before the interval: source indices 1 .. LT2.
            Op(new Int32Constant(1));
            Op(new LocalSet(LDomJ));
            OpenBlock();
            OpenLoop();
            {
                Op(new LocalGet(LDomJ));
                Op(new LocalGet(LT2));
                Op(new Int32GreaterThanSigned());
                Op(new BranchIf(1));
                EmitCopyBound();
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();

            if (deltaIntervals > 0)
            {
                // lo, V - 1, V + 1, hi.
                EmitStoreBound(() => Op(new LocalGet(LC1)));
                EmitStoreBound(() =>
                {
                    Op(new LocalGet(LDomB));
                    Op(new Int64Constant(1));
                    Op(new Int64Subtract());
                    EmitIntCellFromI64();
                });
                EmitStoreBound(() =>
                {
                    Op(new LocalGet(LDomB));
                    Op(new Int64Constant(1));
                    Op(new Int64Add());
                    EmitIntCellFromI64();
                });
                EmitStoreBound(() => Op(new LocalGet(LC2)));
            }

            // The bounds after it: source indices LT2 + 3 .. arity.
            Op(new LocalGet(LT2));
            Op(new Int32Constant(3));
            Op(new Int32Add());
            Op(new LocalSet(LDomJ));
            OpenBlock();
            OpenLoop();
            {
                Op(new LocalGet(LDomJ));
                Op(new LocalGet(LT1));
                Op(new Int32GreaterThanSigned());
                Op(new BranchIf(1));
                EmitCopyBound();
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();

            EmitUnifyTwo(load2 ?? (() => RegLoad(2)), () =>
            {
                Op(new LocalGet(LT0Alt));
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Constant((long)Tag.Str << 60));
                Op(new Int64Or());
            }, pc);
        }

        /// <summary>heap[LH++] = heap[LDomBase2 + LDomJ++], the copy step both
        /// spans share.</summary>
        private void EmitCopyBound()
        {
            Op(new LocalGet(LHeapB));
            Op(new LocalGet(LDomBase2));
            Op(new LocalGet(LDomJ));
            Op(new Int32Add());
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int64Load());
            Op(new LocalSet(LC0));
            CellStoreDyn(LHeapB, LH, 0, () => Op(new LocalGet(LC0)));
            Op(new LocalGet(LH));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LH));
            Op(new LocalGet(LDomJ));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LDomJ));
        }

        /// <summary>heap[LH++] = the cell the callback pushes.</summary>
        private void EmitStoreBound(Action cell)
        {
            CellStoreDyn(LHeapB, LH, 0, cell);
            Op(new LocalGet(LH));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LH));
        }

        /// <summary>An i64 value on the stack becomes an Int cell.</summary>
        private void EmitIntCellFromI64()
        {
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int64Constant((long)Tag.Int << 60));
            Op(new Int64Or());
        }

        /// <summary>Rebuilds a domain whose interval count changed, and
        /// unifies it with the output argument.
        ///
        /// <para><paramref name="deltaIntervals"/> is -1 when the interval
        /// held only the value being removed and disappears, and +1 when the
        /// value is strictly inside and splits it. The functor comes from the
        /// table the host stages, indexed by the resulting count, because
        /// interning one is not something a module can do. A count the table
        /// does not reach reads as zero and exits to the host, which is the
        /// same answer it gave before the table existed.</para>
        ///
        /// <para>Expects the scan's state: LT0 at the pair holding the value,
        /// LT2 the offset of its low bound, LT1 the arity, LDomB the value,
        /// LDomBase2 walked to the pair as well, LC1 and LC2 the two bounds.
        /// Emitted inside the found arm, where $slow is one block out.</para>
        /// </summary>
        private void EmitDomRebuild(int pc, int deltaIntervals, Action? load2)
        {
            // The resulting arity, and the functor for it.
            Op(new LocalGet(LT1));
            Op(new Int32Constant(2 * deltaIntervals));
            Op(new Int32Add());
            Op(new LocalSet(LDomI));                        // new arity

            // An empty result is the empty atom, not a zero-arity structure.
            Op(new LocalGet(LDomI));
            Op(new Int32Constant(0));
            Op(new Int32LessThanOrEqualSigned());
            OpenIf();
            {
                EmitUnifyTwo(load2 ?? (() => RegLoad(2)),
                             () => Op(new Int64Constant(
                                 _env.AtomCell(FdDomEmptyAtomId))), pc);
            }
            OpenElse();
            {
                // functorCells[newArity / 2], zero when the table stops short.
                LoadSlot32(WasmAbi.FdDomFunctorBase);
                Op(new LocalSet(LT0Alt));
                Op(new LocalGet(LDomI));
                Op(new Int32Constant(1));
                Op(new Int32ShiftRightSigned());
                Op(new LocalSet(LDomJ));                    // interval count
                Op(new LocalGet(LDomJ));
                LoadSlot32(WasmAbi.FdDomFunctorLength);
                Op(new Int32GreaterThanOrEqualSigned());
                // Depths here: 0 this else, 1 the found arm's if, 2 $absent,
                // 3 $slow, 4 $done. Landing on $absent instead would unify
                // the output with the domain that came in, which is a wrong
                // answer and not a slower one.
                Op(new BranchIf(3));                        // past it -> $slow

                Op(new LocalGet(LT0Alt));
                Op(new LocalGet(LDomJ));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new LocalSet(LC0));                      // the functor cell
                Op(new LocalGet(LC0));
                Op(new Int64Constant(0));
                Op(new Int64Equal());
                Op(new BranchIf(3));                        // unfilled -> $slow

                EmitDomRebuildBody(pc, deltaIntervals, load2);
            }
            CloseNested();
        }

        /// <summary>$dom_del(+Dom, +V, -Out), answered in the module when it
        /// can be.
        ///
        /// <para>The value is not there: Out is the domain that came in, the
        /// same cell, no allocation. Most removals are this, because clpfd
        /// posts a disequality by removing a value and asking whether the
        /// domain changed, and by the time a propagator re-fires the value is
        /// usually gone already. Measured on queens_fd(7), 7,581 of
        /// 8,807.</para>
        ///
        /// <para>The value is a bound of an interval wider than one: the
        /// interval narrows, the interval count does not change, and the
        /// rebuilt domain reuses the functor that is already on the heap.
        /// That is the largest of the removals that do remove (503 of 1,226
        /// on queens_fd(7), 63% on send+more=money).</para>
        ///
        /// <para>The value splits an interval or empties one: the count
        /// changes, so the functor changes, and the module cannot intern a
        /// functor. Those step aside.</para></summary>
        private void EmitInlineDomDel(int pc, Action emitBuiltinExit,
                                      Action? load0 = null, Action? load1 = null,
                                      Action? load2 = null)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            EmitDomAndIntSetup(load0 ?? (() => RegLoad(0)),
                               load1 ?? (() => RegLoad(1)));

            // The scan moves LT0 along, so the structure's own index is kept
            // here for the copy.
            Op(new LocalGet(LT0));
            Op(new LocalSet(LDomBase2));

            EmitDomIntervalScan(
                onFound: () =>
                {
                    // The interval that holds it. LT0 points at its pair and
                    // LT2 is the offset of its low bound among the bounds.
                    CellLoadDyn(LHeapB, LT0, 1);
                    Op(new LocalSet(LC1));                  // lo cell
                    CellLoadDyn(LHeapB, LT0, 2);
                    Op(new LocalSet(LC2));                  // hi cell

                    // Three shapes, and which one decides the interval
                    // count of the result: a one-value interval disappears
                    // (count - 1), a value strictly inside splits it
                    // (count + 1), and a value at a bound narrows it (count
                    // unchanged). Only the last reuses the functor on the
                    // heap; the other two look theirs up by count.
                    Op(new LocalGet(LC1));
                    Op(new LocalGet(LC2));
                    Op(new Int64Equal());
                    OpenIf();
                    {
                        EmitDomRebuild(pc, -1, load2);
                        Op(new Branch(3));                  // -> $done
                    }
                    CloseNested();

                    Op(new LocalGet(LDomB));
                    Op(new LocalGet(LC1));
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    EmitSignExtend60();
                    Op(new Int64NotEqual());
                    Op(new LocalGet(LDomB));
                    Op(new LocalGet(LC2));
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    EmitSignExtend60();
                    Op(new Int64NotEqual());
                    Op(new Int32And());
                    OpenIf();
                    {
                        EmitDomRebuild(pc, +1, load2);
                        Op(new Branch(3));                  // -> $done
                    }
                    CloseNested();

                    // A bound moves in. Room for the functor and the bounds,
                    // checked before anything is written: the count is a
                    // runtime value, so this is the dynamic form of the
                    // guard EmitHeapGuard does for a constant.
                    Op(new LocalGet(LH));
                    Op(new LocalGet(LT1));
                    Op(new Int32Add());
                    LoadSlot32(WasmAbi.HeapWatermark);
                    Op(new Int32GreaterThanOrEqualSigned());
                    OpenIf();
                    EmitDeopt(pc, 19);
                    CloseNested();

                    // Copy the structure whole, functor included, and then
                    // correct the one bound. Simpler than copying around the
                    // hole, and the same number of stores.
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LDomI));
                    OpenBlock();                            // $copied
                    OpenLoop();                             // $copy
                    {
                        Op(new LocalGet(LDomI));
                        Op(new LocalGet(LT1));
                        Op(new Int32GreaterThanSigned());
                        Op(new BranchIf(1));                // -> $copied

                        CellLoadDyn(LHeapB, LDomBase2);
                        Op(new LocalSet(LC0));
                        CellStoreDyn(LHeapB, LH, 0, () => Op(new LocalGet(LC0)));

                        Op(new LocalGet(LDomBase2));
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new LocalSet(LDomBase2));
                        Op(new LocalGet(LH));
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new LocalSet(LH));
                        Op(new LocalGet(LDomI));
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new LocalSet(LDomI));
                        Op(new Branch(0));                  // -> $copy
                    }
                    CloseNested();                          // $copy
                    CloseNested();                          // $copied

                    // LH now points past the copy; the structure starts
                    // arity + 1 cells back.
                    Op(new LocalGet(LH));
                    Op(new LocalGet(LT1));
                    Op(new Int32Subtract());
                    Op(new Int32Constant(1));
                    Op(new Int32Subtract());
                    Op(new LocalSet(LDomI));                // the new structure

                    // V == lo: the low bound becomes V + 1. Otherwise V == hi
                    // and the high bound becomes V - 1.
                    Op(new LocalGet(LDomB));
                    Op(new LocalGet(LC1));
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    EmitSignExtend60();
                    Op(new Int64Equal());
                    OpenIf();
                    {
                        Op(new LocalGet(LT2));
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new LocalGet(LDomI));
                        Op(new Int32Add());
                        Op(new LocalSet(LDa));
                        CellStoreDyn(LHeapB, LDa, 0, () =>
                        {
                            Op(new LocalGet(LDomB));
                            Op(new Int64Constant(1));
                            Op(new Int64Add());
                            Op(new Int64Constant(Cell.PayloadMask));
                            Op(new Int64And());
                            Op(new Int64Constant((long)Tag.Int << 60));
                            Op(new Int64Or());
                        });
                    }
                    OpenElse();
                    {
                        Op(new LocalGet(LT2));
                        Op(new Int32Constant(2));
                        Op(new Int32Add());
                        Op(new LocalGet(LDomI));
                        Op(new Int32Add());
                        Op(new LocalSet(LDa));
                        CellStoreDyn(LHeapB, LDa, 0, () =>
                        {
                            Op(new LocalGet(LDomB));
                            Op(new Int64Constant(1));
                            Op(new Int64Subtract());
                            Op(new Int64Constant(Cell.PayloadMask));
                            Op(new Int64And());
                            Op(new Int64Constant((long)Tag.Int << 60));
                            Op(new Int64Or());
                        });
                    }
                    CloseNested();

                    EmitUnifyTwo(load2 ?? (() => RegLoad(2)), () =>
                    {
                        Op(new LocalGet(LDomI));
                        Op(new Int64ExtendInt32Unsigned());
                        Op(new Int64Constant((long)Tag.Str << 60));
                        Op(new Int64Or());
                    }, pc);
                    Op(new Branch(2));                      // -> $done
                },
                onAbsent: () =>
                {
                    // Out is the domain that came in, cell for cell.
                    EmitUnifyTwo(load2 ?? (() => RegLoad(2)),
                                 () => Op(new LocalGet(LDomA)), pc);
                    Op(new Branch(1));                      // -> $done
                });
            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        private bool EmitCall(Instr ins)
        {
            if (!_callee.TryGetValue(ins.Pc, out int callee))
                throw new WasmCompileException($"call at {ins.Pc} has no call site");
            if (_env.TryGetBuiltin(callee, out int builtinId))
            {
                EmitWakeTestBeforeBuiltin(builtinId, ins);
                if (_env.IsInlineUnify(builtinId))
                {
                    EmitInlineUnify(ins.Pc);
                    return false;               // falls through to the next goal
                }
                if (_env.TryGetInlineTypeTest(builtinId, out var typeTest))
                {
                    EmitInlineTypeTest(typeTest, ins.Pc);
                    return false;               // falls through to the next goal
                }
                if (_env.IsInlineFunctor(builtinId))
                {
                    EmitInlineFunctor(ins.Pc);
                    return false;               // falls through to the next goal
                }
                if (_env.IsInlineTrivial(builtinId, out bool callOk))
                {
                    EmitFlagsCheck(ins.Pc);
                    if (!callOk) GoFail();
                    return false;               // true/0: on to the next goal
                }
                if (TryEmitWakeSupport(builtinId, ins.Pc,
                        () => EmitBuiltinRequest(builtinId, 0, ins.Pc + 9, ins.Pc)))
                    return false;
                if (_env.IsInlineArg(builtinId))
                {
                    EmitInlineArg(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;
                }
                if (_env.IsInlineAttrListWrite(builtinId, out bool awDel1))
                {
                    EmitInlineGetAttr(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    }, missIsFailure: false, onValue: () => EmitInlineAttrListWrite(ins.Pc, awDel1));
                    return false;
                }
                if (_env.IsInlineGround(builtinId))
                {
                    EmitInlineGround(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;
                }
                if (_env.IsInlineAcyclic(builtinId))
                {
                    EmitInlineWalk(AcyclicIndex, ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;
                }
                if (_env.IsInlineSort(builtinId))
                {
                    EmitInlineSort(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;
                }
                if (_env.IsInlineUniv(builtinId))
                {
                    EmitInlineUniv(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;
                }
                if (_env.IsInlineGetFromAttrList(builtinId))
                {
                    EmitInlineGetAttr(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    }, onValue: () => EmitAttrListWalk(ins.Pc));
                    return false;
                }
                if (_env.IsInlineGetAttr(builtinId))
                {
                    EmitInlineGetAttr(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;
                }
                if (_env.IsInlineDomSame(builtinId))
                {
                    EmitInlineDomSame(ins.Pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;
                }
                if (_env.IsInlineCompare(builtinId, out bool cNeg))
                {
                    EmitInlineCompare(ins.Pc, cNeg, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreSlot64(WasmAbi.Cursor,
                            () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    return false;               // falls through to the next goal
                }
                // The builtin runs on the host: leave its id and the return
                // cursor in the mailbox and step out (env trimming skipped;
                // a CP the builtin pushes just sits a little higher).
                EmitFlagsCheck(ins.Pc);
                StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                StoreSlot64(WasmAbi.Cursor,
                    () => Op(new Int64Constant(_env.EncodeAddress(ins.Pc + 9))));
                EmitReturn(WasmVerdict.BuiltinRequest);
                return true;
            }
            // A wakeup resumes by dispatching the callee, with CP already the
            // marker of our return cursor.
            EmitWakePoint(ins.Pc, FunctorTable.Lookup(callee).Arity, () => _env.EncodeCallTarget(callee), () =>
            {
                StoreSlotFromI32Local(WasmAbi.CutBarrier, LB);
                Op(new Int32Constant(_env.EncodeReturnMarker(SelfFid(ins), ins.Pc + 9)));
                Op(new LocalSet(LCP));
            });
            // Env trimming is skipped: frames sit a little higher, results
            // are unaffected. CP becomes the marker that re-enters us at the
            // return cursor. The callee enters a new procedure: refresh its
            // cut barrier (the interpreter's SetB0(B) before every call).
            StoreSlotFromI32Local(WasmAbi.CutBarrier, LB);
            Op(new Int32Constant(_env.EncodeReturnMarker(SelfFid(ins), ins.Pc + 9)));
            Op(new LocalSet(LCP));
            if (InGroup(SelfFid(ins), callee, out int calleeEntry))
            {
                // In-group non-tail call: jump straight to the entry; the
                // proceed will match the Cp marker just staged and jump back
                // to our resume cursor -- no host round-trip. The watermark
                // guard gives the interpreter its GC boundary exactly where
                // the marker path would have taken it. The jump never reaches
                // code the table has left behind: when a member leaves its
                // module (eviction, takeover) the registry evicts its baked
                // callers with it (WasmModuleRegistry), so this member is
                // gone before the callee is.
                Op(new LocalGet(LH));
                LoadSlot32(WasmAbi.HeapWatermark);
                Op(new Int32GreaterThanOrEqualSigned());
                OpenIf();
                EmitDeopt(ins.Pc, 19);
                CloseNested();
                GoTo(calleeEntry);
                return true;
            }
            // Not in this module. Try to reach it through the table before
            // giving up to the host: EncodeCallTarget is marker(callee, 0),
            // which is exactly the callee's fresh-entry row.
            EmitForeignCallOrExit(callee, ins.Pc, ins.Pc + 9);
            return true;
        }

        /// <summary>ADR-054, fact tables amendment: a callee with no module
        /// may be a dynamic predicate the host holds a table of. Its call is
        /// answered by the function of the world's fact module
        /// (WasmAbi.FactsModule) from the table's first row for it, with a
        /// choice point when it has another; what the table does not take
        /// falls through, to the exit. A wake point comes before every call,
        /// so no goal is pending here (ADR-049).</summary>
        private void EmitFactCall(int marker, int returnAddr)
        {
            Op(new LocalGet(0));
            Op(new Int32Constant(marker));
            Op(new LocalGet(LCur));
            for (uint l = LHeapB; l <= LCP; l++) Op(new LocalGet(l));
            LoadSlot32(WasmAbi.FactsModule);
            Op(new Int32Constant(WasmAbi.FactsCallFunction));
            Op(new Int32Add());
            Op(new CallIndirect(3));
            Op(new LocalSet(LT0));
            Op(new LocalGet(LT0));
            Op(new Int32Constant(0));
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            {
                // 1 answered, 2 failed after a binding: both left in the
                // mailbox what the helper moved, the trail's top and the
                // choice point's registers. 0 failed and moved nothing.
                Op(new LocalGet(LT0));
                OpenIf();
                LoadSlot32(WasmAbi.TrailTop); Op(new LocalSet(LTR));
                LoadSlot32(WasmAbi.ChoiceTop); Op(new LocalSet(LB));
                LoadSlot32(WasmAbi.StackTop); Op(new LocalSet(LST));
                LoadSlot32(WasmAbi.HeapBacktrack); Op(new LocalSet(LHB));
                LoadSlot32(WasmAbi.HeapTop); Op(new LocalSet(LH));
                CloseNested();
                Op(new LocalGet(LT0));
                Op(new Int32Constant(1));
                Op(new Int32NotEqual());
                OpenIf();
                GoFail();
                CloseNested();
                if (returnAddr >= 0) GoTo(returnAddr);
                else EmitProceedReturn();
            }
            CloseNested();
        }

        // What the fact helper and the resolver's fact retry keep in locals,
        // borrowed from banks neither uses otherwise.
        private const uint LFDesc = LAtSlot, LFArity = LAtVal, LFI = LMetaBase, LFBound = LMetaGuard,
                           LFBest = LMetaArity, LFChain = LGoalBase, LFNext = LDomI, LFFirst = LDomJ,
                           LFRow = LKT, LFCells = LKH, LFSlot = LKBar, LFMask = LKEB, LFDied = LKFloor,
                           LFArg = LKER, LFLimit = LKEW, LFFrame = LKBR, LFMarker = LKBW, LFResult = LKETop;
        private const uint LFView = LAtKey;                 // i64
        // The call's next row among those with no key in the argument its
        // rows are followed by, and where each of them names its next.
        private const uint LFWild = LKPB, LFWildNext = LKStop;
        // Whether the call compares no string and unifies none with a
        // second term: each argument an atom, an integer, or an unbound
        // variable no other argument is. Such a call reads a row with a
        // string, of which each variable takes a copy and no more is asked.
        private const uint LFSimple = LKPE;
        // A row copied whole, where an argument's term is not a block of its
        // own: one past where its image starts, zero for another row and
        // negative once the copy is made; and what moved that copy.
        private const uint LFWhole = LKPB0, LFDelta = LKPE0;

        private void FGet(uint l) => Op(new LocalGet(l));
        private void FSet(uint l) => Op(new LocalSet(l));
        private void FConst(int v) => Op(new Int32Constant(v));
        private void FField(uint at, int offset) { FGet(at); Op(new Int32Load { Offset = (uint)offset }); }
        // base + index * size, the address of an element.
        private void FElement(Action @base, uint index, int shift)
        {
            @base(); FGet(index); FConst(shift); Op(new Int32ShiftLeft()); Op(new Int32Add());
        }
        private void FBump(uint l) { FGet(l); FConst(1); Op(new Int32Add()); FSet(l); }
        private void FBranch(int opened) => Op(new Branch((uint)(_extraDepth - opened - 1)));
        private void FBranchIf(int opened) => Op(new BranchIf((uint)(_extraDepth - opened - 1)));
        private void FTally(int counter) => StoreSlot64(counter, () =>
        {
            LoadSlot64(counter);
            Op(new Int64Constant(1));
            Op(new Int64Add());
        });
        // The i32 a choice point's cell holds, `cell` cells past `at`.
        private void FCell(uint at, int cell)
        {
            FGet(at); Op(new Int64Load { Offset = (uint)(cell * 8) }); Op(new Int32WrapInt64());
        }
        private void FCellStore(uint at, int cell, Action value)
        {
            FGet(at); RawInt(value); Op(new Int64Store { Offset = (uint)(cell * 8) });
        }

        /// <summary>LFDesc = the descriptor of the table the directory holds
        /// for the call marker in LFMarker; branches to
        /// <paramref name="none"/> when it holds none.</summary>
        private void EmitFactFind(int none)
        {
            LoadSlot32(WasmAbi.FactDirBase);
            Op(new Int32EqualZero());
            FBranchIf(none);
            LoadSlot32(WasmAbi.FactDirMask); FSet(LFMask);
            // FactTableImage.Slot
            FGet(LFMarker); FConst(unchecked((int)2654435761u)); Op(new Int32Multiply()); FSet(LFSlot);
            FGet(LFSlot); FGet(LFSlot); FConst(15); Op(new Int32ShiftRightUnsigned()); Op(new Int32ExclusiveOr());
            FGet(LFMask); Op(new Int32And()); FSet(LFSlot);
            int rows = _extraDepth; OpenLoop();
            {
                FElement(() => LoadSlot32(WasmAbi.FactDirBase), LFSlot, 3); FSet(LT1);
                FField(LT1, 0); FSet(LT0);
                FGet(LT0); Op(new Int32EqualZero());
                FBranchIf(none);
                FGet(LT0); FGet(LFMarker); Op(new Int32NotEqual());
                OpenIf();
                FGet(LFSlot); FConst(1); Op(new Int32Add()); FGet(LFMask); Op(new Int32And()); FSet(LFSlot);
                FBranch(rows);
                CloseNested();
            }
            CloseNested();
            FField(LT1, 4); FSet(LFDesc);
        }

        /// <summary>LFRow = the next row from LFChain on, along LFNext, that
        /// the call sees and whose cells are the registers' in the arguments
        /// of LFBound, -1 for none; LFChain is left past it. A row is seen
        /// when it is live at LFView and, with <paramref name="limited"/>,
        /// below LFLimit.</summary>
        private void EmitFactNextRow(bool limited)
        {
            int found = _extraDepth; OpenBlock();
            int walk = _extraDepth; OpenLoop();
            {
                FGet(LFChain); FSet(LFRow);
                FGet(LFRow); FConst(0); Op(new Int32LessThanSigned());
                FBranchIf(found);
                FElement(() => FGet(LFNext), LFRow, 2); Op(new Int32Load()); FSet(LFChain);
                FElement(() => FGet(LFDied), LFRow, 3); Op(new Int64Load()); FGet(LFView);
                Op(new Int64LessThanOrEqualSigned());
                FBranchIf(walk);
                if (limited)
                {
                    FGet(LFRow); FGet(LFLimit); Op(new Int32GreaterThanOrEqualSigned());
                    FBranchIf(walk);
                }
                FField(LFDesc, WasmAbi.FactCells);
                FGet(LFRow); FGet(LFArity); Op(new Int32Multiply()); FConst(3); Op(new Int32ShiftLeft());
                Op(new Int32Add()); FSet(LFCells);
                FConst(0); FSet(LFI);
                int other = _extraDepth; OpenBlock();
                int arguments = _extraDepth; OpenLoop();
                {
                    FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                    FBranchIf(found);
                    FGet(LFBound); FGet(LFI); Op(new Int32ShiftRightUnsigned()); FConst(1); Op(new Int32And());
                    OpenIf();
                    FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                    FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load());
                    Op(new Int64NotEqual());
                    FBranchIf(other);
                    CloseNested();
                    FBump(LFI);
                    FBranch(arguments);
                }
                CloseNested();
                CloseNested();
                FBranch(walk);
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>The arguments the call left unbound take the cells of
        /// row LFFirst. LFResult = 1, or 2 when a variable the call has
        /// twice took one cell and met another.</summary>
        private void EmitFactUnifyRow()
        {
            FField(LFDesc, WasmAbi.FactCells);
            FGet(LFFirst); FGet(LFArity); Op(new Int32Multiply()); FConst(3); Op(new Int32ShiftLeft());
            Op(new Int32Add()); FSet(LFCells);
            FConst(1); FSet(LFResult);
            FConst(0); FSet(LFI);
            int unified = _extraDepth; OpenBlock();
            int unify = _extraDepth; OpenLoop();
            {
                FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                FBranchIf(unified);
                FGet(LFBound); FGet(LFI); Op(new Int32ShiftRightUnsigned()); FConst(1); Op(new Int32And());
                Op(new Int32EqualZero());
                OpenIf();
                {
                    FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load()); FSet(LC0);
                    Deref();
                    TagOfC0();
                    OpenIf();
                    {
                        // Bound by an argument before it: one variable twice in the call.
                        FGet(LC0);
                        FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                        Op(new Int64NotEqual());
                        OpenIf();
                        FConst(2); FSet(LFResult);
                        FBranch(unified);
                        CloseNested();
                    }
                    OpenElse();
                    {
                        FGet(LDa); FGet(LHB); Op(new Int32LessThanSigned());
                        OpenIf();
                        FElement(() => FGet(LTrailB), LTR, 2); FGet(LDa); Op(new Int32Store());
                        FBump(LTR);
                        CloseNested();
                        CellStoreDyn(LHeapB, LDa, 0, () =>
                        {
                            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                        });
                    }
                    CloseNested();
                }
                CloseNested();
                FBump(LFI);
                FBranch(unify);
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>LFRow = the call's next row from LFChain on, by the cells
        /// of a table of atoms and integers or by the terms of another
        /// (<see cref="_factTerms"/>). Branches to <paramref name="leave"/>,
        /// nothing moved, when a term of the call is one the host compares.</summary>
        private void EmitFactNext(bool limited, int leave)
        {
            if (_factTerms) EmitFactNextRowTerms(limited, leave);
            else EmitFactNextRow(limited);
        }

        /// <summary>Row LFFirst unified with the arguments the call left
        /// unbound, from the cells of a table of atoms and integers or from
        /// the terms of another. LFResult = 1, or 2.</summary>
        private void EmitFactUnify()
        {
            if (_factTerms) EmitFactUnifyTerms();
            else EmitFactUnifyRow();
        }

        /// <summary>The key in LC1 looked up in the hash of argument LFI, by
        /// the whole term or, with <paramref name="byFunctor"/>, by the
        /// functor alone. Its rows are the candidates when no key before it
        /// has fewer: LFChain, LFNext, LFBest and LFArg. Branches to
        /// <paramref name="slow"/> when the host has not built that hash, to
        /// <paramref name="fail"/> when it holds no row under the key.</summary>
        private void EmitFactKey(int slow, int fail, int kind)
        {
            int at = WasmAbi.FactArgs + kind * WasmAbi.FactArgFunctors;
            FGet(LFDesc); FGet(LFI); FConst(WasmAbi.FactArgBytes); Op(new Int32Multiply()); Op(new Int32Add());
            FSet(LT0);
            FField(LT0, at + WasmAbi.FactArgKeys); Op(new Int32EqualZero());
            FBranchIf(slow);
            FField(LT0, at + WasmAbi.FactArgMask); FSet(LFMask);
            // ArgHash.Find
            FGet(LC1); Op(new Int64Constant(unchecked((long)11400714819323198485UL))); Op(new Int64Multiply());
            FField(LT0, at + WasmAbi.FactArgShift); Op(new Int64ExtendInt32Unsigned());
            Op(new Int64ShiftRightUnsigned()); Op(new Int32WrapInt64()); FSet(LFSlot);
            // In a table with a row no module reads, the rows with no key
            // in the argument are candidates too: a key the hash has no row
            // under is not the end of it.
            int looked = _extraDepth;
            if (_factMixed) OpenBlock();
            int find = _extraDepth; OpenLoop();
            {
                FElement(() => FField(LT0, at + WasmAbi.FactArgHead), LFSlot, 2);
                Op(new Int32Load()); FSet(LT1);
                FGet(LT1); FConst(0); Op(new Int32LessThanSigned());
                FBranchIf(_factMixed ? looked : fail);
                FElement(() => FField(LT0, at + WasmAbi.FactArgKeys), LFSlot, 3);
                Op(new Int64Load()); FGet(LC1); Op(new Int64NotEqual());
                OpenIf();
                FGet(LFSlot); FConst(1); Op(new Int32Add()); FGet(LFMask); Op(new Int32And()); FSet(LFSlot);
                FBranch(find);
                CloseNested();
            }
            CloseNested();
            if (_factMixed)
            {
                CloseNested();
                FField(LT0, at + WasmAbi.FactArgWildCount); FSet(LFRow);
                FGet(LT1); FConst(0); Op(new Int32GreaterThanOrEqualSigned());
                OpenIf();
                FElement(() => FField(LT0, at + WasmAbi.FactArgRows), LFSlot, 2);
                Op(new Int32Load()); FGet(LFRow); Op(new Int32Add()); FSet(LFRow);
                CloseNested();
                FGet(LFRow); Op(new Int32EqualZero());
                FBranchIf(fail);
            }
            else
            {
                FElement(() => FField(LT0, at + WasmAbi.FactArgRows), LFSlot, 2);
                Op(new Int32Load()); FSet(LFRow);
            }
            FGet(LFRow); FGet(LFBest); Op(new Int32LessThanSigned());
            OpenIf();
            FGet(LFRow); FSet(LFBest);
            FGet(LT1); FSet(LFChain);
            FField(LT0, at + WasmAbi.FactArgNext); FSet(LFNext);
            if (_factMixed)
            {
                FField(LT0, at + WasmAbi.FactArgWildHead); FSet(LFWild);
                FField(LT0, at + WasmAbi.FactArgWildNext); FSet(LFWildNext);
            }
            FGet(LFI);
            if (kind != 0) { FConst(kind * WasmAbi.FactCursorByFunctor); Op(new Int32Or()); }
            FSet(LFArg);
            CloseNested();
        }

        // The term a row has in an argument compared with the call's, binding
        // nothing: the row's value and the call's cell are on the stack.
        private void EmitFactMatch()
        {
            Op(new LocalGet(0));
            Op(new WebAssembly.Instructions.Call(UseHelper(MatchIndex)));
        }

        // Where the match function reads the table's terms.
        private void EmitFactTermsAt()
            => StoreSlot64(WasmAbi.FactTermsAt, () =>
            {
                FField(LFDesc, WasmAbi.FactTerms);
                Op(new Int64ExtendInt32Unsigned());
            });

        /// <summary>EmitFactNextRow for a table with terms: a row is the
        /// call's when, in each argument the call came bound in, its cell is
        /// the call's or its term may unify with the call's (the host's
        /// MayMatch, in the module's match function). The registers hold the
        /// bound arguments dereferenced, so a REF there is a variable.</summary>
        private void EmitFactNextRowTerms(bool limited, int leave)
        {
            EmitFactTermsAt();
            int found = _extraDepth; OpenBlock();
            int walk = _extraDepth; OpenLoop();
            {
                if (!_factMixed)
                {
                    FGet(LFChain); FSet(LFRow);
                    FGet(LFRow); FConst(0); Op(new Int32LessThanSigned());
                    FBranchIf(found);
                    FElement(() => FGet(LFNext), LFRow, 2); Op(new Int32Load()); FSet(LFChain);
                }
                else
                {
                // The earlier in clause order of the next row under the
                // key and the next with no key (FactRowTable.NextCandidate).
                FConst(0); FSet(LT1);
                FGet(LFWild); FConst(0); Op(new Int32GreaterThanOrEqualSigned());
                OpenIf();
                {
                    FGet(LFChain); FConst(0); Op(new Int32LessThanSigned());
                    OpenIf();
                    FConst(1); FSet(LT1);
                    OpenElse();
                    FElement(() => FField(LFDesc, WasmAbi.FactSeq), LFWild, 3); Op(new Int64Load());
                    FElement(() => FField(LFDesc, WasmAbi.FactSeq), LFChain, 3); Op(new Int64Load());
                    Op(new Int64LessThanSigned()); FSet(LT1);
                    CloseNested();
                }
                CloseNested();
                FGet(LT1);
                OpenIf();
                {
                    FGet(LFWild); FSet(LFRow);
                    FElement(() => FGet(LFWildNext), LFRow, 2); Op(new Int32Load()); FSet(LFWild);
                }
                OpenElse();
                {
                    FGet(LFChain); FSet(LFRow);
                    FGet(LFRow); FConst(0); Op(new Int32LessThanSigned());
                    FBranchIf(found);
                    FElement(() => FGet(LFNext), LFRow, 2); Op(new Int32Load()); FSet(LFChain);
                }
                CloseNested();
                }
                FElement(() => FGet(LFDied), LFRow, 3); Op(new Int64Load()); FGet(LFView);
                Op(new Int64LessThanOrEqualSigned());
                FBranchIf(walk);
                if (limited)
                {
                    FGet(LFRow); FGet(LFLimit); Op(new Int32GreaterThanOrEqualSigned());
                    FBranchIf(walk);
                }
                if (_factMixed)
                {
                // A row that is the host's is a candidate by its keys, which
                // the host tests the rest of: one whose atom or integer is
                // another than the call's is none (zero is no key).
                EmitFactIsHosts(LFRow);
                OpenIf();
                {
                    FField(LFDesc, WasmAbi.FactCells);
                    FGet(LFRow); FGet(LFArity); Op(new Int32Multiply()); FConst(3); Op(new Int32ShiftLeft());
                    Op(new Int32Add()); FSet(LFCells);
                    FConst(0); FSet(LFI);
                    int keys = _extraDepth; OpenLoop();
                    {
                        FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                        FBranchIf(found);
                        FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load()); FSet(LC0);
                        TagOfC0(); FConst((int)Tag.Atom); Op(new Int32Equal());
                        TagOfC0(); FConst((int)Tag.Int); Op(new Int32Equal());
                        Op(new Int32Or());
                        OpenIf();
                        {
                            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load()); FSet(LC1);
                            FGet(LC1); FGet(LC0); Op(new Int64NotEqual());
                            FGet(LC1); Op(new Int64Constant(0)); Op(new Int64NotEqual());
                            Op(new Int32And());
                            FBranchIf(walk);
                        }
                        CloseNested();
                        FBump(LFI);
                        FBranch(keys);
                    }
                    CloseNested();
                }
                CloseNested();
                }
                FField(LFDesc, WasmAbi.FactValues);
                FGet(LFRow); FGet(LFArity); Op(new Int32Multiply()); FConst(3); Op(new Int32ShiftLeft());
                Op(new Int32Add()); FSet(LFCells);
                FConst(0); FSet(LFI);
                int other = _extraDepth; OpenBlock();
                int arguments = _extraDepth; OpenLoop();
                {
                    FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                    FBranchIf(found);
                    FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load()); FSet(LC0);
                    TagOfC0();
                    if (_factMixed) EmitFactAndValued();
                    OpenIf();
                    {
                        TagOfC0(); FConst((int)Tag.Atom); Op(new Int32Equal());
                        TagOfC0(); FConst((int)Tag.Int); Op(new Int32Equal());
                        Op(new Int32Or());
                        OpenIf();
                        {
                            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                            FGet(LC0);
                            Op(new Int64NotEqual());
                            FBranchIf(other);
                        }
                        OpenElse();
                        {
                            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                            FGet(LC0);
                            EmitFactMatch();
                            FSet(LT0);
                            FGet(LT0); Op(new Int32EqualZero());
                            FBranchIf(other);
                            FGet(LT0); FConst(WasmAbi.FactMatchHosts); Op(new Int32Equal());
                            FBranchIf(leave);
                        }
                        CloseNested();
                    }
                    CloseNested();
                    FBump(LFI);
                    FBranch(arguments);
                }
                CloseNested();
                CloseNested();
                FBranch(walk);
            }
            CloseNested();
            CloseNested();
        }

        // On the stack a condition; under it, and the row having a value in
        // argument LFI at LFCells. A row's variable has none (zero), and
        // takes any term of the call with nothing bound.
        private void EmitFactAndValued()
        {
            FConst(0); Op(new Int32NotEqual());
            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
            Op(new Int64Constant(0)); Op(new Int64NotEqual());
            Op(new Int32And());
        }

        // Whether the row is the host's for this call: one no module reads
        // (FactFlags zero), or one with a string (its bit) under a call that
        // is not simple.
        private void EmitFactIsHosts(uint row)
        {
            FElement(() => FField(LFDesc, WasmAbi.FactFlags), row, 2); Op(new Int32Load()); FSet(LT2);
            FGet(LT2); Op(new Int32EqualZero());
            FGet(LT2); FConst(WasmAbi.FactRowText); Op(new Int32And());
            FConst(0); Op(new Int32NotEqual());
            FGet(LFSimple); Op(new Int32EqualZero());
            Op(new Int32And());
            Op(new Int32Or());
        }

        /// <summary>LT0 = the cells the terms of row LFFirst take on the heap
        /// when every one is copied.</summary>
        private void EmitFactRoom()
        {
            FField(LFDesc, WasmAbi.FactEnds);
            FGet(LFFirst); FGet(LFArity); Op(new Int32Multiply()); FConst(2); Op(new Int32ShiftLeft());
            Op(new Int32Add()); FSet(LT1);
            FField(LFDesc, WasmAbi.FactValues);
            FGet(LFFirst); FGet(LFArity); Op(new Int32Multiply()); FConst(3); Op(new Int32ShiftLeft());
            Op(new Int32Add()); FSet(LT2);
            FConst(0); FSet(LT0);
            FConst(0); FSet(LFI);
            int counted = _extraDepth; OpenBlock();
            int count = _extraDepth; OpenLoop();
            {
                FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                FBranchIf(counted);
                FElement(() => FGet(LT1), LFI, 2); Op(new Int32Load()); FSet(LFSlot);
                FGet(LFSlot);
                OpenIf();
                FGet(LT0); FGet(LFSlot); Op(new Int32Add());
                FElement(() => FGet(LT2), LFI, 3); Op(new Int64Load()); Op(new Int32WrapInt64());
                Op(new Int32Subtract()); FSet(LT0);
                CloseNested();
                FBump(LFI);
                FBranch(count);
            }
            CloseNested();
            CloseNested();
            if (_factMixed)
            {
                // A row copied whole takes its image, from where it starts to
                // the end every term of it has (LFSlot the last one's).
                EmitFactWhole();
                FGet(LFWhole);
                OpenIf();
                {
                    FField(LFDesc, WasmAbi.FactEnds);
                    FGet(LFFirst); FGet(LFArity); Op(new Int32Multiply()); FConst(2); Op(new Int32ShiftLeft());
                    Op(new Int32Add()); FSet(LT1);
                    FConst(0); FSet(LFSlot);
                    FConst(0); FSet(LFI);
                    int ended = _extraDepth; OpenBlock();
                    int ends = _extraDepth; OpenLoop();
                    {
                        FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                        FBranchIf(ended);
                        FElement(() => FGet(LT1), LFI, 2); Op(new Int32Load()); FSet(LT2);
                        FGet(LT2);
                        OpenIf();
                        FGet(LT2); FSet(LFSlot);
                        CloseNested();
                        FBump(LFI);
                        FBranch(ends);
                    }
                    CloseNested();
                    CloseNested();
                    FGet(LFSlot); FGet(LFWhole); Op(new Int32Subtract()); FConst(1); Op(new Int32Add()); FSet(LT0);
                }
                CloseNested();
            }
        }

        // LFWhole for row LFFirst (WasmAbi.FactRowWhole): asked with the room
        // of the row's terms, which comes before they are unified.
        private void EmitFactWhole()
        {
            FElement(() => FField(LFDesc, WasmAbi.FactFlags), LFFirst, 2); Op(new Int32Load()); FSet(LT2);
            FGet(LT2); FConst(WasmAbi.FactRowImage); Op(new Int32ShiftRightUnsigned()); FConst(1); Op(new Int32Add());
            FConst(0);
            FGet(LT2); FConst(WasmAbi.FactRowWhole); Op(new Int32And());
            Op(new Select());
            FSet(LFWhole);
        }

        // LFCells and LFSlot = where row LFFirst has its values and their blocks' ends.
        private void EmitFactRowTerms()
        {
            FField(LFDesc, WasmAbi.FactValues);
            FGet(LFFirst); FGet(LFArity); Op(new Int32Multiply()); FConst(3); Op(new Int32ShiftLeft());
            Op(new Int32Add()); FSet(LFCells);
            FField(LFDesc, WasmAbi.FactEnds);
            FGet(LFFirst); FGet(LFArity); Op(new Int32Multiply()); FConst(2); Op(new Int32ShiftLeft());
            Op(new Int32Add()); FSet(LFSlot);
        }

        /// <summary>The block of the term row LFFirst has in argument LFI, its
        /// end in LFMask, copied to the heap top and relocated as
        /// TermImage.CopyBlockTo relocates one: a REF, a STR, a LIS and a
        /// FLOAT header move with the block. LT0 is left what moved it, which
        /// the row's value plus is the copy's root. The room was asked
        /// before.</summary>
        private void EmitFactCopyBlock()
        {
            if (_factMixed)
            {
                // A row copied whole: its image once, for every term of it.
                FGet(LFWhole); FConst(0); Op(new Int32LessThanSigned());
                OpenIf();
                FGet(LFDelta); FSet(LT0);
                OpenElse();
                EmitFactCopyCells();
                FGet(LFWhole);
                OpenIf();
                FGet(LT0); FSet(LFDelta);
                FConst(-1); FSet(LFWhole);
                CloseNested();
                CloseNested();
            }
            else EmitFactCopyCells();
        }

        private void EmitFactCopyCells()
        {
            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load()); Op(new Int32WrapInt64()); FSet(LT1);
            if (_factMixed)
            {
                FGet(LFWhole);
                OpenIf();
                FGet(LFWhole); FConst(1); Op(new Int32Subtract()); FSet(LT1);
                CloseNested();
            }
            FGet(LH); FGet(LT1); Op(new Int32Subtract()); FSet(LT0);
            int copied = _extraDepth; OpenBlock();
            int copy = _extraDepth; OpenLoop();
            {
                FGet(LT1); FGet(LFMask); Op(new Int32GreaterThanOrEqualSigned());
                FBranchIf(copied);
                FElement(() => FField(LFDesc, WasmAbi.FactTerms), LT1, 3); Op(new Int64Load()); FSet(LC0);
                FGet(LC0); Op(new Int64Constant(Cell.TagShift)); Op(new Int64ShiftRightUnsigned()); FSet(LC1);
                FGet(LT1); FGet(LT0); Op(new Int32Add()); FSet(LT2);
                CellStoreDyn(LHeapB, LT2, 0, () =>
                {
                    FGet(LC1); Op(new Int64Constant((long)Tag.Lis)); Op(new Int64LessThanOrEqualUnsigned());
                    FGet(LC1); Op(new Int64Constant((long)Tag.Float)); Op(new Int64Equal());
                    Op(new Int32Or()); Op(new Int64ExtendInt32Unsigned());
                    if (_factMixed)
                    {
                        // A string's header keeps its index two bits up
                        // (TermImage.Relocate); a table of ground terms has none.
                        FGet(LC1); Op(new Int64Constant((long)Tag.Pstr)); Op(new Int64Equal());
                        Op(new Int64ExtendInt32Unsigned());
                        Op(new Int64Constant(2)); Op(new Int64ShiftLeft());
                        Op(new Int64Or());
                    }
                    FGet(LT0); Op(new Int64ExtendInt32Signed()); Op(new Int64Multiply());
                    FGet(LC0); Op(new Int64Add());
                });
                FBump(LT1);
                FBranch(copy);
            }
            CloseNested();
            CloseNested();
            FGet(LFMask); FGet(LT0); Op(new Int32Add()); FSet(LH);
        }

        /// <summary>The arguments the call came bound in to a structure or a
        /// list, unified with the terms of row LFFirst, before the choice
        /// point moves. The match function compares each first, counting the
        /// variables of the call's term that a binding trails under
        /// <paramref name="mark"/>, the heap's backtrack mark the row is
        /// unified under: with no room on the trail for them the row is the
        /// host's, at <paramref name="leave"/>, nothing bound. Then the block
        /// of each term that met a variable is copied, and the match function
        /// binds the variables to the copy's parts. LFResult = 2 when a
        /// variable the call has twice met two terms. The mailbox is left
        /// saying that the match function compares, as every other use of it
        /// finds it, and with that mark for its heap's backtrack mark, which
        /// is written again before anything else reads it.</summary>
        private void EmitFactBoundTerms(int leave, Action mark)
        {
            EmitFactRowTerms();
            EmitFactTermsAt();
            StoreSlot64(WasmAbi.HeapBacktrack, () => { mark(); Op(new Int64ExtendInt32Signed()); });
            StoreSlot64(WasmAbi.FactOpen, () => Op(new Int64Constant(0)));
            // LFBest: the arguments whose term met a variable.
            FConst(0); FSet(LFBest);
            FConst(0); FSet(LFI);
            int compared = _extraDepth; OpenBlock();
            int compare = _extraDepth; OpenLoop();
            {
                FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                FBranchIf(compared);
                FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load()); FSet(LC0);
                TagOfC0(); FConst((int)Tag.Str); Op(new Int32Equal());
                TagOfC0(); FConst((int)Tag.Lis); Op(new Int32Equal());
                Op(new Int32Or());
                OpenIf();
                {
                    FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                    FGet(LC0);
                    EmitFactMatch();
                    FConst(WasmAbi.FactMatchOpen); Op(new Int32Equal());
                    OpenIf();
                    FGet(LFBest); FConst(1); FGet(LFI); Op(new Int32ShiftLeft()); Op(new Int32Or()); FSet(LFBest);
                    CloseNested();
                }
                CloseNested();
                FBump(LFI);
                FBranch(compare);
            }
            CloseNested();
            CloseNested();
            FGet(LTR); LoadSlot32(WasmAbi.FactOpen); Op(new Int32Add()); FGet(LFArity); Op(new Int32Add());
            LoadSlot32(WasmAbi.TrailLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            FBranchIf(leave);

            FConst(0); FSet(LFI);
            int bound = _extraDepth; OpenBlock();
            int bind = _extraDepth; OpenLoop();
            {
                FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                FBranchIf(bound);
                FGet(LFBest); FGet(LFI); Op(new Int32ShiftRightUnsigned()); FConst(1); Op(new Int32And());
                OpenIf();
                {
                    FElement(() => FGet(LFSlot), LFI, 2); Op(new Int32Load()); FSet(LFMask);
                    EmitFactCopyBlock();
                    // What moved the block, and that the match binds.
                    StoreSlot64(WasmAbi.FactBind, () =>
                    {
                        FGet(LT0); Op(new Int64ExtendInt32Signed());
                        Op(new Int64Constant(1)); Op(new Int64ShiftLeft());
                        Op(new Int64Constant(1)); Op(new Int64Or());
                    });
                    StoreSlotFromI32Local(WasmAbi.TrailTop, LTR);
                    FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                    FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load());
                    EmitFactMatch();
                    LoadSlot32(WasmAbi.TrailTop); FSet(LTR);
                    Op(new Int32EqualZero());
                    OpenIf();
                    FConst(2); FSet(LFResult);
                    FBranch(bound);
                    CloseNested();
                }
                CloseNested();
                FBump(LFI);
                FBranch(bind);
            }
            CloseNested();
            CloseNested();
            StoreSlot64(WasmAbi.FactBind, () => Op(new Int64Constant(0)));
        }

        /// <summary>The arguments the call left unbound take what row LFFirst
        /// has in them: its cell, or a copy of its term's block. A register
        /// that holds a term was bound when the call came, and the row is
        /// that term already. A variable bound here is one the call has
        /// twice: the row's cell or term is compared with what it took, and
        /// LFResult = 2 when they differ.</summary>
        private void EmitFactUnifyTerms()
        {
            EmitFactRowTerms();
            EmitFactTermsAt();
            FConst(0); FSet(LFI);
            int unified = _extraDepth; OpenBlock();
            int unify = _extraDepth; OpenLoop();
            {
                FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                FBranchIf(unified);
                FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load()); FSet(LC0);
                TagOfC0(); Op(new Int32EqualZero());
                if (_factMixed) EmitFactAndValued();
                OpenIf();
                {
                    FElement(() => FGet(LFSlot), LFI, 2); Op(new Int32Load()); FSet(LFMask);
                    Deref();
                    TagOfC0();
                    OpenIf();
                    {
                        FGet(LFMask);
                        OpenIf();
                        if (_factMixed)
                        {
                            // What the variable took earlier in this row is
                            // a part of the row's copy, and may hold a
                            // variable of the row: this term is then copied
                            // too and that variable takes its part. No
                            // binding of a row's copy is trailed: every copy
                            // is above the mark the row is unified under.
                            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                            FGet(LC0);
                            EmitFactMatch();
                            FSet(LFBest);
                            FGet(LFBest); FConst(WasmAbi.FactMatchOpen); Op(new Int32Equal());
                            OpenIf();
                            {
                                EmitFactCopyBlock();
                                StoreSlot64(WasmAbi.FactBind, () =>
                                {
                                    FGet(LT0); Op(new Int64ExtendInt32Signed());
                                    Op(new Int64Constant(1)); Op(new Int64ShiftLeft());
                                    Op(new Int64Constant(1)); Op(new Int64Or());
                                });
                                FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                                FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load());
                                EmitFactMatch();
                                FSet(LFBest);
                                StoreSlot64(WasmAbi.FactBind, () => Op(new Int64Constant(0)));
                            }
                            CloseNested();
                            // What it took holds nothing the host alone compares.
                            FGet(LFBest); Op(new Int32EqualZero());
                            OpenIf();
                            FConst(2); FSet(LFResult);
                            FBranch(unified);
                            CloseNested();
                        }
                        else
                        {
                            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                            FGet(LC0);
                            EmitFactMatch();
                            FConst(WasmAbi.FactMatchSame); Op(new Int32NotEqual());
                            OpenIf();
                            FConst(2); FSet(LFResult);
                            FBranch(unified);
                            CloseNested();
                        }
                        OpenElse();
                        {
                            FGet(LC0);
                            FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                            Op(new Int64NotEqual());
                            OpenIf();
                            FConst(2); FSet(LFResult);
                            FBranch(unified);
                            CloseNested();
                        }
                        CloseNested();
                    }
                    OpenElse();
                    {
                        FGet(LDa); FGet(LHB); Op(new Int32LessThanSigned());
                        OpenIf();
                        FElement(() => FGet(LTrailB), LTR, 2); FGet(LDa); Op(new Int32Store());
                        FBump(LTR);
                        CloseNested();
                        FGet(LFMask);
                        OpenIf();
                        {
                            EmitFactCopyBlock();
                            CellStoreDyn(LHeapB, LDa, 0, () =>
                            {
                                FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                                FGet(LT0); Op(new Int64ExtendInt32Signed()); Op(new Int64Add());
                            });
                        }
                        OpenElse();
                        {
                            CellStoreDyn(LHeapB, LDa, 0, () =>
                            {
                                FElement(() => FGet(LFCells), LFI, 3); Op(new Int64Load());
                            });
                        }
                        CloseNested();
                    }
                    CloseNested();
                }
                CloseNested();
                FBump(LFI);
                FBranch(unify);
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>What <see cref="EmitFactCall"/> calls, with the callee's
        /// call marker where the entry cursor goes: the host's
        /// FactRowTable.Call, read through the descriptor the directory names
        /// (WasmAbi.FactArity and on). -1 with nothing done, for the host to
        /// answer: no table, an attributed variable among the arguments, a
        /// bound argument whose hash the host has not built, a term the host
        /// compares, no room for the bindings, for the choice point or for
        /// the row's terms. 0 no row, nothing moved. Otherwise the trail's
        /// top, the choice point, the tops of the stack and of the heap and
        /// the heap's backtrack mark are in the mailbox: 1 unified with the
        /// row, 2 failed after a variable was bound.
        ///
        /// <para>A call with a second row leaves a choice point at that
        /// row's chain instruction, as the host's table does for a call it
        /// hands to the chain, with the cursor's cells after the arguments
        /// (WasmAbi.FactCursorCells). A bound argument is left dereferenced
        /// in its register, which is the same term: the rows are compared
        /// with the registers, and the choice point saves them so.</para></summary>
        private FunctionBody BuildFactCallBody(bool terms, bool mixed)
        {
            _code = new List<Instruction>();
            _extraDepth = 0;
            _factTerms = terms;
            _factMixed = mixed;
            const int cursor = WasmAbi.FactCursorCells;
            int slow = _extraDepth; OpenBlock();
            {
                FGet(1); FSet(LFMarker);
                EmitFactFind(slow);
                if (!terms)
                {
                    // A table with terms: the function that reads them,
                    // with the arguments this one came with.
                    FField(LFDesc, WasmAbi.FactValues);
                    OpenIf();
                    for (uint l = 0; l <= LCP; l++) Op(new LocalGet(l));
                    Op(new ReturnCall(UseHelper(TermsIndex)));
                    CloseNested();
                }
                else if (!mixed)
                {
                    // A table with a row no module reads: the function that
                    // takes its rows one at a time.
                    FField(LFDesc, WasmAbi.FactSeq);
                    OpenIf();
                    for (uint l = 0; l <= LCP; l++) Op(new LocalGet(l));
                    Op(new ReturnCall(UseHelper(MixedIndex)));
                    CloseNested();
                }
                FField(LFDesc, WasmAbi.FactArity); FSet(LFArity);
                // Room for every binding, asked before any is made: there
                // is no stepping aside after.
                FGet(LTR); FGet(LFArity); Op(new Int32Add());
                LoadSlot32(WasmAbi.TrailLimit);
                Op(new Int32GreaterThanOrEqualSigned());
                FBranchIf(slow);
                LoadSlot64(WasmAbi.DbGeneration); FSet(LFView);

                int fail = _extraDepth; OpenBlock();
                {
                    // The bound arguments, and the one with the fewest rows
                    // under its key: its rows are the candidates.
                    FConst(0); FSet(LFBound);
                    FConst(int.MaxValue); FSet(LFBest);
                    FConst(0); FSet(LFNext);
                    FConst(-1); FSet(LFArg);
                    FConst(-1); FSet(LFWild);
                    if (mixed) { FConst(1); FSet(LFSimple); }
                    FConst(0); FSet(LFI);
                    int bound = _extraDepth; OpenBlock();
                    int each = _extraDepth; OpenLoop();
                    {
                        FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                        FBranchIf(bound);
                        FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load()); FSet(LC0);
                        Deref();
                        TagOfC0();
                        OpenIf();
                        {
                            TagOfC0(); FConst((int)Tag.AttVar); Op(new Int32Equal());
                            FBranchIf(slow);
                            // No hash is asked of an argument once a key has
                            // brought the candidates down to a row:
                            // FactRowTable.Classify does not build one for it
                            // either, and a call that waited for it would
                            // wait for good.
                            int keyed = _extraDepth; OpenBlock();
                            {
                                TagOfC0(); FConst((int)Tag.Atom); Op(new Int32Equal());
                                TagOfC0(); FConst((int)Tag.Int); Op(new Int32Equal());
                                Op(new Int32Or());
                                OpenIf();
                                {
                                    FElement(() => FGet(LRegsB), LFI, 3); FGet(LC0); Op(new Int64Store());
                                    FGet(LFBound); FConst(1); FGet(LFI); Op(new Int32ShiftLeft()); Op(new Int32Or()); FSet(LFBound);
                                    FGet(LFBest); FConst(1); Op(new Int32LessThanOrEqualSigned());
                                    FBranchIf(keyed);
                                    FGet(LC0); FSet(LC1);
                                    EmitFactKey(slow, fail, kind: 0);
                                    FBranch(keyed);
                                }
                                CloseNested();
                                // Bound to what is no atom and no integer: no
                                // row of a table of atoms and integers.
                                if (!terms) FBranch(fail);
                                else
                                {
                                if (mixed) { FConst(0); FSet(LFSimple); }
                                FElement(() => FGet(LRegsB), LFI, 3); FGet(LC0); Op(new Int64Store());
                                TagOfC0(); FConst((int)Tag.Str); Op(new Int32Equal());
                                TagOfC0(); FConst((int)Tag.Lis); Op(new Int32Equal());
                                Op(new Int32Or());
                                OpenIf();
                                {
                                    FGet(LFBest); FConst(1); Op(new Int32LessThanOrEqualSigned());
                                    FBranchIf(keyed);
                                    // A ground term keys by its hash, as
                                    // FactRowTable.HashHeap hashes it; one
                                    // with a variable, by its functor.
                                    FGet(LC0);
                                    Op(new Int64Constant(0));
                                    Op(new LocalGet(0));
                                    Op(new WebAssembly.Instructions.Call(UseHelper(HashIndex)));
                                    OpenIf();
                                    {
                                        LoadSlot64(WasmAbi.FactScratch);
                                        Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                                        Op(new Int64Constant((long)Tag.Str << Cell.TagShift)); Op(new Int64Or());
                                        FSet(LC1);
                                        EmitFactKey(slow, fail, kind: 0);
                                    }
                                    OpenElse();
                                    {
                                        // LC1 the functor, LT1 where the
                                        // first argument's cell is.
                                        TagOfC0(); FConst((int)Tag.Str); Op(new Int32Equal());
                                        OpenIf();
                                        FGet(LC0); Op(new Int32WrapInt64()); FSet(LT1);
                                        CellLoadDyn(LHeapB, LT1); FSet(LC1);
                                        FGet(LT1); FConst(1); Op(new Int32Add()); FSet(LT1);
                                        OpenElse();
                                        Op(new Int64Constant((long)Tag.Lis << Cell.TagShift)); FSet(LC1);
                                        FGet(LC0); Op(new Int32WrapInt64()); FSet(LT1);
                                        CloseNested();
                                        // By the functor and the first
                                        // argument when that is an atom or an
                                        // integer (FactRowTable.InnerKey), by
                                        // the functor alone when it is not.
                                        // LC0 is free: the argument is in
                                        // its register.
                                        CellLoadDyn(LHeapB, LT1); FSet(LC0);
                                        int known = _extraDepth; OpenBlock();
                                        int follow = _extraDepth; OpenLoop();
                                        {
                                            FGet(LC0); Op(new Int64Constant(Cell.TagShift)); Op(new Int64ShiftRightUnsigned());
                                            Op(new Int32WrapInt64());
                                            FBranchIf(known);
                                            FGet(LC0); Op(new Int32WrapInt64()); FSet(LT1);
                                            CellLoadDyn(LHeapB, LT1); FGet(LC0); Op(new Int64Equal());
                                            FBranchIf(known);
                                            CellLoadDyn(LHeapB, LT1); FSet(LC0);
                                            FBranch(follow);
                                        }
                                        CloseNested();
                                        CloseNested();
                                        FConst(1);
                                        FGet(LC0); Op(new Int64Constant(Cell.TagShift)); Op(new Int64ShiftRightUnsigned());
                                        Op(new Int32WrapInt64());
                                        Op(new Int32ShiftLeft());
                                        FConst(1 << (int)Tag.Atom | 1 << (int)Tag.Int);
                                        Op(new Int32And());
                                        OpenIf();
                                        {
                                            FGet(LC1);
                                            Op(new Int64Constant(unchecked((long)11400714819323198485UL))); Op(new Int64Multiply());
                                            Op(new Int64Constant(29)); Op(new Int64RotateLeft());
                                            FGet(LC0); Op(new Int64ExclusiveOr());
                                            Op(new Int64Constant(unchecked((long)11400714819323198485UL))); Op(new Int64Multiply());
                                            Op(new Int64Constant(29)); Op(new Int64RotateLeft());
                                            Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                                            Op(new Int64Constant((long)Tag.Str << Cell.TagShift)); Op(new Int64Or());
                                            FSet(LC1);
                                            EmitFactKey(slow, fail, kind: WasmAbi.FactInnerKind);
                                        }
                                        OpenElse();
                                        EmitFactKey(slow, fail, kind: 1);
                                        CloseNested();
                                    }
                                    CloseNested();
                                    FBranch(keyed);
                                }
                                CloseNested();
                                // Anything else keys nothing: a float is compared
                                // row by row, and the match leaves the rest to the host.
                                }
                            }
                            CloseNested();                  // keyed
                        }
                        if (mixed)
                        {
                            // The variable itself in its register, for the
                            // arguments after it to be compared with.
                            OpenElse();
                            FElement(() => FGet(LRegsB), LFI, 3);
                            FGet(LDa); Op(new Int64ExtendInt32Unsigned());
                            Op(new Int64Store());
                        }
                        CloseNested();
                        FBump(LFI);
                        FBranch(each);
                    }
                    CloseNested();
                    CloseNested();
                    if (mixed)
                    {
                        // One variable in two arguments: no simple call.
                        FConst(0); FSet(LFI);
                        int paired = _extraDepth; OpenBlock();
                        int first = _extraDepth; OpenLoop();
                        {
                            FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                            FBranchIf(paired);
                            FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load()); FSet(LC0);
                            TagOfC0(); Op(new Int32EqualZero());
                            OpenIf();
                            {
                                FGet(LFI); FSet(LT1);
                                int others = _extraDepth; OpenBlock();
                                int second = _extraDepth; OpenLoop();
                                {
                                    FBump(LT1);
                                    FGet(LT1); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                                    FBranchIf(others);
                                    FElement(() => FGet(LRegsB), LT1, 3); Op(new Int64Load());
                                    FGet(LC0); Op(new Int64Equal());
                                    OpenIf();
                                    FConst(0); FSet(LFSimple);
                                    FBranch(paired);
                                    CloseNested();
                                    FBranch(second);
                                }
                                CloseNested();
                                CloseNested();
                            }
                            CloseNested();
                            FBump(LFI);
                            FBranch(first);
                        }
                        CloseNested();
                        CloseNested();
                    }
                    FGet(LFNext); Op(new Int32EqualZero());
                    OpenIf();
                    FField(LFDesc, WasmAbi.FactAllHead); FSet(LFChain);
                    FField(LFDesc, WasmAbi.FactAllNext); FSet(LFNext);
                    CloseNested();
                    FField(LFDesc, WasmAbi.FactDied); FSet(LFDied);

                    // The call's first row, and its second if it has one.
                    EmitFactNext(limited: false, slow);
                    FGet(LFRow); FConst(0); Op(new Int32LessThanSigned());
                    FBranchIf(fail);
                    if (mixed)
                    {
                        // The call's first row is the host's: the host's call.
                        EmitFactIsHosts(LFRow);
                        FBranchIf(slow);
                    }
                    FGet(LFRow); FSet(LFFirst);
                    EmitFactNext(limited: false, slow);
                    FGet(LFRow); FConst(0); Op(new Int32GreaterThanOrEqualSigned());
                    OpenIf();
                    FGet(LST); FGet(LFArity); Op(new Int32Add()); FConst(11 + cursor); Op(new Int32Add());
                    LoadSlot32(WasmAbi.StackLimit);
                    Op(new Int32GreaterThanSigned());
                    FBranchIf(slow);
                    CloseNested();

                    // The trail's top as the call found it: a choice point
                    // saves it, and the bindings of the first row go back to it.
                    FGet(LTR); FSet(LFLimit);
                    FConst(1); FSet(LFResult);
                    if (terms)
                    {
                        EmitFactRoom();
                        FGet(LH); FGet(LT0); Op(new Int32Add());
                        LoadSlot32(WasmAbi.HeapWatermark);
                        Op(new Int32GreaterThanOrEqualSigned());
                        FBranchIf(slow);
                        // Under the choice point's mark when the call leaves one.
                        EmitFactBoundTerms(slow, () =>
                        {
                            FGet(LH); FGet(LHB);
                            FGet(LFRow); FConst(0); Op(new Int32GreaterThanOrEqualSigned());
                            Op(new Select());
                        });
                    }

                    FGet(LFRow); FConst(0); Op(new Int32GreaterThanOrEqualSigned());
                    OpenIf();
                    {
                        // The choice point, as Activation.PushChoicePoint
                        // writes one of that many registers.
                        CellStoreDyn(LStackB, LST, 0, () => RawInt(() =>
                        {
                            FGet(LFArity); FConst(cursor); Op(new Int32Add());
                        }));
                        FConst(0); FSet(LFI);
                        int saved = _extraDepth; OpenBlock();
                        int save = _extraDepth; OpenLoop();
                        {
                            FGet(LFI); FGet(LFArity); Op(new Int32GreaterThanOrEqualSigned());
                            FBranchIf(saved);
                            CellAddr(LStackB, LST);
                            FGet(LFI); FConst(3); Op(new Int32ShiftLeft()); Op(new Int32Add());
                            FElement(() => FGet(LRegsB), LFI, 3); Op(new Int64Load());
                            Op(new Int64Store { Offset = 8 });
                            FBump(LFI);
                            FBranch(save);
                        }
                        CloseNested();
                        CloseNested();
                        CellAddr(LStackB, LST);
                        FGet(LFArity); FConst(3); Op(new Int32ShiftLeft()); Op(new Int32Add());
                        FConst(8); Op(new Int32Add()); FSet(LFFrame);
                        FCellStore(LFFrame, WasmAbi.FactCursorMarker, () => FGet(LFMarker));
                        FCellStore(LFFrame, WasmAbi.FactCursorTable, () => FField(LFDesc, WasmAbi.FactId));
                        FCellStore(LFFrame, WasmAbi.FactCursorRow, () => FGet(LFRow));
                        FCellStore(LFFrame, WasmAbi.FactCursorLimit, () =>
                        {
                            FField(LFDesc, WasmAbi.FactCount);
                            // With whether the call is simple, above the count.
                            if (mixed) { FGet(LFSimple); FConst(31); Op(new Int32ShiftLeft()); Op(new Int32Or()); }
                        });
                        FCellStore(LFFrame, WasmAbi.FactCursorBound, () => FGet(LFBound));
                        FCellStore(LFFrame, WasmAbi.FactCursorArgument, () => FGet(LFArg));
                        FCellStore(LFFrame, WasmAbi.FactCursorChain, () => FGet(LFChain));
                        FCellStore(LFFrame, WasmAbi.FactCursorWild, () => FGet(LFWild));
                        FCellStore(LFFrame, cursor + 0, () => FGet(LE));
                        FCellStore(LFFrame, cursor + 1, () => FGet(LCP));
                        FCellStore(LFFrame, cursor + 2, () => FGet(LB));
                        FCellStore(LFFrame, cursor + 3, () =>
                        {
                            FElement(() => FField(LFDesc, WasmAbi.FactEntries), LFRow, 2); Op(new Int32Load());
                        });
                        FCellStore(LFFrame, cursor + 4, () => FGet(LFLimit));
                        FCellStore(LFFrame, cursor + 5, () => LoadSlot32(WasmAbi.ExtraTrailTop));
                        FCellStore(LFFrame, cursor + 6, () => FGet(LH));
                        FCellStore(LFFrame, cursor + 7, () => FGet(LHB));
                        // The generation the call began at: the chain's clauses are seen from it too.
                        FGet(LFFrame);
                        FGet(LFView);
                        Op(new Int64Constant(Cell.PayloadMask));
                        Op(new Int64And());
                        Op(new Int64Constant(RawIntTag));
                        Op(new Int64Or());
                        Op(new Int64Store { Offset = (uint)((cursor + 8) * 8) });
                        FCellStore(LFFrame, cursor + 9, () => LoadSlot32(WasmAbi.CutBarrier));
                        FGet(LST); FSet(LB);
                        FGet(LST); FGet(LFArity); Op(new Int32Add()); FConst(11 + cursor); Op(new Int32Add()); FSet(LST);
                        FGet(LH); FSet(LHB);
                    }
                    CloseNested();

                    EmitFactUnify();
                    StoreSlotFromI32Local(WasmAbi.TrailTop, LTR);
                    StoreSlotFromI32Local(WasmAbi.ChoiceTop, LB);
                    StoreSlotFromI32Local(WasmAbi.StackTop, LST);
                    StoreSlotFromI32Local(WasmAbi.HeapBacktrack, LHB);
                    StoreSlotFromI32Local(WasmAbi.HeapTop, LH);
                    FGet(LFResult); FConst(1); Op(new Int32Equal());
                    OpenIf();
                    FTally(WasmAbi.FactAnswered);
                    OpenElse();
                    FTally(WasmAbi.FactFailed);
                    CloseNested();
                    FGet(LFResult);
                    Op(new Return());
                }
                CloseNested();                              // fail
                FTally(WasmAbi.FactFailed);
                FConst(0);
                Op(new Return());
            }
            CloseNested();                                  // slow
            FConst(-1);
            Op(new End());                                  // the function
            return new FunctionBody { Locals = CpsEngineLocals(), Code = _code };
        }

        /// <summary>The resolver's fail case, for a choice point no module
        /// pushed: when it is one <see cref="BuildFactCallBody"/> left and
        /// its alternative is still the chain instruction of the cursor's
        /// row, the call goes on from the table here. That row is unified
        /// and the choice point moved to the row after it, or dropped with
        /// none left, as a retry and a trust do. Anything else falls
        /// through with nothing moved, to the host: a choice point of
        /// another kind, a table the host has since replaced, a call the
        /// host took over along the chain, whose alternative it moved on.</summary>
        private void EmitFactRetry()
        {
            const int cursor = WasmAbi.FactCursorCells;
            int none = _extraDepth; OpenBlock();
            {
                CellLoadDyn(LStackB, LB);
                Op(new Int32WrapInt64());
                FSet(LFBest);                               // the registers the choice point saves
                // Where the cursor's cells would be. A choice point that
                // saves fewer registers has other cells there, of the stack
                // below it: the count is compared once the table is known.
                CellAddr(LStackB, LB);
                FGet(LFBest); FConst(cursor - 1); Op(new Int32Subtract()); FConst(3); Op(new Int32ShiftLeft());
                Op(new Int32Add()); FSet(LFFrame);
                FCell(LFFrame, WasmAbi.FactCursorMarker); FSet(LFMarker);
                EmitFactFind(none);
                FField(LFDesc, WasmAbi.FactArity); FSet(LFArity);
                FGet(LFArity); FConst(cursor); Op(new Int32Add()); FGet(LFBest); Op(new Int32NotEqual());
                FBranchIf(none);
                FField(LFDesc, WasmAbi.FactId); FCell(LFFrame, WasmAbi.FactCursorTable); Op(new Int32NotEqual());
                FBranchIf(none);
                FCell(LFFrame, WasmAbi.FactCursorRow); FSet(LFFirst);
                FElement(() => FField(LFDesc, WasmAbi.FactEntries), LFFirst, 2); Op(new Int32Load());
                FCell(LFFrame, cursor + 3); Op(new Int32NotEqual());
                FBranchIf(none);
                FCell(LFFrame, WasmAbi.FactCursorArgument); FSet(LFArg);
                FGet(LFArg); FConst(0); Op(new Int32LessThanSigned());
                OpenIf();
                FField(LFDesc, WasmAbi.FactAllNext); FSet(LFNext);
                OpenElse();
                {
                    // The hash the rows are followed by: the argument's, by
                    // the whole term or by the functor.
                    FGet(LFDesc);
                    FGet(LFArg); FConst(WasmAbi.FactCursorByFunctor - 1); Op(new Int32And());
                    FConst(WasmAbi.FactArgBytes); Op(new Int32Multiply()); Op(new Int32Add());
                    FGet(LFArg); FConst(8); Op(new Int32ShiftRightUnsigned()); FConst(3); Op(new Int32And());
                    FConst(WasmAbi.FactArgFunctors); Op(new Int32Multiply());
                    Op(new Int32Add());
                    FSet(LT0);
                    // The host dropped the hash the rows were followed by.
                    FField(LT0, WasmAbi.FactArgs + WasmAbi.FactArgKeys); Op(new Int32EqualZero());
                    FBranchIf(none);
                    FField(LT0, WasmAbi.FactArgs + WasmAbi.FactArgNext); FSet(LFNext);
                    FField(LT0, WasmAbi.FactArgs + WasmAbi.FactArgWildNext); FSet(LFWildNext);
                }
                CloseNested();

                FField(LFDesc, WasmAbi.FactValues);
                OpenIf();
                {
                    FField(LFDesc, WasmAbi.FactSeq);
                    OpenIf();
                    // A row that is the host's: the host goes on from its clause.
                    FCell(LFFrame, WasmAbi.FactCursorLimit); FConst(31); Op(new Int32ShiftRightUnsigned()); FSet(LFSimple);
                    EmitFactIsHosts(LFFirst);
                    FBranchIf(none);
                    EmitFactRetryRow(terms: true, mixed: true);
                    OpenElse();
                    EmitFactRetryRow(terms: true, mixed: false);
                    CloseNested();
                }
                OpenElse();
                EmitFactRetryRow(terms: false, mixed: false);
                CloseNested();
            }
            CloseNested();
        }

        /// <summary>The rest of <see cref="EmitFactRetry"/>, for each kind of
        /// table: the machine restored, the cursor's row unified and the
        /// choice point moved or dropped. It ends in a dispatch, to the
        /// call's continuation or to the next failure.</summary>
        private void EmitFactRetryRow(bool terms, bool mixed)
        {
            const int cursor = WasmAbi.FactCursorCells;
            _factTerms = terms;
            _factMixed = mixed;
            // The trail goes back to where the call found room for every
            // binding. Nothing the restore writes before stepping aside is
            // other than what the host's own restore of this choice point
            // writes.
            EmitRestoreCommon(-1, () => EmitReturn(WasmVerdict.Fail));
            FCell(LFFrame, WasmAbi.FactCursorBound); FSet(LFBound);
            if (terms)
            {
                // No room for the row's terms: the host's, which grows the heap.
                EmitFactRoom();
                FGet(LH); FGet(LT0); Op(new Int32Add());
                LoadSlot32(WasmAbi.HeapWatermark);
                Op(new Int32GreaterThanOrEqualSigned());
                OpenIf();
                EmitReturn(WasmVerdict.Fail);
                CloseNested();
            }
            FCell(LFFrame, WasmAbi.FactCursorLimit);
            if (mixed) { FConst(int.MaxValue); Op(new Int32And()); }
            FSet(LFLimit);
            FGet(LFFrame); Op(new Int64Load { Offset = (uint)((cursor + 8) * 8) });
            Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And()); FSet(LFView);
            FField(LFDesc, WasmAbi.FactDied); FSet(LFDied);
            FCell(LFFrame, WasmAbi.FactCursorChain); FSet(LFChain);
            if (mixed) { FCell(LFFrame, WasmAbi.FactCursorWild); FSet(LFWild); }
            if (terms)
            {
                int searched = _extraDepth; OpenBlock();
                {
                    int hosts = _extraDepth; OpenBlock();
                    EmitFactNext(limited: true, hosts);
                    FBranch(searched);
                    CloseNested();
                    EmitReturn(WasmVerdict.Fail);
                }
                CloseNested();

                // The row's terms against the call's, before the choice point moves.
                FConst(1); FSet(LFResult);
                int stays = _extraDepth; OpenBlock();
                {
                    int leaves = _extraDepth; OpenBlock();
                    // Under the choice point's mark while it has a row left,
                    // under the one it saved at its last.
                    EmitFactBoundTerms(leaves, () =>
                    {
                        FGet(LH); FCell(LFFrame, cursor + 7);
                        FGet(LFRow); FConst(0); Op(new Int32GreaterThanOrEqualSigned());
                        Op(new Select());
                    });
                    FBranch(stays);
                    CloseNested();
                    EmitReturn(WasmVerdict.Fail);
                }
                CloseNested();
            }
            else
            {
                EmitFactNext(limited: true, -1);
                FConst(1); FSet(LFResult);
            }

            FGet(LFRow); FConst(0); Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            {
                FCellStore(LFFrame, WasmAbi.FactCursorRow, () => FGet(LFRow));
                FCellStore(LFFrame, WasmAbi.FactCursorChain, () => FGet(LFChain));
                if (mixed) FCellStore(LFFrame, WasmAbi.FactCursorWild, () => FGet(LFWild));
                FCellStore(LFFrame, cursor + 3, () =>
                {
                    FElement(() => FField(LFDesc, WasmAbi.FactEntries), LFRow, 2); Op(new Int32Load());
                });
            }
            OpenElse();
            {
                FCell(LFFrame, cursor + 7); FSet(LHB);
                FGet(LB); FSet(LT2);
                FCell(LFFrame, cursor + 2); FSet(LB);
                FGet(LT2); FSet(LST);
            }
            CloseNested();
            EmitFactUnify();
            FTally(WasmAbi.FactResumed);
            FGet(LFResult); FConst(1); Op(new Int32NotEqual());
            OpenIf();
            GoFail();
            CloseNested();
            FConst(_proceedCase);
            FSet(LCur);
            BrDispatch();
        }

        /// <summary>The module's match function: the term a row of a fact
        /// table has in an argument, in the table's terms, against a term of
        /// the call on the heap, binding nothing: the host's
        /// FactRowTable.MayMatch. It answers WasmAbi.FactMatchNo when they
        /// cannot unify, FactMatchSame when they are the same term,
        /// FactMatchOpen when they may unify and the call's holds a variable,
        /// and FactMatchHosts when the call's holds what only the host
        /// compares: an attributed variable, a string, an integer past a
        /// cell. It follows the row's term, which is no deeper than
        /// WasmAbi.FactMaxDepth. The mailbox has the address of the table's
        /// terms, and says whether the function binds (WasmAbi.FactBind): then a
        /// variable of the call's term takes the row's part, in the copy of
        /// the row's block that the slot says how far was moved, trailed as
        /// a binding is; the answer is FactMatchNo when a variable met twice
        /// took one term and meets another. Comparing, it counts in
        /// WasmAbi.FactOpen the variables a binding would trail.</summary>
        private List<Instruction> BuildFactMatchBody()
        {
            const uint A = 0, C = 1, MB = 2;
            const uint HEAPB = 3, FTABB = 4, TERMS = 5, P = 6, AT = 7, K = 8, N = 9, ACC = 10, R = 11;
            const uint TMP = 12, FA = 13, FB = 14;
            uint self = UseHelper(MatchIndex);

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            void Continue() => O(new Branch((uint)(depth - 1)));
            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Ret(int v) { I32(v); O(new Return()); }
            void SlotI32(int slot)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) }); O(new Int32WrapInt64());
            }
            void Load(uint baseLocal, uint idxLocal, int plus = 0)
            {
                LG(baseLocal); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load { Offset = (uint)(plus * 8) });
            }
            void TagIs(uint cel, Tag tag)
            {
                LG(cel); I64(Cell.TagShift); O(new Int64ShiftRightUnsigned()); I64((long)tag); O(new Int64Equal());
            }
            void Index(uint cel, uint local) { LG(cel); O(new Int32WrapInt64()); LSet(local); }
            // The 64 bits of a float: four in its header, the rest in the cell it names.
            void FloatBits(uint header, uint baseLocal, uint outLocal)
            {
                LG(header); I64(56); O(new Int64ShiftRightUnsigned());
                I64(0xF); O(new Int64And());
                I64(60); O(new Int64ShiftLeft());
                Index(header, K);
                Load(baseLocal, K); I64(Cell.PayloadMask); O(new Int64And());
                O(new Int64Or()); LSet(outLocal);
            }
            // The answer of an argument's comparison, in R: the walk ends on
            // a no and on the host's, and an open one opens the whole.
            void Take()
            {
                LG(R); O(new Int32EqualZero());
                OIf(); Ret(WasmAbi.FactMatchNo); OEnd();
                LG(R); I32(WasmAbi.FactMatchHosts); O(new Int32Equal());
                OIf(); Ret(WasmAbi.FactMatchHosts); OEnd();
                LG(R); I32(WasmAbi.FactMatchOpen); O(new Int32Equal());
                OIf(); I32(WasmAbi.FactMatchOpen); LSet(ACC); OEnd();
            }
            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            SlotToI32(WasmAbi.FactTermsAt, TERMS);
            I32(WasmAbi.FactMatchSame); LSet(ACC);

            OLoop();
            {
                // The call's cell, dereferenced: a variable takes anything.
                OBlock(); OLoop();
                TagIs(C, Tag.Ref); O(new Int32EqualZero()); O(new BranchIf(1));
                Index(C, AT);
                Load(HEAPB, AT); LSet(TMP);
                LG(TMP); LG(C); O(new Int64Equal());
                OIf();
                {
                    // A variable. Comparing, it takes anything, and is
                    // counted when a binding of it is trailed. Binding, it
                    // takes the row's cell, moved with the row's block.
                    LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.FactBind) }); LSet(TMP);
                    LG(TMP); O(new Int64EqualZero());
                    OIf();
                    {
                        LG(AT); SlotI32(WasmAbi.HeapBacktrack); O(new Int32LessThanSigned());
                        OIf();
                        LG(MB);
                        LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.FactOpen) });
                        I64(1); O(new Int64Add());
                        O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.FactOpen) });
                        OEnd();
                        Ret(WasmAbi.FactMatchOpen);
                    }
                    OEnd();
                    LG(AT); SlotI32(WasmAbi.HeapBacktrack); O(new Int32LessThanSigned());
                    OIf();
                    {
                        SlotI32(WasmAbi.TrailTop); LSet(K);
                        SlotI32(WasmAbi.BindingTrailBase); LG(K); I32(2); O(new Int32ShiftLeft()); O(new Int32Add());
                        LG(AT); O(new Int32Store());
                        LG(MB); LG(K); I32(1); O(new Int32Add()); O(new Int64ExtendInt32Signed());
                        O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.TrailTop) });
                    }
                    OEnd();
                    LG(HEAPB); LG(AT); I32(3); O(new Int32ShiftLeft()); O(new Int32Add());
                    // A REF, a STR and a LIS name cells of the block.
                    LG(A); I64(Cell.TagShift); O(new Int64ShiftRightUnsigned());
                    I64((long)Tag.Lis); O(new Int64LessThanOrEqualUnsigned()); O(new Int64ExtendInt32Unsigned());
                    LG(TMP); I64(1); O(new Int64ShiftRightSigned()); O(new Int64Multiply());
                    LG(A); O(new Int64Add());
                    O(new Int64Store());
                    LG(ACC); O(new Return());
                }
                OEnd();
                LG(TMP); LSet(C); O(new Branch(0));
                OEnd(); OEnd();

                TagIs(C, Tag.Atom); TagIs(C, Tag.Int); O(new Int32Or());
                TagIs(C, Tag.Str); O(new Int32Or());
                TagIs(C, Tag.Lis); O(new Int32Or());
                TagIs(C, Tag.Float); O(new Int32Or());
                O(new Int32EqualZero());
                OIf(); Ret(WasmAbi.FactMatchHosts); OEnd();

                TagIs(A, Tag.Atom); TagIs(A, Tag.Int); O(new Int32Or());
                OIf();
                {
                    LG(A); LG(C); O(new Int64Equal());
                    OIf(); LG(ACC); O(new Return()); OEnd();
                    Ret(WasmAbi.FactMatchNo);
                }
                OEnd();

                TagIs(A, Tag.Str);
                OIf();
                {
                    TagIs(C, Tag.Str); O(new Int32EqualZero());
                    OIf(); Ret(WasmAbi.FactMatchNo); OEnd();
                    Index(A, P); Index(C, AT);
                    Load(TERMS, P); LSet(TMP);
                    LG(TMP); Load(HEAPB, AT); O(new Int64NotEqual());
                    OIf(); Ret(WasmAbi.FactMatchNo); OEnd();
                    LG(FTABB);
                    LG(TMP); I64(Cell.PayloadMask); O(new Int64And());
                    O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
                    O(new Int32Add()); O(new Int64Load());
                    O(new Int32WrapInt64()); LSet(N);
                    I32(1); LSet(K);
                    OBlock(); OLoop();
                    {
                        LG(K); LG(N); O(new Int32GreaterThanSigned());
                        O(new BranchIf(1));
                        LG(TERMS); LG(P); LG(K); O(new Int32Add()); I32(3); O(new Int32ShiftLeft());
                        O(new Int32Add()); O(new Int64Load());
                        LG(HEAPB); LG(AT); LG(K); O(new Int32Add()); I32(3); O(new Int32ShiftLeft());
                        O(new Int32Add()); O(new Int64Load());
                        LG(MB);
                        O(new WebAssembly.Instructions.Call(self));
                        LSet(R);
                        Take();
                        LG(K); I32(1); O(new Int32Add()); LSet(K);
                        O(new Branch(0));
                    }
                    OEnd(); OEnd();
                    LG(ACC); O(new Return());
                }
                OEnd();

                TagIs(A, Tag.Lis);
                OIf();
                {
                    TagIs(C, Tag.Lis); O(new Int32EqualZero());
                    OIf(); Ret(WasmAbi.FactMatchNo); OEnd();
                    Index(A, P); Index(C, AT);
                    Load(TERMS, P);
                    Load(HEAPB, AT);
                    LG(MB);
                    O(new WebAssembly.Instructions.Call(self));
                    LSet(R);
                    Take();
                    Load(TERMS, P, 1); LSet(A);
                    Load(HEAPB, AT, 1); LSet(C);
                    Continue();
                }
                OEnd();

                // Behind a REF, as in an image: a variable of the row,
                // which is the cell that names itself and takes the call's
                // term with nothing bound; or a float.
                TagIs(A, Tag.Ref);
                OIf();
                {
                    Index(A, P);
                    Load(TERMS, P); LSet(TMP);
                    LG(TMP); LG(A); O(new Int64Equal());
                    OIf(); LG(ACC); O(new Return()); OEnd();
                    TagIs(C, Tag.Float); O(new Int32EqualZero());
                    OIf(); Ret(WasmAbi.FactMatchNo); OEnd();
                    FloatBits(TMP, TERMS, FA);
                    FloatBits(C, HEAPB, FB);
                    LG(FA); LG(FB); O(new Int64Equal());
                    OIf(); LG(ACC); O(new Return()); OEnd();
                    Ret(WasmAbi.FactMatchNo);
                }
                OEnd();
                Ret(WasmAbi.FactMatchHosts);
            }
            OEnd();
            I32(0);
            O(new End());
            return code;
        }

        /// <summary>The module's hash function: the host's
        /// FactRowTable.HashHeap of a term of the call, at the depth its
        /// second argument gives. 1 with the hash in the mailbox, 0 for a
        /// term that is not ground, of atoms and integers, or is deeper than
        /// WasmAbi.FactMaxDepth: such a term keys by its functor.</summary>
        private List<Instruction> BuildFactHashBody()
        {
            const uint C = 0, DEPTH = 1, MB = 2;
            const uint HEAPB = 3, FTABB = 4, P = 5, K = 6, N = 7;
            const uint H = 8, TMP = 9;
            uint self = UseHelper(HashIndex);

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            void Continue() => O(new Branch((uint)(depth - 1)));
            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Ret(int v) { I32(v); O(new Return()); }
            void Load(uint idxLocal, int plus = 0)
            {
                LG(HEAPB); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load { Offset = (uint)(plus * 8) });
            }
            void TagIs(uint cel, Tag tag)
            {
                LG(cel); I64(Cell.TagShift); O(new Int64ShiftRightUnsigned()); I64((long)tag); O(new Int64Equal());
            }
            // FactRowTable.Mix: H = rotl((H ^ x) * the multiplier, 29).
            void Mix(System.Action x)
            {
                LG(H); x(); O(new Int64ExclusiveOr());
                I64(unchecked((long)11400714819323198485UL)); O(new Int64Multiply());
                I64(29); O(new Int64RotateLeft());
                LSet(H);
            }
            void Answer()
            {
                LG(MB); LG(H);
                O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.FactScratch) });
                Ret(1);
            }
            void Sub(System.Action cell)
            {
                cell();
                LG(DEPTH); I64(1); O(new Int64Add());
                LG(MB);
                O(new WebAssembly.Instructions.Call(self));
                O(new Int32EqualZero());
                OIf(); Ret(0); OEnd();
            }
            void Hashed() { LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.FactScratch) }); }

            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            I64(0); LSet(H);

            OLoop();
            {
                OBlock(); OLoop();
                TagIs(C, Tag.Ref); O(new Int32EqualZero()); O(new BranchIf(1));
                LG(C); O(new Int32WrapInt64()); LSet(P);
                Load(P); LSet(TMP);
                LG(TMP); LG(C); O(new Int64Equal());
                OIf(); Ret(0); OEnd();
                LG(TMP); LSet(C); O(new Branch(0));
                OEnd(); OEnd();

                TagIs(C, Tag.Atom); TagIs(C, Tag.Int); O(new Int32Or());
                OIf();
                Mix(() => LG(C));
                Answer();
                OEnd();

                TagIs(C, Tag.Str);
                OIf();
                {
                    LG(DEPTH); I64(WasmAbi.FactMaxDepth); O(new Int64GreaterThanSigned());
                    OIf(); Ret(0); OEnd();
                    LG(C); O(new Int32WrapInt64()); LSet(P);
                    Load(P); LSet(TMP);
                    Mix(() => LG(TMP));
                    LG(FTABB);
                    LG(TMP); I64(Cell.PayloadMask); O(new Int64And());
                    O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
                    O(new Int32Add()); O(new Int64Load());
                    O(new Int32WrapInt64()); LSet(N);
                    I32(1); LSet(K);
                    OBlock(); OLoop();
                    {
                        LG(K); LG(N); O(new Int32GreaterThanSigned());
                        O(new BranchIf(1));
                        Sub(() =>
                        {
                            LG(HEAPB); LG(P); LG(K); O(new Int32Add()); I32(3); O(new Int32ShiftLeft());
                            O(new Int32Add()); O(new Int64Load());
                        });
                        Mix(Hashed);
                        LG(K); I32(1); O(new Int32Add()); LSet(K);
                        O(new Branch(0));
                    }
                    OEnd(); OEnd();
                    Answer();
                }
                OEnd();

                TagIs(C, Tag.Lis);
                OIf();
                {
                    LG(DEPTH); I64(WasmAbi.FactMaxDepth); O(new Int64GreaterThanSigned());
                    OIf(); Ret(0); OEnd();
                    LG(C); O(new Int32WrapInt64()); LSet(P);
                    Sub(() => Load(P));
                    Mix(() => I64((long)Tag.Lis << Cell.TagShift));
                    Mix(Hashed);
                    Load(P, 1); LSet(C);
                    Continue();
                }
                OEnd();
                Ret(0);
            }
            OEnd();
            I32(0);
            O(new End());
            return code;
        }

        /// <summary>A call whose callee lives in another module: resolve it
        /// through the resume table and tail-call it in wasm, and only fall
        /// back to the host verdict when it cannot be reached from here (a
        /// module this thread has not registered, or one that is not on the
        /// tier at all).
        ///
        /// <para>The watermark guard comes first for the same reason the
        /// in-group call has one: at or past it the host owes a collection,
        /// and staying inside wasm would skip the boundary where it happens.
        /// </para></summary>
        private void EmitForeignCallOrExit(int callee, int pc, int returnAddr = -1)
        {
            int marker = _env.EncodeCallTarget(callee);
            Op(new LocalGet(LH));
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32LessThanSigned());
            OpenIf();
            {
                Op(new Int32Constant(marker));
                Op(new LocalSet(LT1));
                EmitResumeProbe(LT1);
                EmitFactCall(marker, returnAddr);
            }
            CloseNested();
            StoreSlot64(WasmAbi.Pc, () => Op(new Int64Constant(marker)));
            EmitReturn(WasmVerdict.SuccessTailCall);
        }

        private Opcode? NextOp(int pc)
            => _byPc.TryGetValue(pc, out int i) && i + 1 < _instrs.Count
                && _instrs[i + 1].Section == _instrs[i].Section ? _instrs[i + 1].Op : null;

        /// <summary>Whether the clause holding <paramref name="pc"/> has an
        /// environment frame, scanning back to the clause's start.
        ///
        /// <para>It decides whether an inline meta-call may write CP. A
        /// normal non-tail call writes CP freely because the frame holds the
        /// clause's own continuation and Deallocate restores it. A clause
        /// whose only call is a builtin has no frame, and needs none: a
        /// builtin never touches CP, execution just falls through to the next
        /// instruction. Turning such a site into a predicate call and writing
        /// CP there leaves nothing to restore -- the clause's Proceed then
        /// reads the marker it was handed and jumps back to itself, forever.
        /// That is not hypothetical: it is $wake_call/1, whose whole body is
        /// call(G), spinning 10,000,001 dispatches on its own resume.</para>
        ///
        /// <para>Answers false when unsure. The caller's response to false is
        /// to build a frame of its own, which is correct either way and only
        /// costs two instructions -- so the conservative direction is the one
        /// that over-allocates, never the one that writes CP into thin
        /// air.</para></summary>
        private bool ClauseHasFrame(int pc)
        {
            if (!_byPc.TryGetValue(pc, out int i)) return false;
            int section = _instrs[i].Section;
            for (int k = i - 1; k >= 0 && _instrs[k].Section == section; k--)
            {
                switch (_instrs[k].Op)
                {
                    case Opcode.Allocate:
                    case Opcode.AllocateGetLevel:
                        return true;
                    // A clause boundary: anything before it belongs to
                    // another clause and says nothing about this one.
                    case Opcode.TryMeElse:
                    case Opcode.RetryMeElse:
                    case Opcode.TrustMe:
                    case Opcode.Try:
                    case Opcode.Retry:
                    case Opcode.Trust:
                        return false;
                    // The end of the clause laid out before: an indexed
                    // predicate keeps its try/retry/trust in the index block,
                    // so past this the scan reads that clause's Allocate.
                    case Opcode.Proceed:
                    case Opcode.DeallocateProceed:
                    case Opcode.CutProceed:
                    case Opcode.CutDeallocateProceed:
                    case Opcode.Execute:
                    case Opcode.DeallocateExecute:
                    case Opcode.ExecuteBuiltin:
                    case Opcode.ExecuteIl:
                    case Opcode.ExecuteBytecode:
                        return false;
                }
            }
            return false;
        }

        /// <summary>append/3's deterministic mode, built in the module.
        ///
        /// <para>It is the largest single source of builtin exits measured:
        /// 2,000 of clpr's 5,000, twice the next one. And the exit is what
        /// costs -- the builtins of a whole run do 63 ms of work while
        /// getting to them and back costs 271 ms, so a builtin that leaves
        /// the module pays about four times its own weight.</para>
        ///
        /// <para>Two passes, exactly as the host does it: walk the spine to
        /// count, claim 2N+1 cells in one go, walk again writing the pairs.
        /// The layout is the host's too -- pair i's LIS cell at start + 2i
        /// points at its head at start + 2i + 1, and the cell after a head is
        /// the next pair's LIS slot (ADR-017) -- because the result is an
        /// ordinary list that everything else reads.</para>
        ///
        /// <para>Anything that is not a plain spine ending in [] steps out
        /// rather than being decided here: an unbound tail is append/3's
        /// other mode, which enumerates splits off a choice point; a PSTR is
        /// a list this walk cannot follow; an improper tail is a failure the
        /// host already knows how to produce. Declining is always correct,
        /// and it is what the measured clpr corpus never needs -- every one
        /// of its calls is (+, +, -).</para></summary>
        private void EmitInlineAppend(int pc, Action emitBuiltinExit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            // ---- pass one: how long is L1, and what ends it ----
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            Op(new Int32Constant(0)); Op(new LocalSet(LAtSlot));     // count
            OpenBlock();                                    // $counted
            OpenLoop();                                     // $count
            {
                TagOfC0();
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32NotEqual());
                Op(new BranchIf(1));                        // -> $counted
                // A LIS cell's payload is its head index; the tail is the
                // cell right after the head.
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT0));
                CellLoadDyn(LHeapB, LT0, 1);
                Op(new LocalSet(LC0));
                Deref();
                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LAtSlot));
                Op(new Branch(0));                          // -> $count
            }
            CloseNested();                                  // $count
            CloseNested();                                  // $counted

            // Only a spine ending in [] is ours. Everything else -- an
            // unbound tail, a PSTR, an improper end -- goes to the host.
            Op(new LocalGet(LC0));
            Op(new Int64Constant(_env.AtomCell(AtomTable.EmptyListId)));
            Op(new Int64NotEqual());
            Op(new BranchIf(0));                            // -> $slow

            // Empty L1: the answer is L2.
            Op(new LocalGet(LAtSlot));
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            OpenIf();
            {
                EmitUnifyTwo(() => RegLoad(2), () => RegLoad(1), pc);
                Op(new Branch(2));                          // -> $done
            }
            CloseNested();

            // ---- room for 2N + 1 cells, or step aside ----
            Op(new LocalGet(LH));
            Op(new LocalGet(LAtSlot));
            Op(new Int32Constant(1));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            EmitDeopt(pc, 19);
            CloseNested();

            Op(new LocalGet(LH));
            Op(new LocalSet(LMetaBase));                    // start
            Op(new LocalGet(LH));
            Op(new LocalGet(LAtSlot));
            Op(new Int32Constant(1));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LH));

            // ---- pass two: write the pairs ----
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            Op(new Int32Constant(0)); Op(new LocalSet(LMetaGuard));  // i
            OpenBlock();                                    // $built
            OpenLoop();                                     // $build
            {
                Op(new LocalGet(LMetaGuard));
                Op(new LocalGet(LAtSlot));
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $built

                // lisIdx = start + 2i
                Op(new LocalGet(LMetaBase));
                Op(new LocalGet(LMetaGuard));
                Op(new Int32Constant(1));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalSet(LT1));

                // heap[lisIdx] = Lis(lisIdx + 1)
                CellStoreDyn(LHeapB, LT1, 0, () =>
                {
                    Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                    Op(new LocalGet(LT1));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new Int64ExtendInt32Unsigned());
                    Op(new Int64Or());
                });

                // heap[lisIdx + 1] = head, where head = heap[cursor.payload]
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT0));
                CellStoreDyn(LHeapB, LT1, 1, () => LoadCopied(() => CellLoadDyn(LHeapB, LT0)));

                // cursor = deref(heap[cursor.payload + 1])
                CellLoadDyn(LHeapB, LT0, 1);
                Op(new LocalSet(LC0));
                Deref();

                Op(new LocalGet(LMetaGuard));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LMetaGuard));
                Op(new Branch(0));                          // -> $build
            }
            CloseNested();                                  // $build
            CloseNested();                                  // $built

            // The last tail is L2 itself.
            Op(new LocalGet(LMetaBase));
            Op(new LocalGet(LAtSlot));
            Op(new Int32Constant(1));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new LocalSet(LT1));
            CellStoreDyn(LHeapB, LT1, 0, () => LoadCopied(() => RegLoad(1)));

            // L3 is the cell at start -- which is already the first pair's
            // LIS -- not Lis(start). Lis() takes a head index, so building
            // one over start wraps the answer in itself: the list came out
            // as [[a,b,c]|a], correct and one level too deep.
            EmitUnifyTwo(() => RegLoad(2),
                         () => CellLoadDyn(LHeapB, LMetaBase), pc);
            Op(new Branch(1));                              // -> $done

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>The widest meta-call the module takes. The callee's
        /// arguments are copied into X registers, and the bank is staged from
        /// a demand computed at compile time, so a runtime arity past this
        /// has nowhere to land: it steps aside instead. Eight covers every
        /// propagator clpfd and clpr post.</summary>
        private const int MaxMetaCallArity = 8;

        /// <summary>call/1 of a goal known only at run time, dispatched inside
        /// the module.
        ///
        /// <para>This is the one thing a module could not do. Every call the
        /// emitter bakes names its callee by a marker, and a marker is
        /// interned by the host from a (functor, address) pair -- it cannot be
        /// computed from a functor -- so a meta-call had no target to jump to
        /// and stepped aside, always. The call-marker table closes exactly
        /// that gap: functor id in, fresh-entry marker out, and from there the
        /// ordinary resume probe takes over unchanged.</para>
        ///
        /// <para>Measured, this is where the deopts were. clpfd's propagation
        /// loop is `clpfd_run([P|Ps]) :- call(P), clpfd_run(Ps)`, one step
        /// aside per propagator: 16,378 in a single queens 12 run, 86% of
        /// every deopt in it, and half of all its chains -- because a deopt
        /// closes the chain and the re-entry pays a fresh staging. clpr's
        /// wakeup drain is the same shape.</para>
        ///
        /// <para>Only a compound goal is taken. An atom goal would need the
        /// functor id of (atom, 0) and the module can read the functor table
        /// but not search it, so those step aside. So does an unmirrored
        /// functor, which reads as arity zero -- impossible for a compound,
        /// and the safe direction.</para></summary>
        /// <param name="tail">A meta-call in tail position inherits our
        /// continuation, so CP is left alone and the goal simply takes our
        /// place. The cut barrier is refreshed either way: a tail call still
        /// enters a new procedure, and a neck_cut there must see B as of this
        /// dispatch.</param>
        /// <param name="barrierFromX1">'$call'/2: X1 carries the barrier the
        /// enclosing call established, which is what a `!` goal commits to and
        /// no further. A predicate goal is still entered with B as of this
        /// dispatch, as any call is; its own cuts reach its own level.</param>
        /// <summary>Stamps which guard sent a meta-call aside into DiagA, so
        /// a decline can be told apart from the other ways to reach the same
        /// deopt. The ABI keeps DiagA for exactly this.</summary>
        private void MetaGuard(int code)
        {
            if (!DebugMetaGuards) return;
            StoreSlot64(WasmAbi.DiagA, () => Op(new Int64Constant(code)));
        }

        private void EmitInlineMetaCall(int pc, int selfFid, bool tail = false,
                                        bool barrierFromX1 = false, int envTrim = 0,
                                        int appended = 0)
        {
            if (MaxMetaCallArity - 1 > _maxRegister) _maxRegister = MaxMetaCallArity - 1;
            EmitFlagsCheck(pc);
            // Decided once, for both arms. The resume cursor at pc + 9 pops
            // the frame this call built, so every path that reaches it must
            // have built one -- the inline cut below jumps straight there,
            // and without its own Allocate it would pop a frame that was
            // never pushed, leaving CP and E holding whatever was on the
            // stack. That is not a failing test, it is a wrong answer.
            bool ownFrame = !tail && !ClauseHasFrame(pc);
            // A last goal that is a predicate returns to the clause's caller: the
            // frame goes before it runs, and what only it held with it.
            Opcode? epilogue = tail ? null : NextOp(pc);
            bool lastGoal = epilogue is Opcode.DeallocateProceed or Opcode.Proceed;

            // A goal the module already open-codes, run on the GOAL's own
            // arguments rather than on registers.
            //
            // The meta-call knows one trick -- jump to a predicate -- so a
            // goal that is not one leaves the module even when the form is
            // already sitting in this file. =/2 is the case that proves it:
            // written in a body it is not a call at all (the WAM lowers it to
            // get/unify, and what survives goes through EmitInlineUnify), but
            // arriving through call/1 it is a term, compiled by nobody, and
            // the host dispatches it by functor. No marker names it and none
            // ever will.
            //
            // A last resort, never a precondition. Tried only where the
            // meta-call has just established that no module covers this goal
            // -- the marker is zero, or the $mqual cache has no row -- which
            // is the path that deopted until now. Putting the chain in front
            // of the marker probe, which is the obvious place, taxes the
            // common case (a goal that is a predicate) with a dozen compares
            // it will never use, to speed up the case that was leaving
            // anyway. The two are exclusive by construction: a form is a
            // builtin, a marker names a predicate, and where a user
            // predicate shadows a builtin name the marker exists and must
            // win.
            //
            // Emitted at both give-up points -- the bare goal's and the one
            // inside $mqual -- because a wrapped goal gives up at the cache
            // probe, and a builtin is never in that cache: the host
            // publishes only the resolutions that end in a jump.
            // `true` and `fail` (the atom in LC0) need no host: one carries
            // on at the next instruction, the other fails here. As builtins
            // they left the module on every call (call(G) with G = true: one
            // exit per call). Only for call/1's own goal: call(true, X) is
            // true/1, which is not this.
            void EmitTrueFailGoal()
            {
                if (appended != 0) return;
                Op(new LocalGet(LC0));
                Op(new Int64Constant(_env.AtomCell(TrueAtomId)));
                Op(new Int64Equal());
                OpenIf();
                {
                    if (ownFrame)
                    {
                        EmitAllocateFrame(0, pc);
                        _metaFrameResume.Add(pc + 9);
                    }
                    GoTo(pc + 9);
                }
                CloseNested();
                Op(new LocalGet(LC0));
                Op(new Int64Constant(_env.AtomCell(FailAtomId)));
                Op(new Int64Equal());
                OpenIf();
                GoFail();
                CloseNested();
            }

            void EmitInlineGoalForm()
            {
                // call/N with arguments to add calls a predicate of another
                // arity: call(A = B, T) is =/3, not the unification.
                if (appended != 0) return;
                // The goal's heap index and its functor cell, in locals of
                // this path's own: the bodies spend LC0-LC2, LT0-LT2 and LDa,
                // Deref spends LC1 on the way, and a body may spend anything
                // else it likes. Borrowing LAt* here was wrong -- get_attr/3's
                // form overwrites LAtSlot with the hash slot it is probing,
                // and Arg(2), which is loaded only after the probe, then read
                // a heap cell picked by a hash. Measured: get_attr answered
                // with a cell from nowhere, and the comparison after it
                // failed. A form body owes this path nothing.
                Op(new LocalGet(LT2));
                Op(new LocalSet(LGoalBase));
                CellLoadDyn(LHeapB, LT2);
                Op(new LocalSet(LGoalCell));

                // Argument i of the goal, straight off the heap. Not copied
                // into X0..Xn-1 first, which is the obvious shape and is
                // wrong: X0 holds the goal, and every form here can hand the
                // instruction back to the host -- by declining to $slow, or
                // by stepping aside from inside -- whereupon the host
                // re-reads the goal out of X0 and finds the goal's first
                // argument instead. The jump path may overwrite those
                // registers precisely because it never comes back.
                Action Arg(int i) => () => CellLoadDyn(LHeapB, LGoalBase, i + 1);

                // A form that cannot decide hands the goal to the host as an
                // ordinary builtin request -- the goal here is a builtin, its
                // registry impl is the real one, and a leaf request keeps the
                // chain open where a deopt closes it and leaves the rest of
                // the clause to the interpreter. The arguments go into the
                // registers only now: this exit runs the goal and resumes at
                // pc + 9, so the instruction is never re-dispatched and X0
                // is not needed again.
                //
                // Only without an own frame. The wasm resume at pc + 9 pops
                // whatever frame the site built, but a builtin that queues a
                // wakeup makes the host close the chain and continue in
                // bytecode at pc + 9 -- where no Deallocate exists, and a
                // frame only the wasm emission knows about would be left
                // under E for the caller to read Y slots out of. A site with
                // a real frame (or in tail position) has no such asymmetry.
                Action? DeclineTo(int builtinId, int arity) => ownFrame
                    ? null
                    : () =>
                    {
                        for (int i = 0; i < arity; i++)
                        {
                            int k = i;
                            RegStore(k, Arg(k));
                        }
                        StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                            _env.EncodeBuiltinId(builtinId, tail ? 0 : envTrim))));
                        StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(
                            tail ? -1 : _env.EncodeAddress(pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    };

                foreach (var (goalFid, builtinId) in _env.MetaCallableBuiltins)
                {
                    Action body;
                    if (_env.IsInlineUnify(builtinId))
                        body = () => EmitUnifyTwo(Arg(0), Arg(1), pc,
                                                  DeclineTo(builtinId, 2));
                    else if (_env.IsInlineCompare(builtinId, out bool negated))
                        body = () => EmitInlineCompare(pc, negated,
                            DeclineTo(builtinId, 2) ?? GoSlow, Arg(0), Arg(1));
                    else if (_env.TryGetInlineTypeTest(builtinId, out var test)
                             && test != WasmTypeTest.None)
                        body = () => EmitInlineTypeTest(test, pc, Arg(0));
                    else if (_env.IsInlineGetAttr(builtinId))
                        body = () => EmitInlineGetAttr(pc,
                            DeclineTo(builtinId, 3) ?? GoSlow, Arg(0), Arg(1), Arg(2));
                    else
                        continue;

                    Op(new LocalGet(LGoalCell));
                    Op(new Int64Constant(_env.FunctorCell(goalFid)));
                    Op(new Int64Equal());
                    OpenIf();
                    {
                        body();
                        // Only now: a form that fails, declines or steps
                        // aside leaves before this point, and the host has to
                        // find the frame exactly as it was.
                        if (ownFrame)
                        {
                            EmitAllocateFrame(0, pc);
                            _metaFrameResume.Add(pc + 9);
                        }
                        GoTo(pc + 9);
                    }
                    CloseNested();
                }
            }

            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            // $slow from any depth: a form that cannot decide falls back to
            // exactly what the goal did before there were forms.
            int slowDepth = _extraDepth;
            void GoSlow() => Op(new Branch((uint)(_extraDepth - slowDepth)));

            LoadSlot32(WasmAbi.CallMarkerBase);
            Op(new LocalSet(LT0));
            Op(new LocalGet(LT0));
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            MetaGuard(1);
            Op(new BranchIf(0));                            // no table -> $slow

            // The goal must be a compound: an atom carries no functor id.
            RegLoad(0); Op(new LocalSet(LC0)); Deref();

            // A bare atom goal is a zero-arity predicate. The module has its
            // atom id and cannot turn (atom, 0) into a functor -- that is a
            // search of the functor table and it can only index -- so the
            // host publishes the marker by atom instead. Measured, this is a
            // third of clpr's remaining deopts: the prelude's disjunction
            // helpers reach their branches through '$call'/2, and those
            // branches are atoms.
            TagOfC0();
            Op(new Int32Constant((int)Tag.Atom));
            Op(new Int32Equal());
            OpenIf();
            {
                // An atom goal is out of reach for call/N. The table
                // below is keyed by atom and names the name/0 predicate;
                // an appending call site wants name/appended, and the
                // module cannot form that functor id -- interning is a
                // search of the functor table and it can only index. So
                // the atom form of call/N still steps aside; only the
                // partially applied (compound) goal is served here.
                if (appended != 0)
                {
                    MetaGuard(13);
                    GoSlow();
                }
                // The goal is `!`. Measured, this is what '$call'/2 carries
                // in clpr: the prelude expands a disjunction into helpers
                // that run each branch through it, and a branch is often the
                // cut itself. It has no marker and never will -- a cut is not
                // a predicate to jump to -- which is why the atom table alone
                // left the deopts where they were.
                //
                // The barrier is the one X1 carries, which is the whole point
                // of '$call'/2: the cut commits no further than the call that
                // established it.
                if (barrierFromX1) EmitCutGoal();

                EmitTrueFailGoal();

                LoadSlot32(WasmAbi.AtomMarkerBase);
                Op(new LocalSet(LT0));
                Op(new LocalGet(LT0));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                MetaGuard(13);
                Op(new BranchIf(1));                        // no table -> $slow

                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));                      // atom id
                Op(new LocalGet(LT1));
                LoadSlot32(WasmAbi.AtomMarkerLength);
                Op(new Int32GreaterThanOrEqualUnsigned());
                MetaGuard(14);
                Op(new BranchIf(1));                        // past it -> $slow

                Op(new LocalGet(LT0));
                Op(new LocalGet(LT1));
                Op(new Int32Constant(2));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int32Load());
                Op(new LocalSet(LAtVal));                   // marker
                Op(new LocalGet(LAtVal));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                MetaGuard(15);
                if (DebugMetaGuards)
                    StoreSlot64(WasmAbi.DiagB, () =>
                    {
                        Op(new LocalGet(LT1));
                        Op(new Int64ExtendInt32Unsigned());
                    });
                Op(new BranchIf(1));                        // uncovered -> $slow

                // No arguments to move, and no two arities to reconcile.
                Op(new Int32Constant(0));
                Op(new LocalSet(LT1));                      // arity
                Op(new Int32Constant(-1));
                Op(new LocalSet(LMetaArity));
                EmitReadBarrier();
                EmitMetaTailOrRequest();
            }
            CloseNested();

            TagOfC0();
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32NotEqual());
            MetaGuard(2);
            Op(new BranchIf(0));                            // -> $slow
            Op(new Int32Constant(0));
            Op(new LocalSet(LKT));                          // no argument to qualify
            Op(new LocalGet(LC0));
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT2));                          // the structure's index
            CellLoadDyn(LHeapB, LT2);
            Op(new LocalSet(LC1));                          // its functor cell

            // '$mqual'(Module, Goal): the goal carries the module of the
            // clause that meta-called it, because a bare functor has to
            // resolve against that module's locals first. The module cannot
            // do that resolution -- it is a walk through a module's locals
            // and imports -- so it reads what the host resolved, out of the
            // inline cache the host fills on the path it was taking anyway.
            // Module:Goal is the same pair to the host, which unwraps both
            // alike and keys the cache by what is inside; a closure a
            // meta_predicate declaration qualified arrives that way, and
            // keyed by ':'/2 the probe never hits.
            //
            // Compared as a cell, never as a baked id: FunctorCell relocates
            // by (name, arity), and a functor id is only valid in the process
            // that interned it.
            EmitIsModuleTag(LC1);
            OpenIf();
            {
                // Module must be a bound atom.
                CellLoadDyn(LHeapB, LT2, 1);
                Op(new LocalSet(LC0));
                Deref();
                TagOfC0();
                Op(new Int32Constant((int)Tag.Atom));
                Op(new Int32NotEqual());
                MetaGuard(6);
                Op(new BranchIf(1));                        // -> $slow
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT0));                      // module atom

                // The goal inside is a compound, or an atom -- which is a
                // predicate of arity 0 before this call site appends to it,
                // and the shape clp(Z)'s maplist/3 actually carries: its
                // goal arrives in a variable holding a bare predicate name.
                // Both key the cache; they differ in what they key by, and
                // in that an atom has no arguments to copy.
                CellLoadDyn(LHeapB, LT2, 2);
                Op(new LocalSet(LC0));
                Deref();

                // A tag inside a tag: a tagged call of a goal that already
                // carries its module (the prelude's wakeup driver, a
                // qualified closure meta-called from its module). The
                // innermost module wins, as on the host; keyed by the outer
                // one the probe never hits. One level is the shape that
                // occurs; a deeper one still resolves, on the host.
                TagOfC0();
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32Equal());
                OpenIf();
                {
                    Op(new LocalGet(LC0));
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LT2));
                    CellLoadDyn(LHeapB, LT2);
                    Op(new LocalSet(LC1));
                    EmitIsModuleTag(LC1);
                    OpenIf();
                    {
                        CellLoadDyn(LHeapB, LT2, 1);
                        Op(new LocalSet(LC0));
                        Deref();
                        TagOfC0();
                        Op(new Int32Constant((int)Tag.Atom));
                        Op(new Int32NotEqual());
                        OpenIf();
                        {
                            MetaGuard(6);
                            GoSlow();
                        }
                        CloseNested();
                        Op(new LocalGet(LC0));
                        Op(new Int64Constant(Cell.PayloadMask));
                        Op(new Int64And());
                        Op(new Int32WrapInt64());
                        Op(new LocalSet(LT0));              // the inner module
                        CellLoadDyn(LHeapB, LT2, 2);
                        Op(new LocalSet(LC0));
                        Deref();
                    }
                    CloseNested();
                }
                CloseNested();
                TagOfC0();
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32Equal());
                OpenIf();
                {
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LMetaAtom));
                    Op(new LocalGet(LC0));
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LT2));                  // the GOAL's index
                    EmitArityCuts();
                    EmitConstructCall(tagged: true);
                    CellLoadDyn(LHeapB, LT2);
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LT1));                  // the goal's functor

                    // The goal's own arity, kept for the cross-check below:
                    // the args are copied out of the goal, but the callee's
                    // width comes from the resolved functor, and the two
                    // have to agree once this site's appended count is in.
                    LoadSlot32(WasmAbi.FunctorTableBase);
                    Op(new LocalGet(LT1));
                    Op(new Int32Constant(3));
                    Op(new Int32ShiftLeft());
                    Op(new Int32Add());
                    Op(new Int64Load());
                    Op(new LocalSet(LC1));                  // the mirror row
                    Op(new LocalGet(LC1));
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LMetaArity));           // goal arity

                    // A compound whose functor has arity zero is an atom goal
                    // to the host, which keys it by atom id (MetaCall.cs:
                    // observedAtomGoal is goalArity == 0). Keyed the same
                    // way here, from the row's atom half; keyed by functor it
                    // never hits. Measured on clp(Z): one such site missed
                    // 2,530 times.
                    Op(new LocalGet(LMetaArity));
                    Op(new Int32EqualZero());
                    OpenIf();
                    {
                        Op(new Int32Constant(1));
                        Op(new LocalSet(LMetaAtom));
                        Op(new LocalGet(LC1));
                        Op(new Int64Constant(32));
                        Op(new Int64ShiftRightUnsigned());
                        Op(new Int32WrapInt64());
                        Op(new LocalSet(LT1));              // the atom id
                    }
                    CloseNested();
                }
                OpenElse();
                {
                    // An atom keys by its atom id. Interning (name, 0) is a
                    // search of the functor table and a module can only
                    // index, so the functor is not available here at all --
                    // which is why the key carries a flag: atom ids and
                    // functor ids share their range.
                    TagOfC0();
                    Op(new Int32Constant((int)Tag.Atom));
                    Op(new Int32NotEqual());
                    OpenIf();
                    {
                        MetaGuard(7);
                        GoSlow();
                    }
                    CloseNested();
                    // A cut the host's distribution tagged with a module.
                    if (barrierFromX1 && appended == 0) EmitCutGoal();
                    // A variable goal in a clause arrives tagged with its
                    // module, so the common call(G) reaches `true` here.
                    EmitTrueFailGoal();
                    Op(new Int32Constant(1));
                    Op(new LocalSet(LMetaAtom));
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LMetaArity));           // no arguments
                    Op(new LocalGet(LC0));
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LT1));                  // the atom id
                }
                CloseNested();

                Op(new LocalGet(LT0));
                Op(new LocalSet(LKH));                      // the module, kept to qualify with
                LoadSlot32(WasmAbi.MetaCacheBase);
                Op(new LocalSet(LMetaBase));
                Op(new LocalGet(LMetaBase));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                MetaGuard(8);
                Op(new BranchIf(1));                        // no cache -> $slow

                // key = ((module + 1) << 36) | (atom << 35)
                //     | (appended << 32) | goalKey
                // -- WasmResumeTable.MetaKey, which this must match word for
                // word. call/N resolves to a wider functor than the goal,
                // and the module cannot derive that id, so the key is what
                // it can form: the goal, whether the goal is an atom, and
                // how many arguments this site appends.
                Op(new LocalGet(LT0));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int64ExtendInt32Signed());
                Op(new Int64Constant(36));
                Op(new Int64ShiftLeft());
                Op(new LocalGet(LMetaAtom));
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Constant(35));
                Op(new Int64ShiftLeft());
                Op(new Int64Or());
                Op(new Int64Constant((long)(appended & 7) << 32));
                Op(new Int64Or());
                Op(new LocalGet(LT1));
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Or());
                Op(new LocalSet(LAtKey));

                // slot = hash(module, goalFunctor, appended) & mask
                Op(new LocalGet(LT0));
                Op(new Int32Constant(unchecked((int)2654435761u)));
                Op(new Int32Multiply());
                Op(new LocalGet(LT1));
                Op(new Int32Constant(unchecked((int)2246822519u)));
                Op(new Int32Multiply());
                Op(new Int32Add());
                if (appended != 0)
                {
                    // Folded as an immediate: appended is known here.
                    Op(new Int32Constant(
                        unchecked((int)((uint)appended * 2166136261u))));
                    Op(new Int32Add());
                }
                // The atom flag is only known at run time, so this one is
                // a multiply rather than an immediate.
                Op(new LocalGet(LMetaAtom));
                Op(new Int32Constant(unchecked((int)2654435789u)));
                Op(new Int32Multiply());
                Op(new Int32Add());
                Op(new LocalSet(LAtSlot));
                Op(new LocalGet(LAtSlot));
                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(15));
                Op(new Int32ShiftRightUnsigned());
                Op(new Int32ExclusiveOr());
                LoadSlot32(WasmAbi.MetaCacheMask);
                Op(new LocalSet(LT0));                      // mask, module spent
                Op(new LocalGet(LT0));
                Op(new Int32And());
                Op(new LocalSet(LAtSlot));
                Op(new LocalGet(LT0));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LMetaGuard));               // one pass, no more

                OpenBlock();                                // $resolved
                OpenLoop();                                 // $probe
                {
                    Op(new LocalGet(LMetaBase));
                    Op(new LocalGet(LAtSlot));
                    Op(new Int32Constant(4));
                    Op(new Int32ShiftLeft());
                    Op(new Int32Add());
                    Op(new LocalSet(LT1));                  // the row
                    Op(new LocalGet(LT1));
                    Op(new Int64Load());
                    Op(new LocalSet(LC1));

                    // An empty slot: the host has not resolved this pair yet.
                    // Step aside, and it will -- and fill the cache doing it.
                    Op(new LocalGet(LC1));
                    Op(new Int64Constant(0));
                    Op(new Int64Equal());
                    OpenIf();
                    {
                        EmitInlineGoalForm();
                        // The key the probe missed with, so the histogram
                        // can name the goal (module, functor or atom) that
                        // keeps going to the host.
                        if (DebugMetaGuards)
                            StoreSlot64(WasmAbi.DiagB, () => Op(new LocalGet(LAtKey)));
                        MetaGuard(9);
                        GoSlow();
                    }
                    CloseNested();

                    Op(new LocalGet(LC1));
                    Op(new LocalGet(LAtKey));
                    Op(new Int64Equal());
                    OpenIf();
                    {
                        Op(new LocalGet(LT1));
                        Op(new Int64Load { Offset = 8 });
                        Op(new LocalSet(LAtKey));           // the key is spent
                        Op(new LocalGet(LAtKey));
                        Op(new Int32WrapInt64());
                        Op(new LocalSet(LT1));              // the resolved functor
                        Op(new LocalGet(LAtKey));
                        Op(new Int64Constant(32));
                        Op(new Int64ShiftRightUnsigned());
                        Op(new Int32WrapInt64());
                        Op(new LocalSet(LKT));              // the arguments to qualify
                        Op(new Branch(2));                  // -> $resolved
                    }
                    CloseNested();

                    Op(new LocalGet(LAtSlot));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    LoadSlot32(WasmAbi.MetaCacheMask);
                    Op(new Int32And());
                    Op(new LocalSet(LAtSlot));
                    Op(new LocalGet(LMetaGuard));
                    Op(new Int32Constant(1));
                    Op(new Int32Subtract());
                    Op(new LocalSet(LMetaGuard));
                    Op(new LocalGet(LMetaGuard));
                    Op(new Int32Constant(0));
                    Op(new Int32Equal());
                    MetaGuard(10);
                    Op(new BranchIf(3));                    // exhausted -> $slow
                    Op(new Branch(0));                      // -> $probe
                }
                CloseNested();                              // $probe
                CloseNested();                              // $resolved
            }
            OpenElse();
            {
                EmitArityCuts();
                EmitConstructCall(tagged: false);
                // ifthen/2 and ifthenelse/3 are control constructs: the host
                // runs them with the barrier, as it does ;/2. The prelude's
                // predicate of the name has a marker, and jumping to it would
                // keep a cut in Then or Else inside it.
                if (appended == 0)
                {
                    Op(new LocalGet(LC1));
                    Op(new Int64Constant(_env.FunctorCell(ControlIfThenFid)));
                    Op(new Int64Equal());
                    Op(new LocalGet(LC1));
                    Op(new Int64Constant(_env.FunctorCell(ControlIfThenElseFid)));
                    Op(new Int64Equal());
                    Op(new Int32Or());
                    OpenIf();
                    {
                        MetaGuard(52);
                        GoSlow();
                    }
                    CloseNested();
                }
                // Not wrapped: the callee is the goal, so there are not two
                // arities to reconcile.
                Op(new Int32Constant(0));
                Op(new LocalSet(LMetaAtom));
                Op(new Int32Constant(-1));
                Op(new LocalSet(LMetaArity));
                Op(new LocalGet(LC1));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));                      // fid
            }
            CloseNested();

            if (DebugMetaGuards)
                StoreSlot64(WasmAbi.DiagB, () =>
                {
                    Op(new LocalGet(LT1));
                    Op(new Int64ExtendInt32Unsigned());
                });

            // marker = callMarkers[fid]; zero means no module covers it, and
            // an id past the table reads as zero for the same reason -- both
            // mean "not a predicate this world compiled", which is the one
            // question that decides between jumping and everything else.
            // The base is re-read rather than held: LT0 was spent inside the
            // $mqual branch, and a mailbox load is cheaper than a local more.
            Op(new LocalGet(LT1));
            LoadSlot32(WasmAbi.CallMarkerLength);
            Op(new Int32GreaterThanOrEqualUnsigned());
            OpenIf();
            {
                Op(new Int32Constant(0));
                Op(new LocalSet(LAtVal));
            }
            OpenElse();
            {
                LoadSlot32(WasmAbi.CallMarkerBase);
                Op(new LocalGet(LT1));
                Op(new Int32Constant(2));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int32Load());
                Op(new LocalSet(LAtVal));                   // marker, to the probe
            }
            CloseNested();
            Op(new LocalGet(LAtVal));
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            OpenIf();
            {
                EmitInlineGoalForm();
                MetaGuard(4);
                GoSlow();
            }
            CloseNested();

            // arity, from the functor table's mirror. An id the host has not
            // mirrored reads as zero, which no compound can be.
            LoadSlot32(WasmAbi.FunctorTableBase);
            Op(new LocalGet(LT1));
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int64Load());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // arity, fid spent
            // Too wide for the registers, or zero -- unless the marker is a
            // builtin's, which has nothing to copy and is requested as is.
            Op(new LocalGet(LT1));
            Op(new Int32Constant(MaxMetaCallArity));
            Op(new Int32GreaterThanUnsigned());
            Op(new LocalGet(LT1));
            Op(new Int32EqualZero());
            Op(new LocalGet(LAtVal));
            Op(new Int32Constant(0));
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new Int32And());
            Op(new Int32Or());
            MetaGuard(5);
            Op(new BranchIf(0));                            // 0, or too wide -> $slow

            // The resolved functor must have the goal's arity plus whatever
            // this call site appends -- call(G, X) resolves to a predicate
            // one wider than G, and call/1 to one exactly as wide. Mangling
            // preserves it, so this only ever fires on a cache that is
            // telling the truth about the wrong pair -- but without it the
            // copy below would read past the goal's arguments and call
            // another predicate with whatever followed them on the heap.
            // Degrading safely should not depend on the wrong answer
            // happening to name a predicate no module covers.
            if (appended != 0)
            {
                Op(new LocalGet(LMetaArity));
                Op(new Int32Constant(0));
                Op(new Int32LessThanSigned());
                MetaGuard(11);
                Op(new BranchIf(0));                        // -> $slow
            }
            Op(new LocalGet(LMetaArity));
            Op(new Int32Constant(0));
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            {
                Op(new LocalGet(LMetaArity));
                if (appended != 0)
                {
                    Op(new Int32Constant(appended));
                    Op(new Int32Add());
                }
                Op(new LocalGet(LT1));
                Op(new Int32NotEqual());
                MetaGuard(11);
                Op(new BranchIf(1));                        // -> $slow
            }
            CloseNested();

            // Last chance: the copy below overwrites X1.
            EmitReadBarrier();
            // The same for the qualification after the copy: three cells for
            // each argument it may wrap.
            Op(new LocalGet(LKT));
            OpenIf();
            {
                Op(new LocalGet(LH));
                Op(new LocalGet(LKT));
                Op(new Int32CountOneBits());
                Op(new Int32Constant(3));
                Op(new Int32Multiply());
                Op(new Int32Add());
                LoadSlot32(WasmAbi.HeapWatermark);
                Op(new Int32GreaterThanOrEqualSigned());
                MetaGuard(19);
                Op(new BranchIf((uint)(_extraDepth - slowDepth)));
            }
            CloseNested();

            // call/N: the arguments to append are sitting in X1..Xappended,
            // and the copy below writes X0 upwards -- so it would eat them
            // before they are placed. Park them above MaxMetaCallArity,
            // which no callee reaches, and put them back once the goal's
            // own arguments are down. Unrolled: appended is known here.
            for (int i = 1; i <= appended; i++)
            {
                int park = MaxMetaCallArity + i - 1;
                if (park > _maxRegister) _maxRegister = park;
                RegStore(park, () => RegLoad(i));
            }

            // The goal's arguments become X0..Xn-1. An atom goal has none
            // and LMetaArity is 0, so this loop runs zero times -- which is
            // what keeps LT2 (not a goal index in that case) unread.
            Op(new Int32Constant(0));
            Op(new LocalSet(LAtSlot));
            OpenBlock();                                    // $copied
            OpenLoop();                                     // $copy
            {
                Op(new LocalGet(LAtSlot));
                Op(new LocalGet(appended != 0 ? LMetaArity : LT1));
                Op(new Int32GreaterThanOrEqualUnsigned());
                Op(new BranchIf(1));                        // -> $copied

                Op(new LocalGet(LRegsB));
                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalGet(LHeapB));
                Op(new LocalGet(LT2));
                Op(new LocalGet(LAtSlot));
                Op(new Int32Add());
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new Int64Store());

                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LAtSlot));
                Op(new Branch(0));                          // -> $copy
            }
            CloseNested();                                  // $copy
            CloseNested();                                  // $copied

            // ...and the appended ones follow them, at X[goalArity + i].
            // The destination is only known at run time, so the address is
            // computed; the source is a parking slot, which is a constant.
            for (int i = 0; i < appended; i++)
            {
                Op(new LocalGet(LRegsB));
                Op(new LocalGet(LMetaArity));
                if (i != 0)
                {
                    Op(new Int32Constant(i));
                    Op(new Int32Add());
                }
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                RegLoad(MaxMetaCallArity + i);
                Op(new Int64Store());
            }

            // From here it is an ordinary call: the callee enters a new
            // procedure, so its cut barrier is refreshed, and CP is the marker
            // that brings it back to the instruction after this one.
            // A non-tail meta-call writes CP, and that is only recoverable
            // when a frame holds the clause's own continuation. A clause
            // whose only call was a builtin has no frame and needs none --
            // so build one here, exactly the shape Allocate/Deallocate
            // already agree on, rather than decline the site. Zero Y slots:
            // its whole job is the saved CP and E.
            //
            // The tail form writes no CP at all -- it inherits ours -- so it
            // needs nothing.
            // The shared tail. A local function and not a copy: both
            // arms -- an atom goal and a compound one -- reach the call
            // the same way, and the frame, the barrier, the CP and the
            // probe are exactly what must not drift between them.
            //
            // Called from inside the atom arm and again at the end, so
            // each arm emits its own copy into its own branch. That is
            // what keeps the compound path at the block depth it was
            // written for: wrapping it to share one copy would shift
            // every branch target in it, and a wrong one there is a
            // hang, not a failed test.
            // X1 carries the barrier only until the goal's arguments are
            // copied over the registers. Check it before that -- and the
            // check has to happen here too, because a barrier the `!` arm
            // cannot use sends the instruction back to the host, which
            // re-reads '$call'(Goal, Barrier) out of X0 and X1. Doing
            // either after the copy hands the host the GOAL'S arguments
            // instead: measured, X0 came back a plain Ref and the goal itself
            // turned up in X1.
            void EmitReadBarrier()
            {
                if (!barrierFromX1) return;
                RegLoad(1); Op(new LocalSet(LC0)); Deref();
                TagOfC0();
                Op(new Int32Constant((int)Tag.Int));
                Op(new Int32NotEqual());
                MetaGuard(12);
                // Conditional: an unconditional br here sent every '$call'/2
                // to the host whatever its barrier, and nothing failed.
                Op(new BranchIf((uint)(_extraDepth - slowDepth)));
            }

            // The goal is `!` (LC0), under '$call'/2: it cuts to the barrier
            // X1 carries and execution goes on at the next instruction, as
            // the host's does.
            void EmitCutGoal()
            {
                Op(new LocalGet(LC0));
                Op(new Int64Constant(_env.AtomCell(CutAtomId)));
                Op(new Int64Equal());
                OpenIf();
                {
                    // A live setup_call_cleanup handler makes a cut run
                    // cleanups, and running one is meta-calling a goal
                    // from inside the cut. That is host work.
                    LoadSlot32(WasmAbi.CleanupReach);
                    Op(new Int32Constant(0));
                    Op(new Int32NotEqual());
                    MetaGuard(16);
                    Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                    // X1 is a cell, and a cell can be a REF chain: the
                    // host reads this barrier through a deref. Taking the
                    // payload raw yields a heap index, which is a small
                    // positive number and therefore a plausible-looking
                    // barrier -- it cuts, just to the wrong place, and
                    // takes the caller's choice points with it.
                    //
                    // Deref works on LC0 and clobbers it. Safe here only
                    // because both ways out of this arm are exits: the
                    // $slow branch re-reads the registers in the host.
                    RegLoad(1);
                    Op(new LocalSet(LC0));
                    Deref();
                    TagOfC0();
                    Op(new Int32Constant((int)Tag.Int));
                    Op(new Int32NotEqual());
                    MetaGuard(12);
                    Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                    EmitCut(() =>
                    {
                        Op(new LocalGet(LC0));
                        Op(new Int32WrapInt64());
                    }, pc);
                    // Symmetry with the calling path: pc + 9 pops a frame.
                    if (ownFrame)
                    {
                        EmitAllocateFrame(0, pc);
                        _metaFrameResume.Add(pc + 9);
                    }
                    // A cut succeeds and execution carries on at the next
                    // instruction, exactly as the host's does.
                    GoTo(pc + 9);
                }
                CloseNested();
            }

            // Under arity_compat a `!` in a condition or a negation of the goal
            // cuts to the call, and the host is the one that finds it
            // (MetaBodyConvert.CutsToTheCall). The goal is the Str at LT2; LC1
            // is left with its functor cell.
            void EmitArityCuts()
            {
                if (barrierFromX1) return;
                LoadSlot32(WasmAbi.WholeFloats);
                OpenIf();
                CellLoadDyn(LHeapB, LT2);
                Op(new LocalSet(LC1));
                bool first = true;
                foreach (var (name, arity) in new[]
                    { (",", 2), (";", 2), ("->", 2), ("*->", 2), ("\\+", 1), ("not", 1), ("once", 1),
                      ("ifthen", 2), ("ifthenelse", 3) })
                {
                    if (arity <= appended) continue;
                    Op(new LocalGet(LC1));
                    Op(new Int64Constant(_env.FunctorCell(Fid(name, arity - appended))));
                    Op(new Int64Equal());
                    if (!first) Op(new Int32Or());
                    first = false;
                }
                if (!first)
                {
                    MetaGuard(53);
                    Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                }
                CloseNested();
            }

            // call/1 or '$call'/2 of a control construct, as the host
            // dispatches it: a tagged construct's two goals take the module,
            // each one already tagged left as it is, and the prelude's helper
            // ('$call_conj'/3 and its kin) is entered with the barrier in X2
            // and B0 = B. An if-then among the goals is distributed into in
            // turn on the host, which this leaves to it. The goal is the Str
            // at LT2, the module LT0. Every check comes before the first
            // write: $slow re-reads the call out of X0 and X1.
            void EmitConstructCall(bool tagged)
            {
                if (appended != 0) return;
                if (!barrierFromX1)
                {
                    CellLoadDyn(LHeapB, LT2);
                    Op(new LocalSet(LC1));
                    EmitIsControl(LC1);
                    OpenIf();
                    EmitPlainSkeletonCheck();
                    CloseNested();
                }
                foreach (var (construct, helper) in BarrierConstructs)
                {
                    CellLoadDyn(LHeapB, LT2);
                    Op(new Int64Constant(_env.FunctorCell(construct)));
                    Op(new Int64Equal());
                    OpenIf();
                    {
                        for (int k = 1; k <= 2; k++)
                        {
                            CellLoadDyn(LHeapB, LT2, k);
                            Op(new LocalSet(LC0));
                            Deref();
                            TagOfC0();
                            Op(new Int32Constant((int)Tag.Str));
                            Op(new Int32Equal());
                            OpenIf();
                            {
                                Op(new LocalGet(LC0));
                                Op(new Int32WrapInt64());
                                Op(new LocalSet(LKBR));
                                CellLoadDyn(LHeapB, LKBR);
                                Op(new LocalSet(LC1));
                                Op(new LocalGet(LC1));
                                Op(new Int64Constant(_env.FunctorCell(IfThenFid)));
                                Op(new Int64Equal());
                                Op(new LocalGet(LC1));
                                Op(new Int64Constant(_env.FunctorCell(SoftIfThenFid)));
                                Op(new Int64Equal());
                                Op(new Int32Or());
                                MetaGuard(36);
                                Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                            }
                            CloseNested();
                        }
                        if (barrierFromX1)
                        {
                            RegLoad(1); Op(new LocalSet(LC0)); Deref();
                            TagOfC0();
                            Op(new Int32Constant((int)Tag.Int));
                            Op(new Int32NotEqual());
                            MetaGuard(12);
                            Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                        }
                        if (tagged)
                        {
                            Op(new LocalGet(LH));
                            Op(new Int32Constant(6));
                            Op(new Int32Add());
                            LoadSlot32(WasmAbi.HeapWatermark);
                            Op(new Int32GreaterThanOrEqualSigned());
                            MetaGuard(19);
                            Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                        }

                        // X2: the barrier X1 carries, or B when the goal came
                        // in a variable -- it is call(V) then (7.6.2), as the
                        // host's dispatcher has it. call/1's is always B: its
                        // goal is opaque to a cut inside it.
                        if (!barrierFromX1)
                            RegStore(2, () => IntCell(() => Op(new LocalGet(LB))));
                        else
                        {
                            RegLoad(0);
                            Op(new LocalSet(LC2));
                            Op(new LocalGet(LC2));
                            Op(new Int64Constant(60));
                            Op(new Int64ShiftRightUnsigned());
                            Op(new Int32WrapInt64());
                            Op(new LocalSet(LKBW));
                            Op(new LocalGet(LKBW));
                            Op(new Int32Constant((int)Tag.Ref));
                            Op(new Int32Equal());
                            Op(new LocalGet(LKBW));
                            Op(new Int32Constant((int)Tag.AttVar));
                            Op(new Int32Equal());
                            Op(new Int32Or());
                            OpenIf();
                            RegStore(2, () => IntCell(() => Op(new LocalGet(LB))));
                            OpenElse();
                            RegStore(2, () => Op(new LocalGet(LC0)));
                            CloseNested();
                        }

                        for (int k = 0; k < 2; k++)
                        {
                            CellLoadDyn(LHeapB, LT2, k + 1);
                            Op(new LocalSet(LC2));                  // the goal, raw
                            if (tagged) EmitTagWithModule();
                            RegStore(k, () => Op(new LocalGet(LC2)));
                        }
                        Op(new Int32Constant(_env.EncodeCallTarget(helper)));
                        Op(new LocalSet(LAtVal));
                        EmitMetaTail();
                    }
                    CloseNested();
                }
            }

            // call/1 converts its goal as a body before any of it runs
            // (7.6.2, 7.8.3): a variable in a goal position becomes call(V), a
            // position reached through a REF is normalized, and a goal that is
            // not callable is a type error of the whole. A skeleton with none
            // of them converts to itself, so the module may enter the helper;
            // anything else goes to the host, which converts. Walked down the
            // right spine, so a construct on the left goes to the host too, as
            // does a qualifier inside: both would need a stack to follow.
            // Reads only, LKBR and LKBW and LC1.
            void EmitPlainSkeletonCheck()
            {
                Op(new LocalGet(LT2));
                Op(new LocalSet(LKBR));                     // the node
                OpenBlock();                                // $plain
                OpenLoop();                                 // $node
                {
                    // The left goal: an atom, or a compound that is a goal.
                    CellLoadDyn(LHeapB, LKBR, 1);
                    Op(new LocalSet(LC1));
                    EmitLeafTag();
                    Op(new Int32Constant((int)Tag.Atom));
                    Op(new Int32NotEqual());
                    OpenIf();
                    {
                        Op(new LocalGet(LKBW));
                        Op(new Int32Constant((int)Tag.Str));
                        Op(new Int32NotEqual());
                        MetaGuard(37);
                        Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                        Op(new LocalGet(LC1));
                        Op(new Int32WrapInt64());
                        Op(new LocalSet(LKBW));
                        CellLoadDyn(LHeapB, LKBW);
                        Op(new LocalSet(LC1));
                        EmitIsControl(LC1);
                        EmitIsModuleTag(LC1);
                        Op(new Int32Or());
                        MetaGuard(37);
                        Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                    }
                    CloseNested();

                    // The right goal: an atom ends the walk, a construct
                    // continues it, any other compound is a goal.
                    CellLoadDyn(LHeapB, LKBR, 2);
                    Op(new LocalSet(LC1));
                    EmitLeafTag();
                    Op(new Int32Constant((int)Tag.Atom));
                    Op(new Int32Equal());
                    Op(new BranchIf(1));                    // -> $plain
                    Op(new LocalGet(LKBW));
                    Op(new Int32Constant((int)Tag.Str));
                    Op(new Int32NotEqual());
                    MetaGuard(37);
                    Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                    Op(new LocalGet(LC1));
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LKBR));
                    CellLoadDyn(LHeapB, LKBR);
                    Op(new LocalSet(LC1));
                    EmitIsModuleTag(LC1);
                    MetaGuard(37);
                    Op(new BranchIf((uint)(_extraDepth - slowDepth)));
                    EmitIsControl(LC1);
                    Op(new BranchIf(0));                    // -> $node
                }
                CloseNested();                              // $node
                CloseNested();                              // $plain
            }

            // LKBW: the tag of the raw cell in LC1.
            void EmitLeafTag()
            {
                Op(new LocalGet(LC1));
                Op(new Int64Constant(60));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKBW));
                Op(new LocalGet(LKBW));
            }

            // LC2 tagged '$mqual'(LT0, LC2), unless it carries a tag: the
            // innermost one resolves, so another outside it changes nothing
            // (MetaBodyConvert.TagModule). An attributed variable is
            // referenced, not copied.
            void EmitTagWithModule()
            {
                Op(new LocalGet(LC2));
                Op(new LocalSet(LC0));
                Deref();
                Op(new Int32Constant(0));
                Op(new LocalSet(LKBW));                     // tagged already
                TagOfC0();
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32Equal());
                OpenIf();
                {
                    Op(new LocalGet(LC0));
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LKBR));
                    CellLoadDyn(LHeapB, LKBR);
                    Op(new LocalSet(LC1));
                    EmitIsModuleTag(LC1);
                    Op(new LocalSet(LKBW));
                }
                CloseNested();
                Op(new LocalGet(LKBW));
                Op(new Int32EqualZero());
                OpenIf();
                {
                    Op(new LocalGet(LC2));
                    Op(new Int64Constant(60));
                    Op(new Int64ShiftRightUnsigned());
                    Op(new Int64Constant((long)Tag.AttVar));
                    Op(new Int64Equal());
                    OpenIf();
                    {
                        Op(new LocalGet(LC2));
                        Op(new Int64Constant(Cell.PayloadMask));
                        Op(new Int64And());
                        Op(new LocalSet(LC2));
                    }
                    CloseNested();
                    CellStoreDyn(LHeapB, LH, 0,
                        () => Op(new Int64Constant(_env.FunctorCell(_env.MqualFunctorId))));
                    CellStoreDyn(LHeapB, LH, 1, () => TaggedI32(LT0, Tag.Atom));
                    CellStoreDyn(LHeapB, LH, 2, () => Op(new LocalGet(LC2)));
                    TaggedI32(LH, Tag.Str);
                    Op(new LocalSet(LC2));
                    Op(new LocalGet(LH));
                    Op(new Int32Constant(3));
                    Op(new Int32Add());
                    Op(new LocalSet(LH));
                }
                CloseNested();
            }

            void EmitMetaTail()
            {
                if (lastGoal)
                {
                    if (epilogue == Opcode.DeallocateProceed) EmitDeallocate();
                }
                else if (ownFrame)
                {
                    EmitAllocateFrame(0, pc);
                    _metaFrameResume.Add(pc + 9);
                }
                // B as of this dispatch, for '$call'/2 too: the callee is
                // entered as any call enters it, and its own cuts commit to
                // its own level, as the host's dispatcher and every call site
                // here have it. The barrier X1 carries is what a `!` goal
                // cuts to (the arm above); handed to a predicate goal it would
                // let the callee's neck cut prune the choice points of the
                // conjunction's earlier pieces.
                StoreSlotFromI32Local(WasmAbi.CutBarrier, LB);
                if (!tail && !lastGoal)
                {
                    Op(new Int32Constant(_env.EncodeReturnMarker(selfFid, pc + 9)));
                    Op(new LocalSet(LCP));
                }

                // The watermark guard first, for the same reason every other call
                // has one: at or past it the host owes a collection, and staying
                // inside wasm would skip the boundary where it happens.
                Op(new LocalGet(LH));
                LoadSlot32(WasmAbi.HeapWatermark);
                Op(new Int32LessThanSigned());
                OpenIf();
                EmitResumeProbe(LAtVal);
                CloseNested();
                StoreSlot64(WasmAbi.Pc, () =>
                {
                    Op(new LocalGet(LAtVal));
                    Op(new Int64ExtendInt32Unsigned());
                });
                EmitReturn(WasmVerdict.SuccessTailCall);
            }

            // A negative marker names a direct builtin (WasmResumeTable.
            // PublishBuiltin): the goal's arguments are in X0.. by now, so
            // this is exactly the request a call_builtin site makes, and the
            // chain stays open for the host to resume at pc + 9. The frame
            // is the one the jump arm would build, for the same reason it
            // builds it: pc + 9 pops one.
            void EmitMetaTailOrRequest()
            {
                Op(new LocalGet(LAtVal));
                Op(new Int32Constant(0));
                Op(new Int32LessThanSigned());
                OpenIf();
                {
                    // The forms first, on the registers: a builtin the
                    // module open-codes (=/2, the comparisons, the type
                    // tests, get_attr/3) is answered here and never leaves.
                    // The arguments are X0.. whatever the goal's shape was
                    // -- a compound, an atom this site appends to, either
                    // one under '$mqual' -- and the builtin is named by the
                    // marker, so the match is on its id; the goal's functor
                    // cell is no use here, under '$mqual' it is the
                    // wrapper's. Measured on clp(Z): include(var, Vs, ...)
                    // meta-calls var/1 as an atom plus one argument, 6,899
                    // requests on queens24 with the forms keyed by goal.
                    //
                    // A form that cannot decide declines to the request,
                    // never to $slow: X0 no longer holds the goal, and the
                    // host's re-dispatch of this instruction would read the
                    // first argument as it.
                    void Request(int builtinId)
                    {
                        if (ownFrame)
                        {
                            EmitAllocateFrame(0, pc);
                            _metaFrameResume.Add(pc + 9);
                        }
                        StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                            _env.EncodeBuiltinId(builtinId, tail ? 0 : envTrim))));
                        StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(
                            tail ? -1 : _env.EncodeAddress(pc + 9))));
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    }
                    foreach (var (_, builtinId) in _env.MetaCallableBuiltins)
                    {
                        Action body;
                        if (_env.IsInlineUnify(builtinId))
                            body = () => EmitUnifyTwo(() => RegLoad(0), () => RegLoad(1), pc,
                                                      () => Request(builtinId));
                        else if (_env.IsInlineCompare(builtinId, out bool negated))
                            body = () => EmitInlineCompare(pc, negated, () => Request(builtinId));
                        else if (_env.TryGetInlineTypeTest(builtinId, out var test)
                                 && test != WasmTypeTest.None)
                            body = () => EmitInlineTypeTest(test, pc);
                        else if (_env.IsInlineGetAttr(builtinId))
                            body = () => EmitInlineGetAttr(pc, () => Request(builtinId));
                        else if (_env.IsInlineArg(builtinId))
                            body = () => EmitInlineArg(pc, () => Request(builtinId));
                        else if (_env.IsInlineCompare3(builtinId))
                            body = () => EmitInlineCompare3(pc, () => Request(builtinId));
                        else if (_env.ArithCompareOf(builtinId) is var rel
                                 && rel != WasmArithCompare.None)
                            body = () => EmitInlineArithCompare(pc, rel, () => Request(builtinId));
                        else
                            continue;
                        Op(new LocalGet(LAtVal));
                        Op(new Int32Constant(-(builtinId + 1)));
                        Op(new Int32Equal());
                        OpenIf();
                        {
                            body();
                            if (ownFrame)
                            {
                                EmitAllocateFrame(0, pc);
                                _metaFrameResume.Add(pc + 9);
                            }
                            GoTo(pc + 9);
                        }
                        CloseNested();
                    }
                    if (ownFrame)
                    {
                        EmitAllocateFrame(0, pc);
                        _metaFrameResume.Add(pc + 9);
                    }
                    StoreSlot64(WasmAbi.BuiltinId, () =>
                    {
                        Op(new Int32Constant(-1));
                        Op(new LocalGet(LAtVal));
                        Op(new Int32Subtract());            // -(marker) - 1: the id
                        Op(new Int64ExtendInt32Unsigned());
                        Op(new Int64Constant((long)(tail ? 0 : envTrim) << 32));
                        Op(new Int64Or());
                    });
                    StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(
                        tail ? -1 : _env.EncodeAddress(pc + 9))));
                    EmitReturn(WasmVerdict.BuiltinRequest);
                }
                OpenElse();
                EmitMetaTail();
                CloseNested();
            }

            EmitQualifyMetaArgs();
            EmitMetaTailOrRequest();

            CloseNested();                                  // $slow
            EmitDeopt(pc, DeoptStamped);
            CloseNested();                                  // $done
        }

        /// <summary>=/2 open-coded: X0 against X1 through the same two-cell
        /// unify every get_value uses (immediates inline, compounds through
        /// the general unifier, attvars deopt). No host round-trip.</summary>
        private void EmitInlineUnify(int pc, Action? emitEscape = null)
        {
            EmitFlagsCheck(pc);
            EmitUnifyTwo(() => RegLoad(0), () => RegLoad(1), pc, emitEscape);
        }

        /// <summary>Tags for which term identity is cell identity, so a pair
        /// can be decided without descending: an unbound variable, an
        /// attributed variable, an atom, a small integer.
        ///
        /// <para>ATTVAR belongs here and is the whole reason this got widened.
        /// The engine normalises an attributed variable to a REF at its home
        /// before comparing, so == judges it by identity like any variable --
        /// and clpfd's variables are all attributed, which is why queens 12
        /// left the module 16,793 times for ==/2 and failed 16,763 of
        /// them.</para>
        ///
        /// <para>Not here, each for its own reason: a float, a bignum and a
        /// rational are boxed, so equal values sit in different cells; a
        /// compound has to be walked; a PSTR is excluded for a subtler reason
        /// still.</para></summary>
        private const int SimpleTagMask =
            (1 << (int)Tag.Ref) | (1 << (int)Tag.AttVar)
            | (1 << (int)Tag.Atom) | (1 << (int)Tag.Int);

        /// <summary>A PSTR can normalise to a cell of another tag: a
        /// zero-length one is its own tail, so it compares equal to the atom
        /// [] despite the tags. Deciding such a pair by tags would answer
        /// false, so a PSTR on either side goes to the host whatever the
        /// other side is.
        ///
        /// <para>Untested, and deliberately kept: no Prolog-level query found
        /// reaches == with a zero-length PSTR still in a register, because
        /// unification materialises the tail first, and removing this guard
        /// does not turn any test red. It stays because the cell state is
        /// real -- NormalizeEmptyPstr exists precisely so that every
        /// comparison, type test and ordering collapses it, rather than the
        /// producers never making one -- and a module reads a register
        /// directly, with no consumer in between to normalise it.</para>
        /// </summary>
        private const int PstrTagMask = 1 << (int)Tag.Pstr;

        /// <summary>Term identity (<c>==/2</c> / <c>\==/2</c>), decided inside
        /// the module whenever cells alone can decide it.
        ///
        /// <para>Two rules, and between them they cover nearly everything the
        /// solvers ask. Identical cells are identical terms, always. And when
        /// the cells differ, if either side has a tag whose identity is cell
        /// identity (<see cref="SimpleTagMask"/>) the terms differ -- such a
        /// cell is never list-like, so the engine reaches its tag test, and
        /// there either the tags differ or both sides are compared as
        /// cells.</para>
        ///
        /// <para>Over the old form (Atom or Int on both sides) that adds
        /// variables, which is where the exits actually were, and every mixed
        /// pair: a variable against a compound now decides instead of leaving.
        /// Floats, bignums, rationals, two compounds, and anything touching a
        /// PSTR still go to <paramref name="emitBuiltinExit"/>.</para></summary>
        /// <param name="load0">Where argument 0 comes from. Null means the
        /// register a static call site would have put it in. A meta-called
        /// goal passes heap loads instead, and must: this form can decline or
        /// step aside, and both hand the instruction back to the host, which
        /// re-reads the goal out of X0. Writing the arguments into the
        /// registers first would have destroyed it.</param>
        /// <param name="load1">Where argument 1 comes from. Null means the
        /// register a static call site would have put it in. A meta-called
        /// goal passes heap loads instead, and must: this form can decline or
        /// step aside, and both hand the instruction back to the host, which
        /// re-reads the goal out of X0. Writing the arguments into the
        /// registers first would have destroyed it.</param>
        private void EmitInlineCompare(int pc, bool negated, Action emitBuiltinExit,
                                      Action? load0 = null, Action? load1 = null)
        {
            EmitFlagsCheck(pc);
            (load0 ?? (() => RegLoad(0)))(); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LC2));
            (load1 ?? (() => RegLoad(1)))(); Op(new LocalSet(LC0)); Deref();

            // (mask >>> tag) & 1: one shift and one and, against four compares,
            // and the tags are not adjacent so a range test is out.
            void TagIn(uint cellLocal, int mask)
            {
                Op(new Int32Constant(mask));
                Op(new LocalGet(cellLocal));
                Op(new Int64Constant(60));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int32WrapInt64());
                Op(new Int32ShiftRightUnsigned());
                Op(new Int32Constant(1));
                Op(new Int32And());
            }

            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            // The same cell is the same term, whatever its tag.
            Op(new LocalGet(LC2));
            Op(new LocalGet(LC0));
            Op(new Int64Equal());
            OpenIf();
            if (negated) GoFail();                          // \==: identical -> fail
            else Op(new Branch(2));                         // ==: identical -> done
            CloseNested();

            // Different cells: decidable when one side is simple and neither
            // side is a PSTR.
            TagIn(LC2, SimpleTagMask);
            TagIn(LC0, SimpleTagMask);
            Op(new Int32Or());
            TagIn(LC2, PstrTagMask);
            TagIn(LC0, PstrTagMask);
            Op(new Int32Or());
            Op(new Int32Constant(0));
            Op(new Int32Equal());                           // no PSTR involved
            Op(new Int32And());
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            OpenIf();
            {
                // Two compounds, or a PSTR on either side: the comparator
                // (module function K+3) walks them over a worklist above the
                // stack top, the way the unifier does. Returns 0 different /
                // 1 identical / 2 deopt, and moves no scalar -- it binds
                // nothing and trails nothing, so a step-aside mid-walk costs
                // only the walk.
                StoreSlotFromI32Local(WasmAbi.StackTop, LST);
                Op(new LocalGet(LC2));
                Op(new LocalGet(LC0));
                Op(new LocalGet(0));
                Op(new WebAssembly.Instructions.Call(UseHelper(IdentityIndex)));
                Op(new LocalSet(LT0));
                Op(new LocalGet(LT0));
                Op(new Int32Constant(2));
                Op(new Int32Equal());
                Op(new BranchIf(1));                        // -> $slow
                Op(new LocalGet(LT0));
                Op(new Int32Constant(1));
                Op(new Int32Equal());
                OpenIf();
                if (negated) GoFail();                      // \==: identical -> fail
                else Op(new Branch(3));                     // ==: identical -> done
                CloseNested();
            }
            CloseNested();

            if (negated) Op(new Branch(1));                 // \==: different -> done
            else GoFail();                                  // ==: different -> fail

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>get_attr/3 answered from the attribute image in linear
        /// memory (WasmAbi.AttrTableBase), instead of stepping out to the
        /// host.
        ///
        /// <para>It is the largest single source of builtin exits measured:
        /// 12,600 in a clpr run against 6,000 for the next one. Only 1,200 of
        /// those FAIL, which is why the image had to be built -- open-coding
        /// just the failing path would have erased under a tenth of them.</para>
        ///
        /// <para>The probe is the host's, instruction for instruction: hash,
        /// then walk, stopping at an empty slot and stepping over tombstones.
        /// It is bounded by the table size. The image's load factor
        /// guarantees an empty slot exists, so the bound is unreachable by
        /// construction -- it is there because the alternative to a wrong
        /// image is a module that never returns, and a wrong answer is
        /// recoverable while a hang is not.</para>
        ///
        /// <para>Everything narrow falls back to <paramref
        /// name="emitBuiltinExit"/>: no image staged, a non-attvar first
        /// argument, an unbound or non-atom module. The builtin's errors and
        /// its allocation for a non-variable stay the engine's, which is what
        /// keeps this a speed change and not a semantic one. A miss, though,
        /// is answered here: no attribute means fail, and that needs nothing
        /// the module does not have.</para></summary>
        /// <param name="load0">Where argument 0 comes from. Null means the
        /// register a static call site would have put it in. A meta-called
        /// goal passes heap loads instead, and must: this form can decline or
        /// step aside, and both hand the instruction back to the host, which
        /// re-reads the goal out of X0. Writing the arguments into the
        /// registers first would have destroyed it.</param>
        /// <param name="load1">Where argument 1 comes from. Null means the
        /// register a static call site would have put it in. A meta-called
        /// goal passes heap loads instead, and must: this form can decline or
        /// step aside, and both hand the instruction back to the host, which
        /// re-reads the goal out of X0. Writing the arguments into the
        /// registers first would have destroyed it.</param>
        /// <param name="load2">Where argument 2 comes from. Null means the
        /// register a static call site would have put it in. A meta-called
        /// goal passes heap loads instead, and must: this form can decline or
        /// step aside, and both hand the instruction back to the host, which
        /// re-reads the goal out of X0. Writing the arguments into the
        /// registers first would have destroyed it.</param>
        /// <param name="missIsFailure">What "no such attribute" means. For
        /// a read it is the answer -- get_attr/3 fails, and answering that
        /// without leaving is most of why the probe exists. For a write it
        /// is an insert, which is a different operation on an
        /// open-addressed table and belongs to the host, so the probe
        /// declines instead. Getting this backwards makes a put FAIL, which
        /// is not a shape any caller is prepared for.</param>
        private void EmitInlineGetAttr(int pc, Action emitBuiltinExit,
                                      Action? load0 = null, Action? load1 = null,
                                      Action? load2 = null, Action? onValue = null,
                                      bool missIsFailure = true)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            // No image: the host still knows how to do this.
            LoadSlot32(WasmAbi.AttrTableBase);
            Op(new LocalSet(LT0));
            Op(new LocalGet(LT0));
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            MetaGuard(40);
            Op(new BranchIf(0));                            // -> $slow

            // A1 first, and the order is the contract, not a preference.
            // The builtin resolves the module before it ever looks the
            // attribute up, so get_attr(Var, NotAnAtom, V) raises whatever
            // A0 is. Deciding A0 first would let the fail arm below answer
            // "no" to a call that owes an error.
            //
            // A bound atom, then: an unbound or non-atom module is an error,
            // and errors are the host's.
            (load1 ?? (() => RegLoad(1)))(); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Atom));
            Op(new Int32NotEqual());
            MetaGuard(41);
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // module atom id
            Op(new LocalGet(LT1));
            Op(new LocalSet(LAtMod));                       // and kept, for a writer

            Op(new Int32Constant(0));
            Op(new LocalSet(LAtPromote));

            // A0 must be an attributed variable -- or, for a writer, a plain
            // one it promotes. Its payload is its home either way.
            (load0 ?? (() => RegLoad(0)))(); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.AttVar));
            Op(new Int32NotEqual());
            OpenIf();
            {
                // A plain unbound variable carries no attributes at all --
                // carrying one is what makes a variable an ATTVAR -- so
                // get_attr on it fails, in every module, and answering that
                // needs nothing the module does not already have. Measured
                // in the browser: clpr left the module 400 times for this
                // and failed all 400, one host round trip each to be told
                // no.
                //
                // Anything else is still the host's: a bound first argument
                // is the builtin's own business, error or fail.
                TagOfC0();
                Op(new Int32Constant((int)Tag.Ref));
                Op(new Int32Equal());
                OpenIf();
                if (missIsFailure) GoFail();
                else
                {
                    // A writer promotes it. The home is the same field it
                    // would be for an attributed variable, so the probe
                    // below runs unchanged and finds nothing -- unless a
                    // reused slot left an orphan row, which the count says
                    // and the write declines on.
                    Op(new Int32Constant(1));
                    Op(new LocalSet(LAtPromote));
                }
                CloseNested();
                Op(new LocalGet(LAtPromote));
                Op(new Int32EqualZero());
                MetaGuard(42);
                Op(new BranchIf(1));                        // still bound -> $slow
            }
            CloseNested();
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LAtVal));                       // home, for now
            Op(new LocalGet(LAtVal));
            Op(new LocalSet(LAtHome));                      // and home, kept

            // key = ((home + 1) << 32) | (uint)module
            Op(new LocalGet(LAtVal));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new Int64ExtendInt32Signed());
            Op(new Int64Constant(32));
            Op(new Int64ShiftLeft());
            Op(new LocalGet(LT1));
            Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Or());
            Op(new LocalSet(LAtKey));

            // slot = ((home * 2654435761 + module * 2246822519) ^ (h >>> 15)) & mask
            Op(new LocalGet(LAtVal));
            Op(new Int32Constant(unchecked((int)2654435761u)));
            Op(new Int32Multiply());
            Op(new LocalGet(LT1));
            Op(new Int32Constant(unchecked((int)2246822519u)));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LAtSlot));
            Op(new LocalGet(LAtSlot));
            Op(new LocalGet(LAtSlot));
            Op(new Int32Constant(15));
            Op(new Int32ShiftRightUnsigned());
            Op(new Int32ExclusiveOr());
            LoadSlot32(WasmAbi.AttrTableMask);
            Op(new LocalSet(LT1));                          // mask, module id spent
            Op(new LocalGet(LT1));
            Op(new Int32And());
            Op(new LocalSet(LAtSlot));

            // The bound: one pass over the table and no more.
            Op(new LocalGet(LT1));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LT2));
            Op(new Int32Constant(0));
            Op(new LocalSet(LAtIns));
            Op(new Int32Constant(0));
            Op(new LocalSet(LAtFresh));

            OpenBlock();                                    // $found
            OpenLoop();                                     // $probe
            {
                // k = image[slot].key
                Op(new LocalGet(LT0));
                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(4));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalSet(LT1));                      // the row's address
                Op(new LocalGet(LT1));
                Op(new Int64Load());
                Op(new LocalSet(LC1));

                // An empty slot ends the probe: no such attribute. For a
                // reader that is the answer. For a writer it is an insert,
                // and this is where it would go -- unless a tombstone came
                // first, which is the cheaper slot and takes no new room.
                Op(new LocalGet(LC1));
                Op(new Int64Constant(0));
                Op(new Int64Equal());
                OpenIf();
                if (missIsFailure) GoFail();
                else
                {
                    Op(new LocalGet(LAtIns));
                    Op(new Int32EqualZero());
                    OpenIf();
                    {
                        Op(new LocalGet(LT1));
                        Op(new LocalSet(LAtIns));
                        Op(new Int32Constant(1));
                        Op(new LocalSet(LAtFresh));
                    }
                    CloseNested();
                    // Not found: no row to update, and LAtRow says so.
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LAtRow));
                    Op(new Int32Constant(-1));
                    Op(new LocalSet(LAtVal));
                    Op(new Branch(2));                      // -> $found
                }
                CloseNested();

                // A hit: take the value and leave.
                Op(new LocalGet(LC1));
                Op(new LocalGet(LAtKey));
                Op(new Int64Equal());
                OpenIf();
                {
                    Op(new LocalGet(LT1));
                    Op(new LocalSet(LAtRow));               // the row, for a writer
                    Op(new LocalGet(LT1));
                    Op(new Int64Load { Offset = 8 });
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LAtVal));
                    Op(new Branch(2));                      // -> $found
                }
                CloseNested();

                // A tombstone is where a row could go, and the first one
                // is where it would: reusing it shortens nothing but costs
                // nothing either, which is why the host does not count it
                // against the load factor and neither does this.
                Op(new LocalGet(LC1));
                Op(new Int64Constant(-1));
                Op(new Int64Equal());
                Op(new LocalGet(LAtIns));
                Op(new Int32EqualZero());
                Op(new Int32And());
                OpenIf();
                {
                    Op(new LocalGet(LT1));
                    Op(new LocalSet(LAtIns));
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LAtFresh));
                }
                CloseNested();

                // A tombstone or another key: step over it.
                LoadSlot32(WasmAbi.AttrTableMask);
                Op(new LocalSet(LT1));
                Op(new LocalGet(LAtSlot));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalGet(LT1));
                Op(new Int32And());
                Op(new LocalSet(LAtSlot));

                Op(new LocalGet(LT2));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LT2));
                Op(new LocalGet(LT2));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                Op(new BranchIf(2));                        // exhausted -> $slow
                Op(new Branch(0));                          // -> $probe
            }
            CloseNested();                                  // $probe
            CloseNested();                                  // $found

            // Value in hand: unify A2 with the attribute term, exactly as
            // UnifyRegisterWithHeapAt does. The general shapes inside step
            // aside on their own, so semantics stay the engine's.
            // get_attr/3 unifies A2 with the attribute term, exactly as
            // UnifyRegisterWithHeapAt does; '$get_from_attr_list'/3 passes a
            // walk of the list that term is. Everything above -- the image,
            // the module, the attributed variable, the probe -- is the same
            // question and is asked once.
            if (onValue is null)
                EmitUnifyTwo(load2 ?? (() => RegLoad(2)),
                             () => CellLoadDyn(LHeapB, LAtVal), pc);
            else
                onValue();
            Op(new Branch(1));                              // -> $done

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }


        /// <summary>The tail of <c>'$get_from_attr_list'(V, Module, Attr)</c>:
        /// the probe has left the module's attribute list in LAtVal, and this
        /// walks it for the element sharing Attr's functor and unifies with
        /// that element.
        ///
        /// <para>Attr must be a compound, and that restriction is what makes
        /// the walk total rather than partial. The builtin keys on the
        /// functor, and a functor of arity one or more can never be the
        /// arity-zero functor an atom keys on, so every element that is not
        /// a compound is a skip -- not a question this has to hand back. An
        /// atom or a constant Attr steps aside instead.</para></summary>
        private void EmitAttrListWalk(int pc)
        {
            // Attr keys the walk two ways, both the builtin's own: a
            // compound on its functor, any other bound term on itself --
            // one cell comparison, exactly as the host compares an atom's
            // identity, an integer's value, a float's pointer. Unbound is
            // an error, and errors are the host's.
            RegLoad(2); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new LocalSet(LT1));
            Op(new LocalGet(LT1));
            Op(new Int32EqualZero());
            Op(new LocalGet(LT1));
            Op(new Int32Constant((int)Tag.AttVar));
            Op(new Int32Equal());
            Op(new Int32Or());
            Op(new BranchIf(0));                            // unbound -> $slow
            Op(new LocalGet(LC0));
            Op(new LocalSet(LU0));                          // Attr's cell, kept
            Op(new LocalGet(LT1));
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32Equal());
            Op(new LocalSet(LAtKind));

            Op(new LocalGet(LAtKind));
            OpenIf();
            {
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));
                CellLoadDyn(LHeapB, LT1);
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT0Alt));                   // Attr's functor id
                // Arity zero means the host never mirrored the id.
                LoadSlot32(WasmAbi.FunctorTableBase);
                Op(new LocalGet(LT0Alt));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new Int32WrapInt64());
                Op(new Int32EqualZero());
                Op(new BranchIf(1));                        // -> $slow
            }
            CloseNested();

            CellLoadDyn(LHeapB, LAtVal);
            Op(new LocalSet(LC0)); Deref();

            OpenBlock();                                    // $found
            OpenLoop();                                     // $step
            {
                // Off the end of the list: no such attribute, so FAIL. The
                // builtin is semidet and the first functor match decides.
                TagOfC0();
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32NotEqual());
                OpenIf();
                GoFail();
                CloseNested();

                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));                      // the pair

                CellLoadDyn(LHeapB, LT1);
                Op(new LocalSet(LC0)); Deref();
                Op(new LocalGet(LAtKind));
                OpenIf(BlockType.Int32);
                {
                    TagOfC0();
                    Op(new Int32Constant((int)Tag.Str));
                    Op(new Int32Equal());
                    OpenIf(BlockType.Int32);
                    {
                        Op(new LocalGet(LC0));
                        Op(new Int64Constant(Cell.PayloadMask));
                        Op(new Int64And());
                        Op(new Int32WrapInt64());
                        Op(new LocalSet(LT2));
                        CellLoadDyn(LHeapB, LT2);
                        Op(new Int64Constant(Cell.PayloadMask));
                        Op(new Int64And());
                        Op(new Int32WrapInt64());
                        Op(new LocalGet(LT0Alt));
                        Op(new Int32Equal());
                    }
                    OpenElse();
                    Op(new Int32Constant(0));
                    CloseNested();
                }
                OpenElse();
                {
                    Op(new LocalGet(LC0));
                    Op(new LocalGet(LU0));
                    Op(new Int64Equal());
                }
                CloseNested();
                OpenIf();
                {
                    Op(new LocalGet(LT1));
                    Op(new LocalSet(LT0Alt));               // the element, key spent
                    // The two nested ifs of the compound-only walk became
                    // one value with one if, so $found sits a level closer
                    // than it used to: keeping the old depth here sent every
                    // match to the slow exit, compounds included.
                    Op(new Branch(2));                      // -> $found
                }
                CloseNested();

                CellLoadDyn(LHeapB, LT1, 1);                // the tail
                Op(new LocalSet(LC0)); Deref();
                Op(new Branch(0));                          // -> $step
            }
            CloseNested();                                  // $step
            CloseNested();                                  // $found

            // Unified against the element the walk stopped at, not against a
            // copy: the builtin unifies with the list cell itself.
            EmitUnifyTwo(() => RegLoad(2),
                         () => CellLoadDyn(LHeapB, LT0Alt), pc);
        }

        /// <summary><c>arg(N, T, A)</c> with N a bound index into a bound
        /// compound: a bounds check and one heap read.
        ///
        /// <para>The argument order is the standard's, not a preference. The
        /// term is judged first, so an unbound or non-compound T is the
        /// host's whatever N looks like; deciding N first would let the fail
        /// arm below answer "no" to a call that owes an error.</para>
        ///
        /// <para>Steps aside for an unbound N -- with an SWI-dialect caller
        /// that enumerates, which is a choice point this cannot leave -- and
        /// for a negative one, which is a domain error. A zero or oversized
        /// index is a plain FAIL, and that it answers.</para></summary>
        private void EmitInlineArg(int pc, Action emitBuiltinExit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            // The term first. Str and Lis only: a PSTR the builtin would
            // materialise, and every other shape is an error.
            RegLoad(1); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new LocalSet(LT2));                          // the term's tag
            Op(new LocalGet(LT2));
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32Equal());
            Op(new LocalGet(LT2));
            Op(new Int32Constant((int)Tag.Lis));
            Op(new Int32Equal());
            Op(new Int32Or());
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT0Alt));                       // the term's heap index

            // Then the index. Anything but a plain integer is the host's.
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Int));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            EmitSignExtend60();
            Op(new LocalSet(LU1));                    // N

            // Negative is a domain error and stays the host's; zero simply
            // has no argument.
            Op(new LocalGet(LU1));
            Op(new Int64Constant(0));
            Op(new Int64LessThanSigned());
            Op(new BranchIf(0));                            // -> $slow

            // The bound: a list has two arguments, a compound has as many as
            // the functor mirror says. An id the host has not mirrored reads
            // as zero, which no compound can be, so that steps aside.
            Op(new LocalGet(LT2));
            Op(new Int32Constant((int)Tag.Lis));
            Op(new Int32Equal());
            OpenIf();
            {
                Op(new Int64Constant(2));
                Op(new LocalSet(LU0));                 // the bound
                Op(new LocalGet(LT0Alt));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LT0Alt));                   // heap[base + N - 1]
            }
            OpenElse();
            {
                CellLoadDyn(LHeapB, LT0Alt);
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));
                LoadSlot32(WasmAbi.FunctorTableBase);
                Op(new LocalGet(LT1));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new Int64Constant(0xFFFFFFFFL));
                Op(new Int64And());
                Op(new LocalSet(LU0));                 // the arity
                Op(new LocalGet(LU0));
                Op(new Int64Constant(0));
                Op(new Int64Equal());
                Op(new BranchIf(1));                        // not mirrored -> $slow
            }
            CloseNested();

            Op(new LocalGet(LU1));
            Op(new Int64Constant(1));
            Op(new Int64LessThanSigned());
            OpenIf();
            GoFail();
            CloseNested();
            Op(new LocalGet(LU1));
            Op(new LocalGet(LU0));
            Op(new Int64GreaterThanSigned());
            OpenIf();
            GoFail();
            CloseNested();

            // In range: unify A2 with the argument cell in place, exactly as
            // UnifyRegisterWithHeapAt does.
            Op(new LocalGet(LT0Alt));
            Op(new LocalGet(LU1));
            Op(new Int32WrapInt64());
            Op(new Int32Add());
            Op(new LocalSet(LT0Alt));
            EmitUnifyTwo(() => RegLoad(2),
                         () => CellLoadDyn(LHeapB, LT0Alt), pc, emitBuiltinExit);
            Op(new Branch(1));                              // -> $done

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>The tail of <c>'$put_to_attr_list'/3</c> and
        /// <c>'$del_from_attr_list'/3</c>, once the probe has the module's
        /// attribute list: rebuild the list without the element sharing
        /// Attr's functor (and, for a put, with Attr at its head), then
        /// write it.
        ///
        /// <para>The write is three things, and the module can only reach
        /// two. It writes the image, because that is what it reads back in
        /// the same chain, and it writes the trail entry, because that entry
        /// has to sit in order between whatever else the chain trails. The
        /// store and the attribute log it cannot reach, so it parks what
        /// they need and the host applies it at the next sync -- before any
        /// managed code runs, which is what makes the image leading the
        /// store sound rather than a lie.</para>
        ///
        /// <para>Updates only. An insert would have to place a new key in an
        /// open-addressed table and maintain its load factor, and a module
        /// that got that wrong would leave a table that never rebuilds.
        /// Measured on clp(Z), 215 of 312 put_atts calls are updates.</para>
        ///
        /// <para>A delete that matched nothing writes nothing at all, which
        /// is the cheapest correct answer there is; a delete that empties
        /// the list declines, because removing the key is a removal and not
        /// an update.</para></summary>
        private void EmitInlineAttrListWrite(int pc, bool isDelete)
        {
            MetaGuard(43);
            // Attr keys the walk two ways, and both are the builtin's own.
            // A compound keys on its functor, which the mirror names. Any
            // other bound term keys on itself, and the module can ask that
            // with a cell comparison -- an atom, an integer, a float's
            // pointer, all exactly as the host compares them. An unbound
            // Attr is an error, and errors are the host's.
            RegLoad(2); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new LocalSet(LKStop));
            Op(new LocalGet(LKStop));
            Op(new Int32EqualZero());
            Op(new LocalGet(LKStop));
            Op(new Int32Constant((int)Tag.AttVar));
            Op(new Int32Equal());
            Op(new Int32Or());
            Op(new BranchIf(0));                            // unbound -> $slow
            Op(new LocalGet(LC0));
            Op(new LocalSet(LU0));                          // Attr's cell, kept
            Op(new LocalGet(LKStop));
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32Equal());
            Op(new LocalSet(LAtKind));

            Op(new LocalGet(LAtKind));
            OpenIf();
            {
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKH));
                CellLoadDyn(LHeapB, LKH);
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKT));                      // Attr's functor
                LoadSlot32(WasmAbi.FunctorTableBase);
                Op(new LocalGet(LKT));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new Int32WrapInt64());
                Op(new Int32EqualZero());
                MetaGuard(44);
                Op(new BranchIf(1));                        // unmirrored -> $slow
            }
            CloseNested();

            // Neither ring nor trail room is something to discover halfway.
            LoadSlot32(WasmAbi.AttrWriteBase);
            Op(new Int32EqualZero());
            MetaGuard(45);
            Op(new BranchIf(0));                            // -> $slow
            LoadSlot32(WasmAbi.AttrWriteTop);
            Op(new Int32Constant(1));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.AttrWriteLimit);
            Op(new Int32GreaterThanSigned());
            MetaGuard(46);
            Op(new BranchIf(0));                            // -> $slow
            // Two entries, because a promotion or a last removal writes
            // the CELL's change beside the attribute's.
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new Int32Constant(2));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.ExtraTrailLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            MetaGuard(47);
            Op(new BranchIf(0));                            // -> $slow
            LoadSlot32(WasmAbi.ExtraTrailBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // -> $slow

            // ---- pass one: how many survive, and did anything match ----
            // With no row there is no list: nothing survives and nothing
            // matched, and the walk would read heap[-1] to learn it.
            Op(new Int32Constant(0)); Op(new LocalSet(LKER));
            Op(new Int32Constant(0)); Op(new LocalSet(LKEW));
            Op(new LocalGet(LAtRow));
            OpenIf();
            EmitAttrListCount();
            CloseNested();

            if (isDelete)
            {
                // Nothing matched: the builtin is a no-op and so is this.
                // That covers the missing row too -- deleting from a list
                // that is not there changes nothing -- and a plain variable,
                // which has no list at all.
                Op(new LocalGet(LKEW));
                Op(new Int32EqualZero());
                Op(new BranchIf(1));                        // -> $done
                // Everything went: the row goes, and with it the record if
                // it was the last one.
                Op(new LocalGet(LKER));
                Op(new Int32EqualZero());
                OpenIf();
                {
                    EmitAttrRemoveRow();
                    Op(new Branch(2));                      // -> $done
                }
                CloseNested();
            }
            else
            {
                // A promotion is only safe when the variable carries
                // nothing at all. A count above zero is an orphan record a
                // reused heap slot left behind, and sweeping that is the
                // host's -- as is a row for this very module, which would
                // be part of the same orphan.
                Op(new LocalGet(LAtPromote));
                OpenIf();
                {
                    EmitAttrCountProbe();
                    MetaGuard(48);
                    Op(new LocalGet(LAtCount));
                    Op(new Int32EqualZero());
                    Op(new Int32EqualZero());
                    Op(new BranchIf(1));                    // -> $slow
                    Op(new LocalGet(LAtRow));
                    Op(new BranchIf(1));                    // -> $slow
                    Op(new LocalGet(LAtCntIns));
                    Op(new Int32EqualZero());
                    Op(new BranchIf(1));                    // -> $slow
                    // Two rows go in, so two slots have to be there.
                    Op(new LocalGet(LAtFresh));
                    Op(new LocalGet(LAtCntFresh));
                    Op(new Int32Add());
                    LoadSlot32(WasmAbi.AttrMirrorBudget);
                    Op(new Int32GreaterThanSigned());
                    MetaGuard(49);
                    Op(new BranchIf(1));                    // -> $slow
                }
                CloseNested();

                // An insert taking a fresh slot spends from the budget the
                // host staged: that budget is the distance to the load
                // factor, so spending it all is exactly the point at which
                // one call has to go back and let the table be rebuilt. A
                // promotion has already checked for two.
                Op(new LocalGet(LAtPromote));
                Op(new Int32EqualZero());
                OpenIf();
                {
                Op(new LocalGet(LAtRow));
                Op(new Int32EqualZero());
                Op(new LocalGet(LAtFresh));
                Op(new Int32And());
                OpenIf();
                {
                    LoadSlot32(WasmAbi.AttrMirrorBudget);
                    Op(new Int32Constant(0));
                    Op(new Int32LessThanOrEqualSigned());
                    MetaGuard(50);
                    Op(new BranchIf(2));                    // -> $slow
                }
                CloseNested();
                }
                CloseNested();
            }

            // ---- room for the whole list, before a cell is written ----
            Op(new LocalGet(LKER));
            if (!isDelete)
            {
                Op(new Int32Constant(1));
                Op(new Int32Add());
            }
            Op(new LocalSet(LKPB));                         // pairs
            Op(new LocalGet(LKPB));
            Op(new Int32Constant(1));
            Op(new Int32ShiftLeft());
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LKStop));                       // cells
            Op(new LocalGet(LH));
            Op(new LocalGet(LKStop));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            MetaGuard(51);
            Op(new BranchIf(0));                            // -> $slow

            Op(new LocalGet(LH));
            Op(new LocalSet(LKETop));                       // the list's base
            Op(new LocalGet(LH));
            Op(new LocalGet(LKStop));
            Op(new Int32Add());
            Op(new LocalSet(LH));

            // ---- pass two: the pairs, in order ----
            Op(new LocalGet(LKETop));
            Op(new LocalSet(LKBW));
            if (!isDelete)
            {
                CellStoreDyn(LHeapB, LKBW, 0, () => Op(new LocalGet(LU0)));
                EmitAttrListLink();
            }
            Op(new LocalGet(LAtRow));
            OpenIf();
            EmitAttrListCopy();
            CloseNested();

            // The last pair ends the list, and the root points at the first.
            Op(new LocalGet(LKBW));
            Op(new Int32Constant(1));
            Op(new Int32Subtract());
            Op(new LocalSet(LKH));
            CellStoreDyn(LHeapB, LKH, 0,
                () => Op(new Int64Constant(_env.AtomCell(AtomTable.EmptyListId))));
            CellStoreDyn(LHeapB, LKBW, 0, () =>
            {
                Op(new LocalGet(LKETop));
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                Op(new Int64Or());
            });

            // ---- the write itself ----
            // A promotion turns the cell into an attributed variable, and
            // trails that first: PutAttr does the same two things in the
            // same order, and an unwind that met them the other way round
            // would restore a record onto a plain variable.
            if (!isDelete)
            {
                Op(new LocalGet(LAtPromote));
                OpenIf();
                {
                    EmitTrailCellChange(LAtHome, () => CellLoadDyn(LHeapB, LAtHome));
                    CellStoreDyn(LHeapB, LAtHome, 0, () =>
                    {
                        Op(new LocalGet(LAtHome));
                        Op(new Int64ExtendInt32Unsigned());
                        Op(new Int64Constant((long)Tag.AttVar << Cell.TagShift));
                        Op(new Int64Or());
                    });
                }
                CloseNested();
            }

            // The image first, because it is what a later read in this same
            // chain looks at. An existing row takes the new value; a missing
            // one is placed where the probe said it would go, key and all,
            // and the slot it takes comes off the budget when it was fresh.
            Op(new LocalGet(LAtRow));
            OpenIf();
            {
                Op(new LocalGet(LAtRow));
                Op(new LocalGet(LKBW));
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Store { Offset = 8 });
            }
            OpenElse();
            {
                Op(new LocalGet(LAtIns));
                Op(new LocalGet(LAtKey));
                Op(new Int64Store());
                Op(new LocalGet(LAtIns));
                Op(new LocalGet(LKBW));
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Store { Offset = 8 });
                Op(new LocalGet(LAtFresh));
                OpenIf();
                EmitSpendMirrorBudget();
                CloseNested();
            }
            CloseNested();

            // A promoted variable now has exactly one row, and the count
            // says so before anything reads it.
            if (!isDelete)
            {
                Op(new LocalGet(LAtPromote));
                OpenIf();
                {
                    // Probed again, because the row just written may have
                    // taken the slot the first probe picked: two probes over
                    // one table choose their insertion point independently,
                    // and a linear walk from different starts reaches the
                    // same first free slot as soon as the table has a few
                    // rows in it. The budget checked above guarantees a
                    // second free slot is there to find.
                    EmitAttrCountProbe();
                    Op(new LocalGet(LAtCntIns));
                    Op(new LocalGet(LAtHome));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new Int64ExtendInt32Signed());
                    Op(new Int64Constant(32));
                    Op(new Int64ShiftLeft());
                    Op(new Int64Constant(0xFFFFFFFFL));
                    Op(new Int64Or());
                    Op(new Int64Store());
                    Op(new LocalGet(LAtCntIns));
                    Op(new Int64Constant(1));
                    Op(new Int64Store { Offset = 8 });
                    Op(new LocalGet(LAtCntFresh));
                    OpenIf();
                    EmitSpendMirrorBudget();
                    CloseNested();
                }
                CloseNested();
            }

            // Then the trail entry the change owes.
            EmitTrailAttrChange();

            // And park what only the host can put away: the store row and
            // the log record.
            EmitParkAttrWrite(
                () =>
                {
                    if (isDelete) { Op(new Int32Constant(WasmAbi.AttrOpSet)); return; }
                    Op(new LocalGet(LAtPromote));
                    OpenIf(BlockType.Int32);
                    Op(new Int32Constant(WasmAbi.AttrOpPromote));
                    OpenElse();
                    Op(new Int32Constant(WasmAbi.AttrOpSet));
                    CloseNested();
                },
                () => Op(new LocalGet(LKBW)));
        }

        /// <summary>Parks one attribute change for the host, and moves the
        /// ring on. Everything in it is what the module could not write: the
        /// store row and the log record. The old value is what the probe
        /// found, or -1 when there was none, which is what an unwind reads
        /// as "remove it again".</summary>
        private void EmitParkAttrWrite(Action op, Action newValue)
        {
            LoadSlot32(WasmAbi.AttrWriteBase);
            LoadSlot32(WasmAbi.AttrWriteTop);
            Op(new Int32Constant(WasmAbi.AttrWriteEntryInts));
            Op(new Int32Multiply());
            Op(new Int32Constant(4));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKT));

            void Field(int index, Action value)
            {
                Op(new LocalGet(LKT));
                value();
                Op(new Int32Store { Offset = (uint)(index * 4) });
            }

            Field(WasmAbi.AttrWriteOp, op);
            Field(WasmAbi.AttrWriteHome, () => Op(new LocalGet(LAtHome)));
            Field(WasmAbi.AttrWriteModule, () => Op(new LocalGet(LAtMod)));
            Field(WasmAbi.AttrWriteOld, () =>
            {
                Op(new LocalGet(LAtRow));
                OpenIf(BlockType.Int32);
                Op(new LocalGet(LAtVal));
                OpenElse();
                Op(new Int32Constant(-1));
                CloseNested();
            });
            Field(WasmAbi.AttrWriteNew, newValue);
            Field(WasmAbi.AttrWriteFresh, () =>
            {
                Op(new LocalGet(LAtRow));
                Op(new Int32EqualZero());
                Op(new LocalGet(LAtFresh));
                Op(new Int32And());
            });

            StoreSlot64(WasmAbi.AttrWriteTop, () =>
            {
                LoadSlot32(WasmAbi.AttrWriteTop);
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int64ExtendInt32Signed());
            });
        }

        /// <summary>The trail entry an attribute change owes, carrying the
        /// log index the host will fill. Sequential by construction: the
        /// k-th parked write takes the k-th index after the log's length.
        /// </summary>
        private void EmitTrailAttrChange()
        {
            LoadSlot32(WasmAbi.ExtraTrailBase);
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new Int32Constant(WasmAbi.ExtraTrailEntryBytes));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKT));
            Op(new LocalGet(LKT));
            Op(new Int32Constant((int)Shumway.Core.TrailType.AttrModify));
            Op(new Int32Store8 { Offset = (uint)WasmAbi.ExtraTrailTypeOffset });
            Op(new LocalGet(LKT));
            LoadSlot32(WasmAbi.AttrLogLength);
            LoadSlot32(WasmAbi.AttrWriteTop);
            Op(new Int32Add());
            Op(new Int32Store { Offset = (uint)WasmAbi.ExtraTrailHeapIdxOffset });
            Op(new LocalGet(LKT));
            Op(new Int64Constant(0));
            Op(new Int64Store { Offset = (uint)WasmAbi.ExtraTrailOldValueOffset });
            Op(new LocalGet(LKT));
            Op(new LocalGet(LTR));
            Op(new Int32Store { Offset = (uint)WasmAbi.ExtraTrailMarkerOffset });
            StoreSlot64(WasmAbi.ExtraTrailTop, () =>
            {
                LoadSlot32(WasmAbi.ExtraTrailTop);
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int64ExtendInt32Signed());
            });
        }

        /// <summary>Takes the module's row away, and with it the record
        /// when that row was the last one.
        ///
        /// <para>The last one is the case that needs the count: a variable
        /// with no attributes left is a plain variable again, and the cell
        /// has to say so before anything in this chain reads it. The trail
        /// order is DelAttr's -- the attribute's change first, the cell's
        /// second -- because an unwind meeting them the other way round
        /// would put a record back onto a plain variable.</para></summary>
        private void EmitAttrRemoveRow()
        {
            EmitAttrCountProbe();
            EmitTrailAttrChange();

            // The row becomes a tombstone: the host's delete does the same,
            // and a tombstone is what keeps a probe past it working.
            Op(new LocalGet(LAtRow));
            Op(new Int64Constant(-1));
            Op(new Int64Store());
            Op(new LocalGet(LAtRow));
            Op(new Int64Constant(0));
            Op(new Int64Store { Offset = 8 });

            Op(new LocalGet(LAtCount));
            Op(new Int32Constant(1));
            Op(new Int32LessThanOrEqualSigned());
            OpenIf();
            {
                // The last one. The count row goes too, and the variable
                // becomes plain again.
                Op(new LocalGet(LAtCntRow));
                OpenIf();
                {
                    Op(new LocalGet(LAtCntRow));
                    Op(new Int64Constant(-1));
                    Op(new Int64Store());
                    Op(new LocalGet(LAtCntRow));
                    Op(new Int64Constant(0));
                    Op(new Int64Store { Offset = 8 });
                }
                CloseNested();
                EmitTrailCellChange(LAtHome, () => CellLoadDyn(LHeapB, LAtHome));
                CellStoreDyn(LHeapB, LAtHome, 0, () =>
                {
                    Op(new LocalGet(LAtHome));
                    Op(new Int64ExtendInt32Unsigned());
                });
                EmitParkAttrWrite(
                    () => Op(new Int32Constant(WasmAbi.AttrOpRemoveLast)),
                    () => Op(new Int32Constant(-1)));
            }
            OpenElse();
            {
                Op(new LocalGet(LAtCntRow));
                Op(new LocalGet(LAtCount));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new Int64ExtendInt32Signed());
                Op(new Int64Store { Offset = 8 });
                EmitParkAttrWrite(
                    () => Op(new Int32Constant(WasmAbi.AttrOpRemove)),
                    () => Op(new Int32Constant(-1)));
            }
            CloseNested();
        }

        /// <summary>One row off the budget the host staged.</summary>
        private void EmitSpendMirrorBudget()
            => StoreSlot64(WasmAbi.AttrMirrorBudget, () =>
            {
                LoadSlot32(WasmAbi.AttrMirrorBudget);
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new Int64ExtendInt32Signed());
            });

        /// <summary>Walks the module's attribute list counting what survives
        /// the write and whether anything matched. Leaves the count in LKER
        /// and the flag in LKEW, and touches nothing.</summary>
        private void EmitAttrListCount()
        {
            Op(new Int32Constant(0)); Op(new LocalSet(LKER));
            Op(new Int32Constant(0)); Op(new LocalSet(LKEW));
            CellLoadDyn(LHeapB, LAtVal);
            Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LU1));   // the cursor

            OpenBlock();
            OpenLoop();
            {
                Op(new LocalGet(LU1));
                Op(new Int64Constant(60));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int32WrapInt64());
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32NotEqual());
                Op(new BranchIf(1));

                Op(new LocalGet(LU1));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKH));                      // the pair

                EmitAttrHeadMatches();
                OpenIf();
                Op(new Int32Constant(1)); Op(new LocalSet(LKEW));
                OpenElse();
                Op(new LocalGet(LKER));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKER));
                CloseNested();

                CellLoadDyn(LHeapB, LKH, 1);
                Op(new LocalSet(LC0)); Deref();
                Op(new LocalGet(LC0)); Op(new LocalSet(LU1));
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>The same walk again, copying the survivors into the
        /// pairs at LKBW. The cell it copies is the one the builtin
        /// collects: a head that is a variable is kept as a reference to
        /// where it lives, not as the variable's own cell, or the new list
        /// would hold a copy that no binding reaches.</summary>
        private void EmitAttrListCopy()
        {
            CellLoadDyn(LHeapB, LAtVal);
            Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LU1));

            OpenBlock();
            OpenLoop();
            {
                Op(new LocalGet(LU1));
                Op(new Int64Constant(60));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int32WrapInt64());
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32NotEqual());
                Op(new BranchIf(1));

                Op(new LocalGet(LU1));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKH));

                EmitAttrHeadMatches();
                Op(new Int32EqualZero());
                OpenIf();
                {
                    CellStoreDyn(LHeapB, LKBW, 0, () =>
                    {
                        CellLoadDyn(LHeapB, LKH);
                        Op(new LocalSet(LC0));
                        TagOfC0();
                        Op(new Int32Constant((int)Tag.Ref));
                        Op(new Int32Equal());
                        TagOfC0();
                        Op(new Int32Constant((int)Tag.AttVar));
                        Op(new Int32Equal());
                        Op(new Int32Or());
                        OpenIf(BlockType.Int64);
                        Op(new LocalGet(LKH));
                        Op(new Int64ExtendInt32Unsigned());
                        OpenElse();
                        Op(new LocalGet(LC0));
                        CloseNested();
                    });
                    EmitAttrListLink();
                }
                CloseNested();

                CellLoadDyn(LHeapB, LKH, 1);
                Op(new LocalSet(LC0)); Deref();
                Op(new LocalGet(LC0)); Op(new LocalSet(LU1));
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>Whether the head at LKH matches Attr. Derefed, because
        /// a head reached through a bound variable is the term it points at.
        ///
        /// <para>Two rules, which are the builtin's own. A compound Attr
        /// matches a head with the same functor. A constant Attr matches the
        /// head that is it, which one cell comparison answers: an atom's
        /// cell is its identity, an integer's its value, a float's its
        /// pointer -- exactly the comparison the host makes. The kinds never
        /// cross, because a functor of arity one or more is not any
        /// constant's key, and a cell equal to a bound constant is that
        /// constant.</para></summary>
        private void EmitAttrHeadMatches()
        {
            CellLoadDyn(LHeapB, LKH);
            Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LAtKind));
            OpenIf(BlockType.Int32);
            {
                TagOfC0();
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32Equal());
                OpenIf(BlockType.Int32);
                {
                    Op(new LocalGet(LC0));
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LKStop));
                    CellLoadDyn(LHeapB, LKStop);
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    Op(new Int32WrapInt64());
                    Op(new LocalGet(LKT));
                    Op(new Int32Equal());
                }
                OpenElse();
                Op(new Int32Constant(0));
                CloseNested();
            }
            OpenElse();
            {
                Op(new LocalGet(LC0));
                Op(new LocalGet(LU0));
                Op(new Int64Equal());
            }
            CloseNested();
        }

        /// <summary>Points the pair at LKBW at the next one and advances.
        /// The last link is overwritten with the empty list afterwards,
        /// which is one store rather than a test in the loop.</summary>
        private void EmitAttrListLink()
        {
            CellStoreDyn(LHeapB, LKBW, 1, () =>
            {
                Op(new LocalGet(LKBW));
                Op(new Int32Constant(2));
                Op(new Int32Add());
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                Op(new Int64Or());
            });
            Op(new LocalGet(LKBW));
            Op(new Int32Constant(2));
            Op(new Int32Add());
            Op(new LocalSet(LKBW));
        }

        /// <summary><c>T =.. L</c> with T bound: build the list and unify.
        ///
        /// <para>All 81 of clp(Z)'s remaining univ calls come from one
        /// walker, and the shape is the same every time: a term in hand, a
        /// list wanted. The layout is the builtin's, cell for cell -- a cons
        /// and a head alternating, the functor's atom first for a compound,
        /// the empty list last.</para>
        ///
        /// <para>Arguments are copied verbatim, which is what the builtin
        /// does and is right for an unbound one too: a variable's cell is a
        /// reference to where it lives, so the copy refers to the same
        /// variable rather than making a new one. That is also why a bignum
        /// or a rational needs nothing from the module -- the cell is moved,
        /// never read.</para>
        ///
        /// <para>An unbound T is the composing mode, a different predicate
        /// that reads the list instead of writing it; a packed string is a
        /// list the builtin materialises first. Both stay the engine's.
        /// </para></summary>
        private void EmitInlineUniv(int pc, Action emitBuiltinExit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new LocalSet(LKT));                          // T's tag

            OpenBlock();                                    // $built
            OpenBlock();                                    // $compound
            OpenBlock();                                    // $cons
            {
                // Inside here: 0 $cons, 1 $compound, 2 $built, 3 $slow.
                Op(new LocalGet(LKT));
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32Equal());
                Op(new BranchIf(1));                        // -> $compound
                Op(new LocalGet(LKT));
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32Equal());
                Op(new BranchIf(0));                        // -> $cons

                // An unbound term is the composing mode: the list is read
                // and the term built, which is the other half of =../2.
                Op(new LocalGet(LKT));
                Op(new Int32Constant((int)Tag.Ref));
                Op(new Int32Equal());
                OpenIf();
                EmitUnivCompose(pc, 4);
                CloseNested();

                // Every other bound shape is a one-element list holding T.
                Op(new LocalGet(LKT));
                Op(new Int32Constant((int)Tag.Atom));
                Op(new Int32Equal());
                Op(new LocalGet(LKT));
                Op(new Int32Constant((int)Tag.Int));
                Op(new Int32Equal());
                Op(new Int32Or());
                Op(new LocalGet(LKT));
                Op(new Int32Constant((int)Tag.Float));
                Op(new Int32Equal());
                Op(new Int32Or());
                Op(new LocalGet(LKT));
                Op(new Int32Constant((int)Tag.BigInt));
                Op(new Int32Equal());
                Op(new Int32Or());
                Op(new Int32EqualZero());
                Op(new BranchIf(3));                        // -> $slow

                EmitUnivRoom(3, 3);
                EmitUnivCons(0, 1);
                CellStoreDyn(LHeapB, LKBW, 1, () => Op(new LocalGet(LC0)));
                EmitUnivNil(2);
                Op(new Branch(2));                          // -> $built
            }
            CloseNested();                                  // $cons
            {
                // Inside here: 0 $compound, 1 $built, 2 $slow.
                // A cons is '.'(Head, Tail), its two cells side by side.
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKH));
                EmitUnivRoom(7, 2);
                EmitUnivCons(0, 1);
                CellStoreDyn(LHeapB, LKBW, 1,
                    () => Op(new Int64Constant(_env.AtomCell(DotAtomId))));
                EmitUnivCons(2, 3);
                CellStoreDyn(LHeapB, LKBW, 3, () => LoadCopied(() => CellLoadDyn(LHeapB, LKH)));
                EmitUnivCons(4, 5);
                CellStoreDyn(LHeapB, LKBW, 5, () => LoadCopied(() => CellLoadDyn(LHeapB, LKH, 1)));
                EmitUnivNil(6);
                Op(new Branch(1));                          // -> $built
            }
            CloseNested();                                  // $compound
            {
                // Inside here: 0 $built, 1 $slow.
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKH));                      // the functor cell
                CellLoadDyn(LHeapB, LKH);
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKT));
                LoadSlot32(WasmAbi.FunctorTableBase);
                Op(new LocalGet(LKT));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new LocalSet(LU0));                      // (atom << 32) | arity
                Op(new LocalGet(LU0));
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKER));                     // the arity
                // Zero means the host never mirrored the id, which no
                // compound is.
                Op(new LocalGet(LKER));
                Op(new Int32EqualZero());
                Op(new BranchIf(1));                        // -> $slow

                Op(new LocalGet(LKER));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int32Constant(1));
                Op(new Int32ShiftLeft());
                Op(new LocalSet(LKPB));                     // 2 * (1 + arity)
                Op(new LocalGet(LKPB));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKStop));
                EmitUnivRoomDynamic(LKStop, 1);

                EmitUnivCons(0, 1);
                CellStoreDyn(LHeapB, LKBW, 1, () =>
                {
                    Op(new LocalGet(LU0));
                    Op(new Int64Constant(32));
                    Op(new Int64ShiftRightUnsigned());
                    Op(new Int64Constant((long)Tag.Atom << Cell.TagShift));
                    Op(new Int64Or());
                });

                // One cons and one argument per step, the argument copied
                // from the compound.
                Op(new Int32Constant(0));
                Op(new LocalSet(LKEW));                     // the argument index
                OpenBlock();
                OpenLoop();
                {
                    Op(new LocalGet(LKEW));
                    Op(new LocalGet(LKER));
                    Op(new Int32GreaterThanOrEqualSigned());
                    Op(new BranchIf(1));

                    Op(new LocalGet(LKBW));
                    Op(new Int32Constant(2));
                    Op(new Int32Add());
                    Op(new LocalGet(LKEW));
                    Op(new Int32Constant(1));
                    Op(new Int32ShiftLeft());
                    Op(new Int32Add());
                    Op(new LocalSet(LKBR));                 // this cons
                    CellStoreDyn(LHeapB, LKBR, 0, () =>
                    {
                        Op(new LocalGet(LKBR));
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new Int64ExtendInt32Unsigned());
                        Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                        Op(new Int64Or());
                    });
                    Op(new LocalGet(LKH));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new LocalGet(LKEW));
                    Op(new Int32Add());
                    Op(new LocalSet(LKT));
                    CellStoreDyn(LHeapB, LKBR, 1,
                        () => LoadCopied(() => CellLoadDyn(LHeapB, LKT)));

                    Op(new LocalGet(LKEW));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new LocalSet(LKEW));
                    Op(new Branch(0));
                }
                CloseNested();
                CloseNested();

                // The list ends where the pairs do.
                Op(new LocalGet(LKBW));
                Op(new LocalGet(LKPB));
                Op(new Int32Add());
                Op(new LocalSet(LKT));
                CellStoreDyn(LHeapB, LKT, 0,
                    () => Op(new Int64Constant(_env.AtomCell(AtomTable.EmptyListId))));
            }
            CloseNested();                                  // $built

            EmitUnifyTwo(() => RegLoad(1),
                         () => CellLoadDyn(LHeapB, LKBW), pc);
            Op(new Branch(1));                              // -> $done

            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>Room for a list of a known size, with the base left in
        /// LKBW. <paramref name="slowDepth"/> is where to go when the heap
        /// has no room, and it differs per call site because each shape of
        /// term is built at its own nesting.</summary>
        private void EmitUnivRoom(int cells, int slowDepth)
        {
            Op(new LocalGet(LH));
            Op(new Int32Constant(cells));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf((uint)slowDepth));
            Op(new LocalGet(LH));
            Op(new LocalSet(LKBW));
            Op(new LocalGet(LH));
            Op(new Int32Constant(cells));
            Op(new Int32Add());
            Op(new LocalSet(LH));
        }

        /// <summary>The same for a size only known at run time.</summary>
        private void EmitUnivRoomDynamic(uint cellsLocal, int slowDepth)
        {
            Op(new LocalGet(LH));
            Op(new LocalGet(cellsLocal));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf((uint)slowDepth));
            Op(new LocalGet(LH));
            Op(new LocalSet(LKBW));
            Op(new LocalGet(LH));
            Op(new LocalGet(cellsLocal));
            Op(new Int32Add());
            Op(new LocalSet(LH));
        }

        /// <summary>A cons cell at base+<paramref name="at"/> pointing at the
        /// head that follows it.</summary>
        /// <summary>A heap cell to be stored somewhere else: a bare ATTVAR goes
        /// as a REF to its home, as the engine's SetHeap stores it. An ATTVAR
        /// cell anywhere but its home is a variable nothing can find. Uses LC0.
        /// </summary>
        private void LoadCopied(Action load)
        {
            load(); Op(new LocalSet(LC0));
            TagOfC0(); Op(new Int32Constant((int)Tag.AttVar)); Op(new Int32Equal());
            OpenIf();
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
            Op(new LocalSet(LC0));
            CloseNested();
            Op(new LocalGet(LC0));
        }

        private void EmitUnivCons(int at, int head)
        {
            CellStoreDyn(LHeapB, LKBW, at, () =>
            {
                Op(new LocalGet(LKBW));
                Op(new Int32Constant(head));
                Op(new Int32Add());
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                Op(new Int64Or());
            });
        }

        private void EmitUnivNil(int at)
            => CellStoreDyn(LHeapB, LKBW, at,
                () => Op(new Int64Constant(_env.AtomCell(AtomTable.EmptyListId))));

        /// <summary><c>ground/1</c>, answered by the module's own walk.
        ///
        /// <para>73 exits in one clp(Z) goal, and every one of them a
        /// question the module can answer: is there an unbound variable
        /// anywhere in this term. An attributed variable is unbound too,
        /// which is the case the libraries that call ground/1 hardest make
        /// and the easy one to get wrong.</para></summary>
        /// <summary><c>'$fetch_global_var'(Key, Value)</c> answered from the
        /// global-variable image: the (atom id, cell) pairs of the keys whose
        /// value is a cell live for this activation. A key the image lacks --
        /// unset, a snapshot the host re-emits, another activation's write --
        /// goes to the host as the request it always was, which also decides
        /// the failure. The image is small (clp(Z) keeps one key) and read
        /// on every propagator step, so a linear scan is the right probe.
        /// </summary>
        private void EmitInlineGlobalFetch(int pc, bool failsWhenUnset,
                                           Action emitBuiltinExit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Atom));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // not an atom -> $slow
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // the key's atom id

            LoadSlot32(WasmAbi.GlobalVarBase);
            Op(new LocalSet(LT0));                          // the row
            Op(new LocalGet(LT0));
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // no image -> $slow
            LoadSlot32(WasmAbi.GlobalVarCount);
            Op(new LocalSet(LT2));                          // pairs left
            Op(new LocalGet(LT2));
            Op(new Int32Constant(0));
            Op(new Int32LessThanSigned());
            Op(new BranchIf(0));                            // overflowed -> $slow

            OpenBlock();                                    // $found
            OpenLoop();                                     // $scan
            {
                // The image is complete (every key the host would answer
                // is in it), so a key it lacks is unset and the read
                // fails here. Measured on clp(Z): trigger_prop reads its
                // current propagator before anything has set it, 6,400
                // times on queens24, and every one left the module.
                // b_getval/nb_getval raise for an unset key: the host does.
                Op(new LocalGet(LT2));
                Op(new Int32EqualZero());
                OpenIf();
                if (failsWhenUnset) GoFail();
                else Op(new Branch(3));                     // -> $slow
                CloseNested();
                Op(new LocalGet(LT0));
                Op(new Int64Load());
                Op(new Int32WrapInt64());
                Op(new LocalGet(LT1));
                Op(new Int32Equal());
                OpenIf();
                {
                    Op(new LocalGet(LT0));
                    Op(new Int64Load { Offset = 8 });
                    Op(new LocalSet(LU0));                  // the value cell, kept
                    Op(new Branch(2));                      // -> $found
                }
                CloseNested();
                Op(new LocalGet(LT0));
                Op(new Int32Constant(16));
                Op(new Int32Add());
                Op(new LocalSet(LT0));
                Op(new LocalGet(LT2));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LT2));
                Op(new Branch(0));                          // -> $scan
            }
            CloseNested();                                  // $scan
            CloseNested();                                  // $found

            // A snapshot: the host re-emits it as a term of the heap.
            Op(new LocalGet(LU0));
            Op(new Int64Constant(WasmAbi.GlobalVarPayloadSentinel));
            Op(new Int64Equal());
            Op(new BranchIf(0));                            // -> $slow

            // Value against the cell. A pair the inline unify cannot decide
            // leaves as the request itself, which the host answers by the
            // same unification -- idempotent over whatever was bound first.
            EmitUnifyTwo(() => RegLoad(1), () => Op(new LocalGet(LU0)), pc,
                         emitEscape: emitBuiltinExit);
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        private void EmitInlineGround(int pc, Action emitBuiltinExit)
            => EmitInlineWalk(GroundIndex, pc, emitBuiltinExit);

        /// <summary><c>sort(L1, L2)</c> answered inside the module: L1's
        /// elements are copied above the stack top, merge-sorted with the
        /// module's comparator, deduplicated, and built as a fresh list on
        /// the heap for L2. Everything the module cannot settle goes to the
        /// host before anything is written, as the request itself: a pair
        /// the comparator declines, a spine that is not a proper list, an
        /// L2 that is no partial list (the host owes the type error), and a
        /// heap or a stack without the room. clp(Z) sorts a list of queue
        /// terms on every constraint it posts.</summary>
        private void EmitInlineSort(int pc, Action emitBuiltinExit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            int doneDepth = _extraDepth;
            OpenBlock();                                    // $slow
            int slowDepth = _extraDepth;
            void GoSlow() => Op(new Branch((uint)(_extraDepth - slowDepth)));
            void GoDone() => Op(new Branch((uint)(_extraDepth - doneDepth)));
            long nil = _env.AtomCell(AtomTable.EmptyListId);
            void ByteAddr(uint baseLocal, uint indexLocal)
            {
                Op(new LocalGet(baseLocal));
                Op(new LocalGet(indexLocal));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
            }

            // L2: a partial list, or the host owes the type error.
            RegLoad(1); Op(new LocalSet(LC0)); Deref();
            OpenBlock();                                    // $l2ok
            OpenLoop();                                     // $l2
            {
                TagOfC0(); Op(new LocalSet(LT0));
                Op(new LocalGet(LT0)); Op(new Int32Constant((int)Tag.Ref)); Op(new Int32Equal());
                Op(new LocalGet(LT0)); Op(new Int32Constant((int)Tag.AttVar)); Op(new Int32Equal());
                Op(new Int32Or());
                Op(new LocalGet(LC0)); Op(new Int64Constant(nil)); Op(new Int64Equal());
                Op(new Int32Or());
                Op(new BranchIf(1));                        // -> $l2ok
                Op(new LocalGet(LT0)); Op(new Int32Constant((int)Tag.Lis)); Op(new Int32NotEqual());
                OpenIf(); GoSlow(); CloseNested();
                Op(new LocalGet(LC0)); Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
                CellLoadDyn(LHeapB, LT1, 1); Op(new LocalSet(LC0)); Deref();
                Op(new Branch(0));                          // -> $l2
            }
            CloseNested();                                  // $l2
            CloseNested();                                  // $l2ok

            // L1's elements, dereferenced, into an array above the stack
            // top; a second array beside it is the merge's other half, and
            // the comparator's worklist sits above both.
            ByteAddr(LStackB, LST); Op(new LocalSet(LSrtA));
            Op(new LocalGet(LStackB)); LoadSlot32(WasmAbi.StackLimit);
            Op(new Int32Constant(3)); Op(new Int32ShiftLeft()); Op(new Int32Add());
            Op(new LocalSet(LSrtE));                        // the stack's limit, for now
            Op(new Int32Constant(0)); Op(new LocalSet(LSrtN));
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            OpenBlock();                                    // $counted
            OpenLoop();                                     // $count
            {
                TagOfC0(); Op(new Int32Constant((int)Tag.Lis)); Op(new Int32NotEqual());
                Op(new BranchIf(1));                        // -> $counted
                // Room for this element in both arrays and a page for the
                // comparator, or the host.
                Op(new LocalGet(LSrtA));
                Op(new LocalGet(LSrtN)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new Int32Constant(4)); Op(new Int32ShiftLeft()); Op(new Int32Add());
                Op(new Int32Constant(256)); Op(new Int32Add());
                Op(new LocalGet(LSrtE)); Op(new Int32GreaterThanSigned());
                OpenIf(); GoSlow(); CloseNested();
                Op(new LocalGet(LC0)); Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                Op(new Int32WrapInt64()); Op(new LocalSet(LT1));      // the head's index
                CellLoadDyn(LHeapB, LT1, 1); Op(new LocalSet(LC2));   // the tail, kept
                CellLoadDyn(LHeapB, LT1); Op(new LocalSet(LC0)); Deref();
                ByteAddr(LSrtA, LSrtN); Op(new LocalGet(LC0)); Op(new Int64Store());
                Op(new LocalGet(LSrtN)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LSrtN));
                Op(new LocalGet(LC2)); Op(new LocalSet(LC0)); Deref();
                Op(new Branch(0));                          // -> $count
            }
            CloseNested();                                  // $count
            CloseNested();                                  // $counted
            // Only a spine ending in [] is ours: a variable, a packed
            // string, an improper end are the host's, and so is its error.
            Op(new LocalGet(LC0)); Op(new Int64Constant(nil)); Op(new Int64NotEqual());
            OpenIf(); GoSlow(); CloseNested();

            // One element or none: sorted already, and L2 is L1.
            Op(new LocalGet(LSrtN)); Op(new Int32Constant(2)); Op(new Int32LessThanSigned());
            OpenIf();
            {
                EmitUnifyTwo(() => RegLoad(1), () => RegLoad(0), pc, emitEscape: emitBuiltinExit);
                GoDone();
            }
            CloseNested();

            ByteAddr(LSrtA, LSrtN); Op(new LocalSet(LSrtB));
            StoreSlot64(WasmAbi.StackTop, () =>
            {
                Op(new LocalGet(LST));
                Op(new LocalGet(LSrtN)); Op(new Int32Constant(1)); Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64ExtendInt32Unsigned());
            });

            // The comparator over the cells at two addresses, into LT0; 3
            // is a pair only the host orders.
            void Compare(uint leftAddr, uint rightAddr)
            {
                Op(new LocalGet(leftAddr)); Op(new Int64Load());
                Op(new LocalGet(rightAddr)); Op(new Int64Load());
                Op(new LocalGet(0));
                Op(new WebAssembly.Instructions.Call(UseHelper(CompareIndex)));
                Op(new LocalSet(LT0));
                Op(new LocalGet(LT0)); Op(new Int32Constant(3)); Op(new Int32Equal());
                OpenIf(); GoSlow(); CloseNested();
            }
            // [dst] = [src]; both advance a cell.
            void Take(uint src, uint dst)
            {
                Op(new LocalGet(dst)); Op(new LocalGet(src)); Op(new Int64Load()); Op(new Int64Store());
                Op(new LocalGet(src)); Op(new Int32Constant(8)); Op(new Int32Add()); Op(new LocalSet(src));
                Op(new LocalGet(dst)); Op(new Int32Constant(8)); Op(new Int32Add()); Op(new LocalSet(dst));
            }
            // A + 8 * min(I + k * W, N) into outLocal.
            void RunEnd(int k, uint outLocal)
            {
                Op(new LocalGet(LSrtI)); Op(new LocalGet(LSrtW));
                if (k == 2) { Op(new Int32Constant(1)); Op(new Int32ShiftLeft()); }
                Op(new Int32Add()); Op(new LocalSet(LT1));
                Op(new LocalGet(LT1)); Op(new LocalGet(LSrtN)); Op(new Int32GreaterThanSigned());
                OpenIf(); Op(new LocalGet(LSrtN)); Op(new LocalSet(LT1)); CloseNested();
                ByteAddr(LSrtA, LT1); Op(new LocalSet(outLocal));
            }

            // Bottom-up merge sort between the two arrays, the width
            // doubling each pass; a tie takes the left element, so the sort
            // is stable and the earlier of two equal elements survives the
            // deduplication below, as the host's does.
            Op(new Int32Constant(1)); Op(new LocalSet(LSrtW));
            OpenBlock();                                    // $sorted
            OpenLoop();                                     // $widths
            {
                Op(new LocalGet(LSrtW)); Op(new LocalGet(LSrtN)); Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $sorted
                Op(new Int32Constant(0)); Op(new LocalSet(LSrtI));
                OpenBlock();                                // $runsDone
                OpenLoop();                                 // $runs
                {
                    Op(new LocalGet(LSrtI)); Op(new LocalGet(LSrtN)); Op(new Int32GreaterThanOrEqualSigned());
                    Op(new BranchIf(1));                    // -> $runsDone
                    ByteAddr(LSrtA, LSrtI); Op(new LocalSet(LSrtL));
                    RunEnd(1, LSrtM);
                    RunEnd(2, LSrtE);
                    Op(new LocalGet(LSrtM)); Op(new LocalSet(LSrtR));
                    ByteAddr(LSrtB, LSrtI); Op(new LocalSet(LSrtO));
                    OpenBlock();                            // $merged
                    OpenLoop();                             // $merge
                    {
                        Op(new LocalGet(LSrtL)); Op(new LocalGet(LSrtM)); Op(new Int32Equal());
                        OpenIf();
                        {
                            Op(new LocalGet(LSrtR)); Op(new LocalGet(LSrtE)); Op(new Int32Equal());
                            Op(new BranchIf(2));            // both spent -> $merged
                            Take(LSrtR, LSrtO);
                            Op(new Branch(1));              // -> $merge
                        }
                        CloseNested();
                        Op(new LocalGet(LSrtR)); Op(new LocalGet(LSrtE)); Op(new Int32Equal());
                        OpenIf();
                        {
                            Take(LSrtL, LSrtO);
                            Op(new Branch(1));              // -> $merge
                        }
                        CloseNested();
                        Compare(LSrtL, LSrtR);
                        Op(new LocalGet(LT0)); Op(new Int32Constant(2)); Op(new Int32Equal());
                        OpenIf(); Take(LSrtR, LSrtO); OpenElse(); Take(LSrtL, LSrtO); CloseNested();
                        Op(new Branch(0));                  // -> $merge
                    }
                    CloseNested();                          // $merge
                    CloseNested();                          // $merged
                    Op(new LocalGet(LSrtI));
                    Op(new LocalGet(LSrtW)); Op(new Int32Constant(1)); Op(new Int32ShiftLeft());
                    Op(new Int32Add()); Op(new LocalSet(LSrtI));
                    Op(new Branch(0));                      // -> $runs
                }
                CloseNested();                              // $runs
                CloseNested();                              // $runsDone
                Op(new LocalGet(LSrtA)); Op(new LocalSet(LT1));
                Op(new LocalGet(LSrtB)); Op(new LocalSet(LSrtA));
                Op(new LocalGet(LT1)); Op(new LocalSet(LSrtB));
                Op(new LocalGet(LSrtW)); Op(new Int32Constant(1)); Op(new Int32ShiftLeft());
                Op(new LocalSet(LSrtW));
                Op(new Branch(0));                          // -> $widths
            }
            CloseNested();                                  // $widths
            CloseNested();                                  // $sorted

            // Deduplicate in place: an element stays when it differs from
            // the last one kept.
            Op(new LocalGet(LSrtA)); Op(new Int32Constant(8)); Op(new Int32Add()); Op(new LocalSet(LSrtO));
            Op(new LocalGet(LSrtO)); Op(new LocalSet(LSrtR));
            ByteAddr(LSrtA, LSrtN); Op(new LocalSet(LSrtE));
            OpenBlock();                                    // $deduped
            OpenLoop();                                     // $dedupe
            {
                Op(new LocalGet(LSrtR)); Op(new LocalGet(LSrtE)); Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $deduped
                Op(new LocalGet(LSrtO)); Op(new Int32Constant(8)); Op(new Int32Subtract());
                Op(new LocalSet(LSrtL));                    // the last kept
                Compare(LSrtR, LSrtL);
                Op(new LocalGet(LT0)); Op(new Int32EqualZero());
                Op(new Int32EqualZero());
                OpenIf();
                {
                    Op(new LocalGet(LSrtO)); Op(new LocalGet(LSrtR)); Op(new Int64Load()); Op(new Int64Store());
                    Op(new LocalGet(LSrtO)); Op(new Int32Constant(8)); Op(new Int32Add()); Op(new LocalSet(LSrtO));
                }
                CloseNested();
                Op(new LocalGet(LSrtR)); Op(new Int32Constant(8)); Op(new Int32Add()); Op(new LocalSet(LSrtR));
                Op(new Branch(0));                          // -> $dedupe
            }
            CloseNested();                                  // $dedupe
            CloseNested();                                  // $deduped
            Op(new LocalGet(LSrtO)); Op(new LocalGet(LSrtA)); Op(new Int32Subtract());
            Op(new Int32Constant(3)); Op(new Int32ShiftRightUnsigned()); Op(new LocalSet(LSrtN));
            StoreSlotFromI32Local(WasmAbi.StackTop, LST);   // the scratch is spent

            // Room for 2N + 1 cells, or the host.
            Op(new LocalGet(LH));
            Op(new LocalGet(LSrtN)); Op(new Int32Constant(1)); Op(new Int32ShiftLeft()); Op(new Int32Add());
            Op(new Int32Constant(1)); Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark); Op(new Int32GreaterThanOrEqualSigned());
            OpenIf(); GoSlow(); CloseNested();

            // heap[H] = Lis(H + 1), heap[H + 1] = the element, pair after
            // pair, then [] -- the shape BuildList writes on the host.
            Op(new LocalGet(LH)); Op(new LocalSet(LSrtI));  // start
            Op(new Int32Constant(0)); Op(new LocalSet(LT1));
            OpenBlock();                                    // $built
            OpenLoop();                                     // $build
            {
                Op(new LocalGet(LT1)); Op(new LocalGet(LSrtN)); Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(1));                        // -> $built
                CellStoreDyn(LHeapB, LH, 0, () =>
                {
                    Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                    Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                    Op(new Int64ExtendInt32Unsigned());
                    Op(new Int64Or());
                });
                CellStoreDyn(LHeapB, LH, 1, () => LoadCopied(() => { ByteAddr(LSrtA, LT1); Op(new Int64Load()); }));
                Op(new LocalGet(LH)); Op(new Int32Constant(2)); Op(new Int32Add()); Op(new LocalSet(LH));
                Op(new LocalGet(LT1)); Op(new Int32Constant(1)); Op(new Int32Add()); Op(new LocalSet(LT1));
                Op(new Branch(0));                          // -> $build
            }
            CloseNested();                                  // $build
            CloseNested();                                  // $built
            CellStoreDyn(LHeapB, LH, 0, () => Op(new Int64Constant(nil)));
            Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add()); Op(new LocalSet(LH));

            // The answer is Lis(start + 1), against L2. A pair the inline
            // unify cannot decide leaves as the request, which the host
            // answers by the same unification over a list it builds again.
            EmitUnifyTwo(() => RegLoad(1), () =>
            {
                Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                Op(new LocalGet(LSrtI)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Or());
            }, pc, emitEscape: emitBuiltinExit);
            GoDone();
            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>ADR-056: the callee's meta-arguments take the module the
        /// goal ran in (LKH), as the host's QualifyMetaArgRegisters wraps
        /// them, over the positions the meta cache row carries (LKT, a bit
        /// each): <c>':'(Module, Arg)</c>, an argument already qualified left
        /// as it is, an attributed variable referenced rather than copied.
        /// The room was checked before the registers were overwritten.
        /// </summary>
        private void EmitQualifyMetaArgs()
        {
            OpenBlock();                                    // $qualified
            OpenLoop();                                     // $next
            {
                Op(new LocalGet(LKT));
                Op(new Int32EqualZero());
                Op(new BranchIf(1));                        // -> $qualified
                Op(new LocalGet(LKT));
                Op(new Int32CountTrailingZeroes());
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new LocalGet(LRegsB));
                Op(new Int32Add());
                Op(new LocalSet(LKStop));                   // the register's address
                Op(new LocalGet(LKT));
                Op(new LocalGet(LKT));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new Int32And());
                Op(new LocalSet(LKT));

                Op(new LocalGet(LKStop));
                Op(new Int64Load());
                Op(new LocalSet(LC2));
                Op(new LocalGet(LC2));
                Op(new LocalSet(LC0));
                Deref();
                TagOfC0();
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32Equal());
                OpenIf();
                {
                    Op(new LocalGet(LC0));
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LKBR));
                    CellLoadDyn(LHeapB, LKBR);
                    Op(new LocalSet(LC1));
                    EmitIsModuleTag(LC1);
                    Op(new BranchIf(1));                    // qualified already -> $next
                }
                CloseNested();

                Op(new LocalGet(LC2));
                Op(new Int64Constant(60));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int64Constant((long)Tag.AttVar));
                Op(new Int64Equal());
                OpenIf();
                {
                    Op(new LocalGet(LC2));
                    Op(new Int64Constant(Cell.PayloadMask));
                    Op(new Int64And());
                    Op(new LocalSet(LC2));                  // Ref(home)
                }
                CloseNested();

                CellStoreDyn(LHeapB, LH, 0,
                    () => Op(new Int64Constant(_env.FunctorCell(_env.ColonFunctorId))));
                CellStoreDyn(LHeapB, LH, 1, () => TaggedI32(LKH, Tag.Atom));
                CellStoreDyn(LHeapB, LH, 2, () => Op(new LocalGet(LC2)));
                Op(new LocalGet(LKStop));
                TaggedI32(LH, Tag.Str);
                Op(new Int64Store());
                Op(new LocalGet(LH));
                Op(new Int32Constant(3));
                Op(new Int32Add());
                Op(new LocalSet(LH));
                Op(new Branch(0));                          // -> $next
            }
            CloseNested();                                  // $next
            CloseNested();                                  // $qualified
        }

        /// <summary>Pushes whether the functor cell in <paramref name="cell"/>
        /// is one of the control constructs call/1 converts through: ','/2,
        /// ';'/2, '->'/2 and '*->'/2.</summary>
        private void EmitIsControl(uint cell)
        {
            for (int i = 0; i < BarrierConstructs.Length; i++)
            {
                Op(new LocalGet(cell));
                Op(new Int64Constant(_env.FunctorCell(BarrierConstructs[i].Construct)));
                Op(new Int64Equal());
                if (i > 0) Op(new Int32Or());
            }
        }

        /// <summary>Pushes whether the functor cell in <paramref name="cell"/>
        /// is '$mqual'/2 or ':'/2, the two (Module, Goal) pairs the host
        /// unwraps alike.</summary>
        private void EmitIsModuleTag(uint cell)
        {
            Op(new LocalGet(cell));
            Op(new Int64Constant(_env.FunctorCell(_env.MqualFunctorId)));
            Op(new Int64Equal());
            Op(new LocalGet(cell));
            Op(new Int64Constant(_env.FunctorCell(_env.ColonFunctorId)));
            Op(new Int64Equal());
            Op(new Int32Or());
        }

        /// <summary>Asks the host to run the builtin: the env trim rides the
        /// id (-1 none), and the chain resumes at <paramref name="resumePc"/>,
        /// or at CP for -1 (a tail call).</summary>
        private void EmitBuiltinRequest(int builtinId, int envTrim, int resumePc, int pc)
        {
            StoreSlot64(WasmAbi.BuiltinId,
                () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, envTrim))));
            if (resumePc < 0) StoreTailRequest(pc);
            else StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(_env.EncodeAddress(resumePc))));
            EmitReturn(WasmVerdict.BuiltinRequest);
        }

        /// <summary>A builtin in tail position returns to CP: the cursor is -1,
        /// and Pc names the instruction, by which the host knows whose call it
        /// is.</summary>
        private void StoreTailRequest(int pc)
        {
            StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(-1)));
            StoreSlot64(WasmAbi.Pc, () => Op(new Int64Constant(_env.EncodeAddress(pc))));
        }

        /// <summary>The builtins the four call forms reach through one entry:
        /// ADR-049's wake driver builtins, compare/3 and findall's collect
        /// loop, answered in the module when the answer is at hand;
        /// <paramref name="exit"/> asks the host otherwise. False: the builtin
        /// is not one of them.</summary>
        private bool TryEmitWakeSupport(int builtinId, int pc, Action exit)
        {
            if (_env.IsInlineCompare3(builtinId))
            {
                EmitInlineCompare3(pc, exit);
                return true;
            }
            if (_env.IsInlineGlobalStore(builtinId))
            {
                EmitInlineGlobalStore(pc, exit);
                return true;
            }
            var findall = _env.FindallFormOf(builtinId);
            if (findall == WasmFindallForm.Collect)
            {
                EmitInlineFindallCollect(pc, exit);
                return true;
            }
            if (findall != WasmFindallForm.None)
            {
                EmitInlineFindall(findall, pc, exit);
                return true;
            }
            switch (_env.WakeSupportOf(builtinId))
            {
                case WasmWakeSupport.CutBarrier:
                    // B0, kept in the mailbox where get_level reads it.
                    EmitFlagsCheck(pc);
                    EmitUnifyTwo(() => RegLoad(0),
                        () => IntCell(() => LoadSlot32(WasmAbi.CutBarrier)), pc, exit);
                    return true;
                case WasmWakeSupport.Settle:
                    // Only a /3 hook's proxy, an attributed variable, has
                    // anything to settle.
                    EmitFlagsCheck(pc);
                    RegLoad(0); Op(new LocalSet(LC0)); Deref();
                    TagOfC0(); Op(new Int32Constant((int)Tag.AttVar)); Op(new Int32Equal());
                    OpenIf();
                    exit();
                    CloseNested();
                    return true;
                case WasmWakeSupport.HookGoal:
                    EmitFlagsCheck(pc);
                    EmitInlineWakeHookGoal(pc, exit);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary><c>'$wake_hook_goal'/7</c> for a module whose hook is a
        /// <c>verify_attributes/4</c>: the goal the host builds, cell for
        /// cell and in its order, from the hook pair staged beside the module
        /// list. A /3 hook needs a proxy carrying an attribute, a module off
        /// the list needs a lookup, and outputs other than four distinct
        /// fresh variables need a unification: the host does those. Nothing
        /// is written before the last check.</summary>
        private void EmitInlineWakeHookGoal(int pc, Action exit)
        {
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            // The module, an atom on the list.
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            TagOfC0(); Op(new Int32Constant((int)Tag.Atom)); Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LAtMod));
            LoadSlot32(WasmAbi.AttrModuleBase); Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // -> $slow
            Op(new Int32Constant(0)); Op(new LocalSet(LAtSlot));
            OpenBlock();                                    // $found
            OpenLoop();                                     // $next
            {
                Op(new LocalGet(LAtSlot));
                LoadSlot32(WasmAbi.AttrModuleCount);
                Op(new Int32GreaterThanOrEqualSigned());
                Op(new BranchIf(2));                        // -> $slow
                LoadSlot32(WasmAbi.AttrModuleBase);
                Op(new LocalGet(LAtSlot)); Op(new Int32Constant(2)); Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int32Load());
                Op(new LocalGet(LAtMod));
                Op(new Int32Equal());
                Op(new BranchIf(1));                        // -> $found
                Op(new LocalGet(LAtSlot)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LAtSlot));
                Op(new Branch(0));                          // -> $next
            }
            CloseNested();                                  // $next
            CloseNested();                                  // $found

            // Its pair: LKT the hook's functor, LKH the goals' module.
            LoadSlot32(WasmAbi.AttrModuleBase);
            Op(new LocalGet(LAtSlot)); Op(new Int32Constant(3)); Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new LocalSet(LT0));
            Op(new LocalGet(LT0)); Op(new Int32Load { Offset = (uint)WasmAbi.AttrHookOffset });
            Op(new LocalSet(LKT));
            Op(new LocalGet(LT0)); Op(new Int32Load { Offset = (uint)WasmAbi.AttrHookOffset + 4 });
            Op(new LocalSet(LKH));
            // A hookless module: the builtin fails, which the driver reads as
            // nothing to run.
            Op(new LocalGet(LKT)); Op(new Int32Constant(WasmAbi.AttrHookNone)); Op(new Int32Equal());
            OpenIf();
            GoFail();
            CloseNested();
            Op(new LocalGet(LKT)); Op(new Int32Constant(0)); Op(new Int32LessThanSigned());
            Op(new BranchIf(0));                            // a /3 hook -> $slow

            // The outputs: four fresh variables, no two the same. Their homes
            // in LT0, LT1, LT2, LKStop.
            uint[] homes = { LT0, LT1, LT2, LKStop };
            for (int k = 0; k < homes.Length; k++)
            {
                RegLoad(3 + k); Op(new LocalSet(LC0)); Deref();
                TagOfC0(); Op(new Int32Constant((int)Tag.Ref)); Op(new Int32NotEqual());
                Op(new BranchIf(0));                        // bound or attributed -> $slow
                Op(new LocalGet(LDa)); Op(new LocalSet(homes[k]));
                for (int j = 0; j < k; j++)
                {
                    Op(new LocalGet(homes[j])); Op(new LocalGet(homes[k])); Op(new Int32Equal());
                    Op(new BranchIf(0));                    // -> $slow
                }
            }

            // Room: a cell for the value, the goals variable, the five-cell
            // goal; three trail entries.
            Op(new LocalGet(LH)); Op(new Int32Constant(7)); Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LTR)); Op(new Int32Constant(3)); Op(new Int32Add());
            LoadSlot32(WasmAbi.TrailLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));                            // -> $slow

            // The value's slot: the Ref the interrupt put in the batch, or a
            // cell of its own for a value that reached the register directly.
            RegLoad(1); Op(new LocalSet(LC0));
            TagOfC0(); Op(new LocalSet(LAtVal));
            Op(new LocalGet(LAtVal)); Op(new Int32Constant((int)Tag.Ref)); Op(new Int32Equal());
            Op(new LocalGet(LAtVal)); Op(new Int32Constant((int)Tag.AttVar)); Op(new Int32Equal());
            Op(new Int32Or());
            OpenIf();
            {
                Op(new LocalGet(LC0)); Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                Op(new Int32WrapInt64()); Op(new LocalSet(LAtVal));
            }
            OpenElse();
            {
                CellStoreDyn(LHeapB, LH, 0, () => Op(new LocalGet(LC0)));
                Op(new LocalGet(LH)); Op(new LocalSet(LAtVal));
                Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LH));
            }
            CloseNested();

            // The goals variable at H (LKBR), the goal after it (LKBW):
            // hook(Module, Value, Other, Goals).
            Op(new LocalGet(LH)); Op(new LocalSet(LKBR));
            Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LKBW));
            CellStoreDyn(LHeapB, LH, 0, () => { Op(new LocalGet(LKBR)); Op(new Int64ExtendInt32Unsigned()); });
            CellStoreDyn(LHeapB, LH, 1, () => TaggedI32(LKT, Tag.Functor));
            CellStoreDyn(LHeapB, LH, 2, () => TaggedI32(LAtMod, Tag.Atom));
            CellStoreDyn(LHeapB, LH, 3, () => { Op(new LocalGet(LAtVal)); Op(new Int64ExtendInt32Unsigned()); });
            CellStoreDyn(LHeapB, LH, 4, () => LoadCopied(() => RegLoad(2)));
            CellStoreDyn(LHeapB, LH, 5, () => { Op(new LocalGet(LKBR)); Op(new Int64ExtendInt32Unsigned()); });
            Op(new LocalGet(LH)); Op(new Int32Constant(6)); Op(new Int32Add());
            Op(new LocalSet(LH));

            // The outputs, bound as the host binds them: the goal; the goals
            // variable, the younger of the two, pointing at the caller's;
            // [] for the proxy; the goals' module.
            Op(new LocalGet(LT0)); Op(new LocalSet(LDa));
            EmitBindDa(pc, () => TaggedI32(LKBW, Tag.Str));
            CellStoreDyn(LHeapB, LKBR, 0, () => { Op(new LocalGet(LT1)); Op(new Int64ExtendInt32Unsigned()); });
            Op(new LocalGet(LT2)); Op(new LocalSet(LDa));
            EmitBindDa(pc, () => Op(new Int64Constant(_env.AtomCell(AtomTable.EmptyListId))));
            Op(new LocalGet(LKStop)); Op(new LocalSet(LDa));
            EmitBindDa(pc, () => TaggedI32(LKH, Tag.Atom));
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            exit();
            CloseNested();                                  // $done
        }

        /// <summary>findall's collect loop, parked for the host in the ring
        /// WasmAbi.FindallRingBase names: '$findall_push' opens a buffer (a
        /// functor cell) and '$findall_record_s' of an atom or an integer is
        /// the cell itself. Anything else, or no room, is the request, after
        /// which the host has drained what was parked before it.</summary>
        private void EmitInlineFindall(WasmFindallForm form, int pc, Action exit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            LoadSlot32(WasmAbi.FindallRingBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // -> $slow
            LoadSlot32(WasmAbi.FindallRingTop);
            LoadSlot32(WasmAbi.FindallRingLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));                            // -> $slow
            if (form == WasmFindallForm.Record)
            {
                RegLoad(0); Op(new LocalSet(LC0)); Deref();
                TagOfC0(); Op(new LocalSet(LT0));
                Op(new LocalGet(LT0)); Op(new Int32Constant((int)Tag.Atom)); Op(new Int32NotEqual());
                Op(new LocalGet(LT0)); Op(new Int32Constant((int)Tag.Int)); Op(new Int32NotEqual());
                Op(new Int32And());
                OpenIf();
                {
                    // A term is laid beside the ring, and its entry is the
                    // cell that names the copy. One with a variable, or
                    // with no room left, is the request.
                    Op(new LocalGet(LC0));
                    Op(new LocalGet(0));
                    Op(new WebAssembly.Instructions.Call(UseHelper(SolutionIndex)));
                    Op(new LocalSet(LT1));
                    Op(new LocalGet(LT1));
                    Op(new Int32EqualZero());
                    Op(new BranchIf(1));                    // -> $slow
                    LoadSlot32(WasmAbi.FindallRingBase);
                    Op(new LocalGet(LT1));
                    Op(new Int32Constant(WasmAbi.FindallRingEntries - 1));
                    Op(new Int32Add());
                    Op(new Int32Constant(3));
                    Op(new Int32ShiftLeft());
                    Op(new Int32Add());
                    Op(new Int64Load());
                    Op(new LocalSet(LC0));
                }
                CloseNested();
            }
            LoadSlot32(WasmAbi.FindallRingBase);
            LoadSlot32(WasmAbi.FindallRingTop);
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            if (form == WasmFindallForm.Record) Op(new LocalGet(LC0));
            else
            {
                // The buffer's entry says where the call's terms start.
                Op(new Int64Constant((long)Tag.Functor << Cell.TagShift));
                LoadSlot64(WasmAbi.FindallImageTop);
                Op(new Int64Or());
            }
            Op(new Int64Store());
            StoreSlot64(WasmAbi.FindallRingTop, () =>
            {
                LoadSlot64(WasmAbi.FindallRingTop);
                Op(new Int64Constant(1));
                Op(new Int64Add());
            });
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            exit();
            CloseNested();                                  // $done
        }

        /// <summary><c>b_setval(Key, Value)</c> made in the global-variable
        /// image: the key's row takes the value, so a read later in the chain
        /// sees it, and the write is parked for the host with the old value
        /// beside it, under a MutableSet trail entry the module writes with the
        /// log index the host's record will have. The value is what the
        /// host's write keeps: a variable as a reference to its home, anything
        /// else as itself. A key the image lacks (a first write, another
        /// activation's) or a snapshot is the request, as is a full ring or
        /// trail.</summary>
        private void EmitInlineGlobalStore(int pc, Action exit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            LoadSlot32(WasmAbi.GlobalWriteBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // -> $slow
            LoadSlot32(WasmAbi.GlobalWriteTop);
            LoadSlot32(WasmAbi.GlobalWriteLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));                            // -> $slow
            LoadSlot32(WasmAbi.ExtraTrailBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // -> $slow
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new Int32Constant(1));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.ExtraTrailLimit);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));                            // -> $slow

            // The key, an atom, and its row.
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Atom));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT1));                          // the key's atom id
            LoadSlot32(WasmAbi.GlobalVarBase);
            Op(new LocalSet(LT0));                          // the row
            Op(new LocalGet(LT0));
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // no image -> $slow
            LoadSlot32(WasmAbi.GlobalVarCount);
            Op(new LocalSet(LT2));                          // pairs left
            OpenBlock();                                    // $found
            OpenLoop();
            {
                Op(new LocalGet(LT2));
                Op(new Int32Constant(0));
                Op(new Int32LessThanOrEqualSigned());
                Op(new BranchIf(2));                        // not there -> $slow
                Op(new LocalGet(LT0));
                Op(new Int64Load());
                Op(new Int32WrapInt64());
                Op(new LocalGet(LT1));
                Op(new Int32Equal());
                Op(new BranchIf(1));                        // -> $found
                Op(new LocalGet(LT0));
                Op(new Int32Constant(16));
                Op(new Int32Add());
                Op(new LocalSet(LT0));
                Op(new LocalGet(LT2));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LT2));
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();                                  // $found: LT0
            Op(new LocalGet(LT0));
            Op(new Int64Load { Offset = 8 });
            Op(new LocalSet(LU1));                          // the old value
            Op(new LocalGet(LU1));
            Op(new Int64Constant(WasmAbi.GlobalVarPayloadSentinel));
            Op(new Int64Equal());
            Op(new BranchIf(0));                            // a snapshot -> $slow

            // The value as the host keeps it.
            RegLoad(1); Op(new LocalSet(LC0));
            TagOfC0();
            Op(new Int32Constant((int)Tag.Ref));
            Op(new Int32Equal());
            OpenIf();
            {
                Deref();
                TagOfC0(); Op(new LocalSet(LKT));
                Op(new LocalGet(LKT)); Op(new Int32Constant((int)Tag.Ref)); Op(new Int32Equal());
                Op(new LocalGet(LKT)); Op(new Int32Constant((int)Tag.AttVar)); Op(new Int32Equal());
                Op(new Int32Or());
                OpenIf();
                {
                    Op(new LocalGet(LDa));
                    Op(new Int64ExtendInt32Unsigned());
                    Op(new LocalSet(LC0));                  // Ref(home)
                }
                CloseNested();
            }
            CloseNested();

            // The ring entry, the row, the trail entry.
            LoadSlot32(WasmAbi.GlobalWriteBase);
            LoadSlot32(WasmAbi.GlobalWriteTop);
            Op(new Int32Constant(WasmAbi.GlobalWriteEntryLongs * 8));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKH));
            Op(new LocalGet(LKH));
            Op(new LocalGet(LT1));
            Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Store());
            Op(new LocalGet(LKH));
            Op(new LocalGet(LC0));
            Op(new Int64Store { Offset = 8 });
            Op(new LocalGet(LKH));
            Op(new LocalGet(LU1));
            Op(new Int64Store { Offset = 16 });
            Op(new LocalGet(LT0));
            Op(new LocalGet(LC0));
            Op(new Int64Store { Offset = 8 });

            LoadSlot32(WasmAbi.ExtraTrailBase);
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new Int32Constant(WasmAbi.ExtraTrailEntryBytes));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKT));
            Op(new LocalGet(LKT));
            Op(new Int32Constant((int)Shumway.Core.TrailType.MutableSet));
            Op(new Int32Store8 { Offset = (uint)WasmAbi.ExtraTrailTypeOffset });
            Op(new LocalGet(LKT));
            LoadSlot32(WasmAbi.ExternalTrailLogLength);
            LoadSlot32(WasmAbi.GlobalWriteTop);
            Op(new Int32Add());
            Op(new Int32Store { Offset = (uint)WasmAbi.ExtraTrailHeapIdxOffset });
            Op(new LocalGet(LKT));
            Op(new Int64Constant(0));
            Op(new Int64Store { Offset = (uint)WasmAbi.ExtraTrailOldValueOffset });
            Op(new LocalGet(LKT));
            Op(new LocalGet(LTR));
            Op(new Int32Store { Offset = (uint)WasmAbi.ExtraTrailMarkerOffset });
            StoreSlot64(WasmAbi.ExtraTrailTop, () =>
            {
                LoadSlot64(WasmAbi.ExtraTrailTop);
                Op(new Int64Constant(1));
                Op(new Int64Add());
            });
            StoreSlot64(WasmAbi.GlobalWriteTop, () =>
            {
                LoadSlot64(WasmAbi.GlobalWriteTop);
                Op(new Int64Constant(1));
                Op(new Int64Add());
            });
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            exit();
            CloseNested();                                  // $done
        }

        /// <summary><c>'$findall_collect'(List)</c> of a call that is still
        /// all in the ring: its buffer's entry and every solution after
        /// it. The list is laid out as the host's collect lays it, a pair per
        /// solution, and the entries are taken back off the ring, so the host
        /// never sees the call. A call whose buffer the host already holds (a
        /// request since drained the ring) is the request.</summary>
        private void EmitInlineFindallCollect(int pc, Action exit)
        {
            EmitFlagsCheck(pc);
            long nil = _env.AtomCell(AtomTable.EmptyListId);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            LoadSlot32(WasmAbi.FindallRingBase);
            Op(new Int32EqualZero());
            Op(new BranchIf(0));                            // -> $slow
            // The list goes to a fresh variable, the shape findall/3 has:
            // a binding that cannot fail. Anything else is the host's to
            // unify, and a failure there pops the buffer it holds.
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Ref));
            Op(new Int32NotEqual());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LDa));
            Op(new LocalSet(LAtHome));                      // the variable

            // The innermost buffer still parked: the last entry that opens one.
            LoadSlot32(WasmAbi.FindallRingTop);
            Op(new LocalSet(LKT));
            OpenBlock();                                    // $found
            OpenLoop();
            {
                Op(new LocalGet(LKT));
                Op(new Int32EqualZero());
                Op(new BranchIf(2));                        // none parked -> $slow
                Op(new LocalGet(LKT));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LKT));
                LoadSlot32(WasmAbi.FindallRingBase);
                Op(new LocalGet(LKT));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new Int64Constant(Cell.TagShift));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int64Constant((long)Tag.Functor));
                Op(new Int64Equal());
                Op(new BranchIf(1));                        // -> $found
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();                                  // $found: LKT

            // n = top - LKT - 1 solutions, two cells each.
            LoadSlot32(WasmAbi.FindallRingTop);
            Op(new LocalGet(LKT));
            Op(new Int32Subtract());
            Op(new Int32Constant(1));
            Op(new Int32Subtract());
            Op(new LocalSet(LKH));

            // The call's terms beside the ring: from where its buffer's
            // entry says (LKBar) to the top, LKEB cells.
            LoadSlot32(WasmAbi.FindallRingBase);
            Op(new LocalGet(LKT));
            Op(new Int32Constant(3));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int64Load());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LKBar));
            LoadSlot32(WasmAbi.FindallImageTop);
            Op(new LocalGet(LKBar));
            Op(new Int32Subtract());
            Op(new LocalSet(LKEB));

            Op(new LocalGet(LH));
            Op(new LocalGet(LKH));
            Op(new Int32Constant(1));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new LocalGet(LKEB));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(0));                            // -> $slow

            // The terms go after the list's pairs, and an entry that names
            // one is moved by LAtKey to name it there.
            Op(new LocalGet(LH));
            Op(new LocalGet(LKH));
            Op(new Int32Constant(1));
            Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new LocalGet(LKBar));
            Op(new Int32Subtract());
            Op(new Int64ExtendInt32Signed());
            Op(new LocalSet(LAtKey));
            Op(new LocalGet(LKEB));
            OpenIf();
            {
                Op(new LocalGet(LKBar));
                Op(new Int64ExtendInt32Unsigned());
                Op(new LocalGet(LH));
                Op(new LocalGet(LKH));
                Op(new Int32Constant(1));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64ExtendInt32Unsigned());
                Op(new LocalGet(0));
                Op(new WebAssembly.Instructions.Call(UseHelper(SolutionsBackIndex)));
                Op(new LocalSet(LT0));
            }
            CloseNested();

            Op(new Int64Constant(nil));
            Op(new LocalSet(LU0));                          // the list
            Op(new LocalGet(LKH));
            OpenIf();
            {
                // pair i at H + 2i: the solution, then the next pair or [].
                Op(new Int32Constant(0));
                Op(new LocalSet(LKStop));
                OpenBlock();
                OpenLoop();
                {
                    Op(new LocalGet(LKStop));
                    Op(new LocalGet(LKH));
                    Op(new Int32GreaterThanOrEqualSigned());
                    Op(new BranchIf(1));
                    Op(new LocalGet(LKStop));
                    Op(new Int32Constant(1));
                    Op(new Int32ShiftLeft());
                    Op(new LocalGet(LH));
                    Op(new Int32Add());
                    Op(new LocalSet(LKBR));                 // the pair
                    CellStoreDyn(LHeapB, LKBR, 0, () =>
                    {
                        LoadSlot32(WasmAbi.FindallRingBase);
                        Op(new LocalGet(LKT));
                        Op(new LocalGet(LKStop));
                        Op(new Int32Add());
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new Int32Constant(3));
                        Op(new Int32ShiftLeft());
                        Op(new Int32Add());
                        Op(new Int64Load());
                        Op(new LocalSet(LC0));
                        EmitNamesATerm(LC0);
                        OpenIf();
                        Op(new LocalGet(LC0));
                        Op(new LocalGet(LAtKey));
                        Op(new Int64Add());
                        Op(new LocalSet(LC0));
                        CloseNested();
                        Op(new LocalGet(LC0));
                    });
                    Op(new LocalGet(LKStop));
                    Op(new Int32Constant(1));
                    Op(new Int32Add());
                    Op(new LocalSet(LKStop));
                    CellStoreDyn(LHeapB, LKBR, 1, () =>
                    {
                        Op(new LocalGet(LKStop));
                        Op(new LocalGet(LKH));
                        Op(new Int32LessThanSigned());
                        OpenIf(BlockType.Int64);
                        {
                            Op(new LocalGet(LKBR));
                            Op(new Int32Constant(2));
                            Op(new Int32Add());
                            Op(new Int64ExtendInt32Unsigned());
                            Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                            Op(new Int64Or());
                        }
                        OpenElse();
                        Op(new Int64Constant(nil));
                        CloseNested();
                    });
                    Op(new Branch(0));
                }
                CloseNested();
                CloseNested();
                TaggedI32(LH, Tag.Lis);
                Op(new LocalSet(LU0));
                Op(new LocalGet(LH));
                Op(new LocalGet(LKH));
                Op(new Int32Constant(1));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalGet(LKEB));
                Op(new Int32Add());
                Op(new LocalSet(LH));
            }
            CloseNested();

            // The call is the module's now: off the ring, its terms with
            // it, then the list bound.
            StoreSlot64(WasmAbi.FindallRingTop, () =>
            {
                Op(new LocalGet(LKT));
                Op(new Int64ExtendInt32Signed());
            });
            StoreSlotFromI32Local(WasmAbi.FindallImageTop, LKBar);
            Op(new LocalGet(LAtHome));
            Op(new LocalSet(LDa));
            EmitBindDa(pc, () => Op(new LocalGet(LU0)));
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            exit();
            CloseNested();                                  // $done
        }

        /// <summary><c>compare(Order, A, B)</c> over the module's comparator:
        /// the order atom unified with X0. An Order bound to anything but the
        /// three atoms is an error the host raises, and a pair the comparator
        /// hands back (two atoms, a float, ...) the host orders; so does
        /// <paramref name="exit"/>, before anything is written.</summary>
        private void EmitInlineCompare3(int pc, Action exit)
        {
            EmitFlagsCheck(pc);
            long lt = _env.AtomCell(AtomTable.Intern("<", permanent: true).Id);
            long eq = _env.AtomCell(AtomTable.Intern("=", permanent: true).Id);
            long gt = _env.AtomCell(AtomTable.Intern(">", permanent: true).Id);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            // Order: a variable, or one of the three atoms.
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Ref));
            Op(new Int32NotEqual());
            OpenIf();
            {
                Op(new LocalGet(LC0)); Op(new Int64Constant(lt)); Op(new Int64NotEqual());
                Op(new LocalGet(LC0)); Op(new Int64Constant(eq)); Op(new Int64NotEqual());
                Op(new Int32And());
                Op(new LocalGet(LC0)); Op(new Int64Constant(gt)); Op(new Int64NotEqual());
                Op(new Int32And());
                Op(new BranchIf(1));                        // -> $slow
            }
            CloseNested();

            // The comparator works above the stack top.
            StoreSlotFromI32Local(WasmAbi.StackTop, LST);
            RegLoad(1);
            RegLoad(2);
            Op(new LocalGet(0));
            Op(new WebAssembly.Instructions.Call(UseHelper(CompareIndex)));
            Op(new LocalSet(LT0));
            Op(new LocalGet(LT0));
            Op(new Int32Constant(3));
            Op(new Int32Equal());
            Op(new BranchIf(0));                            // -> $slow

            // 0 equal, 1 smaller, 2 greater.
            Op(new LocalGet(LT0));
            OpenIf();
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant(1));
                Op(new Int32Equal());
                OpenIf();
                Op(new Int64Constant(lt)); Op(new LocalSet(LU0));
                OpenElse();
                Op(new Int64Constant(gt)); Op(new LocalSet(LU0));
                CloseNested();
            }
            OpenElse();
            Op(new Int64Constant(eq)); Op(new LocalSet(LU0));
            CloseNested();
            EmitUnifyTwo(() => RegLoad(0), () => Op(new LocalGet(LU0)), pc, exit);
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            exit();
            CloseNested();                                  // $done
        }

        /// <summary>An arithmetic comparison of X0 and X1 when both are small
        /// integers. Anything else (an expression to evaluate, a float, a big
        /// integer, a rational, a variable) is the host's to evaluate or to
        /// raise on, through <paramref name="exit"/>, before anything is
        /// decided.</summary>
        private void EmitInlineArithCompare(int pc, WasmArithCompare rel, Action exit)
        {
            EmitFlagsCheck(pc);
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LC2));
            RegLoad(1); Op(new LocalSet(LC0)); Deref();
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow

            // Both Int: xor with the Int tag clears the tag bits of an Int
            // cell and of no other.
            long intTag = (long)Tag.Int << 60;
            Op(new LocalGet(LC2)); Op(new Int64Constant(intTag)); Op(new Int64ExclusiveOr());
            Op(new LocalGet(LC0)); Op(new Int64Constant(intTag)); Op(new Int64ExclusiveOr());
            Op(new Int64Or());
            Op(new Int64Constant(60));
            Op(new Int64ShiftRightUnsigned());
            Op(new Int32WrapInt64());
            Op(new BranchIf(0));                            // -> $slow

            // The same tag on both sides, so shifted past it the cells order
            // as their values do.
            Op(new LocalGet(LC2)); Op(new Int64Constant(4)); Op(new Int64ShiftLeft());
            Op(new LocalGet(LC0)); Op(new Int64Constant(4)); Op(new Int64ShiftLeft());
            Op(rel switch
            {
                WasmArithCompare.Equal => new Int64Equal(),
                WasmArithCompare.NotEqual => new Int64NotEqual(),
                WasmArithCompare.Less => new Int64LessThanSigned(),
                WasmArithCompare.Greater => new Int64GreaterThanSigned(),
                WasmArithCompare.LessOrEqual => new Int64LessThanOrEqualSigned(),
                WasmArithCompare.GreaterOrEqual => (Instruction)new Int64GreaterThanOrEqualSigned(),
                _ => throw new ArgumentOutOfRangeException(nameof(rel)),
            });
            Op(new Int32EqualZero());
            OpenIf();
            GoFail();
            CloseNested();
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            exit();
            CloseNested();                                  // $done
        }

        /// <summary>A cell of <paramref name="tag"/> whose payload is the i32
        /// in <paramref name="local"/>.</summary>
        private void TaggedI32(uint local, Tag tag)
        {
            Op(new LocalGet(local));
            Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Constant((long)tag << Cell.TagShift));
            Op(new Int64Or());
        }

        /// <summary>A one-argument test answered by one of the module's
        /// walkers over X0 -- 0 fails, 1 succeeds, 2 declines to the host.
        /// </summary>
        private void EmitInlineWalk(int walker, int pc, Action emitBuiltinExit)
        {
            EmitFlagsCheck(pc);
            OpenBlock();                                    // $done
            OpenBlock();                                    // $slow
            // The walk works above the stack top, so the top has to be where
            // the mailbox says before it runs.
            StoreSlotFromI32Local(WasmAbi.StackTop, LST);
            RegLoad(0);
            Op(new LocalGet(0));
            Op(new WebAssembly.Instructions.Call(UseHelper(walker)));
            Op(new LocalSet(LT0));
            Op(new LocalGet(LT0));
            Op(new Int32Constant(2));
            Op(new Int32Equal());
            Op(new BranchIf(0));                            // -> $slow
            Op(new LocalGet(LT0));
            Op(new Int32EqualZero());
            OpenIf();
            GoFail();
            CloseNested();
            Op(new Branch(1));                              // -> $done
            CloseNested();                                  // $slow
            emitBuiltinExit();
            CloseNested();                                  // $done
        }

        /// <summary>Probes the image for a home's row count, which is kept
        /// under a module id no module has.
        ///
        /// <para>It is what says whether a write creates or destroys the
        /// record: a promotion needs the count to be zero, and a removal
        /// needs to know whether the row it takes is the last one. Leaves
        /// the count, the row's address when there is one, and where a row
        /// would go when there is not -- the same three things the value
        /// probe leaves, because the two are the same probe over the same
        /// table.</para></summary>
        private void EmitAttrCountProbe()
        {
            Op(new Int32Constant(0)); Op(new LocalSet(LAtCntRow));
            Op(new Int32Constant(0)); Op(new LocalSet(LAtCntIns));
            Op(new Int32Constant(0)); Op(new LocalSet(LAtCntFresh));
            Op(new Int32Constant(0)); Op(new LocalSet(LAtCount));

            // key = ((home + 1) << 32) | (uint)-1
            Op(new LocalGet(LAtHome));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new Int64ExtendInt32Signed());
            Op(new Int64Constant(32));
            Op(new Int64ShiftLeft());
            Op(new Int64Constant(0xFFFFFFFFL));
            Op(new Int64Or());
            Op(new LocalSet(LU1));                          // the key

            // The same hash the host computes, with -1 for the module.
            Op(new LocalGet(LAtHome));
            Op(new Int32Constant(unchecked((int)2654435761u)));
            Op(new Int32Multiply());
            Op(new Int32Constant(unchecked((int)(-1 * 2246822519))));
            Op(new Int32Add());
            Op(new LocalSet(LKT));
            Op(new LocalGet(LKT));
            Op(new LocalGet(LKT));
            Op(new Int32Constant(15));
            Op(new Int32ShiftRightUnsigned());
            Op(new Int32ExclusiveOr());
            LoadSlot32(WasmAbi.AttrTableMask);
            Op(new Int32And());
            Op(new LocalSet(LKT));                          // the slot

            LoadSlot32(WasmAbi.AttrTableMask);
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LKStop));                       // one pass, no more

            OpenBlock();
            OpenLoop();
            {
                LoadSlot32(WasmAbi.AttrTableBase);
                Op(new LocalGet(LKT));
                Op(new Int32Constant(4));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalSet(LKH));                      // the row
                // Its key is read from memory each time rather than kept:
                // LU0 is the write's own, holding Attr's cell for as long
                // as the operation lasts.
                Op(new LocalGet(LKH));
                Op(new Int64Load());
                Op(new Int64Constant(0));
                Op(new Int64Equal());
                OpenIf();
                {
                    Op(new LocalGet(LAtCntIns));
                    Op(new Int32EqualZero());
                    OpenIf();
                    {
                        Op(new LocalGet(LKH));
                        Op(new LocalSet(LAtCntIns));
                        Op(new Int32Constant(1));
                        Op(new LocalSet(LAtCntFresh));
                    }
                    CloseNested();
                    Op(new Branch(2));
                }
                CloseNested();

                Op(new LocalGet(LKH));
                Op(new Int64Load());
                Op(new LocalGet(LU1));
                Op(new Int64Equal());
                OpenIf();
                {
                    Op(new LocalGet(LKH));
                    Op(new LocalSet(LAtCntRow));
                    Op(new LocalGet(LKH));
                    Op(new Int64Load { Offset = 8 });
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LAtCount));
                    Op(new Branch(2));
                }
                CloseNested();

                Op(new LocalGet(LKH));
                Op(new Int64Load());
                Op(new Int64Constant(-1));
                Op(new Int64Equal());
                Op(new LocalGet(LAtCntIns));
                Op(new Int32EqualZero());
                Op(new Int32And());
                OpenIf();
                {
                    Op(new LocalGet(LKH));
                    Op(new LocalSet(LAtCntIns));
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LAtCntFresh));
                }
                CloseNested();

                Op(new LocalGet(LKT));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                LoadSlot32(WasmAbi.AttrTableMask);
                Op(new Int32And());
                Op(new LocalSet(LKT));
                Op(new LocalGet(LKStop));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LKStop));
                Op(new LocalGet(LKStop));
                Op(new Int32EqualZero());
                Op(new BranchIf(1));
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>The trail entry a cell change owes, so backtracking puts
        /// the variable back the way it was. Written by the module because,
        /// like every other entry, it has to sit in order between whatever
        /// else the chain trails.</summary>
        private void EmitTrailCellChange(uint homeLocal, Action oldCell)
        {
            LoadSlot32(WasmAbi.ExtraTrailBase);
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new Int32Constant(WasmAbi.ExtraTrailEntryBytes));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKT));
            Op(new LocalGet(LKT));
            Op(new Int32Constant((int)Shumway.Core.TrailType.ValueChange));
            Op(new Int32Store8 { Offset = (uint)WasmAbi.ExtraTrailTypeOffset });
            Op(new LocalGet(LKT));
            Op(new LocalGet(homeLocal));
            Op(new Int32Store { Offset = (uint)WasmAbi.ExtraTrailHeapIdxOffset });
            Op(new LocalGet(LKT));
            oldCell();
            Op(new Int64Store { Offset = (uint)WasmAbi.ExtraTrailOldValueOffset });
            Op(new LocalGet(LKT));
            Op(new LocalGet(LTR));
            Op(new Int32Store { Offset = (uint)WasmAbi.ExtraTrailMarkerOffset });
            StoreSlot64(WasmAbi.ExtraTrailTop, () =>
            {
                LoadSlot32(WasmAbi.ExtraTrailTop);
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new Int64ExtendInt32Signed());
            });
        }

        /// <summary><c>T =.. L</c> with T unbound: read the list and build
        /// the term.
        ///
        /// <para>The half that asks the reverse question. Taking a term apart
        /// needs a functor id to give a name and an arity, which the forward
        /// mirror does; putting one together needs a name and an arity to
        /// give an id, and that is a table of its own. A functor nobody has
        /// interned yet has no id to find, and interning one is allocation
        /// the host owns -- so that declines, which is also what makes this
        /// safe: a wrong id would be a term of the wrong name.</para>
        ///
        /// <para>Two passes over the list, because the cell count is not
        /// known until the end: one to count and check the shape, one to
        /// copy. A variable's element is copied as a reference to where it
        /// lives, an attributed one included.</para>
        /// </summary>
        private void EmitUnivCompose(int pc, int slowDepth)
        {
            Op(new LocalGet(LC0));
            Op(new LocalSet(LU1));                          // T's own cell, kept

            // ---- pass one: how long, and is it a proper list ----
            RegLoad(1); Op(new LocalSet(LC0)); Deref();
            Op(new Int32Constant(0));
            Op(new LocalSet(LKER));                         // the length
            OpenBlock();
            OpenLoop();
            {
                TagOfC0();
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32NotEqual());
                Op(new BranchIf(1));
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKH));
                Op(new LocalGet(LKER));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKER));
                CellLoadDyn(LHeapB, LKH, 1);
                Op(new LocalSet(LC0)); Deref();
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();

            // It has to end in the empty list. A partial one is an
            // instantiation error and an improper one a type error, and
            // both are the engine's to raise.
            Op(new LocalGet(LC0));
            Op(new Int64Constant(_env.AtomCell(AtomTable.EmptyListId)));
            Op(new Int64NotEqual());
            Op(new BranchIf((uint)slowDepth));
            // An empty list, and a one-element list, are their own rules:
            // the first is a domain error and the second answers with the
            // element itself, which has to be atomic.
            Op(new LocalGet(LKER));
            Op(new Int32Constant(2));
            Op(new Int32LessThanSigned());
            Op(new BranchIf((uint)slowDepth));

            // ---- the head names the functor ----
            RegLoad(1); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LKH));
            CellLoadDyn(LHeapB, LKH);
            Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Atom));
            Op(new Int32NotEqual());
            Op(new BranchIf((uint)slowDepth));
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int32WrapInt64());
            Op(new LocalSet(LKT));                          // the atom

            // A '.'/2 term is a cons cell here, and the difference is not
            // cosmetic: the unifier calls two different tags a mismatch, so
            // a Str named '.' would be a term nothing matches. functor/3 and
            // the host's own =../2 both carry this same rule.
            Op(new LocalGet(LKT));
            Op(new Int32Constant(DotAtomId));
            Op(new Int32Equal());
            Op(new LocalGet(LKER));
            Op(new Int32Constant(3));
            Op(new Int32Equal());
            Op(new Int32And());
            Op(new LocalSet(LKDot));

            // The id is only wanted for a real compound.
            Op(new LocalGet(LKDot));
            Op(new Int32EqualZero());
            OpenIf();
            EmitFunctorReverseProbe(LKT, LKER, slowDepth + 1);
            CloseNested();

            // ---- room, then the functor cell and the arguments ----
            // A cons is two cells and no functor; a compound is one cell
            // for the functor and one per argument.
            Op(new LocalGet(LKDot));
            OpenIf(BlockType.Int32);
            Op(new Int32Constant(2));
            OpenElse();
            Op(new LocalGet(LKER));
            CloseNested();
            Op(new LocalSet(LKBR));                         // the cells wanted

            Op(new LocalGet(LH));
            Op(new LocalGet(LKBR));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf((uint)slowDepth));
            Op(new LocalGet(LH));
            Op(new LocalSet(LKBW));                         // the term's base
            Op(new LocalGet(LH));
            Op(new LocalGet(LKBR));
            Op(new Int32Add());
            Op(new LocalSet(LH));

            Op(new LocalGet(LKDot));
            Op(new Int32EqualZero());
            OpenIf();
            CellStoreDyn(LHeapB, LKBW, 0, () =>
            {
                Op(new LocalGet(LKPB));
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Constant((long)Tag.Functor << Cell.TagShift));
                Op(new Int64Or());
            });
            CloseNested();

            RegLoad(1); Op(new LocalSet(LC0)); Deref();
            Op(new Int32Constant(0));
            Op(new LocalSet(LKEW));                         // the argument index
            OpenBlock();
            OpenLoop();
            {
                TagOfC0();
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32NotEqual());
                Op(new BranchIf(1));
                Op(new LocalGet(LC0));
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LKH));
                // The head is the functor's name and is already spent; every
                // element after it is an argument.
                Op(new LocalGet(LKEW));
                OpenIf();
                {
                    // A cons has no functor cell, so its two elements sit one
                    // place earlier than a compound's arguments do.
                    Op(new LocalGet(LKBW));
                    Op(new LocalGet(LKEW));
                    Op(new Int32Add());
                    Op(new LocalGet(LKDot));
                    Op(new Int32Subtract());
                    Op(new LocalSet(LKStop));
                    CellStoreDyn(LHeapB, LKStop, 0, () => LoadCopied(() => CellLoadDyn(LHeapB, LKH)));
                }
                CloseNested();
                Op(new LocalGet(LKEW));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalSet(LKEW));
                CellLoadDyn(LHeapB, LKH, 1);
                Op(new LocalSet(LC0)); Deref();
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();

            // T is unbound, so this binds it -- through the ordinary path, so
            // the trail and the young-to-old rule are the engine's.
            EmitUnifyTwo(() => RegLoad(0), () =>
            {
                Op(new LocalGet(LKBW));
                Op(new Int64ExtendInt32Unsigned());
                Op(new LocalGet(LKDot));
                OpenIf(BlockType.Int64);
                Op(new Int64Constant((long)Tag.Lis << Cell.TagShift));
                OpenElse();
                Op(new Int64Constant((long)Tag.Str << Cell.TagShift));
                CloseNested();
                Op(new Int64Or());
            }, pc);
            // $done sits one past $slow, and going anywhere else lands in
            // the next arm of the switch: composing and then falling into
            // the compound case built a second term over the first.
            Op(new Branch((uint)(slowDepth + 1)));          // -> $done
        }

        /// <summary>The functor id for an atom and an arity, into LKPB. A
        /// miss is a functor nobody has interned, and interning one is the
        /// host's, so it declines.</summary>
        private void EmitFunctorReverseProbe(uint atomLocal, uint arityLocal,
                                             int slowDepth)
        {
            LoadSlot32(WasmAbi.FunctorReverseBase);
            Op(new Int32EqualZero());
            Op(new BranchIf((uint)slowDepth));

            // key = ((atom + 1) << 32) | (uint)(arity - 1)
            Op(new LocalGet(arityLocal));
            Op(new Int32Constant(1));
            Op(new Int32Subtract());
            Op(new LocalSet(LKStop));                       // the arity, one less
            Op(new LocalGet(atomLocal));
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new Int64ExtendInt32Signed());
            Op(new Int64Constant(32));
            Op(new Int64ShiftLeft());
            Op(new LocalGet(LKStop));
            Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Or());
            Op(new LocalSet(LU0));                          // the key

            Op(new LocalGet(atomLocal));
            Op(new Int32Constant(unchecked((int)2654435761u)));
            Op(new Int32Multiply());
            Op(new LocalGet(LKStop));
            Op(new Int32Constant(unchecked((int)2246822519u)));
            Op(new Int32Multiply());
            Op(new Int32Add());
            Op(new LocalSet(LKPB));
            Op(new LocalGet(LKPB));
            Op(new LocalGet(LKPB));
            Op(new Int32Constant(15));
            Op(new Int32ShiftRightUnsigned());
            Op(new Int32ExclusiveOr());
            LoadSlot32(WasmAbi.FunctorReverseMask);
            Op(new Int32And());
            Op(new LocalSet(LKPB));                         // the slot

            LoadSlot32(WasmAbi.FunctorReverseMask);
            Op(new Int32Constant(1));
            Op(new Int32Add());
            Op(new LocalSet(LKBR));                         // one pass, no more

            OpenBlock();
            OpenLoop();
            {
                LoadSlot32(WasmAbi.FunctorReverseBase);
                Op(new LocalGet(LKPB));
                Op(new Int32Constant(4));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new LocalSet(LKBW));
                Op(new LocalGet(LKBW));
                Op(new Int64Load());
                Op(new LocalSet(LU1Alt()));
                // An empty slot ends the probe: no such functor.
                Op(new LocalGet(LU1Alt()));
                Op(new Int64Constant(0));
                Op(new Int64Equal());
                Op(new BranchIf((uint)(slowDepth + 2)));
                Op(new LocalGet(LU1Alt()));
                Op(new LocalGet(LU0));
                Op(new Int64Equal());
                OpenIf();
                {
                    Op(new LocalGet(LKBW));
                    Op(new Int64Load { Offset = 8 });
                    Op(new Int32WrapInt64());
                    Op(new LocalSet(LKPB));
                    Op(new Branch(2));
                }
                CloseNested();
                Op(new LocalGet(LKPB));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                LoadSlot32(WasmAbi.FunctorReverseMask);
                Op(new Int32And());
                Op(new LocalSet(LKPB));
                Op(new LocalGet(LKBR));
                Op(new Int32Constant(1));
                Op(new Int32Subtract());
                Op(new LocalSet(LKBR));
                Op(new LocalGet(LKBR));
                Op(new Int32EqualZero());
                Op(new BranchIf((uint)(slowDepth + 2)));
                Op(new Branch(0));
            }
            CloseNested();
            CloseNested();
        }

        /// <summary>A scratch i64 the compose probe may spend: T's own cell
        /// is in LU1 and the key in LU0, so the row's key needs a third, and
        /// LC1 is deref's and free between derefs.</summary>
        private static uint LU1Alt() => LC1;

        private void EmitExecute(Instr ins)
        {
            EmitExecuteWakePoint(ins, null);
            EmitExecuteTail(ins.Pc);
        }

        /// <summary>An execute's boundary: a wakeup resumes by dispatching the
        /// callee, CP untouched; at a builtin callee, at this instruction.
        /// </summary>
        private void EmitExecuteWakePoint(Instr ins, Action? beforeRequest)
        {
            if (!_callee.TryGetValue(ins.Pc, out int callee)) { EmitFlagsCheck(ins.Pc); return; }
            if (_env.TryGetBuiltin(callee, out int builtinId))
            {
                // Resumed at this instruction, before anything it pops.
                EmitResumableWakePoint(ins, Shumway.Builtins.BuiltinsRegistry.GetById(builtinId).Arity);
                return;
            }
            EmitWakePoint(ins.Pc, FunctorTable.Lookup(callee).Arity,
                          () => _env.EncodeCallTarget(callee), beforeRequest);
        }

        private void EmitExecuteTail(int pc)
        {
            if (!_callee.TryGetValue(pc, out int callee))
                throw new WasmCompileException($"execute at {pc} has no call site");
            if (_env.TryGetBuiltin(callee, out int builtinId))
            {
                if (_env.IsInlineUnify(builtinId))
                {
                    // Tail =/2: unify, then proceed at Cp.
                    EmitInlineUnify(pc);
                    EmitProceedReturn();
                    return;
                }
                if (_env.TryGetInlineTypeTest(builtinId, out var tailTest))
                {
                    // Tail type test: answer it, then proceed at Cp.
                    EmitInlineTypeTest(tailTest, pc);
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineFunctor(builtinId))
                {
                    EmitInlineFunctor(pc);
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineTrivial(builtinId, out bool tailOk))
                {
                    EmitFlagsCheck(pc);
                    if (!tailOk) GoFail();
                    EmitProceedReturn();
                    return;
                }
                if (TryEmitWakeSupport(builtinId, pc, () => EmitBuiltinRequest(builtinId, 0, -1, pc)))
                {
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineArg(builtinId))
                {
                    EmitInlineArg(pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreTailRequest(pc);
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineAttrListWrite(builtinId, out bool awDel0))
                {
                    EmitInlineGetAttr(pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreTailRequest(pc);
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    }, missIsFailure: false, onValue: () => EmitInlineAttrListWrite(pc, awDel0));
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineGround(builtinId))
                {
                    EmitInlineGround(pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreTailRequest(pc);
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineUniv(builtinId))
                {
                    EmitInlineUniv(pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreTailRequest(pc);
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineGetFromAttrList(builtinId))
                {
                    EmitInlineGetAttr(pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreTailRequest(pc);
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    }, onValue: () => EmitAttrListWalk(pc));
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineGetAttr(builtinId))
                {
                    EmitInlineGetAttr(pc, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreTailRequest(pc);
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    EmitProceedReturn();
                    return;
                }
                if (_env.IsInlineCompare(builtinId, out bool tNeg))
                {
                    EmitInlineCompare(pc, tNeg, () =>
                    {
                        StoreSlot64(WasmAbi.BuiltinId,
                            () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                        StoreTailRequest(pc);
                        EmitReturn(WasmVerdict.BuiltinRequest);
                    });
                    EmitProceedReturn();
                    return;
                }
                // A builtin in tail position: run it, then proceed. Cursor -1
                // is that convention on the wire.
                StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(_env.EncodeBuiltinId(builtinId, 0))));
                StoreTailRequest(pc);
                EmitReturn(WasmVerdict.BuiltinRequest);
                return;
            }
            if (InGroup(OwnerAt(pc), callee, out int calleeEntry)
                || _snapshotEntryByFid.TryGetValue(callee, out calleeEntry) && callee == OwnerAt(pc))
            {
                // An in-group tail call: back to the dispatch at the entry,
                // unless the heap crossed the watermark (the engine collects
                // there). Baked for the same reason as EmitCall. ADR-023: a
                // snapshot's call to itself too, and the engine lowers the
                // watermark to zero while the snapshot may be stale.
                Op(new LocalGet(LH));
                LoadSlot32(WasmAbi.HeapWatermark);
                Op(new Int32GreaterThanOrEqualSigned());
                OpenIf();
                EmitDeopt(pc, 19);
                CloseNested();
                // A tail call still enters a new procedure: the next
                // iteration's neck_cut must see B as of this dispatch, not
                // the barrier the original entry came in with -- a body that
                // left choice points would be over-cut (SetB0(B) parity).
                StoreSlotFromI32Local(WasmAbi.CutBarrier, LB);
                GoTo(calleeEntry);
                return;
            }
            StoreSlotFromI32Local(WasmAbi.CutBarrier, LB);
            EmitForeignCallOrExit(callee, pc);
        }

        // ---- dispatch ----

        private void EmitSwitchOnTerm(int pc, int reg, int varA, int constA, int listA, int structA)
        {
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            TagOfC0(); Op(new LocalSet(LT0));

            // Ref (0) and everything without its own bucket -> the var chain.
            void IfTagGo(int tag, int addr)
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant(tag));
                Op(new Int32Equal());
                OpenIf();
                GoTo(addr);
                CloseNested();
            }
            IfTagGo((int)Tag.Int, constA);
            IfTagGo((int)Tag.Atom, constA);
            IfTagGo((int)Tag.Float, constA);
            IfTagGo((int)Tag.Lis, listA);
            IfTagGo((int)Tag.Str, structA);
            // A packed string is a cons or [] (ADR-047) -- shapes this slice
            // does not build; step aside rather than guess.
            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Pstr));
            Op(new Int32Equal());
            OpenIf();
            EmitDeopt(pc, 20);
            CloseNested();
            GoTo(varA);
        }

        private void EmitSwitchOnInteger(Instr ins, int reg, int tableId)
        {
            int b = Bias(ins);
            var table = Sec(ins).Predicate.SwitchTables[tableId];
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Int));
            Op(new Int32NotEqual());
            OpenIf();
            GoUnkeyed(b, table);
            CloseNested();
            // The payload, sign-extended from 60 bits.
            Op(new LocalGet(LC0));
            Op(new Int64Constant(4));
            Op(new Int64ShiftLeft());
            Op(new Int64Constant(4));
            Op(new Int64ShiftRightSigned());
            Op(new LocalSet(LC1));
            EmitKeySearch(b, table, key => key, () => Op(new LocalGet(LC1)), KeysAre.Literal);
            GoTo(b + table.MissAddress);
        }

        private void EmitSwitchOnAtom(Instr ins, int reg, int tableId)
        {
            int b = Bias(ins);
            var table = Sec(ins).Predicate.SwitchTables[tableId];
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            EmitKeySearch(b, table, key => _env.AtomCell(key), () => Op(new LocalGet(LC0)), KeysAre.Atoms);
            GoUnkeyed(b, table);
        }

        // What the keys of a switch are: values that are the same in every
        // process, or atoms or functors, whose cells a process gives.
        private enum KeysAre { Literal, Atoms, Functors }

        /// <summary>The search of a switch's keys: jumps to the target of the
        /// key <paramref name="load"/> pushes, and falls through when the
        /// table has no entry for it. Past <see cref="KeyScanLimit"/> keys
        /// the comparisons halve them, ordered by their cells: compared in
        /// turn, a call of the last of 2,000 keys paid for all of them. Where
        /// the cells are not the ones the module runs with, the order is the
        /// install's (<see cref="IWasmCompileEnv.OrderedKeys"/>), and the
        /// module names each key and its cursor by rank.</summary>
        private void EmitKeySearch(int b, SwitchTable table, Func<int, long> cellOf, Action load, KeysAre kind)
        {
            // The first entry of a key is the one a scan finds.
            var seen = new HashSet<int>();
            var keys = new List<int>(table.Count);
            var targets = new List<int>(table.Count);
            for (int k = 0; k < table.Count; k++)
                if (seen.Add(table.Keys[k]))
                {
                    keys.Add(table.Keys[k]);
                    targets.Add(b + table.Values[k]);
                }
            int n = keys.Count;
            var cells = new long[n];
            var order = new int[n];
            for (int k = 0; k < n; k++)
            {
                cells[k] = cellOf(keys[k]);
                order[k] = k;
            }
            Func<int, long> cellAt = rank => cells[order[rank]];
            Action<int> goAt = rank => GoTo(targets[order[rank]]);
            if (n > KeyScanLimit && (kind == KeysAre.Literal || _env.CellsAreFinal))
            {
                Array.Sort(order, (x, y) => cells[x].CompareTo(cells[y]));
                EmitKeyHalving(0, n, cellAt, goAt, load);
                return;
            }
            // CPS: a jump to a cursor names its function too, which a rank
            // does not say.
            if (n > KeyScanLimit && !_cps)
            {
                var cursors = new List<int>(n);
                foreach (int target in targets) cursors.Add(CursorOf(target));
                int ordered = _env.OrderedKeys(kind == KeysAre.Functors, keys, cursors);
                if (ordered >= 0)
                {
                    EmitKeyHalving(0, n, rank => _env.OrderedKeyCell(ordered, rank), rank =>
                    {
                        Op(new Int32Constant(_env.OrderedKeyCursor(ordered, rank)));
                        Op(new LocalSet(LCur));
                        BrDispatch();
                    }, load);
                    return;
                }
            }
            EmitKeyScan(0, n, cellAt, goAt, load);
        }

        private void EmitKeyScan(int lo, int hi, Func<int, long> cellAt, Action<int> goAt, Action load)
        {
            for (int rank = lo; rank < hi; rank++)
            {
                load();
                Op(new Int64Constant(cellAt(rank)));
                Op(new Int64Equal());
                OpenIf();
                goAt(rank);
                CloseNested();
            }
        }

        private void EmitKeyHalving(int lo, int hi, Func<int, long> cellAt, Action<int> goAt, Action load)
        {
            if (hi - lo <= Math.Max(1, KeyScanLimit))
            {
                EmitKeyScan(lo, hi, cellAt, goAt, load);
                return;
            }
            int mid = lo + (hi - lo) / 2;
            load();
            Op(new Int64Constant(cellAt(mid)));
            Op(new Int64LessThanSigned());
            OpenIf();
            EmitKeyHalving(lo, mid, cellAt, goAt, load);
            OpenElse();
            EmitKeyHalving(mid, hi, cellAt, goAt, load);
            CloseNested();
        }

        /// <summary>ADR-007, amendment: LC0 holds a dereferenced discriminator
        /// the table has no entry for, or one of another kind than its keys.
        /// A bound term of a kind the index tells apart is a miss; anything
        /// else takes the default, as <c>SwitchTable.ForUnkeyed</c> has it. A
        /// packed string is a miss when it is not empty: its length is in
        /// the cell.</summary>
        private void GoUnkeyed(int b, SwitchTable table)
        {
            if (table.MissAddress == table.DefaultAddress) { GoTo(b + table.DefaultAddress); return; }
            TagOfC0(); Op(new LocalSet(LT0));
            // Not bound yet: the whole bucket. First, since it is the case
            // that runs a bucket and the others end the call.
            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Ref));
            Op(new Int32Equal());
            OpenIf();
            GoTo(b + table.DefaultAddress);
            CloseNested();
            // Cell.AsPstrLength: 26 bits from bit 32.
            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Pstr));
            Op(new Int32Equal());
            OpenIf();
            {
                Op(new LocalGet(LC0));
                Op(new Int64Constant(0x03FF_FFFFL << 32));
                Op(new Int64And());
                Op(new Int64EqualZero());
                OpenIf();
                GoTo(b + table.DefaultAddress);
                CloseNested();
                GoTo(b + table.MissAddress);
            }
            CloseNested();
            foreach (Tag tag in new[] { Tag.Atom, Tag.Int, Tag.Float, Tag.Str, Tag.Lis })
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant((int)tag));
                Op(new Int32Equal());
                OpenIf();
                GoTo(b + table.MissAddress);
                CloseNested();
            }
            GoTo(b + table.DefaultAddress);
        }

        /// <summary>Structure dispatch, the interpreter's semantics exactly:
        /// a Str cell's functor cell (heap[index]) decides the branch; any
        /// other tag falls to the default chain (a Lis was routed by the term
        /// switch already; a mismatch belongs to the default's own tests).</summary>
        private void EmitSwitchOnStructure(Instr ins, int reg, int tableId)
        {
            int b = Bias(ins);
            var table = Sec(ins).Predicate.SwitchTables[tableId];
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32NotEqual());
            OpenIf();
            GoUnkeyed(b, table);
            CloseNested();
            // The functor cell at the Str payload's heap index.
            Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
            EmitKeySearch(b, table, key => _env.FunctorCell(key), () => CellLoadDyn(LHeapB, LT1),
                KeysAre.Functors);
            GoTo(b + table.MissAddress);
        }

        // ---- sub-argument indexing (ADR-027 / ADR-028) ----

        /// <summary>One hop of the bounded sub-path: LC0 holds a dereferenced
        /// cell, and this replaces it with its <paramref name="idx"/>-th
        /// argument, dereferenced. A hop that cannot be taken -- a cell that
        /// is not compound, an index past the arity — is a miss and jumps to
        /// <paramref name="missAddr"/>, which is the table's default: exactly
        /// what TryHop returning false does in the interpreter.
        ///
        /// <para>A packed string steps aside: its hops read the head element
        /// and the tail through engine helpers that have no wasm counterpart,
        /// and the interpreter re-runs the whole instruction after the deopt
        /// anyway.</para></summary>
        private void EmitSubHop(int idx, int missAddr, int pcForDeopt)
        {
            TagOfC0(); Op(new LocalSet(LT0));

            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Pstr));
            Op(new Int32Equal());
            OpenIf();
            EmitDeopt(pcForDeopt, 20);
            CloseNested();

            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Lis));
            Op(new Int32Equal());
            OpenIf();
            {
                // A cons has exactly two arguments, laid out at its payload.
                if ((uint)idx > 1u) GoTo(missAddr);
                else
                {
                    Op(new LocalGet(LC0)); Op(new Int32WrapInt64());
                    Op(new Int32Constant(idx)); Op(new Int32Add());
                    Op(new LocalSet(LT1));
                    CellLoadDyn(LHeapB, LT1);
                    Op(new LocalSet(LC0));
                    Deref();
                }
            }
            OpenElse();
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32NotEqual());
                OpenIf();
                GoTo(missAddr);                 // not compound: a miss
                CloseNested();

                // arity of the functor cell at the payload, from the host's
                // mirror of the functor table: one i64 per id, and the arity
                // is its low half.
                Op(new LocalGet(LC0)); Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));          // the structure's heap index
                LoadSlot32(WasmAbi.FunctorTableBase);
                CellLoadDyn(LHeapB, LT1);
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new Int32Constant(3)); Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new Int32WrapInt64());
                Op(new Int32Constant(idx));
                Op(new Int32LessThanOrEqualSigned());
                OpenIf();
                GoTo(missAddr);                 // index past the arity: a miss
                CloseNested();

                Op(new LocalGet(LT1));
                Op(new Int32Constant(1 + idx)); Op(new Int32Add());
                Op(new LocalSet(LT1));
                CellLoadDyn(LHeapB, LT1);
                Op(new LocalSet(LC0));
                Deref();
            }
            CloseNested();
        }

        /// <summary>Walks the whole sub-path into LC0 (sub1 &lt; 0 means one
        /// hop), leaving a dereferenced terminal.</summary>
        private void EmitSubWalk(int reg, int sub0, int sub1, int missAddr, int pcForDeopt)
        {
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            EmitSubHop(sub0, missAddr, pcForDeopt);
            if (sub1 >= 0) EmitSubHop(sub1, missAddr, pcForDeopt);
        }

        /// <summary>switch_on_atom_sub / switch_on_integer_sub: the terminal
        /// of the sub-path decides, and a terminal of the wrong type is the
        /// table's default — the cell comparison covers both, since an atom
        /// cell and an integer cell differ in their tag.</summary>
        private void EmitSwitchOnConstSub(Instr ins, bool atoms)
        {
            int b = Bias(ins);
            var table = Sec(ins).Predicate.SwitchTables[ins.I3];
            int miss = b + table.DefaultAddress;
            EmitSubWalk(ins.I0, ins.I1, ins.I2, miss, ins.Pc);
            EmitKeySearch(b, table, key => atoms ? _env.AtomCell(key) : Cell.Int(key).Data,
                () => Op(new LocalGet(LC0)), atoms ? KeysAre.Atoms : KeysAre.Literal);
            // The terminal was reached: one the table has not, or of another kind.
            GoUnkeyed(b, table);
        }

        /// <summary>switch_on_structure_sub: a Str terminal keys by its
        /// functor; a cons keys as './2' (ADR-017 inline lists carry no
        /// functor cell, and ADR-047 makes a non-empty packed string a cons
        /// too — that one steps aside in the hop above).</summary>
        private void EmitSwitchOnStructureSub(Instr ins)
        {
            int b = Bias(ins);
            var table = Sec(ins).Predicate.SwitchTables[ins.I3];
            int miss = b + table.DefaultAddress;
            EmitSubWalk(ins.I0, ins.I1, ins.I2, miss, ins.Pc);

            TagOfC0(); Op(new LocalSet(LT0));
            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Lis));
            Op(new Int32Equal());
            OpenIf();
            {
                // The cons key is the atom id of '.', not an interned './2':
                // the interpreter and the IL backend both look it up that way,
                // and a table this one keys differently silently misses.
                bool listed = false;
                for (int k = 0; k < table.Count && !listed; k++)
                    if (table.Keys[k] == FunctorTable.Cons)
                    { GoTo(b + table.Values[k]); listed = true; }
                if (!listed) GoTo(b + table.MissAddress);   // a list, and no clause keys one
            }
            CloseNested();

            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32NotEqual());
            OpenIf();
            GoUnkeyed(b, table);
            CloseNested();

            Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
            EmitKeySearch(b, table, key => _env.FunctorCell(key), () => CellLoadDyn(LHeapB, LT1),
                KeysAre.Functors);
            GoTo(b + table.MissAddress);
        }

        // ---- choice points (the engine's own layout, cell for cell) ----

        private void EmitTry(Instr ins)
            => EmitPushChoicePoint(ins.Pc, SelfFid(ins), ins.I1,
                                   bpAddress: ins.Pc + 9, gotoAddr: Bias(ins) + ins.I0);

        /// <summary>The engine's PushChoicePoint, cell for cell; jumps to
        /// <paramref name="gotoAddr"/> afterwards when one is given, else
        /// falls through.</summary>
        /// <summary>Trace mode, off unless a diagnostic turns it on before
        /// the module is compiled. When on, the module writes one record per
        /// commit-shaped event into a ring in the shared image, which the
        /// host drains when the chain comes out.
        ///
        /// <para>It exists because everything the module commits -- pushing
        /// a choice point, cutting one away -- happens inside wasm without
        /// calling anything the engine can see, so no host-side instrument
        /// can line those up against Tier 0's. Writing to memory rather than
        /// leaving the module keeps a traced build usable: a bounds check and
        /// two stores per event, against a verdict round trip per event.</para>
        ///
        /// <para>Compiled in only when armed, so an unarmed module is byte
        /// for byte the module it was before.</para></summary>

        /// <summary>One record: (kind | payload &lt;&lt; 8), appended if the
        /// ring has room. A full ring stops recording rather than wrapping --
        /// what is being compared is where two runs first differ, so the
        /// beginning is the part worth keeping.</summary>
        private void EmitTraceRecord(int kind, System.Action payload)
        {
            if (!WasmPredicateCompiler.TraceCommits) return;
            LoadSlot32(WasmAbi.TraceBase);
            Op(new Int32Constant(0));
            Op(new Int32NotEqual());
            OpenIf();
            {
                LoadSlot32(WasmAbi.TraceTop);
                LoadSlot32(WasmAbi.TraceLimit);
                Op(new Int32LessThanSigned());
                OpenIf();
                {
                    // ring[top] = kind | payload << 8
                    LoadSlot32(WasmAbi.TraceBase);
                    LoadSlot32(WasmAbi.TraceTop);
                    Op(new Int32Constant(3));
                    Op(new Int32ShiftLeft());
                    Op(new Int32Add());
                    Op(new Int64Constant(kind));
                    payload();
                    Op(new Int64ExtendInt32Signed());
                    Op(new Int64Constant(8));
                    Op(new Int64ShiftLeft());
                    Op(new Int64Or());
                    Op(new Int64Store());
                    StoreSlot64(WasmAbi.TraceTop, () =>
                    {
                        LoadSlot32(WasmAbi.TraceTop);
                        Op(new Int32Constant(1));
                        Op(new Int32Add());
                        Op(new Int64ExtendInt32Signed());
                    });
                }
                CloseNested();
            }
            CloseNested();
        }

        private void EmitPushChoicePoint(int pc, int fid, int arity, int bpAddress,
                                         int gotoAddr = -1)
        {
            // 1 = a choice point pushed, payload = where it lands.
            EmitTraceRecord(1, () => Op(new LocalGet(LST)));
            int size = 11 + arity;
            Op(new LocalGet(LST));
            Op(new Int32Constant(size));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.StackLimit);
            Op(new Int32GreaterThanSigned());
            OpenIf();
            EmitDeopt(pc, 21);
            CloseNested();

            // newB = ST; the CP words exactly as PushChoicePoint writes them.
            CellStoreDyn(LStackB, LST, 0, () => RawInt(() => Op(new Int32Constant(arity))));
            for (int r = 0; r < arity; r++)
                CellStoreDyn(LStackB, LST, 1 + r, () => RegLoad(r));
            int ctl = 1 + arity;
            CellStoreDyn(LStackB, LST, ctl + 0, () => RawInt(() => Op(new LocalGet(LE))));
            CellStoreDyn(LStackB, LST, ctl + 1, () => RawInt(() => Op(new LocalGet(LCP))));
            CellStoreDyn(LStackB, LST, ctl + 2, () => RawInt(() => Op(new LocalGet(LB))));
            CellStoreDyn(LStackB, LST, ctl + 3, () => RawInt(() =>
                Op(new Int32Constant(_env.EncodeBp(fid, bpAddress)))));
            CellStoreDyn(LStackB, LST, ctl + 4, () => RawInt(() => Op(new LocalGet(LTR))));
            CellStoreDyn(LStackB, LST, ctl + 5, () => RawInt(() => LoadSlot32(WasmAbi.ExtraTrailTop)));
            CellStoreDyn(LStackB, LST, ctl + 6, () => RawInt(() => Op(new LocalGet(LH))));
            CellStoreDyn(LStackB, LST, ctl + 7, () => RawInt(() => Op(new LocalGet(LHB))));
            CellStoreDyn(LStackB, LST, ctl + 8, () =>
            {
                LoadSlot64(WasmAbi.ViewGen);
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int64Constant(RawIntTag));
                Op(new Int64Or());
            });
            CellStoreDyn(LStackB, LST, ctl + 9, () => RawInt(() => LoadSlot32(WasmAbi.CutBarrier)));

            Op(new LocalGet(LST)); Op(new LocalSet(LB));
            Op(new LocalGet(LST)); Op(new Int32Constant(size)); Op(new Int32Add());
            Op(new LocalSet(LST));
            Op(new LocalGet(LH)); Op(new LocalSet(LHB));
            if (gotoAddr >= 0) GoTo(gotoAddr);
        }

        /// <summary>The shared restore of retry/trust: registers, E, CP, the
        /// trail unwind, H, ViewGen and B0 -- RestoreCommonFromCurrentCp,
        /// cell for cell. Leaves arity in LT0 and the ctl base in LT1.</summary>
        /// <param name="aside">For a restore that is no instruction of the
        /// module's: what it does where the instruction would step aside to
        /// the host.</param>
        private void EmitRestoreCommon(int pcForDeopt, Action? aside = null)
        {
            // A pending wake may belong to a binding this backtrack undoes:
            // the interpreter's restore drops it before the heap grows over
            // its home.
            if (aside is null) EmitFlagsCheck(pcForDeopt);
            else
            {
                LoadSlot64(WasmAbi.Flags);
                Op(new Int64Constant(0));
                Op(new Int64NotEqual());
                OpenIf();
                aside();
                CloseNested();
            }
            CellLoadDyn(LStackB, LB);
            Op(new Int32WrapInt64());
            Op(new LocalSet(LT0));                          // arity

            // Registers back from the CP (a dynamic count: a small loop).
            Op(new Int32Constant(0)); Op(new LocalSet(LT2));
            OpenBlock();
            OpenLoop();
            Op(new LocalGet(LT2)); Op(new LocalGet(LT0));
            Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(1));
            // regs[t2] = stack[B + 1 + t2]. A cell is eight bytes: these
            // index cells, not the 4-byte trail entries.
            Op(new LocalGet(LRegsB));
            Op(new LocalGet(LT2)); Op(new Int32Constant(3)); Op(new Int32ShiftLeft());
            Op(new Int32Add());
            CellAddr(LStackB, LB);
            Op(new LocalGet(LT2)); Op(new Int32Constant(3)); Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int64Load { Offset = 8 });               // + the arity word
            Op(new Int64Store());
            Op(new LocalGet(LT2)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LT2));
            Op(new Branch(0));
            CloseNested();
            CloseNested();

            // ctlBase (a byte address) = &stack[B] + arity * 8; the loads
            // below carry the +1 cell for the arity word in their offsets.
            CellAddr(LStackB, LB);
            Op(new LocalGet(LT0)); Op(new Int32Constant(3)); Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new LocalSet(LT1));

            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 1 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LE));         // ctl[0] + arity word
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 2 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LCP));        // ctl[1]

            // Equal tops means there is no extra entry to unwind. Entries
            // that only put a cell back the module unwinds itself, with the
            // binding trail interleaved (an extra entry may restore a cell a
            // binding entry also names); any other kind restores managed
            // state, and then the host unwinds both trails and re-enters this
            // retry, which finds the tops equal. Nothing above has written
            // state the retry does not write again. Without the builtin, it
            // steps aside.
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 6 * 8 });
            Op(new Int32WrapInt64());
            LoadSlot32(WasmAbi.ExtraTrailTop);
            Op(new Int32NotEqual());
            OpenIf();
            Op(new LocalGet(LTR)); Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Constant(32)); Op(new Int64ShiftLeft());
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 6 * 8 });
            Op(new Int64Constant(0xFFFF_FFFFL)); Op(new Int64And());
            Op(new Int64Or());
            Op(new LocalGet(0));
            Op(new WebAssembly.Instructions.Call(UseHelper(UnwindIndex)));
            Op(new LocalTee(LT2));
            Op(new Int32Constant(0));
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            Op(new LocalGet(LT2)); Op(new LocalSet(LTR));
            OpenElse();
            int unwindId = _env.UnwindCpTrailsBuiltinId;
            if (aside is not null) aside();
            else if (unwindId >= 0)
            {
                StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                    _env.EncodeBuiltinId(unwindId, -1))));
                StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(
                    _env.EncodeAddress(pcForDeopt))));
                EmitReturn(WasmVerdict.BuiltinRequest);
            }
            else
            {
                // Leave the two operands where the host can read them: a guard
                // that fires on every backtrack is a bug in the comparison, not
                // a real difference, and only the values at the instant it fired
                // tell the two apart.
                StoreSlot64(WasmAbi.DiagA, () =>
                { Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 6 * 8 }); });
                StoreSlot64(WasmAbi.DiagB, () =>
                { LoadSlot32(WasmAbi.ExtraTrailTop); Op(new Int64ExtendInt32Signed()); });
                EmitDeopt(pcForDeopt, 23);
            }
            CloseNested();                                  // the helper's answer
            CloseNested();

            // Unwind the binding trail to the saved top.
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 5 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LT2));        // target
            OpenBlock();
            OpenLoop();
            Op(new LocalGet(LTR)); Op(new LocalGet(LT2));
            Op(new Int32LessThanOrEqualSigned());
            Op(new BranchIf(1));
            Op(new LocalGet(LTR)); Op(new Int32Constant(1)); Op(new Int32Subtract());
            Op(new LocalSet(LTR));
            // da = trail[TR]; heap[da] = Ref(da) (= da as an i64 cell)
            Op(new LocalGet(LTrailB));
            Op(new LocalGet(LTR)); Op(new Int32Constant(2)); Op(new Int32ShiftLeft());
            Op(new Int32Add());
            Op(new Int32Load());
            Op(new LocalSet(LDa));
            CellStoreDyn(LHeapB, LDa, 0, () =>
            { Op(new LocalGet(LDa)); Op(new Int64ExtendInt32Unsigned()); });
            Op(new Branch(0));
            CloseNested();
            CloseNested();

            // H is about to go backwards. Cells claimed before this
            // backtrack were still claimed -- time/1 counts allocations, not
            // the top -- so bank the span being discarded before dropping it.
            Op(new LocalGet(LCells));
            Op(new LocalGet(LH));
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 7 * 8 });
            Op(new Int32WrapInt64());
            Op(new Int32Subtract());
            Op(new Int64ExtendInt32Signed());
            Op(new Int64Add());
            Op(new LocalSet(LCells));
            if (_cps) StoreSlot64(WasmAbi.CellsClaimed, () => Op(new LocalGet(LCells)));
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 7 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LH));         // ctl[6]
            StoreSlot64(WasmAbi.ViewGen, () =>
            {
                Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 9 * 8 });
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
            });
            StoreSlot64(WasmAbi.CutBarrier, () =>
            {
                Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 10 * 8 });
                Op(new Int32WrapInt64());
                Op(new Int64ExtendInt32Signed());
            });
        }

        private void EmitRetry(Instr ins)
        {
            EmitRestoreCommon(ins.Pc);
            Op(new LocalGet(LH)); Op(new LocalSet(LHB));            // AssignHb(H)
            // The CP's BP moves to the next alternative.
            Op(new LocalGet(LT1));
            RawInt(() => Op(new Int32Constant(
                _env.EncodeBp(SelfFid(ins), ins.Pc + 5))));
            Op(new Int64Store { Offset = 4 * 8 });                  // ctl[3]
            GoTo(Bias(ins) + ins.I0);
        }

        private void EmitTrust(Instr ins)
        {
            EmitRestoreCommon(ins.Pc);
            // HB = the CP's saved HB; then the CP is discarded.
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 8 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LHB));        // ctl[7]
            Op(new LocalGet(LB)); Op(new LocalSet(LT2));            // oldB
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 3 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LB));         // ctl[2]
            Op(new LocalGet(LT2)); Op(new LocalSet(LST));
            GoTo(Bias(ins) + ins.I0);
        }

        // ---- frames ----

        private void EmitAllocate(Instr ins) => EmitAllocateFrame(ins.I0, ins.Pc);

        private void EmitAllocateFrame(int n, int pc)
        {
            int size = 3 + n;
            Op(new LocalGet(LST));
            Op(new Int32Constant(size));
            Op(new Int32Add());
            LoadSlot32(WasmAbi.StackLimit);
            Op(new Int32GreaterThanSigned());
            OpenIf();
            EmitDeopt(pc, 21);
            CloseNested();

            CellStoreDyn(LStackB, LST, 0, () => RawInt(() => Op(new LocalGet(LE))));
            CellStoreDyn(LStackB, LST, 1, () => RawInt(() => Op(new LocalGet(LCP))));
            CellStoreDyn(LStackB, LST, 2, () => RawInt(() => Op(new Int32Constant(n))));
            for (int i = 0; i < n; i++)
                CellStoreDyn(LStackB, LST, 3 + i, () => Op(new Int64Constant(RawIntTag)));
            Op(new LocalGet(LST)); Op(new LocalSet(LE));
            Op(new LocalGet(LST)); Op(new Int32Constant(size)); Op(new Int32Add());
            Op(new LocalSet(LST));
        }

        private void EmitDeallocate()
        {
            Op(new LocalGet(LE)); Op(new LocalSet(LT0));            // oldE
            CellLoadDyn(LStackB, LT0, 1);
            Op(new Int32WrapInt64()); Op(new LocalSet(LCP));
            CellLoadDyn(LStackB, LT0, 0);
            Op(new Int32WrapInt64()); Op(new LocalSet(LE));

            // The reclamation, exactly as Deallocate does it: only when no
            // choice point protects the popped frame.
            Op(new LocalGet(LB)); Op(new LocalGet(LT0)); Op(new Int32LessThanSigned());
            OpenIf();
            {
                Op(new LocalGet(LST)); Op(new LocalGet(LT0)); Op(new Int32GreaterThanSigned());
                OpenIf();
                {
                    // eTop = E < 0 ? 0 : E + 3 + max(N, 0)
                    Op(new LocalGet(LE)); Op(new Int32Constant(0)); Op(new Int32LessThanSigned());
                    OpenIf();
                    Op(new Int32Constant(0)); Op(new LocalSet(LT1));
                    OpenElse();
                    CellLoadDyn(LStackB, LE, 2);
                    Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
                    Op(new LocalGet(LT1)); Op(new Int32Constant(0)); Op(new Int32LessThanSigned());
                    OpenIf();
                    Op(new Int32Constant(0)); Op(new LocalSet(LT1));
                    CloseNested();
                    Op(new LocalGet(LE)); Op(new Int32Constant(3)); Op(new Int32Add());
                    Op(new LocalGet(LT1)); Op(new Int32Add());
                    Op(new LocalSet(LT1));
                    CloseNested();
                    // bTop = B < 0 ? 0 : B + 11 + arity(B)
                    Op(new LocalGet(LB)); Op(new Int32Constant(0)); Op(new Int32LessThanSigned());
                    OpenIf();
                    Op(new Int32Constant(0)); Op(new LocalSet(LT2));
                    OpenElse();
                    CellLoadDyn(LStackB, LB);
                    Op(new Int32WrapInt64());
                    Op(new Int32Constant(11)); Op(new Int32Add());
                    Op(new LocalGet(LB)); Op(new Int32Add());
                    Op(new LocalSet(LT2));
                    CloseNested();
                    // ST = max(eTop, bTop)
                    Op(new LocalGet(LT1)); Op(new LocalGet(LT2));
                    Op(new LocalGet(LT1)); Op(new LocalGet(LT2));
                    Op(new Int32GreaterThanSigned());
                    Op(new Select());
                    Op(new LocalSet(LST));
                }
                CloseNested();
            }
            CloseNested();
        }

        // ---- the register/Y helpers with unify semantics ----

        /// <summary>Pushes the cell in <paramref name="local"/> as a bind
        /// value: an attributed variable's cell becomes Ref(home) — its
        /// payload — because an AttVar cell exists only at its home (Deref
        /// does not follow it; a raw copy elsewhere is an orphan the attr
        /// table knows nothing about, and get_attr crashed on one: the
        /// boards.pl clpfd corruption). Everything else passes through.</summary>
        private void PushCellAttVarAsRef(uint local)
        {
            Op(new LocalGet(local)); Op(new LocalSet(LC1));
            Op(new LocalGet(LC1));
            Op(new Int64Constant(60)); Op(new Int64ShiftRightUnsigned());
            Op(new Int64Constant((long)Tag.AttVar)); Op(new Int64Equal());
            OpenIf();
            Op(new LocalGet(LC1));
            Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
            Op(new LocalSet(LC1));
            CloseNested();
            Op(new LocalGet(LC1));
        }

        /// <summary><c>functor(T, Name, Arity)</c> with T bound, answered
        /// in the module.
        ///
        /// <para>The heaviest exit clp(Z) makes, and the module already
        /// holds what the answer needs: a compound's functor id indexes
        /// the mirror, which packs (atom id, arity) in one i64, and an
        /// atomic term is its own name with arity zero.</para>
        ///
        /// <para>Everything else steps aside at this pc and the builtin
        /// answers: an unbound T is the constructing mode, which
        /// allocates and raises on shapes this has no business knowing,
        /// and a functor id the host has not mirrored reads as arity zero,
        /// which no compound can be.</para></summary>
        private void EmitInlineFunctor(int pc)
        {
            RegLoad(0); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LU0));   // the term, kept

            TagOfC0();
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32Equal());
            OpenIf();
            {
                // functor id -> the mirror's (atomId << 32) | arity.
                Op(new LocalGet(LC0));
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT0));                     // the functor cell's index
                CellLoadDyn(LHeapB, LT0);
                Op(new Int64Constant(Cell.PayloadMask));
                Op(new Int64And());
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT0));                     // functor id
                LoadSlot32(WasmAbi.FunctorTableBase);
                Op(new LocalGet(LT0));
                Op(new Int32Constant(3));
                Op(new Int32ShiftLeft());
                Op(new Int32Add());
                Op(new Int64Load());
                Op(new LocalSet(LU1));                     // packed
                // Arity zero means the host never mirrored this id, and no
                // compound has arity zero either way.
                Op(new LocalGet(LU1));
                Op(new Int32WrapInt64());
                Op(new Int32EqualZero());
                OpenIf();
                EmitDeopt(pc, 29);
                CloseNested();
                // Name = the atom, Arity = the count.
                Op(new LocalGet(LU1));
                Op(new Int64Constant(32));
                Op(new Int64ShiftRightUnsigned());
                Op(new Int64Constant((long)Tag.Atom << Cell.TagShift));
                Op(new Int64Or());
                Op(new LocalSet(LU0));
                Op(new LocalGet(LU1));
                Op(new Int64Constant(0xFFFFFFFFL));
                Op(new Int64And());
                Op(new Int64Constant((long)Tag.Int << Cell.TagShift));
                Op(new Int64Or());
                Op(new LocalSet(LU1));
            }
            OpenElse();
            {
                // An atomic term is its own name, with arity zero. A
                // variable is the constructing mode and a list cell has a
                // functor the mirror cannot be asked for; both step aside.
                TagOfC0();
                Op(new Int32Constant((int)Tag.Atom));
                Op(new Int32Equal());
                TagOfC0();
                Op(new Int32Constant((int)Tag.Int));
                Op(new Int32Equal());
                Op(new Int32Or());
                Op(new Int32EqualZero());
                OpenIf();
                EmitDeopt(pc, 29);
                CloseNested();
                Op(new Int64Constant((long)Tag.Int << Cell.TagShift));
                Op(new LocalSet(LU1));                     // Int 0
            }
            CloseNested();

            // Both answers delivered by the ordinary unify, so a bound
            // argument is compared rather than assumed to be free, and a
            // shape it cannot settle steps aside exactly as it would in a
            // clause body.
            EmitUnifyTwo(() => RegLoad(1), () => Op(new LocalGet(LU0)), pc);
            EmitUnifyTwo(() => RegLoad(2), () => Op(new LocalGet(LU1)), pc);
        }

        /// <param name="emitEscape">What to do with a pair only the
        /// engine's unifier can decide. Null steps aside at this pc; the
        /// meta-call passes a builtin-request exit instead, because there
        /// the goal is =/2 and the host can be asked to run it without
        /// abandoning the chain.</param>
        private void EmitUnifyTwo(Action loadLeft, Action loadRight, int pc,
                                  Action? emitEscape = null)
        {
            // Unifies two cells (get_value_y / get_value_x). Both sides
            // derefed; the general shapes step aside.
            var ins = new Instr(pc, Opcode.GetValueY, 0, 0);   // pc carrier for the emits below
            loadLeft(); Op(new LocalSet(LC0)); Deref();
            Op(new LocalGet(LC0)); Op(new LocalSet(LC2));
            Op(new LocalGet(LDa)); Op(new LocalSet(LT2));           // left-side home
            loadRight(); Op(new LocalSet(LC0)); Deref();

            // Same cell -> done (covers two equal constants and the same var).
            Op(new LocalGet(LC0)); Op(new LocalGet(LC2)); Op(new Int64Equal());
            OpenIf();
            OpenElse();
            {
                // X side unbound. Against a bound Y value, bind X's home
                // to it; against an unbound Y, bind young to old -- the
                // younger home takes the reference, as the engine's unifier
                // does, so backtracking never leaves an old cell pointing at
                // reclaimed heap.
                TagOfC0(); Op(new Int32Constant(0)); Op(new Int32Equal());
                OpenIf();
                {
                    Op(new LocalGet(LC2));
                    Op(new Int64Constant(60));
                    Op(new Int64ShiftRightUnsigned());
                    Op(new Int64Constant(0)); Op(new Int64Equal());
                    OpenIf();
                    {
                        // Both unbound: LDa (X home) vs LT2 (Y home).
                        Op(new LocalGet(LDa)); Op(new LocalGet(LT2));
                        Op(new Int32LessThanSigned());
                        OpenIf();
                        {
                            // Y is younger: Y home -> X home.
                            Op(new LocalGet(LT2)); Op(new LocalSet(LT0));
                            Op(new LocalGet(LDa)); Op(new LocalSet(LT1));
                        }
                        OpenElse();
                        {
                            Op(new LocalGet(LDa)); Op(new LocalSet(LT0));
                            Op(new LocalGet(LT2)); Op(new LocalSet(LT1));
                        }
                        CloseNested();
                        // heap[T0] = Ref(T1); trail T0 when it is old.
                        Op(new LocalGet(LDa));  // scratch: LDa reused below
                        Op(new LocalSet(LT2));
                        Op(new LocalGet(LT0)); Op(new LocalSet(LDa));
                        EmitBindDa(ins.Pc, () =>
                        { Op(new LocalGet(LT1)); Op(new Int64ExtendInt32Unsigned()); });
                    }
                    OpenElse();
                    EmitBindDa(ins.Pc, () => PushCellAttVarAsRef(LC2));
                    CloseNested();
                }
                OpenElse();
                {
                    // Y side unbound -> bind it to the X side's value.
                    Op(new LocalGet(LC2));
                    Op(new Int64Constant(60));
                    Op(new Int64ShiftRightUnsigned());
                    Op(new Int64Constant(0)); Op(new Int64Equal());
                    OpenIf();
                    {
                        Op(new LocalGet(LT2)); Op(new LocalSet(LDa));
                        EmitBindDa(ins.Pc, () => PushCellAttVarAsRef(LC0));
                    }
                    OpenElse();
                    {
                        // Two bound, different cells. An immediate pair (Int
                        // or Atom on both sides) plainly fails; anything else
                        // -- a compound, a float's two-cell shape, an
                        // attributed variable -- steps aside.
                        TagOfC0(); Op(new LocalSet(LT0));
                        Op(new LocalGet(LC2));
                        Op(new Int64Constant(60)); Op(new Int64ShiftRightUnsigned());
                        Op(new Int32WrapInt64());
                        Op(new LocalSet(LT1));
                        void IsImmediate(uint local)
                        {
                            Op(new LocalGet(local));
                            Op(new Int32Constant((int)Tag.Int));
                            Op(new Int32Equal());
                            Op(new LocalGet(local));
                            Op(new Int32Constant((int)Tag.Atom));
                            Op(new Int32Equal());
                            Op(new Int32Or());
                        }
                        IsImmediate(LT0);
                        IsImmediate(LT1);
                        Op(new Int32And());
                        OpenIf();
                        GoFail();
                        CloseNested();
                        // Two bound non-immediates: the general unifier
                        // (module function 1) walks them over a worklist
                        // above the stack top. Returns 0 fail / 1 ok /
                        // 2 deopt; TR is the only scalar it moves, and a
                        // deopt after partial binding is sound -- the
                        // interpreter re-unifies the already-bound prefix
                        // idempotently.
                        StoreSlotFromI32Local(WasmAbi.TrailTop, LTR);
                        StoreSlotFromI32Local(WasmAbi.HeapBacktrack, LHB);
                        StoreSlotFromI32Local(WasmAbi.StackTop, LST);
                        Op(new LocalGet(LC2));
                        Op(new LocalGet(LC0));
                        Op(new LocalGet(0));
                        Op(new WebAssembly.Instructions.Call(UseHelper(UnifierIndex)));
                        Op(new LocalSet(LT0));
                        LoadSlot32(WasmAbi.TrailTop); Op(new LocalSet(LTR));
                        Op(new LocalGet(LT0)); Op(new Int32Constant(0)); Op(new Int32Equal());
                        OpenIf();
                        GoFail();
                        CloseNested();
                        Op(new LocalGet(LT0)); Op(new Int32Constant(2)); Op(new Int32Equal());
                        OpenIf();
                        if (emitEscape is null) EmitDeopt(ins.Pc, 25);
                        else emitEscape();
                        CloseNested();
                    }
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        /// <summary>At a get_value whose pair only the engine's unifier
        /// decides: the two cells as the instruction reads them (not
        /// dereferenced: the engine follows a reference to the heap cell it
        /// ends at, where a value it was handed without a home it would copy
        /// onto the heap, one cell the interpreter does not allocate) to the
        /// host as a builtin request, the rest of the clause the
        /// interpreter's from the next instruction. A =/2 site leaves the
        /// same way with its arguments in the registers; a head's registers
        /// must stay, so these ride the mailbox. The clause compiler puts a
        /// clause's own <c>V = W</c> of permanents into a get_value, which
        /// is where clpr binds its attributed variables.</summary>
        private void EmitUnifyCellsRequest(int pc, Action loadLeft, Action loadRight)
        {
            StoreSlot64(WasmAbi.UnifyLeft, loadLeft);
            StoreSlot64(WasmAbi.UnifyRight, loadRight);
            StoreSlot64(WasmAbi.BuiltinId, () => Op(new Int64Constant(
                (uint)WasmAbi.UnifyCellsRequest | (-1L << 32))));   // no env trim
            StoreSlot64(WasmAbi.Cursor, () => Op(new Int64Constant(
                _env.EncodeAddress(pc + OpcodeTable.Get((byte)Opcode.GetValueY).Size))));
            EmitReturn(WasmVerdict.BuiltinRequest);
        }

        private void EmitPutVariableY(Instr ins)
        {
            EmitFreshHeapVar(ins.Pc);                               // LC0 = Ref(new)
            YStore(ins.I0, () => Op(new LocalGet(LC0)));
            RegStore(ins.I1, () => Op(new LocalGet(LC0)));
        }

        private void EmitPutVariableX(Instr ins)
        {
            EmitFreshHeapVar(ins.Pc);
            RegStore(ins.I0, () => Op(new LocalGet(LC0)));
            RegStore(ins.I1, () => Op(new LocalGet(LC0)));
        }

        /// <summary>heap[H] = Ref(H); LC0 = that cell; H++. Steps aside when
        /// the heap has reached the watermark (the engine grows or collects
        /// there).</summary>
        private void EmitFreshHeapVar(int pc)
        {
            Op(new LocalGet(LH));
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            EmitDeopt(pc, 19);
            CloseNested();
            Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned());
            Op(new LocalSet(LC0));
            CellStoreDyn(LHeapB, LH, 0, () => Op(new LocalGet(LC0)));
            Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LH));
        }

        // ---- fused integer arithmetic (ADR-018) ----

        /// <summary>Loads an a_int operand into LC1 as a plain i64, or steps
        /// aside: only the small-integer lane is compiled, exactly the
        /// interpreter's fast path.</summary>
        private void EmitReadIntOperand(int kind, int val, int pc)
        {
            if (kind == 0) { Op(new Int64Constant(val)); Op(new LocalSet(LC1)); return; }
            if (kind == 4) YLoad(val); else RegLoad(val);
            Op(new LocalSet(LC0));
            Deref();
            TagOfC0();
            Op(new Int32Constant((int)Tag.Int));
            Op(new Int32NotEqual());
            OpenIf();
            EmitDeopt(pc, 26);
            CloseNested();
            Op(new LocalGet(LC0));
            Op(new Int64Constant(4));
            Op(new Int64ShiftLeft());
            Op(new Int64Constant(4));
            Op(new Int64ShiftRightSigned());
            Op(new LocalSet(LC1));
        }

        private void EmitAIntCmp(Instr ins)
        {
            int packed = ins.I0;
            int rel = (packed >> 16) & 0xFF;
            // Read into a_eval slots 0 and 1 rather than LC2/LC1: the slots
            // carry the kind, which is what lets a float operand stay here
            // instead of escalating. The comparison delivers nothing, so no
            // heap cell is needed whichever lane it takes.
            EmitReadNumericOperand(packed & 0xFF, ins.I1, ins.Pc, 0);
            EmitReadNumericOperand((packed >> 8) & 0xFF, ins.I2, ins.Pc, 1);

            AEvalEitherIsFloat(0, 1);
            OpenIf();
            {
                AEvalAsF64(0);
                AEvalAsF64(1);
                Op(rel switch
                {
                    0 => new Float64Equal(),
                    1 => new Float64NotEqual(),
                    2 => (Instruction)new Float64LessThan(),
                    3 => new Float64GreaterThan(),
                    4 => new Float64LessThanOrEqual(),
                    _ => new Float64GreaterThanOrEqual(),
                });
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();
                GoFail();
                CloseNested();
            }
            OpenElse();
            {
                Op(new LocalGet(LA(0)));
                Op(new LocalGet(LA(1)));
                Op(rel switch
                {
                    0 => new Int64Equal(),
                    1 => new Int64NotEqual(),
                    2 => (Instruction)new Int64LessThanSigned(),
                    3 => new Int64GreaterThanSigned(),
                    4 => new Int64LessThanOrEqualSigned(),
                    _ => new Int64GreaterThanOrEqualSigned(),
                });
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();
                GoFail();
                CloseNested();
            }
            CloseNested();
        }

        private void EmitAIntBin(Instr ins)
        {
            int packed = ins.I0;
            int binOp = (packed >> 24) & 0xFF;
            // The a_eval slots carry the kind, which is what admits a float
            // operand here: this opcode was 56% of clpr's deopts, all of them
            // an operand whose tag was not Int.
            EmitReadNumericOperand(packed & 0xFF, ins.I1, ins.Pc, 0);
            EmitReadNumericOperand((packed >> 8) & 0xFF, ins.I2, ins.Pc, 1);

            AEvalEitherIsFloat(0, 1);
            OpenIf();
            {
                if (binOp == 3)
                {
                    AEvalAsF64(1);
                    Op(new Float64Constant(0.0));
                    Op(new Float64Equal());
                    OpenIf();
                    EmitDeopt(ins.Pc, 26);      // ISO: evaluation_error, not inf
                    CloseNested();
                }
                if (binOp is 0 or 1 or 2 or 3)
                {
                    AEvalAsF64(0);
                    AEvalAsF64(1);
                    Op(binOp switch
                    {
                        0 => new Float64Add(),
                        1 => new Float64Subtract(),
                        2 => new Float64Multiply(),
                        _ => (Instruction)new Float64Divide(),
                    });
                    AEvalStoreF64(0);
                    AEvalDeoptUnlessFinite(0, ins.Pc);
                    EmitDeliverFloat(LA(0), (packed >> 16) & 0xFF, ins.I3, ins.Pc);
                }
                else
                {
                    // mod, shifts, bit ops: integer-only, the host's error.
                    EmitDeopt(ins.Pc, 26);
                }
            }
            OpenElse();
            {
            Op(new LocalGet(LA(0))); Op(new LocalSet(LC2));         // a
            Op(new LocalGet(LA(1))); Op(new LocalSet(LC1));         // b
            EmitIntBinCore(binOp, ins.Pc);
            EmitBoxC0IntoC2();
            EmitDeliverInt((packed >> 16) & 0xFF, ins.I3, ins.Pc);
            }
            CloseNested();
        }

        /// <summary>LC2 op LC1 -&gt; LC0, plain i64s, mirroring TryFastBin:
        /// anything outside the 60-bit int lane (overflow, zero divisor, a
        /// non-fast op) deopts and the engine escalates. <paramref name="bounded"/>:
        /// the sequence's operand width keeps +, - and * within 64 bits, so
        /// they are not checked.</summary>
        private void EmitIntBinCore(int op, int pcDeopt, bool bounded = false)
        {
            void FitsCheckC0(int pc)
            {
                Op(new LocalGet(LC0)); Op(new Int64Constant(Cell.MinInt60));
                Op(new Int64LessThanSigned());
                Op(new LocalGet(LC0)); Op(new Int64Constant(Cell.MaxInt60));
                Op(new Int64GreaterThanSigned());
                Op(new Int32Or());
                OpenIf();
                EmitDeopt(pc, 26);
                CloseNested();
            }

            op = (int)Shumway.Builtins.ArithmeticEvaluator.OnIntegers((Shumway.Builtins.ArithmeticEvaluator.BinOp)op);
            switch (op)
            {
                case 0:     // Add
                    Op(new LocalGet(LC2)); Op(new LocalGet(LC1)); Op(new Int64Add());
                    Op(new LocalSet(LC0));
                    if (!bounded) FitsCheckC0(pcDeopt);
                    break;
                case 1:     // Sub
                    Op(new LocalGet(LC2)); Op(new LocalGet(LC1)); Op(new Int64Subtract());
                    Op(new LocalSet(LC0));
                    if (!bounded) FitsCheckC0(pcDeopt);
                    break;
                case 2:     // Mul -- the 64-bit overflow probe, then the 60-bit fit
                    Op(new LocalGet(LC2)); Op(new LocalGet(LC1)); Op(new Int64Multiply());
                    Op(new LocalSet(LC0));
                    if (bounded) break;
                    Op(new LocalGet(LC2)); Op(new Int64Constant(0)); Op(new Int64NotEqual());
                    Op(new LocalGet(LC2)); Op(new Int64Constant(-1)); Op(new Int64NotEqual());
                    Op(new Int32And());
                    OpenIf();
                    {
                        Op(new LocalGet(LC0)); Op(new LocalGet(LC2)); Op(new Int64DivideSigned());
                        Op(new LocalGet(LC1)); Op(new Int64NotEqual());
                        OpenIf();
                        EmitDeopt(pcDeopt, 26);
                        CloseNested();
                    }
                    CloseNested();
                    FitsCheckC0(pcDeopt);
                    break;
                case 4:     // IntDiv (truncating)
                    Op(new LocalGet(LC1)); Op(new Int64Constant(0)); Op(new Int64Equal());
                    OpenIf();
                    EmitDeopt(pcDeopt, 26);
                    CloseNested();
                    Op(new LocalGet(LC2)); Op(new LocalGet(LC1)); Op(new Int64DivideSigned());
                    Op(new LocalSet(LC0));
                    // -(2^59) // -1 is the one quotient that leaves 60 bits.
                    if (!bounded) FitsCheckC0(pcDeopt);
                    break;
                case 7:     // Min
                case 8:     // Max
                    // The result is one of the operands, so there is nothing
                    // to range-check: both already fit in sixty bits.
                    Op(new LocalGet(LC2));
                    Op(new LocalGet(LC1));
                    Op(new LocalGet(LC2));
                    Op(new LocalGet(LC1));
                    Op(op == 7 ? new Int64LessThanOrEqualSigned()
                               : (Instruction)new Int64GreaterThanOrEqualSigned());
                    Op(new Select());
                    Op(new LocalSet(LC0));
                    break;
                case 5:     // Mod (sign of the divisor)
                    Op(new LocalGet(LC1)); Op(new Int64Constant(0)); Op(new Int64Equal());
                    OpenIf();
                    EmitDeopt(pcDeopt, 26);
                    CloseNested();
                    Op(new LocalGet(LC2)); Op(new LocalGet(LC1)); Op(new Int64RemainderSigned());
                    Op(new LocalSet(LC0));
                    Op(new LocalGet(LC0)); Op(new Int64Constant(0)); Op(new Int64NotEqual());
                    Op(new LocalGet(LC0)); Op(new LocalGet(LC1)); Op(new Int64ExclusiveOr());
                    Op(new Int64Constant(0)); Op(new Int64LessThanSigned());
                    Op(new Int32And());
                    OpenIf();
                    Op(new LocalGet(LC0)); Op(new LocalGet(LC1)); Op(new Int64Add());
                    Op(new LocalSet(LC0));
                    CloseNested();
                    break;
                default:
                    EmitDeopt(pcDeopt, 26);
                    Op(new Int64Constant(0)); Op(new LocalSet(LC0));    // unreachable
                    break;
            }
        }

        /// <summary>Boxes the plain i64 in LC0 as an Int cell into LC2.</summary>
        /// <summary>Writes the double whose IEEE bits are in <paramref
        /// name="bitsLocal"/> as the two cells a float term is (header with
        /// the top 4 bits and the paired index, paired cell with the other
        /// 60), at H. Mirrors Cell.MakeFloat, including its single zero: a
        /// computed -0.0 stores as 0.0, or writeq, ==/2 and compare/3 would
        /// disagree with the interpreter on a value it can produce
        /// (0.0 * -1.0).</summary>
        private void EmitWriteFloatBitsAtH(uint bitsLocal)
        {
            // Normalise -0.0 -> 0.0 first, in the local itself.
            Op(new LocalGet(bitsLocal));
            Op(new Float64ReinterpretInt64());
            Op(new Float64Constant(0.0));
            Op(new Float64Equal());
            OpenIf();
            Op(new Int64Constant(0));
            Op(new LocalSet(bitsLocal));
            CloseNested();

            CellStoreDyn(LHeapB, LH, 0, () =>
            {
                Op(new Int64Constant((long)Tag.Float << Cell.TagShift));
                Op(new LocalGet(bitsLocal));
                Op(new Int64Constant(60)); Op(new Int64ShiftRightUnsigned());
                Op(new Int64Constant(0xF)); Op(new Int64And());
                Op(new Int64Constant(56)); Op(new Int64ShiftLeft());
                Op(new Int64Or());
                Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Or());
            });
            CellStoreDyn(LHeapB, LH, 1, () =>
            {
                Op(new Int64Constant((long)Tag.Int << Cell.TagShift));
                Op(new LocalGet(bitsLocal));
                Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                Op(new Int64Or());
            });
        }

        /// <summary>Delivers a float result: two heap cells and a REF to the
        /// header, the shape put_float leaves. A target that is already bound
        /// escalates -- comparing a computed double against a stored one is
        /// the interpreter's judgement to make (NaN alone would need its
        /// rules), and an is/2 into a bound float is rare enough that the
        /// step aside costs nothing.</summary>
        private void EmitDeliverFloat(uint bitsLocal, int tKind, int tVal, int pcDeopt)
        {
            // Under arity_compat the engine decides what the result is.
            LoadSlot32(WasmAbi.WholeFloats);
            OpenIf();
            EmitDeopt(pcDeopt, 31);
            CloseNested();
            EmitHeapGuard(pcDeopt, 2);
            EmitWriteFloatBitsAtH(bitsLocal);
            void RefToHeader()
            {
                Op(new LocalGet(LH));
                Op(new Int64ExtendInt32Unsigned());
            }
            switch (tKind)
            {
                case 5: RegStore(tVal, RefToHeader); break;
                case 6: YStore(tVal, RefToHeader); break;
                default:
                    if (tKind == 4) YLoad(tVal); else RegLoad(tVal);
                    Op(new LocalSet(LC0));
                    Deref();
                    TagOfC0(); Op(new Int32Constant(0)); Op(new Int32Equal());
                    OpenIf();
                    EmitBindDa(pcDeopt, RefToHeader);
                    OpenElse();
                    EmitDeopt(pcDeopt, 26);
                    CloseNested();
                    break;
            }
            Op(new LocalGet(LH)); Op(new Int32Constant(2)); Op(new Int32Add());
            Op(new LocalSet(LH));
        }

        private void EmitBoxC0IntoC2()
        {
            Op(new LocalGet(LC0));
            Op(new Int64Constant(Cell.PayloadMask));
            Op(new Int64And());
            Op(new Int64Constant((long)Tag.Int << Cell.TagShift));
            Op(new Int64Or());
            Op(new LocalSet(LC2));
        }

        /// <summary>Delivers the boxed result cell in LC2 to the target: store
        /// kinds write it, unify kinds bind an unbound target or compare an
        /// Int one; any other bound shape deopts.</summary>
        private void EmitDeliverInt(int tKind, int tVal, int pcDeopt)
        {
            switch (tKind)
            {
                case 5: RegStore(tVal, () => Op(new LocalGet(LC2))); break;
                case 6: YStore(tVal, () => Op(new LocalGet(LC2))); break;
                default:
                    // unify (4 = Y, 3 = X): against the boxed result.
                    if (tKind == 4) YLoad(tVal); else RegLoad(tVal);
                    Op(new LocalSet(LC0));
                    Deref();
                    Op(new LocalGet(LC0)); Op(new LocalGet(LC2)); Op(new Int64NotEqual());
                    OpenIf();
                    {
                        TagOfC0(); Op(new Int32Constant(0)); Op(new Int32Equal());
                        OpenIf();
                        EmitBindDa(pcDeopt, () => Op(new LocalGet(LC2)));
                        OpenElse();
                        {
                            TagOfC0(); Op(new Int32Constant((int)Tag.Int)); Op(new Int32Equal());
                            OpenIf();
                            GoFail();
                            CloseNested();
                            EmitDeopt(pcDeopt, 26);
                        }
                        CloseNested();
                    }
                    CloseNested();
                    break;
            }
        }
        // ---- structures and lists (ADR-017 inline cells; ADR-019 last-arg
        // nested builds; the reserved forms of ADR-020 are rejected) ----

        /// <summary>Steps aside before any mutation when the next
        /// <paramref name="cells"/> heap cells would cross the watermark.</summary>
        private void EmitHeapGuard(int pc, int cells = 1)
        {
            Op(new LocalGet(LH));
            if (cells != 1) { Op(new Int32Constant(cells - 1)); Op(new Int32Add()); }
            LoadSlot32(WasmAbi.HeapWatermark);
            Op(new Int32GreaterThanOrEqualSigned());
            OpenIf();
            EmitDeopt(pc, 19);
            CloseNested();
        }

        /// <summary>heap[LDa] = value, trailed when old (the engine's Bind).
        /// Trail first: its full-trail deopt must fire before any mutation --
        /// a stored bind without its trail entry would survive backtracking,
        /// and the interpreter's re-run would find the var already bound and
        /// never grow the trail (a deopt storm, measured on tak).</summary>
        private void EmitBindDa(int pc, Action value)
        {
            Op(new LocalGet(LDa));
            Op(new LocalGet(LHB));
            Op(new Int32LessThanSigned());
            OpenIf();
            EmitTrailDa(pc);
            CloseNested();
            CellStoreDyn(LHeapB, LDa, 0, value);
        }

        /// <summary>Pushes a cell of the given tag whose payload is LH plus
        /// <paramref name="plus"/>.</summary>
        private void PushTaggedH(Tag tag, int plus = 0)
        {
            Op(new LocalGet(LH));
            if (plus != 0) { Op(new Int32Constant(plus)); Op(new Int32Add()); }
            Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Constant((long)tag << Cell.TagShift));
            Op(new Int64Or());
        }

        private void EmitGetStructure(int functorId, int reg, int pc)
        {
            long functorCell = _env.FunctorCell(functorId);
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            TagOfC0(); Op(new LocalSet(LT0));

            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Str));
            Op(new Int32Equal());
            OpenIf();
            {
                // Match: same functor, read on through the args.
                Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
                CellLoadDyn(LHeapB, LT1);
                Op(new Int64Constant(functorCell));
                Op(new Int64NotEqual());
                OpenIf();
                GoFail();
                CloseNested();
                Op(new Int32Constant(0)); Op(new LocalSet(LMode));
                Op(new LocalGet(LT1)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LS));
            }
            OpenElse();
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();
                {
                    // Unbound: build. The functor cell goes at H, the var
                    // binds to STR(H), and the args will be written next.
                    EmitHeapGuard(pc);
                    CellStoreDyn(LHeapB, LH, 0, () => Op(new Int64Constant(functorCell)));
                    EmitBindDa(pc, () => PushTaggedH(Tag.Str));
                    Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                    Op(new LocalSet(LH));
                    Op(new LocalGet(LH)); Op(new LocalSet(LS));
                    Op(new Int32Constant(1)); Op(new LocalSet(LMode));
                }
                OpenElse();
                {
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant((int)Tag.AttVar));
                    Op(new Int32Equal());
                    OpenIf();
                    EmitParkAttvarBindStructure(functorCell, pc);
                    OpenElse();
                    GoFail();
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        /// <summary>get_structure and unify_structure on an attributed
        /// variable, as the host lays it out: STR(h+1) at h, the functor at
        /// h+1, the variable bound to REF(h), the arguments written next.
        /// </summary>
        private void EmitParkAttvarBindStructure(long functorCell, int pc)
        {
            EmitParkAttvarBind(pc, 2, () =>
            {
                CellStoreDyn(LHeapB, LH, 0, () => PushTaggedH(Tag.Str, 1));
                CellStoreDyn(LHeapB, LH, 1, () => Op(new Int64Constant(functorCell)));
            }, PushAtIns);
            Op(new LocalGet(LH)); Op(new LocalSet(LS));
            Op(new Int32Constant(1)); Op(new LocalSet(LMode));
        }

        /// <summary>get_list and unify_list on an attributed variable:
        /// LIS(h+1) at h, the variable bound to REF(h), the pair written
        /// next.</summary>
        private void EmitParkAttvarBindList(int pc)
        {
            EmitParkAttvarBind(pc, 1,
                () => CellStoreDyn(LHeapB, LH, 0, () => PushTaggedH(Tag.Lis, 1)),
                PushAtIns);
            Op(new LocalGet(LH)); Op(new LocalSet(LS));
            Op(new Int32Constant(1)); Op(new LocalSet(LMode));
        }

        /// <summary>REF(LAtIns): where the bound term's cell went.</summary>
        private void PushAtIns()
        {
            Op(new LocalGet(LAtIns));
            Op(new Int64ExtendInt32Unsigned());
        }

        private void EmitGetList(int reg, int pc)
        {
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            TagOfC0(); Op(new LocalSet(LT0));

            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Lis));
            Op(new Int32Equal());
            OpenIf();
            {
                Op(new Int32Constant(0)); Op(new LocalSet(LMode));
                Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LS));
            }
            OpenElse();
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();
                {
                    // Unbound: bind to LIS(H) -- the pair is not allocated
                    // here; the two unify_* that follow write it (ADR-017's
                    // two-cell cons).
                    EmitBindDa(pc, () => PushTaggedH(Tag.Lis));
                    Op(new Int32Constant(1)); Op(new LocalSet(LMode));
                    Op(new LocalGet(LH)); Op(new LocalSet(LS));
                }
                OpenElse();
                {
                    // A packed string is a cons with its own representation,
                    // and steps aside; everything else plainly fails.
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant((int)Tag.AttVar));
                    Op(new Int32Equal());
                    OpenIf();
                    EmitParkAttvarBindList(pc);
                    OpenElse();
                    {
                        Op(new LocalGet(LT0));
                        Op(new Int32Constant((int)Tag.Pstr));
                        Op(new Int32Equal());
                        OpenIf();
                        EmitDeopt(pc, 24);
                        CloseNested();
                        GoFail();
                    }
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        private void EmitPutStructure(int functorId, int reg, int pc)
        {
            EmitHeapGuard(pc);
            CellStoreDyn(LHeapB, LH, 0,
                () => Op(new Int64Constant(_env.FunctorCell(functorId))));
            RegStore(reg, () => PushTaggedH(Tag.Str));
            Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LH));
            Op(new LocalGet(LH)); Op(new LocalSet(LS));
            Op(new Int32Constant(1)); Op(new LocalSet(LMode));
        }

        /// <summary>unify_variable_*: in write mode a fresh heap variable, in
        /// read mode the cell at S (a bare ATTVAR captured as a REF to its
        /// home, never copied). The callback stores LC0 wherever the operand
        /// says.</summary>
        private void EmitUnifyVariable(int pc, Action write, Action read)
        {
            Op(new LocalGet(LMode));
            OpenIf();
            {
                EmitHeapGuard(pc);
                Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned());
                Op(new LocalSet(LC0));
                CellStoreDyn(LHeapB, LH, 0, () => Op(new LocalGet(LC0)));
                Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LH));
                write();
            }
            OpenElse();
            {
                CellLoadDyn(LHeapB, LS);
                Op(new LocalSet(LC0));
                TagOfC0();
                Op(new Int32Constant((int)Tag.AttVar));
                Op(new Int32Equal());
                OpenIf();
                Op(new LocalGet(LS)); Op(new Int64ExtendInt32Unsigned());
                Op(new LocalSet(LC0));
                CloseNested();
                read();
            }
            CloseNested();
            Op(new LocalGet(LS)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LS));
        }

        /// <summary>unify_value_*: in write mode the operand's cell goes onto
        /// the heap (a bare ATTVAR as a REF to its home); in read mode a full
        /// two-cell unify against heap[S].</summary>
        private void EmitUnifyValue(int pc, Action loadSrc)
        {
            Op(new LocalGet(LMode));
            OpenIf();
            {
                EmitHeapGuard(pc);
                loadSrc(); Op(new LocalSet(LC0));
                TagOfC0();
                Op(new Int32Constant((int)Tag.AttVar));
                Op(new Int32Equal());
                OpenIf();
                Op(new LocalGet(LC0));
                Op(new Int64Constant(0xFFFFFFFFL));
                Op(new Int64And());
                Op(new LocalSet(LC0));
                CloseNested();
                CellStoreDyn(LHeapB, LH, 0, () => Op(new LocalGet(LC0)));
                Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LH));
            }
            OpenElse();
            {
                EmitUnifyTwo(() =>
                {
                    Op(new LocalGet(LS)); Op(new LocalSet(LDa));
                    CellLoadDyn(LHeapB, LS);
                }, loadSrc, pc);
            }
            CloseNested();
            Op(new LocalGet(LS)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LS));
        }

        private void EmitUnifyConst(long constCell, int pc)
        {
            Op(new LocalGet(LMode));
            OpenIf();
            {
                EmitHeapGuard(pc);
                CellStoreDyn(LHeapB, LH, 0, () => Op(new Int64Constant(constCell)));
                Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LH));
            }
            OpenElse();
            {
                Op(new LocalGet(LS)); Op(new LocalSet(LDa));
                CellLoadDyn(LHeapB, LS);
                Op(new LocalSet(LC0));
                Deref();
                UnifyC0WithConst(constCell, pc);
            }
            CloseNested();
            Op(new LocalGet(LS)); Op(new Int32Constant(1)); Op(new Int32Add());
            Op(new LocalSet(LS));
        }

        private void EmitUnifyVoid(int count, int pc)
        {
            Op(new LocalGet(LMode));
            OpenIf();
            {
                EmitHeapGuard(pc, count);
                for (int i = 0; i < count; i++)
                {
                    CellStoreDyn(LHeapB, LH, 0, () =>
                    { Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned()); });
                    Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                    Op(new LocalSet(LH));
                }
            }
            CloseNested();
            Op(new LocalGet(LS)); Op(new Int32Constant(count)); Op(new Int32Add());
            Op(new LocalSet(LS));
        }

        /// <summary>ADR-019's last-argument nested build / match.</summary>
        private void EmitUnifyStructure(int functorId, int pc)
        {
            long functorCell = _env.FunctorCell(functorId);
            Op(new LocalGet(LMode));
            OpenIf();
            {
                // Building: the parent's arg slot takes STR(H+1) and the
                // functor follows -- contiguous, because this is the last
                // argument (ADR-019).
                EmitHeapGuard(pc, 2);
                CellStoreDyn(LHeapB, LH, 0, () => PushTaggedH(Tag.Str, 1));
                CellStoreDyn(LHeapB, LH, 1, () => Op(new Int64Constant(functorCell)));
                Op(new LocalGet(LH)); Op(new Int32Constant(2)); Op(new Int32Add());
                Op(new LocalSet(LH));
                Op(new LocalGet(LH)); Op(new LocalSet(LS));
            }
            OpenElse();
            {
                Op(new LocalGet(LS)); Op(new LocalSet(LDa));
                CellLoadDyn(LHeapB, LS);
                Op(new LocalSet(LC0));
                Deref();
                TagOfC0(); Op(new LocalSet(LT0));

                Op(new LocalGet(LT0));
                Op(new Int32Constant((int)Tag.Str));
                Op(new Int32Equal());
                OpenIf();
                {
                    Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
                    CellLoadDyn(LHeapB, LT1);
                    Op(new Int64Constant(functorCell));
                    Op(new Int64NotEqual());
                    OpenIf();
                    GoFail();
                    CloseNested();
                    Op(new LocalGet(LT1)); Op(new Int32Constant(1)); Op(new Int32Add());
                    Op(new LocalSet(LS));
                }
                OpenElse();
                {
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant(0));
                    Op(new Int32Equal());
                    OpenIf();
                    {
                        EmitHeapGuard(pc);
                        CellStoreDyn(LHeapB, LH, 0, () => Op(new Int64Constant(functorCell)));
                        EmitBindDa(pc, () => PushTaggedH(Tag.Str));
                        Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                        Op(new LocalSet(LH));
                        Op(new LocalGet(LH)); Op(new LocalSet(LS));
                        Op(new Int32Constant(1)); Op(new LocalSet(LMode));
                    }
                    OpenElse();
                    {
                        Op(new LocalGet(LT0));
                        Op(new Int32Constant((int)Tag.AttVar));
                        Op(new Int32Equal());
                        OpenIf();
                        EmitParkAttvarBindStructure(functorCell, pc);
                        OpenElse();
                        GoFail();
                        CloseNested();
                    }
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        private void EmitUnifyList(int pc)
        {
            Op(new LocalGet(LMode));
            OpenIf();
            {
                // Building: the parent's arg slot takes LIS(H+1); the cons
                // cells themselves are written by what follows.
                EmitHeapGuard(pc);
                CellStoreDyn(LHeapB, LH, 0, () => PushTaggedH(Tag.Lis, 1));
                Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new LocalSet(LH));
                Op(new LocalGet(LH)); Op(new LocalSet(LS));
            }
            OpenElse();
            {
                Op(new LocalGet(LS)); Op(new LocalSet(LDa));
                CellLoadDyn(LHeapB, LS);
                Op(new LocalSet(LC0));
                Deref();
                TagOfC0(); Op(new LocalSet(LT0));

                Op(new LocalGet(LT0));
                Op(new Int32Constant((int)Tag.Lis));
                Op(new Int32Equal());
                OpenIf();
                {
                    Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LS));
                }
                OpenElse();
                {
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant(0));
                    Op(new Int32Equal());
                    OpenIf();
                    {
                        EmitBindDa(pc, () => PushTaggedH(Tag.Lis));
                        Op(new Int32Constant(1)); Op(new LocalSet(LMode));
                        Op(new LocalGet(LH)); Op(new LocalSet(LS));
                    }
                    OpenElse();
                    {
                        Op(new LocalGet(LT0));
                        Op(new Int32Constant((int)Tag.AttVar));
                        Op(new Int32Equal());
                        OpenIf();
                        EmitParkAttvarBindList(pc);
                        OpenElse();
                        {
                            Op(new LocalGet(LT0));
                            Op(new Int32Constant((int)Tag.Pstr));
                            Op(new Int32Equal());
                            OpenIf();
                            EmitDeopt(pc, 24);
                            CloseNested();
                            GoFail();
                        }
                        CloseNested();
                    }
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        // ---- cut and the me-else chain ----

        /// <summary>Cut to the barrier the callback pushes: B moves down and
        /// nothing else. The engine's Cut also fires setup_call_cleanup
        /// handlers, prunes IL choice points and compacts the trails -- the
        /// first two are host state the wrapper signals through the Flags
        /// word (checked before every cut), and the compaction is a memory
        /// optimisation the wasm skips: a redundant trail entry unwinds into
        /// dead heap, which is harmless.</summary>
        /// <summary>A cut, and the compaction it owes.
        ///
        /// <para>The interpreter's Cut does two things: it lowers B, and it
        /// compacts the trails, dropping entries the cut has made
        /// unreachable. The module can do the first and not the second, and
        /// the difference is not academic: measured on clp(Z), an AttrModify
        /// entry the interpreter drops here survived on the tier, sat below a
        /// later choice point, and was unwound at the end of the goal --
        /// putting twenty-five cells back to ATTVAR and leaving six
        /// attributed variables in an answer that should have had none.
        /// </para>
        ///
        /// <para>So the module decides whether there is anything to compact
        /// and steps aside when there is, the same shape the restore path
        /// already uses for the extra trail. It can decide it: the barrier's
        /// choice point holds the extra-trail top as of when it was pushed,
        /// and equal tops mean nothing was trailed since -- which is the
        /// common case by far, so the ordinary cut stays a compare and a
        /// store.</para></summary>
        private void EmitCut(Action pushBarrier, int pc)
        {
            pushBarrier();
            Op(new LocalSet(LT0));
            // 2 = a cut, payload = the barrier it commits to. Recorded
            // before the staleness test, so a cut that turns out to be a
            // no-op is still visible as an attempt -- which is the half a
            // comparison against Tier 0 needs.
            EmitTraceRecord(2, () => Op(new LocalGet(LT0)));
            // A stale barrier (at or above B) is a no-op, per ISO: the CP the
            // cut meant to commit to is already gone.
            Op(new LocalGet(LT0));
            Op(new LocalGet(LB));
            Op(new Int32LessThanSigned());
            OpenIf();
            {
                // A cut that reaches a setup_call_cleanup handler runs the
                // cleanup before the next goal: the interpreter's cut does
                // both (WasmAbi.CleanupReach). One that passes choice points of
                // the host's side stack notes how far down it went, and the
                // host drops them at the next sync. CutReach is both tests in
                // one, so a cut that owes neither makes a single compare.
                Op(new LocalGet(LT0));
                Op(new Int32Constant(1));
                Op(new Int32Add());
                Op(new LocalTee(LT1));
                LoadSlot32(WasmAbi.CutReach);
                Op(new Int32LessThanSigned());
                OpenIf();
                Op(new LocalGet(LT1));
                LoadSlot32(WasmAbi.CleanupReach);
                Op(new Int32LessThanSigned());
                OpenIf();
                EmitDeopt(pc, 16);
                CloseNested();
                Op(new LocalGet(LT0));
                LoadSlot32(WasmAbi.LowestCut);
                Op(new Int32LessThanSigned());
                OpenIf();
                StoreSlotFromI32Local(WasmAbi.LowestCut, LT0);
                CloseNested();
                CloseNested();
                // The extra-trail top the barrier's choice point saved:
                // stack[barrier + 1 + arity + 5], with arity at stack[barrier].
                // A barrier of -1 has no choice point, and the top it implies
                // is zero.
                Op(new LocalGet(LT0));
                Op(new Int32Constant(0));
                Op(new Int32LessThanSigned());
                OpenIf();
                Op(new Int32Constant(0));
                Op(new LocalSet(LT1));
                OpenElse();
                CellLoadDyn(LStackB, LT0);
                Op(new Int32WrapInt64());
                Op(new Int32Constant(6));
                Op(new Int32Add());
                Op(new LocalGet(LT0));
                Op(new Int32Add());
                Op(new LocalSet(LT1));
                CellLoadDyn(LStackB, LT1);
                Op(new Int32WrapInt64());
                Op(new LocalSet(LT1));
                CloseNested();
                // LT1 is the parent's extra-trail top. Everything the
                // compaction needs beyond it comes off the same choice point,
                // so it is read there rather than passed.
                EmitCompactAtCut(pc);
                Op(new LocalGet(LT0));
                Op(new LocalSet(LB));
            }
            CloseNested();
        }

        private void EmitTryMeElse(Instr ins)
        {
            // ADR-025: a body try_me_else (inline ITE / disjunction) carries a
            // negative arity sentinel -- its CP saves no argument registers.
            int arity = ins.I1 < 0 ? 0 : ins.I1;
            EmitPushChoicePoint(ins.Pc, SelfFid(ins), arity,
                                bpAddress: Bias(ins) + ins.I0);
            // ...and falls through into the first alternative.
        }

        private void EmitRetryMeElse(Instr ins)
        {
            EmitRestoreCommon(ins.Pc);
            Op(new LocalGet(LH)); Op(new LocalSet(LHB));            // AssignHb(H)
            Op(new LocalGet(LT1));
            RawInt(() => Op(new Int32Constant(
                _env.EncodeBp(SelfFid(ins), Bias(ins) + ins.I0))));
            Op(new Int64Store { Offset = 4 * 8 });                  // ctl[3] = BP
            // ...and falls through into this alternative's code.
        }

        private void EmitTrustMe(Instr ins)
        {
            EmitRestoreCommon(ins.Pc);
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 8 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LHB));        // saved HB
            Op(new LocalGet(LB)); Op(new LocalSet(LT2));            // oldB
            Op(new LocalGet(LT1)); Op(new Int64Load { Offset = 3 * 8 });
            Op(new Int32WrapInt64()); Op(new LocalSet(LB));         // previous B
            Op(new LocalGet(LT2)); Op(new LocalSet(LST));
            // ...and falls through.
        }

        // ---- floats: two cells, the value baked from the literal pool ----

        /// <summary>Writes the float's two cells at H and pushes nothing:
        /// header at H (its payload carries the high 4 bits and H+1), paired
        /// at H+1. The double's bits are compile-time constants; only the
        /// paired index is runtime.</summary>
        private void EmitWriteFloatAtH(double value)
        {
            var (header, paired) = Cell.MakeFloat(value, 0);
            CellStoreDyn(LHeapB, LH, 0, () =>
            {
                // header | (H+1): the baked part has a zero paired index.
                Op(new Int64Constant(header.Data));
                Op(new LocalGet(LH)); Op(new Int32Constant(1)); Op(new Int32Add());
                Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Or());
            });
            CellStoreDyn(LHeapB, LH, 1, () => Op(new Int64Constant(paired.Data)));
        }

        private void EmitGetFloat(Instr fins)
        {
            int literalId = fins.I0, reg = fins.I1, pc = fins.Pc;
            double value = Sec(fins).FloatLiterals![literalId];
            long bits = System.BitConverter.DoubleToInt64Bits(value == 0.0 ? 0.0 : value);

            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            TagOfC0(); Op(new LocalSet(LT0));

            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Float));
            Op(new Int32Equal());
            OpenIf();
            {
                // Reconstruct the bound float's bits and compare: the cells
                // themselves differ per allocation, the double does not.
                Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
                Op(new LocalGet(LC0));
                Op(new Int64Constant(56)); Op(new Int64ShiftRightUnsigned());
                Op(new Int64Constant(0xF)); Op(new Int64And());
                Op(new Int64Constant(60)); Op(new Int64ShiftLeft());
                CellLoadDyn(LHeapB, LT1);
                Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                Op(new Int64Or());
                Op(new Int64Constant(bits));
                Op(new Int64NotEqual());
                OpenIf();
                GoFail();
                CloseNested();
            }
            OpenElse();
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();
                {
                    EmitHeapGuard(pc, 2);
                    EmitWriteFloatAtH(value);
                    // Bind var -> Ref(header), as the engine's unify does.
                    EmitBindDa(pc, () =>
                    { Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned()); });
                    Op(new LocalGet(LH)); Op(new Int32Constant(2)); Op(new Int32Add());
                    Op(new LocalSet(LH));
                }
                OpenElse();
                {
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant((int)Tag.AttVar));
                    Op(new Int32Equal());
                    OpenIf();
                    EmitDeopt(pc, 25);
                    CloseNested();
                    GoFail();
                }
                CloseNested();
            }
            CloseNested();
        }

        private void EmitPutFloat(Instr fins)
        {
            int literalId = fins.I0, reg = fins.I1, pc = fins.Pc;
            // The register takes a REF to the header, as the engine's
            // put_float does.
            EmitHeapGuard(pc, 2);
            EmitWriteFloatAtH(Sec(fins).FloatLiterals![literalId]);
            RegStore(reg, () =>
            { Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned()); });
            Op(new LocalGet(LH)); Op(new Int32Constant(2)); Op(new Int32Add());
            Op(new LocalSet(LH));
        }

        // ADR-063: the images this module copies, each a passive data segment
        // of the module, in the order of their segment index.
        private readonly List<byte[]> _images = new();

        /// <summary>ADR-063 <c>put_blit</c>: memory.init copies the image to
        /// the heap top, a loop relocates each cell by H the way
        /// TermImage.CopyTo does (a REF, STR, LIS or FLOAT header gains H, a
        /// PSTR header gains H four times, the rest nothing), the register
        /// takes STR or LIS of H.</summary>
        private void EmitPutBlit(Instr ins)
        {
            int imageId = ins.I0, reg = ins.I1, pc = ins.Pc;
            TermImage image = Sec(ins).ImageLiterals![imageId];
            EmitImageCells(pc, image);
            RegStore(reg, () =>
            {
                Op(new Int64Constant((long)image.Root << Cell.TagShift));
                Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned());
                Op(new Int64Or());
            });
            Op(new LocalGet(LH)); Op(new Int32Constant(image.Length)); Op(new Int32Add());
            Op(new LocalSet(LH));
        }

        /// <summary>ADR-063, heads: the argument unbound, the image's cells
        /// go to the heap top, the variable binds to them (trailed when
        /// old) and the matching stream is skipped; an attributed one steps
        /// aside to the interpreter, whose get_blit queues its wakeups;
        /// anything else falls through to the stream.</summary>
        private void EmitGetBlit(Instr ins)
        {
            int imageId = ins.I0, reg = ins.I1, pc = ins.Pc;
            int skip = Bias(ins) + ins.I2;
            TermImage image = Sec(ins).ImageLiterals![imageId];
            RegLoad(reg); Op(new LocalSet(LC0)); Deref();
            TagOfC0(); Op(new LocalSet(LT0));
            Op(new LocalGet(LT0)); Op(new Int32Constant(0)); Op(new Int32Equal());
            OpenIf();
            {
                EmitImageCells(pc, image);
                EmitBindDa(pc, () => PushTaggedH(image.Root));
                Op(new LocalGet(LH)); Op(new Int32Constant(image.Length)); Op(new Int32Add());
                Op(new LocalSet(LH));
                GoTo(skip);
            }
            CloseNested();
            Op(new LocalGet(LT0)); Op(new Int32Constant((int)Tag.AttVar)); Op(new Int32Equal());
            OpenIf();
            EmitDeopt(pc, 30);
            CloseNested();
        }

        /// <summary>ADR-063, heads: the part's temporary holds the mark, the
        /// part is on the heap already; otherwise its stream matches it (the
        /// module has no matcher).</summary>
        private void EmitUnifyBlit(Instr ins)
        {
            int target = Bias(ins) + ins.I2;
            RegLoad(ins.I1);
            Op(new Int64Constant(Activation.CopiedMark.Data));
            Op(new Int64Equal());
            OpenIf();
            GoTo(target);
            CloseNested();
        }

        /// <summary>ADR-063, heads: the deferred part of a copied argument is
        /// on the heap already: its temporary holds the mark.</summary>
        private void EmitSkipIfCopied(Instr ins)
        {
            int target = Bias(ins) + ins.I1;
            RegLoad(ins.I0);
            Op(new Int64Constant(Activation.CopiedMark.Data));
            Op(new Int64Equal());
            OpenIf();
            GoTo(target);
            CloseNested();
        }

        /// <summary>The image's cells at the heap top, relocated, the holes
        /// filled and the deferred temporaries marked; H stays at the base.</summary>
        private void EmitImageCells(int pc, TermImage image)
        {
            int n = image.Length;
            var bytes = new byte[n * 8];
            for (int i = 0; i < n; i++)
            {
                // Atom and functor ids are the process's: through the env, so
                // a baked module relocates them in the segment as it does in
                // the code. The raw id named another functor elsewhere.
                Cell c = image.Cells[i];
                long data = c.Tag switch
                {
                    Tag.Atom => _env.AtomCell(c.AsAtomId),
                    Tag.Functor => _env.FunctorCell(c.AsFunctorId),
                    _ => c.Data,
                };
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * 8), data);
            }
            uint segment = (uint)_images.Count;
            _images.Add(bytes);

            EmitHeapGuard(pc, n);
            CellAddr(LHeapB, LH);                       // dst: the heap top's byte address
            Op(new Int32Constant(0));                   // src: the segment's start
            Op(new Int32Constant(n * 8));               // len
            Op(new MemoryInit { SegmentIndex = segment });
            // for (i = 0; i < n; i++) relocate heap[H + i]
            Op(new Int32Constant(0)); Op(new LocalSet(LT0));
            OpenBlock();
            OpenLoop();
            Op(new LocalGet(LT0)); Op(new Int32Constant(n)); Op(new Int32GreaterThanOrEqualSigned());
            Op(new BranchIf(1));                        // done
            Op(new LocalGet(LHeapB));
            Op(new LocalGet(LH)); Op(new LocalGet(LT0)); Op(new Int32Add());
            Op(new Int32Constant(3)); Op(new Int32ShiftLeft()); Op(new Int32Add());
            Op(new LocalSet(LT1));                      // the cell's byte address
            Op(new LocalGet(LT1)); Op(new Int64Load()); Op(new LocalSet(LC0));
            // step = (tag <= LIS) | (tag == FLOAT) | ((tag == PSTR) << 2), tag = cell >>> 60
            Op(new LocalGet(LC0)); Op(new Int64Constant(Cell.TagShift)); Op(new Int64ShiftRightUnsigned()); Op(new LocalSet(LC1));
            Op(new LocalGet(LC1)); Op(new Int64Constant((long)Tag.Lis)); Op(new Int64LessThanOrEqualUnsigned()); Op(new Int64ExtendInt32Unsigned());
            Op(new LocalGet(LC1)); Op(new Int64Constant((long)Tag.Float)); Op(new Int64Equal()); Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Or());
            Op(new LocalGet(LC1)); Op(new Int64Constant((long)Tag.Pstr)); Op(new Int64Equal()); Op(new Int64ExtendInt32Unsigned());
            Op(new Int64Constant(2)); Op(new Int64ShiftLeft());
            Op(new Int64Or());                          // the step
            Op(new LocalGet(LH)); Op(new Int64ExtendInt32Unsigned()); Op(new Int64Multiply());
            Op(new LocalGet(LC0)); Op(new Int64Add());
            Op(new LocalSet(LC0));
            Op(new LocalGet(LT1)); Op(new LocalGet(LC0)); Op(new Int64Store());
            Op(new LocalGet(LT0)); Op(new Int32Constant(1)); Op(new Int32Add()); Op(new LocalSet(LT0));
            Op(new Branch(0));                          // again
            CloseNested();
            CloseNested();
            // The holes, in their order (Activation.FillHoles is the mirror):
            // a register's cell into the image, a bare ATTVAR as a REF to its
            // home; or the register at the image's unbound cell; or the mark.
            var holes = image.Holes;
            for (int k = 0; k < holes.Length; k++)
            {
                var h = holes[k];
                if (h.IsSentinel)
                {
                    RegStore(h.Slot, () => Op(new Int64Constant(Activation.CopiedMark.Data)));
                    continue;
                }
                if (h.IsOut)
                {
                    void Ref()
                    {
                        Op(new Int64Constant((long)Tag.Ref << Cell.TagShift));
                        Op(new LocalGet(LH)); Op(new Int32Constant(h.Offset)); Op(new Int32Add());
                        Op(new Int64ExtendInt32Unsigned());
                        Op(new Int64Or());
                    }
                    if (h.IsY) YStore(h.Slot, Ref); else RegStore(h.Slot, Ref);
                }
                else
                {
                    if (h.IsY) YLoad(h.Slot); else RegLoad(h.Slot);
                    Op(new LocalSet(LC0));
                    TagOfC0();
                    Op(new Int32Constant((int)Tag.AttVar));
                    Op(new Int32Equal());
                    OpenIf();
                    Op(new LocalGet(LC0));
                    Op(new Int64Constant(0xFFFFFFFFL));
                    Op(new Int64And());
                    Op(new LocalSet(LC0));
                    CloseNested();
                    CellStoreDyn(LHeapB, LH, h.Offset, () => Op(new LocalGet(LC0)));
                }
            }
        }

        // ---- a_eval: the RPN stack simulated at compile time (ADR-018) ----
        // The engine evaluates is/2 over a ThreadStatic managed stack; here
        // the stack is depth tracked while compiling and the entries live in
        // i64 locals, so a deopt anywhere in the sequence rewinds to the
        // first push -- pushes are read-only, so the interpreter re-runs the
        // whole sequence against its own stack and nothing is double-applied.

        private const int AEvalMaxDepth = 8;
        private int _aevalDepth;

        // ADR-049 point 9: a builtin is a goal, and a goal wakes. Inside a
        // chain the queue starts empty at every entry the module has --
        // a member's, an alternative's, a call's return -- and only a binding
        // of an attributed variable fills it, so a builtin needs the test
        // only behind one, in its run or before a join it reaches. The
        // other boundaries test the flags word anyway.
        private bool _wakeMayPend;
        private readonly HashSet<int> _wakeJoins = new();
        private readonly HashSet<int> _runsEmitted = new();
        private int _aevalStart;
        // ArithBounds' operand width for the open sequence (0: a check per
        // operation), and whether its is/2 result is then a 60-bit int.
        private int _aevalWidth;
        private bool _aevalResultFits;

        private static uint LA(int k) => (uint)(23 + k);

        /// <summary>The slot's kind: 0 = the value is an int (60-bit, or up to
        /// 63 bits inside a sequence with an operand width), 1 = it is the IEEE
        /// bits of a double. One local rather than a parallel f64
        /// bank, so a slot costs one extra i32 and the reinterprets are
        /// free.</summary>
        private static uint LAK(int k) => (uint)(33 + k);

        // The attribute probe's own locals, after the kind bank.
        private const uint LAtSlot = 41;    // i32: the slot being probed
        private const uint LAtVal = 42;     // i32: the attribute's heap index
        private const uint LAtKey = 43;     // i64: ((home + 1) << 32) | module
        private const uint LMetaBase = 44;  // i32: the meta cache's base
        private const uint LMetaGuard = 45; // i32: the probe's bound
        private const uint LMetaArity = 46; // i32: the GOAL's arity, or -1
        // 47: an i64 no longer written, kept so the indices after it stand.
        private const uint LGoalBase = 48;  // i32: the meta-called goal's heap index
        private const uint LGoalCell = 49;  // i64: that goal's functor cell
        private const uint LDomA = 50;      // i64: $dom_same's first cell
        private const uint LDomB = 51;      // i64: $dom_same's second cell
        private const uint LDomBase2 = 52;  // i32: the second domain's heap index
        private const uint LDomI = 53;      // i32: the copy cursor
        private const uint LDomJ = 54;      // i32: the second copy cursor
        private const uint LT0Alt = 55;     // i32: scratch the scan's LT0 outlives
        private const uint LMetaAtom = 56; // i32: 1 when the goal is an atom
        // Two i64 scratch cells that survive EmitUnifyTwo, which spends
        // LC0 and LC2 on its own derefs. Any inline form that has to
        // hold a value across the unify that delivers it needs them.
        private const uint LU0 = 57;
        private const uint LU1 = 58;
        // The cut's compaction. Its own bank because it runs between a
        // barrier test and a B store, with every general scratch local
        // already spoken for by the helpers it calls.
        private const uint LKBar = 59;   // i32: the barrier
        private const uint LKEB = 60;    // i32: byte base of the extra trail
        private const uint LKFloor = 61; // i32: the survival floor
        private const uint LKER = 62;    // i32: extra read cursor
        private const uint LKEW = 63;    // i32: extra write cursor
        private const uint LKBR = 64;    // i32: binding read cursor
        private const uint LKBW = 65;    // i32: binding write cursor
        private const uint LKT = 66;     // i32: scratch (a type, a stop)
        private const uint LKH = 67;     // i32: scratch (an index)
        private const uint LKETop = 68;  // i32: the extra trail's top
        private const uint LKPB = 69;    // i32: the parent's binding top
        private const uint LKStop = 70;  // i32: where a binding run stops
        private const uint LKPE = 71;    // i32: the parent's extra top
        private const uint LKOrph = 72;  // i32: orphaned records parked
        private const uint LKOrph2 = 84; // i32: dead records parked
        private const uint LKDot = 85;   // i32: composing a CONS, not a Str
        private const uint LAtKind = 86; // i32: Attr is a compound, not a constant
        private const uint LKPB0 = 87;   // i32: the parent's binding top, before the watermark
        private const uint LKPE0 = 88;   // i32: the parent's extra top, before the watermark
        private const uint LSrtA = 89;   // i32: sort/2's array, the sorted one at the end
        private const uint LSrtB = 90;   // i32: the merge's other array
        private const uint LSrtN = 91;   // i32: the element count
        private const uint LSrtW = 92;   // i32: the merge width
        private const uint LSrtI = 93;   // i32: the run's start; then the list's start
        private const uint LSrtL = 94;   // i32: the left cursor
        private const uint LSrtR = 95;   // i32: the right cursor
        private const uint LSrtM = 96;   // i32: where the left run ends
        private const uint LSrtE = 97;   // i32: where the right run ends
        private const uint LSrtO = 98;   // i32: the output cursor
        private const uint LAtRow = 73;  // i32: the attribute row's address
        private const uint LAtHome = 74; // i32: the attributed variable
        private const uint LAtMod = 75;  // i32: the module, kept for a writer
        private const uint LKT0Alt = 76; // i32: a parked row's index
        private const uint LAtIns = 77;  // i32: where a row would go
        private const uint LAtFresh = 78;// i32: and whether that slot is fresh
        private const uint LAtCntRow = 79;  // i32: the count row's address
        private const uint LAtCntIns = 80;  // i32: where it would go
        private const uint LAtCntFresh = 81;// i32: and whether that slot is fresh
        private const uint LAtCount = 82;   // i32: how many rows the home has
        private const uint LAtPromote = 83; // i32: A0 was a plain variable

        // `!` as an atom. Compared as a relocatable atom cell, never as a
        // baked id: atom ids are per process.
        // The control constructs '$call'/2 hands to a prelude helper with the
        // barrier in X2 (the host dispatcher's BarrierHelperJump).
        private static readonly (int Construct, int Helper)[] BarrierConstructs =
        {
            (Fid(",", 2), Fid("$call_conj", 3)),
            (Fid(";", 2), Fid("$call_disj", 3)),
            (Fid("->", 2), Fid("$call_arrow", 3)),
            (Fid("*->", 2), Fid("$call_softarrow", 3)),
        };
        private static readonly int IfThenFid = Fid("->", 2);
        private static readonly int ControlIfThenFid = Fid("ifthen", 2);
        private static readonly int ControlIfThenElseFid = Fid("ifthenelse", 3);
        private static readonly int SoftIfThenFid = Fid("*->", 2);
        private static int Fid(string name, int arity)
            => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

        private static readonly int CutAtomId =
            Shumway.Core.AtomTable.Intern("!", permanent: true).Id;
        private static readonly int TrueAtomId =
            Shumway.Core.AtomTable.Intern("true", permanent: true).Id;
        private static readonly int FailAtomId =
            Shumway.Core.AtomTable.Intern("fail", permanent: true).Id;

        // ADR-051's two names, for the same reason and through the same
        // relocatable cells: a domain is '$fd_dom'(...) of some even arity,
        // and the empty one is an atom of its own.
        private static readonly int FdDomAtomId =
            Shumway.Core.AtomTable.Intern("$fd_dom", permanent: true).Id;

        private static readonly int FdDomEmptyAtomId =
            Shumway.Core.AtomTable.Intern("$fd_dom_empty", permanent: true).Id;

        /// <summary>The list functor, which =../2 names for a cons cell.
        /// Interned the way the builtin interns it, so the two answer with
        /// the same atom.</summary>
        private static readonly int DotAtomId =
            Shumway.Core.AtomTable.Intern(".", permanent: true).Id;

        /// <summary>Pushes the f64 on the wasm stack for slot <paramref
        /// name="k"/>, converting from the int lane when that is what it
        /// holds. The caller has already established that some operand is a
        /// float, so this is the promotion the standard requires.</summary>
        private void AEvalAsF64(int k)
        {
            Op(new LocalGet(LAK(k)));
            OpenIf(BlockType.Float64);
            Op(new LocalGet(LA(k)));
            Op(new Float64ReinterpretInt64());
            OpenElse();
            Op(new LocalGet(LA(k)));
            Op(new Float64ConvertInt64Signed());
            CloseNested();
        }

        /// <summary>Stores the f64 on the wasm stack into slot <paramref
        /// name="k"/> as float bits.</summary>
        private void AEvalStoreF64(int k)
        {
            Op(new Int64ReinterpretFloat64());
            Op(new LocalSet(LA(k)));
            Op(new Int32Constant(1));
            Op(new LocalSet(LAK(k)));
        }

        /// <summary>Deopts at <paramref name="pc"/> unless the float in slot
        /// <paramref name="k"/> is finite: a result that overflowed to an
        /// infinity is float_overflow, which the host raises.</summary>
        private void AEvalDeoptUnlessFinite(int k, int pc)
        {
            AEvalAsF64(k);
            Op(new Float64Absolute());
            Op(new Float64Constant(double.PositiveInfinity));
            Op(new Float64LessThan());
            Op(new Int32EqualZero());
            OpenIf();
            EmitDeopt(pc, 26);
            CloseNested();
        }

        /// <summary>True on the wasm stack when either slot holds a float.</summary>
        private void AEvalEitherIsFloat(int a, int b)
        {
            Op(new LocalGet(LAK(a)));
            Op(new LocalGet(LAK(b)));
            Op(new Int32Or());
        }

        /// <summary>Decodes the float cell in LC0 into its IEEE bits on the
        /// wasm stack: the header carries the top 4 bits and the paired
        /// cell's payload the other 60 (see Cell.MakeFloat).</summary>
        private void EmitDecodeFloatBitsFromC0()
        {
            Op(new LocalGet(LC0)); Op(new Int32WrapInt64()); Op(new LocalSet(LT1));
            Op(new LocalGet(LC0));
            Op(new Int64Constant(56)); Op(new Int64ShiftRightUnsigned());
            Op(new Int64Constant(0xF)); Op(new Int64And());
            Op(new Int64Constant(60)); Op(new Int64ShiftLeft());
            CellLoadDyn(LHeapB, LT1);
            Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
            Op(new Int64Or());
        }

        private void EmitAEvalPush(Instr ins)
        {
            if (_aevalDepth == 0)
            {
                _aevalStart = ins.Pc;
                _aevalWidth = AEvalSequenceWidth(ins.Pc, out _aevalResultFits);
            }
            if (_aevalDepth >= AEvalMaxDepth)
                throw new WasmCompileException($"a_eval deeper than {AEvalMaxDepth} at {ins.Pc}");
            switch (ins.I0)
            {
                case 0:
                    Op(new Int64Constant(ins.I1));
                    Op(new LocalSet(LA(_aevalDepth)));
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LAK(_aevalDepth)));
                    break;
                case 2:
                {
                    // A float literal is a constant: its bits go straight in.
                    // This was an unconditional deopt, and it is the site the
                    // measurement found -- 2,000 deopts in a 2,000-iteration
                    // loop over `N * 1.5`, one per iteration.
                    double lit = Sec(ins).FloatLiterals![ins.I1];
                    if (lit == 0.0) lit = 0.0;      // ISO's single zero
                    Op(new Int64Constant(System.BitConverter.DoubleToInt64Bits(lit)));
                    Op(new LocalSet(LA(_aevalDepth)));
                    Op(new Int32Constant(1));
                    Op(new LocalSet(LAK(_aevalDepth)));
                    break;
                }
                case 3:
                case 4:
                    EmitReadNumericOperand(ins.I0, ins.I1, _aevalStart, _aevalDepth, _aevalWidth);
                    break;
                default:
                    // bigint / rational literal: the sequence still escalates.
                    EmitDeopt(_aevalStart, 26);
                    Op(new Int64Constant(0));                       // unreachable
                    Op(new LocalSet(LA(_aevalDepth)));
                    Op(new Int32Constant(0));
                    Op(new LocalSet(LAK(_aevalDepth)));
                    break;
            }
            _aevalDepth++;
        }

        /// <summary>ArithBounds over the sequence that starts at <paramref name="pc"/>.</summary>
        private int AEvalSequenceWidth(int pc, out bool resultFits)
        {
            var seq = new List<ArithBounds.Step>();
            for (int i = _byPc[pc]; i < _instrs.Count; i++)
            {
                var x = _instrs[i];
                if (x.Op is not (Opcode.AEvalPush or Opcode.AEvalBin or Opcode.AEvalUn
                                 or Opcode.AEvalIs or Opcode.AEvalCmp)) break;
                seq.Add(new ArithBounds.Step(x.Op, x.I0, x.I1));
                if (x.Op is Opcode.AEvalIs or Opcode.AEvalCmp) break;
            }
            return ArithBounds.OperandWidth(seq, out resultFits);
        }

        /// <summary>Deopts to <paramref name="pc"/> unless the int in slot
        /// <paramref name="k"/> fits <paramref name="bits"/> signed bits.</summary>
        private void AEvalWidthCheck(int k, int bits, int pc)
        {
            Op(new LocalGet(LA(k)));
            Op(new Int64Constant(64 - bits)); Op(new Int64ShiftLeft());
            Op(new Int64Constant(64 - bits)); Op(new Int64ShiftRightSigned());
            Op(new LocalGet(LA(k)));
            Op(new Int64NotEqual());
            OpenIf();
            EmitDeopt(pc, 26);
            CloseNested();
        }

        /// <summary>Reads an a_eval operand into slot <paramref name="slot"/>
        /// with its kind: an INT cell takes the 60-bit lane, a float cell
        /// decodes to IEEE bits, anything else deopts. The int path is byte
        /// for byte what EmitReadIntOperand emits, so integer arithmetic is
        /// untouched.</summary>
        private void EmitReadNumericOperand(int kind, int val, int pc, int slot, int width = 0)
        {
            if (kind == 0)
            {
                // A 32-bit integer literal, not a register: the fused
                // forms pass these, and reading it as a register number
                // is how this first went wrong.
                Op(new Int64Constant(val));
                Op(new LocalSet(LA(slot)));
                Op(new Int32Constant(0));
                Op(new LocalSet(LAK(slot)));
                return;
            }
            if (kind == 4) YLoad(val); else RegLoad(val);
            Op(new LocalSet(LC0));
            Deref();
            TagOfC0();
            Op(new LocalSet(LT0));

            Op(new LocalGet(LT0));
            Op(new Int32Constant((int)Tag.Int));
            Op(new Int32Equal());
            OpenIf();
            {
                Op(new LocalGet(LC0));
                Op(new Int64Constant(4));
                Op(new Int64ShiftLeft());
                Op(new Int64Constant(4));
                Op(new Int64ShiftRightSigned());
                Op(new LocalSet(LA(slot)));
                Op(new Int32Constant(0));
                Op(new LocalSet(LAK(slot)));
                if (width is > 0 and < Cell.TagShift) AEvalWidthCheck(slot, width, pc);
            }
            OpenElse();
            {
                Op(new LocalGet(LT0));
                Op(new Int32Constant((int)Tag.Float));
                Op(new Int32Equal());
                OpenIf();
                {
                    EmitDecodeFloatBitsFromC0();
                    Op(new LocalSet(LA(slot)));
                    Op(new Int32Constant(1));
                    Op(new LocalSet(LAK(slot)));
                }
                OpenElse();
                {
                    // Not a number. A compound is an expression -- `X is E`
                    // where E arrived in a register, which is what a solver
                    // builds all day -- and the evaluator walks it. Anything
                    // else (a variable, a bignum, a rational) is the
                    // interpreter's, and so is an expression the evaluator
                    // declines.
                    Op(new LocalGet(LT0));
                    Op(new Int32Constant((int)Tag.Str));
                    Op(new Int32Equal());
                    OpenIf();
                    {
                        // The walk works above the stack top, so the top has
                        // to be where the mailbox says before it runs.
                        StoreSlotFromI32Local(WasmAbi.StackTop, LST);
                        Op(new LocalGet(LC0));
                        Op(new LocalGet(0));
                        Op(new WebAssembly.Instructions.Call(UseHelper(ArithIndex)));
                        Op(new Int32EqualZero());
                        OpenIf();
                        {
                            MetaGuard(34);
                            EmitDeopt(pc, DeoptStamped);
                        }
                        CloseNested();
                        LoadSlot64(WasmAbi.ArithValue);
                        Op(new LocalSet(LA(slot)));
                        LoadSlot32(WasmAbi.ArithKind);
                        Op(new LocalSet(LAK(slot)));
                        if (width is > 0 and < Cell.TagShift)
                        {
                            Op(new LocalGet(LAK(slot)));
                            Op(new Int32EqualZero());
                            OpenIf();
                            AEvalWidthCheck(slot, width, pc);
                            CloseNested();
                        }
                    }
                    OpenElse();
                    {
                        MetaGuard(35);
                        StoreSlot64(WasmAbi.DiagB, () =>
                        {
                            Op(new LocalGet(LT0));
                            Op(new Int64ExtendInt32Unsigned());
                        });
                        EmitDeopt(pc, DeoptStamped);
                        Op(new Int64Constant(0));
                        Op(new LocalSet(LA(slot)));
                        Op(new Int32Constant(0));
                        Op(new LocalSet(LAK(slot)));
                    }
                    CloseNested();
                }
                CloseNested();
            }
            CloseNested();
        }

        private void EmitAEvalBin(Instr ins)
        {
            if (_aevalDepth < 2)
                throw new WasmCompileException($"a_eval_bin underflow at {ins.Pc}");
            int hi = _aevalDepth - 1, lo = _aevalDepth - 2;
            AEvalEitherIsFloat(lo, hi);
            OpenIf();
            {
                // f64: no 60-bit fit to check. Division by zero and a result
                // that overflows to an infinity belong to the host -- ISO
                // says evaluation_error, not an infinity.
                if (ins.I0 == 3)
                {
                    AEvalAsF64(hi);
                    Op(new Float64Constant(0.0));
                    Op(new Float64Equal());
                    OpenIf();
                    EmitDeopt(_aevalStart, 26);
                    CloseNested();
                }
                if (ins.I0 is 0 or 1 or 2 or 3)
                {
                    AEvalAsF64(lo);
                    AEvalAsF64(hi);
                    Op(ins.I0 switch
                    {
                        0 => new Float64Add(),
                        1 => new Float64Subtract(),
                        2 => new Float64Multiply(),
                        _ => (Instruction)new Float64Divide(),
                    });
                    AEvalStoreF64(lo);
                    AEvalDeoptUnlessFinite(lo, _aevalStart);
                }
                else
                {
                    // Integer-only operators (mod, shifts, bit ops) on a
                    // float are a type error the host reports.
                    EmitDeopt(_aevalStart, 26);
                }
            }
            OpenElse();
            {
                Op(new LocalGet(LA(lo))); Op(new LocalSet(LC2));
                Op(new LocalGet(LA(hi))); Op(new LocalSet(LC1));
                EmitIntBinCore(ins.I0, _aevalStart, bounded: _aevalWidth > 0);
                Op(new LocalGet(LC0));
                Op(new LocalSet(LA(lo)));
                Op(new Int32Constant(0));
                Op(new LocalSet(LAK(lo)));
            }
            CloseNested();
            _aevalDepth--;
        }

        private void EmitAEvalUn(Instr ins)
        {
            if (_aevalDepth < 1)
                throw new WasmCompileException($"a_eval_un underflow at {ins.Pc}");
            uint a = LA(_aevalDepth - 1);
            int slot = _aevalDepth - 1;

            Op(new LocalGet(LAK(slot)));
            OpenIf();
            {
                switch (ins.I0)
                {
                    case 0:     // Neg
                        AEvalAsF64(slot);
                        Op(new Float64Negate());
                        AEvalStoreF64(slot);
                        break;
                    case 1:     // Pos -- identity
                        break;
                    case 2:     // Abs
                        AEvalAsF64(slot);
                        Op(new Float64Absolute());
                        AEvalStoreF64(slot);
                        break;
                    case 3:     // Sign: -1.0 / 0.0 / 1.0, a float for a float
                        AEvalAsF64(slot);
                        Op(new Float64Constant(0.0));
                        Op(new Float64GreaterThan());
                        OpenIf(BlockType.Float64);
                        Op(new Float64Constant(1.0));
                        OpenElse();
                        AEvalAsF64(slot);
                        Op(new Float64Constant(0.0));
                        Op(new Float64LessThan());
                        OpenIf(BlockType.Float64);
                        Op(new Float64Constant(-1.0));
                        OpenElse();
                        Op(new Float64Constant(0.0));
                        CloseNested();
                        CloseNested();
                        AEvalStoreF64(slot);
                        break;
                    default:    // bit ops and the transcendentals: the host's
                        EmitDeopt(_aevalStart, 26);
                        break;
                }
            }
            OpenElse();
            {

            void FitsCheck()
            {
                Op(new LocalGet(a)); Op(new Int64Constant(Cell.MinInt60));
                Op(new Int64LessThanSigned());
                Op(new LocalGet(a)); Op(new Int64Constant(Cell.MaxInt60));
                Op(new Int64GreaterThanSigned());
                Op(new Int32Or());
                OpenIf();
                EmitDeopt(_aevalStart, 26);
                CloseNested();
            }

            switch (ins.I0)
            {
                case 0:     // Neg
                    Op(new Int64Constant(0)); Op(new LocalGet(a)); Op(new Int64Subtract());
                    Op(new LocalSet(a));
                    if (_aevalWidth == 0) FitsCheck();
                    break;
                case 1:     // Pos -- identity
                    break;
                case 2:     // Abs
                    Op(new LocalGet(a)); Op(new Int64Constant(0));
                    Op(new Int64LessThanSigned());
                    OpenIf();
                    Op(new Int64Constant(0)); Op(new LocalGet(a)); Op(new Int64Subtract());
                    Op(new LocalSet(a));
                    CloseNested();
                    FitsCheck();
                    break;
                case 3:     // Sign
                    Op(new LocalGet(a)); Op(new Int64Constant(0));
                    Op(new Int64GreaterThanSigned());
                    Op(new LocalGet(a)); Op(new Int64Constant(0));
                    Op(new Int64LessThanSigned());
                    Op(new Int32Subtract());
                    Op(new Int64ExtendInt32Signed());
                    Op(new LocalSet(a));
                    break;
                case 4:     // BitNot
                    Op(new LocalGet(a)); Op(new Int64Constant(-1)); Op(new Int64ExclusiveOr());
                    Op(new LocalSet(a));
                    FitsCheck();
                    break;
                default:    // transcendental / float-producing: escalate
                    EmitDeopt(_aevalStart, 26);
                    break;
            }
            }
            CloseNested();
        }

        private void EmitAEvalIs(Instr ins)
        {
            if (_aevalDepth != 1)
                throw new WasmCompileException($"a_eval_is at depth {_aevalDepth} at {ins.Pc}");
            Op(new LocalGet(LAK(0)));
            OpenIf();
            {
                EmitDeliverFloat(LA(0), ins.I0, ins.I1, _aevalStart);
            }
            OpenElse();
            {
                if (_aevalWidth > 0 && !_aevalResultFits) AEvalWidthCheck(0, Cell.TagShift, _aevalStart);
                Op(new LocalGet(LA(0))); Op(new LocalSet(LC0));
                EmitBoxC0IntoC2();
                EmitDeliverInt(ins.I0, ins.I1, _aevalStart);
            }
            CloseNested();
            _aevalDepth = 0;
            _aevalWidth = 0;
        }

        private void EmitAEvalCmp(Instr ins)
        {
            if (_aevalDepth != 2)
                throw new WasmCompileException($"a_eval_cmp at depth {_aevalDepth} at {ins.Pc}");
            AEvalEitherIsFloat(0, 1);
            OpenIf();
            {
                AEvalAsF64(0);
                AEvalAsF64(1);
                Op(ins.I0 switch
                {
                    0 => new Float64Equal(),
                    1 => new Float64NotEqual(),
                    2 => (Instruction)new Float64LessThan(),
                    3 => new Float64GreaterThan(),
                    4 => new Float64LessThanOrEqual(),
                    _ => new Float64GreaterThanOrEqual(),
                });
                Op(new Int32Constant(0));
                Op(new Int32Equal());
                OpenIf();
                GoFail();
                CloseNested();
            }
            OpenElse();
            {
            Op(new LocalGet(LA(0)));
            Op(new LocalGet(LA(1)));
            Op(ins.I0 switch
            {
                0 => new Int64Equal(),
                1 => new Int64NotEqual(),
                2 => (Instruction)new Int64LessThanSigned(),
                3 => new Int64GreaterThanSigned(),
                4 => new Int64LessThanOrEqualSigned(),
                _ => new Int64GreaterThanOrEqualSigned(),
            });
            Op(new Int32Constant(0));
            Op(new Int32Equal());
            OpenIf();
            GoFail();
            CloseNested();
            }
            CloseNested();
            _aevalDepth = 0;
            _aevalWidth = 0;
        }

        // ---- ADR-020 reserved builds, simulated at compile time ----
        // The engine runs put_structure_r / put_list_r with a runtime
        // write-frame stack (PushWriteFrame / OnReservedArgWritten). The
        // build tree is static, so the whole cascade is replayed here and
        // the region flattens to one upfront heap guard plus straight
        // stores at fixed offsets from the region base H0. Deopt-free by
        // construction: reserved builds are pure writes, and the guard
        // runs before any mutation, so the interpreter can re-run the
        // region from its first instruction.

        /// <summary>Emits the reserved-build region starting at
        /// <paramref name="startIndex"/>; returns the index of the first
        /// instruction after it.</summary>
        private int EmitReservedRegion(int startIndex)
        {
            var first = _instrs[startIndex];
            var actions = new List<Action>();
            var frames = new List<(int Resume, int Remaining)>();
            int total, writePos;

            // H0-relative pushers.
            void PushCellAt(int off)    // (i64) H0 + off, i.e. Ref/UnboundVar
            {
                Op(new LocalGet(LH));
                if (off != 0) { Op(new Int32Constant(off)); Op(new Int32Add()); }
                Op(new Int64ExtendInt32Unsigned());
            }
            void PushTagged(int off, Tag tag)
            {
                PushCellAt(off);
                Op(new Int64Constant((long)tag << Cell.TagShift));
                Op(new Int64Or());
            }
            void StoreConst(int off, long data)
                => actions.Add(() => CellStoreDyn(LHeapB, LH, off, () => Op(new Int64Constant(data))));

            // The engine's UnifyArgCell copy: a bare ATTVAR cell is captured
            // as a REF to its home so its identity survives.
            void StoreCopy(int off, Action load)
                => actions.Add(() => CellStoreDyn(LHeapB, LH, off, () =>
                {
                    load(); Op(new LocalSet(LC0));
                    TagOfC0(); Op(new Int32Constant((int)Tag.AttVar)); Op(new Int32Equal());
                    OpenIf();
                    Op(new LocalGet(LC0));
                    Op(new Int64Constant(Cell.PayloadMask)); Op(new Int64And());
                    Op(new LocalSet(LC0));
                    CloseNested();
                    Op(new LocalGet(LC0));
                }));

            void FreshVar(int off, Action<Action> target)
            {
                actions.Add(() => CellStoreDyn(LHeapB, LH, off, () => PushCellAt(off)));
                actions.Add(() => target(() => PushCellAt(off)));
            }

            // OnReservedArgWritten, replayed.
            bool Advance()
            {
                writePos++;
                var top = frames[^1];
                frames[^1] = (top.Resume, top.Remaining - 1);
                while (frames.Count > 0 && frames[^1].Remaining == 0)
                {
                    int resume = frames[^1].Resume;
                    frames.RemoveAt(frames.Count - 1);
                    if (frames.Count > 0) writePos = resume;
                    else return true;                       // build complete
                }
                return false;
            }

            // Seed from the entry form.
            if (first.Op == Opcode.PutStructureR)
            {
                int fid = first.I0, reg = first.I1 & 0xFFFFFF, argc = first.I1 >> 24;
                StoreConst(0, _env.FunctorCell(fid));
                actions.Add(() => RegStore(reg, () => PushTagged(0, Tag.Str)));
                writePos = 1; total = argc + 1;
                frames.Add((0, argc));
            }
            else    // PutListR
            {
                int reg = first.I0;
                actions.Add(() => RegStore(reg, () => PushTagged(0, Tag.Lis)));
                writePos = 0; total = 2;
                frames.Add((0, 2));
            }

            int i = startIndex + 1;
            bool done = false;
            while (!done)
            {
                if (i >= _instrs.Count)
                    throw new WasmCompileException($"unterminated reserved build at {first.Pc}");
                var ins = _instrs[i];
                // A leader is an external re-entry point; a half-simulated
                // build cannot be resumed there.
                if (_cursorByAddr.ContainsKey(ins.Pc))
                    throw new WasmCompileException($"leader inside reserved build at {ins.Pc}");
                switch (ins.Op)
                {
                    case Opcode.UnifyAtom:
                    case Opcode.UnifyConstant:
                        StoreConst(writePos, _env.AtomCell(ins.I0)); done = Advance(); break;
                    case Opcode.UnifyInteger:
                        StoreConst(writePos, Cell.Int(ins.I0).Data); done = Advance(); break;
                    case Opcode.UnifyNil:
                        StoreConst(writePos, _env.AtomCell(AtomTable.EmptyListId));
                        done = Advance(); break;
                    case Opcode.UnifyVariableX:
                    {
                        int slot = ins.I0;
                        FreshVar(writePos, v => RegStore(slot, v));
                        done = Advance(); break;
                    }
                    case Opcode.UnifyVariableY:
                    {
                        int slot = ins.I0;
                        FreshVar(writePos, v => YStore(slot, v));
                        done = Advance(); break;
                    }
                    case Opcode.UnifyValueX:
                    {
                        int slot = ins.I0;
                        StoreCopy(writePos, () => RegLoad(slot));
                        done = Advance(); break;
                    }
                    case Opcode.UnifyValueY:
                    {
                        int slot = ins.I0;
                        StoreCopy(writePos, () => YLoad(slot));
                        done = Advance(); break;
                    }
                    case Opcode.UnifyVoid:
                        for (int k = 0; k < ins.I0; k++)
                        {
                            actions.Add(MakeSelfRef(writePos));
                            done = Advance();
                            if (done && k != ins.I0 - 1)
                                throw new WasmCompileException($"unify_void overruns the build at {ins.Pc}");
                        }
                        break;
                    case Opcode.UnifyStructure:
                    {
                        var (_, arity) = FunctorTable.Lookup(ins.I0);
                        int nested = total;
                        StoreConst(nested, _env.FunctorCell(ins.I0));
                        int slotOff = writePos;
                        actions.Add(() => CellStoreDyn(LHeapB, LH, slotOff,
                            () => PushTagged(nested, Tag.Str)));
                        var top = frames[^1];
                        frames[^1] = (top.Resume, top.Remaining - 1);    // no cascade here
                        frames.Add((writePos + 1, arity));
                        writePos = nested + 1;
                        total += arity + 1;
                        break;
                    }
                    case Opcode.UnifyList:
                    {
                        int pair = total;
                        int slotOff = writePos;
                        actions.Add(() => CellStoreDyn(LHeapB, LH, slotOff,
                            () => PushTagged(pair, Tag.Lis)));
                        var top = frames[^1];
                        frames[^1] = (top.Resume, top.Remaining - 1);
                        frames.Add((writePos + 1, 2));
                        writePos = pair;
                        total += 2;
                        break;
                    }
                    default:
                        throw new WasmCompileException($"{ins.Op} inside reserved build at {ins.Pc}");
                }
                i++;
            }

            EmitHeapGuard(first.Pc, total);
            foreach (var a in actions) a();
            Op(new LocalGet(LH)); Op(new Int32Constant(total)); Op(new Int32Add());
            Op(new LocalSet(LH));
            return i;

            Action MakeSelfRef(int off) => () =>
                CellStoreDyn(LHeapB, LH, off, () =>
                {
                    Op(new LocalGet(LH));
                    if (off != 0) { Op(new Int32Constant(off)); Op(new Int32Add()); }
                    Op(new Int64ExtendInt32Unsigned());
                });
        }

        // ---- the general unifier: module function 1 ----
        // (a: i64, b: i64, mailbox: i32) -> i32: 0 fail, 1 ok, 2 deopt.
        // Iterative over a worklist of cell pairs laid above the stack top
        // (nothing pushes frames or CPs while it runs); functor arities come
        // from the host-mirrored table at FunctorTableBase, because the
        // functor table is managed state. Attvars, bigints, rationals and
        // PSTRs deopt: their unification is engine logic. A deopt after
        // partial binding is sound -- everything bound so far was required,
        // is trailed, and re-unifies idempotently when the interpreter
        // re-runs the instruction.

        // ---- term identity: module function K+3 ----
        // (a: i64, b: i64, mailbox: i32) -> i32: 0 different, 1 identical,
        // 2 deopt. The unifier's walk without the binding, and '==' answers
        // with less than unification needs: two distinct cells that are
        // variables are two distinct terms, so the var arms decide instead
        // of binding. BigInts, rationals, PSTRs and foreigns step aside --
        // equal values there can wear different cells, so cell identity is
        // not term identity. A cyclic term is bounded the way the unifier is,
        // by the worklist running into the stack limit.

        // ---- arithmetic expression evaluation: module function K+4 ----
        // (root: i64, mailbox: i32) -> i32: 1 evaluated, 0 declined. The
        // answer goes in the mailbox, because a function cannot write its
        // caller's locals: ArithValue is a sixty-bit integer or the bits of
        // a double, and ArithKind says which.
        //
        // Why it exists: `X is Expr` where Expr arrives in a register is not
        // a leaf. The fused opcodes read one cell and the module could only
        // handle a number, so an expression built at run time -- which is
        // what a constraint solver does all day -- stepped aside. Measured
        // on clp(Z), 198 of 402 deopts were exactly this, every one of them
        // an operand whose tag was Str.
        //
        // Iterative, over two stacks growing toward each other above the
        // stack top: a work stack of things still to do and an operand stack
        // of values already computed. A tree is not bounded by anything the
        // compiler knows, so a recursive walk would be a wasm stack overflow
        // on user data, which is not a failure a Prolog program may cause.
        //
        // It applies exactly the arithmetic the module already applies to
        // leaves, and no more: same operators, same overflow and
        // divide-by-zero checks, same promotion of a mixed pair to float.
        // Everything else declines, and declining is always sound -- the
        // engine then evaluates the whole expression itself, errors and all.

        // ---- the extra trail's unwind: module function K+8 ----
        // (packed: i64, mailbox: i32) -> i32. packed = (TR << 32) | target:
        // the binding trail's top and the extra top a choice point saved.
        // Returns the binding trail's new top with both trails unwound, in
        // UnwindTrails' order, or -1 having touched nothing, when an entry
        // above the target restores managed state rather than a cell.

        private static List<Instruction> BuildUnwindExtraBody()
        {
            const uint P = 0, MB = 1;
            const uint HEAPB = 2, TRB = 3, EXB = 4, TR = 5, TOP = 6, TGT = 7,
                       E = 8, MARK = 9, DA = 10, K = 11;

            var code = new List<Instruction>();
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Entry(uint index, uint into)
            {
                LG(EXB); LG(index); I32(WasmAbi.ExtraTrailEntryBytes); O(new Int32Multiply());
                O(new Int32Add()); LSet(into);
            }
            void Decrement(uint n) { LG(n); I32(1); O(new Int32Subtract()); LSet(n); }

            LG(P); O(new Int32WrapInt64()); LSet(TGT);
            LG(P); O(new Int64Constant(32)); O(new Int64ShiftRightUnsigned());
            O(new Int32WrapInt64()); LSet(TR);
            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.BindingTrailBase, TRB);
            SlotToI32(WasmAbi.ExtraTrailBase, EXB);
            SlotToI32(WasmAbi.ExtraTrailTop, TOP);

            // Pass one: every entry above the target only puts a cell back.
            LG(TOP); LSet(K);
            O(new Block(BlockType.Empty));                  // $ok
            O(new Loop(BlockType.Empty));
            LG(K); LG(TGT); O(new Int32LessThanOrEqualSigned()); O(new BranchIf(1));
            Decrement(K);
            Entry(K, E);
            LG(E); O(new Int32Load8Unsigned { Offset = (uint)WasmAbi.ExtraTrailTypeOffset });
            LSet(DA);
            LG(DA); I32((int)Shumway.Core.TrailType.ValueChange); O(new Int32NotEqual());
            LG(DA); I32((int)Shumway.Core.TrailType.BigIntAlloc); O(new Int32NotEqual());
            O(new Int32And());
            O(new If(BlockType.Empty)); I32(-1); O(new Return()); O(new End());
            O(new Branch(0));
            O(new End());
            O(new End());                                   // $ok

            // Pass two: the binding entries above each extra entry's marker
            // first, then the entry.
            O(new Block(BlockType.Empty));                  // $out
            O(new Loop(BlockType.Empty));
            LG(TOP); LG(TGT); O(new Int32LessThanOrEqualSigned()); O(new BranchIf(1));
            Decrement(TOP);
            Entry(TOP, E);
            LG(E); O(new Int32Load { Offset = (uint)WasmAbi.ExtraTrailMarkerOffset }); LSet(MARK);
            O(new Block(BlockType.Empty));
            O(new Loop(BlockType.Empty));
            LG(TR); LG(MARK); O(new Int32LessThanOrEqualSigned()); O(new BranchIf(1));
            Decrement(TR);
            LG(TRB); LG(TR); I32(2); O(new Int32ShiftLeft()); O(new Int32Add());
            O(new Int32Load()); LSet(DA);
            LG(HEAPB); LG(DA); I32(3); O(new Int32ShiftLeft()); O(new Int32Add());
            LG(DA); O(new Int64ExtendInt32Unsigned());
            O(new Int64Store());
            O(new Branch(0));
            O(new End());
            O(new End());
            LG(E); O(new Int32Load8Unsigned { Offset = (uint)WasmAbi.ExtraTrailTypeOffset });
            I32((int)Shumway.Core.TrailType.ValueChange); O(new Int32Equal());
            O(new If(BlockType.Empty));
            LG(HEAPB);
            LG(E); O(new Int32Load { Offset = (uint)WasmAbi.ExtraTrailHeapIdxOffset });
            I32(3); O(new Int32ShiftLeft()); O(new Int32Add());
            LG(E); O(new Int64Load { Offset = (uint)WasmAbi.ExtraTrailOldValueOffset });
            O(new Int64Store());
            O(new End());
            O(new Branch(0));
            O(new End());
            O(new End());                                   // $out

            LG(MB); LG(TGT); O(new Int64ExtendInt32Signed());
            O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.ExtraTrailTop) });
            LG(TR);
            O(new End());
            return code;
        }

        // ---- ground/1: module function K+5 ----
        // (term: i64, mailbox: i32) -> i32: 1 ground, 0 not, 2 decline.
        //
        // The engine's own walk carries a visited set, because a cyclic term
        // with no variables is ground and a walk without one would not
        // terminate. A module has no set, and it does not need one: the
        // worklist is bounded by the stack limit, so a cycle fills it and
        // the walk declines. That is the same bound the unifier and the
        // comparator run under, and it is why none of the three can be made
        // to spin on user data.
        //
        // A packed string is the one shape it steps aside for: its tail may
        // be an unbound variable reached through a representation only the
        // engine unpacks.

        /// <summary>Whether the ring entry in <paramref name="cell"/> names
        /// a term laid beside the ring: a structure, a list or a float.</summary>
        private void EmitNamesATerm(uint cell)
        {
            Op(new Int32Constant(1));
            Op(new LocalGet(cell));
            Op(new Int64Constant(60));
            Op(new Int64ShiftRightUnsigned());
            Op(new Int32WrapInt64());
            Op(new Int32ShiftLeft());
            Op(new Int32Constant(TermCells));
            Op(new Int32And());
        }

        // A bit a tag whose cell names a block: Str, Lis and Float.
        private const int TermCells = 1 << (int)Tag.Str | 1 << (int)Tag.Lis | 1 << (int)Tag.Float;

        /// <summary>K+10: lays the term a findall solution is in the cells
        /// after the ring and answers the index of its first cell plus one,
        /// or zero for a solution that is the host's: one with an unbound
        /// or attributed variable, a string or a big integer, or with no
        /// room left. The first cell names the term, and every heap index
        /// in the copy counts from the cells' start. The copy is taken a
        /// block at a time behind a scan of the cells already laid, so it
        /// needs no stack; a part two places share is copied twice, and a
        /// term with a cycle runs out of room.</summary>
        private static List<Instruction> BuildSolutionBody()
        {
            const uint ROOT = 0, MB = 1;
            const uint IMG = 2, FREE = 3, SCAN = 4, HEAPB = 5, FTABB = 6, P = 7, N = 8, START = 9,
                       TAG = 10, FROM = 11;
            const uint X = 12, Y = 13;

            var code = new List<Instruction>();
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() => O(new If(BlockType.Empty));
            void OEnd() => O(new End());
            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Ret(int v) { I32(v); O(new Return()); }
            void Addr(uint baseLocal, uint idxLocal)
            {
                LG(baseLocal); LG(idxLocal); I32(3); O(new Int32ShiftLeft()); O(new Int32Add());
            }
            void TagIs(Tag tag) { LG(TAG); I32((int)tag); O(new Int32Equal()); }

            SlotToI32(WasmAbi.FindallRingBase, IMG);
            LG(IMG); I32(WasmAbi.FindallRingEntries * 8); O(new Int32Add()); LSet(IMG);
            SlotToI32(WasmAbi.FindallImageTop, START);
            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            // With the cells full the first one lands on the cell past
            // them, which the area has for it, and its block finds no room.
            LG(START); I32(1); O(new Int32Add()); LSet(FREE);
            Addr(IMG, START); LG(ROOT); O(new Int64Store());
            LG(START); LSet(SCAN);

            O(new Block(BlockType.Empty));
            O(new Loop(BlockType.Empty));
            {
                LG(SCAN); LG(FREE); O(new Int32GreaterThanOrEqualSigned());
                O(new BranchIf(1));
                Addr(IMG, SCAN); O(new Int64Load()); LSet(X);
                // What the cell is bound to, and no variable.
                O(new Block(BlockType.Empty));
                O(new Loop(BlockType.Empty));
                {
                    LG(X); I64(60); O(new Int64ShiftRightUnsigned()); O(new Int32WrapInt64()); LSet(TAG);
                    LG(TAG); O(new BranchIf(1));
                    LG(X); O(new Int32WrapInt64()); LSet(P);
                    Addr(HEAPB, P); O(new Int64Load()); LSet(Y);
                    LG(Y); LG(X); O(new Int64Equal());
                    OIf(); Ret(0); OEnd();
                    LG(Y); LSet(X);
                    O(new Branch(0));
                }
                OEnd(); OEnd();

                // The cells of the block the cell names (N of them, from
                // heap index FROM), and the cell that names their copy.
                I32(0); LSet(N);
                TagIs(Tag.Str);
                OIf();
                {
                    LG(X); O(new Int32WrapInt64()); LSet(FROM);
                    LG(FTABB);
                    Addr(HEAPB, FROM); O(new Int64Load());
                    I64(Cell.PayloadMask); O(new Int64And()); O(new Int32WrapInt64());
                    I32(3); O(new Int32ShiftLeft()); O(new Int32Add());
                    O(new Int64Load()); O(new Int32WrapInt64());
                    I32(1); O(new Int32Add()); LSet(N);
                    I64((long)Tag.Str << Cell.TagShift);
                    LG(FREE); O(new Int64ExtendInt32Unsigned()); O(new Int64Or()); LSet(X);
                }
                O(new Else());
                {
                    TagIs(Tag.Lis);
                    OIf();
                    {
                        LG(X); O(new Int32WrapInt64()); LSet(FROM);
                        I32(2); LSet(N);
                        I64((long)Tag.Lis << Cell.TagShift);
                        LG(FREE); O(new Int64ExtendInt32Unsigned()); O(new Int64Or()); LSet(X);
                    }
                    O(new Else());
                    {
                        TagIs(Tag.Float);
                        OIf();
                        {
                            // The float's other half is one cell, an integer's.
                            LG(X); O(new Int32WrapInt64()); LSet(FROM);
                            I32(1); LSet(N);
                            LG(X); I64(~0xFFFFFFFFL); O(new Int64And());
                            LG(FREE); O(new Int64ExtendInt32Unsigned()); O(new Int64Or()); LSet(X);
                        }
                        O(new Else());
                        {
                            I32(1); LG(TAG); O(new Int32ShiftLeft());
                            I32(1 << (int)Tag.Atom | 1 << (int)Tag.Int | 1 << (int)Tag.Functor);
                            O(new Int32And()); O(new Int32EqualZero());
                            OIf(); Ret(0); OEnd();
                        }
                        OEnd();
                    }
                    OEnd();
                }
                OEnd();

                LG(FREE); LG(N); O(new Int32Add()); I32(WasmAbi.FindallImageCells);
                O(new Int32GreaterThanSigned());
                OIf(); Ret(0); OEnd();
                O(new Block(BlockType.Empty));
                O(new Loop(BlockType.Empty));
                {
                    LG(N); O(new Int32EqualZero()); O(new BranchIf(1));
                    Addr(IMG, FREE);
                    Addr(HEAPB, FROM); O(new Int64Load());
                    O(new Int64Store());
                    LG(FREE); I32(1); O(new Int32Add()); LSet(FREE);
                    LG(FROM); I32(1); O(new Int32Add()); LSet(FROM);
                    LG(N); I32(1); O(new Int32Subtract()); LSet(N);
                    O(new Branch(0));
                }
                OEnd(); OEnd();

                Addr(IMG, SCAN); LG(X); O(new Int64Store());
                LG(SCAN); I32(1); O(new Int32Add()); LSet(SCAN);
                O(new Branch(0));
            }
            OEnd(); OEnd();

            LG(MB); LG(FREE); O(new Int64ExtendInt32Unsigned());
            O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.FindallImageTop) });
            LG(START); I32(1); O(new Int32Add());
            O(new End());
            return code;
        }

        /// <summary>K+11: copies the cells after the ring from the first
        /// argument to their top onto the heap at the second, each heap
        /// index in them moved to where its block lands.</summary>
        private static List<Instruction> BuildSolutionsBackBody()
        {
            const uint FROMA = 0, DESTA = 1, MB = 2;
            const uint IMG = 3, HEAPB = 4, I = 5, D = 6, TOP = 7;
            const uint X = 8, DELTA = 9;

            var code = new List<Instruction>();
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Addr(uint baseLocal, uint idxLocal)
            {
                LG(baseLocal); LG(idxLocal); I32(3); O(new Int32ShiftLeft()); O(new Int32Add());
            }

            SlotToI32(WasmAbi.FindallRingBase, IMG);
            LG(IMG); I32(WasmAbi.FindallRingEntries * 8); O(new Int32Add()); LSet(IMG);
            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FindallImageTop, TOP);
            LG(FROMA); O(new Int32WrapInt64()); LSet(I);
            LG(DESTA); O(new Int32WrapInt64()); LSet(D);
            LG(DESTA); LG(FROMA); O(new Int64Subtract()); LSet(DELTA);
            O(new Block(BlockType.Empty));
            O(new Loop(BlockType.Empty));
            {
                LG(I); LG(TOP); O(new Int32GreaterThanOrEqualSigned());
                O(new BranchIf(1));
                Addr(IMG, I); O(new Int64Load()); LSet(X);
                I32(1);
                LG(X); O(new Int64Constant(60)); O(new Int64ShiftRightUnsigned()); O(new Int32WrapInt64());
                O(new Int32ShiftLeft());
                I32(TermCells); O(new Int32And());
                O(new If(BlockType.Empty));
                LG(X); LG(DELTA); O(new Int64Add()); LSet(X);
                O(new End());
                Addr(HEAPB, D); LG(X); O(new Int64Store());
                LG(I); I32(1); O(new Int32Add()); LSet(I);
                LG(D); I32(1); O(new Int32Add()); LSet(D);
                O(new Branch(0));
            }
            O(new End()); O(new End());
            I32(1);
            O(new End());
            return code;
        }

        private static List<Instruction> BuildGroundBody()
        {
            const uint ROOT = 0, MB = 1;
            const uint HEAPB = 2, FTABB = 3, WL = 4, WLB = 5, WLLIM = 6,
                       T0 = 7, K = 8, T1 = 9;
            const uint C = 10, TMP = 11;

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            void Continue() => O(new Branch((uint)(depth - 1)));

            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Ret(int v) { I32(v); O(new Return()); }
            void HeapLoad(uint idxLocal)
            {
                LG(HEAPB); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load());
            }
            void TagOf(uint cel) { LG(cel); I64(60); O(new Int64ShiftRightUnsigned()); }
            void TagIs(uint cel, long tag) { TagOf(cel); I64(tag); O(new Int64Equal()); }
            void Deref(uint cel, uint home)
            {
                OBlock(); OLoop();
                TagOf(cel); I64(0); O(new Int64NotEqual()); O(new BranchIf(1));
                LG(cel); O(new Int32WrapInt64()); LSet(home);
                HeapLoad(home); LSet(TMP);
                LG(TMP); LG(cel); O(new Int64Equal()); O(new BranchIf(1));
                LG(TMP); LSet(cel); O(new Branch(0));
                OEnd(); OEnd();
            }
            void PushCell(System.Action value)
            {
                LG(WL); I32(8); O(new Int32Add()); LG(WLLIM);
                O(new Int32GreaterThanSigned());
                OIf(); Ret(2); OEnd();
                LG(WL); value(); O(new Int64Store());
                LG(WL); I32(8); O(new Int32Add()); LSet(WL);
            }

            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            SlotToI32(WasmAbi.StackBase, T0);
            LG(T0);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackTop) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLB);
            LG(WLB); LSet(WL);
            LG(T0);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackLimit) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLLIM);

            PushCell(() => LG(ROOT));

            OLoop();
            {
                LG(WL); LG(WLB); O(new Int32Equal());
                OIf(); Ret(1); OEnd();                      // nothing left: ground
                LG(WL); I32(8); O(new Int32Subtract()); LSet(WL);
                LG(WL); O(new Int64Load()); LSet(C);
                Deref(C, T0);

                // An unbound variable is what this predicate is looking for,
                // and an attributed one is unbound too -- which is exactly
                // the case the libraries that call ground/1 hardest make.
                TagOf(C); I64(0); O(new Int64Equal());
                TagIs(C, (long)Tag.AttVar);
                O(new Int32Or());
                OIf(); Ret(0); OEnd();

                // A packed string's tail may be a variable behind a
                // representation only the engine unpacks.
                TagIs(C, (long)Tag.Pstr);
                OIf(); Ret(2); OEnd();

                TagIs(C, (long)Tag.Str);
                OIf();
                {
                    LG(C); O(new Int32WrapInt64()); LSet(T0);
                    HeapLoad(T0); I64(Cell.PayloadMask); O(new Int64And());
                    O(new Int32WrapInt64()); LSet(K);
                    LG(FTABB); LG(K); I32(3); O(new Int32ShiftLeft());
                    O(new Int32Add()); O(new Int64Load());
                    O(new Int32WrapInt64()); LSet(K);       // the arity
                    OBlock(); OLoop();
                    {
                        LG(K); I32(0); O(new Int32LessThanOrEqualSigned());
                        O(new BranchIf(1));
                        PushCell(() =>
                        {
                            // Its own scratch: T0 is the functor cell and
                            // the loop needs it for every argument.
                            LG(T0); LG(K); O(new Int32Add()); LSet(T1);
                            HeapLoad(T1);
                        });
                        LG(K); I32(1); O(new Int32Subtract()); LSet(K);
                        O(new Branch(0));
                    }
                    OEnd(); OEnd();
                    Continue();
                }
                OEnd();

                TagIs(C, (long)Tag.Lis);
                OIf();
                {
                    LG(C); O(new Int32WrapInt64()); LSet(T0);
                    PushCell(() => HeapLoad(T0));
                    LG(T0); I32(1); O(new Int32Add()); LSet(T0);
                    PushCell(() => HeapLoad(T0));
                    Continue();
                }
                OEnd();

                // Everything else is a constant: an atom, a number of any
                // width, a foreign handle. None of them holds a variable.
                Continue();
            }
            OEnd();
            I32(1);
            O(new End());
            return code;
        }

        /// <summary>acyclic_term/1 as a module function: (root cell, mailbox)
        /// -> 0 cyclic, 1 acyclic, 2 declined. A depth-first walk over a
        /// worklist above the stack top, like ground's; what makes it a
        /// cycle check is a close entry pushed under every compound's
        /// arguments, tagged as no term cell is (Functor) and carrying the
        /// compound's address. The entries still pending are exactly the
        /// compounds on the current path, so a compound is cyclic when the
        /// pending entries name its address, and a shared subterm reached
        /// again on another path is not. Declines on a packed string, whose
        /// tail only the engine unpacks, and when the worklist would cross
        /// the stack limit.</summary>
        private static List<Instruction> BuildAcyclicBody()
        {
            const uint ROOT = 0, MB = 1;
            const uint HEAPB = 2, FTABB = 3, WL = 4, WLB = 5, WLLIM = 6,
                       T0 = 7, K = 8, T1 = 9, P = 10;
            const uint C = 11, TMP = 12, S = 13;

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            void Continue() => O(new Branch((uint)(depth - 1)));

            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Ret(int v) { I32(v); O(new Return()); }
            void HeapLoad(uint idxLocal)
            {
                LG(HEAPB); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load());
            }
            void TagOf(uint cel) { LG(cel); I64(60); O(new Int64ShiftRightUnsigned()); }
            void TagIs(uint cel, long tag) { TagOf(cel); I64(tag); O(new Int64Equal()); }
            void Deref(uint cel, uint home)
            {
                OBlock(); OLoop();
                TagOf(cel); I64(0); O(new Int64NotEqual()); O(new BranchIf(1));
                LG(cel); O(new Int32WrapInt64()); LSet(home);
                HeapLoad(home); LSet(TMP);
                LG(TMP); LG(cel); O(new Int64Equal()); O(new BranchIf(1));
                LG(TMP); LSet(cel); O(new Branch(0));
                OEnd(); OEnd();
            }
            void PushCell(System.Action value)
            {
                LG(WL); I32(8); O(new Int32Add()); LG(WLLIM);
                O(new Int32GreaterThanSigned());
                OIf(); Ret(2); OEnd();
                LG(WL); value(); O(new Int64Store());
                LG(WL); I32(8); O(new Int32Add()); LSet(WL);
            }
            // The compound at T0 is on the current path when a pending
            // close entry carries its address: cyclic.
            void FailIfOnPath()
            {
                LG(WL); LSet(P);
                OBlock(); OLoop();
                LG(P); LG(WLB); O(new Int32Equal()); O(new BranchIf(1));
                LG(P); I32(8); O(new Int32Subtract()); LSet(P);
                LG(P); O(new Int64Load()); LSet(S);
                TagIs(S, (long)Tag.Functor);
                LG(S); O(new Int32WrapInt64()); LG(T0); O(new Int32Equal());
                O(new Int32And());
                OIf(); Ret(0); OEnd();
                O(new Branch(0));
                OEnd(); OEnd();
            }
            void PushClose()
            {
                PushCell(() =>
                {
                    LG(T0); O(new Int64ExtendInt32Unsigned());
                    I64((long)Tag.Functor << Cell.TagShift); O(new Int64Or());
                });
            }

            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            SlotToI32(WasmAbi.StackBase, T0);
            LG(T0);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackTop) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLB);
            LG(WLB); LSet(WL);
            LG(T0);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackLimit) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLLIM);

            PushCell(() => LG(ROOT));

            OLoop();
            {
                LG(WL); LG(WLB); O(new Int32Equal());
                OIf(); Ret(1); OEnd();                      // nothing left: acyclic
                LG(WL); I32(8); O(new Int32Subtract()); LSet(WL);
                LG(WL); O(new Int64Load()); LSet(C);

                // A close entry: its compound's arguments are all walked, so
                // it leaves the path.
                TagIs(C, (long)Tag.Functor);
                OIf(); Continue(); OEnd();

                Deref(C, T0);

                // A packed string's tail may be a variable behind a
                // representation only the engine unpacks.
                TagIs(C, (long)Tag.Pstr);
                OIf(); Ret(2); OEnd();

                TagIs(C, (long)Tag.Str);
                OIf();
                {
                    LG(C); O(new Int32WrapInt64()); LSet(T0);
                    FailIfOnPath();
                    HeapLoad(T0); I64(Cell.PayloadMask); O(new Int64And());
                    O(new Int32WrapInt64()); LSet(K);
                    LG(FTABB); LG(K); I32(3); O(new Int32ShiftLeft());
                    O(new Int32Add()); O(new Int64Load());
                    O(new Int32WrapInt64()); LSet(K);       // the arity
                    PushClose();
                    OBlock(); OLoop();
                    {
                        LG(K); I32(0); O(new Int32LessThanOrEqualSigned());
                        O(new BranchIf(1));
                        PushCell(() =>
                        {
                            LG(T0); LG(K); O(new Int32Add()); LSet(T1);
                            HeapLoad(T1);
                        });
                        LG(K); I32(1); O(new Int32Subtract()); LSet(K);
                        O(new Branch(0));
                    }
                    OEnd(); OEnd();
                    Continue();
                }
                OEnd();

                TagIs(C, (long)Tag.Lis);
                OIf();
                {
                    LG(C); O(new Int32WrapInt64()); LSet(T0);
                    FailIfOnPath();
                    PushClose();
                    PushCell(() => HeapLoad(T0));
                    LG(T0); I32(1); O(new Int32Add()); LSet(T1);
                    PushCell(() => HeapLoad(T1));
                    Continue();
                }
                OEnd();

                // A variable, attributed or not, and every constant: nothing
                // below it.
                Continue();
            }
            OEnd();
            I32(1);
            O(new End());
            return code;
        }

        /// <summary>The standard order of two terms, walked by the module:
        /// 0 equal, 1 the first is smaller, 2 greater, 3 a pair the host
        /// orders. Variables by address, integers by value, compounds by
        /// arity, then functor, then arguments left to right, over a
        /// worklist above the stack top. Two different atoms (ordered by
        /// name), a float, a bigint, a rational and a packed string on
        /// either side are the host's. A pair of cyclic terms never ends
        /// here, so a step budget hands it to the host's cycle check.
        /// </summary>
        private static List<Instruction> BuildCompareBody()
        {
            const uint PA = 0, PB = 1, MB = 2;
            const uint HEAPB = 3, FTABB = 4, WL = 5, WLBASE = 6, WLLIM = 7,
                       DA = 8, DB = 9, K = 10, KA = 11, KB = 12, STEPS = 13;
            const uint CA = 14, CB = 15, C1 = 16, FA = 17, FB = 18;
            const int StepBudget = 1 << 18;

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OElse() => O(new Else());
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            void Continue() => O(new Branch((uint)(depth - 1)));

            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Ret(int v) { I32(v); O(new Return()); }
            void HeapLoad(uint idxLocal)
            {
                LG(HEAPB); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load());
            }
            void TagOf(uint cel) { LG(cel); I64(60); O(new Int64ShiftRightUnsigned()); }
            void TagIs(uint cel, long tag) { TagOf(cel); I64(tag); O(new Int64Equal()); }
            void Deref(uint cel, uint home)
            {
                OBlock(); OLoop();
                TagOf(cel); I64(0); O(new Int64NotEqual()); O(new BranchIf(1));
                LG(cel); O(new Int32WrapInt64()); LSet(home);
                HeapLoad(home); LSet(C1);
                LG(C1); LG(cel); O(new Int64Equal()); O(new BranchIf(1));
                LG(C1); LSet(cel); O(new Branch(0));
                OEnd(); OEnd();
            }
            // The order class of a cell, or 4 for a tag no term carries.
            void OrderOf(uint cel, uint outLocal)
            {
                I32(4); LSet(outLocal);
                TagIs(cel, 0); TagIs(cel, (long)Tag.AttVar); O(new Int32Or());
                OIf(); I32(0); LSet(outLocal); OEnd();
                TagIs(cel, (long)Tag.Int); TagIs(cel, (long)Tag.Float); O(new Int32Or());
                TagIs(cel, (long)Tag.BigInt); O(new Int32Or());
                TagIs(cel, (long)Tag.Rational); O(new Int32Or());
                OIf(); I32(1); LSet(outLocal); OEnd();
                TagIs(cel, (long)Tag.Atom);
                OIf(); I32(2); LSet(outLocal); OEnd();
                TagIs(cel, (long)Tag.Str); TagIs(cel, (long)Tag.Lis); O(new Int32Or());
                TagIs(cel, (long)Tag.Pstr); O(new Int32Or());
                OIf(); I32(3); LSet(outLocal); OEnd();
            }
            // 1 when a < b, else 2: the callers know the two differ.
            void RetLess(uint a, uint b)
            {
                LG(a); LG(b); O(new Int32LessThanSigned());
                OIf(); Ret(1); OEnd();
                Ret(2);
            }
            // A pair of cells onto the worklist; popped last in, first out.
            void PushPair(System.Action a, System.Action b)
            {
                LG(WL); I32(16); O(new Int32Add()); LG(WLLIM); O(new Int32GreaterThanSigned());
                OIf(); Ret(3); OEnd();
                LG(WL); a(); O(new Int64Store());
                LG(WL); b(); O(new Int64Store { Offset = 8 });
                LG(WL); I32(16); O(new Int32Add()); LSet(WL);
            }
            // heap[idx + plus] as a REF cell to that slot: the worklist
            // holds references, and the deref above follows them.
            System.Action RefTo(uint idxLocal, uint plusLocal, int plus) => () =>
            {
                LG(idxLocal);
                if (plusLocal != uint.MaxValue) { LG(plusLocal); O(new Int32Add()); }
                if (plus != 0) { I32(plus); O(new Int32Add()); }
                O(new Int64ExtendInt32Unsigned());
            };
            void Arity(uint functorLocal, uint outLocal)
            {
                LG(FTABB);
                LG(functorLocal); I64(Cell.PayloadMask); O(new Int64And());
                O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load());
                O(new Int32WrapInt64()); LSet(outLocal);
            }
            void Signed(uint cel)
            {
                LG(cel); I64(4); O(new Int64ShiftLeft()); I64(4); O(new Int64ShiftRightSigned());
            }

            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            SlotToI32(WasmAbi.StackBase, DA);
            LG(DA);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackTop) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLBASE);
            LG(DA);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackLimit) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLLIM);
            LG(WLBASE); LSet(WL);
            I32(0); LSet(STEPS);
            PushPair(() => LG(PA), () => LG(PB));

            OLoop();
            {
                LG(WL); LG(WLBASE); O(new Int32Equal());
                OIf(); Ret(0); OEnd();                      // every pair agreed: equal
                LG(WL); I32(16); O(new Int32Subtract()); LSet(WL);
                LG(WL); O(new Int64Load()); LSet(CA);
                LG(WL); O(new Int64Load { Offset = 8 }); LSet(CB);
                LG(STEPS); I32(1); O(new Int32Add()); LSet(STEPS);
                LG(STEPS); I32(StepBudget); O(new Int32GreaterThanSigned());
                OIf(); Ret(3); OEnd();
                Deref(CA, DA);
                Deref(CB, DB);

                // The same cell is the same term.
                LG(CA); LG(CB); O(new Int64Equal());
                OIf(); Continue(); OEnd();

                OrderOf(CA, KA);
                OrderOf(CB, KB);
                LG(KA); I32(4); O(new Int32Equal());
                LG(KB); I32(4); O(new Int32Equal());
                O(new Int32Or());
                OIf(); Ret(3); OEnd();
                LG(KA); LG(KB); O(new Int32NotEqual());
                OIf(); RetLess(KA, KB); OEnd();

                // Variables: by address. An ATTVAR cell's address is its
                // payload, the home it stands for.
                LG(KA); I32(0); O(new Int32Equal());
                OIf();
                {
                    TagIs(CA, (long)Tag.AttVar);
                    OIf(); LG(CA); O(new Int32WrapInt64()); LSet(DA); OEnd();
                    TagIs(CB, (long)Tag.AttVar);
                    OIf(); LG(CB); O(new Int32WrapInt64()); LSet(DB); OEnd();
                    LG(DA); LG(DB); O(new Int32Equal());
                    OIf(); Continue(); OEnd();
                    RetLess(DA, DB);
                }
                OEnd();

                // Numbers: two integers by value; a float, a bigint or a
                // rational on either side is the host's.
                LG(KA); I32(1); O(new Int32Equal());
                OIf();
                {
                    TagIs(CA, (long)Tag.Int); TagIs(CB, (long)Tag.Int); O(new Int32And());
                    O(new Int32EqualZero());
                    OIf(); Ret(3); OEnd();
                    Signed(CA); Signed(CB); O(new Int64Equal());
                    OIf(); Continue(); OEnd();
                    Signed(CA); Signed(CB); O(new Int64LessThanSigned());
                    OIf(); Ret(1); OEnd();
                    Ret(2);
                }
                OEnd();

                // Two different atoms: by name, the host's.
                LG(KA); I32(2); O(new Int32Equal());
                OIf(); Ret(3); OEnd();

                // Compounds. A packed string is a list the engine unpacks.
                TagIs(CA, (long)Tag.Pstr); TagIs(CB, (long)Tag.Pstr); O(new Int32Or());
                OIf(); Ret(3); OEnd();
                // The arity first: a list is '.'/2, a structure's is in
                // the functor table's mirror.
                TagIs(CA, (long)Tag.Lis);
                OIf(); I32(2); LSet(KA);
                OElse();
                LG(CA); O(new Int32WrapInt64()); LSet(DA);
                HeapLoad(DA); LSet(FA);
                Arity(FA, KA);
                OEnd();
                TagIs(CB, (long)Tag.Lis);
                OIf(); I32(2); LSet(KB);
                OElse();
                LG(CB); O(new Int32WrapInt64()); LSet(DB);
                HeapLoad(DB); LSet(FB);
                Arity(FB, KB);
                OEnd();
                LG(KA); LG(KB); O(new Int32NotEqual());
                OIf(); RetLess(KA, KB); OEnd();
                // Two lists: the tail first, so the head is compared first.
                TagIs(CA, (long)Tag.Lis); TagIs(CB, (long)Tag.Lis); O(new Int32And());
                OIf();
                {
                    LG(CA); O(new Int32WrapInt64()); LSet(DA);
                    LG(CB); O(new Int32WrapInt64()); LSet(DB);
                    PushPair(RefTo(DA, uint.MaxValue, 1), RefTo(DB, uint.MaxValue, 1));
                    PushPair(RefTo(DA, uint.MaxValue, 0), RefTo(DB, uint.MaxValue, 0));
                    Continue();
                }
                OEnd();
                // A list against a structure of arity 2, or two structures
                // of different functors: the names order them, the host's.
                TagIs(CA, (long)Tag.Str); TagIs(CB, (long)Tag.Str); O(new Int32And());
                O(new Int32EqualZero());
                OIf(); Ret(3); OEnd();
                LG(FA); LG(FB); O(new Int64NotEqual());
                OIf(); Ret(3); OEnd();
                // The same functor: the arguments, the first on top.
                LG(KA); LSet(K);
                OBlock(); OLoop();
                {
                    LG(K); I32(0); O(new Int32LessThanOrEqualSigned());
                    O(new BranchIf(1));
                    PushPair(RefTo(DA, K, 0), RefTo(DB, K, 0));
                    LG(K); I32(1); O(new Int32Subtract()); LSet(K);
                    O(new Branch(0));
                }
                OEnd(); OEnd();
                Continue();
            }
            OEnd();
            I32(0);                      // unreachable fallthrough
            O(new End());
            return code;
        }

        private static List<Instruction> BuildArithBody()
        {
            const uint ROOT = 0, MB = 1;
            const uint HEAPB = 2, ATAB = 3, ATLEN = 4, WL = 5, WLB = 6,
                       OL = 7, T0 = 8, T1 = 9, KA = 10, KB = 11, TAG = 12;
            const uint C = 13, VA = 14, VB = 15, TMP = 16;
            const uint FA = 17, FB = 18;   // f64: the promoted pair

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OIfT(BlockType t) { O(new If(t)); depth++; }
            void OElse() => O(new Else());
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            void Continue() => O(new Branch((uint)(depth - 1)));

            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }
            void Decline() { I32(0); O(new Return()); }
            void HeapLoad(uint idxLocal)
            {
                LG(HEAPB); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load());
            }
            void TagOf(uint cel) { LG(cel); I64(60); O(new Int64ShiftRightUnsigned()); }
            void TagIs(uint cel, long tag) { TagOf(cel); I64(tag); O(new Int64Equal()); }
            void Deref(uint cel, uint home)
            {
                OBlock(); OLoop();
                TagOf(cel); I64(0); O(new Int64NotEqual()); O(new BranchIf(1));
                LG(cel); O(new Int32WrapInt64()); LSet(home);
                HeapLoad(home); LSet(TMP);
                LG(TMP); LG(cel); O(new Int64Equal()); O(new BranchIf(1));
                LG(TMP); LSet(cel); O(new Branch(0));
                OEnd(); OEnd();
            }
            // Room for one more entry on each stack, which grow toward each
            // other: the work stack up from the bottom, the operand stack
            // down from the top.
            void NeedRoom()
            {
                LG(WL); I32(16); O(new Int32Add());
                LG(OL); I32(16); O(new Int32Subtract());
                O(new Int32GreaterThanSigned());
                OIf(); Decline(); OEnd();
            }
            void PushWork(int tag, System.Action payload)
            {
                LG(WL); payload(); O(new Int64Store());
                LG(WL); I32(tag); O(new Int32Store { Offset = 8 });
                LG(WL); I32(16); O(new Int32Add()); LSet(WL);
            }
            void PushOperand(uint valLocal, uint kindLocal)
            {
                LG(OL); I32(16); O(new Int32Subtract()); LSet(OL);
                LG(OL); LG(valLocal); O(new Int64Store());
                LG(OL); LG(kindLocal); O(new Int32Store { Offset = 8 });
            }
            void PopOperand(uint valLocal, uint kindLocal)
            {
                LG(OL); O(new Int64Load()); LSet(valLocal);
                LG(OL); O(new Int32Load { Offset = 8 }); LSet(kindLocal);
                LG(OL); I32(16); O(new Int32Add()); LSet(OL);
            }
            // A float cell is a tag nibble and a heap cell holding the rest.
            void FloatBitsOf(uint cel, uint outLocal)
            {
                LG(cel); I64(56); O(new Int64ShiftRightUnsigned());
                I64(0xF); O(new Int64And());
                I64(60); O(new Int64ShiftLeft());
                LG(cel); O(new Int32WrapInt64()); LSet(T0);
                HeapLoad(T0); I64(Cell.PayloadMask); O(new Int64And());
                O(new Int64Or()); LSet(outLocal);
            }
            void AsF64(uint valLocal, uint kindLocal)
            {
                LG(kindLocal); I32(1); O(new Int32Equal());
                OIfT(BlockType.Float64);
                LG(valLocal); O(new Float64ReinterpretInt64());
                OElse();
                LG(valLocal); O(new Float64ConvertInt64Signed());
                OEnd();
            }
            void FitsOrDecline(uint local)
            {
                LG(local); I64(Cell.MinInt60); O(new Int64LessThanSigned());
                LG(local); I64(Cell.MaxInt60); O(new Int64GreaterThanSigned());
                O(new Int32Or());
                OIf(); Decline(); OEnd();
            }

            // ---- prologue ----
            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.ArithTableBase, ATAB);
            SlotToI32(WasmAbi.ArithTableLength, ATLEN);
            LG(ATAB); O(new Int32EqualZero());
            OIf(); Decline(); OEnd();

            SlotToI32(WasmAbi.StackBase, T0);
            LG(T0);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackTop) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLB);
            LG(WLB); LSet(WL);
            LG(T0);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackLimit) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(OL);

            NeedRoom();
            PushWork(0, () => LG(ROOT));

            // ---- the walk ----
            OLoop();
            {
                LG(WL); LG(WLB); O(new Int32Equal());
                OIf();
                {
                    // Done: one value is left, and it is the answer.
                    PopOperand(VA, KA);
                    LG(MB); LG(VA);
                    O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.ArithValue) });
                    LG(MB); LG(KA); O(new Int64ExtendInt32Unsigned());
                    O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.ArithKind) });
                    I32(1); O(new Return());
                }
                OEnd();

                LG(WL); I32(16); O(new Int32Subtract()); LSet(WL);
                LG(WL); O(new Int64Load()); LSet(C);
                LG(WL); O(new Int32Load { Offset = 8 }); LSet(TAG);

                // ---- an operand to evaluate ----
                LG(TAG); I32(0); O(new Int32Equal());
                OIf();
                {
                    Deref(C, T0);

                    TagIs(C, (long)Tag.Int);
                    OIf();
                    {
                        LG(C); I64(4); O(new Int64ShiftLeft());
                        I64(4); O(new Int64ShiftRightSigned()); LSet(VA);
                        I32(0); LSet(KA);
                        NeedRoom();
                        PushOperand(VA, KA);
                        Continue();
                    }
                    OEnd();

                    TagIs(C, (long)Tag.Float);
                    OIf();
                    {
                        FloatBitsOf(C, VA);
                        I32(1); LSet(KA);
                        NeedRoom();
                        PushOperand(VA, KA);
                        Continue();
                    }
                    OEnd();

                    // A compound: the table says whether it is arithmetic at
                    // all, and with what. An id past the table is not a
                    // question this can answer.
                    TagIs(C, (long)Tag.Str);
                    O(new Int32EqualZero());
                    OIf(); Decline(); OEnd();

                    LG(C); O(new Int32WrapInt64()); LSet(T0);
                    HeapLoad(T0); I64(Cell.PayloadMask); O(new Int64And());
                    O(new Int32WrapInt64()); LSet(T1);           // the functor
                    LG(T1); LG(ATLEN); O(new Int32GreaterThanOrEqualUnsigned());
                    OIf(); Decline(); OEnd();
                    LG(ATAB); LG(T1); I32(2); O(new Int32ShiftLeft());
                    O(new Int32Add()); O(new Int32Load()); LSet(T1);   // the row
                    LG(T1); O(new Int32EqualZero());
                    OIf(); Decline(); OEnd();

                    // Pushed so the arguments come off first and the
                    // operator last, which is what makes the operand stack
                    // hold (a, b) when the operator runs.
                    LG(T1); I32(8); O(new Int32ShiftRightUnsigned());
                    I32(2); O(new Int32Equal());
                    OIf();
                    {
                        NeedRoom();
                        PushWork(1, () =>
                        {
                            LG(T1); I32(0xFF); O(new Int32And());
                            O(new Int64ExtendInt32Unsigned());
                        });
                        NeedRoom();
                        PushWork(0, () =>
                        {
                            LG(T0); I32(2); O(new Int32Add()); LSet(T0);
                            HeapLoad(T0);
                            LG(T0); I32(2); O(new Int32Subtract()); LSet(T0);
                        });
                        NeedRoom();
                        PushWork(0, () =>
                        {
                            LG(T0); I32(1); O(new Int32Add()); LSet(T0);
                            HeapLoad(T0);
                        });
                        Continue();
                    }
                    OEnd();

                    NeedRoom();
                    PushWork(2, () =>
                    {
                        LG(T1); I32(0xFF); O(new Int32And());
                        O(new Int64ExtendInt32Unsigned());
                    });
                    NeedRoom();
                    PushWork(0, () =>
                    {
                        LG(T0); I32(1); O(new Int32Add()); LSet(T0);
                        HeapLoad(T0);
                    });
                    Continue();
                }
                OEnd();

                // ---- an operator to apply ----
                LG(TAG); I32(1); O(new Int32Equal());
                OIf();
                {
                    PopOperand(VB, KB);
                    PopOperand(VA, KA);
                    LG(C); O(new Int32WrapInt64()); LSet(T0);    // the op

                    LG(KA); LG(KB); O(new Int32Or());
                    OIf();
                    {
                        // Mixed or float: the four the module does on
                        // doubles. A zero divisor and a result that
                        // overflows are the engine's, not an infinity.
                        LG(T0); I32(3); O(new Int32Equal());
                        OIf();
                        {
                            AsF64(VB, KB);
                            O(new Float64Constant(0.0));
                            O(new Float64Equal());
                            OIf(); Decline(); OEnd();
                        }
                        OEnd();
                        LG(T0); I32(4); O(new Int32LessThanSigned());
                        O(new Int32EqualZero());
                        OIf(); Decline(); OEnd();
                        AsF64(VA, KA); LSet(FA);
                        AsF64(VB, KB); LSet(FB);
                        LG(T0); I32(0); O(new Int32Equal());
                        OIfT(BlockType.Float64);
                        LG(FA); LG(FB); O(new Float64Add());
                        OElse();
                        LG(T0); I32(1); O(new Int32Equal());
                        OIfT(BlockType.Float64);
                        LG(FA); LG(FB); O(new Float64Subtract());
                        OElse();
                        LG(T0); I32(2); O(new Int32Equal());
                        OIfT(BlockType.Float64);
                        LG(FA); LG(FB); O(new Float64Multiply());
                        OElse();
                        LG(FA); LG(FB); O(new Float64Divide());
                        OEnd(); OEnd(); OEnd();
                        LSet(FA);
                        LG(FA); O(new Float64Absolute());
                        O(new Float64Constant(double.PositiveInfinity));
                        O(new Float64LessThan()); O(new Int32EqualZero());
                        OIf(); Decline(); OEnd();
                        LG(FA); O(new Int64ReinterpretFloat64()); LSet(VA);
                        I32(1); LSet(KA);
                    }
                    OElse();
                    {
                        EmitArithIntBin(O, LG, LSet, I32, I64, OIf, OElse, OEnd,
                                        OIfT, Decline, FitsOrDecline, T0, VA, VB, TMP);
                        I32(0); LSet(KA);
                    }
                    OEnd();
                    NeedRoom();
                    PushOperand(VA, KA);
                    Continue();
                }
                OEnd();

                // ---- a unary operator ----
                PopOperand(VA, KA);
                LG(C); O(new Int32WrapInt64()); LSet(T0);
                LG(KA); I32(1); O(new Int32Equal());
                OIf();
                {
                    // Neg, Pos, Abs on a double. Everything else declines.
                    LG(T0); I32(2); O(new Int32GreaterThanSigned());
                    OIf(); Decline(); OEnd();
                    LG(T0); I32(0); O(new Int32Equal());
                    OIf();
                    {
                        LG(VA); O(new Float64ReinterpretInt64());
                        O(new Float64Negate());
                        O(new Int64ReinterpretFloat64()); LSet(VA);
                    }
                    OEnd();
                    LG(T0); I32(2); O(new Int32Equal());
                    OIf();
                    {
                        LG(VA); O(new Float64ReinterpretInt64());
                        O(new Float64Absolute());
                        O(new Int64ReinterpretFloat64()); LSet(VA);
                    }
                    OEnd();
                }
                OElse();
                {
                    // Neg, Pos, Abs, Sign on the integer lane.
                    LG(T0); I32(3); O(new Int32GreaterThanSigned());
                    OIf(); Decline(); OEnd();
                    LG(T0); I32(0); O(new Int32Equal());
                    OIf();
                    {
                        I64(0); LG(VA); O(new Int64Subtract()); LSet(VA);
                        FitsOrDecline(VA);
                    }
                    OEnd();
                    LG(T0); I32(2); O(new Int32Equal());
                    OIf();
                    {
                        LG(VA); I64(0); O(new Int64LessThanSigned());
                        OIfT(BlockType.Int64);
                        I64(0); LG(VA); O(new Int64Subtract());
                        OElse();
                        LG(VA);
                        OEnd();
                        LSet(VA);
                        FitsOrDecline(VA);
                    }
                    OEnd();
                    LG(T0); I32(3); O(new Int32Equal());
                    OIf();
                    {
                        LG(VA); I64(0); O(new Int64GreaterThanSigned());
                        O(new Int64ExtendInt32Signed());
                        LG(VA); I64(0); O(new Int64LessThanSigned());
                        O(new Int64ExtendInt32Signed());
                        O(new Int64Subtract()); LSet(VA);
                    }
                    OEnd();
                }
                OEnd();
                NeedRoom();
                PushOperand(VA, KA);
                Continue();
            }
            OEnd();
            I32(0);                      // unreachable fallthrough
            O(new End());
            return code;
        }

        /// <summary>The integer half of a binary operator, inside the
        /// evaluator. Same operators and same checks as the leaf form:
        /// nothing here is arithmetic the module did not already do.
        /// </summary>
        private static void EmitArithIntBin(
            System.Action<Instruction> O, System.Action<uint> LG,
            System.Action<uint> LSet, System.Action<int> I32,
            System.Action<long> I64, System.Action OIf, System.Action OElse,
            System.Action OEnd, System.Action<BlockType> OIfT,
            System.Action Decline, System.Action<uint> FitsOrDecline,
            uint opLocal, uint a, uint b, uint tmp)
        {
            void IsOp(int code) { LG(opLocal); I32(code); O(new Int32Equal()); }

            IsOp(0);                                        // Add
            OIf();
            LG(a); LG(b); O(new Int64Add()); LSet(a);
            FitsOrDecline(a);
            OEnd();

            IsOp(1);                                        // Sub
            OIf();
            LG(a); LG(b); O(new Int64Subtract()); LSet(a);
            FitsOrDecline(a);
            OEnd();

            IsOp(2);                                        // Mul
            OIf();
            {
                LG(a); LG(b); O(new Int64Multiply()); LSet(tmp);
                // The 64-bit overflow probe before the 60-bit fit, exactly as
                // the leaf form does it: a product that wrapped can land back
                // inside sixty bits, and the fit check alone would pass it.
                LG(a); I64(0); O(new Int64NotEqual());
                LG(a); I64(-1); O(new Int64NotEqual());
                O(new Int32And());
                OIf();
                {
                    LG(tmp); LG(a); O(new Int64DivideSigned());
                    LG(b); O(new Int64NotEqual());
                    OIf(); Decline(); OEnd();
                }
                OEnd();
                LG(tmp); LSet(a);
                FitsOrDecline(a);
            }
            OEnd();

            IsOp(4);                                        // IntDiv
            OIf();
            {
                LG(b); I64(0); O(new Int64Equal());
                OIf(); Decline(); OEnd();
                LG(a); LG(b); O(new Int64DivideSigned()); LSet(a);
            }
            OEnd();

            IsOp(5);                                        // Mod
            OIf();
            {
                LG(b); I64(0); O(new Int64Equal());
                OIf(); Decline(); OEnd();
                LG(a); LG(b); O(new Int64RemainderSigned()); LSet(a);
                LG(a); I64(0); O(new Int64NotEqual());
                LG(a); LG(b); O(new Int64ExclusiveOr());
                I64(0); O(new Int64LessThanSigned());
                O(new Int32And());
                OIf();
                LG(a); LG(b); O(new Int64Add()); LSet(a);
                OEnd();
            }
            OEnd();

            IsOp(7);                                        // Min
            OIf();
            LG(a); LG(b); LG(a); LG(b); O(new Int64LessThanOrEqualSigned());
            O(new Select()); LSet(a);
            OEnd();

            IsOp(8);                                        // Max
            OIf();
            LG(a); LG(b); LG(a); LG(b); O(new Int64GreaterThanOrEqualSigned());
            O(new Select()); LSet(a);
            OEnd();

            // Anything outside that set is the engine's.
            LG(opLocal); I32(0); O(new Int32Equal());
            LG(opLocal); I32(1); O(new Int32Equal()); O(new Int32Or());
            LG(opLocal); I32(2); O(new Int32Equal()); O(new Int32Or());
            LG(opLocal); I32(4); O(new Int32Equal()); O(new Int32Or());
            LG(opLocal); I32(5); O(new Int32Equal()); O(new Int32Or());
            LG(opLocal); I32(7); O(new Int32Equal()); O(new Int32Or());
            LG(opLocal); I32(8); O(new Int32Equal()); O(new Int32Or());
            O(new Int32EqualZero());
            OIf(); Decline(); OEnd();
        }

        private static List<Instruction> BuildIdentityBody()
        {
            const uint PA = 0, PB = 1, MB = 2;
            const uint HEAPB = 3, FTABB = 5,
                       WL = 9, WLBASE = 10, WLLIM = 11,
                       DA = 12, DB = 13, K = 14;
            const uint CA = 15, CB = 16, C1 = 17, FA = 18;

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            void Continue() => O(new Branch((uint)(depth - 1)));

            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }

            // Nothing was bound and nothing trailed, so a verdict is the
            // whole answer: there is no scalar to hand back.
            void Ret(int verdict) { I32(verdict); O(new Return()); }

            void HeapLoad(uint idxLocal)
            {
                LG(HEAPB); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load());
            }
            void TagIs(uint cel, long tag)
            {
                LG(cel); I64(60); O(new Int64ShiftRightUnsigned());
                I64(tag); O(new Int64Equal());
            }
            void Deref(uint cel, uint home)
            {
                OBlock(); OLoop();
                LG(cel); I64(60); O(new Int64ShiftRightUnsigned());
                I64(0); O(new Int64NotEqual()); O(new BranchIf(1));
                LG(cel); O(new Int32WrapInt64()); LSet(home);
                HeapLoad(home); LSet(C1);
                LG(C1); LG(cel); O(new Int64Equal()); O(new BranchIf(1));
                LG(C1); LSet(cel); O(new Branch(0));
                OEnd(); OEnd();
            }
            void PushPairSlot(uint idxLocal, int plus, uint atOffset)
            {
                LG(WL);
                LG(idxLocal);
                if (plus != 0) { I32(plus); O(new Int32Add()); }
                O(new Int64ExtendInt32Unsigned());
                O(new Int64Store { Offset = atOffset });
            }

            // ---- prologue ----
            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            SlotToI32(WasmAbi.StackBase, DA);            // scratch
            LG(DA);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackTop) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLBASE);
            LG(DA);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackLimit) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLLIM);
            LG(WLBASE); LSet(WL);
            LG(WL); I32(16); O(new Int32Add()); LG(WLLIM);
            O(new Int32GreaterThanSigned());
            OIf(); Ret(2); OEnd();
            LG(WL); LG(PA); O(new Int64Store());
            LG(WL); LG(PB); O(new Int64Store { Offset = 8 });
            LG(WL); I32(16); O(new Int32Add()); LSet(WL);

            // ---- main loop ----
            OLoop();
            {
                LG(WL); LG(WLBASE); O(new Int32Equal());
                OIf(); Ret(1); OEnd();
                LG(WL); I32(16); O(new Int32Subtract()); LSet(WL);
                LG(WL); O(new Int64Load()); LSet(CA);
                LG(WL); O(new Int64Load { Offset = 8 }); LSet(CB);
                Deref(CA, DA);
                Deref(CB, DB);

                // The same cell is the same term, whatever its tag, and for
                // a variable it is the only way to be identical.
                LG(CA); LG(CB); O(new Int64Equal());
                OIf(); Continue(); OEnd();

                // A PSTR on either side is the engine's, and the reason is
                // ADR-047: a packed string is a list, so a PSTR cell and a
                // LIS cell can be the same term wearing different tags. The
                // tag rule below would call them different.
                TagIs(CA, (long)Tag.Pstr); TagIs(CB, (long)Tag.Pstr);
                O(new Int32Or());
                OIf(); Ret(2); OEnd();

                // Different cells, different tags: different terms.
                LG(CA); I64(60); O(new Int64ShiftRightUnsigned());
                LG(CB); I64(60); O(new Int64ShiftRightUnsigned());
                O(new Int64NotEqual());
                OIf(); Ret(0); OEnd();

                // Same tag, different cells. Everything whose cell carries
                // its whole identity is settled here: two unbound variables
                // (a REF or an ATTVAR) are two variables, and an Int or an
                // Atom is its own value.
                TagIs(CA, 0); TagIs(CA, (long)Tag.AttVar);
                O(new Int32Or());
                TagIs(CA, (long)Tag.Int); O(new Int32Or());
                TagIs(CA, (long)Tag.Atom); O(new Int32Or());
                OIf(); Ret(0); OEnd();

                TagIs(CA, (long)Tag.Str);
                OIf();
                {
                    LG(CA); O(new Int32WrapInt64()); LSet(DA);
                    LG(CB); O(new Int32WrapInt64()); LSet(DB);
                    HeapLoad(DA); LSet(FA);
                    HeapLoad(DB); LSet(C1);
                    LG(FA); LG(C1); O(new Int64NotEqual());
                    OIf(); Ret(0); OEnd();
                    LG(FTABB);
                    LG(FA); I64(Cell.PayloadMask); O(new Int64And());
                    O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
                    O(new Int32Add()); O(new Int64Load());
                    O(new Int32WrapInt64()); LSet(K);
                    OBlock(); OLoop();
                    {
                        // le_s, not eq: the arity comes from the host's
                        // mirror, and a negative one would walk past the exit.
                        LG(K); I32(0); O(new Int32LessThanOrEqualSigned());
                        O(new BranchIf(1));
                        LG(WL); I32(16); O(new Int32Add()); LG(WLLIM);
                        O(new Int32GreaterThanSigned());
                        OIf(); Ret(2); OEnd();
                        LG(WL); LG(DA); LG(K); O(new Int32Add());
                        O(new Int64ExtendInt32Unsigned()); O(new Int64Store());
                        LG(WL); LG(DB); LG(K); O(new Int32Add());
                        O(new Int64ExtendInt32Unsigned());
                        O(new Int64Store { Offset = 8 });
                        LG(WL); I32(16); O(new Int32Add()); LSet(WL);
                        LG(K); I32(1); O(new Int32Subtract()); LSet(K);
                        O(new Branch(0));
                    }
                    OEnd(); OEnd();
                    Continue();
                }
                OEnd();

                TagIs(CA, (long)Tag.Lis);
                OIf();
                {
                    LG(CA); O(new Int32WrapInt64()); LSet(DA);
                    LG(CB); O(new Int32WrapInt64()); LSet(DB);
                    LG(WL); I32(32); O(new Int32Add()); LG(WLLIM);
                    O(new Int32GreaterThanSigned());
                    OIf(); Ret(2); OEnd();
                    PushPairSlot(DA, 0, 0);
                    PushPairSlot(DB, 0, 8);
                    PushPairSlot(DA, 1, 16);
                    PushPairSlot(DB, 1, 24);
                    LG(WL); I32(32); O(new Int32Add()); LSet(WL);
                    Continue();
                }
                OEnd();

                TagIs(CA, (long)Tag.Float);
                OIf();
                {
                    void FloatBits(uint cel, uint outLocal)
                    {
                        LG(cel); I64(56); O(new Int64ShiftRightUnsigned());
                        I64(0xF); O(new Int64And());
                        I64(60); O(new Int64ShiftLeft());
                        LG(cel); O(new Int32WrapInt64()); LSet(DA);
                        HeapLoad(DA); I64(Cell.PayloadMask); O(new Int64And());
                        O(new Int64Or()); LSet(outLocal);
                    }
                    FloatBits(CA, FA);
                    FloatBits(CB, C1);
                    LG(FA); LG(C1); O(new Int64Equal());
                    OIf(); Continue(); OEnd();
                    Ret(0);
                }
                OEnd();

                Ret(2);     // BigInt / Rational / PSTR / Foreign: engine logic
            }
            OEnd();
            I32(0);                      // unreachable fallthrough
            O(new End());
            return code;
        }

        private static List<Instruction> BuildUnifierBody()
        {
            const uint PA = 0, PB = 1, MB = 2;
            const uint HEAPB = 3, TRAILB = 4, FTABB = 5, TR = 6, HHB = 7,
                       TRLIM = 8, WL = 9, WLBASE = 10, WLLIM = 11,
                       DA = 12, DB = 13, K = 14;
            const uint CA = 15, CB = 16, C1 = 17, FA = 18;

            var code = new List<Instruction>();
            int depth = 0;
            void O(Instruction x) => code.Add(x);
            void LG(uint n) => O(new LocalGet(n));
            void LSet(uint n) => O(new LocalSet(n));
            void I32(int v) => O(new Int32Constant(v));
            void I64(long v) => O(new Int64Constant(v));
            void OIf() { O(new If(BlockType.Empty)); depth++; }
            void OElse() => O(new Else());
            void OEnd() { O(new End()); depth--; }
            void OBlock() { O(new Block(BlockType.Empty)); depth++; }
            void OLoop() { O(new Loop(BlockType.Empty)); depth++; }
            // br to the main loop: every label opened since it sits between.
            void Continue() => O(new Branch((uint)(depth - 1)));

            void SlotToI32(int slot, uint local)
            {
                LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(slot) });
                O(new Int32WrapInt64()); LSet(local);
            }

            // Which of the six reasons it was. A pair the engine has to
            // decide is four different populations plus two capacity
            // signals, and telling them apart is what says which is
            // worth translating.
            void Ret2(int reason)
            {
                LG(MB); I64(reason);
                O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.DiagB) });
                Ret(2);
            }
            void Ret(int verdict)
            {
                LG(MB); LG(TR); O(new Int64ExtendInt32Signed());
                O(new Int64Store { Offset = WasmAbi.ByteOffset(WasmAbi.TrailTop) });
                I32(verdict); O(new Return());
            }
            void HeapLoad(uint idxLocal)
            {
                LG(HEAPB); LG(idxLocal); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); O(new Int64Load());
            }
            void TagIs(uint cel, long tag)
            {
                LG(cel); I64(60); O(new Int64ShiftRightUnsigned());
                I64(tag); O(new Int64Equal());
            }
            void Deref(uint cel, uint home)
            {
                OBlock(); OLoop();
                LG(cel); I64(60); O(new Int64ShiftRightUnsigned());
                I64(0); O(new Int64NotEqual()); O(new BranchIf(1));
                LG(cel); O(new Int32WrapInt64()); LSet(home);
                HeapLoad(home); LSet(C1);
                LG(C1); LG(cel); O(new Int64Equal()); O(new BranchIf(1));
                LG(C1); LSet(cel); O(new Branch(0));
                OEnd(); OEnd();
            }
            void HeapStore(uint addr, uint val)
            {
                LG(HEAPB); LG(addr); I32(3); O(new Int32ShiftLeft());
                O(new Int32Add()); LG(val); O(new Int64Store());
            }
            void Bind(uint addr, uint val)
            {
                LG(addr); LG(HHB); O(new Int32LessThanSigned());
                OIf();
                {
                    // Trail space first: a heap store without its trail
                    // entry would survive backtracking.
                    LG(TR); LG(TRLIM); O(new Int32GreaterThanOrEqualSigned());
                    OIf(); Ret2(1); OEnd();
                    HeapStore(addr, val);
                    LG(TRAILB); LG(TR); I32(2); O(new Int32ShiftLeft());
                    O(new Int32Add()); LG(addr); O(new Int32Store());
                    LG(TR); I32(1); O(new Int32Add()); LSet(TR);
                }
                OElse();
                HeapStore(addr, val);
                OEnd();
            }
            void PushPairSlot(uint idxLocal, int plus, uint atOffset)
            {
                LG(WL);
                LG(idxLocal);
                if (plus != 0) { I32(plus); O(new Int32Add()); }
                O(new Int64ExtendInt32Unsigned());
                O(new Int64Store { Offset = atOffset });
            }

            // ---- prologue ----
            SlotToI32(WasmAbi.HeapBase, HEAPB);
            SlotToI32(WasmAbi.BindingTrailBase, TRAILB);
            SlotToI32(WasmAbi.FunctorTableBase, FTABB);
            SlotToI32(WasmAbi.TrailTop, TR);
            SlotToI32(WasmAbi.HeapBacktrack, HHB);
            SlotToI32(WasmAbi.TrailLimit, TRLIM);
            SlotToI32(WasmAbi.StackBase, DA);            // scratch
            LG(DA);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackTop) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLBASE);
            LG(DA);
            LG(MB); O(new Int64Load { Offset = WasmAbi.ByteOffset(WasmAbi.StackLimit) });
            O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
            O(new Int32Add()); LSet(WLLIM);
            LG(WLBASE); LSet(WL);
            LG(WL); I32(16); O(new Int32Add()); LG(WLLIM);
            O(new Int32GreaterThanSigned());
            OIf(); Ret2(2); OEnd();
            LG(WL); LG(PA); O(new Int64Store());
            LG(WL); LG(PB); O(new Int64Store { Offset = 8 });
            LG(WL); I32(16); O(new Int32Add()); LSet(WL);

            // ---- main loop ----
            OLoop();
            {
                LG(WL); LG(WLBASE); O(new Int32Equal());
                OIf(); Ret(1); OEnd();
                LG(WL); I32(16); O(new Int32Subtract()); LSet(WL);
                LG(WL); O(new Int64Load()); LSet(CA);
                LG(WL); O(new Int64Load { Offset = 8 }); LSet(CB);
                Deref(CA, DA);
                Deref(CB, DB);
                LG(CA); LG(CB); O(new Int64Equal());
                OIf(); Continue(); OEnd();

                // An attributed variable against a plain unbound one: the
                // plain variable binds to Ref(the attvar's home) and nothing
                // wakes, the engine's own rule (UnifyAttVar). The home is the
                // AttVar cell's payload -- an AttVar cell lives only at its
                // home -- not the deref local, which a bound side leaves
                // stale. Binding a compound's attvar slot is what clp(Z)'s
                // state(queue(_,_,_,Aux)) does on every propagator step.
                TagIs(CA, (long)Tag.AttVar); TagIs(CB, 0); O(new Int32And());
                OIf();
                {
                    LG(CA); I64(Cell.PayloadMask); O(new Int64And()); LSet(C1);
                    Bind(DB, C1); Continue();
                }
                OEnd();
                TagIs(CB, (long)Tag.AttVar); TagIs(CA, 0); O(new Int32And());
                OIf();
                {
                    LG(CB); I64(Cell.PayloadMask); O(new Int64And()); LSet(C1);
                    Bind(DA, C1); Continue();
                }
                OEnd();

                // Two attributed variables, or one against a bound value:
                // attributes merge or a hook wakes, and both are the host's.
                TagIs(CA, (long)Tag.AttVar); TagIs(CB, (long)Tag.AttVar);
                O(new Int32Or());
                OIf(); Ret2(3); OEnd();

                TagIs(CA, 0);
                OIf();
                {
                    TagIs(CB, 0);
                    OIf();
                    {
                        // var-var, distinct: the younger home takes the ref.
                        LG(DA); LG(DB); O(new Int32LessThanSigned());
                        OIf(); Bind(DB, CA);
                        OElse(); Bind(DA, CB);
                        OEnd();
                    }
                    OElse();
                    Bind(DA, CB);
                    OEnd();
                    Continue();
                }
                OEnd();
                TagIs(CB, 0);
                OIf(); Bind(DB, CA); Continue(); OEnd();

                // A PSTR on either side is the engine's, before the tag rule:
                // a packed string is a list (ADR-047), so a PSTR and a LIS, or
                // an empty PSTR and [], can be one term under two tags.
                TagIs(CA, (long)Tag.Pstr); TagIs(CB, (long)Tag.Pstr);
                O(new Int32Or());
                OIf(); Ret2(6); OEnd();

                LG(CA); I64(60); O(new Int64ShiftRightUnsigned());
                LG(CB); I64(60); O(new Int64ShiftRightUnsigned());
                O(new Int64NotEqual());
                OIf(); Ret(0); OEnd();

                // Same immediate tag, different cells: a plain mismatch
                // (Int and Atom cells carry their whole identity).
                TagIs(CA, (long)Tag.Int); TagIs(CA, (long)Tag.Atom);
                O(new Int32Or());
                OIf(); Ret(0); OEnd();

                TagIs(CA, (long)Tag.Str);
                OIf();
                {
                    LG(CA); O(new Int32WrapInt64()); LSet(DA);
                    LG(CB); O(new Int32WrapInt64()); LSet(DB);
                    HeapLoad(DA); LSet(FA);
                    HeapLoad(DB); LSet(C1);
                    LG(FA); LG(C1); O(new Int64NotEqual());
                    OIf(); Ret(0); OEnd();
                    LG(FTABB);
                    LG(FA); I64(Cell.PayloadMask); O(new Int64And());
                    O(new Int32WrapInt64()); I32(3); O(new Int32ShiftLeft());
                    O(new Int32Add()); O(new Int64Load());
                    O(new Int32WrapInt64()); LSet(K);
                    OBlock(); OLoop();
                    {
                        // le_s, not eq: the arity comes from the host's mirror,
                        // and a negative one would walk past the exit and only
                        // stop when the worklist filled. Same one instruction.
                        LG(K); I32(0); O(new Int32LessThanOrEqualSigned());
                        O(new BranchIf(1));
                        LG(WL); I32(16); O(new Int32Add()); LG(WLLIM);
                        O(new Int32GreaterThanSigned());
                        OIf(); Ret2(4); OEnd();
                        // the K-th args: base + K on both sides
                        LG(WL); LG(DA); LG(K); O(new Int32Add());
                        O(new Int64ExtendInt32Unsigned()); O(new Int64Store());
                        LG(WL); LG(DB); LG(K); O(new Int32Add());
                        O(new Int64ExtendInt32Unsigned());
                        O(new Int64Store { Offset = 8 });
                        LG(WL); I32(16); O(new Int32Add()); LSet(WL);
                        LG(K); I32(1); O(new Int32Subtract()); LSet(K);
                        O(new Branch(0));
                    }
                    OEnd(); OEnd();
                    Continue();
                }
                OEnd();

                TagIs(CA, (long)Tag.Lis);
                OIf();
                {
                    LG(CA); O(new Int32WrapInt64()); LSet(DA);
                    LG(CB); O(new Int32WrapInt64()); LSet(DB);
                    LG(WL); I32(32); O(new Int32Add()); LG(WLLIM);
                    O(new Int32GreaterThanSigned());
                    OIf(); Ret2(5); OEnd();
                    PushPairSlot(DA, 0, 0);
                    PushPairSlot(DB, 0, 8);
                    PushPairSlot(DA, 1, 16);
                    PushPairSlot(DB, 1, 24);
                    LG(WL); I32(32); O(new Int32Add()); LSet(WL);
                    Continue();
                }
                OEnd();

                TagIs(CA, (long)Tag.Float);
                OIf();
                {
                    void FloatBits(uint cel, uint outLocal)
                    {
                        LG(cel); I64(56); O(new Int64ShiftRightUnsigned());
                        I64(0xF); O(new Int64And());
                        I64(60); O(new Int64ShiftLeft());
                        LG(cel); O(new Int32WrapInt64()); LSet(DA);
                        HeapLoad(DA); I64(Cell.PayloadMask); O(new Int64And());
                        O(new Int64Or()); LSet(outLocal);
                    }
                    FloatBits(CA, FA);
                    FloatBits(CB, C1);
                    LG(FA); LG(C1); O(new Int64Equal());
                    OIf(); Continue(); OEnd();
                    Ret(0);
                }
                OEnd();

                Ret2(6);     // BigInt / Rational / PSTR / Foreign: engine logic
            }
            OEnd();
            I32(0);                      // unreachable fallthrough
            O(new End());
            return code;
        }

    }
}
