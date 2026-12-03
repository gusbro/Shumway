using System.Collections.Generic;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>An answer's residual goals come from the projection the engine
/// runs between the answer and the host: here with the query's predicate in
/// a wasm module, and backtracking into it for the next answer.</summary>
public sealed class ResiduesWasmTests
{
    private const string Corpus = """
        :- use_module(library(coroutining)).
        :- public held/2.
        held(X, Y) :- freeze(X, true), Y = f(X).
        held(1, 2).
        """;

    [Fact]
    public void EachAnswerOfAWasmPredicateHasItsOwnResidues()
    {
        var (engine, members) = TieredEngine.Build(Corpus);
        Assert.True(engine.Query(@"held(_, _).").Success);
        // A predicate joins the module on its first call.
        Assert.Contains(members, m =>
        {
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(m.Predicate.FunctorId);
            return arity == 2 && (Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "").EndsWith("held");
        });

        var residues = new List<string>();
        foreach (Solution s in engine.QueryAll(@"held(A, B)."))
            residues.Add(s.Residues.IsEmpty ? "none" : s.Residues.ToString());
        Assert.Equal(2, residues.Count);
        Assert.Contains("freeze(A", residues[0]);
        Assert.Equal("none", residues[1]);
    }
}
