namespace Shumway.Compiler.Il;

/// <summary>
/// What kind of build-time identifier a patch site references.
/// Determines how the runtime value is computed from the (name, arity)
/// pair at LoadBundle time.
/// </summary>
public enum IlPatchKind : byte
{
    /// <summary>Atom id — emitted by <c>PutAtom</c>, <c>GetAtom</c>,
    /// <c>UnifyAtom</c>, and the indexed-atom dispatch
    /// comparand. Resolved as <c>AtomTable.Intern(Name).Id</c>.</summary>
    Atom = 1,

    /// <summary>Functor id — emitted by <c>PutStructure</c>,
    /// <c>GetStructure</c>, and the <c>Call</c> / <c>Execute</c> resolve
    /// helpers. Resolved as <c>FunctorTable.Intern(AtomTable.Intern(Name).Id, Arity)</c>.</summary>
    Functor = 2,

    /// <summary>Resume marker — the int the IL caller writes
    /// into <c>engine.Cp</c> before tail-calling a non-tail callee. The
    /// marker encodes <c>(owner-functor-id, cursor)</c>; only the functor
    /// id needs runtime remapping, the cursor is owner-local.</summary>
    ResumeMarker = 3,

    /// <summary>Builtin registry id — emitted by the <c>CallBuiltin</c> /
    /// <c>ExecuteBuiltin</c> dispatch: the store of the builtin an error names,
    /// and the lookup (<c>GetById(id).Impl</c>) of a builtin that is not the
    /// engine's own; an engine builtin is a direct call to its method. Registry
    /// ids are assigned in registration order, which concurrent engine
    /// construction in the building process can shuffle — a baked absolute
    /// id then dispatches a different builtin in the loading process (the
    /// cross-process bundle flake: type_error(evaluable)/fd_bound/
    /// '$native_run' zoo). Resolved by (Name, Arity) through
    /// <c>BuiltinsRegistry.TryGetByFunctor</c>, exactly like the bytecode
    /// codec's builtin-ref table already does for Tier-0.</summary>
    Builtin = 4,

    /// <summary>ADR-063: an image id of <c>put_blit</c>. The site carries
    /// the image itself (<see cref="IlPatchSite.Image"/>); the loader
    /// interns it in the engine's image pool and bakes the id it gets, the
    /// id the bytecode's remap gives the same image.</summary>
    Image = 5,

    /// <summary>The first marker of a region's run of cursors, <see
    /// cref="IlPatchSite.Cursor"/> onwards, <see cref="IlPatchSite.Count"/> of
    /// them: <c>Activation.ReserveResumeMarkerRange</c> at load, -1 when the run
    /// is not consecutive in the loading process. The loader reserves every run
    /// of a module before it interns any marker of it.</summary>
    ResumeMarkerRange = 6,

    /// <summary>The store of the builtin an error names, with the place of the
    /// call (<c>Activation.EncodeBuiltinSite</c>): the builtin by name and
    /// arity, as <see cref="Builtin"/>, and <see cref="IlPatchSite.Frames"/>.</summary>
    BuiltinSite = 7,
}

/// <summary>
/// One IL constant the persisted .dll baked at build time but needs to
/// hold a runtime-process value at load time. The emit pipeline writes a
/// unique sentinel int (in a reserved range) at the IL site; the post-
/// Save PE scan locates the four-byte int operand of the corresponding
/// <c>ldc.i4</c> instruction and records its absolute byte offset within
/// the .dll bytes. <see cref="PrologEngine.LoadBundle"/> walks the patch
/// list, looks up the runtime id for each <c>(Name, Arity)</c>, and
/// overwrites the four bytes at <see cref="AbsoluteByteOffset"/> before
/// calling <c>Assembly.Load</c>.
/// </summary>
public sealed class IlPatchSite
{
    /// <summary>The unique sentinel emitted into the IL as the
    /// <c>ldc.i4</c> operand. Used to locate the patch site by scanning
    /// the saved PE bytes — each sentinel value occurs exactly once.</summary>
    public required int Sentinel { get; init; }

    public required IlPatchKind Kind { get; init; }

    /// <summary>The atom name (for <see cref="IlPatchKind.Atom"/>) or
    /// the functor name (for <see cref="IlPatchKind.Functor"/> and
    /// <see cref="IlPatchKind.ResumeMarker"/>).</summary>
    public required string Name { get; init; }

