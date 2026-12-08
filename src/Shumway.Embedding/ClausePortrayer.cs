using System.IO;
using System.Text;
using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>
/// clause pretty-printer with width-aware multi-line
/// layout. Drives the <c>portray_clause/1,2</c> builtins and the
/// listing path. Output matches the SWI / SICStus convention:
///
/// <list type="bullet">
/// <item>Fact (head only, or body == <c>true</c>) — one line,
///   trailing period.</item>
/// <item>Rule — head with trailing <c> :-</c>, each body goal on
///   its own line indented 4 spaces, period at the end of the
///   last goal.</item>
/// <item><strong>Any <c>,</c>-conjunction always breaks across
///   lines</strong>, paren-wrapped when it sits inside an argument:
///   <c>( g1, g2, ... )</c> with each goal aligned past the
///   opening <c>(</c>.</item>
/// <item>Once a compound has any sub-term that needs multi-line
///   (i.e. contains a <c>,</c>-chain anywhere recursively), its
///   args are placed each on their own line aligned past the
///   functor's opening <c>(</c>.</item>
/// <item>Anything else (atoms, numbers, vars, conjunction-free
///   compounds) renders inline through <see cref="AstTermRenderer"/>.</item>
/// </list>
///
/// <para>Two AST transforms run before layout:</para>
/// <list type="bullet">
/// <item><strong>Demangle</strong> — ModuleRewrite-mangled local
///   predicate names (<c>user$helper</c>) → source-spelled
///   (<c>helper</c>).</item>
/// <item><strong>Variable naming</strong> — a clause as written keeps its
///   parser-given names; one with variables the program did not write (a
///   grammar rule's translation, a heap round-trip) has them all named
///   <c>A</c>, <c>B</c>, <c>C</c>, … in order of first occurrence.</item>
/// </list>
/// </summary>
public static class ClausePortrayer
{
    /// <summary>Prints <paramref name="clauseTerm"/> as a clause to
    /// <paramref name="output"/>, ending with a terminating period
    /// and newline. The term's shape (fact / rule / DCG /
    /// directive) is detected from its structure.</summary>
    public static void Print(TextWriter output, Term clauseTerm)
        => Print(output, clauseTerm, arityQuotes: false);

    /// <summary>As <see cref="Print(TextWriter, Term)"/>; with
    /// <paramref name="arityQuotes"/> a quoted atom is written as Arity's
    /// reader takes it (ADR-040), for a clause an Arity program reads back.</summary>
    public static void Print(TextWriter output, Term clauseTerm, bool arityQuotes)
    {
        Term t = DemangleTerm(clauseTerm);
        t = StripHookOrderGuard(t);
        t = NameVariables(t);

        if (t is CompoundTerm rule && rule.Functor == ":-" && rule.Args.Length == 2)
        {
            Term head = rule.Args[0];
            Term body = rule.Args[1];
            if (body is AtomTerm at && at.Name == "true")
            {
                output.WriteLine(Terminated(AstTermRenderer.RenderQuoted(head, arityQuotes: arityQuotes)));
                return;
            }
            output.WriteLine(AstTermRenderer.RenderQuoted(head, arityQuotes: arityQuotes) + " :-");
            WriteBodyTerminated(output, body, arityQuotes);
            return;
        }
        if (t is CompoundTerm dcg && dcg.Functor == "-->" && dcg.Args.Length == 2)
        {
            output.WriteLine(AstTermRenderer.RenderQuoted(dcg.Args[0], arityQuotes: arityQuotes) + " -->");
            WriteBodyTerminated(output, dcg.Args[1], arityQuotes);
            return;
        }
        if (t is CompoundTerm dir && dir.Functor == ":-" && dir.Args.Length == 1)
        {
            output.WriteLine(Terminated(
                ":- " + AstTermRenderer.RenderQuoted(dir.Args[0], 1199, arityQuotes: arityQuotes)));
            return;
        }
        output.WriteLine(Terminated(AstTermRenderer.RenderQuoted(t, arityQuotes: arityQuotes)));
    }

