using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-077 against an exact evaluator: random programs over a small
/// domain, with recursion of every shape and negation that may loop, are
/// evaluated bottom-up here (the least model, and the alternating fixpoint
/// for the well-founded one) and the answers of every tabled predicate are
/// compared, interpreted and compiled at the first call.</summary>
public sealed class TablingGeneratedTests
{
    // ----- a program -----

    // An argument is a constant (a number) or a variable (a letter).
    private readonly record struct Arg(int Constant, char Variable)
    {
        public bool IsVariable => Variable != '\0';
        public override string ToString() => IsVariable ? Variable.ToString() : Constant.ToString();
    }

    private sealed record Atom(string Name, Arg[] Args)
    {
        public override string ToString()
            => Args.Length == 0 ? Name : Name + "(" + string.Join(",", Array.ConvertAll(Args, a => a.ToString())) + ")";
    }

    private enum Kind { Call, Not, Less, Differ }

    private sealed record Literal(Kind Kind, Atom? Atom, Arg Left, Arg Right)
    {
        public override string ToString() => Kind switch
        {
            Kind.Call => Atom!.ToString(),
            Kind.Not => "\\+ " + Atom,
            Kind.Less => Left + " @< " + Right,
            _ => Left + " \\== " + Right,
        };
    }

    private sealed record Rule(Atom Head, List<Literal> Body)
    {
        public override string ToString()
            => Body.Count == 0 ? Head + "." : Head + " :- " + string.Join(", ", Body) + ".";
    }

    private sealed class Program
    {
        public readonly List<(string Name, int Arity)> Tabled = new();
        public readonly List<Rule> Rules = new();
        public int Domain;
    }

    private static Program Generate(int seed, bool negation)
    {
        var r = new Random(seed);
        var p = new Program { Domain = r.Next(2, negation ? 4 : 6) };
        int predicates = r.Next(1, 6);
        int[] arities = negation ? new[] { 0, 1, 1, 2, 2, 2, 3 } : new[] { 1, 2, 2, 2, 3 };
        for (int i = 0; i < predicates; i++) p.Tabled.Add(("p" + i, arities[r.Next(arities.Length)]));
        var facts = new List<(string Name, int Arity)>();
        int relations = r.Next(1, 4);
        for (int i = 0; i < relations; i++) facts.Add(("e" + i, r.Next(1, 3)));
        foreach (var (name, arity) in facts)
        {
            int wanted = r.Next(1, p.Domain + 3);
            var seen = new HashSet<string>();
            for (int k = 0; k < wanted; k++)
            {
                var args = new Arg[arity];
                for (int a = 0; a < arity; a++) args[a] = new Arg(r.Next(1, p.Domain + 1), '\0');
                var fact = new Atom(name, args);
                if (seen.Add(fact.ToString())) p.Rules.Add(new Rule(fact, new List<Literal>()));
            }
        }
        const string letters = "XYZWV";
        foreach (var (name, arity) in p.Tabled)
        {
            int clauses = r.Next(1, 5);
            for (int c = 0; c < clauses; c++)
            {
                int variables = r.Next(Math.Max(1, arity), arity > 2 ? 6 : 5);
                var body = new List<Literal>();
                var bound = new SortedSet<char>();
                int calls = r.Next(1, 4);
                for (int k = 0; k < calls; k++)
                {
                    var (callee, calleeArity) = r.NextDouble() < 0.45
                        ? facts[r.Next(facts.Count)] : p.Tabled[r.Next(p.Tabled.Count)];
                    var args = new Arg[calleeArity];
                    for (int a = 0; a < calleeArity; a++)
                    {
                        args[a] = r.NextDouble() < 0.9
                            ? new Arg(0, letters[r.Next(variables)]) : new Arg(r.Next(1, p.Domain + 1), '\0');
                        if (args[a].IsVariable) bound.Add(args[a].Variable);
                    }
                    body.Add(new Literal(Kind.Call, new Atom(callee, args), default, default));
                }
                var pool = new List<char>(bound);
                if (pool.Count > 1 && r.NextDouble() < 0.2)
                {
                    char x = pool[r.Next(pool.Count)], y = pool[r.Next(pool.Count)];
                    if (x != y)
                        body.Add(new Literal(r.Next(2) == 0 ? Kind.Less : Kind.Differ, null, new Arg(0, x), new Arg(0, y)));
                }
                // A negation is called with its arguments bound: after the calls.
                if (negation)
                    for (int k = r.Next(0, 3); k > 0; k--)
                    {
                        if (r.NextDouble() >= 0.7) continue;
                        var (callee, calleeArity) = p.Tabled[r.Next(p.Tabled.Count)];
                        var args = new Arg[calleeArity];
                        for (int a = 0; a < calleeArity; a++)
                            args[a] = pool.Count > 0 && r.Next(pool.Count + 1) < pool.Count
                                ? new Arg(0, pool[r.Next(pool.Count)]) : new Arg(r.Next(1, p.Domain + 1), '\0');
                        body.Add(new Literal(Kind.Not, new Atom(callee, args), default, default));
                    }
                var head = new Arg[arity];
                for (int a = 0; a < arity; a++)
                    head[a] = pool.Count > 0 && r.NextDouble() < 0.9
                        ? new Arg(0, pool[r.Next(pool.Count)]) : new Arg(r.Next(1, p.Domain + 1), '\0');
                p.Rules.Add(new Rule(new Atom(name, head), body));
            }
        }
        return p;
    }