    /// <summary>The functor arity. Unused for <see cref="IlPatchKind.Atom"/>.</summary>
    public required int Arity { get; init; }

    /// <summary>The forward-resume cursor — only meaningful for
    /// <see cref="IlPatchKind.ResumeMarker"/>. Combined with the runtime
    /// functor id via <c>Activation.EncodeResumeMarker</c> to compute the
    /// runtime marker value.</summary>
    public int Cursor { get; init; }

    /// <summary>The number of cursors of a <see cref="IlPatchKind.ResumeMarkerRange"/>
    /// run, from <see cref="Cursor"/> on.</summary>
    public int Count { get; init; }

    /// <summary>For <see cref="IlPatchKind.BuiltinSite"/>: the predicate whose
    /// code makes the call and the pc of it, then each predicate that code is
    /// compiled into.</summary>
    public IReadOnlyList<(string Name, int Arity, int Pc)>? Frames { get; init; }

    /// <summary>The image, for <see cref="IlPatchKind.Image"/> (ADR-063).</summary>
    public Shumway.Core.TermImage? Image { get; init; }

    /// <summary>The absolute byte offset within the saved PE bytes
    /// where the four-byte int operand lives. Filled by the post-Save
    /// scan in <see cref="PersistedIlBuilder.Build"/>.</summary>
    public int AbsoluteByteOffset { get; set; }
}

/// <summary>
/// Per-persisted-method runtime-binding info. Each emitted method
/// represents one Prolog predicate; <see cref="PrologEngine.LoadBundle"/>
/// reads this list, interns each <c>(Name, Arity)</c> in the current
/// process, and registers the resolved delegate under the
/// <em>runtime</em> functor id. Without this the delegate would be
/// keyed off the build-time functor id baked into the method name,
/// which drifts across processes.
/// </summary>
public sealed class IlPersistedEntry
{
    public required int Slot { get; init; }
    public required string Name { get; init; }
    public required int Arity { get; init; }
    public required string MethodName { get; init; }

    /// <summary>Serialised WAM-independent dispatch graph for an indexed
    /// predicate (<see cref="IndexGraphCodec"/>); empty/absent for a
    /// self-contained shape. Registered at LoadBundle so a stripped indexed
    /// predicate dispatches without a WAM body.</summary>
    public byte[]? IndexGraph { get; init; }

    /// <summary>For a region method, the non-root members' external-entry
    /// cursor table: <c>(memberFunctorName, arity, entryCursor)</c> per absorbed member
    /// (the <c>RegionCursorKind.MemberEntry</c> cursors in the method's dispatch
    /// switch). Name-relative like <see cref="Name"/>. LoadBundle uses it to alias a
    /// member with no standalone form (no own IL, WAM stripped) to
    /// <c>EncodeResumeMarker(thisEntry'sRuntimeFid, entryCursor)</c> in
    /// <c>CurrentFunctorAddresses</c>, so a by-fid call dispatches into the region at
    /// that member. Null/empty for a non-region method.</summary>
    public IReadOnlyList<(string Name, int Arity, int Cursor)>? RegionMembers { get; init; }

    /// <summary>ADR-061: the predicate's continuation methods in the assembly,
    /// which the loader binds under the runtime functor id; null for none.</summary>
    public IlPredicateCompiler.CpsLayout? Cps { get; init; }

    /// <summary>ADR-049: the method wakes where Tier-0 does; else the engine
    /// wakes at its returns.</summary>
    public bool Wakes { get; init; }

    /// <summary>ADR-061: what compiling the predicate's code costs: the IL
    /// bytes of its methods. The loader weighs it against the predicate's calls.</summary>
    public int Cost { get; init; }

    /// <summary>ADR-061: the clauses a call tries one after the other in the
    /// predicate's bytecode: all of them when no index picks among them, one
    /// otherwise. The loader weighs a call by it.</summary>
    public int Tries { get; init; } = 1;

    /// <summary>ADR-023: for a dynamic predicate's snapshot, the clauses it was
    /// compiled from; zero for any other predicate. The snapshot stands for the
    /// predicate only while those are all it has.</summary>
    public int SnapshotClauses { get; init; }

