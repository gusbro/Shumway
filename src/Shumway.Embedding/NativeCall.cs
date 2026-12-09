using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Shumway.Compiler.NativeC;

namespace Shumway.Embedding;

/// <summary>ADR-024 — the P/Invoke side of the materializer tier. A function declared
/// <c>:- native</c> that does <b>not</b> resolve to a C# interop method is a real
/// native C function exported by a registered native library
/// (<see cref="PrologEngine.UseNativeLibrary"/>): its reftype arguments are
/// materialized into native <c>t_reftype</c> memory (<see cref="NativeReftype"/>),
/// the function is invoked by pointer, and the (possibly modified) structs are
/// dematerialized back. The <c>:- c</c> prototype gives the marshalling signature.
///
/// <para>First cut: scalar (int/short/long/double) and reftype parameters by value,
/// and a scalar/void return. A native function may read the struct and modify its
/// scalar fields in place; allocating new sub-nodes (e.g. building a list) needs a
/// shared allocator and is a follow-up. The <c>calli</c> invoker is JIT-only (not
/// Native AOT).</para></summary>
internal static class NativeCall
{
    /// <summary>How a native parameter is marshalled.</summary>
    internal enum Kind
    {
        Scalar,     // by value (int/short/long/double/float)
        Reftype,    // a materialized t_reftype* (IntPtr)
        OutScalar,  // a pointer to a scalar (`&local`, e.g. `short* ptype`) — allocate,
                    // pass the pointer, read the scalar back into the block-local.
        StringIn,   // a `char*` input — a Prolog string materialized to native memory,
                    // passed, then freed.
        OutString,  // a `char**` output — pass a pointer to a char* cell; the native
                    // function writes a (borrowed) char* into it; read + decode the
                    // string into the block-local, free the cell (not the string).
    }

    /// <summary>The resolved, cached marshalling signature of a native prototype:
    /// the CLR types <c>calli</c> uses (a pointer for reftype / out-scalar), each
    /// parameter's <see cref="Kind"/>, and — for an out-scalar — its element type.</summary>
    internal sealed class Signature
    {
        public required Type ReturnType { get; init; }
        public required Type[] ParamClrTypes { get; init; }   // calli types
        public required Kind[] ParamKinds { get; init; }
        public required Type[] ParamElemTypes { get; init; }  // OutScalar: the scalar's CLR type
        public required Func<IntPtr, object?[], object?> Invoker { get; init; }
        /// <summary>Who pops the arguments: the caller (cdecl) or the
        /// function (stdcall). It matters on x86 alone.</summary>
        public Convention Convention { get; init; }
    }

    internal enum Convention { Cdecl, Stdcall }

    /// <summary>Builds a marshalling signature from a parsed <c>:- c</c> prototype
    /// (typedefs resolved). Throws if a type is outside the supported set.</summary>
    public static Signature FromPrototype(CPrototype proto, IReadOnlyDictionary<string, CType> typedefs)
    {
        Type ret = MapReturn(Resolve(proto.ReturnType, typedefs));
        int n = proto.Params.Count;
        var clr = new Type[n];
        var kinds = new Kind[n];
        var elems = new Type[n];
        for (int i = 0; i < n; i++)
        {
            var (kind, calli, elem) = MapParam(Resolve(proto.Params[i].Type, typedefs), proto.Name, proto.Params[i].Type);
            clr[i] = calli;
            kinds[i] = kind;
            elems[i] = elem;
        }
        return new Signature
        {
            ReturnType = ret,
            ParamClrTypes = clr,
            ParamKinds = kinds,
            ParamElemTypes = elems,
            Invoker = BuildInvoker(ret, clr, proto.IsStdcall ? Convention.Stdcall : Convention.Cdecl),
            Convention = proto.IsStdcall ? Convention.Stdcall : Convention.Cdecl,
        };
    }

