using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>library(arity_compat)'s fileerrors/2, syntaxerrors/2 and
/// errcode/2. On, a file or syntax error is reported, and a read goes on to the
/// next term; off, the call fails or the consult goes on in silence. Either way the error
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

    private static PrologEngine Engine(StringWriter? said = null)
    {
        said ??= new StringWriter();
        var engine = new PrologEngine { Warnings = said, Error = said };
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
    [InlineData(@"\+ fileerrors(_, maybe).")]
    [InlineData(@"\+ syntaxerrors(_, 1).")]
    [InlineData(@"\+ fileerrors(_, _).")]
    [InlineData(@"\+ errcode(_, foo).")]
    public void ASettingThatIsNone_Fails(string goal) => Holds(Engine(), goal);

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
    [InlineData(@"open('{0}', read, _)", 1001, "open/3")]
    [InlineData(@"open('{1}', read, _)", 1002, "open/3")]
    [InlineData(@"open('{0}', read, _, [])", 1001, "open/4")]
    [InlineData(@"open('{3}', read, _)", 1004, "open/3")]
    [InlineData(@"see('{3}')", 1004, "see/1")]
    [InlineData(@"see('{0}')", 1001, "see/1")]
    [InlineData(@"tell('{1}')", 1002, "tell/1")]
    [InlineData(@"delete('{0}')", 1001, "delete/1")]
    [InlineData(@"rename('{0}', '{0}.x')", 1001, "rename/2")]
    [InlineData(@"rename('{2}', '{2}')", 1004, "rename/2")]
    public void AFileError_FailsReportedUnderOn_AndInSilenceUnderOff(string call, int code, string predicate)
    {
        File.WriteAllText(Path.Combine(_dir, "here.pl"), "here.\n");
        string goal = string.Format(call, PathOf("missing.pl"), PathOf("nodir/missing.pl"), PathOf("here.pl"),
            _dir.Replace('\\', '/'));

        var said = new StringWriter();
        var engine = Engine(said);
        Holds(engine, $"\\+ catch({goal}, _, true), errcode(C, 0), C == {code}.");
        Assert.Contains($"file error: {predicate}: ", said.ToString());

        var quiet = new StringWriter();
        engine = Engine(quiet);
        Holds(engine, $"fileerrors(_, off), \\+ catch({goal}, _, true), errcode(C, 0), C == {code}.");
        Assert.Equal("", quiet.ToString());

        // Arity raises nothing; the standard does.
        Assert.True(Plain().Query($"catch(({goal}, fail), error(_, _), true).").Success);
        Assert.True(File.Exists(Path.Combine(_dir, "here.pl")));
    }

    private static PrologEngine Plain()
    {
        var quiet = new StringWriter();
        return new PrologEngine { Warnings = quiet, Error = quiet };
    }

    // A load of Arity says nothing of a file that is not there, under either
    // setting: it fails.
    [Theory]
    [InlineData(@"consult('{0}')", 1001)]
    [InlineData(@"consult(['{0}', '{2}'])", 1001)]
    [InlineData(@"reconsult('{1}')", 1002)]
    [InlineData(@"consult('{3}')", 1001)]
    [InlineData(@"reconsult('{3}')", 1001)]
    public void ALoadOfAFileThatIsNotThere_FailsWithoutAWord(string call, int code)
    {
        File.WriteAllText(Path.Combine(_dir, "here.pl"), "here.\n");
        string goal = string.Format(call, PathOf("missing.pl"), PathOf("nodir/missing.pl"), PathOf("here.pl"),
            PathOf("missing"));

        var said = new StringWriter();
        var engine = Engine(said);
        Holds(engine, $"\\+ catch({goal}, _, true), errcode(C, 0), C == {code}.");
        // A list of files stops at the one that is not there.
        Holds(engine, @"\+ catch(here, _, fail).");
        Holds(engine, $"fileerrors(_, off), \\+ catch({goal}, _, true), errcode(C, 0), C == {code}.");
        Assert.Equal("", said.ToString());

        Assert.True(Plain().Query($"catch({goal}, error(existence_error(source_sink, _), _), true).").Success);
    }

    // A name without an extension is the file of that name, else its .ari,
    // else its .pl; the .ari only under the flag.
    [Theory]
    [InlineData("consult")]
    [InlineData("reconsult")]
    public void ANameWithoutAnExtension_IsArityFileFirst(string load)
    {
        File.WriteAllText(Path.Combine(_dir, "shapes.ari"), "shape(ari).\n");
        File.WriteAllText(Path.Combine(_dir, "shapes.pl"), "shape(pl).\n");
        File.WriteAllText(Path.Combine(_dir, "tools.pl"), "tool(pl).\n");
        File.WriteAllText(Path.Combine(_dir, "plain"), "kind(plain).\n");
        File.WriteAllText(Path.Combine(_dir, "plain.ari"), "kind(ari).\n");

        var engine = Engine();
        Holds(engine, $"{load}('{PathOf("shapes")}'), findall(S, shape(S), L), L == [ari].");
        Holds(engine, $"{load}('{PathOf("tools")}'), findall(T, tool(T), L), L == [pl].");
        Holds(engine, $"{load}('{PathOf("plain")}'), findall(K, kind(K), L), L == [plain].");

        var plain = new PrologEngine { Warnings = new StringWriter() };
        Assert.True(plain.Query($"{load}('{PathOf("shapes")}'), findall(S, shape(S), L), L == [pl].").Success);
    }

    [Fact]
    public void AHostsLoad_OfANameWithoutAnExtension_IsArityFileFirst()
    {
        File.WriteAllText(Path.Combine(_dir, "shapes.ari"), "shape(ari).\n");
        File.WriteAllText(Path.Combine(_dir, "shapes.pl"), "shape(pl).\n");

        var engine = Engine();
        engine.ConsultFile(PathOf("shapes"));
        Holds(engine, "findall(S, shape(S), L), L == [ari].");
        engine.ReconsultFile(PathOf("shapes"));
        Holds(engine, "findall(S, shape(S), L), L == [ari].");

        var plain = new PrologEngine { Warnings = new StringWriter() };
        plain.ConsultFile(PathOf("shapes"));
        Assert.True(plain.Query("findall(S, shape(S), L), L == [pl].").Success);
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
    public void ASyntaxError_IsReportedAndPassedOverUnderOn_AndFailsTheReadUnderOff(string read)
    {
        string path = Terms();
        var said = new StringWriter();
        var engine = Engine(said);
        string first = read.Replace("T", "A"), bad = read.Replace("T", "_"), last = read.Replace("T", "Z");
        // On: the read says which term it could not read and gives the next.
        Holds(engine, $@"open('{path}', read, S), {first}, A == a(1),
                         {last}, Z == c(3), errcode(E, 0), E == 1, close(S).");
        Assert.Contains("syntax error:", said.ToString());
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
