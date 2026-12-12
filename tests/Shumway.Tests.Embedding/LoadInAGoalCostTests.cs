using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What a load made by a running goal costs besides the file it
/// reads: nothing that grows with the program already loaded.</summary>
public sealed class LoadInAGoalCostTests : IDisposable
{
    private const int Dynamics = 40;
    private const int Loads = 8;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-loadcost-{Guid.NewGuid():N}");

    public LoadInAGoalCostTests()
    {
        Directory.CreateDirectory(_dir);
        for (int k = 0; k < Loads; k++)
            File.WriteAllText(Path.Combine(_dir, $"f{k}.pl"), $"s{k}(1).\ns{k}(2).\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Load(int k)
        => $"consult('{Path.Combine(_dir, $"f{k}.pl").Replace(Path.DirectorySeparatorChar, '/')}')";

    private static PrologEngine EngineWithDynamics()
    {
        var program = new StringBuilder();
        for (int i = 0; i < Dynamics; i++)
            program.Append($":- dynamic d{i}/1.\nd{i}(1).\nd{i}(2).\n");
        // The goal's code calls each, so its view holds a chain for each.
        program.Append("touch :- ");
        for (int i = 0; i < Dynamics; i++) program.Append($"d{i}(_), ");
        program.Append("true.\n");
        var e = new PrologEngine();
        e.ConsultString(program.ToString());
        return e;
    }

    /// <summary>The end of a load compares the goal's view of each dynamic
    /// predicate with the store, to catch a change the view missed. It
    /// compared every predicate's clauses after every file. One that neither
    /// side changed since the last comparison is not compared again, nor one
    /// the goal changed with its view taking each change.</summary>
    [Fact]
    public void TheEndOfALoad_ComparesNoDynamicPredicateTheViewKeptUpWith()
    {
        var one = EngineWithDynamics();
        Assert.True(one.Query($"touch, {Load(0)}.").Success);
        long first = one.ViewsCompared;
        Assert.True(first >= Dynamics, $"the first load compared {first} predicates: the goal's view holds no chains");

        var e = EngineWithDynamics();
        var goal = new StringBuilder("touch, ");
        for (int k = 0; k < Loads; k++)
        {
            // A change between two loads, which the goal's view takes.
            if (k > 0) goal.Append(k % 2 == 0 ? $"assertz(d{k}(9)), " : $"retract(d{k}(1)), ");
            goal.Append(Load(k)).Append(", ");
        }
        goal.Append("findall(X, d2(X), L2), L2 == [1,2,9], findall(X, d3(X), L3), L3 == [2], ");
        goal.Append($"s{Loads - 1}(2).");
        Assert.True(e.Query(goal.ToString()).Success);

        long compared = e.ViewsCompared;
        Assert.True(compared == first,
            $"{Loads} loads compared {compared} predicates; the first one compares {first}");
        Assert.True(e.Query("findall(X, d2(X), L2), L2 == [1,2,9], findall(X, d3(X), L3), L3 == [2].").Success,
            "the next query");
    }

    /// <summary>A load looks for the code that called a name it makes local
    /// when the module resolved the name elsewhere before, or called it with
    /// nothing behind it. It read the heads of every clause the module had
    /// to know that, for each file; it reads them for such a name alone.</summary>
    [Fact]
    public void ALoadOfNewPredicates_DoesNotReadTheHeadsTheModuleHad()
    {
        var e = new PrologEngine();
        e.ConsultString("caller(X) :- later(X).\nearlier(1).\n");
        var goal = new StringBuilder();
        for (int k = 0; k < Loads; k++) goal.Append(Load(k)).Append(", ");
        // The goal names none of them: a name it called would be one called
        // with nothing behind it.
        goal.Append("earlier(1).");
        Assert.True(e.Query(goal.ToString()).Success);
        Assert.Equal(0, e.ShadowHeadScans);
        Assert.True(e.Query($"s0(1), s{Loads - 1}(2).").Success, "the loads defined nothing");

        // A name user's code called before any clause defined it: the heads
        // are read, and the caller reaches the definition in the same goal.
        File.WriteAllText(Path.Combine(_dir, "later.pl"), "later(7).\n");
        string later = Path.Combine(_dir, "later.pl").Replace(Path.DirectorySeparatorChar, '/');
        Assert.True(e.Query($"consult('{later}'), caller(X), X == 7.").Success);
        Assert.True(e.ShadowHeadScans > 0, "the load of a name called before did not look at the module's heads");
    }

    /// <summary>A load that declares a meta-predicate looks for its callers
    /// in the modules whose code called it, and in no other. Declared again
    /// as it was, it looks nowhere.</summary>
    [Fact]
    public void AMetaPredicateDeclaration_ReadsOnlyTheModulesThatCalledIt()
    {
        string At(string name) => Path.Combine(_dir, name).Replace(Path.DirectorySeparatorChar, '/');
        File.WriteAllText(Path.Combine(_dir, "m.pl"), ":- module(m, [mp/1]).\nmp(G) :- call(G).\ng(m).\n");
        File.WriteAllText(Path.Combine(_dir, "c.pl"),
            $":- module(c, [t/1]).\n:- use_module('{At("m.pl")}').\ng(c).\nt(X) :- mp(g(X)).\n");
        File.WriteAllText(Path.Combine(_dir, "k.pl"),
            ":- module(k, [kp/1]).\n:- meta_predicate kp(0).\nkp(G) :- call(G).\n");
        var e = new PrologEngine();
        e.ConsultString($":- use_module('{At("c.pl")}').\n");
        Assert.True(e.Query("t(m).").Success);

        // Nobody called kp/1.
        Assert.True(e.Query($"use_module('{At("k.pl")}'), kp(true).").Success);
        Assert.Equal(0, e.MetaCallerScans);

        // c called mp/1.
        File.WriteAllText(Path.Combine(_dir, "m.pl"),
            ":- module(m, [mp/1]).\n:- meta_predicate mp(0).\nmp(G) :- call(G).\ng(m).\n");
        Assert.True(e.Query($"reconsult('{At("m.pl")}'), t(c).").Success);
        long scans = e.MetaCallerScans;
        Assert.True(scans > 0, "the declaration did not look for mp/1's callers");

        Assert.True(e.Query($"reconsult('{At("m.pl")}'), t(c).").Success);
        Assert.Equal(scans, e.MetaCallerScans);
    }

    private static PrologEngine EngineWithStatics(int predicates)
    {
        var program = new StringBuilder();
        for (int i = 0; i < predicates; i++) program.Append($"p{i}(X) :- q{i}(X).\nq{i}({i}).\n");
        var e = new PrologEngine();
        e.ConsultString(program.ToString());
        return e;
    }

    // What the loads after the first add to a goal, in bytes: the first pays
    // what the goal's setup leaves to its first load.
    private long BytesOfLaterLoads(int predicates)
    {
        long Run(int loads)
        {
            var e = EngineWithStatics(predicates);
            Assert.True(e.Query("p0(0).").Success);
            var goal = new StringBuilder();
            for (int k = 0; k < loads; k++) goal.Append(Load(k)).Append(", ");
            goal.Append("p1(1).");
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(e.Query(goal.ToString()).Success);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(e.Query($"s0(1), s{loads - 1}(2), p{predicates - 1}(X), X == {predicates - 1}.").Success,
                "the loads defined nothing");
            return bytes;
        }
        Run(Loads);   // what runs once in the process
        return Run(Loads) - Run(1);
    }

    /// <summary>Linking a file's predicates into the running goal made a set
    /// of the names the module defines, and the set of every static head was
    /// dropped by each load and taken again from every clause of every
    /// module: the program's size per file. The first is asked of an index
    /// of the module's heads that follows its clause list as it grows; the
    /// second takes the heads a load adds.</summary>
    [Fact]
    public void ALoadInAGoal_AllocatesNothingInProportionToTheModule()
    {
        long small = BytesOfLaterLoads(100);
        long large = BytesOfLaterLoads(5_000);
        Assert.True(small > 0, "the loads allocated nothing");
        Assert.True(large <= small + small / 4 + 32 * 1024,
            $"{Loads - 1} loads allocate {large} bytes after 5,000 predicates and {small} after 100");
    }

    /// <summary>A load tells the running goal's view of the program which
    /// predicates it linked again, and the view asks whether anything else
    /// changed since it was built. The answer read every predicate a load
    /// ever changed; it reads the changes made since.</summary>
    [Fact]
    public void ALoadInAGoal_AsksOnlyForTheChangesSinceTheView()
    {
        var e = EngineWithStatics(50);
        var goal = new StringBuilder("p0(0), ");
        for (int k = 0; k < Loads; k++) goal.Append(Load(k)).Append(", ");
        goal.Append("p1(1).");
        Assert.True(e.Query(goal.ToString()).Success);
        Assert.True(e.IlPromotion.ViewChangeChecks >= Loads,
            $"{Loads} loads asked the view {e.IlPromotion.ViewChangeChecks} times");
        Assert.Equal(0, e.IlPromotion.ViewChangeScans);
        Assert.True(e.Query($"s0(1), s{Loads - 1}(2).").Success, "the loads defined nothing");
    }

    /// <summary>The query after a goal's loads takes the names the module
    /// defines, for its rewrite: from the index of the module's heads, which
    /// followed the loads, and not from every clause of the module.</summary>
    [Fact]
    public void TheQueryAfterTheLoads_ReadsTheModulesPredicatesNotItsClauses()
    {
        var program = new StringBuilder();
        for (int i = 0; i < 100; i++)
            for (int j = 0; j < 50; j++) program.Append($"t{i}({j}).\n");
        var e = new PrologEngine();
        e.ConsultString(program.ToString());
        Assert.True(e.Query("t0(0).").Success);
        var goal = new StringBuilder();
        for (int k = 0; k < Loads; k++) goal.Append(Load(k)).Append(", ");
        goal.Append("t1(1).");
        Assert.True(e.Query(goal.ToString()).Success);
        long reads = e.LocalsHeadReads;
        Assert.True(e.Query($"s0(1), s{Loads - 1}(2), t99(49).").Success, "the loads defined nothing");
        Assert.Equal(1, e.LoadsAdopted);
        Assert.True(e.LocalsHeadReads - reads <= 100 + 2 * Loads,
            $"the query after the loads read {e.LocalsHeadReads - reads} heads of a module of 100 predicates and 5,000 clauses");
    }

    /// <summary>Linking a file's predicates into the running goal read every
    /// clause of the module for the clauses each predicate had before. It
    /// asks the module's index of heads, taken once from the module and
    /// extended by each load.</summary>
    [Fact]
    public void ALoadInAGoal_TakesTheModulesHeadsOnce()
    {
        var e = EngineWithStatics(50);
        var goal = new StringBuilder("p0(0), ");
        for (int k = 0; k < Loads; k++) goal.Append(Load(k)).Append(", ");
        // A file that adds a clause to a predicate of an earlier one: the
        // goal sees both, in order.
        File.WriteAllText(Path.Combine(_dir, "more.pl"), "s0(3).\n");
        string more = Path.Combine(_dir, "more.pl").Replace(Path.DirectorySeparatorChar, '/');
        goal.Append($"consult('{more}'), findall(X, s0(X), L), L == [1,2,3].");
        Assert.True(e.Query(goal.ToString()).Success);
        Assert.Equal(1, e.HeadsOf(e._modules[PrologEngine.DefaultModuleName]).Builds);
        Assert.True(e.Query("findall(X, s0(X), L), L == [1,2,3].").Success, "the next query");
    }
}
