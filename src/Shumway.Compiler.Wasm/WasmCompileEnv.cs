using Shumway.Core;

using Shumway.Compiler.Wam;

namespace Shumway.Compiler.Wasm;

/// <summary>A predicate the compiler refuses: an opcode outside the
/// translatable set, or a shape the backend does not do yet. Refusal is the
/// normal outcome for most predicates -- they stay on the tier they were on.
/// </summary>
public class WasmCompileException(string reason) : Exception(reason);

/// <summary>The function of one member would be larger than a browser takes.
/// The rest of its group compiles without it, and it stays on Tier-0.</summary>
public sealed class WasmOversizeException(int functorId, string reason) : WasmCompileException(reason)
{
    public int FunctorId { get; } = functorId;
}

/// <summary>What the emitted code bakes in wherever it has to name something
/// outside itself. The values differ by world -- the engine bakes interned
/// resume markers and linked addresses, the desktop test harness bakes its
/// own small encodings -- and the compiled code does not care, which is what
/// keeps it testable without a browser (the plan's D6: constants for JIT).
/// </summary>
public interface IWasmCompileEnv
{
    /// <summary>The BP field of a choice point pushed by
    /// <paramref name="functorId"/> whose alternatives continue at the
    /// biased bytecode <paramref name="address"/>. Addresses, not cursor
    /// ordinals: a promotion rebuilds the group and renumbers cursors, but
    /// addresses never move, so choice points outlive the build that pushed
    /// them. The compiled fail path compares BP against each of the group's
    /// own encodings to backtrack locally; anything else returns
    /// <see cref="WasmVerdict.Fail"/> for the host to handle.</summary>
    int EncodeBp(int functorId, int address);

    /// <summary>The continuation (CP) a call site of
    /// <paramref name="functorId"/> leaves behind, so that the callee's
    /// proceed re-enters it at the biased bytecode
    /// <paramref name="address"/> (same rebuild-stability rule as
    /// <see cref="EncodeBp"/>). In the engine this is an interned resume
    /// marker; in a group the value is also baked into the proceed jump
    /// table, so an in-group callee returns without leaving the
    /// module.</summary>
    int EncodeReturnMarker(int functorId, int address);

    /// <summary>The Pc value that dispatches <paramref name="calleeFunctorId"/>
    /// (a linked address in the engine; an index in the harness).</summary>
    int EncodeCallTarget(int calleeFunctorId);

    /// <summary>A biased bytecode <paramref name="address"/> the module hands
    /// the host as is: the pc of a deopt, the cursor a builtin request
    /// returns to. The identity in the engine (addresses come in already
    /// linked); a relocating env hands back a sentinel instead.</summary>
    int EncodeAddress(int address);

    /// <summary>The BuiltinId mailbox value for a request: the id in the
    /// low half, the env-trim size in the high half (-1 = no trim, 0 for a
    /// tail request).</summary>
    long EncodeBuiltinId(int builtinId, int envTrim)
        => (uint)builtinId | ((long)envTrim << 32);

    /// <summary>The cell an atom immediate bakes as.</summary>
    long AtomCell(int atomId) => Cell.Atom(atomId).Data;

    /// <summary>Whether <see cref="AtomCell"/> and <see cref="FunctorCell"/>
    /// give the cells the module will run with. A relocating env gives
    /// sentinels, resolved when the module is installed: their order says
    /// nothing of the cells', so a search that orders the keys of an index
    /// cannot be baked over them.</summary>
    bool CellsAreFinal => true;

    /// <summary>Where the cells are not final: a table of keys, atoms or
    /// functors, each with the cursor its clauses start at, whose order is
    /// decided where the module is installed. The module names a key and its
    /// cursor by rank in that order (<see cref="OrderedKeyCell"/>,
    /// <see cref="OrderedKeyCursor"/>). -1 when the env keeps no such table.</summary>
    int OrderedKeys(bool functors, IReadOnlyList<int> keys, IReadOnlyList<int> cursors) => -1;

