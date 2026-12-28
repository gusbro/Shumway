using System;
using System.Collections.Generic;
using System.IO;
using Shumway.Embedding;
using Shumway.Embedding.Debugging;
using Shumway.TopLevel;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-041, fact tables amendment: a call of a dynamic predicate is
/// answered from a table of its clauses, with no clause code run for a fact.
/// Every answer here is the one the chain gives: each goal runs on an engine
/// with the tables and on one without, and the two print the same. The
/// engine's own count of the calls its tables answered says the table was
/// what ran.</summary>
public sealed class FactTableTests
{
    private static PrologEngine Engine(string program, bool tables, int threshold = 0)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = threshold;
        e.FactTables = tables;
        e.ConsultString(program);
        return e;
    }

    // Every solution of the goal, as the top level prints it.
    private static string Solutions(PrologEngine e, string goal)
    {
        using var run = new TopLevelSession(e).StartQuery(goal);
        var all = new List<string>();
        while (run.MoveNext()) all.Add(run.Format(400));
        return all.Count == 0 ? "false" : string.Join(" ; ", all);
    }

    // The goals in turn on both engines: the same answers, and the tables
    // answered calls (or, with answered false, none).
    private static void Agree(string program, string[] goals, bool answered = true, int threshold = 0)
    {
        var chain = Engine(program, tables: false, threshold);
        var table = Engine(program, tables: true, threshold);
        foreach (string goal in goals)
            Assert.Equal(Solutions(chain, goal), Solutions(table, goal));
        Assert.Equal(0, chain.FactCallsAnswered + chain.FactCallsFailed);
        if (answered) Assert.True(table.FactCallsAnswered > 0, "no call was answered from a table");
        else Assert.Equal(0, table.FactCallsAnswered + table.FactCallsFailed);
    }

    // A goal run enough times for the predicate's table to be built.
    private static string Warm(string goal, int times = 40) => $"forall(between(1, {times}, _), ({goal} ; true)).";

    // A float or a string inside an argument keys no row, so the row is a
    // candidate of any call with a term there.
    [Fact]
    public void AFloatOrAStringInsideAnArgument_IsNotAnyTerm()
        => Agree("""
            :- dynamic(pt/2). :- dynamic(ps/2). :- dynamic(pl/2). :- dynamic(pd/2). :- dynamic(pls/2). :- dynamic(two/3).
            pt(p(1.5), a). pt(p(2.5), b).
            ps(p("abc"), a). ps(p("xyz"), b).
            pl([1.5, 2], a). pl([2.5, 2], b).
            pd(p(q(1.5)), a). pd(p(q(r(2.5))), b).
            pls(["ab", c], a). pls(["cd", c], b).
            two(p(1.5), s("ab"), 1). two(p(1.5), s("cd"), 2). two(p(2), s(x), 3). two(p(X), s(X), 4).
            """, new[]
        {
            Warm("pt(p(7), _)"), Warm("ps(p(7), _)"), Warm("pl([7, 2], _)"), Warm("pd(p(q(9)), _)"),
            Warm("pls([zz, c], _)"), Warm("two(p(2), _, _)"),
            "pt(p(7), X).", "pt(p(f(x)), X).", "pt(p(zz), X).", "\\+ pt(p(7), _).", "pt(p(2.5), X).", "pt(p(Y), X).",
            "ps(p(7), X).", "ps(p([x, y, z]), X).", "ps(p([x, y, w]), X).", "ps(p([x, y]), X).", "ps(p([]), X).",
            "ps(p(\"xyz\"), X).", "ps(p([x|T]), X).",
            "pl([7, 2], X).", "pl([[a], 2], X).", "pl([2.5, 2], X).",
            "pd(p(q(9)), X).", "pd(p(q(r(s))), X).", "pd(p(q(r(2.5))), X).",
            "pls([zz, c], X).", "pls([[a, b], c], X).", "pls([[a, x], c], X).", "pls([\"cd\", c], X).",
            "two(p(2), S, N).", "two(P, s([a, b]), N).", "two(p(1.5), s([c, d]), N).", "two(p(x), s(x), N).",
            "two(p(x), s([a, b]), N).",
        });

    private const string Atoms = """
        :- dynamic(t/3).
        t(a, 1, x). t(b, 2, y). t(c, 3, x). t(a, 4, z). t(d, 5, x). t(b, 6, w). t(e, 7, x). t(a, 8, y).
        """;

    [Fact]
    public void ATableOfAtomsAndIntegers_AnswersByAnyArgument()
        => Agree(Atoms, new[]
        {
            Warm("t(a, _, _)"),
            "t(a, N, V).",
            "t(K, 6, V).",
            "t(K, N, x).",
            "t(b, N, w).",
            "t(K, N, V).",
            "t(nope, _, _).",
            "t(a, 9, _).",
            "t(a, N, y), N > 4.",
            "findall(K-N, t(K, N, _), L).",
        });

    private const string Compounds = """
        :- dynamic(c/2).
        c(k(1), v(a, b)). c(k(2), v(c, d)). c(k(1), [x, y]). c(p(q(r(1))), s). c([1, 2, 3], l).
        c(k(3), v(a, _)). c("text", str). c(1.5, flt). c(123456789012345678901234567890, big).
        c(k(1, 2), two). c(k(1), v(a, b)). c(n(123456789012345678901234567890), nested).
        """;

    [Fact]
    public void ATableOfCompoundTerms_AnswersByWholeTermsAndByParts()
        => Agree(Compounds, new[]
        {
            Warm("c(k(1), _)"),
            "c(k(1), V).",
            "c(k(K), v(A, B)).",
            "c(K, v(a, b)).",
            "c(K, [x | T]).",
            "c(p(q(X)), V).",
            "c([1 | T], V).",
            "c(k(3), v(a, zz)).",
            "c(\"text\", V).",
            "c(1.5, V).",
            "c(123456789012345678901234567890, V).",
            "c(k(_, _), V).",
            "c(K, V), atom(V).",
            "c(k(9), _).",
            "c(n(N), V).",
            "findall(V, c(_, V), L).",
        });

    private const string Parts = """
        :- dynamic(cp/2).
        cp(plain, atom). cp(7, int).
        cp(p(1, a), one). cp(p(2, b), two). cp(p(3, c), three). cp(p(1, d), again).
        cp(q(1, a), other). cp(p(k(1), a), nested). cp(p(1.5, a), float). cp(p("s", a), text).
        cp([1, x], list). cp([2, y], list2). cp([k(1), z], list3).
        :- dynamic(cr/2).
        cr(r(b, x), fact).
        cr(r(a, _), V) :- V = keyed.
        cr(r(K, _), V) :- V = any(K).
        cr(s(1), V) :- V = other.
        :- dynamic(cs/2).
        cs(plain, 0).
        cs(s(1, _), V) :- V = ruled.
        cs(s(2, x), two).
        """;

    // A call whose argument is a structure or a list with variables is
    // keyed by its functor and its first argument when that is an atom or
    // an integer. The rows whose own first argument is a variable are its
    // candidates too, and every change to the predicate is seen.
    [Fact]
    public void AStructureWithVariables_IsKeyedByItsFunctorAndFirstArgument()
        => Agree(Parts, new[]
        {
            Warm("cp(p(1, _), _)"),
            "cp(p(1, X), V).",
            "cp(p(3, _), V).",
            "cp(p(9, _), V).",
            "cp(q(1, _), V).",
            "cp([1 | T], V).",
            "cp([3 | _], V).",
            "cp(p(k(_), X), V).",
            "cp(p(_, a), V).",
            "cp(p(1.5, X), V).",
            "cp(p(\"s\", X), V).",
            "K = 2, cp(p(K, X), V).",
            // A row of atoms laid before the first structure, retracted.
            "retract(cp(plain, atom)), findall(V, cp(p(3, _), V), L).",
            // A row laid after the key's rows were first asked for.
            "assertz(cp(p(3, new), late)), findall(V, cp(p(3, _), V), L).",
            "asserta(cp(p(1, z), front)), findall(V, cp(p(1, _), V), L).",
            "retract(cp(p(1, d), again)), findall(V, cp(p(1, _), V), L).",
            // A row whose first argument is a variable.
            "assertz(cp(p(_, w), wild)), findall(X-V, cp(p(2, X), V), L).",
            "asserta(cp([_, v], open)), findall(V, cp([2 | _], V), L).",
            "retract(cp(p(_, w), wild)), findall(V, cp(p(2, _), V), L).",
            // More rows than the table had room for.
            "forall(between(10, 300, I), assertz(cp(p(I, g), grown(I)))), findall(V, cp(p(150, _), V), L).",
            // And a row with a variable for a first argument after them.
            "assertz(cp(p(_, late), wild2)), findall(V, cp(p(150, _), V), L).",
            "findall(V, cp(p(1, _), V), L).",
        });

    // The same for the heads of clauses with a body.
    [Fact]
    public void ARulesHead_IsKeyedByItsFunctorAndFirstArgumentToo()
        => Agree(Parts, new[]
        {
            Warm("cr(r(b, _), _)"),
            "cr(r(a, X), V).",
            "cr(r(b, X), V).",
            "cr(r(c, X), V).",
            "cr(s(1), V).",
            "cr(r(_, X), V).",
            "assertz(cr(r(c, y), added)), findall(V, cr(r(c, _), V), L).",
            // A predicate whose first row that is not of atoms is a rule.
            "cs(s(1, X), V).",
            "cs(s(2, X), V).",
            "cs(plain, V).",
        });

    // The rule every such call was a candidate of, retracted: the one fact
    // left for the key leaves no choice point.
    [Fact]
    public void ARuleRetracted_LeavesTheKeysOneFactNoChoicePoint()
    {
        var e = Engine(Parts, tables: true);
        Assert.True(e.Query(Warm("cr(r(b, _), _)")).Success);
        Assert.Equal("D = false", Solutions(e, "call_det(cr(r(b, _), _), D)."));
        Assert.True(e.Query("retract((cr(r(K, _), V) :- V = any(K))).").Success);
        Assert.Equal("D = true", Solutions(e, "call_det(cr(r(b, _), _), D)."));
    }

    // No clause here is answered by its code: a call with several candidates
    // tests each before it is the call's.
    private const string Unkeyed = """
        :- dynamic(p/2).
        p(k(1), v(a, b)). p(k(2), v(c, d)). p("text", str). p(1.5, flt). p(k(1.5), kflt). p(w("s"), wstr).
        p(k(1), [x, y]). p(a, atom). p(2.5, flt2). p("other", str2). p(k(2.5), kflt2). p(1, int).
        """;

    [Fact]
    public void FloatsAndStrings_KeyNothingAndAreCompared()
        => Agree(Unkeyed, new[]
        {
            Warm("p(k(1), _)"),
            "p(1.5, V).",
            "p(2.5, V).",
            "p(0.5, V).",
            "p(\"text\", V).",
            "p(\"none\", V).",
            "p(a, V).",
            "p(1, V).",
            "p(b, V).",
            "p(k(1.5), V).",
            "p(k(F), V), float(F).",
            "p(k(K), V).",
            "p(w(S), V).",
            "p(w(\"s\"), V).",
            "p(w(\"z\"), V).",
            "p(K, V), K == 1.5.",
            "X is 3 / 2, p(X, V).",
            "findall(K-V, p(K, V), L).",
        });

    private const string Open = """
        :- dynamic(o/2).
        o(a, 1). o(_, any). o(b, 2). o(X, X). o(f(Y), Y). o(a, Z). o(g(_, W), h(W)).
        """;

    [Fact]
    public void RowsWithVariables_AreCandidatesOfEveryKey_AndFreshAtEachCall()
        => Agree(Open, new[]
        {
            Warm("o(a, _)"),
            "o(a, V).",
            "o(b, V).",
            "o(q, V).",
            "o(K, any).",
            "o(f(1), V).",
            "o(f(A), B), A = 7.",
            "o(g(1, 2), V).",
            "o(K, V), K == V.",
            "findall(K-V, o(K, V), L), length(L, N).",
            "o(A, B), o(C, D), A == a, C == b, B == 1, D == 2.",
        });

    [Fact]
    public void ClauseOrder_IsKeptThroughAssertaAndAssertz()
        => Agree(":- dynamic(q/2).", new[]
        {
            "assertz(q(a, 1)), assertz(q(b, 2)), asserta(q(a, 0)), assertz(q(a, 3)), asserta(q(c, 9)).",
            Warm("q(a, _)"),
            "findall(K-V, q(K, V), L).",
            "findall(V, q(a, V), L).",
            "asserta(q(a, first)), assertz(q(a, last)), findall(V, q(a, V), L).",
            "retract(q(a, 0)), findall(V, q(a, V), L).",
            "findall(K-V, q(K, V), L).",
            "asserta(q(_, any0)), assertz(q(_, any9)), asserta(q(a, before)), findall(V, q(a, V), L).",
            "findall(V, q(c, V), L).",
        });

    [Fact]
    public void ACallSeesThePredicateAsItWasWhenItBegan()
        => Agree(Atoms, new[]
        {
            Warm("t(a, _, _)"),
            "findall(N, (t(a, N, _), assertz(t(a, 100, new))), L), findall(M, t(a, M, _), All).",
            "findall(N, (t(a, N, _), retract(t(a, 100, new))), L), findall(M, t(a, M, _), All).",
            "findall(N, (t(K, N, _), (retract(t(_, 8, _)) -> true ; true)), L).",
            "findall(N, (t(a, N, _), retractall(t(a, _, _))), L), findall(M, t(a, M, _), All).",
            "findall(K, t(K, _, _), L).",
        });

    [Fact]
    public void ACallWithOneMatchingRowLeavesNoChoicePoint()
        => Agree(Atoms, new[]
        {
            Warm("t(a, _, _)"),
            "call_det(t(c, _, _), D).",
            "call_det(t(a, 8, _), D).",
            "call_det(t(a, _, _), D).",
            "findall(D, call_det(t(b, _, _), D), L).",
            "t(a, N, _), !.",
        });

    // The chain selects on the first argument alone; the table on any.
    [Fact]
    public void ACallKeyedOnAnotherArgumentLeavesNoChoicePointEither()
    {
        var e = Engine(Atoms, tables: true);
        Assert.True(e.Query(Warm("t(a, _, _)")).Success);
        Assert.Equal("D = true", Solutions(e, "call_det(t(a, 1, _), D)."));
        Assert.Equal("D = true", Solutions(e, "call_det(t(_, 7, _), D)."));
        Assert.Equal("D = true", Solutions(e, "call_det(t(_, _, w), D)."));
        Assert.Equal("D = false", Solutions(e, "call_det(t(_, _, y), D)."));
        // Rows of one functor are told apart by their parts before any is the call's.
        var c = Engine(":- dynamic(c/2).\nc(k(1), v(a, b)). c(k(2), v(c, d)). c(k(1), [x, y]). c(k(3), v(a, _)). c(k(1), v(a, b)).\n", tables: true);
        Assert.True(c.Query(Warm("c(k(1), _)")).Success);
        Assert.Equal("D = true", Solutions(c, "call_det(c(k(_), v(c, _)), D)."));
        Assert.Equal("D = true", Solutions(c, "call_det(c(_, [x | _]), D)."));
        Assert.Equal("D = false", Solutions(c, "call_det(c(k(_), v(a, _)), D)."));
    }

    private const string Mixed = """
        :- dynamic(m/2).
        m(a, 1). m(b, 2). m(a, 3).
        m(K, default) :- atom(K), K \== b.
        m(c, 4).
        :- dynamic(r/2).
        r(K, V) :- t(K, V).
        r(z, 0).
        :- dynamic(t/2).
        t(a, 1). t(b, 2).
        :- dynamic(h/2).
        h(a, V) :- V = ruled.
        h(a, 1). h(b, 2). h(c, 3).
        h(c, V) :- V = last.
        """;

    private const string Rules = """
        :- dynamic(rules/1).
        rules(X) :- member(X, [a, b]).
        rules(X) :- member(X, [1, 2]).
        """;

    [Fact]
    public void FactsBesideRules_AnswerInClauseOrder()
        => Agree(Mixed, new[]
        {
            Warm("m(a, _)"),
            Warm("r(a, _)"),
            "findall(V, m(a, V), L).",
            "findall(V, m(b, V), L).",
            "findall(V, m(c, V), L).",
            "findall(K-V, m(K, V), L).",
            "m(a, 3).",
            "m(q, V).",
            "m(7, V).",
            "findall(K-V, r(K, V), L).",
            "findall(V, h(a, V), L).",
            "h(b, V).",
            "findall(V, h(c, V), L).",
            "findall(K-V, h(K, V), L).",
            "retract(h(a, 1)), h(a, V).",
            "findall(V, r(z, V), L).",
            "assertz(m(a, 5)), findall(V, m(a, V), L).",
        });

    [Fact]
    public void ARuleRetracted_LeavesItsFactsToTheTable()
    {
        const string program = """
            :- dynamic(x/2).
            x(a, 1).
            x(K, V) :- K == z, V = 0.
            x(b, 2).
            """;
        var chain = Engine(program, tables: false);
        var table = Engine(program, tables: true);
        foreach (var e in new[] { chain, table })
        {
            Assert.True(e.Query(Warm("x(a, _)")).Success);
            Assert.True(e.Query("retract((x(_, _) :- _ == z, _)), retract(x(b, 2)).").Success);
        }
        long before = table.FactCallsAnswered;
        Assert.Equal(Solutions(chain, "x(K, V)."), Solutions(table, "x(K, V)."));
        Assert.Equal(before + 1, table.FactCallsAnswered);
    }

    [Fact]
    public void FactsWhoseArgumentsShareAPart_UnifyAsTheirClausesDo()
        => Agree(":- dynamic(sh/3).", new[]
        {
            "S = h(1, [p, q]), assertz(sh(f(S), g(S), S)), assertz(sh(f(u), g(u), u)), assertz(sh(S, S, S)).",
            "atom_string(ab, A), atom_string(cd, B), string_concat(A, B, T), assertz(sh(w(T), T, k(T, T))).",
            "L = [a, b | Tail], assertz(sh(L, Tail, f(L, Tail))).",
            Warm("sh(f(u), _, _)"),
            "sh(f(X), Y, Z).",
            "sh(A, g(B), C).",
            "sh(A, B, h(C, D)).",
            "sh(f(h(1, L)), g(h(N, [p | T])), Z).",
            "sh(A, B, C), A == B.",
            "sh(w(X), Y, Z), X == \"abcd\".",
            "sh(w(\"abcd\"), Y, k(P, Q)).",
            "sh([a | X], Y, f(Z, W)), Y = [c], Z == [a, b, c].",
            "findall(A-B-C, sh(A, B, C), L).",
        });

    // A subterm that one argument holds twice is one block of the row: a part
    // of the argument copied alone would name cells that were not copied.
    [Theory]
    [InlineData("X = g(1, 2), assertz(in(N, f(X, h(X, N))))")]
    [InlineData("X = g(_, 2), assertz(in(N, f(X, h(X, N))))")]
    [InlineData("X = [1, 2], assertz(in(N, f(X, [N | X])))")]
    [InlineData("X = 1.5, Y = k(X), assertz(in(N, f(Y, h(X, Y))))")]
    [InlineData("atom_string(ab, X), Y = k(X), assertz(in(N, f(Y, h(Y, X))))")]
    [InlineData("X = g(1), Y = h(X, X), assertz(in(N, f(X, k(Y, N))))")]
    [InlineData("X = tok(_, _), assertz(in(N, f(X, ctx(X, N, d(X)))))")]
    public void AnArgumentThatHoldsATermTwice_AnswersForAPartOfIt(string add)
        => Agree(":- dynamic(in/2).", new[]
        {
            $"forall(member(N, [1, 2, 3]), ({add})).",
            Warm("in(2, _)"),
            "in(2, f(_, P)).",
            "in(N, f(_, P)).",
            "in(N, f(Q, P)).",
            "in(N, f(Q, h(P, R))).",
            "in(N, f(_, k(P, R))).",
            "in(N, f(_, k(h(P, _), R))).",
            "in(N, f(_, [P | R])).",
            "in(N, f(tok(A, B), ctx(P, 2, R))).",
            "in(N, f(_, P)), arg(1, P, A), arg(2, P, B), garbage_collect.",
            "findall(P, in(_, f(_, P)), L).",
        });

    // The rest of the call keeps its own bindings: the variables beside the
    // part were written over.
    [Fact]
    public void APartOfARow_LeavesTheRestOfTheCallAlone()
        => Agree(":- dynamic(rule/2).", new[]
        {
            "forall(member(N, [1, 2, 3]), (H = tok(_, _, _), assertz(rule(r(H, body, ctx(H, N)), src(x, file, N-N))))).",
            Warm("rule(_, src(_, _, 2-_))"),
            "rule(r(tok(_, _, _), _, C), src(D, F, L)).",
            "rule(r(_, _, ctx(C, 2)), src(D, F, L)).",
            "rule(r(_, B, C), src(D, F, A-B2)), A > 1.",
        });

    // Facts whose terms share parts at random, asked with parts of them
    // replaced by variables.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void FactsThatShareTermsAtRandom_AnswerAsTheirClausesDo(int seed)
    {
        var random = new Random(seed);
        var goals = new List<string>();
        var asked = new List<string>();
        for (int fact = 0; fact < 12; fact++)
        {
            // Each part is made of parts made before it, named by a variable
            // in the goal that asserts the fact and written out in a question.
            var bind = new List<string>();
            var parts = new List<Func<string>>();
            string Leaf() => random.Next(6) switch
            {
                0 => "a", 1 => "b", 2 => random.Next(4).ToString(), 3 => "1.5", 4 => "[]", _ => $"V{random.Next(2)}",
            };
            for (int i = 0; i < 6; i++)
            {
                var kids = new (string Name, Func<string> Text)[random.Next(1, 4)];
                for (int k = 0; k < kids.Length; k++)
                {
                    int part = random.Next(-2, parts.Count);
                    string leaf = Leaf();
                    kids[k] = part < 0 ? (leaf, () => leaf.StartsWith('V') ? "_" : leaf) : ($"P{part}", parts[part]);
                }
                string functor = random.Next(3) == 0 ? "[" : "fgh"[random.Next(3)] + "(";
                string Shape(IEnumerable<string> args) => functor == "[" ? "[" + string.Join(", ", args) + "]" : functor + string.Join(", ", args) + ")";
                bind.Add($"P{i} = {Shape(Array.ConvertAll(kids, k => k.Name))}");
                parts.Add(() => random.Next(4) == 0 ? "_" + (char)('A' + random.Next(3)) : Shape(Array.ConvertAll(kids, k => k.Text())));
            }
            goals.Add($"{string.Join(", ", bind)}, assertz(any({fact % 5}, P5, t(P4, P3))).");
            for (int q = 0; q < 6; q++)
                asked.Add($"Q = any(N, {parts[5]()}, t({parts[4]()}, {(q % 2 == 0 ? "Z" : parts[3]())})), Q, acyclic_term(Q).");
            asked.Add($"any({fact % 5}, X, t(Y, Z)).");
        }
        goals.Add(Warm("any(1, _, _)"));
        goals.AddRange(asked);
        Agree(":- dynamic(any/3).", goals.ToArray());
    }

    [Fact]
    public void APredicateOfRulesAlone_RunsItsClauses()
        => Agree(Rules, new[]
        {
            Warm("rules(a)"),
            "findall(X, rules(X), L).",
            "rules(2).",
        }, answered: false);

    private const string Moded = """
        :- dynamic(d/2).
        :- mode d(+, -) is det.
        d(a, 1). d(b, 2). d(a, 3).
        """;

    [Fact]
    public void APredicateWithDeterministicModes_RunsItsClauses()
        => Agree(Moded, new[]
        {
            Warm("d(a, _)"),
            "findall(V, d(a, V), L).",
            "findall(V, d(b, V), L).",
        }, answered: false);

    [Fact]
    public void ATableEmptiedAndFilledAgain_FollowsEveryChange()
        => Agree(":- dynamic(w/2).", new[]
        {
            "forall(between(1, 60, I), (K is I mod 7, assertz(w(K, I)))).",
            Warm("w(3, _)"),
            "findall(V, w(3, V), L).",
            "forall(between(1, 30, R), (retractall(w(_, _)), forall(between(1, 50, I), (K is (I + R) mod 5, assertz(w(K, I)))), "
                + "forall(between(1, 60, _), w(2, _)))), findall(V, w(2, V), L).",
            "forall((w(K, V), V mod 2 =:= 0), retract(w(K, V))), findall(K-V, w(K, V), L).",
            "forall(between(1, 200, I), (retract(w(_, _)) -> assertz(w(new, I)) ; true)), findall(K-V, w(K, V), L).",
        });

    [Fact]
    public void ALargeTable_KeepsItsHashesAsItGrowsAndShrinks()
        => Agree(":- dynamic(big/3).", new[]
        {
            "forall(between(1, 4000, I), (K is I mod 400, assertz(big(K, I, f(I))))).",
            Warm("big(7, _, _)", 2100),
            "findall(I, big(7, I, _), L).",
            "big(K, 3999, F).",
            "big(K, I, f(1234)).",
            "forall(between(1, 4000, I), (I mod 3 =:= 0 -> retract(big(_, I, _)) ; true)), findall(I, big(7, I, _), L).",
            "aggregate_all(count, big(_, _, _), N).",
            "forall(between(4001, 9000, I), (K is I mod 400, assertz(big(K, I, f(I))))), findall(I, big(7, I, _), L), length(L, N).",
        });

    [Fact]
    public void ACallWithASuspendedGoalOnItsArgument_WakesItAsTheChainDoes()
        => Agree(":- use_module(library(coroutining)).\n" + Atoms + "\n" + """
            note(X) :- nb_getval(log, L), nb_setval(log, [X | L]).
            """, new[]
        {
            Warm("t(a, _, _)"),
            "nb_setval(log, []), freeze(K, note(K)), t(K, 2, _), nb_getval(log, L).",
            "nb_setval(log, []), findall(K, (freeze(K, note(K)), t(K, _, x)), Ks), nb_getval(log, L).",
            "freeze(N, N > 3), findall(N, t(a, N, _), L).",
            "dif(K, a), findall(K-N, t(K, N, _), L).",
            "freeze(V, fail), t(a, 1, V).",
            "freeze(X, true), X = a, findall(N, t(X, N, _), L).",
            "nb_setval(log, []), freeze(K, note(k)), freeze(V, note(v)), freeze(N, note(n)), t(K, N, V), nb_getval(log, L).",
            "nb_setval(log, []), freeze(K, note(K)), freeze(V, note(V)), findall(K-V, t(K, 4, V), _), nb_getval(log, L).",
            "freeze(K, K \\== a), freeze(V, V \\== x), findall(K-N-V, t(K, N, V), L).",
            "freeze(K, K = V), t(K, 1, V).",
        });

    // The table unifies an attributed variable as a clause's head does.
    [Fact]
    public void ACallWithAnAttributedVariable_IsAnsweredFromTheTable()
    {
        const string program = ":- use_module(library(coroutining)).\n:- use_module(library(clpfd)).\n" + Atoms + "\n" + Compounds + "\n" + Open;
        var chain = Engine(program, tables: false);
        var table = Engine(program, tables: true);
        foreach (var e in new[] { chain, table })
            foreach (string warm in new[] { "t(a, _, _)", "c(k(1), _)", "o(a, _)" })
                Assert.True(e.Query(Warm(warm)).Success);
        string[] goals =
        {
            "freeze(K, true), t(K, 2, _).",
            "N #> 5, findall(K-N, t(K, N, _), L).",
            "N in 2..4, t(a, N, V).",
            "freeze(K, K = k(_)), findall(K-V, c(K, V), L).",
            "freeze(V, compound(V)), findall(K-V, c(K, V), L).",
            "freeze(A, atom(A)), findall(A-B, o(A, B), L).",
            "X #> 0, catch(findall(X, o(X, X), L), error(E, _), true).",
            "freeze(A, true), findall(A-B, (o(f(A), B), A = 1), L).",
        };
        foreach (string goal in goals)
        {
            long before = table.FactCallsAnswered + table.FactCallsFailed;
            Assert.Equal(Solutions(chain, goal), Solutions(table, goal));
            Assert.True(table.FactCallsAnswered + table.FactCallsFailed > before, $"not answered from a table: {goal}");
        }
    }

    [Fact]
    public void ACollectionBetweenTwoRows_KeepsTheCallAndItsRows()
        => Agree(Compounds, new[]
        {
            Warm("c(k(1), _)"),
            "findall(K-A-B, (T = v(A, B), length(Pad, 2000), c(K, T), garbage_collect, Pad = [_ | _]), L).",
            "findall(V, (K = k(_), c(K, V), garbage_collect), L).",
        });

    // The tables first, then the callers compiled as they get hot: a
    // predicate called on its chain meanwhile would be compiled itself.
    private static void Compiling(PrologEngine e, params string[] warm)
    {
        foreach (string goal in warm) Assert.True(e.Query(Warm(goal)).Success);
        e.IlPromotion.Threshold = 2;
    }

    private const string Caller = """
        :- use_module(library(coroutining)).
        :- dynamic(t/3).
        t(a, 1, x). t(b, 2, y). t(c, 3, x). t(a, 4, z). t(d, 5, x). t(b, 6, w).
        first(K, N) :- t(K, N, _), !.
        every(K, L) :- findall(N, t(K, N, _), L).
        sum(K, S) :- findall(N, t(K, N, _), L), sum_list(L, S).
        last(K, N) :- t(K, _, _), t(K, N, _), N > 3.
        wake(N) :- freeze(K, var(N)), K = a, t(K, N, _), tick(N).
        tick(N) :- integer(N).
        loop(0) :- !.
        loop(I) :- first(a, 1), every(b, [2, 6]), sum(a, 5), ( last(a, 4) -> true ; fail ),
            findall(N, wake(N), [1, 4]), J is I - 1, loop(J).
        """;

    [Fact]
    public void ACompiledCaller_IsAnsweredFromTheTable()
    {
        var chain = Engine(Caller, tables: false);
        var table = Engine(Caller, tables: true);
        foreach (var e in new[] { chain, table })
        {
            Compiling(e, "t(a, _, _)");
            Assert.True(e.Query("loop(200).").Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        }
        long before = table.FactCallsAnswered;
        foreach (string goal in new[]
        {
            "loop(200).", "first(K, N).", "every(a, L).", "findall(K-N, last(K, N), L).", "wake(N).",
            "assertz(t(a, 9, new)), every(a, L), sum(a, S).", "retract(t(a, 1, _)), first(a, N).",
        })
            Assert.Equal(Solutions(chain, goal), Solutions(table, goal));
        Assert.True(table.FactCallsAnswered - before >= 800, "the compiled callers were not answered from the table");
    }

    private const string MixedCaller = """
        :- use_module(library(coroutining)).
        :- dynamic(t/3).
        t(a, 1, x). t(b, 2, y). t(c, 3, x). t(a, 4, z). t(d, 5, x). t(b, 6, w).
        :- dynamic(u/3).
        u(a, 1, x). u(b, 2, y). u(c, 3, x). u(a, 4, z). u(d, 5, x). u(b, 6, w).
        :- dynamic(m/2).
        m(a, 1). m(b, 2).
        m(K, none) :- atom(K).
        m(a, 3).
        both(K, V) :- m(K, V), V \== none.
        tail(K, V) :- m(K, V).
        tick(N) :- integer(N).
        bind(a).
        back(V) :- t(a, V, _), integer(V).
        end(V) :- t(a, V, _).
        wake2(N) :- freeze(K, var(N)), bind(K), t(K, N, _), tick(N).
        wake3(N) :- freeze(K, var(N)), arg(1, f(a), K), t(K, N, _), tick(N).
        wake4(N) :- freeze(K, var(N)), w4(K, N).
        w4(a, N) :- t(a, N, _), tick(N).
        att1(N) :- freeze(K, N = woke), u(K, 1, _), var(N).
        att2(K, M) :- freeze(K, M = woke), u(K, 2, _), M == woke.
        att3(K, M) :- freeze(K, K \== c), u(K, M, x), integer(M).
        att4(K, M) :- freeze(M, M > 2), u(K, M, _), atom(K).
        att5(K, M) :- freeze(K, K \== c), u(K, M, x).
        att6(K, M) :- freeze(K, K \== c), ( u(K, M, x) -> true ; M = none ).
        att7(K, V) :- freeze(K, K \== b), m(K, V).
        att8(K, V) :- freeze(V, V \== 1), m(K, V), atom(K).
        wake5(N) :- freeze(K, var(N)), arg(1, f(a), K), ( t(K, N, _) -> true ; N = none ).
        loop(0) :- !.
        loop(I) :- findall(N, wake2(N), _), findall(N, wake3(N), _), findall(N, wake4(N), _),
            findall(N, att1(N), _), findall(K-M, att2(K, M), _), findall(K-M, att3(K, M), _),
            findall(K-M, att4(K, M), _), findall(V, both(a, V), _), findall(V, tail(b, V), _),
            findall(K-M, att5(K, M), _), findall(K-M, att6(K, M), _), findall(K-V, att7(K, V), _),
            findall(K-V, att8(K, V), _), findall(N, wake5(N), _), findall(V, back(V), _), findall(V, end(V), _),
            J is I - 1, loop(J).
        """;

    [Fact]
    public void ACompiledCaller_WakesGoalsAndSeesRulesAsTheChainDoes()
    {
        var chain = Engine(MixedCaller, tables: false);
        var table = Engine(MixedCaller, tables: true);
        foreach (var e in new[] { chain, table })
        {
            Compiling(e, "t(a, _, _)", "u(a, _, _)", "m(a, _)");
            Assert.True(e.Query("loop(200).").Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        }
        // The call a region returns from, and the one it ends in.
        foreach (string caller in new[] { "back", "end" })
        {
            long asked = table.FactCallsAnswered;
            Assert.True(table.Query($"forall(between(1, 50, _), findall(V, {caller}(V), _)).").Success);
            Assert.True(table.FactCallsAnswered - asked >= 50, $"{caller}/1 was not answered from the table");
        }
        long before = table.FactCallsAnswered;
        foreach (string goal in new[]
        {
            "loop(100).",
            "findall(N, wake2(N), L).", "findall(N, wake3(N), L).", "findall(N, wake4(N), L).",
            "findall(N, att1(N), L).", "findall(K-M, att2(K, M), L).", "findall(K-M, att3(K, M), L).",
            "findall(K-M, att4(K, M), L).", "findall(K-M, att5(K, M), L).", "findall(K-M, att6(K, M), L).",
            "findall(K-V, att7(K, V), L).", "findall(K-V, att8(K, V), L).", "findall(N, wake5(N), L).",
            "findall(V, both(a, V), L).", "findall(V, tail(a, V), L).",
            "call(m(b, _)), assertz(m(a, 9)), findall(V, both(a, V), L).",
            "call(m(b, _)), retract(m(a, 3)), findall(V, tail(a, V), L).",
            "call(m(b, _)), asserta(m(a, 0)), findall(V, both(a, V), L), findall(W, tail(a, W), L2).",
            "abolish(u/3), catch(findall(K-M, att5(K, M), L), error(E, _), true).",
            "abolish(m/2), catch(findall(V, tail(a, V), L), error(E, _), true).",
        })
            Assert.Equal(Solutions(chain, goal), Solutions(table, goal));
        Assert.True(table.FactCallsAnswered - before >= 200, "the compiled callers were not answered from the table");
    }

    // The calls of a caller compiled apart from a region: one it returns
    // from, and one it ends in.
    [Fact]
    public void ACallerCompiledApartFromARegion_IsAnsweredFromTheTable()
    {
        const string program = """
            :- use_module(library(coroutining)).
            :- dynamic(t/3).
            t(a, 1, x). t(b, 2, y). t(c, 3, x). t(a, 4, z). t(d, 5, x). t(b, 6, w).
            wake(N) :- freeze(K, var(N)), K = a, t(K, N, _), integer(N).
            late(N) :- freeze(K, var(N)), K = a, t(K, N, _).
            loop(0) :- !.
            loop(I) :- findall(N, wake(N), _), findall(N, late(N), _), J is I - 1, loop(J).
            """;
        bool? regions = Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride;
        Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = false;
        try
        {
            var chain = Engine(program, tables: false);
            var table = Engine(program, tables: true);
            foreach (var e in new[] { chain, table })
            {
                e.IlPromotion.BackgroundCompilation = false;
                Compiling(e, "t(a, _, _)");
                Assert.True(e.Query("loop(200).").Success);
            }
            foreach (string goal in new[] { "findall(N, wake(N), L).", "findall(N, late(N), L).", "loop(50)." })
                Assert.Equal(Solutions(chain, goal), Solutions(table, goal));
            foreach (string caller in new[] { "wake", "late" })
            {
                long before = table.FactCallsAnswered;
                Assert.True(table.Query($"forall(between(1, 50, _), findall(N, {caller}(N), _)).").Success);
                Assert.True(table.FactCallsAnswered - before >= 50, $"{caller}/1 was not answered from the table");
            }
        }
        finally { Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = regions; }
    }

    // Whether the predicate has compiled code of its own.
    private static bool Compiled(PrologEngine e, string indicator)
    {
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        foreach (int fid in e.IlPromotion.PromotedFunctorIds())
        {
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
            string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "";
            if ($"{name[(name.LastIndexOf('$') + 1)..]}/{arity}" == indicator) return true;
        }
        return false;
    }

    // An engine whose Tier-1 is on: a predicate called often from a goal's
    // own bytecode is one the dispatch counts.
    private static PrologEngine Counting(string program, bool tables, int threshold = 8)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = threshold;
        e.IlPromotion.BackgroundCompilation = false;
        e.FactTables = tables;
        e.ConsultString(program);
        return e;
    }

    private const string Shapes = """
        :- dynamic(f/2).
        f(1, a). f(2, b). f(3, c). f(4, d). f(5, e). f(6, f). f(7, g). f(8, h).
        :- dynamic(m/2).
        m(1, a). m(2, b). m(3, c). m(4, d).
        m(K, big) :- K > 100.
        :- dynamic(d/2).
        :- mode d(+, -) is det.
        d(1, a). d(2, b). d(3, c). d(4, d).
        """;

    // ADR-041, fact tables amendment, rule 9.
    [Fact]
    public void APredicateOfFactsAlone_IsAnsweredAtItsDispatchAndNeverCompiled()
    {
        var chain = Counting(Shapes, tables: false);
        var table = Counting(Shapes, tables: true);
        string[] goals =
        {
            "forall(between(1, 200, I), (K is I mod 8 + 1, f(K, _))).",
            "forall(between(1, 200, I), (K is I mod 4 + 1, m(K, _))).",
            "forall(between(1, 200, I), (K is I mod 4 + 1, d(K, _))).",
            "findall(K-V, f(K, V), L).", "findall(V, m(2, V), L).", "findall(V, m(200, V), L).", "findall(V, d(2, V), L).",
        };
        foreach (string goal in goals)
            Assert.Equal(Solutions(chain, goal), Solutions(table, goal));
        // Without tables each is hot enough to be compiled.
        Assert.True(Compiled(chain, "f/2") && Compiled(chain, "m/2") && Compiled(chain, "d/2"),
            "the calls did not make the predicates hot");
        Assert.False(Compiled(table, "f/2"), "a predicate of facts alone was compiled");
        Assert.True(table.FactCallsAnswered >= 190, $"the table answered {table.FactCallsAnswered} calls");
        // A clause with a body, or deterministic modes: compiled as before.
        Assert.True(Compiled(table, "m/2"), "a predicate with a rule was not compiled");
        Assert.True(Compiled(table, "d/2"), "a predicate with deterministic modes was not compiled");
    }

    [Fact]
    public void WhetherAPredicateIsOfFactsAlone_FollowsItsClauses()
    {
        var e = Counting("""
            :- dynamic(f/2).
            f(1, a). f(2, b). f(3, c). f(4, d).
            """, tables: true);
        const string hot = "forall(between(1, 100, I), (K is I mod 4 + 1, f(K, _))).";
        void Run(string goal) => Assert.True(e.Query(goal).Success, goal);

        Run(hot);
        Assert.False(Compiled(e, "f/2"), "facts alone");
        Run("assertz((f(K, big) :- K > 100)).");
        Run(hot);
        Assert.True(Compiled(e, "f/2"), "a rule added last");
        Run("retract((f(K, big) :- K > 100)).");
        Run(hot);
        Assert.False(Compiled(e, "f/2"), "its rule retracted");
        Run("asserta((f(none, V) :- V = small)).");
        Run(hot);
        Assert.True(Compiled(e, "f/2"), "a rule added first");
        Run("abolish(f/2), assertz(f(1, a)), assertz(f(2, b)), assertz(f(3, c)), assertz(f(4, d)).");
        long before = e.FactCallsAnswered;
        Run(hot);
        Assert.False(Compiled(e, "f/2"), "abolished and given facts again");
        Assert.True(e.FactCallsAnswered - before >= 90, "the table did not answer after the abolish");
    }

    // The dispatch of a query keeps what it gave a predicate: one that takes
    // a rule while the query runs is still asked at its table, which gives
    // the calls a rule may answer to the chain.
    [Fact]
    public void ARuleAddedWhileTheQueryRuns_IsSeenByTheCallsAfterIt()
    {
        const string program = """
            :- dynamic(f/2).
            f(1, a). f(2, b). f(3, c). f(4, d).
            """;
        var chain = Counting(program, tables: false);
        var table = Counting(program, tables: true);
        const string hot = "forall(between(1, 60, I), (K is I mod 4 + 1, f(K, _)))";
        // The calls in front of the rule, and the ones after it that a fact answers first.
        string added = $"{hot}, assertz((f(K, V) :- K > 2, V = big)), {hot}, findall(V, f(3, V), L).";
        Assert.Equal(Solutions(chain, added), Solutions(table, added));
        Assert.True(table.FactCallsAnswered >= 100, $"the table answered {table.FactCallsAnswered} calls");
        foreach (string goal in new[]
        {
            $"{hot}, asserta((f(K, V) :- K < 3, V = first)), {hot}, findall(V, f(1, V), L), findall(V, f(4, V), M).",
            $"{hot}, retract((f(K, V) :- K < 3, V = first)), retract((f(K2, V2) :- K2 > 2, V2 = big)), {hot}, findall(K-V, f(K, V), L).",
        })
            Assert.Equal(Solutions(chain, goal), Solutions(table, goal));
    }

    // The store's count of the predicate's calls: none for a predicate its
    // dispatch gave to its table.
    private static int Counted(PrologEngine e, string indicator)
    {
        foreach (string raw in e.IlPromotion.DescribePromotionState().Split('\n'))
        {
            string line = raw.Trim();
            if (!line.StartsWith("candidate ") || !line.Contains($"{indicator}:")) continue;
            int at = line.IndexOf("count=") + "count=".Length;
            int end = line.IndexOf(' ', at);
            return int.Parse(line[at..(end < 0 ? line.Length : end)]);
        }
        return 0;
    }

    [Fact]
    public void APredicateAbolishedAndGivenFactsInOneQuery_IsOfFactsAloneAgain()
    {
        var e = Counting(":- dynamic(g/2).", tables: true);
        Assert.True(e.Query("assertz(g(1, a)), assertz((g(K, big) :- K > 100)), abolish(g/2), "
            + "assertz(g(1, a)), assertz(g(2, b)), forall(between(1, 100, I), (K is I mod 2 + 1, g(K, _))).").Success);
        Assert.Equal(0, Counted(e, "g/2"));
        Assert.True(e.FactCallsAnswered >= 90, $"the table answered {e.FactCallsAnswered} calls");
    }

    // A bundle follows the same rule: it carries no compiled snapshot of a
    // predicate of facts alone, and the callers it carries compiled ask the
    // table at their sites.
    [Fact]
    public void ABundlesPredicateOfFactsAlone_IsAnsweredFromItsTable_ByItsCompiledCallersToo()
    {
        const string source = """
            :- dynamic(bf/2).
            bf(1, v1). bf(2, v2). bf(3, v3). bf(4, v4).
            :- dynamic(bm/2).
            bm(1, v1). bm(2, v2).
            bm(K, none) :- K == none.
            pick(K, V) :- bf(K, V), atom(V).
            """;
        byte[] bytes = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(source, "m", ShmoBuildMode.Release) },
            EntryPoints = new PredicateRef[] { new("bf", 2), new("bm", 2), new("pick", 2) },
            StripSource = true,
            BakePrelude = true,
            IncludeCompiledIl = true,
        }).Bytes!;
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(bytes));
        e.Out = new StringWriter();
        e.IlPromotion.PersistedCallsPerByte = 0;
        int Fid(string name) => Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern(name, permanent: true).Id, 2);
        // A rule among the clauses: carried compiled, as before.
        Assert.True(e.IlPromotion.IsPromoted(Fid("bm")), "the bundle carries no compiled code of the predicate with a rule");
        Assert.False(e.IlPromotion.IsPromoted(Fid("bf")), "the bundle carries a snapshot of the predicate of facts");
        Assert.Equal("L = [v1, v2, v3, v4]", Solutions(e, "findall(V, bf(_, V), L)."));
        // The caller the bundle carries compiled: taken at its first calls.
        for (int i = 0; i < 3; i++) Assert.True(e.Query("pick(2, _).").Success);
        Assert.True(Compiled(e, "pick/2"), "the bundle's caller was not compiled");
        long answered = e.FactCallsAnswered, entries = e.FactDispatchEntries;
        Assert.True(e.Query("forall(between(1, 50, I), (K is I mod 4 + 1, pick(K, _))).").Success);
        Assert.True(e.FactCallsAnswered - answered >= 50, $"the table answered {e.FactCallsAnswered - answered} calls");
        Assert.Equal(entries, e.FactDispatchEntries);
        Assert.False(e.IlPromotion.IsPromoted(Fid("bf")));
    }

    private static string Facts(string name, int count)
    {
        var text = new System.Text.StringBuilder($":- dynamic({name}/2).\n");
        for (int i = 1; i <= count; i++) text.Append($"{name}({i}, {i}).\n");
        return text.ToString();
    }

    // A table is built once its predicate's calls reach half its clauses.
    // Until then the dispatch gives each call to the chain, and the chain
    // does not count the call a second time.
    [Fact]
    public void ACallTheTableDoesNotTake_RunsTheChainAndIsAskedOnce()
    {
        var e = Counting(Facts("p", 40), tables: true, threshold: 1_000_000);
        Assert.Equal("L = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19]",
            Solutions(e, "findall(V, (between(1, 19, K), p(K, V)), L)."));
        Assert.Equal(0, e.FactCallsAnswered + e.FactCallsFailed);
        Assert.Equal("L = [20, 21, 22, 23, 24, 25]", Solutions(e, "findall(V, (between(20, 25, K), p(K, V)), L)."));
        Assert.Equal(6, e.FactCallsAnswered);
    }

    private const string BigKey = """
        :- dynamic(b/2).
        b(1, one). b(100000000000000000000, big). b(2, two). b(3, three).
        big(K, V) :- b(K, V).
        bigs(0, _) :- !.
        bigs(N, K) :- big(K, big), M is N - 1, bigs(M, K).
        """;

    // A fact no image carries is answered by its clause: the table gives
    // the call to the chain, once, wherever the call came from.
    [Fact]
    public void ACallForAFactAnsweredByItsClause_IsGivenToTheChainOnce()
    {
        var e = Counting(BigKey, tables: true, threshold: 1_000_000);
        Assert.True(e.Query(Warm("b(1, _)")).Success);
        Assert.True(e.FactCallsAnswered > 0, "the table was not built");
        long before = e.FactCallsDeclined;
        Assert.True(e.Query("forall(between(1, 50, _), b(100000000000000000000, big)).").Success);
        Assert.Equal(50, e.FactCallsDeclined - before);

        e.IlPromotion.Threshold = 2;
        Assert.True(e.Query("bigs(60, 100000000000000000000).").Success);
        Assert.True(Compiled(e, "big/2"), "the caller was not compiled");
        before = e.FactCallsDeclined;
        Assert.True(e.Query("bigs(50, 100000000000000000000).").Success);
        Assert.Equal(50, e.FactCallsDeclined - before);
    }

    private const string Sites = """
        :- dynamic(t/3).
        t(a, 1, x). t(b, 2, y). t(c, 3, x). t(a, 4, z). t(d, 5, x). t(b, 6, w).
        mid(K, N) :- t(K, N, _), integer(N).
        last(K, N) :- atom(K), t(K, N, _).
        pair(K, N) :- inner(K, M), N is M + 0.
        inner(K, N) :- t(K, N, _), integer(N).
        chain(K, N) :- atom(K), final(K, N).
        final(K, N) :- atom(K), t(K, N, _).
        """;

    // A compiled caller's call is answered where it is made: at a call that
    // returns and at a last call, in a region and in a method apart from
    // one. The query's dispatch is never asked for the predicate.
    [Theory]
    [InlineData(false, "mid")]
    [InlineData(false, "last")]
    [InlineData(true, "pair")]
    [InlineData(true, "chain")]
    public void ACompiledCallersSiteAnswersItsCall_AndTheDispatchIsNotAsked(bool regions, string caller)
    {
        bool? before = Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride;
        Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = regions;
        try
        {
            var e = Engine(Sites, tables: true);
            e.IlPromotion.BackgroundCompilation = false;
            Compiling(e, "t(a, _, _)");
            for (int i = 0; i < 3; i++) Assert.True(e.Query($"{caller}(a, _).").Success);
            Assert.True(Compiled(e, $"{caller}/2"), $"{caller}/2 was not compiled");
            long answered = e.FactCallsAnswered, entries = e.FactDispatchEntries;
            Assert.Equal("L = [1, 4]", Solutions(e, $"findall(N, {caller}(a, N), L)."));
            Assert.True(e.Query($"forall(between(1, 50, _), {caller}(a, _)).").Success);
            Assert.True(e.FactCallsAnswered - answered >= 51, $"the table answered {e.FactCallsAnswered - answered} calls");
            Assert.Equal(entries, e.FactDispatchEntries);
        }
        finally { Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = before; }
    }

    // ADR-049: the site of a compiled caller is no goal boundary, and a
    // goal a binding in front of it woke runs before any clause is tried.
    [Fact]
    public void AGoalWokenInFrontOfACompiledCallersSite_RunsBeforeTheTableAnswers()
    {
        const string program = """
            :- use_module(library(coroutining)).
            :- dynamic(t/3).
            t(a, 1, x). t(b, 2, y). t(c, 3, x). t(a, 4, z). t(d, 5, x). t(b, 6, w).
            wake(N) :- freeze(K, var(N)), K = a, t(K, N, _), integer(N).
            late(N) :- freeze(K, var(N)), K = a, t(K, N, _).
            """;
        bool? regions = Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride;
        Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = false;
        try
        {
            var e = Engine(program, tables: true);
            e.IlPromotion.BackgroundCompilation = false;
            Compiling(e, "t(a, _, _)");
            // Called from a query, each is compiled at its second call.
            foreach (string caller in new[] { "wake", "late" })
            {
                for (int i = 0; i < 3; i++) Assert.True(e.Query($"{caller}(_).").Success);
                Assert.True(Compiled(e, $"{caller}/1"), $"{caller}/1 was not compiled");
                long before = e.FactCallsAnswered;
                Assert.Equal("L = [1, 4]", Solutions(e, $"findall(N, {caller}(N), L)."));
                Assert.True(e.FactCallsAnswered > before, $"the call of {caller}/1 was not answered from the table");
            }
        }
        finally { Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = regions; }
    }

    private const string Empty = """
        :- dynamic(pending/1).
        :- dynamic(gone/1).
        gone(1).
        next(C) :- ( pending(C) -> true ; C = none ).
        read_all(0) :- !.
        read_all(N) :- next(none), M is N - 1, read_all(M).
        ask_gone(X) :- gone(X).
        store :- assertz(later(1)).
        ask_later(X) :- later(X).
        """;

    // A declared predicate with no clause fails where a compiled caller
    // calls it: the call never reaches the predicate's code.
    [Fact]
    public void ACompiledCallersCallOfAnEmptyPredicate_FailsAtItsSite()
    {
        var chain = Engine(Empty, tables: false);
        var e = Engine(Empty, tables: true);
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.Threshold = 2;
        for (int i = 0; i < 3; i++) Assert.True(e.Query("read_all(5).").Success);
        Assert.True(Compiled(e, "next/1"), "next/1 was not compiled");
        long failed = e.FactCallsFailed;
        Assert.True(e.Query("read_all(50).").Success);
        Assert.Equal(50, e.FactCallsFailed - failed);
        // Given a clause and emptied again, it answers as its chain does.
        foreach (string goal in new[] { "assertz(pending(x)), next(C).", "next(C).", "retract(pending(x)), next(C).", "next(C)." })
            Assert.Equal(Solutions(chain, goal), Solutions(e, goal));
    }

    // An abolished predicate, and one only the scan of a clause body that
    // asserts it knows, are undefined: the call of either goes on to where
    // the unknown flag decides, from a compiled caller too.
    [Theory]
    [InlineData("abolish(gone/1)", "ask_gone")]
    [InlineData("true", "ask_later")]
    public void ACompiledCallersCallOfAnUndefinedPredicate_IsNotFailedAtItsSite(string first, string caller)
    {
        var answers = new List<string>();
        foreach (bool tables in new[] { false, true })
        {
            var e = Engine(Empty, tables);
            e.IlPromotion.BackgroundCompilation = false;
            e.IlPromotion.Threshold = 2;
            for (int i = 0; i < 4; i++) Assert.True(e.Query($"catch({caller}(_), _, true).").Success);
            Assert.True(Compiled(e, $"{caller}/1"), $"{caller}/1 was not compiled");
            // In one query: the abolish leaves the chain where it is, with no clause.
            answers.Add(Solutions(e, $"{first}, catch({caller}(X), error(E, _), true)."));
        }
        Assert.Contains("existence_error", answers[0]);
        Assert.Equal(answers[0], answers[1]);
    }

    [Fact]
    public void ATracedCall_ShowsThePortsOfItsClauses()
    {
        var traces = new List<string>();
        foreach (bool tables in new[] { false, true })
        {
            var e = Engine(Atoms, tables);
            Assert.True(e.Query(Warm("t(a, _, _)")).Success);
            Assert.Equal(tables, e.FactCallsAnswered > 0);
            var sink = new StringWriter();
            e.SetTracing(true, sink);
            string answers = Solutions(e, "t(a, N, V).");
            e.SetTracing(false);
            traces.Add(answers + "\n" + sink);
        }
        Assert.Contains("Redo", traces[0]);
        Assert.Equal(traces[0], traces[1]);
    }

    [Fact]
    public void FactsLoadedFromAFileInsideAGoal_AreRowsLikeTheAssertedOnes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-fact-tables-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "facts.pl").Replace('\\', '/');
            File.WriteAllText(file, ":- dynamic(s/2).\ns(a, 1).\ns(b, f(2)).\ns(a, \"three\").\ns(X, X).\n");
            Agree(":- dynamic(s/2).\ns(z, 0).\n", new[]
            {
                Warm("s(z, _)"),
                $"consult('{file}'), findall(K-V, s(K, V), L).",
                Warm("s(a, _)"),
                "findall(V, s(a, V), L).",
                "s(K, f(N)).",
                "assertz(s(a, 4)), asserta(s(a, 0)), findall(V, s(a, V), L).",
                $"consult('{file}'), findall(V, s(a, V), L), aggregate_all(count, s(_, _), N).",
            });
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