    /// <summary>ADR-015, amendment of 2026-12-07: for a dynamic predicate's
    /// snapshot, pairs of the cursor of a choice point of its own and the
    /// place of the clause it tries; null for none. Under arity_compat a call
    /// that leaves one moves to the live chain when the predicate changes.</summary>
    public int[]? SnapshotAlternatives { get; init; }

    /// <summary>The predicate is in several methods
    /// (docs/design/region-jit-limits.md); null for one.
    /// <see cref="MethodName"/> is then its first part.</summary>
    public IlPersistedParts? Parts { get; init; }
}

/// <summary>A predicate a bundle holds in parts: what the loader needs to bind
/// them and build the head callers run.</summary>
public sealed class IlPersistedParts
{
    /// <summary>The parts' methods, in order. The delegate of part j takes
    /// slot j + 1 after the predicate's, which is the head's.</summary>
    public required string[] Methods { get; init; }

    /// <summary>The index graph the head decides over
    /// (<see cref="IndexGraphCodec"/>); null for a chain with no index.</summary>
    public byte[]? Graph { get; init; }

    /// <summary>By node of the graph: the part that has it.</summary>
    public int[]? PartOfNode { get; init; }

    /// <summary>By node of the graph: its cursor in that part.</summary>
    public int[]? CursorOfNode { get; init; }
}

public static class IlPersistedEntryCodec
{
    public const uint Magic = 0x534C4950u; // "PILS"

