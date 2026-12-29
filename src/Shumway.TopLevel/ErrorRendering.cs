using Shumway.Core;
using Shumway.Embedding;

namespace Shumway.TopLevel;

/// <summary>
/// Pure helpers for turning an engine exception into the text a top level
/// shows. Free of console I/O, so both the REPL and the web front-end render
/// the same diagnostic — and so the formatting is unit-testable without
/// spinning up a session.
/// </summary>
public static class ErrorRendering
{
    /// <summary>The whole diagnostic a top level shows for a failed goal: the
    /// error itself, then the engine's call stack with source positions where it
    /// has them. Returns the lines unprefixed — a console puts <c>%</c> in front,
    /// a web UI styles them — so the two agree on what is reported and differ
    /// only in how it looks.
    ///
    /// <para>Frames whose name starts with <c>$</c> are the engine's own
    /// machinery (meta-call helpers, launcher stubs) and are skipped: they are
    /// not code the user wrote. A frame with no real position prints without
    /// one rather than claiming line 1.</para></summary>
    public static IReadOnlyList<string> Describe(PrologEngine engine, Exception ex)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(ex);

        // abort/0 is not an error, and the stack of the last one is not its.
        if (ex is PrologAbortException) return new[] { "Execution aborted." };

        var lines = new List<string>
        {
            ex switch
            {
                // A builtin's error keeps the spelling that names the builtin.
                ShumwayPrologException { InnerException: PrologRuntimeException raised } =>
                    $"error: {FormatRuntimeError(raised)}",
                ShumwayPrologException pex =>
                    $"error: {TryRender(pex.Term) ?? "..."}",
                PrologRuntimeException re => $"error: {FormatRuntimeError(re)}",
                // A query whose text is perfect syntax naming an
                // unrepresentable value (a float above max_float): the ISO
                // error shape, though the goal never ran so nothing catches it.
                Shumway.Compiler.Parsing.ParseException { RepresentationFlaw: { } flaw } =>
                    $"error: representation_error({flaw})",
                _ => $"{ex.GetType().Name}: {ex.Message}",
            },
        };

        // A host-raised error (the expansion processor) does not come from
        // running goals: whatever the engine last captured belongs to some
        // earlier, unrelated error, and showing it names a bogus culprit
        // (issue #97: `at bb_delete/2` under expansion_depth).
        if (ex is ShumwayPrologException { EngineStackIsStale: true }) return lines;
        var trace = engine.LastErrorStackTraceWithPositions;
        if (trace is null) return lines;
        foreach (var f in trace)
        {
            if (FrameName(f.Name) is not { } shown) continue;
            // A frame the user did not write (the prelude, a library) has a
            // position into source they have no file for, so quoting a line
            // there points nowhere. Report the predicate alone.
            bool positionless = f.IsInternal
                || (f.Position.Line <= 1 && f.Position.Column <= 1 && f.Position.Offset == 0);
            string indicator = f.Arity < 0 ? shown : $"{shown}/{f.Arity}";
            lines.Add(positionless
                ? $"  at {indicator}"
                : $"  at {indicator} ({f.Position})");
        }
        return lines;
    }

    /// <summary>How a frame's predicate is spelled in a trace, or null when
    /// the frame is engine machinery and is dropped.
    ///
    /// <para>A module-local predicate is stored mangled as
    /// <c>module$name</c>. The decision is made on the local part: a
    /// <c>$</c>-named local is a meta-call helper or a compiler-generated
    /// disjunction body, not a predicate anyone called by that name, so it
    /// goes (the same rule bare <c>$</c> names already followed, which
    /// mangling hid — <c>coroutining$$when_valid</c> does not start with
    /// <c>$</c>). What survives shows as the standard qualified indicator,
    /// <c>module:name</c> — bare for the default module, which every
    /// consulted program is in and which qualifying would only clutter.</para></summary>
    private static string? FrameName(string name)
    {
        int cut = name.IndexOf('$');
        if (cut < 0) return name;
        if (cut == 0) return null;                       // bare $helper
        string local = name.Substring(cut + 1);
        if (local.Length == 0 || local[0] == '$') return null;
        string module = name.Substring(0, cut);
        return module == PrologEngine.DefaultModuleName ? local : $"{module}:{local}";
    }

    /// <summary>Formats a <see cref="PrologRuntimeException"/> by rendering
    /// the same ISO ball term catch/3 would unify with (issue #65 pinned
    /// the drift: the message said <c>existence_error(inex/0)</c> while the
    /// ball carried <c>existence_error(procedure, inex/0)</c>, and a float
    /// culprit printed as the C# default <c>0</c> instead of <c>0.0</c>).
    /// Quoted rendering, so the culprit is re-readable text. The offending
    /// builtin's <c>Name/Arity</c> follows as context — unless it is a
    /// <c>$</c>-named internal helper, which is engine machinery, not a
    /// predicate the user called (the same rule the stack frames follow).
    ///
    /// <para>A syntax_error's detail is a reader message with positions,
    /// not a term; it keeps its plain formatting.</para></summary>
    public static string FormatRuntimeError(PrologRuntimeException re)
    {
        ArgumentNullException.ThrowIfNull(re);
        string body;
        if (re.Kind == "syntax_error")
            body = $"syntax_error({re.Detail})";
        else
        {
            // The plain spelling needs no term walk at all, which is what
            // makes it the right answer when the walk is what failed.
            string plain = string.IsNullOrEmpty(re.Detail)
                ? re.Kind : $"{re.Kind}({re.Detail})";
            body = MetaBuiltins.TranslateRuntimeError(re)
                    is Shumway.Compiler.Ast.CompoundTerm { Functor: "error", Args.Length: 2 } ball
                ? TryRender(ball.Args[0]) ?? plain
                : plain;
        }
        // Pattern, not IsNullOrEmpty: net48's reference assemblies lack the
        // NotNullWhen annotation, so the indexer trips CS8602 there.
        // user goes without saying, and an error that names a module that is
        // not there has it already.
        string? module = re.ModuleIsMissing || re.Module == PrologEngine.DefaultModuleName ? null : re.Module;
        if (re.BuiltinName is { Length: > 0 } context && context[0] != '$')
            return $"{body} in {(module is null ? "" : module + ":")}{context}/{re.BuiltinArity}";
        return module is null ? body : $"{body} in module {module}";
    }

    /// <summary>Renders a term that is about to be reported, or null when it
    /// cannot be. Reporting must not be able to fail: the culprit of an error
    /// is user data, and a term nested past what the renderer's guard allows
    /// would otherwise throw a second error out of the error printer, where
    /// nothing is left to catch it. `nest(200000, X), write(X)` killed the
    /// process exactly that way, the refusal from write/1 arriving here
    /// carrying the term that caused it.
    ///
    /// <para>The stack is not necessarily unwound when this runs, so the
    /// refusal can repeat on a term of any size. Callers fall back to a
    /// spelling that walks nothing.</para></summary>
    private static string? TryRender(Shumway.Compiler.Ast.Term term)
    {
        // The cycle elision walks the term too, so it belongs inside the try:
        // as an argument it ran first and its refusal escaped past the catch.
        try { return AstTermRenderer.RenderQuoted(ResidualProjection.ElideCycleMarkers(term)); }
        catch (PrologRuntimeException deep) when (deep.Kind == "resource_error")
        {
            return null;
        }
    }
}
