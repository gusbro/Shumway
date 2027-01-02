using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, amendment of 2026-12-07: under <c>arity_compat</c> a call
/// sees each clause of a dynamic predicate as it is when the call reaches it,
/// on Tier-0 and on Tier-1. A clause added at the end is seen, one added at the
/// front is not, one removed is not, and the clause a call tries next is fixed
/// when it reaches the one before, by its first argument. Without the mode the
/// same programs keep the logical update view.</summary>
public sealed class ArityImmediateViewTests
{
    private const string Program = @"
        :- use_module(library(arity_compat)).

        :- dynamic(s/1).
        s(1). s(2).
        grow :- s(X), write(X), write(' '), X < 4, Y is X + 2, assertz(s(Y)), fail.
        grow.

        :- dynamic(p/1).
        p(1).
        single :- p(X), write(X), write(' '), X < 3, Y is X + 1, assertz(p(Y)), fail.
        single.

        :- dynamic(m/1).
        m(1). m(2).
        last :- m(X), write(X), write(' '), X == 2, assertz(m(3)), fail.
        last.

        :- dynamic(q/2).
        q(a, 1). q(b, 1).
        keyed :- q(a, X), write(X), write(' '), X < 3, Y is X + 1, assertz(q(a, Y)), fail.
        keyed.

        :- dynamic(h/1).
        h(1). h(2).
        front :- h(X), write(X), write(' '), X == 1, asserta(h(0)), fail.
        front.

        :- dynamic(d/1).
        d(1). d(2). d(3).
        removed :- d(X), write(X), write(' '), X == 1, retract(d(2)), fail.
        removed.

        :- dynamic(r/1).
        r(1). r(2). r(3).
        retracting :- retract(r(X)), write(X), write(' '), X == 1, assertz(r(4)), fail.
        retracting.

        :- dynamic(e/1).
        e(1).
        retract_last :- retract(e(X)), write(X), write(' '), X < 3, Y is X + 1, assertz(e(Y)), fail.
        retract_last.

        :- dynamic(ra/2).
        ra(a, 1). ra(b, 2).
        retract_keyed :- retract(ra(a, X)), write(X), write(' '), X < 4, Y is X + 1, assertz(ra(a, Y)), fail.
        retract_keyed.

        :- dynamic(ca/2).
        ca(a, 1). ca(b, 2).
        clause_keyed :- clause(ca(a, X), true), write(X), write(' '), X < 4, Y is X + 1, assertz(ca(a, Y)), fail.
        clause_keyed.

        :- dynamic(cb/2).
        cb(1, a). cb(2, b).
        clause_second :- clause(cb(X, a), true), write(X), write(' '), X < 4, Y is X + 1, assertz(cb(Y, a)), fail.
        clause_second.

        :- dynamic(rkl/2).
        rkl(b, 2). rkl(a, 1).
        retract_keyed_last :- retract(rkl(a, X)), write(X), write(' '), X < 4, Y is X + 1, assertz(rkl(a, Y)), fail.
        retract_keyed_last.

        :- dynamic(c/1).
        c(1). c(2).
        clauses :- clause(c(X), true), write(X), write(' '), X < 3, Y is X + 1, assertz(c(Y)), fail.
        clauses.

        :- dynamic(k/1).
        k(1). k(2).
        refs :- clause(k(X), true, _), write(X), write(' '), X < 3, Y is X + 1, assertz(k(Y)), fail.
        refs.

        :- dynamic(g/1).
        g(1). g(2).
        recs :- recorded(g(_), g(X), _), write(X), write(' '), X < 3, Y is X + 1, assertz(g(Y)), fail.
        recs.

        :- dynamic(u/1).
        u(1). u(2).
        qualified :- clause(user:u(X), true), write(X), write(' '), X < 3, Y is X + 1, assertz(u(Y)), fail.
        qualified.

        :- dynamic(j/2).
        j(1, a). j(2, a). j(3, a). j(4, a). j(5, a). j(6, a). j(7, a). j(8, a). j(9, a). j(10, a). j(5, b).
        hot(0) :- !.
        hot(N) :- ( j(_, _), fail ; true ), ( j(3, _), fail ; true ), N1 is N - 1, hot(N1).
        laid :- j(X, _), write(X), write(' '), X == 1, assertz(j(11, z)), fail.
        laid.
        rebuilt :- j(X, _), write(X), write(' '), X == 1, assertz(j(foo, z)), assertz(j(11, z)), fail.
        rebuilt.
        rebuilt_keyed :- j(5, Y), write(Y), write(' '), Y == a, assertz(j(foo, z)), assertz(j(5, c)), fail.
        rebuilt_keyed.
        rebuilt_removed :- j(X, _), write(X), write(' '), X == 1, assertz(j(foo, z)), retract(j(3, a)), fail.
        rebuilt_removed.
        rebuilt_after_removed :- j(X, _), write(X), write(' '), X == 1, retract(j(2, a)), assertz(j(foo, z)), fail.
        rebuilt_after_removed.
        rebuilt_keyed_removed :- j(5, Y), write(Y), write(' '), Y == a,
            retract(j(5, b)), assertz(j(foo, z)), assertz(j(5, c)), fail.
        rebuilt_keyed_removed.
        removed_then_added :- j(5, Y), write(Y), write(' '), Y == a, retract(j(5, b)), assertz(j(5, c)), fail.
        removed_then_added.
        placed :- j(X, _), write(X), write(' '), X == 1, assert(j(12, y), 3), fail.
        placed.
        replaced_next_laid :- j(X, _), write(X), write(' '), X == 1,
            clause(j(2, a), true, R), replace(R, j(77, a)), fail.
        replaced_next_laid.

