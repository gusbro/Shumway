using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// Phase 24 chunk 271 — Arity-Prolog file-system operations
/// (mkdir, rmdir, delete, rename, directory, exists_file,
/// exists_directory, chdir).
/// </summary>
public class FileSystemOpsTests : IDisposable
{
    private readonly string _tmp;

    public FileSystemOpsTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(),
            "shumway_fs_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { }
    }

    private string P(string rel) => Path.Combine(_tmp, rel).Replace('\\', '/');

    [Fact]
    public void Mkdir_CreatesDirectory()
    {
        var e = new PrologEngine();
        var p = P("newdir");
        Assert.True(e.Query($"mkdir('{p}').").Success);
        Assert.True(Directory.Exists(Path.Combine(_tmp, "newdir")));
    }

    [Fact]
    public void Mkdir_OnExisting_Succeeds()
    {
        var e = new PrologEngine();
        var p = P("a");
        e.Query($"mkdir('{p}').");
        Assert.True(e.Query($"mkdir('{p}').").Success);
    }

    [Fact]
    public void Rmdir_RemovesEmptyDirectory()
    {
        var e = new PrologEngine();
        var p = P("toremove");
        e.Query($"mkdir('{p}').");
        Assert.True(e.Query($"rmdir('{p}').").Success);
        Assert.False(Directory.Exists(Path.Combine(_tmp, "toremove")));
    }

    [Fact]
    public void Rmdir_NonEmpty_Fails()
    {
        var e = new PrologEngine();
        var p = P("notempty");
        Directory.CreateDirectory(Path.Combine(_tmp, "notempty"));
        File.WriteAllText(Path.Combine(_tmp, "notempty", "f.txt"), "x");
        Assert.False(e.Query($"rmdir('{p}').").Success);
    }

    [Fact]
    public void Rmdir_Missing_ExistenceError()
    {
        var e = new PrologEngine();
        var ex = Assert.Throws<ShumwayPrologException>(
            () => e.Query($"rmdir('{P("absent")}').") );
        Assert.Contains("existence_error", ex.Message);
    }

    [Fact]
    public void Delete_RemovesFile()
    {
        File.WriteAllText(Path.Combine(_tmp, "f.txt"), "hi");
        var e = new PrologEngine();
        Assert.True(e.Query($"delete('{P("f.txt")}').").Success);
        Assert.False(File.Exists(Path.Combine(_tmp, "f.txt")));
    }

    [Fact]
    public void Delete_Missing_ExistenceError()
    {
        var e = new PrologEngine();
        var ex = Assert.Throws<ShumwayPrologException>(
            () => e.Query($"delete('{P("absent.txt")}').") );
        Assert.Contains("existence_error", ex.Message);
    }

    [Fact]
    public void Rename_MovesFile()
    {
        File.WriteAllText(Path.Combine(_tmp, "old.txt"), "x");
        var e = new PrologEngine();
        Assert.True(e.Query($"rename('{P("old.txt")}', '{P("new.txt")}').").Success);
        Assert.False(File.Exists(Path.Combine(_tmp, "old.txt")));
        Assert.True(File.Exists(Path.Combine(_tmp, "new.txt")));
    }

    [Fact]
    public void Rename_TargetExists_PermissionError()
    {
        File.WriteAllText(Path.Combine(_tmp, "a.txt"), "x");
        File.WriteAllText(Path.Combine(_tmp, "b.txt"), "y");
        var e = new PrologEngine();
        var ex = Assert.Throws<ShumwayPrologException>(
            () => e.Query($"rename('{P("a.txt")}', '{P("b.txt")}').") );
        Assert.Contains("permission_error", ex.Message);
    }

    [Fact]
    public void ExistsFile_True_ForFiles_False_ForDirs()
    {
        File.WriteAllText(Path.Combine(_tmp, "f.txt"), "x");
        var e = new PrologEngine();
        Assert.True(e.Query($"exists_file('{P("f.txt")}').").Success);
        Assert.False(e.Query($"exists_file('{P("absent")}').").Success);
        Assert.False(e.Query($"exists_file('{_tmp.Replace('\\','/')}').").Success);
    }

    [Fact]
    public void ExistsDirectory_True_ForDirs_False_ForFiles()
    {
        File.WriteAllText(Path.Combine(_tmp, "f.txt"), "x");
        var e = new PrologEngine();
        Assert.True(e.Query($"exists_directory('{_tmp.Replace('\\','/')}').").Success);
        Assert.False(e.Query($"exists_directory('{P("f.txt")}').").Success);
        Assert.False(e.Query($"exists_directory('{P("absent")}').").Success);
    }

    private static void Holds(PrologEngine e, string goal)
        => Assert.True(e.Query(goal).Success, goal);

    // Arity's directory/6: Path says which files, a name or a pattern, with
    // or without a folder before it.
    private PrologEngine WithFiles()
    {
        File.WriteAllText(Path.Combine(_tmp, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(_tmp, "b.txt"), "world!");
        File.WriteAllText(Path.Combine(_tmp, "b2.dat"), "x");
        File.WriteAllText(Path.Combine(_tmp, "plain"), "");
        File.WriteAllText(Path.Combine(_tmp, "Zed.txt"), "");
        Directory.CreateDirectory(Path.Combine(_tmp, "sub"));
        File.WriteAllText(Path.Combine(_tmp, "sub", "inner.txt"), "in");
        return new PrologEngine();
    }

    [Theory]
    // By name, an upper case letter before the lower case ones.
    [InlineData("*.txt", "['Zed.txt', 'a.txt', 'b.txt']")]
    [InlineData("*.TXT", "['Zed.txt', 'a.txt', 'b.txt']")]
    [InlineData("b*", "['b.txt', 'b2.dat']")]
    [InlineData("b?.dat", "['b2.dat']")]
    [InlineData("?.txt", "['a.txt', 'b.txt']")]
    [InlineData("z*", "['Zed.txt']")]
    [InlineData("*", "['Zed.txt', 'a.txt', 'b.txt', 'b2.dat', plain, sub]")]
    [InlineData("*.*", "['Zed.txt', 'a.txt', 'b.txt', 'b2.dat', plain, sub]")]
    [InlineData("*.", "[plain, sub]")]
    [InlineData("plain.*", "[plain]")]
    [InlineData("b2.*", "['b2.dat']")]
    [InlineData("b.*", "['b.txt']")]
    [InlineData("plain*", "[plain]")]
    [InlineData("a.txt*", "['a.txt']")]
    [InlineData("a.txt", "['a.txt']")]
    [InlineData("A.TXT", "['a.txt']")]
    [InlineData("sub", "[sub]")]
    [InlineData("sub/*", "['inner.txt']")]
    [InlineData("sub/inner.txt", "['inner.txt']")]
    public void Directory6_GivesTheEntriesThePathNames(string spec, string names)
        => Holds(WithFiles(), $"findall(N, directory('{P(spec)}', N, _, _, _, _), Ns), Ns == {names}.");

    // Nothing there is a failure, never an error: Arity has no exceptions,
    // and a program asks this way whether a file exists.
    [Theory]
    [InlineData("'{0}/absent.txt'")]
    [InlineData("'{0}/*.none'")]
    [InlineData("'{0}/nodir/a.txt'")]
    [InlineData("'{0}/nodir/*'")]
    [InlineData("'{0}/'")]
    [InlineData("'{0}/a.txt/x'")]
    [InlineData("''")]
    [InlineData("_")]
    [InlineData("42")]
    [InlineData("f('{0}')")]
    public void Directory6_FailsWhenNothingMatches(string path)
    {
        var e = WithFiles();
        string goal = $"directory({string.Format(path, _tmp.Replace('\\', '/'))}, _, _, _, _, _)";
        Holds(e, $@"catch(\+ {goal}, _, fail).");
    }

    [Fact]
    public void Directory6_ReportsSizeModeTimeAndDate()
    {
        var e = WithFiles();
        string file = Path.Combine(_tmp, "a.txt");
        File.SetLastWriteTime(file, new DateTime(2010, 10, 5, 12, 34, 56, 780, DateTimeKind.Local));
        Holds(e, $@"directory('{P("a.txt")}', N, M, T, D, S),
                    N == 'a.txt', S == 5, M /\ 16 =:= 0,
                    T == time(12, 34, 56, 78), D == date(2010, 10, 5).");
        // A directory is an entry of its folder, with its bit and no size.
        Holds(e, $@"directory('{P("sub")}', N, M, _, date(Y, Mo, Da), S),
                    N == sub, M /\ 16 =:= 16, S == 0, integer(Y), integer(Mo), integer(Da).");
        // An argument given selects, as in the manual's example by date.
        Holds(e, $"findall(N, directory('{P("*.*")}', N, _, _, date(2010, 10, 5), _), Ns), Ns == ['a.txt'].");
    }

    // A number is no path, the number an atom has inside the engine no more
    // than another: it is not taken for the atom.
    [Fact]
    public void Directory6_OfANumber_Fails()
    {
        var e = WithFiles();
        int star = Shumway.Core.AtomTable.Intern("*").Id;
        e.SetCwdScope(CwdScope.Engine, _tmp);
        Holds(e, "findall(N, directory('*', N, _, _, _, _), [_|_]).");
        Assert.False(e.Query($"directory({star}, _, _, _, _, _).").Success);
    }

    // A path with no folder is read in the engine's working directory.
    [Fact]
    public void Directory6_WithNoFolder_ReadsTheWorkingDirectory()
    {
        var e = WithFiles();
        // A directory of the engine's own, which is not the process's.
        e.SetCwdScope(CwdScope.Engine, _tmp);
        Holds(e, "findall(N, directory('?.txt', N, _, _, _, _), Ns), Ns == ['a.txt', 'b.txt'].");
        Holds(e, "findall(N, directory('sub/*.txt', N, _, _, _, _), Ns), Ns == ['inner.txt'].");
    }

    // Arity's sources write a path with backslashes.
    [Fact]
    public void Directory6_TakesBackslashes()
    {
        if (Path.DirectorySeparatorChar != '\\') return;
        var e = WithFiles();
        Holds(e, $"atom_codes(Spec, [{string.Join(",", (_tmp + "\\sub\\*.txt").Select(c => (int)c))}]), "
            + "findall(N, directory(Spec, N, _, _, _, _), Ns), Ns == ['inner.txt'].");
    }

    [Fact]
    public void Chdir_RoundtripsThroughWorkingDirectory()
    {
        var e = new PrologEngine();
        var sol = e.Query("chdir(D).");
        Assert.True(sol.Success);
        // D is bound to an atom path.
        Assert.IsType<AtomTerm>(sol["D"]);
    }
}
