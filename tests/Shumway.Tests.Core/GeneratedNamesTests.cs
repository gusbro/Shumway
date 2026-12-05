using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Core;

/// <summary>ADR-059 (amendment 2026-12-04): the engine names what it
/// generates <c>$shum_...</c> and takes no other name for its own.</summary>
public class GeneratedNamesTests
{
    [Theory]
    [InlineData("$shum_disj_12", "disj")]
    [InlineData("user$$shum_disj_12", "disj")]
    [InlineData("$prelude$$shum_neg_83", "neg")]
    [InlineData("$shum_q_disj_3", "disj")]
    [InlineData("m$$shum_q_catchgoal_7", "catchgoal")]
    public void AHelperHasItsKind(string name, string kind)
    {
        Assert.True(GeneratedNames.Is(name));
        Assert.Equal(kind, GeneratedNames.HelperKind(name));
    }

    [Theory]
    [InlineData("$shum_tbase$path")]
    [InlineData("m$$shum_trec$path")]
    [InlineData("$shum_snapshot$counter")]
    public void WhatIsGeneratedAndNoHelperHasNoKind(string name)
    {
        Assert.True(GeneratedNames.Is(name));
        Assert.Null(GeneratedNames.HelperKind(name));
    }

    // The program's: a leading '$' of its own, the shape helpers had before
    // the prefix, a module's predicate whose own name starts with shum_.
    [Theory]
    [InlineData("$lgt_load_files")]
    [InlineData("user$$lgt_load_files")]
    [InlineData("$disj_12")]
    [InlineData("user$$disj_12")]
    [InlineData("$q$disj_3")]
    [InlineData("foo")]
    [InlineData("my$shum_disj_1x")]
    [InlineData("a_$shum_disj_1")]
    public void AnyOtherNameIsTheProgramsOwn(string name)
    {
        Assert.False(GeneratedNames.Is(name));
        Assert.Null(GeneratedNames.HelperKind(name));
        Assert.False(GeneratedNames.IsOfQuery(name));
    }

    [Fact]
    public void TheNamesTheEngineGives()
    {
        Assert.Equal("$shum_disj_12", GeneratedNames.Helper("disj", 12));
        Assert.Equal("$shum_q_disj_3", GeneratedNames.Helper("disj", 3, ofQuery: true));
        Assert.True(GeneratedNames.IsOfQuery("m$$shum_q_disj_3"));
        Assert.False(GeneratedNames.IsOfQuery("$shum_disj_12"));
        Assert.True(GeneratedNames.IsHelperOfKind("$shum_disj_12", "disj"));
        Assert.False(GeneratedNames.IsHelperOfKind("$shum_disjx_12", "disj"));
        Assert.False(GeneratedNames.IsHelperOfKind("$shum_q_disj_3", "disj"));
    }
}
