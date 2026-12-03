using System;
using System.Collections.Generic;
using System.Text;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Parsing;

namespace Shumway.Embedding;

/// <summary>
/// The residual goals of an answer: what is still pending on its variables,
/// such as a constraint library's <c>X in 4..9</c> or a goal
/// <c>freeze/2</c> delays, with the bindings of the answer that hold those
/// variables. The goals name the variables as the answer's
/// <see cref="Solution.Bindings"/> do, and calling them puts the constraints
/// back. An overload that takes them, such as
/// <see cref="PrologEngine.Query(string, Residues)"/>, calls the bindings and
/// the goals ahead of its own goal, so a later query goes on from where an
/// earlier one left its constrained variables.
/// </summary>
public sealed class Residues
{
    private static readonly IReadOnlyDictionary<string, Term> NoBindings =
        new Dictionary<string, Term>();

    /// <summary>No residual goals.</summary>
    public static Residues Empty { get; } = new(Array.Empty<Term>(), NoBindings, null, null);

    private readonly HashSet<string>? _queryNames;
    private readonly OperatorTable? _operators;

    internal Residues(IReadOnlyList<Term> goals, IReadOnlyDictionary<string, Term> bindings,
        HashSet<string>? queryNames, OperatorTable? operators)
    {
        Goals = goals;
        Bindings = bindings;
        _queryNames = queryNames;
        _operators = operators;
    }

    /// <summary>The goals, in the order the constraint libraries give them.</summary>
    public IReadOnlyList<Term> Goals { get; }

    /// <summary>The bindings of the answer whose values hold variables of the
    /// <see cref="Goals"/>: <c>L = [_G7, _G9]</c> when the goals constrain the
    /// elements of L. A binding whose value shares a variable with one of these
    /// is among them too. Any other binding of the answer is not.</summary>
    public IReadOnlyDictionary<string, Term> Bindings { get; }

    /// <summary>True when the answer left nothing pending.</summary>
    public bool IsEmpty => Goals.Count == 0;

    /// <summary>True when <paramref name="name"/> is a variable of the query
    /// that answered. A variable of the goals that is not one of them is one
    /// the query did not name, and the name is the engine's.</summary>
    internal bool IsQueryVariable(string name) => _queryNames?.Contains(name) == true;

    /// <summary>What a later query calls ahead of its goal: the bindings as
    /// <c>Name = Value</c>, then the goals.</summary>
    internal List<Term> ToCall()
    {
        var calls = new List<Term>(Bindings.Count + Goals.Count);
        foreach (var kv in Bindings)
            calls.Add(new CompoundTerm("=", new[] { new VarTerm(kv.Key), kv.Value }));
        for (int i = 0; i < Goals.Count; i++) calls.Add(Goals[i]);
        return calls;
    }

    /// <summary>The bindings and the goals as a conjunction, in the order a
    /// later query calls them, <c>"L = [_G7, _G9], _G7 in 0..1, …"</c>, written
    /// with the operators of the engine that answered; <c>""</c> when there
    /// are none.</summary>
    public override string ToString()
    {
        var sb = new StringBuilder();
        foreach (var kv in Bindings)
        {
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(kv.Key).Append(" = ").Append(Render(kv.Value, 699));
        }
        for (int i = 0; i < Goals.Count; i++)
        {
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(Render(Goals[i], 999));
        }
        return sb.ToString();
    }

    internal string Render(Term goal, int maxPrec)
        => _operators is null
            ? AstTermRenderer.Render(goal, maxPrec)
            : AstTermRenderer.Render(goal, maxPrec, _operators, quoted: true, portrayText: true);
}
