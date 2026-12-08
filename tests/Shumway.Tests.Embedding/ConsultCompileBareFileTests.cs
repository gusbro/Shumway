using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>shumway-compile --consult</c> of a file with no module
/// directive: the module is named after the file and the file is read as
/// itself, so an include is found beside the file whatever the current
/// directory, and a syntax error names the file and its line.</summary>
public sealed class ConsultCompileBareFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_bare_" + Guid.NewGuid().ToString("N"));

    public ConsultCompileBareFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    internal static string Write(string dir, string third)
    {
        File.WriteAllText(Path.Combine(dir, "part.pl"), "ok(3).\n");
        string root = Path.Combine(dir, "bare.pl");
        File.WriteAllText(root, "ok(1).\n:- include('part.pl').\n" + third + "\nok(2).\n");
        return root;
    }

    private static List<(string ModuleName, ShmoObject Object)> Compile(string root)
    {
        var errors = new List<ShmoCompileError>();
        var objects = ShmoViaConsult.Compile(root, Array.Empty<string>(),
            ShmoBuildMode.Release, errors, warnings: new StringWriter());
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(e => e.Message)));
        return objects;
    }

    [Fact]
    public void AnInclude_IsFoundBesideTheFile()
    {
        var (_, obj) = Assert.Single(Compile(Write(_dir, "ok(4) :- fail.")), o => o.ModuleName == "bare");
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj },
            EntryPoints = new[] { new PredicateRef("ok", 1) },
        });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        var engine = new PrologEngine { Warnings = new StringWriter() };
        engine.LoadBundle(BundleReader.FromBytes(link.Bytes!));
        Assert.True(engine.Query("findall(X, ok(X), L), L == [1, 3, 2].").Success);
    }

    [Fact]
    public void ASyntaxError_NamesTheFileAndItsLine()
    {
        string root = Write(_dir, "bad(1 :- .");
        var ex = Assert.ThrowsAny<Exception>(() => Compile(root));
        Assert.Contains(root + ":3:", ex.Message);
    }
}
