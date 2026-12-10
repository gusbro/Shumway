using Shumway.Builtins;
using Shumway.Compiler.Il;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat a predicate of Arity/Prolog32 given an
/// argument it cannot take fails where the standard has it raise an error.
/// The call fails as any other does, in the code a predicate is compiled to
/// once it is hot as in the interpreter: the clause after it is tried, the
/// else of a condition taken. Compiled code takes a builtin's failure as a
/// branch inside its method, with no choice point on the stack, and the
/// error was turned into a failure after it had left the method: the branch
/// was gone, and the whole predicate failed.</summary>
// Exclusive: the tests count on IlBuiltinGuard.Turned, a process-wide counter
// the other Arity classes move from their own threads.
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class ArityFailureInCompiledCodeTests
{
    private const string Program = @"
        % The part a number names, or for any other name the name with the parts.
        part_of(Which, Term, Part) :- arg(Which, Term, Part).
        part_of(Which, Term, Which-Parts) :- Term =.. [_|Parts].

        part_or_whole(Which, Term, Part) :- arg(Which, Term, Part), !.
        part_or_whole(_, Term, Term).

        swept(Times) :- \+ ( between(1, Times, _), \+ part_of(first, pair(left, right), _) ).

        under_condition(X, T) :- ( arg(X, pair(left, right), A) -> T = got(A) ; T = other ).
        negated(X) :- \+ arg(X, pair(left, right), _).
        by_goal(X, T) :- G = arg(X, pair(left, right), A), ( call(G) -> T = got(A) ; T = none ).
        by_goal_or(X, T) :- G = arg(X, pair(left, right), A), call(G), T = got(A).
        by_goal_or(_, none).

        unbound_text(T) :- ( atom_string(_, S) -> T = S ; T = none ).
        by_refusal(T) :- ( '$arity_refuses_for_the_test'(no) -> T = held ; T = refused ).
        ";

    // A builtin of the mode that is no static method compiled code can call
    // by its address: a closure. It refuses any argument with an error.
    static ArityFailureInCompiledCodeTests()
    {
        int[] refused = new int[1];
        BuiltinsRegistry.Register("$arity_refuses_for_the_test", 1, engine =>
        {
            refused[0]++;
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        });
    }

    private static PrologEngine Engine(int threshold, bool background = false)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = threshold;
        e.IlPromotion.BackgroundCompilation = background;
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Program);
        return e;
    }

    // What ran is the compiled code, or a test says nothing of it: there the
    // failed call fails at the guard, in the interpreter the engine goes back
    // to the choice point.
    private static void AtTheGuard(int threshold, long turnedBefore, int atLeast)
    {
        long turned = IlBuiltinGuard.Turned - turnedBefore;
        if (threshold > 0) Assert.True(turned >= atLeast, $"{turned} failed calls went through the guard, of {atLeast}");
        else Assert.Equal(0, turned);
    }

    [Theory]
    [InlineData(0, false)]   // the interpreter
    [InlineData(1, false)]   // compiled from the second call on
    [InlineData(1, true)]    // compiled by the worker
    public void TheClauseAfterAFailedCall_IsTried(int threshold, bool background)
    {
        var e = Engine(threshold, background);
        void Round(string when)
        {
            Assert.True(e.Query("part_of(first, pair(left, right), P), P == first-[left, right].").Success, "part_of, " + when);
            Assert.True(e.Query("part_of(2, pair(left, right), P), P == right.").Success, "part_of of a number, " + when);
            Assert.True(e.Query("part_or_whole(first, pair(left, right), P), P == pair(left, right).").Success, "part_or_whole, " + when);
        }
        for (int i = 0; i < 20; i++) Round($"call {i}");
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Round("as the compiled code drains in");
        long turned = IlBuiltinGuard.Turned;
        for (int i = 0; i < 10; i++) Round($"compiled, call {i}");
        AtTheGuard(threshold, turned, atLeast: 20);
    }

    // Wherever a failure has somewhere to go inside the predicate: the
    // condition of an if-then-else, a negation, the goal of a meta-call.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TheCallFailsWhereItStands_UnderEachConstruct(int threshold)
    {
        var e = Engine(threshold);
        long turned = IlBuiltinGuard.Turned;
        for (int i = 0; i < 10; i++)
        {
            Assert.True(e.Query("under_condition(nowhere, T), T == other.").Success, $"condition, call {i}");
            Assert.True(e.Query("under_condition(2, T), T == got(right).").Success, $"condition met, call {i}");
            Assert.True(e.Query("negated(nowhere).").Success, $"negation, call {i}");
            Assert.False(e.Query("negated(1).").Success, $"negation of a call that holds, call {i}");
            Assert.True(e.Query("by_goal(nowhere, T), T == none.").Success, $"meta-call, call {i}");
            Assert.True(e.Query("by_goal(1, T), T == got(left).").Success, $"meta-call that holds, call {i}");
            Assert.True(e.Query("by_goal_or(nowhere, T), T == none.").Success, $"meta-call before a clause, call {i}");
        }
        AtTheGuard(threshold, turned, atLeast: 20);
    }

    // The two ways a builtin raises its error, and a builtin compiled code
    // calls by its number, not by the address of a method.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EachKindOfErrorAndOfBuiltin_FailsWhereItStands(int threshold)
    {
        var e = Engine(threshold);
        long turned = IlBuiltinGuard.Turned;
        for (int i = 0; i < 10; i++)
        {
            Assert.True(e.Query("unbound_text(T), T == none.").Success, $"an error of the engine's core, call {i}");
            Assert.True(e.Query("by_refusal(T), T == refused.").Success, $"a builtin that is a closure, call {i}");
        }
        AtTheGuard(threshold, turned, atLeast: 16);
    }

    // Inside a loop that is compiled too, with the call under two negations.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ALoopOverTheCall_RunsToItsEnd(int threshold)
    {
        var e = Engine(threshold);
        long turned = IlBuiltinGuard.Turned;
        Assert.True(e.Query("swept(300).").Success);
        Assert.True(e.Query("swept(300).").Success);
        Assert.True(e.Query("part_of(first, pair(left, right), P), P == first-[left, right].").Success);
        AtTheGuard(threshold, turned, atLeast: 500);
    }

    // Without the mode the error is an error, from compiled code as from the
    // interpreter, under a meta-call too.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void WithoutTheMode_TheErrorIsRaised(int threshold)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = threshold;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(@"
            measured(X, T) :- ( arg(X, pair(left, right), A) -> T = got(A) ; T = other ).
            by_goal(X, T) :- G = arg(X, pair(left, right), A), ( call(G) -> T = got(A) ; T = none ).
            ");
        long turned = IlBuiltinGuard.Turned;
        for (int i = 0; i < 10; i++)
        {
            Assert.True(e.Query("measured(2, T), T == got(right).").Success);
            Assert.True(e.Query("by_goal(1, T), T == got(left).").Success);
            foreach (string goal in new[] { "measured(nowhere, _).", "by_goal(nowhere, _)." })
            {
                var raised = Assert.Throws<ShumwayPrologException>(() => e.Query(goal));
                Assert.Contains("type_error", raised.Message);
            }
        }
        Assert.Equal(0, IlBuiltinGuard.Turned - turned);
    }

    // Only code compiled for the mode has guarded calls: an engine says
    // which builtins its compiles guard, and without the mode says none.
    // With it, the mode's predicates and no other.
    [Fact]
    public void AnEngineGuardsTheModesBuiltins_OnlyWithTheMode()
    {
        static int Id(string name, int arity)
        {
            foreach (var b in Shumway.Builtins.BuiltinsRegistry.AllEntries())
                if (b.Name == name && b.Arity == arity) return b.Id;
            throw new Xunit.Sdk.XunitException($"no builtin {name}/{arity}");
        }
        var e = new PrologEngine();
        Assert.Null(e.IlPromotion.BuiltinGuardProvider!());
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        var guarded = e.IlPromotion.BuiltinGuardProvider!();
        Assert.NotNull(guarded);
        Assert.True(guarded!(Id("arg", 3)));
        Assert.True(guarded(Id("functor", 3)));
        Assert.False(guarded(Id("atom_length", 2)));
        Assert.True(e.Query("set_prolog_flag(arity_compat, false).").Success);
        Assert.Null(e.IlPromotion.BuiltinGuardProvider!());
    }

    // A bundle of a program compiled for the mode, with its code compiled
    // at link time and no bytecode to fall back to.
    [Fact]
    public void ABundleWithItsCodeCompiled_FailsTheCallWhereItStands()
    {
        var compiled = ShmoCompiler.TryCompileSource(@"
            :- public part_of/3, under_condition/2.
            part_of(Which, Term, Part) :- arg(Which, Term, Part).
            part_of(Which, Term, Which-Parts) :- Term =.. [_|Parts].
            under_condition(X, T) :- ( arg(X, pair(left, right), A) -> T = got(A) ; T = other ).
            ", "texts", ShmoBuildMode.Release, arityCompat: true);
        Assert.True(compiled.Success, string.Join("; ", System.Linq.Enumerable.Select(compiled.Errors, x => x.Message)));
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { compiled.Object! },
            EntryPoints = new PredicateRef[] { new("part_of", 3), new("under_condition", 2) },
            IncludeCompiledIl = true,
            StripWam = true,
        });
        Assert.True(linked.Success, string.Join("; ", System.Linq.Enumerable.Select(linked.Diagnostics, d => d.Message)));
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(linked.Bytes!));
        long turned = IlBuiltinGuard.Turned;
        for (int i = 0; i < 5; i++)
        {
            Assert.True(e.Query("part_of(first, pair(left, right), P), P == first-[left, right].").Success, $"part_of, call {i}");
            Assert.True(e.Query("under_condition(nowhere, T), T == other.").Success, $"condition, call {i}");
        }
        AtTheGuard(1, turned, atLeast: 10);
    }
}