    /// <summary>The cell of the key at <paramref name="rank"/> of a table
    /// <see cref="OrderedKeys"/> gave.</summary>
    long OrderedKeyCell(int table, int rank) => throw new NotSupportedException();

    /// <summary>The cursor of the key at <paramref name="rank"/>.</summary>
    int OrderedKeyCursor(int table, int rank) => throw new NotSupportedException();

    /// <summary>The cell a functor immediate bakes as.</summary>
    long FunctorCell(int functorId) => Cell.Functor(functorId).Data;

    /// <summary>The module's own id wherever the code compares against it.
    /// </summary>
    int EncodeModuleId(int moduleId) => moduleId;

    /// <summary>Whether a call site's callee is a builtin, and which. The
    /// compiled code then requests it through
    /// <see cref="WasmVerdict.BuiltinRequest"/> instead of dispatching it --
    /// the linker makes the same decision when it rewrites Call to
    /// CallBuiltin.</summary>
    bool TryGetBuiltin(int calleeFunctorId, out int builtinId);

    /// <summary>Whether the builtin is <c>call/N</c> for N >= 2, and how
    /// many arguments it appends to the goal (N - 1).
    ///
    /// <para><c>call/1</c> has had an inline form since the tier shipped;
    /// every wider arity stepped aside, and a meta-call builtin cannot be
    /// requested directly either, so each one deopted. That is not a
    /// corner: <c>maplist/3</c> is <c>call(G, X, Y)</c> in a loop, so a
    /// library built on maplist deopts once per element. Measured on
    /// clp(Z) in a browser: 1,336,036 of 1,336,496 deopts in a single
    /// goal -- 100% -- at one site, <c>lists$maplist/3</c>.</para>
    ///
    /// <para>The cap is <see cref="MaxMetaCallArity"/>-shaped: the goal's
    /// own arguments and the appended ones share the register file the
    /// inline meta-call already sizes.</para></summary>
    bool IsInlineMetaCallN(int builtinId, out int appended)
    {
        appended = 0;
        return false;
    }

    /// <summary>Whether the builtin can be invoked directly through the
    /// request protocol (entry.Impl against the engine). Meta-call builtins
    /// (call/N, the $call helpers) need the interpreter's dispatch machinery
    /// instead: the compiled code deopts at the call site and the interpreter
    /// re-runs it whole.</summary>
    bool IsDirectBuiltin(int builtinId);

    /// <summary>Whether the builtin is =/2, which the compiled code
    /// open-codes as its own unifier instead of stepping out: measured, a
    /// leaf clause ending in a unification (tak's <c>A = Z</c>) otherwise
    /// pays a host round-trip per leaf, and in the browser the host side is
    /// interpreted C#. Attvars and exotic shapes still deopt inside the
    /// unifier, so semantics are the engine's.</summary>
    bool IsInlineUnify(int builtinId);

    /// <summary>Whether the builtin is <c>==/2</c> (negated=false) or
    /// <c>\==/2</c> (negated=true) — term identity, whose atomic fast path
    /// the module open-codes: two dereferenced atomic cells are identical
    /// exactly when they are the same cell. Anything non-atomic falls back
    /// to the builtin exit. Measured: crypt's \== chains cost 183k chain
    /// exits per run in the browser, a 31x slowdown over Tier-0.</summary>
    bool IsInlineCompare(int builtinId, out bool negated)
    {
        negated = false;
        return false;
    }

    /// <summary>Whether the builtin is a one-argument type test the module
    /// can answer itself: a tag comparison on the dereferenced argument, no
    /// heap, no binding, no host. Measured on the two libraries that lean on
    /// them hardest, as a share of all builtin exits: 60% of clpr's (var/1
    /// 32%, number/1 22%, nonvar/1 3%, integer/1 3%) and 39% of clpfd's
    /// (integer/1 36%, var/1 3%). They are the cheapest thing in that
    /// ranking and the largest share of it.</summary>
    bool TryGetInlineTypeTest(int builtinId, out WasmTypeTest test)
    {
        test = WasmTypeTest.None;
        return false;
    }

