namespace Shumway.Core;

/// <summary>Integer arithmetic of an embedded native block (ADR-022) that C
/// leaves undefined, the same in every form the block runs in.</summary>
public static class NativeBlockArith
{
    // A zero divisor is the error of (//)/2. The smallest integer by -1
    // wraps, as the block's other operations do.
    public static long Quotient(long a, long b)
        => b == 0 ? throw ZeroDivisor(-1) : b == -1 ? unchecked(-a) : a / b;

    /// <summary><see cref="Quotient"/> from compiled code, whose error says
    /// where the block is called from (<paramref name="site"/>,
    /// <see cref="Activation.EncodeBuiltinSite"/>; -1 for none).</summary>
    public static long QuotientAt(long a, long b, int site)
        => b == 0 ? throw ZeroDivisor(site) : b == -1 ? unchecked(-a) : a / b;

    private static PrologRuntimeException ZeroDivisor(int site)
        => new("evaluation_error", "zero_divisor") { BuiltinSite = site };
}
