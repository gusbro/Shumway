using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Compiler.Wasm;

/// <summary>A member of a relocatable module: which predicate, and its
/// re-entry cursors by bytecode offset (offset 0 is the fresh entry).
/// </summary>
public sealed record WasmRelocatableMember(
    string Name, int Arity, IReadOnlyList<(int Offset, int Cursor)> CursorByOffset,
    /// <summary><see cref="WasmRelocatableModule.ShapeOf"/> of the bytecode
    /// the member was compiled from.</summary>
    ulong Shape);

/// <summary>A group module compiled once and installable into any process:
/// every immediate that names process state is a sentinel with a
/// relocation record (<see cref="RelocatingCompileEnv"/>), patched in
/// place on install against the live intern tables and link. The wasm
/// travels beside the bytecode it was compiled from, so the install trusts
/// the bytecode and re-checks only what it cannot see: that every member
/// and builtin exists, and that the builtin-form decisions still hold.
/// </summary>
public sealed class WasmRelocatableModule
{
    private const uint Magic = 0x4D52_5753;   // "SWRM"
    private const byte I32Const = 0x41, I64Const = 0x42, CodeSectionId = 10, DataSectionId = 11;
    private const int IntWidth = 5, CellWidth = 10;

    public byte[] Bytes { get; private set; } = Array.Empty<byte>();
    public int RegisterDemand { get; private set; }
    public IReadOnlyList<WasmRelocatableMember> Members { get; private set; }
        = Array.Empty<WasmRelocatableMember>();
    public IReadOnlyList<WasmRelocation> Relocations { get; private set; }
        = Array.Empty<WasmRelocation>();
    public IReadOnlyList<WasmBuiltinEvidence> Builtins { get; private set; }
        = Array.Empty<WasmBuiltinEvidence>();
    /// <summary>The tables of keys the install orders
    /// (<see cref="WasmOrderedKeys"/>), by the index a relocation names.</summary>
    public IReadOnlyList<WasmOrderedKeys> OrderedKeys { get; private set; }
        = Array.Empty<WasmOrderedKeys>();

    /// <summary>(caller, callee) edges, as member/functor names.</summary>
    public IReadOnlyList<(string CallerName, int CallerArity, string CalleeName, int CalleeArity)>
        CallSites { get; private set; }
        = Array.Empty<(string, int, string, int)>();

    /// <summary>The predicates the bake offered with these members and the
    /// compiler refused, each with the compiler's reason. A host that
    /// installs the module marks them refused: its own batch would offer
    /// each one again at every load, to be refused again.</summary>
    public IReadOnlyList<(string Name, int Arity, string Reason)> Refused { get; private set; }
        = Array.Empty<(string, int, string)>();

    /// <summary>This module, with what the bake refused beside it.</summary>
    public WasmRelocatableModule WithRefused(IReadOnlyList<(string Name, int Arity, string Reason)> refused)
    {
        Refused = refused;
        return this;
    }

    /// <summary>ADR-075, decision 12: baked for a library, whose modules call
    /// each other through the table (<see cref="WasmGroupMember.Module"/>).
    /// An attached library installs it with the members that are linked; a
    /// module baked otherwise jumps between them, and installs once all of
    /// them are.</summary>
    public bool InstallsInPart { get; private set; }

    /// <summary>This module, marked <see cref="InstallsInPart"/>.</summary>
    public WasmRelocatableModule InPart(bool inPart)
    {
        InstallsInPart = inPart;
        return this;
    }

    private WasmRelocatableModule() { }

    /// <summary>For a module that is the snapshot of a dynamic predicate
    /// (ADR-054), its one member: the digest of the clauses it was compiled
    /// from (<see cref="Shumway.Embedding.PrologEngine.DynamicClauseDigest"/>).
    /// Empty for any other module.</summary>
    public string SnapshotDigest { get; private set; } = "";

    public bool IsSnapshot => SnapshotDigest.Length > 0;

    /// <summary>This module, as the snapshot of its one member.</summary>
    public WasmRelocatableModule AsSnapshot(string digest)
    {
        if (Members.Count != 1)
            throw new InvalidOperationException("a snapshot module has one member");
        SnapshotDigest = digest;
        return this;
    }

    /// <summary>Whether a member is a rule's helper under the name every
    /// process gives it (<see cref="WasmPortableNames"/>): the module was
    /// baked with those names and resolves against the loading engine's.</summary>
    public bool CarriesPortableNames
    {
        get
        {
            foreach (var m in Members)
                if (WasmPortableNames.IsPortable(m.Name)) return true;
            return false;
        }
    }