    /// <summary>Whether the builtin is <c>get_attr/3</c>, which the module
    /// answers out of the attribute image in linear memory instead of
    /// stepping out. It is the largest single source of builtin exits there
    /// is: 12,600 in a clpr run, against 6,000 for the next one. Only 1,200
    /// of those fail, which is why the image had to exist at all -- the
    /// failing path alone was not worth open-coding.
    ///
    /// <para>The inline path covers an attributed variable and a bound atom
    /// module. Anything else -- no image staged, a non-attvar, an unbound or
    /// non-atom module, a probe that runs long -- falls back to the exit,
    /// where the builtin's errors and corner cases stay the engine's.</para>
    /// </summary>
    bool IsInlineGetAttr(int builtinId) => false;

    /// <summary>Whether the builtin is <c>functor/3</c>, whose decomposing
    /// mode a module can answer without leaving.
    ///
    /// <para>It is the single heaviest exit clp(Z) makes -- 867 of 2,846
    /// builtin requests in one goal, 30% -- and the module already holds
    /// everything the answer needs: the term is in a register, and the
    /// functor mirror turns its functor id into a name and an arity.</para>
    ///
    /// <para>Decomposing only. Constructing (an unbound first argument)
    /// allocates a fresh compound and raises on half a dozen shapes, and
    /// those stay the engine's.</para></summary>
    bool IsInlineFunctor(int builtinId) => false;

    /// <summary>Whether the builtin is <c>'$get_from_attr_list'/3</c>, the
    /// lookup every get_atts/2 makes.
    ///
    /// <para>It needs exactly what get_attr/3's inline form already has --
    /// the attribute image and its probe -- plus a walk of a heap list, so
    /// the two share the probe and differ only in what they do with the
    /// value it finds.</para></summary>
    bool IsInlineGetFromAttrList(int builtinId) => false;

    /// <summary>Whether the builtin is <c>arg/3</c>, whose indexed mode a
    /// module can answer without leaving: a bound index into a bound
    /// compound is a bounds check and one heap read.
    ///
    /// <para>An unbound index is a different predicate -- it enumerates,
    /// and leaves a choice point behind -- and every error shape is the
    /// engine's. Both step aside.</para></summary>
    bool IsInlineArg(int builtinId) => false;

    /// <summary>Whether the builtin is <c>fail/0</c> or <c>true/0</c>,
    /// whose whole implementation is a verdict. <paramref
    /// name="succeeds"/> says which.
    ///
    /// <para>clp(Z) left the module 72 times in one goal to be told no by
    /// a predicate whose body is <c>=> false</c>.</para></summary>
    bool IsInlineTrivial(int builtinId, out bool succeeds)
    { succeeds = false; return false; }

    /// <summary>Which of ADR-049's wake driver builtins the builtin is, when
    /// the compiled code answers it itself; None for every other builtin.
    /// Each one is a host crossing per wakeup otherwise.</summary>
    WasmWakeSupport WakeSupportOf(int builtinId) => WasmWakeSupport.None;

    /// <summary>Whether the builtin is compare/3, which the compiled code
    /// answers over the module's standard-order comparator: the order of
    /// two terms the comparator can decide, unified with the order atom.
    /// library(assoc) asks it once per tree level.</summary>
    bool IsInlineCompare3(int builtinId) => false;

    /// <summary>Which arithmetic comparison the builtin is, when a meta-call
    /// that resolves to it is answered in the module; None for every other
    /// builtin. A clause body never reaches these builtins (the compiler
    /// lowers a comparison to ADR-018 instructions), so only a goal built at
    /// run time does: a <c>maplist(=&lt;(0), L)</c> closure, or a
    /// conjunction handed to call/1.</summary>
    WasmArithCompare ArithCompareOf(int builtinId) => WasmArithCompare.None;

