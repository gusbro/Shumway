using System;
using System.Collections.Generic;
using Shumway.Core;

namespace Shumway.Compiler.Wasm;

/// <summary>What a relocated immediate stands for. Everything the compiled
/// code names outside itself is one of these; the values are process
/// state (interned ids, linked addresses, the world's module id), so a
/// module meant for another process carries the name and resolves it on
/// install.</summary>
public enum WasmRelocKind : byte
{
    /// <summary>A resume marker of a member: (member, offset) into its
    /// bytecode. Choice-point BPs and return continuations.</summary>
    Marker,
    /// <summary>A callee's dispatch marker, (callee, 0). The callee need
    /// not be a member.</summary>
    CallTarget,
    /// <summary>A biased bytecode address handed to the host: (member,
    /// offset).</summary>
    Address,
    /// <summary>A builtin request: (name, arity) plus the env trim.</summary>
    Builtin,
    /// <summary>An atom cell, by name.</summary>
    Atom,
    /// <summary>A functor cell, by (name, arity).</summary>
    Functor,
    /// <summary>The module's own id.</summary>
    ModuleId,
    /// <summary>The cell of a key of an ordered table: (table, rank), in the
    /// arity and the offset. Which key has the rank is decided at install.</summary>
    OrderedKey,
    /// <summary>The cursor of the key at that rank.</summary>
    OrderedCursor,
}

/// <summary>The keys of an index a module searches by halving, when their
/// cells are known only where it is installed: each key by name, with the
/// cursor its clauses start at. The install resolves the cells, orders the
/// keys by them, and writes each rank's cell and cursor at its sites.</summary>
public sealed record WasmOrderedKeys(
    bool Functors, IReadOnlyList<(string Name, int Arity)> Keys, IReadOnlyList<int> Cursors);

/// <summary>One relocation: what to resolve, and where in the module its
/// sentinel sits. A sentinel may be emitted at several sites; each site is
/// the first byte of a padded LEB (5 bytes for an i32-sized value, 10 for a
/// cell) right after its <c>i32.const</c>/<c>i64.const</c> opcode. A cell
/// sentinel may also sit in a data segment, as the cell itself (ADR-063
/// images): those are <see cref="DataSites"/>.
/// </summary>
public sealed record WasmRelocation(
    WasmRelocKind Kind,
    /// <summary>The functor/atom/builtin name; empty for ModuleId.</summary>
    string Name,
    int Arity,
    /// <summary>Marker/Address: the offset into the member's bytecode.
    /// Builtin: the env-trim size. Otherwise 0.</summary>
    int Offset,
    /// <summary>True for a cell (10-byte site), false for an int (5).</summary>
    bool Wide)
{
    public int[] Sites { get; set; } = Array.Empty<int>();

    /// <summary>Cells in a data segment: the byte offset of each 8-byte
    /// little-endian cell.</summary>
    public int[] DataSites { get; set; } = Array.Empty<int>();
}

