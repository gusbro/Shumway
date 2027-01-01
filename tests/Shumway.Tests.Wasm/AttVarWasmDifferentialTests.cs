using Shumway.Builtins;
using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Wasm;

/// <summary>The attributed-variable corpus of the IL differential, run
/// against the WASM tier with Tier-0 as the oracle. An attvar cell exists
/// only at its home — Deref does not follow AttVar — so a tier that copies
/// one leaves an orphan the attribute machinery cannot see; the probe scans
/// for exactly that after every shape.</summary>
public sealed class AttVarWasmDifferentialTests(ITestOutputHelper o, ClpfdEnginePair clpfd)
    : IClassFixture<ClpfdEnginePair>
{
    private static readonly object _regLock = new();
    private static bool _registered;

    private static void EnsureProbe()
    {
        lock (_regLock)
        {
            if (_registered) return;
            StandardBuiltins.EnsureRegistered();
            BuiltinsRegistry.Register("$orphan_attvar", 1,
                engine => engine.UnifyRegisterWithCell(
                    0, Cell.Int(engine.FindOrphanAttVar())));
            _registered = true;
        }
    }

    private const string Corpus = """
        :- use_module(library(coroutining)).
        :- public samep/2.
        :- public wrap/2.
        :- public unwrap/2.
        :- public through/3.
        :- public twice/2.
        samep(X, X).
        wrap(X, w(X)).
        unwrap(w(X), X).
        through(X, Y, p(X, Y)).
        twice(X, pair(X, X)).
        stale_v(b(2), 3).
        stale_t(b(X), X).
        stale_t(d, e).
        stale_t(b(2), 3).
        stale_b(Y) :- freeze(Z, true), functor(Z, f, 0), Y = a.
        stale_b(Y) :- X = h(1, 2, 3, 4), Y = done(X).
        stale_c(N) :- freeze(Z, true), functor(Z, f, 0), N > 1.
        stale_c(N) :- X = h(1, 2, 3, N), X = h(_, _, _, 0).
        :- public wake_bl/3.
        :- public wake_pg/2.
        :- public wake_pq/2.
        :- public wake_pm/2.
        :- public wake_gt/2.
        :- public wake_gtx/2.
        wake_bl(X, Z, L) :- X = a, atom_length(Z, L).
        wake_pg(a, W) :- atom(W), !.
        wake_pg(_, no).
        wake_q(a, W) :- atom(W).
        wake_q(_, 1).
        wake_pq(X, W) :- wake_q(X, W), !.
        wake_pq(_, 2).
        wake_mem(X, [X|_]).
        wake_mem(X, [_|T]) :- wake_mem(X, T).
        wake_pm(X, L) :- wake_mem(X, L), !.
        wake_pm(_, none).
        wake_gt(a, Y) :- Y > 2.
        wake_gtx(a, Y) :- Y * 2 + 1 > 5.
        :- public wake_g/1.
        :- public wake_cut/1.
        wake_walk(stop, L, L).
        wake_walk(go, [_|T], R) :- wake_walk(go, T, R).
        wake_g(L) :- wake_walk(go, L, _), !.
        wake_g([z|_]).
        wake_line(['\n'|T], T) :- !.
        wake_line([_|T], R) :- wake_line(T, R).
        wake_cut(L) :- wake_line(L, R), !, wake_cut(R).
        wake_cut([]).
        :- public sortp/2.
        :- public msortp/2.
        :- public appendp/3.
        :- public univp/2.
        sortp(L, S) :- sort(L, S).
        msortp(L, S) :- msort(L, S).
        appendp(A, B, C) :- append(A, B, C).
        univp(T, L) :- T =.. L.
        :- public attr_all/1.
        :- public mkp/2.
        attr_all([]).
        attr_all([V|Vs]) :- put_attr(V, m2, a), attr_all(Vs).
        mkp(Vs, A) :- A =.. [s|Vs].
        :- public attr_args/1.
        attr_args(T) :- T =.. [_|As], attr_all(As).
        :- public park_k/1.
        :- public park_s/2.
        :- public park_l/2.
        :- public park_n/2.
        :- public park_nl/2.
        park_k(a).
        park_k(b).
        park_s(f(Y), Y).
        park_l([H|_], H).
        park_n(g(f(Y)), Y).
        park_nl(g([H|_]), H).
        :- dynamic rp/1.
        :- public rp_set/0.
        :- public rp_first/1.
        :- public rp_past/2.
        :- public rp_all/1.
        rp_set :- retractall(rp(_)), assertz(rp(1)), assertz(rp(2)), assertz(rp(3)).
        rp_first(X) :- retract(rp(X)), !.
        rp_past(X, N) :- retract(rp(X)), X > N, !.
        rp_all(X) :- retractall(rp(X)).
        """;

    public static TheoryData<string, string> Shapes() => new()
    {
        { "put_attr(X, m2, hello), samep(X, Y), get_attr(Y, m2, V), V == hello.",
          "get_value: attvar as the bound side" },
        { "put_attr(X, m2, hello), samep(Y, X), get_attr(Y, m2, V), V == hello.",
          "get_value: attvar as the free side" },
        { "put_attr(X, m2, hello), wrap(X, W), unwrap(W, Y), get_attr(Y, m2, V), V == hello.",
          "unify_variable / unify_value through a structure" },
        { "put_attr(X, m2, a), twice(X, P), P = pair(A, B), get_attr(A, m2, V), get_attr(B, m2, W), V == W.",
          "one attvar reaching two argument positions" },
        { "put_attr(X, m2, a), through(X, X, T), T = p(L, R), L == R.",
          "the same attvar twice in one build" },
        { "put_attr(X, m2, a), samep(X, Y), put_attr(Y, m2, b), get_attr(X, m2, V), V == b.",
          "writing the attribute through the alias" },
        { "put_attr(X, m2, a), del_attr(X, m2), samep(X, Y), ( get_attr(Y, m2, _) -> fail ; true ).",
          "del_attr then alias" },
        { "put_attr(X, m2, a), copy_term(X, Y), ( get_attr(Y, m2, _) -> fail ; true ).",
          "a copy drops attributes (engine rule)" },
        { "dif(X, a), samep(X, Y), Y = b.",
          "dif through get_value, satisfied" },
        { "dif(X, a), samep(X, Y), ( Y = a -> fail ; true ).",
          "dif through get_value, violated" },
        { "freeze(X, true), samep(X, Y), Y = 1, X == 1.",
          "freeze woken through the alias" },
        { "freeze(X, fail), samep(X, Y), ( Y = 1 -> fail ; true ).",
          "a woken goal that fails undoes the binding" },
        { "put_attr(X, m2, a), findall(Z, samep(X, Z), [_]).",
          "attvar through findall's copy" },
        { "put_attr(X, m2, a), samep(X, Y), '$orphan_attvar'(O), O == -1.",
          "no orphan after aliasing" },
        { "(freeze(Z, true), stale_v(b(k), Z) ; W = alt), W == alt.",
          "a head binds a frozen variable and fails: its wake goes with it" },
        { "findall(Z, (freeze(Z, true), stale_t(b(k), Z)), L), L == [k].",
          "the last clause binds a frozen variable and fails" },
        { "stale_b(done(X)), X == h(1, 2, 3, 4).",
          "a builtin's wake, then a failure inside the tier: the retry builds over the home" },
        { "stale_c(0).",
          "a builtin's wake, then an inline comparison fails before any wake check" },
        { "findall(L, (freeze(X, (Z = hello ; Z = hi)), wake_bl(X, Z, L)), Ls).",
          "a binding, then a builtin: the woken goal runs before it" },
        { "findall(W, (freeze(X, W = yes), wake_pg(X, W)), Ws).",
          "a guard's head binds, then a builtin in the guard" },
        { "findall(W, (freeze(X, wake_mem(W, [1, yes])), wake_pq(X, W)), Ws).",
          "a guard's callee binds, then a builtin in the callee; the woken goal has alternatives" },
        { "findall(W, (freeze(X, W = 1), wake_pq(X, W)), Ws).",
          "a guard's callee binds, the woken goal fails the builtin: the callee's next clause" },
        { "findall(X, (freeze(X, X \\== a), wake_pm(X, [a, b, c])), Xs).",
          "memberchk: the woken goal fails at the callee's proceed" },
        { "findall(Y, (freeze(X, wake_mem(Y, [1, 3])), wake_gt(X, Y)), Ys).",
          "a comparison waits for the woken goal, and fails back into its alternatives" },
        { "findall(Y, (freeze(X, wake_mem(Y, [1, 3])), wake_gtx(X, Y)), Ys).",
          "the same with an expression" },
        { "findall(A-R, (freeze(L, L = [a]), time_out((wake_g(L) -> A = yes ; A = no), 3000, R)), As).",
          "a guard's callee walks a frozen list: its tail call wakes" },
        { "findall(R, ('$lazy_freeze'(L, partial_string(\"ab\\n\", L, [])), time_out(wake_cut(L), 3000, R)), Rs).",
          "a guard's callee binds a lazy list: its neck cut wakes" },
        { "freeze(X, true), park_s(X, 1), X == f(1).",
          "a head structure binds a frozen variable younger than HB" },
        { "freeze(X, true), park_l(X, 2), X = [H|_], H == 2.",
          "a head list binds a frozen variable" },
        { "freeze(X, true), park_n(g(X), 3), X == f(3).",
          "a structure nested in a head binds a frozen variable (read mode)" },
        { "freeze(X, true), park_nl(g(X), 4), X = [H|_], H == 4.",
          "a list nested in a head binds a frozen variable (read mode)" },
        { "findall(X, (freeze(X, true), park_k(X)), L), L == [a, b].",
          "a head constant binds a frozen variable older than HB, and again after the retry" },
        { "findall(X-W, (freeze(X, W = woke), park_k(X)), L).",
          "each clause's binding wakes the goal once" },
        { "freeze(X, fail), ( park_k(X) -> R = yes ; R = no ), R == no.",
          "the woken goal fails both clauses' bindings" },
        { "freeze(X, true), put_attr(X, m2, z), findall(X, park_k(X), L), L == [a, b].",
          "a variable with two modules steps aside, and still wakes" },
        { "freeze(X, true), park_k(X), '$orphan_attvar'(O), O == -1.",
          "no orphan after a binding the module made" },
    };

    /// <summary>An attvar whose home is a list cell or an argument slot, handed
    /// back by a builtin that builds a new term: the element is the variable.
    /// A copy fails these on both tiers alike, so agreeing is not enough; and
    /// the copy is gone with the failure, so the orphan probe cannot see it.
    /// </summary>
    public static TheoryData<string, string> KeptVariableShapes() => new()
    {
        { "L = [X], put_attr(X, m2, a), sortp(L, [A]), A == X, get_attr(A, m2, V), V == a.",
          "sort/2 keeps an attvar that lives in a list cell" },
        { "L = [X, b], put_attr(X, m2, a), msortp(L, [A, _]), A == X, get_attr(A, m2, V), V == a.",
          "msort/2 keeps an attvar that lives in a list cell" },
        { "L = [X], put_attr(X, m2, a), appendp(L, [b], [A, _]), A == X, get_attr(A, m2, V), V == a.",
          "append/3 keeps an attvar that lives in a list cell" },
        { "T = f(X), put_attr(X, m2, a), univp(T, [_, A]), A == X, get_attr(A, m2, V), V == a.",
          "=../2 keeps an attvar that lives in an argument slot" },
        { "length(Vs, 2), attr_all(Vs), mkp(Vs, T), Vs = [X|_], arg(1, T, A), A == X, get_attr(A, m2, V), V == a.",
          "=../2 building a term from list cells that are the attvars' homes" },
        { "length(L, 1), attr_all(L), univp(L, [_, A, _]), L = [X], A == X, get_attr(A, m2, V), V == a.",
          "=../2 taking apart a cons whose head is the attvar's home" },
        { "functor(T, g, 2), attr_args(T), univp(T, [_, A, _]), arg(1, T, X), A == X, get_attr(A, m2, V), V == a.",
          "=../2 taking apart a compound whose argument slots are the attvars' homes" },
    };

    /// <summary>A clause goes only when the goals its match wakes succeed.</summary>
    public static TheoryData<string, string> RetractShapes() => new()
    {
        { "rp_set, freeze(X, X =:= 2), rp_first(X), X == 2, findall(Y, rp(Y), L), L == [1,3].",
          "retract/1 before a cut, the first match refused" },
        { "rp_set, freeze(X, true), rp_past(X, 1), X == 2, findall(Y, rp(Y), L), L == [3].",
          "retract/1 before a comparison compiled in line" },
        { "rp_set, freeze(X, X =:= 2), rp_all(X), findall(Y, rp(Y), L), L == [1,3].",
          "retractall/1, all but one refused" },
        { "rp_set, rp_all(2), findall(Y, rp(Y), L), L == [1,3], rp_all(_), \\+ rp(_).",
          "retractall/1 with nothing to wake" },
    };

    private static PrologEngine Tier0()
    {
        EnsureProbe();
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Corpus);
        return e;
    }

    // One module per predicate, as the browser's lazy mode builds them:
    // reinstalling one group of every member on each promotion recompiled
    // the whole library once per predicate it promoted.
    private static (PrologEngine Engine, List<WasmGroupMember> Members) Wasm()
    {
        EnsureProbe();
        var (engine, members, _) = TieredEngine.BuildWithWorld(Corpus);
        return (engine, members);
    }

    private static (bool Ok, string Detail) Run(PrologEngine e, string goal)
    {
        try
        {
            var r = e.Query(goal);
            if (!r.Success) return (false, "fail");
            var parts = new List<string>();
            foreach (var (name, value) in r.Bindings) parts.Add($"{name}={value}");
            parts.Sort(System.StringComparer.Ordinal);
            return (true, string.Join(",", parts));
        }
        catch (System.Exception ex)
        {
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Tier0AndWasmAgree(string goal, string what) => Agree(goal, what, mustSucceed: false);

    [Theory]
    [MemberData(nameof(KeptVariableShapes))]
    public void BothTiersHandBackTheVariable(string goal, string what) => Agree(goal, what, mustSucceed: true);

    [Theory]
    [MemberData(nameof(RetractShapes))]
    public void AClauseStaysWhenAGoalItsMatchWakesFails(string goal, string what) => Agree(goal, what, mustSucceed: true);

    private void Agree(string goal, string what, bool mustSucceed)
    {
        var t0 = Tier0();
        var (w, members) = Wasm();

        WasmTierDelegate.DiagOrphanScan = true;
        try
        {
            _ = Run(w, goal);                  // warm: promote what the goal calls
            var a = Run(t0, goal);
            var b = Run(w, goal);
            o.WriteLine($"{what}\n  tier0: {a.Ok} {a.Detail}\n  wasm : {b.Ok} {b.Detail}"
                + $"\n  group: [{string.Join(" ", MemberNames(members))}]");
            Assert.Equal(a.Ok, b.Ok);
            Assert.Equal(a.Detail, b.Detail);
            Assert.False(a.Detail.Contains("Exception"), $"tier0 raised: {a.Detail}");
            if (mustSucceed) Assert.True(a.Ok, $"both tiers failed: {what}");

            // Anti-vacuity: a goal calling a corpus predicate must have run on
            // the tier, or this compares Tier-0 with Tier-0.
            bool callsCorpus = goal.Contains("samep(") || goal.Contains("wrap(")
                || goal.Contains("unwrap(") || goal.Contains("through(")
                || goal.Contains("twice(") || goal.Contains("stale_") || goal.Contains("wake_")
                || goal.Contains("sortp(") || goal.Contains("appendp(") || goal.Contains("univp(")
                || goal.Contains("mkp(") || goal.Contains("park_");
            if (callsCorpus) Assert.NotEmpty(members);
        }
        finally { WasmTierDelegate.DiagOrphanScan = false; }

        foreach (var (label, engine) in new[] { ("tier0", t0), ("wasm", w) })
        {
            var probe = engine.Query("'$orphan_attvar'(O).");
            Assert.True(probe.Success, $"{label}: the probe must answer");
            Assert.Equal("-1", probe.Bindings["O"].ToString());
        }
    }

    /// <summary>The reported shape: a constraint library with its own hook,
    /// promoted whole, with the wakeup drain running on the tier. This is
    /// what crashed with "reserved_invalid opcode ... bytecode corruption"
    /// before the engine stopped moving addresses on a consult.</summary>
    public static TheoryData<string, string> ClpfdShapes() => new()
    {
        { "X in 1..3.", "a domain, nothing woken" },
        { "X in 1..3, X #> 1.", "a propagator on a domain" },
        { "X in 1..3, X #> 1, X = 2.", "binding an attvar the library owns" },
        { "X in 1..3, X #> 1, ( X = 1 -> fail ; true ).", "a binding the constraint vetoes" },
        { "X in 1..3, Y in 1..3, X #< Y, X = 1, Y = 2.", "two constrained variables" },
        { "X in 1..3, X #> 1, findall(V, (member(V, [1,2,3]), V #>= X), L), L == [2,3].",
          "the constraint inside findall" },
        { "length(Qs, 4), Qs ins 1..4, all_distinct(Qs), labeling([], Qs), Qs = [_,_,_,_].",
          "all_distinct plus labeling" },
        { "length(L, 2), L ins 0..1, msort(L, [A, _]), ( A = 5 -> fail ; true ).",
          "a sorted domain variable keeps its domain" },
        { "catch((X in 0..1, X = b), error(type_error(integer, V), _), true), V == b.",
          "binding a domain variable to an atom is a type error" },
        { "X in 1..3 \\/ 7..9, fd_size(X, S), S == 6, fd_dom(X, D), D == (1..3 \\/ 7..9).",
          "a union domain and the reflection predicates" },
        { "X in 1..9, X #\\= 5, X #> 3, fd_inf(X, I), fd_sup(X, H), I-H == 4-9.",
          "bounds read back after propagation" },
        { "X in 0..20, X mod 7 #= 2, fd_inf(X, L), fd_sup(X, H), L-H == 2-16.",
          "a remainder narrows the dividend" },
        { "X in -10..10, Y in -3..3, X div Y #= Q, X = -7, Y = 2, Q == -4.",
          "a variable divisor, decided by its bindings" },
        { "X in 1..3, Y in 1..3, \\+ (X #\\= Y, X = Y).",
          "aliasing what a disequality keeps apart fails" },
        { "X in 1..9, Y in 1..9, abs(X - Y) #\\= 2, X = 5, fd_dom(Y, D), D == (1..2 \\/ 4..6 \\/ 8..9).",
          "abs(X - Y) #\\= C takes both values out" },
        { "element(N, [3,5,7], V), V #> 4, findall(N-V, label([N,V]), S), S == [2-5,3-7], length(C, 4), circuit(C), findall(C, label(C), Cs), length(Cs, 6).",
          "element/3 and circuit/1 labeled" },
        { "[X,Y] ins 1..3, X #\\= Y, findall(X-Y, labeling([min(X+Y)], [X,Y]), L), L == [1-2,2-1,1-3,3-1,2-3,3-2].",
          "labeling with min(Expr), best first" },
        { "S in 0..10, cumulative([task(2,3,_,1,_), task(S,2,_,1,_)]), fd_dom(S, D), D == (0 \\/ 5..10), findall(S, label([S]), Ss), Ss == [0,5,6,7,8,9,10].",
          "cumulative/1 keeps a task off a busy stretch" },
        { "X in 0..5, findall(R, if_(X #< 3, R = lt, R = ge), Rs), Rs == [ge, lt].",
          "if_/3 on a reified clpfd comparison" },
        { "tfilter(dif(a), [a,b,X], L), L = [b, Y], Y == X, \\+ X = a.",
          "tfilter/3 with dif/3, an answer with its constraint" },
        { "@L #= N, L = [a|T], fd_inf(N, I), I == 1, T = [b], N == 2.",
          "@L: the list grows, the length follows" },
        { "@L #> N, N #> 5, L = [_,_,_,_,_,_,_|T], var(T), @L #=< 7, T == [], N == 6.",
          "@L: the length narrows, the list grows and closes" },
        { "@A #= @B, A = [x,y], B = [_|T], T = [_], findall(L, (@L #= M, M in 1..2, label([M])), Ls), Ls = [[_],[_,_]].",
          "@A #= @B as same_length/2, and labeling the length" },
    };

    internal static (PrologEngine Tier0, PrologEngine Wasm, List<WasmGroupMember> Members) ClpfdEngines()
    {
        const string prog = ":- use_module(library(clpfd)).\n:- use_module(library(reif)).";
        EnsureProbe();
        var t0 = new PrologEngine();
        t0.IlPromotion.Threshold = 0;
        t0.ConsultString(prog);

        var (w, members) = Wasm();
        w.ConsultString(prog);
        return (t0, w, members);
    }

    [Theory]
    [MemberData(nameof(ClpfdShapes))]
    public void Tier0AndWasmAgreeOnClpfd(string goal, string what)
    {
        var (t0, w, members) = clpfd.Engines;

        WasmTierDelegate.DiagOrphanScan = true;
        try
        {
            _ = Run(w, goal);
            var a = Run(t0, goal);
            var b = Run(w, goal);
            o.WriteLine($"{what} :: tier0={a.Ok} {a.Detail} :: wasm={b.Ok} {b.Detail}"
                + $" :: group members={members.Count}");
            Assert.Equal(a.Ok, b.Ok);
            Assert.Equal(a.Detail, b.Detail);
            Assert.False(a.Detail.Contains("Exception"), $"tier0 raised: {a.Detail}");
            Assert.True(a.Ok, $"both tiers failed: {what}");
            // The library must actually be on the tier, or this proves nothing.
            Assert.True(members.Count > 5,
                $"expected the library in the group, saw {members.Count}");
        }
        finally { WasmTierDelegate.DiagOrphanScan = false; }

        foreach (var (label, engine) in new[] { ("tier0", t0), ("wasm", w) })
        {
            var probe = engine.Query("'$orphan_attvar'(O).");
            Assert.True(probe.Success, $"{label}: the probe must answer");
            Assert.Equal("-1", probe.Bindings["O"].ToString());
        }
    }

    private static List<string> MemberNames(List<WasmGroupMember> members)
    {
        var names = new List<string>();
        foreach (var m in members)
        {
            var (aid, ar) = FunctorTable.Lookup(m.Predicate.FunctorId);
            names.Add($"{AtomTable.GetById(aid)?.Name}/{ar}");
        }
        return names;
    }
}

/// <summary>The two engines of the clpfd shapes, built once for the class.
/// Building them is what a case cost: both load clpfd and reif, and the
/// tiered one compiles every library predicate a goal reaches to a module of
/// its own. Safe to share because the shapes only ask: none asserts,
/// retracts or consults, and the compared run of each comes after a run
/// that promoted what it calls, as it did with engines of its own. Built on
/// first use, so the other theories of the class do not pay for it.</summary>
public sealed class ClpfdEnginePair
{
    private readonly Lazy<(PrologEngine Tier0, PrologEngine Wasm, List<WasmGroupMember> Members)> _engines =
        new(AttVarWasmDifferentialTests.ClpfdEngines);

    internal (PrologEngine Tier0, PrologEngine Wasm, List<WasmGroupMember> Members) Engines => _engines.Value;
}
