namespace Shumway.Compiler.NativeC;

/// <summary>The scalar types of C a <c>:- c</c> prototype may name, by what
/// they are and not by how they are spelled: <c>unsigned long int</c> and
/// <c>unsigned long</c> are one. How wide <see cref="Long"/>,
/// <see cref="ULong"/> and the size types are is the platform's, decided where
/// the call is made.</summary>
public enum CScalar
{
    None,
    Char, UChar,
    Short, UShort,
    Int, UInt,
    Long, ULong,
    Int64, UInt64,
    Size, SignedSize,
    Float, Double,
}

public static class CScalars
{
    /// <summary>The scalar <paramref name="name"/> names (a type's name with
    /// its typedefs resolved), or <see cref="CScalar.None"/>.</summary>
    public static CScalar Of(string name)
    {
        switch (name)
        {
            case "uchar" or "uint8_t": return CScalar.UChar;
            case "schar" or "int8_t": return CScalar.Char;
            case "int16_t": return CScalar.Short;
            case "uint16_t": return CScalar.UShort;
            case "int32_t": return CScalar.Int;
            case "uint32_t": return CScalar.UInt;
            case "int64_t" or "int64" or "__int64": return CScalar.Int64;
            case "uint64_t": return CScalar.UInt64;
            case "size_t" or "uintptr_t": return CScalar.Size;
            case "ssize_t" or "ptrdiff_t" or "intptr_t": return CScalar.SignedSize;
        }
        // The keywords, in any order: `unsigned long int`, `long unsigned`.
        bool unsigned = false, isChar = false, isShort = false, isInt = false, isFloat = false, isDouble = false;
        int longs = 0, start = 0;
        while (start < name.Length)
        {
            int end = name.IndexOf(' ', start);
            if (end < 0) end = name.Length;
            switch (name.AsSpan(start, end - start))
            {
                case "unsigned": unsigned = true; break;
                case "signed": break;
                case "char": isChar = true; break;
                case "short": isShort = true; break;
                case "int": isInt = true; break;
                case "long": longs++; break;
                case "float": isFloat = true; break;
                case "double": isDouble = true; break;
                case "__int64": longs = 2; break;
                default: return CScalar.None;
            }
            start = end + 1;
        }
        if (isFloat) return CScalar.Float;
        if (isDouble) return CScalar.Double;
        if (isChar) return unsigned ? CScalar.UChar : CScalar.Char;
        if (isShort) return unsigned ? CScalar.UShort : CScalar.Short;
        if (longs >= 2) return unsigned ? CScalar.UInt64 : CScalar.Int64;
        if (longs == 1) return unsigned ? CScalar.ULong : CScalar.Long;
        if (isInt || unsigned || name == "signed") return unsigned ? CScalar.UInt : CScalar.Int;
        return CScalar.None;
    }

    /// <summary>True for the character types, whose pointer is text.</summary>
    public static bool IsCharacter(string name) => Of(name) is CScalar.Char or CScalar.UChar;
}
