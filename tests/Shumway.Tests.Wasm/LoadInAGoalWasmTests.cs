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

    public static IEnumerable<object[]> AllAdoption()
    {
        foreach (string name in LoadInAGoalAdoptionCases.Cases.Keys)
            yield return new object[] { name };
    }

    // warm/1: 100 rounds. The tier promotes at the first call; RearmChurn
    // keeps what more rounds reached past ADR-023's churn pin.
    private const string Probe = @"
warm(Gs) :- forall(between(1, 100, _), forall(member(G, Gs), catch((G -> true ; true), _, true))).
";

    /// <summary>ADR-015 (clause selection amendment): the query after a goal
    /// that loads, and the queries after that, answer on the wasm tier as an
    /// engine on Tier-0 that consulted the same files before any query
    /// (<c>LoadInAGoalAdoptionTests</c>, whose cases these are).</summary>
    [Theory]
    [MemberData(nameof(AllAdoption))]
    public void TheQueriesAfterTheGoalAnswerAsAColdEngine(string name)
    {
        var c = LoadInAGoalAdoptionCases.Cases[name];
        Directory.CreateDirectory(_dir);
        WriteFiles(c.Files);
        string[] before = c.Before ?? System.Array.Empty<string>();

        var cold = new PrologEngine();
        cold.IlPromotion.Threshold = 0;
        cold.ConsultString(Probe);
        foreach (string f in c.Start) cold.ConsultFile(Path.Combine(_dir, f));
        if (c.Load is not null) cold.ConsultString($":- {Expand(c.Load)}.");
        else foreach (string f in c.Loaded) cold.ConsultFile(Path.Combine(_dir, f));
        foreach (string q in before) Assert.True(cold.Query($"warm([{q}]).").Success);
        List<string> expected = AfterTheGoal(cold, c);

        var (e, _, _) = TieredEngine.BuildWithWorld("");
        RearmChurn(e);
        e.ConsultString(Probe);
        foreach (string f in c.Start) e.ConsultFile(Path.Combine(_dir, f));
        Assert.True(e.Query("true.").Success);
        foreach (string q in before) Assert.True(e.Query($"warm([{q}]).").Success);
        var load = new System.Text.StringBuilder();
        if (c.Load is not null) load.Append(Expand(c.Load) + ", ");
        else foreach (string f in c.Loaded) load.Append($"consult('{Dir}/{f}'), ");
        string goal = Answer(e, load + c.Probe);
        long adopted = e.LoadsAdopted;
        List<string> after = AfterTheGoal(e, c);
        // Anti-vacuity: the tier answers over the program the host adopted.
        if (c.Adopted) Assert.True(e.LoadsAdopted > adopted, "the load was not adopted");
        Assert.True(goal == expected[0], $"\nexpected {expected[0]}\ngoal     {goal}");
        for (int i = 0; i < expected.Count; i++)
            Assert.True(after[i] == expected[i], $"\nquery {i} after the goal\nexpected {expected[i]}\nanswered {after[i]}");
    }

    // The cases a host can load: the files in order with ConsultFile, or one
    // file with ReconsultFile.
    private static bool HostLoads(LoadInAGoalAdoptionCases.Adoption c, out string? reconsulted)
    {
        reconsulted = null;
        if (c.Load is null) return true;
        const string head = "reconsult('$/", tail = "')";
        if (!c.Load.StartsWith(head, System.StringComparison.Ordinal)
            || !c.Load.EndsWith(tail, System.StringComparison.Ordinal))
            return false;
        reconsulted = c.Load.Substring(head.Length, c.Load.Length - head.Length - tail.Length);
        return !reconsulted.Contains("'");
    }

    public static IEnumerable<object[]> FromTheHost()
    {
        foreach (var (name, c) in LoadInAGoalAdoptionCases.Cases)
            if (HostLoads(c, out _)) yield return new object[] { name };
    }

    /// <summary>The host loads the files itself, with the program linked: the
    /// queries after the load answer on the wasm tier as an engine on Tier-0
    /// that consulted the same files before any query
    /// (<c>LoadInAGoalAdoptionTests</c>, whose cases these are).</summary>
    [Theory]
    [MemberData(nameof(FromTheHost))]
    public void TheQueriesAfterAHostLoadAnswerAsAColdEngine(string name)
    {
        var c = LoadInAGoalAdoptionCases.Cases[name];
        Assert.True(HostLoads(c, out string? reconsulted));
        Directory.CreateDirectory(_dir);
        WriteFiles(c.Files);
        string[] before = c.Before ?? System.Array.Empty<string>();

        var cold = new PrologEngine();
        cold.IlPromotion.Threshold = 0;
        cold.ConsultString(Probe);
        foreach (string f in c.Start) cold.ConsultFile(Path.Combine(_dir, f));
        if (c.Load is not null) cold.ConsultString($":- {Expand(c.Load)}.");
        else foreach (string f in c.Loaded) cold.ConsultFile(Path.Combine(_dir, f));
        foreach (string q in before) Assert.True(cold.Query($"warm([{q}]).").Success);
        List<string> expected = AfterTheGoal(cold, c);

        var (e, _, _) = TieredEngine.BuildWithWorld("");
        RearmChurn(e);
        e.ConsultString(Probe);
        foreach (string f in c.Start) e.ConsultFile(Path.Combine(_dir, f));
        Assert.True(e.Query("true.").Success);
        foreach (string q in before) Assert.True(e.Query($"warm([{q}]).").Success);
        long asGoals = e.HostLoadsAsGoals, adopted = e.LoadsAdopted;
        int loads = 1;
        if (reconsulted is not null) e.ReconsultFile(Path.Combine(_dir, reconsulted));
        else
        {
            loads = c.Loaded.Length;
            foreach (string f in c.Loaded) e.ConsultFile(Path.Combine(_dir, f));
        }
        List<string> after = AfterTheGoal(e, c);
        // Anti-vacuity: the loads ran as goals, and the host adopted them.
        if (c.Adopted)
        {
            Assert.Equal(asGoals + loads, e.HostLoadsAsGoals);
            Assert.True(e.LoadsAdopted > adopted, "the load was not adopted");
        }
        for (int i = 0; i < expected.Count; i++)
            Assert.True(after[i] == expected[i],
                $"query {i} after the load: expected {expected[i]}, answered {after[i]}");
    }

    // A snapshot evicted three times stays on Tier-0 until ChurnRearmCalls
    // quiet calls (ADR-023). 4096 by default, which the warm-up crossed when
    // it ran 3000 rounds: 128 keeps the re-armed snapshot in these cases.
    private static void RearmChurn(PrologEngine e) => e.IlPromotion.ChurnRearmCalls = 128;

    private static List<string> AfterTheGoal(PrologEngine e, LoadInAGoalAdoptionCases.Adoption c)
    {
        var answers = new List<string> { Answer(e, c.Probe) };
        foreach (string q in c.Then) answers.Add(Answer(e, q));
        Assert.True(e.Query($"warm([{c.Warm}]).").Success);
        answers.Add(Answer(e, c.Probe));
        return answers;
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
