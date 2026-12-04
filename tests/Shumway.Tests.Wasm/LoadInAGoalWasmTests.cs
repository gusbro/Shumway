using Shumway.Core;
using Shumway.Embedding;
using Shumway.Tests.Embedding;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-049 (point 16): code running on the wasm tier when a goal
/// loads answers as the program is, as Tier-1 code does
/// (<c>LoadInAGoalRunningTests</c>, whose cases these are). A cold engine on Tier-0
/// consults the start files, runs the load as a query of its own and answers
/// <c>Next</c>; the tiered one runs <c>Warm</c> until <c>Compiled</c> is on the
/// tier, then the goal, then <c>Next</c>.</summary>
public sealed class LoadInAGoalWasmTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-ligw-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    public static IEnumerable<object[]> AllRunning()
    {
        foreach (string name in LoadInAGoalRunningCases.Cases.Keys)
            yield return new object[] { name };
    }

    [Theory]
    [MemberData(nameof(AllRunning))]
    public void CodeRunningAtTheLoadAnswersAsTheProgramIs(string name)
    {
        var c = LoadInAGoalRunningCases.Cases[name];
        Directory.CreateDirectory(_dir);
        WriteFiles(c.Files);

        var cold = new PrologEngine();
        cold.IlPromotion.Threshold = 0;
        foreach (string f in c.Start) cold.ConsultFile(Path.Combine(_dir, f));
        Assert.True(cold.Query(Expand(c.Load) + ".").Success);
        string expected = Answer(cold, c.Next);

        var (e, _, _) = TieredEngine.BuildWithWorld("");
        foreach (string f in c.Start) e.ConsultFile(Path.Combine(_dir, f));
        if (c.Compiled is not null)
        {
            Assert.True(e.Query($"forall(member(G, [{c.Warm}]), catch((G -> true ; true), _, true)).").Success);
            // A dynamic predicate is on it as a snapshot; one the tier refuses
            // (catch/3 is not on it) runs on Tier-0.
            var wasm = e.IlPromotion.Wasm!;
            int fid = Fid(c.Compiled);
            Assert.True(wasm.Covers(fid) || wasm.HasShadow(fid) || wasm.IsUnpromotable(fid),
                $"{c.Compiled} is not on the tier");
        }
        string goal = Answer(e, Expand(c.Goal));
        string next = Answer(e, c.Next);
        Assert.True(goal == expected && next == expected,
            $"\nexpected {expected}\ngoal     {goal}\nnext     {next}");
    }

    private string Dir => _dir.Replace(Path.DirectorySeparatorChar, '/');

    private string Expand(string text) => text.Replace("$/", Dir + "/");

    private void WriteFiles(string[] pairs)
    {
        for (int i = 0; i < pairs.Length; i += 2)
            File.WriteAllText(Path.Combine(_dir, pairs[i]), Expand(pairs[i + 1]) + "\n");
    }

    // module:name/arity, or name/arity for a predicate under its bare name
    // (a dynamic predicate of user).
    private static int Fid(string spec)
    {
        int colon = spec.IndexOf(':'), slash = spec.LastIndexOf('/');
        int name = AtomTable.Intern(spec.Substring(colon + 1, slash - colon - 1), permanent: true).Id;
        int arity = int.Parse(spec.Substring(slash + 1));
        if (colon < 0) return FunctorTable.Intern(name, arity);
        int module = AtomTable.Intern(spec.Substring(0, colon), permanent: true).Id;
        return ModuleQualify.Mangle(module, name, arity);
    }

    private static string Answer(PrologEngine e, string query)
    {
        var r = e.Query(query + ", term_to_atom(R, S).");
        Assert.True(r.Success, query);
        return r.Bindings["S"].ToString()!;
    }
}
