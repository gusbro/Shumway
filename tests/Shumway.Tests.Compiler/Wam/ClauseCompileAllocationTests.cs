using System.Runtime.CompilerServices;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Xunit;

namespace Shumway.Tests.Compiler.Wam;

/// <summary>A compiler keeps its working collections from clause to clause:
/// each clause compiles as a compiler of its own would compile it, allocates
/// little past what it is, and leaves the compiler holding none of its terms
/// and nothing it grew.</summary>
// Alone in the process: an atom's number and the bytes a compile allocates are
// the process's, and another class's tests move both (a collection takes the
// transient atoms, the JIT's tiers change what a method allocates).
[Collection(nameof(ClauseCompileAllocationTests))]
[CollectionDefinition(nameof(ClauseCompileAllocationTests), DisableParallelization = true)]
public sealed class ClauseCompileAllocationTests
{
    private const string Fact = "p(a, 1, X).";
    private const string FactOfTerms = "p(f(X, Y), [a, b, c], g(h(Y), f(X, Y))).";
    private const string Chain = "p(X, f(Y), Z) :- q(Y, g(X, Z), X).";
    private const string Rule =
        "p(X, Y, Z) :- q(X, A), r(A, [Y|T], B), X > 1, !, s(T, B, f(Z, A), 2.5), N is X + 1, t(B, N).";
    private const string BodyImage = "p(X, Y) :- q(big(a, b, c, d, e, f, g, h, X, Y, i, j, X, k)), r(Y).";
    private const string HeadImage = "p([a, b, c, d, e, f, g, h, i, j, k, l], t(X, [m, n, o, p, q, r, s, X])).";
    private const string IfThenElse = "p(X, Y) :- q(X), ( X > 0 -> r(X, Y) ; s(Y) ), t(Y).";
    // The f(X, Y) of FactOfTerms under another term, with no argument to share it with.
    private const string Nested = "p(g(f(X, Y)), h(Y)).";
    // X goes from the head straight to the register the goal takes it in.
    private const string Preferred = "p(a, f(X)) :- q(X).";
    // A first goal with no arguments, and a permanent variable given a term.
    private const string Late = "p(Y) :- foo, X = j(Y), r(X, Y).";
    // Two body images with as many variables as an image may hold.
    private const string Tight = "p(X) :- q(v(A, B, C, D, a, b, c)), r(X, w(E, F, G, H, a, b, c)).";
    // X first met in a deferred part of the second argument, and in the
    // stream of an argument an image stands for.
    private const string HeadPart = "p(c, s(d(X))).";
    private const string HeadOwn = "p(big(a, b, c, d, e, f, g, h, X)).";
    // Y takes X's register, and the goal moves both: X is saved by its name,
    // and Y is still in the register the first argument is built in.
    private const string Alias = "p(X, Z) :- Y = X, q(f(Z, g(X)), Y).";
    private const string AliasSwapped = "p(X, Z) :- Y = X, q(Z, f(g(X), Y)).";
    // Two arguments that change places: each is saved from the other.
    private const string Swap = "p(K, L) :- q(L, K).";

    // A head with a term of the size of an image that none carries (the big
    // integer), met after two of its parts.
    private const string NoImage = "p(t(u(a), v(b), 123456789012345678901234567890, c, d, e, f, g, h)).";

    // Every working collection at once: head images with a part, a head
    // sub-term CSE shares, a term no image carries and one whose variable
    // comes too late for an image, a first goal whose arguments are shuffled
    // and that saves a head variable, a body image with variables,
    // permanents, a body term with a float under it.
    private const string Mix =
        "p(Z, [a, b, c, d, e, f, g, h, i, j, k, l], f(Y), w(f(Y)), X, "
        + "t(u(a), v(b), 123456789012345678901234567890, c, d, e, f, g, h), "
        + "n(o(a, b, c, d, e, f, g, h, i, j, k, l, m, n, o, Q), Q), "
        + "s(d(W)), big(a, b, c, d, e, f, g, h, i, j, k, W)) :- "
        + "q(Y, big(a, b, c, d, e, f, g, h, X, Y, i, j, X, k), X, d(e(Z))), "
        + "r(X, Y, [Y|T], g(h(T), 1.5), m(h(a), h(b), h(c), h(d), h(e), k(2.5), z)), U = j(X), s(T, Q, W, U).";

