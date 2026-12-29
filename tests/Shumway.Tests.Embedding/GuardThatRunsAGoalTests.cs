using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-031: a guard whose builtin may run a goal, or collect the
/// heap, keeps its choice point. Its cut and the collection drop the guard's
/// trail entries, so a guard that kept its alternative in IL locals failed
/// with its bindings still made. Tier-0 is the oracle.</summary>
public sealed class GuardThatRunsAGoalTests
{
    private const string Program = @"
:- public by_print/2, by_format/2, by_write_term/2, by_collection/2, in_a_condition/2,
          in_a_callee/2, in_a_deep_callee/2, in_a_tail/2, fact_like/2, fact_prints/2, list/2, warm/1.
:- dynamic(portray/1).
portray(tick) :- z(X), X > 0, !, write(tick).
z(1). z(2).

by_print([], V) :- print(tick), nonvar(V), !.
by_print(_, _).
by_format([], V) :- format('~p', [tick]), nonvar(V), !.
by_format(_, _).
by_write_term([], V) :- write_term(tick, [portrayed(true)]), nonvar(V), !.
by_write_term(_, _).
by_collection([], V) :- garbage_collect, nonvar(V), !.
by_collection(_, _).

in_a_condition(X, R) :- ( X = [], print(tick), R == bound -> true ; R = X ).
in_a_callee(X, V) :- says(X), nonvar(V), !.
in_a_callee(_, _).
says([]) :- print(tick).
in_a_deep_callee(X, V) :- says_on(X), nonvar(V), !.
in_a_deep_callee(_, _).
says_on([H|_]) :- !, H = x.
says_on(X) :- says(X), X = [].
in_a_tail(X, V) :- says_last(X), nonvar(V), !.
in_a_tail(_, _).
says_last([H|_]) :- H == x, !.
says_last(X) :- X = [], says(X).

% No cut: the head is the guard, and the clause after it is a solution.
fact_like(f(a), c) :- garbage_collect.
fact_like(_, a).
fact_prints(f(a), c) :- print(tick).
fact_prints(_, a).

list(0, []) :- !.
list(N, [f(N)|T]) :- N1 is N - 1, list(N1, T).

warm(0) :- !.
warm(N) :-
    by_print(_, _), by_format(_, _), by_write_term(_, _), by_collection(_, _),
    in_a_condition(_, _), in_a_callee(_, _), in_a_deep_callee(_, _), in_a_tail(_, _), fact_like(_, _), fact_prints(_, _),
    N1 is N - 1, warm(N1).
";

    private static PrologEngine Engine(Adr031CpFreeGuardTests.Mode m)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        if (m == Adr031CpFreeGuardTests.Mode.Tier1Bundle)
        {
            byte[] bytes = BundleWriter.ToBytes(new Bundle(new[] { new BundleEntry("guardgoal", Program) }),
                includeCompiledBytecode: true, includeCompiledIl: true);
            e.LoadBundle(BundleReader.FromBytes(bytes));
            return e;
        }
        e.IlPromotion.Threshold = m == Adr031CpFreeGuardTests.Mode.Tier0 ? 0 : 1;
        e.ConsultString(Program);
        if (m != Adr031CpFreeGuardTests.Mode.Tier0) Assert.True(e.Query("warm(3000).").Success);
        return e;
    }

    public static TheoryData<Adr031CpFreeGuardTests.Mode> Modes => Adr031CatchInGuardTests.Modes;

    [Theory]
    [MemberData(nameof(Modes))]
    public void AGuardThatFails_UndoesItsBindings(Adr031CpFreeGuardTests.Mode m)
    {
        var e = Engine(m);
        foreach (string p in new[] { "by_print", "by_format", "by_write_term", "by_collection", "in_a_callee",
            "in_a_deep_callee", "in_a_tail" })
            Assert.True(e.Query($"list(3, _), {p}(X, _), var(X).").Success, p);
        Assert.True(e.Query("in_a_condition(X, R), var(X), R == X.").Success);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AClauseThatIsItsHeadAndSuchABuiltin_KeepsTheSolutionsAfterIt(Adr031CpFreeGuardTests.Mode m)
    {
        var e = Engine(m);
        foreach (string p in new[] { "fact_like", "fact_prints" })
            Assert.True(e.Query($"findall(A-B, {p}(B, A), [c-f(a), a-V]), var(V).").Success, p);
    }
}
