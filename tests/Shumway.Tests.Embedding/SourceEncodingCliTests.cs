using System.Diagnostics;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>shumway-compile --encoding</c> from the command line, file by
/// file and by consult: the sources are read in it and the object records
/// it; a name Shumway does not read is refused. The CLI is net10 only.</summary>
public sealed class SourceEncodingCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_encoding_cli_" + Guid.NewGuid().ToString("N"));

    public SourceEncodingCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Sources()
    {
        File.WriteAllBytes(Path.Combine(_dir, "inc.pl"),
            SourceEncodingOptionTests.Latin1Encoding.GetBytes(SourceEncodingOptionTests.Included));
        string main = Path.Combine(_dir, "main.pl");
        File.WriteAllBytes(main, SourceEncodingOptionTests.Latin1Encoding.GetBytes(SourceEncodingOptionTests.Main));
        return main;
    }

    internal static string Exe()
    {
        string? current = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && current is not null; i++)
        {
            if (File.Exists(Path.Combine(current, "Shumway.slnx")))
            {
                string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
                foreach (string cfg in new[] { "Debug", "Release" })
                {
                    string p = Path.Combine(current, "src", "Shumway.Compile",
                        "bin", cfg, "net10.0", "shumway-compile" + suffix);
                    if (File.Exists(p)) return p;
                }
                return "";
            }
            current = Path.GetDirectoryName(current);
        }
        return "";
    }

    internal static (int Exit, string Err) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(60_000);
        outTask.GetAwaiter().GetResult();
        return (proc.ExitCode, errTask.GetAwaiter().GetResult());
    }

    private static bool Answers(ShmoObject obj)
        => SourceEncodingOptionTests.Answers(SourceEncodingOptionTests.Link(obj));

    [Fact]
    public void TheOption_ReadsTheSources_AndTheObjectRecordsIt()
    {
        // The CLI is a separate build: this reads the binary on disk.
        string exe = Exe();
        if (exe.Length == 0) return;
        string main = Sources();
        string shmo = Path.Combine(_dir, "main.shmo");

        Assert.NotEqual(0, Run(exe, "-o", shmo, main).Exit);
        var unknown = Run(exe, "--encoding", "klingon", "-o", shmo, main);
        Assert.NotEqual(0, unknown.Exit);
        Assert.Contains("'klingon' is not an encoding", unknown.Err);

        var r = Run(exe, "--encoding", "ISO-8859-1", "-o", shmo, main);
        Assert.True(r.Exit == 0, r.Err);
        ShmoObject obj = ShmoReader.FromBytes(File.ReadAllBytes(shmo));
        Assert.Equal(SourceEncodingOptionTests.Latin1, obj.Recipe!.Encoding);
        Assert.True(Answers(obj));

        string outDir = Path.Combine(_dir, "consulted");
        r = Run(exe, "--consult", "--encoding", "ISO-8859-1", "-o", outDir, main);
        Assert.True(r.Exit == 0, r.Err);
        obj = ShmoReader.FromBytes(File.ReadAllBytes(Path.Combine(outDir, "señal.shmo")));
        Assert.Equal(SourceEncodingOptionTests.Latin1, obj.Recipe!.Encoding);
        Assert.True(Answers(obj));
    }
}