    private static string Text(Program p)
    {
        var sb = new StringBuilder(":- table ");
        for (int i = 0; i < p.Tabled.Count; i++)
            sb.Append(i > 0 ? ", " : "").Append(p.Tabled[i].Name).Append('/').Append(p.Tabled[i].Arity);
        sb.Append(".\n");
        foreach (Rule rule in p.Rules) sb.Append(rule).Append('\n');
        return sb.ToString();
    }

    // ----- the exact evaluator -----

    private sealed class Model
    {
        private readonly Dictionary<string, List<int[]>> _tuples = new();
        private readonly HashSet<string> _atoms = new();

        public static string Key(string name, int arity) => name + "/" + arity;

        public IReadOnlyList<int[]> Of(string name, int arity)
            => _tuples.TryGetValue(Key(name, arity), out var list) ? list : Array.Empty<int[]>();

        public bool Holds(string name, int[] tuple) => _atoms.Contains(name + "(" + string.Join(",", tuple) + ")");

        public bool Add(string name, int[] tuple)
        {
            if (!_atoms.Add(name + "(" + string.Join(",", tuple) + ")")) return false;
            string key = Key(name, tuple.Length);
            if (!_tuples.TryGetValue(key, out var list)) _tuples[key] = list = new List<int[]>();
            list.Add(tuple);
            return true;
        }

        public int Count => _atoms.Count;

        public bool SameAs(Model other) => _atoms.SetEquals(other._atoms);
    }

    private static int Value(Arg a, Dictionary<char, int> s) => a.IsVariable ? s[a.Variable] : a.Constant;

    // Every substitution that makes the body true in the model, with a
    // negated atom decided by holds.
    private static void Solve(List<Literal> body, int at, Dictionary<char, int> s, Model m,
        Func<string, int[], bool> negated, Action<Dictionary<char, int>> found)
    {
        if (at == body.Count) { found(s); return; }
        Literal l = body[at];
        switch (l.Kind)
        {
            case Kind.Call:
                foreach (int[] tuple in new List<int[]>(m.Of(l.Atom!.Name, l.Atom.Args.Length)))
                {
                    var s2 = new Dictionary<char, int>(s);
                    bool matches = true;
                    for (int i = 0; i < tuple.Length && matches; i++)
                    {
                        Arg a = l.Atom.Args[i];
                        if (!a.IsVariable) matches = a.Constant == tuple[i];
                        else if (s2.TryGetValue(a.Variable, out int known)) matches = known == tuple[i];
                        else s2[a.Variable] = tuple[i];
                    }
                    if (matches) Solve(body, at + 1, s2, m, negated, found);
                }
                break;
            case Kind.Not:
            {
                var ground = Array.ConvertAll(l.Atom!.Args, a => Value(a, s));
                if (negated(l.Atom.Name, ground)) Solve(body, at + 1, s, m, negated, found);
                break;
            }
            case Kind.Less:
                if (Value(l.Left, s) < Value(l.Right, s)) Solve(body, at + 1, s, m, negated, found);
                break;
            default:
                if (Value(l.Left, s) != Value(l.Right, s)) Solve(body, at + 1, s, m, negated, found);
                break;
        }
    }

    // The least model of the rules, with a negated atom decided by holds.
    private static Model Least(List<Rule> rules, Func<string, int[], bool> negated)
    {
        var m = new Model();
        while (true)
        {
            var found = new List<(string, int[])>();
            foreach (Rule rule in rules)
                Solve(rule.Body, 0, new Dictionary<char, int>(), m, negated,
                    s => found.Add((rule.Head.Name, Array.ConvertAll(rule.Head.Args, a => Value(a, s)))));
            bool grew = false;
            foreach (var (name, tuple) in found) grew |= m.Add(name, tuple);
            if (!grew) return m;
        }
    }

