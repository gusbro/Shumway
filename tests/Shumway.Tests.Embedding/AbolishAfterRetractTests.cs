using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A dynamic predicate retracted from and then abolished, or
/// reconsulted, inside one query. The retract leaves the clause's entry in the
/// chain, retired, and the sweep hands its bytes to later asserts; the abolish
/// that follows must not stamp a death into those bytes, which by then hold
/// another predicate's clause.</summary>
public sealed class AbolishAfterRetractTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_abolish_after_retract_" + Guid.NewGuid().ToString("N"));

    public AbolishAfterRetractTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // Twenty clauses, four retracted from the middle: a sweep frees them,
    // and four retired of twenty is too few for the entries to be dropped.
    private const string Churn = @"
        :- dynamic p/1, q/1.
        fill_p(I, N) :- I > N, !.
        fill_p(I, N) :- assertz(p(I)), J is I + 1, fill_p(J, N).
        drop_p(I, N) :- I > N, !.
        drop_p(I, N) :- once(retract(p(I))), J is I + 1, drop_p(J, N).
        ";

    private static PrologEngine Engine(bool arityCompat = false)
    {
        var quiet = new StringWriter();
        var e = new PrologEngine { Warnings = quiet, Error = quiet, Out = quiet };
        e.IlPromotion.Threshold = 0;   // the chain is the interpreter's
        if (arityCompat) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Churn);
        return e;
    }

    [Theory]
    // Same shape as p's clauses: each lands where a retracted one was.
    [InlineData("assertz(q(1)), assertz(q(2)), assertz(q(3)), assertz(q(4))",
                "[q(1), q(2), q(3), q(4)]")]
    // Another shape: the old death slots fall inside its instructions.
    [InlineData("assertz(q(f(a, b, c, d))), assertz(q(g(x, y)))",
                "[q(f(a, b, c, d)), q(g(x, y))]")]
    public void Abolish_LeavesTheCodeThatReusedARetractedClauseAlone(string asserts, string expected)
    {
        var e = Engine();
        Assert.True(e.Query(
            "fill_p(1, 20), drop_p(5, 8), " + asserts + ", abolish(p/1), "
            + "findall(q(X), q(X), L), L == " + expected + ".").Success);
        // ANTI-VACUITY: the retracted clauses were swept, so their bytes
        // were there to reuse.
        Assert.True(e.ChainReclaims >= 1, $"only {e.ChainReclaims} sweeps");
    }

    // One retract is too few for a sweep, so the retracted clause is still
    // linked and its bytes are its own: a second, later death would show it
    // to a goal that began after the retract and is walking the chain.
    [Fact]
    public void Abolish_DoesNotBringARetractedClauseBackForAGoalInFlight()
    {
        var e = Engine();
        Assert.True(e.Query(
            "fill_p(1, 8), once(retract(p(5))), "
            + "findall(X, (p(X), (X =:= 4 -> abolish(p/1) ; true)), L), "
            + "L == [1, 2, 3, 4, 6, 7, 8].").Success);
    }

    // A reconsult drops what the database has of the predicates its file
    // defines, through the same path.
    [Fact]
    public void AReconsult_LeavesTheCodeThatReusedARetractedClauseAlone()
    {
        string file = Path.Combine(_dir, "data.pl");
        File.WriteAllLines(file, new[] { "p(100).", "p(101)." });
        var e = Engine(arityCompat: true);
        Assert.True(e.Query(
            "fill_p(1, 20), drop_p(5, 8), assertz(q(f(a, b, c, d))), assertz(q(g(x, y))), "
            + "reconsult('" + file.Replace(Path.DirectorySeparatorChar, '/') + "'), "
            + "findall(q(X), q(X), L), L == [q(f(a, b, c, d)), q(g(x, y))], "
            + "findall(Y, p(Y), Ps), Ps == [100, 101].").Success);
        Assert.True(e.ChainReclaims >= 1, $"only {e.ChainReclaims} sweeps");
    }
}
