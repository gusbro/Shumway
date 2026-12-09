using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>windows-1252</c> as a text encoding: ISO-8859-1 with the bytes
/// 0x80 to 0x9F given to printable characters. A stream, the <c>encoding</c>
/// flag, a source's <c>:- encoding/1</c> and the compiler's option take it.</summary>
public sealed class Windows1252StreamTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_cp1252_" + Guid.NewGuid().ToString("N"));

    public Windows1252StreamTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string P(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private static void Holds(PrologEngine e, string goal) => Assert.True(e.Query(goal).Success, goal);

    // The euro sign, a typographic quote, e acute and A.
    private const string Codes = "[8364, 8220, 233, 65]";
    private static readonly byte[] Bytes = { 0x80, 0x93, 0xE9, 0x41 };

    [Theory]
    [InlineData("'windows-1252'")]
    [InlineData("cp1252")]
    public void WhatIsWritten_IsTheBytesOfTheCodePage(string name)
    {
        Holds(new PrologEngine(), $@"open('{P("out.txt")}', write, S, [encoding({name})]),
                                     atom_codes(A, {Codes}), write(S, A), close(S).");
        Assert.Equal(Bytes, File.ReadAllBytes(Path.Combine(_dir, "out.txt")));
    }

    [Theory]
    [InlineData("'windows-1252'")]
    [InlineData("cp1252")]
    public void WhatIsRead_IsTheCharactersOfTheCodePage(string name)
    {
        // The last byte is one Windows leaves unassigned: it reads as the
        // control character of its number.
        File.WriteAllBytes(Path.Combine(_dir, "in.txt"), new byte[] { 0x80, 0x93, 0xE9, 0x41, 0x81 });
        Holds(new PrologEngine(), $@"open('{P("in.txt")}', read, S, [encoding({name})]),
                                     get_code(S, A), get_code(S, B), get_code(S, C), get_code(S, D), get_code(S, E),
                                     get_code(S, End), close(S),
                                     [A, B, C, D, E, End] == [8364, 8220, 233, 65, 129, -1].");
    }

    // 12354 is a hiragana; 128 is the control character whose number is the
    // euro sign's byte.
    [Theory]
    [InlineData(12354)]
    [InlineData(128)]
    [InlineData(256)]
    public void ACharacterTheEncodingDoesNotHold_IsARepresentationError(int code)
    {
        var e = new PrologEngine();
        Holds(e, $@"open('{P("out.txt")}', write, S, [encoding('windows-1252')]),
                    catch((put_char(S, a), char_code(C, {code}), put_char(S, C), fail),
                          error(representation_error(character), _), true),
                    put_char(S, b), close(S).");
        Assert.Equal(new byte[] { 0x61, 0x62 }, File.ReadAllBytes(Path.Combine(_dir, "out.txt")));
    }

    [Fact]
    public void TheStream_SaysItsName_AndWritesNoMark()
    {
        Holds(new PrologEngine(), $@"open('{P("out.txt")}', write, S, [encoding(cp1252), bom(true)]),
                                     stream_property(S, encoding(E)), E == 'windows-1252',
                                     stream_property(S, encoding(cp1252)),
                                     put_char(S, a), close(S).");
        Assert.Equal(new byte[] { 0x61 }, File.ReadAllBytes(Path.Combine(_dir, "out.txt")));
    }

    // The euro sign is the code page's and not ISO-8859-1's.
    [Fact]
    public void WhatTheCodePageAdds_IsNotInIso88591()
    {
        Holds(new PrologEngine(), $@"open('{P("out.txt")}', write, S, [encoding('ISO-8859-1')]),
                                     catch((char_code(C, 8364), put_char(S, C), fail),
                                           error(representation_error(character), _), true),
                                     close(S).");
    }

    // A console in the code page: the stream answers to the name open/4 takes.
    [Fact]
    public void AStandardStreamInIt_AnswersToEitherName()
    {
        var e = new PrologEngine
        {
            Out = new StreamWriter(new MemoryStream(), Shumway.Core.Windows1252Encoding.Instance),
        };
        Holds(e, @"stream_property(S, alias(user_output)), stream_property(S, encoding(E)),
                   E == 'windows-1252', stream_property(S, encoding(cp1252)).");
    }

    [Fact]
    public void TheFlag_MakesItTheDefault()
    {
        File.WriteAllBytes(Path.Combine(_dir, "in.txt"), Bytes);
        var e = new PrologEngine();
        Holds(e, $@"set_prolog_flag(encoding, 'windows-1252'),
                    current_prolog_flag(encoding, F), F == 'windows-1252',
                    open('{P("in.txt")}', read, S), get_code(S, C), close(S), C == 8364.");
    }

    // t('<0x80>').
    private static readonly byte[] FactBytes = { 0x74, 0x28, 0x27, 0x80, 0x27, 0x29, 0x2E, 0x0A };

    [Fact]
    public void ASource_IsReadInIt_ByItsDirective()
    {
        byte[] directive = System.Text.Encoding.ASCII.GetBytes(":- encoding('windows-1252').\n");
        File.WriteAllBytes(Path.Combine(_dir, "src.pl"), directive.Concat(FactBytes).ToArray());
        var e = new PrologEngine { Warnings = new StringWriter() };
        Holds(e, $"consult('{P("src.pl")}'), t(A), atom_codes(A, [8364]).");
    }

    [Fact]
    public void ASource_IsReadInIt_ByTheCompilersOption()
    {
        string path = Path.Combine(_dir, "mod.pl");
        byte[] module = System.Text.Encoding.ASCII.GetBytes(":- module(m, [t/1]).\n");
        File.WriteAllBytes(path, module.Concat(FactBytes).ToArray());
        Assert.False(ShmoCompiler.TryCompileFile(path).Success, "UTF-8 by default");
        foreach (string name in new[] { "cp1252", Shumway.Core.TextEncodings.NameToEngineName("windows-1252")! })
        {
            var compiled = ShmoCompiler.TryCompileFile(path, sourceEncoding: name);
            Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
            var link = ShmoLinker.Link(new LinkConfig
            {
                Objects = new[] { compiled.Object! },
                EntryPoints = new[] { new PredicateRef("t", 1) },
            });
            Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
            var e = new PrologEngine { Warnings = new StringWriter() };
            e.LoadBundle(BundleReader.FromBytes(link.Bytes!));
            Holds(e, "m:t(A), atom_codes(A, [8364]).");
        }
    }
}
