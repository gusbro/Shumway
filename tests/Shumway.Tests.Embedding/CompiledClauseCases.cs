using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Clauses whose builtins depend on the clause that calls them, or
/// change the program under it: they answer the same interpreted and compiled.
/// The tier is the caller's to choose.</summary>
internal static class CompiledClauseCases
{
    private const string Dialected =
        ":- module(lenient, [cat/2, cat_last/2, cat_first/2, run/1, cat_call/2]).\n"
        + "cat(X, R) :- atom_concat(foo, X, R), atom(R).\n"
        + "cat_last(X, R) :- atom_concat(foo, X, R).\n"
        + "cat_first(X, R) :- cat_last(X, R), atom(R).\n"
        + "run(G) :- call(G), atom(a).\n"
        + "cat_call(X, R) :- call(atom_concat(foo), X, R), atom(R).\n";

    private const string CallsIt =
        ":- use_module(library(lenient)).\n"
        + "strict(X, R) :- atom_concat(foo, X, R).\n"
        + "one(X, R) :- cat_last(X, R).\n"
        + "two(X, R) :- cat(X, R), atom(R).\n"
        + "guard(X, R) :- ( cat_first(X, R) -> true ; R = no ).\n"
        + "through(X, R) :- run(strict(X, R)).\n"
        + "both(X, R) :- catch(strict(X, R), _, cat_last(X, R)).\n"
        + "all(X, R) :- findall(Y, cat_last(X, Y), R).\n"
        + "after(X, R) :- cat(X, R), strict(X, _).\n";

    private const string Strict = "error(type_error(atom, 1), /(atom_concat, 3))";

    /// <summary>A builtin that asks for the dialect of its caller's module
    /// finds the caller.</summary>
    internal static readonly (string Goal, string Answer)[] Callers =
    {
        ("cat(1, R)", "foo1"), ("cat_last(1, R)", "foo1"), ("cat_first(1, R)", "foo1"), ("cat_call(1, R)", "foo1"),
        ("one(1, R)", "foo1"), ("two(1, R)", "foo1"), ("guard(1, R)", "foo1"), ("through(1, R)", "foo1"),
        ("both(1, R)", "foo1"), ("all(1, R)", ".(foo1, [])"), ("after(1, R)", Strict), ("strict(1, R)", Strict),
    };

    internal static void FindTheirCaller(Func<PrologEngine> compiled) => InADirectory(dir =>
    {
        File.WriteAllText(Path.Combine(dir, "lenient.pl"), Dialected);
        var engine = compiled();
        engine.AddLibraryDirectory(dir, "swi");
        engine.ConsultString(CallsIt);
        foreach (var (goal, answer) in Callers)
            for (int round = 0; round < 3; round++)
                Assert.Equal($"{goal}: {answer}", $"{goal}: {Ask(engine, goal, "R")}");
    });

    /// <summary>The bodies of a clause that changes the program and goes on in
    /// it: $ is the file.</summary>
    internal static readonly (string Body, string Answer)[] Changes =
    {
        ("consult('$load.pl'), t(R)", "new"),
        ("consult('$load.pl'), t(R), atom(R)", "new"),
        ("consult('$load.pl'), atom(a), t(R)", "new"),
        ("consult('$load.pl'), old(R)", "old new"),
        ("loads('$load.pl'), t(R)", "new"),
        ("call(consult('$load.pl')), t(R)", "new"),
        ("catch(consult('$load.pl'), _, true), t(R)", "new"),
        ("( fail ; consult('$load.pl'), t(R) )", "new"),
        ("consult('$load.pl'), findall(X, t(X), R)", ".(new, [])"),
        ("restore_state('$state.shum'), old(R)", "saved"),
        ("restore_state('$state.shum'), old(R), atom(R)", "saved"),
        ("restore_state('$state.shum'), atom(a), old(R)", "saved"),
        ("restores('$state.shum'), old(R)", "saved"),
        ("( restore_state('$state.shum') -> old(R) ; R = no )", "saved"),
        ("restore_state('$state.shum'), dyn(R)", "saved"),
        ("findall(X, (restore_state('$state.shum'), old(X)), R)", ".(saved, [])"),
    };

    internal static void GoOnInTheProgramTheyChange(Func<PrologEngine> compiled) => InADirectory(dir =>
    {
        File.WriteAllText(Path.Combine(dir, "load.pl"), "t(new).\nold(new).\n");
        var saved = new PrologEngine();
        saved.ConsultString(":- dynamic dyn/1.\ndyn(saved).\nold(saved).\n");
        saved.SaveState(Path.Combine(dir, "state.shum"));
        foreach (var (body, answer) in Changes)
            foreach (string goal in new[] { "go(R)", "outer(R)" })
            {
                var engine = compiled();
                engine.ConsultString(":- dynamic dyn/1.\ndyn(old).\nold(old).\n"
                    + "loads(F) :- consult(F).\nrestores(F) :- restore_state(F).\n"
                    + $"go(R) :- {body.Replace("$", dir.Replace('\\', '/') + "/")}.\nouter(R) :- go(R).\n");
                Assert.Equal($"{goal} :- {body}: {answer}", $"{goal} :- {body}: {Ask(engine, goal, "R")}");
            }
    });

