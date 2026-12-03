using System;
using System.Collections.Generic;
using System.Linq;
using Shumway.Embedding;
using Shumway.Embedding.Debugging;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Embedding;

/// <summary>
/// ADR-035 — residual constraints of attributed variables at a stop.
///
/// <para>An attributed variable's Locals value is a bare <c>_G</c> name; what the user
/// wants to see is the projection the REPL prints for an answer — <c>X in 6..9</c>. The
/// debug service transplants the suspended activation's attributed variables into a
/// nested evaluation and runs the standard <c>attribute_goals</c> projection there, so a
/// stop's frames carry per-variable residual rows, and an Immediate-window goal sees the
/// frame variables with their constraints.</para>
/// </summary>
[Collection("debugger")]
public class Adr035ResidualTests
{
    private readonly ITestOutputHelper _log;

    public Adr035ResidualTests(ITestOutputHelper log) => _log = log;

    private static PrologEngine DebugEngine(string program)
    {
        var engine = new PrologEngine();
        engine.ConsultString(":- set_prolog_flag(compile_mode, debug).\n" + program);
        engine.QueryAll("set_prolog_flag(debug_lco, off).").ToList();
        return engine;
    }

    private List<DebugStopEvent> Walk(
        PrologEngine engine, string goal, params StepMode[] steps)
    {
        var stops = new List<DebugStopEvent>();
        int next = 0;
        var svc = new DebugService(engine, (s, e) =>
        {
            stops.Add(e);
            if (next < steps.Length) s.Resume(steps[next++]);
        });
        engine.AttachDebugSession(svc);
        engine.QueryAll(goal).ToList();
        engine.AttachDebugSession(null);

        foreach (var s in stops)
            _log.WriteLine($"{s.Reason,-10} {s.Goal,-10} {s.File}:{s.Line}  vars=["
                + string.Join(", ", s.Variables.Select(v => $"{v.Name}={v.Value}"))
                + "]  residuals=["
                + string.Join("; ", s.Frames.Count > 0
                    ? s.Frames[0].Residuals.Select(r => $"{r.Name}: {r.Goals}")
                    : Enumerable.Empty<string>())
                + "]");
        return stops;
    }

    private static string ResidualOf(DebugStopEvent stop, string name) =>
        stop.Frames[0].Residuals.First(r => r.Name == name).Goals;

    [Fact]
    public void ClpfdDomainsShowAsResidualRows()
    {
        //   3: p(X, Y) :-
        //   4:     X in 1..9, X #< Y, Y in 3..7,
        //   5:     mark(X, Y).
        //   6: mark(_, _).
        var engine = DebugEngine("""
            :- use_module(library(clpfd)).
            p(X, Y) :-
                X in 1..9, X #< Y, Y in 3..7,
                mark(X, Y).
            mark(_, _).
            """);
        engine.AddBreakpoint("<string>", 5);

        var stop = Walk(engine, "p(A, B).")[0];

        string x = ResidualOf(stop, "X");
        Assert.Contains("in", x);
        Assert.Contains("X", x);
        // The cross-variable propagator is shown once, under its first variable, and it
        // names the sibling by the frame's own name — the transplant carried Y's
        // attributes along with X's.
        Assert.Contains("#<", x);
        Assert.Contains("Y", x);
        string y = ResidualOf(stop, "Y");
        Assert.Contains("in", y);
    }

    [Fact]
    public void DifAndFreezeShowAsResiduals()
    {
        var engine = DebugEngine("""
            :- use_module(library(coroutining)).
            p(X, Y, Z) :-
                dif(X, Y), freeze(Z, true),
                mark(X, Y, Z).
            mark(_, _, _).
            """);
        engine.AddBreakpoint("<string>", 5);

        var stop = Walk(engine, "p(A, B, C).")[0];

        var rows = stop.Frames[0].Residuals;
        Assert.Contains(rows, r => r.Goals.Contains("dif"));
        Assert.Contains(rows, r => r.Goals.Contains("freeze") || r.Goals.Contains("frozen"));
    }

    [Fact]
    public void AFrameWithNoAttributedVariablesCarriesNoResiduals()
    {
        var engine = DebugEngine("""
            p(X) :-
                X = plain,
                mark(X).
            mark(_).
            """);
        engine.AddBreakpoint("<string>", 3);

        var stop = Walk(engine, "p(A).")[0];

        Assert.Empty(stop.Frames[0].Residuals);
    }

