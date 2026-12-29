using System.Diagnostics;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Terms that share a large part: comparing them does not walk what is
/// the same cell on both sides, and the pairs a long walk remembers have hashes
/// of their own.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class SharedTermComparisonTests
{
    private static readonly PrologEngine E = Load();

    private static PrologEngine Load()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            nl2(N, L) :- nl2(N, [], L).
            nl2(0, L, L) :- !.
            nl2(N, A, L) :- N1 is N - 1, nl2(N1, [N|A], L).
            nest(0, x) :- !.
            nest(N, f(T, N)) :- M is N - 1, nest(M, T).
            """);
        return e;
    }

    // At this size a walk that hashes every pair to one bucket takes minutes.
    [Theory]
    [InlineData("nl2(400000, L), compare(O, L, L), O == (=)")]
    [InlineData("nl2(400000, L), sort([L, L], S), S = [_]")]
    [InlineData("nl2(400000, L), msort([L, L], S), S = [_, _]")]
    [InlineData("nl2(400000, L), X = f(1, L), Y = f(2, L), X \\== Y, X @< Y")]
    [InlineData("nl2(400000, L), X = g(L), Y = g(L), X == Y")]
    [InlineData("nl2(400000, L), X = [a|L], Y = [a|L], X == Y, compare(=, X, Y)")]
    [InlineData("nest(400000, T), sort([T, T], S), S = [_]")]
    [InlineData("nest(400000, T), X = g(T), Y = g(T), X == Y")]
    [InlineData("nl2(200000, L), copy_term(L, M), L == M, compare(=, L, M)")]
    [InlineData("nest(200000, L), copy_term(L, M), L == M, compare(=, L, M), L = M")]
    public void ALargeSharedPart_IsNotWalked(string goal)
    {
        // Processor time: a loaded machine can hold the test back for longer
        // than the limit. It is the whole process's, so nothing runs beside it.
        double before = CpuSeconds();
        Assert.True(E.Query(goal + ".").Success, goal);
        double spent = CpuSeconds() - before;
        Assert.True(spent < 30, $"{spent:F1} s");

        static double CpuSeconds()
        {
            using var process = Process.GetCurrentProcess();
            return process.TotalProcessorTime.TotalSeconds;
        }
    }

    [Theory]
    [InlineData("L = [1, 2, X, \"abc\", 1.5|T], A = f(L, X, 1), B = f(L, X, 2), A \\== B, compare(<, A, B)")]
    [InlineData("L = [_, _], A = f(L, [1, 2]), B = f(L, [1, 3]), A \\== B, A @< B")]
    [InlineData("L = g(_), A = [L, 1|L], B = [L, 1|L], A == B, compare(=, A, B)")]
    [InlineData("A = f(X, X), B = f(X, Y), A \\== B")]
    [InlineData("A = [X|T], B = [Y|T], A \\== B")]
    [InlineData("A = [1|\"bc\"], atom_chars(abc, [_|C]), B = [1|C], A == B")]
    [InlineData("X = f(X, 1), Y = f(Y, 1), X == Y")]
    [InlineData("X = [1|X], Y = [1|Y], X == Y")]
    public void TheAnswerIsTheSame(string goal) => Assert.True(E.Query(goal + ".").Success, goal);

    [Fact]
    public void PairsAConstantDistanceApart_HaveTheirOwnHash()
    {
        var hashes = new System.Collections.Generic.HashSet<int>();
        foreach (int distance in new[] { 0, 1 << 16, 1 << 20 })
        {
            hashes.Clear();
            for (int i = 0; i < 10_000; i++) hashes.Add(Activation.PairKey(i, i + distance).GetHashCode());
            Assert.True(hashes.Count > 9_900, $"{hashes.Count} hashes for 10,000 pairs {distance} apart");
        }
    }
}
