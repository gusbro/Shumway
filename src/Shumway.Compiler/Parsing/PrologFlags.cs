using System.Collections.Generic;

namespace Shumway.Compiler.Parsing;

/// <summary>
/// ISO <c>double_quotes</c> flag values — controls how the parser
/// interprets a double-quoted literal like <c>"abc"</c>.
/// </summary>
public enum DoubleQuotesMode
{
    /// <summary>List of integer character codes — <c>"abc"</c> →
    /// <c>[97, 98, 99]</c>. ISO default.</summary>
    Codes,
    /// <summary>List of one-character atoms — <c>"abc"</c> →
    /// <c>[a, b, c]</c>. Common in SWI Prolog.</summary>
    Chars,
    /// <summary>The string as a single atom — <c>"abc"</c> →
    /// <c>'abc'</c>.</summary>
    Atom,
    /// <summary>SWI compatibility alias for <see cref="Chars"/>. There is no
    /// string type (ADR-047 decision 5); the value is kept distinct only so
    /// <c>current_prolog_flag/2</c> reports back what was set.</summary>
    String,
}

/// <summary>
/// Mutable, parser-visible flag state. The host engine owns
/// one of these and threads a reference through to every
/// <see cref="Parser"/> it constructs so query-time / consult-time
/// <c>set_prolog_flag</c> calls take effect on subsequent parses.
/// Only <c>double_quotes</c> is parser-relevant today; future
/// flags (e.g. <c>occurs_check</c>) can land on this same object.
/// </summary>
public sealed class PrologFlags
{
    // ADR-047 decision 4: chars by default, matching where the modern
    // ecosystem went. Packing made it free — a literal costs n/3 cells in every
    // mode now, so the default no longer has to be chosen for cost.
    public DoubleQuotesMode DoubleQuotes { get; set; } = DoubleQuotesMode.Chars;

    /// <summary>ISO §6.4.2 character-conversion flag. When
    /// <c>true</c>, the lexer maps every character it reads outside
    /// of quoted contexts (quoted atoms, strings, character-code
    /// literals, comments) through <see cref="CharConversion"/>
    /// before tokenizing. ISO doesn't pin a default; matching GNU
    /// Prolog and SWI we keep it <c>off</c> so consult of programs
    /// that don't set it sees no surprise transformations.</summary>
    public bool CharConversionEnabled { get; set; }

    /// <summary>Arity/Prolog32 compatibility mode (the
    /// <c>arity_compat</c> prolog flag; also <c>shumway-compile
    /// --arity</c>). Off by default. Enables, and will keep
    /// accumulating, Arity dialect features: <c>$...$</c> quoted
    /// atoms (a <c>$</c> inside doubles, a <c>'</c> needs no
    /// escape), C-preprocessor <c>#line</c> markers (skipped and
    /// honoured — the lexer adopts the directive's line number so
    /// error positions track the original source), and annotated
    /// directive indicators (<c>:- public foo/8:far.</c>,
    /// <c>:- public f/2:system(...)</c> — the annotation after the
    /// <c>:</c> is accepted and ignored).</summary>
    public bool ArityCompat
    {
        get => _arityCompat;
        set
        {
            if (_arityCompat == value) return;
            _arityCompat = value;
            ArityCompatChanged?.Invoke();
        }
    }
    private bool _arityCompat;

    /// <summary>Called when <see cref="ArityCompat"/> changes value.</summary>
    public System.Action? ArityCompatChanged { get; set; }

    /// <summary>The <c>arithmetic_errors</c> flag, which exists under
    /// <c>arity_compat</c> only: <c>err</c>, the default the mode turns on,
    /// makes an evaluation that raises answer the atom <c>err</c> as Arity
    /// does; <c>error</c> keeps the ISO errors.</summary>
    public string ArithmeticErrors { get; set; } = "err";

    /// <summary>Whether arithmetic answers <c>err</c>: the mode is on and its
    /// <c>arithmetic_errors</c> flag says so.</summary>
    public bool ArithmeticAnswersErr => ArityCompat && ArithmeticErrors == "err";

