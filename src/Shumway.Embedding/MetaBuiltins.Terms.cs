using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public static partial class MetaBuiltins
{
    /// <summary><c>atom_to_term(Atom, Term, Bindings)</c> — parses
    /// <c>Atom</c>'s text as a Prolog term, unifies the result with
    /// <c>Term</c>, and unifies <c>Bindings</c> with a list of
    /// <c>'='(Name, Var)</c> compounds for each named variable.</summary>
    public static bool AtomToTerm(Activation engine)
    {
        Cell atomCell = ResolveLocal(engine, engine.GetRegister(0));
        if (atomCell.Tag is Tag.Ref or Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (atomCell.Tag != Tag.Atom)
            throw new ShumwayPrologException(
                IsoError.TypeError("atom", MaterializeRegister(engine, 0)));
        string source = AtomTable.GetById(atomCell.AsAtomId)?.Name ?? "";
        if (!source.TrimEnd().EndsWith(".", StringComparison.Ordinal))
            // Space before the dot: a source ending in a graphic-char atom
            // (`*`, `*/`, `.+`) would otherwise fuse the terminator into the
            // atom (`*.` lexes as one atom, not `*` + end), so the clause reads
            // with no terminator dot. The space keeps the dot a real end token.
            source += " .";

        Term parsed = ParseClauseText(engine, source);

        // Collect variable names from the parsed term in first-occurrence
        // order. Materialise the term once on the heap so each unique name
        // resolves to one shared heap cell, then read back each var's
        // heap-bound value for the bindings list.
        var names = new List<string>();
        CollectNamedVars(parsed, names, new Dictionary<string, int>());

        // Bindings vars must be the term's vars (SWI contract — and what
        // singleton computation and read_term_from_chars build on). Build
        // '=(Name, Var)' pairs whose Var slots share names with the parsed
        // term, then materialise term and pairs together so the
        // Materializer's varMap resolves each name to one shared heap cell.
        // (Materialising the term separately first handed register 1 a copy
        // detached from the bindings — the trap this comment guards.)
        var pairs = new List<Term>(names.Count);
        foreach (string name in names)
        {
            pairs.Add(new CompoundTerm("=", new Term[]
            {
                new AtomTerm(name),
                new VarTerm(name),
            }));
        }
        Term wrapper = new CompoundTerm("$pair", new Term[]
        {
            parsed,
            BuildListTerm(pairs),
        });
        Cell wrapCell = Materializer.MaterializeAsCell(engine, wrapper);
        // wrapCell is Cell.Ref to STR for $pair/2. Args at strBase+2 and +3.
        int wrapBase = wrapCell.AsHeapIndex;
        if (!engine.UnifyRegisterWithHeapAt(1, wrapBase + 2)) return false;
        return engine.UnifyRegisterWithHeapAt(2, wrapBase + 3);
    }

    private static Term BuildListTerm(IReadOnlyList<Term> items)
    {
        Term acc = new AtomTerm("[]");
        for (int i = items.Count - 1; i >= 0; i--)
            acc = new CompoundTerm(".", new[] { items[i], acc });
        return acc;
    }

    /// <summary><c>set_prolog_flag(Flag, Value)</c> — sets a flag. A flag the
    /// engine does not know, or a value outside the flag's domain, raises the
    /// ISO error. A <c>:- set_prolog_flag</c> directive and a bundle's load set
    /// flags the same way (<see cref="ApplySetPrologFlag"/>).</summary>
    public static bool SetPrologFlag(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "set_prolog_flag/2 requires the engine to be hosted by a PrologEngine.");
        Cell flagCell = ResolveLocal(engine, engine.GetRegister(0));
        Cell valueCell = ResolveLocal(engine, engine.GetRegister(1));
        if (flagCell.Tag == Tag.Ref || valueCell.Tag == Tag.Ref)
            throw new ShumwayPrologException(IsoError.InstantiationError(engine));
        ApplySetPrologFlag(host, MaterializeRegister(engine, 0), MaterializeRegister(engine, 1), engine);
        return true;
    }

    /// <summary>Sets a flag as <c>set_prolog_flag/2</c> does, for the builtin,
    /// a consult's directive and a bundle's load alike; <paramref name="live"/>
    /// is the activation the change reaches at once, if any. A flag set under a
    /// consult is recorded for the module loading, as its operators are, so a
    /// bundle compiled through the consult sets it again when it loads.</summary>
    internal static void ApplySetPrologFlag(PrologEngine host, Term flagTerm, Term valueTerm, Activation? live)
    {
        if (SetFlagCore(host, flagTerm, valueTerm, live) && host.CollectingConsult)
            host.NoteConsultFlag(((AtomTerm)flagTerm).Name, AstTermRenderer.RenderQuoted(valueTerm));
    }

    // False for a flag accepted without effect: an SWI source's own, loaded
    // under the swi dialect.
    private static bool SetFlagCore(PrologEngine host, Term flagTerm, Term valueTerm, Activation? live)
    {
        if (flagTerm is VarTerm || valueTerm is VarTerm)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        // §8.17.1.3: the flag-value domain error's culprit is the pair
        // Flag+Value, not the value alone.
        Term FlagValuePair() =>
            new CompoundTerm("+", new[] { flagTerm, valueTerm });
        if (flagTerm is not AtomTerm flagAtom)
            throw new ShumwayPrologException(IsoError.TypeError("atom", flagTerm));

        string flagName = flagAtom.Name;
        if (host.LoadingDialect == SwiShim.LibraryName && SwiShim.IgnoredFlags.Contains(flagName))
            return false;

        // A flag that exists but is not user-settable raises
        // permission_error(modify, flag, F) (§8.17.1.3 c) — checked
        // before the value's type, since the flag itself is the fault.
        switch (flagName)
        {
            case "bounded":
            case "max_integer":
            case "min_integer":
            case "integer_rounding_function":
            case "max_arity":
            case "max_procedure_arity":
            case "dialect":
            case "argv":
            case "tabling":
            case "cwd_scope":
                throw new ShumwayPrologException(IsoError.PermissionError(
                    "modify", "flag", new AtomTerm(flagName)));
        }

        // Checked before the atom rule below, which every other flag follows.
        if (flagName == "answer_max_depth")
        {
            if (valueTerm is not IntTerm depth)
                throw new ShumwayPrologException(
                    IsoError.TypeError("integer", valueTerm));
            if (depth.Value < 0)
                throw new ShumwayPrologException(
                    IsoError.DomainError("not_less_than_zero",
                        new IntTerm(depth.Value)));
            host.Flags.AnswerMaxDepth = (int)System.Math.Min(depth.Value, int.MaxValue);
            return true;
        }

        if (valueTerm is not AtomTerm valueAtom)
            throw new ShumwayPrologException(
                IsoError.TypeError("atom", valueTerm));

        string valueName = valueAtom.Name;

        if (flagName == "double_quotes")
        {
            host.Flags.DoubleQuotes = valueName switch
            {
                "codes"  => Shumway.Compiler.Parsing.DoubleQuotesMode.Codes,
                "chars"  => Shumway.Compiler.Parsing.DoubleQuotesMode.Chars,
                "atom"   => Shumway.Compiler.Parsing.DoubleQuotesMode.Atom,
                "string" => Shumway.Compiler.Parsing.DoubleQuotesMode.String,
                _ => throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair())),
            };
            return true;
        }
        if (flagName == "library_dialect")
        {
            // ADR-040 — the preferred dialect for resolving an ambiguous
            // use_module(library(X)). Distinct from the read-only ISO `dialect`
            // flag (which reports our identity, "shumway").
            try { host.SetLibraryDialect(valueName); }
            catch (System.ArgumentException)
            {
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            }
            return true;
        }
        if (flagName == "unknown")
        {
            if (valueName != "error" && valueName != "fail" && valueName != "warning")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.Unknown = valueName;
            // take effect mid-query: dispatch reads the
            // live engine's OnUnknown, not the host flags.
            if (live is not null) live.OnUnknown = valueName switch
            {
                "fail" => Shumway.Core.UnknownAction.Fail,
                "warning" => Shumway.Core.UnknownAction.Warning,
                _ => Shumway.Core.UnknownAction.Error,
            };
            return true;
        }
        if (flagName == "encoding")
        {
            // Default text encoding for source reads and new streams, kept by
            // its engine name. current_prolog_flag/2 chooses the name to show.
            string? norm = Shumway.Core.TextEncodings.NameToEngineName(valueName);
            if (norm is null)
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.DefaultTextEncoding = norm;
            (live?.Streams ?? host.Streams).DefaultEncodingName = norm;
            return true;
        }
        if (flagName == "lenient_escapes")
        {
            // Non-ISO escape sequences (SWI's fixed-width unicode escapes
            // and friends) in all subsequent reads. Strict ISO rejects them
            // (the conformance suite checks), so this is opt-in — the
            // Logtalk adapter sets it, matching the reference backend.
            if (valueName != "true" && valueName != "false")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.LenientEscapes = valueName == "true";
            return true;
        }
        if (flagName == "discontiguous_check")
        {
            if (valueName != "error" && valueName != "warning")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.DiscontiguousCheck = valueName;
            return true;
        }
        if (flagName == "arity_compat")
        {
            // Arity/Prolog32 compatibility mode. The parse-time
            // features ($...$ atoms, #line, directive annotations) apply to
            // subsequent consults; the ClauseReader's directive pre-pass
            // handles a mid-file flip.
            if (valueName != "true" && valueName != "false")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            if (valueName == "true")
            {
                // Undefined predicates fail and double-quoted text is codes
                // (the engine's default is chars, ADR-047 decision 4).
                host.Flags.TurnOnArityCompat();
                if (live is not null) live.OnUnknown = Shumway.Core.UnknownAction.Fail;
                host.UseArityStreamDefaults(true);
            }
            else
            {
                host.Flags.ArityCompat = false;
                host.UseArityStreamDefaults(false);
            }
            // ADR-015, amendment of 2026-12-07: from the next call on.
            if (live is not null)
            {
                live.ImmediateView = valueName == "true";
                live.ArithmeticAnswersErr = host.Flags.ArithmeticAnswersErr;
            }
            return true;
        }
        if (flagName == "arithmetic_errors" && host.Flags.ArityCompat)
        {
            // Exists under arity_compat only; without the mode the name is
            // unknown, as below.
            if (valueName != "err" && valueName != "error")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.ArithmeticErrors = valueName;
            if (live is not null) live.ArithmeticAnswersErr = host.Flags.ArithmeticAnswersErr;
            return true;
        }
        if (flagName == "occurs_check")
        {
            if (valueName != "false" && valueName != "true" && valueName != "error")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.OccursCheck = valueName;
            // Applies from the next unification, not the next query: the
            // engine snapshot exists for query setup, but a program that
            // sets the flag mid-body means it — leaving the running
            // activation on the old mode would be the very "set it and
            // nothing changes" the flag was reported for.
            if (live is not null) live.OccursMode = valueName switch
            {
                "true" => 1, "error" => 2, _ => 0,
            };
            return true;
        }
        if (flagName == "verbose")
        {
            if (valueName != "normal" && valueName != "silent")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.Verbose = valueName;
            return true;
        }
        if (flagName == "implicit_dynamic")
        {
            if (valueName != "true" && valueName != "false")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.ImplicitDynamic = valueName == "true";
            return true;
        }
        if (flagName == "prefer_rationals")
        {
            // ADR-039 — takes effect immediately on the running activation too,
            // so `set_prolog_flag(prefer_rationals, true), X is 1/3` is rational
            // within one query.
            if (valueName != "true" && valueName != "false")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.PreferRationals = valueName == "true";
            if (live is not null) live.PreferRationals = host.Flags.PreferRationals;
            return true;
        }
        if (flagName == "compile_mode")
        {
            if (valueName != "debug" && valueName != "release")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.EmitDebugInfo = host.Flags.DebugCodegen = valueName == "debug";
            return true;
        }
        if (flagName == "debug_lco")
        {
            // ADR-035 — last-call optimisation for debug-compiled code. Takes
            // effect immediately, on the running activation as well as on later
            // queries: flipping it is the whole point (a debugger does it from
            // the Immediate window mid-session).
            if (valueName != "on" && valueName != "off")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.DebugLco = valueName == "on";
            if (live is not null) live.LastCallOptimisation = host.Flags.DebugLco;
            return true;
        }
        if (flagName == "char_conversion")
        {
            // ISO §7.11.2.1 — whether read-time character conversion
            // (the table) is applied.
            if (valueName != "on" && valueName != "off")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.CharConversionEnabled = valueName == "on";
            return true;
        }
        if (flagName == "debug")
        {
            // ISO §7.11.2.2 — Shumway has no interactive debugger, but
            // the flag itself is required; accepted and stored.
            if (valueName != "on" && valueName != "off")
                throw new ShumwayPrologException(
                    IsoError.DomainError("flag_value", FlagValuePair()));
            host.Flags.Debug = valueName == "on";
            return true;
        }

        throw new ShumwayPrologException(
            IsoError.DomainError("prolog_flag", new AtomTerm(flagName)));
    }

    /// <summary><c>current_prolog_flag(Flag, Value)</c> — reads a flag's
    /// current value. Recognised flags:
    /// <list type="bullet">
    /// <item><c>double_quotes</c> — parser-visible (set via
    /// <c>set_prolog_flag</c>).</item>
    /// <item><c>argv</c> — command-line argument list (list of atoms),
    /// populated by the host.</item>
    /// <item><c>dialect</c> — <c>shumway</c>.</item>
    /// <item><c>bounded</c> — <c>false</c> (Shumway has BigInt).</item>
    /// <item><c>integer_rounding_function</c> — <c>toward_zero</c>.</item>
    /// <item><c>unknown</c>, <c>occurs_check</c> — informational
    /// flag state (engine doesn't yet vary behaviour on them).</item>
    /// <item><c>max_arity</c> — <c>unbounded</c>; <c>max_procedure_arity</c> — 1023 (stc#70).</item>
    /// <item><c>version_data</c> — <c>shumway(Major, Minor, Patch, Build)</c>,
    /// the engine version (the GProlog/SWI convention consumers like the
    /// Logtalk adapter query); <c>Build</c> lists <c>Name-Value</c> pairs,
    /// <c>git</c>, <c>runtime</c> and <c>arch</c>
    /// (<see cref="PrologEngine.BuildInfo"/>).</item>
    /// </list>
    /// With Flag unbound, every flag is enumerated on backtracking
    /// (ISO §8.17.2).</summary>
    public static bool CurrentPrologFlag(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "current_prolog_flag/2 requires the engine to be hosted by a PrologEngine.");

        Cell flagCell = ResolveLocal(engine, engine.GetRegister(0));
        if (flagCell.Tag == Tag.Ref)
        {
            // Unbound flag — enumerate every readable flag as a
            // backtrackable cursor (the stream_property/2 pattern).
            int returnPc = engine.BuiltinReturnPc;
            return IndexEnumCursor.Start(
                engine, EnumerableFlags.Length, 2, returnPc,
                (e, i) => PrologFlagUnify(e, host, i));
        }
        if (flagCell.Tag != Tag.Atom)
            throw new Shumway.Core.PrologRuntimeException(
                "type_error", "atom", engine, flagCell);
        string flagName = AtomTable.GetById(flagCell.AsAtomId)?.Name ?? "";

        switch (flagName)
        {
            case "double_quotes":
                return UnifyAtom(engine, 1, host.Flags.DoubleQuotes switch
                {
                    Shumway.Compiler.Parsing.DoubleQuotesMode.Codes  => "codes",
                    Shumway.Compiler.Parsing.DoubleQuotesMode.Chars  => "chars",
                    Shumway.Compiler.Parsing.DoubleQuotesMode.Atom   => "atom",
                    _ => "string",
                });

            case "argv":
            {
                // Build a Prolog list-of-atoms via the standard
                // term materialiser, then unify with register 1.
                Term listTerm = BuildAtomList(host.Flags.Argv);
                Cell listCell = Materializer.MaterializeAsCell(engine, listTerm);
                return engine.UnifyRegisterWithCell(1, listCell);
            }

            case "dialect":
                return UnifyAtom(engine, 1, "shumway");

            case "cwd_scope":   // ADR-071; the host chooses, a program only reads it
                return UnifyAtom(engine, 1,
                    engine.EngineDirectory is { IsPerEngine: true } ? "engine" : "process");

            case "pid":   // read-only, as in SWI; same value pid/1 reports
                return engine.UnifyRegisterWithCell(1,
                    Cell.Int(System.Environment.ProcessId));

            // SWI's platform flags: each exists only on its platform (reading
            // it elsewhere fails silently), which is what portable code's
            // `( current_prolog_flag(windows, true) -> ... ; ... )` relies on.
            case "windows":
                return OperatingSystem.IsWindows() && UnifyAtom(engine, 1, "true");
            case "unix":
                return (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
                        || OperatingSystem.IsFreeBSD())
                    && UnifyAtom(engine, 1, "true");
            case "apple":
                return OperatingSystem.IsMacOS() && UnifyAtom(engine, 1, "true");

            case "version_data":
            {
                // The values are atoms: a hash of digits alone is not a number.
                Term build = new AtomTerm("[]");
                var info = PrologEngine.BuildInfo;
                for (int i = info.Count - 1; i >= 0; i--)
                    build = new CompoundTerm(".", new Term[]
                    {
                        new CompoundTerm("-", new Term[] { new AtomTerm(info[i].Name), new AtomTerm(info[i].Value) }),
                        build,
                    });
                Term versionTerm = new CompoundTerm("shumway", new Term[]
                {
                    new IntTerm(PrologEngine.VersionMajor),
                    new IntTerm(PrologEngine.VersionMinor),
                    new IntTerm(PrologEngine.VersionPatch),
                    build,
                });
                Cell versionCell = Materializer.MaterializeAsCell(engine, versionTerm);
                return engine.UnifyRegisterWithCell(1, versionCell);
            }

            case "library_dialect":   // ADR-040 — preferred shim dialect
                return UnifyAtom(engine, 1, host.ActiveLibraryDialect ?? "auto");

            case "bounded":
                return UnifyAtom(engine, 1, "false");

            // The engine has tabling (semi-naive, phase 7); Trealla programs
            // probe the flag before using `:- table` (their dcg_tabling).
            case "tabling":
                return UnifyAtom(engine, 1, "true");

            case "integer_rounding_function":
                return UnifyAtom(engine, 1, "toward_zero");

            case "unknown":
                return UnifyAtom(engine, 1, host.Flags.Unknown);

            case "occurs_check":
                return UnifyAtom(engine, 1, host.Flags.OccursCheck);

            case "verbose":
                return UnifyAtom(engine, 1, host.Flags.Verbose);

            case "implicit_dynamic":
                return UnifyAtom(engine, 1, host.Flags.ImplicitDynamic ? "true" : "false");

            case "prefer_rationals":
                return UnifyAtom(engine, 1, host.Flags.PreferRationals ? "true" : "false");

            case "answer_max_depth":
                return engine.UnifyRegisterWithCell(1, Cell.Int(host.Flags.AnswerMaxDepth));

            case "discontiguous_check":
                return UnifyAtom(engine, 1, host.Flags.DiscontiguousCheck);

            case "lenient_escapes":
                return UnifyAtom(engine, 1,
                    host.Flags.LenientEscapes ? "true" : "false");

            case "encoding":
            {
                Cell value = ResolveLocal(engine, engine.GetRegister(1));
                return UnifyAtom(engine, 1, EncodingNameFor(engine, host.Flags.DefaultTextEncoding,
                    value.Tag == Tag.Atom ? AtomTable.GetById(value.AsAtomId)?.Name : null));
            }

            case "arity_compat":
                return UnifyAtom(engine, 1, host.Flags.ArityCompat ? "true" : "false");

            case "arithmetic_errors" when host.Flags.ArityCompat:
                return UnifyAtom(engine, 1, host.Flags.ArithmeticErrors);

            case "compile_mode":
                return UnifyAtom(engine, 1, host.Flags.EmitDebugInfo ? "debug" : "release");

            case "debug_lco":   // ADR-035
                return UnifyAtom(engine, 1, host.Flags.DebugLco ? "on" : "off");

            case "char_conversion":
                return UnifyAtom(engine, 1, host.Flags.CharConversionEnabled ? "on" : "off");

            case "debug":
                return UnifyAtom(engine, 1, host.Flags.Debug ? "on" : "off");

            case "min_integer":
            case "max_integer":
                // ISO 7.11.1: these flags carry a value only on a bounded
                // processor, and Shumway is unbounded (BigInt past the
                // inline fixnum). The names are still recognised — they are
                // ISO-spec flags, so no domain_error — but the query fails,
                // exactly Trealla's model. That failure is also what keeps
                // portable probes sound: Logtalk arbitrary's integer edge
                // cases call current_prolog_flag(max_integer, _) unguarded
                // inside a findall — a fail contributes no edge case, an
                // error would tear the generator down.
                return false;

            case "max_arity":
                // ISO allows an integer or unbounded, and unbounded is the
                // truth here (issue #106): a term's arity is limited only
                // by address space, and running into that capacity answers
                // resource_error(finite_memory), not a flag-derived
                // representation_error. SICStus reports the same.
                return UnifyAtom(engine, 1, "unbounded");

            case "max_procedure_arity":
                // stc#70: with max_arity unbounded, procedures may still be
                // capped. Terms of any width are fine; defining a predicate
                // past this raises representation_error(max_procedure_arity).
                return engine.UnifyRegisterWithCell(
                    1, Cell.Int(Shumway.Core.RuntimeCaps.MaxProcedureArity));

            default:
                // §8.17.2.3: an atom that names no flag is a domain error,
                // not a quiet failure.
                throw new Shumway.Core.PrologRuntimeException(
                    "domain_error", "prolog_flag", engine, flagCell);
        }
    }

    /// <summary>The flags <c>current_prolog_flag/2</c> enumerates when
    /// its first argument is unbound. Every readable flag appears here;
    /// the value is produced by the same bound-name switch.</summary>
    private static readonly string[] EnumerableFlags =
    {
        "bounded", "max_arity", "max_procedure_arity",
        "integer_rounding_function",
        "double_quotes", "unknown", "occurs_check", "char_conversion",
        "debug", "dialect", "library_dialect", "version_data", "argv", "pid",
        "implicit_dynamic", "arity_compat", "arithmetic_errors", "lenient_escapes", "encoding",
        "compile_mode", "debug_lco", "prefer_rationals", "answer_max_depth",
        "tabling", "verbose", "cwd_scope",
    };

    private static bool PrologFlagUnify(Activation engine, PrologEngine host, int idx)
    {
        // A flag of the mode alone is not there without it.
        if (EnumerableFlags[idx] == "arithmetic_errors" && !host.Flags.ArityCompat) return false;
        if (!UnifyAtom(engine, 0, EnumerableFlags[idx])) return false;
        // Register 0's variable is now bound to the flag name, so
        // re-entering the builtin takes the bound-name switch and
        // unifies register 1 with the flag's value.
        return CurrentPrologFlag(engine);
    }

    /// <summary>Constructs the AST Term for a Prolog list whose
    /// elements are atoms drawn from <paramref name="items"/>.
    /// Right-leaning <c>.</c>/2 cons-cell shape, terminated by
    /// <c>[]</c>.</summary>
    private static Term BuildAtomList(IReadOnlyList<string> items)
    {
        Term acc = new AtomTerm("[]");
        for (int i = items.Count - 1; i >= 0; i--)
            acc = new CompoundTerm(".", new Term[] { new AtomTerm(items[i]), acc });
        return acc;
    }

    private static bool UnifyAtom(Activation engine, int register, string name)
    {
        int aid = AtomTable.Intern(name, permanent: true).Id;
        return engine.UnifyRegisterWithCell(register, Cell.Atom(aid));
    }

    /// <summary><c>statistics(?Key, ?Value)</c> — timing/resource statistics,
    /// the SWI/Scryer/GNU idiom. Supported keys:
    /// <list type="bullet">
    /// <item><c>runtime</c> / <c>walltime</c> — <c>[Total_ms, SinceLast_ms]</c>;
    /// <c>runtime</c> is process CPU time, <c>walltime</c> is wall-clock. The
    /// second element is the elapsed time since the previous call with the same
    /// key, so <c>statistics(runtime, _), Goal, statistics(runtime, [_, T])</c>
    /// times <c>Goal</c>.</item>
    /// <item><c>cputime</c> / <c>process_cputime</c> — CPU time in seconds
    /// (float).</item>
    /// <item><c>real_time</c> — wall-clock seconds since the engine started
    /// (float).</item>
    /// <item><c>user_time</c> / <c>system_time</c> / <c>cpu_time</c> —
    /// <c>[Total_ms, SinceLast_ms]</c>, split as the host reports it.</item>
    /// <item><c>global_stack</c> (the heap) / <c>local_stack</c> /
    /// <c>trail_stack</c> / <c>cstr_stack</c> — <c>[UsedBytes, FreeBytes]</c>
    /// of the running query's areas.</item>
    /// <item><c>atoms</c> — <c>[InUse, Free]</c> of the process-wide table.</item>
    /// </list>
    /// Any other key raises <c>domain_error(statistics_key, Key)</c>, a
    /// non-atom included: answering an unknown key with zeroes reads as a
    /// measurement and is not one.</summary>
    /// <summary><c>'$heap_live'(-Live, -Total, -AttrRecords)</c> — runs the mark
    /// phase and reports how many heap cells are reachable plus how many
    /// attribute records the table holds, without moving anything. Answers "how
    /// much would a collector recover here, and how much of the table is
    /// bookkeeping".</summary>
    public static bool HeapLive(Activation engine)
    {
        var (live, total) = engine.HeapLiveProbe();
        return engine.UnifyRegisterWithCell(0, Cell.Int(live))
            && engine.UnifyRegisterWithCell(1, Cell.Int(total))
            && engine.UnifyRegisterWithCell(2, Cell.Int(engine.AttrRecordCount));
    }

    /// <summary><c>'$any_attvars'</c> — succeeds iff this activation holds any
    /// attribute records at all, in O(1).
    ///
    /// <para>The top level wraps every query in <c>copy_term/3</c> so it can
    /// project residual constraints, which copies the whole answer on the heap
    /// for every solution: measured, 4.6 of the 7.8 seconds an answer of 4.5
    /// million cells took. With no attributed variable anywhere there is no
    /// residual to find, and this says so without walking anything.</para></summary>
    public static bool AnyAttVars(Activation engine) => engine.AttrRecordCount > 0;

    /// <summary><c>'$heap_root_diag'</c> — the stack-roots GC arc's
    /// diagnostic: attributes retained heap cells to the individual roots
    /// (registers, stack slots classified by frame/CP) that keep them alive,
    /// printing the top offenders to stderr. Moves nothing.</summary>
    public static bool HeapRootDiag(Activation engine)
    {
        engine.HeapRootAttributionProbe();
        return true;
    }

    /// <summary><c>'$stack_top'(-Top)</c> — the control stack's current top
    /// slot index. Diagnostic: bounded-memory pins assert a deterministic
    /// LCO loop keeps it flat (dead choice points under reused frames used
    /// to leak ~15 slots per iteration).</summary>
    public static bool StackTopDiag(Activation engine)
        => engine.UnifyRegisterWithCell(0, Cell.Int(engine.StackTop));

    /// <summary><c>term_cells(@Term, -Cells)</c> — the number of heap cells the
    /// term occupies, counting shared substructure once.
    ///
    /// <para>ADR-047: making a packed list indistinguishable from the cons list
    /// it denotes leaves someone debugging a memory problem with no way to ask
    /// what their text is costing. This answers the question they actually
    /// have. It reports a resource, so unlike a boolean "is it packed?" there
    /// is nothing here for a program to branch on — which is what keeps the
    /// representation unobservable while still being measurable.</para></summary>
    public static bool TermCells(Activation engine)
    {
        var seen = new HashSet<int>();
        var work = new List<Cell> { engine.GetRegister(0) };
        while (work.Count > 0)
        {
            Cell c = work[^1];
            work.RemoveAt(work.Count - 1);
            switch (c.Tag)
            {
                case Tag.Ref:
                {
                    int addr = engine.Deref(c.AsHeapIndex);
                    if (!seen.Add(addr)) break;
                    Cell target = engine.GetHeap(addr);
                    // An unbound variable is its cell; anything else continues.
                    if (target.Tag != Tag.Ref || target.AsHeapIndex != addr)
                        work.Add(target);
                    break;
                }
                case Tag.AttVar:
                    seen.Add(c.AsHeapIndex);
                    break;
                case Tag.Float:
                    seen.Add(c.FloatPairedIndex);
                    break;
                case Tag.Str:
                {
                    int f = c.AsHeapIndex;
                    if (!seen.Add(f)) break;
                    var (_, arity) = FunctorTable.Lookup(engine.GetHeap(f).AsFunctorId);
                    for (int i = 1; i <= arity; i++)
                        if (seen.Add(f + i)) work.Add(engine.GetHeap(f + i));
                    break;
                }
                case Tag.Lis:
                {
                    int h = c.AsHeapIndex;
                    if (seen.Add(h)) work.Add(engine.GetHeap(h));
                    if (seen.Add(h + 1)) work.Add(engine.GetHeap(h + 1));
                    break;
                }
                case Tag.Pstr:
                {
                    // Header, buffer run and tail. A slice shares the buffer of
                    // the list it came from, and the set counts each address
                    // once, so two slices of one string do not double-count.
                    int tail = engine.GetPstrTailIndexOf(c);
                    for (int i = c.AsPstrBufferIndex; i <= tail; i++) seen.Add(i);
                    work.Add(engine.GetHeap(tail));
                    break;
                }
            }
        }
        return engine.UnifyRegisterWithCell(1, Cell.Int(seen.Count));
    }

    public static bool Statistics2(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "statistics/2 requires the engine to be hosted by a PrologEngine.");
        Cell keyCell = ResolveLocal(engine, engine.GetRegister(0));
        if (keyCell.Tag == Tag.Ref || keyCell.Tag == Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        string key = keyCell.Tag == Tag.Atom
            ? AtomTable.GetById(keyCell.AsAtomId)?.Name ?? "" : "";
        switch (key)
        {
            case "runtime":
            case "cpu_time":
            {
                long total = PrologEngine.StatsRuntimeMs();
                return UnifyMsPair(engine, total, host.StatsTakeDelta(key, total));
            }
            case "user_time":
            {
                long total = PrologEngine.StatsUserTimeMs();
                return UnifyMsPair(engine, total, host.StatsTakeDelta(key, total));
            }
            case "system_time":
            {
                long total = PrologEngine.StatsSystemTimeMs();
                return UnifyMsPair(engine, total, host.StatsTakeDelta(key, total));
            }
            case "walltime":
            {
                long total = host.StatsWalltimeMs();
                return UnifyMsPair(engine, total, host.StatsTakeDelta(key, total));
            }
            case "cputime":
            case "process_cputime":
                return engine.UnifyRegisterWithCell(1, Materializer.MaterializeAsCell(
                    engine, new FloatTerm(PrologEngine.StatsRuntimeMs() / 1000.0)));
            case "real_time":
                return engine.UnifyRegisterWithCell(1, Materializer.MaterializeAsCell(
                    engine, new FloatTerm(host.StatsWalltimeMs() / 1000.0)));
            // Areas, in bytes, of the query that is asking: used and still
            // free, which is what the GNU keys mean.
            case "global_stack":
                return UnifyMsPair(engine, (long)engine.HeapTop * 8,
                                   (long)(engine.HeapCapacity - engine.HeapTop) * 8);
            case "local_stack":
                return UnifyMsPair(engine, (long)engine.StackTop * 8,
                                   (long)(engine.StackCapacity - engine.StackTop) * 8);
            case "trail_stack":
                return UnifyMsPair(engine, (long)engine.BindingTrailTop * 8,
                                   (long)(engine.BindingTrailCapacity
                                          - engine.BindingTrailTop) * 8);
            // ADR-004: the second trail is where the constraint bookkeeping
            // (attribute records, wakeups) is undone from.
            case "cstr_stack":
                return UnifyMsPair(engine, (long)engine.ExtraTrailTop * 8,
                                   (long)(engine.ExtraTrailCapacity
                                          - engine.ExtraTrailTop) * 8);
            case "inferences":
                // The interpreter's count. With compiled code running it is the
                // interpreter's share only, and a call counts itself, so the
                // value is never 0 and two readings always differ.
                if (engine.CompiledCodeActive?.Invoke() == true) engine.Inferences++;
                return engine.UnifyRegisterWithCell(1, Cell.Int(engine.Inferences));
            case "atoms":
                return UnifyMsPair(engine,
                                   AtomTable.TransientCount + AtomTable.PermanentCount,
                                   0);
            default:
            {
                Term culprit = engine.MaterializeCellToTerm is { } mat
                    && mat(keyCell) is Term t ? t : new VarTerm("_");
                throw new ShumwayPrologException(
                    IsoError.DomainError("statistics_key", culprit));
            }
        }
    }

    /// <summary><c>statistics/0</c> — writes a short report of where the time
    /// and the memory went, to the current output.
    ///
    /// <para>The counters are the running activation's, which is the only place
    /// they exist: an engine's heap and trails belong to the query in progress.
    /// So this reports what the query calling it is using at that moment —
    /// which is what someone typing <c>statistics.</c> after a run wants to
    /// know.</para></summary>
    public static bool Statistics0(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "statistics/0 requires the engine to be hosted by a PrologEngine.");

        long runtime = PrologEngine.StatsRuntimeMs();
        var report = new System.Text.StringBuilder();
        report.Append("Runtime:   ").Append(Seconds(runtime))
              .Append(" sec  (").Append(runtime).Append(" ms)\n");
        report.Append("Walltime:  ").Append(Seconds(host.StatsWalltimeMs()))
              .Append(" sec\n");
        report.Append("Heap:      ").Append(Count(engine.HeapTop)).Append(" cells in use of ")
              .Append(Count(engine.HeapCapacity)).Append(" (")
              .Append(Count((long)engine.HeapCapacity * 8 / 1024)).Append(" KB)\n");
        // ADR-016 — this ENGINE's collections, this query included: a top level
        // asks what the session has done, and per-query counters answered with
        // the same zeroes every time.
        //
        // Both numbers, too. A collector that ran and found the whole heap live
        // is not a collector that never ran, and reporting only the compacting
        // ones said "0 collections" for both — including for a query whose
        // memory came back through backtracking rather than through the
        // collector at all.
        long gcRuns = host.GcRunsTotal + engine.HeapGcRuns;
        long gcMoved = host.GcCompactingTotal + engine.HeapGcCount;
        long gcCells = host.GcReclaimedCellsTotal + engine.HeapGcReclaimedCells;
        report.Append("Heap GC:   ").Append(Count(gcRuns))
              .Append(gcRuns == 1 ? " run, " : " runs, ")
              .Append(Count(gcMoved)).Append(" compacting, ")
              .Append(Count(gcCells)).Append(" cells reclaimed\n");
        // ADR-004 — two trails, reported as the two they are.
        // How much of that heap is packed text. Reported as a resource, like
        // every other line here — it is the answer to "is my text costing what
        // I think", which ADR-047 deliberately gives no boolean for.
        int packed = 0;
        for (int i = 0; i < engine.HeapTop; i++)
            if (engine.GetHeap(i).Tag == Tag.PstrBuffer) packed++;
        report.Append("Packed:    ").Append(Count(packed))
              .Append(" cells of packed text (")
              .Append(Count((long)packed * Cell.PstrCodeUnitsPerBuffer))
              .Append(" characters)\n");
        report.Append("Trail:     ").Append(Count(engine.BindingTrailTop))
              .Append(" bindings, ").Append(Count(engine.ExtraTrailTop)).Append(" other\n");
        report.Append("Stack:     ").Append(Count(engine.StackTop)).Append(" words in use of ")
              .Append(Count(engine.StackCapacity)).Append('\n');
        // ADR-003 — the atom table is process-wide, and so are its GC numbers.
        report.Append("Atoms:     ").Append(Count(AtomTable.TransientCount))
              .Append(" transient + ").Append(Count(AtomTable.PermanentCount))
              .Append(" permanent (").Append(Count(AtomTable.SweepCount))
              .Append(AtomTable.SweepCount == 1 ? " sweep, " : " sweeps, ")
              .Append(Count(AtomTable.SweptAtoms)).Append(" atoms reclaimed)\n");

        // The current output, so with_output_to/2 and set_output/1 capture
        // the report — which is also what the doc line always promised.
        Shumway.Builtins.IOBuiltins.CurrentWriter(engine).Write(report.ToString());
        return true;

        static string Seconds(long ms) => (ms / 1000.0).ToString("0.000",
            System.Globalization.CultureInfo.InvariantCulture);
        // Grouped, because these numbers are read rather than computed with.
        static string Count(long n) => n.ToString("N0",
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool UnifyMsPair(Activation engine, long total, long sinceLast)
    {
        Term list = new CompoundTerm(".", new Term[]
        {
            new IntTerm(total),
            new CompoundTerm(".", new Term[] { new IntTerm(sinceLast), new AtomTerm("[]") }),
        });
        return engine.UnifyRegisterWithCell(1, Materializer.MaterializeAsCell(engine, list));
    }

    /// <summary><c>prolog_load_context(?Key, ?Value)</c> — SWI/Scryer load-context
    /// introspection, the way a <c>term_expansion</c>/<c>goal_expansion</c> hook
    /// reads the module it is expanding for (the module is not a hook argument).
    /// Keys: <c>module</c> (the module being loaded), <c>file</c> / <c>source</c>
    /// (its path), <c>directory</c> (its directory). Fails outside a consult, or
    /// for a key whose value is unknown.</summary>
    public static bool PrologLoadContext2(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        Term keyTerm = RegisterMarshalling.ReadRegisterAsTerm(engine, 0);
        if (keyTerm is VarTerm)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (keyTerm is not AtomTerm key)
            throw new ShumwayPrologException(
                IsoError.TypeError("atom", keyTerm));
        // ADR-044: the file/directory answers are paths, so canonical form.
        string? value = key.Name switch
        {
            "module" => host._currentLoadModule,
            "file" or "source" => host._currentLoadFile is { } f
                ? PrologPath.ToCanonical(f) : null,
            "directory" => host._consultBaseDir is { } d
                ? PrologPath.ToCanonicalDirectory(d) : null,
            _ => null,
        };
        if (value is null) return false;
        int aid = AtomTable.Intern(value, permanent: true).Id;
        return engine.UnifyRegisterWithCell(1, Cell.Atom(aid));
    }

    /// <summary><c>absolute_file_name(+FileSpec, -Absolute)</c> —
    /// resolves a file path to an absolute one. The basic 2-arg
    /// form: <c>FileSpec</c> must be a bound atom or PSTR; the
    /// result is the absolute path as an atom. Internally just
    /// <see cref="Path.GetFullPath(string)"/>, so the resolution
    /// is relative to the current working directory of the host
    /// process.
    ///
    /// <para>ADR-038: a <c>library(X)</c> spec resolves through the engine's
    /// library search path (the same one <c>use_module(library(X))</c> uses) to
    /// the absolute path of <c>X.pl</c> / <c>X.shum</c>; an unresolved alias
    /// fails.</para>
    ///
    /// <para>Not supported: SWI's 3-arg form with options
    /// (<c>extensions</c>, <c>file_type</c>, <c>access</c>) — those need a small
    /// option parser. Add when a program actually needs them.</para></summary>
    public static bool AbsoluteFileName2(Activation engine)
    {
        // ADR-038 — resolve a library(X) alias off the search path.
        if (RegisterMarshalling.ReadRegisterAsTerm(engine, 0)
                is CompoundTerm { Functor: "library", Args: [AtomTerm libName] })
        {
            if (engine.Host is PrologEngine libHost
                && libHost.TryResolveLibrary(libName.Name, out string libPath))
            {
                int laid = AtomTable.Intern(libPath, permanent: true).Id;
                return engine.UnifyRegisterWithCell(1, Cell.Atom(laid));
            }
            return false;
        }
        if (!TryGetStringArg(engine, 0, out string spec))
            return false;
        try
        {
            // ADR-044 (amended): a trailing separator is kept as written and
            // never added, so the answer does not depend on what exists.
            string absolute = PrologPath.ToCanonical(engine.FullOsPath(spec));
            int aid = AtomTable.Intern(absolute, permanent: true).Id;
            return engine.UnifyRegisterWithCell(1, Cell.Atom(aid));
        }
        catch (ArgumentException)
        {
            throw new ShumwayPrologException(
                IsoError.DomainError("source_sink", new AtomTerm(spec)));
        }
        catch (PathTooLongException)
        {
            throw new ShumwayPrologException(
                IsoError.RepresentationError("max_path_length"));
        }
    }

    /// <summary><c>file_name_extension(?Base, ?Ext, ?Full)</c> —
    /// SWI / SICStus shape. Two productive modes:
    /// <list type="bullet">
    /// <item><c>Full</c> bound → split at the last '.', unify
    /// <c>Base</c> with everything before and <c>Ext</c> with
    /// everything after. A file with no '.' produces
    /// <c>Ext = ''</c> and <c>Base = Full</c>.</item>
    /// <item><c>Base</c> and <c>Ext</c> bound → compose as
    /// <c>Base + '.' + Ext</c>, or just <c>Base</c> when <c>Ext</c>
    /// is the empty atom.</item>
    /// </list>
    /// Other combinations raise <c>instantiation_error</c>.</summary>
    public static bool FileNameExtension3(Activation engine)
    {
        Cell baseCell = ResolveLocal(engine, engine.GetRegister(0));
        Cell extCell = ResolveLocal(engine, engine.GetRegister(1));
        Cell fullCell = ResolveLocal(engine, engine.GetRegister(2));

        // Decompose mode: Full is bound, compute Base + Ext.
        if (fullCell.Tag == Tag.Atom)
        {
            string full = AtomTable.GetById(fullCell.AsAtomId)?.Name ?? "";
            int dot = full.LastIndexOf('.');
            string @base, ext;
            if (dot < 0)
            {
                @base = full;
                ext = "";
            }
            else
            {
                @base = full[..dot];
                ext = full[(dot + 1)..];
            }
            return UnifyAtom(engine, 0, @base) && UnifyAtom(engine, 1, ext);
        }

        // Compose mode: Base and Ext bound, build Full.
        if (baseCell.Tag == Tag.Atom && extCell.Tag == Tag.Atom)
        {
            string @base = AtomTable.GetById(baseCell.AsAtomId)?.Name ?? "";
            string ext = AtomTable.GetById(extCell.AsAtomId)?.Name ?? "";
            string full = ext.Length == 0 ? @base : @base + "." + ext;
            return UnifyAtom(engine, 2, full);
        }

        // At least one side underspecified.
        throw new ShumwayPrologException(IsoError.InstantiationError());
    }

    /// <summary><c>is_digit(+Char)</c> — true when <c>Char</c> is a
    /// one-character atom whose code is an ASCII digit. SICStus and
    /// older SWI versions ship it; Blint.pl uses it inside
    /// number-parsing helpers.</summary>
    public static bool IsDigit1(Activation engine)
    {
        Cell cell = ResolveLocal(engine, engine.GetRegister(0));
        if (cell.Tag == Tag.Ref || cell.Tag == Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (cell.Tag != Tag.Atom) return false;
        string name = AtomTable.GetById(cell.AsAtomId)?.Name ?? "";
        return name.Length == 1 && name[0] >= '0' && name[0] <= '9';
    }

    /// <summary><c>working_directory(?Old, +New)</c> — SWI form.
    /// Unifies <c>Old</c> with the current working directory (as
    /// an atom); when <c>New</c> is bound and different, changes
    /// the host process's CWD to it. The idiomatic read-only call
    /// is <c>working_directory(D, D)</c>.</summary>
    public static bool WorkingDirectory2(Activation engine)
    {
        // ADR-044: canonical form, ending in '/' (SWI's convention too).
        // ADR-071: the engine's own directory when it has one.
        Shumway.Core.EngineDirectory? own = engine.EngineDirectory;
        string oldCwd = PrologPath.ToCanonicalDirectory(
            own?.Current ?? Directory.GetCurrentDirectory());
        int oldAid = AtomTable.Intern(oldCwd, permanent: true).Id;
        if (!engine.UnifyRegisterWithCell(0, Cell.Atom(oldAid)))
            return false;

        if (!TryGetStringArg(engine, 1, out string newCwd))
            throw new ShumwayPrologException(IsoError.InstantiationError());
        // Compare in canonical form: the caller may hand back either what we
        // returned or the same directory in native form.
        string newCanonical = PrologPath.ToCanonicalDirectory(newCwd);
        if (newCanonical != oldCwd)
        {
            try
            {
                if (own is not null) own.Change(newCwd);
                else Directory.SetCurrentDirectory(newCwd);
            }
            catch (DirectoryNotFoundException)
            {
                throw new ShumwayPrologException(
                    IsoError.ExistenceError("source_sink", new AtomTerm(newCwd)));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                                    || ex is IOException)
            {
                throw new ShumwayPrologException(
                    IsoError.PermissionError("open", "source_sink", new AtomTerm(newCwd)));
            }
        }
        return true;
    }

    /// <summary>Reads register <paramref name="register"/> as a
    /// string: a bound atom (its name) or a PSTR (its content).
    /// Unbound → instantiation error; other types → type_error.</summary>
    private static bool TryGetStringArg(Activation engine, int register, out string value)
    {
        value = "";
        Cell cell = ResolveLocal(engine, engine.GetRegister(register));
        if (cell.Tag == Tag.Ref || cell.Tag == Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (cell.Tag == Tag.Atom)
        {
            value = AtomTable.GetById(cell.AsAtomId)?.Name ?? "";
            return true;
        }
        // PSTR: materialise the register through MaterializeRegister
        // (which derefs and reads the heap header). Atoms are already
        // special-cased above; this path handles PSTR and any
        // foreign-object-as-string the reader knows about.
        Term materialised = MaterializeRegister(engine, register);
        if (materialised is StringTerm s)
        {
            value = s.Content;
            return true;
        }
        if (materialised is AtomTerm a)
        {
            value = a.Name;
            return true;
        }
        throw new ShumwayPrologException(
            IsoError.TypeError("atom", new VarTerm("_")));
    }

    /// <summary><c>op(Precedence, Type, Name)</c> — runtime operator
    /// declaration. Mirrors the <c>:- op(...)</c> directive but takes
    /// effect immediately for subsequent parses (queries, asserted
    /// clauses, read_term_from_atom). Errors mirror ISO: instantiation
    /// when any arg is unbound, type_error when one's the wrong shape.</summary>
    public static bool Op(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "op/3 requires the engine to be hosted by a PrologEngine.");
        return OpCore(engine, host, regBase: 0, host.Operators);
    }

    /// <summary>ADR-046 — <c>'$op_ctx'(Module, P, T, N)</c>: the compile-time
    /// rewrite of an <c>op/3</c> goal inside module code. Defines in the
    /// module's operator layer (a qualified name still redirects).</summary>
    public static bool OpCtx(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "'$op_ctx'/4 requires the engine to be hosted by a PrologEngine.");
        Cell modCell = ResolveLocal(engine, engine.GetRegister(0));
        string mod = modCell.Tag == Tag.Atom
            ? AtomTable.GetById(modCell.AsAtomId)?.Name ?? PrologEngine.DefaultModuleName
            : PrologEngine.DefaultModuleName;
        // An error names op/3: the program wrote op/3, not this rewrite.
        engine.CurrentBuiltinId = BuiltinIdOf("op", 3);
        return OpCore(engine, host, regBase: 1, host.ModuleOperatorLayer(mod));
    }

    /// <summary>The registry id of builtin <paramref name="name"/>/<paramref
    /// name="arity"/>, or -1.</summary>
    private static int BuiltinIdOf(string name, int arity)
        => BuiltinsRegistry.TryGetByFunctor(
            FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity), out int id)
            ? id : -1;

    /// <summary>ADR-046 — <c>'$current_op_ctx'(Module, P, T, N)</c>: the
    /// compile-time rewrite of <c>current_op/3</c> inside module code —
    /// enumerates the module's effective view (its layer over user).</summary>
    public static bool CurrentOpCtx(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "'$current_op_ctx'/4 requires the engine to be hosted by a PrologEngine.");
        Cell modCell = ResolveLocal(engine, engine.GetRegister(0));
        string mod = modCell.Tag == Tag.Atom
            ? AtomTable.GetById(modCell.AsAtomId)?.Name ?? PrologEngine.DefaultModuleName
            : PrologEngine.DefaultModuleName;
        // An error names current_op/3, as '$op_ctx' names op/3.
        engine.CurrentBuiltinId = BuiltinIdOf("current_op", 3);
        ValidateCurrentOpArgs(engine, regBase: 1);
        var ops = FilterOpsByBoundArgs(
            engine, host.ModuleOperatorLayer(mod).Enumerate().ToArray(), regBase: 1);
        int rp = engine.BuiltinReturnPc;
        return IndexEnumCursor.Start(engine, ops.Length, 4, rp,
            (e, i) => CurrentOpUnify(e, ops, i, regBase: 1));
    }

    private static bool OpCore(
        Activation engine, PrologEngine host, int regBase,
        Shumway.Compiler.Parsing.OperatorTable target)
    {
        Cell precCell = ResolveLocal(engine, engine.GetRegister(regBase));
        Cell typeCell = ResolveLocal(engine, engine.GetRegister(regBase + 1));
        Cell nameCell = ResolveLocal(engine, engine.GetRegister(regBase + 2));
        // §8.14.3.3: every argument must be instantiated, checked before
        // any type rule; each type error carries the offending value.
        if (precCell.Tag is Tag.Ref or Tag.AttVar
            || typeCell.Tag is Tag.Ref or Tag.AttVar
            || nameCell.Tag is Tag.Ref or Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        Term precTerm = MaterializeRegister(engine, regBase);
        Term typeTerm = MaterializeRegister(engine, regBase + 1);
        Term nameTerm = MaterializeRegister(engine, regBase + 2);

        // ADR-046 — `op(P, T, user:N)` targets the user (global) table from
        // anywhere; `op(P, T, m:N)` targets module m's layer.
        if (nameCell.Tag == Tag.Str)
        {
            Cell f = engine.GetHeap(nameCell.AsHeapIndex);
            if (f.Tag == Tag.Functor)
            {
                var (qAtomId, qAr) = FunctorTable.Lookup(f.AsFunctorId);
                if (qAr == 2 && AtomTable.GetById(qAtomId)?.Name == ":")
                {
                    Cell qual = ResolveLocal(engine,
                        engine.GetHeap(nameCell.AsHeapIndex + 1));
                    if (qual.Tag == Tag.Atom)
                    {
                        string qname = AtomTable.GetById(qual.AsAtomId)?.Name ?? "";
                        target = host.ModuleOperatorLayer(qname);
                        nameCell = ResolveLocal(engine,
                            engine.GetHeap(nameCell.AsHeapIndex + 2));
                    }
                }
            }
        }

        if (precCell.Tag != Tag.Int)
            throw new ShumwayPrologException(IsoError.TypeError("integer", precTerm));
        int precedence = (int)precCell.AsInt;
        if (precedence < 0 || precedence > 1200)
            throw new ShumwayPrologException(
                IsoError.DomainError("operator_priority", new IntTerm(precedence)));

        if (typeCell.Tag != Tag.Atom)
            throw new ShumwayPrologException(IsoError.TypeError("atom", typeTerm));
        string typeName = AtomTable.GetById(typeCell.AsAtomId)?.Name ?? "";
        Shumway.Compiler.Parsing.OperatorType opType = typeName switch
        {
            "fx" => Shumway.Compiler.Parsing.OperatorType.Fx,
            "fy" => Shumway.Compiler.Parsing.OperatorType.Fy,
            "xf" => Shumway.Compiler.Parsing.OperatorType.Xf,
            "yf" => Shumway.Compiler.Parsing.OperatorType.Yf,
            "xfx" => Shumway.Compiler.Parsing.OperatorType.Xfx,
            "xfy" => Shumway.Compiler.Parsing.OperatorType.Xfy,
            "yfx" => Shumway.Compiler.Parsing.OperatorType.Yfx,
            _ => throw new ShumwayPrologException(
                IsoError.DomainError("operator_specifier", new AtomTerm(typeName))),
        };

        // Name may be a single atom or a list of atoms (the conventional
        // op/3 multi-name form).
        if (nameCell.Tag == Tag.Atom)
        {
            string name = AtomTable.GetById(nameCell.AsAtomId)?.Name ?? "";
            ValidateOpDefine(target, name, precedence, opType);
            target.Define(name, precedence, opType);
            return true;
        }
        if (Activation.IsListLike(nameCell))
        {
            // Validate the whole list before defining anything: a partial list
            // or a bad element must leave the operator table untouched.
            var names = new List<string>();
            Cell cur = nameCell;
            while (engine.TryUnconsListLike(cur, out Cell rawHead, out Cell opTail))
            {
                Cell head = ResolveLocal(engine, rawHead);
                if (head.Tag is Tag.Ref or Tag.AttVar)
                    throw new ShumwayPrologException(IsoError.InstantiationError());
                if (head.Tag != Tag.Atom)
                    throw new ShumwayPrologException(IsoError.TypeError("atom",
                        engine.MaterializeCellToTerm is { } hm && hm(head) is Term ht
                            ? ht : new VarTerm("_")));
                names.Add(AtomTable.GetById(head.AsAtomId)?.Name ?? "");
                cur = engine.NormalizeListCell(ResolveLocal(engine, opTail));
            }
            if (cur.Tag is Tag.Ref or Tag.AttVar)
                throw new ShumwayPrologException(IsoError.InstantiationError());
            if (cur.Tag != Tag.Atom || cur.AsAtomId != AtomTable.EmptyListId)
                throw new ShumwayPrologException(IsoError.TypeError("list", nameTerm));
            foreach (string name in names)
                ValidateOpDefine(target, name, precedence, opType);
            foreach (string name in names)
                target.Define(name, precedence, opType);
            return true;
        }
        // A non-atom, non-list third argument: ISO calls it type_error(list, N).
        throw new ShumwayPrologException(IsoError.TypeError("list", nameTerm));
    }

    /// <summary>ISO §8.14.3.3 (+ Cor.2) op/3 permission rules: <c>','</c> is
    /// untouchable; <c>'|'</c> may only be infix with priority &gt; 1000 (or
    /// removed); <c>'[]'</c>/<c>'{}'</c> can never be operators; and no atom
    /// may be both an infix and a postfix operator.</summary>
    private static void ValidateOpDefine(
        Shumway.Compiler.Parsing.OperatorTable table, string name, int precedence,
        Shumway.Compiler.Parsing.OperatorType opType)
    {
        bool isInfix = opType is Shumway.Compiler.Parsing.OperatorType.Xfx
            or Shumway.Compiler.Parsing.OperatorType.Xfy
            or Shumway.Compiler.Parsing.OperatorType.Yfx;
        bool isPostfix = opType is Shumway.Compiler.Parsing.OperatorType.Xf
            or Shumway.Compiler.Parsing.OperatorType.Yf;
        if (name == ",")
            throw new ShumwayPrologException(
                IsoError.PermissionError("modify", "operator", new AtomTerm(",")));
        if (name == "|" && (!isInfix || (precedence != 0 && precedence <= 1000)))
            throw new ShumwayPrologException(
                IsoError.PermissionError("create", "operator", new AtomTerm("|")));
        if (name is "[]" or "{}")
            throw new ShumwayPrologException(
                IsoError.PermissionError("create", "operator", new AtomTerm(name)));
        if (precedence != 0 && isInfix
            && table.TryGetPostfix(name, out _, out _))
            throw new ShumwayPrologException(
                IsoError.PermissionError("create", "operator", new AtomTerm(name)));
        if (precedence != 0 && isPostfix
            && table.TryGetInfix(name, out _, out _))
            throw new ShumwayPrologException(
                IsoError.PermissionError("create", "operator", new AtomTerm(name)));
    }

    /// <summary><c>current_op(?Priority, ?Type, ?Name)</c> — ISO §8.14.4.
    /// Enumerates every defined operator on backtracking, with any of
    /// the three args optionally constraining the search. Uses the
    /// standard PushBuiltinChoicePoint pattern for the multi-solution
    /// dispatch.</summary>
    public static bool CurrentOp(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "current_op/3 requires the engine to be hosted by a PrologEngine.");

        ValidateCurrentOpArgs(engine, regBase: 0);
        // Snapshot the current operator set so backtracking iteration
        // sees a stable view even if op/3 mutates the table mid-enum.
        var ops = FilterOpsByBoundArgs(engine, host.EnumerateOperators().ToArray(), regBase: 0);
        int returnPc = engine.BuiltinReturnPc;
        return IndexEnumCursor.Start(engine, ops.Length, 3, returnPc,  // arity 3 (current_op/3)
            (e, i) => CurrentOpUnify(e, ops, i));
    }

    /// <summary>§8.14.4.3: a bound argument of current_op/3 is checked.
    /// These are query filters, so the standard uses domain_error for both
    /// the priority and the specifier whatever the wrong term's type —
    /// current_op(a, T, N) is domain_error(operator_priority, a), not
    /// type_error(integer, a) as it would be for op/3.</summary>
    private static void ValidateCurrentOpArgs(Activation engine, int regBase)
    {
        Cell p = ResolveLocal(engine, engine.GetRegister(regBase));
        if (p.Tag is not (Tag.Ref or Tag.AttVar)
            && (p.Tag != Tag.Int || p.AsInt < 0 || p.AsInt > 1200))
            throw new ShumwayPrologException(IsoError.DomainError(
                "operator_priority", MaterializeRegister(engine, regBase)));
        Cell t = ResolveLocal(engine, engine.GetRegister(regBase + 1));
        if (t.Tag is not (Tag.Ref or Tag.AttVar)
            && (t.Tag != Tag.Atom
                || AtomTable.GetById(t.AsAtomId)?.Name
                    is not ("fx" or "fy" or "xf" or "yf" or "xfx" or "xfy" or "yfx")))
            throw new ShumwayPrologException(IsoError.DomainError(
                "operator_specifier", MaterializeRegister(engine, regBase + 1)));
        Cell n = ResolveLocal(engine, engine.GetRegister(regBase + 2));
        if (n.Tag is not (Tag.Ref or Tag.AttVar) && n.Tag != Tag.Atom)
            throw new ShumwayPrologException(
                IsoError.TypeError("atom", MaterializeRegister(engine, regBase + 2)));
    }

    /// <summary>Narrows the operator snapshot to the entries a bound argument
    /// can still match, so the cursor enumerates solutions rather than table
    /// positions — `current_op(P, T, xor)` is then deterministic instead of
    /// leaving a choice point over the rest of the table. Same principle
    /// stream_property/2 and atom_concat/3's mode analysis already follow.
    /// </summary>
    private static (int Precedence, Shumway.Compiler.Parsing.OperatorType Type, string Name)[]
        FilterOpsByBoundArgs(
            Activation engine,
            (int Precedence, Shumway.Compiler.Parsing.OperatorType Type, string Name)[] ops,
            int regBase)
    {
        Cell p = ResolveLocal(engine, engine.GetRegister(regBase));
        Cell t = ResolveLocal(engine, engine.GetRegister(regBase + 1));
        Cell n = ResolveLocal(engine, engine.GetRegister(regBase + 2));
        long? wantPrec = p.Tag == Tag.Int ? p.AsInt : null;
        string? wantType = t.Tag == Tag.Atom ? AtomTable.GetById(t.AsAtomId)?.Name : null;
        string? wantName = n.Tag == Tag.Atom ? AtomTable.GetById(n.AsAtomId)?.Name : null;
        if (wantPrec is null && wantType is null && wantName is null) return ops;

        var kept = new List<(int, Shumway.Compiler.Parsing.OperatorType, string)>(ops.Length);
        foreach (var op in ops)
        {
            if (wantPrec is { } wp && op.Precedence != wp) continue;
            if (wantName is { } wn && !string.Equals(op.Name, wn, StringComparison.Ordinal))
                continue;
            if (wantType is { } wt && OperatorTypeName(op.Type) != wt) continue;
            kept.Add(op);
        }
        return kept.ToArray();
    }

    private static string OperatorTypeName(Shumway.Compiler.Parsing.OperatorType type) => type switch
    {
        Shumway.Compiler.Parsing.OperatorType.Fx => "fx",
        Shumway.Compiler.Parsing.OperatorType.Fy => "fy",
        Shumway.Compiler.Parsing.OperatorType.Xf => "xf",
        Shumway.Compiler.Parsing.OperatorType.Yf => "yf",
        Shumway.Compiler.Parsing.OperatorType.Xfx => "xfx",
        Shumway.Compiler.Parsing.OperatorType.Xfy => "xfy",
        Shumway.Compiler.Parsing.OperatorType.Yfx => "yfx",
        _ => "?",
    };

    private static bool CurrentOpUnify(
        Activation engine,
        (int Precedence, Shumway.Compiler.Parsing.OperatorType Type, string Name)[] ops,
        int idx, int regBase = 0)
    {
        var (prec, type, name) = ops[idx];
        string typeName = type switch
        {
            Shumway.Compiler.Parsing.OperatorType.Fx => "fx",
            Shumway.Compiler.Parsing.OperatorType.Fy => "fy",
            Shumway.Compiler.Parsing.OperatorType.Xf => "xf",
            Shumway.Compiler.Parsing.OperatorType.Yf => "yf",
            Shumway.Compiler.Parsing.OperatorType.Xfx => "xfx",
            Shumway.Compiler.Parsing.OperatorType.Xfy => "xfy",
            Shumway.Compiler.Parsing.OperatorType.Yfx => "yfx",
            _ => "?",
        };

        if (!engine.UnifyRegisterWithCell(regBase, Cell.Int(prec))) return false;
        if (!engine.UnifyRegisterWithCell(regBase + 1,
                Cell.Atom(AtomTable.Intern(typeName, permanent: true).Id))) return false;
        if (!engine.UnifyRegisterWithCell(regBase + 2,
                Cell.Atom(AtomTable.Intern(name, permanent: true).Id))) return false;
        return true;
    }

    /// <summary><c>char_conversion(+InChar, +OutChar)</c> — ISO §8.14.5.
    /// Updates the engine's char-conversion table on
    /// <see cref="PrologFlags.CharConversion"/> with a one-character
    /// mapping. An identity mapping (<c>InChar == OutChar</c>) removes
    /// the entry. Both arguments must be one-character atoms (chunk
    /// 152).</summary>
    public static bool CharConversion(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "char_conversion/2 requires the engine to be hosted by a PrologEngine.");
        Cell inCell = ResolveLocal(engine, engine.GetRegister(0));
        Cell outCell = ResolveLocal(engine, engine.GetRegister(1));
        if (inCell.Tag is Tag.Ref or Tag.AttVar)
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        if (outCell.Tag is Tag.Ref or Tag.AttVar)
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        // ISO §8.14.5.3: a bound argument that is not a one-char atom is
        // representation_error(character) — not type_error; contrast
        // current_char_conversion/2 (§8.14.6.3), which uses type_error.
        if (inCell.Tag != Tag.Atom
            || AtomTable.GetById(inCell.AsAtomId)?.Name is not { } inName
            || !Shumway.Core.Utf16Text.IsOneCodePoint(inName))
            throw new Shumway.Core.PrologRuntimeException(
                "representation_error", "character");
        if (outCell.Tag != Tag.Atom
            || AtomTable.GetById(outCell.AsAtomId)?.Name is not { } outName
            || !Shumway.Core.Utf16Text.IsOneCodePoint(outName))
            throw new Shumway.Core.PrologRuntimeException(
                "representation_error", "character");
        if (inName.Length != 1 || outName.Length != 1)
            // ADR-048: a character is one code point, but the conversion
            // table is keyed by UTF-16 unit — an astral mapping does not fit.
            throw new Shumway.Core.PrologRuntimeException(
                "representation_error", "character");
        char ic = inName[0], oc = outName[0];
        if (ic == oc) host.Flags.CharConversion.Remove(ic);
        else host.Flags.CharConversion[ic] = oc;
        return true;
    }

    /// <summary><c>current_char_conversion(?InChar, ?OutChar)</c> —
    /// ISO §8.14.6. Enumerates the active char-conversion table on
    /// backtracking. The Phase-9 PushBuiltinChoicePoint pattern drives
    /// the multi-solution dispatch.</summary>
    public static bool CurrentCharConversion(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "current_char_conversion/2 requires the engine to be hosted by a PrologEngine.");
        // ISO §8.14.6.3: a bound argument that is not a one-char atom is
        // type_error(character, C) — checked before the table is consulted,
        // so an empty table still raises rather than failing silently.
        for (int reg = 0; reg < 2; reg++)
        {
            Cell c = ResolveLocal(engine, engine.GetRegister(reg));
            if (c.Tag is Tag.Ref or Tag.AttVar) continue;
            if (c.Tag != Tag.Atom
                || AtomTable.GetById(c.AsAtomId)?.Name is not { } nm
                || !Shumway.Core.Utf16Text.IsOneCodePoint(nm))
                throw new Shumway.Core.PrologRuntimeException(
                    "type_error", "character", engine, c);
        }
        // Snapshot so backtracking sees a stable view.
        var entries = host.Flags.CharConversion
            .Select(kv => (In: kv.Key, Out: kv.Value))
            .ToArray();
        int returnPc = engine.BuiltinReturnPc;
        return IndexEnumCursor.Start(engine, entries.Length, 2, returnPc,  // arity 2 (current_char_conversion/2)
            (e, i) => CurrentCharConversionUnify(e, entries, i));
    }

    private static bool CurrentCharConversionUnify(
        Activation engine, (char In, char Out)[] entries, int idx)
    {
        var (ic, oc) = entries[idx];
        int inAtomId = AtomTable.Intern(ic.ToString(), permanent: true).Id;
        int outAtomId = AtomTable.Intern(oc.ToString(), permanent: true).Id;
        if (!engine.UnifyRegisterWithCell(0, Cell.Atom(inAtomId))) return false;
        if (!engine.UnifyRegisterWithCell(1, Cell.Atom(outAtomId))) return false;
        return true;
    }

    /// <summary><c>read_term_from_atom(Atom, Term)</c> — parses the text
    /// stored in <c>Atom</c> as a Prolog term and unifies the result with
    /// <c>Term</c>. The full ISO <c>read_term/2</c> reads from an
    /// arbitrary stream — this handles only the in-memory atom case,
    /// which is the use the embedding API actually needs.</summary>
    /// <summary>The text of an atom or a chars/codes list (packed or cons —
    /// TryUnconsListLike is the one sanctioned walker), for the read-from-text
    /// builtins. Null when the cell is neither.</summary>
    private static string? TextArgToString(Activation engine, Cell cell)
    {
        if (cell.Tag == Tag.Atom)
        {
            string? name = AtomTable.GetById(cell.AsAtomId)?.Name;
            if (name == "[]") return "";
            return name ?? "";
        }
        Cell cur = engine.NormalizeListCell(cell);
        if (!Activation.IsListLike(cur)) return null;
        var sb = new System.Text.StringBuilder();
        while (engine.TryUnconsListLike(cur, out Cell rawHead, out Cell tail))
        {
            Cell head = ResolveLocal(engine, rawHead);
            if (head.Tag == Tag.Atom
                && AtomTable.GetById(head.AsAtomId)?.Name is { } ch
                && Shumway.Core.Utf16Text.IsOneCodePoint(ch))
                sb.Append(ch);
            else if (head.Tag == Tag.Int && Shumway.Core.Utf16Text.IsScalarValue(head.AsInt))
                Shumway.Core.Utf16Text.AppendCodePoint(sb, (int)head.AsInt);
            else return null;
            cur = engine.NormalizeListCell(ResolveLocal(engine, tail));
        }
        return sb.ToString();
    }

    public static bool ReadTermFromAtom(Activation engine)
    {
        Cell atomCell = ResolveLocal(engine, engine.GetRegister(0));
        if (atomCell.Tag is Tag.Ref or Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        string source = TextArgToString(engine, atomCell)
            ?? throw new ShumwayPrologException(
                IsoError.TypeError("atom", MaterializeRegister(engine, 0)));
        if (!source.TrimEnd().EndsWith(".", StringComparison.Ordinal))
            // Space before the dot: a source ending in a graphic-char atom
            // (`*`, `*/`, `.+`) would otherwise fuse the terminator into the
            // atom (`*.` lexes as one atom, not `*` + end), so the clause reads
            // with no terminator dot. The space keeps the dot a real end token.
            source += " .";
        Term parsed = ParseClauseText(engine, source);
        Cell parsedCell = Materializer.MaterializeAsCell(engine, parsed);
        return engine.UnifyRegisterWithCell(1, parsedCell);
    }

    /// <summary><c>read_term_from_atom(+Atom, -Term, +Options)</c> —
    /// SWI / GProlog compat. Honours <c>double_quotes(Mode)</c> (the flag
    /// scoped to this one parse — Trealla's JSON-ish idiom reads embedded
    /// text with <c>double_quotes(atom)</c>); other options are accepted
    /// and ignored.</summary>
    public static bool ReadTermFromAtom3(Activation engine)
    {
        Cell atomCell = ResolveLocal(engine, engine.GetRegister(0));
        if (atomCell.Tag is Tag.Ref or Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        string source = TextArgToString(engine, atomCell)
            ?? throw new ShumwayPrologException(
                IsoError.TypeError("atom", MaterializeRegister(engine, 0)));
        if (!source.TrimEnd().EndsWith(".", StringComparison.Ordinal))
            // Space before the dot: a source ending in a graphic-char atom
            // (`*`, `*/`, `.+`) would otherwise fuse the terminator into the
            // atom (`*.` lexes as one atom, not `*` + end), so the clause reads
            // with no terminator dot. The space keeps the dot a real end token.
            source += " .";

        Shumway.Compiler.Parsing.DoubleQuotesMode? dqOverride = null;
        Cell cursor = ResolveLocal(engine, engine.GetRegister(2));
        while (cursor.Tag == Tag.Lis)
        {
            int pair = cursor.AsHeapIndex;
            Cell head = ResolveLocal(engine, engine.GetHeap(pair));
            if (head.Tag == Tag.Str)
            {
                var (aid, ar) = FunctorTable.Lookup(engine.GetHeap(head.AsHeapIndex).AsFunctorId);
                if (ar == 1 && AtomTable.GetById(aid)?.Name == "double_quotes")
                {
                    Cell v = ResolveLocal(engine, engine.GetHeap(head.AsHeapIndex + 1));
                    dqOverride = v.Tag == Tag.Atom
                        ? AtomTable.GetById(v.AsAtomId)?.Name switch
                          {
                              "codes" => Shumway.Compiler.Parsing.DoubleQuotesMode.Codes,
                              "chars" => Shumway.Compiler.Parsing.DoubleQuotesMode.Chars,
                              "atom" => Shumway.Compiler.Parsing.DoubleQuotesMode.Atom,
                              "string" => Shumway.Compiler.Parsing.DoubleQuotesMode.String,
                              _ => null,
                          }
                        : null;
                }
            }
            cursor = ResolveLocal(engine, engine.GetHeap(pair + 1));
        }

        var flags = LiveFlags(engine);
        var savedDq = flags.DoubleQuotes;
        if (dqOverride is { } mode) flags.DoubleQuotes = mode;
        Term parsed;
        try { parsed = ParseClauseText(engine, source); }
        finally { flags.DoubleQuotes = savedDq; }
        Cell parsedCell = Materializer.MaterializeAsCell(engine, parsed);
        return engine.UnifyRegisterWithCell(1, parsedCell);
    }

    /// <summary><c>name(?AtomOrNumber, ?Codes)</c> — old-style GProlog
    /// bidirectional conversion. With first arg bound, builds the
    /// list of character codes for its print form. With second arg
    /// bound, tries to parse the codes as a number first; on
    /// parse-failure interns as an atom.</summary>
    public static bool NameBuiltin(Activation engine)
    {
        Cell firstCell = ResolveLocal(engine, engine.GetRegister(0));
        if (firstCell.Tag == Tag.Atom)
        {
            string name = AtomTable.GetById(firstCell.AsAtomId)?.Name ?? "";
            return UnifyCodesList(engine, regOut: 1, name);
        }
        if (firstCell.Tag == Tag.Int)
        {
            string s = firstCell.AsInt.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return UnifyCodesList(engine, regOut: 1, s);
        }
        if (firstCell.Tag == Tag.Float)
        {
            double v = Cell.DecodeFloat(firstCell, engine.GetHeap(firstCell.FloatPairedIndex));
            string s = Shumway.Builtins.Number.FormatPrologFloat(v);
            return UnifyCodesList(engine, regOut: 1, s);
        }
        if (firstCell.Tag is Tag.Ref or Tag.AttVar)
        {
            // Read the codes list and decide: numeric → number, else atom.
            string s = ReadCodesAsString(engine, engine.GetRegister(1));
            if (System.Numerics.BigInteger.TryParse(s, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var iv))
                return engine.UnifyRegisterWithCell(0, engine.MakeBigInt(iv));
            if (double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double dv))
                return engine.UnifyRegisterWithHeapAt(0, engine.MakeFloat(dv));
            int atomId = AtomTable.Intern(s, permanent: false).Id;
            return engine.UnifyRegisterWithCell(0, Cell.Atom(atomId));
        }
        throw new PrologRuntimeException("type_error", "atomic");
    }

    private static bool UnifyCodesList(Activation engine, int regOut, string text)
        => engine.UnifyRegisterWithHeapAt(regOut,
            engine.MakeTextList(text, TextKind.Codes));

    private static string ReadCodesAsString(Activation engine, Cell codesCell)
    {
        var sb = new System.Text.StringBuilder();
        Cell cur = engine.NormalizeListCell(ResolveLocal(engine, codesCell));
        while (engine.TryUnconsListLike(cur, out Cell rawHead, out Cell cTail))
        {
            Cell head = ResolveLocal(engine, rawHead);
            if (head.Tag != Tag.Int)
                throw new PrologRuntimeException("type_error", "character_code");
            if (!Shumway.Core.Utf16Text.IsScalarValue(head.AsInt))
                throw new PrologRuntimeException(
                    "representation_error", "character_code");
            Shumway.Core.Utf16Text.AppendCodePoint(sb, (int)head.AsInt);
            cur = engine.NormalizeListCell(ResolveLocal(engine, cTail));
        }
        if (cur.Tag != Tag.Atom || cur.AsAtomId != AtomTable.EmptyListId)
            throw new PrologRuntimeException("type_error", "list");
        return sb.ToString();
    }

    /// <summary><c>get_time(-Time)</c> — current wall-clock time in
    /// seconds since the Unix epoch, as a float. SWI-compat.</summary>
    public static bool GetTime(Activation engine)
    {
        double now = (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc))
            .TotalSeconds;
        int idx = engine.MakeFloat(now);
        return engine.UnifyRegisterWithHeapAt(0, idx);
    }

}
