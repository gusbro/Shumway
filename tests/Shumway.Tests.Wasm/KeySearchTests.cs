using System.Text;
using Shumway.Compiler.Wasm;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Wasm;

/// <summary>A switch of many keys is searched by halving them: compared in
/// turn, a call of the last of 2,000 keys paid for all of them, and one of a
/// key no clause has paid the same. The keys are ordered by their cells, so
/// the order is baked only where the cells are the ones the module runs
/// with; a module baked for another process keeps the comparisons in
/// turn.</summary>
public sealed class KeySearchTests(ITestOutputHelper o) : IDisposable
{
    private readonly int _limit = WasmPredicateCompiler.KeyScanLimit;

    public void Dispose() => WasmPredicateCompiler.KeyScanLimit = _limit;

    private const int Keys = 60;

    // Keys of each kind an index has: atoms, integers (negative ones too),
    // functors, and an atom, an integer and a functor inside the first
    // argument. dup/2 has two clauses a key.
    private static string Corpus()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= Keys; i++) sb.Append($"at(k{i}, {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"in({i * 37 - 1000}, {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"st(f{i}(_), {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"sa([k{i}|_], {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"si([{i * 11}|_], {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"ss([g{i}(_)|_], {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"dup(k{i}, {i}).\ndup(k{i}, {-i}).\n");
        sb.Append("num(N) :- between(1, " + Keys + ", N).\n");
        sb.Append("key(P, N, K) :- number_codes(N, Cs), atom_codes(A, Cs), atom_concat(P, A, K).\n");
        return sb.ToString();
    }

    private static readonly string[] Goals =
    {
        "findall(N-V, (num(N), key(k, N, K), at(K, V)), R).",
        "findall(N-V, (num(N), I is N * 37 - 1000, in(I, V)), R).",
        "findall(N-V, (num(N), key(f, N, F), T =.. [F, x], st(T, V)), R).",
        "findall(N-V, (num(N), key(k, N, K), sa([K, y], V)), R).",
        "findall(N-V, (num(N), I is N * 11, si([I, y], V)), R).",
        "findall(N-V, (num(N), key(g, N, G), T =.. [G, x], ss([T], V)), R).",
        "findall(N-Vs, (num(N), key(k, N, K), findall(V, dup(K, V), Vs)), R).",
        // A key no clause has, of the kind of the keys and of another.
        "findall(X, (member(X, [nokey, k0, k61, 7, f(x), [a], \"s\", 1.5]), at(X, _)), R).",
        "findall(X, (member(X, [-1001, -962, 1221, 0, 5000000000, a, f(x)]), in(X, _)), R).",
        "findall(X, (member(X, [f0(x), f61(x), f1(x, y), g1(x), a, 3]), st(X, _)), R).",
        "findall(X, (member(X, [[nokey], [3], [f(x)], [], a]), sa(X, _)), R).",
        "findall(X, (member(X, [[5], [661], [a], [f(x)]]), si(X, _)), R).",
        "findall(X, (member(X, [[g0(x)], [h(x)], [a], [3]]), ss(X, _)), R).",
        // Not bound yet: every clause.
        "findall(V, at(_, V), L), length(L, R).",
        "findall(V, in(_, V), L), msort(L, S), S = [F|_], length(L, N), R = N-F.",
        "findall(V, st(_, V), L), length(L, R).",
        "findall(V, sa([_|_], V), L), length(L, R).",
        "findall(V, dup(_, V), L), length(L, R).",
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

    // Tables whose every key is an atom or a functor, and one of integers.
    private static string ShapeCorpus()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= Keys; i++) sb.Append($"ba(k{i}, v{i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"bs(f{i}(_), v{i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"bi({i * 37 - 1000}, v{i}).\n");
        return sb.ToString();
    }

    private static List<WasmGroupMember> Tables(PrologEngine engine, params string[] names)
    {
        var members = new List<WasmGroupMember>();
        foreach (var (addr, pred) in WasmPromotionStore.StaticPredicatesOf(engine))
        {
            var (atom, _) = Shumway.Core.FunctorTable.Lookup(pred.FunctorId);
            string name = Shumway.Core.AtomTable.GetById(atom)?.Name ?? "";
            int dollar = name.LastIndexOf('$');
            if (dollar >= 0) name = name[(dollar + 1)..];
            if (Array.IndexOf(names, name) >= 0) members.Add(new WasmGroupMember(pred, addr, null));
        }
        Assert.Equal(names.Length, members.Count);
        return members;
    }

    [Theory]
    [InlineData(8)]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void SearchedByHalving_ItAnswersAsTheInterpreterDoes(int scanLimit)
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus());
        var expected = Answers(plain);
        // ANTI-VACUITY: the goals do find the keys.
        Assert.Contains($"-({Keys}, {Keys})", expected[0]);

        WasmPredicateCompiler.KeyScanLimit = scanLimit;
        var (tiered, members) = TieredEngine.Build(Corpus());
        Answers(tiered);   // promotes
        Assert.True(members.Count >= 7, $"only {members.Count} predicates compiled");
        var actual = Answers(tiered);
        for (int i = 0; i < Goals.Length; i++)
            Assert.True(expected[i] == actual[i], $"{Goals[i]}: {actual[i]}, the interpreter {expected[i]}");
    }

    [Fact]
    public void TheKeysAreHalved_WhereTheCellsAreFinal_AndComparedInTurnInABake()
    {
        var engine = new PrologEngine();
        engine.ConsultString(ShapeCorpus());
        engine.Query("true.");
        var byName = Tables(engine, "ba", "bs");
        var byInteger = Tables(engine, "bi");

        static byte[] Live(List<WasmGroupMember> members)
            => WasmPredicateCompiler.CompileGroup(members, new EngineWasmCompileEnv(), cps: false).Module;
        static byte[] Baked(List<WasmGroupMember> members)
            => WasmRelocatableModule.BakeCompilable(members, new EngineWasmCompileEnv(), (_, _) => { }).Bytes;
        (byte[] Halved, byte[] InTurn) Both(Func<byte[]> build)
        {
            WasmPredicateCompiler.KeyScanLimit = 8;
            byte[] halved = build();
            WasmPredicateCompiler.KeyScanLimit = int.MaxValue;
            return (halved, build());
        }

        var live = Both(() => Live(byName));
        var baked = Both(() => Baked(byName));
        var bakedIntegers = Both(() => Baked(byInteger));
        o.WriteLine($"live {live.Halved.Length} and {live.InTurn.Length} bytes; baked {baked.Halved.Length} and "
            + $"{baked.InTurn.Length}; baked integers {bakedIntegers.Halved.Length} and {bakedIntegers.InTurn.Length}");

        Assert.True(baked.Halved.Length > 0 && bakedIntegers.Halved.Length > 0, "nothing was baked");
        // Compiled for this process: the keys are halved.
        Assert.False(live.Halved.AsSpan().SequenceEqual(live.InTurn), "the live module searches its keys in turn");
        // Baked: an atom's or a functor's cell is not known yet, so the
        // module is the same with the search and without it.
        Assert.True(baked.Halved.AsSpan().SequenceEqual(baked.InTurn),
            "a baked module orders keys whose cells it does not have yet");
        // An integer is what it is in any process.
        Assert.False(bakedIntegers.Halved.AsSpan().SequenceEqual(bakedIntegers.InTurn),
            "a baked module searches its integer keys in turn");
    }
}
