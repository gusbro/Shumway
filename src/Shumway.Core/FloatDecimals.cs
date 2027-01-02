using System.Globalization;
using System.Numerics;

namespace Shumway.Core;

/// <summary>A float in decimal digits, rounded from its exact binary value, a
/// half to the even digit: what the C library prints for <c>%.Nf</c> and
/// <c>%.Ng</c>. The platform's own formats round a half away from zero, and
/// not the same way on every runtime.</summary>
public static class FloatDecimals
{
    /// <summary>No double has more decimals than these.</summary>
    public const int MostPlaces = 1074;

    /// <summary>The integer nearest to <paramref name="value"/> times ten to the
    /// <paramref name="places"/>.</summary>
    public static BigInteger Scaled(double value, int places)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        int exponent = (int)((bits >> 52) & 0x7FF);
        long mantissa = bits & 0xFFFFFFFFFFFFFL;
        if (exponent == 0) exponent++;
        else mantissa |= 0x10000000000000L;
        exponent -= 1075;
        BigInteger num = mantissa, den = BigInteger.One;
        if (places >= 0) num *= BigInteger.Pow(10, places);
        else den = BigInteger.Pow(10, -places);
        if (exponent >= 0) num <<= exponent;
        else den <<= -exponent;
        BigInteger q = BigInteger.DivRem(num, den, out BigInteger r);
        int half = (r << 1).CompareTo(den);
        if (half > 0 || half == 0 && !q.IsEven) q += 1;
        return bits < 0 ? -q : q;
    }

    /// <summary><paramref name="value"/> with <paramref name="places"/>
    /// decimals.</summary>
    public static double RoundTo(double value, int places)
        => double.Parse(Scaled(value, places).ToString(CultureInfo.InvariantCulture)
            + "E" + (-places).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
