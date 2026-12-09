using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The <c>arity_compat</c> mode while a program runs: what the
/// program writes quoted it reads back as the same term, and
/// <c>string_term/2</c> reads a text as <c>read/1</c> does. Arity's reader takes
/// no escape in a quoted atom, so under the flag a quote is written twice and
/// every other character as it is.</summary>
public sealed class ArityRuntimeModeTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_arity_runtime_" + Guid.NewGuid().ToString("N"));

    public ArityRuntimeModeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // back(W, A): f(A) written by W reads back as f(A). An atom is given by
    // its codes, so that no reader stands between the test and the atom.
    private const string Helpers = @"
        written(W, Term, S) :- with_output_to(atom(S), call(W, Term)).
        back(W, Codes) :-
            atom_codes(A, Codes),
            written(W, f(A, [A]), S),
            term_to_atom(T, S),
            T == f(A, [A]).
        quoted_term(T) :- write_term(T, [quoted(true)]).
        quoted_format(T) :- format(""~q"", [T]).
        through_string_termq(T) :- string_termq(S, T), write(S).
        through_term_to_atom(T) :- term_to_atom(T, S), write(S).
        codes(S, Cs) :- atom_codes(S, Cs).
        :- dynamic(d/2).
        ";

    private static PrologEngine Engine(bool arity)
    {
        var engine = new PrologEngine { Warnings = new StringWriter() };
        if (arity) Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        engine.ConsultString(Helpers);
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    // C:\x, a b, a'b, a$b, $, +$+, a<LF>b, a<TAB>b, Ab, the empty atom, \, ', \', a\'b\\
    public static IEnumerable<object[]> Atoms()
    {
        string[] atoms =
        {
            "[67,58,92,120]", "[97,32,98]", "[97,39,98]", "[97,36,98]", "[36]", "[43,36,43]", "[97,10,98]",
            "[97,9,98]", "[65,98]", "[]", "[92]", "[39]", "[92,39]", "[97,92,39,98,92,92]",
        };
        string[] writers =
        {
            "writeq", "write_canonical", "quoted_term", "quoted_format", "through_string_termq",
            "through_term_to_atom",
        };
        foreach (string writer in writers)
            foreach (string atom in atoms)
                yield return new object[] { writer, atom };
    }

    [Theory]
    [MemberData(nameof(Atoms))]
    public void AnAtomWrittenQuoted_UnderArityCompat_ReadsBackAsItself(string writer, string codes)
        => Holds(Engine(arity: true), $"back({writer}, {codes}).");

    [Theory]
    [MemberData(nameof(Atoms))]
    public void AnAtomWrittenQuoted_WithoutTheFlag_ReadsBackAsItself(string writer, string codes)
        => Holds(Engine(arity: false), $"back({writer}, {codes}).");

    // The text itself: 'C:\x' and 'a''b' under the flag, the standard's
    // 'C:\\x' and 'a\'b' without it; a dollar sign opens a string for Arity's
    // reader and stands for itself in the standard's.
    [Theory]
    [InlineData(true, "[67,58,92,120]", "[39,67,58,92,120,39]")]
    [InlineData(false, "[67,58,92,120]", "[39,67,58,92,92,120,39]")]
    [InlineData(true, "[97,39,98]", "[39,97,39,39,98,39]")]
    [InlineData(false, "[97,39,98]", "[39,97,92,39,98,39]")]
    [InlineData(true, "[97,10,98]", "[39,97,10,98,39]")]
    [InlineData(false, "[97,10,98]", "[39,97,92,110,98,39]")]
    [InlineData(true, "[36]", "[39,36,39]")]
    [InlineData(false, "[36]", "[36]")]
    [InlineData(true, "[43,36,43]", "[39,43,36,43,39]")]
    [InlineData(false, "[43,36,43]", "[43,36,43]")]
    public void AQuotedAtom_IsWrittenAsTheReaderTakesIt(bool arity, string codes, string text)
        => Holds(Engine(arity), $"atom_codes(A, {codes}), written(writeq, A, S), codes(S, Cs), Cs == {text}.");

    // An operator whose name the reader does not take bare, in each place an
    // operator is written.
    [Theory]
    [InlineData("op(700, xfx, A), T =.. [A, x, y]")]
    [InlineData("op(200, fy, A), T =.. [A, x]")]
    [InlineData("op(200, xf, A), T =.. [A, x]")]
    public void AnOperatorWrittenQuoted_UnderArityCompat_ReadsBackAsItself(string term)
    {
        foreach (string codes in new[] { "[60,36,62]", "[97,39,98]" })   // <$>  a'b
            Holds(Engine(arity: true),
                $"atom_codes(A, {codes}), {term}, written(writeq, T, S), term_to_atom(R, S), R == T.");
    }

    private string PathOf(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    // Facts of every atom, saved by each writer of clauses and consulted again.
    [Theory]
    [InlineData("file_list('{0}', d/2)")]
    [InlineData("tell('{0}'), listing(d/2), told")]
    [InlineData("tell('{0}'), forall(d(I, A), portray_clause(d(I, A))), told")]
    [InlineData("open('{0}', write, S), forall(d(I, A), portray_clause(S, d(I, A))), close(S)")]
    public void ClausesSaved_UnderArityCompat_AreTheClausesConsulted(string save)
    {
        var engine = Engine(arity: true);
        string all = "[" + string.Join(", ", Atoms().Take(14).Select(row => (string)row[1])) + "]";
        Holds(engine, $"forall(nth1(I, {all}, Cs), (atom_codes(A, Cs), assertz(d(I, A)))).");
        string file = PathOf("saved.pl");
        Holds(engine, $@"findall(I-A, d(I, A), Before), length(Before, 14),
                         {string.Format(save, file)},
                         retractall(d(_, _)), consult('{file}'),
                         findall(I-A, d(I, A), After), After == Before.");
    }

    // A clause of each shape the clause printer lays out, with an atom of a
    // quote and a backslash in every place: the head, a goal, a goal's name
    // with its arguments on lines of their own (H, which holds a
    // conjunction), a branch, a directive, a grammar rule.
    [Theory]
    [InlineData("p(A)")]
    [InlineData("(p(A) :- q(A), r)")]
    [InlineData("(p(A) :- ( q(A) -> r(A, A) ; s(A) ), t)")]
    [InlineData("(p(x) :- G, t)")]
    [InlineData("(p(x) :- H, t)")]
    [InlineData("(:- q(A))")]
    [InlineData("(p(A) --> [A], q(A))")]
    public void AClausePortrayed_UnderArityCompat_ReadsBackAsItself(string clause)
    {
        var engine = Engine(arity: true);
        string file = PathOf("clause.pl");
        // G: a goal long enough to go one argument a line, under a name to quote.
        Holds(engine, $@"atom_codes(A, [105,116,39,115,32,92,32,104,101,114,101]),
                         G =.. [A, 'a first argument long enough', 'a second argument long enough',
                                'a third argument long enough', 'and a fourth one to pass the line'],
                         H =.. [A, (q(A), r), A],
                         C = {clause},
                         tell('{file}'), portray_clause(C), told,
                         see('{file}'), read(R), seen,
                         R == C.");
    }

    // A clause whose body is true is printed as the fact it is.
    [Fact]
    public void AFactPortrayed_UnderArityCompat_ReadsBackAsItself()
    {
        var engine = Engine(arity: true);
        string file = PathOf("fact.pl");
        Holds(engine, $@"atom_codes(A, [105,116,39,115,32,92,32,104,101,114,101]),
                         tell('{file}'), portray_clause((p(A) :- true)), told,
                         see('{file}'), read(R), seen,
                         R == p(A).");
    }

    // A source of Arity's carries a stray escape, and ends in the end-of-file
    // mark of DOS: between tokens a control character is layout, for the
    // loader and for read/1.
    [Fact]
    public void AControlCharacterBetweenClauses_IsLayout_UnderArityCompat()
    {
        string file = PathOf("controls.pl");
        File.WriteAllText(file, "c(1).\u001B\nc(2).\u001A");
        var engine = Engine(arity: true);
        Holds(engine, $"consult('{file}'), findall(X, c(X), L), L == [1, 2].");
        Holds(engine, $@"see('{file}'), read(A), read(B), read(C), seen,
                         [A, B, C] == [c(1), c(2), end_of_file].");
        // A file of nothing but the mark holds no term.
        File.WriteAllText(file, "\u001A");
        Holds(engine, $"see('{file}'), read(A), seen, A == end_of_file.");

        File.WriteAllText(file, "c(1).\u001B\nc(2).\u001A");
        // Without the flag neither is layout: not between clauses, not alone.
        const string refused = "catch((read(S, _), fail), error(syntax_error(_), _), true), close(S).";
        Holds(Engine(arity: false), $"open('{file}', read, S), {refused}");
        File.WriteAllText(file, "\u001A");
        Holds(Engine(arity: false), $"open('{file}', read, S), {refused}");
    }

    // f($C:\x$), by its codes.
    private const string DollarText = "[102,40,36,67,58,92,120,36,41]";

    [Theory]
    [InlineData("string_term")]
    [InlineData("string_termq")]
    public void StringTerm_ReadsAsReadDoes(string predicate)
    {
        var engine = Engine(arity: true);
        Holds(engine, $"atom_codes(S, {DollarText}), {predicate}(S, T), T = f(P), atom_codes(P, [67,58,92,120]).");
        // The live operators, as before.
        Holds(engine, $"op(700, xfx, ===>), {predicate}('a ===> b', T), T == '===>'(a, b).");
        // Without the flag a dollar sign opens no string.
        Holds(Engine(arity: false),
            $"atom_codes(S, {DollarText}), catch(({predicate}(S, _), fail), error(syntax_error(_), _), true).");
    }

    // The dot that ends the text is added after a space: a text ending in a
    // symbol atom does not take it in.
    [Theory]
    [InlineData("string_term('+', T), T == (+)")]
    [InlineData("string_term('a + b', T), T == a + b")]
    [InlineData("string_term('a + b.', T), T == a + b")]
    [InlineData("term_to_atom(T, '+'), T == (+)")]
    [InlineData(@"atom_codes(A, [92]), term_to_atom(T, A), T == A")]
    public void ATextEndingInASymbol_IsRead(string goal) => Holds(Engine(arity: false), goal + ".");

    [Theory]
    [InlineData("string_term")]
    [InlineData("string_termq")]
    public void StringTerm_TakesASyntaxErrorAsSyntaxerrorsSays(string predicate)
    {
        var engine = Engine(arity: true);
        Holds(engine, $"catch(({predicate}('f(', _), fail), error(syntax_error(_), _), true), errcode(E, 0), E == 1.");
        Holds(engine, $@"syntaxerrors(_, off), \+ {predicate}('f(', _), errcode(E, 0), E == 1.");
    }
}
