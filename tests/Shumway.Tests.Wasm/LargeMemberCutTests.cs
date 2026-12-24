using System.Text;
using Shumway.Compiler.Wasm;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Wasm;

/// <summary>A predicate of many clauses is cut into several functions, at the
/// entries of its clauses and of its index. One function holding it is one a
/// browser compiles for minutes and never optimizes; and past 20,000
/// instructions the tier refused it, so every call of it left the module.
/// The limit is lowered here: a predicate of the real size takes seconds to
/// compile.</summary>
public sealed class LargeMemberCutTests(ITestOutputHelper o) : IDisposable
{
    private readonly int _cut = WasmPredicateCompiler.MemberCutInstructions;

    public void Dispose() => WasmPredicateCompiler.MemberCutInstructions = _cut;

    // The module's function section holds run, the partitions and eleven
    // shared functions (PartitionBudgetTests).
    private static int PartitionsOf(byte[] module)
    {
        int at = 8;
        while (at < module.Length)
        {
            int id = module[at++];
            long size = ReadLeb(module, ref at);
            if (id == 3)
            {
                int p = at;
                return (int)ReadLeb(module, ref p) - 13;
            }
            at += (int)size;
        }
        throw new Xunit.Sdk.XunitException("no function section");
    }

    private static long ReadLeb(byte[] b, ref int at)
    {
        long v = 0; int shift = 0;
        while (true)
        {
            byte x = b[at++];
            v |= (long)(x & 0x7F) << shift;
            if ((x & 0x80) == 0) return v;
            shift += 7;
        }
    }