    /// <summary>A process-independent fingerprint of a predicate's code: its
    /// length, arity and call-site layout. Not the bytes (their operands
    /// carry this process's atom and functor ids); enough to refuse a
    /// module whose cursor offsets were taken against other code.</summary>
    /// <param name="rename">The name a module carries for a callee's name
    /// (<see cref="WasmPortableNames.ToPortable"/>), or null.</param>
    public static ulong ShapeOf(CompiledPredicate pred, Func<string, string>? rename = null)
    {
        const ulong prime = 1099511628211UL;
        ulong h = 14695981039346656037UL;
        h ^= (uint)pred.Bytecode.Length; h *= prime;
        h ^= (uint)pred.Arity; h *= prime;
        foreach (var site in pred.CallSites)
        {
            h ^= (uint)site.OpcodeOffset; h *= prime;
            var (name, arity) = RelocatingCompileEnv.NameOf(site.CalleeFunctorId);
            if (rename is not null) name = rename(name);
            foreach (char c in name) { h ^= c; h *= prime; }
            h ^= (uint)arity; h *= prime;
        }
        return h;
    }

    /// <summary><see cref="Bake"/> over just the compilable members: a member
    /// the compiler refuses is dropped (reported through <paramref
    /// name="onRefused"/>) and the rest are baked together. A relocating
    /// probe interns nothing, so the retry costs no process state.</summary>
    public static WasmRelocatableModule BakeCompilable(IReadOnlyList<WasmGroupMember> members,
        IWasmCompileEnv liveEnv, Action<WasmGroupMember, string>? onRefused = null,
        Action<string>? timing = null, Func<string, string>? rename = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var whole = BakeLessOversize(ref members, liveEnv, onRefused, rename);
            timing?.Invoke($"wasm: compiled in one pass, {clock.Elapsed.TotalSeconds:0.00} s");
            return whole;
        }
        catch (WasmCompileException first)
        {
            double attempt = clock.Elapsed.TotalSeconds;
            clock.Restart();
            // The refusals almost always come before emission: sort them out
            // there, member by member, and compile the rest once. Compiling
            // each member whole only to learn whether it compiles cost a
            // module per member, longer than the group's own compile.
            var good = new List<WasmGroupMember>(members.Count);
            foreach (var m in members)
            {
                string? why = WasmPredicateCompiler.RefusalBeforeEmit(m,
                    new RelocatingCompileEnv(new[] { m }, liveEnv));
                if (why is null) good.Add(m);
                else onRefused?.Invoke(m, why);
            }
            double sorted = clock.Elapsed.TotalSeconds;
            clock.Restart();
            try
            {
                IReadOnlyList<WasmGroupMember> fitting = good;
                var rest = BakeLessOversize(ref fitting, liveEnv, onRefused, rename);
                timing?.Invoke($"wasm: the whole group refused after {attempt:0.00} s ({first.Message}); "
                    + $"{members.Count - good.Count} of {members.Count} members refused, sorted out in "
                    + $"{sorted:0.00} s; the rest compiled in {clock.Elapsed.TotalSeconds:0.00} s");
                return rest;
            }
            catch (WasmCompileException late)
            {
                // A refusal only emission finds: each member whole, as before.
                var compiled = new List<WasmGroupMember>(good.Count);
                foreach (var m in good)
                {
                    try
                    {
                        WasmPredicateCompiler.CompileGroup(new[] { m },
                            new RelocatingCompileEnv(new[] { m }, liveEnv));
                        compiled.Add(m);
                    }
                    catch (WasmCompileException e)
                    {
                        onRefused?.Invoke(m, e.Message);
                    }
                }
                IReadOnlyList<WasmGroupMember> fitting = compiled;
                var rest = BakeLessOversize(ref fitting, liveEnv, onRefused, rename);
                timing?.Invoke($"wasm: refused again at emission ({late.Message}); "
                    + $"{good.Count} members compiled alone, the rest in {clock.Elapsed.TotalSeconds:0.00} s");
                return rest;
            }
        }
    }

    /// <summary><see cref="Bake"/>, less each member whose function comes out
    /// larger than a browser takes: found one at a time, when its function is
    /// written, and the rest compiled again without it. With none left the
    /// module has no members, and nothing is compiled.</summary>
    private static WasmRelocatableModule BakeLessOversize(ref IReadOnlyList<WasmGroupMember> members,
        IWasmCompileEnv liveEnv, Action<WasmGroupMember, string>? onRefused,
        Func<string, string>? rename)
    {
        while (true)
        {
            try
            {
                return Bake(members, liveEnv, rename);
            }
            catch (WasmOversizeException oversize)
            {
                var rest = new List<WasmGroupMember>(members.Count);
                foreach (var m in members)
                {
                    if (m.Predicate.FunctorId != oversize.FunctorId) rest.Add(m);
                    else onRefused?.Invoke(m, oversize.Message);
                }
                if (rest.Count == members.Count) throw;
                members = rest;
                if (rest.Count == 0) return new WasmRelocatableModule();
            }
        }
    }

    /// <summary>Compiles the members with sentinels and locates every
    /// sentinel in the code section. <paramref name="liveEnv"/> supplies
    /// the builtin-form decisions; nothing of its encodings is baked.
    /// With <paramref name="rename"/>, every name the module carries is the
    /// one it gives (<see cref="WasmPortableNames.ToPortable"/>).</summary>
    public static WasmRelocatableModule Bake(IReadOnlyList<WasmGroupMember> members,
                                            IWasmCompileEnv liveEnv,
                                            Func<string, string>? rename = null)
    {
        (string, int) Named(int fid)
        {
            var (n, a) = RelocatingCompileEnv.NameOf(fid);
            return (rename is null ? n : rename(n), a);
        }
        var env = new RelocatingCompileEnv(members, liveEnv, rename);
        var entry = WasmPredicateCompiler.CompileGroup(members, env);
        var relocs = new List<WasmRelocation>(env.Relocations);
        Scan(entry.Module, relocs);

        var mems = new List<WasmRelocatableMember>(members.Count);
        var byIndex = new Dictionary<int, int>();
        var cursors = new List<(int, int)>[members.Count];
        for (int i = 0; i < members.Count; i++)
        {
            byIndex[members[i].Predicate.FunctorId] = i;
            cursors[i] = new List<(int, int)>();
        }
        foreach (var (fid, cursor) in entry.EntryCursorByFid)
            cursors[byIndex[fid]].Add((0, cursor));
        var owners = MemberAddressIndex.Of(members);
        foreach (var (addr, cursor) in entry.CursorByAddress)
        {
            int owner = owners.OwnerOf(addr);
            if (owner < 0) throw new WasmCompileException($"cursor address {addr} lies in no member");
            int off = addr - members[owner].Bias;
            if (off != 0) cursors[owner].Add((off, cursor));
        }
        for (int i = 0; i < members.Count; i++)
        {
            var (name, arity) = Named(members[i].Predicate.FunctorId);
            mems.Add(new WasmRelocatableMember(name, arity, cursors[i],
                                               ShapeOf(members[i].Predicate, rename)));
        }
        var sites = new List<(string, int, string, int)>(entry.CallSites.Count);
        foreach (var (caller, callee) in entry.CallSites.Keys)
        {
            var (cn, ca) = Named(caller);
            var (en, ea) = Named(callee);
            sites.Add((cn, ca, en, ea));
        }
        return new WasmRelocatableModule
        {
            Bytes = entry.Module, RegisterDemand = entry.RegisterDemand, Members = mems,
            Relocations = relocs, Builtins = new List<WasmBuiltinEvidence>(env.Evidence),
            CallSites = sites, OrderedKeys = new List<WasmOrderedKeys>(env.OrderedKeyTables),
        };
    }

    // ---- the byte scan ----

    /// <summary>Finds every sentinel site in the code section. Sentinels
    /// are matched by their exact padded form after an i32.const/i64.const
    /// opcode byte; a miss advances one byte, so an immediate that happens
    /// to hold 0x41 cannot desynchronise the walk (a genuine sentinel is
    /// always preceded by its opcode, and no opcode byte is a continuation
    /// byte). Every relocation must be found at least once.</summary>
    private static void Scan(byte[] bytes, List<WasmRelocation> relocs)
    {
        var sites = new List<int>[relocs.Count];
        for (int i = 0; i < sites.Length; i++) sites[i] = new List<int>();
        var (start, end) = CodeSection(bytes);
        int p = start;
        while (p < end)
        {
            byte op = bytes[p];
            if (op != I32Const && op != I64Const) { p++; continue; }
            int len = DecodeLeb(bytes, p + 1, end, out long value);
            int slot = -1, width = 0;
            if (len == IntWidth && value >= RelocatingCompileEnv.IntSentinelBase
                && value <= RelocatingCompileEnv.IntSentinelBase + RelocatingCompileEnv.SlotMask)
            {
                slot = (int)(value - RelocatingCompileEnv.IntSentinelBase);
                width = IntWidth;
            }
            else if (op == I64Const && len == CellWidth
                     && (value & ~(long)RelocatingCompileEnv.SlotMask)
                        == RelocatingCompileEnv.CellSentinelBase)
            {
                slot = (int)(value & RelocatingCompileEnv.SlotMask);
                width = CellWidth;
            }
            if (slot < 0) { p++; continue; }
            if (slot >= relocs.Count)
                throw new WasmCompileException($"sentinel of unknown slot {slot} at byte {p}");
            if (relocs[slot].Wide != (width == CellWidth))
                throw new WasmCompileException($"slot {slot} emitted at the wrong width at byte {p}");
            sites[slot].Add(p + 1);
            p += 1 + len;
        }
        // ADR-063 images: a cell sentinel in a segment is the cell itself.
        // Every image cell carries a tag and none the sentinel's nibble 0x8
        // (Foreign is never a literal), so a match is a sentinel.
        var dataSites = new List<int>[relocs.Count];
        for (int i = 0; i < dataSites.Length; i++) dataSites[i] = new List<int>();
        foreach (var (at, length) in DataSegments(bytes))
            for (int q = at; q + 8 <= at + length; q += 8)
            {
                long value = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(q, 8));
                if ((value & ~(long)RelocatingCompileEnv.SlotMask) != RelocatingCompileEnv.CellSentinelBase)
                    continue;
                int slot = (int)(value & RelocatingCompileEnv.SlotMask);
                if (slot >= relocs.Count)
                    throw new WasmCompileException($"sentinel of unknown slot {slot} in a data segment at byte {q}");
                if (!relocs[slot].Wide)
                    throw new WasmCompileException($"slot {slot} is not a cell but sits in a data segment at byte {q}");
                dataSites[slot].Add(q);
            }
        for (int i = 0; i < relocs.Count; i++)
        {
            if (sites[i].Count == 0 && dataSites[i].Count == 0)
                throw new WasmCompileException($"relocation {i} ({relocs[i].Kind} {relocs[i].Name}/{relocs[i].Arity}) was never emitted");
            relocs[i].Sites = sites[i].ToArray();
            relocs[i].DataSites = dataSites[i].ToArray();
        }
    }

    /// <summary>Where each data segment's bytes start, and how many there
    /// are. Only passive segments: the images are the module's only data.</summary>
    private static List<(int At, int Length)> DataSegments(byte[] bytes)
    {
        var segments = new List<(int, int)>();
        int p = 8;                                   // magic + version
        while (p < bytes.Length)
        {
            byte id = bytes[p++];
            int size = (int)ReadVarUInt32(bytes, ref p);
            if (id != DataSectionId) { p += size; continue; }
            uint count = ReadVarUInt32(bytes, ref p);
            for (uint k = 0; k < count; k++)
            {
                if (ReadVarUInt32(bytes, ref p) != 1)
                    throw new WasmCompileException("a data segment that is not passive");
                int length = (int)ReadVarUInt32(bytes, ref p);
                segments.Add((p, length));
                p += length;
            }
            break;
        }
        return segments;
    }

    private static (int Start, int End) CodeSection(byte[] bytes)
    {
        int p = 8;                                   // magic + version
        while (p < bytes.Length)
        {
            byte id = bytes[p++];
            int size = (int)ReadVarUInt32(bytes, ref p);
            if (id == CodeSectionId) return (p, p + size);
            p += size;
        }
        throw new WasmCompileException("the module has no code section");
    }

    private static uint ReadVarUInt32(byte[] bytes, ref int p)
    {
        uint result = 0; int shift = 0; byte b;
        do
        {
            b = bytes[p++];
            result |= (uint)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        return result;
    }

    /// <summary>Signed LEB128 at <paramref name="p"/>; returns the byte
    /// length, or 0 when it runs past <paramref name="end"/> or 10 bytes.
    /// </summary>
    private static int DecodeLeb(byte[] bytes, int p, int end, out long value)
    {
        value = 0; int shift = 0; int n = 0; byte b;
        do
        {
            if (p + n >= end || n == CellWidth) return 0;
            b = bytes[p + n++];
            value |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0) value |= -1L << shift;
        return n;
    }

    internal static void WritePaddedLeb(byte[] bytes, int at, long value, int width)
    {
        for (int i = 0; i < width; i++)
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if (i < width - 1) b |= 0x80;
            bytes[at + i] = b;
        }
        // The padded form is exact only when the leftover bits are the sign.
        bool neg = (bytes[at + width - 1] & 0x40) != 0;
        if (value != (neg ? -1 : 0))
            throw new WasmCompileException($"relocated value does not fit {width} bytes");
    }

    // ---- install ----

    /// <summary>Patches a copy of the bytes against the live process and
    /// returns what <see cref="WasmGroupInstall.InstallInto"/> needs. False,
    /// with the reason, when a member is not linked, a builtin is missing
    /// or its form decision changed.</summary>
    /// <param name="biasOf">The linked base of a member functor, or -1.</param>
    public bool TryResolve(IWasmCompileEnv env, Func<int, int> biasOf, int moduleId,
        out WasmGroupEntry entry, out Dictionary<int, int> entryAddressByFid, out string reason)
        => TryResolve(env, biasOf, null, moduleId, out entry, out entryAddressByFid, out reason);

    /// <summary>As above, also refusing a member whose live code has another
    /// <see cref="ShapeOf"/> than the one the module was compiled from.</summary>
    /// <param name="shapeOf">The live shape of a member functor, or null to
    /// skip the check.</param>
    /// <param name="localName">This process's name for a name the module
    /// carries, null when it has none (<see cref="WasmPortableNames.ToLive"/>);
    /// or null when the module carries every name as it is.</param>
    /// <param name="partial">A member that is not linked leaves the module
    /// without it, not refused: a library's, whose members of a module that
    /// has not come in are reached through the table only (ADR-075, decision
    /// 12). Its sites hold a value nothing reads.</param>
    public bool TryResolve(IWasmCompileEnv env, Func<int, int> biasOf,
        Func<int, ulong>? shapeOf, int moduleId,
        out WasmGroupEntry entry, out Dictionary<int, int> entryAddressByFid, out string reason,
        Func<string, string?>? localName = null, bool partial = false)
    {
        entry = null!;
        entryAddressByFid = new Dictionary<int, int>(Members.Count);
        // Before anything is interned: a name with no counterpart here
        // refuses the module.
        string? missing = null;
        int Functor(string name, int arity)
        {
            string? local = localName is null ? name : localName(name);
            if (local is null) { missing ??= name; local = name; }
            return FunctorTable.Intern(AtomTable.Intern(local, permanent: true).Id, arity);
        }
        if (localName is not null)
        {
            foreach (var m in Members) missing ??= localName(m.Name) is null ? m.Name : null;
            foreach (var ev in Builtins) missing ??= localName(ev.Name) is null ? ev.Name : null;
            foreach (var r in Relocations)
                if (r.Kind is not (WasmRelocKind.ModuleId or WasmRelocKind.OrderedKey or WasmRelocKind.OrderedCursor))
                    missing ??= localName(r.Name) is null ? r.Name : null;
            foreach (var t in OrderedKeys)
                foreach (var (kn, _) in t.Keys)
                    missing ??= localName(kn) is null ? kn : null;
            foreach (var (cn, _, en, _) in CallSites)
                missing ??= localName(cn) is null ? cn : localName(en) is null ? en : null;
            if (missing is not null)
            { reason = $"the helper {missing} has no counterpart in this engine"; return false; }
        }
        var biasByName = new Dictionary<(string, int), int>(Members.Count);
        var fidByName = new Dictionary<(string, int), int>(Members.Count);
        foreach (var m in Members)
        {
            int fid = Functor(m.Name, m.Arity);
            int bias = biasOf(fid);
            if (bias < 0 && partial) continue;
            if (bias < 0) { reason = $"member {m.Name}/{m.Arity} is not linked"; return false; }
            if (shapeOf is not null && shapeOf(fid) != m.Shape)
            { reason = $"member {m.Name}/{m.Arity} has other code than the module was compiled from"; return false; }
            biasByName[(m.Name, m.Arity)] = bias;
            fidByName[(m.Name, m.Arity)] = fid;
            entryAddressByFid[fid] = bias;
        }
        if (entryAddressByFid.Count == 0 && Members.Count > 0)
        { reason = "no member is linked"; return false; }
        foreach (var ev in Builtins)
        {
            int fid = Functor(ev.Name, ev.Arity);
            bool found = env.TryGetBuiltin(fid, out int id);
            bool same = found == ev.Found;
            if (same && found)
                same = env.IsDirectBuiltin(id) == ev.Direct
                    && env.IsInlineUnify(id) == ev.InlineUnify
                    && env.IsInlineCompare(id, out bool neg) == ev.InlineCompare
                    && neg == ev.Negated;
            if (same && found)
            {
                env.TryGetInlineTypeTest(id, out var liveTest);
                same = liveTest == ev.TypeTest
                    && env.IsInlineGetAttr(id) == ev.InlineGetAttr
                    && env.IsInlineMetaCall(id) == ev.InlineMetaCall
                    && env.IsInlineAppend(id) == ev.InlineAppend
                    && env.IsInlineBarrierCall(id) == ev.InlineBarrierCall
                    && WasmBuiltinEvidence.FormsOf(env, id, out int appended) == ev.Forms
                    && appended == ev.MetaCallAppended;
            }
            if (!same) { reason = $"builtin {ev.Name}/{ev.Arity} changed form"; return false; }
        }

        // The keys of each ordered table, by the cells this process gives
        // them: rank to (cell, cursor).
        var orderedCells = new long[OrderedKeys.Count][];
        var orderedCursors = new int[OrderedKeys.Count][];
        for (int t = 0; t < OrderedKeys.Count; t++)
        {
            var table = OrderedKeys[t];
            var cells = new long[table.Keys.Count];
            var cursors = new int[cells.Length];
            for (int k = 0; k < cells.Length; k++)
            {
                var (kn, ka) = table.Keys[k];
                cells[k] = table.Functors
                    ? env.FunctorCell(Functor(kn, ka))
                    : env.AtomCell(AtomTable.Intern(localName is null ? kn : localName(kn)!, permanent: true).Id);
                cursors[k] = table.Cursors[k];
            }
            Array.Sort(cells, cursors);
            orderedCells[t] = cells;
            orderedCursors[t] = cursors;
        }

        var bytes = (byte[])Bytes.Clone();
        foreach (var r in Relocations)
        {
            long value;
            switch (r.Kind)
            {
                case WasmRelocKind.OrderedKey:
                case WasmRelocKind.OrderedCursor:
                    if ((uint)r.Arity >= (uint)orderedCells.Length
                        || (uint)r.Offset >= (uint)orderedCells[r.Arity].Length)
                    { reason = $"an ordered key of table {r.Arity}, rank {r.Offset}, the module has not"; return false; }
                    value = r.Kind == WasmRelocKind.OrderedKey
                        ? orderedCells[r.Arity][r.Offset] : orderedCursors[r.Arity][r.Offset];
                    break;
                case WasmRelocKind.Marker:
                    value = biasByName.TryGetValue((r.Name, r.Arity), out int markerBias)
                        ? env.EncodeBp(fidByName[(r.Name, r.Arity)], markerBias + r.Offset) : 0;
                    break;
                case WasmRelocKind.CallTarget:
                    value = env.EncodeCallTarget(Functor(r.Name, r.Arity));
                    break;
                case WasmRelocKind.Address:
                    value = biasByName.TryGetValue((r.Name, r.Arity), out int addressBias)
                        ? env.EncodeAddress(addressBias + r.Offset) : 0;
                    break;
                case WasmRelocKind.Builtin:
                    if (!env.TryGetBuiltin(Functor(r.Name, r.Arity), out int id))
                    { reason = $"builtin {r.Name}/{r.Arity} is missing"; return false; }
                    value = env.EncodeBuiltinId(id, r.Offset);
                    break;
                case WasmRelocKind.Atom:
                    value = env.AtomCell(AtomTable.Intern(
                        localName is null ? r.Name : localName(r.Name)!, permanent: true).Id);
                    break;
                case WasmRelocKind.Functor:
                    value = env.FunctorCell(Functor(r.Name, r.Arity));
                    break;
                case WasmRelocKind.ModuleId:
                    value = env.EncodeModuleId(moduleId);
                    break;
                default:
                    reason = $"unknown relocation kind {r.Kind}"; return false;
            }
            int width = r.Wide ? CellWidth : IntWidth;
            foreach (int at in r.Sites) WritePaddedLeb(bytes, at, value, width);
            foreach (int at in r.DataSites) BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at, 8), value);
        }

        var entryCursors = new Dictionary<int, int>(Members.Count);
        var cursorByAddress = new Dictionary<int, int>();
        foreach (var m in Members)
        {
            if (!fidByName.TryGetValue((m.Name, m.Arity), out int fid)) continue;
            int bias = biasByName[(m.Name, m.Arity)];
            foreach (var (off, cursor) in m.CursorByOffset)
            {
                cursorByAddress[bias + off] = cursor;
                if (off == 0) entryCursors[fid] = cursor;
            }
        }
        var callSites = new Dictionary<(int, int), int>(CallSites.Count);
        foreach (var (cn, ca, en, ea) in CallSites)
            callSites[(Functor(cn, ca), Functor(en, ea))] = 1;
        entry = new WasmGroupEntry(bytes, entryCursors, cursorByAddress, RegisterDemand,
                                   callSites, moduleId);
        reason = entryAddressByFid.Count == Members.Count
            ? $"{Members.Count} predicates"
            : $"{entryAddressByFid.Count} of {Members.Count} predicates";
        return true;
    }

    // ---- serialization ----

    /// <summary>The mailbox ABI's fingerprint mixed with the evidence
    /// layout: the record's fields and the form flags, by name and value.
    /// A module baked with another evidence layout would misread every
    /// field after the first one that moved, and a library bundle kept on
    /// disk outlives the engine that baked it. Computed, like the ABI's.
    /// </summary>
    internal static readonly ulong FormatStamp = ComputeFormatStamp();

    private static ulong ComputeFormatStamp()
    {
        const ulong prime = 1099511628211UL;
        ulong h = WasmAbi.Fingerprint;
        void Mix(string text, long value)
        {
            foreach (char c in text) { h ^= c; h *= prime; }
            h ^= (ulong)value; h *= prime;
        }
        // Constructor order is the wire order.
        foreach (var p in typeof(WasmBuiltinEvidence).GetConstructors()[0].GetParameters())
            Mix(p.ParameterType.Name + " " + p.Name, p.Position);
        foreach (var name in Enum.GetNames(typeof(WasmInlineForms)))
            Mix(name, (int)Enum.Parse(typeof(WasmInlineForms), name));
        // A relocation's wire form: its sites in the code, then in the data.
        Mix("WasmRelocation Sites DataSites", 2);
        foreach (var name in Enum.GetNames(typeof(WasmRelocKind)))
            Mix(name, Convert.ToInt32(Enum.Parse(typeof(WasmRelocKind), name)));
        Mix("OrderedKeys", 1);
        // A name may be a helper's portable one (WasmPortableNames).
        Mix("portable helper names", 1);
        Mix("SnapshotDigest", 1);
        Mix("Refused", 1);
        Mix("InstallsInPart", 1);
        return h;
    }

    /// <summary>Whether <paramref name="module"/> is a relocatable module
    /// this engine reads: one baked with its <see cref="FormatStamp"/>. A
    /// host that keeps the bundles it compiles asks as it loads one: a
    /// module of another build is refused at every install, and its library
    /// would run from what the tier compiles for itself at every load.</summary>
    public static bool IsCurrent(ReadOnlySpan<byte> module)
        => module.Length >= 12
           && BinaryPrimitives.ReadUInt32LittleEndian(module) == Magic
           && BinaryPrimitives.ReadUInt64LittleEndian(module.Slice(4)) == FormatStamp;

    public void Write(Stream stream) => Write(stream, Relocations, Builtins);

    // With substituted tables: how a test forges a tampered file.
    internal void Write(Stream stream, IReadOnlyList<WasmRelocation> relocations,
                        IReadOnlyList<WasmBuiltinEvidence> builtins)
    {
        var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        // The mailbox ABI stamp: a module compiled against another layout
        // would read shifted slots with no error anywhere downstream.
        w.Write(FormatStamp);
        w.Write(RegisterDemand);
        w.Write(SnapshotDigest);
        w.Write(Bytes.Length); w.Write(Bytes);
        w.Write(Members.Count);
        foreach (var m in Members)
        {
            w.Write(m.Name); w.Write(m.Arity); w.Write(m.Shape);
            w.Write(m.CursorByOffset.Count);
            foreach (var (off, cursor) in m.CursorByOffset) { w.Write(off); w.Write(cursor); }
        }
        w.Write(relocations.Count);
        foreach (var r in relocations)
        {
            w.Write((byte)r.Kind); w.Write(r.Name); w.Write(r.Arity); w.Write(r.Offset);
            w.Write(r.Wide);
            w.Write(r.Sites.Length);
            foreach (int s in r.Sites) w.Write(s);
            w.Write(r.DataSites.Length);
            foreach (int s in r.DataSites) w.Write(s);
        }
        w.Write(builtins.Count);
        foreach (var b in builtins)
        {
            w.Write(b.Name); w.Write(b.Arity); w.Write(b.Found); w.Write(b.Direct);
            w.Write(b.InlineUnify); w.Write(b.InlineCompare); w.Write(b.Negated);
            w.Write((byte)b.TypeTest); w.Write(b.InlineGetAttr);
            w.Write(b.InlineMetaCall); w.Write(b.InlineAppend);
            w.Write(b.InlineBarrierCall);
            w.Write((int)b.Forms); w.Write(b.MetaCallAppended);
        }
        w.Write(CallSites.Count);
        foreach (var (cn, ca, en, ea) in CallSites)
        { w.Write(cn); w.Write(ca); w.Write(en); w.Write(ea); }
        w.Write(Refused.Count);
        foreach (var (name, arity, reason) in Refused)
        { w.Write(name); w.Write(arity); w.Write(reason); }
        w.Write(InstallsInPart);
        w.Write(OrderedKeys.Count);
        foreach (var t in OrderedKeys)
        {
            w.Write(t.Functors);
            w.Write(t.Keys.Count);
            for (int k = 0; k < t.Keys.Count; k++)
            {
                w.Write(t.Keys[k].Name); w.Write(t.Keys[k].Arity); w.Write(t.Cursors[k]);
            }
        }
        w.Flush();
    }

    public byte[] ToBytes()
    {
        var ms = new MemoryStream();
        Write(ms);
        return ms.ToArray();
    }

    public static WasmRelocatableModule Read(Stream stream)
    {
        var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (r.ReadUInt32() != Magic)
            throw new InvalidDataException("not a relocatable wasm module");
        if (r.ReadUInt64() != FormatStamp)
            throw new InvalidDataException(
                "wasm module was baked against a different engine mailbox ABI"
                + " or builtin evidence layout -- rebake the bundle: installed"
                + " as-is it would read the wrong mailbox slots, or misread"
                + " the evidence, with nothing to catch it");
        var m = new WasmRelocatableModule { RegisterDemand = r.ReadInt32() };
        m.SnapshotDigest = r.ReadString();
        m.Bytes = r.ReadBytes(r.ReadInt32());
        int n = r.ReadInt32();
        var members = new List<WasmRelocatableMember>(n);
        for (int i = 0; i < n; i++)
        {
            string name = r.ReadString(); int arity = r.ReadInt32(); ulong shape = r.ReadUInt64();
            int k = r.ReadInt32();
            var cursors = new List<(int, int)>(k);
            for (int j = 0; j < k; j++) cursors.Add((r.ReadInt32(), r.ReadInt32()));
            members.Add(new WasmRelocatableMember(name, arity, cursors, shape));
        }
        m.Members = members;
        n = r.ReadInt32();
        var relocs = new List<WasmRelocation>(n);
        for (int i = 0; i < n; i++)
        {
            var kind = (WasmRelocKind)r.ReadByte();
            string name = r.ReadString(); int arity = r.ReadInt32(); int off = r.ReadInt32();
            bool wide = r.ReadBoolean();
            var sites = new int[r.ReadInt32()];
            for (int j = 0; j < sites.Length; j++) sites[j] = r.ReadInt32();
            var dataSites = new int[r.ReadInt32()];
            for (int j = 0; j < dataSites.Length; j++) dataSites[j] = r.ReadInt32();
            relocs.Add(new WasmRelocation(kind, name, arity, off, wide) { Sites = sites, DataSites = dataSites });
        }
        m.Relocations = relocs;
        n = r.ReadInt32();
        var builtins = new List<WasmBuiltinEvidence>(n);
        for (int i = 0; i < n; i++)
            builtins.Add(new WasmBuiltinEvidence(r.ReadString(), r.ReadInt32(), r.ReadBoolean(),
                r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean(),
                (WasmTypeTest)r.ReadByte(), r.ReadBoolean(), r.ReadBoolean(),
                r.ReadBoolean(), r.ReadBoolean(), (WasmInlineForms)r.ReadInt32(),
                r.ReadInt32()));
        m.Builtins = builtins;
        n = r.ReadInt32();
        var sites2 = new List<(string, int, string, int)>(n);
        for (int i = 0; i < n; i++)
            sites2.Add((r.ReadString(), r.ReadInt32(), r.ReadString(), r.ReadInt32()));
        m.CallSites = sites2;
        n = r.ReadInt32();
        var refused = new List<(string, int, string)>(n);
        for (int i = 0; i < n; i++)
            refused.Add((r.ReadString(), r.ReadInt32(), r.ReadString()));
        m.Refused = refused;
        m.InstallsInPart = r.ReadBoolean();
        n = r.ReadInt32();
        var ordered = new List<WasmOrderedKeys>(n);
        for (int i = 0; i < n; i++)
        {
            bool functors = r.ReadBoolean();
            int k = r.ReadInt32();
            var keys = new (string, int)[k];
            var cursors = new int[k];
            for (int j = 0; j < k; j++)
            {
                keys[j] = (r.ReadString(), r.ReadInt32());
                cursors[j] = r.ReadInt32();
            }
            ordered.Add(new WasmOrderedKeys(functors, keys, cursors));
        }
        m.OrderedKeys = ordered;
        return m;
    }
}
