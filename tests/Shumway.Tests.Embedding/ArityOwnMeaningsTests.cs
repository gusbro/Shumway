using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040, Arity amendment: names a program for Arity/Prolog32 reads
/// with another meaning. <c>time/1</c> gives the time of day and the engine's
/// is <c>time_goal/1</c>; <c>statistics/2</c> has Arity's keys; <c>shell/1</c>
/// succeeds whatever the command's exit code; 0, 1 and 2 are the standard
/// streams; <c>current_predicate/1</c> takes a name alone; and a directory
/// <c>rmdir/1</c> or <c>mkdir/1</c> cannot use is a file error; <c>open/3</c>
/// takes Arity's order, <c>open(-Handle, +File, +Access)</c>.</summary>
public sealed class ArityOwnMeaningsTests
{
    // The calls are made from the program's clauses, so that compiled code
    // makes them.
    private const string Program = @"
        :- public now/1, hour/1, timed/1, stat/2, sh/1, cp/1, out/1, err/1, inp/1, rd/1, md/1, opn/3.
        :- public helper/1, helper/2, mklist/2, gengarbage/0.
        now(T) :- time(T).
        hour(H) :- time(time(H, _, _, _)).
        timed(X) :- time_goal(member(X, [a, b])).
        stat(K, V) :- statistics(K, V).
        sh(C) :- shell(C).
        cp(S) :- current_predicate(S).
        out(X) :- write(1, X), nl(1).
        err(X) :- write(2, X), nl(2).
        inp(T) :- read(0, T).
        rd(P) :- rmdir(P).
        md(P) :- mkdir(P).
        opn(H, F, A) :- open(H, F, A).
        helper(1).
        helper(1, 2).
        mklist(0, []) :- !.
        mklist(N, [M|T]) :- M is N - 1, mklist(M, T).
        gengarbage :- mklist(50000, L), length(L, K), K > 0.
        ";

    private static readonly string[] Entries =
    {
        "now/1", "hour/1", "timed/1", "stat/2", "sh/1", "cp/1", "out/1", "err/1", "inp/1", "rd/1", "md/1", "opn/3",
        "helper/1", "helper/2", "mklist/2", "gengarbage/0",
    };

