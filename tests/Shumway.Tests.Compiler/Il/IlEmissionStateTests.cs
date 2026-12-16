using Shumway.Compiler.Il;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Compiler.Il;

/// <summary>What one emission leaves in its thread's state stays out of the
/// next: a compile refused inside a guard does not make the next compile on the
/// same thread see a guard that is not there.</summary>
public class IlEmissionStateTests
{
    // A guard (head, comparison, cut) with a wake point in front of the
    // comparison: the head binds the first argument.
    private const string Source = "esg(a, W) :- W > 1, !.\nesg(_, no).\n";

    private static (CompiledPredicate Esg, Dictionary<int, CompiledPredicate> Map) Esg()
    {
        int fid = FunctorTable.Intern(AtomTable.Intern("esg").Id, 2);
        var module = new ModuleCompiler().Compile(new ClauseReader(Source).ReadAll().ToList());
        var map = module.Predicates.ToDictionary(p => p.FunctorId);
        return (map[fid], map);
    }

    [Fact]
    public void ACompileRefusedInAGuardLeavesTheNextOneClean()
    {
        var compiler = new IlPredicateCompiler();
        var (snapshot, snapshotMap) = Esg();
        snapshot.IsDynamicSnapshot = true;
        // A snapshot has no bytecode: the wake point in its guard is refused,
        // from inside the guard.
        var refused = Assert.Throws<NotSupportedException>(() => compiler.Compile(snapshot, snapshotMap));
        Assert.Contains("no bytecode", refused.Message);
        // The same predicate with its bytecode compiles, on the same thread.
        var (esg, map) = Esg();
        Assert.NotNull(compiler.Compile(esg, map));
        Assert.NotNull(compiler.Compile(esg, map));
    }

    // The linker's case: a helper the bundle ships no bytecode for (a \+ of
    // the engine's own), whose guard inlines a callee with a wake point, then a
    // predicate with wake points in its body and no guard.
    private const string LinkSource = """
        esh(X, W) :- esc(X, W), !, fail.
        esh(_, _).
        esc(a, W) :- W > 1.
        esz(A, B, C) :- esf(A, B), C > 0, A > 0, B > 0.
        esf(1, 1).
        esf(2, 2).
        """;

    [Fact]
    public void APersistedCompileRefusedInAnInlinedGuardLeavesTheNextOneClean()
    {
        int Fid(string name, int arity) => FunctorTable.Intern(AtomTable.Intern(name).Id, arity);
        var module = new ModuleCompiler().Compile(new ClauseReader(LinkSource).ReadAll().ToList());
        var map = module.Predicates.ToDictionary(p => p.FunctorId);
        var shipped = new HashSet<int>(map.Keys);
        shipped.Remove(Fid("esh", 2));
        var compiler = new IlPredicateCompiler();
        compiler.BeginPersistEmit(shipped);
        try
        {
            var refused = Assert.Throws<NotSupportedException>(() => compiler.Compile(map[Fid("esh", 2)], map));
            Assert.Contains("no bytecode", refused.Message);
        }
        finally { compiler.EndPersistEmit(); }
        // Refused as inside the helper's guard, which it is not in.
        Assert.NotNull(compiler.Compile(map[Fid("esz", 3)], map));
    }

    // Indexed predicates that read a literal pool: an image in a body, a
    // float and packed text in a head; and a chain of clauses with no index
    // that reads a float.
    private const string PoolSource = @"
        epi(k1, Y) :- epw(r(1, f(a, b, c, d, e, g)), Y).
        epi(k2, Y) :- epw(r(2, f(a, b, c, d, e, g)), Y).
        epi(k3, Y) :- epw(r(3, f(a, b, c, d, e, g)), Y).
        epw(X, X).
        epf(k1, 1.5). epf(k2, 2.5). epf(k3, 3.5).
        eps(k1, ""abc""). eps(k2, ""def""). eps(k3, ""ghi"").
        epc(X, Y) :- X > 0, Y = 1.5.
        epc(_, Y) :- Y = 2.5.
        ";

    [Theory]
    [InlineData("epi", 2)]
    [InlineData("epf", 2)]
    [InlineData("eps", 2)]
    [InlineData("epc", 2)]
    public void AShapeDescribedWithoutTheLiteralPools_IsTheEmitsThatHasThem(string name, int arity)
    {
        // The pools are the emit's, set on its thread: a compile asked before
        // they are set leaves the shape to the one that has them, and the
        // other way round.
        int fid = FunctorTable.Intern(AtomTable.Intern(name).Id, arity);
        var module = new ModuleCompiler().Compile(new ClauseReader(PoolSource).ReadAll().ToList());
        var map = module.Predicates.ToDictionary(p => p.FunctorId);
        var pools = new IlPredicateCompiler.LiteralPoolSet(
            module.FloatLiterals, module.ImageLiterals, module.StringLiterals);
        var compiler = new IlPredicateCompiler();
        Assert.NotEmpty(module.ImageLiterals);
        Assert.True(map[fid].ClauseCount > 1, $"{name}/{arity} is one clause");
        Assert.False(compiler.CanCompile(map[fid], map), $"{name}/{arity} reads no pool");
        var prev = IlPredicateCompiler.BeginPools(pools);
        try
        {
            Assert.True(compiler.CanCompile(map[fid], map), $"{name}/{arity} is refused with its pools");
            Assert.NotNull(compiler.Compile(map[fid], map));
        }
        finally { IlPredicateCompiler.EndPools(prev); }

        var again = new ModuleCompiler().Compile(new ClauseReader(PoolSource).ReadAll().ToList())
            .Predicates.ToDictionary(p => p.FunctorId);
        prev = IlPredicateCompiler.BeginPools(pools);
        try { Assert.True(compiler.CanCompile(again[fid], again)); }
        finally { IlPredicateCompiler.EndPools(prev); }
        Assert.False(compiler.CanCompile(again[fid], again), $"{name}/{arity} is compiled with no pools");
    }
}