    // The alternating fixpoint: what is true, and what is true or undefined.
    private static (Model True, Model Possible) WellFounded(List<Rule> rules)
    {
        var known = new Model();
        while (true)
        {
            Model possible = Least(rules, (n, t) => !known.Holds(n, t));
            Model next = Least(rules, (n, t) => !possible.Holds(n, t));
            if (next.SameAs(known)) return (known, possible);
            known = next;
        }
    }

    // ----- the comparison -----

    private static string Sorted(IReadOnlyList<int[]> tuples)
    {
        var list = new List<int[]>(tuples);
        list.Sort((a, b) =>
        {
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return a[i].CompareTo(b[i]);
            return 0;
        });
        return "[" + string.Join(",", list.ConvertAll(t => t.Length == 0 ? "t" : "t(" + string.Join(",", t) + ")")) + "]";
    }

    private static void Compare(int seed, bool negation, bool compiled)
    {
        Program p = Generate(seed, negation);
        var (known, possible) = WellFounded(p.Rules);
        string text = Text(p);
        var output = new StringWriter();
        var engine = new PrologEngine { Out = output, Error = TextWriter.Null };
        engine.IlPromotion.BackgroundCompilation = false;
        engine.IlPromotion.Threshold = compiled ? 1 : 0;
        engine.ConsultString(text
            + "all(T, G) :- findall(T, G, L), msort(L, S), write(S).\n"
            + "wf(G) :- well_founded(G, S), write(S).\n");
        string Run(string goal)
        {
            output.GetStringBuilder().Clear();
            Assert.True(engine.Query(goal + ".").Success, $"seed {seed}: {goal}\n{text}");
            return output.ToString();
        }
        var r = new Random(seed ^ 0x5bd1e995);
        for (int round = 0; round < 2; round++)
            foreach (var (name, arity) in p.Tabled)
            {
                string open = arity == 0 ? name : name + "(" + string.Join(",", "ABC".Substring(0, arity).ToCharArray()) + ")";
                string template = arity == 0 ? "t" : "t(" + string.Join(",", "ABC".Substring(0, arity).ToCharArray()) + ")";
                Assert.True(Sorted(known.Of(name, arity)) == Run($"all({template}, {open})"),
                    $"seed {seed}, {open}: expected {Sorted(known.Of(name, arity))}, got {output}\n{text}");
                for (int k = 0; k < 3; k++)
                {
                    var tuple = new int[arity];
                    for (int a = 0; a < arity; a++) tuple[a] = r.Next(1, p.Domain + 1);
                    string status = known.Holds(name, tuple) ? "true" : possible.Holds(name, tuple) ? "undefined" : "false";
                    string goal = arity == 0 ? name : name + "(" + string.Join(",", tuple) + ")";
                    Assert.True(status == Run($"wf({goal})"),
                        $"seed {seed}, {goal}: expected {status}, got {output}\n{text}");
                }
            }
    }

    public static TheoryData<int, bool, bool> Batches()
    {
        var data = new TheoryData<int, bool, bool>();
        for (int batch = 0; batch < 6; batch++)
            foreach (bool negation in new[] { false, true })
                foreach (bool compiled in new[] { false, true })
                    data.Add(batch, negation, compiled);
        return data;
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public void TheAnswers_AreThoseOfTheExactEvaluator(int batch, bool negation, bool compiled)
    {
        for (int seed = batch * 8; seed < batch * 8 + 8; seed++) Compare(seed, negation, compiled);
    }

    [Fact]
    public void TheEvaluator_AgreesWithProgramsWorkedByHand()
    {
        // win/1 over a <-> b and c -> d: c wins, d loses, a and b are neither.
        static Atom A(string n, params object[] args)
            => new(n, Array.ConvertAll(args, x => x is int i ? new Arg(i, '\0') : new Arg(0, (char)x)));
        static Literal Call(Atom a) => new(Kind.Call, a, default, default);
        static Literal Not(Atom a) => new(Kind.Not, a, default, default);
        var rules = new List<Rule>
        {
            new(A("m", 1, 2), new()), new(A("m", 2, 1), new()), new(A("m", 3, 4), new()),
            new(A("w", 'X'), new() { Call(A("m", 'X', 'Y')), Not(A("w", 'Y')) }),
        };
        var (known, possible) = WellFounded(rules);
        Assert.Equal("[t(3)]", Sorted(known.Of("w", 1)));
        Assert.Equal("[t(1),t(2),t(3)]", Sorted(possible.Of("w", 1)));
        // The generator makes programs with undefined atoms: the comparison
        // is not only of two-valued ones.
        int undefined = 0;
        for (int seed = 0; seed < 48; seed++)
        {
            var (t, o) = WellFounded(Generate(seed, negation: true).Rules);
            undefined += o.Count - t.Count;
        }
        Assert.True(undefined > 20, $"{undefined} undefined atoms in 48 programs");
    }
}
