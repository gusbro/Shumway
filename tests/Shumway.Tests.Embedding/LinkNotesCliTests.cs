using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>shumway-link</c> prints the warnings and the errors of a
/// link, and its notes with <c>--verbose</c> alone; the map has the notes
/// either way. See <see cref="LinkNotesTests"/>.</summary>
public sealed class LinkNotesCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_link_notes_" + Guid.NewGuid().ToString("N"));

    public LinkNotesCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string LinkExe
    {
        get
        {
            string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
            string current = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(current, "Shumway.slnx")))
                current = Path.GetDirectoryName(current)
                    ?? throw new InvalidOperationException("Could not locate repository root.");
            string bin = Path.Combine(current, "src", "Shumway.Link", "bin");
            string debug = Path.Combine(bin, "Debug", "net10.0", "shumway-link" + suffix);
            return File.Exists(debug) ? debug : Path.Combine(bin, "Release", "net10.0", "shumway-link" + suffix);
        }
    }

    private int Link(out string stdout, out string stderr, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = LinkExe,
            WorkingDirectory = _dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(120_000);
        stdout = outTask.GetAwaiter().GetResult();
        stderr = errTask.GetAwaiter().GetResult();
        return proc.ExitCode;
    }

    // Every link has a note on what it pruned; this one has a warning too.
    [Fact]
    public void TheToolPrintsWarnings_AndTheNotesOnlyWhenAsked()
    {
        File.WriteAllText(Path.Combine(_dir, "a.pl"), ":- public shown/0.\nshown :- nowhere_defined.\n");

        int quiet = Link(out string stdout, out string stderr,
            "--entry", "shown/0", "--allow-undefined", "-o", "quiet.shum", "a.pl");
        Assert.True(quiet == 0, stdout + stderr);
        string printed = stdout + stderr;
        Assert.Contains("warning:", printed);
        Assert.Contains("nowhere_defined/0", printed);
        Assert.DoesNotContain("info:", printed);
        Assert.DoesNotContain("code pruning", printed);

        int verbose = Link(out stdout, out stderr,
            "--entry", "shown/0", "--allow-undefined", "--verbose", "-o", "loud.shum", "a.pl");
        Assert.True(verbose == 0, stdout + stderr);
        Assert.Contains("info: code pruning", stderr);
        Assert.Contains("warning:", stderr);
    }

    // The notes are in the map without --verbose.
    [Fact]
    public void TheMapOfAQuietLink_HasTheNotes()
    {
        File.WriteAllText(Path.Combine(_dir, "a.pl"), ":- public shown/0.\nshown.\n");
        int exit = Link(out string stdout, out string stderr,
            "--entry", "shown/0", "-o", "a.shum", "--map", "a.map", "a.pl");
        Assert.True(exit == 0, stdout + stderr);
        Assert.DoesNotContain("code pruning", stdout + stderr);
        string map = File.ReadAllText(Path.Combine(_dir, "a.map"));
        Assert.Contains("## Notes of the link", map);
        Assert.Contains("code pruning", map);
    }
}
