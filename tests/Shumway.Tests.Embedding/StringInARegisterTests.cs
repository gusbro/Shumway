using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A builtin given a string as the argument of a copied term reads
/// it, whether its register refers to the string or holds it.</summary>
public class StringInARegisterTests
{
    private const string Program = @"
t(atom) :- v1(A), A == ab.
t(number) :- v2(N), N == 42.
t(format) :- copy_term(g(""name ~w""), G), G = g(S), with_output_to(atom(A), format(S, [x])), A == 'name x'.
t(concat) :- copy_term(g(""ab"", ""cd""), G), G = g(S, T), string_concat(S, T, X), atom_string(A, X), A == abcd.
t(concat_atom) :- copy_term(g(""ab""), G), G = g(S), string_concat(S, c, X), atom_string(A, X), A == abc.
t(split) :- copy_term(g(""tail""), G), G = g(T), findall(P, string_concat(P, _, T), L), length(L, 5).
t(sub) :- copy_term(g(""tail""), G), G = g(T), sub_string(T, 1, 2, _, X), atom_string(A, X), A == ai.
t(length) :- copy_term(g(""tail""), G), G = g(T), string_length(T, 4).
t(head) :- copy_term(g(""ab""), G), in(G, A), A == ab.
v1(R) :- copy_term(g(""ab""), G), G = g(S), atom_string(R, S).
v2(R) :- copy_term(g(""42""), G), G = g(S), number_string(R, S).
in(g(S), A) :- atom_string(A, S).
warm(_, 0) :- !.
warm(K, N) :- t(K), N1 is N - 1, warm(K, N1).
";

    [Theory]
    [InlineData("atom")]
    [InlineData("number")]
    [InlineData("format")]
    [InlineData("concat")]
    [InlineData("concat_atom")]
    [InlineData("split")]
    [InlineData("sub")]
    [InlineData("length")]
    [InlineData("head")]
    public void ACopiedString_IsRead(string kind)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = new PrologEngine();
            e.IlPromotion.Threshold = threshold;
            e.ConsultString(Program);
            Assert.True(e.Query($"t({kind}).").Success);
            Assert.True(e.Query($"warm({kind}, 300).").Success);
        }
    }
}