/// <summary>The builtin-form decisions the compiled code depends on, by
/// callee: re-checked on install, because a module compiled against one
/// decision (say, an inlined <c>=/2</c>) is wrong under another.</summary>
public sealed record WasmBuiltinEvidence(
    string Name, int Arity, bool Found, bool Direct, bool InlineUnify,
    bool InlineCompare, bool Negated, WasmTypeTest TypeTest = WasmTypeTest.None,
    bool InlineGetAttr = false, bool InlineMetaCall = false,
    bool InlineAppend = false, bool InlineBarrierCall = false,
    WasmInlineForms Forms = WasmInlineForms.None, int MetaCallAppended = 0)
{
    /// <summary>The inline forms <paramref name="env"/> gives a builtin, as
    /// one value: what a bake records and what an install compares, from the
    /// same code, so the two cannot drift.</summary>
    public static WasmInlineForms FormsOf(IWasmCompileEnv env, int builtinId, out int appended)
    {
        var f = WasmInlineForms.None;
        if (env.IsInlineMetaCallN(builtinId, out appended)) f |= WasmInlineForms.MetaCallN;
        else appended = 0;
        if (env.IsInlineFunctor(builtinId)) f |= WasmInlineForms.Functor;
        if (env.IsInlineArg(builtinId)) f |= WasmInlineForms.Arg;
        if (env.IsInlineUniv(builtinId)) f |= WasmInlineForms.Univ;
        if (env.IsInlineGround(builtinId)) f |= WasmInlineForms.Ground;
        if (env.IsInlineAcyclic(builtinId)) f |= WasmInlineForms.Acyclic;
        if (env.IsInlineSort(builtinId)) f |= WasmInlineForms.Sort;
        if (env.IsInlineGetFromAttrList(builtinId)) f |= WasmInlineForms.GetFromAttrList;
        if (env.IsInlineAttrListWrite(builtinId, out bool isDelete))
            f |= isDelete ? WasmInlineForms.AttrListDelete : WasmInlineForms.AttrListWrite;
        if (env.IsInlineTrivial(builtinId, out bool succeeds))
            f |= succeeds ? WasmInlineForms.TrivialTrue : WasmInlineForms.TrivialFail;
        if (env.IsInlineGlobalFetch(builtinId))
            f |= env.GlobalFetchFailsWhenUnset(builtinId)
                ? WasmInlineForms.GlobalFetchFails : WasmInlineForms.GlobalFetchRaises;
        if (env.IsInlineDomSame(builtinId)) f |= WasmInlineForms.DomSame;
        if (env.IsInlineDomEmpty(builtinId)) f |= WasmInlineForms.DomEmpty;
        if (env.IsInlineDomContains(builtinId)) f |= WasmInlineForms.DomContains;
        if (env.IsInlineDomDel(builtinId)) f |= WasmInlineForms.DomDel;
        if (env.IsInlineDomSingleton(builtinId)) f |= WasmInlineForms.DomSingleton;
        if (env.IsInlineCompare3(builtinId)) f |= WasmInlineForms.Compare3;
        // One bit: which comparison it is follows from the builtin's name,
        // which the evidence carries.
        if (env.ArithCompareOf(builtinId) != WasmArithCompare.None)
            f |= WasmInlineForms.ArithCompare;
        if (env.IsInlineGlobalStore(builtinId)) f |= WasmInlineForms.GlobalStore;
        f |= env.FindallFormOf(builtinId) switch
        {
            WasmFindallForm.Push => WasmInlineForms.FindallPush,
            WasmFindallForm.Record => WasmInlineForms.FindallRecord,
            WasmFindallForm.Collect => WasmInlineForms.FindallCollect,
            _ => WasmInlineForms.None,
        };
        f |= env.WakeSupportOf(builtinId) switch
        {
            WasmWakeSupport.CutBarrier => WasmInlineForms.CutBarrier,
            WasmWakeSupport.Settle => WasmInlineForms.WakeSettle,
            WasmWakeSupport.HookGoal => WasmInlineForms.WakeHookGoal,
            _ => WasmInlineForms.None,
        };
        return f;
    }
}

/// <summary>The inline forms of a builtin beyond the ones <see
/// cref="WasmBuiltinEvidence"/> names one by one. A form a live compile
/// applies and a bake does not record is a baked module that quietly takes
/// the slow path; one recorded and not re-checked is a module that runs a
/// form the installing engine no longer gives. Serialized as its value.</summary>
[Flags]
public enum WasmInlineForms
{
    None = 0,
    MetaCallN = 1 << 0,
    Functor = 1 << 1,
    Arg = 1 << 2,
    Univ = 1 << 3,
    Ground = 1 << 4,
    Acyclic = 1 << 5,
    Sort = 1 << 6,
    GetFromAttrList = 1 << 7,
    AttrListWrite = 1 << 8,
    AttrListDelete = 1 << 9,
    TrivialTrue = 1 << 10,
    TrivialFail = 1 << 11,
    GlobalFetchFails = 1 << 12,
    GlobalFetchRaises = 1 << 13,
    DomSame = 1 << 14,
    DomEmpty = 1 << 15,
    DomContains = 1 << 16,
    DomDel = 1 << 17,
    DomSingleton = 1 << 18,
    CutBarrier = 1 << 19,
    WakeSettle = 1 << 20,
    WakeHookGoal = 1 << 21,
    Compare3 = 1 << 22,
    FindallPush = 1 << 23,
    FindallRecord = 1 << 24,
    FindallCollect = 1 << 25,
    GlobalStore = 1 << 26,
    ArithCompare = 1 << 27,
}