    /// <summary>Which builtin of findall's collect loop this is, when the
    /// compiled code answers it (WasmAbi.FindallRingBase): the buffer it
    /// opens and a solution that is an atom or an integer are parked for the
    /// host, and a collect whose whole call is still parked builds the list
    /// itself. A collect loop whose generator runs in the module then does
    /// not cross at all.</summary>
    WasmFindallForm FindallFormOf(int builtinId) => WasmFindallForm.None;

    /// <summary>Whether the builtin is a backtrackable global write
    /// (b_setval/2, '$store_backtrackable_global_var'/2) the compiled code
    /// makes in the global-variable image and parks for the host
    /// (WasmAbi.GlobalWriteBase).</summary>
    bool IsInlineGlobalStore(int builtinId) => false;

    /// <summary>Whether the builtin writes a module's attribute list:
    /// <c>'$put_to_attr_list'/3</c>, or <c>'$del_from_attr_list'/3</c>
    /// with <paramref name="isDelete"/> set.
    ///
    /// <para>Together they are 448 of the 730 builtin requests clp(Z)
    /// makes in one goal, 61%, and both are the same walk: rebuild the
    /// list without the element sharing Attr's functor.</para></summary>
    bool IsInlineAttrListWrite(int builtinId, out bool isDelete)
    { isDelete = false; return false; }

    /// <summary>Whether the builtin is <c>=../2</c>, whose decomposing
    /// mode is a list the module can lay out. Composing reads a list
    /// instead of writing one and stays the engine's.</summary>
    bool IsInlineUniv(int builtinId) => false;

    /// <summary>Whether the builtin is <c>ground/1</c>, which is a walk
    /// looking for an unbound variable and nothing else.</summary>
    bool IsInlineGround(int builtinId) => false;

    /// <summary>Whether the builtin reads a global variable the compiled code
    /// can answer from the global-variable image when the key is there:
    /// '$fetch_global_var'/2, the read clp(Z) makes on every propagator step,
    /// and b_getval/2 and nb_getval/2.</summary>
    bool IsInlineGlobalFetch(int builtinId) => false;

    /// <summary>For an inline global read, whether an unset key fails
    /// ('$fetch_global_var') rather than raising (b_getval, nb_getval: the
    /// host raises it).</summary>
    bool GlobalFetchFailsWhenUnset(int builtinId) => true;

    /// <summary>Whether the builtin is acyclic_term/1, which the compiled
    /// code walks itself (the module's own walker, beside ground/1's): the
    /// check clp(Z) makes on every expression it parses.</summary>
    bool IsInlineAcyclic(int builtinId) => false;

    /// <summary>Whether the builtin is sort/2, which the compiled code
    /// answers itself over the module's standard-order comparator: the
    /// sort clp(Z) makes of a queue list on every constraint it posts.
    /// </summary>
    bool IsInlineSort(int builtinId) => false;

    /// <summary>The builtin a retry/trust requests when its choice point's
    /// extra trail sits below the live top: the host unwinds both trails to
    /// the choice point and the retry runs again, now in the module. -1: the
    /// restore steps aside instead (reason 23), leaving the whole alternative
    /// to the interpreter.</summary>
    int UnwindCpTrailsBuiltinId => -1;

    /// <summary>Whether the builtin is <c>$dom_same/2</c>, whose common
    /// answer a module can give without leaving: two identical cells name one
    /// domain, and one domain is the same as itself. Anything else steps
    /// aside, because equal interval lists in different objects are still
    /// equal and only the host can see that.
    ///
    /// <para>What makes the cheap half the common half is $dom_del returning
    /// its incoming cell when it removes nothing: clpfd_narrow asks
    /// '$dom_same'(New, Old) precisely to find out whether anything was
    /// removed. In a browser on queens_fd(9) the pair was 82% of every
    /// builtin exit in the run.</para></summary>
    bool IsInlineDomSame(int builtinId) => false;

