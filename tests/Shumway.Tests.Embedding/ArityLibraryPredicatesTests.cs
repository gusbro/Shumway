using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040, amendment of 2026-12-07: what <c>library(arity_compat)</c>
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
    [InlineData(@"catch(ctr_inc(_, _), error(instantiation_error, _), true).")]
    [InlineData(@"catch(ctr_set(a, 1), error(type_error(integer, a), _), true).")]
    [InlineData(@"catch(ctr_set(1, b), error(type_error(integer, b), _), true).")]
    [InlineData(@"catch(ctr_is(-1, _), error(domain_error(counter, -1), _), true).")]
    public void ACounterThatIsNoCounter_IsAnError(string goal) => Holds(Engine(), goal);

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
            Holds(engine, $"chmod('{f}', A), A /\\ 16 =:= 0, A /\\ 1 =:= 0.");
            Holds(engine, $"chmod('{d}', A), A /\\ 16 =:= 16.");
            Holds(engine, $"chmod('{f}', 1), chmod('{f}', A), A /\\ 1 =:= 1.");
            Assert.True((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0);
            Holds(engine, $"chmod('{f}', 0), chmod('{f}', A), A /\\ 1 =:= 0.");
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
}