    /// <summary>Digit separators (<c>1_000</c>, <c>1_ 000</c>,
    /// <c>1_ /*c*/ 000</c>) — see <c>Lexer.DigitSeparators</c> for the shape.
    /// On by default: the older standard lexes <c>1_000</c> as the integer 1
    /// followed by the variable <c>_000</c>, which no term position accepts,
    /// so giving the spelling a meaning cannot change any conforming
    /// program.</summary>
    public bool DigitSeparators { get; set; } = true;

    /// <summary>What a same-file predicate whose clauses are not adjacent
    /// (and not declared <c>:- discontiguous</c>) does at load time:
    /// <c>"error"</c> (the default — the split is almost always a bug) or
    /// <c>"warning"</c> (report and accept, the SWI/Trealla field behavior;
    /// the dialect load scopes set this so third-party trees load).</summary>
    public string DiscontiguousCheck { get; set; } = "error";

    /// <summary>SWI-lenient §6.3.1.3: allow a bare operator atom whose priority
    /// exceeds the operand position's maximum (<c>:- dynamic foo/2 as
    /// volatile.</c> — <c>volatile</c> is an fx 1150 operator sitting in
    /// <c>as</c>'s 699 operand slot; SWI reads it as a plain atom). Off by
    /// default — the strict rejection is exactly what the ISO syntax
    /// conformance suite checks — and enabled by the swi dialect load
    /// scope.</summary>
    public bool LenientBareOperatorOperands { get; set; }

    /// <summary>SWI-lenient <c>0''</c> = the quote character — see
    /// <c>Lexer.LenientQuoteCharLiteral</c>. Off by default (ISO); enabled by
    /// the swi dialect load scope.</summary>
    public bool LenientQuoteCharLiteral { get; set; }

    /// <summary>SWI-extension escape sequences in quoted tokens — <c>\e</c>
    /// (ESC), <c>\s</c> (space), <c>\c</c> (skip following layout),
    /// <c>\uXXXX</c>/<c>\UXXXXXXXX</c>. Not ISO: strict reading rejects them
    /// as unknown escapes, which the conformance suite checks. Off by default;
    /// enabled by the swi dialect load scope (ADR-040 — SWI library sources
    /// use them freely).</summary>
    public bool LenientEscapes { get; set; }

    /// <summary>The `encoding` flag: default text encoding for source reads
    /// and newly opened streams that name none (engine name, e.g. utf8 /
    /// utf16le). A BOM and a `:- encoding/1` directive both override it.
    /// Until it is set, UTF-8; under <c>arity_compat</c> one byte a
    /// character, as Arity reads and writes its files (ADR-040).</summary>
    public string DefaultTextEncoding
    {
        get => _defaultTextEncoding ?? (_arityCompat ? ArityTextEncoding : "utf8");
        set => _defaultTextEncoding = value;
    }
    private string? _defaultTextEncoding;

    /// <summary>The encoding in which a character is the byte of its code.</summary>
    public const string ArityTextEncoding = "iso_latin_1";

    /// <summary>SWI argument priority: arguments and list elements are read at
    /// full 1200 priority with the separators suppressed as operators — comma
    /// always, bar only inside lists (where it marks the tail). Verified
    /// against SWI's reader: <c>f(a :- b)</c>, <c>[ :- D1, :- D2 ]</c>
    /// (persistency.pl) and <c>f(a|b)</c> (main.pl) all parse; ISO reads
    /// arguments at 999 and rejects all three. Also gates the SWI
    /// <c>[](Args)</c> zero-name compound (hashtable.pl). Off by default;
    /// enabled by the swi dialect load scope.</summary>
    public bool LenientArgumentPriority { get; set; }

    /// <summary>The conversion table itself: a character maps to its
    /// replacement, missing entries pass through unchanged. The
    /// <c>:- char_conversion(In, Out)</c> directive and the runtime
    /// <c>char_conversion/2</c> builtin write here; the
    /// <c>current_char_conversion/2</c> builtin reads from here.
    /// An identity mapping (In == Out) removes the entry per ISO
    /// §8.14.5.</summary>
    public Dictionary<char, char> CharConversion { get; } = new();