    private static CType Resolve(CType t, IReadOnlyDictionary<string, CType> typedefs)
    {
        // Follow typedef chains (bounded) and accumulate pointer depth.
        int depth = t.PointerDepth;
        string name = t.Name;
        for (int guard = 0; guard < 16 && typedefs.TryGetValue(name, out var u); guard++)
        {
            depth += u.PointerDepth;
            name = u.Name;
        }
        return new CType(name, depth);
    }

    private static (Kind Kind, Type Calli, Type Elem) MapParam(CType t, string fn, CType raw)
    {
        if (t.Name is "reftype" or "t_reftype" or "preftype")
            return (Kind.Reftype, typeof(IntPtr), typeof(IntPtr));   // materialized t_reftype*
        if (t.PointerDepth == 1 && CScalars.IsCharacter(t.Name))
            // `char*` text. Given the address of one character, the cell is
            // of the character's own type.
            return (Kind.StringIn, typeof(IntPtr), ClrOf(CScalars.Of(t.Name)) ?? typeof(sbyte));
        if (t.PointerDepth == 2 && CScalars.IsCharacter(t.Name))
            return (Kind.OutString, typeof(IntPtr), typeof(string));  // `char**` out-string
        if (t.PointerDepth == 1 && TryScalar(t.Name, out var elem))
            return (Kind.OutScalar, typeof(IntPtr), elem);           // `&local` out-scalar (short*/int*/…)
        if (t.PointerDepth > 0)
            throw new InvalidOperationException(
                $":- native '{fn}': unsupported pointer parameter '{raw}' (reftype, char*, char**, "
                + "by-value scalars and scalar out-pointers are supported; deeper pointers are a follow-up).");
        if (TryScalar(t.Name, out var st))
            return (Kind.Scalar, st, st);
        throw new InvalidOperationException(
            $":- native '{fn}': unsupported parameter type '{raw}' (supported: the integer types of C, "
            + "signed or unsigned, double, float, reftype, char* and scalar out-pointers).");
    }