    private static PrologEngine Engine(string tier)
    {
        var e = new PrologEngine { Warnings = new StringWriter(), Error = new StringWriter() };
        if (tier == "bundle")
        {
            var r = ShmoCompiler.TryCompileSource(Program, "meanings", arityCompat: true);
            Assert.True(r.Success, string.Join("; ", r.Errors));
            var linked = ShmoLinker.Link(new LinkConfig
            {
                Objects = new[] { r.Object! },
                EntryPoints = Entries.Select(i => new PredicateRef(
                    i.Split('/')[0], int.Parse(i.Split('/')[1]))).ToArray(),
            });
            Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
            e.LoadBundle(linked.Bundle!);
            return e;
        }
        if (tier == "tier0") e.IlPromotion.Threshold = 0;
        if (tier == "tier1") { e.IlPromotion.Threshold = 1; e.IlPromotion.BackgroundCompilation = false; }
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Program);
        return e;
    }

    // Several times over: under tier1 the first calls promote the clause.
    private static void HoldsEachTime(PrologEngine e, string goal)
    {
        for (int i = 0; i < 4; i++) Assert.True(e.Query(goal).Success, goal);
    }

    public static TheoryData<string> Tiers() => new() { "default", "tier0", "tier1", "bundle" };

    [Theory]
    [MemberData(nameof(Tiers))]
    public void Time_GivesTheTimeOfDay(string tier)
    {
        var e = Engine(tier);
        HoldsEachTime(e, @"now(T), T = time(H, M, S, C),
            between(0, 23, H), between(0, 59, M), between(0, 59, S), between(0, 99, C).");
        // The time of day between two readings of the clock, unless midnight
        // fell between them.
        HoldsEachTime(e, @"
            get_time(T0), now(time(H, M, S, _)), get_time(T1),
            stamp_date_time(T0, date(_, _, _, H0, M0, S0, _, _, _), local),
            stamp_date_time(T1, date(_, _, _, H1, M1, S1, _, _, _), local),
            D0 is H0 * 3600 + M0 * 60 + truncate(S0), D1 is H1 * 3600 + M1 * 60 + truncate(S1),
            D is H * 3600 + M * 60 + S,
            ( D1 < D0 -> true ; D0 =< D, D =< D1 ).");
        HoldsEachTime(e, @"hour(H), between(0, 23, H), \+ hour(x).");
        // The clock is not set, and a term that is no time fails.
        HoldsEachTime(e, @"\+ now(time(24, 0, 0, 0)), \+ now(foo), \+ now(time(_, _, _)).");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void TimeGoal_TimesEachAnswer(string tier)
    {
        var e = Engine(tier);
        var output = new StringWriter();
        e.Out = output;
        Assert.True(e.Query("findall(X, timed(X), L), L == [a, b].").Success);
        Assert.True(Reports(output) == 2, output.ToString());
        // A goal with no answer is reported once, and the call fails.
        output.GetStringBuilder().Clear();
        Assert.True(e.Query(@"\+ time_goal(fail).").Success);
        Assert.True(Reports(output) == 1, output.ToString());
    }

    private static int Reports(StringWriter output) => output.ToString().Split("seconds").Length - 1;

    [Theory]
    [MemberData(nameof(Tiers))]
    public void Statistics_HasArityKeys(string tier)
    {
        var e = Engine(tier);
        HoldsEachTime(e, "stat(stacks, stacks(L, G, 0)), integer(L), L > 0, integer(G), G > 0.");
        foreach (string area in new[] { "local", "global", "trail" })
            HoldsEachTime(e, $"stat({area}, size(U, S)), integer(U), U >= 0, S >= U.");
        HoldsEachTime(e, "stat(version, version(A, B, C)), current_prolog_flag(version_data, shumway(A, B, C, _)).");
        HoldsEachTime(e, "stat(atoms, size(N)), integer(N), N > 0.");
        HoldsEachTime(e, "stat(database, database(0, 0, 0, '')), stat(edb, s(0, '', 0, 0, 0)), stat(cache, s(0, 0, 0, 0)).");
        HoldsEachTime(e, "findall(K, stat(K, _), Ks), Ks == [stacks, local, global, trail, garbage, version, database, edb].");
        // The engine's keys are there too, and a key neither has fails.
        HoldsEachTime(e, @"stat(walltime, [_, _]), \+ stat(no_such_key, _), \+ stat(f(x), _), \+ stat(atoms, [_, _]).");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void StatisticsOfGarbage_CountsTheCollectionsAndTheLastOnesCells(string tier)
    {
        var e = Engine(tier);
        var first = e.Query("gengarbage, garbage_collect, stat(garbage, invoked(C, G, T)).");
        Assert.True(first.Success);
        long collections = Number(first, "C"), cells = Number(first, "G");
        Assert.True(collections >= 1 && cells > 50000, $"{collections} {cells}");
        Assert.Equal(0, Number(first, "T"));
        // The next query finds what the queries before it collected.
        var next = e.Query("stat(garbage, invoked(C, G, _)).");
        Assert.True(next.Success);
        Assert.True(Number(next, "C") >= collections);
        Assert.Equal(cells, Number(next, "G"));
        // A collection with nothing left to reclaim counts, and its cells are
        // that collection's, not the one's before it.
        var again = e.Query("gengarbage, garbage_collect, garbage_collect, stat(garbage, invoked(C, G, _)).");
        Assert.True(again.Success);
        Assert.True(Number(again, "C") >= collections + 2);
        Assert.True(Number(again, "G") < 1000, $"{Number(again, "G")}");
    }

    private static long Number(Solution s, string name)
        => ((Shumway.Compiler.Ast.IntTerm)s[name]!).Value;

    [Theory]
    [MemberData(nameof(Tiers))]
    public void Shell_SucceedsWhateverTheExitCode(string tier)
    {
        var e = Engine(tier);
        HoldsEachTime(e, @"sh('exit 3'), sh('exit 0'), \+ sh(_), \+ sh(f(x)).");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void CurrentPredicate_TakesANameAlone(string tier)
    {
        var e = Engine(tier);
        HoldsEachTime(e, @"cp(helper), \+ cp(no_such_name), cp(helper/2), \+ cp(helper/3).");
        // Once for the name, however many arities it has.
        HoldsEachTime(e, "findall(x, cp(helper), L), L == [x].");
        // What is neither fails, as each of Arity's predicates does.
        HoldsEachTime(e, @"\+ cp(3), \+ cp(f(x)), \+ cp(helper/a), \+ cp(m:3), \+ cp(m:3/1), \+ cp((m:3)/1), \+ cp(3:f/1).");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void TheHandlesOfTheStandardStreams(string tier)
    {
        var e = Engine(tier);
        var output = new StringWriter();
        var errors = new StringWriter();
        e.Out = output;
        e.Error = errors;
        e.In = new StringReader("hello(world).\n");
        Assert.True(e.Query("out(written), err(reported), inp(T), T == hello(world).").Success);
        Assert.Contains("written", output.ToString());
        Assert.Contains("reported", errors.ToString());
        Assert.DoesNotContain("reported", output.ToString());
        // Another number is no stream: the call fails.
        Assert.True(e.Query(@"\+ write(3, x), \+ write(-1, x).").Success);
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void ADirectoryThatCannotBeUsed_IsAFileError(string tier)
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-arity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "taken.txt");
        File.WriteAllText(file, "text");
        string d = dir.Replace('\\', '/'), f = file.Replace('\\', '/');
        try
        {
            var e = Engine(tier);
            HoldsEachTime(e, $@"\+ rd('{d}/missing'), errcode(E, 0), E == 1002.");
            HoldsEachTime(e, $@"\+ md('{f}'), errcode(E, 0), E == 1004.");
            HoldsEachTime(e, $@"md('{d}/made'), rd('{d}/made').");
            Assert.Contains("rmdir/1", e.Error.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Arity's open(-Handle, +File, +Access) opens a file that exists: w writes
    // over it from its start, a at its end, and rw and ra read and write it
    // through one pointer, ra writing at the end.
    [Theory]
    [MemberData(nameof(Tiers))]
    public void Open_TakesArityOrder(string tier)
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-arity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "f.txt");
        string f = file.Replace('\\', '/');
        try
        {
            var e = Engine(tier);
            void Holds(byte[] before, string goal, byte[] after)
            {
                for (int i = 0; i < 4; i++)
                {
                    File.WriteAllBytes(file, before);
                    Assert.True(e.Query(goal.Replace("FILE", $"'{f}'")).Success, goal);
                    Assert.Equal(after, File.ReadAllBytes(file));
                }
            }
            byte[] B(string text) => System.Text.Encoding.UTF8.GetBytes(text);

            Holds(B("hello.\n"), "opn(H, FILE, r), read(H, T), close(H), T == hello.", B("hello.\n"));
            Holds(B("abcdef"), "opn(H, FILE, w), write(H, xy), close(H).", B("xycdef"));
            Holds(B("abc"), "opn(H, FILE, a), write(H, de), close(H).", B("abcde"));
            Holds(B("abcdef"), "opn(H, FILE, rw), get0(H, 97), write(H, 'XY'), get0(H, 100), close(H).",
                B("aXYdef"));
            Holds(B("abc"), "opn(H, FILE, ra), get0(H, 97), write(H, z), \\+ get0(H, _), close(H).", B("abcz"));
            // A write goes where the program's reading stands, past what a peek read ahead.
            Holds(B("a\r\nbc"), "opn(H, FILE, rw), get0(H, 97), peek_code(H, _), write(H, x), close(H).",
                B("ax\nbc"));
            Holds(B("a\U0001F600b"), "opn(H, FILE, rw), get0(H, 97), peek_char(H, _), peek_char(H, _), write(H, x), close(H).",
                new byte[] { (byte)'a', (byte)'x', 0x9F, 0x98, 0x80, (byte)'b' });
            // A file that is not there; an access that is not Arity's is ISO's order.
            HoldsEachTime(e, $@"\+ opn(_, '{f}.missing', r), errcode(E, 0), E == 1001.");
            HoldsEachTime(e, $@"\+ opn(_, '{f}', x).");
            HoldsEachTime(e, $@"open('{f}', read, S), close(S).");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Without the mode the engine's meanings stand.
    [Fact]
    public void WithoutTheMode_TheEnginesMeaningsStand()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-arity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string d = dir.Replace('\\', '/');
        try
        {
            var e = new PrologEngine { Out = new StringWriter() };
            Assert.True(e.Query("catch(current_predicate(foo), error(type_error(predicate_indicator, foo), current_predicate/1), true).").Success);
            Assert.True(e.Query("catch(write(1, x), error(domain_error(stream_or_alias, 1), _), true).").Success);
            Assert.True(e.Query($"catch(rmdir('{d}/missing'), error(existence_error(directory, _), _), true).").Success);
            Assert.True(e.Query(@"\+ shell('exit 3').").Success);
            Assert.True(e.Query("time(X = 1), X == 1.").Success);
            File.WriteAllText(Path.Combine(dir, "f.txt"), "abc");
            Assert.True(e.Query($"catch(open(_, '{d}/f.txt', r), error(instantiation_error, _), true).").Success);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
