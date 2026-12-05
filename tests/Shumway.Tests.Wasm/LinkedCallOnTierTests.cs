using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>The wasm tier's side of ADR-056's amendment of 2026-12-05, as
/// <c>LinkedCallTargetTests</c> is the IL tier's: a module calls a name by
/// functor id, and the bare name of a predicate of <c>user</c>'s is an alias
/// the meta-calls resolve, which such a call does not take. The caller is on
/// the tier and its call finds no predicate, as on Tier-0.</summary>
public sealed class LinkedCallOnTierTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway-linked-call-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private const string Probe = @"
outcome(G, R) :- catch(findall(G, G, R), error(E, _), R = err(E)).
outcomes([], []).
outcomes([G|Gs], [R|Rs]) :- outcome(G, R), outcomes(Gs, Rs).
";

    /// <summary>A case: files as name, text pairs, consulted in order; probes
    /// that answer the list of their solutions or <c>err(E)</c>; and two
    /// predicates that must be on the tier after the probes ran: one the case
    /// needs there, and the caller of the name the link leaves unresolved.</summary>
    private sealed record Case(
        string[] Files, string Probes, string Expected, string? OnTier, string? Caller);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        ["user_local_after_a_legacy_module"] = new(
            new[] { "m.pl", @"
:- module(m).
t(X) :- foo(X).",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, "m:t/1"),

        ["user_local_before_a_legacy_module"] = new(
            new[] { "user.pl", @"foo(new).",
                "m.pl", @"
:- module(m).
t(X) :- foo(X)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, "m:t/1"),

        ["user_local_by_a_call_that_is_not_the_last"] = new(
            new[] { "m.pl", @"
:- module(m).
t(X) :- foo(X), X \== old.",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, "m:t/1"),

        ["user_local_and_a_module_with_exports"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(X) :- foo(X).",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            "m:t/1", null),

        ["user_calls_its_local"] = new(
            new[] { "user.pl", @"
foo(new).
u(X) :- foo(X)." },
            @"[u(_)]", @"[[u(new)]]", "user:u/1", null),

        ["a_legacy_module_calls_its_own_local"] = new(
            new[] { "m.pl", @"
:- module(m).
t(X) :- foo(X).
foo(mine).",
                "user.pl", @"foo(new)." },
            @"[m:t(_), foo(_)]", @"[[m:t(mine)],[foo(new)]]", "m:t/1", null),

        ["a_legacy_module_calls_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(foo/1).
foo(global).",
                "m.pl", @"
:- module(m).
t(X) :- foo(X)." },
            @"[m:t(_)]", @"[[m:t(global)]]", "m:t/1", null),

        ["a_dynamic_clause_calls_a_user_local"] = new(
            new[] { "m.pl", @"
:- module(m).
:- dynamic(dd/1).
dd(X) :- foo(X).",
                "user.pl", @"foo(new)." },
            @"[dd(_), foo(_)]", @"[err(existence_error(procedure,foo/1)),[foo(new)]]",
            null, "dd/1"),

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
    };

    public static IEnumerable<object[]> All()
    {
        foreach (string name in Cases.Keys) yield return new object[] { name };
    }

    [Theory]
    [MemberData(nameof(All))]
    public void AModuleCallsWhatTheLinkResolved(string name)
    {
        var c = Cases[name];
        WriteFiles(c.Files);

        var oracle = new PrologEngine();
        oracle.IlPromotion.Threshold = 0;
        Load(oracle, c.Files);
        Assert.Equal(c.Expected, Answer(oracle, c.Probes));

        var (engine, _, _) = TieredEngine.BuildWithWorld(Probe);
        for (int i = 0; i < c.Files.Length; i += 2)
            engine.ConsultFile(Path.Combine(_dir, c.Files[i]));
        // The first run promotes at each first call; the second runs on what it left.
        Assert.Equal(c.Expected, Answer(engine, c.Probes));
        Assert.Equal(c.Expected, Answer(engine, c.Probes));
        if (c.OnTier is not null)
            Assert.True(engine.IlPromotion.IsPromoted(Fid(c.OnTier)), $"{c.OnTier} is not on the tier");
        if (c.Caller is not null)
            Assert.True(engine.IlPromotion.IsPromoted(Fid(c.Caller)), $"{c.Caller} is not on the tier");
    }

    /// <summary>A caller on the tier before its callee exists reaches it once
    /// a load defines it.</summary>
    [Fact]
    public void ACallerOnTheTierBeforeItsCalleeReachesItOnceALoadDefinesIt()
    {
        WriteFiles(new[]
        {
            "m.pl", @"
:- module(m).
t(X) :- foo(X).",
            "g.pl", @"
:- module(g).
:- public(foo/1).
foo(global).",
        });
        var (engine, _, _) = TieredEngine.BuildWithWorld(Probe);
        engine.ConsultFile(Path.Combine(_dir, "m.pl"));
        Assert.Equal("[err(existence_error(procedure,foo/1))]", Answer(engine, "[m:t(_)]"));
        Assert.Equal("[err(existence_error(procedure,foo/1))]", Answer(engine, "[m:t(_)]"));
        Assert.True(engine.IlPromotion.IsPromoted(Fid("m:t/1")), "m:t/1 is not on the tier before the load");

        engine.ConsultFile(Path.Combine(_dir, "g.pl"));
        Assert.Equal("[[m:t(global)]]", Answer(engine, "[m:t(_)]"));
        Assert.Equal("[[m:t(global)]]", Answer(engine, "[m:t(_)]"));
        Assert.True(engine.IlPromotion.IsPromoted(Fid("m:t/1")), "m:t/1 is not on the tier after the load");
    }

    private void WriteFiles(string[] pairs)
    {
        Directory.CreateDirectory(_dir);
        for (int i = 0; i < pairs.Length; i += 2)
            File.WriteAllText(Path.Combine(_dir, pairs[i]), pairs[i + 1] + "\n");
    }

    private void Load(PrologEngine e, string[] pairs)
    {
        e.ConsultString(Probe);
        for (int i = 0; i < pairs.Length; i += 2)
            e.ConsultFile(Path.Combine(_dir, pairs[i]));
    }

    private static string Answer(PrologEngine e, string probes)
    {
        var r = e.Query($"outcomes({probes}, R), term_to_atom(R, S).");
        Assert.True(r.Success, probes);
        return r.Bindings["S"].ToString()!;
    }

    // module:name/arity, or name/arity for a predicate under its bare name.
    private static int Fid(string spec)
    {
        int colon = spec.IndexOf(':'), slash = spec.LastIndexOf('/');
        int name = AtomTable.Intern(spec.Substring(colon + 1, slash - colon - 1), permanent: true).Id;
        int arity = int.Parse(spec.Substring(slash + 1));
        if (colon < 0) return FunctorTable.Intern(name, arity);
        int module = AtomTable.Intern(spec.Substring(0, colon), permanent: true).Id;
        return ModuleQualify.Mangle(module, name, arity);
    }
}
