using System;
using System.Globalization;
using System.Numerics;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Core;

/// <summary>The decimal text of a big integer against the platform's own:
/// around the sizes where the conversion halves the number, at the powers of
/// ten that are its pieces, with runs of zeros inside, and negative.</summary>
public class BigIntegerTextTests
{
    private static void Same(BigInteger v)
    {
        Assert.Equal(v.ToString(CultureInfo.InvariantCulture), BigIntegerText.ToDecimal(v));
        Assert.Equal((-v).ToString(CultureInfo.InvariantCulture), BigIntegerText.ToDecimal(-v));
    }

    [Fact]
    public void SmallValues()
    {
        Same(BigInteger.Zero);
        Same(BigInteger.One);
        Same(long.MaxValue);
        Same(BigInteger.Pow(2, 200));
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(2047)]
    [InlineData(2048)]
    [InlineData(2049)]
    [InlineData(4096)]
    [InlineData(8192)]
    [InlineData(10000)]
    [InlineData(20481)]
    public void AroundAPowerOfTen(int digits)
    {
        BigInteger p = BigInteger.Pow(10, digits);
        Same(p);
        Same(p - 1);
        Same(p + 1);
        Same(7 * p + 3);
        Same(p * BigInteger.Pow(10, 1024) + 5);
        Same(BigInteger.Pow(3, digits) * p + BigInteger.Pow(7, 40));
    }

    [Fact]
    public void RandomValuesOfManySizes()
    {
        var random = new Random(20261231);
        foreach (int bytes in new[] { 800, 851, 900, 1700, 1702, 3500, 9000 })
            for (int round = 0; round < 6; round++)
            {
                byte[] raw = new byte[bytes + 1];
                random.NextBytes(raw);
                raw[bytes] = 0;
                Same(new BigInteger(raw));
            }
    }

#if !NETFRAMEWORK
    // A shift gives integers of this size and more. Not on .NET Framework,
    // where the conversion is the platform's own and takes a minute for this.
    [Fact]
    public void APowerOfTwoOfAMillionBits()
    {
        BigInteger v = BigInteger.Pow(2, 1 << 20);
        string text = BigIntegerText.ToDecimal(v);
        Assert.Equal(315653, text.Length);
        Assert.Equal(v, BigInteger.Parse(text, CultureInfo.InvariantCulture));
    }
#endif
}
