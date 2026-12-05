using System.Collections.Generic;
using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Core;

/// <summary>ADR-056 (amendment of 2026-12-05): an alias is a second name of
/// an entry, read after the definitions and not at all by
/// <see cref="LayeredIntMap{TValue}.TryGetDefined(int, out TValue)"/>.</summary>
public class LayeredIntMapTests
{
    private static LayeredIntMap<int> Map(
        Dictionary<int, int>? overlay = null, Dictionary<int, int>? baseMap = null,
        Dictionary<int, int>? baseAliases = null)
        => new(overlay ?? new Dictionary<int, int>(), baseMap ?? new Dictionary<int, int>(), baseAliases);

    [Fact]
    public void AnAliasIsAnEntryAndNotADefinition()
    {
        var map = Map(baseAliases: new() { [7] = 70 });
        map.SetAlias(8, 80);

        foreach (int key in new[] { 7, 8 })
        {
            Assert.True(map.TryGetValue(key, out int value));
            Assert.Equal(key * 10, value);
            Assert.Equal(key * 10, map[key]);
            Assert.True(map.ContainsKey(key));
            Assert.False(map.TryGetDefined(key, out _));
        }
    }

    [Fact]
    public void ADefinitionIsFoundBothWays()
    {
        var map = Map(overlay: new() { [1] = 10 }, baseMap: new() { [2] = 20 });

        Assert.True(map.TryGetDefined(1, out int inOverlay));
        Assert.True(map.TryGetDefined(2, out int inBase));
        Assert.Equal((10, 20), (inOverlay, inBase));
        Assert.True(map.TryGetValue(1, out _));
        Assert.True(map.TryGetValue(2, out _));
    }

    [Fact]
    public void ADefinitionHidesAnAliasOfItsKey()
    {
        var map = Map(baseMap: new() { [7] = 1 }, baseAliases: new() { [7] = 70, [9] = 90 });
        map.SetAlias(8, 80);
        map[8] = 2;
        map[9] = 3;

        Assert.Equal((1, 2, 3), (map[7], map[8], map[9]));
        foreach (int key in new[] { 7, 8, 9 })
            Assert.True(map.TryGetDefined(key, out _));
    }

    [Fact]
    public void AnAliasOfTheQueryComesBeforeTheBases()
    {
        var map = Map(baseAliases: new() { [7] = 70 });
        map.SetAlias(7, 71);

        Assert.Equal(71, map[7]);
    }

    [Fact]
    public void AnAliasShowsAgainWhenItsDefinitionGoes()
    {
        var map = Map();
        map.SetAlias(7, 70);
        map[7] = 1;
        Assert.True(map.Remove(7));

        Assert.Equal(70, map[7]);
        Assert.False(map.TryGetDefined(7, out _));
    }

    [Fact]
    public void EachKeyIsCountedAndEnumeratedOnce()
    {
        var map = Map(
            overlay: new() { [1] = 10, [2] = 21 },
            baseMap: new() { [2] = 20, [3] = 30 },
            baseAliases: new() { [3] = 31, [4] = 40, [5] = 50 });
        map.SetAlias(1, 11);
        map.SetAlias(5, 51);
        map.SetAlias(6, 60);

        var expected = new Dictionary<int, int> { [1] = 10, [2] = 21, [3] = 30, [4] = 40, [5] = 51, [6] = 60 };
        Assert.Equal(expected.Count, map.Count);
        var seen = new Dictionary<int, int>();
        foreach (var (key, value) in map) seen.Add(key, value);
        Assert.Equal(expected, seen);
        var keys = new List<int>(map.Keys);
        keys.Sort();
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, keys);
        var values = new List<int>(map.Values);
        values.Sort();
        Assert.Equal(new[] { 10, 21, 30, 40, 51, 60 }, values);
    }

    [Fact]
    public void AKeyWithNeitherIsMissing()
    {
        var map = Map(baseAliases: new() { [7] = 70 });

        Assert.False(map.TryGetValue(1, out _));
        Assert.False(map.TryGetDefined(1, out _));
        Assert.False(map.ContainsKey(1));
        Assert.Throws<KeyNotFoundException>(() => map[1]);
    }

    [Fact]
    public void AMapOfAnotherKindHoldsNoAlias()
    {
        IReadOnlyDictionary<int, int> plain = new Dictionary<int, int> { [1] = 10 };
        IReadOnlyDictionary<int, int> layered = Map(baseAliases: new() { [1] = 10 });

        Assert.True(LayeredIntMap<int>.TryGetDefined(plain, 1, out int value));
        Assert.Equal(10, value);
        Assert.False(LayeredIntMap<int>.TryGetDefined(plain, 2, out _));
        Assert.False(LayeredIntMap<int>.TryGetDefined(layered, 1, out _));
    }
}