        :- dynamic(v/1).
        v(1). v(2).
        next_removed :- v(X), write(X), write(' '), X == 1, retract(v(2)), assertz(v(3)), fail.
        next_removed.
        all_removed :- v(X), write(X), write(' '), X == 1, retractall(v(_)), assertz(v(8)), assertz(v(9)), fail.
        all_removed.

        :- dynamic(n/1).
        n(1). n(2). n(3).
        ahead :- n(X), write(X), write(' '), X == 1, assert(n(9), 3), fail.
        ahead.
        right_after :- n(X), write(X), write(' '), X == 1, assert(n(8), 2), fail.
        right_after.

        :- dynamic(r2/1).
        r2(1). r2(2). r2(3).
        replaced :- r2(X), write(X), write(' '), X == 1, clause(r2(3), true, R), replace(R, r2(7)), fail.
        replaced.

        :- dynamic(r3/1).
        r3(1). r3(2). r3(3).
        replaced_next :- r3(X), write(X), write(' '), X == 1, clause(r3(2), true, R), replace(R, r3(7)), fail.
        replaced_next.

        :- dynamic(t/2).
        t(go, 0). t(go, 1). t(go, 2).
        lvl(I) :- I < 3, !, t(go, J), write(I-J), write(' '), J == I, I1 is I + 1, lvl(I1).
        lvl(_) :- assertz(t(go, 9)), fail.
        nested :- lvl(0).
        nested.

        :- dynamic(o/2).
        o(1, a). o(1, b).
        other :- o(X, a), write(X), write(' '), X < 3, Y is X + 1, assertz(o(Y, a)), fail.
        other.
        other_quiet :- o(X, a), write(X), write(' '), fail.
        other_quiet.

        :- dynamic(o3/3).
        o3(a, x, 1). o3(a, y, 1).
        other_keyed :- o3(a, x, N), write(N), write(' '), N < 3, M is N + 1, assertz(o3(a, x, M)), fail.
        other_keyed.

        :- dynamic(w3/2).
        w3(k, 1). w3(z, 0). w3(k, 2). w3(z, 0). w3(k, 3).
        walked :- w3(k, N), write(N), write(' '), fail.
        walked.
        walked_then_added :- w3(k, N), write(N), write(' '), N == 2, assertz(w3(k, 9)), fail.
        walked_then_added.

        :- dynamic(rl/2).
        rl(1, a). rl(1, b).
        rl(9, c) :- true.
        rule_last :- rl(X, a), write(X), write(' '), X < 3, Y is X + 1, assertz(rl(Y, a)), fail.
        rule_last.

        :- dynamic(hs/2).
        hs(p(1), 1). hs(p(2), 2).
        sub :- hs(p(1), X), write(X), write(' '), X < 4, assertz(hs(p(1), 4)), fail.
        sub.

        :- dynamic(ys/3).
        ys(a, b, 1). ys(a, c, 2). ys(a, d, 3).
        sib :- ys(a, b, X), write(X), write(' '), X < 4, assertz(ys(a, b, 4)), fail.
        sib.

        :- dynamic(fa/2).
        fa(a, 1). fa(1.5, 2).
        float_after :- fa(a, X), write(X), write(' '), X < 4, assertz(fa(a, 4)), fail.
        float_after.

        :- dynamic(fo/2).
        fo(a, 1). fo(1.5, 2). fo(b, 3).
        float_call :- fo(1.5, X), write(X), write(' '), X < 4, assertz(fo(1.5, 4)), fail.
        float_call.

        :- dynamic(ff/2).
        ff(a, 1). ff(2.5, 2). ff(3.5, 3).
        floats :- ff(2.5, X), write(X), write(' '), X < 4, assertz(ff(2.5, 4)), fail.
        floats.

        :- dynamic(fr/2).
        fr(1, a). fr(1, b).
        fr(X, _) :- X == never.
        before_a_rule :- fr(X, a), write(X), write(' '), X < 3, Y is X + 1, assertz(fr(Y, a)), fail.
        before_a_rule.

