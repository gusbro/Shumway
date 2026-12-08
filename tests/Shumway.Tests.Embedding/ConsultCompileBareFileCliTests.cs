using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>shumway-compile --consult</c> stopped by a syntax error in a
/// file with no module directive says where, in plain words. The CLI is net10
/// only.</summary>
public sealed class ConsultCompileBareFileCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_bare_cli_" + Guid.NewGuid().ToString("N"));

    public ConsultCompileBareFileCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void ASyntaxError_IsReportedWithTheFileAndLine()
    {
        string exe = SourceEncodingCliTests.Exe();
        if (exe.Length == 0) return;
        string root = ConsultCompileBareFileTests.Write(_dir, "bad(1 :- .");
        var r = SourceEncodingCliTests.Run(exe, "--consult", "-o", Path.Combine(_dir, "out"), root);
        Assert.NotEqual(0, r.Exit);
        Assert.Contains($"shumway-compile: syntax error: {root}:3:", r.Err);
        Assert.DoesNotContain("throw/1", r.Err);
    }
}
