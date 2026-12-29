namespace Shumway.Embedding;

/// <summary>
/// Save-state a snapshot of a live <see cref="PrologEngine"/>'s
/// user-visible state, optionally attached to a <see cref="Bundle"/> as a
/// V6 trailer. A bundle with a non-null <c>Snapshot</c> can be loaded by
/// <see cref="PrologEngine.RestoreState"/> to reconstitute the engine's
/// state from scratch (full mode) or to merge dynamic facts into an
/// existing engine (dynamic-only mode).
///
/// <para>The snapshot deliberately holds source-level Prolog text and
/// term-encoded clauses rather than the engine's internal compiled
/// representation: <c>RestoreState</c> loads the sources again and puts the
/// clauses in the database.</para>
/// </summary>
public sealed class BundleSnapshot
{
    /// <summary>True when this snapshot only carries dynamic clauses
    /// (no consult history). <see cref="PrologEngine.RestoreState"/>
    /// in that case <em>merges</em> the clauses into the engine's
    /// current state via <c>assertz</c>, skipping the reset / replay
    /// pass.</summary>
    public bool DynamicOnly { get; }

    /// <summary>Every source loaded before the save, in order. Excludes the
    /// prelude and the engine's own libraries. Empty when
    /// <see cref="DynamicOnly"/> is true.</summary>
    public IReadOnlyList<SavedSource> Sources { get; }

    /// <summary>The dynamic predicates and their clauses, term-encoded via
    /// <see cref="TermCodec"/>. A full snapshot also names those with no
    /// clause.</summary>
    public IReadOnlyList<SavedDynamic> Dynamics { get; }

    public BundleSnapshot(
        bool dynamicOnly,
        IReadOnlyList<SavedSource> sources,
        IReadOnlyList<SavedDynamic> dynamics)
    {
        DynamicOnly = dynamicOnly;
        Sources = sources;
        Dynamics = dynamics;
    }
}

/// <summary>A source text a saved state holds, and how it was loaded.</summary>
public sealed class SavedSource
{
    public string Text { get; }

    /// <summary>The file it came from; null for text given as a string.</summary>
    public string? Path { get; }

    /// <summary>The module a text that declares none was loaded into.</summary>
    public string? Module { get; }
    public bool IntoModule { get; }

    /// <summary>Loaded by <c>reconsult/1</c>, which replaces.</summary>
    public bool Reconsult { get; }

    /// <summary>Loaded or included by the source before it, which does so
    /// again when the state is restored.</summary>
    public bool Nested { get; }

    public SavedSource(string text, string? path = null, string? module = null,
        bool intoModule = false, bool reconsult = false, bool nested = false)
    {
        Text = text;
        Path = path;
        Module = module;
        IntoModule = intoModule;
        Reconsult = reconsult;
        Nested = nested;
    }
}

/// <summary>A dynamic predicate of a saved state. <see cref="Owner"/> is the
/// module that owns it (ADR-038, amendment); null when none does.</summary>
public sealed class SavedDynamic
{
    public string? Owner { get; }
    public PredicateRef Indicator { get; }
    public IReadOnlyList<byte[]> EncodedClauses { get; }

    public SavedDynamic(string? owner, PredicateRef indicator, IReadOnlyList<byte[]> encodedClauses)
    {
        Owner = owner;
        Indicator = indicator;
        EncodedClauses = encodedClauses;
    }
}