    /// <summary>Drops the order guard the loader wraps an in-file
    /// <c>term_expansion</c> / <c>goal_expansion</c> clause with —
    /// <c>Head :- '$te_after'(N), Body</c>, or <c>Head :- '$te_after'(N)</c>
    /// where the hook was a fact. It is the loader's bookkeeping (which
    /// clauses a hook defined mid-file may expand), not something the program
    /// wrote, so what is listed is the clause as written.</summary>
    private static Term StripHookOrderGuard(Term t)
    {
        if (t is not CompoundTerm { Functor: ":-", Args: [var head, var body] } rule)
            return t;
        if (IsHookOrderGuard(body)) return head;
        if (body is CompoundTerm { Functor: ",", Args: [var first, var rest] }
            && IsHookOrderGuard(first))
            return new CompoundTerm(":-", new[] { head, rest }) { Position = rule.Position };
        return t;
    }

    private static bool IsHookOrderGuard(Term goal)
        => goal is CompoundTerm { Functor: "$te_after", Args.Length: 1 };

    /// <summary>Appends the terminating period, with a separating space when
    /// the text ends in a graphic char — `.. = ..` must print as
    /// `.. = .. .`; a bare `.` would fuse into the atom and not re-read.</summary>
    private static string Terminated(string s)
        => s.Length > 0 && AstTermRenderer.IsGraphicChar(s[^1]) ? s + " ." : s + ".";

    private static void WriteBodyTerminated(TextWriter output, Term body, bool arityQuotes)
    {
        var bw = new StringWriter();
        PrintBody(bw, body, indent: 4, arityQuotes);
        string text = bw.ToString();
        output.Write(text);
        output.WriteLine(
            text.Length > 0 && AstTermRenderer.IsGraphicChar(text[^1]) ? " ." : ".");
    }

    /// <summary>Prints the body of a rule. The top-level
    /// <c>,</c>-chain is always broken, one goal per line at
    /// <paramref name="indent"/>. Goals that themselves need
    /// multi-line layout (because they contain nested
    /// <c>,</c>-chains) recurse into the multi-line writer.</summary>
    private static void PrintBody(TextWriter w, Term body, int indent, bool arityQuotes)
    {
        var goals = FlattenConjunction(body);
        for (int i = 0; i < goals.Count; i++)
        {
            w.Write(new string(' ', indent));
            WriteGoal(w, goals[i], indent, arityQuotes);
            if (i < goals.Count - 1) w.WriteLine(",");
        }
    }

    /// <summary>Writes one goal at the current column
    /// <paramref name="indent"/>. Decides inline vs multi-line:
    /// goals with a <c>,</c>-chain anywhere inside force
    /// multi-line; everything else renders inline.</summary>
    private static void WriteGoal(TextWriter w, Term goal, int indent, bool arityQuotes)
    {
        if (!NeedsMultiLine(goal))
        {
            w.Write(AstTermRenderer.RenderQuoted(goal, 999, arityQuotes: arityQuotes));
            return;
        }

        // A control construct with a ,-chain inside: the canonical functor
        // form `;(A, B)` is exactly what a reader must not see — portray in
        // the standard alternative layout, if-then-else conditions included.
        if (goal is CompoundTerm ctrl && ctrl.Args.Length == 2
            && (ctrl.Functor == ";" || ctrl.Functor == "->" || ctrl.Functor == "*->"))
        {
            WriteControl(w, ctrl, indent, arityQuotes);
            return;
        }

        if (goal is CompoundTerm c && c.Functor == "," && c.Args.Length == 2)
        {
            // Paren-wrapped conjunction inside an argument:
            //   ( g1,
            //     g2,
            //     ...
            //   )
            // The opening `(` is at column `indent`; goals align at
            // `indent + 2` (past the `( `); the closing `)` returns
            // to column `indent`.
            var goals = FlattenConjunction(goal);
            w.Write("( ");
            for (int i = 0; i < goals.Count; i++)
            {
                if (i > 0) w.Write(new string(' ', indent + 2));
                WriteGoal(w, goals[i], indent + 2, arityQuotes);
                if (i < goals.Count - 1) w.WriteLine(",");
                else w.WriteLine();
            }
            w.Write(new string(' ', indent));
            w.Write(")");
            return;
        }

        if (goal is CompoundTerm cc)
        {
            // Regular compound foo(arg1, arg2, ...) — break args
            // each on its own line, aligned past the open paren.
            string fname = Shumway.Builtins.TermRenderer.QuotedAtomName(cc.Functor, arityQuotes);
            w.Write(fname);
            w.Write("(");
            int argIndent = indent + fname.Length + 1;
            for (int i = 0; i < cc.Args.Length; i++)
            {
                if (i > 0) w.Write(new string(' ', argIndent));
                WriteGoal(w, cc.Args[i], argIndent, arityQuotes);
                if (i < cc.Args.Length - 1) w.WriteLine(",");
            }
            w.Write(")");
            return;
        }

        // Fallback (should not reach: NeedsMultiLine only returns
        // true for compounds containing `,`).
        w.Write(AstTermRenderer.RenderQuoted(goal, 999, arityQuotes: arityQuotes));
    }

