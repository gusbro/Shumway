using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Shumway.Core;

/// <summary>A big integer in decimal. The platform's own conversion takes
/// time that grows with the square of the number of digits, which is seconds
/// for a number of a few hundred thousand of them. This one halves the number
/// by powers of ten: its cost is that of the platform's division.</summary>
public static class BigIntegerText
{
#if NETFRAMEWORK
    // .NET Framework divides in quadratic time too: halving costs twice its
    // own conversion there.
    public static string ToDecimal(BigInteger value) => value.ToString(CultureInfo.InvariantCulture);
#else
    // Digits of the pieces the platform converts.
    private const int Chunk = 1024;

    private static readonly BigInteger TenToChunk = BigInteger.Pow(10, Chunk);

    // Below this the platform's conversion is the faster one.
    private static readonly BigInteger Small = TenToChunk * TenToChunk;

    public static string ToDecimal(BigInteger value)
    {
        bool negative = value.Sign < 0;
        BigInteger n = negative ? -value : value;
        if (n < Small) return value.ToString(CultureInfo.InvariantCulture);
        // powers[i] is 10^(Chunk * 2^i); the last one squared is above n.
        var powers = new List<BigInteger> { TenToChunk };
        while (true)
        {
            BigInteger next = powers[powers.Count - 1] * powers[powers.Count - 1];
            if (next > n) break;
            powers.Add(next);
        }
        var text = new StringBuilder();
        if (negative) text.Append('-');
        Append(text, n, powers, powers.Count - 1, pad: false);
        return text.ToString();
    }

    // n is below powers[level] squared. Its high and low halves by
    // powers[level] are each below it, so the depth is the number of powers:
    // some thirty for the largest integer the engine holds.
    private static void Append(StringBuilder text, BigInteger n, List<BigInteger> powers, int level, bool pad)
    {
        if (level < 0)
        {
            string digits = n.ToString(CultureInfo.InvariantCulture);
            if (pad) text.Append('0', Chunk - digits.Length);
            text.Append(digits);
            return;
        }
        BigInteger high = BigInteger.DivRem(n, powers[level], out BigInteger low);
        if (!pad && high.IsZero)
        {
            Append(text, low, powers, level - 1, pad: false);
            return;
        }
        Append(text, high, powers, level - 1, pad);
        Append(text, low, powers, level - 1, pad: true);
    }
#endif
}
