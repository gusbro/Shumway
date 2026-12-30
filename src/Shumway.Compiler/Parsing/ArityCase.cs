using Shumway.Compiler.Ast;

namespace Shumway.Compiler.Parsing;

/// <summary>Arity's <c>case/1</c>, read under arity_compat. A goal
/// <c>case([C1 -&gt; A1, ..., Cn -&gt; An | Default])</c> is the chain
/// <c>( C1 -&gt; A1 ; ... ; Cn -&gt; An ; Default )</c>, with <c>true</c> for a
/// list that ends in <c>[]</c>: the first condition that holds is committed
/// to, and its action may leave choice points. An element that is no
/// <c>-&gt;</c> makes the case fail there. The reader writes the chain where
/// the goal stands, as it writes <c>once/1</c> for a snip, so every later
/// step sees a control construct. A case whose list is not known when the
/// clause is read runs the library's predicate.</summary>
internal static class ArityCase
{
    /// <summary>The clause with every case/1 of its body lowered.</summary>
    internal static Clause Lower(Clause clause)
    {
        if (clause.Term is not CompoundTerm { Functor: ":-", Args.Length: 1 or 2 } rule) return clause;
        int at = rule.Args.Length - 1;
        Term body = LowerGoal(rule.Args[at]);
        if (ReferenceEquals(body, rule.Args[at])) return clause;
        var args = (Term[])rule.Args.Clone();
        args[at] = body;
        return Clause.From(new CompoundTerm(":-", args) { Position = rule.Position });
    }

    private static Term LowerGoal(Term goal)
    {
        Shumway.Core.RecursionGuard.EnsureRoom();
        if (goal is not CompoundTerm c) return goal;
        switch (c.Functor, c.Args.Length)
        {
            case (",", 2):
            {
                // Along the right spine with no recursion: a body is as long
                // as the program wrote it.
                var spine = new List<CompoundTerm>();
                Term rest = goal;
                while (rest is CompoundTerm { Functor: ",", Args.Length: 2 } link)
                {
                    spine.Add(link);
                    rest = link.Args[1];
                }
                Term acc = LowerGoal(rest);
                bool changed = !ReferenceEquals(acc, rest);
                var lefts = new Term[spine.Count];
                for (int i = 0; i < spine.Count; i++)
                {
                    lefts[i] = LowerGoal(spine[i].Args[0]);
                    changed |= !ReferenceEquals(lefts[i], spine[i].Args[0]);
                }
                if (!changed) return goal;
                for (int i = spine.Count - 1; i >= 0; i--)
                    acc = new CompoundTerm(",", new[] { lefts[i], acc }) { Position = spine[i].Position };
                return acc;
            }
            case (";" or "->" or "forall" or "ifthen", 2):
                return WithArgs(c, 0, 1);
            case ("ifthenelse", 3):
                return WithArgs(c, 0, 1, 2);
            case ("\\+" or "not" or "call" or "once" or "ignore", 1):
                return WithArgs(c, 0);
            case ("findall" or "bagof" or "setof", 3):
                return WithArgs(c, 1);
            case ("^", 2):
                return WithArgs(c, 1);
            case ("catch", 3):
                return WithArgs(c, 0, 2);
            case ("case", 1):
                return Chain(c) ?? goal;
            default:
                return goal;
        }
    }

    private static Term WithArgs(CompoundTerm c, params int[] goals)
    {
        Term[]? args = null;
        foreach (int i in goals)
        {
            Term lowered = LowerGoal(c.Args[i]);
            if (ReferenceEquals(lowered, c.Args[i])) continue;
            args ??= (Term[])c.Args.Clone();
            args[i] = lowered;
        }
        return args is null ? c : new CompoundTerm(c.Functor, args) { Position = c.Position };
    }

    // The chain of a case whose list is written out; null for one that is not.
    private static Term? Chain(CompoundTerm call)
    {
        var branches = new List<CompoundTerm>();
        Term rest = call.Args[0];
        Term last;
        while (true)
        {
            if (rest is CompoundTerm { Functor: ".", Args.Length: 2 } cell)
            {
                if (cell.Args[0] is not CompoundTerm { Functor: "->", Args.Length: 2 } branch)
                {
                    // Not a branch: unknown yet if it is a variable, a failure otherwise.
                    if (cell.Args[0] is VarTerm) return null;
                    last = new AtomTerm("fail") { Position = call.Position };
                    break;
                }
                branches.Add(branch);
                rest = cell.Args[1];
                continue;
            }
            if (rest is AtomTerm { Name: "[]" })
            {
                last = new AtomTerm("true") { Position = call.Position };
                break;
            }
            if (rest is not (AtomTerm or CompoundTerm) || branches.Count == 0) return null;
            last = LowerGoal(rest);   // the default, after `|`
            break;
        }
        for (int i = branches.Count - 1; i >= 0; i--)
        {
            var taken = new CompoundTerm("->", new[] { LowerGoal(branches[i].Args[0]), LowerGoal(branches[i].Args[1]) })
                { Position = branches[i].Position };
            last = new CompoundTerm(";", new[] { taken, last }) { Position = call.Position };
        }
        return last;
    }
}
