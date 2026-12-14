using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, clause selection amendment: the setup after a goal that
/// loaded code puts the load's predicates into the address maps the queries
/// read. With no query open on the buffer the maps in use take them, at the
/// cost of what was loaded. A query still open reads those maps, and keeps
/// them: the host takes new ones.</summary>
public sealed class AdoptedLoadMapsTests : LoadInAGoalBase
{
    private const string Base = @"r(1).
r(2).
";

    private const string Fresh = @"fresh(a, 1).
fresh(b, 2).
fresh(c, 3).
fresh(d, 4).
";

    private PrologEngine Linked(params string[] files)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "fresh.pl", Fresh, "w.pl", Both });
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Probe);
        e.ConsultFile(Path.Combine(CaseDir, "base.pl"));
        foreach (string f in files) e.ConsultFile(Path.Combine(CaseDir, f));
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    [Fact]
    public void WithNoQueryOpen_TheMapsInUseTakeTheLoad()
    {
        var e = Linked();
        long copies = e.AdoptionMapCopies, adopted = e.LoadsAdopted, layouts = e.PersistentInvalidations;
        var addresses = e._persistentAddressBaseCache;
        var byAddress = e._persistentPredsByAddressCache;
        Assert.Equal("[1,2,3,4]", Answer(e, $"consult('{Dir}/fresh.pl'), findall(V, fresh(_, V), R)"));
        Assert.Equal("[2]", Answer(e, "findall(V, fresh(b, V), R)"));
        Assert.Equal(adopted + 1, e.LoadsAdopted);
        Assert.Equal(copies, e.AdoptionMapCopies);
        Assert.Same(addresses, e._persistentAddressBaseCache);
        Assert.Same(byAddress, e._persistentPredsByAddressCache);
        Assert.Equal("[1,2,3,4]", Answer(e, "findall(V, fresh(_, V), R)"));
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    [Fact]
    public void AQueryStillOpen_KeepsTheMapsItReads()
    {
        var e = Linked();
        long copies = e.AdoptionMapCopies, adopted = e.LoadsAdopted;
        var addresses = e._persistentAddressBaseCache;
        using var open = e.QueryAll("member(X, [1, 2, 3]), catch(fresh(b, V), _, V = none).").GetEnumerator();
        Assert.True(open.MoveNext());
        Assert.Equal("none", open.Current.Bindings["V"].ToString());

        Assert.True(e.Query($"consult('{Dir}/fresh.pl').").Success);
        Assert.Equal("[2]", Answer(e, "findall(V, fresh(b, V), R)"));
        Assert.Equal(adopted + 1, e.LoadsAdopted);
        Assert.Equal(copies + 1, e.AdoptionMapCopies);
        Assert.NotSame(addresses, e._persistentAddressBaseCache);

        // The open query goes on in the program it was set up with.
        Assert.True(open.MoveNext());
        Assert.Equal("none", open.Current.Bindings["V"].ToString());
        Assert.True(open.MoveNext());
        Assert.Equal("none", open.Current.Bindings["V"].ToString());
        Assert.False(open.MoveNext());
        Assert.Equal("[2]", Answer(e, "findall(V, fresh(b, V), R)"));
    }

    private const string Both = @":- module(w, [p/1, k/1]).
p(X) :- user:r(X).
k(X) :- user:r(X).
";

    private const string OnlyK = @":- module(w, [k/1]).
k(X) :- user:r(X).
";

    // A predicate a load withdraws leaves the predicates by address.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWithdrawnPredicate_LeavesTheMapsInUse_UnlessAQueryReadsThem(bool aQueryIsOpen)
    {
        var e = Linked("w.pl");
        Assert.Equal("[1,2]", Answer(e, "findall(X, w:p(X), R)"));
        long adopted = e.LoadsAdopted;
        var byAddress = e._persistentPredsByAddressCache!;
        int before = byAddress.Count;
        using var open = aQueryIsOpen ? e.QueryAll("member(X, [1, 2]).").GetEnumerator() : null;
        if (open is not null) Assert.True(open.MoveNext());

        WriteFiles(new[] { "w.pl", OnlyK });
        Assert.Equal("[1,2]", Answer(e, $"consult('{Dir}/w.pl'), findall(X, w:k(X), R)"));
        Assert.Equal("[1,2]", Answer(e, "findall(X, w:k(X), R)"));
        Assert.Equal(adopted + 1, e.LoadsAdopted);
        Assert.Equal(aQueryIsOpen, !ReferenceEquals(byAddress, e._persistentPredsByAddressCache));
        // The open query's map holds the predicate still.
        if (aQueryIsOpen) Assert.Equal(before, byAddress.Count);
    }

    // A dynamic predicate a goal makes with assert joins the maps at the next setup.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APredicateAGoalMade_JoinsTheMapsInUse_UnlessAQueryReadsThem(bool aQueryIsOpen)
    {
        var e = Linked();
        long adopted = e.GoalTrampolinesAdopted, layouts = e.PersistentInvalidations;
        var addresses = e._persistentAddressBaseCache!;
        int before = addresses.Count;
        using var open = aQueryIsOpen ? e.QueryAll("member(X, [1, 2]).").GetEnumerator() : null;
        if (open is not null) Assert.True(open.MoveNext());

        Assert.True(e.Query("assertz(made(1)).").Success);
        Assert.True(e.Query("made(X), X == 1.").Success);
        Assert.Equal(adopted + 1, e.GoalTrampolinesAdopted);
        Assert.Equal(aQueryIsOpen, !ReferenceEquals(addresses, e._persistentAddressBaseCache));
        if (aQueryIsOpen) Assert.Equal(before, addresses.Count);
        Assert.Equal(layouts, e.PersistentInvalidations);
    }
}
