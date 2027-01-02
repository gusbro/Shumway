using System.IO;
using System.Linq;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040: under <c>arity_compat</c> a <c>!</c> written in a snip, in
/// the condition of an if-then-else or in <c>not/1</c> and <c>\+</c> cuts the
/// clause, and a goal that fails after it fails the predicate. In the goal of
/// <c>call/1</c> and of <c>findall/3</c> and <c>bagof/3</c> it cuts to that goal.
/// Without the mode each is local to its goal. The answers under the mode are
/// those of Arity/Prolog32.</summary>
public sealed class ArityCutReachTests
{
    private const string Clauses = @"
        m(1). m(2). m(3).
        t(1) :- call((not((!, fail)), write(a))).
        t(1) :- write(next).
        t(2) :- call(not((!, fail))), write(b).
        t(2) :- write(next).
        t(3) :- call([! m(X), !, fail !]), write(c).
        t(3) :- write(next).
        t(4) :- call(((m(X), write(X), [! ! !], fail) ; write(alt))).
        t(4) :- write(next).
        t(5) :- call((ifthenelse((!, fail), write(y), write(n)))).
        t(5) :- write(next).
        t(6) :- G = not((!, fail)), call(G), write(b).
        t(6) :- write(next).
        t(7) :- findall(X, (m(X), [! ! !]), L), write(L).
        t(7) :- write(next).
        t(8) :- findall(X, (m(X), not((!, fail))), L), write(L).
        t(8) :- write(next).
        t(9) :- [! findall(X, (m(X), !), L), write(L) !], fail.
        t(9) :- write(next).
        t(10) :- m(X), write(X), [! call(!) !], fail.
        t(10) :- write(next).
        t(11) :- m(X), write(X), G = (!), [! G !], fail.
        t(11) :- write(next).
        t(12) :- m(X), write(X), G = (!), G, fail.
        t(12) :- write(next).
        t(13) :- m(X), write(X), case([X = 1 -> !, X = 2 -> write(two)]), fail.
        t(13) :- write(next).
        t(14) :- m(X), write(X), case([(!, fail) -> write(z) | write(w)]), fail.
        t(14) :- write(next).
        t(15) :- m(X), write(X), ([! ! !] ; write(r)), fail.
        t(15) :- write(next).
        t(16) :- m(X), write(X), ifthen(true, [! ! !]), fail.
        t(16) :- write(next).
        t(17) :- m(X), write(X), [! [! ! !] !], fail.
        t(17) :- write(next).
        t(18) :- m(X), write(X), not((!, X > 5)), fail.
        t(18) :- write(next).
        t(19) :- m(X), write(X), \+ (!, fail), fail.
        t(19) :- write(next).
        t(20) :- ifthenelse((m(Y), !), write(Y), write(none)), fail.
        t(20) :- write(next).
        t(21) :- ifthen((m(Y), !), write(Y)), fail.
        t(21) :- write(next).
        t(22) :- m(X), write(X), [! m(Y), Y > 1, ! !], write(Y), fail.
        t(22) :- write(next).
        t(23) :- m(X), write(X), bagof(Y, (m(Y), [! ! !]), L), write(L), fail.
        t(23) :- write(next).
        t(24) :- m(X), write(X), call((not((!, fail)) ; write(alt))), fail.
        t(24) :- write(next).
        t(25) :- m(X), write(X), not(not((!, fail))), fail.
        t(25) :- write(next).
        t(26) :- m(X), write(X), not([! !, X = 1 !]), fail.
        t(26) :- write(next).
        t(27) :- m(X), write(X), ifthenelse(true, not((!, fail)), true), fail.
        t(27) :- write(next).
        t(28) :- m(X), write(X), ((!, fail) -> write(y) ; write(n)), fail.
        t(28) :- write(next).
        t(29) :- m(X), write(X), call(((m(_), [! ! !]) -> fail ; true)), fail.
        t(29) :- write(next).
        go(N) :- t(N), !.
        go(_) :- write(' no').
        ";

    /// <summary>Case, what it prints under the mode, and without it; nothing
    /// for <c>case/1</c>, which only the mode reads.</summary>
    public static readonly TheoryData<int, string, string> Cases = new()
    {
        { 1, "next", "a" },
        { 2, "next", "b" },
        { 3, "next", "next" },
        { 4, "1next", "123alt" },
        { 5, "next", "n" },
        { 6, "next", "b" },
        { 7, "[1]", "[1,2,3]" },
        { 8, "[]", "[1,2,3]" },
        { 9, "[1]next", "[1]next" },
        { 10, "123next", "123next" },
        { 11, "123next", "123next" },
        { 12, "123next", "123next" },
        { 13, "1 no", "" },
        { 14, "1 no", "" },
        { 15, "1 no", "1r2r3rnext" },
        { 16, "1 no", "123next" },
        { 17, "1 no", "123next" },
        { 18, "1 no", "123next" },
        { 19, "1 no", "123next" },
        { 20, "1 no", "1next" },
        { 21, "1 no", "1next" },
        { 22, "12 no", "122232next" },
        { 23, "1[1]2[1]3[1]next", "1[1,2,3]2[1,2,3]3[1,2,3]next" },
        { 24, "123next", "1alt2alt3altnext" },
        { 25, "1 no", "123next" },
        { 26, "1 no", "123next" },
        { 27, "1 no", "123next" },
        { 28, "1 no", "1n2n3nnext" },
        { 29, "123next", "123next" },
    };

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    private static string ClausesFor(bool arity)
    {
        if (arity) return Clauses;
        var kept = new System.Text.StringBuilder();
        foreach (string line in Clauses.Split('\n'))
            if (!line.Contains("case([")) kept.Append(line).Append('\n');
        return kept.ToString();
    }

