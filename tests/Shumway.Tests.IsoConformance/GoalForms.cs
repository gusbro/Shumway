using Shumway.Embedding;

namespace Shumway.Tests.IsoConformance;

/// <summary>How a goal of these tests is asked. As a query its variables are
/// arguments of the clause that holds it; in a clause of its own each one is met
/// first inside the goal, which is other code. <c>SHUMWAY_GOAL_FORM</c> picks one
/// for the whole run: <c>query</c> (none given), <c>clause</c>, or
/// <c>compiled</c>, the clause and the program compiled at their first call.</summary>
internal static class GoalForms
{
    private static readonly string Form = Environment.GetEnvironmentVariable("SHUMWAY_GOAL_FORM") ?? "query";
    private static int _asked;

    public static Solution Ask(this PrologEngine engine, string goal) => engine.Query(InForm(engine, goal));

    public static IEnumerable<Solution> AskAll(this PrologEngine engine, string goal) => engine.QueryAll(InForm(engine, goal));

    private static string InForm(PrologEngine engine, string goal)
    {
        if (Form == "query") return goal;
        IReadOnlyList<string> names;
        try { names = engine.ParseGoal(goal).VarNames; }
        // The query raises the error the test is about.
        catch (Shumway.Compiler.Parsing.ParseException) { return goal; }
        if (Form == "compiled" && engine.IlPromotion.Threshold != 1)
        {
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = 1;
        }
        string name = "'$ask_" + Interlocked.Increment(ref _asked) + "'";
        string body = "(" + goal.TrimEnd().TrimEnd('.') + "\n)";
        string head = name, call = name;
        if (names.Count > 0)
        {
            var parameters = new List<string>();
            foreach (string v in names)
            {
                parameters.Add("Ask_" + v);
                body += ", Ask_" + v + " = " + v;
            }
            head += "(" + string.Join(", ", parameters) + ")";
            call += "(" + string.Join(", ", names) + ")";
        }
        engine.ConsultString(head + " :- " + body + ".\n");
        return call + ".";
    }
}
