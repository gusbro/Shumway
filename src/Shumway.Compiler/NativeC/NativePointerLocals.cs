namespace Shumway.Compiler.NativeC;

/// <summary>ADR-024, amendment of 2026-12-09: a local of a block that is
/// pointed at a variable (<c>pw = &amp;w</c>) stands for that variable's
/// address in the calls after it. The assignment is taken out and each call
/// that passes the pointer passes <c>&amp;w</c>, which is what the three ways
/// a block runs already know how to hand to a function.</summary>
public static class NativePointerLocals
{
    // Deeper than any expression a block is written with; past it the rest
    // is left as it is.
    private const int MaxDepth = 64;

    public static CStmt[] Resolve(CStmt[] stmts, IReadOnlyList<NativeScalarGlobal> scalarGlobals)
    {
        bool any = false;
        foreach (var st in stmts)
            if (st is CAssignStmt { Target: CIdentExpr, Value: CAddrOfExpr { Operand: CIdentExpr } })
            {
                any = true;
                break;
            }
        if (!any) return stmts;

        // A pointer is a local the block declares, and it points at another
        // such local or at a scalar global. Not at a reftype or a char buffer
        // of the program: the address of one of those is its cursor, and the
        // assignment keeps meaning that.
        var locals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var st in stmts)
            if (st is CVarDeclStmt d && !NativeBlockTyping.IsReftypeCType(d.Type))
                locals.Add(d.Var);
        var pointable = new HashSet<string>(locals, StringComparer.Ordinal);
        foreach (var g in scalarGlobals) pointable.Add(g.Name);

        var pointsAt = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<CStmt>(stmts.Length);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case CAssignStmt { Target: CIdentExpr p, Value: CAddrOfExpr { Operand: CIdentExpr x } }
                    when locals.Contains(p.Name) && pointable.Contains(x.Name):
                    pointsAt[p.Name] = x.Name;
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
