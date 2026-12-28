using System;
using System.Diagnostics;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What a program wrote reaches its files when the program ends,
/// closed or not; and <c>see/1</c> and <c>tell/1</c> take what
/// <c>seeing/1</c> and <c>telling/1</c> give.</summary>
public sealed class StreamsAtTheEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_streams_end_" + Guid.NewGuid().ToString("N"));

    public StreamsAtTheEndTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private static string TopLevelExe
    {
        get
        {
            string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
            string current = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(current, "Shumway.slnx")))
                current = Path.GetDirectoryName(current)
                    ?? throw new InvalidOperationException("Could not locate repository root.");
            string bin = Path.Combine(current, "src", "Shumway.Repl", "bin");
            string debug = Path.Combine(bin, "Debug", "net10.0", "shumway" + suffix);
            return File.Exists(debug) ? debug : Path.Combine(bin, "Release", "net10.0", "shumway" + suffix);
        }
    }

    private int RunTopLevel(string input, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = TopLevelExe,
            WorkingDirectory = _dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["SHUMWAY_HISTORY"] = Path.Combine(_dir, "history");
        psi.Arguments = "\"" + string.Join("\" \"", args) + "\""; // no ArgumentList on .NET Framework
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.StandardInput.Write(input);
        proc.StandardInput.Close();
        Assert.True(proc.WaitForExit(120_000), "the top level did not end");
        outTask.GetAwaiter().GetResult();
        errTask.GetAwaiter().GetResult();
        return proc.ExitCode;
    }

    [Theory]
    [InlineData("open('h.txt', write, S), write(S, hello), halt.\n", 0)]
    [InlineData("open('h.txt', write, S), write(S, hello), halt(3).\n", 3)]
    [InlineData("open('h.txt', write, S), write(S, hello).\n", 0)]
    [InlineData("open('h.txt', write, S), write(S, hello), X is foo + 1.\n", 0)]
    [InlineData("tell('h.txt'), write(hello), halt.\n", 0)]
    [InlineData("open('h.txt', write, S, [type(binary)]), forall(member(C, [0'h,0'e,0'l,0'l,0'o]), put_byte(S, C)), halt.\n", 0)]
    public void TheTopLevel_LeavesTheFileWhole(string input, int status)
    {
        Assert.Equal(status, RunTopLevel(input, "-q"));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_dir, "h.txt")));
    }

    [Fact]
    public void AGoalOrAFileThatHalts_LeavesTheFileWhole()
    {
        RunTopLevel("", "-g", "(open('g.txt', write, S), write(S, hello))", "-t", "halt");
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_dir, "g.txt")));

        File.WriteAllText(Path.Combine(_dir, "big.pl"),
            ":- initialization(main).\nmain :- open('big.txt', write, S),\n"
            + "    forall(between(1, 10000, I), (write(S, line(I)), nl(S))), halt.\n");
        Assert.Equal(0, RunTopLevel("", "big.pl"));
        string[] lines = File.ReadAllLines(Path.Combine(_dir, "big.txt"));
        Assert.Equal(10000, lines.Length);
        Assert.Equal("line(10000)", lines[^1]);
    }

    [Fact]
    public void AHost_ClosesWhatIsOpen()
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output };
        Assert.True(e.Query($"open('{At("a.txt")}', write, _, [alias(a)]), write(a, hello), open('{At("a2.txt")}', write, S), write(S, bye).").Success);
        e.CloseStreams();
        Assert.Equal("hello", File.ReadAllText(At("a.txt")));
        Assert.Equal("bye", File.ReadAllText(At("a2.txt")));
        // The engine goes on, with its standard streams.
        Assert.True(e.Query($"write(user_output, on), \\+ stream_property(_, alias(a)), open('{At("a.txt")}', read, S), close(S).").Success);
        Assert.Contains("on", output.ToString());
        e.CloseStreams();
        new PrologEngine().CloseStreams();
    }

    // The host gets no engine it could close the streams of.
    [Fact]
    public void ABundleThatHaltsAsItLoads_LeavesTheFileWhole()
    {
        string shum = Path.Combine(_dir, "b.shum");
        var unit = ShmoCompiler.CompileSource(
            $":- module(b, [main/0]).\n:- initialization(main).\nmain :- open('{At("b.txt")}', write, S), write(S, hello), halt.\n", "b");
        File.WriteAllBytes(shum, ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { unit },
            EntryPoints = new[] { new PredicateRef("main", 0) },
            BakePrelude = true,
        }).Bytes!);
        Assert.Throws<Shumway.Core.PrologHaltException>(() => PrologEngine.FromBundle(shum));
        Assert.Equal("hello", File.ReadAllText(At("b.txt")));
    }

    [Fact]
    public void TheTerminal_ComesBackAfterAFile()
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output, In = new StringReader("from(terminal).\n") };
        // The engine's directory is the process's.
        string before = Directory.GetCurrentDirectory();
        try
        {
            Assert.True(e.Query($"working_directory(_, '{At("")}').").Success);
            Assert.True(e.Query("telling(Old), tell('i.txt'), write('data.'), told, tell(Old), write(visible), telling(Now), Now == Old, told.").Success);
            Assert.Contains("visible", output.ToString());
            Assert.True(e.Query("seeing(Old), see('i.txt'), read(X), seen, see(Old), read(Y), X == data, Y == from(terminal).").Success);
            foreach (string name in new[] { "user", "user_input", "user_output" })
                Assert.False(File.Exists(Path.Combine(_dir, name)), name);
            Assert.True(e.Query("tell(user_output), write(again), told, see(user_input), seen.").Success);
            Assert.Contains("again", output.ToString());
        }
        finally { Directory.SetCurrentDirectory(before); }
    }

    [Fact]
    public void AStreamOrItsAlias_IsTaken()
    {
        var error = new StringWriter();
        var e = new PrologEngine { Out = new StringWriter(), Error = error };
        Assert.True(e.Query($"open('{At("s.txt")}', write, S, [alias(log)]), tell(log), write(a), tell(user), tell(S), write(b), "
            + "telling(F), tell(user), tell(F), write(c), told, "
            + $"open('{At("s.txt")}', read, R), see(R), get_char(A), get_char(B), get_char(C), seen, A-B-C == a-b-c.").Success);
        // One without a file has no name to give: the stream itself.
        Assert.True(e.Query("tell(user_error), telling(T), tell(user), tell(T), write(oops), tell(user).").Success);
        Assert.Contains("oops", error.ToString());
        Assert.True(e.Query("catch(tell('$stream'(9999)), error(existence_error(stream, _), _), true).").Success);
    }
}
