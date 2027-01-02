using System.Globalization;
using System.Numerics;
using System.Text;
using Shumway.Builtins;
using Shumway.Core;

namespace Shumway.Embedding;

// Numbers and their text as Arity relates them (ADR-040, Arity amendment):
// int_text/2 and float_text/3 of library(arity_compat), and name/2 under the
// mode. None of them raises: an argument they cannot take fails the call.
public static partial class MetaBuiltins
{
    // The most decimals or digits a format may ask for.
    private const int ArityFormatLimit = 15;

    internal static void RegisterArityText()
    {
        BuiltinsRegistry.Register("$arity_int_text", 2, ArityIntText);
        BuiltinsRegistry.Register("$arity_float_text", 3, ArityFloatText);
    }

    /// <summary>A number of one of these predicates: an integer, or a float
    /// that is no whole number of 32 bits. Arity keeps such a whole number as
    /// an integer, so it is taken as one here.</summary>
    private readonly struct ArityNumber
    {
        public readonly bool IsFloat;
        public readonly double Float;
        public readonly BigInteger Integer;

        public ArityNumber(BigInteger integer) { IsFloat = false; Float = 0; Integer = integer; }

        public ArityNumber(double value)
        {
            if (value >= int.MinValue && value <= int.MaxValue && value == Math.Truncate(value))
            {
                IsFloat = false; Float = 0; Integer = new BigInteger(value);
            }
            else
            {
                IsFloat = true; Float = value; Integer = BigInteger.Zero;
            }
        }

        public bool SameValue(in ArityNumber other)
            => IsFloat || other.IsFloat
                ? (IsFloat ? Float : (double)Integer) == (other.IsFloat ? other.Float : (double)other.Integer)
                : Integer == other.Integer;
    }

    private static bool TryArityNumber(Activation engine, Cell cell, out ArityNumber number)
    {
        switch (cell.Tag)
        {
            case Tag.Int: number = new ArityNumber(new BigInteger(cell.AsInt)); return true;
            case Tag.BigInt: number = new ArityNumber(engine.AsBigInt(cell)); return true;
            case Tag.Float:
                number = new ArityNumber(Cell.DecodeFloat(cell, engine.GetHeap(cell.FloatPairedIndex)));
                return true;
            default: number = default; return false;
        }
    }

    private static bool UnifyArityNumber(Activation engine, int register, in ArityNumber number)
        => number.IsFloat
            ? engine.UnifyRegisterWithHeapAt(register, engine.MakeFloat(number.Float))
            : engine.UnifyRegisterWithCell(register, engine.MakeBigInt(number.Integer));

    private static bool UnifyTextAtom(Activation engine, int register, string text)
        => engine.UnifyRegisterWithCell(register, Cell.Atom(AtomTable.Intern(text, permanent: false).Id));

    // Unifies the register with the number, or compares the number it holds
    // with it by value: `12` is the number of `012`.
    private static bool GiveOrCompare(Activation engine, int register, in ArityNumber value)
    {
        Cell held = ResolveLocal(engine, engine.GetRegister(register));
        if (held.Tag is Tag.Ref or Tag.AttVar) return UnifyArityNumber(engine, register, value);
        return TryArityNumber(engine, held, out ArityNumber given) && given.SameValue(value);
    }