    [Fact]
    public void AThrowingProjectionHookDegradesToNoConstraintsNotABrokenStop()
    {
        // attribute_goals/4 is the dynamic dispatcher every library joins; a hook that
        // throws must cost the constraints display, never the stop.
        var engine = DebugEngine("""
            p(X) :-
                put_attr(X, boommod, payload),
                mark(X).
            mark(_).
            """);
        engine.QueryAll("assertz((attribute_goals(boommod, _, _, _) :- throw(boom))).")
            .ToList();
        engine.AddBreakpoint("<string>", 3);

        // The answer drops the attribute: its own residues would raise the
        // hook's error, which is the query's, not the stop's.
        var stop = Walk(engine, "p(A), del_attr(A, boommod).")[0];

        Assert.Equal(StopReason.Breakpoint, stop.Reason);
        // No usable projection — the row is simply absent.
        Assert.DoesNotContain(stop.Frames[0].Residuals, r => r.Goals.Contains("boom"));
    }

    [Fact]
    public void TheImmediateWindowSeesTheFrameVariablesConstraints()
    {
        var engine = DebugEngine("""
            :- use_module(library(clpfd)).
            p(X) :-
                X in 1..9,
                mark(X).
            mark(_).
            """);
        engine.AddBreakpoint("<string>", 5);

        string getAttr = "";
        string projected = "";
        string posted = "";
        var svc = new DebugService(engine, (s, e) =>
        {
            // get_attr/3 on a frame variable answers its real attribute.
            getAttr = s.EvaluateGoal(0, "get_attr(X, clpfd, A)");
            // copy_term/3 projects the frame variable's constraints.
            projected = s.EvaluateGoal(0, "copy_term(X, _C, G)");
            // Posting a new constraint narrows the transplanted copy (eval-local).
            // Trailing dot on purpose: the user types it that way.
            posted = s.EvaluateGoal(0, "X #> 5.");
            s.Resume(StepMode.Continue);
        });
        engine.AttachDebugSession(svc);
        engine.QueryAll("p(V).").ToList();
        engine.AttachDebugSession(null);

        _log.WriteLine("get_attr -> " + getAttr);
        _log.WriteLine("copy_term/3 -> " + projected);
        _log.WriteLine("post -> " + posted);
        // "error:" excluded everywhere: these three once "passed" while every
        // eval was broken (nested residual capture clearing the transplant
        // source), because the old asserts only looked for specific words the
        // error strings happened not to contain.
        Assert.Contains("A = ", getAttr);            // bound to the fd attribute term
        Assert.DoesNotContain("error", getAttr);
        Assert.Contains(" in ", projected);          // G = [_ in 1..9]
        Assert.DoesNotContain("error", projected);
        Assert.DoesNotContain("error", posted);
        Assert.DoesNotContain("false", posted);      // the post succeeded on the transplant
        // The sandbox note advertises the on-frame gesture.
        Assert.Contains("prefix the goal with !", posted);
        // The sandbox answer shows the residuals the post left on the copy —
        // X in 1..9 narrowed by #> 5 — under the user's own variable name.
        Assert.Contains("X in 6..9", posted);
    }

    [Fact]
    public void OnFrameGoal_PostsOnTheRealVariable_AndFailureRollsBack()
    {
        var engine = DebugEngine("""
            :- use_module(library(clpfd)).
            p(X) :-
                X in 0..9,
                mark(X),
                once(labeling([up], [X])).
            mark(_).
            """);
        engine.AddBreakpoint("<string>", 5);

        string posted = "", dryRun = "", probeLow = "", probeHigh = "";
        var svc = new DebugService(engine, (s, e) =>
        {
            // '!' = the real frame: the post narrows X itself (0..9 -> 6..9).
            posted = s.EvaluateGoal(0, "!X #> 5.");
            // A failing on-frame goal leaves no trace — the user's dry-run idiom.
            dryRun = s.EvaluateGoal(0, "!(X #> 7, fail).");
            // Sandbox probes against the (now narrowed) real attribute:
            // 3 is outside 6..9; 8 is inside (proving the dry-run rolled back).
            probeLow = s.EvaluateGoal(0, "X #= 3");
            probeHigh = s.EvaluateGoal(0, "X #= 8");
            s.Resume(StepMode.Continue);
        });
        engine.AttachDebugSession(svc);
        var solutions = engine.QueryAll("p(V).").ToList();
        engine.AttachDebugSession(null);

        _log.WriteLine("posted   -> " + posted);
        _log.WriteLine("dry-run  -> " + dryRun);
        _log.WriteLine("probeLow -> " + probeLow);
        _log.WriteLine("probeHigh-> " + probeHigh);
        Assert.Contains("[applied to the frame]", posted);
        Assert.DoesNotContain("error", posted);
        // The on-frame answer shows the resulting residuals, in the user's name.
        Assert.Contains("X in 6..9", posted);
        Assert.StartsWith("false", dryRun);
        Assert.Contains("[frame unchanged]", dryRun);
        Assert.Contains("false", probeLow);          // 3 excluded: the post really narrowed X
        Assert.DoesNotContain("error", probeHigh);
        Assert.DoesNotContain("false", probeHigh);   // 8 still in: the dry-run left no trace
        // The program continued with the posted constraint: labeling starts at 6.
        Assert.Single(solutions);
        Assert.Equal(6L, solutions[0].Get<long>("V"));
    }

