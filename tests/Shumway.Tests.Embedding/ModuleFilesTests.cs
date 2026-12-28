using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-038: <c>use_module(File)</c> loads its file unless that file is
/// loaded, whatever modules exist by then, and two modules that import each
/// other both get what they asked for.</summary>
public sealed class ModuleFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"shum-modfiles-{Guid.NewGuid():N}")).FullName;
    private readonly StringWriter _warnings = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_dir, name + ".pl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private PrologEngine Load(string program)
    {
        var e = new PrologEngine { Warnings = _warnings };
        e.ConsultFile(Write("mfmain", program));
        return e;
    }

    private static void True(PrologEngine e, string goal)
    {
        for (int i = 0; i < 2; i++) Assert.True(e.Query(goal + ".").Success, goal);
    }

    // mfx adds a clause to the module mfy, which creates it.
    [Theory]
    [InlineData(":- use_module(mfx).\n:- use_module(mfy).\n")]
    [InlineData(":- use_module(mfy).\n:- use_module(mfx).\n")]
    public void AModuleThatOnlyHasAnAddedClauseStillLoadsItsFile(string program)
    {
        Write("mfx", ":- module(mfx, [x/1]).\nx(1).\nmfy:added(from_mfx).\n");
        Write("mfy", ":- module(mfy, [y_go/1]).\ny_go(from_file).\n");
        var e = Load(program);
        True(e, "y_go(X), X == from_file");
        True(e, "mfy:y_go(X), X == from_file");
        True(e, "mfy:added(X), X == from_mfx");
        Assert.Equal("", _warnings.ToString());
    }

    [Fact]
    public void AModuleAnAssertCreatedStillLoadsItsFile()
    {
        Write("mfy", ":- module(mfy, [y_go/1]).\ny_go(from_file).\n");
        var e = Load("go :- assertz(mfy:fact(1)), use_module(mfy), y_go(X), X == from_file.\n");
        e.SetCwdScope(CwdScope.Engine, _dir);
        Assert.True(e.Query("go.").Success);
        True(e, "y_go(X), X == from_file");
    }

    [Fact]
    public void AModuleWithoutAFileOrATextIsNotThere()
    {
        var e = Load("");
        Assert.True(e.Query("assertz(mfnone:fact(1)), "
            + "catch(use_module(mfnone), error(existence_error(source_sink, mfnone), _), true).").Success);
    }

    // The file mfq declares the module mfz, and the file mfz another one.
    [Theory]
    [InlineData(":- use_module(mfq).\n:- use_module(mfz).\n")]
    [InlineData(":- use_module(mfz).\n:- use_module(mfq).\n")]
    public void AFileIsNotTheModuleOfItsName(string program)
    {
        Write("mfq", ":- module(mfz, [zq1/1]).\nzq1(from_q).\n");
        Write("mfz", ":- module(mfother, [o1/1]).\no1(from_z).\n");
        var e = Load(program);
        True(e, "zq1(X), X == from_q");
        True(e, "o1(X), X == from_z");
        True(e, "mfother:o1(X), X == from_z");
    }

    [Fact]
    public void AFileAlreadyConsultedIsImportedAndNotLoadedAgain()
    {
        string path = Write("mfonce", ":- module(mfn, [n/1]).\n:- initialization(note).\nn(1).\nnote :- assertz(user:mf_loads(1)).\n");
        var e = new PrologEngine { Warnings = _warnings };
        e.ConsultFile(path);
        e.ConsultFile(Write("mfclient", ":- module(mfclient, [c/1]).\n:- use_module(mfonce).\nc(X) :- n(X).\n"));
        True(e, "c(X), X == 1");
        True(e, "findall(X, mf_loads(X), L), L == [1]");
    }

    // Loading the second would replace the module its importers have.
    [Fact]
    public void ASecondFileOfTheSameNameIsNotLoadedAndSaysSo()
    {
        Write("a/mfsame", ":- module(mfsame, [f/1]).\nf(a).\n");
        Write("b/mfsame", ":- module(mfsame, [f/1]).\nf(b).\n");
        Write("b/mfuses", ":- module(mfuses, [g/1]).\n:- use_module(mfsame).\ng(X) :- f(X).\n");
        var e = Load(":- use_module('a/mfsame').\n:- use_module('b/mfuses').\n");
        True(e, "f(X), X == a");
        True(e, "g(X), X == a");
        Assert.Contains("module mfsame is loaded from", _warnings.ToString());
    }

    // A module made from a string has no file, and is the one of its name.
    [Fact]
    public void AModuleFromAStringIsTheOneOfItsName()
    {
        Write("mfstr", ":- module(mfstr, [s/1]).\ns(file).\n");
        var e = new PrologEngine { Warnings = _warnings };
        e.ConsultString(":- module(mfstr, [s/1]).\ns(string).\n");
        e.ConsultFile(Write("mfstrc", ":- module(mfstrc, [t/1]).\n:- use_module(mfstr).\nt(X) :- s(X).\n"));
        True(e, "t(X), X == string");
    }

    private void WriteCycle(string importB = ":- use_module(mcb).\n", string importA = ":- use_module(mca).\n")
    {
        Write("mca", ":- module(mca, [a1/1, a2/1]).\n" + importB + "a1(a1).\na2(X) :- b1(X).\n");
        Write("mcb", ":- module(mcb, [b1/1, b2/1]).\n" + importA + "b1(b1).\nb2(X) :- a1(X).\n");
    }

    [Theory]
    [InlineData(":- use_module(mca).\n:- use_module(mcb).\n", false, false)]
    [InlineData(":- use_module(mcb).\n:- use_module(mca).\n", false, false)]
    [InlineData(":- use_module(mca).\n:- use_module(mcb).\n", true, false)]
    [InlineData(":- use_module(mcb).\n:- use_module(mca).\n", true, true)]
    [InlineData(":- use_module(mca).\n:- use_module(mcb).\n", false, true)]
    public void TwoModulesImportEachOther(string program, bool listed, bool il)
    {
        if (listed) WriteCycle(":- use_module(mcb, [b1/1]).\n", ":- use_module(mca, [a1/1]).\n");
        else WriteCycle();
        var e = new PrologEngine { Warnings = _warnings };
        e.IlPromotion.Threshold = il ? 1 : 0;
        e.ConsultFile(Write("mfmain", program));
        for (int i = 0; i < 3; i++)
        {
            True(e, "a2(X), X == b1");
            True(e, "b2(X), X == a1");
            if (il) Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
        }
        True(e, "mcb:a1(X), X == a1");
        Assert.Equal("", _warnings.ToString());
    }

    [Theory]
    [InlineData("mca")]
    [InlineData("mcb")]
    public void TwoModulesImportEachOther_LoadedByAGoal(string first)
    {
        WriteCycle();
        var e = Load("");
        string path = Path.Combine(_dir, first + ".pl").Replace('\\', '/');
        Assert.True(e.Query($"use_module('{path}'), mca:a2(X), X == b1, mcb:b2(Y), Y == a1.").Success);
        True(e, "mca:a2(X), X == b1");
        True(e, "mcb:b2(X), X == a1");
    }

    [Fact]
    public void AListedImportThatTheLoadingModuleDoesNotExportIsAnError()
    {
        WriteCycle(importA: ":- use_module(mca, [nothing/3]).\n");
        Load(":- use_module(mca).\n");
        Assert.Contains("module 'mca' does not export nothing/3", _warnings.ToString());
    }

    // What the module lists and is not its own: a predicate it imports after
    // the import of the other, a builtin, and a builtin's name it defines.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AModuleThatIsLoadingListsWhatItDoesNotDefine(bool byAGoal)
    {
        Write("mcc", ":- module(mcc, [c1/1]).\nc1(c1).\n");
        Write("mca", @":- module(mca, [a1/1, c1/1, term_variables/2, succ_or_zero/1, last/2]).
:- use_module(mcb).
:- use_module(mcc).
a1(a1).
succ_or_zero(mine).
last(_, mine).
");
        Write("mcb", @":- module(mcb, [b1/1]).
:- use_module(mca).
b1([A, C, N, S, L]) :- a1(A), c1(C), term_variables(f(_, _), V), length(V, N), succ_or_zero(S), last([1, 2], L).
");
        const string answer = "[a1, c1, 2, mine, mine]";
        PrologEngine e;
        if (byAGoal)
        {
            e = Load("");
            string path = Path.Combine(_dir, "mca.pl").Replace('\\', '/');
            Assert.True(e.Query($"use_module('{path}'), mcb:b1(X), X == {answer}.").Success);
        }
        else e = Load(":- use_module(mca).\n");
        True(e, $"mcb:b1(X), X == {answer}");
    }

    // The same program linked: what a module exports and another one defines
    // comes from the one that defines it.
    [Theory]
    [InlineData("objects")]
    [InlineData("archive")]
    [InlineData("library")]
    public void AReExportedPredicateIsLinked(string form)
    {
        Write("mcc", ":- module(mcc, [c1/1]).\nc1(c1).\n");
        Write("mca", ":- module(mca, [a1/1, c1/1, term_variables/2, last/2]).\n:- use_module(mcb).\n"
            + ":- use_module(mcc).\na1(a1).\nlast(_, mine).\n");
        Write("mcb", ":- module(mcb, [b1/1]).\n:- use_module(mca).\n"
            + "b1([A, C, N, L]) :- a1(A), c1(C), term_variables(f(_, _), V), length(V, N), last([1, 2], L).\n");
        Write("mclinked", ":- use_module(mca).\n:- use_module(mcb, [b1/1]).\n:- public answer/1.\n"
            + "answer([B, C, N]) :- b1(B), c1(C), term_variables(g(_), V), length(V, N).\n");
        var program = ShmoCompiler.CompileFile(Path.Combine(_dir, "mclinked.pl"));
        var modules = new List<ShmoObject>();
        foreach (string m in new[] { "mca", "mcb", "mcc" })
            modules.Add(ShmoCompiler.CompileFile(Path.Combine(_dir, m + ".pl")));

        byte[] Archive(IEnumerable<ShmoObject> objects)
        {
            var members = new List<BundleArchiveMember>();
            foreach (var o in objects) members.Add(new(o.ModuleName + ".shmo", ShmoWriter.ToBytes(o)));
            return Librarian.CreateArchive(members);
        }
        Bundle Linked(IReadOnlyList<ShmoObject> objects, params LinkDynamicLibrary[] libraries)
        {
            var link = ShmoLinker.Link(new LinkConfig
            {
                Objects = objects, EntryPoints = new[] { new PredicateRef("answer", 1) },
                DynamicLibraries = libraries,
            });
            Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
            return link.Bundle!;
        }

        string path = Path.Combine(_dir, "mcprogram.shum");
        if (form == "objects")
            File.WriteAllBytes(path, BundleWriter.ToBytes(Linked(new List<ShmoObject>(modules) { program })));
        else if (form == "archive")
            File.WriteAllBytes(path, Archive(new List<ShmoObject>(modules) { program }));
        else
        {
            string library = Path.Combine(_dir, "mclib.shum");
            File.WriteAllBytes(library, Archive(modules));
            File.WriteAllBytes(path, BundleWriter.ToBytes(Linked(new[] { program },
                new LinkDynamicLibrary("mclib", BundleReader.ReadFromFile(library)))));
        }
        var e = new PrologEngine { Warnings = _warnings };
        e.LoadBundle(path);
        True(e, "answer(X), X == [[a1, c1, 2, mine], c1, 1]");
    }

    // mca loads mcb, mcb loads mcd, and mcd imports from mca what mcb takes
    // from mcd.
    [Fact]
    public void ACycleOfThreeThroughAReExport()
    {
        Write("mca", ":- module(mca, [a1/1]).\n:- use_module(mcb).\na1(X) :- b0(X).\nb0(X) :- X = a1.\n");
        Write("mcb", ":- module(mcb, [b1/1]).\n:- use_module(mcd).\nb1(X) :- a1(X).\n");
        Write("mcd", ":- module(mcd, [d1/1, a1/1]).\n:- use_module(mca).\nd1(X) :- a1(X).\n");
        var e = Load(":- use_module(mca).\n");
        True(e, "a1(X), X == a1");
        True(e, "mcb:b1(X), X == a1");
        True(e, "mcd:d1(X), X == a1");
    }

    // A goal in the text of a module commits what is above it, and the file
    // the goal's part comes after still imports the rest.
    [Fact]
    public void AModuleWithAGoalInItsTextIsImportedWhole()
    {
        Write("mca", ":- module(mca, [a1/1, a3/1]).\na1(a1).\n:- a1(X), assertz(user:mc_seen(X)).\n:- use_module(mcb).\na3(a3).\n");
        Write("mcb", ":- module(mcb, [b3/1]).\n:- use_module(mca).\nb3(X) :- a3(X).\n");
        var e = Load(":- use_module(mca).\n");
        True(e, "mcb:b3(X), X == a3");
        True(e, "mc_seen(X), X == a1");
    }

    [Fact]
    public void AModuleOfACycleLoadedAgain()
    {
        WriteCycle();
        var e = Load(":- use_module(mca).\n:- use_module(mcb).\n");
        True(e, "b2(X), X == a1");
        Write("mca", ":- module(mca, [a1/1, a2/1]).\n:- use_module(mcb).\na1(second).\na2(X) :- b1(X).\n");
        string path = Path.Combine(_dir, "mca.pl").Replace('\\', '/');
        Assert.True(e.Query($"reconsult('{path}').").Success);
        True(e, "b2(X), X == second");
        True(e, "a2(X), X == b1");
    }
}
