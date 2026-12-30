using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Shumway.Compiler.Ast;
using Shumway.Compiler.NativeC;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>ADR-022 item 2 — compiles a native block to a delegate via Expression
/// trees (which JIT to IL), removing the interpreter's per-call dictionaries,
/// boxing and tree-walk. It runs in engine context, so interop functions are
/// resolved to concrete <see cref="MethodInfo"/>s and called directly.
///
/// <para>The value model and typing pass are shared with the build-time
/// inline IL emitter via <see cref="NativeBlockTyping"/> — three CLR types
/// (<c>long</c>/<c>double</c>/<c>string</c>, the int/float/string tier). Any
/// construct outside the tier makes the typing or emit <see cref="NativeBlockBailException">bail</see>,
/// and <see cref="TryCompile"/> returns null so the caller falls back to the
/// interpreter. Under Native AOT (no runtime IL generation) it returns null
/// immediately.</para></summary>
public static class NativeBlockCompiler
{
    private static readonly MethodInfo ReadReg =
        typeof(RegisterMarshalling).GetMethod(nameof(RegisterMarshalling.ReadRegisterAsTerm))!;
    private static readonly MethodInfo UnifyReg =
        typeof(RegisterMarshalling).GetMethod(nameof(RegisterMarshalling.UnifyRegisterWithTerm))!;
    private static readonly MethodInfo FromTermGeneric =
        typeof(PrologEngine).GetMethod(nameof(PrologEngine.FromTerm))!;
    private static readonly MethodInfo ToTermGeneric =
        typeof(PrologEngine).GetMethod(nameof(PrologEngine.ToTerm))!;
    private static readonly PropertyInfo HostProp =
        typeof(Activation).GetProperty(nameof(Activation.Host))!;
    // ADR-022 — persistent scalar `:- c` global accessors.
    private static readonly MethodInfo GetGlobalIntM =
        typeof(PrologEngine).GetMethod(nameof(PrologEngine.GetNativeGlobalInt))!;
    private static readonly MethodInfo SetGlobalIntM =
        typeof(PrologEngine).GetMethod(nameof(PrologEngine.SetNativeGlobalInt))!;
    private static readonly MethodInfo GetGlobalFloatM =
        typeof(PrologEngine).GetMethod(nameof(PrologEngine.GetNativeGlobalFloat))!;
    private static readonly MethodInfo SetGlobalFloatM =
        typeof(PrologEngine).GetMethod(nameof(PrologEngine.SetNativeGlobalFloat))!;
    private static readonly MethodInfo TextOutputM =
        typeof(NativeBlockTyping).GetMethod(nameof(NativeBlockTyping.TextOutput))!;
    // ADR-024 reftype tier:
    private static readonly MethodInfo GetOrCreateSlot =
        typeof(PrologEngine).GetMethod(nameof(PrologEngine.GetOrCreateReftypeSlot),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
    private static readonly MethodInfo MakeForeignM =
        typeof(Activation).GetMethod(nameof(Activation.MakeForeign))!;
    private static readonly MethodInfo UnifyRegCell =
        typeof(Activation).GetMethod(nameof(Activation.UnifyRegisterWithCell))!;
    private static readonly MethodInfo ReadSlotM =
        typeof(NativeBlockCompiler).GetMethod(nameof(ReadReftypeSlot))!;
    // ADR-024 managed-snapshot helpers (the `:- native` Reftype-param path).
    private static readonly MethodInfo MaterializeReftypeM =
        typeof(Reftype).GetMethod(nameof(Reftype.Materialize), new[] { typeof(Term) })!;
    private static readonly MethodInfo DematerializeReftypeM =
        typeof(Reftype).GetMethod(nameof(Reftype.Dematerialize), new[] { typeof(Reftype) })!;
    private static readonly MethodInfo SlotMaterializeM =
        typeof(TermSlot).GetMethod(nameof(TermSlot.Materialize), Type.EmptyTypes)!;
    private static readonly MethodInfo SlotSetValueM =
        typeof(TermSlot).GetMethod(nameof(TermSlot.SetValue))!;
    // ADR-024 — the IL-path P/Invoke entry (Option 1: invoke the resolved native
    // function through the cached calli invoker with pre-evaluated, boxed args).
    private static readonly MethodInfo PInvokeFromIlM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.PInvokeFromIl),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    // ADR-022 — a text global (a char array, an extern char pointer) is read
    // and written where it lives.
    private static readonly MethodInfo ReadTextGlobalM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.ReadTextGlobal),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    private static readonly MethodInfo WriteTextGlobalM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.WriteTextGlobal),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    private static readonly MethodInfo TextToReadM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.TextToRead))!;
    // ADR-024 (Arity amendment): a pointer variable, a boxed address
    // or a text, as the interpreter of blocks holds it.
    private static readonly MethodInfo PointerInputM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.PointerInput))!;
    private static readonly MethodInfo TextInputM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.TextInput))!;
    private static readonly MethodInfo PointerOutputM =
        typeof(NativeBlockTyping).GetMethod(nameof(NativeBlockTyping.PointerOutput))!;
    private static readonly MethodInfo PointerTextM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.PointerText))!;
    private static readonly MethodInfo PointerTextToReadM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.PointerTextToRead))!;
    private static readonly MethodInfo WriteThroughPointerM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.WriteThroughPointer),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    private static readonly MethodInfo TextAddressM =
        typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.TextAddress),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    private static readonly MethodInfo ObjectToInt64M =
        typeof(System.Convert).GetMethod(nameof(System.Convert.ToInt64), new[] { typeof(object) })!;
    private static readonly MethodInfo ObjectToDoubleM =
        typeof(System.Convert).GetMethod(nameof(System.Convert.ToDouble), new[] { typeof(object) })!;

    /// <summary>ADR-024 — the <see cref="TermSlot"/> a register holds (a Foreign
    /// cell), or null. Shared by the Expression-compiled blocks (called from
    /// emitted IL). reads the dereferenced cell directly instead of
    /// materializing a '$foreign'(Id) term per call.</summary>
    public static TermSlot? ReadReftypeSlot(Activation engine, int reg)
    {
        var c = RegisterMarshalling.DerefRegisterCell(engine, reg);
        return c.Tag == Shumway.Core.Tag.Foreign ? engine.AsForeign<TermSlot>(c) : null;
    }

    /// <summary>Compiles the block to a <c>Func&lt;Activation,bool&gt;</c> whose Prolog
    /// variables live in argument registers <paramref name="regOffset"/>.. (in
    /// <paramref name="vars"/> order). Returns null — fall back to the interpreter
    /// — when the block uses an unsupported construct or runtime IL generation is
    /// unavailable.</summary>
    /// <summary>Number of native blocks compiled to a delegate (vs fell back to the
    /// interpreter). Test/diagnostic observability.</summary>
    public static int CompiledCount;

    /// <summary>Bench/diagnostic only: when true, never compile — force the
    /// interpreter fallback. Lets a microbench compare the two paths.</summary>
    public static bool ForceInterpreter;

    public static Func<Activation, bool>? TryCompile(IReadOnlyList<NativeVar> vars,
        IReadOnlyList<CStmt> stmts, IReadOnlyList<NativeScalarGlobal> scalarGlobals,
        int regOffset, Func<string, MethodInfo?> resolve, PrologEngine? host = null)
    {
        if (ForceInterpreter) return null;
        if (!Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
            return null;
        try
        {
            var del = new Builder(vars, stmts, scalarGlobals, regOffset, resolve, host).Compile();
            System.Threading.Interlocked.Increment(ref CompiledCount);
            return del;
        }
        catch (NativeBlockBailException ex)
        {
            if (System.Environment.GetEnvironmentVariable("SHUMWAY_NATIVE_TRACE") == "1")
                System.Console.WriteLine("[NativeBlockCompiler] BAIL at:\n" + ex.StackTrace);
            return null;
        }
    }

    private sealed class Builder
    {
        private readonly IReadOnlyList<NativeVar> _vars;
        private readonly IReadOnlyList<CStmt> _stmts;
        private readonly IReadOnlyList<NativeScalarGlobal> _scalarGlobals;
        private readonly Dictionary<string, bool> _scalarFloat = new();
        private readonly int _regOffset;
        private readonly Func<string, MethodInfo?> _resolve;
        private readonly PrologEngine? _hostInstance;
        private readonly Dictionary<string, int> _varIndex = new();
        private readonly Dictionary<string, ParameterExpression> _locals = new();
        private Dictionary<string, Type> _types = null!;
        private HashSet<string> _toUnify = null!;
        private HashSet<string> _reftypeVars = null!;
        private ParameterExpression _engine = null!;
        private ParameterExpression _host = null!;
        private LabelTarget _ret = null!;

        public Builder(IReadOnlyList<NativeVar> vars, IReadOnlyList<CStmt> stmts,
            IReadOnlyList<NativeScalarGlobal> scalarGlobals,
            int regOffset, Func<string, MethodInfo?> resolve, PrologEngine? host = null)
        {
            _vars = vars; _stmts = stmts; _scalarGlobals = scalarGlobals;
            _regOffset = regOffset; _resolve = resolve; _hostInstance = host;
            for (int i = 0; i < vars.Count; i++) _varIndex[vars[i].Name] = i;
            foreach (var g in scalarGlobals) _scalarFloat[g.Name] = g.IsFloat;
        }

        public Func<Activation, bool> Compile()
        {
            var typing = NativeBlockTyping.Compute(_vars, _stmts, _resolve,
                _hostInstance?.NativeTypedefsView,
                _hostInstance is null ? null : _hostInstance.IsNativeText);
            _textGlobalNames = typing.TextGlobals;
            _types = typing.Types;
            _toUnify = typing.ToUnify;
            _reftypeVars = typing.ReftypeVars;
            // ADR-022 — a scalar `:- c` global's local is typed from its declared C
            // kind (long/double), overriding the block-local guess, so seed/flush
            // and the persistent storage agree.
            foreach (var g in _scalarGlobals)
                _types[g.Name] = g.IsFloat ? typeof(double) : typeof(long);

            _engine = Expression.Parameter(typeof(Activation), "engine");
            _host = Expression.Variable(typeof(PrologEngine), "host");
            _ret = Expression.Label(typeof(bool), "ret");

            var locals = new List<ParameterExpression> { _host };
            var body = new List<Expression>
            {
                // host = (PrologEngine)engine.Host
                Expression.Assign(_host,
                    Expression.Convert(Expression.Property(_engine, HostProp), typeof(PrologEngine))),
            };
            foreach (var (name, type) in _types)
            {
                var local = Expression.Variable(type, name);
                _locals[name] = local;
                locals.Add(local);
            }
            // ADR-024 — reftype locals are TermSlot cursors.
            foreach (var name in _reftypeVars)
            {
                var local = Expression.Variable(typeof(TermSlot), name);
                _locals[name] = local;
                locals.Add(local);
            }

            // Marshal inputs (Prolog → typed local).
            foreach (var v in _vars)
                if (v.Mode == NativeMode.Input)
                    body.Add(Expression.Assign(_locals[v.Name], ReadInput(v)));

            // ADR-022 — seed each scalar global from per-engine persistent storage.
            foreach (var g in _scalarGlobals)
                body.Add(Expression.Assign(_locals[g.Name],
                    Expression.Call(_host, g.IsFloat ? GetGlobalFloatM : GetGlobalIntM,
                        Expression.Constant(g.Name))));

            // Run the statements.
            foreach (var st in _stmts)
                EmitStmt(st, body);

            // Marshal outputs (typed local → Prolog) + unify; a failed unify
            // returns false from the whole block.
            foreach (var v in _vars)
                if (_toUnify.Contains(v.Name))
                    body.Add(UnifyOutput(v));

            body.Add(Expression.Label(_ret, Expression.Constant(true)));
            var block = Expression.Block(typeof(bool), locals, body);
            return Expression.Lambda<Func<Activation, bool>>(block, _engine).Compile();
        }

        // ----- statement / expression emit ---------------------------------

        private void EmitStmt(CStmt st, List<Expression> body)
        {
            switch (st)
            {
                case CVarDeclStmt:
                    break;   // local already declared from the typing pass
                case CBindStmt b:
                {
                    var local = _locals[b.Var];
                    // ADR-024 — `H is buf` where H is a holder var and buf is a
                    // holder global: H = the global's slot.
                    if (_reftypeVars.Contains(b.Var) && b.Value is CIdentExpr hg
                        && !_locals.ContainsKey(hg.Name))
                    {
                        body.Add(Expression.Assign(local, EmitGetSlot(hg.Name)));
                        break;
                    }
                    if (local.Type == typeof(object) && AddressedTextGlobal(b.Value) is { } pointed)
                    {
                        body.Add(Expression.Assign(local, pointed));
                        break;
                    }
                    body.Add(Expression.Assign(local, Coerce(EmitExpr(b.Value), local.Type)));
                    break;
                }
                case CAssignStmt { Target: CIdentExpr id } a:
                {
                    if (IsTextGlobal(id.Name)) throw new NativeBlockBailException();
                    var local = _locals[id.Name];
                    if (local.Type == typeof(object) && AddressedTextGlobal(a.Value) is { } assigned)
                    {
                        body.Add(Expression.Assign(local, assigned));
                        break;
                    }
                    body.Add(Expression.Assign(local, Coerce(EmitExpr(a.Value), local.Type)));
                    // ADR-022 — write-through to persistent storage for a scalar global.
                    if (_scalarFloat.TryGetValue(id.Name, out bool isFloat))
                        body.Add(Expression.Call(_host, isFloat ? SetGlobalFloatM : SetGlobalIntM,
                            Expression.Constant(id.Name), local));
                    break;
                }
                case CCallStmt { Call: CCallExpr call }:
                    EmitCallStmt(call, body);
                    break;
                default:
                    throw new NativeBlockBailException();
            }
        }

        private void EmitCallStmt(CCallExpr call, List<Expression> body)
        {
            // ADR-024 — a `:- native` P/Invoke call as a statement: its result is
            // discarded but its side effects (reftype write-back) still run.
            if (IsNativePInvoke(call, out var nres))
            {
                body.Add(EmitNativeCall(call, nres));
                return;
            }
            switch (call.Name)
            {
                case NativeBlockTyping.BlockResult:
                {
                    // ADR-022 (Arity amendment): zero fails the block there.
                    if (call.Args.Count != 1) throw new NativeBlockBailException();
                    body.Add(Expression.IfThen(
                        Expression.Equal(Coerce(EmitExpr(call.Args[0]), typeof(long)), Expression.Constant(0L)),
                        Expression.Return(_ret, Expression.Constant(false))));
                    break;
                }
                case "MakeCString":
                {
                    string buf = call.Args.OfType<CIdentExpr>().FirstOrDefault()?.Name
                        ?? throw new NativeBlockBailException();
                    string str = NativeBlockTyping.StrArg(call) ?? throw new NativeBlockBailException();
                    if (IsTextGlobal(buf))
                    {
                        // The text goes to the global's memory, within the
                        // length given and the array's size, and the local
                        // keeps what the memory holds.
                        Expression length = call.Args.Count >= 2 && call.Args[1] is not CAddrOfExpr
                            ? Coerce(EmitExpr(call.Args[1]), typeof(long)) : Expression.Constant(0L);
                        body.Add(Expression.Assign(_locals[buf], Expression.Call(WriteTextGlobalM, _host,
                            TextGlobal(buf), Coerce(_locals[str], typeof(string)), length)));
                        _freshText.Add(buf);
                        break;
                    }
                    if (_varIndex.ContainsKey(buf) && _locals[buf].Type == typeof(object))
                    {
                        // A pointer variable that holds an address: the text
                        // goes there, which may be a text global's memory.
                        Expression length = call.Args.Count >= 2 && call.Args[1] is not CAddrOfExpr
                            ? Coerce(EmitExpr(call.Args[1]), typeof(long)) : Expression.Constant(0L);
                        body.Add(Expression.Assign(_locals[buf], Expression.Call(WriteThroughPointerM,
                            _locals[buf], _host, Coerce(_locals[str], typeof(string)), length)));
                        _freshText.Clear();
                        break;
                    }
                    var dst = _locals[buf];
                    body.Add(Expression.Assign(dst, Coerce(_locals[str], dst.Type)));
                    break;
                }
                case "MakePrologString":
                case "MakePrologStringEx":
                {
                    string outVar = NativeBlockTyping.StrArg(call) ?? throw new NativeBlockBailException();
                    var src = call.Args.FirstOrDefault(a => a is not CAddrOfExpr) ?? throw new NativeBlockBailException();
                    var dst = _locals[outVar];
                    Expression text = EmitExpr(src);
                    // A name nothing gave a text is an error that names it.
                    if (src is CIdentExpr named && text.Type == typeof(string))
                        text = Expression.Call(TextToReadM, text,
                            Expression.Constant(named.Name), Expression.Constant(call.Name));
                    // An address: the text there now, none for 0.
                    else if (src is CIdentExpr pointer && text.Type == typeof(object))
                        text = Expression.Call(PointerTextToReadM, text, _host,
                            Expression.Constant(pointer.Name), Expression.Constant(call.Name));
                    else if (text.Type == typeof(long) || text.Type == typeof(object))
                        text = Expression.Call(PointerTextM, Expression.Convert(text, typeof(object)), _host);
                    body.Add(Expression.Assign(dst, Coerce(text, dst.Type)));
                    break;
                }
                default:
                    // A non-intrinsic interop call as a statement — its result is
                    // discarded (the Block pops it).
                    body.Add(EmitInteropCall(call));
                    break;
            }
        }

        private Expression EmitExpr(CExpr e) => e switch
        {
            CIntExpr n => Expression.Constant(n.Value),
            CStringExpr s => Expression.Constant(s.Value, typeof(string)),
            // ADR-024 — `&name` is the reftype global's slot cursor.
            CAddrOfExpr { Operand: CIdentExpr g } => EmitGetSlot(g.Name),
            CIdentExpr id when IsTextGlobal(id.Name) => EmitTextGlobalRead(id.Name),
            CIdentExpr id => _locals.TryGetValue(id.Name, out var l) ? l : throw new NativeBlockBailException(),
            CBinaryExpr b => EmitBinary(b.Op, EmitExpr(b.Left), EmitExpr(b.Right)),
            // ADR-024 — a `:- native` P/Invoke call used as a value (Option 1).
            CCallExpr nc when IsNativePInvoke(nc, out var nres) =>
                UnboxNativeResult(EmitNativeCall(nc, nres), nres.Signature!.ReturnType),
            CCallExpr c when !NativeBlockTyping.IsIntrinsic(c.Name) =>
                NormalizeToModel(EmitInteropCall(c), NativeBlockTyping.ResolveOrBail(_resolve, c.Name).ReturnType),
            _ => throw new NativeBlockBailException(),
        };

        /// <summary>True for a char array of a `:- c` region or an extern char
        /// pointer: native memory, not a value of the block.</summary>
        private bool IsTextGlobal(string name) => _textGlobalNames.Contains(name);

        private HashSet<string> _textGlobalNames = new();

        // A pointer variable given a text global (`P is area`, `P is &area`):
        // the address of its memory, boxed.
        private Expression? AddressedTextGlobal(CExpr value)
        {
            string? name = value switch
            {
                CIdentExpr id => id.Name,
                CAddrOfExpr { Operand: CIdentExpr id } => id.Name,
                _ => null,
            };
            if (name is null || !IsTextGlobal(name)) return null;
            return Expression.Convert(Expression.Call(TextAddressM, _host, TextGlobal(name)), typeof(object));
        }
        // The text globals whose local holds what their memory holds: written
        // or read by the block since the last call. A call may have changed
        // the memory, so the next read takes it again.
        private readonly HashSet<string> _freshText = new();

        private Expression EmitTextGlobalRead(string name)
        {
            var local = _locals[name];
            if (_freshText.Contains(name)) return local;
            _freshText.Add(name);
            return Expression.Assign(local, Expression.Call(ReadTextGlobalM, _host, TextGlobal(name), local));
        }

        // One reference for each global the block names: the block is this
        // engine's, and the reference keeps where the engine found the text.
        private readonly Dictionary<string, NativeRuntime.TextGlobalRef> _textGlobals = new();

        private Expression TextGlobal(string name)
        {
            if (!_textGlobals.TryGetValue(name, out var global))
                _textGlobals[name] = global = new NativeRuntime.TextGlobalRef(name);
            return Expression.Constant(global);
        }

        /// <summary>True if <paramref name="c"/> is a `:- native` function that
        /// resolves to a P/Invoke target (a native library export, not a C# interop
        /// method — those go through <see cref="EmitInteropCall"/>'s snapshot path).</summary>
        private bool IsNativePInvoke(CCallExpr c, out NativeRuntime.NativeResolution res)
        {
            res = null!;
            if (_hostInstance is null || !_hostInstance.IsNativeFunction(c.Name, c.Args.Count)) return false;
            res = _hostInstance.ResolveNativeCall(c.Name, c.Args.Count);
            return res.CsMethod is null && res.Signature is not null;
        }

        /// <summary>Emits the Option-1 P/Invoke call: box each non-reftype argument,
        /// name each reftype global, and invoke <see cref="NativeBlockRunner.PInvokeFromIl"/>
        /// (which materializes / marshals / writes back). Bails a block whose native
        /// call uses an out-scalar parameter — those write back to a block-local and
        /// stay on the interpreter.</summary>
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "A block is compiled only where RuntimeCaps.SupportsRuntimeCodegen holds (TryCompile); elsewhere it is interpreted.")]
        private Expression EmitNativeCall(CCallExpr c, NativeRuntime.NativeResolution res)
        {
            var sig = res.Signature!;
            if (c.Args.Count != sig.ParamKinds.Length) throw new NativeBlockBailException();
            var argExprs = new Expression[c.Args.Count];
            var kinds = new byte[c.Args.Count];
            var names = new string?[c.Args.Count];
            // OutScalar params: (index, the block-local to write back, the read-back
            // model type). Seeded from the local; restored after the call.
            List<(int Index, ParameterExpression Local, Type Model, string Name)>? outLocals = null;
            for (int i = 0; i < c.Args.Count; i++)
            {
                var k = sig.ParamKinds[i];
                kinds[i] = (byte)k;
                // ADR-024 (Arity amendment): a pointer variable is passed
                // as it is, whatever it points at.
                if (c.Args[i] is CIdentExpr pv && _varIndex.ContainsKey(pv.Name)
                    && _locals.TryGetValue(pv.Name, out var pl) && pl.Type == typeof(object))
                {
                    if (k is NativeCall.Kind.OutScalar or NativeCall.Kind.OutString)
                        kinds[i] = (byte)NativeCall.Kind.Scalar;
                    else if (k != NativeCall.Kind.StringIn && k != NativeCall.Kind.Scalar)
                        throw new NativeBlockBailException();
                    argExprs[i] = pl;
                    continue;
                }
                if (k != NativeCall.Kind.Reftype && NativeBlockRunner.IsPointerParam(sig, i, k)
                    && ReftypeArgName(c.Args[i]) is { } tn && IsTextGlobal(tn))
                {
                    // The global's own memory, named or by its address, to any
                    // pointer: its address is what is passed.
                    if (k != NativeCall.Kind.StringIn) kinds[i] = (byte)NativeCall.Kind.Scalar;
                    argExprs[i] = Expression.Convert(TextGlobal(tn), typeof(object));
                    continue;
                }
                if (k == NativeCall.Kind.Reftype)
                {
                    names[i] = ReftypeArgName(c.Args[i]) ?? throw new NativeBlockBailException();
                    argExprs[i] = Expression.Constant(null, typeof(object));
                }
                else if (k == NativeCall.Kind.OutScalar)
                {
                    string ln = ReftypeArgName(c.Args[i]) ?? throw new NativeBlockBailException();   // &local
                    if (!_locals.TryGetValue(ln, out var local)) throw new NativeBlockBailException();
                    argExprs[i] = Expression.Convert(local, typeof(object));   // seed (box current value)
                    Type elem = sig.ParamElemTypes[i];
                    Type model = elem == typeof(float) || elem == typeof(double) ? typeof(double) : typeof(long);
                    (outLocals ??= new()).Add((i, local, model, ln));
                }
                else if (k == NativeCall.Kind.StringIn
                    && c.Args[i] is CAddrOfExpr { Operand: CIdentExpr { Name: var cn } }
                    && _locals.TryGetValue(cn, out var character) && character.Type == typeof(long))
                {
                    // The address of one character: the function writes it there.
                    kinds[i] = (byte)NativeCall.Kind.OutScalar;
                    argExprs[i] = Expression.Convert(character, typeof(object));
                    (outLocals ??= new()).Add((i, character, typeof(long), cn));
                }
                else if (k == NativeCall.Kind.OutString)
                {
                    string ln = ReftypeArgName(c.Args[i]) ?? throw new NativeBlockBailException();   // &local
                    if (!_locals.TryGetValue(ln, out var local)) throw new NativeBlockBailException();
                    argExprs[i] = Expression.Constant(null, typeof(object));   // no seed (out-only)
                    (outLocals ??= new()).Add((i, local, typeof(string), ln));
                }
                else
                {
                    argExprs[i] = Expression.Convert(EmitExpr(c.Args[i]), typeof(object));   // box
                }
            }
            // What the function runs may write a text global's memory.
            _freshText.Clear();
            var argsArr = Expression.NewArrayInit(typeof(object), argExprs);
            var kindsC = Expression.Constant(kinds);
            var namesC = Expression.Constant(names, typeof(string[]));
            if (outLocals is null)
                return Expression.Call(PInvokeFromIlM, _host, Expression.Constant(res),
                    argsArr, kindsC, namesC, Expression.Constant(null, typeof(object[])));
            // With out-scalars: allocate the read-back box, call, store each result
            // into its block-local, then yield the call result.
            var outBox = Expression.Variable(typeof(object[]), "outbox");
            var resultVar = Expression.Variable(typeof(object), "ncres");
            var seq = new List<Expression>
            {
                Expression.Assign(outBox,
                    Expression.NewArrayBounds(typeof(object), Expression.Constant(c.Args.Count))),
                Expression.Assign(resultVar, Expression.Call(PInvokeFromIlM, _host,
                    Expression.Constant(res), argsArr, kindsC, namesC, outBox)),
            };
            foreach (var (idx, local, model, name) in outLocals)
            {
                seq.Add(Expression.Assign(local, Coerce(
                    Expression.Convert(Expression.ArrayIndex(outBox, Expression.Constant(idx)), model),
                    local.Type)));
                // A scalar global the function wrote through its address is
                // kept as an assignment to it is (ADR-022).
                if (_scalarFloat.TryGetValue(name, out bool isFloat))
                    seq.Add(Expression.Call(_host, isFloat ? SetGlobalFloatM : SetGlobalIntM,
                        Expression.Constant(name), local));
            }
            seq.Add(resultVar);
            return Expression.Block(new[] { outBox, resultVar }, seq);
        }

        /// <summary>Unboxes the boxed-long / boxed-double result of a native P/Invoke
        /// call to its model type (void as a value is a bail).</summary>
        private static Expression UnboxNativeResult(Expression call, Type returnType)
        {
            if (returnType == typeof(void)) throw new NativeBlockBailException();
            Type model = returnType == typeof(double) || returnType == typeof(float)
                ? typeof(double) : typeof(long);
            return Expression.Convert(call, model);
        }

        // host.GetOrCreateReftypeSlot(name) — the slot for a reftype global.
        private Expression EmitGetSlot(string name)
            => Expression.Call(_host, GetOrCreateSlot, Expression.Constant(name));

        private static readonly System.Reflection.MethodInfo IntegerQuotient =
            typeof(NativeBlockRunner).GetMethod(nameof(NativeBlockRunner.Quotient),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        private Expression EmitBinary(char op, Expression l, Expression r)
        {
            if (l.Type == typeof(string) || r.Type == typeof(string)) throw new NativeBlockBailException();
            var t = l.Type == typeof(double) || r.Type == typeof(double) ? typeof(double) : typeof(long);
            l = Coerce(l, t); r = Coerce(r, t);
            return op switch
            {
                '+' => Expression.Add(l, r),
                '-' => Expression.Subtract(l, r),
                '*' => Expression.Multiply(l, r),
                '/' => t == typeof(long) ? Expression.Call(IntegerQuotient, l, r) : Expression.Divide(l, r),
                _ => throw new NativeBlockBailException(),
            };
        }

        private Expression EmitInteropCall(CCallExpr c)
        {
            var m = NativeBlockTyping.ResolveOrBail(_resolve, c.Name);
            var ps = m.GetParameters();
            if (c.Args.Count != ps.Length) throw new NativeBlockBailException();
            var args = new Expression[ps.Length];
            // ADR-024 managed-snapshot writebacks: temps + the pre/post statements
            // that materialize each reftype global to a Reftype and write the mutated
            // snapshot back. Built only when a Reftype parameter is present.
            List<ParameterExpression>? temps = null;
            List<Expression>? pre = null;
            List<Expression>? writebacks = null;
            for (int i = 0; i < ps.Length; i++)
            {
                // ADR-024 — a Reftype parameter (the `:- native` materializer tier):
                // snapshot the reftype global's term, pass the managed Reftype, and
                // write the (possibly mutated) snapshot back after the call — mirrors
                // NativeBlockRunner.CallInterop.
                if (ps[i].ParameterType == typeof(Reftype) && ReftypeArgName(c.Args[i]) is { } sn)
                {
                    var slotVar = Expression.Variable(typeof(TermSlot), "snapslot" + i);
                    var snap = Expression.Variable(typeof(Reftype), "snap" + i);
                    (temps ??= new()).Add(slotVar);
                    temps.Add(snap);
                    (pre ??= new()).Add(Expression.Assign(slotVar, EmitGetSlot(sn)));
                    pre.Add(Expression.Assign(snap, Expression.Call(MaterializeReftypeM,
                        Expression.Call(slotVar, SlotMaterializeM))));
                    (writebacks ??= new()).Add(Expression.Call(slotVar, SlotSetValueM,
                        Expression.Call(DematerializeReftypeM, snap)));
                    args[i] = snap;
                    continue;
                }
                // ADR-024 — a TermSlot parameter receives a reftype global
                // (`'fn'(par1ref)` → its slot) or a reftype variable (a TermSlot
                // local).
                if (ps[i].ParameterType == typeof(TermSlot))
                {
                    if (c.Args[i] is CIdentExpr cid && _locals.TryGetValue(cid.Name, out var rl))
                        args[i] = rl;
                    else if (ReftypeArgName(c.Args[i]) is { } rn)
                        args[i] = EmitGetSlot(rn);
                    else
                        throw new NativeBlockBailException();
                    continue;
                }
                args[i] = Coerce(EmitExpr(c.Args[i]), ps[i].ParameterType);
            }
            Expression call = Expression.Call(m, args);
            // What the method runs may write a text global's memory.
            _freshText.Clear();
            if (writebacks is null) return call;
            // Sequence: materialize snapshots, call (capturing the result),
            // write each snapshot back, yield the result.
            var seq = new List<Expression>(pre!);
            if (call.Type == typeof(void))
            {
                seq.Add(call);
                seq.AddRange(writebacks);
                return Expression.Block(temps!, seq);
            }
            var resultVar = Expression.Variable(call.Type, "ncresult");
            temps!.Add(resultVar);
            seq.Add(Expression.Assign(resultVar, call));
            seq.AddRange(writebacks);
            seq.Add(resultVar);
            return Expression.Block(temps!, seq);
        }

        // ----- marshalling -------------------------------------------------

        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "A block is compiled only where RuntimeCaps.SupportsRuntimeCodegen holds (TryCompile); elsewhere it is interpreted.")]
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2060",
            Justification = "A block is compiled only where RuntimeCaps.SupportsRuntimeCodegen holds (TryCompile); elsewhere it is interpreted.")]
        private Expression ReadInput(NativeVar v)
        {
            int reg = _regOffset + _varIndex[v.Name];
            // ADR-024 — a reftype input is the slot handle (a Foreign cell).
            if (v.Kind == NativeKind.Reftype)
                return Expression.Call(ReadSlotM, _engine, Expression.Constant(reg));
            var term = Expression.Call(ReadReg, _engine, Expression.Constant(reg));
            if (v.Kind == NativeKind.Pointer)
                return Expression.Call(PointerInputM, _host, term);
            if (v.Kind == NativeKind.String)
                return Expression.Call(TextInputM, _host, term);
            return Expression.Call(_host,
                FromTermGeneric.MakeGenericMethod(NativeBlockTyping.ModelType(v.Kind)), term);
        }

        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "A block is compiled only where RuntimeCaps.SupportsRuntimeCodegen holds (TryCompile); elsewhere it is interpreted.")]
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2060",
            Justification = "A block is compiled only where RuntimeCaps.SupportsRuntimeCodegen holds (TryCompile); elsewhere it is interpreted.")]
        private Expression UnifyOutput(NativeVar v)
        {
            int reg = _regOffset + _varIndex[v.Name];
            var local = _locals[v.Name];
            // ADR-024 — a reftype output binds the register to the slot's Foreign
            // cell: engine.UnifyRegisterWithCell(reg, engine.MakeForeign(slot)).
            if (v.Kind == NativeKind.Reftype)
            {
                var foreign = Expression.Call(_engine, MakeForeignM,
                    Expression.Convert(local, typeof(object)));
                var unifyCell = Expression.Call(_engine, UnifyRegCell, Expression.Constant(reg), foreign);
                return Expression.IfThen(Expression.Not(unifyCell),
                    Expression.Return(_ret, Expression.Constant(false)));
            }
            Expression term = v.Kind == NativeKind.String
                ? Expression.Call(TextOutputM, Coerce(local, typeof(string)))
                : v.Kind == NativeKind.Pointer
                ? Expression.Call(PointerOutputM, Coerce(local, typeof(object)))
                : Expression.Call(_host, ToTermGeneric.MakeGenericMethod(NativeBlockTyping.ModelType(v.Kind)),
                    Coerce(local, NativeBlockTyping.ModelType(v.Kind)));
            var unify = Expression.Call(UnifyReg, _engine, Expression.Constant(reg), term);
            return Expression.IfThen(Expression.Not(unify),
                Expression.Return(_ret, Expression.Constant(false)));
        }

        /// <summary>The reftype-global name an interop argument names (`par1ref` or
        /// `&amp;par1ref`), or null.</summary>
        private static string? ReftypeArgName(CExpr e) => e switch
        {
            CIdentExpr id => id.Name,
            CAddrOfExpr { Operand: CIdentExpr id } => id.Name,
            _ => null,
        };

        /// <summary>Coerce a model-typed expression (long/double/string, or a
        /// pointer variable's object) to a target CLR type (a local's type or an
        /// interop parameter type), as the interpreter of blocks converts.</summary>
        private Expression Coerce(Expression e, Type target)
        {
            if (e.Type == target) return e;
            if (target == typeof(object)) return Expression.Convert(e, typeof(object));
            if (e.Type == typeof(object))
            {
                if (target == typeof(string)) return Expression.Call(PointerTextM, e, _host);
                if (NativeBlockTyping.IsIntegral(target))
                    return Expression.Convert(Expression.Call(ObjectToInt64M, e), target);
                if (target == typeof(double) || target == typeof(float))
                    return Expression.Convert(Expression.Call(ObjectToDoubleM, e), target);
                throw new NativeBlockBailException();
            }
            if (target == typeof(string)) return e.Type == typeof(string) ? e : throw new NativeBlockBailException();
            if (NativeBlockTyping.IsNumeric(target) && NativeBlockTyping.IsNumeric(e.Type))
                return Expression.Convert(e, target);
            throw new NativeBlockBailException();
        }

        /// <summary>Wrap an interop call so its result is one of the model types
        /// (long/double/string) for use as a value.</summary>
        private static Expression NormalizeToModel(Expression call, Type returnType)
        {
            if (returnType == typeof(void)) throw new NativeBlockBailException();   // void can't be a value
            var model = NativeBlockTyping.ModelOf(returnType);
            return call.Type == model ? call : Expression.Convert(call, model);
        }
    }
}
