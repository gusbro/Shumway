using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>labeling([bisect], Vs)</c> halves a domain at the floor of its
/// middle, on both sides of zero.</summary>
public class FdBisectTests
{
    [Theory]
    [InlineData("X in -1..0", "[-1,0]")]
    [InlineData("X in -5..0", "[-5,-4,-3,-2,-1,0]")]
    [InlineData("X in -4.. -1", "[-4,-3,-2,-1]")]
    [InlineData("X in -3..4", "[-3,-2,-1,0,1,2,3,4]")]
    [InlineData("X in -3..3, X #\\= 0", "[-3,-2,-1,1,2,3]")]
    public void EveryValue_IsTriedOnce(string domain, string values)
    {
        var e = new PrologEngine();
        e.ConsultString(":- use_module(library(clpfd)).\n");
        // A split that does not shrink never ends.
        Assert.True(e.Query($"time_out(findall(X, ({domain}, labeling([bisect], [X])), L), 20000, success), L == {values}.").Success);
        Assert.True(e.Query($"time_out(findall(X, ({domain}, labeling([bisect,down], [X])), L0), 20000, success), msort(L0, L), L == {values}.").Success);
    }
}
