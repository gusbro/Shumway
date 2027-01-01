namespace Shumway.Builtins;

/// <summary>
/// One entry in the <see cref="BuiltinsRegistry"/>: the integer id baked into
/// <c>call_builtin</c> bytecode operands, the predicate name and arity (for
/// diagnostics), and the implementation function.
///
/// <para><see cref="Category"/>, <see cref="Template"/> and
/// <see cref="Summary"/> are optional user documentation recorded at the
/// registration site and consumed by the predicate-reference generator.
/// Internal helper builtins (the <c>$</c>-named ones) leave them null and are
/// omitted from the generated reference.</para>
/// </summary>
public sealed class BuiltinEntry
{
    public int Id { get; }
    public string Name { get; }
    public int Arity { get; }
    public BuiltinImpl Impl { get; }

    /// <summary>Documentation area this builtin belongs to, or null for an
    /// undocumented internal helper.</summary>
    public string? Category { get; }

    /// <summary>Call template with moded, named parameters — e.g.
    /// <c>between(+Low, +High, ?X)</c> — or null for an undocumented helper.</summary>
    public string? Template { get; }

    /// <summary>One-line description for the generated predicate reference,
    /// or null for an undocumented internal helper.</summary>
    public string? Summary { get; }

    /// <summary>ADR-059: whether a program may define a predicate of this
    /// name and arity, and where.</summary>
    public PredicateKind Kind { get; }

    /// <summary>True for the <c>call/1..7</c> family. Precomputed so the
    /// dispatch hot paths test a bool instead of comparing
    /// <see cref="Name"/> against <c>"call"</c> per call.</summary>
    public bool IsCall { get; }

    /// <summary>True for <c>'$call'/N</c>: <c>'$call'/2</c>, the
    /// barrier-carrying meta-call, and the wider ones, which carry the
    /// helper of the argument they are in (<see cref="CarriesWhole"/>).
    /// Precomputed like <see cref="IsCall"/>.</summary>
    public bool IsDollarCall { get; }

    /// <summary>True for <c>'$call'(Goal, Whole, V1..Vk)</c>, which runs
    /// Goal as <c>call/1</c> does.</summary>
    public bool CarriesWhole => IsDollarCall && Arity > 2;

    /// <summary>True for <c>=/2</c>: a unification, which continues a stretch
    /// of unifications (ADR-049 point 11), so no wake runs in front of it.</summary>
    public bool IsUnification { get; }

    /// <summary>True for <c>fail/0</c> and <c>false/0</c>: the interpreter
    /// backtracks at the call, with no builtin call around it.</summary>
    public bool IsFail { get; }

    /// <summary>True for <c>'$catch_begin'/2</c>. Its frame records the choice
    /// point register and its caller's environment header, so it runs only
    /// where both are the machine's own: called from its goal helper's frame,
    /// never inlined into a clause that keeps an alternative in IL locals
    /// (ADR-031).</summary>
    public bool OpensCatchScope { get; }

    /// <summary>True for <c>'$choice_level'/1</c> and <c>'$soft_cut'/1</c>: they
    /// name the choice point on top, which is another one while a clause keeps
    /// its alternative in IL locals (ADR-031).</summary>
    public bool NamesChoicePoint { get; }

    /// <summary>True for builtins that push a choice point and resume via
    /// <c>ResumeAtReturnPc</c> — their Tier-1 IL
    /// <c>call_builtin</c> site needs a forward-resume cursor.
    ///
    /// <para>Derived, not declared: <see cref="BacktrackableDetector"/> walks the
    /// implementation's IL for a transitive call to a CP-creating sink, so a new
    /// cursor builtin can't be silently forgotten (the old hand-maintained name
    /// list was exactly that footgun). Read only by the IL compiler — a non-AOT
    /// context — and cached per method, so the reflection is lazy and never runs
    /// under Native AOT.</para></summary>
    public bool IsBacktrackable => BacktrackableDetector.IsBacktrackable(Impl);

    /// <summary>True for a builtin that may run a goal on the activation that
    /// calls it (<c>print/1</c>, through <c>portray/1</c>) or collect its heap.
    /// Both compact the trails against the choice point on top, so a caller
    /// that keeps an alternative in IL locals (ADR-031) may not make the call.
    /// Derived as <see cref="IsBacktrackable"/> is.</summary>
    public bool MayRunGoal => BacktrackableDetector.RunsGoal(Impl);

    /// <summary>Whether what it does can depend on the dialect of the module
    /// its caller is in (ADR-040): the caller keeps a method of its own.</summary>
    public bool AsksCallerDialect => BacktrackableDetector.AsksDialect(Impl);

    /// <summary>True for a builtin that can replace or drop compiled code while
    /// it runs (assert, retract, abolish, the consult family, the clause
    /// collectors, the tier switch), or run another activation (a
    /// foreign predicate that queries the engine). Compiled code names itself to its activation before
    /// calling one, so the code stays claimed while its method is on the stack
    /// (ADR-003); every other call needs no such store.</summary>
    public bool MayChangeCode { get; internal set; }

    public BuiltinEntry(int id, string name, int arity, BuiltinImpl impl,
        string? category = null, string? template = null, string? summary = null,
        PredicateKind kind = PredicateKind.Engine)
    {
        Id = id;
        Kind = kind;
        Name = name;
        Arity = arity;
        Impl = impl;
        Category = category;
        Template = template;
        Summary = summary;
        IsCall = name == "call";
        IsDollarCall = name == "$call";
        OpensCatchScope = name == "$catch_begin" && arity == 2;
        NamesChoicePoint = arity == 1 && name is "$choice_level" or "$soft_cut";
        IsUnification = name == "=" && arity == 2;
        IsFail = arity == 0 && name is "fail" or "false";
    }

    public override string ToString() => $"{Name}/{Arity} (#{Id})";
}
