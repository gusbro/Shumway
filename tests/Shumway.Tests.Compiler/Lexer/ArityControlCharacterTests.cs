using Shumway.Compiler.Lexer;
using Xunit;

namespace Shumway.Tests.Compiler.Lexer;

/// <summary>Under <c>arity_compat</c> a control character between tokens is
/// layout, as Arity has it: a source written for DOS carries a stray escape,
/// and the end-of-file mark after the last clause. The standard's reader
/// refuses one.</summary>
public sealed class ArityControlCharacterTests
{
    private static List<string> Texts(string source, bool arity)
    {
        var lexer = new global::Shumway.Compiler.Lexer.Lexer(source) { ArityCompat = arity };
        var texts = new List<string>();
        foreach (Token token in lexer.Tokenize())
            if (token.Kind != TokenKind.Eof) texts.Add(token.Text ?? token.Kind.ToString());
        return texts;
    }

    // An escape, the end-of-file mark of DOS, a bell and a delete.
    [Theory]
    [InlineData('\u001B')]
    [InlineData('\u001A')]
    [InlineData('\u0007')]
    [InlineData('\u007F')]
    public void AControlCharacterBetweenTokens_IsLayout_UnderArityCompat(char control)
    {
        List<string> plain = Texts("p(a).\n  q :- r.\n", arity: true);
        Assert.Equal(plain, Texts($"p(a).\n{control}  q :- {control}r.\n{control}", arity: true));
        Assert.Equal(plain, Texts($"{control}p(a).\n  q :- r.\n", arity: true));
        // Right after the dot that ends a clause, as the mark of DOS comes.
        Assert.Equal(plain, Texts($"p(a).{control}q :- r.{control}", arity: true));
        Assert.ThrowsAny<Exception>(() => Texts($"p(a).\n{control}  q :- r.\n", arity: false));
    }

    // Inside a quoted atom it is a character of the atom, as before.
    [Fact]
    public void AControlCharacterInAQuotedAtom_StaysInIt()
    {
        List<string> texts = Texts("p('a\u001Bb').", arity: true);
        Assert.Contains("a\u001Bb", texts);
    }
}
