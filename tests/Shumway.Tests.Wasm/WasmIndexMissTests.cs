using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-007, amendment: an index sends a call whose key no clause
/// has to a <c>fail</c> instruction, where no clause has a variable at that
/// argument. In a module that instruction is a place of its own that fails.
///
/// <para>Tier-0 is the oracle: a key that is absent, an argument of a kind
/// no clause has, an argument not bound yet, and the same with a clause that
/// has a variable there.</para></summary>
public sealed class WasmIndexMissTests(ITestOutputHelper o)
{
    private const string Corpus = """
        :- public t/1.
        :- public n/1.
        :- public s/1.
        :- public k/1.
        :- public w/2.
        :- public m/2.
        :- public v/1.
        t(a). t(b). t(c).
        n(1). n(2). n(3).
        s(f(1)). s(g(2)). s(h(3)).
        k(a). k(1). k(b). k(2).
        w(a, 1). w(b, 2). w(c, 3).
        m(a, 1). m(_, 2). m(b, 3).
        v(a). v(b). v(_).
        """;

    public static TheoryData<string> Goals() => new()
    {
        // a key no clause has
        "t(z).", "n(9).", "s(z(1)).", "s(f(1, 2)).", "k(z).", "k(9).",
        "w(z, _).", "w(_, 9).", "w(a, 9).",
        // an argument of a kind no clause has
        "t(1).", "t(1.5).", "t(f(x)).", "t([x]).", "n(a).", "n(1.0).", "n([1]).",
        "s(f).", "s(1).", "s([f(1)]).", "w(_, a).", "w(_, f(1)).",
        // what is there
        "t(b).", "n(2).", "s(g(X)), X == 2.", "k(1).", "k(b).", "w(b, X), X == 2.", "w(X, 3), X == c.",
        "findall(X, t(X), [a, b, c]).",
        "findall(X, k(X), [a, 1, b, 2]).",
        "findall(X-Y, w(X, Y), [a-1, b-2, c-3]).",
        // a clause with a variable there
        "findall(x, v(z), [x]).", "findall(x, v(1.5), [x]).", "findall(x, v(a), [x, x]).",
        "m(z, X), X == 2.", "findall(X, m(a, X), [1, 2]).", "m(z, 1).", "m(a, 9).", "m(_, a).",
        // a miss, then a hit, in one query
        "findall(X, (member(X, [z, a, 1, b, f(x)]), t(X)), [a, b]).",
    };

    private static PrologEngine Tier0()
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Corpus);
        return e;
    }

    private static (PrologEngine Engine, List<WasmGroupMember> Members) Tiered()
    {
        var engine = new PrologEngine();
        var store = engine.IlPromotion;
        store.Threshold = 0;
        var world = new DesktopWasmWorld();
        var env = new EngineWasmCompileEnv();
        var members = new List<WasmGroupMember>();

        void Install() => TieredEngine.Install(world, members, env);

        store.Wasm = new WasmPromotionStore(store)
        {
            Threshold = 1,
            Promoter = (pred, linkedBase) =>
            {
                var m = new WasmGroupMember(pred, linkedBase,
                    store.FloatPoolProvider?.Invoke(pred.FunctorId));
                members.Add(m);
                try
                {
                    Install();
                    return new WasmTierDelegate(pred.FunctorId, world).Invoke;
                }
                catch (WasmCompileException)
                {
                    members.Remove(m);
                    if (members.Count > 0) Install();
                    return null;
                }
            },
        };
        engine.ConsultString(Corpus);
        return (engine, members);
    }

    private static string Run(PrologEngine e, string goal)
    {
        try
        {
            var r = e.Query(goal);
            if (!r.Success) return "fail";
            var parts = new List<string>();
            foreach (var (name, value) in r.Bindings) parts.Add($"{name}={value}");
            parts.Sort(System.StringComparer.Ordinal);
            return "true " + string.Join(",", parts);
        }
        catch (System.Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; }
    }

    [Theory]
    [MemberData(nameof(Goals))]
    public void Tier0AndWasmAgree(string goal)
    {
        var t0 = Tier0();
        var (w, members) = Tiered();
        _ = Run(w, goal);                       // warm: promote what it calls
        string a = Run(t0, goal);
        string b = Run(w, goal);
        o.WriteLine($"{goal}\n  tier0: {a}\n  wasm : {b}");
        Assert.Equal(a, b);
        Assert.DoesNotContain("Exception", a);
        Assert.NotEmpty(members);
    }

    /// <summary>Anti-vacuity: the predicates with a <c>fail</c> in their index
    /// are compiled, not refused and left to the interpreter.</summary>
    [Fact]
    public void ThePredicatesWithAFailAreWhatGotCompiled()
    {
        var e = new PrologEngine();
        e.ConsultString(Corpus);
        e.Query("true.");
        var env = new EngineWasmCompileEnv();
        int withFail = 0;
        foreach (var (addr, pred) in WasmPromotionStore.StaticPredicatesOf(e))
        {
            var (aid, arity) = FunctorTable.Lookup(pred.FunctorId);
            string? name = AtomTable.GetById(aid)?.Name;
            if (name is null || name.Length != 1 || !"tnskwmv".Contains(name[0])) continue;
            bool hasFail = false;
            for (int pc = 0; pc < pred.Bytecode.Length;)
            {
                if ((Opcode)pred.Bytecode[pc] == Opcode.Fail) hasFail = true;
                int size = (Opcode)pred.Bytecode[pc] == Opcode.Meta ? 6 : OpcodeTable.Get(pred.Bytecode[pc]).Size;
                if (size <= 0) break;
                pc += size;
            }
            WasmPredicateCompiler.CompileGroup(new[] { new WasmGroupMember(pred, addr, null) }, env);
            o.WriteLine($"{name}/{arity}: compiled, fail: {hasFail}");
            if (hasFail) withFail++;
        }
        // Every predicate of the corpus but v/1, which has a variable clause.
        Assert.Equal(6, withFail);
    }
}