    /// <summary>Whether the builtin is <c>$dom_empty/1</c>. The empty domain
    /// is an atom of its own (ADR-051 D1), so the test is a cell comparison,
    /// and a non-empty domain is answered false in the module rather than
    /// stepped aside: clpfd_narrow asks this on the path where the domain
    /// did change, and the answer is almost always no.</summary>
    bool IsInlineDomEmpty(int builtinId) => false;

    /// <summary>Whether the builtin is <c>$dom_contains/2</c>, which the
    /// module answers by walking the intervals. Unbounded domains (inf or sup
    /// as a bound) step aside.</summary>
    bool IsInlineDomContains(int builtinId) => false;

    /// <summary>Whether the builtin is <c>$dom_del/3</c>. The module answers
    /// the case that removes nothing, which is most of them, by handing back
    /// the domain it was given. A removal that really removes has to build a
    /// domain and steps aside.</summary>
    bool IsInlineDomDel(int builtinId) => false;

    /// <summary>Whether the builtin is <c>$dom_singleton/2</c>: one interval
    /// whose two bounds are the same integer. Asked right after $dom_same
    /// says a domain changed.</summary>
    bool IsInlineDomSingleton(int builtinId) => false;

    /// <summary>Whether the builtin is <c>call/1</c>, whose goal the module
    /// can dispatch itself through the call-marker table instead of stepping
    /// aside. Every other meta-call shape (call/N with extra arguments,
    /// '$call'/2) still steps aside: they rebuild the goal term first, which
    /// is work the module has no business doing.</summary>
    bool IsInlineMetaCall(int builtinId) => false;

    /// <summary>Whether the builtin is <c>'$call'/2</c>, the meta-call that
    /// carries its cut barrier: X0 is the goal and X1 is the barrier the
    /// enclosing call established, as an integer.
    ///
    /// <para>Same dispatch as call/1 in every other respect, so the module
    /// takes it the same way and only reads the barrier from the argument
    /// instead of from B. Measured in clpr, it is a third of the deopts that
    /// remain: the control helpers the prelude expands disjunctions into
    /// reach their branches through it.</para>
    ///
    /// <para>The body conversion call/1 does (SS7.6.2, wrapping variable
    /// sub-goals) is skipped here by the host, and the module skips it for
    /// call/1 too -- soundly, because only a control construct can need it
    /// and one never reaches the module's cache: the host rewrites those to
    /// barrier helpers, which are deliberately not published.</para></summary>
    bool IsInlineBarrierCall(int builtinId) => false;

    /// <summary>Whether the builtin is <c>append/3</c>, whose deterministic
    /// mode the module builds itself.
    ///
    /// <para>It is the single largest source of builtin exits measured: 2,000
    /// of clpr's 5,000, twice the next one. And the cost is not the work --
    /// measured, getting to a builtin and back costs about four times what
    /// the builtin does.</para>
    ///
    /// <para>Only (+, ?, -): a proper list in the first argument. An unbound
    /// tail is append/3's other mode, which enumerates splits off a choice
    /// point, and a packed string is a list the module cannot walk. Both step
    /// out, as does anything else.</para></summary>
    bool IsInlineAppend(int builtinId) => false;

    /// <summary>The functor id of <c>'$mqual'/2</c>, the wrapper a meta-call
    /// carries so its bare goal functor resolves against the meta-caller's
    /// module first. The module has to see through it: the goal in X0 is the
    /// wrapper, not the goal.</summary>
    int MqualFunctorId { get; }

    /// <summary>The functor id of <c>':'/2</c>. A body goal written
    /// <c>Module:Goal</c> that the compiler could not resolve statically
    /// stays a call to this, and it is not a predicate: the interpreter
    /// unwraps it inside its own dispatch. A module that treats it as an
    /// ordinary callee jumps past that.</summary>
    int ColonFunctorId { get; }

