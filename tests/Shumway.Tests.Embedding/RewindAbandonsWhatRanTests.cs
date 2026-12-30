using System;
using System.Collections.Generic;
using System.Linq;
using Shumway.Embedding;
using Shumway.Embedding.Debugging;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-035 D5+: Set Next Statement backwards leaves the goals after
/// the target as an exception would. A choice point of a builtin does not run
/// again, a solution findall/3 had collected is not in the next one's list, and
/// the cleanup of a scope that is left runs before the program goes on.</summary>
[Collection("debugger")]
public sealed class RewindAbandonsWhatRanTests
{
    // The directive DebugEngine puts first is line 1.
    private const string Program =
        ":- dynamic([f/1, seen/1]).\n" +                    // 2
        "f(1). f(2). f(3).\n" +
        "q(1). q(2). q(3).\n" +
        "note(X) :- assertz(seen(X)).\n" +
        "t :-\n" +                                                 // 6
        "    note(start),\n" +
        "    retract(f(X)),\n" +
        "    note(retracted(X)),\n" +
        "    q(Y),\n" +                                            // 10
        "    Y > 5.\n" +
        "t :- note(t2).\n" +
        "u(L) :-\n" +                                              // 13
        "    note(a),\n" +
        "    findall(X, gen(X), L),\n" +
        "    note(L).\n" +
        "gen(X) :- q(X),\n" +                                      // 17
        "    note(g(X)).\n" +
        "v :-\n" +                                                 // 19
        "    note(a),\n" +
        "    setup_call_cleanup(true, inner, note(cleanup)),\n" +
        "    note(after).\n" +
        "inner :- note(in),\n" +                                   // 23
        "    note(in2).\n" +
        "seen(G, S) :- retractall(seen(_)), G, findall(X, seen(X), S).\n" +
        "left(L) :- findall(X, f(X), L).\n" +
        "k :- b_setval(rewound, a),\n" +                           // 27
        "    note(k),\n" +
        "    b_getval(rewound, X),\n" +
        "    note(X),\n" +                                         // 30
        "    numlist(1, 9000, L), maplist(b_setval(rewound), L),\n" +
        "    note(end).\n";

    // The trail is compacted between the target and the stop: the value the
    // target had is still there to go back to.
    [Fact]
    public void AGlobalVariableWrittenManyTimes_HasTheValueItHadAtTheTarget()
        => Assert.Equal("[k,a,a,end]", Run("seen(k, R)", 32, 1, 29));

    // Runs goal with a breakpoint at line; the moves are made at the hit given,
    // each on the first frame, from the top, that takes it.
    private static string Run(string goal, int line, int hit, params int[] moves)
    {
        var engine = new PrologEngine();
        engine.ConsultString(":- set_prolog_flag(compile_mode, debug).\n" + Program);
        engine.QueryAll("set_prolog_flag(debug_lco, off).").ToList();
        Assert.True(engine.AddBreakpoint("<string>", line) > 0);
        int stops = 0;
        var refused = new List<string>();
        var session = new DebugService(engine, (s, e) =>
        {
            if (++stops == hit)
                foreach (int target in moves)
                {
                    string answer = "";
                    int frame = 0;
                    do answer = s.SetNextStatement(frame++, target);
                    while (answer != "" && frame < 5);
                    if (answer != "") refused.Add(target + ": " + answer);
                }
            s.Resume(StepMode.Continue);
        });
        engine.AttachDebugSession(session);
        var solution = engine.QueryAll(goal + ", with_output_to(atom(A), writeq(R)).").ToList();
        engine.AttachDebugSession(null);
        Assert.Empty(refused);
        Assert.True(stops >= hit, "stopped " + stops + " times");
        return Assert.Single(solution).Bindings["A"].ToString()!.Trim('\'');
    }

    [Theory]
    // No move, then: back before the retract and forward past it, and back to
    // each of the two goals before the stop.
    [InlineData("[start,retracted(1),retracted(2),retracted(3),t2]-[]", new int[0])]
    [InlineData("[start,t2]-[2,3]", new[] { 7, 10 })]
    [InlineData("[start,start,retracted(2),retracted(3),t2]-[]", new[] { 7 })]
    [InlineData("[start,retracted(2),retracted(3),t2]-[]", new[] { 8 })]
    public void ABuiltinsChoicePointDoesNotRunAgain(string seen, int[] moves)
        => Assert.Equal(seen, Run("seen(once(t), S), left(L), R = S-L", 9, 1, moves));

    [Fact]
    public void ACollectedSolutionIsNotTheNextFindalls()
        => Assert.Equal("[[1,2,3]]", Run("findall(L, u(L), R)", 18, 3, 14));

    [Theory]
    [InlineData("[a,in,in2,cleanup,after]", new int[0])]
    [InlineData("[a,in,cleanup,after]", new[] { 20, 22 })]
    [InlineData("[a,in,cleanup,a,in,in2,cleanup,after]", new[] { 20 })]
    public void TheCleanupOfAScopeThatIsLeftRunsFirst(string seen, int[] moves)
        => Assert.Equal(seen, Run("seen(v, R)", 24, 1, moves));
}
