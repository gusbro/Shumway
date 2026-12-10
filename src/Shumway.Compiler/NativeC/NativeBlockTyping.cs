using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Shumway.Compiler.NativeC;

/// <summary>Thrown to abandon native-block code generation on a construct outside
/// the supported int/float/string tier (the reftype tier, C control flow, exotic
/// types, an unresolved interop function). Both code generators catch it and fall
/// back to the interpreter.</summary>
public sealed class NativeBlockBailException : Exception { }

/// <summary>ADR-022 item 2 — the shared typed analysis of a native block, used by
/// both code generators: the Expression-tree delegate compiler
/// (<c>NativeBlockCompiler</c>, runtime) and the inline IL emitter
/// (<c>NativeBlockIlEmitter</c>, build-time IL). It assigns each Prolog variable
/// and block-local one of three model CLR types — <c>long</c> (every integer
/// kind), <c>double</c> (every floating kind), <c>string</c> — mirroring the
/// int/float/string tier, and records which outputs must be unified back. Any
/// construct outside the tier throws <see cref="NativeBlockBailException"/>.</summary>
public sealed class NativeBlockTyping
{
    /// <summary>Model CLR type (long/double/string) of each Prolog variable and
    /// block-local, by name. A <c>reftype</c> variable is not here — it is in
    /// <see cref="ReftypeVars"/> instead, because its CLR type (<c>TermSlot</c>)
    /// lives in Shumway.Embedding, which this assembly can't name; each code
    /// generator supplies the concrete type.</summary>
    public Dictionary<string, Type> Types { get; } = new();

    /// <summary>Prolog variables that the block assigns and must therefore unify
    /// back to their register on exit.</summary>
    public HashSet<string> ToUnify { get; } = new();

    /// <summary>ADR-024 — the variables / block-locals of reftype kind (a
    /// <c>TermSlot</c> cursor). Each backend declares these with its own
    /// <c>TermSlot</c> type.</summary>
    public HashSet<string> ReftypeVars { get; } = new();

    /// <summary>ADR-022 — the globals of the block that are native memory: a
    /// char array of a <c>:- c</c> region, an <c>extern</c> char pointer. Each
    /// is a string wherever the block reads it.</summary>
    public HashSet<string> TextGlobals { get; } = new();

    public static NativeBlockTyping Compute(IReadOnlyList<NativeVar> vars,
        IReadOnlyList<CStmt> stmts, Func<string, MethodInfo?> resolve,
        IReadOnlyDictionary<string, CType>? typedefs = null, Func<string, bool>? isTextGlobal = null)
    {
        var t = new NativeBlockTyping();
        var varNames = new HashSet<string>(vars.Select(v => v.Name));
        if (isTextGlobal is not null)
            foreach (string name in IdentifiersOf(stmts))
                if (!varNames.Contains(name) && isTextGlobal(name))
                {
                    t.TextGlobals.Add(name);
                    t.Types[name] = typeof(string);
                }
        foreach (var v in vars)
        {
            if (v.Kind == NativeKind.Reftype) t.ReftypeVars.Add(v.Name);
            else t.Types[v.Name] = ModelType(v.Kind);
        }
        foreach (var st in stmts)
        {
            switch (st)
            {
                case CVarDeclStmt d:
                    // A Prolog variable keeps the kind the block's analysis gave
                    // it: a holder (`H: pchar` given a holder global) is a cursor,
                    // a `P: pchar` an address.
                    if (varNames.Contains(d.Var)) break;
                    // Resolve `:- c` region typedefs first: `s: pchar` under
                    // `typedef char *pchar;` is a char* (string model), not an
                    // unknown scalar. Without this the compiled path mistyped
                    // such locals as long and bailed on every use as a string.
                    var declType = ResolveTypedef(d.Type, typedefs);
                    if (IsReftypeCType(declType)) t.ReftypeVars.Add(d.Var);
                    else t.Types[d.Var] = ModelType(declType);
                    break;
                case CBindStmt b:
                    if (varNames.Contains(b.Var)) t.ToUnify.Add(b.Var);
                    // A reftype target (e.g. `Ptr is &buf`) is already classified;
                    // don't type its value as a scalar.
                    if (!t.ReftypeVars.Contains(b.Var) && !t.Types.ContainsKey(b.Var))
                        t.Types[b.Var] = t.TypeOfExpr(b.Value, resolve);
                    break;
                case CAssignStmt { Target: CIdentExpr id } a:
                    if (!t.ReftypeVars.Contains(id.Name) && !t.Types.ContainsKey(id.Name))
                        t.Types[id.Name] = t.TypeOfExpr(a.Value, resolve);
                    break;
                case CCallStmt { Call: CCallExpr call }:
                    t.TypeIntrinsic(call, varNames, resolve);
                    break;
                default:
                    throw new NativeBlockBailException();
            }
        }
        return t;
    }