    [Fact]
    public void SandboxLabeling_ShowsTheBindingPerSolution_AndBacktracksWithSemicolon()
    {
        var engine = DebugEngine("""
            :- use_module(library(clpfd)).
            p(X) :-
                X in 6..9,
                mark(X),
                once(labeling([up], [X])).
            mark(_).
            """);
        engine.AddBreakpoint("<string>", 5);

        string first = "", second = "", third = "";
        var svc = new DebugService(engine, (s, e) =>
        {
            // label/1 on a frame attvar: the answer names the labeled value —
            // and ';' backtracks into the labeling for the next one. All
            // eval-local: the suspended X stays 6..9.
            first = s.EvaluateGoal(0, "label([X])");
            second = s.EvaluateGoal(0, ";");
            third = s.EvaluateGoal(0, ";");
            s.Resume(StepMode.Continue);
        });
        engine.AttachDebugSession(svc);
        var solutions = engine.QueryAll("p(V).").ToList();
        engine.AttachDebugSession(null);

        _log.WriteLine("1st -> " + first);
        _log.WriteLine("2nd -> " + second);
        _log.WriteLine("3rd -> " + third);
        Assert.Contains("X = 6", first);
        Assert.Contains("X = 7", second);
        Assert.Contains("X = 8", third);
        // The labeling lived in the sandbox: the resumed program labels 6 itself.
        Assert.Single(solutions);
        Assert.Equal(6L, solutions[0].Get<long>("V"));
    }

    [Fact]
    public void OnFrameGoals_SurviveTier1Promotion()
    {
        // The user's session shape: REPL --debug arms IlPromotion (threshold 32);
        // repeated evals promote clpfd internals mid-stop, and the second
        // on-frame post once died with "CallIl: no IL delegate for functor id N".
        // Threshold 1 makes every eval a promotion trigger.
        var engine = DebugEngine("""
            :- use_module(library(clpfd)).
            p(X) :-
                X in 6..9,
                mark(X),
                once(labeling([up], [X])).
            mark(_).
            """);
        engine.IlPromotion.Threshold = 1;
        engine.AddBreakpoint("<string>", 5);

        var outputs = new List<string>();
        var svc = new DebugService(engine, (s, e) =>
        {
            outputs.Add(s.EvaluateGoal(0, "X #> 8, X #< 5."));   // sandbox: false
            outputs.Add(s.EvaluateGoal(0, "!X in 1..9."));
            // Sandbox evals between the posts: each runs the residual
            // re-capture + transplant, the way a front end refreshes after
            // FrameStateChanged — the mix that broke the user's session.
            outputs.Add(s.EvaluateGoal(0, "X #= 7"));
            outputs.Add(s.EvaluateGoal(0, "!X in 1..8."));
            outputs.Add(s.EvaluateGoal(0, "copy_term(X, _C, G)"));
            outputs.Add(s.EvaluateGoal(0, "!X #> 6."));
            s.Resume(StepMode.Continue);
        });
        engine.AttachDebugSession(svc);
        var solutions = engine.QueryAll("p(V).").ToList();
        engine.AttachDebugSession(null);

        foreach (var o in outputs) _log.WriteLine("-> " + o);
        Assert.All(outputs.Skip(1), o => Assert.DoesNotContain("error", o));
        Assert.Single(solutions);
        Assert.Equal(7L, solutions[0].Get<long>("V"));   // 6..9 ∩ 1..8 ∩ >6 = 7..8
    }

    [Fact]
    public void ABreakpointConditionCanReadTheAttribute()
    {
        var engine = DebugEngine("""
            :- use_module(library(clpfd)).
            p(X) :-
                X in 1..9,
                mark(X).
            mark(_).
            """);
        engine.AddBreakpoint("<string>", 5, "get_attr(X, clpfd, _)");

        var stops = Walk(engine, "p(V).");

        Assert.Single(stops);
        Assert.Equal(StopReason.Breakpoint, stops[0].Reason);
        Assert.Equal("", stops[0].ConditionError);
    }

