using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A load reads its file in order (ADR-015, amendment on the order of
/// a file's directives). A goal directive runs where it stands: it sees the
/// program as the text above it leaves it, and what it changes of the reader
/// applies to the text below. Each case loads its file from a string, from a
/// file, and from a goal.</summary>
public sealed class DirectiveOrderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-dirorder-{Guid.NewGuid():N}");

    public DirectiveOrderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string PathOf(string name) => Path.Combine(_dir, name).Replace(Path.DirectorySeparatorChar, '/');

    private void Write(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // Loads `text` as `t.pl` the way `how` names; the warnings go to `warnings`.
    private PrologEngine Load(string how, string text, StringWriter? warnings = null, string load = "consult")
    {
        Write("t.pl", text);
        var e = new PrologEngine { Warnings = warnings ?? new StringWriter() };
        Run(e, how, load);
        return e;
    }

    private void Run(PrologEngine e, string how, string load = "consult")
    {
        switch (how)
        {
            case "string" when load == "consult":
                e.ConsultString(File.ReadAllText(Path.Combine(_dir, "t.pl")));
                break;
            case "string":
                e.ReconsultString(File.ReadAllText(Path.Combine(_dir, "t.pl")));
                break;
            case "file" when load == "consult":
                e.ConsultFile(PathOf("t.pl"));
                break;
            case "file":
                e.ReconsultFile(PathOf("t.pl"));
                break;
            default:
                Assert.True(e.Query($"{load}('{PathOf("t.pl")}').").Success, "the load");
                break;
        }
    }

    private static void Holds(PrologEngine e, string goal) =>
        Assert.True(e.Query(goal).Success, goal);

    // ---- what a goal sees ----

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AGoal_SeesTheClausesAboveIt_AndNoneBelow(string how)
    {
        var e = Load(how, @"a(1).
:- findall(X, a(X), L), assertz(seen(a, L)).
:- catch(b(_), error(existence_error(procedure, b/1), _), assertz(seen(b, none))).
b(2).
");
        Holds(e, "findall(K-V, seen(K, V), S), S == [a-[1], b-none].");
        Holds(e, "findall(X, b(X), L), L == [2].");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AGoalBetweenTheClausesOfAPredicate_SeesThoseAbove_AndTheyStayOnePredicate(string how)
    {
        var warnings = new StringWriter();
        var e = Load(how, @"p(1).
:- findall(X, p(X), L), assertz(seen(L)).
p(2).
:- if(true).
:- findall(X, p(X), L), assertz(seen(L)).
p(3).
:- endif.
p(4).
", warnings);
        Holds(e, "findall(L, seen(L), S), S == [[1], [1, 2]].");
        Holds(e, "findall(X, p(X), L), L == [1, 2, 3, 4].");
        Holds(e, "predicate_property(p(_), static).");
        Assert.DoesNotContain("contiguous", warnings.ToString());
    }

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void ARuleCalledAbove_DoesNotReachTheCalleeBelow(string how)
    {
        var e = Load(how, @"r(X) :- s(X).
:- catch(r(_), error(existence_error(procedure, s/1), _), assertz(seen(none))).
s(1).
");
        Holds(e, "seen(none).");
        Holds(e, "r(1).");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void ADynamicPredicate_HasTheClausesAbove_AndAnAssertTakesItsPlaceInTheText(string how)
    {
        var e = Load(how, @":- dynamic(d/1).
:- findall(X, d(X), L), assertz(seen(L)).
d(1).
:- assertz(d(x)).
d(2).
");
        Holds(e, "seen([]).");
        Holds(e, "findall(X, d(X), L), L == [1, x, 2].");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AGoalOfAModule_SeesTheModulesClausesAboveIt(string how)
    {
        var e = Load(how, @":- module(m, [p/1]).
p(1).
:- findall(X, p(X), L), assertz(user:seen(L)).
p(2).
");
        Holds(e, "seen([1]).");
        Holds(e, "findall(X, m:p(X), L), L == [1, 2].");
        Holds(e, "findall(X, p(X), L), L == [1, 2].");
    }

    // A goal that tables a predicate before the rest of its clauses leaves
    // no answer of the partial predicate behind.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void ATabledPredicateAGoalSplits_IsOneTable(string how)
    {
        var e = Load(how, @":- table(path/2).
edge(a, b).
edge(b, c).
path(X, Y) :- edge(X, Y).
:- findall(Y, path(a, Y), L), assertz(seen(L)).
path(X, Y) :- path(X, Z), edge(Z, Y).
");
        Holds(e, "seen([b]).");
        Holds(e, "findall(Y, path(a, Y), L), msort(L, S), S == [b, c].");
    }

    // ---- what a goal changes of the reader ----

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AnOperatorAGoalDefines_ReadsTheTextBelow(string how)
    {
        var e = Load(how, @":- X = 700, op(X, xfx, ===>).
rule(a ===> b).
");
        Holds(e, "rule(R), R = ===>(a, b).");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AFlagAGoalSets_ReadsTheTextBelow(string how)
    {
        var e = Load(how, @":- true, set_prolog_flag(double_quotes, atom).
s(""abc"").
");
        Holds(e, "s(X), atom(X).");
    }

    [Theory]
    [InlineData("file")]
    [InlineData("goal")]
    public void ALibraryDirectoryAGoalAdds_FindsTheLibraryBelow(string how)
    {
        Write("libs/hostlib.pl", ":- module(hostlib, [hl/1]).\nhl(1).\n");
        var e = Load(how, $":- assertz(library_directory('{PathOf("libs")}')).\n"
            + ":- use_module(library(hostlib)).\n"
            + "q(X) :- hl(X).\n");
        Holds(e, "q(1).");
    }

    // ---- conditions ----

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AConditionThatCallsThePrograms_RunsAsAGoal(string how)
    {
        var warnings = new StringWriter();
        var e = Load(how, @"ok.
:- if(ok).
r(yes).
:- else.
r(no).
:- endif.
:- dynamic(flag/1).
:- assertz(flag(1)).
:- if(flag(2)).
s(two).
:- elif((current_prolog_flag(bounded, false), flag(1))).
s(one).
:- else.
s(none).
:- endif.
", warnings);
        Holds(e, "findall(X, r(X), L), L == [yes].");
        Holds(e, "findall(X, s(X), L), L == [one].");
        Assert.DoesNotContain("unsupported", warnings.ToString());
    }

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AConditionThatRaises_IsReported_AndTakenAsFalse(string how)
    {
        var warnings = new StringWriter();
        var e = Load(how, @":- if(no_such_condition).
r(yes).
:- else.
r(no).
:- endif.
", warnings);
        Holds(e, "findall(X, r(X), L), L == [no].");
        Assert.Contains("no_such_condition", warnings.ToString());
    }

    // ---- the order of clauses ----

    [Theory]
    [InlineData("file")]
    [InlineData("goal")]
    public void AFileLoadedInTheMiddle_GivesItsClausesWhereItStands(string how)
    {
        Write("first.pl", ":- multifile(m/1).\nm(a1).\n");
        var e = Load(how, @":- ensure_loaded(first).
:- multifile(m/1).
m(b1).
:- findall(X, m(X), L), assertz(seen(L)).
m(b2).
");
        Holds(e, "seen([a1, b1]).");
        Holds(e, "findall(X, m(X), L), L == [a1, b1, b2].");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void TheGoalsAndTheInitializationGoals_RunInTheirOrder(string how)
    {
        var e = Load(how, @":- dynamic(ord/1).
:- initialization(assertz(ord(init_a))).
a(1).
:- assertz(ord(goal_1)).
:- initialization((findall(X, (a(X) ; b(X)), L), assertz(ord(init_b(L))))).
b(2).
:- assertz(ord(goal_2)).
");
        Holds(e, "findall(X, ord(X), L), L == [goal_1, goal_2, init_a, init_b([1, 2])].");
    }

    // ---- what a goal asserts before the file names the predicate ----

    [Theory]
    [InlineData("string", "consult", "[0, 1]")]
    [InlineData("file", "consult", "[0, 1]")]
    [InlineData("goal", "consult", "[0, 1]")]
    [InlineData("string", "reconsult", "[1]")]
    [InlineData("file", "reconsult", "[1]")]
    [InlineData("goal", "reconsult", "[1]")]
    public void AnAssertBeforeTheFileDeclaresThePredicate_IsAnAssertBeforeTheLoad(
        string how, string load, string expected)
    {
        var e = Load(how, @":- assertz(d(0)).
:- dynamic(d/1).
d(1).
", load: load);
        Holds(e, $"findall(X, d(X), L), L == {expected}.");
        Holds(e, "predicate_property(d(_), dynamic).");
    }

    [Theory]
    [InlineData("string", "consult", "[0, 1, 2]", "dynamic")]
    [InlineData("file", "consult", "[0, 1, 2]", "dynamic")]
    [InlineData("goal", "consult", "[0, 1, 2]", "dynamic")]
    [InlineData("string", "reconsult", "[1, 2]", "static")]
    [InlineData("file", "reconsult", "[1, 2]", "static")]
    [InlineData("goal", "reconsult", "[1, 2]", "static")]
    public void AnAssertBeforeTheFileDefinesThePredicate_IsAnAssertBeforeTheLoad(
        string how, string load, string expected, string kind)
    {
        var warnings = new StringWriter();
        var e = Load(how, @":- assertz(p(0)).
p(1).
p(2).
", warnings, load);
        Holds(e, $"findall(X, p(X), L), L == {expected}.");
        Holds(e, $"predicate_property(p(_), {kind}).");
        Assert.DoesNotContain("permission_error", warnings.ToString());
    }

    // ---- loading a file again ----

    private const string GoalOnQ =
        ":- (catch(q(X), _, fail) -> assertz(user:seen(q_before(X))) ; assertz(user:seen(q_before(none)))).\n";
    private const string GoalOnR =
        ":- (catch(r(X), _, fail) -> assertz(user:seen(r_end(X))) ; assertz(user:seen(r_end(none)))).\n";

    // A predicate is replaced where the load reaches its first clause; one the
    // text no longer defines stays.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AReconsult_ReplacesAPredicateAtItsFirstClause(string how)
    {
        var e = Load(how, "q(1).\nr(1).\n", load: "reconsult");
        Write("t.pl", GoalOnQ + "q(2).\n" + GoalOnR);
        Run(e, how, "reconsult");
        Holds(e, "findall(S, seen(S), L), L == [q_before(1), r_end(1)].");
        Holds(e, "findall(X, q(X), L), L == [2].");
        Holds(e, "r(1).");
    }

    // A module loaded again starts empty: its previous load goes as the load
    // starts.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AModuleLoadedAgain_StartsWithoutItsPreviousLoad(string how)
    {
        var e = Load(how, ":- module(mm, [q/1, r/1]).\nq(1).\nr(1).\n");
        Write("t.pl", ":- module(mm, [q/1]).\n" + GoalOnQ + "q(2).\n" + GoalOnR);
        Run(e, how);
        Holds(e, "findall(S, seen(S), L), L == [q_before(none), r_end(none)].");
        Holds(e, "findall(X, mm:q(X), L), L == [2].");
        Holds(e, "\\+ catch(mm:r(_), _, fail).");
    }

    // A predicate the file declares dynamic stays dynamic when the file is
    // loaded again; one an assert made dynamic is the file's static one.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AReconsult_KeepsDynamicOnlyWhatTheFileDeclaresDynamic(string how)
    {
        var e = new PrologEngine { Warnings = new StringWriter() };
        Holds(e, "assertz(p(0)).");
        Write("t.pl", ":- dynamic(d/1).\nd(1).\np(1).\n");
        Run(e, how, "reconsult");
        Run(e, how, "reconsult");
        Holds(e, "findall(X, d(X), L), L == [1], predicate_property(d(_), dynamic).");
        Holds(e, "findall(X, p(X), L), L == [1], predicate_property(p(_), static).");
    }

    // ---- what stays as it was ----

    // Clauses apart with no discontiguous declaration are refused, from the
    // goal directive on: the text above it is loaded, and its goal ran.
    [Theory]
    [InlineData("file")]
    [InlineData("goal")]
    public void ClausesApartAcrossAGoal_AreRefused(string how)
    {
        Write("t.pl", @"p(1).
q(1).
:- assertz(seen(mid)).
p(2).
");
        var e = new PrologEngine { Warnings = new StringWriter() };
        if (how == "file")
            Assert.Contains("p/1 are not contiguous",
                Assert.Throws<InvalidOperationException>(() => e.ConsultFile(PathOf("t.pl"))).Message);
        else
            Holds(e, $"catch(consult('{PathOf("t.pl")}'), error(system_error(Why), _), true), "
                + "atom(Why), sub_atom(Why, _, _, _, 'p/1 are not contiguous').");
        Holds(e, "seen(mid).");
        Holds(e, "findall(X, p(X), L), L == [1].");
    }

    // Under arity_compat a goal directive is not run.
    [Fact]
    public void UnderArityCompat_AGoalDirectiveIsSkipped()
    {
        var warnings = new StringWriter();
        var e = new PrologEngine { Warnings = warnings };
        Holds(e, "set_prolog_flag(arity_compat, true).");
        e.ConsultString(":- assertz(seen(ran)).\np(1).\n");
        Holds(e, "\\+ catch(seen(_), _, fail).");
        Holds(e, "p(1).");
        Assert.Contains("ignored (arity_compat)", warnings.ToString());
    }

    // ---- one file, several segments ----

    // A condition after a stop knows the predicates above the stop.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AConditionAfterAStop_KnowsThePredicatesAboveIt(string how)
    {
        var e = Load(how, @"p(1).
:- true.
:- if(current_predicate(p/1)).
r(yes).
:- else.
r(no).
:- endif.
");
        Holds(e, "findall(X, r(X), L), L == [yes].");
    }

    // A reconsult extends a predicate an earlier segment began, multifile or
    // not, and a clause for another module, and replaces none of them.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AReconsult_ExtendsWhatAnEarlierSegmentBegan(string how)
    {
        var e = Load(how, @":- multifile(m/1).
p(1).
:- true.
p(2).
m(1).
:- true.
m(2).
other:f(1).
:- true.
other:f(2).
", load: "reconsult");
        Run(e, how, "reconsult");
        Holds(e, "findall(X, m(X), L), L == [1, 2].");
        Holds(e, "findall(X, p(X), L), L == [1, 2].");
        Holds(e, "findall(X, other:f(X), L), L == [1, 2].");
    }

    // A dynamic declaration is a mention: what a goal asserts after it stays.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AReconsult_ReplacesADynamicPredicateAtItsDeclaration(string how)
    {
        var e = Load(how, @":- dynamic(e/1).
:- assertz(e(x)).
e(1).
", load: "reconsult");
        Run(e, how, "reconsult");
        Holds(e, "findall(X, e(X), L), L == [x, 1].");
    }

    // A later segment of a module calls the module's own predicates and its
    // imports of an earlier segment, and exports what it defines.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void ALaterSegmentOfAModule_CallsWhatAnEarlierOneHas(string how)
    {
        Write("libs/hostlib.pl", ":- module(hostlib, [hl/1]).\nhl(1).\n");
        var e = Load(how, ":- module(m, [q/1, r/1, mf/1]).\n"
            + $":- assertz(user:library_directory('{PathOf("libs")}')).\n"
            + ":- use_module(library(hostlib)).\n"
            + ":- multifile(mf/1).\n"
            + "loc(2).\n"
            + ":- true.\n"
            + "mf(X) :- loc(X).\n"
            + "mf(X) :- hl(X).\n"
            + "r(X) :- loc(X).\n"
            + "q(X) :- hl(X).\n");
        Holds(e, "m:q(1).");
        Holds(e, "m:r(2).");
        Holds(e, "m:mf(2).");
        Holds(e, "m:mf(1).");
        Holds(e, "q(1), r(2).");
    }

    // A later segment of a module: a clause of a dynamic multifile predicate,
    // stored as the module writes it, and a body an in-file goal_expansion
    // rewrites, call the module's own predicates and imports of an earlier one.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void ALaterSegmentOfAModule_RewritesItsStoredAndExpandedClauses_WithWhatAnEarlierOneHas(string how)
    {
        Write("libs/hostlib.pl", ":- module(hostlib, [hl/1]).\nhl(1).\n");
        var e = Load(how, ":- module(m, [g/1]).\n"
            + $":- assertz(user:library_directory('{PathOf("libs")}')).\n"
            + ":- use_module(library(hostlib)).\n"
            + ":- dynamic(dm/1).\n"
            + ":- multifile(dm/1).\n"
            + "loc(2).\n"
            + "goal_expansion(twice(X), loc(X)).\n"
            + "goal_expansion(once_more(X), hl(X)).\n"
            + ":- true.\n"
            + "dm(X) :- loc(X).\n"
            + "dm(X) :- hl(X).\n"
            + "g(X) :- twice(X).\n"
            + "g(X) :- once_more(X).\n");
        Holds(e, "findall(X, m:dm(X), L), L == [2, 1].");
        Holds(e, "findall(X, m:g(X), L), L == [2, 1].");
    }

    // The same in a module without an export list, whose predicates are its
    // own unless public, with the hooks in the later segment: the clauses
    // they expand there are rewritten again with what an earlier one has.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void ALaterSegmentOfALegacyModule_RewritesItsStoredAndExpandedClauses_WithWhatAnEarlierOneHas(string how)
    {
        Write("libs/hostlib.pl", ":- module(hostlib, [hl/1]).\nhl(1).\n");
        var e = Load(how, ":- module(lm).\n"
            + ":- public g/1.\n"
            + $":- assertz(user:library_directory('{PathOf("libs")}')).\n"
            + ":- use_module(library(hostlib)).\n"
            + ":- dynamic(dm/1).\n"
            + ":- multifile(dm/1).\n"
            + "loc(2).\n"
            + ":- true.\n"
            + "goal_expansion(twice(X), loc(X)).\n"
            + "goal_expansion(once_more(X), hl(X)).\n"
            + "dm(X) :- loc(X).\n"
            + "dm(X) :- hl(X).\n"
            + "g(X) :- twice(X).\n"
            + "g(X) :- once_more(X).\n");
        Holds(e, "findall(X, dm(X), L), L == [2, 1].");
        Holds(e, "findall(X, g(X), L), L == [2, 1].");
    }

    // A clause of a dynamic multifile predicate that a term_expansion of a
    // later segment produces is stored with the module's own predicates of
    // an earlier one.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void ALaterSegmentOfALegacyModule_StoresWhatItsTermExpansionProduces_WithItsOwnPredicates(string how)
    {
        var e = Load(how, @":- module(lm2).
:- dynamic(dm2/1).
:- multifile(dm2/1).
loc2(2).
:- true.
term_expansion(gen, (dm2(X) :- loc2(X))).
gen.
");
        Holds(e, "findall(X, dm2(X), L), L == [2].");
    }

    // `:- module/2` below other text: the text above it stays in user, the
    // text below goes to the module.
    [Theory]
    [InlineData("string")]
    [InlineData("file")]
    [InlineData("goal")]
    public void AModuleDirectiveBelowAStop_TakesTheTextBelowIt(string how)
    {
        var e = Load(how, @"foo.
:- true.
:- module(mz, [bar/0]).
bar.
");
        Holds(e, "foo.");
        Holds(e, "mz:bar.");
    }

    // ---- what a stop costs ----

    // A file loaded by a goal of a linked program, with a goal between its
    // clauses: the next query adopts the load, and nothing is laid out again.
    [Fact]
    public void AGoalBetweenTheClauses_OfALoadInAGoal_LaysNothingOut()
    {
        Write("t.pl", "r(1).\n:- r(1).\nr(2).\n");
        var e = new PrologEngine { Warnings = new StringWriter() };
        e.IlPromotion.Threshold = 0;
        e.ConsultString("x.\n");
        Holds(e, "x.");
        long invalidations = e.PersistentInvalidations;
        Holds(e, $"consult('{PathOf("t.pl")}').");
        Holds(e, "findall(X, r(X), L), L == [1, 2].");
        Assert.Equal(1, e.LoadsAdopted);
        Assert.Equal(invalidations, e.PersistentInvalidations);
    }

    // A reconsult that replaced clauses, then a goal that read the index of
    // clauses: the segment after it, which only adds a new predicate, adds
    // its clauses to the index, which is not taken again from every clause.
    [Fact]
    public void ASegmentAfterAGoal_AddsToTheClauseIndex()
    {
        int q = Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern("q", permanent: true).Id, 1);
        long Builds(string text)
        {
            Write("t.pl", "p(0).\n");
            var e = new PrologEngine { Warnings = new StringWriter() };
            e.IlPromotion.Threshold = 0;
            e.ReconsultFile(PathOf("t.pl"));
            Write("t.pl", text);
            long before = e.StaticClauseIndexBuilds;
            e.ReconsultFile(PathOf("t.pl"));
            Assert.Single(e.StaticClausesFor(q));
            return e.StaticClauseIndexBuilds - before;
        }
        long atTheEnd = Builds("p(1).\nq(1).\n:- catch(clause(p(_), true), _, true).\n");
        Assert.True(atTheEnd > 0, "the index was never taken: the test would show nothing");
        Assert.Equal(atTheEnd, Builds("p(1).\n:- catch(clause(p(_), true), _, true).\nq(1).\n"));
    }
}
