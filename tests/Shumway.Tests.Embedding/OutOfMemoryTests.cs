using System;
using System.Diagnostics;
using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

public partial class NoMemoryHost
{
    [PrologPredicate("no_memory/0")]
    public static bool NoMemory() => throw new OutOfMemoryException();
}

/// <summary>When the platform finds no memory, the query gets the error of the
/// standard: catch/3 catches it, and a host gets it as any other.</summary>
public sealed class OutOfMemoryTests
{
    private static PrologEngine Engine(int ilThreshold)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = ilThreshold;
        e.RegisterPredicates(new NoMemoryHost());
        e.ConsultString("""
            direct(E) :- catch(no_memory, error(E, _), true).
            % Caught inside the goal of a findall, which goes on.
            inside(L) :- findall(X-E, (member(X, [1, 2]), catch(no_memory, error(E, _), true)), L).
            % Caught outside: what the findall held is dropped.
            outside(E, L) :-
                catch(findall(X, (member(X, [1, 2]), X > 1, no_memory), _), error(E, _), true),
                findall(Y, member(Y, [a, b]), L).
            other :- catch(no_memory, error(type_error(_, _), _), true).
            """);
        return e;
    }

    [Theory]
    [InlineData("direct(resource_error(memory))", 0)]
    [InlineData("direct(resource_error(memory))", 1000)]
    [InlineData("inside([1-resource_error(memory), 2-resource_error(memory)])", 0)]
    [InlineData("inside([1-resource_error(memory), 2-resource_error(memory)])", 1000)]
    [InlineData("outside(resource_error(memory), [a, b])", 0)]
    [InlineData("outside(resource_error(memory), [a, b])", 1000)]
    public void Catch_GetsTheResourceError(string goal, int ilThreshold)
        => Assert.True(Engine(ilThreshold).Query(goal + ".").Success);

    [Theory]
    [InlineData("no_memory")]
    [InlineData("other")]
    [InlineData("findall(X, (member(X, [1, 2]), no_memory), _)")]
    public void AHost_GetsTheResourceError_AndTheEngineGoesOn(string goal)
    {
        var e = Engine(0);
        var error = Assert.Throws<ShumwayPrologException>(() => e.Query(goal + "."));
        Assert.Contains("resource_error(memory)", error.Message);
        Assert.True(e.Query("findall(X, member(X, [1, 2]), [1, 2]).").Success);
    }

    // The error leaves the findall open; its solutions are not kept for it.
    [Fact]
    public void AfterAnErrorNothingCatches_TheSolutionsAreFree()
    {
        var a = new Activation { MemoryLimit = 1L << 30 };
        long before = a.MemoryInUse;
        a.PushSolutions(new SolutionBuffer());
        a.PushSolutions(new SolutionBuffer());
        Assert.True(a.MemoryInUse > before);
        a.DropChoicePointsAtTeardown();
        Assert.Equal(0, a.SolutionsInProgress);
        Assert.Null(a.TopSolutions);
        Assert.Equal(before, a.MemoryInUse);
    }

#if NET
    // The platform's own limit, over the whole process: a query without end
    // takes it all, and the top level goes on. What prints the error needs
    // memory too.
    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("grow([])")]
    [InlineData("deep(0)")]
    [InlineData("findall(X, repeat, _)")]
    [InlineData("findall(X, (repeat, X is 2^100000), _)")]
    [InlineData("bagof(X, repeat, _)")]
    [InlineData("findall(X, (repeat, findall(Y, member(Y, [1, 2, 3]), X)), _)")]
    public async System.Threading.Tasks.Task UnderThePlatformsLimit_TheProcessGoesOn(string goal)
    {
        string file = Path.Combine(Path.GetTempPath(), "shumway-oom-" + Guid.NewGuid() + ".pl");
        File.WriteAllText(file, """
            grow(L) :- grow([x|L]).
            deep(N) :- M is N + 1, deep(M), other(M).
            other(_).
            """);
        try
        {
            string repl = Path.Combine(AppContext.BaseDirectory, "shumway.dll");
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, UseShellExecute = false,
            };
            psi.ArgumentList.Add(repl);
            psi.ArgumentList.Add(file);
            psi.Environment["DOTNET_GCHeapHardLimit"] = "5000000";   // hexadecimal: 80 MB
            psi.Environment["SHUMWAY_HISTORY"] = file + ".history";
            using var p = Process.Start(psi)!;
            var error = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEndAsync();
            p.StandardInput.WriteLine(goal + ".");
            p.StandardInput.WriteLine($"catch(({goal}), error(E, _), (write(caught(E)), nl)).");
            p.StandardInput.WriteLine("X = still_here.");
            p.StandardInput.WriteLine("halt.");
            p.StandardInput.Close();
            if (!p.WaitForExit(400_000)) { p.Kill(); Assert.Fail("no end\n" + await output); }
            string all = await output + await error;
            Assert.True(p.ExitCode == 0, $"exit {p.ExitCode}\n{all}");
            Assert.Contains("caught(resource_error(memory))", all);
            Assert.Contains("still_here", all);
            Assert.DoesNotContain("OutOfMemoryException", all);
        }
        finally
        {
            File.Delete(file);
            File.Delete(file + ".history");
        }
    }
#endif
}
