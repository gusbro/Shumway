using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Shumway.Embedding;
using Xunit;
using static Shumway.Tests.Embedding.GoalModel;

namespace Shumway.Tests.Embedding;

/// <summary>Clauses made at random of the control constructs, each in every place
/// of a body and with every kind of goal after it, against <see cref="GoalModel"/>:
/// the answers in order, what is written on the way and the error at the end.
/// <c>SHUMWAY_SHAPE_SEEDS=1000-2000</c> runs other programs than the ones here.</summary>
internal static class GoalShapeCases
{
    private const int Goals = 12;

    /// <summary><paramref name="programs"/> of them, those of one test of eight.</summary>
    internal static void Compare(int batch, int programs, Func<string, PrologEngine> build)
    {
        int from = batch * programs, to = from + programs;
        if (Environment.GetEnvironmentVariable("SHUMWAY_SHAPE_SEEDS") is { Length: > 0 } range)
        {
            string[] ends = range.Split('-');
            int first = int.Parse(ends[0]), each = (int.Parse(ends[1]) - first + 7) / 8;
            (from, to) = (first + batch * each, first + (batch + 1) * each);
        }
        int compared = 0;
        var wrong = new StringBuilder();
        for (int seed = from; seed < to; seed++) compared += Check(seed, build, wrong);
        Assert.True(wrong.Length == 0, wrong.ToString());
        Assert.True(compared > (to - from) * Goals / 4, $"{compared} goals compared");
    }

    private static int Check(int seed, Func<string, PrologEngine> build, StringBuilder wrong)
    {
        var shapes = new Shapes(seed);
        var model = new Dictionary<(string, int), List<Clause>>();
        var text = new StringBuilder(
            "w(X) :- write('w:'), shown(X), write(' ').\n"
            + "shown(X) :- \\+ \\+ ( numbervars(X, 0, _), write_term(X, "
            + "[quoted(true), ignore_ops(true), numbervars(true), portrayed(true)]) ).\n");
        foreach (var predicate in shapes.Program())
        {
            var head = predicate[0].Head;
            model[(head.Name, head.Args.Length)] = predicate;
            if (shapes.Pick(6) == 0) text.Append($":- dynamic({head.Name}/{head.Args.Length}).\n");
            foreach (var c in predicate)
                text.Append(Source(c.Head)).Append(" :- ").Append(Source(c.Body)).Append(".\n");
        }
        var output = new StringWriter();
        var engine = build(text.ToString());
        engine.Out = output;
        int compared = 0;
        foreach (var goal in shapes.Asked())
        {
            string expected;
            try { expected = new GoalModel(model).Run(goal); }
            catch (GaveUp) { continue; }
            catch (InsufficientExecutionStackException) { continue; }
            compared++;
            // Who raised an error is the implementation's to say.
            string actual = Regex.Replace(Ask(engine, output, goal), @"/\([^(),]+,\d+\)", "context");
            if (actual == expected) continue;
            wrong.Append($"seed {seed}, {Source(goal)}\n  expected {expected}\n  answered {actual}\n");
            if (wrong.Length < 4000) wrong.Append(text).Append('\n');
        }
        return compared;
    }