    //  2: :- use_module(library(clpfd)).
    //  3: run(X, Y) :-
    //  4:     X in 1..9,
    //  5:     X #< Y,
    //  6:     Y in 3..7,
    //  7:     mark(X, Y).
    //  8: mark(_, _).
    private const string SnsProgram =
        ":- use_module(library(clpfd)).\n"
        + "run(X, Y) :-\n    X in 1..9,\n    X #< Y,\n    Y in 3..7,\n"
        + "    mark(X, Y).\nmark(_, _).\n";

    [Fact]
    public void SetNextStatementBackward_UnpostsAndTheRerunRepostsWithoutDuplication()
    {
        // Stop at mark/2 with the constraints posted, rewind to `X in 1..9`, run to the
        // breakpoint again. The rewind must unwind the attribute mutations (they are
        // trailed) — a rewind that left them behind would re-post on top of the old
        // store and the second stop's residuals would show doubled propagators.
        var engine = DebugEngine(SnsProgram);
        engine.AddBreakpoint("<string>", 7);

        var stops = new List<DebugStopEvent>();
        var snsResults = new List<string>();
        var svc = new DebugService(engine, (s, e) =>
        {
            stops.Add(e);
            if (stops.Count == 1) snsResults.Add(s.SetNextStatement(0, 4));
            s.Resume(StepMode.Continue);
        });
        engine.AttachDebugSession(svc);
        var sols = engine.QueryAll("run(A, B).").ToList();
        engine.AttachDebugSession(null);

        foreach (var s in stops)
            _log.WriteLine("stop: residuals=["
                + string.Join("; ", s.Frames[0].Residuals.Select(r => $"{r.Name}: {r.Goals}"))
                + "]");
        Assert.Equal("", snsResults[0]);   // the move was accepted
        Assert.Equal(2, stops.Count);      // the breakpoint fired again after the re-run
        // Same projection both times — nothing doubled, nothing lost.
        Assert.Equal(
            stops[0].Frames[0].Residuals.Select(r => $"{r.Name}={r.Goals}"),
            stops[1].Frames[0].Residuals.Select(r => $"{r.Name}={r.Goals}"));
        Assert.Contains("in", ResidualOf(stops[1], "X"));
        Assert.Single(sols);
    }

    [Fact]
    public void SetNextStatementForward_SkipsThePostingsAndShowsNoConstraints()
    {
        // Stop at `X in 1..9`, jump straight to mark/2: the postings never ran, so the
        // stop at the moved-to goal's next hit shows unconstrained variables.
        var engine = DebugEngine(SnsProgram);
        engine.AddBreakpoint("<string>", 4);
        engine.AddBreakpoint("<string>", 7);

        var stops = new List<DebugStopEvent>();
        var svc = new DebugService(engine, (s, e) =>
        {
            stops.Add(e);
            if (stops.Count == 1) s.SetNextStatement(0, 7);
            s.Resume(StepMode.Continue);
        });
        engine.AttachDebugSession(svc);
        engine.QueryAll("run(A, B).").ToList();
        engine.AttachDebugSession(null);

        // Stop 1 at line 4 (before any posting): no residuals. After the forward move
        // the machine stands at mark/2 with X and Y still plain variables; the goal
        // executes and the query ends — no further constraint stop carries rows.
        Assert.All(stops, s => Assert.Empty(s.Frames[0].Residuals));
    }

    [Fact]
    public void TheChannelCarriesResidualsThroughTheWire()
    {
        var engine = DebugEngine("""
            :- use_module(library(clpfd)).
            p(X) :-
                X in 1..9,
                mark(X).
            mark(_).
            """);
        engine.AddBreakpoint("<string>", 5);

        DebugSnapshot? decoded = null;
        ChannelDebugSession? session = null;
        session = new ChannelDebugSession(engine, notify: _ =>
        {
            // Read the way a debugger does: from the pinned address, as bytes.
            var bytes = new byte[DebugChannel.SnapshotCapacity];
            System.Runtime.InteropServices.Marshal.Copy(
                session!.Channel.SnapshotAddress, bytes, 0, bytes.Length);
            decoded = DebugChannel.ReadSnapshot(bytes);
        });
        using (session)
            engine.QueryAll("p(V).").ToList();

        Assert.NotNull(decoded);
        var frame = decoded!.Frames[0];
        _log.WriteLine("wire residuals: "
            + string.Join("; ", frame.Residuals.Select(r => $"{r.Name}: {r.Value}")));
        Assert.Contains(frame.Residuals, r => r.Name == "X" && r.Value.Contains("in"));
    }
}
