using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A full <c>save_state/1</c> and <c>restore_state/1</c>: the
/// database is the saved one, each source is loaded as it was the first time,
/// and nothing of the engine's program before the restore is left.</summary>
public sealed class SavedProgramTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_saved_program_" + Guid.NewGuid().ToString("N"));

    public SavedProgramTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private string Write(string name, string text)
    {
        File.WriteAllText(At(name), text);
        return At(name);
    }

    private static PrologEngine New() => new() { Out = new StringWriter(), Warnings = new StringWriter() };

    private static void Run(PrologEngine e, params string[] goals)
    {
        foreach (string goal in goals) Assert.True(e.Query(goal).Success, goal);
    }

    private static string Answers(PrologEngine e, string template, string goal)
    {
        var s = e.Query($"findall({template}, {goal}, L).");
        Assert.True(s.Success);
        return AstTermRenderer.Render(s["L"]!);
    }

    private static PrologEngine Restored(PrologEngine saved, PrologEngine? into = null)
    {
        into ??= New();
        into.RestoreStateFromBytes(saved.SaveStateToBytes());
        return into;
    }

    private const string Counter = ":- dynamic c/1.\nc(0).\nc(1).\nbump :- retract(c(X)), !, Y is X + 10, assertz(c(Y)).\n";

    [Fact]
    public void ADynamicPredicate_HasTheClausesItHad()
    {
        var e = New();
        e.ConsultString(Counter);
        Run(e, "bump.", "asserta(c(7)).");
        Assert.Equal("[7, 1, 10]", Answers(e, "X", "c(X)"));

        var r = Restored(e);
        Assert.Equal("[7, 1, 10]", Answers(r, "X", "c(X)"));
        Run(r, "bump.");
        Assert.Equal("[1, 10, 17]", Answers(r, "X", "c(X)"));
        // And again, from the restored engine.
        Assert.Equal("[1, 10, 17]", Answers(Restored(r), "X", "c(X)"));
    }

    [Fact]
    public void AnEmptiedPredicateStaysEmpty_AndAnAbolishedOneUndefined()
    {
        var e = New();
        e.ConsultString(":- dynamic a/1.\n:- dynamic b/1.\na(1).\nb(1).\n");
        Run(e, "retract(a(1)).", "abolish(b/1).", "assertz(rt(1)), retract(rt(1)).");
        var r = Restored(e);
        Assert.Equal("[]", Answers(r, "X", "a(X)"));
        Assert.Equal("[]", Answers(r, "X", "rt(X)"));
        Run(r, "catch(b(_), error(existence_error(_, _), _), true).");
    }

    [Fact]
    public void AModulesOwnClauses_AreTheModules()
    {
        string file = Write("m.pl", ":- module(m, [vals/1, next/0]).\n:- dynamic n/1.\nn(0).\n"
            + "next :- retract(n(X)), Y is X + 1, assertz(n(Y)).\nvals(L) :- findall(X, n(X), L).\n");
        var e = New();
        e.ConsultString($":- use_module('{file}').\n");
        Run(e, "next, next.", "assertz(other:q(7)).", "assertz(other:gone(1)), retract(other:gone(1)).");
        var r = Restored(e);
        Run(r, "vals([2]).", "next, vals([3]).", "\\+ current_predicate(n/1).");
        Assert.Equal("[7]", Answers(r, "X", "other:q(X)"));
        Assert.Equal("[]", Answers(r, "X", "other:gone(X)"));
    }

    [Fact]
    public void AFileReloaded_IsThereOnce()
    {
        string file = Write("a.pl", "p(1).\np(2).\n");
        var e = New();
        e.ConsultFile(file);
        File.WriteAllText(file, "p(2).\np(3).\np(4).\n");
        e.ReconsultFile(file);
        Assert.Equal("[2, 3, 4]", Answers(e, "X", "p(X)"));
        Assert.Equal("[2, 3, 4]", Answers(Restored(e), "X", "p(X)"));
    }

    // The state holds the text of every file, those another one loads or
    // includes too.
    [Fact]
    public void TheFiles_AreNotNeeded()
    {
        Directory.CreateDirectory(At("sub"));
        Write("sub/lib.pl", ":- module(lib, [twice/2, op(700, xfx, ==>>)]).\n:- include(part).\ntwice(X, Y) :- Y is X * k.\n"
            .Replace("X * k", "X * 2"));
        Write("sub/part.pl", "part(1).\n");
        Write("more.pl", "more(1).\nmore(2).\n");
        string main = Write("main.pl",
            ":- use_module('sub/lib').\n:- ensure_loaded(more).\n:- include('sub/part').\nq(X ==>> Y) :- twice(X, Y).\n");
        var e = New();
        e.ConsultFile(main);
        byte[] state = e.SaveStateToBytes();
        void Check(PrologEngine r)
        {
            Run(r, "q(3 ==>> 6).");
            Assert.Equal("[1, 2]", Answers(r, "X", "more(X)"));
            Assert.Equal("[1]", Answers(r, "X", "part(X)"));
            Assert.Equal("[1]", Answers(r, "X", "lib:part(X)"));
        }
        Check(e);
        var there = New();
        there.RestoreStateFromBytes(state);
        Check(there);

        Directory.Delete(At("sub"), recursive: true);
        File.Delete(At("more.pl"));
        File.Delete(main);
        var gone = New();
        gone.RestoreStateFromBytes(state);
        Check(gone);
        Check(Restored(gone));
    }

    // The engine holds the saved text: a file with another one is loaded when asked for.
    [Fact]
    public void AFileChangedSinceTheSave_IsLoadedWhenItIsAskedFor()
    {
        string file = Write("a.pl", "p(1).\n");
        var e = New();
        e.ConsultFile(file);
        byte[] state = e.SaveStateToBytes();
        var same = New();
        same.RestoreStateFromBytes(state);
        Run(same, "assertz(mark(1)).", $"ensure_loaded('{file}').");
        Assert.Equal("[1]", Answers(same, "X", "p(X)"));
        File.WriteAllText(file, "p(2).\n");
        var r = New();
        r.RestoreStateFromBytes(state);
        Assert.Equal("[1]", Answers(r, "X", "p(X)"));
        Run(r, $"ensure_loaded('{file}').");
        Assert.Equal("[2]", Answers(r, "X", "p(X)"));
    }

    // A clause of a multifile predicate stays its source's: a reload of the
    // source takes it back.
    [Fact]
    public void AMultifileClause_IsItsSourcesAfterTheRestore()
    {
        string a = Write("a.pl", ":- multifile hook/1.\nhook(a).\n");
        string b = Write("b.pl", ":- multifile hook/1.\nhook(b).\n");
        var e = New();
        e.ConsultFile(a);
        e.ConsultFile(b);
        Run(e, "assertz(hook(c)).");
        var r = Restored(e);
        Assert.Equal("[a, b, c]", Answers(r, "X", "hook(X)"));
        File.WriteAllText(a, ":- multifile hook/1.\nhook(d).\n");
        r.ReconsultFile(a);
        Assert.Equal("[b, c, d]", Answers(r, "X", "hook(X)"));
    }

    // A library the host or a goal loaded comes back; over an engine that had
    // it, too.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ALibraryLoadedOutsideASource_ComesBack(bool byGoal, bool overAUsedEngine)
    {
        string file = Write("own.pl", ":- module(own, [f/1, g/1]).\nf(1).\ng(2).\n");
        var e = New();
        if (byGoal) Run(e, "use_module(library(clpfd)).");
        else e.UseClpfd();
        Run(e, $"use_module('{file}', [g/1]).", $"use_module('{file}', [g/1]).");
        e.ConsultString("s(X) :- X in 1..5, X #> 3, label([X]).\n");
        PrologEngine? used = null;
        if (overAUsedEngine)
        {
            used = New();
            used.UseClpfd();
            used.ConsultFile(file);
            Run(used, "X in 1..3, X #> 2.");
        }
        var r = Restored(e, used);
        Assert.Equal("[4, 5]", Answers(r, "X", "s(X)"));
        Run(r, "X in 1..3, X #> 2, X == 3.", "g(2).", "catch(f(_), error(existence_error(_, _), _), true).");
        Assert.Equal("[4, 5]", Answers(Restored(r), "X", "s(X)"));
    }

    // Hot code, a table, an operator, a declaration and a library of the
    // program before: none is in the restored one.
    [Fact]
    public void NothingOfTheProgramBefore_IsLeft()
    {
        var before = New();
        before.UseClpfd();
        before.ConsultString(":- op(700, xfx, ===>).\n:- table t/1.\nt(1).\n:- dynamic d/1.\nd(1).\n"
            + "k(X) :- l(X).\nl(old).\nloop(0) :- !.\nloop(N) :- k(_), M is N - 1, loop(M).\n:- public loop/1.\nm2:own(1).\n"
            + "select(a, b, c).\n");
        Run(before, "loop(20000), t(_), assertz(rt(1)).");
        var e = New();
        e.ConsultString("k(X) :- l(X).\nl(new).\n:- table t/1.\nt(2).\nloop(0).\nloop(N) :- N > 0, k(new), M is N - 1, loop(M).\n");
        var r = Restored(e, before);
        Assert.Equal("[new]", Answers(r, "X", "k(X)"));
        Assert.Equal("[2]", Answers(r, "X", "t(X)"));
        Run(r, "loop(20000).", "select(X, [1], []), X == 1.",
            "\\+ current_op(_, _, ===>).", "\\+ current_op(_, _, #>).",
            "catch(d(_), error(existence_error(_, _), _), true).", "catch(rt(_), error(existence_error(_, _), _), true).",
            "catch(m2:own(_), error(existence_error(_, _), _), true).", "catch('#>'(_, 1), error(existence_error(_, _), _), true).");
        // Its libraries load again.
        Run(r, "use_module(library(clpfd)).");
        Run(r, "X in 1..3, X #> 2, X == 3.");
    }

    // Every table of the engine is as in a new one: a registry of the program
    // added to PrologEngine has to be cleared by ResetProgram. The ones named
    // here are caches that hold nothing the next query would take as true.
    [Fact]
    public void ARestoredEngine_HoldsWhatANewOneHolds()
    {
        string[] caches =
        {
            "_liveInterps", "_staticLayout", "_nonTerminalFunctorsCache",
            "_globalStaticHeadFunctorsCache", "_headGivers", "_globalHeadGivers", "_nonTerminalGivers",
            "_libraryDirs", "_moduleDefinedHeadsCache", "_moduleMangledCache",
            "_breakpointRecords", "_localsByManifest",
        };
        string file = Write("m.pl", ":- module(m, [q/1, op(700, xfx, ==>>)]).\n:- use_module(library(lists)).\n"
            + ":- dynamic n/1.\nn(1).\nq(X) :- n(X).\n:- meta_predicate mm(0).\nmm(G) :- call(G).\n");
        var used = New();
        used.UseClpfd();
        used.ConsultString(":- op(700, xfx, ===>).\n:- multifile h/1.\nh(1).\n:- dynamic d/1.\nd(1).\n:- discontiguous z/1.\nz(1).\n"
            + "select(a, b, c).\nm2:k(1).\n:- public sel/1.\nsel(1).\n:- use_module(library(coroutining)).\n"
            + "loop(0) :- !.\nloop(N) :- M is N - 1, loop(M).\n:- table t/1.\nt(1).\n");
        used.ConsultFile(file);
        Run(used, "loop(20000), d(_), assertz(rt(1)), assertz(zz:w(1)), t(_), abolish(d/1).");
        Assert.NotEqual(Counts(New()), Counts(used));

        var restored = Restored(New(), used);
        Run(restored, "true.");
        var fresh = New();
        Run(fresh, "true.");
        var expected = Counts(fresh);
        var differ = Counts(restored).Where(kv => !caches.Contains(kv.Key) && expected[kv.Key] != kv.Value)
            .Select(kv => $"{kv.Key}: {kv.Value}, new {expected[kv.Key]}");
        Assert.Equal("", string.Join("\n", differ));

        static Dictionary<string, int> Counts(PrologEngine e)
        {
            var counts = new Dictionary<string, int>();
            foreach (var f in typeof(PrologEngine).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (typeof(IEnumerable).IsAssignableFrom(f.FieldType) && f.FieldType != typeof(string) && !f.FieldType.IsArray)
                    counts[f.Name] = f.GetValue(e) is IEnumerable items ? items.Cast<object>().Count() : 0;
            return counts;
        }
    }

    // The rest of the goal that restores calls the restored program: a name
    // that was there with other clauses, of the other kind, or not at all.
    [Theory]
    [InlineData("true.", false)]
    [InlineData("true.", true)]
    [InlineData("loop(20000), t(_).", false)]
    [InlineData("loop(20000), t(_).", true)]
    public void TheGoalThatRestores_GoesOnInTheRestoredProgram(string first, bool fromADynamicRule)
    {
        var saved = New();
        saved.ConsultString(":- use_module(library(clpfd)).\n:- dynamic was_static/1.\nwas_static(dyn).\nwas_dynamic(stat).\n"
            + ":- table t/1.\nt(new).\nhot(new).\nloop(0).\nloop(N) :- N > 0, hot(new), M is N - 1, loop(M).\n"
            + "main(L) :- findall(A-B-C, (was_static(A), was_dynamic(B), t(C)), L).\n"
            + "s(L) :- X in 1..5, X #> 3, findall(X, label([X]), L).\n");
        string state = At("saved.shum");
        saved.SaveState(state);

        var e = New();
        e.ConsultString(":- use_module(library(clpfd)).\n:- dynamic was_dynamic/1.\nwas_dynamic(dyn).\nwas_static(stat).\n"
            + ":- table t/1.\nt(old).\nhot(old).\nloop(0).\nloop(N) :- N > 0, hot(old), M is N - 1, loop(M).\ngone(1).\n"
            + (fromADynamicRule ? ":- dynamic go/2.\n" : "")
            + "go(F, r(R, S, H, G)) :- restore_state(F), ( loop(20000) -> main(R) ; R = none ), s(S), hot(H),\n"
            + "    catch(gone(G), error(E, _), G = E).\n");
        Run(e, first);
        Assert.Equal("[r([dyn-stat-new], [4, 5], new, existence_error(procedure, gone/1))]",
            Answers(e, "X", $"go('{state}', X)"));
        Assert.Equal("[[dyn-stat-new]]", Answers(e, "X", "main(X)"));
        Run(e, "catch(go(_, _), error(existence_error(_, _), _), true).",
            $"restore_state('{state}'), s([4, 5]), assertz(was_static(more)), was_static(more).", "was_static(more).");
    }

    // A linked program restores its own state: its code is a bundle's, which
    // the state does not hold, and it goes on after the restore.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void ALinkedProgram_IsStillThere(bool il, bool stripWam, bool fromPath)
    {
        string source = (":- module(prog, [go/2, save/1, turn/1]).\n:- use_module(library(clpfd)).\n"
            + ":- dynamic score/1.\nscore(0).\n:- initialization((score(N), M is N + 100, retract(score(N)), assertz(score(M)))).\n"
            + "save(F) :- save_state(F).\nturn(N) :- retract(score(_)), assertz(score(N)).\n"
            + "go(F, r(S, L)) :- restore_state(F), ( loop(3000), score(S) -> pick(L) ; L = none ).\n"
            + "loop(0) :- !.\nloop(N) :- step(N, M), loop(M).\nstep(N, M) :- M is N - 1.\n"
            + "pick(L) :- in(X, '..'(1, 4)), '#>'(X, 2), findall(X, label([X]), L).\n");
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(source, "prog") },
            EntryPoints = new[] { new PredicateRef("go", 2), new PredicateRef("save", 1), new PredicateRef("turn", 1) },
            BakePrelude = true, IncludeCompiledIl = il, StripWam = stripWam,
        });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        var bundle = BundleReader.FromBytes(link.Bytes!);
        PrologEngine Start()
        {
            if (!fromPath) return PrologEngine.FromBundle(bundle);
            File.WriteAllBytes(At("prog.shum"), link.Bytes!);
            return PrologEngine.FromBundle(At("prog.shum"));
        }
        var e = Start();
        Assert.Equal("[100]", Answers(e, "S", "prog:score(S)"));
        string state = At("prog.state");
        Run(e, "prog:turn(7).", $"prog:save('{state}').", "prog:turn(8).");
        Assert.Equal("[r(7, [3, 4])]", Answers(e, "X", $"prog:go('{state}', X)"));
        Assert.Equal("[7]", Answers(e, "S", "prog:score(S)"));
        // In another run of it, twice.
        e = Start();
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal("[r(7, [3, 4])]", Answers(e, "X", $"prog:go('{state}', X)"));
            Run(e, "prog:turn(9).");
        }
    }

    // A bundle a goal loaded is loaded again from where it was.
    [Fact]
    public void ABundleAGoalLoaded_IsLoadedAgain()
    {
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(":- module(part, [p/1]).\np(1).\np(2).\n", "part") },
            EntryPoints = Array.Empty<PredicateRef>(), Library = true,
        });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        File.WriteAllBytes(At("part.shum"), link.Bytes!);
        var e = New();
        Run(e, $"consult('{At("part.shum")}').");
        Assert.Equal("[1, 2]", Answers(e, "X", "p(X)"));
        Assert.Equal("[1, 2]", Answers(Restored(e), "X", "p(X)"));
        Assert.Equal("[1, 2]", Answers(Restored(Restored(e)), "X", "p(X)"));
    }

    // What the prelude keeps for itself is no application's data.
    [Fact]
    public void ADynamicOnlyState_AddsTheProgramsClausesAlone()
    {
        const string source = ":- dynamic d/1.\n:- table t/1.\nt(1).\n";
        var e = New();
        e.ConsultString(source);
        Run(e, "t(_), assertz(d(1)), assertz((portray(x) :- write(y))), assertz(z:q(1)).");
        byte[] state = e.SaveStateToBytes(dynamicOnly: true);
        var r = New();
        r.ConsultString(source);
        Run(r, "t(_), assertz(d(0)).");
        r.RestoreStateFromBytes(state);
        Assert.Equal("[0, 1]", Answers(r, "X", "d(X)"));
        Assert.Equal("[1]", Answers(r, "X", "t(X)"));
        Assert.Equal("[1]", Answers(r, "X", "z:q(X)"));
        Assert.Equal("[y]", Answers(r, "Y", "clause(portray(x), write(Y))"));
    }
}
