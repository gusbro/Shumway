using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What a program wrote reaches its files when the program ends,
/// closed or not (of the top level, in ReplCommandLineTests); and
/// <c>see/1</c> and <c>tell/1</c> take what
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
