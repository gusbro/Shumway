using System;
using System.Runtime.CompilerServices;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Compiled code that no new call reaches goes once no activation can
/// return into it: a bundle's as any other, so the predicate can be compiled
/// again, and the delegate of an indexed predicate with the engine that made
/// it.</summary>
public sealed class RetiredCompiledCodeTests
{
    private const string Program = """
        :- public counter/1, readc/1, sread/1, stat/1, looped/1.
        :- dynamic counter/1.
        counter(0). counter(1). counter(2).
        readc(X) :- counter(X).
        stat(1). stat(2). stat(3).
        sread(X) :- stat(X), X > 0.
        looped(0) :- !.
        looped(N) :- sread(_), M is N - 1, looped(M).
        """;

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    private static PrologEngine FromBundle()
    {
        var bundle = new Bundle(new[] { new BundleEntry("retired", Program) });
        byte[] bytes = BundleWriter.ToBytes(bundle, includeCompiledBytecode: true, includeCompiledIl: true);
        var e = new PrologEngine();
        e.IlPromotion.BackgroundCompilation = false;
        e.LoadBundle(BundleReader.FromBytes(bytes));
        return e;
    }

    [Fact]
    public void ABundlesCodeRetiredByTurningCompilationOffIsReleased_AndThePredicateCompilesAgain()
    {
        var e = FromBundle();
        Assert.True(e.Query("looped(200).").Success);
        Assert.True(e.IlPromotion.IsPromoted(Fid("sread", 1)));
        Assert.True(e.Query("jit_compile(off).").Success);
        Assert.True(e.Query("jit_compile(on).").Success);
        Assert.True(e.IlPromotion.ReleasedArtifacts > 0);
        Assert.Equal(0, e.IlPromotion.RetiredArtifacts);
        for (int i = 0; i < 5; i++) Assert.True(e.Query("looped(5000).").Success);
        Assert.True(e.IlPromotion.IsPromoted(Fid("sread", 1)));
        Assert.Equal(0, e.IlPromotion.DeferredInstalls);
    }

    // A query suspended inside the code keeps it, and its answers are those of
    // the call that began.
    [Fact]
    public void ABundlesCodeStaysWhileAQueryCanReturnIntoIt()
    {
        var e = FromBundle();
        Assert.True(e.Query("looped(200).").Success);
        using (var answers = e.QueryAll("sread(X).").GetEnumerator())
        {
            Assert.True(answers.MoveNext());
            Assert.True(e.Query("jit_compile(off).").Success);
            Assert.True(e.Query("looped(100).").Success);
            Assert.True(e.IlPromotion.RetiredArtifacts > 0);
            Assert.True(answers.MoveNext());
            Assert.Equal("2", answers.Current["X"]!.ToString());
            Assert.True(answers.MoveNext());
            Assert.Equal("3", answers.Current["X"]!.ToString());
            Assert.False(answers.MoveNext());
        }
        Assert.True(e.Query("true.").Success);
        Assert.Equal(0, e.IlPromotion.RetiredArtifacts);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference IndexedDelegateOfADroppedEngine()
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1;
        e.IlPromotion.BackgroundCompilation = false;
        // Several clauses with a choice point between them: the code names its
        // own delegate to push one.
        e.ConsultString(":- public(ix/2).\nix(a, 1). ix(a, 2). ix(b, 3). ix(b, 4) :- true. ix(c, X) :- X = 5.");
        for (int i = 0; i < 5; i++) Assert.True(e.Query("ix(a, X), X > 1, ix(b, 4).").Success);
        return new WeakReference(Assert.IsAssignableFrom<Delegate>(e.IlPromotion.TryGet(Fid("ix", 2))));
    }

    [Fact]
    public void TheDelegateOfAnIndexedPredicateGoesWithItsEngine()
    {
        var dropped = IndexedDelegateOfADroppedEngine();
        for (int i = 0; i < 10 && dropped.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(dropped.IsAlive);
    }
}
