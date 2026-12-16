using System.Collections.Generic;
using System.Linq;
using Shumway.Compiler.Il;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A predicate whose code reads a literal pool (a float, packed
/// text, a term copied from an image) is compiled into a bundle as it is at
/// run time: an indexed one keeps its index, and the regions the build plans
/// are the regions it emits. Its literals are its own in any engine that
/// loads it, whatever literals that engine numbered first.</summary>
public sealed class BundleLiteralPoolTests
{
    private static int Fid(string name, int arity) =>
        FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    // Indexed on the first argument: an image in each body, a float and
    // packed text in each head. And one clause with packed text.
    private const string Indexed = @"
        pi(k1, Y) :- pw(r(1, f(a, b, c, d, e, g)), Y).
        pi(k2, Y) :- pw(r(2, f(a, b, c, d, e, g)), Y).
        pi(k3, Y) :- pw(r(3, f(a, b, c, d, e, g)), Y).
        pi(k4, Y) :- pw(r(4, f(a, b, c, d, e, g)), Y).
        pw(X, X).
        pf(k1, 1.5). pf(k2, 2.5). pf(k3, 3.5). pf(k4, 4.5).
        ps(k1, ""abc""). ps(k2, ""def""). ps(k3, ""ghi""). ps(k4, ""jkl"").
        s1(X) :- X = ""hello"".
        ";

    // A root that reads a float, and the predicates above with two more of
    // one clause, called only from it.
    private const string Region = Indexed + @"
        f1(X) :- X = 2.5.
        i1(X) :- X = r(1, f(a, b, c, d, e, g)).
        run(K, R) :- pi(K, A), pf(K, B), ps(K, C), s1(D), f1(E), i1(F), R = r(A, B, C, D, E, F, 0.5).
        ";

    private static readonly string[] Members = { "pi", "pw", "pf", "ps", "s1", "f1", "i1" };

    private static (Bundle Bundle, LinkResult Linked) Linked(string source, PredicateRef[] entries,
        bool stripWam, bool report = false)
    {
        var obj = ShmoCompiler.CompileSource(source, "user");
        var module = CompiledModuleCodec.Decode(obj.Bytecode);
        Assert.NotEmpty(module.ImageLiterals);
        Assert.NotEmpty(module.FloatLiterals);
        Assert.NotEmpty(module.StringLiterals);
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj },
            EntryPoints = entries,
            IncludeCompiledIl = true,
            RegionPrune = true,
            StripWam = stripWam,
            RegionPruneReport = report,
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        return (BundleReader.FromBytes(linked.Bytes!), linked);
    }

    // A compiled predicate's name in the bundle, without its module.
    private static string Bare(string name) => name.Substring(name.IndexOf('$') + 1);

    private static Dictionary<string, IlPersistedEntry> Compiled(Bundle bundle)
    {
        var byName = new Dictionary<string, IlPersistedEntry>();
        foreach (var entry in bundle.Entries)
            if (entry.CompiledIlEntries is { Length: > 0 } table)
                foreach (var pe in IlPersistedEntryCodec.Decode(table))
                    byName[Bare(pe.Name)] = pe;
        return byName;
    }

    // An engine that loads the bundle; with textBefore, one that numbered
    // packed text of its own first.
    private static PrologEngine Loaded(Bundle bundle, bool textBefore)
    {
        var e = new PrologEngine();
        if (textBefore)
        {
            e.ConsultString(@"t1(""zzz""). t2(""yyy""). tt(X) :- X = ""www"".");
            Assert.True(e.Query("tt(X), X == [w, w, w].").Success);
        }
        e.LoadBundle(bundle);
        return e;
    }

    private static void AnswersAsTheSource(PrologEngine e)
    {
        Assert.True(e.Query("pi(k4, Y), Y == r(4, f(a, b, c, d, e, g)).").Success);
        Assert.True(e.Query("pf(k3, X), X == 3.5.").Success);
        Assert.True(e.Query("ps(k2, S), S == [d, e, f].").Success);
        Assert.True(e.Query("ps(K, [g, h, i]), K == k3.").Success);
        Assert.True(e.Query("s1(X), X == [h, e, l, l, o].").Success);
        Assert.True(e.Query("findall(K-X, pf(K, X), L), L == [k1-1.5, k2-2.5, k3-3.5, k4-4.5].").Success);
        Assert.False(e.Query("pf(k5, _).").Success);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AnIndexedPredicateThatReadsALiteralPool_KeepsItsIndexInTheBundle(bool stripWam, bool textBefore)
    {
        var (bundle, _) = Linked(Indexed,
            new PredicateRef[] { new("pi", 2), new("pf", 2), new("ps", 2), new("s1", 1) }, stripWam);
        var compiled = Compiled(bundle);
        foreach (var name in new[] { "pi", "pf", "ps" })
        {
            Assert.True(compiled.TryGetValue(name, out var pe), $"{name}/2 is not compiled in the bundle");
            Assert.True(pe!.IndexGraph is not null, $"{name}/2 has no index in the bundle");
        }
        Assert.True(compiled.ContainsKey("s1"), "s1/1 is not compiled in the bundle");

        var e = Loaded(bundle, textBefore);
        foreach (var (name, arity) in new[] { ("pi", 2), ("pf", 2), ("ps", 2), ("s1", 1) })
            Assert.True(e.IlPromotion.IsPromoted(Fid(name, arity)), $"{name}/{arity} has no compiled code");
        AnswersAsTheSource(e);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ARegionThatReadsLiteralPools_IsPlannedAsItIsEmitted(bool stripWam, bool textBefore)
    {
        // The build plans the region with the pools its emission reads: the
        // members it takes in are the ones the region method holds, and a
        // member's own method is left out of the bundle.
        var (bundle, _) = Linked(Region, new PredicateRef[] { new("run", 2) }, stripWam);
        var compiled = Compiled(bundle);
        Assert.True(compiled.TryGetValue("run", out var run), "run/2 is not compiled in the bundle");
        var members = new HashSet<string>(
            run!.RegionMembers?.Select(m => Bare(m.Name)) ?? Enumerable.Empty<string>());
        foreach (var name in Members)
        {
            Assert.True(members.Contains(name), $"{name} is not in the region of run/2");
            Assert.False(compiled.ContainsKey(name), $"{name} has a method of its own in the bundle");
        }

        var e = Loaded(bundle, textBefore);
        Assert.True(e.Query(
            "run(k2, R), R == r(r(2, f(a, b, c, d, e, g)), 2.5, [d, e, f], [h, e, l, l, o], 2.5, "
            + "r(1, f(a, b, c, d, e, g)), 0.5).").Success);
        // A member called by name enters the region.
        Assert.True(e.Query("G =.. [pf, k3, X], call(G), X == 3.5.").Success);
        Assert.True(e.Query("G =.. [i1, X], call(G), X == r(1, f(a, b, c, d, e, g)).").Success);
        AnswersAsTheSource(e);
    }

    [Fact]
    public void ThePruneReport_PlansTheRegionsAsTheBuildDoes()
    {
        var (_, linked) = Linked(Region, new PredicateRef[] { new("run", 2) }, stripWam: false, report: true);
        var diag = linked.Diagnostics.FirstOrDefault(d => d.Code == "prune_analysis");
        Assert.NotNull(diag);
        Assert.Contains($"{Members.Length} are only called from inside shared methods", diag!.Message);
    }

#if !NETFRAMEWORK  // shumway-compile is net10 toolchain.
    private static string CompileExe()
    {
        string? current = System.AppContext.BaseDirectory;
        for (int i = 0; i < 8 && current is not null; i++)
        {
            if (File.Exists(Path.Combine(current, "Shumway.slnx")))
            {
                string suffix = System.OperatingSystem.IsWindows() ? ".exe" : "";
                foreach (string cfg in new[] { "Debug", "Release" })
                {
                    string p = Path.Combine(current, "src", "Shumway.Compile",
                        "bin", cfg, "net10.0", "shumway-compile" + suffix);
                    if (File.Exists(p)) return p;
                }
                return "";
            }
            current = Path.GetDirectoryName(current);
        }
        return "";
    }

    private static string RunCompile(string exe, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(60_000);
        outTask.GetAwaiter().GetResult();
        string err = errTask.GetAwaiter().GetResult();
        Assert.True(proc.ExitCode == 0, err);
        return err;
    }

    [Fact]
    public void TheCompilersDiagnostics_CompileWithTheModulesPools()
    {
        // The CLI is a separate build: `dotnet test` does not rebuild it.
        string exe = CompileExe();
        if (exe.Length == 0) return;   // CLI not built
        string dir = Path.Combine(Path.GetTempPath(), "shumway-pools-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string indexed = Path.Combine(dir, "indexed.pl");
            File.WriteAllText(indexed, Indexed);
            string err = RunCompile(exe, "--dump-il", "-o", Path.Combine(dir, "indexed.shmo"), indexed);
            // pi, pw, pf, ps and s1, each as the engine compiles it.
            Assert.Contains("(5 compiled, 0 skipped", err);

            string region = Path.Combine(dir, "region.pl");
            File.WriteAllText(region, Region);
            err = RunCompile(exe, "--prune-report", "-o", Path.Combine(dir, "region.shmo"), region);
            Assert.Contains($"{Members.Length} prunable", err);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
#endif
}
