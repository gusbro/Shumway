using Shumway.Compiler.Il;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Compiler.Il;

/// <summary>What one emission leaves in its thread's state stays out of the
/// next: an emission refused inside a guard does not make the next one on the
/// same thread see a guard that is not there. The next one is the same
/// predicate's when the refusal was a wake point with no bytecode to hand the
/// activation to (ADR-049, point 10): it is emitted again with no CP-free
/// guard.</summary>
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
    public void ASnapshotRefusedInAGuardIsEmittedAgain_AndLeavesTheNextOneClean()
    {
        var compiler = new IlPredicateCompiler();
        var (snapshot, snapshotMap) = Esg();
        snapshot.IsDynamicSnapshot = true;
        // A snapshot has no bytecode: the wake point in its guard is refused,
        // from inside the guard, and the snapshot is emitted again.
        Assert.NotNull(compiler.Compile(snapshot, snapshotMap));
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

    // A bundle's bake emits the helper again as another method, and the
    // predicates after it as if no guard had been open.
    [Fact]
    public void APersistedMethodRefusedInAnInlinedGuardIsEmittedAgain_AndLeavesTheNextOneClean()
    {
        int Fid(string name, int arity) => FunctorTable.Intern(AtomTable.Intern(name).Id, arity);
        var module = new ModuleCompiler().Compile(new ClauseReader(LinkSource).ReadAll().ToList());
        var map = module.Predicates.ToDictionary(p => p.FunctorId);
        var shipped = new HashSet<int>(map.Keys);
        shipped.Remove(Fid("esh", 2));
        var (dll, entries, _) = PersistedIlBuilder.Build("EmissionStateAsm", map, bytecodeShipped: shipped);
        Assert.True(dll.Length > 0);
        var methods = entries.ToDictionary(e => e.FunctorId, e => e.MethodName);
        foreach (string name in new[] { "esh", "esc", "esz", "esf" })
            Assert.True(methods.ContainsKey(Fid(name, name == "esz" ? 3 : 2)), $"{name} is not in the bundle's code");
        // The refused method stays in the type, a body that ends in a throw:
        // the loader binds a method by its name, and each entry's is of one.
        var built = System.Reflection.Assembly.Load(dll).GetType(PersistedIlBuilder.TypeName)!
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        Assert.Contains(built, m => m.Name != methods[Fid("esh", 2)] && methods[Fid("esh", 2)].StartsWith(m.Name));
        foreach (var entry in entries)
            Assert.Single(built, m => m.Name == entry.MethodName);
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
