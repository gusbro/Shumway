using System.Collections.Generic;
using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>ADR-024 — the set of Arity generic-term-interface predicates that are
/// provided as builtins and whose <c>prlg_ifce.pl</c> source definitions are
/// dropped at consult/compile (recognized by name + arity). Those source clauses
/// are written with the reftype-struct tier (`(*Ref)->ntype`, `(crep)..cint`,
/// `getargp`, `newreftype`, `freepar`, `setcflt`) which Shumway deliberately never
/// compiles — the builtins do the work directly over the heap (see
/// <see cref="TermSlot"/> / <see cref="ReftypeApi"/>).</summary>
internal static class ReftypeInterface
{
    /// <summary>name → set of arities recognized for that name.</summary>
    private static readonly Dictionary<string, HashSet<int>> Predicates = new()
    {
        ["reftype_term"] = new() { 2, 3 },
        ["reftype_functor"] = new() { 4 },
        ["fill_par"] = new() { 2 },
        ["fill_reftype"] = new() { 3 },
        ["fill_args"] = new() { 4 },
        ["preftype"] = new() { 1 },
        // quote_str(X, XR): prlg_ifce.pl quotes a string through C buffers
        // (ppchar / malloc / *deref — the unsupported tier). The builtin does the
        // quoting directly (render X writeq-style → XR). Used only inside prlg_ifce.
        ["quote_str"] = new() { 2 },
        // The strings of the C interface: their sources are embedded C too.
        ["make_c_string"] = new() { 4 },
        ["make_prolog_string"] = new() { 2 },
        ["make_prolog_string_c"] = new() { 2 },
    };

    public static bool IsInterfacePredicate(string name, int arity)
        => Predicates.TryGetValue(name, out var arities) && arities.Contains(arity);

    /// <summary>ADR-059 (amendment of 2026-12-07): the clauses a program under
    /// arity_compat may not define. The predicates of the C interface are the
    /// engine's, and so is a builtin written in C# that the module declares
    /// public or dynamic: a call to it is bound where it is compiled, and the
    /// other modules would run the engine's. A builtin's name the module
    /// keeps to itself (<paramref name="isPrivate"/>) is the module's own,
    /// unless the compiler lowers its calls where they are written.
    /// Each dropped builtin is reported in <paramref name="droppedBuiltins"/>
    /// so the caller can warn.</summary>
    public static List<Clause> DropInterfaceClauses(IReadOnlyList<Clause> clauses,
        Func<string, int, bool> isPrivate, List<(string Name, int Arity)>? droppedBuiltins = null)
    {
        var reportedBuiltins = new HashSet<(string, int)>();
        var kept = new List<Clause>(clauses.Count);
        foreach (var c in clauses)
        {
            if (c.Kind != ClauseKind.Directive && Head(c.Term) is var (name, arity))
            {
                if (IsInterfacePredicate(name, arity))
                    continue;   // curated drop (some are not builtins) — no warning
                if (ConsultPipeline.IsLoweredGoal(name, arity)
                    || (IsBuiltin(name, arity) && !isPrivate(name, arity)))
                {
                    // The engine's stays — drop it, warn once.
                    if (droppedBuiltins is not null && reportedBuiltins.Add((name, arity)))
                        droppedBuiltins.Add((name, arity));
                    continue;
                }
            }
            kept.Add(c);
        }
        return kept;
    }

    /// <summary>The rule of <see cref="DropInterfaceClauses"/> for a name the
    /// module declares public, dynamic or multifile, which is never the
    /// module's own.</summary>
    public static bool RefusesDeclaration(string name, int arity)
        => IsInterfacePredicate(name, arity) || ConsultPipeline.IsLoweredGoal(name, arity)
            || IsBuiltin(name, arity);

    /// <summary>True when <paramref name="name"/>/<paramref name="arity"/> is a
    /// registered C# builtin.</summary>
    private static bool IsBuiltin(string name, int arity)
    {
        int fid = Shumway.Core.FunctorTable.Intern(
            Shumway.Core.AtomTable.Intern(name, permanent: true).Id, arity);
        return Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _);
    }

    /// <summary>The (name, arity) of a clause's head, or null for a directive /
    /// unrecognized shape.</summary>
    private static (string Name, int Arity)? Head(Term clauseTerm)
    {
        Term head = clauseTerm is CompoundTerm { Functor: ":-", Args.Length: 2 } rule
            ? rule.Args[0] : clauseTerm;
        return head switch
        {
            CompoundTerm h => (h.Functor, h.Args.Length),
            AtomTerm a => (a.Name, 0),
            _ => null,
        };
    }
}