    // One clause a line. Without debug information a predicate of several
    // clauses gives the line of its first.
    private const string Raises =
        "len(X, N) :- atom_length(X, N).\n"
        + "mid(X, N) :- atom(a), len(X, N), N > 0.\n"
        + "top(X) :- mid(X, N), integer(N).\n"
        + "pick(a, _).\n"
        + "pick(b, X) :- atom_length(X, _).\n"
        + "pick(c, X) :- atom(X), atom_length(X, _), atom(X).\n"
        + "outer(K, X) :- pick(K, X), atom(K).\n"
        + "ball(X) :- atom(X), throw(my(X)).\n"
        + "thrower(X) :- ball(X), atom(X).\n"
        + "meta(X) :- call(atom_length, X, _), atom(X).\n"
        + "ratio(X) :- Y is 1 / X, integer(Y).\n"
        + "ratios(X) :- integer(X), ratio(X), integer(X).\n"
        + "next(X, Y) :- Y is X + 1.\n"
        + "nexts(X) :- next(X, Y), integer(Y).\n"
        + "half(X, Y) :- Y is X * 0.5.\n"
        + "halves(X) :- half(X, Y), float(Y).\n"
        + "below(X) :- X < 3.\n"
        + "belows(X) :- below(X), var(X).\n"
        + "count(0) :- !.\n"
        + "count(N) :- M is N - 1, count(M).\n"
        + "counts(X) :- count(X), atom(X).\n"
        + "missing(X) :- atom(X), no_such_predicate(X), atom(X).\n"
        + "misses(X) :- missing(X), atom(X).\n";

    /// <summary>A goal that raises, and the frames of its trace: the predicate
    /// the error is in, at its line, then those that wait.</summary>
    internal static readonly (string Goal, string Frames)[] Traces =
    {
        ("top(_)", "len/2@1 mid/2@2 top/1@3"),
        ("len(_, _)", "len/2@1"),
        ("outer(b, _)", "pick/2@4 outer/2@7"),
        ("thrower(a)", "ball/1@8 thrower/1@9"),
        ("meta(_)", "meta/1@10"),
        ("ratios(0)", "ratio/1@11 ratios/1@12"),
        ("nexts(_)", "next/2@13 nexts/1@14"),
        ("halves(_)", "half/2@15 halves/1@16"),
        ("belows(_)", "below/1@17 belows/1@18"),
        ("counts(a)", "count/1@19 counts/1@21"),
        ("misses(a)", "missing/1@22 misses/1@23"),
    };

    /// <summary>The trace of an error names the predicate it is in and those
    /// that wait for it, with the line of each when
    /// <paramref name="clauses"/>.</summary>
    internal static void NameWhatRaises(Func<PrologEngine> compiled, bool clauses = true)
    {
        var engine = compiled();
        engine.ConsultString(Raises);
        foreach (var (goal, frames) in Traces)
            for (int round = 0; round < 3; round++)
            {
                string answer = Ask(engine, goal, "R");
                Assert.True(answer.StartsWith("error(", StringComparison.Ordinal) || answer.StartsWith("my(", StringComparison.Ordinal),
                    $"{goal}: {answer}");
                string expected = clauses ? frames : System.Text.RegularExpressions.Regex.Replace(frames, "@[0-9]+", "");
                Assert.Equal($"{goal}: {expected}", $"{goal}: {Frames(engine, clauses)}");
            }
    }

    /// <summary>An embedded block divides by zero: the error of its other
    /// forms, at the clause that holds it.</summary>
    internal static void RaiseFromAnEmbeddedBlock(Func<PrologEngine> compiled)
    {
        var engine = compiled();
        engine.ConsultString(":- set_prolog_flag(arity_compat, true).\n"
            + "share(X, R) :- integer(X), { R: int; R is 10 / X }.\n"
            + "shares(X, R) :- share(X, R), integer(R).\n");
        for (int round = 0; round < 3; round++)
        {
            Assert.Equal("2", Ask(engine, "shares(5, R)", "R"));
            Assert.Equal("-9223372036854775807", Ask(engine, "X is -9223372036854775807, share(-1, _), R = X", "R"));
            Assert.StartsWith("error(evaluation_error(zero_divisor), ", Ask(engine, "shares(0, R)", "R"));
            Assert.Equal("share/2@2 shares/2@3", Frames(engine, clauses: true));
            Assert.Equal("evaluation_error(zero_divisor)", Ask(engine, "catch(shares(0, _), error(R, _), true)", "R"));
        }
    }

    private static string Frames(PrologEngine engine, bool clauses)
        => string.Join(" ", engine.LastErrorStackTraceWithPositions.Select(f =>
            f.Name[(f.Name.IndexOf('$') + 1)..] + "/" + f.Arity + (clauses ? "@" + f.Position.Line : "")));

    private static string Ask(PrologEngine engine, string goal, string variable)
    {
        try
        {
            return string.Join(" ", engine.QueryAll(goal + ".")
                .Select(s => s.Bindings.TryGetValue(variable, out var v) ? v.ToString() : "yes").DefaultIfEmpty("no"));
        }
        catch (Exception e)
        {
            string first = e.Message.Split('\n')[0];
            return first[(first.IndexOf(": ", StringComparison.Ordinal) + 2)..];
        }
    }

    private static void InADirectory(Action<string> test)
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-clauses-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { test(dir); }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
