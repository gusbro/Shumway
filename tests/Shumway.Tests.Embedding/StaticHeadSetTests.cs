using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The engine keeps the set of the heads its static clauses define,
/// for the question "is this a predicate". A load that edits a module's
/// clauses (a reconsult, a module loaded again) changes the part that module
/// gave, read from its own clauses: the other modules' clauses are not read
/// again, and a head another module still defines stays.</summary>
public sealed class StaticHeadSetTests : LoadInAGoalBase
{
    private PrologEngine Loaded(params string[] files)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        foreach (string f in files) e.ConsultFile(Path.Combine(CaseDir, f));
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    private void Reload(PrologEngine e, string file, bool byAGoal)
    {
        if (byAGoal) Assert.True(e.Query($"reconsult('{Dir}/{file}').").Success);
        else e.ReconsultFile(Path.Combine(CaseDir, file));
        Assert.True(e.Query("true.").Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReconsult_ChangesItsModulesPartAndReadsNoOther(bool byAGoal)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "one.pl", @":- module(one, [keeps/1]).
keeps(1).
goes(1).
phrase_gone --> [x].", "two.pl", @":- module(two, [two_pub/1]).
two_pub(1).
two_local(1)." });
        var e = Loaded("one.pl", "two.pl");
        Assert.True(e.MayHaveStaticClauses(Fid("goes/1")));
        Assert.True(e.IsNonTerminalFunctor(Fid("phrase_gone/2")));
        Assert.True(e.Query("clause(one:goes(X), true), X == 1.").Success);
        long builds = e.StaticHeadSetBuilds;
        Assert.True(builds > 0, "the set was never built: the test would show nothing");

        WriteFiles(new[] { "one.pl", @":- module(one, [keeps/1, comes/1]).
keeps(1).
comes(1)." });
        Reload(e, "one.pl", byAGoal);
        Assert.True(e.MayHaveStaticClauses(Fid("keeps/1")));
        Assert.True(e.MayHaveStaticClauses(Fid("comes/1")));
        Assert.False(e.MayHaveStaticClauses(Fid("goes/1")));
        Assert.False(e.MayHaveStaticClauses(Fid("phrase_gone/2")));
        Assert.False(e.IsNonTerminalFunctor(Fid("phrase_gone/2")));
        Assert.True(e.MayHaveStaticClauses(Fid("two_local/1")));
        Assert.Equal(builds, e.StaticHeadSetBuilds);
        Assert.True(e.Query("comes(X), X == 1.").Success);
        Assert.False(e.Query("catch(clause(one:goes(_), _), _, fail).").Success);
        Assert.True(e.Query("clause(one:comes(X), true), X == 1.").Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHeadTwoModulesDefine_StaysUntilBothDropIt(bool byAGoal)
    {
        Directory.CreateDirectory(CaseDir);
        const string withHelper = @"
helper(1).";
        WriteFiles(new[] { "a.pl", @":- module(a, [a_pub/1]).
a_pub(X) :- helper(X)." + withHelper, "b.pl", @":- module(b, [b_pub/1]).
b_pub(X) :- helper(X)." + withHelper });
        var e = Loaded("a.pl", "b.pl");
        Assert.True(e.MayHaveStaticClauses(Fid("helper/1")));
        long builds = e.StaticHeadSetBuilds;

        WriteFiles(new[] { "a.pl", @":- module(a, [a_pub/1]).
a_pub(1)." });
        Reload(e, "a.pl", byAGoal);
        Assert.True(e.MayHaveStaticClauses(Fid("helper/1")));

        WriteFiles(new[] { "b.pl", @":- module(b, [b_pub/1]).
b_pub(1)." });
        Reload(e, "b.pl", byAGoal);
        Assert.False(e.MayHaveStaticClauses(Fid("helper/1")));
        Assert.True(e.MayHaveStaticClauses(Fid("b_pub/1")));
        Assert.Equal(builds, e.StaticHeadSetBuilds);
    }

    // A predicate a module only declares is a predicate of it, and goes with
    // the declaration when the module is loaded again without it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeclaredPredicate_GoesWithTheModuleThatDeclaredIt(bool byAGoal)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "d.pl", @":- module(d, [d_pub/1]).
:- discontiguous(ghost/1).
d_pub(1)." });
        var e = Loaded("d.pl");
        Assert.True(e.MayHaveStaticClauses(Fid("d:ghost/1")));
        long builds = e.StaticHeadSetBuilds;
        WriteFiles(new[] { "d.pl", @":- module(d, [d_pub/1]).
d_pub(1)." });
        Reload(e, "d.pl", byAGoal);
        Assert.False(e.MayHaveStaticClauses(Fid("d:ghost/1")));
        Assert.True(e.MayHaveStaticClauses(Fid("d_pub/1")));
        Assert.Equal(builds, e.StaticHeadSetBuilds);
    }

    // The clauses of a predicate by its head follow a reconsult that redefines it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheClausesOfARedefinedPredicate_AreTheNewOnes(bool byAGoal)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "u.pl", @"keeps(1).
stays(a)." });
        var e = Loaded("u.pl");
        Assert.Single(e.StaticClausesFor(Fid("keeps/1")));
        WriteFiles(new[] { "u.pl", @"keeps(2).
keeps(3).
stays(a)." });
        Reload(e, "u.pl", byAGoal);
        Assert.Equal(2, e.StaticClausesFor(Fid("keeps/1")).Count);
        Assert.Single(e.StaticClausesFor(Fid("stays/1")));
        Assert.True(e.Query("findall(X, keeps(X), [2, 3]).").Success);
    }

    // The first clause a goal asserts for a name asks whether the name has
    // static clauses: answered from the clauses by head, with no module read.
    [Fact]
    public void ANameWithNoStaticClause_IsMadeDynamicWithNoModuleRead()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "u.pl", @"keeps(1).
stays(a)." });
        var e = Loaded("u.pl");
        Assert.True(e.Query("assertz(warm_up(1)).").Success);
        long scans = e.StaticClauseScans;
        Assert.True(e.Query("assertz(fresh_one(1)), assertz(fresh_two(2)), fresh_one(X), X == 1.").Success);
        Assert.True(e.Query("fresh_two(X), X == 2.").Success);
        Assert.Equal(scans, e.StaticClauseScans);
        // A name with static clauses is still refused.
        Assert.Throws<ShumwayPrologException>(() => e.Query("assertz(keeps(9))."));
        Assert.True(e.Query("findall(X, keeps(X), [1]).").Success);
    }
}
