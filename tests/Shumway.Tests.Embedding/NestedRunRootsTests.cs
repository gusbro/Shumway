using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Ast;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What C# code holds while a goal runs in the middle of its work: a
/// heap collection inside that goal moves the heap, and the writer, format/2,
/// SolveOnce and the bridge of a predicate written in C# go on with their own
/// terms.</summary>
public sealed partial class NestedRunRootsTests
{
    private const string Program = """
        :- dynamic(limit/1).
        mk(0, []) :- !.
        mk(N, [N|T]) :- N1 is N-1, mk(N1, T).
        junk(0) :- !.
        junk(N) :- _ = f(N, N, N, N), N1 is N-1, junk(N1).
        portray(foo(X)) :- garbage_collect, mk(300, _), write(bar(X)).
        portray(no(_)) :- garbage_collect, mk(300, _), fail.
        % Built after the garbage, so that a collection moves it.
        out(G0, A) :- junk(1000), copy_term(G0, G), with_output_to(atom(A), G).
        collect(X, Y) :- junk(500), garbage_collect, mk(300, _), Y = got(X).
        """;

    private static (PrologEngine E, StringWriter Out) Engine(int threshold)
    {
        var w = new StringWriter();
        var e = new PrologEngine { Out = w };
        e.IlPromotion.Threshold = threshold;
        e.ConsultString(Program);
        return (e, w);
    }

    [Theory]
    [InlineData("print([foo(1), b, c, d, foo(2), e, f(g, h)])", "[bar(1),b,c,d,bar(2),e,f(g,h)]")]
    [InlineData("print(t(foo(1), a+foo(2)*c, [x|foo(3)], - foo(4), {foo(5)}, \"ab\", 1.5))",
        "t(bar(1),a+bar(2)*c,[x|bar(3)],-bar(4),{bar(5)},[a,b],1.5)")]
    [InlineData("print([no(1), no([a, 2.5, \"xy\"]), s(no(no(3)), z)])",
        "[no(1),no([a,2.5,[x,y]]),s(no(no(3)),z)]")]
    [InlineData("(print(user_output, a), print([foo(1), last]))", "[bar(1),last]")]
    [InlineData("write_term([foo(1), g(b, foo(2)), c], [portray(true)])", "[bar(1),g(b,bar(2)),c]")]
    [InlineData("write_term(k(foo(1), X, Y, X), [portrayed(true), variable_names(['X'=X, 'Y'=Y])])",
        "k(bar(1),X,Y,X)")]
    [InlineData("write_term([foo(1), h(i(j(k)))], [portray(true), max_depth(3)])", null)]
    [InlineData("format(\"~w ~p ~w ~p ~q\", [one(1), foo(1), two(2), [foo(2), x], 'T h'])",
        "one(1) bar(1) two(2) [bar(2),x] 'T h'")]
    [InlineData("(L = [foo(1), m|L], print(L))", null)]
    [InlineData("(X = f(foo(1), X, end), print(X))", null)]
    public void AHookThatCollectsTheHeap_LeavesTheRestAsItWas(string goal, string? expected)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var (e, _) = Engine(threshold);
            var got = e.Query($"out({goal}, A).");
            Assert.True(got.Success, goal);
            string text = ((AtomTerm)got["A"]!).Name;
            if (expected is null)
            {
                // The same hook with no collection: what the writer says of a
                // cycle or of a limit is its own business.
                var plain = new PrologEngine { Out = new StringWriter() };
                plain.ConsultString(Program.Replace("garbage_collect, ", ""));
                expected = ((AtomTerm)plain.Query($"out({goal}, A).")["A"]!).Name;
                Assert.Contains("bar(1)", expected);
            }
            Assert.Equal(expected, text);
        }
    }

    /// <summary>Predicates that ask the engine a goal in the middle.</summary>
    public sealed partial class Asking
    {
        public readonly List<string> Seen = new();

        private static Term Goal()
            => new CompoundTerm("collect", new Term[] { new IntTerm(7), new VarTerm("Y") });

        private void Ask(Activation engine)
        {
            var host = (PrologEngine)engine.Host!;
            Assert.True(host.SolveOnce(engine, Goal(), out var solution));
            Seen.Add(solution["Y"]!.ToString()!);
            Assert.True(host.SolveOnce<Term>(engine, Goal(), "Y", out var value));
            Seen.Add(value.ToString()!);
            Assert.True(host.SolveOnce(engine, Goal()));
        }

        [PrologPredicate("ask/3")]
        public Term Ask(Activation engine, Term t, int n)
        {
            Ask(engine);
            return new CompoundTerm("asked", new[] { t, new IntTerm(n) });
        }

        [PrologPredicate("each/2", NonDeterministic = true)]
        public IEnumerable<int> Each(Activation engine, int n)
        {
            Ask(engine);
            return new[] { n, n + 1, n + 2 };
        }
    }

    [Fact]
    public void SolveOnce_ReadsItsVariablesAfterACollection()
    {
        var asking = new Asking();
        Engine(0).E.RegisterPredicates(asking);   // for the process
        foreach (int threshold in new[] { 0, 1 })
        {
            asking.Seen.Clear();
            var (e, _) = Engine(threshold);
            e.ConsultString("""
                one(R) :- junk(1000), T = in(a, [b, c]), K = k(T), ask(T, 5, Z), R = [Z, K, T].
                all(L) :- junk(1000), T = in(a, [b, c]), findall(X-T, each(3, X), L).
                """);
            const string t = "in(a, [b, c])";
            string expected = new CompoundTerm("got", new Term[] { new IntTerm(7) }).ToString()!;
            for (int i = 0; i < 4; i++)
            {
                Assert.True(e.Query($"one(R), R == [asked({t}, 5), k({t}), {t}].").Success);
                Assert.True(e.Query($"all(L), L == [3-{t}, 4-{t}, 5-{t}].").Success);
                e.IlPromotion.WaitForPendingPromotions(60_000);
            }
            Assert.Equal(16, asking.Seen.Count);
            Assert.All(asking.Seen, s => Assert.Equal(expected, s));
        }
    }
}
