using System;
using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What the host lets the programs of an engine reach
/// (<see cref="PrologEngine.Access"/>): the files under the directories it names,
/// and the network, other programs, the environment and native code or not.</summary>
public sealed class EngineAccessTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "shumway-access-" + Guid.NewGuid().ToString("N"));
    private readonly string _in, _out;

    public EngineAccessTests()
    {
        _in = Path.Combine(_base, "in");
        _out = Path.Combine(_base, "out");
        Directory.CreateDirectory(_in);
        Directory.CreateDirectory(_out);
        // Beside `in`, with a name that begins with its name.
        Directory.CreateDirectory(_in + "side");
        File.WriteAllText(Path.Combine(_in, "a.pl"), "inside(1).\n");
        File.WriteAllText(Path.Combine(_out, "b.pl"), "outside(1).\n");
        File.WriteAllText(Path.Combine(_in + "side", "c.pl"), "beside(1).\n");
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    private static string P(string path) => path.Replace('\\', '/');

    private PrologEngine Limited(StringWriter output, EngineAccess? access = null)
        => new() { Out = output, Access = access ?? new EngineAccess { ReadRoots = new[] { _in }, WriteRoots = new[] { _in } } };

    // The error of a goal, or yes or no. IN and OUT are the two directories.
    private string Run(PrologEngine e, string goal)
    {
        var output = (StringWriter)e.Out;
        output.GetStringBuilder().Clear();
        goal = goal.Replace("OUT", P(_out)).Replace("IN", P(_in));
        e.Query("catch((" + goal + " -> write(yes) ; write(no)), error(E, _), (E =.. [F|As], write([F|As]))).");
        return output.ToString().Replace(P(_out), "OUT").Replace(P(_in), "IN");
    }

    [Theory]
    [InlineData(@"open('IN/a.pl', read, S), close(S)", "yes")]
    [InlineData(@"open('OUT/b.pl', read, _)", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"open('IN/../out/b.pl', read, _)", "[permission_error,open,source_sink,IN/../out/b.pl]")]
    [InlineData(@"open('INside/c.pl', read, _)", "[permission_error,open,source_sink,INside/c.pl]")]
    [InlineData(@"open('OUT/b.pl', read, _, [type(binary)])", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"open('IN/n.txt', write, S), write(S, x), close(S)", "yes")]
    [InlineData(@"open('OUT/n.txt', write, _)", "[permission_error,open,source_sink,OUT/n.txt]")]
    [InlineData(@"open('OUT/n.txt', append, _, [type(binary)])", "[permission_error,open,source_sink,OUT/n.txt]")]
    [InlineData(@"see('OUT/b.pl')", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"tell('OUT/n.txt')", "[permission_error,open,source_sink,OUT/n.txt]")]
    [InlineData(@"exists_file('IN/a.pl')", "yes")]
    [InlineData(@"exists_file('OUT/b.pl')", "[permission_error,access,source_sink,OUT/b.pl]")]
    [InlineData(@"exists_directory('OUT')", "[permission_error,access,source_sink,OUT]")]
    [InlineData(@"file_size('OUT/b.pl', _)", "[permission_error,access,source_sink,OUT/b.pl]")]
    [InlineData(@"directory_files('OUT', _)", "[permission_error,access,source_sink,OUT]")]
    [InlineData(@"working_directory(_, 'OUT')", "[permission_error,access,source_sink,OUT]")]
    [InlineData(@"mkdir('OUT/d')", "[permission_error,modify,source_sink,OUT/d]")]
    [InlineData(@"delete_file('OUT/b.pl')", "[permission_error,modify,source_sink,OUT/b.pl]")]
    [InlineData(@"rename('IN/a.pl', 'OUT/a.pl')", "[permission_error,modify,source_sink,OUT/a.pl]")]
    [InlineData(@"copy_file('OUT/b.pl', 'IN/b.pl')", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"copy_file('IN/a.pl', 'OUT/a.pl')", "[permission_error,open,source_sink,OUT/a.pl]")]
    [InlineData(@"consult('IN/a.pl')", "yes")]
    [InlineData(@"consult('IN/a')", "yes")]
    [InlineData(@"consult('OUT/b.pl')", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"consult('OUT/b')", "[permission_error,open,source_sink,OUT/b]")]
    [InlineData(@"reconsult('OUT/b.pl')", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"ensure_loaded('OUT/b.pl')", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"use_module('OUT/b.pl')", "[permission_error,open,source_sink,OUT/b.pl]")]
    [InlineData(@"save_state('OUT/s.shum')", "[permission_error,open,source_sink,OUT/s.shum]")]
    [InlineData(@"restore_state('OUT/s.shum')", "[permission_error,open,source_sink,OUT/s.shum]")]
    public void AFileOutsideTheRootsIsRefused(string goal, string expected)
    {
        Assert.Equal(expected, Run(Limited(new StringWriter()), goal));
        Assert.Equal(new[] { "b.pl" }, Array.ConvertAll(Directory.GetFileSystemEntries(_out), Path.GetFileName));
    }

    [Fact]
    public void NoneRefusesEverythingOutsideTheEngine()
    {
        var e = Limited(new StringWriter(), EngineAccess.None);
        Assert.Equal("[permission_error,open,source_sink,IN/a.pl]", Run(e, "open('IN/a.pl', read, _)"));
        Assert.Equal("[permission_error,access,environment,PATH]", Run(e, "getenv('PATH', _)"));
        Assert.Equal("[permission_error,access,process,exit 0]", Run(e, "shell('exit 0')"));
        Assert.Equal("[permission_error,access,process,exit 0]", Run(e, "shell('exit 0', _)"));
        Assert.Equal("[permission_error,access,network,http://localhost:1/x]",
            Run(e, "http_download('http://localhost:1/x', 'IN/x')"));
        e.Query("use_module(library(sockets)).");
        e.Query("use_module(library(process)).");
        Assert.Equal("[permission_error,access,network,localhost:1]", Run(e, "socket_client_open(localhost:1, _, [])"));
        Assert.StartsWith("[permission_error,access,network,", Run(e, "socket_server_open(_, _)"));
        Assert.StartsWith("[permission_error,access,process,", Run(e, "process_create(path(cmd), [], [])"));
        // What stays inside the engine is not limited.
        Assert.Equal("yes", Run(e, "X is 1 + 1, X == 2, assertz(p(X)), p(2)"));
    }

    [Fact]
    public void WithNoneSet_AProgramHasTheRightsOfTheProcess()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        Assert.Equal("yes", Run(e, "exists_file('OUT/b.pl')"));
        Assert.Equal("yes", Run(e, "getenv('PATH', _)"));
    }

    // The host loads a file from anywhere. What that file names is the program's.
    [Fact]
    public void AFileTheHostLoadsIsRead_AndWhatItNamesIsNot()
    {
        File.WriteAllText(Path.Combine(_out, "main.pl"),
            ":- include('b.pl').\n:- ensure_loaded('" + P(_out) + "/b.pl').\nmain(1).\n");
        var warnings = new StringWriter();
        var e = Limited(new StringWriter());
        e.Warnings = warnings;
        e.ConsultFile(Path.Combine(_out, "main.pl"));
        Assert.Equal("yes", Run(e, "main(1)"));
        Assert.StartsWith("[existence_error,procedure,", Run(e, "outside(_)"));
        Assert.Contains("permission_error(open,source_sink,", warnings.ToString().Replace(", ", ","));
    }

    [Fact]
    public void ALibraryDirectoryOfTheHostIsRead_AndNotOneTheProgramNames()
    {
        File.WriteAllText(Path.Combine(_out, "mylib.pl"), ":- module(mylib, [m/1]).\nm(1).\n");
        var e = Limited(new StringWriter());
        e.AddLibraryDirectory(_out);
        Assert.Equal("yes", Run(e, "use_module(library(mylib)), m(1)"));

        var other = Limited(new StringWriter());
        other.Warnings = new StringWriter();
        other.ConsultString(":- dynamic library_directory/1.\nlibrary_directory('" + P(_out) + "').\n");
        Run(other, "use_module(library(mylib))");
        Assert.StartsWith("[existence_error,procedure,", Run(other, "m(_)"));
    }

    [Fact]
    public void ALinkThatLeadsOutOfTheRootsIsRefused()
    {
#if !NETFRAMEWORK
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_in, "away"), _out);
            Directory.CreateSymbolicLink(Path.Combine(_in, "home"), _in);
        }
        // Windows lets only some users make one.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var e = Limited(new StringWriter());
        Assert.Equal("[permission_error,open,source_sink,IN/away/b.pl]", Run(e, "open('IN/away/b.pl', read, _)"));
        Assert.Equal("yes", Run(e, "open('IN/home/a.pl', read, S), close(S)"));
        Directory.Delete(Path.Combine(_in, "away"));
        Directory.Delete(Path.Combine(_in, "home"));
#endif
    }

    [Fact]
    public void NativeCodeIsRefused()
    {
        var e = Limited(new StringWriter(), new EngineAccess { NativeCode = false });
        var error = Assert.Throws<ShumwayPrologException>(() => e.ConsultString(":- native(getpid/1).\np(1).\n"));
        Assert.Contains("native_code", error.Message);
    }
}
