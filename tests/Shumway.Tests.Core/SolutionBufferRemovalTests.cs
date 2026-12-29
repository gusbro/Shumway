using System.Linq;
using System.Numerics;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Core;

/// <summary>The solutions bagof/3 has given leave a large buffer: the ones
/// left are moved over them and read the same, and the memory goes back.</summary>
public sealed class SolutionBufferRemovalTests
{
    private static readonly int F = FunctorTable.Intern(AtomTable.Intern("f", permanent: true).Id, 7);

    // f(I, X, X, 1.5*I, "text I", 2^200+I, 1/(2^100+I)), one kind of cell each.
    private static Cell Term(Activation e, int i)
    {
        int text = e.MakePstr("text number " + i, TextKind.Chars), real = e.MakeFloat(1.5 * i);
        Cell big = e.MakeBigInt(BigInteger.Pow(2, 200) + i);
        Cell ratio = e.MakeRational(BigInteger.One, BigInteger.Pow(2, 100) + i);
        int free = e.AllocateHeapUnbound();
        int at = e.AllocateHeap(8);
        e.SetHeap(at, Cell.Functor(F));
        e.SetHeap(at + 1, Cell.Int(i));
        e.SetHeap(at + 2, Cell.Ref(free));
        e.SetHeap(at + 3, Cell.Ref(free));
        e.SetHeap(at + 4, Cell.Ref(real));
        e.SetHeap(at + 5, Cell.Ref(text));
        e.SetHeap(at + 6, big);
        e.SetHeap(at + 7, ratio);
        return Cell.Str(at);
    }

    private static void AssertIsTerm(Activation e, Cell c, int i)
    {
        Assert.Equal(Tag.Str, c.Tag);
        int at = c.AsHeapIndex, other = Term(e, i).AsHeapIndex;
        Assert.Equal(e.Deref(at + 2), e.Deref(at + 3));
        Assert.Equal(Tag.Ref, e.GetHeap(e.Deref(at + 2)).Tag);
        for (int k = 1; k <= 7; k++) Assert.True(e.Unify(at + k, other + k), $"solution {i}, argument {k}");
    }

    [Fact]
    public void SolutionsLeft_ReadTheSame_AndTheMemoryGoesBack()
    {
        const int n = 20_000;
        var e = new Activation { MemoryLimit = 1L << 30 };
        var buffer = new SolutionBuffer();
        e.PushSolutions(buffer);
        for (int i = 0; i < n; i++)
        {
            e.SetHeapTop(0);
            buffer.Add(e, Term(e, i));
        }
        // Groups of every tenth solution: what is given is scattered.
        var groups = Enumerable.Range(0, 10)
            .Select(g => Enumerable.Range(0, n).Where(i => i % 10 == g).ToArray()).ToArray();
        long full = buffer.ChargedBytes, last = full;
        int shrunk = 0;
        for (int g = 0; g < 10; g++)
        {
            e.SetHeapTop(0);
            foreach (int i in groups[g].Where((_, k) => k % 97 == 0)) AssertIsTerm(e, buffer.Emit(e, i), i);
            if (g == 9) break;
            buffer.Given(groups[g], groups.Skip(g + 1).SelectMany(x => x).ToArray());
            long held = buffer.ChargedBytes;
            Assert.True(held <= last, $"{held} after {last}");
            if (held < last) shrunk++;
            last = held;
        }
        Assert.InRange(shrunk, 1, 4);
        Assert.True(last < full / 4, $"{last} of {full} held at the end");
    }

    [Fact]
    public void ASmallBuffer_IsLeftAsItIs()
    {
        var e = new Activation { MemoryLimit = 1L << 30 };
        var buffer = new SolutionBuffer();
        e.PushSolutions(buffer);
        for (int i = 0; i < 1000; i++) buffer.Add(e, Term(e, i));
        long before = e.MemoryInUse;
        buffer.Given(Enumerable.Range(0, 999).ToArray(), new[] { 999 });
        Assert.Equal(before, e.MemoryInUse);
        AssertIsTerm(e, buffer.Emit(e, 999), 999);
    }
}
