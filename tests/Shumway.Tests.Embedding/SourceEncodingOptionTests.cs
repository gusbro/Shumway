using System.Text;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>shumway-compile --encoding</c>: the sources, and the files they
/// include, are read in the encoding given where no byte order mark or
/// leading <c>:- encoding/1</c> says otherwise. The recipe records it, and a
/// rebuild reads the sources the same way.</summary>
public sealed class SourceEncodingOptionTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_encoding_" + Guid.NewGuid().ToString("N"));

    public SourceEncodingOptionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    internal const string Main = ":- module(señal, [msg/1, other/1]).\n"
        + ":- include('inc.pl').\n"
        + "msg('Línea año').\n";
    internal const string Included = "other('acción').\n";
    private const string Holds = "señal:msg(M), M == 'Línea año', señal:other(O), O == 'acción'.";
    internal const string Latin1 = "iso_latin_1";
    internal static readonly Encoding Latin1Encoding = Encoding.GetEncoding(28591);

    private string WriteLatin1(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, Latin1Encoding.GetBytes(text));
        return path;
    }

    private string Sources()
    {
        WriteLatin1("inc.pl", Included);
        return WriteLatin1("main.pl", Main);
    }

    private static readonly PredicateRef[] Entries = { new("msg", 1), new("other", 1) };

    internal static byte[] Link(ShmoObject obj)
    {
        var link = ShmoLinker.Link(new LinkConfig { Objects = new[] { obj }, EntryPoints = Entries });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        return link.Bytes!;
    }

    internal static bool Answers(byte[] bundle)
    {
        var engine = new PrologEngine { Warnings = new StringWriter() };
        engine.LoadBundle(BundleReader.FromBytes(bundle));
        return engine.Query(Holds).Success;
    }

    [Fact]
    public void AFile_AndWhatItIncludes_AreReadInTheEncoding()
    {
        string main = Sources();
        Assert.False(ShmoCompiler.TryCompileFile(main).Success, "UTF-8 by default");
        var compiled = ShmoCompiler.TryCompileFile(main, sourceEncoding: Latin1);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(x => x.Message)));
        Assert.True(Answers(Link(compiled.Object!)));
    }

    private static List<(string ModuleName, ShmoObject Object, DateTime SourceTimeUtc, bool IsRoot)> Consult(
        string path, string? encoding, List<ShmoCompileError> errors)
    {
        try
        {
            return ShmoViaConsult.CompileMany(new[] { path }, Array.Empty<string>(),
                ShmoBuildMode.Release, errors, withSource: true, sourceEncoding: encoding);
        }
        catch (Exception ex)
        {
            errors.Add(new ShmoCompileError(ex.Message, 0, 0));
            return new();
        }
    }

    [Fact]
    public void AConsult_ReadsItsFilesInTheEncoding_AndKeepsTheText()
    {
        string main = Sources();
        var refused = new List<ShmoCompileError>();
        Consult(main, null, refused);
        Assert.NotEmpty(refused);

        var errors = new List<ShmoCompileError>();
        var objects = Consult(main, Latin1, errors);
        Assert.Empty(errors);
        var root = objects.Single(o => o.IsRoot);
        Assert.Equal("señal", root.ModuleName);
        Assert.Contains("msg('Línea año')", root.Object.Source);
        Assert.True(Answers(Link(root.Object)));
    }

    private static byte[] OfAnotherFormat(byte[] image)
    {
        var stale = (byte[])image.Clone();
        stale[8] ^= 0xFF;
        return stale;
    }

    // Rebuilt from the file beside, or from the copy the object carries when
    // the file is gone, compiled file by file or by consult: each reads the
    // sources as the compile read them, the included file beside included.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ARebuild_ReadsTheSourcesInTheRecipesEncoding(bool fromTheCopy, bool consult)
    {
        string main = Sources();
        byte[] bytes = File.ReadAllBytes(main);
        ShmoObject compiled;
        if (consult)
        {
            var errors = new List<ShmoCompileError>();
            compiled = Consult(main, Latin1, errors).Single(o => o.IsRoot).Object;
            Assert.Empty(errors);
        }
        else compiled = ShmoCompiler.TryCompileFile(main, sourceEncoding: Latin1).Object!;
        var obj = compiled.WithRecipe(new BundleRecipe
        {
            Tool = "shumway-compile",
            Module = "señal",
            Inputs = new[] { new RecipeInput { Kind = RecipeInputKind.Source, Name = "main.pl" } },
            Sources = new[] { RecipeSource.Of("main.pl", bytes, File.GetLastWriteTimeUtc(main), carry: fromTheCopy) },
            Consult = consult,
            WithSource = fromTheCopy,
            Encoding = Latin1,
        });
        string shmo = Path.Combine(_dir, "main.shmo");
        File.WriteAllBytes(shmo, ShmoWriter.ToBytes(obj));
        LinkConfig config = new LinkPlan { EntryPoints = Entries, Report = _ => { } }.Prepare(new[] { shmo }, out _)!;
        var linked = ShmoLinker.Link(config);
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        File.Delete(shmo);
        if (fromTheCopy) File.Delete(main);

        var context = new BundleRebuild.Context
        {
            BaseDirectory = _dir,
            FindFile = name => File.Exists(Path.Combine(_dir, name)) ? Path.Combine(_dir, name) : null,
            Warn = _ => { },
        };
        byte[] rebuilt = BundleRebuild.Rebuild(OfAnotherFormat(linked.Bytes!), "app.shum", context);
        Assert.True(Answers(rebuilt));
        // What the rebuild compiled keeps the recipe's encoding and the
        // source's own bytes.
        BundleRecipe again = BundleReader.FromBytes(rebuilt).Recipe!.Inputs[0].Recipe!;
        Assert.Equal(Latin1, again.Encoding);
        if (fromTheCopy) Assert.Equal(bytes, again.Sources[0].Contents);
    }
}