    /// <summary>Every (goal functor, builtin) pair a meta-call may meet as
    /// a goal. The compiler asks the same form questions of these that it
    /// asks of a static callee -- IsInlineUnify, IsInlineCompare,
    /// TryGetInlineTypeTest, IsInlineGetAttr -- so the two cannot drift: a
    /// form added for static code is one the meta-call gains, and a form
    /// removed is one it loses.</summary>
    IReadOnlyList<(int FunctorId, int BuiltinId)> MetaCallableBuiltins { get; }
}

/// <summary>The one-argument type tests the module open-codes. Each is a
/// set of tags, and the set is the builtin's contract -- notably a variable
/// is Ref or AttVar, because an attributed variable has attributes and no
/// value, and the libraries that call var/1 most are the ones that create
/// attributed variables.</summary>
/// <summary>The six arithmetic comparisons, as the module answers them
/// over two small integers.</summary>
public enum WasmArithCompare
{
    None = 0,
    Equal,
    NotEqual,
    Less,
    Greater,
    LessOrEqual,
    GreaterOrEqual,
}

public enum WasmTypeTest
{
    None = 0,
    Var,
    Nonvar,
    Integer,
    Float,
    Number,
    Atom,
    Atomic,
    Compound,
}

/// <summary>A compiled predicate: the module bytes plus what the installer
/// needs to know about it.</summary>
public sealed record WasmEntry(
    byte[] Module,
    int FunctorId,
    int Arity,
    /// <summary>Bytecode address to cursor id, for every re-entry point the
    /// module has. Cursor 0 is address 0, the fresh entry.</summary>
    System.Collections.Generic.IReadOnlyDictionary<int, int> CursorByAddress,
    /// <summary>X registers the module addresses (highest index + 1). The
    /// host must guarantee the register area covers this before entering --
    /// an out-of-range wasm store corrupts whatever lies beyond.</summary>
    int RegisterDemand);

/// <summary>One predicate of a group compile: its compiled form, the bias
/// that offsets its bytecode addresses into the group's unified pc space
/// (the linked base in the engine, so a deopt pc needs no translation), and
/// its float-literal pool. <paramref name="Module"/>, in the bake of a
/// library, is the module that defines it: a member of another module calls
/// it through the table, so the module runs before this one's module comes
/// in (ADR-075, decision 12).</summary>
public sealed record WasmGroupMember(
    CompiledPredicate Predicate,
    int Bias,
    System.Collections.Generic.IReadOnlyList<double>? FloatLiterals,
    System.Collections.Generic.IReadOnlyList<TermImage>? ImageLiterals = null,
    string? Module = null);

/// <summary>A compiled group module: one dispatcher over every member's
/// code, global cursors, cross-member calls as internal jumps.</summary>
public sealed record WasmGroupEntry(
    byte[] Module,
    /// <summary>Each member functor's fresh-entry cursor.</summary>
    System.Collections.Generic.IReadOnlyDictionary<int, int> EntryCursorByFid,
    /// <summary>Biased bytecode address to cursor id, for every re-entry
    /// point the module has.</summary>
    System.Collections.Generic.IReadOnlyDictionary<int, int> CursorByAddress,
    /// <summary>X registers the module addresses (highest index + 1),
    /// across all members.</summary>
    int RegisterDemand,
    /// <summary>(caller functor, callee functor) to the number of call sites
    /// between them, counted while compiling. Static: it says which edges
    /// exist and how tightly the code is coupled, not how often an edge is
    /// taken at run time.</summary>
    System.Collections.Generic.IReadOnlyDictionary<(int Caller, int Callee), int> CallSites,
    /// <summary>The module id baked into the code; the installing world's
    /// id has to be this one.</summary>
    int ModuleId = 0);