    public static byte[] Encode(IReadOnlyList<IlPersistedEntry> entries)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        bw.Write(Magic);
        bw.Write((uint)entries.Count);
        foreach (var e in entries)
        {
            bw.Write(e.Slot);
            bw.Write(e.Arity);
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(e.Name);
            bw.Write((uint)nameBytes.Length);
            bw.Write(nameBytes);
            byte[] methodBytes = System.Text.Encoding.UTF8.GetBytes(e.MethodName);
            bw.Write((uint)methodBytes.Length);
            bw.Write(methodBytes);
            byte[] graph = e.IndexGraph ?? System.Array.Empty<byte>();
            bw.Write((uint)graph.Length);
            bw.Write(graph);
            // Region member-entry cursor table (0 for non-region methods).
            var members = e.RegionMembers;
            bw.Write((uint)(members?.Count ?? 0));
            if (members is not null)
                foreach (var (mName, mArity, mCursor) in members)
                {
                    byte[] mNameBytes = System.Text.Encoding.UTF8.GetBytes(mName);
                    bw.Write((uint)mNameBytes.Length);
                    bw.Write(mNameBytes);
                    bw.Write(mArity);
                    bw.Write(mCursor);
                }
            bw.Write(e.Wakes);
            bw.Write(e.Cost);
            bw.Write(e.Tries);
            bw.Write(e.SnapshotClauses);
            var alternatives = e.SnapshotAlternatives;
            bw.Write((uint)(alternatives?.Length ?? 0));
            if (alternatives is not null)
                foreach (int v in alternatives) bw.Write(v);
            var cps = e.Cps;
            bw.Write((uint)(cps?.Methods.Length ?? 0));
            if (cps is not null)
            {
                bw.Write(cps.AltField);
                foreach (var (cursor, method) in cps.Methods)
                {
                    bw.Write(cursor);
                    bw.Write(method);
                }
                bw.Write((uint)cps.Alternatives.Length);
                foreach (int c in cps.Alternatives) bw.Write(c);
            }
            var parts = e.Parts;
            bw.Write((uint)(parts?.Methods.Length ?? 0));
            if (parts is not null)
            {
                foreach (string method in parts.Methods) bw.Write(method);
                byte[] partsGraph = parts.Graph ?? System.Array.Empty<byte>();
                bw.Write((uint)partsGraph.Length);
                bw.Write(partsGraph);
                int nodes = parts.PartOfNode?.Length ?? 0;
                bw.Write((uint)nodes);
                for (int n = 0; n < nodes; n++)
                {
                    bw.Write(parts.PartOfNode![n]);
                    bw.Write(parts.CursorOfNode![n]);
                }
            }
        }
        bw.Flush();
        return ms.ToArray();
    }

    public static List<IlPersistedEntry> Decode(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return new List<IlPersistedEntry>();
        using var ms = new MemoryStream(bytes, writable: false);
        using var br = new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        uint magic = br.ReadUInt32();
        if (magic != Magic)
            throw new InvalidDataException(
                $"IL persisted-entry table magic mismatch (got 0x{magic:X8}, expected 0x{Magic:X8}).");
        uint count = br.ReadUInt32();
        var result = new List<IlPersistedEntry>((int)count);
        for (uint i = 0; i < count; i++)
        {
            int slot = br.ReadInt32();
            int arity = br.ReadInt32();
            uint nameLen = br.ReadUInt32();
            string name = System.Text.Encoding.UTF8.GetString(br.ReadBytes((int)nameLen));
            uint methodLen = br.ReadUInt32();
            string methodName = System.Text.Encoding.UTF8.GetString(br.ReadBytes((int)methodLen));
            uint graphLen = br.ReadUInt32();
            byte[]? graph = graphLen == 0 ? null : br.ReadBytes((int)graphLen);
            uint memberCount = br.ReadUInt32();
            List<(string, int, int)>? members = null;
            if (memberCount > 0)
            {
                members = new List<(string, int, int)>((int)memberCount);
                for (uint m = 0; m < memberCount; m++)
                {
                    uint mNameLen = br.ReadUInt32();
                    string mName = System.Text.Encoding.UTF8.GetString(br.ReadBytes((int)mNameLen));
                    int mArity = br.ReadInt32();
                    int mCursor = br.ReadInt32();
                    members.Add((mName, mArity, mCursor));
                }
            }
            bool wakes = br.ReadBoolean();
            int cost = br.ReadInt32();
            int tries = br.ReadInt32();
            int snapshotClauses = br.ReadInt32();
            int[]? snapshotAlternatives = null;
            uint alternativeCount = br.ReadUInt32();
            if (alternativeCount > 0)
            {
                snapshotAlternatives = new int[alternativeCount];
                for (int a = 0; a < snapshotAlternatives.Length; a++) snapshotAlternatives[a] = br.ReadInt32();
            }
            IlPredicateCompiler.CpsLayout? cps = null;
            uint cpsMethods = br.ReadUInt32();
            if (cpsMethods > 0)
            {
                string altField = br.ReadString();
                var methods = new (int, string)[cpsMethods];
                for (int m = 0; m < methods.Length; m++)
                    methods[m] = (br.ReadInt32(), br.ReadString());
                var alternatives = new int[br.ReadUInt32()];
                for (int a = 0; a < alternatives.Length; a++) alternatives[a] = br.ReadInt32();
                cps = new IlPredicateCompiler.CpsLayout
                {
                    Methods = methods, Alternatives = alternatives, AltField = altField,
                };
            }
            IlPersistedParts? parts = null;
            uint partCount = br.ReadUInt32();
            if (partCount > 0)
            {
                var partMethods = new string[partCount];
                for (int m = 0; m < partMethods.Length; m++) partMethods[m] = br.ReadString();
                uint partsGraphLen = br.ReadUInt32();
                byte[]? partsGraph = partsGraphLen == 0 ? null : br.ReadBytes((int)partsGraphLen);
                uint nodes = br.ReadUInt32();
                int[]? partOfNode = null, cursorOfNode = null;
                if (nodes > 0)
                {
                    partOfNode = new int[nodes];
                    cursorOfNode = new int[nodes];
                    for (int n = 0; n < partOfNode.Length; n++)
                    {
                        partOfNode[n] = br.ReadInt32();
                        cursorOfNode[n] = br.ReadInt32();
                    }
                }
                parts = new IlPersistedParts
                {
                    Methods = partMethods, Graph = partsGraph,
                    PartOfNode = partOfNode, CursorOfNode = cursorOfNode,
                };
            }
            result.Add(new IlPersistedEntry
            {
                Slot = slot,
                Name = name,
                Arity = arity,
                MethodName = methodName,
                IndexGraph = graph,
                RegionMembers = members,
                Wakes = wakes,
                Cost = cost,
                Tries = tries,
                SnapshotClauses = snapshotClauses,
                SnapshotAlternatives = snapshotAlternatives,
                Cps = cps,
                Parts = parts,
            });
        }
        return result;
    }
}