    private static readonly string[] Shapes =
    {
        Fact, FactOfTerms, Nested, Chain, Preferred, Late, Tight, Rule, BodyImage, HeadImage, HeadPart, HeadOwn,
        IfThenElse, NoImage, Alias, AliasSwapped, Swap, Mix,
    };

    private static Clause Read(string source)
    {
        var clauses = new ClauseReader(source).ReadAll().ToList();
        Assert.Single(clauses);
        return clauses[0];
    }

    // The clause with its atoms made permanent: a transient atom lives while
    // something holds it, and one a collection took between two compiles is
    // made again by the second, with another number in the code and bytes
    // that would count as the compile's.
    private static Clause ReadPinned(string source)
    {
        Clause clause = Read(source);
        void Pin(Term t)
        {
            switch (t)
            {
                case AtomTerm a:
                    Shumway.Core.AtomTable.Intern(a.Name, permanent: true);
                    break;
                case CompoundTerm c:
                    Shumway.Core.AtomTable.Intern(c.Functor, permanent: true);
                    foreach (Term x in c.Args) Pin(x);
                    break;
            }
        }
        Pin(clause.Term);
        return clause;
    }

    private sealed class Pools
    {
        public readonly LiteralPool<Shumway.Core.TextLiteral> Strings = new();
        public readonly LiteralPool<double> Floats = new();
        public readonly LiteralPool<System.Numerics.BigInteger> BigInts = new();
        public readonly LiteralPool<Shumway.Core.TermImage> Images = new();

        public CompiledClause Compile(ClauseCompiler compiler, Clause clause)
            => compiler.Compile(clause, Strings, Floats, BigInts, Images);

        // The clause compiled, shown with the images it was given.
        public string Shown(ClauseCompiler compiler, Clause clause)
        {
            CompiledClause c = Compile(compiler, clause);
            var text = new System.Text.StringBuilder(ClauseCompileAllocationTests.Shown(c));
            foreach (Shumway.Core.TermImage image in Images.Snapshot())
            {
                text.Append(" | image ").Append(image.Root);
                foreach (Shumway.Core.Cell cell in image.Cells) text.Append(' ').Append(cell);
                foreach (Shumway.Core.ImageHole hole in image.Holes)
                    text.Append(" hole ").Append(hole.Offset).Append(' ').Append(hole.Kind).Append(' ').Append(hole.Slot);
            }
            return text.ToString();
        }
    }

    private static string Shown(CompiledClause c)
        => string.Join(" ", c.Bytecode) + " | " + c.RegisterCount + " " + c.PermanentCount + " " + c.HasFrame
            + " | " + string.Join(" ", c.CallSites) + " | " + string.Join(" ", c.DispatchSites)
            + " | " + string.Join(" ", c.DebugStops) + " | " + string.Join(" ", c.DebugVariables);

    // Every shape after every other, twice over: what one clause leaves in
    // the compiler is nothing the next one reads, and what a clause was
    // given is not what the next one writes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClauseCompiledAfterOthers_IsTheClauseCompiledAlone(bool debug)
    {
        var alone = new Dictionary<string, string>();
        foreach (string shape in Shapes)
            alone[shape] = new Pools().Shown(new ClauseCompiler { DebugCodegen = debug }, ReadPinned(shape));
        Assert.Equal(Shapes.Length, alone.Values.Distinct().Count());

        var kept = new ClauseCompiler { DebugCodegen = debug };
        for (int round = 0; round < 2; round++)
        {
            foreach (string first in Shapes)
            {
                foreach (string second in Shapes)
                {
                    // Pools of its own for each: a literal's number is the pool's count.
                    Pools onePools = new(), twoPools = new();
                    CompiledClause one = onePools.Compile(kept, ReadPinned(first));
                    string two = twoPools.Shown(kept, ReadPinned(second));
                    // The first, looked at after the second: what it was given is its own.
                    Assert.StartsWith(Shown(one), alone[first]);
                    Assert.Equal(alone[second], two);
                    Assert.Equal(alone[first], onePools.Shown(kept, ReadPinned(first)));
                }
            }
        }
    }