    /// <summary>A C <c>long</c>: 32 bits on Windows and on every 32-bit
    /// target, 64 on the 64-bit Unix ones. Read as 64 bits where it is 32, a
    /// negative result came back as a large positive number, and on x86 an
    /// argument took eight bytes of the stack where the function read four.</summary>
    internal static readonly Type CLong =
        System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
            System.Runtime.InteropServices.OSPlatform.Windows) || IntPtr.Size == 4
            ? typeof(int) : typeof(long);

    /// <summary>An <c>unsigned long</c>, as wide as <see cref="CLong"/>.</summary>
    internal static readonly Type CULong = CLong == typeof(int) ? typeof(uint) : typeof(ulong);

    // Each type at its own width and sign: the function reads that much of
    // an argument, and of a result only that much is the function's. A
    // `char` or `short` result read as a whole register is the value with
    // whatever the register held above it.
    private static Type? ClrOf(CScalar scalar) => scalar switch
    {
        CScalar.Char => typeof(sbyte),
        CScalar.UChar => typeof(byte),
        CScalar.Short => typeof(short),
        CScalar.UShort => typeof(ushort),
        CScalar.Int => typeof(int),
        CScalar.UInt => typeof(uint),
        CScalar.Long => CLong,
        CScalar.ULong => CULong,
        CScalar.Int64 => typeof(long),
        CScalar.UInt64 => typeof(ulong),
        CScalar.Size => IntPtr.Size == 4 ? typeof(uint) : typeof(ulong),
        CScalar.SignedSize => IntPtr.Size == 4 ? typeof(int) : typeof(long),
        CScalar.Float => typeof(float),
        CScalar.Double => typeof(double),
        _ => null,
    };

    private static bool TryScalar(string name, out Type clr)
    {
        clr = ClrOf(CScalars.Of(name)) ?? typeof(void);
        return clr != typeof(void);
    }

    private static Type MapReturn(CType t)
    {
        if (t.Name == "void" && t.PointerDepth == 0) return typeof(void);
        if (t.PointerDepth > 0) return typeof(IntPtr);
        // A mistyped `:- c` return prototype must fail loudly at resolution,
        // not silently marshal as a 32-bit int (a wrong calli signature can
        // corrupt the stack on some ABIs).
        return ClrOf(CScalars.Of(t.Name)) ?? throw new InvalidOperationException(
            $":- native: unsupported return type '{t}' in the ':- c' prototype "
            + "(supported: void, the integer types of C, signed or unsigned, float, double, and pointers).");
    }

    // Emits `object? Invoke(IntPtr fn, object[] args)` doing a calli with the
    // native signature, in the prototype's convention. Args are boxed; each is unboxed to its CLR param type, the
    // function pointer pushed, calli, the result boxed (null for void).
    //
    // One invoker per (convention, return, params) shape, process-wide and rooted for the
    // process lifetime. An invoker is a pure function of its CLR signature, so
    // sharing is semantics-free and the set is small (one per distinct `:- c`
    // prototype shape). It is also load-bearing: on .NET Framework x86, LCG
    // reclaims a dead DynamicMethod's code on the finalizer thread, and that
    // reclamation racing the first-call JIT of a new invoker on the same code
    // heap corrupted the fresh code (~10% of test processes: callee received
    // arg0 intact and stack garbage for the rest — AV or a silently wrong
    // answer). Rooted invokers are never reclaimed, so the race has no window.
    private static readonly Dictionary<string, Func<IntPtr, object?[], object?>> InvokersByShape = new();
    private static readonly object InvokersLock = new();

    private static Func<IntPtr, object?[], object?> BuildInvoker(Type retType, Type[] paramTypes,
        Convention convention)
    {
        if (!Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
            throw new InvalidOperationException(
                ":- native: calling a native library needs code generated at run time, "
                + "which this runtime (Native AOT, or a browser) does not have.");
        var key = new System.Text.StringBuilder(convention == Convention.Stdcall ? "stdcall " : "")
            .Append(retType.FullName).Append('(');
        foreach (var p in paramTypes) key.Append(p.FullName).Append(',');
        string shape = key.Append(')').ToString();
        lock (InvokersLock)
        {
            if (InvokersByShape.TryGetValue(shape, out var hit)) return hit;
            var built = BuildInvokerCore(retType, paramTypes, convention);
            InvokersByShape[shape] = built;
            return built;
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "BuildInvoker refuses first where RuntimeCaps.SupportsRuntimeCodegen does not hold.")]
    private static Func<IntPtr, object?[], object?> BuildInvokerCore(Type retType, Type[] paramTypes,
        Convention convention)
    {
        var dm = new DynamicMethod(
            "shumway_native_calli", typeof(object),
            new[] { typeof(IntPtr), typeof(object[]) },
            typeof(NativeCall).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        for (int i = 0; i < paramTypes.Length; i++)
        {
            il.Emit(OpCodes.Ldarg_1);              // object[] args
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldelem_Ref);           // args[i] (boxed)
            il.Emit(OpCodes.Unbox_Any, paramTypes[i]);
        }
        il.Emit(OpCodes.Ldarg_0);                  // function pointer
        il.EmitCalli(OpCodes.Calli,
            convention == NativeCall.Convention.Stdcall ? CallingConvention.StdCall : CallingConvention.Cdecl,
            retType, paramTypes);
        if (retType == typeof(void))
            il.Emit(OpCodes.Ldnull);
        else
            il.Emit(OpCodes.Box, retType);
        il.Emit(OpCodes.Ret);
        // Cast form: see BundleLoader — net48 blocks the generic call shape.
        return (Func<IntPtr, object?[], object?>)dm.CreateDelegate(
            typeof(Func<IntPtr, object?[], object?>));
    }
}