    private static (PrologEngine Engine, StringWriter Out) Engine(string tier, bool arity)
    {
        var output = new StringWriter();
        PrologEngine e;
        if (tier == "bundle")
        {
            var compiled = ShmoCompiler.TryCompileSource(ClausesFor(arity), "cut_reach", ShmoBuildMode.Release,
                arityCompat: arity);
            Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
            var linked = ShmoLinker.Link(new LinkConfig
            {
                Objects = new[] { compiled.Object! },
                EntryPoints = new PredicateRef[] { new("go", 1) },
                IncludeCompiledIl = true,
            });
            Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
            e = PrologEngine.FromBundle(BundleReader.FromBytes(linked.Bytes!));
            e.Out = output;
            return (e, output);
        }
        e = new PrologEngine { Out = output };
        if (tier is "compiled")
        {
            e.IlPromotion.Threshold = 1;
            e.IlPromotion.BackgroundCompilation = false;
        }
        else e.IlPromotion.Threshold = 0;
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        if (tier != "asserted")
            e.ConsultString((tier == "dynamic" ? ":- dynamic(t/1).\n" : "") + ClausesFor(arity));
        else
        {
            e.ConsultString("m(1). m(2). m(3). go(N) :- t(N), !. go(_) :- write(' no').");
            foreach (string line in ClausesFor(arity).Split('\n'))
                if (line.Trim() is { Length: > 1 } clause && clause.StartsWith("t("))
                    Assert.True(e.Query("assertz((" + clause.TrimEnd('.') + ")).").Success, clause);
        }
        return (e, output);
    }

    private static string Printed(PrologEngine e, StringWriter output, int n)
    {
        output.GetStringBuilder().Clear();
        Assert.True(e.Query($"go({n}).").Success, $"go({n})");
        return output.ToString();
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    [InlineData("dynamic")]
    [InlineData("asserted")]
    [InlineData("bundle")]
    public void ACutInASnipAConditionOrANegation_CutsTheClause(string tier)
    {
        var wrong = new System.Collections.Generic.List<string>();
        foreach (bool arity in new[] { true, false })
        {
            var (e, output) = Engine(tier, arity);
            foreach (object[] row in Cases)
            {
                string expected = (string)row[arity ? 1 : 2];
                if (expected.Length == 0) continue;
                // Twice: the second call runs what the first had compiled.
                for (int round = 0; round < 2; round++)
                    if (Printed(e, output, (int)row[0]) is var printed && printed != expected)
                        wrong.Add($"t({row[0]}), {(arity ? "arity" : "standard")}, call {round + 1}: "
                            + $"\"{printed}\", not \"{expected}\"");
            }
            if (tier is "compiled" or "bundle")
                Assert.True(e.IlPromotion.IsPromoted(Fid("t", 1)) || e.IlPromotion.IsPromoted(Fid("user$t", 1))
                    || tier == "bundle", "t/1 was not compiled");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public void AGoalBuiltAtRunTime_AndAQuery_CutTheSame()
    {
        var (e, output) = Engine("interpreted", arity: true);
        Assert.False(e.Query("not((!, fail)).").Success);
        Assert.False(e.Query("( not((!, fail)) ; true ).").Success);
        Assert.True(e.Query("call((not((!, fail)) ; true)) ; true.").Success);
        Assert.False(e.Query("G =.. [not, (!, fail)], call(G).").Success);
        Assert.False(e.Query("G = (not((!, fail)) ; true), call(G).").Success);
        Assert.False(e.Query("call(not, (!, fail)).").Success);
        Assert.False(e.Query("call(;, not((!, fail)), true).").Success);
        // A goal as long as the program builds it.
        e.ConsultString("wrap(0, G, G) :- !.\nwrap(N, G0, G) :- N1 is N - 1, wrap(N1, (true, G0), G).\n");
        Assert.True(e.Query("wrap(200000, not(!), G1), \\+ call((G1 ; true)).").Success);
        Assert.True(e.Query("wrap(3, true, G1), call((G1 ; fail)).").Success);
        var (s, _) = Engine("interpreted", arity: false);
        Assert.True(s.Query("G =.. [not, (!, fail)], call(G).").Success);
        Assert.True(s.Query("call(not, (!, fail)).").Success);
    }

    // A module with module/2 is of the standard's world (ADR-040).
    [Fact]
    public void AModuleWithItsOwnExports_KeepsTheStandardCut()
    {
        // Not Directory.CreateTempSubdirectory: the suite builds for .NET Framework too.
        string dir = Path.Combine(Path.GetTempPath(), "shum-cut" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "std.pl"),
                ":- module(std, [p/0]).\np :- \\+ (!, fail).\n");
            var e = new PrologEngine { Out = new StringWriter() };
            Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
            e.ConsultString($":- use_module('{dir.Replace('\\', '/')}/std.pl').\nq :- not((!, fail)).\n");
            Assert.True(e.Query("p.").Success);
            Assert.False(e.Query("q.").Success);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
