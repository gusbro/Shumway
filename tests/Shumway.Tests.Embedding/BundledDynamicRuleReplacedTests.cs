using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// The compiled code of a bundle follows a dynamic predicate that the program
/// changes: no caller keeps a copy of a rule that was retracted or replaced.
/// </summary>
public sealed class BundledDynamicRuleReplacedTests
{
    // rate/2, flag/1 and pick/2 are one clause that only matches its head.
    private const string Source = @"
        :- dynamic rate/2.
        :- dynamic flag/1.
        :- dynamic pick/2.
        :- dynamic two/2.
        :- dynamic([gate/1]).
        rate(_, R) :- R = 10.
        flag(0) :- true.
        pick(X, Y) :- X = a, Y = b.
        two(1, x) :- true.
        two(2, y) :- true.
        gate(X) :- X == 1.
        price(X, R) :- integer(X), rate(X, R).
        price_first(X, R) :- rate(X, R), integer(X).
        price_guard(X, R) :- ( rate(X, 10) -> R = old ; R = new ).
        price_once(X, R) :- once(rate(X, R)).
        flagged(X) :- integer(X), flag(X).
        picked(X, Y) :- atom(X), pick(X, Y).
        both(X, Y) :- integer(X), two(X, Y).
        gated(X, R) :- gate(X), !, R = in.
        gated(_, out).
        all(R) :- findall(P, (price(1, P) ; price_first(1, P) ; price_guard(1, P) ; price_once(1, P)), Ps),
            findall(F, (member(F, [0, 7]), flagged(F)), Fs),
            findall(Y, (member(X, [a, c]), picked(X, Y)), Ys),
            findall(B, (member(X, [1, 2, 3]), both(X, B)), Bs),
            findall(G, (member(X, [1, 2]), gated(X, G)), Gs),
            R = [Ps, Fs, Ys, Bs, Gs].
        change :- retract((rate(_, R) :- R = 10)), assertz(rate(_, 20)), assertz(flag(7)), retract((flag(0) :- true)),
            asserta(pick(c, d)), assertz(two(3, z)), retract((two(1, x) :- true)),
            retract((gate(X) :- X == 1)), assertz((gate(Y) :- Y == 2)).
        ";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TheCallersSeeTheNewClauses(bool stripWam, bool warm)
    {
        var obj = ShmoCompiler.CompileSource(Source, "user");
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj },
            EntryPoints = new[] { new PredicateRef("all", 1), new PredicateRef("change", 0) },
            IncludeCompiledIl = true,
            RegionPrune = false,
            StripWam = stripWam,
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var bundle = BundleReader.FromBytes(linked.Bytes!);
        Assert.Contains(bundle.Entries, e => e.CompiledIlEntries is { Length: > 0 });
        var engine = new PrologEngine();
        engine.IlPromotion.BackgroundCompilation = false;
        if (warm) engine.IlPromotion.Threshold = 1;
        engine.LoadBundle(bundle);
        Assert.True(engine.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        for (int round = 0; round < (warm ? 200 : 2); round++)
            Assert.Equal("[[10,10,old,10],[0],[b],[x,y],[in,out]]", Answer(engine));
        Assert.True(engine.Query("change.").Success);
        for (int round = 0; round < 3; round++)
            Assert.Equal("[[20,20,new,20],[7],[b,d],[y,z],[out,in]]", Answer(engine));
    }

    private static string Answer(PrologEngine engine)
    {
        var answer = engine.Query("all(R), with_output_to(atom(A), writeq(R)).");
        Assert.True(answer.Success);
        return answer.Bindings["A"].ToString()!.Trim('\'');
    }
}
