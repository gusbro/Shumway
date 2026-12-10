using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Shumway.Compiler.Ast;
using Shumway.Compiler.NativeC;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

// ADR-024 — the P/Invoke side of the materializer tier. These cover the marshalling
// machinery (signature from prototype + cdecl calli over a real native t_reftype)
// without needing a C compiler: the "native" function is a C# method exposed as a
// cdecl function pointer, operating on the native struct exactly as real C would.
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public class NativePInvokeTests
{
    private readonly ITestOutputHelper _output;
    public NativePInvokeTests(ITestOutputHelper output) => _output = output;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BumpFn(IntPtr r);

    // int bump(t_reftype* r): if integer, r->crep.cint += 1; returns 1/0.
    private static int BumpCint(IntPtr r)
    {
        if (Marshal.ReadInt64(r, 0) != Reftype.Codes.Integer) return 0;
        Marshal.WriteInt32(r, 24, Marshal.ReadInt32(r, 24) + 1);   // crep.cint += 1
        return 1;
    }

    [Fact]
    public void Calli_OverNativeReftype_ModifiesInPlace_AndDematerializes()
    {
        var del = new BumpFn(BumpCint);
        IntPtr fn = Marshal.GetFunctionPointerForDelegate(del);

        // Derive the marshalling signature from a `:- c`-style prototype.
        var proto = new CPrototype("bump", new CType("int"),
            new[] { new CParam(new CType("reftype"), "r") });
        var sig = NativeCall.FromPrototype(proto, new Dictionary<string, CType>());
        Assert.Single(sig.ParamKinds);
        Assert.Equal(NativeCall.Kind.Reftype, sig.ParamKinds[0]);   // reftype param
        Assert.Equal(typeof(IntPtr), sig.ParamClrTypes[0]);         // passed as the struct pointer
        Assert.Equal(typeof(int), sig.ReturnType);

        IntPtr p = NativeReftype.Materialize(new IntTerm(10));
        try
        {
            object? ret = sig.Invoker(fn, new object?[] { p });
            Assert.Equal(1, ret);                           // calli return
            Assert.Equal(new IntTerm(11), NativeReftype.Dematerialize(p));  // C bumped it in place
        }
        finally
        {
            NativeReftype.Free(p);
            GC.KeepAlive(del);
        }
    }

    [Fact]
    public void FromPrototype_MapsScalarAndReftypeParams()
    {
        // int fn(int, short, long, double, reftype)
        var proto = new CPrototype("fn", new CType("int"), new[]
        {
            new CParam(new CType("int"), "a"),
            new CParam(new CType("short"), "b"),
            new CParam(new CType("long"), "c"),
            new CParam(new CType("double"), "d"),
            new CParam(new CType("reftype"), "r"),
        });
        var sig = NativeCall.FromPrototype(proto, new Dictionary<string, CType>());
        // A C long is the platform's: 32 bits on Windows, 64 on 64-bit Unix.
        Assert.Equal(new[] { typeof(int), typeof(short), NativeCall.CLong, typeof(double), typeof(IntPtr) },
            sig.ParamClrTypes);
        Assert.Equal(
            new[] { NativeCall.Kind.Scalar, NativeCall.Kind.Scalar, NativeCall.Kind.Scalar,
                    NativeCall.Kind.Scalar, NativeCall.Kind.Reftype },
            sig.ParamKinds);
    }

    [Fact]
    public void FromPrototype_MapsOutScalarPointers()
    {
        // short* / int* (incl. via a typedef) are out-scalars — passed as a pointer,
        // the element type recorded for read-back.
        var typedefs = new Dictionary<string, CType> { ["pshort"] = new CType("short", 1) };
        var proto = new CPrototype("fn", new CType("int"), new[]
        {
            new CParam(new CType("int"), "v"),
            new CParam(new CType("pshort"), "a"),
            new CParam(new CType("int", 1), "b"),
        });
        var sig = NativeCall.FromPrototype(proto, typedefs);
        Assert.Equal(
            new[] { NativeCall.Kind.Scalar, NativeCall.Kind.OutScalar, NativeCall.Kind.OutScalar },
            sig.ParamKinds);
        Assert.Equal(typeof(short), sig.ParamElemTypes[1]);
        Assert.Equal(typeof(int), sig.ParamElemTypes[2]);
        Assert.Equal(new[] { typeof(int), typeof(IntPtr), typeof(IntPtr) }, sig.ParamClrTypes);
    }

    [Fact]
    public void FromPrototype_ResolvesPreftypeAndTypedefsToReftype()
    {
        // preftype (a reftype handle) and a typedef chain both map to the reftype param.
        var typedefs = new Dictionary<string, CType> { ["myref"] = new CType("reftype") };
        var proto = new CPrototype("fn", new CType("void"), new[]
        {
            new CParam(new CType("preftype"), "p"),
            new CParam(new CType("myref"), "q"),
        });
        var sig = NativeCall.FromPrototype(proto, typedefs);
        Assert.Equal(new[] { NativeCall.Kind.Reftype, NativeCall.Kind.Reftype }, sig.ParamKinds);
        Assert.Equal(typeof(void), sig.ReturnType);
    }

    [Fact]
    public void FromPrototype_TakesAnyOtherPointerAsAnAddress()
    {
        // ADR-024, amendment of 2026-12-10: past char* (StringIn), char**
        // (OutString) and a pointer to a scalar (OutScalar), a pointer is an
        // address the program holds, passed as it is.
        var proto = new CPrototype("fn", new CType("int"), new[]
        {
            new CParam(new CType("int", 2), "p"),
            new CParam(new CType("void", 1), "q"),
            new CParam(new CType("opaque_entry", 1), "r"),
        });
        var sig = NativeCall.FromPrototype(proto, new Dictionary<string, CType>());
        Assert.Equal(
            new[] { NativeCall.Kind.Scalar, NativeCall.Kind.Scalar, NativeCall.Kind.Scalar },
            sig.ParamKinds);
        Assert.Equal(new[] { typeof(IntPtr), typeof(IntPtr), typeof(IntPtr) }, sig.ParamClrTypes);
    }

    // ---- Full end-to-end through a real native DLL (compiled on demand; skips
    //      cleanly where no C toolchain is present — the calli mechanism above runs
    //      everywhere). ----

    private const string CSource = """
        typedef struct t_reftype {
            long long ntype; long long nelem; void* pars;
            union { char* cstr; int cint; double cflt; } crep;
        } t_reftype;
        __declspec(dllexport) int bump_native(t_reftype* r) {
            if (r->ntype != 1) return 0;        /* 1 = integer */
            r->crep.cint = r->crep.cint + 1;    /* modify in place */
            return 1;
        }
        """;

    private const string Program =
        ":- set_prolog_flag(arity_compat, true).\n" +
        ":- native bump_native/1.\n" +
        ":- c.\nreftype par1ref;\nint bump_native(reftype);\n:- prolog.\n" +
        "go(In, Out) :-\n" +
        "  { Ptr: preftype; Ptr is &par1ref },\n" +
        "  fill_par(In, Ptr),\n" +
        "  { ret: int; ret = 'bump_native'(par1ref); Ret is ret },\n" +
        "  Ret =:= 1,\n" +
        "  reftype_term(Out, Ptr).\n";

    [Fact]
    public void EndToEnd_RealNativeDll_PInvoke_ModifiesInPlace()
    {
        string? dll = NativeTestDll.TryBuild(CSource, "bumpnative", out string note);
        if (dll is null)
        {
            // No toolchain → warn + skip (the calli mechanism is covered above). The
            // compiler comes from $SHUMWAY_NATIVE_CC or the path — no hardcoded paths,
            // and it builds a .so/.dylib/.dll per platform.
            _output.WriteLine("SKIPPED real-DLL P/Invoke test: " + note
                + " — set SHUMWAY_NATIVE_CC to a C compiler (gcc/clang/cl) to run it.");
            return;
        }

        int before = Shumway.Embedding.NativeBlockCompiler.CompiledCount;
        var e = new PrologEngine();
        e.UseNativeLibrary(dll);
        e.ConsultString(Program);
        // fill_par materializes In to a native t_reftype; bump_native (real C, via
        // P/Invoke) bumps crep.cint in place; reftype_term dematerializes it back.
        Assert.True(e.Query("go(10, Out), Out == 11.").Success);
        Assert.True(e.Query("go(41, Out), Out == 42.").Success);   // cached resolution on the 2nd call
        // The P/Invoke block compiled to IL (Option 1: invoke through PInvokeFromIl)
        // instead of falling back to the interpreter — both blocks compile.
        Assert.True(Shumway.Embedding.NativeBlockCompiler.CompiledCount >= before + 2);
    }

    // ---- "C builds a list": the native function allocates sub-nodes. Materialize
    //      and free go through the library's own reftype allocator (newreftype /
    //      freepar), so the mixed graph is freed safely. ----

    private const string ListCSource = """
        #include <stdlib.h>
        #include <string.h>
        #ifdef _MSC_VER
        #define EXPORT __declspec(dllexport)
        #else
        #define EXPORT __attribute__((visibility("default")))
        #endif
        typedef struct t_reftype {
            long long ntype; long long nelem; struct t_reftype** pars;
            union { char* cstr; int cint; double cflt; } crep;
        } t_reftype;
        EXPORT void newreftype(int u, int nelem, t_reftype** ref, int ntype, int val) {
            (void)u;
            t_reftype* r = (t_reftype*)calloc(1, sizeof(t_reftype));
            r->ntype = ntype;
            if (ntype == 1) r->crep.cint = val;
            else if (ntype == 5) { r->nelem = nelem; r->pars = (t_reftype**)calloc(nelem, sizeof(t_reftype*)); r->crep.cstr = (char*)calloc(val,1); }
            else if (ntype == 3 || ntype == 4) { r->nelem = val; r->crep.cstr = (char*)calloc(val,1); }
            *ref = r;
        }
        EXPORT void freepar(t_reftype** ref) {
            t_reftype* r = *ref; if (!r) return;
            if (r->ntype == 3 || r->ntype == 4 || r->ntype == 5) free(r->crep.cstr);
            if (r->ntype == 5) { long long i; for (i=0;i<r->nelem;i++){ t_reftype* c=r->pars[i]; freepar(&c);} free(r->pars); }
            free(r); *ref = 0;
        }
        EXPORT t_reftype** getargp(int n, t_reftype** ref) { return &((*ref)->pars[n-1]); }
        EXPORT int build_list(t_reftype* r, int n) {
            t_reftype* tail = (t_reftype*)calloc(1,sizeof(t_reftype));
            tail->ntype = 4; tail->nelem = 3; tail->crep.cstr = (char*)calloc(3,1); strcpy(tail->crep.cstr,"[]");
            int i;
            for (i=n;i>=1;i--){
                t_reftype* cons=(t_reftype*)calloc(1,sizeof(t_reftype));
                cons->ntype=5; cons->nelem=2; cons->crep.cstr=(char*)calloc(2,1); strcpy(cons->crep.cstr,".");
                cons->pars=(t_reftype**)calloc(2,sizeof(t_reftype*));
                t_reftype* head=(t_reftype*)calloc(1,sizeof(t_reftype)); head->ntype=1; head->crep.cint=i;
                cons->pars[0]=head; cons->pars[1]=tail; tail=cons;
            }
            *r = *tail; free(tail); return 1;
        }
        """;

    private const string ListProgram =
        ":- set_prolog_flag(arity_compat, true).\n" +
        ":- native build_list/2.\n" +
        ":- c.\nreftype par1ref;\nint build_list(reftype, int);\n:- prolog.\n" +
        "go(N, L) :-\n" +
        "  integer(N),\n" +
        "  { Ptr: preftype; Ptr is &par1ref },\n" +
        "  fill_par(_, Ptr),\n" +
        "  { ret: int; ret = 'build_list'(par1ref, N); Ret is ret },\n" +
        "  Ret =:= 1,\n" +
        "  reftype_term(L, Ptr).\n";

    [Fact]
    public void EndToEnd_NativeDll_BuildsAList_ViaLibraryAllocator()
    {
        string? dll = NativeTestDll.TryBuild(ListCSource, "buildlist", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED build-a-list P/Invoke test: " + note
                + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        var e = new PrologEngine();
        e.UseNativeLibrary(dll);   // exports newreftype/freepar → library-allocator mode
        e.ConsultString(ListProgram);
        // build_list (real C) allocates a cons list into par1ref via newreftype;
        // Shumway dematerializes the C-built graph and freepar's it.
        Assert.True(e.Query("go(3, L), L == [1,2,3].").Success);
        Assert.True(e.Query("go(1, L), L == [1].").Success);
        Assert.True(e.Query("go(5, L), length(L, 5), L = [1|_].").Success);
    }

    // ---- Out-scalar parameters: `fn(..., &local)` — a native function writes a
    //      scalar through a pointer, read back into the block-local. ----

    private const string OutCSource = """
        #ifdef _MSC_VER
        #define EXPORT __declspec(dllexport)
        #else
        #define EXPORT __attribute__((visibility("default")))
        #endif
        EXPORT int set_out(int v, int* out_i, short* out_s) {
            *out_i = v * 10;
            *out_s = (short)(v + 1);
            return 1;
        }
        """;

    private const string OutProgram =
        ":- set_prolog_flag(arity_compat, true).\n" +
        ":- native set_out/3.\n" +
        ":- c.\nint set_out(int, int*, short*);\n:- prolog.\n" +
        "calc(In, Ri, Rs) :-\n" +
        "  integer(In),\n" +
        "  { ret: int; oi: int; os: short;\n" +
        "    ret = 'set_out'(In, &oi, &os);\n" +
        "    Ri is oi; Rs is os; Ret is ret },\n" +
        "  Ret =:= 1.\n";

    [Fact]
    public void EndToEnd_NativeDll_OutScalarPointers()
    {
        string? dll = NativeTestDll.TryBuild(OutCSource, "outscalar", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED out-scalar P/Invoke test: " + note
                + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        int before = Shumway.Embedding.NativeBlockCompiler.CompiledCount;
        var e = new PrologEngine();
        e.UseNativeLibrary(dll);
        e.ConsultString(OutProgram);
        // set_out writes *out_i = In*10 and *out_s = In+1 through the pointers;
        // Shumway reads them back into the block-locals oi/os.
        Assert.True(e.Query("calc(5, Ri, Rs), Ri == 50, Rs == 6.").Success);
        Assert.True(e.Query("calc(0, Ri, Rs), Ri == 0, Rs == 1.").Success);
        // The out-scalar block now compiles to IL (read-back boxed through PInvokeFromIl
        // into the block-locals) instead of falling back to the interpreter.
        Assert.True(Shumway.Embedding.NativeBlockCompiler.CompiledCount >= before + 1);
    }

    // ---- char* input params: a Prolog string is materialized into NUL-terminated
    //      native memory (via the engine encoding), passed, then freed. ----

    private const string StrCSource = """
        #ifdef _MSC_VER
        #define EXPORT __declspec(dllexport)
        #else
        #define EXPORT __attribute__((visibility("default")))
        #endif
        EXPORT int slen(char* s) { int n = 0; while (s[n]) n++; return n; }
        """;

    private const string StrProgram =
        ":- set_prolog_flag(arity_compat, true).\n" +
        ":- native slen/1.\n" +
        ":- c.\nint slen(char*);\n:- prolog.\n" +
        "n(In, N) :-\n" +
        "  atom(In),\n" +
        "  { ret: int; ret = 'slen'(In); N is ret }.\n";

    [Fact]
    public void EndToEnd_NativeDll_CharStarInput()
    {
        string? dll = NativeTestDll.TryBuild(StrCSource, "charstarin", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED char* P/Invoke test: " + note
                + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        var e = new PrologEngine();
        e.UseNativeLibrary(dll);
        e.ConsultString(StrProgram);
        // slen returns the byte length of the NUL-terminated copy we pass.
        Assert.True(e.Query("n(hello, N), N == 5.").Success);
        Assert.True(e.Query("n('', N), N == 0.").Success);
        // Default encoding is UTF-8: 'héllo' is 6 bytes (é → 2 bytes).
        Assert.True(e.Query("n('héllo', N), N == 6.").Success);
    }

    // ---- char* return: a native function returns a char*; the block gets it as a
    //      raw pointer (Ptr \= 0 null-check), then make_prolog_string reads the
    //      NUL-terminated native string with the engine encoding. ----

    private const string RetCSource = """
        #ifdef _MSC_VER
        #define EXPORT __declspec(dllexport)
        #else
        #define EXPORT __attribute__((visibility("default")))
        #endif
        static char gbuf[256];
        EXPORT char* upcase(char* s) {
            int i; for (i = 0; s[i] && i < 255; i++) {
                char ch = s[i];
                gbuf[i] = (ch >= 'a' && ch <= 'z') ? (char)(ch - 32) : ch;
            }
            gbuf[i] = 0;
            return gbuf;
        }
        EXPORT char* nullret(char* s) { (void)s; return 0; }
        """;

    private const string RetProgram =
        ":- set_prolog_flag(arity_compat, true).\n" +
        ":- native upcase/1.\n" +
        ":- native nullret/1.\n" +
        ":- c.\nchar* upcase(char*);\nchar* nullret(char*);\n:- prolog.\n" +
        "up(In, Out) :-\n" +
        "  atom(In),\n" +
        "  { Ptr is 'upcase'(In) },\n" +
        "  Ptr =\\= 0,\n" +
        "  make_prolog_string(Ptr, Out).\n" +
        "nn(In) :-\n" +
        "  atom(In),\n" +
        "  { Ptr is 'nullret'(In) },\n" +
        "  Ptr =:= 0.\n";

    [Fact]
    public void EndToEnd_NativeDll_CharStarReturn()
    {
        string? dll = NativeTestDll.TryBuild(RetCSource, "charstarret", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED char* return P/Invoke test: " + note
                + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        var e = new PrologEngine();
        e.UseNativeLibrary(dll);
        e.ConsultString(RetProgram);
        // upcase returns a char* into a static buffer; make_prolog_string reads it.
        Assert.True(e.Query("up(hello, Out), Out == 'HELLO'.").Success);
        Assert.True(e.Query("up('AbC', Out), Out == 'ABC'.").Success);
        // The returned pointer is non-null (Ptr =\= 0 succeeded above).
        // A NULL return surfaces as the integer 0 — the null-check catches it.
        Assert.True(e.Query("nn(hello).").Success);
    }

    // ---- char** out-string: the native function writes a (borrowed) char* into a
    //      char** cell; Shumway decodes it into a block-local, frees the cell (not the
    //      string), and the block marshals it out with MakePrologString. ----

    private const string OutStrCSource = """
        #ifdef _MSC_VER
        #define EXPORT __declspec(dllexport)
        #else
        #define EXPORT __attribute__((visibility("default")))
        #endif
        EXPORT int get_name(int id, char** out) {
            if (id == 1) { *out = "alpha"; return 1; }
            if (id == 2) { *out = "beta";  return 1; }
            *out = 0; return 0;
        }
        """;

    private const string OutStrProgram =
        ":- set_prolog_flag(arity_compat, true).\n" +
        ":- native get_name/2.\n" +
        ":- c.\ntypedef char *pchar;\nint get_name(int, char**);\n:- prolog.\n" +
        "gn(Id, Name) :-\n" +
        "  integer(Id),\n" +
        "  { s: pchar; ret: int;\n" +
        "    ret = 'get_name'(Id, &s);\n" +
        "    MakePrologString(&Name, s);\n" +
        "    Ret is ret },\n" +
        "  Ret =:= 1.\n";

    [Fact]
    public void EndToEnd_NativeDll_OutStringDoublePointer()
    {
        string? dll = NativeTestDll.TryBuild(OutStrCSource, "outstring", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED char** out-string P/Invoke test: " + note
                + " — set SHUMWAY_NATIVE_CC to a C compiler to run it.");
            return;
        }
        int before = Shumway.Embedding.NativeBlockCompiler.CompiledCount;
        var e = new PrologEngine();
        e.UseNativeLibrary(dll);
        e.ConsultString(OutStrProgram);
        // get_name writes a borrowed char* into the cell; Shumway decodes it into s
        // and MakePrologString marshals it to the Prolog var Name.
        Assert.True(e.Query("gn(1, N), N == alpha.").Success);
        Assert.True(e.Query("gn(2, N), N == beta.").Success);
        Assert.False(e.Query("gn(3, _).").Success);   // *out = 0 → ret 0 → fails
        Assert.True(Shumway.Embedding.NativeBlockCompiler.CompiledCount >= before + 1);
    }

    // ---- Native-library lifetime: a path is loaded once for the process and shared
    //      across engines (no per-engine refcount leak); both engines resolve + call. ----

    [Fact]
    public void NativeLibrary_LoadedOncePerPath_SharedAcrossEngines()
    {
        string? dll = NativeTestDll.TryBuild(CSource, "shareonce", out string note);
        if (dll is null)
        {
            _output.WriteLine("SKIPPED native-library lifetime test: " + note);
            return;
        }
        // Pre-load once so the process-global table already has this path (TryBuild
        // produces a unique name per call, so the first load here is the only one).
        var warm = new PrologEngine();
        warm.UseNativeLibrary(dll);
        int loadsBefore = Shumway.Embedding.PrologEngine.NativeLibraryLoadCount;

        // Two more engines loading the same path must not trigger another real Load —
        // the OS mapping is shared and deduplicated.
        var e1 = new PrologEngine();
        e1.UseNativeLibrary(dll);
        e1.ConsultString(Program);
        var e2 = new PrologEngine();
        e2.UseNativeLibrary(dll);
        e2.ConsultString(Program);

        Assert.Equal(loadsBefore, Shumway.Embedding.PrologEngine.NativeLibraryLoadCount);  // no extra Load
        // Both engines still resolve the export and call it correctly.
        Assert.True(e1.Query("go(10, Out), Out == 11.").Success);
        Assert.True(e2.Query("go(41, Out), Out == 42.").Success);
    }

    // ---- --native-dll: the linker records native libraries in the bundle, and the
    //      runtime auto-loads them at LoadBundle (no UseNativeLibrary by hand). ----

    [Fact]
    public void NativeDll_RecordedInBundle_AndRoundTrips()
    {
        // CI-safe: the LinkConfig → Bundle.NativeLibraries → serialize → read chain.
        var bytes = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(
                ":- set_prolog_flag(arity_compat, true).\n:- public p/0.\np.\n", "prog", ShmoBuildMode.Release) },
            EntryPoints = new[] { new PredicateRef("p", 0) },
            NativeLibraries = new[] { System.IO.Path.Combine("some", "dir", "customer.dll") },
            BakePrelude = true,
        }).Bytes!;
        var bundle = BundleReader.FromBytes(bytes);
        Assert.Contains("customer.dll", bundle.NativeLibraries);   // file name recorded + round-tripped
    }

    private const string BundleProgram =
        ":- set_prolog_flag(arity_compat, true).\n" +
        ":- native bump_native/1.\n" +
        ":- public go/2.\n" +
        ":- c.\nreftype par1ref;\nint bump_native(reftype);\n:- prolog.\n" +
        "go(In, Out) :-\n" +
        "  { Ptr: preftype; Ptr is &par1ref },\n" +
        "  fill_par(In, Ptr),\n" +
        "  { ret: int; ret = 'bump_native'(par1ref); Ret is ret },\n" +
        "  Ret =:= 1,\n" +
        "  reftype_term(Out, Ptr).\n";

    [Fact]
    public void EndToEnd_NativeDll_AutoLoadedFromBundle()
    {
        string? dll = NativeTestDll.TryBuild(CSource, "bumpnative_bundle", out string note);
        if (dll is null) { _output.WriteLine("SKIPPED: " + note); return; }
        // Put the DLL where LoadBundle's probe (AppContext.BaseDirectory) finds it by
        // the recorded file name.
        string sideDll = System.IO.Path.Combine(AppContext.BaseDirectory, System.IO.Path.GetFileName(dll));
        System.IO.File.Copy(dll, sideDll, overwrite: true);

        // Source-stripped Release bundle: the `:- native` indicators + `:- c`
        // prototypes are serialized and restored at load, and the native library
        // recorded by --native-dll is auto-loaded — so go/2 resolves bump_native by
        // P/Invoke with no source and no UseNativeLibrary call.
        var bytes = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(BundleProgram, "prog", ShmoBuildMode.Release) },
            EntryPoints = new[] { new PredicateRef("go", 2) },
            NativeLibraries = new[] { dll },
            StripSource = true,
            BakePrelude = true,
        }).Bytes!;

        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(bytes));   // No UseNativeLibrary — auto-loaded from the bundle
        Assert.True(e.Query("go(10, Out), Out == 11.").Success);
        Assert.True(e.Query("go(41, Out), Out == 42.").Success);
    }
}

