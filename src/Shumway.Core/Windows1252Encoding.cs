using System.Text;

namespace Shumway.Core;

/// <summary>windows-1252: ISO-8859-1 with the bytes 0x80 to 0x9F given to
/// printable characters (the euro sign, the typographic quotes). The engine's
/// own table: the code pages of .NET come from a provider a browser build
/// does not carry. The five bytes of that range Windows leaves unassigned
/// read as the control character of their number, as Windows has them, so
/// every byte reads and writes back as itself.</summary>
public sealed class Windows1252Encoding : Encoding
{
    public static Windows1252Encoding Instance { get; } = new();

    // What the bytes 0x80 to 0x9F read as.
    private static readonly char[] High =
    {
        (char)0x20AC, (char)0x0081, (char)0x201A, (char)0x0192, (char)0x201E, (char)0x2026, (char)0x2020, (char)0x2021,
        (char)0x02C6, (char)0x2030, (char)0x0160, (char)0x2039, (char)0x0152, (char)0x008D, (char)0x017D, (char)0x008F,
        (char)0x0090, (char)0x2018, (char)0x2019, (char)0x201C, (char)0x201D, (char)0x2022, (char)0x2013, (char)0x2014,
        (char)0x02DC, (char)0x2122, (char)0x0161, (char)0x203A, (char)0x0153, (char)0x009D, (char)0x017E, (char)0x0178,
    };

    public override int CodePage => 1252;

    public override string WebName => "windows-1252";

    /// <summary>The character a byte reads as.</summary>
    public static char CharOf(byte b) => b is >= 0x80 and < 0xA0 ? High[b - 0x80] : (char)b;

    /// <summary>The byte a character is written as, or -1 for a character
    /// the encoding does not hold.</summary>
    public static int ByteOf(char c)
    {
        if (c < 0x80 || (c >= 0xA0 && c <= 0xFF)) return c;
        for (int i = 0; i < High.Length; i++)
            if (High[i] == c) return 0x80 + i;
        return -1;
    }

    public override int GetByteCount(char[] chars, int index, int count) => count;

    // A character the encoding does not hold goes out as a question mark: a
    // stream's writer refuses it before it gets here.
    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
    {
        for (int i = 0; i < charCount; i++)
        {
            int b = ByteOf(chars[charIndex + i]);
            bytes[byteIndex + i] = (byte)(b < 0 ? '?' : b);
        }
        return charCount;
    }

    public override int GetCharCount(byte[] bytes, int index, int count) => count;

    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
    {
        for (int i = 0; i < byteCount; i++) chars[charIndex + i] = CharOf(bytes[byteIndex + i]);
        return byteCount;
    }

    public override int GetMaxByteCount(int charCount) => charCount;

    public override int GetMaxCharCount(int byteCount) => byteCount;
}