    /// <summary>The standard alternative layout for a multi-line control
    /// construct — the <c>;</c>-chain flattened, one branch per
    /// <c>;</c>-aligned block, an if-then's condition on its own line:
    /// <code>
    /// (   Cond ->
    ///     Then
    /// ;   Else
    /// )
    /// </code></summary>
    private static void WriteControl(TextWriter w, CompoundTerm goal, int indent, bool arityQuotes)
    {
        var branches = new List<Term>();
        Term cur = goal;
        while (cur is CompoundTerm { Functor: ";", Args.Length: 2 } semi)
        {
            branches.Add(semi.Args[0]);
            cur = semi.Args[1];
        }
        branches.Add(cur);
        w.Write("(   ");
        for (int i = 0; i < branches.Count; i++)
        {
            if (i > 0)
            {
                w.Write(new string(' ', indent));
                w.Write(";   ");
            }
            WriteBranch(w, branches[i], indent + 4, arityQuotes);
            w.WriteLine();
        }
        w.Write(new string(' ', indent));
        w.Write(")");
    }

    /// <summary>One branch of the alternative layout, no trailing newline:
    /// an if-then splits at the arrow; a conjunction breaks one goal per
    /// line without the extra paren wrap (the enclosing construct's
    /// delimiters already bracket it).</summary>
    private static void WriteBranch(TextWriter w, Term branch, int indent, bool arityQuotes)
    {
        if (branch is CompoundTerm { Args.Length: 2 } ite
            && (ite.Functor == "->" || ite.Functor == "*->"))
        {
            WriteGoal(w, ite.Args[0], indent, arityQuotes);
            w.WriteLine(" " + ite.Functor);
            w.Write(new string(' ', indent));
            WriteBranch(w, ite.Args[1], indent, arityQuotes);
            return;
        }
        if (branch is CompoundTerm { Functor: ",", Args.Length: 2 })
        {
            var goals = FlattenConjunction(branch);
            for (int i = 0; i < goals.Count; i++)
            {
                if (i > 0) w.Write(new string(' ', indent));
                WriteGoal(w, goals[i], indent, arityQuotes);
                if (i < goals.Count - 1) w.WriteLine(",");
            }
            return;
        }
        WriteGoal(w, branch, indent, arityQuotes);
    }

    /// <summary>True when the goal's compact rendering would be
    /// misleading because it contains a <c>,</c>-chain — a
    /// "sequence of goals" that conceptually wants line breaks.
    /// Recursive: <c>foo(bar, (a, b))</c> needs multi-line
    /// because of the inner <c>(a, b)</c>.</summary>
    private static bool NeedsMultiLine(Term t)
    {
        if (t is not CompoundTerm c) return false;
        if (c.Functor == "," && c.Args.Length == 2) return true;
        foreach (var a in c.Args)
            if (NeedsMultiLine(a)) return true;
        return false;
    }

    /// <summary>Walks a right-associated <c>,</c>-chain
    /// (<c>(a, (b, (c, d)))</c>) into a flat list
    /// (<c>[a, b, c, d]</c>). Non-conjunction terms return as a
    /// single-element list.</summary>
    private static List<Term> FlattenConjunction(Term t)
    {
        var goals = new List<Term>();
        Walk(t);
        return goals;

        void Walk(Term n)
        {
            if (n is CompoundTerm c && c.Functor == "," && c.Args.Length == 2)
            {
                Walk(c.Args[0]);
                Walk(c.Args[1]);
            }
            else
            {
                goals.Add(n);
            }
        }
    }

    /// <summary>Rewrites every <see cref="CompoundTerm.Functor"/> in the AST
    /// so listing output shows user-facing local predicate names
    /// (<c>user$helper</c> → <c>helper</c>) instead of the mangled forms
    /// <c>ModuleRewrite</c> stored.</summary>
    private static Term DemangleTerm(Term term)
        => RewriteBottomUp(term, leaf => leaf, PrologEngine.DemangleLocalName);

