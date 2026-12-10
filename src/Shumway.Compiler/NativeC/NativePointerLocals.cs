namespace Shumway.Compiler.NativeC;

/// <summary>ADR-024, amendment of 2026-12-09: a variable of a block that is
/// pointed at another (<c>pw = &amp;w</c>, <c>Pw is &amp;w</c>) stands for
/// that one's address in the calls after it. The statement is taken out and
/// each call that passes the pointer passes <c>&amp;w</c>, which is what the
/// three ways a block runs already know how to hand to a function. A local
/// given a char global with memory (<c>p = area</c>) stands for that global
/// wherever it is read, the string intrinsics included: what is written
/// through it is in the global's memory (amendment of 2026-12-10).</summary>
public static class NativePointerLocals
{
    // Deeper than any expression a block is written with; past it the rest
    // is left as it is.
    private const int MaxDepth = 64;

    public static CStmt[] Resolve(CStmt[] stmts, IReadOnlyList<NativeVar> vars,
        Func<string, bool>? isText = null)
    {
        bool any = false;
        foreach (var st in stmts)
            if (st is CAssignStmt { Target: CIdentExpr, Value: CAddrOfExpr { Operand: CIdentExpr } }
                or CBindStmt { Value: CAddrOfExpr { Operand: CIdentExpr } }
                || (isText is not null && GivenText(st, isText) is not null))
            {
                any = true;
                break;
            }
        if (!any) return stmts;

        // A pointer is a variable the block declares with a type that is no
        // reftype. One declared a reftype, by its type's name or through a
        // typedef (the kind the block's analysis gave the variable), holds a
        // cursor: the address of a reftype is that, and the statement keeps
        // meaning it.
        var pointers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var st in stmts)
            if (st is CVarDeclStmt d && !NativeBlockTyping.IsReftypeCType(d.Type))
                pointers.Add(d.Var);
        foreach (var v in vars)
            if (v.Kind == NativeKind.Reftype) pointers.Remove(v.Name);
        // A variable of the clause given a global is its address, a value
        // the block gives back: the statement stays.
        var clauseVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in vars) clauseVars.Add(v.Name);

        var pointsAt = new Dictionary<string, string>(StringComparer.Ordinal);
        var textOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<CStmt>(stmts.Length);
        foreach (var raw in stmts)
        {
            var st = textOf.Count == 0 ? raw : ReadingText(raw, textOf);
            if (isText is not null && GivenText(st, isText) is var (local, global)
                && pointers.Contains(local) && !clauseVars.Contains(local))
            {
                textOf[local] = global;
                pointsAt.Remove(local);
                continue;
            }
            if (st is CAssignStmt { Target: CIdentExpr reassigned }) textOf.Remove(reassigned.Name);
            else if (st is CBindStmt rebound) textOf.Remove(rebound.Var);
            switch (st)
            {
                case CAssignStmt { Target: CIdentExpr p, Value: CAddrOfExpr { Operand: CIdentExpr x } }
                    when pointers.Contains(p.Name):
                    pointsAt[p.Name] = x.Name;
                    break;
                case CBindStmt { Value: CAddrOfExpr { Operand: CIdentExpr x } } bound
                    when pointers.Contains(bound.Var):
                    pointsAt[bound.Var] = x.Name;
                    break;
                case CAssignStmt a:
                {
                    var value = Passed(a.Value, pointsAt, 0);
                    // Given another value, it is a pointer at that no longer.
                    if (a.Target is CIdentExpr target) pointsAt.Remove(target.Name);
                    result.Add(ReferenceEquals(value, a.Value) ? a : a with { Value = value });
                    break;
                }
                case CBindStmt b:
                {
                    var value = Passed(b.Value, pointsAt, 0);
                    pointsAt.Remove(b.Var);
                    result.Add(ReferenceEquals(value, b.Value) ? b : b with { Value = value });
                    break;
                }
                case CCallStmt c:
                {
                    var call = Passed(c.Call, pointsAt, 0);
                    result.Add(ReferenceEquals(call, c.Call) ? c : c with { Call = call });
                    break;
                }
                default:
                    result.Add(st);
                    break;
            }
        }
        return result.ToArray();
    }

    // `p = g`, `p is g` or `p = &g` for a global g with memory: (p, g).
    private static (string Local, string Global)? GivenText(CStmt st, Func<string, bool> isText)
        => st switch
        {
            CAssignStmt { Target: CIdentExpr p, Value: CIdentExpr g } when isText(g.Name) => (p.Name, g.Name),
            CAssignStmt { Target: CIdentExpr p, Value: CAddrOfExpr { Operand: CIdentExpr g } }
                when isText(g.Name) => (p.Name, g.Name),
            CBindStmt { Value: CIdentExpr g } b when isText(g.Name) => (b.Var, g.Name),
            CBindStmt { Value: CAddrOfExpr { Operand: CIdentExpr g } } b when isText(g.Name) => (b.Var, g.Name),
            _ => null,
        };

    // The statement with each read of a local that stands for a global
    // naming the global. What is assigned keeps its name.
    private static CStmt ReadingText(CStmt st, Dictionary<string, string> textOf)
    {
        switch (st)
        {
            case CAssignStmt a:
            {
                var value = Named(a.Value, textOf, 0);
                var target = a.Target is CDerefExpr d ? d with { Operand = Named(d.Operand, textOf, 0) } : a.Target;
                return ReferenceEquals(value, a.Value) && (ReferenceEquals(target, a.Target) || target == a.Target)
                    ? a : a with { Target = target, Value = value };
            }
            case CBindStmt b:
            {
                var value = Named(b.Value, textOf, 0);
                return ReferenceEquals(value, b.Value) ? b : b with { Value = value };
            }
            case CCallStmt c:
            {
                var call = Named(c.Call, textOf, 0);
                return ReferenceEquals(call, c.Call) ? c : c with { Call = call };
            }
            default:
                return st;
        }
    }

    private static CExpr Named(CExpr e, Dictionary<string, string> textOf, int depth)
    {
        if (depth > MaxDepth) return e;
        switch (e)
        {
            case CIdentExpr id when textOf.TryGetValue(id.Name, out var global):
                return new CIdentExpr(global);
            case CCallExpr call:
            {
                CExpr[]? args = null;
                for (int i = 0; i < call.Args.Count; i++)
                {
                    var arg = call.Args[i];
                    // `&p` is the address of the local itself.
                    var named = arg is CAddrOfExpr ? arg : Named(arg, textOf, depth + 1);
                    if (ReferenceEquals(named, arg)) continue;
                    if (args is null)
                    {
                        args = new CExpr[call.Args.Count];
                        for (int k = 0; k < args.Length; k++) args[k] = call.Args[k];
                    }
                    args[i] = named;
                }
                return args is null ? call : call with { Args = args };
            }
            case CBinaryExpr bin:
            {
                var left = Named(bin.Left, textOf, depth + 1);
                var right = Named(bin.Right, textOf, depth + 1);
                return ReferenceEquals(left, bin.Left) && ReferenceEquals(right, bin.Right)
                    ? bin : bin with { Left = left, Right = right };
            }
            case CDerefExpr deref:
            {
                var operand = Named(deref.Operand, textOf, depth + 1);
                return ReferenceEquals(operand, deref.Operand) ? deref : deref with { Operand = operand };
            }
            default:
                return e;
        }
    }

    // The expression with each pointer a function is called with replaced by
    // the address it holds. The string intrinsics name their own arguments.
    private static CExpr Passed(CExpr e, Dictionary<string, string> pointsAt, int depth)
    {
        if (pointsAt.Count == 0 || depth > MaxDepth) return e;
        switch (e)
        {
            case CCallExpr call when !NativeBlockTyping.IsIntrinsic(call.Name):
            {
                CExpr[]? args = null;
                for (int i = 0; i < call.Args.Count; i++)
                {
                    var arg = call.Args[i];
                    var passed = arg is CIdentExpr id && pointsAt.TryGetValue(id.Name, out var at)
                        ? new CAddrOfExpr(new CIdentExpr(at))
                        : Passed(arg, pointsAt, depth + 1);
                    if (ReferenceEquals(passed, arg)) continue;
                    if (args is null)
                    {
                        args = new CExpr[call.Args.Count];
                        for (int k = 0; k < args.Length; k++) args[k] = call.Args[k];
                    }
                    args[i] = passed;
                }
                return args is null ? call : call with { Args = args };
            }
            case CBinaryExpr bin:
            {
                var left = Passed(bin.Left, pointsAt, depth + 1);
                var right = Passed(bin.Right, pointsAt, depth + 1);
                return ReferenceEquals(left, bin.Left) && ReferenceEquals(right, bin.Right)
                    ? bin : bin with { Left = left, Right = right };
            }
            default:
                return e;
        }
    }
}
