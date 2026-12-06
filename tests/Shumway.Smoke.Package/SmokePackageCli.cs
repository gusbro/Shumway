using System.Reflection;
using System.Runtime.InteropServices;
using Shumway.Embedding;

namespace Shumway.Smoke.Package;

/// <summary>
/// The NuGet package as an application takes it from a feed: what the
/// package's readme shows, the source generator the package brings, and the
/// prelude compiled with the package. The argument is the version the
/// package was packed as. Exit code = number of failed checks.
/// </summary>
internal static class SmokePackageCli
{
    private static int _failures;

    private static int Main(string[] args)
    {
        Console.WriteLine($"runtime : {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"engine  : {PrologEngine.VersionBanner}");

        // 0.9.4-preview.1 is a package of the engine that says 0.9.4.
        string asked = args.Length > 0 ? args[0].Split('-')[0] : "";
        Check($"the engine is version {asked}", () =>
            $"{PrologEngine.VersionMajor}.{PrologEngine.VersionMinor}.{PrologEngine.VersionPatch}" == asked);

        var engine = new PrologEngine();

        Check("a program and a query", () =>
        {
            engine.ConsultString("parent(tom, bob). grandparent(X, Z) :- parent(X, Y), parent(Y, Z).");
            var who = new List<string>();
            foreach (var solution in engine.QueryAll("parent(tom, Who)."))
                who.Add(solution["Who"]?.ToString() ?? "");
            return who.Count == 1 && who[0] == "bob";
        });

        Check("a library the engine carries", () =>
        {
            engine.UseClpfd();
            return engine.QueryFirst<int>("X #= 3 + 4.", "X") == 7;
        });

        Check("a C# method as a predicate", () =>
        {
            engine.RegisterPredicates(typeof(MyPredicates));
            return engine.QueryFirst<int>("inc(41, Y).", "Y") == 42;
        });

        Check("a [PrologTerm] type", () =>
            engine.FromTerm<Gen>(engine.ToTerm(new Gen(5, "e"))) == new Gen(5, "e"));

        // Nothing fails without it: the engine compiles the prelude's text at
        // each start instead, and an application only starts slower. The
        // prelude in the package is taken when the build that compiled it is
        // the build of the assemblies packed beside it.
        Check("the prelude compiled with the package", () =>
            typeof(PrologEngine).Assembly.GetType("Shumway.Embedding.LibraryBundles")!
                .GetProperty("BakedPrelude", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null) is not null);

        Console.WriteLine(_failures == 0 ? "all checks passed" : $"{_failures} check(s) failed");
        return _failures;
    }

    private static void Check(string name, Func<bool> body)
    {
        string outcome;
        try
        {
            outcome = body() ? "ok  " : "FAIL";
        }
        catch (Exception e)
        {
            outcome = $"FAIL ({e.GetType().Name}: {e.Message})";
        }
        if (outcome.StartsWith("FAIL", StringComparison.Ordinal)) _failures++;
        Console.WriteLine($"{outcome} {name}");
    }
}

public static partial class MyPredicates
{
    [PrologPredicate("inc/2")]
    public static int Inc(int x) => x + 1;
}

[PrologTerm("smoke_gen")]
public partial record Gen(int N, string S);