/// <summary>The builtins of findall's collect loop the compiled code parks
/// for the host.</summary>
public enum WasmFindallForm
{
    None,
    /// <summary><c>'$findall_push'/0</c>: opens a solution buffer.</summary>
    Push,
    /// <summary><c>'$findall_record_s'/1</c> of an atom or an integer.</summary>
    Record,
    /// <summary><c>'$findall_collect'/1</c> of a call whose buffer and
    /// solutions are all still parked.</summary>
    Collect,
}

/// <summary>ADR-049's wake driver builtins the compiled code answers itself.
/// </summary>
public enum WasmWakeSupport
{
    None,
    /// <summary><c>'$get_cut_barrier'/1</c>: B0, which the module keeps.</summary>
    CutBarrier,
    /// <summary><c>'$wake_settle'/2</c>: nothing to do unless the proxy is
    /// an attributed variable.</summary>
    Settle,
    /// <summary><c>'$wake_hook_goal'/7</c>: a <c>verify_attributes/4</c>
    /// hook's goal, from the hook table the host stages.</summary>
    HookGoal,
}

/// <summary>A compile env that bakes a unique sentinel for every immediate
/// the code names outside itself and records what each one stands for, so
/// the bytes can be relocated into any process (<see
/// cref="WasmRelocatableModule"/>). Form decisions (builtin, inline) come
/// from the wrapped live env and are recorded as evidence.
///
/// <para>The sentinels are chosen so their LEB encodings have a fixed width
/// that any resolved value also fits: an int sentinel is
/// <c>0x7E00_0000 + slot</c> (5 bytes, bit 30 set), a cell sentinel has bit
/// 63 set and bit 62 clear (10 bytes). Neither can be a genuine immediate:
/// no tagged cell carries tag nibble 0x8 (Foreign never bakes), and no
/// marker or address reaches 2^30.</para></summary>
public sealed class RelocatingCompileEnv : IWasmCompileEnv
{
    public const int IntSentinelBase = 0x7E00_0000;
    public const long CellSentinelBase = unchecked((long)0x8E00_0000_0000_0000UL);
    public const int SlotMask = 0x00FF_FFFF;

    private readonly IWasmCompileEnv _inner;
    private readonly List<(string Name, int Arity, int Bias, int Length)> _members = new();
    private readonly Dictionary<int, int> _memberByFid = new();
    private readonly Dictionary<(WasmRelocKind, string, int, int), int> _slotByKey = new();
    private readonly List<WasmRelocation> _relocations = new();
    private readonly Dictionary<int, WasmBuiltinEvidence> _evidence = new();
    private readonly MemberAddressIndex _byAddress;
    private readonly Func<string, string>? _rename;

    /// <param name="rename">The name a module carries for a name of this
    /// process (<see cref="WasmPortableNames.ToPortable"/>), or null to
    /// carry every name as it is.</param>
    public RelocatingCompileEnv(IReadOnlyList<WasmGroupMember> members, IWasmCompileEnv inner,
                                Func<string, string>? rename = null)
    {
        _inner = inner;
        _rename = rename;
        foreach (var m in members)
        {
            var (name, arity) = Named(m.Predicate.FunctorId);
            _memberByFid[m.Predicate.FunctorId] = _members.Count;
            _members.Add((name, arity, m.Bias, m.Predicate.Bytecode.Length));
        }
        _byAddress = MemberAddressIndex.Of(members);
    }

    public IReadOnlyList<WasmRelocation> Relocations => _relocations;
    public IReadOnlyCollection<WasmBuiltinEvidence> Evidence => _evidence.Values;

    internal static (string Name, int Arity) NameOf(int functorId)
    {
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        return (AtomTable.GetById(atomId)!.Name, arity);
    }

    // Every name the module carries goes through here, or through Carried.
    private (string Name, int Arity) Named(int functorId)
    {
        var (name, arity) = NameOf(functorId);
        return (Carried(name), arity);
    }

    private string Carried(string name) => _rename is null ? name : _rename(name);

    private int Slot(WasmRelocKind kind, string name, int arity, int offset, bool wide)
    {
        var key = (kind, name, arity, offset);
        if (!_slotByKey.TryGetValue(key, out int slot))
        {
            slot = _relocations.Count;
            if (slot > SlotMask)
                throw new WasmCompileException("too many relocations for one module");
            _slotByKey[key] = slot;
            _relocations.Add(new WasmRelocation(kind, name, arity, offset, wide));
        }
        return slot;
    }

