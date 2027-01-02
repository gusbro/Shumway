using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The forms of <c>:- define</c>: a macro with arguments, matched by
/// unification; <c>define(A is E)</c>, evaluated where it is used;
/// <c>define(N/A =.. T)</c>, the name, the arity and the positions of a
/// structure; <c>define(Name)</c>; and <c>define</c> as a prefix operator
/// under <c>arity_compat</c>. Each answer is the one of the compiler of
/// Arity/Prolog32.</summary>
public sealed class ArityDefineTests
{
    private const string Program = @"
        :- define(n2 = dbl2(3)).
        :- define(dbl2(X) = X * 2).
        :- define(lim = 7).
        :- define(double(X) = X * 2).
        :- define(half(X) is X / 2).
        :- define(flag).
        :- define lim2 = 9.
        :- define ptF/ptN =.. point(ptX, ptY).
        :- define(pair(A, B) = A - B).
        :- define(twice(X) = f(X, X)).
        :- define(nest = double(3)).
        :- define(k(X, X) = same(X)).
        :- define(cst is 3 + 4).
        :- define(one = 1).
        :- define(one = uno).
        :- define(sq(X) = X * X).
        :- define(sq(X) = sqr(X)).
        :- define(wrap(X) = w(X, lim)).
        :- define(len(L) is 2 + L).
        :- define(g0 = h0).
        :- define(h0 = i0).
        :- define(rec(X) = r(X)).
        :- define(val(a) = 1).
        :- define(val(b) = 2).
        p(lim).
        rec(q).
        t(1) :- X is double(4), X == 8.
        t(2) :- Y = half(4), Y == 2.
        t(3) :- lim2 == 9.
        t(4) :- d(ptF, ptN, ptX, ptY) == d(point, 2, 1, 2).
        t(5) :- Z = double(double(3)), Z == 3 * 2 * 2.
        t(6) :- W = pair(1, 2), W == 1 - 2.
        t(7) :- V = twice(g(Q)), V = f(A, B), A == g(Q), B == g(Q).
        t(8) :- nest == 3 * 2, n2 == 3 * 2.
        t(9) :- i(k(1, 1), k(1, 2)) = i(S, K), S == same(1), functor(K, k, 2).
        t(10) :- cst == 7, flag == 1.
        t(11) :- T = double, atom(T), atom_length(T, 6), U = double(1, 2), functor(U, double, 2).
        t(12) :- p(P), P == 7.
        t(13) :- o(lim(1), [lim, double(lim)]) = o(F, L), F =.. [N, 1], atom_length(N, 3), L == [7, 7 * 2].
        t(14) :- R = half(x), R == err, M = len(_), M == err.
        t(15) :- S = ptF(a, b), S =.. [F, a, b], atom_length(F, 3), arg(ptX, point(3, 4), N), N == 3.
        t(16) :- Y = k(A, B), Y = same(C), A == B, B == C.
        t(17) :- one == uno, sq(3) = sqr(3), wrap(z) == w(z, 7).
        t(18) :- g(len(5), len(lim)) == g(7, 9), g0 == i0.
        t(19) :- i(val(a), val(b), val(c)) = i(A, B, C), functor(A, val, 1), B == 2, functor(C, val, 1).
        t(20) :- r(Q), Q == q.
        t(21) :- n(""lim"", 'lim', $lim$) = n(A, B, C), A == [108, 105, 109], B == 7, C == 7.
        t(22) :- X = flag(1), X =.. [N, 1], atom_length(N, 4).
        go :- \+ ( between(1, 22, N), \+ t(N), write(N), nl ).
        ";

    [Fact]
    public void AMacro_IsExpandedAsTheDialectExpandsIt()
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output };
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Program);
        Assert.True(e.Query("go.").Success, "these fail: " + output.ToString().Replace("\n", " "));
    }

    [Fact]
    public void ACompiledProgram_ExpandsItsMacrosTheSame()
    {
        var compiled = ShmoCompiler.TryCompileSource(Program, "defines", ShmoBuildMode.Release, arityCompat: true);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new PredicateRef[] { new("go", 0) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var output = new StringWriter();
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(linked.Bytes!));
        e.Out = output;
        Assert.True(e.Query("go.").Success, "these fail: " + output.ToString().Replace("\n", " "));
    }

    // The dialect's compiler runs out of stack; here the clause is refused.
    [Fact]
    public void AMacroThatGivesItselfBack_IsAnErrorOfItsClause()
    {
        var compiled = ShmoCompiler.TryCompileSource(
            ":- define(self = f(self)).\np(self).\nq(1).\n", "loops", ShmoBuildMode.Release, arityCompat: true);
        Assert.False(compiled.Success);
        Assert.Contains(compiled.Errors, x => x.Message.Contains("gives itself back"));
    }

    // A macro binds the variables of the clause it is used in, and no others.
    [Fact]
    public void AMacroWithVariables_IsFreshAtEachUse()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString(@"
            :- define(mk(X) = box(X, _, Y, Y)).
            a(mk(1), mk(2)).
            ");
        Assert.True(e.Query("a(box(1, P, Q, R), box(2, S, T, U)), Q == R, T == U, P \\== Q, Q \\== T, P \\== S.").Success);
    }
}