    private sealed class Odd : Term { }

    // A compile that throws half way (a head argument that is no term the
    // compiler knows, after a compound it had deferred) leaves nothing the
    // next clause reads.
    [Fact]
    public void AClauseCompiledAfterOneThatThrew_IsTheClauseCompiledAlone()
    {
        var head = new CompoundTerm("p", new Term[]
        {
            new CompoundTerm("f", new Term[] { new VarTerm("X"), new VarTerm("Y") }),
            new CompoundTerm("g", new Term[] { new CompoundTerm("h", new Term[] { new VarTerm("Y") }) }),
            new Odd(),
        });
        var broken = new Clause(ClauseKind.Fact, head, default);
        var kept = new ClauseCompiler();
        foreach (string shape in Shapes)
        {
            string alone = new Pools().Shown(new ClauseCompiler(), Read(shape));
            Assert.Throws<NotSupportedException>(() => new Pools().Compile(kept, broken));
            Assert.Equal(alone, new Pools().Shown(kept, Read(shape)));
        }
    }

    // CSE compares a head's sub-terms with its argument compounds by a
    // descent a key's depth bounds: two long lists alike do not take it as
    // deep as they are long. The big integer keeps them from being images,
    // which CSE does not look into.
    [Fact]
    public void TwoLongListsAlikeInAHead_Compile()
    {
        var list = new System.Text.StringBuilder("[0");
        for (int i = 1; i < 200_000; i++) list.Append(", ").Append(i % 7);
        list.Append(", 123456789012345678901234567890]");
        CompiledClause c = new Pools().Compile(new ClauseCompiler(), Read($"p({list}, w({list}))."));
        Assert.True(c.Bytecode.Length > 0);
    }

    // The clause compiled, and a weak reference to each term of it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> CompileOne(ClauseCompiler compiler, Pools pools, string source)
    {
        Clause clause = Read(source);
        pools.Compile(compiler, clause);
        var terms = new List<WeakReference>();
        void Collect(Term t)
        {
            terms.Add(new WeakReference(t));
            if (t is CompoundTerm c)
                foreach (Term a in c.Args) Collect(a);
        }
        Collect(clause.Term);
        return terms;
    }

    // The compiler outlives the clauses, an engine's as long as the engine:
    // it holds no term of a clause once the next one is compiled.
    [Theory]
    [InlineData(Mix)]
    [InlineData(HeadImage)]
    [InlineData(BodyImage)]
    [InlineData(NoImage)]
    public void ACompiler_HoldsNoTermOfAClause_OnceItCompiledTheNext(string source)
    {
        var compiler = new ClauseCompiler();
        var pools = new Pools();
        List<WeakReference> terms = CompileOne(compiler, pools, source);
        Assert.True(terms.Count > 10);
        // The next one with no image pool: nothing of it plans an image, which
        // would empty what the last plan left.
        compiler.Compile(Read(Fact), pools.Strings, pools.Floats, pools.BigInts, null);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        foreach (WeakReference term in terms)
            Assert.True(term.Target is null, "the compiler holds " + term.Target + " of " + source);
        GC.KeepAlive(compiler);
    }

#if !NETFRAMEWORK   // the sizes are the .NET runtime's
    private static long Allocated(ClauseCompiler compiler, Pools pools, Clause clause)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        pools.Compile(compiler, clause);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    // The least of several measures: the runtime's count takes in, now and
    // then, the end of an allocation block it gave up, and never leaves out
    // anything.
    private static long Least(int times, Func<long> measure)
    {
        long least = long.MaxValue;
        for (int i = 0; i < times; i++) least = Math.Min(least, measure());
        return least;
    }