/// <summary>
/// Wire format for the per-bundle-entry patch table. Layout (all little-
/// endian):
/// <code>
///   uint32 count
///   for each:
///     int32  AbsoluteByteOffset
///     int32  Sentinel (debug / verification only)
///     byte   Kind
///     int32  Arity
///     int32  Cursor
///     int32  NameLength
///     bytes  Name (UTF-8)
/// </code>
/// </summary>
public static class IlPatchSiteCodec
{
    /// <summary>Magic prefix so a stale reader that finds a V2 (no patch
    /// table) bundle followed by garbage doesn't misinterpret it as a
    /// patch table.</summary>
    public const uint Magic = 0x53494C50u; // "PLIS" little-endian = bytes P L I S

    /// <summary>Sentinel range used by the emit pipeline. Sentinels are
    /// assigned sequentially starting at <see cref="SentinelBase"/>; any
    /// value &gt;= base and &lt; base+0x10_0000 may be a patch sentinel.
    /// The range is chosen to be a large positive int (so the emitter uses the
    /// 5-byte long form of <c>ldc.i4</c>) and well outside the typical
    /// atom-id / functor-id range an unpatched bundle would naturally use.</summary>
    public const int SentinelBase = 0x7E000000;
    public const int SentinelLimit = SentinelBase + 0x10_0000; // 1M sites

    public static byte[] Encode(IReadOnlyList<IlPatchSite> sites)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        bw.Write(Magic);
        bw.Write((uint)sites.Count);
        foreach (var s in sites)
        {
            bw.Write(s.AbsoluteByteOffset);
            bw.Write(s.Sentinel);
            bw.Write((byte)s.Kind);
            bw.Write(s.Arity);
            bw.Write(s.Cursor);
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(s.Name);
            bw.Write((uint)nameBytes.Length);
            bw.Write(nameBytes);
            if (s.Kind == IlPatchKind.Image) Shumway.Core.TermImageCodec.Write(bw, s.Image!);
            if (s.Kind == IlPatchKind.ResumeMarkerRange) bw.Write(s.Count);
            if (s.Kind == IlPatchKind.BuiltinSite)
            {
                bw.Write(s.Frames!.Count);
                foreach (var (frameName, frameArity, framePc) in s.Frames)
                {
                    bw.Write(frameName);
                    bw.Write(frameArity);
                    bw.Write(framePc);
                }
            }
        }
        bw.Flush();
        return ms.ToArray();
    }

    public static List<IlPatchSite> Decode(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return new List<IlPatchSite>();
        using var ms = new MemoryStream(bytes, writable: false);
        using var br = new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        uint magic = br.ReadUInt32();
        if (magic != Magic)
            throw new InvalidDataException(
                $"IL patch table magic mismatch (got 0x{magic:X8}, expected 0x{Magic:X8}).");
        uint count = br.ReadUInt32();
        var result = new List<IlPatchSite>((int)count);
        for (uint i = 0; i < count; i++)
        {
            int offset = br.ReadInt32();
            int sentinel = br.ReadInt32();
            var kind = (IlPatchKind)br.ReadByte();
            int arity = br.ReadInt32();
            int cursor = br.ReadInt32();
            uint nameLength = br.ReadUInt32();
            byte[] nameBytes = br.ReadBytes((int)nameLength);
            string name = System.Text.Encoding.UTF8.GetString(nameBytes);
            Shumway.Core.TermImage? image = kind == IlPatchKind.Image ? Shumway.Core.TermImageCodec.Read(br) : null;
            int rangeCount = kind == IlPatchKind.ResumeMarkerRange ? br.ReadInt32() : 0;
            (string, int, int)[]? frames = null;
            if (kind == IlPatchKind.BuiltinSite)
            {
                frames = new (string, int, int)[br.ReadInt32()];
                for (int k = 0; k < frames.Length; k++)
                    frames[k] = (br.ReadString(), br.ReadInt32(), br.ReadInt32());
            }
            result.Add(new IlPatchSite
            {
                AbsoluteByteOffset = offset,
                Sentinel = sentinel,
                Kind = kind,
                Name = name,
                Arity = arity,
                Cursor = cursor,
                Count = rangeCount,
                Image = image,
                Frames = frames,
            });
        }
        return result;
    }
}
