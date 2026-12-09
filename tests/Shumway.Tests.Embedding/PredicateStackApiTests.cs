using System;
using System.Collections.Generic;
using System.Linq;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The predicates a query is running, for a host: asked while the
/// query runs (<see cref="PrologEngine.StackTraceOf"/> and
/// <see cref="PrologEngine.RunningStackTrace"/>, from a foreign predicate)
/// and published when an exception leaves it, whether a Prolog error or any
/// other. An exception of .NET's left with no stack published: the host knew
/// what failed and not where the program was.</summary>
public sealed partial class PredicateStackApiTests
{
    private static partial class Probe
    {
        public static IReadOnlyList<PrologEngine.StackFrame> OfActivation = Array.Empty<PrologEngine.StackFrame>();
        public static IReadOnlyList<PrologEngine.StackFrame> OfEngine = Array.Empty<PrologEngine.StackFrame>();

        [PrologPredicate("stack_api_here/0")]
        public static bool StackHere(Activation activation)
        {
            var host = (PrologEngine)activation.Host!;
            OfActivation = host.StackTraceOf(activation);
            OfEngine = host.RunningStackTrace();
            return true;
        }
    }

    private static partial class Failing
    {
        [PrologPredicate("stack_api_blow_up/0")]
        public static bool BlowUp(Activation activation)
            => throw new InvalidOperationException("the host's own failure");
    }

    // Each call has a goal after it that reads what it bound: none is a
    // last call, so every predicate keeps its frame.
    private const string Program = @"
        outer(X) :- middle(X), integer(X).
        middle(X) :- inner(X), integer(X).
        inner(X) :- stack_api_here, X = 1.
        outer_fails(X) :- middle_fails(X), integer(X).
        middle_fails(X) :- inner_fails(X), integer(X).
        inner_fails(X) :- stack_api_blow_up, X = 1.
        ";

    // The frames of this test's predicates, without the module a local
    // predicate's name carries.
    private static string[] Mine(IEnumerable<(string Name, int Arity)> frames)
        => frames.Select(f => f.Name.Substring(f.Name.IndexOf('$') + 1))
            .Where(n => n is "outer" or "middle" or "inner" or "outer_fails" or "middle_fails" or "inner_fails")
            .ToArray();

    private static string[] Mine(IEnumerable<PrologEngine.StackFrame> frames)
        => Mine(frames.Select(f => (f.Name, f.Arity)));

    [Fact]
    public void AForeignPredicateAsksWhereTheQueryIs()
    {
        var e = new PrologEngine();
        e.RegisterPredicates(typeof(Probe));
        e.ConsultString(Program);
        Assert.Empty(e.RunningStackTrace());
        Assert.True(e.Query("outer(X), X == 1.").Success);
        // Innermost first, by the activation and by the engine that runs it.
        string[] expected = { "inner", "middle", "outer" };
        Assert.Equal(expected, Mine(Probe.OfActivation));
        Assert.Equal(expected, Mine(Probe.OfEngine));
        Assert.Empty(e.RunningStackTrace());
    }

    [Fact]
    public void AnExceptionThatIsNotAPrologError_LeavesItsStackPublished()
    {
        var e = new PrologEngine();
        e.RegisterPredicates(typeof(Failing));
        e.ConsultString(Program);
        var ex = Assert.ThrowsAny<Exception>(() => e.Query("outer_fails(_).").Success);
        // Not a Prolog error: those published their stack already.
        Assert.IsNotType<ShumwayPrologException>(ex);
        Assert.IsNotType<PrologRuntimeException>(ex);
        string[] expected = { "inner_fails", "middle_fails", "outer_fails" };
        Assert.Equal(expected, Mine(e.LastErrorStackTrace));
        Assert.Equal(expected, Mine(e.LastErrorStackTraceWithPositions));
    }
}
