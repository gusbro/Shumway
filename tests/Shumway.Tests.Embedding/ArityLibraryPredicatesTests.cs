using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040, Arity amendment: what <c>library(arity_compat)</c>
/// exports besides <c>string/1</c>: the counters, <c>chmod/2</c> and
/// <c>read_line/2</c>.</summary>
public sealed class ArityLibraryPredicatesTests
{
    // A consult under the flag is what brings the library into user.
    private static PrologEngine Engine()
    {
        var engine = new PrologEngine();
        Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        engine.ConsultString("loaded.\n");
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    [Fact]
    public void ACounter_GivesItsValueThenSteps()
    {
        var engine = Engine();
        Holds(engine, @"ctr_is(7, V), V =:= 0.");
        Holds(engine, @"ctr_set(7, 10), ctr_inc(7, A), ctr_inc(7, B), ctr_is(7, C),
                        A =:= 10, B =:= 11, C =:= 12.");
        // The next query finds it as this one left it.
        Holds(engine, @"ctr_dec(7, A), ctr_is(7, B), A =:= 12, B =:= 11.");
        Holds(engine, @"ctr_is(8, V), V =:= 0.");
    }

    [Fact]
    public void ACounter_KeepsAChangeOnBacktracking()
    {
        var engine = Engine();
        Holds(engine, @"( ctr_set(3, 1), ctr_inc(3, _), fail ; ctr_is(3, V) ), V =:= 2.");
    }

    [Fact]
    public void AValueThatDoesNotUnify_LeavesTheCounter()
    {
        var engine = Engine();
        Holds(engine, @"ctr_set(4, 5), \+ ctr_inc(4, 99), ctr_is(4, V), V =:= 5.");
    }

    [Theory]
    [InlineData(@"\+ ctr_inc(_, _).")]
    [InlineData(@"\+ ctr_set(a, 1).")]
    [InlineData(@"\+ ctr_set(1, b).")]
    [InlineData(@"\+ ctr_is(-1, _).")]
    public void ACounterThatIsNoCounter_Fails(string goal) => Holds(Engine(), goal);

    // The mask in parentheses: in the dialect `/\` binds looser than `=:=`.
    [Fact]
    public void Chmod_ReadsAndSetsTheAttributes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-arity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "attributes.txt");
        File.WriteAllText(file, "text");
        string d = dir.Replace('\\', '/'), f = file.Replace('\\', '/');
        try
        {
            var engine = Engine();
            Holds(engine, $"chmod('{f}', A), (A /\\ 16) =:= 0, (A /\\ 1) =:= 0.");
            Holds(engine, $"chmod('{d}', A), (A /\\ 16) =:= 16.");
            Holds(engine, $"chmod('{f}', 1), chmod('{f}', A), (A /\\ 1) =:= 1.");
            Assert.True((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0);
            Holds(engine, $"chmod('{f}', 0), chmod('{f}', A), (A /\\ 1) =:= 0.");
            Assert.True((File.GetAttributes(file) & FileAttributes.ReadOnly) == 0);
            Holds(engine, $"\\+ chmod('{d}/nothing.txt', _).");
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("first\r\n\r\nthird", @"A == first, B == '', C == third")]
    [InlineData("first\n\nthird\n", @"A == first, B == '', C == third")]
    public void ReadLine_GivesEachLineAndFailsAtTheEnd(string text, string expected)
    {
        string file = Path.Combine(Path.GetTempPath(), "shumway-arity-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(file, text);
        try
        {
            Holds(Engine(), $@"open('{file.Replace('\\', '/')}', read, S),
                read_line(S, A), read_line(S, B), read_line(S, C),
                \+ read_line(S, _), \+ read_line(S, _), close(S), {expected}.");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ReadLine_OfAnEmptyFile_Fails()
    {
        string file = Path.Combine(Path.GetTempPath(), "shumway-arity-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(file, "");
        try
        {
            Holds(Engine(), $@"open('{file.Replace('\\', '/')}', read, S), \+ read_line(S, _), close(S).");
        }
        finally
        {
            File.Delete(file);
        }
    }

    // The text, hash table and setting builtins of the dialect.
    [Theory]
    [InlineData("concat([abc, 32, def, 0, 33], T), T == 'abc def!'.")]
    [InlineData(@"concat([ab, cd], abcd), \+ concat([ab, cd], abc).")]
    [InlineData("concat(ab, cd, T), T == abcd.")]
    [InlineData(@"\+ concat([ab, 300], _), \+ concat([ab, f(x)], _).")]
    [InlineData("int_text(42, T), T == '42', int_text(N, '17'), N == 17, int_text(-3, M), M == '-3'.")]
    [InlineData("int_text(2.0, T), T == '2', int_text(2.5, U), U == '2.5'.")]
    [InlineData(@"\+ int_text(_, abc), \+ int_text(_, '0x1F').")]
    [InlineData("float_text(3.14159, T, fixed(2)), T == '3.14', float_text(2.6, U, fixed(0)), U == '3'.")]
    [InlineData("float_text(7, T, general), T == '7', float_text(N, '1.5', general), N =:= 1.5.")]
    [InlineData("list_text([0'a, 0'b], T), T == ab, list_text(L, cd), L == [0'c, 0'd].")]
    // A text argument that is not an atom, a number included, fails.
    [InlineData(@"\+ int_text(0, 1), \+ int_text(1, 1), \+ int_text(0, f(x)), \+ int_text(1.5, 2), int_text(0, '0').")]
    [InlineData(@"\+ float_text(2.6, 3, fixed(0)), \+ float_text(1.5, 2, fixed(2)), \+ float_text(1.5, 2, general).")]
    [InlineData(@"\+ list_text(_, 1), \+ list_text([48], 1), \+ list_text(_, _), \+ list_text([0'a|_], _), \+ list_text(abc, _).")]
    [InlineData("atom_string(A, $E11$), A == 'E11', atom_string(abc, S), S == $abc$, atom_string(ab, $ab$).")]
    [InlineData(@"\+ atom_string(41, _), \+ atom_string(_, 41), \+ atom_string(_, _), \+ atom_string(ab, cd).")]
    [InlineData(@"string_length([], L), L == 2, string_length('[]', M), M == 2, string_length(abc, N), N == 3.")]
    [InlineData(@"string_length('', E), E == 0, string_length($$, F), F == 0, string_length(""ab"", C), C == 2.")]
    [InlineData(@"\+ string_length(12, _), \+ string_length(_, _), \+ string_length(abc, three), \+ string_length(abc, 2).")]
    [InlineData(@"substring(abcdef, 1, 3, S), S == bcd, \+ substring(abc, 2, 5, _), \+ substring(abc, -1, 1, _).")]
    [InlineData(@"nth_char(0, abc, C), C == 0'a, nth_char(2, abc, D), D == 0'c, \+ nth_char(3, abc, _).")]
    [InlineData("string_upper('aBc1', U), U == 'ABC1', string_lower('aBc1', L), L == 'abc1'.")]
    [InlineData(@"inc(4, N), N == 5, dec(4, M), M == 3, \+ inc(a, _).")]
    [InlineData("date(date(Y, M, D)), integer(Y), Y > 2000, between(1, 12, M), between(1, 31, D).")]
    [InlineData("fileerrors(O, on), O == on, syntaxerrors(P, on), P == on, errcode(E, 0), E == 0, gc, expunge.")]
    public void TheDialectsBuiltins(string goal) => Holds(Engine(), goal);

    // abort/1 ends the program with its code, as halt/1 does: the query
    // stops there and the host reads the code.
    [Fact]
    public void AbortWithACode_EndsTheProgramWithIt()
    {
        var engine = Engine();
        engine.ConsultString(":- dynamic reached/1.");
        Assert.False(engine.Query("abort(3), assertz(reached(after)).").Success);
        Assert.Equal(3, engine.LastHaltExitCode);
        Assert.False(engine.Query("reached(_).").Success);
        Assert.False(engine.Query("G = abort(0), call(G).").Success);
        Assert.Equal(0, engine.LastHaltExitCode);
        // A code that is no integer: the call fails and the program goes on.
        Assert.True(engine.Query(@"\+ abort(soon), \+ abort(_), assertz(reached(after)).").Success);
        Assert.Null(engine.LastHaltExitCode);
        Assert.True(engine.Query("reached(after).").Success);
    }

    [Fact]
    public void AHashTable_KeepsItsTermsByTableAndKey()
    {
        var engine = Engine();
        Holds(engine, "recordh(t, k1, a), recordh(t, k2, b), recordh(t, k1, c), recordh(u, k1, z).");
        Holds(engine, "findall(K-V, retrieveh(t, K, V), L), L == [k1-a, k2-b, k1-c].");
        Holds(engine, "findall(V, retrieveh(t, k1, V), L), L == [a, c].");
        Holds(engine, "replaceh(t, k1, c, d), findall(K-V, retrieveh(t, K, V), L), L == [k1-a, k2-b, k1-d].");
        Holds(engine, @"\+ replaceh(t, k3, _, x).");
        Holds(engine, @"removeallh(t), \+ retrieveh(t, _, _), retrieveh(u, k1, z).");
    }

    [Fact]
    public void Create_OpensTheFileForWriting()
    {
        string file = Path.Combine(Path.GetTempPath(), "shumway-arity-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            Holds(Engine(), $"create(S, '{file.Replace('\\', '/')}'), write(S, hello), close(S).");
            Assert.Equal("hello", File.ReadAllText(file));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
