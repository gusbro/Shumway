using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under <c>arity_compat</c> a predicate a file does not declare
/// public is the file's own, and has nothing to do with the database
/// predicate of the same name and arity the rest of the program asserts to,
/// retracts from and abolishes: each keeps its clauses, and the file's calls
/// go on running the file's.</summary>
public sealed class ArityLocalAndDatabaseNameTests
{
    // tag/3 is not public: the file's own.
    private const string Owner = @"
        :- public first_tag/1, own_tags/1.
        first_tag(M) :- tag(eng, yes, M).
        own_tags(L) :- findall(M, tag(_, yes, M), L).
        tag(eng, yes, 'Y').
        tag(_, yes, 'S').
        ";

    // tag/3 here is the database's.
    private const string Database = @"
        :- extrn tag/3:interp.
        :- public add_tag/1, drop_tags/0, tags/1.
        add_tag(X) :- assert(tag(1, 2, 3)), tag(X, _, _).
        drop_tags :- abolish(tag/3).
        tags(L) :- findall(A-B-C, tag(A, B, C), L).
        ";

    // No declaration of tag/3 at all: the file empties the database
    // predicate before it fills it, as a program does at the start of a run.
    private const string Undeclared = @"
        :- public rebuild/1.
        rebuild(L) :-
            abolish(tag/3),
            assert(tag(1, a, x)), assert(tag(2, b, y)),
            findall(K, tag(K, _, _), L).
        ";

    private static PrologEngine Linked(bool ownerFirst, string database = Database, params string[] entries)
    {
        var sources = ownerFirst
            ? new[] { ("owner", Owner), ("database", database) }
            : new[] { ("database", database), ("owner", Owner) };
        var objects = sources.Select(m =>
        {
            var r = ShmoCompiler.TryCompileSource(m.Item2, m.Item1, arityCompat: true);
            Assert.True(r.Success, string.Join("; ", r.Errors));
            return r.Object!;
        }).ToArray();
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = objects,
            EntryPoints = (entries.Length > 0 ? entries
                    : new[] { "first_tag/1", "own_tags/1", "add_tag/1", "drop_tags/0", "tags/1" })
                .Select(e => new PredicateRef(e.Split('/')[0], int.Parse(e.Split('/')[1]))).ToArray(),
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var engine = new PrologEngine();
        engine.LoadBundle(linked.Bundle!);
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheDatabasePredicate_IsAssertedToRetractedFromAndAbolished(bool ownerFirst)
    {
        var engine = Linked(ownerFirst);
        Holds(engine, "add_tag(X), X == 1.");
        Holds(engine, "tags(L), L == [1-2-3].");
        // From the top level too, which names the database's.
        Holds(engine, "assert(tag(4, 5, 6)), tags(L), L == [1-2-3, 4-5-6].");
        Holds(engine, "retract(tag(1, _, _)), tags(L), L == [4-5-6].");
        Holds(engine, "findall(A, tag(A, _, _), L), L == [4].");
        Holds(engine, "drop_tags, tags(L), L == [].");
        Holds(engine, "assert(tag(7, 8, 9)), abolish(tag/3), tags(L), L == [].");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFilesOwnPredicate_KeepsItsClausesAndItsCalls(bool ownerFirst)
    {
        var engine = Linked(ownerFirst);
        Holds(engine, "first_tag(M), M == 'Y', own_tags(L), L == ['Y', 'S'].");
        // With the database's filled, and after it is abolished.
        Holds(engine, "add_tag(_), assert(tag(eng, yes, db)), first_tag(M), M == 'Y', own_tags(L), L == ['Y', 'S'].");
        Holds(engine, "drop_tags, first_tag(M), M == 'Y', own_tags(L), L == ['Y', 'S'].");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADatabasePredicateNoFileDeclares_IsAbolishedAndAssertedTo(bool ownerFirst)
    {
        var engine = Linked(ownerFirst, Undeclared, "first_tag/1", "own_tags/1", "rebuild/1");
        Holds(engine, "rebuild(L), L == [1, 2].");
        // Again, over what the last run left.
        Holds(engine, "rebuild(L), L == [1, 2], own_tags(Own), Own == ['Y', 'S'].");
        Holds(engine, "retract(tag(1, _, _)), findall(K, tag(K, _, _), L), L == [2].");
    }
}
