using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040: forms of a source of Arity/Prolog32 that its compiler
/// takes: a list of interpreted predicates in one <c>extrn</c>, <c>:- visible
/// all</c>, a C section ended by <c>#prolog</c>, a C block whose variables
/// have no type or share one, and a goal directive of a file consulted as the
/// program runs. <c>:- arith(long)</c> is refused.</summary>
public sealed class ArityCompilerFormsTests
{
    private static ShmoCompileResult Compile(string source)
        => ShmoCompiler.TryCompileSource(source, "forms", ShmoBuildMode.Release, arityCompat: true);

    private static (PrologEngine Engine, StringWriter Out) Linked(string source, string entry = "main")
    {
        var compiled = Compile(source);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new PredicateRef[] { new(entry, 0) },
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var output = new StringWriter();
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(linked.Bytes!));
        e.Out = output;
        return (e, output);
    }

    private static (PrologEngine Engine, StringWriter Out) Consulted(string source)
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output };
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(source);
        return (e, output);
    }

    [Fact]
    public void AListOfInterpretedPredicates_DeclaresEachOfThem()
    {
        const string source = @"
            :- extrn (d1/1, d2/2):interp.
            main :- assertz(d1(a)), assertz(d2(b, c)), d1(X), d2(Y, Z), write(X-Y-Z).
            ";
        var (e, output) = Linked(source);
        Assert.True(e.Query("main.").Success);
        Assert.Equal("a - b - c", output.ToString());
        var (c, consulted) = Consulted(source);
        Assert.True(c.Query("main.").Success);
        Assert.Equal("a - b - c", consulted.ToString());
    }

    [Theory]
    [InlineData(":- visible all.")]
    [InlineData(":- visible arity_builtins.")]
    public void VisibleOfEverything_IsTaken(string directive)
    {
        string source = directive + "\np(1).\nmain :- G = p(X), call(G), write(X).\n";
        var (e, output) = Linked(source);
        Assert.True(e.Query("main.").Success);
        Assert.Equal("1", output.ToString());
        // No predicate became dynamic for it.
        Assert.False(e.Query("predicate_property(p(_), dynamic).").Success);
        var (c, consulted) = Consulted(source);
        Assert.True(c.Query("main.").Success);
        Assert.Equal("1", consulted.ToString());
    }

    [Fact]
    public void ACSection_EndsAtHashProlog()
    {
        const string source = ":- c.\nint counter;\n  #prolog\nmain :- write(after).\n";
        var compiled = Compile(source);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
        Assert.DoesNotContain(compiled.Warnings, w => w.Message.Contains("has no end"));
        var (e, output) = Linked(source);
        Assert.True(e.Query("main.").Success);
        Assert.Equal("after", output.ToString());
    }

    [Fact]
    public void ACSectionWithNoEnd_IsSaid()
    {
        var compiled = Compile("p(1).\n:- c.\nint counter;\nmain :- write(lost).\n");
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
        Assert.Contains(compiled.Warnings, w => w.Message.Contains("has no end"));
        // One that a directive ends says nothing.
        var closed = Compile(":- c.\nint counter;\n:- prolog.\nmain :- write(kept).\n");
        Assert.DoesNotContain(closed.Warnings, w => w.Message.Contains("has no end"));
    }

    [Theory]
    [InlineData("t :- X = 7, {Y is X * 3 + 1}, Y =:= 22.")]
    [InlineData("t :- X = 7, {(X, Y):long, Y is X * 3 + 1}, Y =:= 22.")]
    [InlineData("t :- X = 7, integer(X), {Y is X * 3 + 1}, Y =:= 22.")]
    [InlineData("t :- X = 7, {X: long; (Y): long; Y is X - 2}, Y =:= 5.")]
    public void AVariableOfACBlockWithNoType_IsALong(string clause)
    {
        var (c, _) = Consulted(clause + "\n");
        Assert.True(c.Query("t.").Success);
        var (e, _) = Linked(clause + "\n", entry: "t");
        Assert.True(e.Query("t.").Success);
    }

    [Theory]
    [InlineData("long")]
    [InlineData("short")]
    public void IntegerArithmeticOfAFile_IsRefused(string option)
    {
        var compiled = Compile($":- arith({option}).\nmain :- X is 7 / 2, write(X).\n");
        Assert.False(compiled.Success);
        Assert.Contains(compiled.Errors, x => x.Message.Contains($"arith({option})") && x.Message.Contains("not supported"));
    }

    // Arity's interpreter runs a goal where it stands; its compiler takes none.
    [Fact]
    public void AGoalDirectiveOfAFileConsultedAsTheProgramRuns_Runs()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shum-arity-dir" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "directive.ari").Replace('\\', '/');
            File.WriteAllText(file, ":- write(directive_ran), nl.\nd(1).\n:- d(X), write(saw(X)), nl.\nd(2).\n");
            var (e, output) = Consulted("loaded.\n");
            Assert.True(e.Query($"consult('{file}'), write(loaded).").Success);
            Assert.Equal("directive_ran\nsaw(1)\nloaded", output.ToString().Replace("\r", ""));
            output.GetStringBuilder().Clear();
            Assert.True(e.Query($"reconsult('{file}'), findall(X, d(X), L), write(L).").Success);
            Assert.Equal("directive_ran\nsaw(1)\n[1,2]", output.ToString().Replace("\r", ""));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void AGoalDirectiveOfTheProgramsOwnText_DoesNotRun()
    {
        var (e, output) = Consulted(":- write(ran).\np(1).\n");
        Assert.True(e.Query("p(1).").Success);
        Assert.Equal("", output.ToString());
    }
}
