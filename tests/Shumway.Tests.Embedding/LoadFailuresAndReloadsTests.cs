using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Loads that go wrong, and loads that happen twice. A load that
/// threw does not count as loaded and is tried again; <c>use_module/1</c> as
/// a goal raises what the load raised; a module's file loaded again replaces
/// its dynamic predicates; a conditional directive that does not balance is
/// reported and costs no text; a restored state loads its shims again; a
/// dynamic declaration written for another module keeps that module's
/// clauses.</summary>
public sealed class LoadFailuresAndReloadsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shumway-loads-" + Guid.NewGuid());
    private readonly StringWriter _warnings = new();
    private readonly StringWriter _out = new();

    public LoadFailuresAndReloadsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string File(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, text);
        return path.Replace('\\', '/');
    }

    private PrologEngine Engine()
    {
        var engine = new PrologEngine { Out = _out, Error = TextWriter.Null, Warnings = _warnings };
        engine.ConsultString(@"
            t(Goal) :- ( catch(Goal, error(E, _), (write(E), true)) -> true ; write(fails) ).
            all(T, G) :- findall(T, G, L), write(L).
            ");
        return engine;
    }

    private void Writes(PrologEngine engine, string goal, string written)
    {
        _out.GetStringBuilder().Clear();
        Assert.True(engine.Query($"t(({goal})).").Success, goal);
        Assert.Equal(written, _out.ToString());
    }

    // ----- a load that throws -----

    private const string TwoModules = @"
        :- module(m7, [a/0]).
        :- dynamic d7/1.
        a.
        :- module(n7, []).
        b.
        ";

    [Fact]
    public void ALoadThatThrew_IsTriedAgain_ByEveryWayOfLoading()
    {
        string path = File("m7.pl", TwoModules);
        var engine = Engine();
        Writes(engine, $"catch(consult('{path}'), error(E, _), (write(threw), true))", "threw");
        // What it declared before it threw is not left behind.
        Writes(engine, "catch(m7:d7(_), error(existence_error(_, _), _), (write(unknown), true))", "unknown");
        Writes(engine, "( predicate_property(m7:d7(_), dynamic) -> write(dynamic) ; write(none) )", "none");
        // Asked for again, the load runs again and throws again.
        Writes(engine, $"catch(ensure_loaded('{path}'), error(_, _), (write(threw), true))", "threw");
        Writes(engine, $"catch(use_module('{path}'), error(_, _), (write(threw), true))", "threw");
        // Once the file is right, it loads.
        System.IO.File.WriteAllText(Path.Combine(_dir, "m7.pl"), ":- module(m7, [a/0]).\na.\n");
        Writes(engine, $"use_module('{path}'), a, write(loaded)", "loaded");
    }

    [Fact]
    public void UseModuleAsAGoal_RaisesWhatTheLoadRaised_AndTheDirectiveWarns()
    {
        string path = File("um.pl", ":- module(um, [e/1]).\ne(1).\n:- module(um2, []).\n");
        var engine = Engine();
        Writes(engine, $"catch(use_module('{path}'), error(E, _), (E = system_error(_) -> write(system_error) ; write(E)))",
            "system_error");
        Assert.DoesNotContain("was not loaded", _warnings.ToString());

        // A file that imports it with a directive goes on, with a warning.
        string importer = File("imp.pl", $":- use_module('{path}').\nafter(1).\n");
        Writes(engine, $"consult('{importer}'), after(X), write(X)", "1");
        Assert.Contains("um was not loaded", _warnings.ToString().Replace(path, "um"));
    }

    // ----- a module's file loaded again -----

    private const string Stateful = @"
        :- module(st, [a/1]).
        a(1).
        :- dynamic st/1.
        st(0).
        ";

    [Fact]
    public void AModulesFileLoadedAgain_ReplacesItsDynamicPredicates()
    {
        string path = File("st.pl", Stateful);
        var engine = Engine();
        Writes(engine, $"consult('{path}'), assertz(st:st(5)), consult('{path}'), all(X, st:st(X))", "[0]");
        Writes(engine, $"assertz(st:st(6)), all(X, st:st(X))", "[0,6]");
        Writes(engine, $"reconsult('{path}'), all(X, st:st(X))", "[0]");
        // What an assert alone made stays: no load declared it.
        Writes(engine, $"assertz(st:tmp(1)), consult('{path}'), all(X, st:tmp(X))", "[1]");
        // The text no longer has it: it is gone.
        System.IO.File.WriteAllText(Path.Combine(_dir, "st.pl"), ":- module(st, [a/1]).\na(1).\n");
        Writes(engine, $"consult('{path}'), st:st(_)", "existence_error(procedure,st/1)");
        Writes(engine, "( predicate_property(st:st(_), dynamic) -> write(dynamic) ; write(none) )", "none");
    }

    [Fact]
    public void LoadedAgainWithNoQueryRunning_TheSame()
    {
        string path = File("st.pl", Stateful);
        var engine = Engine();
        engine.ConsultFile(path);
        Assert.True(engine.Query("assertz(st:st(5)).").Success);
        engine.ConsultFile(path);
        Writes(engine, "all(X, st:st(X))", "[0]");
    }

    // ----- conditional directives that do not balance -----

    [Fact]
    public void AnIfAnIncludedFileLeavesOpen_IsClosedAtItsEnd_WithAWarning()
    {
        File("incif_inner.pl", ":- if(fail).\nnever(1).\n");
        string path = File("incif.pl", "k(1).\n:- include(incif_inner).\nk(2).\nk(3).\n");
        var engine = Engine();
        Writes(engine, $"consult('{path}'), all(X, k(X))", "[1,2,3]");
        Assert.Contains("incif_inner.pl: ends with an ':- if'", _warnings.ToString());
    }

    [Fact]
    public void ATextThatEndsInsideAnIf_SaysSo()
    {
        string path = File("openif.pl", "k(1).\n:- if(true).\nk(2).\n");
        var engine = Engine();
        Writes(engine, $"consult('{path}'), all(X, k(X))", "[1,2]");
        Assert.Contains("openif.pl: ends with an ':- if'", _warnings.ToString());
    }

    [Fact]
    public void AnElseOrAnEndifWithNoIf_IsReportedAndIgnored()
    {
        string path = File("stray.pl", "k(1).\n:- endif.\nk(2).\n:- else.\nk(3).\n");
        var engine = Engine();
        Writes(engine, $"consult('{path}'), all(X, k(X))", "[1,2,3]");
        string warnings = _warnings.ToString();
        Assert.Contains("stray.pl:2: ':- endif' with no ':- if'", warnings);
        Assert.Contains("stray.pl:4: ':- else' with no ':- if'", warnings);
    }

    [Fact]
    public void BalancedConditionals_SayNothing()
    {
        File("bal_inner.pl", ":- if(true).\ninner(1).\n:- else.\ninner(2).\n:- endif.\n");
        string path = File("bal.pl", ":- if(fail).\nk(0).\n:- elif(true).\nk(1).\nk(2).\n:- include(bal_inner).\n:- endif.\nafter(3).\n");
        var engine = Engine();
        Writes(engine, $"consult('{path}'), all(X, k(X)), all(Y, inner(Y)), all(Z, after(Z))", "[1,2][1][3]");
        Assert.DoesNotContain(":- if", _warnings.ToString());
        Assert.DoesNotContain(":- endif", _warnings.ToString());
    }

    // The separate compiler keeps the clauses a consult keeps, and says the same.
    [Fact]
    public void TheSeparateCompiler_ReportsThemTheSame()
    {
        File("cinner.pl", ":- if(fail).\nnever(1).\n");
        string path = File("croot.pl", ":- public k/1.\nk(1).\n:- include(cinner).\nk(2).\n:- endif.\nk(3).\n:- if(true).\n");
        var result = ShmoCompiler.TryCompileFile(path, ShmoBuildMode.Release);
        Assert.Empty(result.Errors);
        Assert.NotNull(result.Object);
        var texts = new System.Collections.Generic.List<string>();
        foreach (var w in result.Warnings) texts.Add((w.File is null ? "" : Path.GetFileName(w.File) + ": ") + w.Message);
        Assert.Contains(texts, t => t.StartsWith("cinner.pl: ends with an ':- if'"));
        Assert.Contains(texts, t => t.Contains("':- endif' with no ':- if'"));
        Assert.Contains(texts, t => t.StartsWith("ends with an ':- if'"));
        // The three clauses are there: none was dropped with the open if.
        var bytes = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { result.Object! },
            EntryPoints = new[] { new PredicateRef("k", 1) },
            BakePrelude = true,
        }).Bytes!;
        var engine = PrologEngine.FromBundle(BundleReader.FromBytes(bytes));
        Assert.True(engine.Query("findall(X, k(X), L), L == [1,2,3].").Success);
    }

    // ----- a restored state, and a declaration for another module -----

    [Fact]
    public void ARestoredState_LoadsADialectShimAgain()
    {
        var engine = Engine();
        Assert.True(engine.Query("use_module(library(swi)), nb_setarg(1, f(a), b).").Success);
        byte[] state = engine.SaveStateToBytes();
        engine.RestoreStateFromBytes(state);
        Assert.True(engine.Query("use_module(library(swi)), nb_setarg(1, f(a), b).").Success);
    }

    [Fact]
    public void ADynamicDeclarationForAnotherModule_KeepsThatModulesClauses()
    {
        var engine = Engine();
        engine.ConsultString(":- module(pm, [pq/1]).\np(1).\np(2).\npq(L) :- findall(X, p(X), L).\n");
        engine.ConsultString(":- dynamic pm:p/1.\n");
        Writes(engine, "pq(L), write(L)", "[1,2]");
        Writes(engine, "assertz(pm:p(3)), pq(L), write(L)", "[1,2,3]");
        Writes(engine, "retract(pm:p(1)), pq(L), write(L)", "[2,3]");
    }
}
