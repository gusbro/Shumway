using Shumway.Core;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>The resume table's own behaviour, before anything reads it from
/// wasm. Small enough to state exhaustively, and worth stating: everything
/// later in the arc trusts these rows.</summary>
public sealed class ResumeTableTests
{
    [Fact]
    public void AMarkerRoundTrips()
    {
        var t = new WasmResumeTable(16);
        int m = Activation.EncodeResumeMarker(4242, 0x1000);
        t.Set(m, moduleId: 3, cursor: 77);
        Assert.True(t.TryGet(m, out int mod, out int cur));
        Assert.Equal(3, mod);
        Assert.Equal(77, cur);
    }

    /// <summary>Cursor 0 is a real cursor — the first leader of a module — so
    /// "absent" cannot be encoded as a zero cursor.</summary>
    [Fact]
    public void CursorZeroIsNotMistakenForAbsent()
    {
        var t = new WasmResumeTable(16);
        int m = Activation.EncodeResumeMarker(4243, 0x2000);
        t.Set(m, moduleId: 0, cursor: 0);
        Assert.True(t.TryGet(m, out int mod, out int cur));
        Assert.Equal(0, mod);
        Assert.Equal(0, cur);
    }

    [Fact]
    public void AnUnsetMarkerDoesNotResolve()
    {
        var t = new WasmResumeTable(16);
        Assert.False(t.TryGet(Activation.EncodeResumeMarker(4244, 0x3000), out _, out _));
    }

    /// <summary>A marker past the table is newer than it: the safe answer is
    /// "not here", never an out-of-range read.</summary>
    [Fact]
    public void AMarkerPastTheTableDoesNotResolve()
    {
        var t = new WasmResumeTable(4);
        Assert.False(t.TryGet(Activation.ResumeMarkerBase + 1_000_000, out _, out _));
    }

    [Fact]
    public void SettingPastTheEndGrowsTheTable()
    {
        var t = new WasmResumeTable(4);
        int before = t.Length;
        // Reach for a marker well past the initial rows.
        int m = Activation.ResumeMarkerBase + 500;
        t.Set(m, moduleId: 1, cursor: 5);
        Assert.True(t.Length > before);
        Assert.True(t.TryGet(m, out int mod, out int cur));
        Assert.Equal(1, mod);
        Assert.Equal(5, cur);
    }

    /// <summary>Eviction forgets one module's rows and only that module's.
    /// </summary>
    [Fact]
    public void ClearingOneModuleLeavesTheOthers()
    {
        var t = new WasmResumeTable(64);
        int mine = Activation.EncodeResumeMarker(4245, 0x4000);
        int theirs = Activation.EncodeResumeMarker(4246, 0x5000);
        t.Set(mine, moduleId: 2, cursor: 11);
        t.Set(theirs, moduleId: 7, cursor: 22);

        t.ClearModule(2);
        Assert.False(t.TryGet(mine, out _, out _));
        Assert.True(t.TryGet(theirs, out int mod, out int cur));
        Assert.Equal(7, mod);
        Assert.Equal(22, cur);
    }

    /// <summary>A functor's rows go together, whatever was set and cleared
    /// before: compared with a plain map over many random operations.</summary>
    [Fact]
    public void ClearingAFunctorClearsItsRowsAlone()
    {
        var random = new System.Random(20261229);
        var t = new WasmResumeTable(4);
        var expected = new Dictionary<int, (int Module, int Cursor)>();
        var markers = new int[12, 40];
        for (int f = 0; f < 12; f++)
            for (int a = 0; a < 40; a++)
                markers[f, a] = Activation.EncodeResumeMarker(434_300 + f, 0x7000 + a);
        int cleared = 0;
        for (int step = 0; step < 20_000; step++)
        {
            int f = random.Next(12), a = random.Next(40);
            switch (random.Next(40))
            {
                case 0:
                    t.ClearFunctor(434_300 + f);
                    for (int i = 0; i < 40; i++) if (expected.Remove(markers[f, i])) cleared++;
                    break;
                case 1:
                    t.ClearModule(a % 5);
                    foreach (var (marker, row) in expected.ToArray())
                        if (row.Module == a % 5) expected.Remove(marker);
                    break;
                case < 6:
                    t.Clear(markers[f, a]);
                    expected.Remove(markers[f, a]);
                    break;
                default:
                    t.Set(markers[f, a], moduleId: step % 5, cursor: step);
                    expected[markers[f, a]] = (step % 5, step);
                    break;
            }
            if (step % 50 != 0) continue;
            foreach (int marker in markers)
                Assert.Equal(expected.TryGetValue(marker, out var row) ? row : (-1, -1),
                             t.TryGet(marker, out int module, out int cursor) ? (module, cursor) : (-1, -1));
        }
        Assert.True(cleared > 1000);
    }

    /// <summary>A load evicts every predicate it changed, and the table has a
    /// row for each address of every build: a walk of the table for each of
    /// them would read ten thousand million rows here.</summary>
    [Fact]
    public void ClearingManyFunctorsOfALargeTableCostsTheirRows()
    {
        const int functors = 20_000;
        var t = new WasmResumeTable(1 << 19);
        for (int f = 0; f < functors; f++)
            for (int a = 0; a < 3; a++)
                t.Set(Activation.EncodeResumeMarker(500_000 + f, a), 1, a);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int f = 0; f < functors; f++) t.ClearFunctor(500_000 + f);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 3000);
        Assert.False(t.TryGet(Activation.EncodeResumeMarker(500_000, 2), out _, out _));
    }

    /// <summary>Module 0 is a real module, and its rows must not read as
    /// absent — the reason a row stores moduleId + 1.</summary>
    [Fact]
    public void ModuleZeroIsARealModule()
    {
        var t = new WasmResumeTable(16);
        int m = Activation.EncodeResumeMarker(4247, 0x6000);
        t.Set(m, moduleId: 0, cursor: 9);
        Assert.True(t.TryGet(m, out int mod, out int cur));
        Assert.Equal(0, mod);
        Assert.Equal(9, cur);
        t.ClearModule(0);
        Assert.False(t.TryGet(m, out _, out _));
    }
}
