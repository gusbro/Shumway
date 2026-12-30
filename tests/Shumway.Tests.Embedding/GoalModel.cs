using System;
using System.Collections.Generic;
using System.Text;

namespace Shumway.Tests.Embedding;

/// <summary>The control constructs of ISO 7.8 in continuation-passing C#, with
/// nothing of the engine in it: what a generated program must answer is worked
/// out here and compared with what the engine does.</summary>
internal sealed class GoalModel
{
    internal abstract record T;
    internal sealed record Int(int Value) : T;
    internal sealed record Var(int Id) : T;
    internal sealed record Cmp(string Name, params T[] Args) : T;

    internal sealed record Clause(Cmp Head, T Body);

    /// <summary>The run takes too long, or builds a cyclic term: no answer.</summary>
    internal sealed class GaveUp : Exception;

    private sealed class Ball(T term) : Exception { internal readonly T Term = term; }

    // An error of what follows a catch/3 is not that catch's to take.
    private sealed class Outside(Ball ball, int owner) : Exception
    {
        internal readonly Ball Ball = ball;
        internal readonly int Owner = owner;
    }

    private readonly Dictionary<(string, int), List<Clause>> _program;
    private readonly Dictionary<int, T> _bound = new();
    private readonly List<int> _trail = new();
    private readonly StringBuilder _log = new();
    private int _vars = 1000, _barriers, _steps;

    internal GoalModel(Dictionary<(string, int), List<Clause>> program)
    {
        _program = new();
        foreach (var (key, clauses) in program)
        {
            var converted = new List<Clause>(clauses.Count);
            // The variables of a clause are not those of the goal: ids of their own.
            foreach (var c in clauses) converted.Add(new Clause((Cmp)Apart(c.Head), Body(Apart(c.Body))));
            _program[key] = converted;
        }
    }

    /// <summary>The answers of <paramref name="goal"/> in order and what it wrote:
    /// <c>w(1) &lt;answer&gt; w(2) ... no</c>, or the error at the end.</summary>
    internal string Run(Cmp goal)
    {
        int answers = 0;
        try
        {
            Solve(goal, 0, () =>
            {
                if (++answers > 200) throw new GaveUp();
                _log.Append('<').Append(Show(goal)).Append("> ");
                return -1;
            });
            _log.Append("no");
        }
        catch (Ball b) { _log.Append("error ").Append(ErrorName(b.Term)); }
        catch (Outside o) { _log.Append("error ").Append(ErrorName(o.Ball.Term)); }
        return _log.ToString();
    }

    private string ErrorName(T t) => Deref(t) is Cmp { Name: "error" } e ? Show(((Cmp)Deref(e.Args[0])).Args is { Length: 0 }
        ? e.Args[0] : new Cmp(((Cmp)Deref(e.Args[0])).Name)) : Show(t);