    /// <summary>Command-line argument list, surfaced as the
    /// <c>argv</c> Prolog flag: the program's arguments, without the
    /// program path. The host (REPL or embedding caller) is responsible
    /// for populating this; the engine itself doesn't touch it. Defaults
    /// to an empty list. Each entry is materialised as a Prolog atom.</summary>
    public IReadOnlyList<string> Argv { get; set; } = Array.Empty<string>();

    /// <summary>ISO <c>unknown</c> flag. Controls the engine's
    /// reaction to a call to an undefined predicate: <c>error</c>
    /// (raise <c>existence_error/2</c>, the default), <c>fail</c>
    /// (silently fail), or <c>warning</c> (emit a warning then
    /// fail). Wired through dispatch: every
    /// undefined-procedure point (static Call/Execute sentinels, the
    /// resume-marker fallback, both meta-call dispatchers, the
    /// in-engine hook goal runner) honours it via
    /// <c>Activation.OnUnknown</c>.</summary>
    public string Unknown { get; set; } = "error";

    /// <summary>Turns <c>arity_compat</c> on with the defaults Arity programs
    /// assume: an undefined predicate fails, double-quoted text is a code
    /// list and arithmetic that raises answers <c>err</c>. Every place that
    /// turns the mode on goes through here (the builtin, a reader's
    /// directive, <c>shumway-compile --arity</c>, a bundle's load), so they
    /// cannot disagree; a later <c>set_prolog_flag</c> of any of them still
    /// overrides.</summary>
    public void TurnOnArityCompat()
    {
        ArityCompat = true;
        Unknown = "fail";
        DoubleQuotes = DoubleQuotesMode.Codes;
        ArithmeticErrors = "err";
    }

    /// <summary>ISO <c>occurs_check</c> flag. <c>false</c> (the
    /// default and what Shumway implements) means unification skips
    /// the occurs check; <c>true</c> would enable it, <c>error</c>
    /// would unify-with-error. Informational for now.</summary>
    public string OccursCheck { get; set; } = "false";

    /// <summary><c>verbose</c> flag: <c>normal</c>, the default, or
    /// <c>silent</c>, which the top level's <c>-q</c> sets. While silent,
    /// <c>print_message/2</c> of kind <c>informational</c> prints nothing,
    /// as in SWI-Prolog; a program can read it to stay quiet too.</summary>
    public string Verbose { get; set; } = "normal";

    /// <summary>Shumway-specific flag <c>implicit_dynamic</c>. When
    /// <c>true</c> (the default), <c>assertz/1</c> and <c>asserta/1</c>
    /// on a predicate that has no clauses and no <c>:- dynamic</c>
    /// declaration auto-promote it to a dynamic predicate, matching
    /// SWI-Prolog / SICStus / GNU Prolog behaviour (none of those
    /// engines require <c>:- dynamic foo/N.</c> upfront — the first
    /// assert on an undefined predicate creates it as dynamic).
    /// When <c>false</c>, Shumway preserves the stricter ISO
    /// interpretation: an undeclared predicate raises
    /// <c>permission_error(modify, static_procedure, _)</c>.
    ///
    /// <para>Auto-promotion never fires when the predicate already
    /// has static clauses (consulted from source) or is a registered
    /// builtin — both raise <c>permission_error</c> regardless of the
    /// flag's value, matching every Prolog system's behaviour.</para>
    ///
    /// <para>The flag is settable via
    /// <c>set_prolog_flag(implicit_dynamic, true|false)</c>; the
    /// default (<c>true</c>) is chosen to maximise compatibility with
    /// programs written for other Prolog implementations.</para></summary>
    public bool ImplicitDynamic { get; set; } = true;

    /// <summary>The <c>prefer_rationals</c> flag (ADR-039). When true, <c>/</c>
    /// on two integers yields an exact rational instead of a float. Default
    /// <c>false</c> — ISO / GProlog behaviour, so no conformance-output change.
    /// SWI/Scryer default this on; a program or library sets it via
    /// <c>set_prolog_flag(prefer_rationals, true)</c>.</summary>
    public bool PreferRationals { get; set; } = false;

