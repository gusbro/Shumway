using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>
/// .NET-level exception used as the propagation vehicle for Prolog's
/// <c>throw/1</c>. The exception carries the user-supplied error
/// <see cref="Term"/> verbatim — the engine doesn't classify or normalise
/// it; classification lives in user code or in the catcher pattern of
/// <c>catch/3</c>.
///
/// <para>Most user code throws an <c>error/2</c> compound — see
/// <see cref="IsoError"/> for helpers that build the ISO-standard error
/// terms (<c>type_error</c>, <c>instantiation_error</c>,
/// <c>existence_error</c>, …) — but any term is permitted.</para>
/// </summary>
public sealed class ShumwayPrologException : Exception
{
    public Term Term { get; private set; }

    /// <summary>Names the builtin that raised this ball, when the ball was
    /// built by <see cref="IsoError"/> without an engine and the engine
    /// has one running; every other ball is left alone. Called where the
    /// ball surfaces, and idempotent.</summary>
    internal void CloseContext(Shumway.Core.Activation engine)
        => Term = IsoError.CloseContext(Term, engine);

    /// <summary>True when the error was raised by host-side machinery
    /// between goals (the clause/goal-expansion processor), so whatever
    /// frames sit on the engine stack are leftovers from unrelated earlier
    /// work, not this error's origin. The trace capture skips them rather
    /// than report a bogus culprit (issue #97: <c>at bb_delete/2</c> under a
    /// <c>resource_error(expansion_depth)</c>).</summary>
    public bool EngineStackIsStale { get; init; }

    /// <summary>ADR-063: the ball as cells, as throw/1 found it on the heap,
    /// when an image can carry it. Catch resolution plants this rather than
    /// <see cref="Term"/>, which costs a materialization per catcher tried.</summary>
    internal Shumway.Core.TermImage? Image { get; init; }

    // Written when asked for: writing the ball is a cost every throw would
    // pay, and a caught one is never asked.
    public override string Message => "Prolog throw/1: " + Term;

    public ShumwayPrologException(Term term)
    {
        ArgumentNullException.ThrowIfNull(term);
        Term = term;
    }

    /// <summary>The ball of an error a builtin or a foreign predicate raised
    /// as a <see cref="Shumway.Core.PrologRuntimeException"/>, or of the
    /// platform's <see cref="OutOfMemoryException"/>, which stays the <see
    /// cref="Exception.InnerException"/>.</summary>
    public ShumwayPrologException(Term term, Exception raised)
        : base(null, raised)
    {
        ArgumentNullException.ThrowIfNull(term);
        Term = term;
    }
}