    private static string Ask(PrologEngine engine, StringWriter output, Cmp goal)
    {
        output.GetStringBuilder().Clear();
        string shown = $"write(<), shown({Source(goal)}), write('> ')";
        try
        {
            int n = 0;
            foreach (var _ in engine.QueryAll($"{Source(goal)}, {shown}."))
                if (++n > 300) return output + "does not end";
            return output + "no";
        }
        catch (ShumwayPrologException e)
        {
            string ball = e.Term is Shumway.Compiler.Ast.CompoundTerm { Functor: "error" } error
                ? error.Args[0] is Shumway.Compiler.Ast.CompoundTerm formal ? formal.Functor : error.Args[0].ToString()!
                : e.Term.ToString()!;
            return output + "error " + ball;
        }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException) { return output + e.GetType().Name + " " + e.Message; }
    }

    // Predicates in layers, each calling the ones below it, so every goal ends.
    private sealed class Shapes(int seed)
    {
        private readonly Random _random = new(seed);
        private readonly List<(string Name, int Arity)> _below = new() { ("yes", 0), ("no", 0), ("one", 1), ("two", 1), ("pair", 2) };
        private int _marks;

        internal int Pick(int n) => _random.Next(n);

        internal List<List<Clause>> Program()
        {
            static Clause Fact(string name, params T[] args) => new(new Cmp(name, args), new Cmp("true"));
            var program = new List<List<Clause>>
            {
                new() { Fact("yes") },
                new() { new Clause(new Cmp("no"), new Cmp("fail")) },
                new() { Fact("one", new Int(1)) },
                new() { Fact("two", new Int(1)), Fact("two", new Int(2)) },
                new() { Fact("pair", new Int(1), new Int(2)), Fact("pair", new Var(0), new Var(0)), Fact("pair", new Cmp("a"), new Int(1)) },
            };
            int count = 3 + Pick(3);
            for (int i = 0; i < count; i++)
            {
                int arity = Pick(4);
                var clauses = new List<Clause>();
                for (int n = 1 + Pick(3); n > 0; n--)
                {
                    int vars = 1 + Pick(4);
                    var args = new T[arity];
                    for (int a = 0; a < arity; a++) args[a] = Pick(4) == 0 ? Constant() : new Var(Pick(vars));
                    clauses.Add(new Clause(new Cmp("t" + i, args), Goal(3, vars)));
                }
                program.Add(clauses);
                _below.Add(("t" + i, arity));
            }
            return program;
        }

        internal IEnumerable<Cmp> Asked()
        {
            for (int i = 0; i < Goals; i++)
            {
                var (name, arity) = _below[5 + Pick(_below.Count - 5)];
                var args = new T[arity];
                for (int a = 0; a < arity; a++) args[a] = Pick(3) == 0 ? Constant() : new Var(Pick(3));
                yield return new Cmp(name, args);
            }
        }

        private T Constant() => Pick(3) switch { 0 => new Int(1), 1 => new Int(2), _ => new Cmp("a") };

        private T Argument(int vars) => Pick(5) switch
        {
            0 => Constant(),
            1 => new Cmp("f", new Var(Pick(vars))),
            _ => new Var(Pick(vars)),
        };

        private T Goal(int depth, int vars)
        {
            if (depth == 0 || Pick(4) == 0) return Simple(vars);
            T Sub() => Goal(depth - 1, vars);
            return Pick(16) switch
            {
                < 5 => new Cmp(",", Sub(), Sub()),
                5 or 6 => new Cmp(";", Sub(), Sub()),
                7 or 8 => new Cmp(";", new Cmp("->", Sub(), Sub()), Sub()),
                9 => new Cmp("->", Sub(), Sub()),
                10 => new Cmp(";", new Cmp("*->", Sub(), Sub()), Sub()),
                11 => new Cmp("\\+", Sub()),
                12 => new Cmp("call", Sub()),
                13 => new Cmp("catch", Sub(), Pick(2) == 0 ? new Var(Pick(vars)) : Constant(), Sub()),
                14 => new Cmp("findall", Argument(vars), Sub(), new Var(Pick(vars))),
                _ => Later(depth, vars),
            };
        }

        // V = (Goal), V: the goal is met only when the clause runs.
        private T Later(int depth, int vars)
        {
            var v = new Var(Pick(vars));
            T run = Pick(3) switch { 0 => new Cmp("call", v), 1 => new Cmp("\\+", v), _ => v };
            return new Cmp(",", new Cmp("=", v, Goal(depth - 1, vars)), Pick(2) == 0 ? run : new Cmp(",", run, Simple(vars)));
        }

        private T Simple(int vars)
        {
            switch (Pick(12))
            {
                case 0: return new Cmp("!");
                case 1 or 2: return new Cmp("=", new Var(Pick(vars)), Argument(vars));
                case 3: return new Cmp(Pick(2) == 0 ? "==" : "\\==", new Var(Pick(vars)), Argument(vars));
                case 4: return new Cmp(Pick(3) switch { 0 => "var", 1 => "nonvar", _ => "atom" }, Argument(vars));
                case 5 or 6: return new Cmp("w", Pick(2) == 0 ? new Int(++_marks) : new Var(Pick(vars)));
                case 7: return Pick(3) == 0 ? new Cmp("throw", Constant()) : new Cmp("fail");
                case 8:
                {
                    var (name, arity) = _below[Pick(_below.Count)];
                    if (arity == 0) return new Cmp("call", new Cmp(name));
                    int given = Pick(arity);
                    var args = new T[1 + arity - given];
                    var first = new T[given];
                    for (int i = 0; i < given; i++) first[i] = Argument(vars);
                    args[0] = new Cmp(name, first);
                    for (int i = 1; i < args.Length; i++) args[i] = Argument(vars);
                    return new Cmp("call", args);
                }
                default:
                {
                    var (name, arity) = _below[Pick(_below.Count)];
                    var args = new T[arity];
                    for (int i = 0; i < arity; i++) args[i] = Argument(vars);
                    return new Cmp(name, args);
                }
            }
        }
    }
}
