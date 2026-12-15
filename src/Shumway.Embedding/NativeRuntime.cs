using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Interpreter;

namespace Shumway.Embedding;

/// <summary>
/// The native-interop runtime (extracted component): the ADR-022 interop
/// class binding, embedded native blocks, the per-engine native arena
/// (chunked bump allocator with mark/restore), loaded native libraries and
/// their prototypes, the per-functor call-resolution cache, native globals,
/// reftype slots and the native-inline context. Owned by a PrologEngine,
/// which forwards its public/internal surface; access is serialized by the
/// owning engine's contract.
/// </summary>
internal sealed class NativeRuntime
{

    // ADR-022 — the interop class whose public static methods back the C
    // functions called from embedded native `{...}` blocks. Defaults to
    // auto-discovering `Shumway.Native.Interop` across the loaded assemblies;
    // UseNativeInterop overrides it with an explicit class.
    private Dictionary<string, System.Reflection.MethodInfo>? _nativeInterop;

    /// <summary>Binds the class whose <c>public static</c> methods implement the
    /// C functions called from embedded native blocks (ADR-022). Call before
    /// consulting Arity sources that use <c>{...}</c> blocks. Without an explicit
    /// call the engine auto-discovers a class named <c>Shumway.Native.Interop</c>
    /// in the loaded assemblies.</summary>
    public void UseNativeInterop(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
        Type interopClass)
    {
        ArgumentNullException.ThrowIfNull(interopClass);
        _nativeInterop = interopClass
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .GroupBy(m => m.Name)
            .ToDictionary(g => g.Key, g => g.First());   // C has no overloading
    }

    /// <summary>Resolves a native-block C function name to its implementing
    /// method, auto-discovering <c>Shumway.Native.Interop</c> on first use if
    /// <see cref="UseNativeInterop"/> was never called. Returns null when no such
    /// method exists.</summary>
    internal System.Reflection.MethodInfo? ResolveNativeInterop(string name)
    {
        if (_nativeInterop is null)
        {
            AutoDiscoverInterop();
            _nativeInterop ??= new Dictionary<string, System.Reflection.MethodInfo>();
        }
        return _nativeInterop.TryGetValue(name, out var m) ? m : null;
    }

