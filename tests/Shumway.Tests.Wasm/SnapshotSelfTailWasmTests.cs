using Shumway.Builtins;
using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-023, as on the IL tier: a dynamic predicate's snapshot jumps
/// to its own entry for its last call to itself, and that call is a new one,
/// so it sees a clause its caller added. Every answer here is checked
/// against Tier-0.</summary>
public sealed class SnapshotSelfTailWasmTests
{
    private static readonly object _regLock = new();
    private static bool _registered;

    // $evicted_snapshot_in_use/0: whether the activation still counts an
    // evicted snapshot of a dynamic predicate as running.
    private static void EnsureProbe()
    {
        lock (_regLock)
        {
            if (_registered) return;
            StandardBuiltins.EnsureRegistered();
            BuiltinsRegistry.Register("$evicted_snapshot_in_use", 0, engine => engine.StaleSnapshotReached);
            _registered = true;
        }
    }

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    private static (PrologEngine Plain, PrologEngine Tiered) Both(string corpus)
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(corpus);
        var (tiered, _) = TieredEngine.Build(corpus);
        return (plain, tiered);
    }

    private static void Agree(PrologEngine plain, PrologEngine tiered, string goal)
    {
        Assert.True(plain.Query(goal).Success, goal + " on Tier-0");
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
    }

    private const string Loop = @"
        :- dynamic(loop/2).
        loop(0, done).
        loop(N, R) :- N > 0, N1 is N - 1, ( N1 =:= 0, nb_getval(go, true) -> asserta(loop(0, new)) ; true ), loop(N1, R).
        ";

    [Fact]
    public void SelfTailCall_AfterAMutation_SeesTheMutation()
    {
        var (plain, tiered) = Both(Loop);
        for (int i = 0; i < 3; i++)
            Agree(plain, tiered, "nb_setval(go, false), loop(3, R), R == done.");
        // ANTI-VACUITY: the call that mutates runs in the snapshot.
        Assert.True(tiered.IlPromotion.Wasm!.HasShadow(Fid("loop", 2)), "loop/2 was not promoted as a snapshot");

        Agree(plain, tiered, "nb_setval(go, true), loop(3, R), R == new.");
    }

    // The last call to itself is a jump, past the watermark test: the one
    // after the mutation steps aside there (19), not out through the table.
    [DiagFact]
    public void ASnapshotsLastCallToItself_IsAJumpPastTheWatermarkTest()
    {
        const int Watermark = 19;
        var (tiered, _) = TieredEngine.Build(Loop);
        for (int i = 0; i < 3; i++)
            Assert.True(tiered.Query("nb_setval(go, false), loop(3, R), R == done.").Success);
        Assert.True(tiered.IlPromotion.Wasm!.HasShadow(Fid("loop", 2)), "loop/2 was not promoted as a snapshot");
        WasmTierDelegate.ResetDiag();

        Assert.True(tiered.Query("nb_setval(go, true), loop(3, R), R == new.").Success);
        Assert.True(WasmTierDelegate.DiagMetaGuardHist[Watermark] >= 1,
            $"{WasmTierDelegate.DiagMetaGuardHist[Watermark]} steps aside at the watermark test: "
            + "the call did not jump");
    }

    // The same for a call that is not the last of its clause.
    [Fact]
    public void SelfCall_AfterAMutation_SeesTheMutation()
    {
        var (plain, tiered) = Both(@"
            :- dynamic(walk/2).
            walk(0, done).
            walk(N, R) :- N > 0, N1 is N - 1, ( N1 =:= 0, nb_getval(go, true) -> asserta(walk(0, new)) ; true ), walk(N1, R0), R = R0.
            ");
        for (int i = 0; i < 3; i++)
            Agree(plain, tiered, "nb_setval(go, false), walk(3, R), R == done.");
        Assert.True(tiered.IlPromotion.Wasm!.HasShadow(Fid("walk", 2)), "walk/2 was not promoted as a snapshot");

        Agree(plain, tiered, "nb_setval(go, true), walk(3, R), R == new.");
    }

    // A call that began before the mutation goes on to its next clause in
    // the snapshot, and the self tail call that clause makes is a new call.
    [Theory]
    [InlineData(@"alt(X), ( X == a, nb_getval(go, true) -> nb_setval(go, false), asserta(alt(new)), fail ; true )")]
    [InlineData(@"probe(X)")]
    public void SelfTailCall_FromAClauseResumedAfterAMutation_SeesTheMutation(string goal)
    {
        var (plain, tiered) = Both(@"
            :- dynamic(alt/1).
            alt(a).
            alt(X) :- nb_getval(k, K), K > 0, K1 is K - 1, nb_setval(k, K1), alt(X).
            probe(X) :- alt(X), ( X == a, nb_getval(go, true) -> nb_setval(go, false), asserta(alt(new)), fail ; true ).
            ");
        for (int i = 0; i < 3; i++)
            Agree(plain, tiered, "nb_setval(k, 1), nb_setval(go, false), " + goal + ", X == a.");
        Assert.True(tiered.IlPromotion.Wasm!.HasShadow(Fid("alt", 1)), "alt/1 was not promoted as a snapshot");

        Agree(plain, tiered, "nb_setval(k, 1), nb_setval(go, true), " + goal + ", X == new.");
    }

    // The mark an evicted snapshot leaves goes once nothing runs it, with no
    // other mutation to say so, in a loop that runs on the tier or on Tier-0.
    [Theory]
    [InlineData("tier")]
    [InlineData("tier0")]
    public void AnEvictedSnapshotNothingRunsAnyMore_StopsKeepingTheSafePointsDue(string loop)
    {
        EnsureProbe();
        const string spin = @"
            spin(0) :- !.
            spin(N) :- N1 is N - 1, spin(N1).
            ";
        var (tiered, _) = TieredEngine.Build(Loop + (loop == "tier" ? spin : ""));
        string warm = loop == "tier" ? ", spin(20000)" : "";
        for (int i = 0; i < 3; i++)
            Assert.True(tiered.Query($"nb_setval(go, false), loop(3, R), R == done{warm}.").Success);
        Assert.True(tiered.IlPromotion.Wasm!.HasShadow(Fid("loop", 2)), "loop/2 was not promoted as a snapshot");
        if (loop == "tier0")
        {
            tiered.IlPromotion.Wasm!.Threshold = int.MaxValue;
            tiered.ConsultString(spin);
        }

        // ANTI-VACUITY: the snapshot was in use when the clause was added.
        Assert.True(tiered.Query(@"nb_setval(go, true), loop(3, _), '$evicted_snapshot_in_use', spin(20000), \+ '$evicted_snapshot_in_use'.").Success);
    }

    private const string Library = @"
        :- module(bl, [bloop/2, add_new/0]).
        :- dynamic(bloop/2).
        bloop(0, done).
        bloop(N, R) :- N > 0, N1 is N - 1, MUTATION, bloop(N1, R).
        add_new :- asserta(bloop(0, new)).
        ";

    // As a bundle bakes it: a module of its own, installed at the
    // predicate's first call. The clause that mutates: from its own body,
    // the module asking the host for the builtin, and through a call it has
    // to return from.
    [Theory]
    [InlineData(@"asserta(bloop(0, new))")]
    [InlineData(@"add_new")]
    public void ABakedSnapshot_SelfTailCallAfterAMutation_SeesTheMutation(string mutation)
    {
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(Library.Replace("MUTATION", mutation), "bl") },
            Library = true,
            WasmBaker = b => WasmBundleTier.Bake(b, stdlib: false),
        });
        Assert.True(link.Success, string.Join(", ", link.Diagnostics.Select(d => d.Message)));
        var bundle = BundleReader.FromBytes(link.Bytes!);
        int bloop = -1;
        foreach (var bytes in bundle.WasmModules)
        {
            var module = WasmRelocatableModule.Read(new MemoryStream(bytes));
            if (!module.IsSnapshot) continue;
            var member = Assert.Single(module.Members);
            bloop = FunctorTable.Intern(AtomTable.Intern(member.Name, permanent: true).Id, member.Arity);
        }
        Assert.True(bloop > 0, "the bundle baked no snapshot");

        var host = new PrologEngine();
        var store = host.IlPromotion;
        store.Threshold = 0;
        var world = new DesktopWasmWorld();
        store.Wasm = new WasmPromotionStore(store)
        {
            Threshold = int.MaxValue,
            Promoter = (_, _) => throw new InvalidOperationException("nothing is compiled here"),
            BundleInstaller = (eng, bytes, linked) => WasmBundleTier.Install(eng, world, bytes, linked),
            StaleEvicted = world.Evict,
            ShadowRetired = world.Retire,
            LiveRefreshed = world.RefreshLiveAddresses,
        };
        host.LoadBundle(bundle);
        Assert.True(host.Query("bl:bloop(0, R), R == done.").Success);
        // ANTI-VACUITY: the call that mutates runs in the bundle's snapshot.
        Assert.True(store.Wasm.HasShadow(bloop), "the bundle's snapshot is not installed");

        Assert.True(host.Query("bl:bloop(1, R), R == new.").Success);
    }
}
