using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat, a text whose clauses for a predicate are not
/// together loads as Arity loads it: every clause, in the order of the text,
/// with no error and no warning. Without the flag the split is an error.</summary>
public sealed class ArityDiscontiguousClausesTests : IDisposable
{
    private const string Split = "p(1).\np(2).\nq(a).\np(3).\n";

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_arity_split_" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _said = new();

    public ArityDiscontiguousClausesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private PrologEngine Engine(bool arity = true)
    {
        var engine = new PrologEngine { Warnings = _said, Error = _said, Out = _said };
        if (arity) Holds(engine, "set_prolog_flag(arity_compat, true).");
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    private void NothingSaid() => Assert.Equal("", _said.ToString());

    private string FileOf(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path.Replace('\\', '/');
    }

    [Theory]
    [InlineData("consult")]
    [InlineData("reconsult")]
    public void ALoadInAQuery_TakesEveryClause_InTheOrderOfTheText(string load)
    {
        string f = FileOf("split.ari", Split);
        var engine = Engine();
        Holds(engine, $"{load}('{f}').");
        Holds(engine, "findall(X, p(X), L), L == [1, 2, 3].");
        Holds(engine, "findall(X, q(X), L), L == [a].");
        NothingSaid();
    }

    [Fact]
    public void AReconsult_ReplacesThePredicateOnce()
    {
        string f = FileOf("split.ari", Split);
        var engine = Engine();
        Holds(engine, $"assertz(p(0)), reconsult('{f}'), findall(X, p(X), L), L == [1, 2, 3].");
        Holds(engine, $"reconsult('{f}'), findall(X, p(X), L), L == [1, 2, 3].");
        Holds(engine, $"consult('{f}'), findall(X, p(X), L), L == [1, 2, 3, 1, 2, 3].");
        NothingSaid();
    }

    [Fact]
    public void RulesAndFactsOfOnePredicate_RunInTheOrderOfTheText()
    {
        string f = FileOf("rules.ari",
            "r(X) :- X = first.\ns(1).\nr(second).\ns(2).\nr(X) :- s(X).\n");
        var engine = Engine();
        Holds(engine, $"consult('{f}').");
        Holds(engine, "findall(X, r(X), L), L == [first, second, 1, 2].");
        Holds(engine, "findall(X, s(X), L), L == [1, 2].");
        NothingSaid();
    }

    [Fact]
    public void TheHostsLoad_TakesEveryClause_InTheOrderOfTheText()
    {
        string f = FileOf("split.ari", Split);
        var engine = Engine();
        engine.ConsultFile(f);
        engine.ConsultString("t(1).\nu(1).\nt(2).\n");
        Holds(engine, "findall(X, p(X), L), L == [1, 2, 3].");
        Holds(engine, "findall(X, t(X), L), L == [1, 2].");
        NothingSaid();
    }

    [Fact]
    public void ABundlesProgram_ReconsultsASplitText()
    {
        string f = FileOf("data.ari", Split);
        var obj = ShmoCompiler.TryCompileSource(
            ":- public load/1.\n"
            + ":- public w/1.\n"
            + "load(F) :- reconsult(F).\n"
            + "w(1).\nv(1).\nw(2).\n",
            "loader", arityCompat: true);
        Assert.True(obj.Success, string.Join("; ", obj.Errors));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj.Object! },
            EntryPoints = new[] { new PredicateRef("load", 1), new PredicateRef("w", 1) },
        });
        Assert.True(linked.Success);
        // The bundle turns the flag on.
        var engine = Engine(arity: false);
        engine.LoadBundle(linked.Bundle!);
        Holds(engine, "findall(X, w(X), L), L == [1, 2].");
        Holds(engine, $"load('{f}'), findall(X, p(X), L), L == [1, 2, 3].");
        Holds(engine, $"load('{f}'), findall(X, p(X), L), L == [1, 2, 3].");
        NothingSaid();
    }

    [Fact]
    public void WithoutTheFlag_ASplitTextIsAnError()
    {
        string f = FileOf("split.pl", Split);
        var engine = Engine(arity: false);
        Holds(engine,
            $"catch(consult('{f}'), error(system_error(M), _), true), "
            + "atom(M), sub_atom(M, _, _, _, 'not contiguous').");
        Holds(engine, @"\+ catch(p(_), _, fail).");
    }
}
