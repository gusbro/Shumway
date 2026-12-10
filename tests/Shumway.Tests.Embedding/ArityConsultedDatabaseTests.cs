using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat, what consult/1 and reconsult/1 load goes
/// into the database, as Arity's interpreter keeps it: a predicate the text
/// defines that the engine does not know yet is dynamic, so assert, retract
/// and abolish work on it, and a later consult brings an abolished one back
/// dynamic again (ADR-040, amendment of 2026-12-10).</summary>
public sealed class ArityConsultedDatabaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_arity_database_" + Guid.NewGuid().ToString("N"));

    public ArityConsultedDatabaseTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static PrologEngine Engine(TextReader? input = null)
    {
        var quiet = new StringWriter();
        var engine = new PrologEngine { Warnings = quiet, Error = quiet, Out = quiet };
        if (input is not null) engine.In = input;
        Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    private string FileOf(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path.Replace('\\', '/');
    }

    [Fact]
    public void AConsultedPredicate_IsDynamic()
    {
        string f = FileOf("data.ari", "p(1).\np(2).\n");
        var engine = Engine();
        Holds(engine, $"consult('{f}').");
        Holds(engine, "predicate_property(p(_), dynamic).");
        Holds(engine, "retract(p(1)), findall(X, p(X), L), L == [2].");
        Holds(engine, "assertz(p(3)), findall(X, p(X), L), L == [2, 3].");
    }

    [Fact]
    public void AnAbolishedPredicate_ComesBackDynamic_AndGoesAgain()
    {
        string f = FileOf("data.ari", "p(1).\np(2).\n");
        var engine = Engine();
        Holds(engine, "assert(p(0)), abolish(p/1).");
        Holds(engine, $"consult('{f}'), abolish(p/1), \\+ p(_).");
        Holds(engine, $"reconsult('{f}'), findall(X, p(X), L), L == [1, 2].");
        Holds(engine, @"abolish(p/1), \+ p(_).");
        Holds(engine, $"reconsult('{f}'), abolish(p/1), \\+ p(_).");
    }

    [Fact]
    public void AReconsult_ReplacesWhatTheDatabaseHas_AndKeepsItDynamic()
    {
        string f = FileOf("data.ari", "p(1).\np(2).\n");
        var engine = Engine();
        Holds(engine, $"consult('{f}'), assertz(p(9)).");
        Holds(engine, $"reconsult('{f}'), findall(X, p(X), L), L == [1, 2].");
        Holds(engine, "predicate_property(p(_), dynamic), retract(p(2)), findall(X, p(X), L), L == [1].");
    }

    [Fact]
    public void AConsult_AddsToWhatTheDatabaseHas()
    {
        string f = FileOf("data.ari", "p(1).\np(2).\n");
        var engine = Engine();
        Holds(engine, $"assertz(p(0)), consult('{f}'), findall(X, p(X), L), L == [0, 1, 2].");
    }

    [Fact]
    public void RulesAndGrammarRules_AreDynamicToo()
    {
        string f = FileOf("rules.ari",
            "big(X) :- num(X), X > 1.\nnum(1).\nnum(2).\n"
            + "greeting --> [hello], who.\nwho --> [world].\n");
        var engine = Engine();
        Holds(engine, $"consult('{f}').");
        Holds(engine, "predicate_property(big(_), dynamic), clause(big(X), B), B \\== true.");
        Holds(engine, "findall(X, big(X), L), L == [2].");
        Holds(engine, "predicate_property(greeting(_, _), dynamic), phrase(greeting, [hello, world]).");
        Holds(engine, @"retractall(who(_, _)), \+ phrase(greeting, [hello, world]).");
    }

    [Fact]
    public void AListOfFiles_LoadsIntoTheDatabase()
    {
        string f = FileOf("one.ari", "p(1).\n");
        string g = FileOf("two.ari", "q(2).\n");
        var engine = Engine();
        Holds(engine, $"['{f}', '{g}'].");
        Holds(engine, "predicate_property(p(_), dynamic), predicate_property(q(_), dynamic).");
    }

    [Fact]
    public void ConsultOfUser_LoadsIntoTheDatabase()
    {
        var engine = Engine(new StringReader("u(1).\nu(2).\nend_of_file.\n"));
        Holds(engine, "consult(user).");
        Holds(engine, "predicate_property(u(_), dynamic), retract(u(1)), findall(X, u(X), L), L == [2].");
    }

    [Fact]
    public void TheQueryThatConsults_SeesAndChangesTheClauses()
    {
        string f = FileOf("data.ari", "p(1).\np(2).\n");
        var engine = Engine();
        Holds(engine, $"consult('{f}'), findall(X, p(X), L), L == [1, 2], retract(p(1)), \\+ p(1).");
        Holds(engine, "findall(X, p(X), L), L == [2].");
    }

    [Fact]
    public void AStaticPredicateOfTheProgram_StaysStatic()
    {
        string f = FileOf("more.ari", "s(2).\n");
        var engine = Engine();
        engine.ConsultString("s(1).\n");
        Holds(engine, $"consult('{f}').");
        Holds(engine, @"\+ predicate_property(s(_), dynamic).");
        Holds(engine, "findall(X, s(X), L), L == [1, 2].");
    }

    [Theory]
    [InlineData("last([x], mine).\n", "last(_, _)")]
    [InlineData("atom_length(x, 99).\n", "atom_length(_, _)")]
    public void APredicateOfTheEngine_IsNotMadeDynamic(string text, string head)
    {
        string f = FileOf("known.ari", text);
        var engine = Engine();
        Holds(engine, $"consult('{f}').");
        Holds(engine, $"\\+ predicate_property({head}, dynamic).");
    }

    [Fact]
    public void ALocalOfAModule_IsNotTakenOver()
    {
        string m = FileOf("m.pl", ":- module(m).\n:- public run/1.\nrun(X) :- helper(X).\nhelper(module).\n");
        string f = FileOf("helpers.ari", "helper(file).\n");
        var engine = Engine();
        Holds(engine, $"consult('{m}'), findall(X, run(X), L), L == [module].");
        Holds(engine, @"\+ predicate_property(run(_), dynamic).");
        Holds(engine, $"consult('{f}').");
        Holds(engine, @"\+ predicate_property(helper(_), dynamic).");
        Holds(engine, "findall(X, run(X), L), L == [module].");
    }

    [Fact]
    public void TheExpansionHooks_KeepExpanding()
    {
        string hook = FileOf("hook.ari", "term_expansion(old(X), new(X)).\n");
        string f = FileOf("old.ari", "old(1).\n");
        var engine = Engine();
        Holds(engine, $"consult('{hook}'), consult('{f}').");
        Holds(engine, @"\+ predicate_property(term_expansion(_, _), dynamic).");
        Holds(engine, "new(1).");
    }

    [Fact]
    public void ATabledPredicate_StaysTabled()
    {
        string f = FileOf("tab.ari",
            ":- table conn/2.\n"
            + "conn(X, Y) :- conn(X, Z), edge(Z, Y).\n"
            + "conn(X, Y) :- edge(X, Y).\n"
            + "edge(a, b).\nedge(b, c).\nedge(c, a).\n");
        var engine = Engine();
        Holds(engine, $"consult('{f}').");
        Holds(engine, "findall(Y, conn(a, Y), L), msort(L, S), S == [a, b, c].");
    }

    [Fact]
    public void TheHostsConsult_IsTheCompiledProgram()
    {
        string f = FileOf("data.ari", "p(1).\n");
        var engine = Engine();
        engine.ConsultFile(f);
        engine.ConsultString("q(1).\n");
        Holds(engine, @"\+ predicate_property(p(_), dynamic), \+ predicate_property(q(_), dynamic).");
    }

    [Fact]
    public void WithoutTheFlag_AConsultIsStatic()
    {
        string f = FileOf("data.pl", "p(1).\n");
        var quiet = new StringWriter();
        var engine = new PrologEngine { Warnings = quiet, Error = quiet };
        Holds(engine, $"consult('{f}').");
        Holds(engine, @"\+ predicate_property(p(_), dynamic).");
        Holds(engine, "catch((retract(p(1)), fail), error(permission_error(_, _, _), _), true).");
    }

    [Fact]
    public void ALoadTheTextsGoalStarts_IsNotPartOfIt()
    {
        string inner = FileOf("inner.pl", "b(1).\n");
        string outer = FileOf("outer.ari", $"a(1).\n:- initialization(ensure_loaded('{inner}')).\n");
        var engine = Engine();
        Holds(engine, $"consult('{outer}'), b(1).");
        Holds(engine, "predicate_property(a(_), dynamic).");
        Holds(engine, @"\+ predicate_property(b(_), dynamic).");
    }

    [Fact]
    public void ALoadThatFails_LeavesTheNextConsultAsItWas()
    {
        string broken = FileOf("broken.shum", "not a bundle");
        var engine = Engine();
        Assert.ThrowsAny<InvalidDataException>(() => engine.Query($"consult('{broken}')."));
        engine.ConsultString("h(1).\n");
        Holds(engine, @"\+ predicate_property(h(_), dynamic).");
    }

    [Fact]
    public void ABundleProgram_AbolishesAndReconsultsItsData()
    {
        string f = FileOf("spec.ari", "spec(1).\nspec(2).\n");
        var obj = ShmoCompiler.TryCompileSource(
            ":- dynamic spec/1.\n"
            + ":- public load/1.\n"
            + "load(F) :- abolish(spec/1), reconsult(F).\n",
            "loader", arityCompat: true);
        Assert.True(obj.Success, string.Join("; ", obj.Errors));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj.Object! },
            EntryPoints = new[] { new PredicateRef("load", 1) },
        });
        Assert.True(linked.Success);
        var quiet = new StringWriter();
        var engine = new PrologEngine { Warnings = quiet, Error = quiet };
        engine.LoadBundle(linked.Bundle!);
        Holds(engine, $"load('{f}'), findall(X, spec(X), L), L == [1, 2].");
        Holds(engine, $"load('{f}'), findall(X, spec(X), L), L == [1, 2].");
        Holds(engine, @"abolish(spec/1), \+ spec(_).");
    }
}
