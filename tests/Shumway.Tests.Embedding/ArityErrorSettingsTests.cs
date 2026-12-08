using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>library(arity_compat)'s fileerrors/2, syntaxerrors/2 and
/// errcode/2. On, a file or syntax error is raised or reported as always;
/// off, the call fails or the consult goes on in silence. Either way the error
/// leaves its Arity code for errcode/2.</summary>
public sealed class ArityErrorSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_arity_errors_" + Guid.NewGuid().ToString("N"));

    public ArityErrorSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static PrologEngine Engine(StringWriter? warnings = null)
    {
        var engine = new PrologEngine { Warnings = warnings ?? new StringWriter() };
        Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        engine.ConsultString("loaded.\n");
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    private string PathOf(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    [Fact]
    public void TheSettings_StartOn_AndKeepAChangeAcrossQueries()
    {
        var engine = Engine();
        Holds(engine, "fileerrors(F, F), F == on, syntaxerrors(S, S), S == on.");
        Holds(engine, "fileerrors(on, off), syntaxerrors(on, off).");
        Holds(engine, "fileerrors(F, on), F == off, syntaxerrors(S, on), S == off.");
        Holds(engine, @"fileerrors(F, F), F == on, \+ fileerrors(off, off), fileerrors(G, G), G == on.");
    }

    [Theory]
    [InlineData(@"catch((fileerrors(_, maybe), fail), error(domain_error(flag_value, maybe), _), true).")]
    [InlineData(@"catch((syntaxerrors(_, 1), fail), error(type_error(atom, 1), _), true).")]
    [InlineData(@"catch((fileerrors(_, _), fail), error(instantiation_error, _), true).")]
    [InlineData(@"catch((errcode(_, foo), fail), error(type_error(integer, foo), _), true).")]
    public void ASettingThatIsNone_IsAnError(string goal) => Holds(Engine(), goal);

    [Fact]
    public void TheCode_IsWhatTheProgramLeft()
    {
        var engine = Engine();
        Holds(engine, "errcode(C, C), C == 0, errcode(_, 7).");
        Holds(engine, "errcode(C, 0), C == 7, errcode(D, D), D == 0.");
    }

    // {0} is a file that is not there, {1} one in a directory that is not
    // there, {2} a file that is, {3} a directory.
    [Theory]
    [InlineData(@"open('{0}', read, _)", 1001)]
    [InlineData(@"open('{1}', read, _)", 1002)]
    [InlineData(@"open('{0}', read, _, [])", 1001)]
    [InlineData(@"open('{3}', read, _)", 1004)]
    [InlineData(@"see('{3}')", 1004)]
    [InlineData(@"see('{0}')", 1001)]
    [InlineData(@"tell('{1}')", 1002)]
    [InlineData(@"consult('{0}')", 1001)]
    [InlineData(@"consult(['{0}', '{2}'])", 1001)]
    [InlineData(@"reconsult('{1}')", 1002)]
    [InlineData(@"delete('{0}')", 1001)]
    [InlineData(@"rename('{0}', '{0}.x')", 1001)]
    [InlineData(@"rename('{2}', '{2}')", 1004)]
    public void AFileError_RaisesUnderOn_AndFailsUnderOff(string call, int code)
    {
        File.WriteAllText(Path.Combine(_dir, "here.pl"), "here.\n");
        string goal = string.Format(call, PathOf("missing.pl"), PathOf("nodir/missing.pl"), PathOf("here.pl"),
            _dir.Replace('\\', '/'));
        var engine = Engine();
        Holds(engine, $"catch({goal}, error(_, _), true), errcode(C, 0), C == {code}.");
        Holds(engine, $"fileerrors(_, off), \\+ {goal}, errcode(C, 0), C == {code}.");
        // A list of files stops at the one that is not there.
        Holds(engine, @"\+ catch(here, _, fail).");
        Assert.True(File.Exists(Path.Combine(_dir, "here.pl")));
    }

    private string Terms()
    {
        string path = PathOf("terms.txt");
        File.WriteAllText(path, "a(1).\nb(2 :- .\nc(3).\n");
        return path;
    }

    [Theory]
    [InlineData("read(S, T)")]
    [InlineData("read_term(S, T, [])")]
    public void ASyntaxError_RaisesUnderOn_AndFailsTheReadUnderOff(string read)
    {
        string path = Terms();
        var engine = Engine();
        string first = read.Replace("T", "A"), bad = read.Replace("T", "_"), last = read.Replace("T", "Z");
        Holds(engine, $@"open('{path}', read, S), {first}, A == a(1),
                         catch({bad}, error(syntax_error(_), _), true), errcode(E, 0), E == 1,
                         {last}, Z == c(3), close(S).");
        Holds(engine, $@"syntaxerrors(_, off), open('{path}', read, S), {first}, A == a(1),
                         \+ {bad}, errcode(E, 0), E == 1,
                         {last}, Z == c(3), close(S).");
    }

    [Fact]
    public void ASyntaxError_FailsReadOne_UnderOff()
    {
        string path = Terms();
        Holds(Engine(), $@"syntaxerrors(_, off), see('{path}'), read(A), \+ read(_), read(C), seen,
                           A == a(1), C == c(3), errcode(E, 0), E == 1.");
    }

    [Fact]
    public void AConsult_ReportsASyntaxErrorUnderOn_AndGoesOnInSilenceUnderOff()
    {
        string path = PathOf("clauses.pl");
        File.WriteAllText(path, "p(1).\np(2 :- .\np(3).\n");

        var said = new StringWriter();
        var engine = Engine(said);
        Holds(engine, $"consult('{path}'), findall(X, p(X), L), L == [1, 3], errcode(E, 0), E == 1.");
        Assert.Contains("syntax error", said.ToString());

        var quiet = new StringWriter();
        engine = Engine(quiet);
        Holds(engine, $"syntaxerrors(_, off), consult('{path}'), findall(X, p(X), L), L == [1, 3], errcode(E, 0), E == 1.");
        Assert.DoesNotContain("syntax error", quiet.ToString());
    }
}