    /// <summary><c>'$arity_int_text'(?Number, ?Text)</c>, for int_text/2. With
    /// Text an atom, Number is the integer it reads as. Otherwise Text is the
    /// decimal form of the integer Number.</summary>
    public static bool ArityIntText(Activation engine)
    {
        Cell text = ResolveLocal(engine, engine.GetRegister(1));
        if (text.Tag == Tag.Atom)
            return TryReadArityInteger(AtomTable.GetById(text.AsAtomId)?.Name ?? "", out BigInteger read)
                && GiveOrCompare(engine, 0, new ArityNumber(read));
        if (text.Tag is not (Tag.Ref or Tag.AttVar)) return false;
        Cell number = ResolveLocal(engine, engine.GetRegister(0));
        return TryArityNumber(engine, number, out ArityNumber n) && !n.IsFloat
            && UnifyTextAtom(engine, 1, n.Integer.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary><c>'$arity_float_text'(?Number, ?Text, ?Format)</c>, for
    /// float_text/3. With Text an atom, Number is the number it reads as and
    /// Format is not looked at. Otherwise Text is Number written as Format
    /// says: <c>general</c>, <c>fixed(Decimals)</c> or
    /// <c>scientific(Digits)</c>.</summary>
    public static bool ArityFloatText(Activation engine)
    {
        Cell text = ResolveLocal(engine, engine.GetRegister(1));
        if (text.Tag == Tag.Atom)
        {
            if (!TryReadArityFloat(AtomTable.GetById(text.AsAtomId)?.Name ?? "", out ArityNumber read, out bool tooLarge))
                return false;
            // A number too large to hold is what arithmetic answers for one.
            if (tooLarge)
                return engine.UnifyRegisterWithCell(0, Cell.Atom(AtomTable.Intern("err", permanent: true).Id));
            return GiveOrCompare(engine, 0, read);
        }
        if (text.Tag is not (Tag.Ref or Tag.AttVar)) return false;
        Cell number = ResolveLocal(engine, engine.GetRegister(0));
        if (!TryArityNumber(engine, number, out ArityNumber n)) return false;
        string? written = WriteArityNumber(engine, n, ResolveLocal(engine, engine.GetRegister(2)));
        return written is not null && UnifyTextAtom(engine, 1, written);
    }

    private static string? WriteArityNumber(Activation engine, in ArityNumber n, Cell format)
    {
        if (format.Tag == Tag.Atom)
        {
            if (AtomTable.GetById(format.AsAtomId)?.Name != "general") return null;
            return n.IsFloat ? Number.FormatArityFloat(n.Float) : Number.FormatArityFloat((double)n.Integer);
        }
        if (format.Tag != Tag.Str) return null;
        int at = format.AsHeapIndex;
        var (nameId, arity) = FunctorTable.Lookup(engine.GetHeap(at).AsFunctorId);
        if (arity != 1) return null;
        if (!TryArityNumber(engine, ResolveLocal(engine, engine.GetHeap(at + 1)), out ArityNumber count)
            || count.IsFloat || count.Integer < 0 || count.Integer > ArityFormatLimit)
            return null;
        int places = (int)count.Integer;
        return AtomTable.GetById(nameId)?.Name switch
        {
            "fixed" => FixedText(n, places),
            "scientific" => ScientificText(n, places),
            _ => null,
        };
    }

    // The value with that many decimals, a half to the even digit.
    private static string FixedText(in ArityNumber n, int places)
    {
        bool negative = n.IsFloat ? n.Float < 0 : n.Integer.Sign < 0;
        string digits = n.IsFloat
            ? FloatDecimals.Scaled(Math.Abs(n.Float), places).ToString(CultureInfo.InvariantCulture)
            : BigInteger.Abs(n.Integer).ToString(CultureInfo.InvariantCulture) + new string('0', places);
        if (digits.Length <= places) digits = new string('0', places + 1 - digits.Length) + digits;
        var sb = new StringBuilder(digits.Length + 2);
        if (negative) sb.Append('-');
        sb.Append(digits, 0, digits.Length - places);
        if (places > 0) sb.Append('.').Append(digits, digits.Length - places, places);
        return sb.ToString();
    }

    // One digit, a point, the rest of the digits and the power of ten. A float
    // has as many digits as asked for, and one more when rounding carries; an
    // integer has its own, and no more than asked for. With none asked for the
    // first digit stands alone, not rounded.
    private static string ScientificText(in ArityNumber n, int count)
    {
        bool negative = n.IsFloat ? n.Float < 0 : n.Integer.Sign < 0;
        string digits;
        int power;
        if (n.IsFloat)
        {
            double value = Math.Abs(n.Float);
            digits = Number.ShortestDigits(value, out power);
            if (count > 0)
            {
                digits = FloatDecimals.Scaled(value, count - 1 - power).ToString(CultureInfo.InvariantCulture);
                if (digits.Length > count) power++;
            }
        }
        else
        {
            digits = BigInteger.Abs(n.Integer).ToString(CultureInfo.InvariantCulture);
            power = digits.Length - 1;
            if (count > 0 && digits.Length > count)
            {
                BigInteger unit = BigInteger.Pow(10, digits.Length - count);
                BigInteger q = BigInteger.DivRem(BigInteger.Abs(n.Integer), unit, out BigInteger r);
                int half = (r << 1).CompareTo(unit);
                if (half > 0 || half == 0 && !q.IsEven) q += 1;
                digits = q.ToString(CultureInfo.InvariantCulture);
                if (digits.Length > count) power++;
            }
        }
        var sb = new StringBuilder(digits.Length + 8);
        if (negative) sb.Append('-');
        sb.Append(digits[0]);
        if (count > 0) sb.Append('.').Append(digits, 1, digits.Length - 1);
        return sb.Append('E').Append(power.ToString(CultureInfo.InvariantCulture)).ToString();
    }

    private static bool IsArityLayout(char c) => c <= ' ';

    /// <summary>An integer as int_text/2 and name/2 read it: digits, a minus
    /// sign before them, and layout anywhere but among the digits.</summary>
    private static bool TryReadArityInteger(string text, out BigInteger value)
    {
        value = BigInteger.Zero;
        int i = 0, end = text.Length;
        while (i < end && IsArityLayout(text[i])) i++;
        bool negative = i < end && text[i] == '-';
        if (negative) i++;
        while (i < end && IsArityLayout(text[i])) i++;
        int first = i;
        while (i < end && text[i] is >= '0' and <= '9') i++;
        if (i == first) return false;
        int last = i;
        while (i < end && IsArityLayout(text[i])) i++;
        if (i < end) return false;
        value = BigInteger.Parse(text.Substring(first, last - first), NumberStyles.None, CultureInfo.InvariantCulture);
        if (negative) value = -value;
        return true;
    }

    /// <summary>A number as float_text/3 reads it, from the first character of
    /// the text: a minus sign, digits with or without a point, an exponent; or
    /// <c>0x</c> and hexadecimal digits. What follows the number is not read,
    /// unless it is a letter, a digit or an underscore: then the text is no
    /// number.</summary>
    private static bool TryReadArityFloat(string text, out ArityNumber value, out bool tooLarge)
    {
        value = default;
        tooLarge = false;
        int i = 0, end = text.Length;
        bool negative = i < end && text[i] == '-';
        if (negative) i++;
        int start = i;
        if (i + 2 < end && text[i] == '0' && text[i + 1] is 'x' or 'X' && Uri.IsHexDigit(text[i + 2]))
        {
            i += 2;
            int hexStart = i;
            while (i < end && Uri.IsHexDigit(text[i])) i++;
            if (i < end && IsNameCharacter(text[i])) return false;
            BigInteger hex = BigInteger.Parse("0" + text.Substring(hexStart, i - hexStart),
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            value = new ArityNumber(negative ? -hex : hex);
            return true;
        }
        int digits = 0;
        while (i < end && text[i] is >= '0' and <= '9') { i++; digits++; }
        bool whole = true;
        if (i < end && text[i] == '.')
        {
            int afterPoint = i + 1, fraction = 0;
            while (afterPoint < end && text[afterPoint] is >= '0' and <= '9') { afterPoint++; fraction++; }
            // A point with no digit on either side belongs to what follows.
            if (digits + fraction > 0)
            {
                digits += fraction;
                i = afterPoint;
                whole = false;
            }
        }
        if (digits == 0) return false;
        if (i < end && text[i] is 'e' or 'E')
        {
            int j = i + 1;
            if (j < end && text[j] is '+' or '-') j++;
            int exponentStart = j;
            while (j < end && text[j] is >= '0' and <= '9') j++;
            if (j > exponentStart) { i = j; whole = false; }
        }
        if (i < end && IsNameCharacter(text[i])) return false;
        string number = text.Substring(start, i - start);
        if (whole)
        {
            BigInteger integer = BigInteger.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture);
            value = new ArityNumber(negative ? -integer : integer);
            return true;
        }
        if (number[0] == '.') number = "0" + number;
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            || double.IsInfinity(parsed))
        {
            tooLarge = true;
            return true;
        }
        value = new ArityNumber(negative ? -parsed : parsed);
        return true;
    }

    private static bool IsNameCharacter(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>name/2 under arity_compat: a number is an integer, and a text
    /// is one when int_text/2 reads it as one; any other text is an atom.</summary>
    private static bool ArityName(Activation engine)
    {
        Cell first = ResolveLocal(engine, engine.GetRegister(0));
        if (first.Tag == Tag.Atom)
            return UnifyCodesList(engine, regOut: 1, AtomTable.GetById(first.AsAtomId)?.Name ?? "");
        string? codes = TryReadCodeList(engine, engine.GetRegister(1));
        if (first.Tag is Tag.Ref or Tag.AttVar)
        {
            if (codes is null) return false;
            return TryReadArityInteger(codes, out BigInteger read)
                ? engine.UnifyRegisterWithCell(0, engine.MakeBigInt(read))
                : UnifyTextAtom(engine, 0, codes);
        }
        if (!TryArityNumber(engine, first, out ArityNumber n) || n.IsFloat) return false;
        if (codes is not null && TryReadArityInteger(codes, out BigInteger given)) return given == n.Integer;
        return UnifyCodesList(engine, regOut: 1, n.Integer.ToString(CultureInfo.InvariantCulture));
    }

    // The text of a closed list of character codes; null for anything else.
    private static string? TryReadCodeList(Activation engine, Cell list)
    {
        var sb = new StringBuilder();
        Cell cur = engine.NormalizeListCell(ResolveLocal(engine, list));
        while (engine.TryUnconsListLike(cur, out Cell rawHead, out Cell tail))
        {
            Cell head = ResolveLocal(engine, rawHead);
            if (head.Tag != Tag.Int || !Utf16Text.IsScalarValue(head.AsInt)) return null;
            Utf16Text.AppendCodePoint(sb, (int)head.AsInt);
            cur = engine.NormalizeListCell(ResolveLocal(engine, tail));
        }
        return cur.Tag == Tag.Atom && cur.AsAtomId == AtomTable.EmptyListId ? sb.ToString() : null;
    }
}