    // What is left is what the clause is: its code, its call sites, an
    // image's cells. Each bound is 24 bytes over that, the smallest object:
    // any of the compile's collections made anew for the clause passes it.
    [Theory]
    [InlineData(Fact, 192)]
    [InlineData(FactOfTerms, 344)]
    [InlineData(Chain, 264)]
    [InlineData(Rule, 464)]
    [InlineData(BodyImage, 648)]
    [InlineData(HeadImage, 1_624)]
    [InlineData(IfThenElse, 1_480)]
    [InlineData(NoImage, 456)]
    [InlineData(Nested, 208)]
    [InlineData(Preferred, 240)]
    [InlineData(Late, 288)]
    [InlineData(Tight, 928)]
    [InlineData(HeadOwn, 976)]
    [InlineData(Mix, 4_608)]
    public void CompilingAClause_AllocatesNoScratchOfItsOwn(string source, int bound)
    {
        Clause clause = ReadPinned(source);
        var compiler = new ClauseCompiler();
        var pools = new Pools();
        for (int i = 0; i < 50; i++) pools.Compile(compiler, clause);
        long each = Least(20, () => Allocated(compiler, pools, clause));
        Assert.True(each < bound, $"compiling {source} allocated {each} bytes, bound {bound}");
    }

    // The predicates of a module go through one clause compiler: a predicate
    // of one clause does not pay for a compiler's collections.
    [Fact]
    public void APredicateOfAModule_AllocatesNoCompilerOfItsOwn()
    {
        static List<Clause> Module(int predicates)
        {
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < predicates; i++) text.Append("p").Append(i).Append("(X, f(Y)) :- q(Y, X).\n");
            Shumway.Core.AtomTable.Intern("q", permanent: true);
            for (int i = 0; i < predicates; i++) Shumway.Core.AtomTable.Intern("p" + i, permanent: true);
            return new ClauseReader(text.ToString()).ReadAll().ToList();
        }
        static long Compiled(List<Clause> clauses)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            new ModuleCompiler().Compile(clauses);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        List<Clause> few = Module(100), many = Module(1100);
        for (int i = 0; i < 3; i++) { Compiled(few); Compiled(many); }
        long each = (Least(5, () => Compiled(many)) - Least(5, () => Compiled(few))) / 1000;
        Assert.True(each < 787, $"a predicate of one clause allocated {each} bytes, bound 787");
    }

    // A clause that grows every working collection past what a compiler
    // keeps: thousands of temporaries and of deferred terms in the head,
    // thousands of permanents and hundreds of goals in the body, an image of
    // thousands of cells, a CSE key of thousands of characters, code past
    // what an emitter keeps.
    private static string VeryLarge()
    {
        const int n = 6000;
        string longAtom = "'" + new string('a', 1500) + "'";
        var text = new System.Text.StringBuilder();
        text.Append("p(A, k(").Append(longAtom).Append("), kk(k(").Append(longAtom).Append(")), hw(f(T0)");
        for (int i = 1; i < 2 * n; i++) text.Append(", f(T").Append(i).Append(')');
        text.Append(")) :- g(A, w(f(V0)");
        for (int i = 1; i < n; i++) text.Append(", f(V").Append(i).Append(')');
        text.Append("))");
        for (int i = 0; i < 300; i++) text.Append(", g").Append(i).Append("(V").Append(i).Append(')');
        text.Append(", im([V0");
        for (int i = 1; i < n; i++) text.Append(", V").Append(i);
        text.Append("]).");
        return text.ToString();
    }

    // What a very large clause grew is not kept: emptying a set or a
    // dictionary costs the size it once grew to, at every clause after, and
    // an array kept is memory the compiler holds as long as it lives. The
    // clause after the large one makes its collections anew, which is what
    // it allocates over a clause's own; the one after that is as before.
    [Fact]
    public void AfterAVeryLargeClause_TheCompilerKeepsNoneOfWhatItGrew()
    {
        Clause small = ReadPinned(Mix), large = ReadPinned(VeryLarge());
        long anew = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            var compiler = new ClauseCompiler();
            var pools = new Pools();
            for (int i = 0; i < 50; i++) pools.Compile(compiler, small);
            long steady = Least(20, () => Allocated(compiler, pools, small));
            pools.Compile(compiler, large);
            anew = Math.Min(anew, Allocated(compiler, pools, small) - steady);
            Assert.Equal(steady, Least(20, () => Allocated(compiler, pools, small)));
        }
        Assert.Equal(11_952, anew);
    }
#endif
}