    // Each returns what is left to do: -1 to go on looking for solutions, or the
    // barrier a cut has reached, which everything up to it leaves at.
    private int Solve(T goal, int barrier, Func<int> then)
    {
        if (++_steps > 20000) throw new GaveUp();
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        int mark = _trail.Count;
        T g = Deref(goal);
        if (g is Var) throw Error(new Cmp("instantiation_error"));
        if (g is not Cmp c) throw Error(new Cmp("type_error", new Cmp("callable"), g));
        switch (c.Name, c.Args.Length)
        {
            case ("true", 0): return then();
            case ("fail", 0): return -1;
            case ("!", 0):
            {
                int r = then();
                return r >= 0 ? r : barrier;
            }
            case (",", 2): return Solve(c.Args[0], barrier, () => Solve(c.Args[1], barrier, then));
            case (";", 2):
            {
                if (Deref(c.Args[0]) is Cmp { Name: "->" or "*->", Args.Length: 2 } cond)
                    return If(cond, c.Args[1], barrier, then, mark);
                int r = Solve(c.Args[0], barrier, then);
                if (r >= 0) return r;
                Undo(mark);
                return Solve(c.Args[1], barrier, then);
            }
            case ("->" or "*->", 2): return If(c, new Cmp("fail"), barrier, then, mark);
            case ("\\+", 1):
            {
                bool any = false;
                int own = ++_barriers;
                Solve(Body(c.Args[0]), own, () => { any = true; return own; });
                Undo(mark);
                return any ? -1 : then();
            }
            case ("call", >= 1):
            {
                T called = Deref(c.Args[0]);
                if (called is Var) throw Error(new Cmp("instantiation_error"));
                if (c.Args.Length > 1)
                {
                    if (called is not Cmp part) throw Error(new Cmp("type_error", new Cmp("callable"), called));
                    var all = new T[part.Args.Length + c.Args.Length - 1];
                    part.Args.CopyTo(all, 0);
                    Array.Copy(c.Args, 1, all, part.Args.Length, c.Args.Length - 1);
                    called = new Cmp(part.Name, all);
                }
                return Opaque(called, then);
            }
            case ("catch", 3): return Catch(c, barrier, then, mark);
            case ("throw", 1): throw new Ball(Copy(c.Args[0], new()));
            case ("findall", 3):
            {
                T tail = Deref(c.Args[2]);
                while (tail is Cmp { Name: ".", Args.Length: 2 } cell) tail = Deref(cell.Args[1]);
                if (tail is not (Var or Cmp { Name: "[]" })) throw Error(new Cmp("type_error", new Cmp("list"), c.Args[2]));
                var found = new List<T>();
                Opaque(c.Args[1], () => { found.Add(Copy(c.Args[0], new())); return -1; });
                Undo(mark);
                T list = new Cmp("[]");
                for (int i = found.Count - 1; i >= 0; i--) list = new Cmp(".", found[i], list);
                return Unify(c.Args[2], list) ? then() : -1;
            }
            case ("=", 2): return Unify(c.Args[0], c.Args[1]) ? then() : -1;
            case ("\\=", 2):
            {
                bool same = Unify(c.Args[0], c.Args[1]);
                Undo(mark);
                return same ? -1 : then();
            }
            case ("==", 2): return Same(c.Args[0], c.Args[1]) ? then() : -1;
            case ("\\==", 2): return Same(c.Args[0], c.Args[1]) ? -1 : then();
            case ("var", 1): return Deref(c.Args[0]) is Var ? then() : -1;
            case ("nonvar", 1): return Deref(c.Args[0]) is Var ? -1 : then();
            case ("atom", 1): return Deref(c.Args[0]) is Cmp { Args.Length: 0 } ? then() : -1;
            case ("w", 1): _log.Append("w:").Append(Show(c.Args[0])).Append(' '); return then();
        }
        if (!_program.TryGetValue((c.Name, c.Args.Length), out var clauses))
            throw Error(new Cmp("existence_error"));
        int here = ++_barriers;
        foreach (var clause in clauses)
        {
            Undo(mark);
            var fresh = new Dictionary<int, T>();
            var head = (Cmp)Copy(clause.Head, fresh);
            bool match = true;
            for (int i = 0; match && i < c.Args.Length; i++) match = Unify(c.Args[i], head.Args[i]);
            if (!match) continue;
            int r = Solve(Copy(clause.Body, fresh), here, then);
            if (r == here) return -1;
            if (r >= 0) return r;
        }
        return -1;
    }

    private int Opaque(T goal, Func<int> then)
    {
        int own = ++_barriers, r = Solve(Body(goal), own, then);
        return r == own ? -1 : r;
    }

    // ISO 7.6.2: a term becomes a body before any of it runs. A variable is
    // call(V) from then on, and a number raises.
    private T Body(T goal)
    {
        T g = Deref(goal);
        if (g is Var) return new Cmp("call", g);
        if (g is Int) throw Error(new Cmp("type_error", new Cmp("callable"), g));
        return g is Cmp { Name: "," or ";" or "->" or "*->", Args.Length: 2 } c
            ? new Cmp(c.Name, Body(c.Args[0]), Body(c.Args[1])) : g;
    }

    private int If(Cmp cond, T otherwise, int barrier, Func<int> then, int mark)
    {
        bool taken = false;
        int own = ++_barriers;
        bool soft = cond.Name == "*->";
        int r = Solve(cond.Args[0], own, () =>
        {
            taken = true;
            int inner = Solve(cond.Args[1], barrier, then);
            return inner >= 0 || soft ? inner : own;
        });
        if (r >= 0 && r != own) return r;
        if (taken) return -1;
        Undo(mark);
        return Solve(otherwise, barrier, then);
    }

    private int Catch(Cmp c, int barrier, Func<int> then, int mark)
    {
        int own = ++_barriers;
        T ball;
        try
        {
            return Opaque(c.Args[0], () =>
            {
                try { return then(); }
                catch (Ball b) { throw new Outside(b, own); }
            });
        }
        catch (Outside o) when (o.Owner == own) { throw o.Ball; }
        catch (Ball b) { ball = b.Term; }
        Undo(mark);
        return Unify(ball, c.Args[1]) ? Opaque(c.Args[2], then) : throw new Ball(ball);
    }

    private static Ball Error(Cmp formal) => new(new Cmp("error", formal, new Cmp("context")));

    private void Undo(int mark)
    {
        while (_trail.Count > mark)
        {
            _bound.Remove(_trail[_trail.Count - 1]);
            _trail.RemoveAt(_trail.Count - 1);
        }
    }

