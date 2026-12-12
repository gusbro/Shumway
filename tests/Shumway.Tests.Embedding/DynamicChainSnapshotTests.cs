using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-041, clause selection amendment: once the selector has offered a
/// dynamic predicate's calls K times its clauses since the chain last changed,
/// its calls go through the index a static predicate with its heads would
/// have, built over the clauses the chain holds. Every answer is checked
/// against the chain with no snapshot, and the tallies say the calls went
/// through one.</summary>
// The snapshot switch, its factor and the tallies are the process's.
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class DynamicChainSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-dynsnap-{Guid.NewGuid():N}");

    public DynamicChainSnapshotTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    // Forty groups of twenty-five by the first argument; the second is a
    // compound, the third a small integer, a few clauses match any first
    // argument, and a few are rules. The warm-up's calls bind each argument,
    // so the snapshot indexes them all.
    private const string Table = @"
        :- dynamic(t/3).
        fill :-
            forall(between(1, 40, E),
                   forall(between(1, 25, P), (Q is P mod 7, assertz(t(E, p(P), Q))))),
            assertz(t(_, any, 9)),
            asserta(t(_, first, 8)),
            assertz((t(E, rule(E), R) :- integer(E), R is E * 2)),
            assertz(t([a|_], list, 1)),
            assertz(t(s(x), str, 2)).
        warm :- forall(between(1, 3, _), (\+ t(_, nope, _), \+ t(nope, nope, _), \+ t(_, nope, nope))).
        ";

    private static PrologEngine Engine(string program = Table)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = 0;
        e.ConsultString(program);
        return e;
    }

    private sealed record Run(string Answer, long Built, long Calls, long Retired, long Sweeps);

    // The goal binds L; the table is built in the same query, so the snapshot
    // is built in the middle of it.
    private static Run Answer(string goal, bool snapshots, string fn = "t", int arity = 3,
        string program = Table, string setup = "fill, warm")
    {
        bool saved = DynamicCodePatcher.SnapshotsOn;
        int savedK = DynamicCodePatcher.SnapshotFactor;
        DynamicCodePatcher.SnapshotsOn = snapshots;
        DynamicCodePatcher.SnapshotFactor = 1;
        DynamicCodePatcher.ResetSelCounters(Fid(fn, arity));
        DynamicCodePatcher.DynSelDiag = true;
        try
        {
            var e = Engine(program);
            var sol = e.Query($"{setup}, {goal}, numbervars(L, 0, _).");
            Assert.True(sol.Success, goal);
            return new Run(sol["L"]!.ToString()!, DynamicCodePatcher.SnapBuilt,
                DynamicCodePatcher.SnapCalls, DynamicCodePatcher.SnapRetired, e.ChainReclaims);
        }
        finally
        {
            DynamicCodePatcher.DynSelDiag = false;
            DynamicCodePatcher.SnapshotsOn = saved;
            DynamicCodePatcher.SnapshotFactor = savedK;
        }
    }

    private static T Tallied<T>(string fn, int arity, Func<T> body)
    {
        bool saved = DynamicCodePatcher.SnapshotsOn;
        int savedK = DynamicCodePatcher.SnapshotFactor;
        DynamicCodePatcher.SnapshotsOn = true;
        DynamicCodePatcher.SnapshotFactor = 1;
        DynamicCodePatcher.ResetSelCounters(Fid(fn, arity));
        DynamicCodePatcher.DynSelDiag = true;
        try
        {
            return body();
        }
        finally
        {
            DynamicCodePatcher.DynSelDiag = false;
            DynamicCodePatcher.SnapshotsOn = saved;
            DynamicCodePatcher.SnapshotFactor = savedK;
        }
    }

    private static Run Same(string goal, string fn = "t", int arity = 3, string program = Table,
        string setup = "fill, warm")
    {
        var with = Answer(goal, snapshots: true, fn, arity, program, setup);
        var without = Answer(goal, snapshots: false, fn, arity, program, setup);
        Assert.Equal(without.Answer, with.Answer);
        Assert.Equal(0L, without.Calls);
        return with;
    }

    [Theory]
    [InlineData(@"findall(E-Q, t(E, p(3), Q), L)")]                 // first argument free
    [InlineData(@"findall(P-Q, t(17, P, Q), L)")]                   // a whole group
    [InlineData(@"findall(P, t(17, P, 2), L)")]                     // a group, by the third
    [InlineData(@"findall(Q, t(17, nope, Q), L)")]                  // a key the group lacks
    [InlineData(@"findall(P-Q, t(99, P, Q), L)")]                   // a key no clause has
    [InlineData(@"findall(E-P, t(E, P, 5), L)")]                    // only the third bound
    [InlineData(@"findall(R, t(12, rule(12), R), L)")]              // a rule
    [InlineData(@"findall(E-P-Q, t(E, P, Q), L)")]                  // everything
    [InlineData(@"findall(P-Q, t([a, b], P, Q), L)")]               // a list
    [InlineData(@"findall(P-Q, t(s(x), P, Q), L)")]                 // a compound
    [InlineData(@"findall(P-Q, t(s(y), P, Q), L)")]                 // a compound no clause has
    [InlineData(@"findall(P, (t(3, P, _), !), L)")]                 // a cut after the first
    public void AnswersAreTheChains(string goal)
    {
        var run = Same(goal);
        Assert.Equal(1L, run.Built);
        // The warm-up's last call, and the goal's.
        Assert.True(run.Calls >= 2, "the goal did not go through the snapshot");
    }

    // ADR-015, clause selection amendment: a goal that loads a file goes on
    // owning the buffer it runs on, so the table it works on gets its index.
    [Theory]
    [InlineData(@"consult('$/small.pl'), fill, warm")]              // the load, then the table
    [InlineData(@"fill, consult('$/small.pl'), warm")]              // the table, then the load
    [InlineData(@"fill, warm, consult('$/small.pl'), warm")]        // the load after the index
    public void AGoalThatLoadsAFile_GetsTheIndexOverItsTable(string setup)
    {
        File.WriteAllText(Path.Combine(_dir, "small.pl"), "small_fact(1).\nsmall_fact(2).\n");
        setup = setup.Replace("$", _dir.Replace('\\', '/'));
        var run = Same(@"findall(P, t(17, P, 2), L)", setup: setup);
        Assert.True(run.Built >= 1, "no index over the chain");
        Assert.True(run.Calls >= 2, "the goal did not go through the snapshot");
    }

    // The same when the table is the file's.
    [Fact]
    public void AGoalThatLoadsItsTable_GetsTheIndexOverIt()
    {
        var text = new System.Text.StringBuilder(":- dynamic(t/3).\n");
        for (int e = 1; e <= 40; e++)
            for (int p = 1; p <= 25; p++)
                text.Append($"t({e}, p({p}), {p % 7}).\n");
        File.WriteAllText(Path.Combine(_dir, "table.pl"), text.ToString());
        const string program = @"
        warm :- forall(between(1, 3, _), (\+ t(_, nope, _), \+ t(nope, nope, _), \+ t(_, nope, nope))).
        ";
        string setup = $"consult('{_dir.Replace('\\', '/')}/table.pl'), warm";
        var run = Same(@"findall(P, t(17, P, 2), L)", program: program, setup: setup);
        Assert.True(run.Built >= 1, "no index over the chain");
        Assert.True(run.Calls >= 2, "the goal did not go through the snapshot");
    }

    // And its asserts stay in place: each one marked the layout stale.
    [Fact]
    public void AGoalThatLoadsAFile_AssertsInPlaceAfterIt()
    {
        File.WriteAllText(Path.Combine(_dir, "small.pl"), "small_fact(1).\nsmall_fact(2).\n");
        string small = $"consult('{_dir.Replace('\\', '/')}/small.pl')";
        var e = Engine();
        Assert.True(e.Query($"{small}.").Success);
        long before = e.PersistentInvalidations;
        Assert.True(e.Query($"{small}, fill.").Success);
        long drops = e.PersistentInvalidations - before;
        Assert.True(drops < 10, $"the goal marked the layout stale {drops} times");
        Assert.True(e.Query("findall(P, t(17, P, 2), L), length(L, 4).").Success);
    }

    [Fact]
    public void TheIndexReadsTheFactsImages_AndLeavesNoTermOnThem()
    {
        // ADR-063: Clause.Term would build the term and keep it on the clause.
        int images = Tallied("t", 3, () =>
        {
            var e = Engine();
            Assert.True(e.Query("fill, warm, findall(P, t(17, P, 2), _).").Success);
            Assert.Equal(1L, DynamicCodePatcher.SnapBuilt);
            int n = 0;
            foreach (var entry in e.DynChains.Chains[Fid("t", 3)].Entries)
                if (entry.Clause.HeadImage is not null)
                {
                    n++;
                    Assert.False(entry.Clause.HasTerm);
                }
            return n;
        });
        Assert.True(images >= 1000, $"{images} facts kept as images");
    }

    // The snapshot's size and the arguments it leaves out, after the query.
    private static (int Bytes, uint Unindexed, string Answer) SnapshotAfter(string query)
    {
        var e = Engine();
        var sol = e.Query(query);
        Assert.True(sol.Success, query);
        var snapshot = e.DynChains.Chains[Fid("t", 3)].Snapshot;
        Assert.NotNull(snapshot);
        return (snapshot!.End - snapshot.Entry, snapshot.Unindexed, sol["L"]!.ToString()!);
    }

    [Fact]
    public void TheSnapshotIndexesOnlyTheArgumentsCallsBind()
    {
        const string goal = @"findall(E-Q, t(E, p(3), Q), L)";
        var second = Tallied("t", 3, () =>
        {
            var run = SnapshotAfter($@"fill, forall(between(1, 3, _), \+ t(_, nope, _)), {goal}.");
            Assert.Equal(1L, DynamicCodePatcher.SnapBuilt);
            return run;
        });
        var all = Tallied("t", 3, () =>
        {
            var run = SnapshotAfter($"fill, warm, {goal}.");
            Assert.Equal(1L, DynamicCodePatcher.SnapBuilt);
            return run;
        });
        Assert.Equal(0b101u, second.Unindexed);
        Assert.Equal(0u, all.Unindexed);
        Assert.Equal(all.Answer, second.Answer);
        Assert.True(second.Bytes < all.Bytes, $"{second.Bytes} bytes for the second argument, {all.Bytes} for all");
    }

    [Fact]
    public void ACallThatBindsAnArgumentTheSnapshotLacks_HasItBuiltWithThatOne()
    {
        var run = Same(@"findall(E-Q, t(E, p(3), Q), _), findall(P-Q, t(17, P, Q), L)",
            setup: @"fill, forall(between(1, 3, _), \+ t(_, nope, _))");
        Assert.Equal(2L, run.Built);
        Assert.Equal(1L, run.Retired);
        uint unindexed = Tallied("t", 3, () => SnapshotAfter(
            @"fill, forall(between(1, 3, _), \+ t(_, nope, _)), findall(E-Q, t(E, p(3), Q), _),
              findall(P-Q, t(17, P, Q), L).").Unindexed);
        Assert.Equal(0b100u, unindexed);
    }

    [Fact]
    public void AChainRefusedForTheArgumentsCallsBind_IsTriedAgainWhenOneMoreIsBound()
    {
        // A float keys nothing: a snapshot over the second argument alone is refused.
        const string loose = @"
            :- dynamic(v/2).
            fill :- forall(between(1, 50, I), assertz(v(I, 1.5))).
            probe :- forall(between(1, 3, _), \+ v(_, nope)).
            ";
        var run = Same("probe, v(7, _), probe, findall(I, v(9, I), L)",
            fn: "v", arity: 2, program: loose, setup: "fill");
        Assert.Equal(1L, run.Built);
    }

    [Fact]
    public void ACallThatTakesOneClauseNeverPaysForOne()
    {
        const string unique = @"
            :- dynamic(u/2).
            fill :- forall(between(1, 2000, I), assertz(u(I, I))).
            ";
        var run = Same(@"findall(X, (between(1, 2000, I), u(I, X)), L0), length(L0, L)",
            fn: "u", arity: 2, program: unique, setup: "fill");
        Assert.Equal(0L, run.Built);
    }

    [Fact]
    public void ARetractDuringAnEnumeration_IsSeenByTheNextCallOnly()
    {
        // The enumeration began before the retract and still returns the
        // clause; the call after it does not; the snapshot is not retired.
        var run = Same(@"findall(P, (t(3, P, _), (P == p(1) -> retract(t(3, p(2), _)) ; true)), L1),
                         findall(P, t(3, P, _), L2),
                         ( memberchk(p(2), L1) -> A = in ; A = out ),
                         ( memberchk(p(2), L2) -> B = in ; B = out ),
                         atomic_list_concat([A, B], '_', L)");
        Assert.Equal("in_out", run.Answer);
        Assert.Equal(0L, run.Retired);
        Assert.True(run.Calls >= 2, "the call after the retract did not go through the snapshot");
    }

    [Theory]
    [InlineData("assertz")]
    [InlineData("asserta")]
    public void AnAssertDuringAnEnumeration_IsSeenByTheNextCallOnly(string assert)
    {
        var run = Same($@"findall(P, (t(4, P, _), (P == p(1) -> {assert}(t(4, new, 0)) ; true)), L1),
                          findall(P, t(4, P, _), L2),
                          ( memberchk(new, L1) -> A = in ; A = out ),
                          ( memberchk(new, L2) -> B = in ; B = out ),
                          atomic_list_concat([A, B], '_', L)");
        Assert.Equal("out_in", run.Answer);
        Assert.Equal(0L, run.Retired);
    }

    [Theory]
    [InlineData("assertz")]
    [InlineData("asserta")]
    public void AnAssertKeepsTheSnapshot_AndACallThatMayMatchTheClauseGoesByTheChain(string assert)
    {
        // Calls keyed 8 cannot match t(7, new, 0) and stay in the snapshot;
        // calls keyed 7 are selected on the chain, which holds it.
        var run = Same($@"findall(P, t(8, P, _), _), {assert}(t(7, new, 0)),
                          forall(between(1, 50, _), t(8, _, _)),
                          findall(P, t(7, P, _), L1), findall(P, t(8, P, _), L2), L = L1 / L2");
        Assert.Equal(1L, run.Built);
        Assert.Equal(0L, run.Retired);
    }

    [Fact]
    public void AClauseThatMatchesAnyFirstArgument_SendsEveryCallToTheChain_UntilTheSnapshotIsBuiltAgain()
    {
        // The calls selected on the chain count as before: K times the
        // clauses later, the snapshot is built again, with the new clause.
        var run = Same(@"assertz(t(_, wild, 0)), forall(between(1, 100, _), \+ t(8, nope, _)),
                         findall(P, t(8, P, _), L)");
        Assert.Equal(2L, run.Built);
        Assert.Equal(1L, run.Retired);
        Assert.Contains("wild", run.Answer);
    }

    [Fact]
    public void AClauseOfThePredicateThatAsserts_SeesTheClauseInItsOwnRecursion()
    {
        const string grow = @"
            :- dynamic(g/2).
            fill :- forall(between(1, 30, I), assertz(g(I, I))),
                    assertz((g(grow, N) :- N == go, assertz(g(new, N)), g(new, N))).
            warm :- forall(between(1, 3, _), (\+ g(_, nope), \+ g(nope, _))).
            ";
        // A snapshot that outlived the assert would not hold g(new, go).
        var run = Same(@"findall(done, g(grow, go), L)", fn: "g", arity: 2, program: grow);
        Assert.Equal(".(done, [])", run.Answer);
        Assert.Equal(1L, run.Built);
    }

    [Fact]
    public void ASweepKeepsWhatARetiredSnapshotStillReaches()
    {
        // The enumeration waits at a choice point inside the snapshot while
        // four clauses of its group are retracted: the fourth retract sweeps
        // the chain, which retires the snapshot and drops the dead clauses'
        // chunks, and new clauses take freed bytes. The enumeration still
        // returns the clauses it began with. On the chain the sweep waits for
        // the enumeration's choice point, which is inside the chain.
        var run = Same(@"findall(P, (t(5, P, _),
                                     (P == p(2) -> retract(t(5, p(10), _)), retract(t(5, p(11), _)),
                                                   retract(t(5, p(12), _)), retract(t(5, p(20), _)),
                                                   forall(between(1, 200, K), assertz(t(78, K, 0)))
                                                 ; true)), L0),
                         ( subtract([p(10), p(11), p(12), p(20)], L0, []) -> L = all ; L = L0 )");
        Assert.Equal("all", run.Answer);
        Assert.True(run.Retired >= 1);
        Assert.True(run.Sweeps >= 1, "the sweep did not run under the open enumeration");
    }

    [Fact]
    public void AQueryNestedInAnotherOnTheSameBuffer()
    {
        NestedHost.Register(Engine());
        string file = Path.Combine(_dir, "nested.pl").Replace(Path.DirectorySeparatorChar, '/');
        File.WriteAllText(file, ":- snapshot_nested_query.\n");
        string program = Table + @"
            nested_body :- forall(between(1, 5, _), (t(21, p(4), _), !)), assertz(t(21, nested, 0)),
                           forall(between(1, 5, _), (t(22, p(4), _), !)).
            ";
        var run = Same($@"findall(P, (t(6, P, _), (P == p(1) -> consult('{file}') ; true)), L1),
                          findall(P, t(21, P, _), L2), findall(P, t(6, P, 3), L3), L = L1 / L2 / L3",
            program: program);
        Assert.True(run.Calls > 0);
    }

    [Fact]
    public void SnapshotsOfManyTables_BuiltAtTheirCalls()
    {
        // Each table's snapshot is appended at one of its calls, in the
        // middle of the same enumeration. The interpreter's side, a program
        // the append moves, is EnterDynamicSelectionTests.
        var source = new System.Text.StringBuilder();
        for (int i = 0; i < 12; i++)
            source.Append($":- dynamic(w{i}/2).\n");
        source.Append("wname(I, N) :- number_codes(I, Cs), atom_codes(A, Cs), atom_concat(w, A, N).\n");
        source.Append("fill :- forall(between(0, 11, I), (wname(I, N), forall(between(1, 600, K), "
            + "(G =.. [N, K, x], assertz(G))))).\n");
        source.Append("call_all(L) :- findall(I, (between(0, 11, I), wname(I, N), between(1, 3, _), "
            + "G =.. [N, _, y], call(G)), L).\n");
        var run = Same("call_all(L)", fn: "w5", arity: 2, program: source.ToString(), setup: "fill");
        Assert.Equal(1L, run.Built);
    }

    /// <summary>A directive's foreign predicate that starts a query nested in
    /// the running one. A foreign predicate's name is taken process-wide.</summary>
    public static class NestedHost
    {
        private static bool _registered;

        public static void Register(PrologEngine engine)
        {
            lock (typeof(NestedHost))
            {
                if (_registered) return;
                engine.RegisterPredicates(typeof(NestedHost));
                _registered = true;
            }
        }

        [PrologPredicate("snapshot_nested_query/0")]
        public static bool Run(Activation engine)
        {
            foreach (var _ in ((PrologEngine)engine.Host!).QueryAll("nested_body.")) break;
            return true;
        }
    }
}