    private int IntSentinel(WasmRelocKind kind, string name, int arity, int offset)
        => IntSentinelBase + Slot(kind, name, arity, offset, wide: false);

    private long CellSentinel(WasmRelocKind kind, string name, int arity)
        => CellSentinelBase | (uint)Slot(kind, name, arity, 0, wide: true);

    // A member-relative site: the member is found by the fid, or, for a
    // bare address, by the range its bias spans. The end of the bytecode
    // is a legal address (the cursor after a trailing call).
    private (string Name, int Arity, int Offset) MemberSite(int functorId, int address)
    {
        if (!_memberByFid.TryGetValue(functorId, out int i))
            throw new WasmCompileException($"relocation names a non-member functor {functorId}");
        var m = _members[i];
        return (m.Name, m.Arity, address - m.Bias);
    }

    // The ownership rule of MemberAddressIndex: an address at a bias belongs
    // to that member, never to its predecessor's end.
    private (string Name, int Arity, int Offset) AddressSite(int address)
    {
        int i = _byAddress.OwnerOf(address);
        if (i < 0) throw new WasmCompileException($"address {address} lies in no member");
        var m = _members[i];
        return (m.Name, m.Arity, address - m.Bias);
    }

    public int EncodeBp(int functorId, int address)
    {
        var (n, a, off) = MemberSite(functorId, address);
        return IntSentinel(WasmRelocKind.Marker, n, a, off);
    }

    public int EncodeReturnMarker(int functorId, int address)
    {
        var (n, a, off) = MemberSite(functorId, address);
        return IntSentinel(WasmRelocKind.Marker, n, a, off);
    }

    public int EncodeCallTarget(int calleeFunctorId)
    {
        var (n, a) = Named(calleeFunctorId);
        return IntSentinel(WasmRelocKind.CallTarget, n, a, 0);
    }

    public int EncodeAddress(int address)
    {
        var (n, a, off) = AddressSite(address);
        return IntSentinel(WasmRelocKind.Address, n, a, off);
    }

    public long EncodeBuiltinId(int builtinId, int envTrim)
    {
        var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
        return CellSentinelBase
            | (uint)Slot(WasmRelocKind.Builtin, entry.Name, entry.Arity, envTrim, wide: true);
    }

    public long AtomCell(int atomId)
        => CellSentinel(WasmRelocKind.Atom, Carried(AtomTable.GetById(atomId)!.Name), 0);

    public bool CellsAreFinal => false;

    private readonly List<WasmOrderedKeys> _orderedKeys = new();

    public IReadOnlyList<WasmOrderedKeys> OrderedKeyTables => _orderedKeys;

    public int OrderedKeys(bool functors, IReadOnlyList<int> keys, IReadOnlyList<int> cursors)
    {
        var names = new (string, int)[keys.Count];
        for (int i = 0; i < names.Length; i++)
            names[i] = functors ? Named(keys[i]) : (Carried(AtomTable.GetById(keys[i])!.Name), 0);
        _orderedKeys.Add(new WasmOrderedKeys(functors, names, new List<int>(cursors)));
        return _orderedKeys.Count - 1;
    }

    public long OrderedKeyCell(int table, int rank)
        => CellSentinelBase | (uint)Slot(WasmRelocKind.OrderedKey, "", table, rank, wide: true);

    public int OrderedKeyCursor(int table, int rank)
        => IntSentinelBase + Slot(WasmRelocKind.OrderedCursor, "", table, rank, wide: false);

    public long FunctorCell(int functorId)
    {
        var (n, a) = Named(functorId);
        return CellSentinel(WasmRelocKind.Functor, n, a);
    }

    public int EncodeModuleId(int moduleId) => IntSentinel(WasmRelocKind.ModuleId, "", 0, 0);

    public bool TryGetBuiltin(int calleeFunctorId, out int builtinId)
    {
        bool found = _inner.TryGetBuiltin(calleeFunctorId, out builtinId);
        if (!_evidence.ContainsKey(calleeFunctorId))
        {
            var (n, a) = Named(calleeFunctorId);
            _evidence[calleeFunctorId] = found
                ? EvidenceFor(n, a, builtinId)
                : new WasmBuiltinEvidence(n, a, false, false, false, false, false);
        }
        return found;
    }

