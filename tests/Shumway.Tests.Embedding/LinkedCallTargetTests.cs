using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Il;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Compiled code calls what the link resolved (ADR-056, amendment
/// of 2026-12-05): a predicate of <c>user</c>'s is not a module's, though its
/// bare name is an alias the meta-calls resolve. A caller of such a name is
/// compiled like any other, and its call finds no predicate, as on Tier-0.
/// Each case runs on Tier-0, in regions and as one method per predicate.
/// Exclusive: the runs of one method per predicate switch the IL compiler's
/// region statics, which every engine in the process reads.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class LinkedCallTargetTests : LoadInAGoalBase
{
    /// <summary>A case: files as name, text pairs, consulted in order; probes
    /// that answer the list of their solutions or <c>err(E)</c>; and two
    /// predicates, <c>module:name/arity</c> or <c>name/arity</c>, that must be
    /// on Tier-1 before the probes: one the case needs there, and the caller
    /// of the name the link leaves unresolved.</summary>
    private sealed record Case(
        string[] Files, string Probes, string Expected, string? Compiled, string? Caller);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        // A local of user is not a legacy module's.
        ["user_local_after_a_legacy_module"] = new(
            new[] { "m.pl", @"
:- module(m).
t(X) :- foo(X).",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, "m:t/1"),

        // The same, the local consulted first.
        ["user_local_before_a_legacy_module"] = new(
            new[] { "user.pl", @"foo(new).",
                "m.pl", @"
:- module(m).
t(X) :- foo(X)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, "m:t/1"),

        // By a call that is not the last: such a caller stays on Tier-0.
        ["user_local_by_a_call_that_is_not_the_last"] = new(
            new[] { "m.pl", @"
:- module(m).
t(X) :- foo(X), X \== old.",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, null),

        // A module with an export list names the call its own: it compiles.
        ["user_local_and_a_module_with_exports"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(X) :- foo(X).",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            "m:t/1", null),

        // user's own code calls its local.
        ["user_calls_its_local"] = new(
            new[] { "user.pl", @"
foo(new).
u(X) :- foo(X)." },
            @"[u(_)]", @"[[u(new)]]", "user:u/1", null),

        // A legacy module calls its own local over user's.
        ["a_legacy_module_calls_its_own_local"] = new(
            new[] { "m.pl", @"
:- module(m).
t(X) :- foo(X).
foo(mine).",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[[m:t(mine)],[foo(new)]]", "m:t/1", null),

        // A legacy module calls a global, a public of another legacy module.
        ["a_legacy_module_calls_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(foo/1).
foo(global).",
                "m.pl", @"
:- module(m).
t(X) :- foo(X)." },
            @"[m:t(_)]", @"[[m:t(global)]]", "m:t/1", null),

        // The clause of a dynamic predicate, compiled as a snapshot.
        ["a_dynamic_clause_calls_a_user_local"] = new(
            new[] { "m.pl", @"
:- module(m).
:- dynamic(dd/1).
dd(X) :- foo(X).",
                "user.pl", @"foo(new)." },
            @"[dd(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, "dd/1"),

        // And one whose call the program holds.
        ["a_dynamic_clause_calls_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(foo/1).
foo(global).",
                "m.pl", @"
:- module(m).
:- dynamic(dd/1).
dd(X) :- foo(X)." },
            @"[dd(_)]", @"[[dd(global)]]", "dd/1", null),

        // The caller is what a region of r/2 would take in as a member.
        ["a_region_member_calls_a_user_local"] = new(
            new[] { "m.pl", @"
:- module(m).
r(a, X) :- t(X).
r(b, none).
t(X) :- foo(X).",
                "user.pl", @"foo(new)." },
            @"[m:r(a,_), m:r(b,_)]", @"[err(existence_error(procedure,foo/1)),[m:r(b,none)]]",
            "m:r/2", "m:t/1"),
    };

    public static IEnumerable<object[]> All()
    {
        foreach (string name in Cases.Keys)
        {
            yield return new object[] { name, "tier0" };
            yield return new object[] { name, "regions" };
            yield return new object[] { name, "methods" };
        }
    }

    public static IEnumerable<object[]> Compiling()
    {
        yield return new object[] { "regions" };
        yield return new object[] { "methods" };
    }

    [Theory]
    [MemberData(nameof(All))]
    public void CompiledCodeCallsWhatTheLinkResolved(string name, string tier)
    {
        var c = Cases[name];
        OnTier(tier, e =>
        {
            for (int i = 0; i < c.Files.Length; i += 2)
                e.ConsultFile(Path.Combine(CaseDir, c.Files[i]));
            if (tier != "tier0")
            {
                Warm(e, c.Probes);
                if (c.Compiled is not null)
                    Assert.True(e.IlPromotion.IsPromoted(Fid(c.Compiled)), $"{c.Compiled} did not promote");
                if (c.Caller is not null)
                    Assert.True(e.IlPromotion.IsPromoted(Fid(c.Caller)), $"{c.Caller} did not promote");
            }
            Assert.Equal(c.Expected, Answer(e, $"outcomes({c.Probes}, R)"));
        }, c.Files);
    }

    /// <summary>A caller compiled before its callee exists reaches it once a
    /// load defines it.</summary>
    [Theory]
    [MemberData(nameof(Compiling))]
    public void ACallerCompiledBeforeItsCalleeReachesItOnceALoadDefinesIt(string tier)
    {
        string[] files =
        {
            "m.pl", @"
:- module(m).
t(X) :- foo(X).",
            "g.pl", @"
:- module(g).
:- public(foo/1).
foo(global).",
        };
        OnTier(tier, e =>
        {
            e.ConsultFile(Path.Combine(CaseDir, "m.pl"));
            Warm(e, "[m:t(_)]");
            Assert.True(e.IlPromotion.IsPromoted(Fid("m:t/1")), "m:t/1 did not promote before the load");
            Assert.Equal("[err(existence_error(procedure,foo/1))]", Answer(e, "outcomes([m:t(_)], R)"));

            e.ConsultFile(Path.Combine(CaseDir, "g.pl"));
            Assert.Equal("[[m:t(global)]]", Answer(e, "outcomes([m:t(_)], R)"));
            Warm(e, "[m:t(_)]");
            Assert.True(e.IlPromotion.IsPromoted(Fid("m:t/1")), "m:t/1 did not promote after the load");
            Assert.Equal("[[m:t(global)]]", Answer(e, "outcomes([m:t(_)], R)"));
        }, files);
    }

    private void OnTier(string tier, System.Action<PrologEngine> run, string[] files)
    {
        bool rc = IlPredicateCompiler.RegionCompile, one = IlPredicateCompiler.OneMemberRegions;
        if (tier == "methods")
        {
            IlPredicateCompiler.RegionCompile = false;
            IlPredicateCompiler.OneMemberRegions = false;
        }
        PrologEngine? e = null;
        try
        {
            Directory.CreateDirectory(CaseDir);
            WriteFiles(files);
            e = new PrologEngine();
            if (tier == "tier0") e.IlPromotion.Threshold = 0;
            e.ConsultString(Probe);
            run(e);
        }
        finally
        {
            e?.IlPromotion.WaitForPendingPromotions(60_000);
            IlPredicateCompiler.RegionCompile = rc;
            IlPredicateCompiler.OneMemberRegions = one;
        }
    }

    private static void Warm(PrologEngine e, string probes)
    {
        Assert.True(e.Query($"warm({probes}).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
    }
}
