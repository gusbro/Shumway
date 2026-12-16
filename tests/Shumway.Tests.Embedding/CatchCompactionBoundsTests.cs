using System.Collections.Generic;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A wasm staging hands the module three numbers about the catch
/// frames: the highest active frame's heap snapshot and the highest trail
/// snapshots. It reads them from two frames, the highest one and the highest
/// active one, which the activation keeps as frames open, close, reopen and
/// go; walking every frame per staging made a deep nest of catch/3 quadratic
/// in the wasm tier. Every shape below checks, at each step, that the two
/// frames it reads give what a walk of all of them gives.</summary>
public sealed class CatchCompactionBoundsTests
{
    private static readonly object _lock = new();
    private static bool _registered;
    private static readonly List<string> _disagreements = new();
    private static int _checks, _closedAboveOpen, _withFloor;

    // '$catch_bounds': records a disagreement, and what the frames looked like.
    private static void EnsureProbe()
    {
        lock (_lock)
        {
            if (_registered) return;
            StandardBuiltins.EnsureRegistered();
            BuiltinsRegistry.Register("$catch_bounds", 0, engine =>
            {
                string? bad;
                try { bad = engine.CatchBoundsDisagreement(); }
                catch (System.Exception ex) { bad = ex.GetType().Name + ": " + ex.Message; }
                lock (_lock)
                {
                    _checks++;
                    if (bad is not null && _disagreements.Count < 5) _disagreements.Add(bad);
                    int n = engine.CatchFrameCount;
                    bool openBelow = false;
                    for (int i = 0; i < n; i++)
                        if (engine.GetCatchFrame(i).Active) openBelow = true;
                    if (n > 0 && !engine.GetCatchFrame(n - 1).Active && openBelow) _closedAboveOpen++;
                    if (openBelow) _withFloor++;
                }
                return true;
            });
            // '$solve_ignoring'(G): a host predicate that solves G once and
            // succeeds whatever G did. A catch/3 that G opens and fails in is
            // left closed above the caller's frames, which go on.
            BuiltinsRegistry.Register("$solve_ignoring", 1, engine =>
            {
                engine.ReentrantSolve!(engine.GetRegister(0));
                return true;
            });
            _registered = true;
        }
    }

    private const string Corpus = @"
        nest(0) :- !, '$catch_bounds'.
        nest(N) :- M is N - 1, catch((nest(M), '$catch_bounds'), _, true), '$catch_bounds'.

        nest_cp(0) :- !, '$catch_bounds'.
        nest_cp(N) :- M is N - 1,
            catch((nest_cp(M), member(_, [a, b]), '$catch_bounds'), _, true), '$catch_bounds'.

        reopen :- catch(member(X, [1, 2, 3]), _, true), '$catch_bounds',
            catch((member(Y, [a, b]), '$catch_bounds'), _, true), '$catch_bounds',
            X == 3, Y == b.

        nope :- fail.
        step.

        left :- catch(( ( catch(nope, _, true) ; '$catch_bounds' ),
                        catch(member(_, [a, b]), _, true), '$catch_bounds' ), _, true),
            '$catch_bounds'.

        rethrow(0) :- !, '$catch_bounds', throw(up(0)).
        rethrow(N) :- M is N - 1,
            catch(rethrow(M), up(K), ('$catch_bounds', K1 is K + 1, throw(up(K1)))).
        thrown :- catch((member(_, [a, b]), rethrow(4)), up(K), ('$catch_bounds', K == 4)),
            '$catch_bounds'.

        cleanup_cut :- catch(( member(_, [a, b]),
                once(setup_call_cleanup(true, member(_, [1, 2]),
                                        catch((member(_, [x, y]), nope), _, true))),
                step, '$catch_bounds' ), _, true),
            '$catch_bounds'.

        solve_fails :- catch(( member(_, [a, b]),
                '$solve_ignoring'(catch((member(_, [x, y]), nope), _, true)),
                '$catch_bounds', catch(member(_, [c, d]), _, true), '$catch_bounds' ), _, true),
            '$catch_bounds'.
        ";

    private static PrologEngine Engine(int threshold)
    {
        EnsureProbe();
        var e = new PrologEngine();
        e.IlPromotion.Threshold = threshold;
        e.ConsultString(Corpus);
        return e;
    }

    /// <summary><paramref name="closedAbove"/>: the shape leaves a closed
    /// frame above an open one where it checks (a choice point left in a
    /// guarded goal, one a cut took later, or a catch/3 a failed re-entrant
    /// solve opened).</summary>
    [Theory]
    [InlineData(0, "nest(40).", false)]
    [InlineData(0, "nest_cp(40).", true)]
    [InlineData(0, "reopen.", false)]
    [InlineData(0, "left.", true)]
    [InlineData(0, "thrown.", false)]
    [InlineData(0, "cleanup_cut.", true)]
    [InlineData(0, "solve_fails.", true)]
    [InlineData(1, "nest(40).", false)]
    [InlineData(1, "nest_cp(40).", true)]
    [InlineData(1, "reopen.", false)]
    [InlineData(1, "left.", true)]
    [InlineData(1, "thrown.", false)]
    [InlineData(1, "cleanup_cut.", true)]
    [InlineData(1, "solve_fails.", true)]
    public void TheTwoFramesReadGiveWhatAWalkGives(int threshold, string goal, bool closedAbove)
    {
        var e = Engine(threshold);
        if (threshold > 0)
        {
            Assert.True(e.Query(goal).Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        }
        lock (_lock) { _disagreements.Clear(); _checks = 0; _closedAboveOpen = 0; _withFloor = 0; }

        Assert.True(e.Query(goal).Success);

        lock (_lock)
        {
            Assert.True(_disagreements.Count == 0, string.Join(" | ", _disagreements));
            // Anti-vacuity: the probe ran, with a frame open, and saw the
            // shape it is there for.
            Assert.True(_checks >= 2, $"{_checks} checks");
            Assert.True(_withFloor > 0, "no check saw an open frame");
            if (closedAbove) Assert.True(_closedAboveOpen > 0, "no check saw a closed frame above an open one");
        }
    }

    /// <summary>The shape the reading is for: frames closed with a choice
    /// point left stay above the frames still open, which the highest active
    /// frame has to skip without a walk.</summary>
    [Fact]
    public void ClosedFramesAboveOpenOnesAreSkipped()
    {
        var e = Engine(0);
        lock (_lock) { _disagreements.Clear(); _checks = 0; _closedAboveOpen = 0; _withFloor = 0; }
        Assert.True(e.Query("nest_cp(40).").Success);
        lock (_lock)
        {
            Assert.True(_disagreements.Count == 0, string.Join(" | ", _disagreements));
            Assert.True(_closedAboveOpen >= 30, $"{_closedAboveOpen} checks saw a closed frame above an open one");
        }
    }
}
