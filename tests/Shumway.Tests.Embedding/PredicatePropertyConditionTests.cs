using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// <c>predicate_property/2</c> in a condition of <c>:- if</c> answers what the
/// builtin answers with the file loaded up to the directive: a predicate
/// defined or declared further down is not there yet. The consult and
/// file-at-a-time compilation keep the same branch for a property both answer;
/// one only a goal answers the consult runs.
/// </summary>
public sealed class PredicatePropertyConditionTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "shumway_if_property_" + Guid.NewGuid().ToString("N"));

    public PredicatePropertyConditionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string Above = @"
earlier(1).
:- dynamic(dyn_earlier/1).
:- multifile(mf_earlier/1).
";

    private const string Below = @"
later(1).
:- dynamic(dyn_later/1).
:- multifile(mf_later/1).
";

    private static string Asking(string condition) =>
        Above + ":- if(" + condition + ").\ntaken.\n:- else.\nnot_taken.\n:- endif.\n" + Below;

    // The predicates compiled from app.pl, through the consult or one file at
    // a time as the link compiles it, and the warnings.
    private (List<string> Defined, List<string> Lines) Link(string source, bool consult)
    {
        string path = Path.Combine(_dir, "app.pl");
        File.WriteAllText(path, source);
        var lines = new List<string>();
        IEnumerable<ShmoObject> objects;
        if (consult)
        {
            var errors = new List<ShmoCompileError>();
            var warnings = new StringWriter();
            var compiled = ShmoViaConsult.Compile(path, Array.Empty<string>(),
                ShmoBuildMode.Release, errors, warnings: warnings);
            lines.AddRange(warnings.ToString().Split('\n'));
            Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.Message)));
            objects = compiled.Select(c => c.Object);
        }
        else
        {
            var plan = new LinkPlan { Library = true, Report = lines.Add };
            LinkConfig? config = plan.Prepare(new[] { path }, out _);
            Assert.True(config is not null, string.Join("\n", lines));
            objects = config!.Objects;
        }
        var defined = objects.SelectMany(o => o.Defined).Select(d => d.Indicator.Name).ToList();
        return (defined, lines);
    }

    public static IEnumerable<object[]> Conditions()
    {
        var cases = new (string Condition, bool Holds)[]
        {
            ("predicate_property(earlier(_), _)", true),
            ("predicate_property(later(_), _)", false),
            ("predicate_property(earlier(_), defined)", true),
            ("predicate_property(later(_), defined)", false),
            ("predicate_property(earlier(_), static)", true),
            ("predicate_property(earlier(_), dynamic)", false),
            ("predicate_property(earlier(_), built_in)", false),
            ("predicate_property(earlier(_), multifile)", false),
            ("predicate_property(user:earlier(_), defined)", true),
            ("predicate_property(dyn_earlier(_), dynamic)", true),
            ("predicate_property(dyn_earlier(_), static)", false),
            ("predicate_property(dyn_later(_), dynamic)", false),
            ("predicate_property(mf_earlier(_), multifile)", true),
            ("predicate_property(mf_earlier(_), dynamic)", true),
            ("predicate_property(mf_later(_), multifile)", false),
            ("predicate_property(atom_length(_, _), built_in)", true),
            ("predicate_property(atom_length(_, _), static)", false),
            ("predicate_property(append(_, _, _), built_in)", true),
            ("predicate_property((_, _), built_in)", true),
            ("predicate_property(no_such_predicate(_), _)", false),
            (@"\+ predicate_property(thread_create(_, _, _), built_in)", true),
        };
        foreach (var (condition, holds) in cases)
            foreach (bool consult in new[] { false, true })
                yield return new object[] { condition, holds, consult };
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public void ACondition_KeepsTheBranchTheBuiltinAnswers(string condition, bool holds, bool consult)
    {
        // The expectation is the builtin's own answer, with the file loaded up
        // to the directive.
        var engine = new PrologEngine();
        engine.ConsultString(Above);
        Assert.Equal(holds, engine.Query(condition + ".").Success);

        var (defined, lines) = Link(Asking(condition), consult);
        Assert.Equal(holds, defined.Contains("taken"));
        Assert.Equal(!holds, defined.Contains("not_taken"));
        Assert.DoesNotContain(lines, l => l.Contains("unsupported", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("predicate_property(d(_), dynamic)", false)]
    [InlineData("predicate_property(d(_), dynamic)", true)]
    [InlineData("current_predicate(d/1)", false)]
    [InlineData("current_predicate(d/1)", true)]
    public void InAModule_ADynamicDeclaredAbove_IsThere(string condition, bool consult)
    {
        var (defined, lines) = Link(@"
:- module(m, [run/0]).
run.
:- dynamic(d/1).
:- if(" + condition + @").
taken.
:- else.
not_taken.
:- endif.
", consult);
        Assert.Contains(defined, n => n.EndsWith("taken", StringComparison.Ordinal)
            && !n.EndsWith("not_taken", StringComparison.Ordinal));
        Assert.DoesNotContain(defined, n => n.EndsWith("not_taken", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("unsupported", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APropertyOnlyAGoalAnswers_RunsInTheConsult_AndIsFalseInTheCompile(bool consult)
    {
        var (defined, lines) = Link(Asking("predicate_property(atom_length(_, _), iso)"), consult);
        Assert.Contains(consult ? "taken" : "not_taken", defined);
        Assert.DoesNotContain(consult ? "not_taken" : "taken", defined);
        Assert.Equal(!consult, lines.Exists(l => l.Contains("unsupported", StringComparison.Ordinal)));
    }
}