// Compiles a small C source to a shared library for the integration test. The
// compiler is taken from $SHUMWAY_NATIVE_CC or found on the path (cl / cc / gcc /
// clang) — no hardcoded install paths, cross-platform. Returns null (with a note)
// when no compiler is available or the build fails.
internal static class NativeTestDll
{
    public static string? TryBuild(string cSource, string name, out string note)
    {
        string? cc = Environment.GetEnvironmentVariable("SHUMWAY_NATIVE_CC");
        var candidates = !string.IsNullOrWhiteSpace(cc)
            ? new[] { cc! }
            : OperatingSystem.IsWindows() ? new[] { "cl", "clang", "gcc" } : new[] { "cc", "clang", "gcc" };

        string ext = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shumway_nat_" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        string src = name + ".c";
        string outName = name + ext;
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, src), cSource);
        string outPath = System.IO.Path.Combine(dir, outName);

        foreach (var compiler in candidates)
        {
            bool isCl = System.IO.Path.GetFileNameWithoutExtension(compiler)
                .Equals("cl", StringComparison.OrdinalIgnoreCase);
            string argv = isCl
                ? $"/nologo /LD /Fe:{outName} {src}"
                : $"-shared -fPIC -o {outName} {src}";
            var psi = new System.Diagnostics.ProcessStartInfo(compiler, argv)
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            try
            {
                using var p = System.Diagnostics.Process.Start(psi);
                if (p is null) continue;
                if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } continue; }
                if (System.IO.File.Exists(outPath)) { note = "ok (" + compiler + ")"; return outPath; }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                continue;   // compiler not found on path — try the next candidate
            }
            catch { /* try next */ }
        }
        note = "no C compiler found on PATH (" + string.Join("/", candidates) + ")";
        return null;
    }
}