    private T Deref(T t)
    {
        while (t is Var v && _bound.TryGetValue(v.Id, out var to)) t = to;
        return t;
    }

    private bool Unify(T a, T b)
    {
        a = Deref(a);
        b = Deref(b);
        if (a is Var x)
        {
            if (b is Var y && x.Id == y.Id) return true;
            if (Occurs(x, b)) throw new GaveUp();
            _bound[x.Id] = b;
            _trail.Add(x.Id);
            return true;
        }
        if (b is Var) return Unify(b, a);
        if (a is Int i) return b is Int j && i.Value == j.Value;
        if (b is not Cmp q) return false;
        var p = (Cmp)a;
        if (p.Name != q.Name || p.Args.Length != q.Args.Length) return false;
        for (int n = 0; n < p.Args.Length; n++) if (!Unify(p.Args[n], q.Args[n])) return false;
        return true;
    }

    private bool Occurs(Var v, T t)
    {
        t = Deref(t);
        if (t is Var o) return o.Id == v.Id;
        if (t is Cmp c) foreach (T a in c.Args) if (Occurs(v, a)) return true;
        return false;
    }

    private bool Same(T a, T b)
    {
        a = Deref(a);
        b = Deref(b);
        if (a is Var x) return b is Var y && x.Id == y.Id;
        if (a is Int i) return b is Int j && i.Value == j.Value;
        var p = (Cmp)a;
        if (b is not Cmp q || p.Name != q.Name || p.Args.Length != q.Args.Length) return false;
        for (int n = 0; n < p.Args.Length; n++) if (!Same(p.Args[n], q.Args[n])) return false;
        return true;
    }

    private static T Apart(T t) => t switch
    {
        Var v => new Var(v.Id + 500),
        Cmp { Args.Length: > 0 } c => new Cmp(c.Name, Array.ConvertAll(c.Args, Apart)),
        _ => t,
    };

    private T Copy(T t, Dictionary<int, T> map)
    {
        t = Deref(t);
        if (t is Var v) return map.TryGetValue(v.Id, out var known) ? known : map[v.Id] = new Var(_vars++);
        if (t is not Cmp { Args.Length: > 0 } c) return t;
        var args = new T[c.Args.Length];
        for (int i = 0; i < args.Length; i++) args[i] = Copy(c.Args[i], map);
        return new Cmp(c.Name, args);
    }

    /// <summary>The term with its variables named A, B, ... as they come.</summary>
    private string Show(T t)
    {
        var sb = new StringBuilder();
        Text(t, sb, new Dictionary<int, string>(), resolve: true);
        return sb.ToString();
    }

    /// <summary>The term as a program writes it, variable n as <c>Vn</c>.</summary>
    internal static string Source(T t)
    {
        var sb = new StringBuilder();
        new GoalModel(new()).Text(t, sb, null, resolve: false);
        return sb.ToString();
    }

    private void Text(T t, StringBuilder sb, Dictionary<int, string>? names, bool resolve)
    {
        if (resolve) t = Deref(t);
        switch (t)
        {
            case Int i: sb.Append(i.Value); break;
            case Var v:
                if (names is null) { sb.Append('V').Append(v.Id); break; }
                if (!names.TryGetValue(v.Id, out var name)) names[v.Id] = name = ((char)('A' + names.Count)).ToString();
                sb.Append(name);
                break;
            case Cmp { Name: ".", Args.Length: 2 } list when names is null:
                sb.Append('[');
                Text(list.Args[0], sb, names, resolve);
                T rest = resolve ? Deref(list.Args[1]) : list.Args[1];
                while (rest is Cmp { Name: ".", Args.Length: 2 } more)
                {
                    sb.Append(',');
                    Text(more.Args[0], sb, names, resolve);
                    rest = resolve ? Deref(more.Args[1]) : more.Args[1];
                }
                if (rest is not Cmp { Name: "[]" }) { sb.Append('|'); Text(rest, sb, names, resolve); }
                sb.Append(']');
                break;
            case Cmp { Args.Length: 2 } op when names is null && op.Name is "," or ";" or "->" or "*->" or "=" or "\\=" or "==" or "\\==":
            {
                var two = (Cmp)t;
                sb.Append('(');
                Text(two.Args[0], sb, names, resolve);
                sb.Append(' ').Append(two.Name).Append(' ');
                Text(two.Args[1], sb, names, resolve);
                sb.Append(')');
                break;
            }
            case Cmp c:
                sb.Append(c.Name is "," or "." ? "'" + c.Name + "'" : c.Name);
                if (c.Args.Length == 0) break;
                for (int i = 0; i < c.Args.Length; i++)
                {
                    sb.Append(i == 0 ? '(' : ',');
                    Text(c.Args[i], sb, names, resolve);
                }
                sb.Append(')');
                break;
        }
    }
}
