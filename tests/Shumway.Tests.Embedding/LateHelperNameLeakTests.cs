using System;
using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The late-helper registry's name filter must not swallow user
/// predicates. MetaTransform helpers are '$kind_id' — bare '$shum_disj_12',
/// module-mangled 'mod$$shum_disj_12', always a '$' right before the last
/// segment. A user local like 'test_326' fits the letters_digits shape by
/// accident; registering it (bare, first-compile-wins) leaked it through
/// the module wall, resolving cross-module ahead of the existence_error.</summary>
public sealed class LateHelperNameLeakTests
{
    [Fact]
    public void ShapedLocals_OfAUseModuleDependency_StayPrivate()
    {
        string dir = Path.Combine(Path.GetTempPath(),
            "shumway_lhl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // dep_7/0 matches the helper shape (letters_digits) — before the
            // fix it registered under its bare name and a top-level call ran
            // it despite the module being a use_module dependency.
            File.WriteAllText(Path.Combine(dir, "lhl_dep.pl"), """
                :- module(lhl_dep, [lhl_pub/0]).
                lhl_pub :- dep_7.
                dep_7.
                """);
            File.WriteAllText(Path.Combine(dir, "lhl_top.pl"), """
                :- module(lhl_top, [touch/0]).
                :- use_module('lhl_dep.pl').
                touch :- lhl_pub.
                """);
            var e = new PrologEngine();
            e.ConsultFile(Path.Combine(dir, "lhl_top.pl"));
            Assert.True(e.Query("touch.").Success);
            Assert.True(e.Query(
                "catch((dep_7, fail), error(existence_error(procedure, dep_7/0), _), true).")
                .Success);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ShapedDuplicates_StayPrivate_NotFirstCompileWins()
    {
        // Two modules define dup_1/0 as a private: a bare call reaches
        // neither. The first-compiled module's dup_1 must not register bare
        // in the late-helper registry, or the call silently runs it.
        var e = new PrologEngine();
        e.ConsultString(":- module(lhl_a, []).\ndup_1 :- throw(ran_a).\n");
        e.ConsultString(":- module(lhl_b, []).\ndup_1 :- throw(ran_b).\n");
        Assert.True(e.Query(
            "catch(dup_1, error(existence_error(procedure, dup_1/0), _), true).").Success);
    }

    [Fact]
    public void RealRuntimeAssertHelpers_StillMaterialize()
    {
        // The registry's actual job: a clause asserted with a control
        // construct in its body compiles '$shum_disj_N'-style helpers that other
        // activations materialize on demand. Assert + call across queries.
        var e = new PrologEngine();
        Assert.True(e.Query(
            "assertz((lhl_d(X) :- ( X == a -> true ; X == b ))).").Success);
        Assert.True(e.Query("lhl_d(a).").Success);
        Assert.True(e.Query("lhl_d(b).").Success);
        Assert.False(e.Query("lhl_d(c).").Success);
    }

    // A helper a call links on demand goes at the end of the buffer the next
    // queries use too: the host has to know, or their code goes over it.
    [Fact]
    public void AHelperLinkedByACall_IsPartOfTheHostsBuffer()
    {
        var e = new PrologEngine();
        using var open = e.QueryAll("member(X, [1, 2]).").GetEnumerator();
        Assert.True(open.MoveNext());
        Assert.True(e.Query("assertz((r(Y) :- findall(Z, ((Z = 1 ; Z = 2), Z < Y), [_|_]))).").Success);
        // One the goal has not linked: a helper's code under another name.
        int late = FunctorTable.Intern(AtomTable.Intern("late_one", permanent: true).Id, 0);
        foreach (var helper in new List<CompiledPredicate>(e._runtimeAssertHelperPreds.Values))
            e._runtimeAssertHelperPreds[late] = helper;
        var goal = Assert.Single(e.ChainPatcher.LiveActivations());
        int length = goal.ProgramLength;
        Assert.InRange(goal.ResolveLateHelper!(late), 1, int.MaxValue);
        Assert.True(goal.ProgramLength > length);
        Assert.Equal(goal.ProgramLength, e._persistentLength);
        Assert.Same(goal.CurrentProgram, e._persistentProgram);
        Assert.True(e.Query("atom_codes(abcdef, L), length(L, 6).").Success);
        Assert.True(open.MoveNext());
    }
}
