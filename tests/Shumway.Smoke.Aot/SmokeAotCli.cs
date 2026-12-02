using System.Runtime.CompilerServices;
using Shumway.Compiler.Ast;
using Shumway.Embedding;

namespace Shumway.Smoke.Aot;

/// <summary>
/// The embedding API as a Native AOT program (issue #304): queries, a
/// library, and the typed interop. Where no code can be generated, a
/// conversion that would build a framework collection by reflection is
/// refused with a reason; under the JIT the same cases round-trip. Exit code
/// = number of failed checks.
/// </summary>
internal static class SmokeAotCli
{
    private static int _failures;

    private static int Main()
    {
        bool native = !RuntimeFeature.IsDynamicCodeSupported;
        Console.WriteLine($"runtime : {(native ? "no code generation (Native AOT)" : "JIT")}");

        var engine = new PrologEngine();
        engine.RegisterConverter<Pt>(
            (_, p) => new CompoundTerm("p", new Term[] { new IntTerm(p.X), new IntTerm(p.Y) }),
            t => new Pt((int)((IntTerm)((CompoundTerm)t).Args[0]).Value,
                        (int)((IntTerm)((CompoundTerm)t).Args[1]).Value));

        Check("a query", () => engine.Query<int>("member(X, [10, 20]).", "X").Sum() == 30);
        Check("a library", () =>
        {
            engine.UseClpfd();
            return engine.Query<int>("X #= 3 + 4.", "X").Single() == 7;
        });

        // What converts with no code generated.
        Check("int[]", () => Same(new[] { 1, 2, 3 }, engine.FromTerm<int[]>(engine.ToTerm(new[] { 1, 2, 3 }))));
        Check("string[]", () => Same(new[] { "a", "b" }, engine.FromTerm<string[]>(engine.ToTerm(new[] { "a", "b" }))));
        Check("long[] and double[]", () => engine.FromTerm<long[]>(engine.ToTerm(new long[] { 7 }))[0] == 7
            && engine.FromTerm<double[]>(engine.ToTerm(new[] { 1.5 }))[0] == 1.5);
        Check("int?", () => engine.FromTerm<int?>(engine.ToTerm((int?)5)) == 5
            && engine.FromTerm<int?>(engine.ToTerm((int?)null)) is null);
        Check("[PrologTerm] type", () => engine.FromTerm<Gen>(engine.ToTerm(new Gen(5, "e"))) == new Gen(5, "e"));
        Check("array by a user converter", () =>
            Same(new[] { new Pt(1, 2) }, engine.FromTerm<Pt[]>(engine.ToTerm(new[] { new Pt(1, 2) }))));
        Check("collections to terms", () => engine.ToTerm(new List<int> { 1 }) is CompoundTerm
            && engine.ToTerm((1, "a")) is CompoundTerm
            && engine.ToTerm(new Dictionary<string, int> { ["a"] = 1 }) is CompoundTerm);

        // What builds a framework collection by reflection: refused with a reason
        // where no code can be generated, a round trip elsewhere.
        BuiltOrRefused(native, "List<int>", () =>
            Same(new List<int> { 4, 5 }, engine.FromTerm<List<int>>(engine.ToTerm(new List<int> { 4, 5 }))));
        BuiltOrRefused(native, "(int, string)", () => engine.FromTerm<(int, string)>(engine.ToTerm((2, "y"))) == (2, "y"));
        BuiltOrRefused(native, "Dictionary<string, int>", () => engine.FromTerm<Dictionary<string, int>>(
            engine.ToTerm(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }))["b"] == 2);
        BuiltOrRefused(native, "IList<int>", () => engine.FromTerm<IList<int>>(engine.ToTerm(new[] { 1 }))[0] == 1);
        BuiltOrRefused(native, "KeyValuePair<string, int> to a term", () =>
            engine.ToTerm(new KeyValuePair<string, int>("k", 9)) is CompoundTerm);

        Console.WriteLine(_failures == 0 ? "all checks passed" : $"{_failures} check(s) failed");
        return _failures;
    }

    private static void BuiltOrRefused(bool native, string name, Func<bool> roundTrip)
    {
        if (!native)
        {
            Check(name, roundTrip);
            return;
        }
        Check(name + " refused with a reason", () =>
        {
            try
            {
                roundTrip();
                return false;
            }
            catch (NotSupportedException e)
            {
                return e.Message.Contains("Native AOT", StringComparison.Ordinal);
            }
        });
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

    private static bool Same<T>(IEnumerable<T> a, IEnumerable<T> b) => a.SequenceEqual(b);
}

internal readonly record struct Pt(int X, int Y);

[PrologTerm("smoke_gen")]
public partial record Gen(int N, string S);
