using System;
using System.IO;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A clause is one object in the store, in the chain a call runs and
/// under its reference, whatever its body converts to (ISO 7.6.2); and
/// <c>Head :- true</c> is the fact <c>Head</c> (ISO 8.9.3.1).</summary>
public sealed class StoredClauseFormTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-scf-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static PrologEngine Engine(string program = "")
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(":- dynamic(z/1). :- dynamic(r/1). :- dynamic(s/1).\n" + program);
        return e;
    }

    private static void True(PrologEngine e, string goal) => Assert.True(e.Query(goal + ".").Success, goal);

    [Theory]
    [InlineData("assertz")]
    [InlineData("asserta")]
    public void ARuleWithAVariableGoal_IsRetracted(string assert)
    {
        var e = Engine();
        True(e, $"{assert}((z(X) :- X, call(X))), z(true), retract((z(_) :- _)), \\+ z(true)");
        True(e, "\\+ z(true)");
        True(e, $"{assert}((z(X) :- X)), z(true)");
        True(e, "retractall(z(_)), \\+ z(true)");
        True(e, "\\+ z(true)");
    }

    [Fact]
    public void ItsReference_FindsIt()
    {
        var e = Engine();
        True(e, "assertz((z(X) :- X), R), clause(z(A), B, R), B == call(A), erase(R), \\+ clause(z(_), _), \\+ z(true)");
    }

    // From a file loaded by a goal, in user and in a module of its own.
    [Theory]
    [InlineData("", "")]
    [InlineData(":- module(scf, [drop/0, holds/0]).\n", "scf:")]
    public void ARuleAGoalLoads_IsRetractedInTheGoal(string header, string at)
    {
        Directory.CreateDirectory(_dir);
        string file = Path.Combine(_dir, "scf.pl");
        File.WriteAllText(file, header + ":- dynamic(lz/1).\nlz(X) :- X.\ndrop :- retract((lz(_) :- _)).\nholds :- lz(true).\n");
        var e = Engine();
        True(e, $"consult('{file.Replace('\\', '/')}'), {at}holds, {at}drop, \\+ {at}holds");
        True(e, $"\\+ {at}holds");
    }

    [Fact]
    public void AHeadAlone_RetractsAClauseWhoseBodyIsTrue()
    {
        var e = Engine("s(1) :- true.\ns(2).\n");
        True(e, "assertz((r(1) :- true)), retract(r(1)), \\+ r(_)");
        True(e, "retract(s(1)), retract(s(2)), \\+ s(_)");
        True(e, "assertz((r(3) :- true)), assertz(r(4)), assertz((r(5) :- r(4))), "
            + "findall(X, retract(r(X)), L), L == [3, 4]");
        True(e, "findall(X, clause(r(X), _), L), L == [5]");
        True(e, "assertz((r(6) :- true)), retract((r(6) :- true)), \\+ r(6)");
    }

    // The browser's module reads a copy of the global variables it takes
    // again when the version moves.
    [Fact]
    public void AGlobalVariableTheCollectorMoves_IsANewVersion()
    {
        var store = new GlobalVarStore();
        int key = AtomTable.Intern("scf_key").Id;
        store.SetBacktrackable(key, Cell.Str(40), 1);
        int version = store.Version;
        store.RelocateCells(c => c);
        Assert.Equal(version, store.Version);
        store.RelocateCells(c => c.Tag == Tag.Str ? Cell.Str(10) : c);
        Assert.NotEqual(version, store.Version);
        Assert.True(store.TryGet(key, out Cell moved) && moved.AsHeapIndex == 10);
    }
}
