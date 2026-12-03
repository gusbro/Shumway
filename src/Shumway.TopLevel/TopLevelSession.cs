using Shumway.Compiler.Ast;
using Shumway.Embedding;

namespace Shumway.TopLevel;

/// <summary>
/// The engine-facing half of a Prolog top level, with no opinion about how the
/// user is talking to it. Everything a REPL does that is not console I/O lives
/// here: running a query, handing back its solutions one at a time, formatting
/// them with their residual constraints, and completing predicate names.
///
/// <para>The console REPL and the browser front-end are two skins over this.
/// Whatever they share belongs here; anything that reads a key or writes to a
/// terminal does not.</para>
/// </summary>
public sealed class TopLevelSession
{
    /// <summary>The engine this session drives. Callers configure it directly —
    /// notably <see cref="PrologEngine.Out"/>, which must be set before the
    /// first query: query setup builds the stream registry, and
    /// <c>user_output</c> keeps whatever writer it was handed then.</summary>
    public PrologEngine Engine { get; }

    public TopLevelSession(PrologEngine engine)
    {
        Engine = engine ?? throw new ArgumentNullException(nameof(engine));
        // An answer here is shown, not returned, and it is elided before it is
        // shown -- so it does not have to be built in full first.
        Engine.ElideAnswersForDisplay = true;
    }

    /// <summary>Loads clauses from Prolog source text.</summary>
    public void Consult(string source) => Engine.ConsultString(source);

    /// <summary>Loads a buffer: the predicates it defines are replaced rather
    /// than added to, so loading the same text twice defines it once. What a
    /// host with an editor wants when the user asks to load what they see.</summary>
    public void ReconsultBuffer(string source) => Engine.ReconsultString(source);

    /// <summary>Starts <paramref name="queryText"/> and returns a cursor over its
    /// solutions. The search itself is pull-based — the caller decides when to
    /// take each solution, and how many.
    ///
    /// <para>Text that does not parse is handed to the engine as raw text so the
    /// engine reports the syntax error, which means this throws the parser's
    /// exception rather than returning: the string form of a query parses
    /// eagerly, before it yields anything. The caller renders that the way it
    /// renders any other engine error. (<see cref="QueryRun.Parsed"/> is false
    /// for the narrower case of text this session could not wrap but the engine
    /// still accepts.)</para></summary>
    public QueryRun StartQuery(string queryText) => StartQuery(queryText, Residues.Empty);

    /// <summary>As <see cref="StartQuery(string)"/>, with
    /// <paramref name="residues"/>, the <see cref="QueryRun.Residues"/> of an
    /// earlier answer, called ahead of the query: the constraints they put
    /// back hold for it, and the variables they name are the query's too.</summary>
    public QueryRun StartQuery(string queryText, Residues residues)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        ArgumentNullException.ThrowIfNull(residues);

        var cts = new CancellationTokenSource();
        Term goal;
        IReadOnlyList<string> userVars;
        try { (goal, userVars) = Engine.ParseGoal(queryText); }
        catch
        {
            return new QueryRun(
                Engine, Engine.QueryAll(queryText, residues).GetEnumerator(),
                Array.Empty<string>(), parsed: false, cts);
        }

        // Rendering the parsed goal back would lose how the user wrote it: the
        // debugger's query frame shows the text.
        Engine.QueryLabel = queryText.TrimEnd().TrimEnd('.');

        if (!residues.IsEmpty)
        {
            // Variables the residual goals name are the query's as well, and
            // the answer shows them.
            var all = new List<string>(userVars);
            foreach (string name in ResidueQueryVariables(residues))
                if (!all.Contains(name)) all.Add(name);
            userVars = all;
        }
        return new QueryRun(
            Engine, Engine.QueryAll(goal, residues, cts.Token).GetEnumerator(),
            userVars, parsed: true, cts);
    }

    // The variables of the bindings and the goals that the answer they come
    // from named, in order.
    private static List<string> ResidueQueryVariables(Residues residues)
    {
        var names = new List<string>();
        var pending = new Stack<Term>();
        foreach (Term g in residues.ToCall())
        {
            pending.Push(g);
            while (pending.Count > 0)
            {
                switch (pending.Pop())
                {
                    case VarTerm v when residues.IsQueryVariable(v.Name) && !names.Contains(v.Name):
                        names.Add(v.Name);
                        break;
                    case CompoundTerm c:
                        for (int i = c.Args.Length - 1; i >= 0; i--) pending.Push(c.Args[i]);
                        break;
                }
            }
        }
        return names;
    }

    /// <summary>Predicate names starting with <paramref name="prefix"/>, sorted and
    /// deduplicated — for a REPL's Tab completion or an editor's autocomplete.</summary>
    public IReadOnlyList<string> Complete(string prefix)
        => PredicateCompletion.Matching(Engine, prefix);
}