    // The bytecode's CallBuiltin/ExecuteBuiltin sites ask by id without a
    // TryGetBuiltin first: record their evidence under the builtin's own
    // functor so the install re-checks those decisions too.
    private void Note(int builtinId)
    {
        var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
        int fid = FunctorTable.Intern(AtomTable.Intern(entry.Name, permanent: true).Id, entry.Arity);
        if (_evidence.ContainsKey(fid)) return;
        _evidence[fid] = EvidenceFor(entry.Name, entry.Arity, builtinId);
    }

    // Every decision asked of the inner env: asking this one would Note again.
    private WasmBuiltinEvidence EvidenceFor(string name, int arity, int builtinId)
    {
        _inner.TryGetInlineTypeTest(builtinId, out var test);
        var forms = WasmBuiltinEvidence.FormsOf(_inner, builtinId, out int appended);
        return new WasmBuiltinEvidence(name, arity, true,
            _inner.IsDirectBuiltin(builtinId), _inner.IsInlineUnify(builtinId),
            _inner.IsInlineCompare(builtinId, out bool neg), neg, test,
            _inner.IsInlineGetAttr(builtinId), _inner.IsInlineMetaCall(builtinId),
            _inner.IsInlineAppend(builtinId), _inner.IsInlineBarrierCall(builtinId),
            forms, appended);
    }

    public bool IsDirectBuiltin(int builtinId)
    {
        Note(builtinId);
        return _inner.IsDirectBuiltin(builtinId);
    }

    public bool IsInlineUnify(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineUnify(builtinId);
    }

    public bool IsInlineCompare(int builtinId, out bool negated)
    {
        Note(builtinId);
        return _inner.IsInlineCompare(builtinId, out negated);
    }

    public bool IsInlineGetAttr(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineGetAttr(builtinId);
    }

    public bool IsInlineDomSame(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineDomSame(builtinId);
    }

    public bool IsInlineDomEmpty(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineDomEmpty(builtinId);
    }

    public bool IsInlineDomContains(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineDomContains(builtinId);
    }

    public bool IsInlineDomDel(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineDomDel(builtinId);
    }

    public bool IsInlineDomSingleton(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineDomSingleton(builtinId);
    }

    public bool IsInlineMetaCall(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineMetaCall(builtinId);
    }

    public bool IsInlineAppend(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineAppend(builtinId);
    }

    public bool IsInlineBarrierCall(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineBarrierCall(builtinId);
    }

    public bool IsInlineMetaCallN(int builtinId, out int appended)
    {
        Note(builtinId);
        return _inner.IsInlineMetaCallN(builtinId, out appended);
    }

    public bool IsInlineFunctor(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineFunctor(builtinId);
    }

    public bool IsInlineGetFromAttrList(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineGetFromAttrList(builtinId);
    }

    public bool IsInlineArg(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineArg(builtinId);
    }

    public bool IsInlineTrivial(int builtinId, out bool succeeds)
    {
        Note(builtinId);
        return _inner.IsInlineTrivial(builtinId, out succeeds);
    }

    public WasmWakeSupport WakeSupportOf(int builtinId)
    {
        Note(builtinId);
        return _inner.WakeSupportOf(builtinId);
    }

    public bool IsInlineCompare3(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineCompare3(builtinId);
    }

    public WasmArithCompare ArithCompareOf(int builtinId)
    {
        Note(builtinId);
        return _inner.ArithCompareOf(builtinId);
    }

    public WasmFindallForm FindallFormOf(int builtinId)
    {
        Note(builtinId);
        return _inner.FindallFormOf(builtinId);
    }

    public bool IsInlineGlobalStore(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineGlobalStore(builtinId);
    }

    public bool IsInlineAttrListWrite(int builtinId, out bool isDelete)
    {
        Note(builtinId);
        return _inner.IsInlineAttrListWrite(builtinId, out isDelete);
    }

    public bool IsInlineUniv(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineUniv(builtinId);
    }

    public bool IsInlineGround(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineGround(builtinId);
    }

