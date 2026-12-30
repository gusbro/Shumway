using Shumway.Compiler.Ast;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What a builtin cannot do is an error <c>catch/3</c> takes, whatever
/// the platform called it.</summary>
public sealed partial class BuiltinErrorsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "be_" + Guid.NewGuid().ToString("N"));

    public BuiltinErrorsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Q(string text) => "'" + text.Replace('\\', '/') + "'";

    private PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.SetCwdScope(CwdScope.Engine, _dir);
        e.ConsultString("""
            binary(Mode, S) :- open('b.bin', Mode, S, [type(binary)]).
            nul(A) :- atom_codes(A, [0'a, 0, 0'b]).
            """);
        return e;
    }

    private void Raises(string goal, string error)
    {
        var e = Engine();
        File.WriteAllText(Path.Combine(_dir, "b.bin"), "abc");
        File.WriteAllText(Path.Combine(_dir, "t.txt"), "abc.\n");
        string query = $"catch(({goal}), error(E, _), true), E = {error}.";
        Assert.True(e.Query(query).Success, query);
    }

    [Theory]
    [InlineData("format(\"~*d\", [1180591620717411303424, 1])", "resource_error(memory)")]
    [InlineData("format(\"~*c\", [100000000000, 65])", "resource_error(memory)")]
    [InlineData("format(\"~99999999999999999999d\", [1])", "resource_error(memory)")]
    [InlineData("format(\"~2000000000f\", [1.0])", "resource_error(memory)")]
    [InlineData("format(\"~a~2000000000|\", [a])", "resource_error(memory)")]
    [InlineData("format(\"~*d\", [-1, 5])", "domain_error(format_spec, -1)")]
    [InlineData("format(\"~*s\", [-1, abc])", "domain_error(format_spec, -1)")]
    [InlineData("format(\"~*e\", [-1, 1.0])", "domain_error(format_spec, -1)")]
    [InlineData("format(\"~*r\", [4294967298, 5])", "domain_error(radix, 4294967298)")]
    [InlineData("format(\"~*t~a~20|\", [55296, a])", "representation_error(character_code)")]
    public void ANumericArgumentOfFormat(string goal, string error) => Raises(goal, error);

    [Theory]
    [InlineData("write", "format(S, \"a\", [])", "output")]
    [InlineData("write", "write(S, a)", "output")]
    [InlineData("write", "writeq(S, a)", "output")]
    [InlineData("write", "print(S, a)", "output")]
    [InlineData("write", "write_canonical(S, a)", "output")]
    [InlineData("write", "write_term(S, a, [])", "output")]
    [InlineData("write", "portray_clause(S, a)", "output")]
    [InlineData("write", "nl(S)", "output")]
    [InlineData("write", "tab(S, 2)", "output")]
    [InlineData("write", "put(S, 65)", "output")]
    [InlineData("write", "put_char(S, a)", "output")]
    [InlineData("write", "put_code(S, 65)", "output")]
    [InlineData("read", "get0(S, _)", "input")]
    [InlineData("read", "get(S, _)", "input")]
    [InlineData("read", "skip(S, 65)", "input")]
    [InlineData("read", "get_char(S, _)", "input")]
    [InlineData("read", "peek_char(S, _)", "input")]
    [InlineData("read", "get_code(S, _)", "input")]
    [InlineData("read", "peek_code(S, _)", "input")]
    [InlineData("read", "read(S, _)", "input")]
    [InlineData("read", "read_term(S, _, [])", "input")]
    public void TextOnABinaryStream(string mode, string goal, string direction)
        => Raises($"binary({mode}, S), {goal}", $"permission_error({direction}, binary_stream, S)");

    [Theory]
    [InlineData("binary(write, S), current_output(O), set_output(S), catch(put(65), error(E, _), true), set_output(O)",
        "permission_error(output, binary_stream, S)")]
    [InlineData("binary(write, S), current_output(O), set_output(S), catch(format(\"a\", []), error(E, _), true), set_output(O)",
        "permission_error(output, binary_stream, S)")]
    [InlineData("binary(read, S), current_input(I), set_input(S), catch(get0(_), error(E, _), true), set_input(I)",
        "permission_error(input, binary_stream, S)")]
    [InlineData("binary(read, S), current_input(I), set_input(S), catch(read(_), error(E, _), true), set_input(I)",
        "permission_error(input, binary_stream, S)")]
    [InlineData("open('t.txt', read, S), catch(get_byte(S, _), error(E, _), true)",
        "permission_error(input, text_stream, S)")]
    [InlineData("open('t.txt', read, S), catch(nl(S), error(E, _), true)",
        "permission_error(output, stream, S)")]
    public void TheStreamIsTheCulprit(string goal, string error)
    {
        var e = Engine();
        File.WriteAllText(Path.Combine(_dir, "b.bin"), "abc");
        File.WriteAllText(Path.Combine(_dir, "t.txt"), "abc.\n");
        Assert.True(e.Query($"{goal}, E == {error}.").Success, goal);
    }

    [Theory]
    [InlineData("binary(read, S)")]
    [InlineData("open('t.txt', read, S)")]
    [InlineData("open('u.txt', write, S)")]
    [InlineData("open_string(\"abc\", S)")]
    public void ANegativeStreamPosition(string open)
        => Raises($"{open}, set_stream_position(S, -1)", "domain_error(stream_position, -1)");

    [Theory]
    [InlineData("open(P, read, _)")]
    [InlineData("open(P, write, _)")]
    [InlineData("open(P, write, _, [type(binary)])")]
    [InlineData("see(P)")]
    [InlineData("tell(P)")]
    [InlineData("mkdir(P)")]
    [InlineData("rmdir(P)")]
    [InlineData("delete(P)")]
    [InlineData("rename('t.txt', P)")]
    [InlineData("copy_file('t.txt', P)")]
    [InlineData("file_size(P, _)")]
    [InlineData("file_modification_time(P, _)")]
    [InlineData("directory_files(P, _)")]
    [InlineData("working_directory(_, P)")]
    [InlineData("absolute_file_name(P, _)")]
    [InlineData("consult(P)")]
    [InlineData("ensure_loaded(P)")]
    [InlineData("use_module(P)")]
    [InlineData("save(P)")]
    [InlineData("restore(P)")]
    [InlineData("save_state(P)")]
    [InlineData("restore_state(P)")]
    [InlineData("file_list(P)")]
    [InlineData("http_download('http://127.0.0.1:9/', P)")]
    public void ANameNoFileCanHave(string goal)
    {
        Raises("P = '', " + goal, "domain_error(source_sink, '')");
        Raises("nul(P), " + goal, "domain_error(source_sink, P)");
    }

    [Theory]
    [InlineData("exists_file(P)")]
    [InlineData("exists_directory(P)")]
    [InlineData("file_permission(P, read)")]
    public void AskingForSuchAFileFails(string goal)
    {
        var e = Engine();
        Assert.True(e.Query($"P = '', \\+ {goal}.").Success);
        Assert.True(e.Query($"nul(P), \\+ {goal}.").Success);
    }

    [Theory]
    [InlineData("save('no/such/f')")]
    [InlineData("save_state('no/such/f')")]
    [InlineData("file_list('no/such/f')")]
    public void WritingWhereThereIsNoDirectory(string goal)
        => Raises(goal, "existence_error(source_sink, 'no/such/f')");

    [Fact]
    public void RestoringWhatIsNoSavedFile()
    {
        File.WriteAllText(Path.Combine(_dir, "short"), "ab");
        Raises("restore('short')", "type_error(save_file, 'short')");
        Raises("restore('t.txt')", "type_error(save_file, 't.txt')");
        Raises("restore_state('t.txt')", "type_error(save_state_file, 't.txt')");
    }

    [Theory]
    [InlineData("stamp_date_time(1.0e300, _, local)", "representation_error(date)")]
    [InlineData("stamp_date_time(-1.0e18, _, 'UTC')", "representation_error(date)")]
    [InlineData("stamp_date_time(253402300800, _, 'UTC')", "representation_error(date)")]
    [InlineData("stamp_date_time(0, _, bogus)", "domain_error(timezone, bogus)")]
    [InlineData("stamp_date_time(abc, _, local)", "type_error(number, abc)")]
    [InlineData("sleep(abc)", "type_error(number, abc)")]
    [InlineData("http_download('file:///nofile', 'dl.out')", "existence_error(url, 'file:///nofile')")]
    [InlineData("http_download(foo(1), f)", "type_error(atom, foo(1))")]
    [InlineData("X is gcd(3 rdiv 2, 2)", "type_error(integer, 3 rdiv 2)")]
    [InlineData("X is (1 rdiv 2) ^ 99999999999", "resource_error(memory)")]
    [InlineData("X is (1 rdiv 2) ^ 1180591620717411303424", "resource_error(memory)")]
    [InlineData("X is 2 ^ 1180591620717411303424", "resource_error(memory)")]
    [InlineData("X is 2 ^ -1180591620717411303424", "type_error(float, 2)")]
    public void OtherValuesOutOfRange(string goal, string error)
        => Raises(goal, error.Contains("rdiv") ? "type_error(integer, R), R =:= 3 rdiv 2" : error);

    [Theory]
    [InlineData("(1 rdiv 2) ^ 2", "1 rdiv 4")]
    [InlineData("(1 rdiv 2) ^ 0", "1")]
    [InlineData("(2 rdiv 3) ^ -3", "27 rdiv 8")]
    [InlineData("(-2 rdiv 3) ^ 3", "-8 rdiv 27")]
    [InlineData("1 ^ 1180591620717411303424", "1")]
    [InlineData("-1 ^ 1180591620717411303425", "-1")]
    [InlineData("-1 ^ -1180591620717411303424", "1")]
    [InlineData("0 ^ 1180591620717411303424", "0")]
    public void AnExactPower(string power, string value)
        => Assert.True(new PrologEngine().Query($"X is {power}, Y is {value}, X == Y.").Success);

    [Fact]
    public void NumbervarsGoesOnPastTheSmallIntegers()
    {
        var e = new PrologEngine();
        Assert.True(e.Query("T = f(A, B, C), numbervars(T, 576460752303423486, E), "
            + "T == f('$VAR'(576460752303423486), '$VAR'(576460752303423487), '$VAR'(576460752303423488)), "
            + "E =:= 576460752303423489.").Success);
        Assert.True(e.Query("T = f(A), numbervars(T, 1180591620717411303424, E), E =:= 1180591620717411303425, "
            + "with_output_to(atom(W), print(T)), W == f(M), fail ; true.").Success);
        Assert.True(e.Query("N is 26 * 10 ^ 20 + 2, numbervars(X, N, _), with_output_to(atom(W), print(X)), "
            + "W == 'C100000000000000000000'.").Success);
    }

    [Fact]
    public void AnObjectHasAPlaceInTheStandardOrder()
    {
        Shumway.Builtins.BuiltinsRegistry.Register("$be_thing", 2, Thing);
        var e = new PrologEngine();
        Assert.True(e.Query("'$be_thing'(1, S), a @< S, 9 @< S, S @< f(a), compare(O, S, S), O == (=).").Success);
        Assert.True(e.Query("'$be_thing'(1, S), '$be_thing'(2, T), '$be_thing'(1, S2), compare(=, S, S2), "
            + "compare(O1, S, T), compare(O2, T, S2), O1 \\== O2, O1 \\== (=), "
            + "msort([f(x), T, b, S, 1, S2], [1, b, _, _, _, f(x)]), sort([S, T, S2], L), length(L, 2).").Success);
    }

    private static readonly object[] Things = { new(), new(), new() };

    // The same object each time, in a slot of its own.
    private static bool Thing(Activation engine)
        => engine.UnifyRegisterWithCell(1, engine.MakeForeign(Things[engine.GetRegister(0).AsInt]));

    [Theory]
    [InlineData("be_int(foo, _)", "type_error(integer, foo)")]
    [InlineData("be_int(1.5, _)", "type_error(integer, 1.5)")]
    [InlineData("be_int(_, _)", "instantiation_error")]
    [InlineData("be_int(99999999999, _)", "representation_error(max_integer)")]
    [InlineData("be_int(-99999999999, _)", "representation_error(min_integer)")]
    [InlineData("be_long(1180591620717411303424, _)", "representation_error(max_integer)")]
    [InlineData("be_text(f(x), _)", "type_error(text, f(x))")]
    [InlineData("be_bool(maybe, _)", "type_error(boolean, maybe)")]
    [InlineData("be_sum([1, a, 3], _)", "type_error(integer, a)")]
    [InlineData("be_sum([1, _], _)", "instantiation_error")]
    [InlineData("be_sum([1 | _], _)", "instantiation_error")]
    [InlineData("be_sum(foo, _)", "type_error(list, foo)")]
    public void AnArgumentOfAPredicateInCSharp(string goal, string error)
    {
        var e = new PrologEngine();
        e.RegisterPredicates(typeof(Typed));
        Assert.True(e.Query($"catch({goal}, error(E, _), true), E = {error}.").Success, goal);
    }

    public static partial class Typed
    {
        [PrologPredicate("be_int/2")] public static int Int(int x) => x;
        [PrologPredicate("be_long/2")] public static long Long(long x) => x;
        [PrologPredicate("be_text/2")] public static string Text(string x) => x;
        [PrologPredicate("be_bool/2")] public static bool Bool(bool x, out bool y) { y = x; return true; }
        [PrologPredicate("be_sum/2")]
        public static long Sum(List<long> xs)
        {
            long s = 0;
            foreach (long x in xs) s += x;
            return s;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnyExceptionOfTheEngineIsCaught(bool compiled)
    {
        Shumway.Builtins.BuiltinsRegistry.Register("$be_broken", 0, Broken);
        var e = new PrologEngine();
        e.ConsultString("p(E) :- catch(q, error(E, _), true).\nq :- '$be_broken'.\n"
            + "r(E) :- catch(findall(x, q, _), error(E, _), true).\n"
            + "s(X) :- setup_call_cleanup(true, q, X = done).\n");
        if (compiled) Assert.True(e.Query("compile_all.").Success);
        Assert.True(e.Query("p(E), E = system_error(M), atom(M).").Success);
        Assert.True(e.Query("r(E), E = system_error(_).").Success);
        Assert.True(e.Query("catch(s(X), error(E, _), true), E = system_error(_).").Success);
        var uncaught = Assert.Throws<ShumwayPrologException>(() => e.Query("q."));
        Assert.IsType<InvalidCastException>(uncaught.InnerException);
        Assert.Contains("$be_broken", uncaught.Message);
    }

    // The engine itself refuses, with an exception that is no Prolog error.
    private static bool Broken(Activation engine)
        => engine.AsForeign<List<int>>(engine.MakeForeign("text")) is null;

    [Theory]
    [InlineData("be_throws(1, _)")]
    [InlineData("be_throws_after_a_query(1, _)")]
    [InlineData("be_throws_after_a_goal(1, _)")]
    [InlineData("be_solutions(1, X), X >= 2")]
    [InlineData("be_solutions(1, X), atom_length(abc, 4)")]
    [InlineData("be_from_the_platform(1, _)")]
    [InlineData("findall(X, be_solutions(1, X), _)")]
    [InlineData("call(be_throws, 1, _)")]
    public void AnExceptionOfTheHostGoesToTheHost(string goal)
    {
        var e = new PrologEngine();
        e.RegisterPredicates(typeof(Throwing));
        var thrown = Assert.ThrowsAny<Exception>(() => e.Query($"catch(({goal}), _, true)."));
        Assert.True(thrown is KeyNotFoundException or FormatException, thrown.ToString());
        Assert.True(e.Query("X = 1.").Success);
    }

    public static partial class Throwing
    {
        [PrologPredicate("be_throws/2")]
        public static long Throws(long x) => new Dictionary<long, long>()[x];

        [PrologPredicate("be_throws_after_a_query/2")]
        public static long AfterAQuery(long x)
        {
            Assert.True(new PrologEngine().Query("atom_length(abc, 3).").Success);
            throw new KeyNotFoundException();
        }

        [PrologPredicate("be_throws_after_a_goal/2")]
        public static long AfterAGoal(Activation engine, long x)
        {
            Assert.True(((PrologEngine)engine.Host!).SolveOnce(engine, new CompoundTerm("atom_length",
                new Term[] { new AtomTerm("abc"), new IntTerm(3) })));
            throw new KeyNotFoundException();
        }

        [PrologPredicate("be_solutions/2", NonDeterministic = true)]
        public static IEnumerable<long> Solutions(long x)
        {
            yield return x;
            throw new KeyNotFoundException();
        }

        // The iterator is the platform's, and so is what it throws.
        [PrologPredicate("be_from_the_platform/2", NonDeterministic = true)]
        public static IEnumerable<long> FromThePlatform(long x) => new[] { "no number" }.Select(long.Parse);
    }

    [Fact]
    public void ACancelledQueryIsNotAnError()
    {
        var e = new PrologEngine();
        e.ConsultString("loop :- loop.\n");
        using var cancel = new CancellationTokenSource(200);
        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            foreach (var _ in e.QueryAll("catch(loop, _, true).", cancel.Token)) { }
        });
    }

    [Fact]
    public void ADivisionByZeroInAnEmbeddedBlock()
    {
        var e = new PrologEngine();
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n"
            + "be_div(X, R) :- integer(X), { R: int; R is 10 / X }.\n");
        Assert.True(e.Query("be_div(5, R), R =:= 2.").Success);
        Assert.True(e.Query("catch(be_div(0, _), error(E, _), true), E == evaluation_error(zero_divisor).").Success);
    }
}