    /// <summary>How much of an answer a top level prints before eliding: a list
    /// shows this many elements and then <c>|...</c>, a subterm nested deeper
    /// than this shows as <c>...</c>, and the answer as a whole shows at most
    /// this many items. Zero means print everything.
    ///
    /// <para>The total is what actually bounds the output. Per list is not a
    /// bound: a list of lists shows the square of it, and
    /// <c>findall(L, (between(1, 1000, X), length(L, X)), Ls)</c> printed
    /// 55,000 characters with every other rule here respected.</para>
    ///
    /// <para>An answer is read by a person, and <c>numlist(1, 10000000, X)</c>
    /// has an answer nobody wants delivered in full. This affects only what a
    /// top level displays — <c>write/1</c> and friends print what they are
    /// given, because a program's output is not a summary of itself.
    /// <c>set_prolog_flag(answer_max_depth, 0)</c> when the whole thing is
    /// wanted.</para></summary>
    public int AnswerMaxDepth { get; set; } = 100;

    /// <summary>ISO <c>debug</c> flag (§7.11.2.2), as a boolean
    /// (<c>on</c> → <c>true</c>). Shumway has no interactive debugger,
    /// but ISO requires the flag to exist and be settable; stored so
    /// it round-trips through <c>set_prolog_flag</c> /
    /// <c>current_prolog_flag</c>. Default <c>off</c>.</summary>
    public bool Debug { get; set; }

    /// <summary>The <c>compile_mode</c> prolog flag, as a boolean: whether
    /// consult/assert emit the <c>meta dbg_info</c> source-position markers used
    /// to resolve clause-level positions for error stack traces. The flag's atom
    /// values map here as <c>debug</c> → <c>true</c>, <c>release</c> →
    /// <c>false</c>; the default is <c>release</c> (<c>false</c>), so the Tier-0
    /// interpreter does not dispatch a per-clause no-op on every clause entry.
    /// Set <c>compile_mode</c> to <c>debug</c> for clause-precise error
    /// positions. Mirrors <c>shumway-compile</c>'s
    /// <c>--debug</c>/<c>--release</c>.</summary>
    public bool EmitDebugInfo { get; set; } = false;

    /// <summary>ADR-035 — set alongside <see cref="EmitDebugInfo"/> by
    /// <c>compile_mode=debug</c>. Predicates compiled while it is on keep a frame
    /// on every rule clause and emit <c>debug_lastcall</c> for the clause's final
    /// call, which is what makes last-call optimisation a runtime switch (see
    /// <c>debug_lco</c>) and gives a debugger a frame per active goal.</summary>
    public bool DebugCodegen { get; set; } = false;

    /// <summary>ADR-063: whether a fact asserted at run time is kept as the
    /// image of its head and compiled from it, without a term or the clause
    /// compiler. On unless <c>SHUMWAY_IMAGE_FACTS</c> is <c>0</c>, for the
    /// measurement.</summary>
    public bool ImageFacts { get; set; } =
        System.Environment.GetEnvironmentVariable("SHUMWAY_IMAGE_FACTS") != "0";

    /// <summary>ADR-035 — the <c>debug_lco</c> prolog flag: whether the
    /// <c>debug_lastcall</c> sites in debug-compiled code perform last-call
    /// optimisation. Default <c>true</c>, i.e. debug-compiled code runs exactly
    /// like release code until a debugger (or the user) turns LCO off to get the
    /// full call stack back. Pinned at construction by the
    /// <c>SHUMWAY_DEBUG_LCO</c> environment variable (<c>on</c> / <c>off</c>) when
    /// it is set.</summary>
    public bool DebugLco { get; set; } =
        System.Environment.GetEnvironmentVariable("SHUMWAY_DEBUG_LCO") switch
        {
            "off" or "false" or "0" => false,
            _ => true,
        };

    /// <summary>ADR-030 — redundant-cut elimination. When set, whole-module
    /// consult compilation drops the redundant trailing top-level cut from each
    /// static predicate's last clause whose prefix goals are all deterministic
    /// (via <see cref="Shumway.Compiler.Wam.DeterminismAnalysis"/>) — semantically
    /// identical, and it turns <c>Head :- …, call, !.</c> into a clean tail call
    /// eligible for last-call optimisation. Dynamic predicates are excluded.
    /// On by default (proven against the full five-project gate, like ADR-029).</summary>
    public bool ElideRedundantCuts { get; set; } = true;
}