    // Every name a block's statements read or write, a call's arguments included.
    private static IEnumerable<string> IdentifiersOf(IReadOnlyList<CStmt> stmts)
    {
        var pending = new Stack<CExpr>();
        foreach (var st in stmts)
        {
            switch (st)
            {
                case CBindStmt b: pending.Push(b.Value); break;
                case CAssignStmt a: pending.Push(a.Target); pending.Push(a.Value); break;
                case CCallStmt c: pending.Push(c.Call); break;
            }
            while (pending.Count > 0)
                switch (pending.Pop())
                {
                    case CIdentExpr id: yield return id.Name; break;
                    case CCallExpr call:
                        foreach (var arg in call.Args) pending.Push(arg);
                        break;
                    case CAddrOfExpr addr: pending.Push(addr.Operand); break;
                    case CDerefExpr deref: pending.Push(deref.Operand); break;
                    case CBinaryExpr bin: pending.Push(bin.Left); pending.Push(bin.Right); break;
                }
        }
    }

    // The string intrinsics introduce / type a local. A non-intrinsic call as a
    // statement has no typing effect (its result is discarded).
    private void TypeIntrinsic(CCallExpr call, HashSet<string> varNames, Func<string, MethodInfo?> resolve)
    {
        switch (call.Name)
        {
            case "MakeCString":
            {
                string buf = call.Args.OfType<CIdentExpr>().FirstOrDefault()?.Name
                    ?? throw new NativeBlockBailException();
                string str = StrArg(call) ?? throw new NativeBlockBailException();
                if (!Types.ContainsKey(buf))
                    Types[buf] = Types.TryGetValue(str, out var t) ? t : typeof(string);
                break;
            }
            case "MakePrologString":
            case "MakePrologStringEx":
            {
                string outVar = StrArg(call) ?? throw new NativeBlockBailException();
                if (varNames.Contains(outVar)) ToUnify.Add(outVar);
                if (!Types.ContainsKey(outVar))
                {
                    var src = call.Args.FirstOrDefault(a => a is not CAddrOfExpr);
                    Types[outVar] = src is null ? typeof(string) : TypeOfExpr(src, resolve);
                }
                break;
            }
        }
    }

    public Type TypeOfExpr(CExpr e, Func<string, MethodInfo?> resolve) => e switch
    {
        CIntExpr => typeof(long),
        CStringExpr => typeof(string),
        CIdentExpr id => Types.TryGetValue(id.Name, out var t) ? t : throw new NativeBlockBailException(),
        CBinaryExpr b =>
            TypeOfExpr(b.Left, resolve) == typeof(string) || TypeOfExpr(b.Right, resolve) == typeof(string)
                ? throw new NativeBlockBailException()
                : (TypeOfExpr(b.Left, resolve) == typeof(double) || TypeOfExpr(b.Right, resolve) == typeof(double)
                    ? typeof(double) : typeof(long)),
        CCallExpr c when !IsIntrinsic(c.Name) => ModelOf(ResolveOrBail(resolve, c.Name).ReturnType),
        _ => throw new NativeBlockBailException(),
    };

    // ----- shared helpers ----------------------------------------------------

    public static MethodInfo ResolveOrBail(Func<string, MethodInfo?> resolve, string name) =>
        resolve(name) ?? throw new NativeBlockBailException();