    /// <summary>Looks for a class named <c>Shumway.Native.Interop</c> across the
    /// loaded assemblies. Discovery by name cannot be made trim-safe — nothing
    /// statically references the class, so a trimmed build may not contain it.
    /// An application that relies on auto-discovery under trimming must root the
    /// class itself, or call <see cref="UseNativeInterop"/> explicitly, which is
    /// annotated and trim-safe.</summary>
    /// <para>Suppressed rather than propagated: the lookup degrades, it does not
    /// break. If trimming removed the class, no assembly reports it, the map stays
    /// empty and every native-block call reports an unresolved function — the same
    /// outcome as a program that never defined one. Propagating
    /// <c>RequiresUnreferencedCode</c> from here would mark consult itself as
    /// trim-unsafe for every program, including the vast majority that use no
    /// native blocks at all.</para>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Auto-discovery by type name degrades to 'no interop class' "
        + "when trimmed; callers that need it under trimming call UseNativeInterop "
        + "explicitly, which is annotated and trim-safe.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "The discovered type is handed straight to UseNativeInterop, "
        + "whose parameter is annotated; if trimming removed its methods the map "
        + "simply comes back empty, which is the same degradation.")]
    private void AutoDiscoverInterop()
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? t = null;
            try { t = asm.GetType("Shumway.Native.Interop"); } catch { }
            if (t is not null) { UseNativeInterop(t); break; }
        }
    }

    // ADR-022 item 1 — per-engine table of embedded native blocks, keyed by a
    // stable name. The `'$native_goal'(Text)` capture is rewritten to
    // `'$native_run'('$nb$…', V1..Vk)`; the `$native_run` builtin looks the block
    // up here by name (portable cross-process — the bytecode references the name,
    // not a synthesized-builtin id) and runs it. Populated at consult (in-process)
    // and at bundle load (from the serialized table).
    private readonly Dictionary<string, NativeBlockEntry> _nativeBlocks = new();




    // the per-engine native arena: a chunked unmanaged bump
    // allocator with mark/restore, serving every call-scoped native buffer a
    // `:- native` P/Invoke needs — out-scalar/out-string cells (D4), and now
    // (D1) the whole t_reftype graph: nodes, pars arrays and char* buffers.
    // The D1 measurement showed AllocHGlobal/FreeHGlobal was 96% of the
    // reftype marshal cost on a 50-element list (mat+free 92.9 of 96.7 µs
    // roundtrip); with the arena, Materialize bump-allocates and the entire
    // release is a mark restore — no graph walk, no per-node free.
    //
    // Safety contract (same as the recorded-allocations mode this replaces):
    // release frees exactly the memory we allocated for the call — a native
    // function that swapped a cstr/pars with its own allocator leaves our
    // (now unlinked) block to die with the mark and its foreign pointer is
    // never touched. Nested native calls compose via mark/restore; the
    // engine is single-threaded. Chunks are engine-lifetime (high-watermark
    // retention, like the WAM heap); an oversize request gets its own chunk.
    private readonly System.Collections.Generic.List<IntPtr> _nativeArenaChunks = new();
    private readonly System.Collections.Generic.List<int> _nativeArenaSizes = new();
    private int _nativeArenaChunk;
    private int _nativeArenaOffset;
    private const int NativeArenaChunkSize = 64 * 1024;

    internal long NativeScratchMark => ((long)_nativeArenaChunk << 32) | (uint)_nativeArenaOffset;

    internal void NativeScratchRelease(long mark)
    {
        _nativeArenaChunk = (int)(mark >> 32);
        _nativeArenaOffset = (int)(uint)mark;
    }

    /// <summary>Bump-allocates <paramref name="bytes"/> (8-byte aligned) of
    /// call-scoped native memory. Released wholesale by
    /// <see cref="NativeScratchRelease"/> with the mark taken at call entry.</summary>
    internal IntPtr NativeArenaAlloc(int bytes)
    {
        int aligned = (bytes + 7) & ~7;
        while (true)
        {
            if (_nativeArenaChunk == _nativeArenaChunks.Count)
            {
                int size = System.Math.Max(NativeArenaChunkSize, aligned);
                _nativeArenaChunks.Add(System.Runtime.InteropServices.Marshal.AllocHGlobal(size));
                _nativeArenaSizes.Add(size);
            }
            if (_nativeArenaOffset + aligned <= _nativeArenaSizes[_nativeArenaChunk])
            {
                IntPtr p = _nativeArenaChunks[_nativeArenaChunk] + _nativeArenaOffset;
                _nativeArenaOffset += aligned;
                return p;
            }
            _nativeArenaChunk++;
            _nativeArenaOffset = 0;
        }
    }

    // the per-dispatch block lookup keyed by atom id: '$native_run'
    // reads the block-name register as a raw atom cell (no Term materialization)
    // and probes this int-keyed cache instead of hashing the name string per call.
    // Populated lazily; cleared whenever a block is (re)registered.
    private readonly Dictionary<int, NativeBlockEntry> _nativeBlocksByAtomId = new();

    internal NativeBlockEntry? NativeBlockByAtomId(int atomId)
    {
        if (_nativeBlocksByAtomId.TryGetValue(atomId, out var hit)) return hit;
        var entry = NativeBlock(Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "");
        if (entry is not null) _nativeBlocksByAtomId[atomId] = entry;
        return entry;
    }

    internal void AddNativeBlock(string name,
        Shumway.Compiler.NativeC.NativeVar[] vars, Shumway.Compiler.NativeC.CStmt[] stmts,
        Shumway.Compiler.NativeC.NativeScalarGlobal[] scalarGlobals)
    {
        // Here, and not where a block is parsed: a bundle parses its blocks
        // again when it is loaded, and both come through this.
        stmts = Shumway.Compiler.NativeC.NativePointerLocals.Resolve(stmts, vars, IsNativeText);
        _nativeBlocks[name] = new NativeBlockEntry(vars, stmts, scalarGlobals);
        _nativeBlocksByAtomId.Clear();   // re-registration invalidates the id cache
    }

    // ADR-024 — the text encoding for char* marshalling to/from native t_reftype
    // structs (atom/string content + functor names), used by the materializer tier.
    // Default UTF-8 (the common native-C convention); set to Latin1 / a codepage to
    // match a particular native library. Must be a byte-oriented encoding.
    private System.Text.Encoding _nativeTextEncoding = NativeReftype.DefaultEncoding;

    /// <summary>The <c>char*</c> text encoding for the native materializer tier
    /// (ADR-024). Defaults to UTF-8; set it to match the native library you call.
    /// Must be byte-oriented (UTF-8 / ASCII / Latin1 / a codepage): native strings
    /// are NUL-terminated byte sequences, so an encoding that emits interior zero
    /// bytes for ordinary characters (UTF-16/32) would silently truncate every
    /// marshalled string — rejected here rather than corrupting at the call.</summary>
    public System.Text.Encoding NativeTextEncoding
    {
        get => _nativeTextEncoding;
        set
        {
            if (value is null) throw new System.ArgumentNullException(nameof(value));
            // Byte-oriented check: a plain ASCII character must encode to exactly
            // one byte with no embedded NUL. UTF-16 gives "A\0" (2 bytes), UTF-32
            // four — both would break single-NUL-terminated char* marshalling.
            byte[] probe = value.GetBytes("A");
            if (probe.Length != 1 || probe[0] == 0)
                throw new System.ArgumentException(
                    $"NativeTextEncoding must be a byte-oriented encoding (UTF-8, ASCII, "
                    + $"Latin1, or a single/multi-byte codepage); '{value.WebName}' encodes "
                    + "ASCII characters to multiple bytes and cannot represent NUL-terminated "
                    + "native char* strings.", nameof(value));
            _nativeTextEncoding = value;
        }
    }

    // ADR-024 — functor ids declared `:- native fn/N`: a native function using the
    // materializer protocol (P/Invoke or a managed Reftype snapshot) rather than a
    // plain .NET interop method.
    private readonly HashSet<int> _nativeFunctions = new();
    private readonly HashSet<string> _nativeFunctionNames = new();

    /// <summary>True if <paramref name="name"/>/<paramref name="arity"/> is a
    /// native function: declared <c>:- native</c>, or given a prototype in a
    /// <c>:- c</c> region, which names one function whatever a call passes
    /// (ADR-024, Arity amendment).</summary>
    internal bool IsNativeFunction(string name, int arity)
        => (_nativeFunctions.Count > 0
            && _nativeFunctions.Contains(FunctorTable.Intern(AtomTable.Intern(name).Id, arity)))
           || PrototypeOf(name) is not null;

    /// <summary>True if any <c>:- native</c> declaration uses
    /// <paramref name="name"/> (at any arity), or a <c>:- c</c> prototype does
    /// and a registered native library exports it — so the consult-time block
    /// validation does not require it to be a C# interop method. A function
    /// with a prototype that nothing provides yet is still refused there.</summary>
    internal bool IsNativeFunctionName(string name)
        => _nativeFunctionNames.Contains(name) || (PrototypeOf(name) is not null && IsExported(name));

    private bool IsExported(string name)
    {
        foreach (var lib in _nativeLibraries)
            if (System.Runtime.InteropServices.NativeLibrary.TryGetExport(lib, name, out _)) return true;
        return false;
    }

    // The prototype that makes a function native by itself. Not one of the
    // string intrinsics: a header may give those a prototype too, and they
    // are the engine's, never an export to look for.
    private Shumway.Compiler.NativeC.CPrototype? PrototypeOf(string name)
        => _nativePrototypes is not null && _nativePrototypes.TryGetValue(name, out var proto)
            && !Shumway.Compiler.NativeC.NativeBlockTyping.IsIntrinsic(name)
            ? proto : null;

    /// <summary>Marks <c>name/arity</c> as a `:- native` function (both the
    /// functor-id set and the name set the consult validation reads).</summary>
    internal void MarkNativeFunction(string name, int arity)
    {
        _nativeFunctions.Add(Shumway.Core.FunctorTable.Intern(
            Shumway.Core.AtomTable.Intern(name, permanent: true).Id, arity));
        _nativeFunctionNames.Add(name);
    }

    // ADR-024 — registered native libraries (handles) for `:- native` functions
    // resolved by P/Invoke; the `:- c` prototypes (signature) and typedefs collected
    // at consult; and the per-function resolution cache so a call resolves once
    // (C# interop method vs native export) and reuses the decision thereafter.
    private readonly System.Collections.Generic.List<IntPtr> _nativeLibraries = new();
    private System.Collections.Generic.Dictionary<string, Shumway.Compiler.NativeC.CPrototype>? _nativePrototypes;
    private System.Collections.Generic.Dictionary<string, Shumway.Compiler.NativeC.CType>? _nativeTypedefs;
    private readonly System.Collections.Generic.Dictionary<int, NativeResolution> _nativeCallCache = new();

    /// <summary>The consulted <c>:- c</c> typedef table, for the native-block code
    /// generators — a block-local declared via a typedef (`s: pchar`) must type as
    /// the resolved C type (char* → string model), matching the interpreter.</summary>
    internal System.Collections.Generic.IReadOnlyDictionary<string, Shumway.Compiler.NativeC.CType>? NativeTypedefsView
        => _nativeTypedefs;

    // ADR-024 — native libraries are loaded once per path for the process lifetime,
    // not once per engine. The OS maps a module once (LoadLibrary/dlopen refcounts),
    // so a per-engine Load would leak one refcount per engine under churn; this
    // process-global table makes the shared mapping explicit and deduplicates the
    // load. The handle is never freed — the mapping lives until the process exits.
    // (A global table guarded by a lock, like the atom / functor tables.)
    private static readonly System.Collections.Generic.Dictionary<string, IntPtr> _loadedNativeLibraries = new();
    private static readonly object _loadedNativeLibrariesLock = new();
    /// <summary>Test/diagnostic: the number of real <c>NativeLibrary.Load</c> calls
    /// (a distinct path is loaded once for the whole process).</summary>
    internal static int NativeLibraryLoadCount;

    /// <summary>ADR-024 — registers a native library (a C DLL/.so/.dylib) whose
    /// exported functions back <c>:- native</c> declarations resolved by P/Invoke.
    /// Call before querying; later registrations invalidate the resolution cache.
    /// The library is loaded once per path for the whole process and shared across
    /// engines (see the <c>_loadedNativeLibraries</c> note).</summary>
    public void UseNativeLibrary(string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        // Key by full path when it names an existing file (the --native-dll /
        // LoadBundle case); otherwise by the raw string (an OS-searched bare name).
        string key = System.IO.File.Exists(path) ? System.IO.Path.GetFullPath(path) : path;
        IntPtr h;
        lock (_loadedNativeLibrariesLock)
        {
            if (!_loadedNativeLibraries.TryGetValue(key, out h))
            {
                h = System.Runtime.InteropServices.NativeLibrary.Load(key);
                _loadedNativeLibraries[key] = h;
                System.Threading.Interlocked.Increment(ref NativeLibraryLoadCount);
            }
        }
        if (!_nativeLibraries.Contains(h)) _nativeLibraries.Add(h);
        ForgetNativeText();   // a library registered later may export one
        // ADR-024 — if the library provides the reftype allocator API
        // (newreftype/freepar/…), use it so a native function that builds sub-nodes
        // and the materializer share one heap (freepar can release the mixed graph).
        _nativeAllocator ??= NativeReftypeAllocator.TryResolve(h);
        _nativeCallCache.Clear();
    }

    private NativeReftypeAllocator? _nativeAllocator;

    /// <summary>The native library's reftype allocator, if one is registered — used
    /// to materialize/free reftype graphs through the library's own heap (ADR-024).</summary>
    internal NativeReftypeAllocator? NativeAllocator => _nativeAllocator;

    /// <summary>Collects the <c>:- c</c> prototypes + typedefs so a P/Invoke
    /// <c>:- native</c> call can derive its marshalling signature. Called at consult
    /// once the C symbol table is parsed.</summary>
    internal void RegisterNativePrototypes(System.Collections.Generic.IReadOnlyList<Shumway.Compiler.NativeC.CDecl> cDecls)
    {
        foreach (var d in cDecls)
            switch (d)
            {
                case Shumway.Compiler.NativeC.CPrototype p:
                    (_nativePrototypes ??= new())[p.Name] = p;
                    break;
                case Shumway.Compiler.NativeC.CTypedef td:
                    (_nativeTypedefs ??= new())[td.Alias] = td.Underlying;
                    break;
                case Shumway.Compiler.NativeC.CGlobalVar g:
                    // A definition, in any module, makes the global the
                    // program's: an extern elsewhere names that one, whichever
                    // registers first.
                    if (!g.IsExtern || _nativeGlobalDecls is null || !_nativeGlobalDecls.ContainsKey(g.Name))
                        (_nativeGlobalDecls ??= new())[g.Name] = g;
                    // ADR-022: a scalar starts at the value it is initialised
                    // with; one a block already wrote keeps what it has.
                    if (g.Initial is long initial && !g.IsArray)
                    {
                        if (ResolveTypedef(g.Type).Name is "float" or "double")
                            { if (!_nativeGlobalFloat.ContainsKey(g.Name)) _nativeGlobalFloat[g.Name] = initial; }
                        else
                            { if (!_nativeGlobalInt.ContainsKey(g.Name)) _nativeGlobalInt[g.Name] = initial; }
                    }
                    break;
            }
        _nativeCallCache.Clear();
        ForgetNativeText();
    }

    // ADR-022 (amendments of 2026-12-07 and 2026-12-09): a char array of a
    // `:- c` region, and an `extern` char pointer, is native memory, which the
    // C code reads and writes too. An array the program defines is a buffer
    // of this engine's. An `extern` one is the export of a registered native
    // library, or, for an array no library exports, a buffer of this engine's.
    private System.Collections.Generic.Dictionary<string, Shumway.Compiler.NativeC.CGlobalVar>? _nativeGlobalDecls;
    private System.Collections.Generic.Dictionary<string, NativeText?>? _nativeText;
    // The engine's buffers by global, kept when the declarations change: the
    // text a block wrote stays, and so does the address C was handed.
    private System.Collections.Generic.Dictionary<string, OwnedBuffer>? _ownedText;

    /// <summary>Where a text global lives. <see cref="IsPointer"/>: the
    /// address holds a <c>char*</c> (<c>extern char *x;</c>); else the text is
    /// at the address. <see cref="Capacity"/>: bytes the text may take with
    /// its NUL, when known.</summary>
    internal sealed class NativeText
    {
        public IntPtr Address;
        public bool IsPointer;
        public int Capacity;
        public OwnedBuffer? Owned;   // keeps the engine's buffer alive with the engine
    }

    /// <summary>A buffer of the engine's, freed with it.</summary>
    internal sealed class OwnedBuffer
    {
        public readonly IntPtr Pointer;
        public readonly int Size;

        // Only code that has the buffer's address sees its memory, and the
        // engine hands it out in one place (ExposeText). Until then the text
        // a block writes is kept here as it is, and the memory is not
        // written: encoding it on every MakeCString was most of what a block
        // that never calls C with the buffer cost.
        public string? Pending;
        public bool Exposed;

        public OwnedBuffer(int size)
        {
            Size = size;
            Pointer = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
            for (int i = 0; i < size; i++) System.Runtime.InteropServices.Marshal.WriteByte(Pointer, i, 0);
        }
        ~OwnedBuffer() => System.Runtime.InteropServices.Marshal.FreeHGlobal(Pointer);
    }

    /// <summary>The size of an unsized array no library exports.</summary>
    internal const int UnsizedBufferSize = 64 * 1024;

    /// <summary>True for a char array of a `:- c` region, defined or
    /// `extern`, and for an `extern` char pointer.</summary>
    internal bool IsNativeText(string name)
    {
        if (_nativeGlobalDecls is null || !_nativeGlobalDecls.TryGetValue(name, out var g))
            return false;
        var t = ResolveTypedef(g.Type);
        if (!Shumway.Compiler.NativeC.CScalars.IsCharacter(t.Name)) return false;
        return g.IsArray ? t.PointerDepth == 0 : g.IsExtern && t.PointerDepth == 1;
    }

    private Shumway.Compiler.NativeC.CType ResolveTypedef(Shumway.Compiler.NativeC.CType t)
    {
        int depth = t.PointerDepth;
        for (int guard = 0; guard < 16 && _nativeTypedefs is not null
             && _nativeTypedefs.TryGetValue(t.Name, out var u); guard++)
        {
            t = u;
            depth += u.PointerDepth;
        }
        return new Shumway.Compiler.NativeC.CType(t.Name, depth);
    }

    // Where each text global lives is found again after a change of the
    // declarations or of the libraries; a reference a compiled block holds
    // knows by this count that what it found is stale.
    private int _nativeTextEpoch;

    private void ForgetNativeText()
    {
        _nativeText?.Clear();
        _nativeTextEpoch++;
    }

    /// <summary>A text global as a compiled block names it: found once, and
    /// again only when the declarations or the libraries changed. A lookup by
    /// name on every call was most of what such a block cost.</summary>
    internal sealed class TextGlobalRef
    {
        public readonly string Name;
        internal NativeText? Text;
        internal int Epoch = -1;
        public TextGlobalRef(string name) => Name = name;
    }

    internal NativeText? NativeTextOf(TextGlobalRef global)
    {
        if (global.Epoch != _nativeTextEpoch)
        {
            global.Text = NativeTextOf(global.Name);
            global.Epoch = _nativeTextEpoch;
        }
        return global.Text;
    }

    /// <summary>The memory of a text global; null for one that is not, and
    /// for a char pointer no library exports.</summary>
    internal NativeText? NativeTextOf(string name)
    {
        if (_nativeText is not null && _nativeText.TryGetValue(name, out var known)) return known;
        if (!IsNativeText(name)) return null;
        _nativeText ??= new();
        var g = _nativeGlobalDecls![name];
        NativeText? found = null;
        // A definition is the program's memory, whatever a library exports
        // under the name.
        if (g.IsExtern)
            foreach (var lib in _nativeLibraries)
                if (System.Runtime.InteropServices.NativeLibrary.TryGetExport(lib, name, out IntPtr address))
                {
                    found = new NativeText { Address = address, IsPointer = !g.IsArray, Capacity = g.ArrayLength ?? 0 };
                    break;
                }
        if (found is null && g.IsArray)
        {
            int size = g.ArrayLength is > 0 and int n ? n : UnsizedBufferSize;
            var owned = OwnedTextBuffer(name, size);
            found = new NativeText { Address = owned.Pointer, Capacity = size, Owned = owned };
        }
        _nativeText[name] = found;
        return found;
    }

    // The buffer the global had, while it holds the size asked: a module that
    // names the array `extern` may load, and write, before the one that
    // defines it with its size. A larger one takes the text the old one held.
    private OwnedBuffer OwnedTextBuffer(string name, int size)
    {
        _ownedText ??= new();
        if (_ownedText.TryGetValue(name, out var had) && had.Size >= size) return had;
        var owned = new OwnedBuffer(size);
        if (had is not null)
        {
            for (int i = 0; i < had.Size; i++)
                System.Runtime.InteropServices.Marshal.WriteByte(owned.Pointer, i,
                    System.Runtime.InteropServices.Marshal.ReadByte(had.Pointer, i));
            owned.Pending = had.Pending;
            owned.Exposed = had.Exposed;
        }
        _ownedText[name] = owned;
        return owned;
    }

    /// <summary>The <c>char*</c> a text global stands for in C.</summary>
    internal static IntPtr TextPointer(NativeText x)
        => x.IsPointer ? System.Runtime.InteropServices.Marshal.ReadIntPtr(x.Address) : x.Address;

    internal string ReadNativeText(NativeText x)
    {
        if (x.Owned is { Pending: { } pending }) return pending;
        IntPtr p = TextPointer(x);
        return p == IntPtr.Zero ? string.Empty : NativeReftype.ReadString(p, NativeTextEncoding);
    }

    /// <summary>The <c>char*</c> of a text global for a native function: from
    /// here on C may read and write the memory at any time, so it holds the
    /// text now and every later write goes to it.</summary>
    internal IntPtr ExposeText(NativeText x)
    {
        if (x.Owned is { Exposed: false } owned)
        {
            owned.Exposed = true;
            if (owned.Pending is { } pending)
            {
                owned.Pending = null;
                WriteNativeText(x, pending, 0);
            }
        }
        return TextPointer(x);
    }

    // The engine runs a block on one thread: one buffer for the bytes of the
    // text on their way to memory, not a rented one per MakeCString.
    private byte[] _textScratch = new byte[512];

    // Characters that are one byte each, the same in every encoding the
    // engine takes for native text, and none of them the NUL that ends a C
    // string: the text as it is and the text read back from memory are one.
    private static bool IsPlainText(string text)
    {
        for (int i = 0; i < text.Length; i++)
            if (text[i] is '\0' or >= (char)0x80) return false;
        return true;
    }

    /// <summary>MakeCString into a text global: the encoded text and a NUL,
    /// within <paramref name="length"/> bytes (and the array's size). Answers
    /// the text the memory holds then: <paramref name="text"/> itself when it
    /// went in whole and unchanged.</summary>
    internal string WriteNativeText(NativeText x, string text, long length)
    {
        IntPtr p = TextPointer(x);
        if (p == IntPtr.Zero) return string.Empty;
        long room = length > 0 ? length : long.MaxValue;
        if (x.Capacity > 0 && x.Capacity < room) room = x.Capacity;
        bool plain = text.Length <= room - 1 && IsPlainText(text);
        if (x.Owned is { Exposed: false } unseen)
        {
            // Nobody else sees the memory yet: the text that fits whole and
            // reads back as itself is kept, and written when the address
            // first leaves (ExposeText).
            unseen.Pending = plain ? text : null;
            if (plain) return text;
        }
        if (CopyText(p, text, room) < 0) return string.Empty;
        return plain ? text : NativeReftype.ReadString(p, NativeTextEncoding);
    }

    /// <summary>ADR-024 (Arity amendment): MakeCString at an address the
    /// program holds, within <paramref name="length"/> bytes with the NUL (no
    /// bound for 0). Answers the bytes of text written.</summary>
    internal int WriteTextAt(IntPtr p, string text, long length)
        => CopyText(p, text, length > 0 ? length : long.MaxValue);

    // The encoded text and a NUL, within room bytes: the bytes of text, or -1
    // when not even the NUL fits.
    private int CopyText(IntPtr p, string text, long room)
    {
        var enc = NativeTextEncoding;
        int max = enc.GetMaxByteCount(text.Length);
        if (_textScratch.Length < max) _textScratch = new byte[System.Math.Max(max, _textScratch.Length * 2)];
        byte[] bytes = _textScratch;
        int encoded = enc.GetBytes(text, 0, text.Length, bytes, 0);
        int n = (int)System.Math.Min(encoded, room - 1);
        if (n < 0) return -1;
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, p, n);
        System.Runtime.InteropServices.Marshal.WriteByte(p, n, 0);
        return n;
    }

    /// <summary>The cached resolution of a <c>:- native</c> call — a C# interop
    /// method (managed snapshot) or a native export (P/Invoke). Resolved once per
    /// functor and reused.</summary>
    internal sealed class NativeResolution
    {
        public System.Reflection.MethodInfo? CsMethod;     // non-null → managed path
        public IntPtr NativeFn;                            // P/Invoke target
        public NativeCall.Signature? Signature;            // P/Invoke marshalling
    }

    internal NativeResolution ResolveNativeCall(string name, int arity)
    {
        // Permanent: the cache would answer for whatever name a dead atom's id
        // went to (ADR-003).
        int fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
        if (_nativeCallCache.TryGetValue(fid, out var cached)) return cached;
        var r = BuildNativeResolution(name, arity);
        _nativeCallCache[fid] = r;
        return r;
    }

    private NativeResolution BuildNativeResolution(string name, int arity)
    {
        // 1. A C# interop method → managed (snapshot) path.
        var m = ResolveNativeInterop(name);
        if (m is not null) return new NativeResolution { CsMethod = m };

        // 2. A native export from a registered library → P/Invoke path.
        IntPtr fn = IntPtr.Zero;
        foreach (var lib in _nativeLibraries)
            if (System.Runtime.InteropServices.NativeLibrary.TryGetExport(lib, name, out fn))
                break;
        if (fn != IntPtr.Zero)
        {
            if (_nativePrototypes is null || !_nativePrototypes.TryGetValue(name, out var proto))
                throw new System.InvalidOperationException(
                    $":- native '{name}': no ':- c' prototype found to derive its native signature.");
            var sig = NativeCall.FromPrototype(proto,
                _nativeTypedefs ?? new System.Collections.Generic.Dictionary<string, Shumway.Compiler.NativeC.CType>());
            return new NativeResolution { NativeFn = fn, Signature = sig };
        }
        throw new System.InvalidOperationException(
            $"native function '{name}/{arity}' is not a public static method of the interop class and is "
            + "not exported by any registered native library (UseNativeLibrary).");
    }

    // ADR-022 — per-engine persistent storage for scalar `:- c` globals (a plain
    // int/long/float/double global, as opposed to a char*/reftype holder). Like
    // _reftypeSlots these persist across calls/queries — Arity static-storage
    // semantics. A native block seeds its value on entry and writes it through on
    // every assignment. Plain CLR values, heap-independent, so they survive query
    // teardown.
    private readonly Dictionary<string, long> _nativeGlobalInt = new();
    private readonly Dictionary<string, double> _nativeGlobalFloat = new();

    /// <summary>Reads an integer scalar `:- c` native global's persistent value
    /// (0 if never written). Public so runtime Expression / Tier-1 IL native-block
    /// codegen can emit a direct call.</summary>
    public long GetNativeGlobalInt(string name)
        => _nativeGlobalInt.TryGetValue(name, out var v) ? v : 0L;
    /// <summary>Writes an integer scalar `:- c` native global's persistent value.</summary>
    public void SetNativeGlobalInt(string name, long v) => _nativeGlobalInt[name] = v;
    /// <summary>Reads a float scalar `:- c` native global's persistent value.</summary>
    public double GetNativeGlobalFloat(string name)
        => _nativeGlobalFloat.TryGetValue(name, out var v) ? v : 0.0;
    /// <summary>Writes a float scalar `:- c` native global's persistent value.</summary>
    public void SetNativeGlobalFloat(string name, double v) => _nativeGlobalFloat[name] = v;

    internal NativeBlockEntry? NativeBlock(string name)
        => _nativeBlocks.TryGetValue(name, out var b) ? b : null;

    // ADR-024 — per-engine term slots for `reftype` globals declared in `:- c`
    // regions (par1ref… and the program's own). Persist across queries (an Arity
    // global buffer is reused between calls; fill_par overwrites it). The slot
    // holds an AST term, self-contained and heap-independent, so it survives query
    // teardown. `&name` / `name` in a native block resolves to the slot.
    private readonly Dictionary<string, TermSlot> _reftypeSlots = new();

    /// <summary>The term slot for a `reftype` global, or null if the name isn't a
    /// registered reftype global.</summary>
    internal TermSlot? ReftypeSlot(string name)
        => _reftypeSlots.TryGetValue(name, out var s) ? s : null;

    /// <summary>The term slot for a `reftype` global, created on first reference.
    /// Used by the native-block runner when a block takes the address of a reftype
    /// global (<c>&amp;name</c>) or passes one to an interop function expecting a
    /// <see cref="TermSlot"/> — so a slot exists even when the `:- c` declarations
    /// didn't travel (a source-stripped bundle: the declarations are compile-time;
    /// the block runs in the interpreter and creates its slots here).</summary>
    internal TermSlot GetOrCreateReftypeSlot(string name)
    {
        if (!_reftypeSlots.TryGetValue(name, out var s))
            _reftypeSlots[name] = s = new TermSlot();
        return s;
    }

    internal void RegisterReftypeGlobals(IReadOnlyList<Shumway.Compiler.NativeC.CDecl> decls)
    {
        foreach (var d in decls)
            if (d is Shumway.Compiler.NativeC.CGlobalVar g
                && g.Type.Name is "reftype" or "preftype" or "t_reftype"
                && !_reftypeSlots.ContainsKey(g.Name))
                _reftypeSlots[g.Name] = new TermSlot();
    }

    private Shumway.Compiler.NativeC.NativeInlineContext? _nativeInlineContext;

    /// <summary>ADR-022 item 2 — the context the IL compiler uses to inline this
    /// engine's native blocks (build-time IL). Null until a block is registered;
    /// then built once (the marshalling handles are constant; the block lookup and
    /// interop resolver close over this engine, so they track later state).</summary>
    internal Shumway.Compiler.NativeC.NativeInlineContext? GetNativeInlineContext()
    {
        if (_nativeBlocks.Count == 0) return null;
        return _nativeInlineContext ??= BuildNativeInlineContext();
    }

    private Shumway.Compiler.NativeC.NativeInlineContext BuildNativeInlineContext()
    {
        var fromTerm = typeof(PrologEngine).GetMethod(nameof(PrologEngine.FromTerm))!;
        var toTerm = typeof(PrologEngine).GetMethod(nameof(PrologEngine.ToTerm))!;
        return new Shumway.Compiler.NativeC.NativeInlineContext
        {
            BlockProvider = n =>
            {
                var e = NativeBlock(n);
                return e is null ? null
                    : new Shumway.Compiler.NativeC.NativeBlockBody(e.Vars, e.Stmts, e.ScalarGlobals);
            },
            IsTextGlobal = IsNativeText,
            WriteNativeTextGlobal = typeof(PrologEngine).GetMethod(nameof(PrologEngine.WriteNativeTextGlobal))!,
            ReadNativeTextGlobal = typeof(PrologEngine).GetMethod(nameof(PrologEngine.ReadNativeTextGlobal))!,
            NativeTextToRead = typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.TextToRead))!,
            PointerInput = typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.PointerInput))!,
            PointerText = typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.PointerText))!,
            PointerTextToRead = typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.PointerTextToRead))!,
            InteropResolver = ResolveNativeInterop,
            TypedefsProvider = () => _nativeTypedefs,
            ReadRegisterAsTerm = typeof(RegisterMarshalling)
                .GetMethod(nameof(RegisterMarshalling.ReadRegisterAsTerm))!,
            UnifyRegisterWithTerm = typeof(RegisterMarshalling)
                .GetMethod(nameof(RegisterMarshalling.UnifyRegisterWithTerm))!,
            HostGetter = typeof(Activation).GetProperty(nameof(Activation.Host))!.GetGetMethod()!,
            HostType = typeof(PrologEngine),
            FromTermLong = fromTerm.MakeGenericMethod(typeof(long)),
            FromTermDouble = fromTerm.MakeGenericMethod(typeof(double)),
            FromTermString = typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.TextInput))!,
            ToTermLong = toTerm.MakeGenericMethod(typeof(long)),
            ToTermDouble = toTerm.MakeGenericMethod(typeof(double)),
            AtomTermCtor = typeof(Shumway.Compiler.Ast.AtomTerm)
                .GetConstructor(new[] { typeof(string) })!,
            // ADR-022 persistent scalar-global accessors.
            GetNativeGlobalInt = typeof(PrologEngine).GetMethod(nameof(GetNativeGlobalInt))!,
            SetNativeGlobalInt = typeof(PrologEngine).GetMethod(nameof(SetNativeGlobalInt))!,
            GetNativeGlobalFloat = typeof(PrologEngine).GetMethod(nameof(GetNativeGlobalFloat))!,
            SetNativeGlobalFloat = typeof(PrologEngine).GetMethod(nameof(SetNativeGlobalFloat))!,
            // ADR-024 reftype tier handles.
            TermSlotType = typeof(TermSlot),
            GetOrCreateReftypeSlot = typeof(PrologEngine).GetMethod(
                nameof(GetOrCreateReftypeSlot),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!,
            MakeForeign = typeof(Activation).GetMethod(nameof(Activation.MakeForeign))!,
            UnifyRegisterWithCell = typeof(Activation).GetMethod(nameof(Activation.UnifyRegisterWithCell))!,
            ReadReftypeSlot = typeof(NativeBlockCompiler).GetMethod(
                nameof(NativeBlockCompiler.ReadReftypeSlot))!,
            SlotSetValue = typeof(TermSlot).GetMethod(nameof(TermSlot.SetValue))!,
            SlotMaterialize = typeof(TermSlot).GetMethod(nameof(TermSlot.Materialize))!,
        };
    }

}
