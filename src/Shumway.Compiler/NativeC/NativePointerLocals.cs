namespace Shumway.Compiler.NativeC;

/// <summary>ADR-024, amendment of 2026-12-09: a variable of a block that is
/// pointed at another (<c>pw = &amp;w</c>, <c>Pw is &amp;w</c>) stands for
/// that one's address in the calls after it. The statement is taken out and
/// each call that passes the pointer passes <c>&amp;w</c>, which is what the
/// three ways a block runs already know how to hand to a function.</summary>
public static class NativePointerLocals
{
    // Deeper than any expression a block is written with; past it the rest
    // is left as it is.
    private const int MaxDepth = 64;

    public static CStmt[] Resolve(CStmt[] stmts, IReadOnlyList<NativeVar> vars)
    {
        bool any = false;
        foreach (var st in stmts)
            if (st is CAssignStmt { Target: CIdentExpr, Value: CAddrOfExpr { Operand: CIdentExpr } }
                or CBindStmt { Value: CAddrOfExpr { Operand: CIdentExpr } })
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

        var pointsAt = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<CStmt>(stmts.Length);
        foreach (var st in stmts)
        {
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
