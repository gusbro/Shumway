using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-077: a predicate may be dynamic and tabled. Every database
/// operation works on it under its own name, each change empties its table,
/// and the name that keeps its clauses shows nowhere. Each case runs
/// interpreted and compiled at the first call.</summary>
public sealed class TablingDynamicTests
{
    private const string Report = @"
        t(Goal) :- ( catch(Goal, error(E, _), (write(E), true)) -> true ; write(fails) ).
        srt(T, G) :- findall(T, G, L0), msort(L0, L), write(L).
        all(T, G) :- findall(T, G, L), write(L).
        ";

    private static void Session(Action<PrologEngine> load, params (string Goal, string Written)[] steps)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var output = new StringWriter();
            var engine = new PrologEngine { Out = output, Error = TextWriter.Null };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = threshold;
            engine.ConsultString(Report);
            load(engine);
            foreach (var (goal, written) in steps)
            {
                output.GetStringBuilder().Clear();
                Assert.True(engine.Query($"t(({goal})).").Success);
                Assert.Equal(written, output.ToString().Replace("\r\n", "\n"));
            }
        }
    }

    private const string Clauses = @"
        p(1).
        p(X) :- p(Y), X is Y * 2, X < 20.
        ";

    [Theory]
    [InlineData(@":- dynamic p/1. :- table p/1.")]
    [InlineData(@":- table p/1. :- dynamic p/1.")]
    public void EachDatabaseOperation_WorksUnderThePredicatesName(string declarations)
    {
        Session(engine => engine.ConsultString(declarations + Clauses),
            ("srt(X, p(X))", "[1,2,4,8,16]"),
            ("assertz(p(3)), srt(X, p(X))", "[1,2,3,4,6,8,12,16]"),
            ("asserta(p(5)), srt(X, p(X))", "[1,2,3,4,5,6,8,10,12,16]"),
            ("retract(p(1)), srt(X, p(X))", "[3,5,6,10,12]"),
            ("all(X, clause(p(X), true))", "[5,3]"),
            ("clause(p(_), (p(_), _)), write(found)", "found"),
            ("( predicate_property(p(_), dynamic) -> write(dynamic) ; write(static) )", "dynamic"),
            ("all(X, retract(p(X))), srt(Y, p(Y))", "[5,3][]"),
            ("assertz(p(7)), srt(X, p(X))", "[7,14]"),
            ("retract((p(_) :- p(_), _)), srt(X, p(X))", "[7]"),
            ("assertz(p(6), R), clause(H, B, R), write(H-B), erase(R), srt(X, p(X))", "p(6)-true[7]"),
            ("retractall(p(_)), srt(X, p(X))", "[]"),
            ("assertz(p(9)), abolish(p/1), srt(X, p(X))", "[]"),
            ("assertz(p(4)), srt(X, p(X))", "[4]"),
            ("listing(p/1)", ":- dynamic p/1.\n:- table p/1.\np(4).\n\n"),
            ("all(N, (current_predicate(N/1), sub_atom(N, 0, _, _, '$shum'))), current_predicate(p/1)", "[]"));
    }

    private const string Module = @"
        :- module(m, [answers/1, add/1, del/1, facts/1, wipe/0]).
        :- dynamic p/1.
        :- table p/1.
        p(1).
        p(X) :- p(Y), X is Y * 2, X < 20.
        answers(L) :- findall(X, p(X), L0), msort(L0, L).
        add(X) :- assertz(p(X)).
        del(X) :- retract(p(X)).
        facts(L) :- findall(X, clause(p(X), true), L).
        wipe :- retractall(p(_)).
        ";

    [Fact]
    public void AModulesPredicate_IsReachedFromItsCodeAndByItsQualifiedName()
    {
        Session(engine => engine.ConsultString(Module),
            ("answers(L), write(L)", "[1,2,4,8,16]"),
            ("add(3), answers(L), write(L)", "[1,2,3,4,6,8,12,16]"),
            ("del(1), answers(L), write(L)", "[3,6,12]"),
            ("facts(L), write(L)", "[3]"),
            ("assertz(m:p(5)), answers(L), write(L)", "[3,5,6,10,12]"),
            ("retract(m:p(3)), all(X, clause(m:p(X), true))", "[5]"),
            ("( predicate_property(m:p(_), dynamic) -> write(dynamic) ; write(static) )", "dynamic"),
            ("srt(X, m:p(X))", "[5,10]"),
            ("wipe, answers(L), write(L)", "[]"),
            ("abolish(m:p/1), add(2), answers(L), write(L)", "[2]"),
            ("p(_)", "existence_error(procedure,p/1)"));
    }

    [Fact]
    public void AModuleLoadedByAGoal_TablesInThatQueryAndTheNext()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-tbldyn-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "m.pl");
            File.WriteAllText(file, Module);
            string path = file.Replace('\\', '/');
            Session(_ => { },
                ($"consult('{path}'), answers(L), write(L)", "[1,2,4,8,16]"),
                ("answers(L), write(L)", "[1,2,4,8,16]"),
                ("add(3), answers(L), write(L)", "[1,2,3,4,6,8,12,16]"),
                ("answers(L), write(L)", "[1,2,3,4,6,8,12,16]"),
                ($"reconsult('{path}'), answers(L), write(L)", "[1,2,4,8,16]"),
                ("del(1), add(5), answers(L), write(L)", "[5,10]"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ADynamicPredicate_ALaterTextTables_KeepsItsClauses()
    {
        Session(engine =>
            {
                engine.ConsultString(@":- dynamic p/1. p(1). p(X) :- p(Y), X is Y * 2, X < 20.");
                Assert.True(engine.Query("assertz(p(3)).").Success);
                engine.ConsultString(@":- table p/1.");
            },
            ("srt(X, p(X))", "[1,2,3,4,6,8,12,16]"),
            ("retract(p(1)), srt(X, p(X))", "[3,6,12]"),
            ("all(X, clause(p(X), true))", "[3]"));
    }

    [Fact]
    public void ATabledPredicate_ALaterTextMakesDynamic_KeepsItsClauses()
    {
        Session(engine =>
            {
                engine.ConsultString(@":- table p/1. p(1). p(X) :- p(Y), X is Y * 2, X < 20.");
                Assert.True(engine.Query("p(16).").Success);
                engine.ConsultString(@":- dynamic p/1.");
            },
            ("srt(X, p(X))", "[1,2,4,8,16]"),
            ("assertz(p(3)), srt(X, p(X))", "[1,2,3,4,6,8,12,16]"),
            ("( predicate_property(p(_), dynamic) -> write(dynamic) ; write(static) )", "dynamic"));
    }

    [Fact]
    public void ASecondText_AddsClauses()
    {
        Session(engine =>
            {
                engine.ConsultString(@":- dynamic p/1. :- table p/1. p(1).");
                engine.ConsultString(@"p(X) :- p(Y), X is Y * 2, X < 20.");
            },
            ("srt(X, p(X))", "[1,2,4,8,16]"),
            ("all(X, clause(p(X), true))", "[1]"));
    }

    [Theory]
    [InlineData(@":- multifile mf/1. :- table mf/1.")]
    [InlineData(@":- table mf/1. :- multifile mf/1.")]
    public void AMultifilePredicate_IsTabledOverTheClausesOfEveryText(string declarations)
    {
        Session(engine =>
            {
                engine.ConsultString(declarations + @" mf(1).");
                engine.ConsultString(@":- multifile mf/1. mf(2). mf(X) :- mf(Y), X is Y + 10, X < 25.");
            },
            ("srt(X, mf(X))", "[1,2,11,12,21,22]"),
            ("assertz(mf(3)), srt(X, mf(X))", "[1,2,3,11,12,13,21,22,23]"),
            ("all(P, (member(P, [dynamic, multifile, static]), predicate_property(mf(_), P)))", "[dynamic,multifile]"));
    }

    [Fact]
    public void AnotherTable_FollowsTheChanges()
    {
        Session(engine => engine.ConsultString(@"
                :- dynamic p/1.
                :- table p/1, q/1.
                p(1).
                q(X) :- p(Y), X is Y + 100."),
            ("srt(X, q(X))", "[101]"),
            ("assertz(p(2)), srt(X, q(X))", "[101,102]"),
            ("retract(p(1)), srt(X, q(X))", "[102]"));
    }

    [Fact]
    public void ANegationOverIt_IsMarked_AndFollowsTheChanges()
    {
        Session(engine => engine.ConsultString(@"
                :- dynamic lost/1.
                :- table lost/1, kept/1.
                thing(a). thing(b).
                lost(a).
                kept(X) :- thing(X), \+ lost(X)."),
            ("srt(X, kept(X))", "[b]"),
            ("assertz(lost(b)), srt(X, kept(X))", "[]"),
            ("retractall(lost(_)), srt(X, kept(X))", "[a,b]"));
    }

    [Fact]
    public void ARestoredState_HasThePredicateAsItWasSaved()
    {
        const string program = @":- dynamic p/1. :- table p/1." + Clauses;
        var saved = new PrologEngine { Error = TextWriter.Null };
        saved.ConsultString(program);
        Assert.True(saved.Query("assertz(p(3)), p(12).").Success);
        byte[] state = saved.SaveStateToBytes();
        Session(engine =>
            {
                engine.ConsultString(@":- dynamic p/1. :- table p/1. p(100). q(1).");
                Assert.True(engine.Query("p(100).").Success);
                engine.RestoreStateFromBytes(state);
                engine.ConsultString(Report);
            },
            ("srt(X, p(X))", "[1,2,3,4,6,8,12,16]"),
            ("retract(p(1)), srt(X, p(X))", "[3,6,12]"),
            ("all(X, clause(p(X), true))", "[3]"),
            ("q(_)", "existence_error(procedure,q/1)"));
    }

    private const string Given = @"
        :- module(fm, [fq/1]).
        :- table p/1.
        p(1).
        p(X) :- p(Y), X is Y * 2, X < 20.
        fq(L) :- findall(X, p(X), L0), msort(L0, L).
        ";

    // A static predicate another text defines is replaced by it (ADR-055);
    // a dynamic one takes the clauses. Either way it stays tabled.
    [Theory]
    [InlineData("", "[3,103]")]
    [InlineData(":- dynamic p/1.", "[1,2,3,4,6,8,12,16,101,102,103,104,106,108]")]
    public void AClauseAnotherTextWritesForIt_IsOneOfItsClauses(string dynamic, string answers)
    {
        Session(engine =>
            {
                engine.ConsultString(Given.Replace(":- table p/1.", ":- table p/1. " + dynamic));
                engine.ConsultString(@"fm:p(3). fm:p(X) :- fm:p(Y), X is Y + 100, X < 110.");
            },
            ("fq(L), write(L)", answers),
            ("fq(L), write(L)", answers));
    }

    [Fact]
    public void ATableDeclaredWithNoClause_IsUnknownUntilATextGivesItClauses()
    {
        Session(engine => engine.ConsultString(@":- module(em, [eq/1]). :- table p/1. eq(L) :- findall(X, p(X), L)."),
            ("eq(_)", "existence_error(procedure,p/1)"),
            ("assertz(em:w(1)), eq(_)", "existence_error(procedure,p/1)"));
        Session(engine =>
            {
                engine.ConsultString(@":- table p/1.");
                engine.ConsultString(@"p(1). p(X) :- p(Y), X is Y * 2, X < 20.");
            },
            ("srt(X, p(X))", "[1,2,4,8,16]"));
        Session(engine =>
            {
                engine.ConsultString(@":- module(em, [eq/1]). :- table p/1. eq(L) :- findall(X, p(X), L).");
                engine.ConsultString(@"em:p(1). em:p(X) :- em:p(Y), X is Y * 2, X < 20.");
            },
            ("eq(L), write(L)", "[1,2,4,8,16]"));
    }
}
