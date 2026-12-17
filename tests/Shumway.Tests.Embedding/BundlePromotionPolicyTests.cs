using System.Collections.Generic;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-061: what a bundle's compiled code must earn before the
/// compile worker takes it. The first bytes of IL are free past the call
/// threshold, so a small program runs compiled at once; past them a predicate
/// needs calls in proportion to its IL, so a large program does not pay for
/// code it barely runs.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class BundlePromotionPolicyTests : IDisposable
{
    private readonly int _savedThreshold = IlPromotionStore.DefaultPersistedThreshold;

    // The suite binds a bundle's code at load; here it waits.
    public BundlePromotionPolicyTests() => IlPromotionStore.DefaultPersistedThreshold = 32;

    public void Dispose() => IlPromotionStore.DefaultPersistedThreshold = _savedThreshold;

    // climb/2 is called 2000 times a query, once_/2 and top/1 once. Its
    // recursive call is not its last: a compiled predicate's own last call
    // is a jump, which nothing counts.
    private const string Program = """
        climb(0, 0) :- !.
        climb(N, S) :- M is N - 1, climb(M, T), S is T + 1.
        once_(X, Y) :- Y is X + 1.
        top(R) :- climb(1999, _), once_(1, R).
        """;

    private static byte[] Bundle(bool stripWam) =>
        ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(Program, "m", ShmoBuildMode.Release) },
            EntryPoints = new PredicateRef[] { new("climb", 2), new("once_", 2), new("top", 1) },
            StripSource = true,
            BakePrelude = true,
            IncludeCompiledIl = true,
            StripWam = stripWam,
        }).Bytes!;

    private static int Fid(string n, int a) => FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a);

    private static void Run(PrologEngine e, int queries)
    {
        for (int i = 0; i < queries; i++) Assert.Equal("2", $"{e.Query("top(R).")["R"]}");
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        // The code that drained in installs at the next dispatch.
        Assert.Equal("2", $"{e.Query("top(R).")["R"]}");
    }

    [Fact]
    public void TheDefaults_AreThirtyTwoCalls_SixtyFourThousandFreeBytes_FourCallsPerByte_FourClausesPerCall()
    {
        Assert.Equal((32, 64_000, 4, 4), IlPromotionStore.ReadPersistedDefaults(null));
        Assert.Equal((1000, 0, 0, 4), IlPromotionStore.ReadPersistedDefaults("1000,0,0"));
        Assert.Equal((0, 64_000, 4, 4), IlPromotionStore.ReadPersistedDefaults("0"));
        Assert.Equal((32, 64_000, 7, 4), IlPromotionStore.ReadPersistedDefaults("x,,7"));
        Assert.Equal((32, 64_000, 4, 0), IlPromotionStore.ReadPersistedDefaults(",,,0"));
        // An engine of a host that sets nothing waits for the threshold: the
        // value this suite's initializer found before it replaced it.
        if (Environment.GetEnvironmentVariable("SHUMWAY_IL_BUNDLE_PROMOTE") is null)
            Assert.Equal(32, BundleCodeAtLoad.ProductDefault);
        var e = new PrologEngine();
        Assert.Equal(32, e.IlPromotion.PersistedThreshold);   // this class's default
        Assert.Equal(64_000, e.IlPromotion.PersistedFreeBytes);
        Assert.Equal(4, e.IlPromotion.PersistedCallsPerByte);
        Assert.Equal(4, e.IlPromotion.PersistedClausesPerCall);
    }

    [Fact]
    public void AtThresholdZero_TheCodeIsBoundAtLoad()
    {
        IlPromotionStore.DefaultPersistedThreshold = 0;
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(Bundle(stripWam: false)));
        Assert.True(e.IlPromotion.IsPromoted(Fid("top", 1)), "top/1 not bound at load");
        Assert.False(e.IlPromotion.HasOffer(Fid("top", 1)), "top/1 offered though bound");
        Assert.Equal("2", $"{e.Query("top(R).")["R"]}");
    }

    [Fact]
    public void WithinTheFreeBytes_APredicateIsTakenAtTheThreshold()
    {
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(Bundle(stripWam: false)));
        e.IlPromotion.PersistedThreshold = 6;
        e.IlPromotion.PersistedFreeBytes = 1_000_000;
        e.IlPromotion.PersistedCallsPerByte = 1_000_000;
        Run(e, 3);
        // Four calls: below the threshold whatever the free bytes.
        Assert.False(e.IlPromotion.IsPromoted(Fid("top", 1)), "top/1 taken below the threshold");
        Assert.True(e.IlPromotion.IsPromoted(Fid("climb", 2)), "climb/2 not taken");
        Run(e, 3);
        Assert.True(e.IlPromotion.IsPromoted(Fid("top", 1)), "top/1 not taken at the threshold");
        Assert.True(e.IlPromotion.IsPromoted(Fid("once_", 2)), "once_/2 not taken at the threshold");
    }

    [Fact]
    public void PastTheFreeBytes_APredicateEarnsItsCodeByItsCalls()
    {
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(Bundle(stripWam: false)));
        e.IlPromotion.PersistedThreshold = 4;
        e.IlPromotion.PersistedFreeBytes = 0;
        e.IlPromotion.PersistedCallsPerByte = 1;
        Run(e, 20);
        // ANTI-VACUITY: 40000 calls of climb/2 pay for the IL of its methods.
        Assert.True(e.IlPromotion.IsPromoted(Fid("climb", 2)), "climb/2 not taken");
        // Twenty-odd calls pay for no predicate's IL at a call a byte.
        Assert.False(e.IlPromotion.IsPromoted(Fid("top", 1)), "top/1 taken before it earned its code");
        Assert.False(e.IlPromotion.IsPromoted(Fid("once_", 2)), "once_/2 taken before it earned its code");
        Assert.True(e.IlPromotion.HasOffer(Fid("top", 1)), "top/1 lost its offer");

        e.IlPromotion.PersistedCallsPerByte = 0;
        Run(e, 1);
        Assert.True(e.IlPromotion.IsPromoted(Fid("top", 1)), "top/1 not taken once it costs nothing");
    }

    // rules/2 has no index: its bytecode tries its forty clauses in order.
    // facts/2 has one, and a call tries one clause. guarded/2 has an index on
    // its second argument that tells one clause from the other forty: a call
    // tries forty of them at least. grouped/2 has groups of twenty and an
    // index inside each: a call that names the member tries one.
    private static string Weighed()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 1; i <= 40; i++) sb.Append($"rules(X, Y) :- X == k{i}, !, Y = {i}.\n");
        for (int i = 1; i <= 40; i++) sb.Append($"facts(k{i}, {i}).\n");
        for (int i = 1; i <= 40; i++) sb.Append($"guarded(X, Y) :- X == k{i}, !, Y = r({i}).\n");
        sb.Append("guarded(_, none).\n");
        for (int g = 1; g <= 2; g++)
            for (int m = 1; m <= 20; m++) sb.Append($"grouped(g{g}, m{m}).\n");
        sb.Append("many_r(0) :- !.\nmany_r(N) :- rules(k30, _), M is N - 1, many_r(M).\n");
        sb.Append("many_f(0) :- !.\nmany_f(N) :- facts(k30, _), M is N - 1, many_f(M).\n");
        return sb.ToString();
    }

    private static (PrologEngine Engine, int RulesCost, int FactsCost) WeighedEngine(int clausesPerCall)
    {
        var bundle = BundleReader.FromBytes(ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(Weighed(), "m", ShmoBuildMode.Release) },
            EntryPoints = new PredicateRef[]
            {
                new("rules", 2), new("facts", 2), new("guarded", 2), new("grouped", 2),
                new("many_r", 1), new("many_f", 1),
            },
            StripSource = true,
            BakePrelude = true,
            IncludeCompiledIl = true,
        }).Bytes!);
        int rulesCost = 0, factsCost = 0;
        foreach (var entry in bundle.Entries)
            foreach (var pe in Shumway.Compiler.Il.IlPersistedEntryCodec.Decode(
                         entry.CompiledIlEntries ?? Array.Empty<byte>()))
            {
                if (pe.Name == "rules" && pe.Arity == 2)
                {
                    Assert.Equal(40, pe.Tries);
                    rulesCost = pe.Cost;
                }
                if (pe.Name == "facts" && pe.Arity == 2)
                {
                    Assert.Equal(1, pe.Tries);
                    factsCost = pe.Cost;
                }
                if (pe.Name == "guarded" && pe.Arity == 2) Assert.Equal(40, pe.Tries);
                if (pe.Name == "grouped" && pe.Arity == 2) Assert.Equal(1, pe.Tries);
            }
        Assert.True(rulesCost > 0 && factsCost > 0, "the bundle has no code for rules/2 or facts/2");
        var e = PrologEngine.FromBundle(bundle);
        e.IlPromotion.PersistedThreshold = 4;
        e.IlPromotion.PersistedFreeBytes = 0;
        e.IlPromotion.PersistedCallsPerByte = 1;
        e.IlPromotion.PersistedClausesPerCall = clausesPerCall;
        return (e, rulesCost, factsCost);
    }

    private static void Calls(PrologEngine e, string loop, int calls)
    {
        Assert.True(e.Query($"{loop}({calls}).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.Query($"{loop}(1).").Success);
    }

    [Fact]
    public void ACallOfAPredicateWithNoIndex_CountsByTheClausesItTries()
    {
        var (e, rulesCost, factsCost) = WeighedEngine(clausesPerCall: 4);
        // Forty clauses a call against four: each call counts as ten.
        int calls = rulesCost / 10 + 50;
        Assert.True(calls < rulesCost / 2 && calls < factsCost / 2,
            $"{calls} calls pay for the code outright (rules {rulesCost}, facts {factsCost})");
        Calls(e, "many_r", calls);
        Assert.True(e.IlPromotion.IsPromoted(Fid("rules", 2)), "rules/2 not taken after a tenth of its bytes in calls");
        Calls(e, "many_f", calls);
        Assert.False(e.IlPromotion.IsPromoted(Fid("facts", 2)), "facts/2 taken before it earned its code");
        Assert.True(e.IlPromotion.HasOffer(Fid("facts", 2)), "facts/2 lost its offer");

        // Guards the above: with every call counted as one, the same calls
        // pay for neither.
        var (plain, _, _) = WeighedEngine(clausesPerCall: 0);
        Calls(plain, "many_r", calls);
        Assert.False(plain.IlPromotion.IsPromoted(Fid("rules", 2)), "rules/2 taken with every call counted as one");
        Assert.True(plain.IlPromotion.HasOffer(Fid("rules", 2)), "rules/2 lost its offer");
    }

    [Fact]
    public void APredicateOfFewClauses_CountsEveryCallAsOne()
    {
        // climb/2 has two clauses and no index: under four clauses a call,
        // its calls count as before.
        foreach (int clausesPerCall in new[] { 4, 0 })
        {
            var e = PrologEngine.FromBundle(BundleReader.FromBytes(Bundle(stripWam: false)));
            e.IlPromotion.PersistedThreshold = 4;
            e.IlPromotion.PersistedFreeBytes = 0;
            e.IlPromotion.PersistedCallsPerByte = 1_000;
            e.IlPromotion.PersistedClausesPerCall = clausesPerCall;
            Run(e, 5);
            Assert.False(e.IlPromotion.IsPromoted(Fid("climb", 2)), "climb/2 taken before it earned its code");
            Assert.True(e.IlPromotion.HasOffer(Fid("climb", 2)), "climb/2 lost its offer");
        }
    }

    private static long Allocated(PrologEngine e, string goal)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(e.Query(goal).Success, goal);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public void APredicateThatWaits_IsCountedWithoutAllocating()
    {
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(Bundle(stripWam: false)));
        e.IlPromotion.PersistedThreshold = 4;
        e.IlPromotion.PersistedFreeBytes = 0;
        e.IlPromotion.PersistedCallsPerByte = 1_000_000;
        // The engine's own areas reach their size first.
        for (int i = 0; i < 3; i++)
        {
            Allocated(e, "climb(1999, _).");
            Allocated(e, "climb(199, _).");
        }
        long few = Allocated(e, "climb(199, _).");
        long many = Allocated(e, "climb(1999, _).");
        // ANTI-VACUITY: climb/2 still waits, so each of its calls was counted.
        Assert.True(e.IlPromotion.HasOffer(Fid("climb", 2)), "climb/2 has no offer");
        Assert.False(e.IlPromotion.IsPromoted(Fid("climb", 2)), "climb/2 was taken");
        // 1800 more counts. A closure per count is 40 bytes each.
        Assert.True(many - few < 1800 * 8, $"1800 counts allocated {many - few} bytes");
    }

    [Fact]
    [Trait("Category", "Slow")]
    [Trait("Area", "bundle")]
    [Trait("Area", "il")]
    public void AStrippedBundlesContinuationMethods_AreEarnedTheSameWay()
    {
        bool saved = Shumway.Compiler.Il.IlPredicateCompiler.CpsMode;
        byte[] bytes;
        try
        {
            Shumway.Compiler.Il.IlPredicateCompiler.CpsMode = true;
            bytes = Bundle(stripWam: true);
        }
        finally { Shumway.Compiler.Il.IlPredicateCompiler.CpsMode = saved; }
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(bytes));
        e.IlPromotion.PersistedThreshold = 4;
        e.IlPromotion.PersistedFreeBytes = 0;
        e.IlPromotion.PersistedCallsPerByte = 1;
        Run(e, 20);
        // The delegates are bound at load; the continuation methods wait.
        Assert.True(e.IlPromotion.IsPromoted(Fid("top", 1)), "top/1 not bound at load");
        Assert.NotNull(e.IlPromotion.TryGetCps(Fid("climb", 2)));
        Assert.Null(e.IlPromotion.TryGetCps(Fid("top", 1)));
    }

    // A bundle written from sources consults each one under its entry's name
    // when it loads, so a private predicate is m$near/2 there. Code compiled
    // for user$near/2 found no such predicate once its caller ran compiled.
    [Fact]
    public void ABundleWrittenFromSources_NamesAPrivatePredicateAsTheLoadDoes()
    {
        const string src = @"
:- public calling/3.
near(X, I) :- integer(X), X =:= I.
calling(k1, X, Y) :- near(X, 1), Y = r(1).
calling(k2, X, Y) :- near(X, 2), Y = r(2).
calling(k3, X, Y) :- near(X, 3), Y = r(3).
";
        var bundle = BundleReader.FromBytes(BundleWriter.ToBytes(
            new Bundle(new[] { new BundleEntry("m", src) }),
            includeCompiledBytecode: true, includeCompiledIl: true));
        var names = new List<string>();
        foreach (var entry in bundle.Entries)
            foreach (var pe in Shumway.Compiler.Il.IlPersistedEntryCodec.Decode(
                         entry.CompiledIlEntries ?? Array.Empty<byte>()))
                names.Add($"{pe.Name}/{pe.Arity}");
        Assert.Contains("m$near/2", names);
        Assert.DoesNotContain("user$near/2", names);

        var e = new PrologEngine();
        e.IlPromotion.PersistedThreshold = 1;
        e.IlPromotion.PersistedCallsPerByte = 0;
        e.LoadBundle(bundle);
        // The first query runs the bytecode and asks for the code; the
        // later ones run calling/3 compiled, and it calls near/2.
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal("r(2)", $"{e.Query("calling(k2, 2, Y).")["Y"]}");
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        }
        Assert.True(e.IlPromotion.IsPromoted(Fid("calling", 3)), "calling/3 does not run its compiled code");
        Assert.True(e.IlPromotion.IsPromoted(Fid("m$near", 2)), "near/2 does not run its compiled code");
    }
}
