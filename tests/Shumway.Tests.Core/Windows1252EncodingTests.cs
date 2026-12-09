using System.Text;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Core;

/// <summary>The engine's own windows-1252 against the platform's code page:
/// every byte reads as the same character, and every character it holds is
/// written as the byte it was read from.</summary>
public sealed class Windows1252EncodingTests
{
    private static Encoding Platform()
    {
#if !NETFRAMEWORK
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
        return Encoding.GetEncoding(1252);
    }

    [Fact]
    public void EveryByte_ReadsAsThePlatformsCodePageReadsIt()
    {
        Encoding platform = Platform();
        var differ = new List<int>();
        for (int b = 0; b < 256; b++)
        {
            byte[] one = { (byte)b };
            string expected = platform.GetString(one);
            if (Windows1252Encoding.Instance.GetString(one) != expected
                || Windows1252Encoding.CharOf((byte)b) != expected[0])
                differ.Add(b);
        }
        Assert.Empty(differ);
        // The range that is not ISO-8859-1's: the euro sign and a quote.
        Assert.Equal((char)0x20AC, Windows1252Encoding.CharOf(0x80));
        Assert.Equal((char)0x201C, Windows1252Encoding.CharOf(0x93));
    }

    [Fact]
    public void ACharacter_IsWrittenAsTheByteItWasReadFrom_OrHasNone()
    {
        var byteOf = new Dictionary<char, int>();
        for (int b = 0; b < 256; b++) byteOf[Windows1252Encoding.CharOf((byte)b)] = b;
        Assert.Equal(256, byteOf.Count);

        var differ = new List<int>();
        for (int c = 0; c <= char.MaxValue; c++)
        {
            int expected = byteOf.TryGetValue((char)c, out int b) ? b : -1;
            if (Windows1252Encoding.ByteOf((char)c) != expected) differ.Add(c);
        }
        Assert.Empty(differ);
        // The control character of the euro sign's number is not the euro sign.
        Assert.Equal(-1, Windows1252Encoding.ByteOf('\u0080'));

        char[] text = { 'A', (char)0x20AC, (char)0x00E9, (char)0x201D };
        Assert.Equal(new byte[] { 0x41, 0x80, 0xE9, 0x94 }, Windows1252Encoding.Instance.GetBytes(text));
        // Outside a stream, which refuses it, a character it does not hold
        // goes out as a question mark.
        Assert.Equal(new byte[] { 0x3F, 0x41 }, Windows1252Encoding.Instance.GetBytes(new[] { (char)0x3042, 'A' }));
    }

    [Fact]
    public void TheEncoding_IsKnownByTheEnginesName()
    {
        Assert.Equal("windows-1252", Windows1252Encoding.Instance.WebName);
        Assert.Equal("cp1252", TextEncodings.NameOf(Windows1252Encoding.Instance));
        Assert.Equal("cp1252", TextEncodings.NameOf(Platform()));
        Assert.Same(Windows1252Encoding.Instance, TextEncodings.ByName("cp1252"));
    }
}
