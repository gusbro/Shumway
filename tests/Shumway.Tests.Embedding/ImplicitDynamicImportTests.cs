using System;
using System.Collections.Generic;
using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-038 (sixth amendment): a literal <c>assertz</c> of a name the
/// text imports reaches the import, and so do the text's calls of the name,
/// the top level's and the calls qualified with the text's module, whichever
/// was read first. The text is a file of <c>user</c>, a <c>:- module/1</c>
/// module or a <c>:- module/2</c> one, on Tier-0 and on Tier-1.</summary>
public sealed class ImplicitDynamicImportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-idi-{Guid.NewGuid():N}");

    public ImplicitDynamicImportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private const string Dep = @"
:- module(dep, [dp/1, sp/1]).
:- dynamic(dp/1).
dp(a).
sp(s).";

    private const string Adder = @"
add(X) :- assertz(dp(X)).
seen(R) :- findall(X, dp(X), R).
adds(X) :- assertz(sp(X)).
seens(R) :- findall(X, sp(X), R).
addn(X) :- assertz(np(X)).
seenn(R) :- findall(X, np(X), R).";

    private const string LegacyHeader = @"
:- module(adder).
:- public(add/1). :- public(seen/1). :- public(adds/1).
:- public(seens/1). :- public(addn/1). :- public(seenn/1).";

    // A module/2 text does not see what user imports: it imports dep itself.
    private const string ModernHeader = @"
:- module(adder, [add/1, seen/1, adds/1, seens/1, addn/1, seenn/1]).
:- use_module('{0}').";

    public static IEnumerable<object[]> Shapes()
    {
        foreach (string text in new[] { "user", "module/1", "module/2" })
            foreach (bool importFirst in new[] { true, false })
                foreach (bool tier1 in new[] { false, true })
                    yield return new object[] { text, importFirst, tier1 };
    }

    // The module a call qualified with the text's module names.
    private static string Module(string text) => text == "user" ? "user" : "adder";

    private PrologEngine Loaded(string text, bool importFirst, bool tier1)
    {
        string dep = Path.Combine(_dir, "dep.pl").Replace('\\', '/');
        string adder = Path.Combine(_dir, "adder.pl").Replace('\\', '/');
        File.WriteAllText(dep, Dep + "\n");
        string header = text switch
        {
            "module/1" => LegacyHeader,
            "module/2" => string.Format(ModernHeader, dep),
            _ => "",
        };
        File.WriteAllText(adder, header + Adder + "\n");
        var e = new PrologEngine();
        if (!tier1) e.IlPromotion.Threshold = 0;
        if (!importFirst) e.ConsultFile(adder);
        e.ConsultString($":- use_module('{dep}').");
        if (importFirst) e.ConsultFile(adder);
        return e;
    }

    private static string Answer(PrologEngine e, string query)
    {
        var r = e.Query($"catch(({query}), error(E, _), R = err(E)), term_to_atom(R, S).");
        Assert.True(r.Success, query);
        return r.Bindings["S"].ToString()!;
    }

    // The text's caller of the import on Tier-1 before anything is asserted.
    // A predicate of a module, user included, is promoted under the module's
    // name; a public one of the module/1 text under the bare one.
    private static void Compile(PrologEngine e, string text, string caller)
    {
        Assert.True(e.Query($"forall(between(1, 3000, _), catch({caller}(_), _, true)).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        int name = AtomTable.Intern(caller, permanent: true).Id;
        int fid = text == "module/1"
            ? FunctorTable.Intern(name, 1)
            : ModuleQualify.Mangle(AtomTable.Intern(Module(text), permanent: true).Id, name, 1);
        Assert.True(e.IlPromotion.IsPromoted(fid), $"{caller}/1 did not promote");
    }

    // The import as each kind of call reaches it: the text's caller, the top
    // level, a call qualified with the text's module, written and built.
    private static void Sees(PrologEngine e, string text, string caller, string name, string expected)
    {
        string m = Module(text);
        Assert.Equal(expected, Answer(e, $"{caller}(R)"));
        Assert.Equal(expected, Answer(e, $"findall(X, {name}(X), R)"));
        Assert.Equal(expected, Answer(e, $"findall(X, {m}:{name}(X), R)"));
        Assert.Equal(expected, Answer(e, $"G =.. [{name}, X], findall(X, {m}:G, R)"));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void AnImportedDynamicIsWhatTheTextCallsAndAsserts(string text, bool importFirst, bool tier1)
    {
        var e = Loaded(text, importFirst, tier1);
        if (tier1) Compile(e, text, "seen");
        Sees(e, text, "seen", "dp", "[a]");
        Assert.Equal("added", Answer(e, "add(b), R = added"));
        Sees(e, text, "seen", "dp", "[a,b]");
        Assert.Equal("[a,b]", Answer(e, "findall(X, dep:dp(X), R)"));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void AStaticImportKeepsItsCallsAndRefusesTheAssert(string text, bool importFirst, bool tier1)
    {
        var e = Loaded(text, importFirst, tier1);
        if (tier1) Compile(e, text, "seens");
        Sees(e, text, "seens", "sp", "[s]");
        Assert.Equal("refused",
            Answer(e, "catch(adds(t), error(permission_error(modify, static_procedure, _), _), R = refused)"));
        Sees(e, text, "seens", "sp", "[s]");
    }

    // A name no import provides is marked as before: undefined until the
    // first assert, a dynamic after it.
    [Theory]
    [MemberData(nameof(Shapes))]
    public void ANameNothingImportsIsStillMarked(string text, bool importFirst, bool tier1)
    {
        var e = Loaded(text, importFirst, tier1);
        string m = Module(text);
        Assert.Equal("err(existence_error(procedure,np/1))", Answer(e, "seenn(R)"));
        Assert.Equal("added", Answer(e, "addn(1), R = added"));
        Assert.Equal("[1]", Answer(e, "seenn(R)"));
        Assert.Equal("[1]", Answer(e, $"findall(X, {m}:np(X), R)"));
    }
}
