using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>open_string/2</c>: an input stream over a text. The text is an
/// atom or a list of characters or of codes; the stream reads it as written,
/// can be repositioned, and is closed with <c>close/1</c>.</summary>
public class OpenStringTests
{
    private static void Holds(string goal) => Holds(new PrologEngine(), goal);

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    [Theory]
    [InlineData(@"abc")]
    [InlineData(@"""abc""")]
    [InlineData(@"[a, b, c]")]
    [InlineData(@"[0'a, 0'b, 0'c]")]
    public void EveryFormOfTextIsRead(string text)
    {
        Holds($@"
            open_string({text}, S),
            get_char(S, A), get_char(S, B), get_char(S, C), get_char(S, E),
            close(S),
            r(A, B, C, E) == r(a, b, c, end_of_file).");
    }

    [Theory]
    [InlineData(@"[]")]
    [InlineData(@"''")]
    [InlineData(@"""""")]
    public void AnEmptyTextIsAStreamAtItsEnd(string text)
    {
        Holds($@"
            open_string({text}, S),
            at_end_of_stream(S), get_char(S, E), close(S),
            E == end_of_file.");
    }

    [Fact]
    public void TermsAreReadOneAfterAnother()
    {
        Holds(@"
            open_string(""foo(X, Y). bar.\n'a b'."", S),
            read(S, T1), read(S, T2), read(S, T3), read(S, T4), close(S),
            T1 = foo(V, W), var(V), var(W), V \== W,
            r(T2, T3, T4) == r(bar, 'a b', end_of_file).");
    }

    [Theory]
    [InlineData(@"open_string(_, _)", @"instantiation_error")]
    [InlineData(@"open_string(42, _)", @"type_error(string, 42)")]
    [InlineData(@"open_string(1.5, _)", @"type_error(string, 1.5)")]
    [InlineData(@"open_string(f(x), _)", @"type_error(string, f(x))")]
    [InlineData(@"open_string([a|_], _)", @"instantiation_error")]
    [InlineData(@"open_string([a, _], _)", @"instantiation_error")]
    [InlineData(@"open_string([a|b], _)", @"type_error(string, [a|b])")]
    [InlineData(@"open_string([a, 0'b], _)", @"type_error(character, 98)")]
    [InlineData(@"open_string([a, foo], _)", @"type_error(character, foo)")]
    [InlineData(@"open_string([0'a, b], _)", @"type_error(character_code, b)")]
    [InlineData(@"open_string([0'a, -1], _)", @"type_error(character_code, -1)")]
    [InlineData(@"open_string([ab], _)", @"type_error(character_code, ab)")]
    [InlineData(@"open_string(abc, foo)", @"uninstantiation_error(foo)")]
    public void WhatIsNotATextOrAFreeStreamIsAnError(string goal, string error)
    {
        Holds($@"catch({goal}, error(E, _), true), E == {error}.");
    }

    [Fact]
    public void AFailedOpenLeavesNoStream()
    {
        Holds(@"
            findall(S, stream_property(S, mode(_)), Before),
            catch(open_string([a, 0'b], _), _, true),
            catch(open_string(abc, foo), _, true),
            findall(S, stream_property(S, mode(_)), After),
            Before == After.");
    }

    [Fact]
    public void ItsPropertiesAreThoseOfATextInputStream()
    {
        Holds(@"
            open_string(""hello"", S),
            findall(P, stream_property(S, P), Ps),
            stream_property(S, encoding(utf8)),
            close(S),
            memberchk(mode(read), Ps), memberchk(input, Ps), memberchk(type(text), Ps),
            memberchk(eof_action(eof_code), Ps), memberchk(reposition(true), Ps),
            memberchk(encoding('UTF-8'), Ps), memberchk(position(_), Ps),
            memberchk(end_of_stream(not), Ps),
            \+ memberchk(output, Ps), \+ memberchk(file_name(_), Ps),
            \+ memberchk(alias(_), Ps), \+ memberchk(bom(_), Ps).");
    }

    [Fact]
    public void APositionTakenIsWhereTheStreamGoesBack()
    {
        Holds(@"
            open_string(""hello world"", S),
            get_char(S, _), get_char(S, _),
            stream_property(S, position(P)),
            get_char(S, X), get_char(S, _), get_char(S, _),
            set_stream_position(S, P),
            get_char(S, Y), get_char(S, Z),
            close(S),
            r(X, Y, Z) == r(l, l, l).");
    }

    [Fact]
    public void GoingBackFromPastTheEndReadsAgain()
    {
        Holds(@"
            open_string(""ab"", S),
            get_char(S, _), stream_property(S, position(P)),
            get_char(S, _), get_char(S, E1), get_char(S, E2),
            stream_property(S, end_of_stream(Before)),
            set_stream_position(S, P),
            stream_property(S, end_of_stream(After)),
            get_char(S, C), stream_property(S, end_of_stream(AtEnd)),
            close(S),
            r(E1, E2, Before, After, C, AtEnd) == r(end_of_file, end_of_file, past, not, b, at).");
    }

    [Fact]
    public void TheLineCountFollowsARepositioning()
    {
        Holds(@"
            open_string(""a.\nb.\nc.\n"", S),
            get_char(S, _), get_char(S, _), get_char(S, _),
            stream_property(S, position(P)), line_count(S, L1),
            get_char(S, _), get_char(S, _), get_char(S, _), line_count(S, L2),
            set_stream_position(S, P), line_count(S, L3),
            read_term(S, T, [line_counts(B, E)]),
            close(S),
            r(L1, L2, L3) == r(2, 3, 2), T-B-E == b-2-2.");
    }

    // Every place of a text with empty lines and no final line end, visited
    // again from the last to the first: the line and the character there are
    // the ones seen on the way in.
    [Fact]
    public void EveryPlaceGivesBackItsLineAndItsCharacter()
    {
        var engine = new PrologEngine();
        engine.ConsultString(@"
            places(S, [place(P, L, C)|Ps]) :-
                stream_property(S, position(P)), line_count(S, L),
                get_char(S, C),
                (   C == end_of_file -> Ps = []
                ;   places(S, Ps)
                ).

            same_places(_, []).
            same_places(S, [place(P, L, C)|Ps]) :-
                set_stream_position(S, P),
                line_count(S, L1), L1 == L,
                peek_char(S, C1), C1 == C,
                same_places(S, Ps).
            ");
        Holds(engine, @"
            open_string(""ab\n\ncd\n\n\nef"", S),
            places(S, Ps), reverse(Ps, Back),
            same_places(S, Back), same_places(S, Ps),
            close(S),
            length(Ps, 12),
            Ps = [place(_, 1, a)|_], last(Ps, place(_, 6, end_of_file)).");
    }

    // The cost of going to a position does not grow with the distance: the
    // stream moves there and reads nothing on the way.
    [Fact]
    public void GoingToAPositionReadsNothingOnTheWay()
    {
        var engine = new PrologEngine();
        engine.ConsultString(@"
            fill([]).
            fill([x|Cs]) :- fill(Cs).

            advance(_, 0) :- !.
            advance(S, N) :- get_char(S, _), N1 is N - 1, advance(S, N1).
            ");
        Holds(engine, @"
            length(Cs, 100000), fill(Cs),
            open_string(Cs, S), set_stream(S, alias(big)),
            advance(S, 10), stream_property(S, position(Near)),
            advance(S, 89000), stream_property(S, position(Far)),
            advance(S, 990),
            nb_setval(near, Near), nb_setval(far, Far).");
        Shumway.Core.MemoryTextReader reader = ReaderOf(engine, "big");
        Assert.Equal(90000, reader.CharsRead);

        Holds(engine, @"
            nb_getval(near, Near), nb_getval(far, Far),
            set_stream_position(big, Near), set_stream_position(big, Far),
            set_stream_position(big, Near), set_stream_position(big, Far),
            get_char(big, C), C == x,
            close(big).");
        Assert.Equal(90001, reader.CharsRead);
    }

    private static Shumway.Core.MemoryTextReader ReaderOf(PrologEngine engine, string alias)
    {
        foreach (var handle in engine.Streams.All())
            if (handle.Alias == alias)
                return (Shumway.Core.MemoryTextReader)handle.Reader!.Inner;
        throw new InvalidOperationException("no stream has the alias " + alias);
    }

    // A position is a count of characters. One past the text is its end and
    // one before it its start, as for a file.
    [Fact]
    public void APositionOutsideTheTextIsItsNearestEnd()
    {
        Holds(@"
            open_string(""ab"", S),
            set_stream_position(S, 1000),
            at_end_of_stream(S), stream_property(S, position(End)),
            set_stream_position(S, -5),
            stream_property(S, position(Start)), get_char(S, C),
            close(S),
            r(End, Start, C) == r(2, 0, a).");
    }

    // A peek at a character past the basic plane reads it ahead: going
    // elsewhere drops what was read ahead.
    [Fact]
    public void WhatAPeekReadAheadIsDroppedByARepositioning()
    {
        Holds(@"
            open_string(""\x1F600\b"", S),
            stream_property(S, position(P0)),
            get_char(S, _), stream_property(S, position(P1)),
            set_stream_position(S, P0), peek_code(S, Peeked),
            set_stream_position(S, P1), get_char(S, C),
            close(S),
            Peeked-C == 0x1F600-b.");
    }

    [Fact]
    public void TwoStreamsOverOneTextKeepTheirOwnPlace()
    {
        Holds(@"
            T = ""xyz"",
            open_string(T, S1), open_string(T, S2), S1 \== S2,
            get_char(S1, A1), get_char(S1, B1), get_char(S2, A2),
            close(S1), get_char(S2, B2), close(S2),
            r(A1, B1, A2, B2) == r(x, y, x, y).");
    }

    [Fact]
    public void ALineEndIsReadAsItWasWritten()
    {
        Holds(@"
            open_string(""a\r\nb"", S),
            get_char(S, A), get_code(S, Cr), get_code(S, Lf), get_char(S, B),
            close(S),
            r(A, Cr, Lf, B) == r(a, 13, 10, b).");
    }

    [Fact]
    public void ACharacterPastTheBasicPlaneIsOneCharacter()
    {
        Holds(@"
            open_string(""a\x1F600\b"", S),
            get_char(S, A), peek_code(S, P), get_code(S, U), get_char(S, B), get_char(S, E),
            close(S),
            r(A, P, U, B, E) == r(a, 0x1F600, 0x1F600, b, end_of_file).");
    }

    [Fact]
    public void APeekDoesNotMoveIt()
    {
        Holds(@"
            open_string(xy, S),
            stream_property(S, position(P0)),
            peek_char(S, P), stream_property(S, position(P1)),
            get_char(S, G),
            close(S),
            P0 == P1, P-G == x-x.");
    }

    [Fact]
    public void ItIsATextStreamAndOnlyForInput()
    {
        Holds(@"
            open_string(xy, S),
            catch(get_byte(S, _), error(E1, _), true),
            catch(put_char(S, a), error(E2, _), true),
            get_char(S, C),
            close(S),
            E1 = permission_error(input, text_stream, _),
            E2 = permission_error(output, stream, _),
            C == x.");
    }

    [Fact]
    public void OnceClosedItIsNoStream()
    {
        Holds(@"
            open_string(xy, S), close(S),
            \+ stream_property(S, _),
            catch(get_char(S, _), error(E, _), true),
            E = existence_error(stream, _).");
    }

    [Fact]
    public void ItCanBeTheCurrentInput()
    {
        Holds(@"
            current_input(Old),
            open_string(""q(1)."", S), set_input(S),
            read(T), set_input(Old), close(S),
            T == q(1).");
    }

    // A stream is the engine's, not the query's: a top level opens it in one
    // query and reads it in the next.
    [Fact]
    public void ItOutlivesTheQueryThatOpenedIt()
    {
        var engine = new PrologEngine();
        Holds(engine, @"open_string(""one. two."", S), set_stream(S, alias(mem)).");
        Holds(engine, @"read(mem, T), T == one.");
        Holds(engine, @"read(mem, T), T == two, close(mem).");
        Holds(engine, @"\+ stream_property(_, alias(mem)).");
    }

    [Fact]
    public void AGrammarReadsIt()
    {
        var engine = new PrologEngine();
        engine.ConsultString(@"
            word([C|Cs]) --> [C], { C \== ' ' }, !, word(Cs).
            word([]) --> [].
            words([W|Ws]) --> word(W), { W \== [] }, !, spaces, words(Ws).
            words([]) --> [].
            spaces --> [' '], !, spaces.
            spaces --> [].

            text_words(Text, Atoms) :-
                open_string(Text, S),
                phrase_from_stream(words(Ws), S),
                close(S),
                atoms(Ws, Atoms).

            atoms([], []).
            atoms([W|Ws], [A|As]) :- atom_chars(A, W), atoms(Ws, As).
            ");
        Holds(engine, @"text_words('to be or  not', Ws), Ws == [to, be, or, not].");
    }

    // set_stream_position/2 on a file, which shares the rule: a stream put
    // back is no longer past its end.
    [Theory]
    [InlineData(@"[]", @"get_char", @"a")]
    [InlineData(@"[type(binary)]", @"get_byte", @"0'a")]
    public void AFilePutBackFromPastItsEndReadsAgain(string options, string get, string first)
    {
        string path = Path.Combine(Path.GetTempPath(), "back_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "ab");
        try
        {
            Holds($@"
                open('{path.Replace("\\", "/")}', read, S, {options}),
                stream_property(S, position(P)),
                {get}(S, _), {get}(S, _), {get}(S, _),
                stream_property(S, end_of_stream(Before)),
                set_stream_position(S, P),
                stream_property(S, end_of_stream(After)),
                {get}(S, C),
                close(S),
                r(Before, After, C) == r(past, not, {first}).");
        }
        finally { File.Delete(path); }
    }
}
