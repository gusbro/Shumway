using System.Text;
using Shumway.Compiler.Il;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>An indexed predicate too large for one method is compiled as a
/// head and parts, and answers as the interpreter does. With the parts off it
/// is not compiled as a chain that tries every clause: it keeps its index, on
/// the interpreter. A table indexed by two arguments takes four cursors a
/// clause, so one of 1,200 clauses is past the cursor budget of a method.</summary>
// Flips switches of the IL compiler, which are the process's: it runs alone,
// in the gate's exclusive pass.
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class BigIndexedPredicateTests
{
    private static int Fid(string name, int arity) =>
        FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    // name(gI, mJ). for every group and member. Public, so it is promoted as
    // itself and not as a member of its caller's region.
    private static string Grouped(string name, int groups, int members)
    {
        var src = new StringBuilder(":- public ").Append(name).Append("/2.\n");
        for (int g = 1; g <= groups; g++)
            for (int m = 1; m <= members; m++)
                src.Append(name).Append("(g").Append(g).Append(", m").Append(m).Append(").\n");
        return src.ToString();
    }

    // Rules with a call that is not the last, a cut and a call to the
    // predicate itself: what a part resumes, commits and hands to the head.
    //   name(kI, A, R) :- bump(A, B), !, name(k(I+1), B, R).     name(kN, A, A).
    private static string Walk(string name, int clauses)
    {
        var src = new StringBuilder(":- public ").Append(name).Append("/3.\n")
            .Append("bump(A, B) :- B is A + 1.\n");
        for (int i = 0; i < clauses - 1; i++)
            src.Append(name).Append("(k").Append(i).Append(", A, R) :- bump(A, B), !, ")
                .Append(name).Append("(k").Append(i + 1).Append(", B, R).\n");
        src.Append(name).Append("(k").Append(clauses - 1).Append(", A, A).\n");
        return src.ToString();
    }

    // No head tells a clause from another: a chain with no index. With the
    // cut, a clause that matches commits; without it, the last one answers too.
    //   name(X, Y) :- near(X, I), [!,] Y = r(I).     name(_, Y) :- Y = none.
    private static string Chain(string name, int clauses, bool cut)
    {
        var src = new StringBuilder(":- public ").Append(name).Append("/2.\n")
            .Append("near(X, I) :- X =:= I.\n");
        for (int i = 0; i < clauses; i++)
            src.Append(name).Append("(X, Y) :- near(X, ").Append(i).Append(cut ? "), !, Y = r(" : "), Y = r(")
                .Append(i).Append(").\n");
        src.Append(name).Append("(_, Y) :- Y = none.\n");   // no constant in a head
        return src.ToString();
    }

    // An index, and in each clause a call that is not the last and is not
    // inlined: where it comes back is a point of the clause's part.
    //   name(kI, X, Y) :- far(X, I), Y = r(I).
    private static string Calling(string name, int clauses)
    {
        var src = new StringBuilder(":- public ").Append(name).Append("/3.\n")
            .Append("far(X, I) :- integer(X), ( X =:= I -> true ; X > 100000 -> fail ; X =:= I ).\n");
        for (int i = 0; i < clauses; i++)
            src.Append(name).Append("(k").Append(i).Append(", X, Y) :- far(X, ").Append(i)
                .Append("), Y = r(").Append(i).Append(").\n");
        return src.ToString();
    }

    private static PrologEngine Promoting(string src)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1;
        e.ConsultString(src);
        return e;
    }

    private static PrologEngine Interpreting(string src)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = int.MaxValue;   // never promoted
        e.ConsultString(src);
        return e;
    }

    private static void Answers(PrologEngine e, string name, int groups, int members)
    {
        Assert.True(e.Query($"{name}(g{groups}, m{members}).").Success);
        Assert.True(e.Query($"{name}(g1, m1).").Success);
        Assert.False(e.Query($"{name}(g1, nomember).").Success);
        Assert.False(e.Query($"{name}(nogroup, m1).").Success);
        Assert.False(e.Query($"{name}(f(x), m1).").Success);
        Assert.True(e.Query(
            $"findall(M, {name}(g2, M), L), length(L, {members}), L = [m1|_], last(L, m{members}).").Success);
        Assert.True(e.Query(
            $"findall(G, {name}(G, m3), L), length(L, {groups}), L = [g1|_], last(L, g{groups}).").Success);
        Assert.True(e.Query($"findall(G-M, {name}(G, M), L), length(L, {groups * members}).").Success);
        // A choice point of the table under other work, cut and retried.
        Assert.True(e.Query(
            $"findall(G, ({name}(G, m{members}), {name}(G, m1), \\+ {name}(G, nomember)), L), length(L, {groups}).").Success);
        Assert.True(e.Query($"{name}(G, m{members}), G \\== g1, !, G == g2.").Success);
    }

    // Every answer of the table, in order, as text: the same on both engines.
    private static string All(PrologEngine e, string goal, string template)
    {
        var r = e.Query($"findall({template}, {goal}, L), term_to_atom(L, T).");
        Assert.True(r.Success);
        return r["T"]!.ToString()!;
    }

    private static T WithParts<T>(bool on, Func<T> run)
    {
        bool before = IlPredicateCompiler.CompileInParts;
        IlPredicateCompiler.CompileInParts = on;
        try { return run(); }
        finally { IlPredicateCompiler.CompileInParts = before; }
    }

    [Fact]
    public void PastTheCursorsOfOneMethod_ItIsCompiledInParts()
    {
        WithParts(true, () =>
        {
            string src = Grouped("wide", 20, 60);
            var e = Promoting(src);
            IlPredicateCompiler.LastPartCount = 0;
            Answers(e, "wide", 20, 60);
            Answers(e, "wide", 20, 60);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(120_000), "promotion did not settle");

            Assert.True(e.IlPromotion.IsPromoted(Fid("wide", 2)));
            Assert.True(IlPredicateCompiler.LastPartCount >= 2, "the table was not cut in parts");
            Answers(e, "wide", 20, 60);

            var oracle = Interpreting(src);
            foreach (var (goal, template) in new[]
                     {
                         ("wide(G, M)", "G-M"), ("wide(g7, M)", "M"), ("wide(G, m59)", "G"),
                         ("(wide(G, m60), wide(G, M), M \\== m1, M \\== m2, !)", "G-M"),
                     })
                Assert.Equal(All(oracle, goal, template), All(e, goal, template));
            return 0;
        });
    }

    // Guards the test above: without the parts the same table is not
    // compiled, and it is not for a chain that tries every clause.
    [Fact]
    public void WithThePartsOff_ItKeepsItsIndexOnTheInterpreter()
    {
        WithParts(false, () =>
        {
            var e = Promoting(Grouped("wideoff", 20, 60));
            Answers(e, "wideoff", 20, 60);
            Answers(e, "wideoff", 20, 60);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(120_000), "promotion did not settle");

            int wide = Fid("wideoff", 2);
            Assert.False(e.IlPromotion.IsPromoted(wide));
            Assert.Contains(e.IlPromotion.UnpromotableEntries(),
                u => u.FunctorId == wide && u.Reason.Contains("past one method's cursors"));
            Answers(e, "wideoff", 20, 60);
            return 0;
        });
    }

    [Fact]
    public void RulesInParts_ResumeCommitAndCallThemselves()
    {
        WithParts(true, () =>
        {
            const int clauses = 900;
            var e = Promoting(Walk("walk", clauses));
            IlPredicateCompiler.LastPartCount = 0;
            for (int round = 0; round < 2; round++)
            {
                Assert.True(e.Query($"walk(k0, 0, R), R == {clauses - 1}.").Success);
                Assert.True(e.Query($"walk(k{clauses - 3}, 10, R), R == 12.").Success);
                Assert.False(e.Query("walk(nokey, 0, _).").Success);
                // The first clause commits: its cut leaves no other key to try.
                Assert.True(e.Query("findall(K, walk(K, 0, _), L), L == [k0].").Success);
                Assert.True(e.Query(
                    $"findall(R, (member(K, [k0, k{clauses / 2}, k{clauses - 1}]), walk(K, 0, R)), L), "
                    + $"L == [{clauses - 1}, {clauses - 1 - clauses / 2}, 0].").Success);
                if (round == 0)
                    Assert.True(e.IlPromotion.WaitForPendingPromotions(120_000), "promotion did not settle");
            }
            Assert.True(e.IlPromotion.IsPromoted(Fid("walk", 3)));
            Assert.True(IlPredicateCompiler.LastPartCount >= 2, "the rules were not cut in parts");
            return 0;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChainWithNoIndex_IsCompiledInParts(bool cut)
    {
        WithParts(true, () =>
        {
            const int clauses = 400;
            string name = cut ? "chaincut" : "chainall";
            string src = Chain(name, clauses, cut);
            var e = Promoting(src);
            var oracle = Interpreting(src);
            IlPredicateCompiler.LastPartCount = 0;
            var goals = new[]
            {
                ($"{name}(0, Y)", "Y"), ($"{name}({clauses / 2}, Y)", "Y"), ($"{name}({clauses - 1}, Y)", "Y"),
                ($"{name}(-1, Y)", "Y"),
                ($"(member(X, [3, {clauses - 2}, {clauses + 5}]), {name}(X, Y))", "X-Y"),
                ($"({name}({clauses - 1}, Y), Y \\== none, !)", "Y"),
            };
            foreach (var (goal, template) in goals) All(e, goal, template);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(120_000), "promotion did not settle");

            Assert.True(e.IlPromotion.IsPromoted(Fid(name, 2)));
            Assert.True(IlPredicateCompiler.LastPartCount >= 2, "the chain was not cut in parts");
            Assert.True(IlPredicateCompiler.LastPartsWereAChain, "the predicate has an index: not the shape under test");
            foreach (var (goal, template) in goals)
                Assert.Equal(All(oracle, goal, template), All(e, goal, template));
            return 0;
        });
    }

    [Fact]
    public void ACallInAPart_ComesBackToItsPart()
    {
        WithParts(true, () =>
        {
            const int clauses = 900;
            string src = Calling("calling", clauses);
            var e = Promoting(src);
            var oracle = Interpreting(src);
            IlPredicateCompiler.LastPartCount = 0;
            var goals = new[]
            {
                ("calling(k0, 0, Y)", "Y"), ($"calling(k{clauses / 2}, {clauses / 2}, Y)", "Y"),
                ($"calling(k{clauses - 1}, {clauses - 1}, Y)", "Y"), ("calling(k7, 8, Y)", "Y"),
                ($"calling(K, {clauses - 2}, Y)", "K-Y"), ("calling(K, 3, Y)", "K-Y"),
                ($"(member(X, [5, {clauses - 5}]), calling(K, X, Y))", "K-Y"),
            };
            foreach (var (goal, template) in goals) All(e, goal, template);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(120_000), "promotion did not settle");

            Assert.True(e.IlPromotion.IsPromoted(Fid("calling", 3)));
            Assert.True(IlPredicateCompiler.LastPartCount >= 2, "the predicate was not cut in parts");
            Assert.False(IlPredicateCompiler.LastPartsWereAChain);
            foreach (var (goal, template) in goals)
                Assert.Equal(All(oracle, goal, template), All(e, goal, template));
            return 0;
        });
    }

    // A body that binds a variable with a goal waiting on it, before a call:
    // the goal runs at a wake point of the part, and the clause goes on from
    // there.   name(kI, V, Y) :- V = I, far(I, I), Y = r(I).
    [Fact]
    public void AWakeInAPart_ComesBackToItsPart()
    {
        WithParts(true, () =>
        {
            const int clauses = 900;
            string src = Waking(clauses);
            var e = Promoting(src);
            var oracle = Interpreting(src);
            IlPredicateCompiler.LastPartCount = 0;
            var goals = WakingGoals(clauses);
            foreach (var (goal, template) in goals) All(e, goal, template);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(120_000), "promotion did not settle");

            Assert.True(e.IlPromotion.IsPromoted(Fid("woken", 3)));
            Assert.True(IlPredicateCompiler.LastPartCount >= 2, "the predicate was not cut in parts");
            foreach (var (goal, template) in goals)
                Assert.Equal(All(oracle, goal, template), All(e, goal, template));
            return 0;
        });
    }

    // The part a thread is emitting is that thread's own state. A bundle's
    // parts are emitted on the thread that writes the bundle, while the
    // workers compile other predicates: one of those, here, with this thread
    // as if in the middle of a part.   small(X, Y) :- far(X, 1), far(X, 1), Y = ok.
    [Fact]
    public void ThePartBeingEmitted_IsItsThreadsOwn()
    {
        var emitting = typeof(IlPredicateCompiler).GetField("_emitPartCursorBase",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.True(emitting is not null, "the compiler no longer keeps the part it emits in _emitPartCursorBase");
        bool regions = IlPredicateCompiler.RegionCompile;
        IlPredicateCompiler.RegionCompile = false;   // small/2 in a method of its own, with resume points
        emitting!.SetValue(null, 3 << 20);
        try
        {
            var e = Promoting(@"
:- public small/2.
len([], 0).
len([_|T], N) :- len(T, M), N is M + 1.
small(L, N) :- len(L, A), len(L, B), N is A + B.
");
            Assert.True(e.Query("small([a, b, c], N), N == 6.").Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            Assert.True(e.IlPromotion.IsPromoted(Fid("small", 2)));
            Assert.True(e.Query("small([a, b, c], N), N == 6.").Success,
                "compiled, small/2 lost its way back from a call");
            Assert.False(e.Query("small([a], 3).").Success);
        }
        finally
        {
            emitting.SetValue(null, 0);
            IlPredicateCompiler.RegionCompile = regions;
        }
    }

    private static string Waking(int clauses)
    {
        var text = new StringBuilder(":- use_module(library(coroutining)).\n:- public woken/3.\n")
            .Append("far(X, I) :- integer(X), ( X =:= I -> true ; X > 100000 -> fail ; X =:= I ).\n");
        for (int i = 0; i < clauses; i++)
            text.Append("woken(k").Append(i).Append(", V, Y) :- V = ").Append(i).Append(", far(")
                .Append(i).Append(", ").Append(i).Append("), Y = r(").Append(i).Append(").\n");
        return text.ToString();
    }

    private static (string Goal, string Template)[] WakingGoals(int clauses) => new[]
    {
        ($"(freeze(V, V > {clauses - 4}), woken(K, V, Y))", "K-Y"),
        ($"(freeze(V, V =:= {clauses / 2}), woken(k{clauses / 2}, V, Y))", "Y"),
        ("(freeze(V, V =:= 5), woken(k6, V, Y))", "Y"),
        ("(freeze(V, V < 2), woken(K, V, Y), Y \\== r(0), !)", "K-Y"),
        ($"(freeze(V, (V =:= 3 ; V =:= {clauses - 1})), woken(K, V, _))", "K-V"),
    };

    // ---- In a bundle: the parts are methods of the bundle's code ----

    public enum Shape { Table, Rules, ChainCut, ChainAll, Calling, Waking }

    /// <summary>How the bundle's code reaches the engine: bound when the
    /// predicate is hot, bound when the bundle loads, or alone, the bundle
    /// carrying no bytecode.</summary>
    public enum Route { WhenHot, AtLoad, NoBytecode }

    private static (string Name, int Arity, string Source, (string Goal, string Template)[] Goals) Case(Shape shape)
    {
        switch (shape)
        {
            case Shape.Table:
                return ("wide", 2, Grouped("wide", 20, 60), new[]
                {
                    ("wide(G, M)", "G-M"), ("wide(g7, M)", "M"), ("wide(G, m59)", "G"), ("wide(g3, nomember)", "x"),
                    ("wide(nogroup, M)", "M"), ("wide(f(x), M)", "M"),
                    ("(wide(G, m60), wide(G, M), M \\== m1, M \\== m2, !)", "G-M"),
                });
            case Shape.Rules:
                return ("walk", 3, Walk("walk", 900), new[]
                {
                    ("walk(k0, 0, R)", "R"), ("walk(k897, 10, R)", "R"), ("walk(nokey, 0, R)", "R"),
                    ("walk(K, 0, _)", "K"), ("(member(K, [k0, k450, k899]), walk(K, 0, R))", "K-R"),
                });
            case Shape.ChainCut:
            case Shape.ChainAll:
            {
                string name = shape == Shape.ChainCut ? "chaincut" : "chainall";
                return (name, 2, Chain(name, 400, shape == Shape.ChainCut), new[]
                {
                    ($"{name}(0, Y)", "Y"), ($"{name}(200, Y)", "Y"), ($"{name}(399, Y)", "Y"), ($"{name}(-1, Y)", "Y"),
                    ($"(member(X, [3, 398, 405]), {name}(X, Y))", "X-Y"), ($"({name}(399, Y), Y \\== none, !)", "Y"),
                });
            }
            case Shape.Calling:
                return ("calling", 3, Calling("calling", 900), new[]
                {
                    ("calling(k0, 0, Y)", "Y"), ("calling(k450, 450, Y)", "Y"), ("calling(k899, 899, Y)", "Y"),
                    ("calling(k7, 8, Y)", "Y"), ("calling(K, 898, Y)", "K-Y"), ("calling(K, 3, Y)", "K-Y"),
                    ("(member(X, [5, 895]), calling(K, X, Y))", "K-Y"),
                });
            default:
                return ("woken", 3, Waking(900), WakingGoals(900));
        }
    }

    // The cases of InABundle_ThePartsAreItsCode_AndAnswerTheSame that take seconds each.
    [Theory]
    [Trait("Category", "Slow")]
    [Trait("Area", "il")]
    [Trait("Area", "bundle")]
    [InlineData(Shape.Rules, Route.AtLoad)]
    public void InABundle_ThePartsAreItsCode_AndAnswerTheSame_Slow(Shape shape, Route route)
        => InABundle_ThePartsAreItsCode_AndAnswerTheSame(shape, route);

    [Theory]
    [InlineData(Shape.Table, Route.WhenHot)]
    [InlineData(Shape.Table, Route.AtLoad)]
    [InlineData(Shape.Table, Route.NoBytecode)]
    [InlineData(Shape.ChainCut, Route.AtLoad)]
    [InlineData(Shape.ChainAll, Route.AtLoad)]
    [InlineData(Shape.Rules, Route.WhenHot)]
    [InlineData(Shape.Calling, Route.WhenHot)]
    [InlineData(Shape.Calling, Route.AtLoad)]
    [InlineData(Shape.Calling, Route.NoBytecode)]
    [InlineData(Shape.Waking, Route.AtLoad)]
    public void InABundle_ThePartsAreItsCode_AndAnswerTheSame(Shape shape, Route route)
    {
        WithParts(true, () =>
        {
            var (name, arity, src, goals) = Case(shape);
            byte[] bytes = BundleWriter.ToBytes(new Bundle(new[] { new BundleEntry("bigparts", src) }),
                includeCompiledBytecode: route != Route.NoBytecode, includeCompiledIl: true,
                stripWam: route == Route.NoBytecode);
            var bundle = BundleReader.FromBytes(bytes);

            IlPersistedParts? parts = null;
            foreach (var entry in bundle.Entries)
                foreach (var pe in IlPersistedEntryCodec.Decode(entry.CompiledIlEntries ?? Array.Empty<byte>()))
                    if (pe.Name == name && pe.Arity == arity) parts = pe.Parts;
            Assert.True(parts is { Methods.Length: >= 2 }, $"{name}/{arity} is not in parts in the bundle");
            bool chain = shape is Shape.ChainCut or Shape.ChainAll;
            Assert.Equal(chain, parts!.Graph is null);

            var e = new PrologEngine();
            // When hot: at its first call, whatever its code costs.
            e.IlPromotion.PersistedThreshold = route == Route.WhenHot ? 1 : 0;
            e.IlPromotion.PersistedCallsPerByte = 0;
            e.LoadBundle(bundle);
            if (shape == Shape.Waking) Assert.True(e.Query("use_module(library(coroutining)).").Success);
            foreach (var (goal, template) in goals) All(e, goal, template);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(120_000), "promotion did not settle");
            Assert.True(e.IlPromotion.IsPromoted(Fid(name, arity)), $"{name}/{arity} does not run its compiled code");

            var oracle = Interpreting(src);
            foreach (var (goal, template) in goals)
                Assert.Equal(All(oracle, goal, template), All(e, goal, template));
            return 0;
        });
    }

    // A bundle written from sources names the helpers of its clauses as its
    // build numbered them, and the load derives the module again under other
    // numbers: after a consult the program has the bundle's helpers only as
    // the code the bundle offers, which its compiled callers still name.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InABundle_CodeTakenWhenHot_CallsItsHelpersAfterAConsult(bool parts)
    {
        WithParts(parts, () =>
        {
            var (_, _, src, goals) = Case(Shape.Calling);
            byte[] bytes = BundleWriter.ToBytes(new Bundle(new[] { new BundleEntry("bigparts", src) }),
                includeCompiledBytecode: true, includeCompiledIl: true);
            var e = new PrologEngine();
            e.IlPromotion.PersistedThreshold = 1;
            e.IlPromotion.PersistedCallsPerByte = 0;
            e.LoadBundle(BundleReader.FromBytes(bytes));
            var oracle = Interpreting(src);
            int n = 0;
            foreach (var (goal, template) in goals)
            {
                n++;
                e.ConsultString($"asks{n}(T) :- findall({template}, {goal}, L), term_to_atom(L, T).\n");
                var r = e.Query($"asks{n}(T).");
                Assert.True(r.Success, goal);
                Assert.Equal(All(oracle, goal, template), r["T"]!.ToString());
            }
            Assert.True(n >= 3);
            return 0;
        });
    }

    // Guards the test above: with the parts off the bundle holds the
    // predicate in one method, or as bytecode.
    [Fact]
    public void InABundle_WithThePartsOff_ThereAreNone()
    {
        WithParts(false, () =>
        {
            foreach (var shape in new[] { Shape.Table, Shape.Rules })
            {
                var (name, arity, src, _) = Case(shape);
                byte[] bytes = BundleWriter.ToBytes(new Bundle(new[] { new BundleEntry("bigparts", src) }),
                    includeCompiledBytecode: true, includeCompiledIl: true);
                foreach (var entry in BundleReader.FromBytes(bytes).Entries)
                    foreach (var pe in IlPersistedEntryCodec.Decode(entry.CompiledIlEntries ?? Array.Empty<byte>()))
                        Assert.False(pe.Name == name && pe.Arity == arity && pe.Parts is not null);
            }
            return 0;
        });
    }
}
