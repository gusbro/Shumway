using System;
using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A load that declares a static predicate dynamic. The goal that made
/// the load sees the dynamic predicate at once, through its own calls and
/// through code linked before the load (SICStus does the same), and so does
/// every later query, compiled callers included. consult/1 adds clauses, so the
/// static ones become the first dynamic ones; reconsult/1 replaces them.</summary>
public sealed class StaticTurnedDynamicTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-s2d-{Guid.NewGuid():N}");

    private const string Program = @"
p(1).
q(L) :- findall(X, p(X), L).
hot :- forall(between(1, 3000, _), q(_)).
";

    public StaticTurnedDynamicTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "dyn.pl"), ":- dynamic(p/1).\np(5).\n");
        File.WriteAllText(Path.Combine(_dir, "decl.pl"), ":- dynamic(p/1).\n");
        File.WriteAllText(Path.Combine(_dir, "m.pl"), ":- module(m, [r/1]).\nr(1).\n");
        File.WriteAllText(Path.Combine(_dir, "rdyn.pl"), ":- dynamic(r/1).\nr(5).\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string PathOf(string name) => Path.Combine(_dir, name).Replace(Path.DirectorySeparatorChar, '/');

    private static int Fid(string module, string name, int arity)
    {
        int nameId = AtomTable.Intern(name, permanent: true).Id;
        return ModuleQualify.Mangle(AtomTable.Intern(module, permanent: true).Id, nameId, arity);
    }

    /// <summary>q/1 runs compiled in the Tier-1 build, which the test checks
    /// before the load: otherwise it would not test the compiled caller.</summary>
    private static PrologEngine Engine(bool tier1)
    {
        var e = new PrologEngine();
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(Program);
        Assert.True(e.Query("hot.").Success);
        if (tier1)
        {
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            Assert.True(e.IlPromotion.IsPromoted(Fid("user", "q", 1)), "q/1 did not promote");
        }
        return e;
    }

    private const string Both = "findall(X, p(X), A), q(B), A == {0}, B == {0}";

    // The same check with its own variables, for a second one in a query.
    private const string Both2 = "findall(X, p(X), A2), q(B2), A2 == {0}, B2 == {0}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReconsultInAGoal_GivesTheGoalTheDynamicPredicate(bool tier1)
    {
        var e = Engine(tier1);
        Assert.True(e.Query(
            $"reconsult('{PathOf("dyn.pl")}'), assertz(p(6)), {string.Format(Both, "[5,6]")}.").Success,
            "inside the goal");
        Assert.True(e.StaticEntriesRedirected > 0, "the goal's static entry of p/1 was not redirected");
        Assert.True(e.Query(string.Format(Both, "[5,6]") + ".").Success, "the next query");
        Assert.True(e.Query("predicate_property(p(_), dynamic).").Success);
    }

    /// <summary>The static clause is a dynamic one: the goal retracts it, and
    /// what it asserts goes after the source's clauses.</summary>
    [Theory]
    [InlineData(false, "dyn.pl", "[1,5]", "[5,6]")]
    [InlineData(true, "dyn.pl", "[1,5]", "[5,6]")]
    [InlineData(false, "decl.pl", "[1]", "[6]")]
    [InlineData(true, "decl.pl", "[1]", "[6]")]
    public void AConsultInAGoal_KeepsTheStaticClausesAsTheFirstDynamicOnes(
        bool tier1, string file, string loaded, string final)
    {
        var e = Engine(tier1);
        Assert.True(e.Query(
            $"consult('{PathOf(file)}'), {string.Format(Both, loaded)}, "
            + $"retract(p(1)), assertz(p(6)), {string.Format(Both2, final)}.").Success,
            "inside the goal");
        Assert.True(e.Query(string.Format(Both, final) + ".").Success, "the next query");
        Assert.False(e.Query("retract(p(1)).").Success, "the static clause came back");
    }

    /// <summary>Each step its own query: the compiled q/1 had the static p/1
    /// in it, and a later query ran that code.</summary>
    [Theory]
    [InlineData("reconsult", "[5,6]")]
    [InlineData("consult", "[1,5,6]")]
    public void ALoadInItsOwnQuery_LeavesNoCompiledCallerOnTheStaticClauses(string load, string expected)
    {
        var e = Engine(tier1: true);
        Assert.True(e.Query($"{load}('{PathOf("dyn.pl")}').").Success);
        Assert.True(e.Query("assertz(p(6)).").Success);
        Assert.True(e.Query(string.Format(Both, expected) + ".").Success);
    }

    /// <summary>A predicate a goal imports runs the code of the module that
    /// defines it: the bare name is an alias of that code in the goal, and a
    /// dynamic declaration of the bare name in user does not reach it.</summary>
    [Fact]
    public void ADynamicDeclarationInUser_LeavesTheCodeOfAnImportedPredicateAlone()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(
            $"use_module('{PathOf("m.pl")}'), r(1), consult('{PathOf("rdyn.pl")}'), "
            + "findall(X, m:r(X), L), L == [1].").Success,
            "inside the goal");
        Assert.True(e.Query("findall(X, m:r(X), L), L == [1].").Success, "the next query");
    }
}
