using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-054: a module that steps aside inside the snapshot of a
/// dynamic predicate goes on in its bytecode, which selects the clause with
/// switch tables. Every query that can reach the snapshot has them, the ones
/// after it and the ones already open, at the numbers the bytecode names.
/// A packed string as the key is what steps aside.</summary>
public sealed class SnapshotTablesTests
{
    private const string Corpus = """
        :- dynamic da/2, db/2.
        da(a, 1). da(b, 2). da(c, 3). da([x], 4). da([y], 5). da([z], 6). da(f(x), 7). da(f(y), 8).
        da(X, Y) :- X == zzz, Y = rule_a.
        db(a, 10). db(b, 20). db(c, 30). db([x], 40). db([y], 50). db([z], 60). db(f(x), 70). db(f(y), 80).
        db(X, Y) :- X == zzz, Y = rule_b.
        qa(K, L) :- findall(V, da(K, V), L).
        qb(K, L) :- findall(V, db(K, V), L).
        rep(0, _) :- !.
        rep(N, G) :- call(G), N1 is N - 1, rep(N1, G).
        st(a). st(b). st([x]). st([y]). st([z]). st(f(x)). st(f(y)). st(c).
        """;

    private static PrologEngine Warm(string goal)
    {
        var (e, _) = TieredEngine.Build(Corpus);
        for (int i = 0; i < 12; i++) Assert.True(e.Query(goal).Success);
        Assert.True(e.IlPromotion.Wasm!.HasShadow(Fid("da")), "da/2 has no snapshot");
        return e;
    }

    private static int Fid(string name) => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, 2);

    [Theory]
    [InlineData("qa(\"x\", L), L == [4].")]
    [InlineData("qa(\"y\", L), L == [5].")]
    [InlineData("rep(12, qb(a, _)), qa(\"x\", L), L == [4].")]
    [InlineData("rep(12, qb(a, _)), qa(\"z\", L), qb(\"z\", M), L-M == [6]-[60].")]
    [InlineData("qa([x], L), qa(f(x), M), qa(1.5, N), L-M-N == [4]-[7]-[].")]
    public void AQueryAfterTheOneThatBuiltIt(string goal)
    {
        var e = Warm("qa(a, _).");
        Assert.True(e.Query(goal).Success, goal);
        Assert.True(e.Query(goal).Success, goal + " again");
    }

    [Fact]
    public void AQueryOpenedBeforeItWasBuilt()
    {
        var (e, _) = TieredEngine.Build(Corpus);
        using var open = e.QueryAll("member(K-W, [a-1, \"x\"-4, \"y\"-5]), st(S), S == b, qa(K, [V]), V == W.").GetEnumerator();
        Assert.True(open.MoveNext());
        for (int i = 0; i < 3; i++) Assert.True(e.Query("rep(12, qb(a, _)), rep(12, qa(a, _)).").Success);
        Assert.True(e.IlPromotion.Wasm!.HasShadow(Fid("db")));
        Assert.True(open.MoveNext());
        Assert.True(open.MoveNext());
        Assert.False(open.MoveNext());
    }

    [Fact]
    public void QueriesOpenAcrossALoad()
    {
        var (e, _) = TieredEngine.Build(Corpus);
        using var before = e.QueryAll("member(K-W, [b-20, \"x\"-40, \"y\"-50, \"z\"-60]), qb(K, [V]), V == W.").GetEnumerator();
        Assert.True(before.MoveNext());
        e.ConsultString("other(a, 1). other([x], 2). other([y], 3). other(f(x), 4). other(b, 5). other(c, 6).");
        using var after = e.QueryAll("member(K-W, [a-1, \"x\"-4, \"y\"-5, \"z\"-6]), qa(K, [V]), V == W.").GetEnumerator();
        Assert.True(after.MoveNext());
        Assert.True(before.MoveNext());
        Assert.True(after.MoveNext());
        Assert.True(e.Query("rep(12, qb(a, _)), rep(12, qa(a, _)), qa(\"x\", [4]), qb(\"x\", [40]).").Success);
        Assert.True(before.MoveNext());
        Assert.True(after.MoveNext());
        Assert.True(before.MoveNext());
        Assert.True(after.MoveNext());
        Assert.False(before.MoveNext());
        Assert.False(after.MoveNext());
        // Neither runs now: the next query has its snapshots.
        Assert.True(e.Query("rep(12, qa(a, _)), qa(\"x\", [4]).").Success);
        Assert.True(e.IlPromotion.Wasm!.HasShadow(Fid("da")));
    }

    [Fact]
    public void AfterThePredicateChanges()
    {
        var e = Warm("qa(a, _).");
        for (int i = 0; i < 4; i++)
        {
            Assert.True(e.Query($"assertz(da(\"n{i}\", {i})), rep(12, qa(a, _)).").Success);
            Assert.True(e.Query($"qa(\"n{i}\", L), L == [{i}], qa(\"x\", M), M == [4].").Success);
        }
    }
}