    /// <summary>What a text variable of a block is to the program when the
    /// block ends: the atom of its text, or the integer 0 for no text at
    /// all. A null <c>char*</c> is a zero pointer in C, and a program tells
    /// it from an empty text by comparing with 0.</summary>
    public static Shumway.Compiler.Ast.Term TextOutput(string? text)
        => text is null ? new Shumway.Compiler.Ast.IntTerm(0) : new Shumway.Compiler.Ast.AtomTerm(text);

    public static bool IsIntrinsic(string name) =>
        name is "MakeCString" or "MakePrologString" or "MakePrologStringEx";

    /// <summary>ADR-022 (amendment of 2026-12-07): the statement a block
    /// fails with. Its argument is an integer: zero fails the block there,
    /// and the statements after it do not run; anything else goes on.</summary>
    public const string BlockResult = "APC$SUCCFAIL";

    /// <summary>ADR-024 — true for the Arity generic-term struct type in any
    /// pointer form (reftype / preftype / t_reftype), a TermSlot cursor.</summary>
    public static bool IsReftypeCType(CType t) =>
        t.Name is "reftype" or "preftype" or "t_reftype";

    public static string? StrArg(CCallExpr c) =>
        c.Args.OfType<CAddrOfExpr>()
            .Select(a => (a.Operand as CIdentExpr)?.Name)
            .FirstOrDefault(n => n is not null);

    public static Type ModelType(NativeKind k) => k switch
    {
        NativeKind.Int or NativeKind.Long => typeof(long),
        NativeKind.Float or NativeKind.Double => typeof(double),
        NativeKind.String => typeof(string),
        // A boxed long (an address) or a string (a text it was given).
        NativeKind.Pointer => typeof(object),
        _ => throw new NativeBlockBailException(),
    };

    /// <summary>ADR-024 (amendment of 2026-12-10): what a pointer variable of a
    /// block is to the program when the block ends: its address as an integer,
    /// 0 for none, or the atom of a text it was given.</summary>
    public static Shumway.Compiler.Ast.Term PointerOutput(object? value) => value switch
    {
        null => new Shumway.Compiler.Ast.IntTerm(0),
        string text => new Shumway.Compiler.Ast.AtomTerm(text),
        System.IntPtr address => new Shumway.Compiler.Ast.IntTerm(address.ToInt64()),
        _ => new Shumway.Compiler.Ast.IntTerm(System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)),
    };

    /// <summary>An address as the value of a pointer variable. For the IL a
    /// block compiles to, which has no box instruction.</summary>
    public static object BoxAddress(long address) => address;

    public static Type ModelType(CType t)
    {
        if (t.PointerDepth > 0)
            return CScalars.IsCharacter(t.Name) ? typeof(string)   // char* text
                : t.Name is "float" or "double" ? typeof(double)   // out-scalar cell value
                : typeof(long);                                    // out-scalar cell value
        if (t.Name is "float" or "double") return typeof(double);
        if (t.Name is "void") throw new NativeBlockBailException();
        return typeof(long);                                 // scalar integer (C ints)
    }

    /// <summary>Follows a <c>:- c</c> region typedef chain (bounded), accumulating
    /// pointer depth — <c>pchar</c> under <c>typedef char *pchar;</c> resolves to
    /// <c>char*</c>. With no table the type is returned unchanged.</summary>
    public static CType ResolveTypedef(CType t, IReadOnlyDictionary<string, CType>? typedefs)
    {
        if (typedefs is null) return t;
        int depth = t.PointerDepth;
        string name = t.Name;
        for (int guard = 0; guard < 16 && typedefs.TryGetValue(name, out var u); guard++)
        {
            depth += u.PointerDepth;
            name = u.Name;
        }
        return new CType(name, depth);
    }

    public static Type ModelOf(Type t)
    {
        if (t == typeof(string)) return typeof(string);
        if (t == typeof(float) || t == typeof(double)) return typeof(double);
        if (IsIntegral(t)) return typeof(long);
        throw new NativeBlockBailException();
    }

    public static bool IsIntegral(Type t) =>
        t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort)
        || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong)
        || t == typeof(char);

    public static bool IsNumeric(Type t) => IsIntegral(t) || t == typeof(float) || t == typeof(double);
}