    /// <summary>One pending compound: the arguments rewritten so far, and how
    /// many of them are done.</summary>
    private sealed class RewriteFrame
    {
        public CompoundTerm Node = null!;
        public Term[] Args = null!;
        public int Index;
        public bool Changed;
    }

    /// <summary>Rewrites an AST bottom-up without the C# stack: a clause a
    /// program asserted can hold a list of any length, and a recursive
    /// rewrite overflows — killing the process, not the goal — at some ten
    /// thousand elements. <paramref name="mapLeaf"/> maps non-compound
    /// terms, <paramref name="mapFunctor"/> maps a compound's name; a
    /// subtree nothing changed in is returned as it was, so unchanged
    /// structure stays shared.</summary>
    private static Term RewriteBottomUp(
        Term root, Func<Term, Term> mapLeaf, Func<string, string> mapFunctor)
    {
        if (root is not CompoundTerm rootCompound) return mapLeaf(root);

        var stack = new List<RewriteFrame>(32)
        {
            new RewriteFrame
            {
                Node = rootCompound,
                Args = new Term[rootCompound.Args.Length],
            },
        };
        Term? finished = null;
        while (stack.Count > 0)
        {
            RewriteFrame f = stack[^1];
            if (finished is not null)
            {
                if (!ReferenceEquals(finished, f.Node.Args[f.Index])) f.Changed = true;
                f.Args[f.Index++] = finished;
                finished = null;
            }
            while (f.Index < f.Args.Length
                   && f.Node.Args[f.Index] is not CompoundTerm)
            {
                Term mapped = mapLeaf(f.Node.Args[f.Index]);
                if (!ReferenceEquals(mapped, f.Node.Args[f.Index])) f.Changed = true;
                f.Args[f.Index++] = mapped;
            }
            if (f.Index < f.Args.Length)
            {
                var child = (CompoundTerm)f.Node.Args[f.Index];
                stack.Add(new RewriteFrame
                {
                    Node = child,
                    Args = new Term[child.Args.Length],
                });
                continue;
            }
            string newFunctor = mapFunctor(f.Node.Functor);
            finished = !f.Changed && newFunctor == f.Node.Functor
                ? f.Node
                : new CompoundTerm(newFunctor, f.Args);
            stack.RemoveAt(stack.Count - 1);
        }
        return finished!;
    }

    /// <summary>The names a listed clause's variables print with. A clause
    /// as the program wrote it keeps its names. One with a variable the
    /// program did not write (a grammar rule's translation, a clause read
    /// back from the heap) has every variable named A, B, C, … (then A1, …)
    /// in order of first occurrence, as numbervars/3 names what clause/2
    /// returns: its source names no longer describe the clause, and keeping
    /// them beside fresh letters printed two variables as one (issue #222).
    /// An anonymous <c>_</c> stays <c>_</c>.</summary>
    private static Term NameVariables(Term term)
    {
        if (!HasSyntheticVar(term)) return term;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        int next = 0;
        string FreshName()
        {
            int n = next++;
            int letter = n % 26;
            int suffix = n / 26;
            char c = (char)('A' + letter);
            return suffix == 0 ? c.ToString() : $"{c}{suffix}";
        }
        Term RenameLeaf(Term t)
        {
            if (t is not VarTerm v || v.Name == "_") return t;
            if (!map.TryGetValue(v.Name, out var nm))
            {
                nm = FreshName();
                map[v.Name] = nm;
            }
            return new VarTerm(nm);
        }
        // Leaves are reached left to right, so the letters go out in
        // first-occurrence order.
        return RewriteBottomUp(term, RenameLeaf, f => f);
    }

    private static bool HasSyntheticVar(Term term)
    {
        var pending = new Stack<Term>();
        pending.Push(term);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case VarTerm v when IsSyntheticName(v.Name):
                    return true;
                case CompoundTerm c:
                    foreach (Term a in c.Args) pending.Push(a);
                    break;
            }
        }
        return false;
    }

    private static bool IsSyntheticName(string name)
        => (name.Length >= 2 && name[0] == '_'
            && (name[1] == 'G' || name[1] == 'C'))
            // Transform-made vars ('$S0'/'$O1' from DcgTransform): source
            // syntax cannot name a variable with '$', so these are always
            // synthetic and must not leak into listing output.
            || (name.Length >= 1 && name[0] == '$');
}