    public bool IsInlineGlobalFetch(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineGlobalFetch(builtinId);
    }

    public bool GlobalFetchFailsWhenUnset(int builtinId)
    {
        Note(builtinId);
        return _inner.GlobalFetchFailsWhenUnset(builtinId);
    }

    public bool IsInlineAcyclic(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineAcyclic(builtinId);
    }

    public bool IsInlineSort(int builtinId)
    {
        Note(builtinId);
        return _inner.IsInlineSort(builtinId);
    }

    // A builtin the module requests by id: relocated by name like every
    // other request, so the live id is only the input to EncodeBuiltinId.
    public int UnwindCpTrailsBuiltinId => _inner.UnwindCpTrailsBuiltinId;

    // Handed through as the live id, and only ever used as the input to
    // FunctorCell, which relocates by (name, arity). Baking the id itself
    // would be a cross-process bug: functor ids are handed out in intern
    // order, so the same predicate is a different id in another process.
    public int MqualFunctorId => _inner.MqualFunctorId;
    public int ColonFunctorId => _inner.ColonFunctorId;

    public IReadOnlyList<(int FunctorId, int BuiltinId)> MetaCallableBuiltins
        => _inner.MetaCallableBuiltins;

    // Every form decision has to be delegated here, not inherited: the
    // interface's default answers "no", so a hook added upstream and not
    // added here silently stops applying to every baked module while the
    // live path keeps it (RelocatingCompileEnvTests makes that a failure).
    // That is how the type tests came to be open-coded
    // on the desktop and not in the browser, where the libraries run from
    // baked modules -- var/1 and number/1 still topped the browser's exit
    // ranking after the change landed.
    public bool TryGetInlineTypeTest(int builtinId, out WasmTypeTest test)
    {
        Note(builtinId);
        return _inner.TryGetInlineTypeTest(builtinId, out test);
    }
}

/// <summary>Which member of a group an address lies in, by binary search over the
/// members' biases. An address at a bias belongs to the first member at it,
/// never to its predecessor's end; past a bias, to the member whose bytecode
/// spans it, its end included (the cursor after a trailing call). A scan of
/// every member per address made a group's compile grow as members times
/// addresses: clpz's 1681 members spent more there than in emitting.</summary>
internal sealed class MemberAddressIndex
{
    private readonly int[] _bias;    // ascending; ties in member order
    private readonly int[] _end;     // bias + bytecode length, same order
    private readonly int[] _member;  // the member's index as given

    public MemberAddressIndex(IReadOnlyList<int> biases, IReadOnlyList<int> lengths)
    {
        int n = biases.Count;
        var order = new int[n];
        for (int i = 0; i < n; i++) order[i] = i;
        System.Array.Sort(order, (x, y) => biases[x] != biases[y]
            ? biases[x].CompareTo(biases[y]) : x.CompareTo(y));
        _member = order;
        _bias = new int[n];
        _end = new int[n];
        for (int i = 0; i < n; i++)
        {
            _bias[i] = biases[order[i]];
            _end[i] = _bias[i] + lengths[order[i]];
        }
    }

    public static MemberAddressIndex Of(IReadOnlyList<WasmGroupMember> members)
    {
        var biases = new int[members.Count];
        var lengths = new int[members.Count];
        for (int i = 0; i < members.Count; i++)
        {
            biases[i] = members[i].Bias;
            lengths[i] = members[i].Predicate.Bytecode.Length;
        }
        return new MemberAddressIndex(biases, lengths);
    }

    /// <summary>The index of the member <paramref name="address"/> lies in, or -1.</summary>
    public int OwnerOf(int address)
    {
        int lo = 0, hi = _bias.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_bias[mid] < address) lo = mid + 1;
            else hi = mid;
        }
        if (lo < _bias.Length && _bias[lo] == address) return _member[lo];
        // The members at the last bias below the address: the first, in
        // member order, whose bytecode reaches it.
        int at = lo - 1;
        if (at < 0) return -1;
        int first = at;
        while (first > 0 && _bias[first - 1] == _bias[at]) first--;
        int owner = -1;
        for (int i = first; i <= at; i++)
            if (address <= _end[i] && (owner < 0 || _member[i] < owner)) owner = _member[i];
        return owner;
    }
}