        warm :- ( s(_), fail ; true ), ( d(_), fail ; true ), ( h(_), fail ; true ),
            ( n(_), fail ; true ), ( r2(_), fail ; true ), ( v(_), fail ; true ),
            ( r3(_), fail ; true ), ( t(_, _), fail ; true ),
            ( w3(k, _), fail ; true ), ( w3(k, _), fail ; true ), ( w3(k, _), fail ; true ),
            ( fr(_, _), fail ; true ), ( fr(_, _), fail ; true ),
            ( rl(_, a), fail ; true ), ( rl(_, a), fail ; true ), ( o(_, a), fail ; true ),
            ( hs(p(2), _), fail ; true ), ( ys(a, c, _), fail ; true ),
            ( fa(zz, _), fail ; true ), ( fo(zz, _), fail ; true ), ( ff(zz, _), fail ; true ).
        ";

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    // Tier-0 over the chain; Tier-0 with the calls answered from the fact
    // tables; or Tier-1 with each predicate compiled at its first call.
    private static (PrologEngine Engine, StringWriter Out) Engine(string tier, bool arity)
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output, Warnings = new StringWriter(), Error = new StringWriter() };
        if (tier == "interpreted")
        {
            e.IlPromotion.Threshold = 0;
            e.FactTables = false;
        }
        else if (tier == "table") e.IlPromotion.Threshold = 0;
        else
        {
            e.IlPromotion.Threshold = 1;
            e.IlPromotion.BackgroundCompilation = false;
            // The compiled snapshot is the subject of "compiled": with the
            // fact tables on, a predicate of facts alone has none (ADR-023).
            // In "site" the callers are compiled and ask the tables.
            if (tier == "compiled") e.FactTables = false;
        }
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Program);
        Assert.True(e.Query("warm.").Success);
        if (tier == "compiled")
        {
            foreach (var name in new[] { "s", "d", "h", "n", "r2", "v", "r3" })
                Assert.True(e.IlPromotion.IsPromoted(Fid(name, 1)), $"{name}/1 was not compiled");
            Assert.True(e.IlPromotion.IsPromoted(Fid("t", 2)), "t/2 was not compiled");
        }
        return (e, output);
    }

    private static string Printed(PrologEngine e, StringWriter output, string goal)
    {
        output.GetStringBuilder().Clear();
        Assert.True(e.Query(goal + ".").Success, goal);
        // Under the mode write/1 puts a space on each side of an operator.
        return output.ToString().Replace(" - ", "-");
    }

    private static void Prints(string tier, string goal, string arity, string standard)
    {
        var (a, aOut) = Engine(tier, arity: true);
        long answered = a.FactCallsAnswered;
        string printed = Printed(a, aOut, goal);
        Assert.True(arity == printed, $"{goal} under arity_compat: expected \"{arity}\", printed \"{printed}\"");
        // ANTI-VACUITY: in its tier a fact table answered the goal's call.
        if (tier is "table" or "site")
            Assert.True(a.FactCallsAnswered > answered, $"no call was answered from a fact table: {goal} answered {a.FactCallsAnswered - answered} failed {a.FactCallsFailed} declined {a.FactCallsDeclined}");
        var (s, sOut) = Engine(tier, arity: false);
        Assert.Equal(standard, Printed(s, sOut, goal));
    }

    // The program linked into a bundle with its code compiled: the snapshot
    // of a dynamic predicate with a rule comes compiled in the bundle, and a
    // call runs in it from the first. Each predicate's rule is last and
    // answers no call made here.
    private const string BundledProgram = @"
        :- dynamic(s/1).
        s(1). s(2).
        s(X) :- X == never.
        grow :- s(X), write(X), write(' '), X < 4, Y is X + 2, assertz(s(Y)), fail.
        grow.
        :- dynamic(h/1).
        h(1). h(2).
        h(X) :- X == never.
        front :- h(X), write(X), write(' '), X == 1, asserta(h(0)), fail.
        front.
        :- dynamic(d/1).
        d(1). d(2). d(3).
        d(X) :- X == never.
        removed :- d(X), write(X), write(' '), X == 1, retract(d(2)), fail.
        removed.
        :- dynamic(t/2).
        t(go, 0). t(go, 1). t(go, 2).
        t(K, _) :- K == never.
        lvl(I) :- I < 3, !, t(go, J), write(I-J), write(' '), J == I, I1 is I + 1, lvl(I1).
        lvl(_) :- assertz(t(go, 9)), fail.
        nested :- lvl(0).
        nested.
        :- dynamic(w/2).
        w(k0, r(0, f(a, b, c, d, e, g))). w(k1, r(1, f(a, b, c, d, e, g))). w(k2, r(2, f(a, b, c, d, e, g))).
        w(K, _) :- K == never.
        wl(I) :- I < 3, !, w(_, r(J, _)), write(I-J), write(' '), J == I, I1 is I + 1, wl(I1).
        wl(_) :- assertz(w(k9, r(9, x))), fail.
        wide :- wl(0).
        wide.
        :- dynamic(rl/2).
        rl(1, a). rl(1, b).
        rl(9, c) :- true.
        rule_last :- rl(X, a), write(X), write(' '), X < 3, Y is X + 1, assertz(rl(Y, a)), fail.
        rule_last.
        ";

    private static (PrologEngine Engine, StringWriter Out) Bundled(bool arity, bool stripWam)
    {
        var compiled = ShmoCompiler.TryCompileSource(BundledProgram, "bundled_view", ShmoBuildMode.Release,
            arityCompat: arity);
        Assert.True(compiled.Success, string.Join("; ", System.Linq.Enumerable.Select(compiled.Errors, x => x.Message)));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new PredicateRef[]
            {
                new("grow", 0), new("front", 0), new("removed", 0), new("nested", 0), new("wide", 0),
                new("rule_last", 0),
            },
            IncludeCompiledIl = true,
            StripWam = stripWam,
        });
        Assert.True(linked.Success, string.Join("; ", System.Linq.Enumerable.Select(linked.Diagnostics, d => d.Message)));
        var bundle = BundleReader.FromBytes(linked.Bytes!);
        var output = new StringWriter();
        var e = PrologEngine.FromBundle(bundle);
        e.Out = output;
        // ANTI-VACUITY: the mode is the bundle's, and each call runs in the
        // bundle's compiled snapshot.
        Assert.Equal(arity, e.Query("current_prolog_flag(arity_compat, true).").Success);
        foreach (var name in new[] { "s", "h", "d" })
            Assert.True(e.IlPromotion.IsPromoted(Fid(name, 1)), $"{name}/1 has no compiled code");
        Assert.True(e.IlPromotion.IsPromoted(Fid("t", 2)), "t/2 has no compiled code");
        Assert.True(e.IlPromotion.IsPromoted(Fid("w", 2)), "w/2 has no compiled code");
        // w/2 has an image in each fact, and an index: a choice point of
        // its code names a node of one of the chains of its bytecode. With
        // its rule they are twenty nodes, and ten under arity_compat, where
        // the bundle's snapshot indexes the first argument alone.
        Shumway.Compiler.Il.IlPersistedEntry? w = null;
        foreach (var entry in bundle.Entries)
            if (entry.CompiledIlEntries is { Length: > 0 } table)
                foreach (var pe in Shumway.Compiler.Il.IlPersistedEntryCodec.Decode(table))
                    if (pe.Name == "w") w = pe;
        Assert.True(w is { IndexGraph: not null, Parts: null }, "w/2 is not indexed in the bundle");
        Assert.Equal(arity ? 10 : 20, w!.SnapshotAlternatives!.Length / 2);
        return (e, output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InABundleWithItsCodeCompiled_ACallSeesEachClauseAsItIs(bool stripWam)
    {
        var (a, aOut) = Bundled(arity: true, stripWam);
        Assert.Equal("1 2 3 4 5 ", Printed(a, aOut, "grow"));
        Assert.Equal("1 2 ", Printed(a, aOut, "front"));
        Assert.Equal("1 3 ", Printed(a, aOut, "removed"));
        Assert.Equal(NestedArityBeforeARule, Printed(a, aOut, "nested"));
        Assert.Equal(NestedArityBeforeARule, Printed(a, aOut, "wide"));
        Assert.Equal("1 2 ", Printed(a, aOut, "rule_last"));
        var (s, sOut) = Bundled(arity: false, stripWam);
        Assert.Equal("1 2 ", Printed(s, sOut, "grow"));
        Assert.Equal("1 2 ", Printed(s, sOut, "front"));
        Assert.Equal("1 2 3 ", Printed(s, sOut, "removed"));
        Assert.Equal(NestedStandard, Printed(s, sOut, "nested"));
        Assert.Equal(NestedStandard, Printed(s, sOut, "wide"));
        Assert.Equal("1 ", Printed(s, sOut, "rule_last"));
    }

    // The flag set by a goal, with the snapshot compiled before it: what was
    // compiled for the logical view leaves the calls made under the flag.
    [Fact]
    public void ASnapshotCompiledBeforeTheFlag_LeavesTheCallsMadeUnderIt()
    {
        var (e, output) = Engine("compiled", arity: false);
        Assert.True(e.Query("warm, warm.").Success);
        // ANTI-VACUITY: the predicate ran compiled before the flag.
        Assert.True(e.IlPromotion.IsPromoted(Fid("rl", 2)), "rl/2 has no compiled code");
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        Assert.Equal("1 2 ", Printed(e, output, "rule_last"));
    }

    // Three calls of t/2 open, one in another; the innermost adds a clause.
    // Each call that has a clause left to try goes on to it.
    private const string NestedArity = "0-0 1-0 1-1 2-0 2-1 2-2 1-2 1-9 0-1 0-2 0-9 ";
    // With a rule after the facts the innermost call is not in the last
    // clause when it takes its last fact, so it goes on to the clause added.
    // Arity/Prolog32 prints both.
    private const string NestedArityBeforeARule = "0-0 1-0 1-1 2-0 2-1 2-2 2-9 1-2 1-9 0-1 0-2 0-9 ";
    private const string NestedStandard = "0-0 1-0 1-1 2-0 2-1 2-2 1-2 0-1 0-2 ";

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void CallsOneInAnother_EachSeesAClauseAddedAtTheEnd(string tier)
        => Prints(tier, "nested", arity: NestedArity, standard: NestedStandard);

    // A dynamic predicate past the limits of one method is compiled as a head
    // and parts. A choice point of a part names the part and a cursor of its
    // own, and the last clause of a part goes on to the next part.
    private const int PartsClauses = 80;
    private const int RemovedAt = 50;

    // "chain": no index. "indexed": an index, and every term of a body built
    // by instructions. "images": an index, and a term of each body copied
    // from an image (ADR-063).
    private static string PartsProgram(string shape)
    {
        var s = new System.Text.StringBuilder(":- dynamic(big/2).\n");
        for (int i = 0; i < PartsClauses; i++)
        {
            string answer = $"r(k{i}, {i}, f(a{i}, b{i}, c{i}, g(d{i}, e{i}, [p{i}, q{i}, s{i}])))";
            s.Append(shape switch
            {
                "chain" => $"big(X, Y) :- X == go, Y = {answer}.\n",
                "images" => $"big(k{i}, Y) :- atom(k{i}), Y = {answer}.\n",
                _ => $"big(k{i}, Y) :- atom(k{i}), Y = r(k{i}, {i}, F), F = f(a{i}, b{i}, c{i}, G),"
                    + $" G = g(d{i}, e{i}, L), L = [p{i}, q{i}, s{i}].\n",
            });
        }
        string call = shape == "chain" ? "big(go, r(_, J, _))" : "big(_, r(_, J, _))";
        // One call of big/2 open in another, PartsClauses deep: each counts
        // the answers it gives. The deepest changes big/2.
        s.Append($@"
            nest(I, N, Change) :- I < N, !, {call}, nb_getval(seen, S), S1 is S + 1, nb_setval(seen, S1),
                J == I, I1 is I + 1, nest(I1, N, Change).
            nest(_, _, Change) :- call(Change), fail.
            run(Change, Seen) :- nb_setval(seen, 0), ( nest(0, {PartsClauses}, Change) ; true ), nb_getval(seen, Seen).
            warm :- ( {call}, fail ; true ).
            ");
        return s.ToString();
    }

    private static PrologEngine InParts(string how, string shape, bool arity)
    {
        string src = PartsProgram(shape);
        if (how.StartsWith("bundle", System.StringComparison.Ordinal))
        {
            var compiled = ShmoCompiler.TryCompileSource(src, "parts_view", ShmoBuildMode.Release, arityCompat: arity);
            Assert.True(compiled.Success, string.Join("; ", System.Linq.Enumerable.Select(compiled.Errors, x => x.Message)));
            var linked = ShmoLinker.Link(new LinkConfig
            {
                Objects = new[] { compiled.Object! },
                EntryPoints = new PredicateRef[] { new("run", 2), new("warm", 0) },
                IncludeCompiledIl = true,
                StripWam = how == "bundle-strip",
            });
            Assert.True(linked.Success, string.Join("; ", System.Linq.Enumerable.Select(linked.Diagnostics, d => d.Message)));
            var bundle = BundleReader.FromBytes(linked.Bytes!);
            // ANTI-VACUITY: the bundle holds big/2 in parts, cut along its
            // index when it has one, and names the clause each choice point
            // of its code tries. A chain has one for each clause after the
            // first, the bridges between parts among them; an index, one for
            // each node of the chain of its bytecode, and one for each bridge.
            Shumway.Compiler.Il.IlPersistedEntry? big = null;
            foreach (var entry in bundle.Entries)
                if (entry.CompiledIlEntries is { Length: > 0 } table)
                    foreach (var pe in Shumway.Compiler.Il.IlPersistedEntryCodec.Decode(table))
                        if (pe.Name == "big") big = pe;
            Assert.True(big?.Parts is { Methods.Length: >= 2 }, "big/2 is not in parts in the bundle");
            Assert.Equal(shape != "chain", big!.Parts!.Graph is not null);
            Assert.Equal(shape == "chain" ? PartsClauses - 1 : PartsClauses + big.Parts.Methods.Length - 1,
                big.SnapshotAlternatives!.Length / 2);
            var b = PrologEngine.FromBundle(bundle);
            b.Out = new StringWriter();
            Assert.True(b.IlPromotion.IsPromoted(Fid("big", 2)), "big/2 has no compiled code");
            return b;
        }
        var e = new PrologEngine { Out = new StringWriter(), Warnings = new StringWriter(), Error = new StringWriter() };
        if (how == "interpreted") e.IlPromotion.Threshold = 0;
        else
        {
            e.IlPromotion.Threshold = 1;
            e.IlPromotion.BackgroundCompilation = false;
            e.IlPromotion.MaxIlPromotionBytecodeBytes = 1 << 20;
        }
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(src);
        Shumway.Compiler.Il.IlPredicateCompiler.LastPartCount = 0;
        Assert.True(e.Query("warm.").Success);
        if (how == "compiled")
        {
            Assert.True(e.IlPromotion.IsPromoted(Fid("big", 2)), "big/2 was not compiled");
            Assert.True(Shumway.Compiler.Il.IlPredicateCompiler.LastPartCount >= 2, "big/2 was not compiled in parts");
            Assert.Equal(shape == "chain", Shumway.Compiler.Il.IlPredicateCompiler.LastPartsWereAChain);
        }
        return e;
    }

    private static string Seen(string how, string shape, bool arity, string change)
    {
        var r = InParts(how, shape, arity).Query($"run({change}, Seen).");
        Assert.True(r.Success, change);
        return r.Bindings["Seen"].ToString()!;
    }

    [Theory]
    [InlineData("interpreted", "chain")]
    [InlineData("table", "chain")]
    [InlineData("site", "chain")]
    [InlineData("interpreted", "indexed")]
    [InlineData("table", "indexed")]
    [InlineData("site", "indexed")]
    [InlineData("interpreted", "images")]
    [InlineData("table", "images")]
    [InlineData("site", "images")]
    [InlineData("compiled", "chain")]
    [InlineData("compiled", "indexed")]
    [InlineData("compiled", "images")]
    [InlineData("bundle", "chain")]
    [InlineData("bundle", "indexed")]
    [InlineData("bundle", "images")]
    [InlineData("bundle-strip", "chain")]
    [InlineData("bundle-strip", "indexed")]
    [InlineData("bundle-strip", "images")]
    public void APredicateCompiledInParts_ACallSeesEachClauseAsItIs(string how, string shape)
    {
        string add = shape == "chain"
            ? $"assertz(big(go, r(new, {PartsClauses}, x)))"
            : $"assertz(big(new, r(new, {PartsClauses}, x)))";
        string remove = shape == "chain"
            ? $"retract((big(A, B) :- A == go, B = r(k{RemovedAt}, {RemovedAt}, _)))"
            : $"retract((big(k{RemovedAt}, _) :- _))";
        const int all = PartsClauses * PartsClauses;
        // Every call but the deepest, which tried the last clause, sees the
        // clause added; every call that has not reached the clause removed
        // does not see it.
        Assert.Equal((all + PartsClauses - 1).ToString(), Seen(how, shape, arity: true, add));
        Assert.Equal((all - RemovedAt).ToString(), Seen(how, shape, arity: true, remove));
        Assert.Equal(all.ToString(), Seen(how, shape, arity: false, add));
        Assert.Equal(all.ToString(), Seen(how, shape, arity: false, remove));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void AClauseAddedAtTheEnd_IsSeenByTheCallRunning(string tier)
        => Prints(tier, "grow", arity: "1 2 3 4 5 ", standard: "1 2 ");

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void TheNextClause_IsFixedWhenTheCallReachesTheOneBefore(string tier)
    {
        var (e, output) = Engine(tier, arity: true);
        Assert.Equal("1 ", Printed(e, output, "single"));
        Assert.Equal("1 2 ", Printed(e, output, "last"));
        Assert.Equal("1 ", Printed(e, output, "keyed"));
        Assert.Equal("1 ", Printed(e, output, "retract_last"));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void AClauseAddedAtTheFront_IsNotSeen(string tier)
        => Prints(tier, "front", arity: "1 2 ", standard: "1 2 ");

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void ARemovedClause_IsNotSeen(string tier)
        => Prints(tier, "removed", arity: "1 3 ", standard: "1 2 3 ");

    // A call bound in another argument than the first: the choice point
    // it leaves is the one the first argument leaves, whatever the other
    // says. After its first clause the call goes on over one that cannot
    // match and takes the clause added meanwhile; the one added after that
    // came when it was in the last clause. Arity/Prolog32 prints both.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void ACallBoundInAnotherArgument_LeavesTheChoicePointOfItsFirst(string tier)
    {
        Prints(tier, "other", arity: "1 2 ", standard: "1 ");
        Prints(tier, "other_keyed", arity: "1 2 ", standard: "1 ");
        Prints(tier, "before_a_rule", arity: "1 2 ", standard: "1 ");
    }

    // The first argument is told apart by its functor and no deeper, and
    // the clauses of one first argument are not told apart by another.
    // Arity/Prolog32 prints both.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void ClausesOfOneFirstArgument_AreNotToldApartByAnythingElse(string tier)
    {
        Prints(tier, "sub", arity: "1 4 ", standard: "1 ");
        Prints(tier, "sib", arity: "1 4 ", standard: "1 ");
    }

    // A float is a first argument of its own kind: a clause with one is no
    // candidate of a call with an atom, nor a clause with an atom of a call
    // with a float, and two floats are not told apart. Arity/Prolog32
    // prints the three.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void AFloatFirstArgument_IsACandidateOfAFloatAlone(string tier)
    {
        Prints(tier, "float_after", arity: "1 ", standard: "1 ");
        Prints(tier, "float_call", arity: "2 ", standard: "2 ");
        Prints(tier, "floats", arity: "2 4 ", standard: "2 ");
    }

    // Compiled code tries a clause with a float for every call, so under
    // the flag such a predicate has no snapshot, and has one without it.
    [Fact]
    public void APredicateWithAFloatFirstArgument_HasNoSnapshotUnderTheFlag()
    {
        var (a, _) = Engine("compiled", arity: true);
        Assert.True(a.Query("warm, warm.").Success);
        Assert.False(a.IlPromotion.IsPromoted(Fid("fa", 2)), "fa/2 was compiled under the flag");
        // ANTI-VACUITY: another predicate of the same tier was.
        Assert.True(a.IlPromotion.IsPromoted(Fid("ys", 3)), "ys/3 was not compiled");
        var (s, _) = Engine("compiled", arity: false);
        Assert.True(s.Query("warm, warm.").Success);
        Assert.True(s.IlPromotion.IsPromoted(Fid("fa", 2)), "fa/2 was not compiled");
    }

    // A predicate with a rule, which no fact table answers alone: its
    // compiled snapshot indexes the first argument alone under the flag.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("compiled")]
    public void APredicateWithARule_LeavesTheChoicePointOfItsFirstArgument(string tier)
    {
        var (a, aOut) = Engine(tier, arity: true);
        Assert.Equal("1 2 ", Printed(a, aOut, "rule_last"));
        var (s, sOut) = Engine(tier, arity: false);
        Assert.Equal("1 ", Printed(s, sOut, "rule_last"));
    }

    // With no change while the call runs, the two views print the same:
    // a choice point with no row left fails, and one with rows walks them.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void ACallNoChangeReaches_WalksItsRows(string tier)
    {
        Prints(tier, "other_quiet", arity: "1 ", standard: "1 ");
        Prints(tier, "walked", arity: "1 2 3 ", standard: "1 2 3 ");
    }

    // The clause fixed as the next moves on with the call: a change after
    // its second row sends it on from the third.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void AChangeAfterSomeRows_SendsTheCallOnFromItsNextClause(string tier)
        => Prints(tier, "walked_then_added", arity: "1 2 3 9 ", standard: "1 2 3 ");

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void RetractAndClause_SeeEachClauseAsItIs(string tier)
    {
        Prints(tier, "retracting", arity: "1 2 3 4 ", standard: "1 2 3 ");
        Prints(tier, "clauses", arity: "1 2 2 3 3 ", standard: "1 2 ");
        Prints(tier, "refs", arity: "1 2 2 3 3 ", standard: "1 2 ");
        Prints(tier, "qualified", arity: "1 2 2 3 3 ", standard: "1 2 ");
        Prints(tier, "recs", arity: "1 2 2 3 3 ", standard: "1 2 ");
    }

    // retract/1 and clause/2 go on at the clause after the one they gave,
    // whatever its arguments: with one there, what is added meanwhile is
    // reached; with none, the walk has ended.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void RetractAndClauseWithAKey_GoOnAtTheNextClause(string tier)
    {
        Prints(tier, "retract_keyed", arity: "1 2 ", standard: "1 ");
        Prints(tier, "clause_keyed", arity: "1 2 ", standard: "1 ");
        Prints(tier, "clause_second", arity: "1 2 ", standard: "1 ");
        Prints(tier, "retract_keyed_last", arity: "1 ", standard: "1 ");
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void TheMode_TakesEffectAtTheNextCall(string tier)
    {
        var (e, output) = Engine(tier, arity: false);
        Assert.Equal("1 2 3 4 5 ", Printed(e, output, "set_prolog_flag(arity_compat, true), grow"));
        Assert.Equal("1 2 3 ", Printed(e, output, "set_prolog_flag(arity_compat, false), removed"));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void AClausePutBetweenTwoOthers_IsSeenWhenTheCallHasNotReachedTheOneBefore(string tier)
    {
        Prints(tier, "ahead", arity: "1 2 9 3 ", standard: "1 2 3 ");
        Prints(tier, "replaced", arity: "1 2 7 ", standard: "1 2 3 ");
        Prints(tier, "replaced_next", arity: "1 7 3 ", standard: "1 2 3 ");
        var (e, output) = Engine(tier, arity: true);
        Assert.Equal("1 2 3 ", Printed(e, output, "right_after"));
    }

    // j/2 called enough on Tier-0 for its calls to be answered from its
    // fact table; then its callers compiled when asked.
    private static (PrologEngine Engine, StringWriter Out) Laid(string tier, bool arity)
    {
        var (e, output) = Engine("interpreted", arity);
        Assert.True(e.Query("hot(40).").Success);
        if (tier == "compiled")
        {
            e.FactTables = false;
            e.IlPromotion.Threshold = 1;
            e.IlPromotion.BackgroundCompilation = false;
            Assert.True(e.Query("j(_, _), !.").Success);
            Assert.True(e.IlPromotion.IsPromoted(Fid("j", 2)), "j/2 was not compiled");
        }
        return (e, output);
    }

    // retractall/1 takes them in one pass, and keeps the chain.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void EveryClauseRemovedUnderTheCall_LeadsToTheOnesAddedAfter(string tier)
        => Prints(tier, "all_removed", arity: "1 8 9 ", standard: "1 2 ");

    // Its entry stays linked, and leads to the clauses after it.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void AClauseRemovedWhenTheCallTriesItNext_LeadsToAClauseAddedAfter(string tier)
    {
        Prints(tier, "next_removed", arity: "1 3 ", standard: "1 2 ");
        var (a, aOut) = Laid(tier, arity: true);
        Assert.Equal("a c ", Printed(a, aOut, "removed_then_added"));
        var (s, sOut) = Laid(tier, arity: false);
        Assert.Equal("a b ", Printed(s, sOut, "removed_then_added"));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    [InlineData("compiled")]
    public void ACall_OverAPredicateCalledOften_SeesAClauseAddedAtTheEnd(string tier)
    {
        var (e, output) = Laid(tier, arity: true);
        Assert.Equal("1 2 3 4 5 6 7 8 9 10 5 11 ", Printed(e, output, "laid"));
    }

    // A clause with a first argument of another kind added, and a clause put
    // between two others, while a call is over the predicate.
    [Theory]
    [InlineData("interpreted", "rebuilt", "1 2 3 4 5 6 7 8 9 10 5 foo 11 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("table", "rebuilt", "1 2 3 4 5 6 7 8 9 10 5 foo 11 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("site", "rebuilt", "1 2 3 4 5 6 7 8 9 10 5 foo 11 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "rebuilt_keyed", "a b c ", "a b ")]
    [InlineData("table", "rebuilt_keyed", "a b c ", "a b ")]
    [InlineData("site", "rebuilt_keyed", "a b c ", "a b ")]
    [InlineData("interpreted", "rebuilt_removed", "1 2 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("table", "rebuilt_removed", "1 2 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("site", "rebuilt_removed", "1 2 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "rebuilt_after_removed", "1 3 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("table", "rebuilt_after_removed", "1 3 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("site", "rebuilt_after_removed", "1 3 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "rebuilt_keyed_removed", "a c ", "a b ")]
    [InlineData("table", "rebuilt_keyed_removed", "a c ", "a b ")]
    [InlineData("site", "rebuilt_keyed_removed", "a c ", "a b ")]
    [InlineData("interpreted", "placed", "1 2 12 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("table", "placed", "1 2 12 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("site", "placed", "1 2 12 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "replaced_next_laid", "1 77 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("table", "replaced_next_laid", "1 77 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("site", "replaced_next_laid", "1 77 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt", "1 2 3 4 5 6 7 8 9 10 5 foo 11 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt_keyed", "a b c ", "a b ")]
    [InlineData("compiled", "rebuilt_removed", "1 2 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt_after_removed", "1 3 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt_keyed_removed", "a c ", "a b ")]
    [InlineData("compiled", "placed", "1 2 12 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "replaced_next_laid", "1 77 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    public void ACallOverAPredicateChangedInItsMiddle_SeesEachClauseAsItIs(string tier, string goal, string arity,
        string standard)
    {
        var (a, aOut) = Laid(tier, arity: true);
        Assert.Equal(arity, Printed(a, aOut, goal));
        var (s, sOut) = Laid(tier, arity: false);
        Assert.Equal(standard, Printed(s, sOut, goal));
    }

    // A fact that holds a term twice in one argument: the call takes a part
    // of it, and with the mode sees the fact added before it reached the last.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("table")]
    [InlineData("site")]
    public void AFactThatHoldsATermTwice_AnswersForAPartOfIt(string tier)
    {
        const string goal = """
            forall(member(N, [1, 2]), (X = g(N, 2), assertz(held(f(X, h(X, N)), src(N, _))))),
            ( between(1, 40, _), held(zz, _), fail ; true ),
            ( held(f(_, H), src(M, _)), write(M - H), write(' '), M == 1,
              Y = g(3, 2), assertz(held(f(Y, h(Y, 3)), src(3, _))), fail
            ; true )
            """;
        const string two = "1-h(g(1,2),1) 2-h(g(2,2),2) ";
        foreach (bool arity in new[] { true, false })
        {
            var (e, output) = Engine(tier, arity);
            e.ConsultString(":- dynamic(held/2).");
            long answered = e.FactCallsAnswered;
            Assert.Equal(arity ? two + "3-h(g(3,2),3) " : two, Printed(e, output, goal));
            if (tier != "interpreted") Assert.True(e.FactCallsAnswered > answered, "no call was answered from a fact table");
        }
    }
}