    // A table by key, one of groups, rules behind a guard and rules with no
    // index: the shapes a large predicate takes.
    private static string Corpus(int n)
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= n; i++) sb.Append($"t(k{i}, v{i}).\n");
        for (int g = 1; g <= n / 20; g++)
            for (int m = 1; m <= 20; m++) sb.Append($"g(g{g}, m{m}).\n");
        for (int i = 1; i <= n / 4; i++) sb.Append($"r(X, Y) :- X == k{i}, !, Y = r({i}).\n");
        sb.Append("r(_, none).\n");
        sb.Append("near(X, I) :- X =:= I.\n");
        for (int i = 1; i <= n / 4; i++) sb.Append($"c(X, Y) :- near(X, {i}), Y = c({i}).\n");
        sb.Append("c(_, last).\n");
        return sb.ToString();
    }

    private static readonly string[] Goals =
    {
        "t(k1, V), R = V.",
        "t(k200, V), R = V.",
        "t(k400, V), R = V.",
        "( t(nokey, _) -> R = yes ; R = no ).",
        "findall(K-V, t(K, V), L), length(L, N), L = [F|_], R = N-F.",
        "findall(K, t(K, v399), R).",
        "g(g7, m13), R = yes.",
        "findall(M, g(g20, M), L), length(L, R).",
        "findall(G, g(G, m20), L), length(L, R).",
        "( g(g3, nomember) -> R = yes ; R = no ).",
        "r(k1, R).",
        "r(k100, R).",
        "r(zz, R).",
        "findall(Y, r(k50, Y), R).",
        "c(1, R).",
        "findall(Y, c(100, Y), R).",
        "findall(Y, c(1000, Y), R).",
    };

    private static List<string> Answers(PrologEngine e)
    {
        var answers = new List<string>();
        foreach (string goal in Goals)
        {
            var r = e.Query(goal);
            answers.Add(r.Success ? $"{r.Bindings["R"]}" : "false");
        }
        return answers;
    }

    private static WasmGroupMember MemberOf(PrologEngine engine, string name)
    {
        foreach (var (addr, pred) in WasmPromotionStore.StaticPredicatesOf(engine))
        {
            var (atom, _) = Shumway.Core.FunctorTable.Lookup(pred.FunctorId);
            if ((Shumway.Core.AtomTable.GetById(atom)?.Name ?? "").EndsWith(name))
                return new WasmGroupMember(pred, addr, null);
        }
        throw new Xunit.Sdk.XunitException($"no predicate {name}");
    }

    [Fact]
    public void AMemberPastTheLimit_IsSeveralFunctions_AndOneUnderItIsOne()
    {
        var engine = new PrologEngine();
        engine.ConsultString(Corpus(400));
        engine.Query("true.");
        var env = new EngineWasmCompileEnv();
        foreach (string name in new[] { "t", "g", "r", "c" })
        {
            var member = MemberOf(engine, name);
            WasmPredicateCompiler.MemberCutInstructions = 300;
            int cut = PartitionsOf(WasmPredicateCompiler.CompileGroup(new[] { member }, env, cps: false).Module);
            // Guards the above: with the limit out of reach the same member
            // is one function.
            WasmPredicateCompiler.MemberCutInstructions = int.MaxValue;
            int whole = PartitionsOf(WasmPredicateCompiler.CompileGroup(new[] { member }, env, cps: false).Module);
            o.WriteLine($"{name}: {cut} functions cut, {whole} whole");
            Assert.True(cut >= 3, $"{name} is {cut} function(s) past the limit");
            Assert.Equal(1, whole);
        }
    }

    [Fact]
    public void ASmallMember_IsNotCut()
    {
        var engine = new PrologEngine();
        engine.ConsultString(Corpus(40));
        engine.Query("true.");
        var env = new EngineWasmCompileEnv();
        foreach (string name in new[] { "t", "g", "r", "c" })
            Assert.Equal(1, PartitionsOf(
                WasmPredicateCompiler.CompileGroup(new[] { MemberOf(engine, name) }, env, cps: false).Module));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(0)]
    [Trait("Category", "Slow")]
    [Trait("Area", "wasm")]
    public void CutInFunctions_ItAnswersAsTheInterpreterDoes(int limit)
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus(400));
        var expected = Answers(plain);

        WasmPredicateCompiler.MemberCutInstructions = limit;
        var (tiered, members) = TieredEngine.Build(Corpus(400));
        Answers(tiered);   // promotes
        Assert.True(members.Count >= 4, $"only {members.Count} predicates compiled");
        var actual = Answers(tiered);
        for (int i = 0; i < Goals.Length; i++)
            Assert.True(expected[i] == actual[i], $"{Goals[i]}: {actual[i]}, the interpreter {expected[i]}");
    }

    [Fact]
    public void AMemberOfMoreThanTwentyThousandInstructions_IsCompiled()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= 7000; i++) sb.Append($"big(b{i}, v{i}).\n");
        var engine = new PrologEngine();
        engine.ConsultString(sb.ToString());
        engine.Query("true.");
        var member = MemberOf(engine, "big");
        var compiled = WasmPredicateCompiler.CompileGroup(new[] { member }, new EngineWasmCompileEnv(), cps: false);
        int functions = PartitionsOf(compiled.Module);
        o.WriteLine($"big/2: {functions} functions, {compiled.Module.Length} bytes");
        Assert.True(functions >= 20, $"big/2 is {functions} function(s)");
        Assert.Null(WasmPredicateCompiler.RefusalBeforeEmit(member, new EngineWasmCompileEnv()));
    }

    [Fact]
    [Trait("Category", "Slow")]
    [Trait("Area", "wasm")]
    public void ALargeTable_RunsInTheModule()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= 7000; i++) sb.Append($"big(b{i}, v{i}).\n");
        sb.Append("hit(0) :- !.\nhit(N) :- big(b3500, _), big(b7000, V), V == v7000, M is N - 1, hit(M).\n");
        var (tiered, members) = TieredEngine.Build(sb.ToString());
        Assert.True(tiered.Query("hit(3).").Success);
        Assert.Contains(members, m => Name(m).EndsWith("big"));
        WasmTierDelegate.ResetDiag();
        Assert.True(tiered.Query("hit(50).").Success);
        // The table is in the module: a call of it does not leave for the
        // interpreter.
        Assert.Equal(0, WasmTierDelegate.DiagDeopts);
        Assert.True(tiered.Query("findall(K, big(K, _), L), length(L, 7000).").Success);
    }

    private static string Name(WasmGroupMember m)
    {
        var (atom, _) = Shumway.Core.FunctorTable.Lookup(m.Predicate.FunctorId);
        return Shumway.Core.AtomTable.GetById(atom)?.Name ?? "";
    }
}