/// <summary>With a debugger attached every clause of a dynamic predicate
/// runs, so that a stop at a fact is reached.</summary>
[Collection("debugger")]
public sealed class FactTableDebuggerTests
{
    [Fact]
    public void ABreakpointOnAFact_StopsTheCallsTheTableAnswered()
    {
        string path = Path.Combine(Path.GetTempPath(), "shumway-fact-tables-" + Guid.NewGuid().ToString("N") + ".pl");
        File.WriteAllText(path, ":- dynamic(dbg/2).\ndbg(a, 1).\ndbg(b, 2).\ndbg(a, 3).\n");
        try
        {
            var e = new PrologEngine { Out = new StringWriter() };
            e.IlPromotion.Threshold = 0;
            e.Flags.EmitDebugInfo = true;
            e.Flags.DebugCodegen = true;
            e.ConsultString(":- set_prolog_flag(compile_mode, debug).");
            e.ConsultFile(path);
            Assert.True(e.Query("forall(between(1, 40, _), (dbg(a, _) ; true)).").Success);
            long answered = e.FactCallsAnswered;
            Assert.True(answered > 0, "no call was answered from a table");

            Assert.True(e.AddBreakpoint(path, 4) > 0, "the breakpoint did not bind");
            int stops = 0;
            var service = new DebugService(e, (session, stop) =>
            {
                stops++;
                session.Resume(StepMode.Continue);
            });
            e.AttachDebugSession(service);
            try { Assert.True(e.Query("dbg(a, 3).").Success); }
            finally { e.AttachDebugSession(null); }
            Assert.Equal(1, stops);
            Assert.Equal(answered, e.FactCallsAnswered);

            // Detached, the table answers again.
            e.ClearBreakpoints();
            Assert.True(e.Query("dbg(a, 3).").Success);
            Assert.Equal(answered + 1, e.FactCallsAnswered);
        }
        finally { File.Delete(path); }
    }
}
