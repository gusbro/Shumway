using System.Numerics;
using Shumway.Core;
using BinOp = Shumway.Builtins.ArithmeticEvaluator.BinOp;

namespace Shumway.Builtins;

/// <summary>The binary functions arity_compat reads another way than the
/// standard, and those it alone has (ADR-040). An operand of <c>//</c> and of
/// the bit functions may be a float, of which the integer part counts;
/// <c>mod</c> takes floats; <c>^</c> with a negative exponent gives a float; a
/// shift works on 32 bits and its count is taken modulo 32.</summary>
internal static class ArityFunctions
{
    public static bool TryBinOp(string name, out BinOp op)
    {
        switch (name)
        {
            case "//": op = BinOp.ArityIntDiv; return true;
            case "mod": op = BinOp.ArityRem; return true;
            case "^": op = BinOp.ArityPow; return true;
            case "/\\": op = BinOp.ArityAnd; return true;
            case "\\/": op = BinOp.ArityOr; return true;
            case "\\+/": op = BinOp.ArityXor; return true;
            case "<<": op = BinOp.ArityShl; return true;
            case ">>": op = BinOp.ArityShr; return true;
            case "round": op = BinOp.RoundTo; return true;
            case "and": op = BinOp.BothTrue; return true;
            case "or": op = BinOp.EitherTrue; return true;
            case "=:=": op = BinOp.IsEqual; return true;
            case "=\\=": op = BinOp.IsNotEqual; return true;
            case "<": op = BinOp.IsLess; return true;
            case ">": op = BinOp.IsGreater; return true;
            case "=<": op = BinOp.IsLessOrEqual; return true;
            case ">=": op = BinOp.IsGreaterOrEqual; return true;
            default: op = default; return false;
        }
    }

    public static Number Apply(BinOp op, Number a, Number b)
    {
        switch (op)
        {
            case BinOp.ArityIntDiv: return ArithmeticEvaluator.IntegerDivide(IntegerPart(a), IntegerPart(b));
            case BinOp.ArityRem: return Rem(a, b);
            case BinOp.ArityPow: return Pow(a, b);
            case BinOp.ArityAnd: return ArithmeticEvaluator.BitwiseAnd(IntegerPart(a), IntegerPart(b));
            case BinOp.ArityOr: return ArithmeticEvaluator.BitwiseOr(IntegerPart(a), IntegerPart(b));
            case BinOp.ArityXor: return ArithmeticEvaluator.BitwiseXor(IntegerPart(a), IntegerPart(b));
            case BinOp.ArityShl:
            case BinOp.ArityShr: return Shift(IntegerPart(a), IntegerPart(b), left: op == BinOp.ArityShl);
            case BinOp.RoundTo: return Round(a, b);
            case BinOp.BothTrue: return Truth(!IsZero(a) && !IsZero(b));
            case BinOp.EitherTrue: return Truth(!IsZero(a) || !IsZero(b));
            case BinOp.IsEqual: return Truth(Number.Compare(a, b) == 0);
            case BinOp.IsNotEqual: return Truth(Number.Compare(a, b) != 0);
            // As functions the four that order compare the operands the other
            // way round in the dialect: X is (1 < 2) gives 0.
            case BinOp.IsLess: return Truth(Number.Compare(b, a) < 0);
            case BinOp.IsGreater: return Truth(Number.Compare(b, a) > 0);
            case BinOp.IsLessOrEqual: return Truth(Number.Compare(b, a) <= 0);
            default: return Truth(Number.Compare(b, a) >= 0);
        }
    }

    private static Number Truth(bool value) => new(value ? 1L : 0L);

    private static bool IsZero(Number a) => Number.Compare(a, new Number(0L)) == 0;

    private static Number IntegerPart(Number a)
    {
        if (!a.IsFloat) return a;
        double d = Math.Truncate(a.FloatValue);
        if (!(d >= int.MinValue && d <= int.MaxValue)) throw ArithmeticEvaluator.IntTypeError(a);
        return new Number((long)d);
    }

    private static Number Rem(Number a, Number b)
    {
        if (!a.IsFloat && !b.IsFloat) return ArithmeticEvaluator.Remainder(a, b);
        double divisor = b.AsDouble();
        if (divisor == 0) throw ArithmeticEvaluator.EvalError("zero_divisor");
        return new Number(a.AsDouble() % divisor);
    }

    private static Number Pow(Number a, Number b)
    {
        int exponent = Number.Compare(b, new Number(0L));
        if (exponent <= 0 && IsZero(a)) throw ArithmeticEvaluator.EvalError("undefined");
        return exponent < 0
            ? ArithmeticEvaluator.PowFloatChecked(a, b)
            : ArithmeticEvaluator.Power(a, b);
    }

    private static Number Shift(Number a, Number b, bool left)
    {
        if (a.IsInt && b.IsInt && a.IntValue is >= int.MinValue and <= int.MaxValue)
        {
            int value = (int)a.IntValue, count = (int)(b.IntValue & 31);
            return new Number((long)(left ? value << count : value >> count));
        }
        return left ? ArithmeticEvaluator.ShiftLeft(a, b) : ArithmeticEvaluator.ShiftRight(a, b);
    }

    // round(X, N): X with N decimals, to tens and hundreds for a negative N.
    private static Number Round(Number a, Number b)
    {
        if (!b.IsInt) throw ArithmeticEvaluator.IntTypeError(b);
        long places = b.IntValue;
        if (!a.IsFloat && places >= 0 || places > FloatDecimals.MostPlaces) return a;
        double value = a.AsDouble();
        if (!double.IsFinite(value)) return a;
        if (places < -FloatDecimals.MostPlaces) return new Number(0L);
        return new Number(FloatDecimals.RoundTo(value, (int)places));
    }
}
