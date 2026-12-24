using System.Text;
using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Wasm;

/// <summary>A switch of many keys is searched by halving them: compared in
/// turn, a call of the last of 2,000 keys paid for all of them, and one of a
/// key no clause has paid the same. The keys are ordered by their cells. A
/// module compiled for the process that runs it bakes the order; one baked
/// for another process has the order decided where it is installed, since
/// an atom's or a functor's cell is not known before.</summary>
public sealed class KeySearchTests(ITestOutputHelper o) : IDisposable
{
    private readonly int _limit = WasmPredicateCompiler.KeyScanLimit;

    public void Dispose() => WasmPredicateCompiler.KeyScanLimit = _limit;

    private const int Keys = 60;

    private static readonly string[] TableNames = { "at", "in", "st", "sa", "si", "ss", "dup" };

    // Keys of each kind an index has: atoms, integers (negative ones too),
    // functors, and an atom, an integer and a functor inside the first
    // argument. dup/2 has two clauses a key. The names of the keys start
    // with p, so that a test has atoms no other interned before it.
    private static string Corpus(string p)
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= Keys; i++) sb.Append($"at({p}k{i}, {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"in({i * 37 - 1000}, {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"st({p}f{i}(_), {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"sa([{p}k{i}|_], {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"si([{i * 11}|_], {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"ss([{p}g{i}(_)|_], {i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"dup({p}k{i}, {i}).\ndup({p}k{i}, {-i}).\n");
        sb.Append("num(N) :- between(1, " + Keys + ", N).\n");
        sb.Append("key(P, N, K) :- number_codes(N, Cs), atom_codes(A, Cs), atom_concat(P, A, K).\n");
        return sb.ToString();
    }

    private static string[] Goals(string p) => new[]
    {
        $"findall(N-V, (num(N), key({p}k, N, K), at(K, V)), R).",
        "findall(N-V, (num(N), I is N * 37 - 1000, in(I, V)), R).",
        $"findall(N-V, (num(N), key({p}f, N, F), T =.. [F, x], st(T, V)), R).",
        $"findall(N-V, (num(N), key({p}k, N, K), sa([K, y], V)), R).",
        "findall(N-V, (num(N), I is N * 11, si([I, y], V)), R).",
        $"findall(N-V, (num(N), key({p}g, N, G), T =.. [G, x], ss([T], V)), R).",
        $"findall(N-Vs, (num(N), key({p}k, N, K), findall(V, dup(K, V), Vs)), R).",
        // A key no clause has, of the kind of the keys and of another.
        $"findall(X, (member(X, [nokey, {p}k0, {p}k61, 7, f(x), [a], \"s\", 1.5]), at(X, _)), R).",
        "findall(X, (member(X, [-1001, -962, 1221, 0, 5000000000, a, f(x)]), in(X, _)), R).",
        $"findall(X, (member(X, [{p}f0(x), {p}f61(x), {p}f1(x, y), {p}g1(x), a, 3]), st(X, _)), R).",
        "findall(X, (member(X, [[nokey], [3], [f(x)], [], a]), sa(X, _)), R).",
        "findall(X, (member(X, [[5], [661], [a], [f(x)]]), si(X, _)), R).",
        $"findall(X, (member(X, [[{p}g0(x)], [h(x)], [a], [3]]), ss(X, _)), R).",
        // Not bound yet: every clause.
        "findall(V, at(_, V), L), length(L, R).",
        "findall(V, in(_, V), L), msort(L, S), S = [F|_], length(L, N), R = N-F.",
        "findall(V, st(_, V), L), length(L, R).",
        "findall(V, sa([_|_], V), L), length(L, R).",
        "findall(V, dup(_, V), L), length(L, R).",
    };

    private static List<string> Answers(PrologEngine e, string p)
    {
        var answers = new List<string>();
        foreach (string goal in Goals(p))
        {
            var r = e.Query(goal);
            answers.Add(r.Success ? $"{r.Bindings["R"]}" : "false");
        }
        return answers;
    }

    private static List<string> Interpreted(string p)
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus(p));
        var expected = Answers(plain, p);
        // ANTI-VACUITY: the goals do find the keys.
        Assert.Contains($"-({Keys}, {Keys})", expected[0]);
        return expected;
    }

    private static void Same(string p, List<string> expected, List<string> actual)
    {
        string[] goals = Goals(p);
        for (int i = 0; i < goals.Length; i++)
            Assert.True(expected[i] == actual[i], $"{goals[i]}: {actual[i]}, the interpreter {expected[i]}");
    }

    private static List<WasmGroupMember> Tables(PrologEngine engine, params string[] names)
    {
        var members = new List<WasmGroupMember>();
        foreach (var (addr, pred) in WasmPromotionStore.StaticPredicatesOf(engine))
        {
            var (atom, _) = FunctorTable.Lookup(pred.FunctorId);
            string name = AtomTable.GetById(atom)?.Name ?? "";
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
    [Trait("Category", "Slow")]
    [Trait("Area", "wasm")]
    public void SearchedByHalving_ItAnswersAsTheInterpreterDoes(int scanLimit)
    {
        var expected = Interpreted("");
        WasmPredicateCompiler.KeyScanLimit = scanLimit;
        var (tiered, members) = TieredEngine.Build(Corpus(""));
        Answers(tiered, "");   // promotes
        Assert.True(members.Count >= 7, $"only {members.Count} predicates compiled");
        Same("", expected, Answers(tiered, ""));
    }

    private static (PrologEngine Engine, List<WasmGroupMember> Members) Linked(string p)
    {
        var engine = new PrologEngine();
        engine.ConsultString(Corpus(p));
        var store = engine.IlPromotion;
        store.Threshold = 0;
        store.Wasm = new WasmPromotionStore(store) { Threshold = int.MaxValue };
        engine.Query("true.");
        return (engine, Tables(engine, TableNames));
    }

    /// <summary>The tables of one program baked through the form a bundle
    /// holds, the names of its keys changed from the prefix
    /// <paramref name="from"/> to <paramref name="to"/>; and installed over
    /// the same program written with those keys. The two programs stand for
    /// two processes: the cells of the keys are not the ones the bake saw.</summary>
    private static (PrologEngine Engine, WasmRelocatableModule Module, List<WasmGroupMember> Members)
        BakedAndInstalled(string from, string to)
    {
        var (_, bakedFrom) = Linked(from);
        var refused = new List<string>();
        var baked = WasmRelocatableModule.BakeCompilable(bakedFrom, new EngineWasmCompileEnv(),
            (m, why) => refused.Add(why),
            rename: name => name.StartsWith(from, StringComparison.Ordinal) ? to + name[from.Length..] : name);
        Assert.Empty(refused);
        var module = WasmRelocatableModule.Read(new MemoryStream(baked.ToBytes()));

        var (engine, members) = Linked(to);
        var store = engine.IlPromotion;
        var world = new DesktopWasmWorld();
        var biasByFid = new Dictionary<int, int>();
        foreach (var m in members) biasByFid[m.Predicate.FunctorId] = m.Bias;
        Assert.True(module.TryResolve(new EngineWasmCompileEnv(),
            fid => biasByFid.TryGetValue(fid, out int b) ? b : -1,
            world.NextModuleId, out var entry, out var entryAddr, out string reason), reason);
        entry.InstallInto(world, entryAddr);
        foreach (var m in members)
        {
            store.RegisterBoundDelegate(m.Predicate.FunctorId,
                new WasmTierDelegate(m.Predicate.FunctorId, world).Invoke);
            store.Wasm!.NoteInstalled(m.Predicate.FunctorId, m.Bias, m.Predicate);
        }
        return (engine, module, members);
    }

    [Fact]
    public void ABakedModule_OrdersItsKeysWhereItIsInstalled()
    {
        // Where the module is installed the atoms of the keys were interned
        // last to first: their cells are in the reverse of the order the
        // bake saw, so an order taken at the bake is the wrong one.
        const string from = "fwd", to = "rev";
        for (int i = Keys; i >= 1; i--)
            foreach (string kind in new[] { "k", "f", "g" })
                FunctorTable.Intern(AtomTable.Intern($"{to}{kind}{i}", permanent: true).Id, 1);
        Assert.True(AtomTable.Intern($"{to}k1", permanent: true).Id > AtomTable.Intern($"{to}k{Keys}", permanent: true).Id,
            "the keys were interned in the tables' order");
        var expected = Interpreted(to);

        var (engine, module, members) = BakedAndInstalled(from, to);
        // at/2, st/2 and dup/2 at the least: a table of names each.
        o.WriteLine($"{module.OrderedKeys.Count} ordered tables");
        Assert.True(module.OrderedKeys.Count >= 3, $"{module.OrderedKeys.Count} tables of ordered keys");
        Assert.Contains(module.OrderedKeys, t => t.Functors);
        Assert.Contains(module.OrderedKeys, t => !t.Functors);
        Assert.All(module.OrderedKeys, t => Assert.Equal(Keys, t.Keys.Count));

        Same(to, expected, Answers(engine, to));
        // The tables answered from the module.
        foreach (var m in members)
            Assert.True(engine.IlPromotion.IsPromoted(m.Predicate.FunctorId), "a table is not installed");
    }

    [Fact]
    public void ABakedModule_WithTheSearchOff_ComparesItsKeysInTurn()
    {
        const string from = "one", to = "two";
        var expected = Interpreted(to);
        WasmPredicateCompiler.KeyScanLimit = int.MaxValue;
        var (engine, module, _) = BakedAndInstalled(from, to);
        Assert.Empty(module.OrderedKeys);
        Same(to, expected, Answers(engine, to));
    }

    // Tables whose every key is an atom or a functor, and one of integers.
    private static string ShapeCorpus()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= Keys; i++) sb.Append($"ba(k{i}, v{i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"bs(f{i}(_), v{i}).\n");
        for (int i = 1; i <= Keys; i++) sb.Append($"bi({i * 37 - 1000}, {i}).\n");
        return sb.ToString();
    }

    [Fact]
    public void TheKeysAreHalved_InAModuleForThisProcess_AndInABake()
    {
        var engine = new PrologEngine();
        engine.ConsultString(ShapeCorpus());
        engine.Query("true.");
        var byName = Tables(engine, "ba", "bs");
        var byInteger = Tables(engine, "bi");

        static byte[] Live(List<WasmGroupMember> members)
            => WasmPredicateCompiler.CompileGroup(members, new EngineWasmCompileEnv(), cps: false).Module;
        static WasmRelocatableModule Baked(List<WasmGroupMember> members)
            => WasmRelocatableModule.BakeCompilable(members, new EngineWasmCompileEnv(), (_, _) => { });
        (T Halved, T InTurn) Both<T>(Func<T> build)
        {
            WasmPredicateCompiler.KeyScanLimit = 8;
            T halved = build();
            WasmPredicateCompiler.KeyScanLimit = int.MaxValue;
            return (halved, build());
        }

        var live = Both(() => Live(byName));
        var baked = Both(() => Baked(byName));
        var bakedIntegers = Both(() => Baked(byInteger));
        o.WriteLine($"live {live.Halved.Length} and {live.InTurn.Length} bytes; baked {baked.Halved.Bytes.Length} and "
            + $"{baked.InTurn.Bytes.Length}; baked integers {bakedIntegers.Halved.Bytes.Length} and "
            + $"{bakedIntegers.InTurn.Bytes.Length}");

        Assert.False(live.Halved.AsSpan().SequenceEqual(live.InTurn), "the live module searches its keys in turn");
        // Baked: the names are ordered at install, by tables the module carries.
        Assert.True(baked.Halved.OrderedKeys.Count >= 2, $"{baked.Halved.OrderedKeys.Count} tables of ordered keys");
        Assert.Empty(baked.InTurn.OrderedKeys);
        // An integer is what it is in any process: halved with no table.
        Assert.Empty(bakedIntegers.Halved.OrderedKeys);
        Assert.False(bakedIntegers.Halved.Bytes.AsSpan().SequenceEqual(bakedIntegers.InTurn.Bytes),
            "a baked module searches its integer keys in turn");
    }
}
