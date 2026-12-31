namespace Shumway.Core;

/// <summary>
/// Core-level runtime error raised by built-ins when they detect a
/// situation the ISO standard reports as an <c>error/2</c> term. Core
/// can't depend on the AST <c>Term</c> type, so the exception carries
/// the error symbolically: a <see cref="Kind"/> string identifying the
/// ISO error category (e.g. <c>"evaluation_error"</c>) and an optional
/// <see cref="Detail"/> with the kind-specific payload
/// (e.g. <c>"zero_divisor"</c>).
///
/// <para>The embedding layer's <c>catch/3</c> implementation translates
/// these into the proper <c>error(Kind(Detail), _)</c> Prolog term
/// before unifying with the catcher pattern. This lets every built-in
/// — regardless of which assembly it lives in — surface ISO-shaped
/// errors without the Builtins project taking a dependency on the
/// Embedding project.</para>
/// </summary>
public sealed class PrologRuntimeException : Exception
{
    public string Kind { get; }
    public string Detail { get; }

    /// <summary>Name of the builtin whose Impl raised this exception.
    /// Stamped by the interpreter's <c>CallBuiltin</c> dispatch as the
    /// exception unwinds out of the Impl; <c>null</c> if the
    /// exception arose outside builtin dispatch (e.g. from the bytecode
    /// interpreter's own resolver) or has not yet reached a dispatch
    /// site. The translation in <c>MetaBuiltins.TranslateRuntimeError</c>
    /// fills the ISO Context slot with <c>BuiltinName/BuiltinArity</c>
    /// when both are set.</summary>
    public string? BuiltinName { get; private set; }

    /// <summary>Arity companion to <see cref="BuiltinName"/>.</summary>
    public int BuiltinArity { get; private set; }

    /// <summary>Where the error arose, which decides the builtin it names
    /// when none stamped it.</summary>
    public ErrorOrigin Origin { get; init; }

    /// <summary>The offending value an <c>error/2</c> term should
    /// report — the X in <c>type_error(integer, X)</c>, the Y in
    /// <c>domain_error(not_less_than_zero, Y)</c>. This lets the
    /// throwing site capture this so the catcher's value-slot variable
    /// binds to the actual culprit rather than a fresh anonymous var.
    /// Stored as an opaque <c>object</c> because Core can't reference
    /// the AST <see cref="Term"/> type; the embedding layer's
    /// <c>TranslateRuntimeError</c> casts it back when building the
    /// error term.</summary>
    public object? Value { get; private set; }

    /// <summary>The culprit, as the host rewrote it.</summary>
    internal void ReplaceValue(object value) => Value = value;

    public PrologRuntimeException(string kind, string detail = "")
        : base(string.IsNullOrEmpty(detail) ? kind : $"{kind}: {detail}")
    {
        Kind = kind;
        Detail = detail;
    }

    /// <summary>Constructor that snapshots the offending <paramref name="cell"/>
    /// into <see cref="Value"/> by going through the
    /// <see cref="Activation.MaterializeCellToTerm"/> callback (set by the
    /// embedding layer). Materialisation is eager so the value
    /// survives sub-engine teardown — the per-query <see cref="Activation"/>
    /// instance is typically gone by the time a parent's
    /// <c>catch/3</c> handler runs. Pass <c>null</c> for engine to
    /// keep the value slot anonymous; this is the path Builtins-side
    /// throws use when an Activation reference isn't handy.</summary>
    public PrologRuntimeException(string kind, string detail, Activation? engine, Cell cell)
        : this(kind, detail)
    {
        if (engine?.MaterializeCellToTerm is { } materialize)
            Value = materialize(cell);
    }

    /// <summary>Culprit the throw site holds as a raw number (boxed
    /// <c>long</c> / <c>double</c> / <c>BigInteger</c>) rather than a heap
    /// cell — for sites with no Activation at hand (the arithmetic
    /// Apply* helpers, shared with the compiled tier). The embedding
    /// translation turns it into the matching number term.</summary>
    public PrologRuntimeException(string kind, string detail, object boxedCulprit)
        : this(kind, detail) => Value = boxedCulprit;

    /// <summary>Stamps the offending builtin's <c>Name/Arity</c> onto the
    /// exception, if not already set. Called by the interpreter dispatch
    /// as the exception unwinds out of a builtin Impl so the ISO error
    /// term's Context slot can carry the proper indicator. Idempotent —
    /// a re-stamp from an outer dispatch (e.g. a meta-call) is ignored
    /// so the innermost builtin's identity wins.</summary>
    /// <summary>The call of a builtin compiled code raised the error at, when
    /// the code that raised it was given one
    /// (<see cref="Activation.EncodeBuiltinSite"/>); -1 otherwise.</summary>
    public int BuiltinSite { get; init; } = -1;

    public void StampBuiltin(string name, int arity)
    {
        if (BuiltinName is null)
        {
            BuiltinName = name;
            BuiltinArity = arity;
        }
    }

    /// <summary>Builds the <c>existence_error</c> for a call to an
    /// undefined predicate, with <see cref="Detail"/> set to the
    /// <c>Name/Arity</c> indicator. Used wherever a call fails to resolve
    /// — the bytecode interpreter's <c>call</c> / <c>execute</c> dispatch,
    /// the IL tail-call resolver, and the in-engine meta-call — so a
    /// missing predicate is reported identically however it is reached.</summary>
    public static PrologRuntimeException UndefinedProcedure(Activation engine, int functorId)
    {
        int bare = functorId;
        bool loaded = true;
        string? module = (engine.Host as IModuleNames)?.ModuleOfPredicate(functorId, out bare, out loaded);
        var (atomId, arity) = FunctorTable.Lookup(bare);
        string name = AtomTable.GetById(atomId)?.Name ?? "?";
        // ADR-077: a tabled predicate with no clause is the one unknown, not
        // the name that would keep its clauses.
        if (name.StartsWith(GeneratedNames.TableBase, StringComparison.Ordinal))
            name = name.Substring(GeneratedNames.TableBase.Length);
        return new PrologRuntimeException("existence_error", name + "/" + arity)
        { Origin = ErrorOrigin.Outside, Module = module, ModuleIsMissing = !loaded };
    }

    /// <summary>The module of the predicate the error is about, for the
    /// second argument of its <c>error/2</c> term (ADR-038); null when it is
    /// about none, or about one of the system's.</summary>
    public string? Module { get; init; }

    /// <summary>There is no such module: the error itself names it, since the
    /// program did (<c>none:p(X)</c>).</summary>
    public bool ModuleIsMissing { get; private init; }
}

/// <summary>Where a <see cref="PrologRuntimeException"/> arose, for the
/// builtin its error term names when no builtin stamped it.</summary>
public enum ErrorOrigin
{
    /// <summary>A builtin's own code: the builtin the engine called last.</summary>
    Builtin,

    /// <summary>The engine's machinery, which runs inside a builtin and
    /// outside any: the builtin whose code is on the stack where it was
    /// raised, if one is.</summary>
    Engine,

    /// <summary>Outside any builtin (the resolution of a call, an instruction
    /// of the machine, the catch machinery): no builtin.</summary>
    Outside,
}
