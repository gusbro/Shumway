using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat <c>get0</c>, <c>get</c> and <c>skip</c> fail at
/// the end of the input, so a loop that reads until one fails ends. Without
/// the mode they give the end code.</summary>
public sealed class ArityEndOfInputTests
{
    private const string Program = @"
        :- public count/2, last_after/2.
        count(File, N) :- see(File), count_from(0, N), seen.
        count_from(N0, N) :- get0(_), !, N1 is N0 + 1, count_from(N1, N).
        count_from(N, N).
        ";

    private static T InAFile<T>(string text, Func<string, T> test)
    {
        string path = Path.Combine(Path.GetTempPath(), "shumway-arity-eof-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, text);
        try { return test(path.Replace('\\', '/')); }
        finally { File.Delete(path); }
    }

    private static PrologEngine Engine(bool arity)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString((arity ? ":- set_prolog_flag(arity_compat, true).\n" : "") + Program);
        return e;
    }

    [Fact]
    public void ALoopOnGet0_EndsWithTheFile()
        => Assert.True(InAFile("ab\n c", path => Engine(arity: true).Query($"count('{path}', N), N == 5.").Success));

    [Theory]
    [InlineData("see(F), get0(A), get0(B), \\+ get0(_), \\+ get0(_), seen, A == 0'a, B == 0'b")]
    [InlineData("see(F), get(A), get(B), \\+ get(_), \\+ get(_), seen, A == 0'a, B == 0'b")]
    [InlineData("see(F), skip(0'a), get0(B), \\+ skip(0'z), \\+ get0(_), seen, B == 0'b")]
    [InlineData("open(F, read, S), get0(S, _), get0(S, _), \\+ get0(S, _), \\+ get(S, _), \\+ skip(S, 0'a), close(S)")]
    public void AtTheEnd_TheyFail(string goal)
        => Assert.True(InAFile("ab", path => Engine(arity: true).Query($"F = '{path}', {goal}.").Success), goal);

    [Fact]
    public void WithoutTheMode_TheyGiveTheEndCode()
        => Assert.True(InAFile("a", path => Engine(arity: false).Query(
            $"see('{path}'), get0(A), get0(E), seen, A == 0'a, E == -1.").Success));

    // The standard's own predicates are the same under the mode.
    [Fact]
    public void GetCharAndGetCode_AreTheStandards()
        => Assert.True(InAFile("a", path => Engine(arity: true).Query(
            $"open('{path}', read, S), get_code(S, A), get_code(S, E), close(S), A == 0'a, E == -1.").Success));
}
