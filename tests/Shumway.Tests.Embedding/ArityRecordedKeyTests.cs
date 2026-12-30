using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat a key of the recorded database is its name and
/// arity: the arguments of the key, bound or not, do not tell two keys apart.
/// Without the mode a key is the whole term.</summary>
public sealed class ArityRecordedKeyTests
{
    private static PrologEngine Engine(bool arity)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        if (arity) e.ConsultString(":- set_prolog_flag(arity_compat, true).\n");
        return e;
    }

    [Theory]
    [InlineData("recordz(cust(1), a, _), recordz(cust(2), b, _), findall(X, recorded(cust(1), X, _), L), L == [a, b]")]
    [InlineData("recordz(cu(1), a, _), recordz(cu(2), b, _), findall(X, recorded(cu(_), X, _), L), L == [a, b]")]
    [InlineData("recordz(cv(1), a, _), findall(X, recorded(cv(7), X, _), L), L == [a]")]
    [InlineData("recordz(cw(1), a, _), eraseall(cw(2)), \\+ recorded(cw(1), _, _)")]
    [InlineData("recordz(cx(1), a, _), key_count(cx(5), N), N == 1")]
    [InlineData("recordz(cz(1), a, _), eraseall(cz(_)), \\+ recorded(cz(1), _, _)")]
    // Another arity, and an atom of the same name, are other keys.
    [InlineData("recordz(k(1), a, _), recordz(k(1, 2), b, _), recordz(k, c, _), findall(X, recorded(k(_), X, _), L), L == [a]")]
    [InlineData("recordz(ky(1), a, _), keys(ky(_)), findall(K, (keys(K), nonvar(K), functor(K, ky, _)), [K1]), K1 = ky(V), var(V)")]
    public void AKeyIsItsNameAndArity(string goal)
        => Assert.True(Engine(arity: true).Query(goal + ".").Success, goal);

    [Fact]
    public void WithoutTheMode_AKeyIsTheWholeTerm()
        => Assert.True(Engine(arity: false).Query(
            "recordz(cust(1), a, _), recordz(cust(2), b, _), findall(X, recorded(cust(1), X, _), L), L == [a].").Success);
}
