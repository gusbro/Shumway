using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public static partial class MetaBuiltins
{
    /// <summary><c>debugger_break/0</c> (ADR-035) — stop here, if anyone is watching.
    ///
    /// <para>The Prolog counterpart of <c>Debugger.Break()</c>, and it is exactly that
    /// underneath: in a managed process, a break is something the runtime can ask for
    /// directly, and the debugger honours it without any of the machinery a breakpoint
    /// needs. Which makes this the shortest path there is from a program to a stopped
    /// debugger — put it in the clause you care about, run under <c>--debug</c>, attach, and
    /// the next time that clause is reached you are standing in it.</para>
    ///
    /// <para>With no debugger attached it does nothing and succeeds — a program can be left
    /// with these in it. And the snapshot is written first, so that by the time the debugger
    /// has the process, the Prolog stack it is about to show is already in memory.</para>
    /// </summary>
    public static bool DebuggerBreak(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("debugger_break/0 requires a PrologEngine host.");

        // The attached session decides how to stop: the channel session (VS) takes the
        // managed Debugger.Break() path, gated on a debugger actually being attached; a
        // direct-attach session (the web page, the tests) stops in place. With no debug
        // session at all this is a no-op that succeeds — a program can be left with these
        // in it. (The old code hard-wired the VS path and gated the whole builtin on
        // Debugger.IsAttached, so debugger_break never stopped a frontend-driven session.)
        if (engine.Debug is Shumway.Embedding.Debugging.DebugService svc)
            svc.RaiseDebuggerBreak(engine);
        return true;
    }

    /// <summary><c>notrace/0</c> (ADR-035) — detaches the tracer, from the
    /// running activation as well as the engine.</summary>
    public static bool NoTrace(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("notrace/0 requires a PrologEngine host.");
        host.SetTracing(false);
        engine.Debug = null;
        return true;
    }

    public static bool Repeat(Activation engine)
    {
        ArmRepeat(engine, engine.BuiltinReturnPc);
        return true;
    }

    /// <summary>ADR-022 — runs the embedded native block named by argument 0,
    /// with its Prolog variables in registers 1.. (see the registration in
    /// <see cref="EnsureRegistered"/>).</summary>
    public static bool NativeRun(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new System.InvalidOperationException("'$native_run' requires a PrologEngine host.");
        // read the block name as a raw atom cell and resolve through
        // the host's atom-id cache: no Term materialization, no string hashing on
        // the per-dispatch path.
        Cell nameCell = RegisterMarshalling.DerefRegisterCell(engine, 0);
        if (nameCell.Tag != Tag.Atom)
            throw new System.InvalidOperationException("'$native_run': block name must be an atom.");
        var block = host.NativeBlockByAtomId(nameCell.AsAtomId)
            ?? throw new System.InvalidOperationException(
                $"'$native_run': native block '{AtomTable.GetById(nameCell.AsAtomId)?.Name}' is not registered.");
        // Compile the block to a delegate on first execution (in engine context,
        // so interop resolves to concrete methods); cache it, with the interpreter
        // as the fallback when compilation isn't possible (an unsupported
        // construct, or Native AOT). Item 2 — replaces the interpreter on the hot
        // path with JIT-compiled IL.
        if (!block.CompileTried)
        {
            block.Compiled = NativeBlockCompiler.TryCompile(
                block.Vars, block.Stmts, block.ScalarGlobals, regOffset: 1, host.ResolveNativeInterop, host);
            block.CompileTried = true;
        }
        return block.Compiled is not null
            ? block.Compiled(engine)
            // the entry-based overload reuses the block's cached
            // invariant maps instead of rebuilding them per dispatch.
            : NativeBlockRunner.RunBlock(engine, block, regOffset: 1);
    }

    // ----- ADR-024 generic-term interop (reftype tier) -----------------------

    /// <summary>Extracts the <see cref="TermSlot"/> a register holds (a Foreign
    /// cell), or null. reads the dereferenced cell directly; the old
    /// path materialized a <c>'$foreign'(Id)</c> CompoundTerm+IntTerm per call just
    /// to extract the id, on the hottest cursor builtins (fill_par/reftype_term/
    /// make_c_string/make_prolog_string).</summary>
    private static TermSlot? ReadSlot(Activation engine, int reg)
    {
        Cell c = RegisterMarshalling.DerefRegisterCell(engine, reg);
        return c.Tag == Tag.Foreign ? engine.AsForeign<TermSlot>(c) : null;
    }

    /// <summary>ADR-024 — creates a fresh empty term slot and binds it (as a
    /// Foreign cell) to argument 0. Used to obtain a reftype where a `:- c`
    /// region's <c>reftype</c> global isn't available (tests, and any predicate
    /// that needs an ad-hoc slot).</summary>
    public static bool NewReftypeSlot(Activation engine)
        => engine.UnifyRegisterWithCell(0, engine.MakeForeign(new TermSlot()));

    /// <summary>ADR-024 — <c>fill_par(Term, RefType)</c>: store the Prolog term in
    /// the slot (term → cursor). Zero-copy at the AST level — the term is read as
    /// it currently stands.</summary>
    public static bool FillPar(Activation engine)
    {
        var slot = ReadSlot(engine, 1);
        if (slot is null) return false;
        slot.SetValue(RegisterMarshalling.ReadRegisterAsTerm(engine, 0));
        return true;
    }

    /// <summary>ADR-024 — <c>reftype_term(Term, RefType)</c>: materialize the
    /// slot's cursor to a Prolog term and unify it with argument 0 (cursor →
    /// term).</summary>
    public static bool ReftypeTerm(Activation engine)
    {
        var slot = ReadSlot(engine, 1);
        if (slot is null) return false;
        return RegisterMarshalling.UnifyRegisterWithTerm(engine, 0, slot.Materialize());
    }

    /// <summary>ADR-024 — <c>preftype(RefType)</c>: succeeds when argument 0 is a
    /// valid reftype slot.</summary>
    public static bool Preftype(Activation engine) => ReadSlot(engine, 0) is not null;

    /// <summary>ADR-024 — <c>reftype_term(Term, Type, RefType)</c>: the /2 form with
    /// an extra type-tag argument (ignored; the slot knows its own shape).</summary>
    public static bool ReftypeTerm3(Activation engine)
    {
        var slot = ReadSlot(engine, 2);
        if (slot is null) return false;
        return RegisterMarshalling.UnifyRegisterWithTerm(engine, 0, slot.Materialize());
    }

    /// <summary>ADR-024 — <c>fill_reftype(Term, Type, RefType)</c>: store the Prolog
    /// term in the slot (the type-tag argument is ignored).</summary>
    public static bool FillReftype3(Activation engine)
    {
        var slot = ReadSlot(engine, 2);
        if (slot is null) return false;
        slot.SetValue(RegisterMarshalling.ReadRegisterAsTerm(engine, 0));
        return true;
    }

    /// <summary>ADR-024 — <c>make_c_string(Holder, Max, Value, Len)</c>: store Value
    /// into the holder slot (a reusable buffer — set, not unify, so successive
    /// fills don't alias their Prolog values). Given an address (an integer,
    /// Arity amendment), the text goes to the memory there, within Max
    /// bytes with its NUL, and Len is the bytes of text written. When the first
    /// argument is a plain atom (a value, not a holder), it degrades to identity
    /// <c>arg0 = arg2</c>.</summary>
    public static bool MakeCString4(Activation engine) => CStringMove(engine, holderReg: 0, valueReg: 2);

    /// <summary>ADR-024 — <c>make_prolog_string(Source, Var)</c> /
    /// <c>make_prolog_string_c</c>: read the source into the Prolog variable. When
    /// Source is a holder slot, Var gets the holder's current value; when it is an
    /// address (an integer), the C string there; when Source is a plain atom
    /// (value), it is identity <c>arg0 = arg1</c>.</summary>
    public static bool MakePrologString2(Activation engine) => PrologStringMove(engine, sourceReg: 0, varReg: 1);

    // Holder → a TermSlot wrapped as a Foreign cell; an atom → a value.
    private static bool CStringMove(Activation engine, int holderReg, int valueReg)
    {
        var holder = ReadSlot(engine, holderReg);
        if (holder is not null)
        {
            holder.SetValue(RegisterMarshalling.ReadRegisterAsTerm(engine, valueReg));
            return true;
        }
        // An address: the memory there. 0 is no memory at all.
        Cell target = RegisterMarshalling.DerefRegisterCell(engine, holderReg);
        if (target.Tag == Tag.Int)
        {
            if (target.AsInt == 0 || engine.Host is not PrologEngine host) return false;
            string? text = TextOfRegister(engine, host, valueReg);
            if (text is null) return false;
            Cell max = RegisterMarshalling.DerefRegisterCell(engine, 1);
            int written = host.WriteTextAt(new System.IntPtr(target.AsInt), text,
                max.Tag == Tag.Int ? max.AsInt : 0);
            return engine.UnifyRegisterWithCell(3, Cell.Int(written));
        }
        // value mode: identity arg0 = arg2 (one must be an atom).
        return UnifyAtomPair(engine, holderReg, valueReg);
    }

    // The text an atom, a string or a list of codes or characters holds; null
    // for anything else.
    private static string? TextOfRegister(Activation engine, PrologEngine host, int reg)
    {
        Cell c = RegisterMarshalling.DerefRegisterCell(engine, reg);
        if (c.Tag == Tag.Atom) return AtomTable.GetById(c.AsAtomId)?.Name;
        if (c.Tag is Tag.Int or Tag.Float or Tag.BigInt or Tag.Ref or Tag.AttVar) return null;
        try { return host.FromTerm<string>(RegisterMarshalling.ReadRegisterAsTerm(engine, reg)); }
        catch (System.Exception) { return null; }
    }

    private static bool PrologStringMove(Activation engine, int sourceReg, int varReg)
    {
        var holder = ReadSlot(engine, sourceReg);
        if (holder is not null)
            return RegisterMarshalling.UnifyRegisterWithTerm(engine, varReg, holder.Materialize());
        // ADR-024: an address (a `char*` a native function returned, a pointer
        // variable): the NUL-terminated string there, in the engine's text
        // encoding.
        Cell src = RegisterMarshalling.DerefRegisterCell(engine, sourceReg);
        if (src.Tag == Tag.Int)
        {
            var enc = (engine.Host as PrologEngine)?.NativeTextEncoding ?? NativeReftype.DefaultEncoding;
            string s = NativeReftype.ReadString(new System.IntPtr(src.AsInt), enc);
            return engine.UnifyRegisterWithCell(varReg, Cell.Atom(AtomTable.Intern(s, permanent: false).Id));
        }
        return UnifyAtomPair(engine, sourceReg, varReg);
    }

    /// <summary>The value-mode identity: unify the two registers, requiring the
    /// shared value to be an atom (the body of <c>p(S, S) :- atom(S)</c>).</summary>
    private static bool UnifyAtomPair(Activation engine, int r0, int r1)
    {
        var t0 = RegisterMarshalling.ReadRegisterAsTerm(engine, r0);
        var t1 = RegisterMarshalling.ReadRegisterAsTerm(engine, r1);
        if (t0 is AtomTerm) return RegisterMarshalling.UnifyRegisterWithTerm(engine, r1, t0);
        if (t1 is AtomTerm) return RegisterMarshalling.UnifyRegisterWithTerm(engine, r0, t1);
        return false;
    }

    /// <summary>ADR-024 — <c>quote_str(X, XR)</c>: XR is X rendered in writeq
    /// (quoted) form, as an atom. (prlg_ifce.pl does this through C string buffers;
    /// the cursor model renders directly.)</summary>
    public static bool QuoteStr(Activation engine)
    {
        using var sw = new System.IO.StringWriter();
        Shumway.Builtins.TermRenderer.Render(engine, engine.GetRegister(0), sw,
            new Shumway.Builtins.TermRenderOptions { Operators = engine.Operators, Quoted = true });
        int id = AtomTable.Intern(sw.ToString(), permanent: false).Id;
        return engine.UnifyRegisterWithCell(1, Shumway.Core.Cell.Atom(id));
    }

    private static void ArmRepeat(Activation engine, int returnPc)
    {
        // One cached delegate (held on the cursor) and one frame, retried in
        // place: repeat drives unbounded failure-driven loops (`repeat, Goal,
        // fail`), which must allocate nothing per iteration.
        var cursor = new RepeatCursor(returnPc);
        engine.ArmBuiltinChoicePoint(cursor.Resume, arity: 0, more: true, isResume: false);
    }

    private sealed class RepeatCursor : IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly int _returnPc;
        public readonly Func<Activation, int, bool> Resume;

        public RepeatCursor(int returnPc)
        {
            _returnPc = returnPc;
            Resume = Step;
        }

        private bool Step(Activation engine, int _)
        {
            engine.ArmBuiltinChoicePoint(Resume, arity: 0, more: true, isResume: true);
            engine.ResumeAtReturnPc(_returnPc);
            return true;
        }
    }

    // ============================================================================
    // consult / reconsult
    // ============================================================================

    /// <summary><c>consult(+File)</c> — loads a Prolog source or compiled
    /// Shumway bundle. Routes by extension through
    /// <see cref="PrologEngine.ConsultFile"/>: <c>.shum</c> goes through
    /// <see cref="PrologEngine.LoadBundle"/>, everything else is read as
    /// Prolog source and handed to <see cref="PrologEngine.ConsultString"/>.
    /// ISO errors: <c>instantiation_error</c> for an unbound file arg,
    /// <c>type_error(atom, _)</c> for a non-atom, and
    /// <c>existence_error(source_sink, _)</c> when the path doesn't
    /// exist.</summary>
    /// <summary><c>'$load_text'(+TextAtom, +Options)</c> — the native core of
    /// the prelude's <c>load_text/2</c> (Trealla): consults the atom's text as
    /// Prolog source in the live engine. The module(M) option (a default
    /// module for module-less text) is not honoured — the text's own
    /// <c>:- module</c> directive decides, which is what Trealla programs
    /// pass anyway.</summary>
    public static bool LoadTextCore(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "load_text/2 requires the engine to be hosted by a PrologEngine.");
        Cell cell = MaterializeRegisterAsCell(engine, 0);
        if (cell.Tag == Tag.Ref || cell.Tag == Tag.AttVar)
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        if (cell.Tag != Tag.Atom)
            throw new Shumway.Core.PrologRuntimeException("type_error", "atom", engine, cell);
        string source = AtomTable.GetById(cell.AsAtomId)?.Name ?? "";
        // Trealla semantics: load_text does not auto-import a loaded module's
        // exports (ops included) into user — unlike a direct consult. Loading
        // at depth > 0 keeps the SWI-style auto-import off (the same way a
        // use_module dependency loads).
        host._useModuleLoadDepth++;
        try { LoadForGoal(host, engine, () => host.ConsultString(source)); }
        finally { host._useModuleLoadDepth--; }
        return true;
    }

    /// <summary>Runs a load a goal asked for. A load the consult refuses
    /// whole (clauses that are not contiguous, a malformed directive) throws
    /// to the host that asked for it. A goal has no host to tell: it gets
    /// <c>system_error(Message)</c>, which its program can catch, where the
    /// host's exception would end the query. A load asked by a directive of
    /// a file that is loading is left to that file, which reports the
    /// directive and goes on.</summary>
    private static void LoadForGoal(PrologEngine host, Activation engine, Action load)
    {
        if (host._consultDepth > 0)
        {
            load();
            return;
        }
        try { load(); }
        catch (InvalidOperationException refused)
        {
            throw new ShumwayPrologException(IsoError.SystemError(refused.Message, engine));
        }
    }

    public static bool Consult(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "consult/1 requires the engine to be hosted by a PrologEngine.");
        return ConsultSpec(host, engine, MaterializeRegister(engine, 0));
    }

    /// <summary><c>'$consult_goal_outcome'(+Outcome)</c>: the prelude's
    /// <c>'$consult_goal'/1</c> tells the consult that ran a file's goal how it
    /// ended, <c>failed</c> or <c>raised(Ball)</c>. Read as a term here, inside
    /// the engine: the host holds no heap index across the goal.</summary>
    public static bool ConsultGoalOutcome(Activation engine)
    {
        if (engine.Host is PrologEngine host)
            host.ConsultGoalOutcome = MaterializeRegister(engine, 0);
        return true;
    }

    /// <summary>One consult specification: an atom path, the atom <c>user</c>
    /// (read clauses from current input until end_of_file), or a list of
    /// specifications — the Edinburgh <c>[file1, file2]</c> shape, which the
    /// prelude also makes callable as a goal. False for a file that is not
    /// there under Arity's fileerrors off.</summary>
    private static bool ConsultSpec(PrologEngine host, Activation engine, Term spec,
        string? intoModule = null)
    {
        switch (spec)
        {
            case Shumway.Compiler.Ast.VarTerm:
                throw new Shumway.Core.PrologRuntimeException("instantiation_error");
            // M:File loads a file without a module directive into M
            // (ADR-038 amendment point 8); the innermost module wins.
            case Shumway.Compiler.Ast.CompoundTerm { Functor: ":", Args: [Shumway.Compiler.Ast.AtomTerm m, var inner] }:
                return ConsultSpec(host, engine, inner, m.Name == PrologEngine.DefaultModuleName ? null : m.Name);
            case Shumway.Compiler.Ast.CompoundTerm { Functor: ":", Args: [Shumway.Compiler.Ast.VarTerm, _] }:
                throw new Shumway.Core.PrologRuntimeException("instantiation_error");
            case Shumway.Compiler.Ast.CompoundTerm { Functor: ":", Args: [var badModule, _] }:
                throw new Shumway.Core.PrologRuntimeException("type_error", "atom", (object)badModule);
            case Shumway.Compiler.Ast.AtomTerm { Name: "[]" }:
                return true;   // the end of a file list
            case Shumway.Compiler.Ast.AtomTerm { Name: "user" }:
                ConsultUserInput(host, engine);
                return true;
            case Shumway.Compiler.Ast.AtomTerm a:
            {
                string path = host.ResolveSourcePath(engine.OsPathUnchecked(a.Name), host._flags.ArityCompat);   // consult(algo) → algo.pl
                engine.CheckFileUse(path, FileUse.Read, a.Name);
                if (!host.SourceFileExists(path))
                {
                    if (engine.Streams?.FileErrorFails(StreamRegistry.MissingFileCode(path)) == true)
                        return false;
                    throw new Shumway.Core.PrologRuntimeException(
                        "existence_error", "source_sink",
                        (object)new Shumway.Compiler.Ast.AtomTerm(a.Name));
                }
                // Runtime consult: thread the live engine so source-declared dynamic
                // clauses become visible to a later call in the same query.
                LoadForGoal(host, engine, IntoArityDatabase(host,
                    () => host.ConsultFileLive(path, engine, intoModule)));
                return true;
            }
            case Shumway.Compiler.Ast.CompoundTerm { Functor: ".", Args: [var f, var fs] }:
                return ConsultSpec(host, engine, f, intoModule)
                    && ConsultSpec(host, engine, fs, intoModule);
            default:
                throw new Shumway.Core.PrologRuntimeException("type_error", "atom",
                                                              (object)spec);
        }
    }

    /// <summary><c>consult(user)</c> / <c>[user]</c> — the classic interactive
    /// entry: clauses are read from current input until end of input (Ctrl-Z,
    /// or a Ctrl-D character on a Windows console), or a line consisting of
    /// <c>end_of_file.</c> — then the collected text is consulted like any
    /// source file. No prompt is written here: the <c>|: </c> belongs to the
    /// interactive input source (the REPL's user_input reader prints it per
    /// refilled line, same as for read/1), so a piped script correctly sees
    /// none and an interactive session sees exactly one per line.</summary>
    private static void ConsultUserInput(PrologEngine host, Activation engine)
    {
        var reader = engine.Streams?.CurrentInput?.Reader
            ?? (System.IO.TextReader?)host.In ?? System.Console.In;
        var text = new System.Text.StringBuilder();
        var line = new System.Text.StringBuilder();
        while (true)
        {
            line.Clear();
            int ch;
            while ((ch = reader.Read()) >= 0 && ch != '\n') line.Append((char)ch);
            if (ch < 0 && line.Length == 0) break;                    // end of input
            string s = line.ToString().TrimEnd('\r');
            string t = s.Trim();
            // A cooked Windows console delivers Ctrl-D as an in-line \x04
            // rather than end-of-input; honor it as the Unix habit intends.
            if (t == "end_of_file." || t == "\u0004") break;
            text.Append(s).Append('\n');
            if (ch < 0) break;                        // last line without newline
        }
        LoadForGoal(host, engine, IntoArityDatabase(host,
            () => host.ConsultString(text.ToString())));
    }

    /// <summary>Under arity_compat, what <c>consult/1</c> and
    /// <c>reconsult/1</c> load goes into the database (ADR-040, amendment of
    /// 2026-12-10).</summary>
    private static Action IntoArityDatabase(PrologEngine host, Action load)
        => host._flags.ArityCompat ? () => host.LoadIntoDatabase(load) : load;

    /// <summary><c>'$timeout_push'(+Seconds)</c> — starts the deadline that
    /// <c>call_with_timeout/2</c> enforces. Seconds may be an integer or a
    /// float; a non-positive one times the goal out immediately, which is what
    /// asking for no time should mean.</summary>
    public static bool TimeoutPush(Activation engine)
    {
        Term arg = MaterializeRegister(engine, 0);
        double seconds = arg switch
        {
            Shumway.Compiler.Ast.IntTerm i => i.Value,
            Shumway.Compiler.Ast.FloatTerm f => f.Value,
            Shumway.Compiler.Ast.VarTerm =>
                throw new Shumway.Core.PrologRuntimeException("instantiation_error"),
            _ => throw new Shumway.Core.PrologRuntimeException(
                "type_error", "number"),
        };
        engine.PushDeadline(seconds);
        return true;
    }

    /// <summary><c>'$timeout_pop'</c> — ends the innermost deadline.</summary>
    public static bool TimeoutPop(Activation engine)
    {
        engine.PopDeadline();
        return true;
    }

    /// <summary><c>ensure_loaded(+File)</c> — ISO §7.4.2.8. Loads File unless
    /// it is already loaded, so a file naming its own dependencies can be
    /// consulted from several places without its clauses being added twice.
    /// Same argument and error contract as <see cref="Consult"/>.</summary>
    public static bool EnsureLoaded(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "ensure_loaded/1 requires the engine to be hosted by a PrologEngine.");

        // ensure_loaded(library(Name)) is use_module(library(Name)), as on the
        // reference systems: a library loads once and a module's exports are
        // imported. Only a file name below.
        Term spec = MaterializeRegister(engine, 0);
        Term unqualified = spec;
        while (unqualified is CompoundTerm { Functor: ":", Args: [AtomTerm, var inner] })
            unqualified = inner;
        if (unqualified is CompoundTerm { Functor: "library", Args.Length: 1 })
        {
            LoadLibraryIntoUser(engine, host, unqualified);
            return true;
        }
        // ADR-075: ensure_loaded(bundle(Name)) attaches the library Name.shum.
        if (unqualified is CompoundTerm { Functor: "bundle", Args: [AtomTerm bundleName] })
        {
            var prevLive = host._liveConsultEngine;
            host._liveConsultEngine = engine;
            try { host.AttachBundleByName(bundleName.Name); }
            finally { host._liveConsultEngine = prevLive; }
            return true;
        }

        string given = FileSpecAtom(engine, spec, out string? intoModule);
        string path = given;
        // A relative name resolves against the directory of the file being
        // loaded, as `:- include/1` does — `:- ensure_loaded(file_1)` inside
        // dir/main.pl means dir/file_1.pl, not one relative to the CWD.
        string resolved = host.ResolveSourcePath(engine.OsPathUnchecked(path));
        if (!host.SourceFileExists(resolved)
            && host._consultBaseDir is { } baseDir
            && !Shumway.Core.PrologPath.IsRooted(path))
        {
            string rebased = host.ResolveSourcePath(
                System.IO.Path.Combine(baseDir, path));
            if (host.SourceFileExists(rebased)) resolved = rebased;
        }
        engine.CheckFileUse(resolved, FileUse.Read, path);
        path = resolved;
        if (!host.SourceFileExists(path))
            throw new Shumway.Core.PrologRuntimeException(
                "existence_error", "source_sink",
                (object)new Shumway.Compiler.Ast.AtomTerm(given));

        // The whole difference from consult/1.
        if (host.IsLoadedAndUnchanged(path)) return true;

        // Loaded but changed: reloading has to replace what the file defines,
        // not append to it — otherwise the stale clauses stay and the file is
        // effectively loaded twice, which is the one thing this predicate
        // exists to prevent.
        LoadForGoal(host, engine, () =>
        {
            if (host.WasConsulted(path)) host.ReconsultFileLive(path, engine, intoModule);
            else host.ConsultFileLive(path, engine, intoModule);
        });
        return true;
    }

    /// <summary><c>use_module(+Spec)</c> — SWI-style library loader, the goal
    /// (query) form of the <c>:- use_module</c> directive. <c>library(Name)</c>
    /// loads a baked constraint/compatibility library or resolves a
    /// <c>.pl</c>/<c>.shum</c> on the library search path (ADR-038); an atom is a
    /// file to consult. When the loaded module is export-qualified, its whole
    /// export surface is imported into the top-level <c>user</c> module so a
    /// following interactive query can call the imported predicates.</summary>
    public static bool UseModule(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "use_module/1 requires the engine to be hosted by a PrologEngine.");

        LoadLibraryIntoUser(engine, host, UseModuleSpec(engine));
        return true;
    }

    /// <summary>The goal form of loading <paramref name="spec"/> as a module:
    /// the consult-time directive's resolution (file search path, the engine's
    /// libraries, compat libraries), then the loaded export-qualified module's
    /// whole surface imported into <c>user</c>.</summary>
    private static void LoadLibraryIntoUser(Activation engine, PrologEngine host, Term spec)
    {
        // Loaded by a running goal: what it defines links into this query's
        // code, as consult/1's does, so the goal's next call reaches it.
        var prevLive = host._liveConsultEngine;
        host._liveConsultEngine = engine;
        try
        {
            host.RecordingImport(() => host.UseModuleDirectiveText(spec, null), () =>
            {
                string? src = host.ExecuteUseModuleDirective(spec, throwOnUnresolved: true);
                if (src is not null) host.ImportAllExportsIntoUser(src);
            });
        }
        finally { host._liveConsultEngine = prevLive; }
    }

    /// <summary><c>use_module(+Spec, +Imports)</c>: the goal form of the
    /// <c>:- use_module/2</c> directive. Loads Spec as <see cref="UseModule"/>
    /// does and imports into <c>user</c> only the predicates Imports names
    /// (<see cref="ConsultPipeline.ReadImportList"/>, as the directive reads
    /// it). As in the directive (ADR-038), naming a predicate the module does
    /// not export is an error; it is raised before anything is imported.</summary>
    public static bool UseModule2(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "use_module/2 requires the engine to be hosted by a PrologEngine.");

        Term spec = UseModuleSpec(engine);
        // Read before the load, so a malformed list loads nothing.
        Term importList = MaterializeRegister(engine, 1);
        List<(string Name, int Arity)> imports = ConsultPipeline.ReadImportList(importList);

        var prevLive = host._liveConsultEngine;
        host._liveConsultEngine = engine;
        try
        {
            host.RecordingImport(() => host.UseModuleDirectiveText(spec, importList), Import);
        }
        finally { host._liveConsultEngine = prevLive; }
        return true;

        void Import()
        {
            string? src = host.ExecuteUseModuleDirective(spec, throwOnUnresolved: true);
            // An engine library or a module without an export list has no
            // import table to fill, as in the directive.
            if (src is null) return;
            IReadOnlyCollection<int> exports = host.LoadingModule(src)?.Exports ?? host._modules[src].ExportFunctors;
            var fids = new List<int>(imports.Count);
            foreach (var (name, arity) in imports)
            {
                int fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
                if (!exports.Contains(fid))
                    throw new ShumwayPrologException(IsoError.PermissionError(
                        "access", "private_procedure",
                        new CompoundTerm(":", new Term[]
                        {
                            new AtomTerm(src),
                            new CompoundTerm("/", new Term[] { new AtomTerm(name), new IntTerm(arity) }),
                        }),
                        engine));
                fids.Add(fid);
            }
            host.ImportExportsIntoUser(src, fids);
        }
    }

    /// <summary>The Spec of <c>use_module/1,2</c>: <c>library(Name)</c> or an
    /// atom.</summary>
    private static Term UseModuleSpec(Activation engine)
    {
        Term arg = MaterializeRegister(engine, 0);
        if (arg is VarTerm)
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        if (arg is not (AtomTerm or CompoundTerm { Functor: "library", Args.Length: 1 }))
            throw new Shumway.Core.PrologRuntimeException(
                "type_error", "atom_or_library", (object)arg);
        return arg;
    }


    /// <summary><c>save_state(+File)</c> — Arity-Prolog compatible
    /// builtin. Writes a snapshot of the engine's state (consult
    /// history + dynamic clauses) to <c>File</c>. See
    /// <see cref="PrologEngine.SaveState"/>.</summary>
    public static bool SaveState1(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "save_state/1 requires the engine to be hosted by a PrologEngine.");
        string path = RequireAtomPath(engine, register: 0, builtin: "save_state/1");
        SaveTo(engine, path, target => host.SaveState(target, dynamicOnly: false));
        return true;
    }

    /// <summary><c>save_state(+File, +Options)</c> — option-list variant.
    /// Currently recognises <c>dynamic_only(true)</c>.</summary>
    public static bool SaveState2(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "save_state/2 requires the engine to be hosted by a PrologEngine.");
        string path = RequireAtomPath(engine, register: 0, builtin: "save_state/2");
        Term opts = MaterializeRegister(engine, 1);
        bool dynamicOnly = ExtractDynamicOnly(opts);
        SaveTo(engine, path, target => host.SaveState(target, dynamicOnly));
        return true;
    }

    /// <summary><c>save/0</c> — Arity-compatible: snapshots the user dynamic
    /// database in memory (replacing any previous snapshot). See
    /// <see cref="PrologEngine.SaveDb"/>.</summary>
    public static bool Save0(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "save/0 requires the engine to be hosted by a PrologEngine.");
        host.SaveDb();
        return true;
    }

    /// <summary><c>save(+File)</c> — Arity-compatible: writes the dynamic-
    /// database snapshot to <c>File</c>. See
    /// <see cref="PrologEngine.SaveDbToFile"/>.</summary>
    public static bool Save1(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "save/1 requires the engine to be hosted by a PrologEngine.");
        string path = RequireAtomPath(engine, register: 0, builtin: "save/1");
        SaveTo(engine, path, host.SaveDbToFile);
        return true;
    }

    private static void SaveTo(Activation engine, string path, Action<string> write)
    {
        string target = engine.OsPath(path, FileUse.Write);
        try { write(target); }
        catch (Exception ex) when (IsFileFailure(ex)) { throw FileError(ex, "open", "source_sink", path); }
    }

    /// <summary><c>restore/0</c> — Arity-compatible destructive replace:
    /// wipes every user dynamic predicate's clauses and re-installs the last
    /// <c>save/0</c> snapshot (no snapshot = wipe only). Declarations and
    /// static predicates are untouched. See
    /// <see cref="PrologEngine.RestoreDb"/>.</summary>
    public static bool Restore0(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "restore/0 requires the engine to be hosted by a PrologEngine.");
        host.RestoreDb(engine);
        return true;
    }

    /// <summary><c>restore(+File)</c> — <c>restore/0</c> semantics with the
    /// snapshot read from <c>File</c> (written by <c>save/1</c>). See
    /// <see cref="PrologEngine.RestoreDbFromFile"/>.</summary>
    public static bool Restore1(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "restore/1 requires the engine to be hosted by a PrologEngine.");
        string path = RequireAtomPath(engine, register: 0, builtin: "restore/1");
        if (!System.IO.File.Exists(engine.OsPath(path, FileUse.Read)))
            throw new Shumway.Core.PrologRuntimeException(
                "existence_error", "source_sink",
                (object)new Shumway.Compiler.Ast.AtomTerm(path));
        try { host.RestoreDbFromFile(engine, path); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            throw new Shumway.Core.PrologRuntimeException(
                "type_error", "save_file",
                (object)new Shumway.Compiler.Ast.AtomTerm(path));
        }
        catch (Exception ex) when (IsFileFailure(ex)) { throw FileError(ex, "open", "source_sink", path); }
        return true;
    }

    /// <summary><c>restore_state(+File)</c> — loads a snapshot previously
    /// written by <c>save_state/1,2</c>. See
    /// <see cref="PrologEngine.RestoreState"/>.</summary>
    public static bool RestoreState1(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "restore_state/1 requires the engine to be hosted by a PrologEngine.");
        string path = RequireAtomPath(engine, register: 0, builtin: "restore_state/1");
        if (!System.IO.File.Exists(engine.OsPath(path, FileUse.Read)))
            throw new Shumway.Core.PrologRuntimeException(
                "existence_error", "source_sink",
                (object)new Shumway.Compiler.Ast.AtomTerm(path));
        var prevLive = host._liveConsultEngine;
        host._liveConsultEngine = engine;
        try { host.RestoreState(path); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            throw new Shumway.Core.PrologRuntimeException(
                "type_error", "save_state_file",
                (object)new Shumway.Compiler.Ast.AtomTerm(path));
        }
        catch (Exception ex) when (IsFileFailure(ex)) { throw FileError(ex, "open", "source_sink", path); }
        finally { host._liveConsultEngine = prevLive; }
        return true;
    }

    private static string RequireAtomPath(Activation engine, int register, string builtin)
    {
        Cell cell = MaterializeRegisterAsCell(engine, register);
        if (cell.Tag == Tag.Ref || cell.Tag == Tag.AttVar)
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        if (cell.Tag != Tag.Atom)
            throw new Shumway.Core.PrologRuntimeException(
                "type_error", "atom", engine, cell);
        return AtomTable.GetById(cell.AsAtomId)?.Name
            ?? throw new InvalidOperationException(
                $"{builtin}: atom id {cell.AsAtomId} has no entry in the atom table.");
    }

    private static bool ExtractDynamicOnly(Term opts)
    {
        // Walk a [...] list literal looking for dynamic_only(true).
        // An unbound tail or a non-list term raises a domain error.
        Term cursor = opts;
        while (cursor is CompoundTerm { Functor: ".", Args.Length: 2 } cons)
        {
            if (cons.Args[0] is CompoundTerm { Functor: "dynamic_only", Args.Length: 1 } o
                && o.Args[0] is AtomTerm a)
            {
                if (a.Name == "true") return true;
                if (a.Name == "false") return false;
            }
            cursor = cons.Args[1];
        }
        if (cursor is AtomTerm { Name: "[]" }) return false;
        throw new Shumway.Core.PrologRuntimeException(
            "type_error", "list", (object)opts);
    }

    /// <summary><c>reconsult(+File)</c> — classical edit-reload semantics:
    /// abolishes every predicate whose indicator is defined in
    /// <c>File</c> in the target module, then loads <c>File</c>. Argument
    /// validation and error shapes are identical to
    /// <see cref="Consult"/>.</summary>
    public static bool Reconsult(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "reconsult/1 requires the engine to be hosted by a PrologEngine.");

        string given = FileSpecAtom(engine, MaterializeRegister(engine, 0), out string? intoModule);
        string path = host.ResolveSourcePath(engine.OsPathUnchecked(given), host._flags.ArityCompat);   // reconsult(algo) → algo.pl
        engine.CheckFileUse(path, FileUse.Read, given);
        if (!host.SourceFileExists(path))
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.MissingFileCode(path)) == true)
                return false;
            throw new Shumway.Core.PrologRuntimeException(
                "existence_error", "source_sink",
                (object)new Shumway.Compiler.Ast.AtomTerm(given));
        }

        // Runtime reconsult: the rest of this query sees the file, as with consult/1.
        LoadForGoal(host, engine, IntoArityDatabase(host,
            () => host.ReconsultFileLive(path, engine, intoModule)));
        return true;
    }

    /// <summary>The file atom of a load specification, with the module an
    /// <c>M:File</c> names (null for none or for the global module): a file
    /// without a module directive loads into it (ADR-038 amendment point 8).
    /// The ISO errors for a bad specification.</summary>
    private static string FileSpecAtom(Activation engine, Term spec, out string? intoModule)
    {
        intoModule = null;
        while (spec is CompoundTerm { Functor: ":", Args: [var m, var inner] })
        {
            switch (m)
            {
                case AtomTerm ma: intoModule = ma.Name == PrologEngine.DefaultModuleName ? null : ma.Name; break;
                case VarTerm: throw new Shumway.Core.PrologRuntimeException("instantiation_error");
                default: throw new Shumway.Core.PrologRuntimeException("type_error", "atom", (object)m);
            }
            spec = inner;
        }
        return spec switch
        {
            AtomTerm a => a.Name,
            VarTerm => throw new Shumway.Core.PrologRuntimeException("instantiation_error"),
            _ => throw new Shumway.Core.PrologRuntimeException("type_error", "atom", (object)spec),
        };
    }

    // ============================================================================
    // assertz / asserta / retract
    // ============================================================================

    public static bool Assertz(Activation engine) => AssertImpl(engine, prepend: false);
    public static bool Asserta(Activation engine) => AssertImpl(engine, prepend: true);

    /// <summary>ISO §8.9.1.3 assert-time validation: the head must be an
    /// atom or compound; the body must convert to a goal — a number (or
    /// other non-callable) anywhere in the <c>,</c>/<c>;</c>/<c>-&gt;</c>
    /// control skeleton raises <c>type_error(callable, Culprit)</c>. A var
    /// in goal position is fine (it meta-calls). Without this the bad body
    /// surfaces later as an uncatchable compiler exception at dispatch.</summary>
    private static void ValidateAssertClause(Term clauseTerm, Activation? engine = null)
    {
        if (clauseTerm is VarTerm)
            throw new ShumwayPrologException(IsoError.InstantiationError(engine));
        Term head = clauseTerm;
        Term? body = null;
        if (clauseTerm is CompoundTerm { Functor: ":-", Args.Length: 2 } rule)
        {
            head = rule.Args[0];
            body = rule.Args[1];
        }
        if (head is VarTerm)
            throw new ShumwayPrologException(IsoError.InstantiationError(engine));
        if (head is not AtomTerm and not CompoundTerm)
            throw new ShumwayPrologException(IsoError.TypeError("callable", head, engine));
        // Control constructs are not procedures — asserting a clause for
        // `!`, `,`/2, `;`/2, `->`/2 or `*->`/2 is modifying a static
        // procedure (WG17 reading; SWI and GNU agree).
        string hn = head is AtomTerm ha ? ha.Name : ((CompoundTerm)head).Functor;
        int harity = head is CompoundTerm hc ? hc.Args.Length : 0;
        // '-->'/2 belongs here too: a DCG rule is source syntax the loader
        // translates — an asserted '-->'/2 clause would be stored, listed and
        // never dispatched (Neumerkel's phrase case 24; GNU agrees).
        if ((harity == 0 && hn == "!")
            || (harity == 1 && hn == ":-")
            || (harity == 2 && hn is "," or ";" or "->" or "*->" or ":-" or "-->"))
            throw new ShumwayPrologException(IsoError.PermissionError(
                "modify", "static_procedure",
                new CompoundTerm("/", new Term[] { new AtomTerm(hn), new IntTerm(harity) }),
                engine));
        // stc#70: terms are unbounded, procedures are not — asserting a
        // head wider than the cap is refused (the proposal's own example
        // is exactly functor/3 one past the cap followed by asserta/1).
        if (harity > Shumway.Core.RuntimeCaps.MaxProcedureArity)
            throw new ShumwayPrologException(
                IsoError.RepresentationError("max_procedure_arity"));
        if (body is not null) ValidateGoalTerm(body, engine);
    }

    private static void ValidateGoalTerm(Term goal, Activation? engine = null)
    {
        switch (goal)
        {
            case VarTerm:
                return;
            case CompoundTerm { Args.Length: 2 } c
                when c.Functor is "," or ";" or "->" or "*->":
                ValidateGoalTerm(c.Args[0], engine);
                ValidateGoalTerm(c.Args[1], engine);
                return;
            case AtomTerm or CompoundTerm:
                return;
            default:
                throw new ShumwayPrologException(IsoError.TypeError("callable", goal, engine));
        }
    }

    /// <summary><c>asserta(Clause, -Ref)</c> / <c>assertz(Clause, -Ref)</c> —
    /// the de-facto clause-reference forms. Ref must be unbound
    /// (uninstantiation_error otherwise) and binds to the opaque
    /// <c>'$clause_ref'(Id)</c> for the freshly asserted clause.</summary>
    public static bool AssertaRef(Activation engine) => AssertRefImpl(engine, prepend: true);
    public static bool AssertzRef(Activation engine) => AssertRefImpl(engine, prepend: false);

    private static bool AssertRefImpl(Activation engine, bool prepend)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("assert/2: PrologEngine host required.");
        Term refArg = MaterializeRegister(engine, 1);
        if (refArg is not VarTerm)
            throw new ShumwayPrologException(IsoError.UninstantiationError(refArg));
        var (fid, clause) = AssertCore(engine, host, prepend);
        long id = host.ClauseRefFor(fid, clause);
        Cell refCell = Materializer.MaterializeAsCell(engine,
            new CompoundTerm("$clause_ref", new Term[] { new IntTerm(id) }));
        return engine.UnifyRegisterWithCell(1, refCell);
    }


    /// <summary><c>'$dynlib_install'(+Owner, +Name/Arity)</c>: installs the
    /// clauses attached libraries hold for a dynamic predicate (ADR-075,
    /// decision 9). Called by the stub clause its first call runs.</summary>
    public static bool DynlibInstall(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("$dynlib_install/2: PrologEngine host required.");
        if (MaterializeRegister(engine, 0) is not AtomTerm owner
            || MaterializeRegister(engine, 1) is not CompoundTerm
                { Functor: "/", Args: [AtomTerm name, IntTerm arity] })
            return false;
        int fid = FunctorTable.Intern(AtomTable.Intern(name.Name, permanent: true).Id, (int)arity.Value);
        if (owner.Name != PrologEngine.DefaultModuleName)
            fid = PrologEngine.MangleFunctor(owner.Name, fid);
        host.InstallPendingClauses(engine, fid);
        return true;
    }

    /// <summary><c>'$dynlib_bring_in'(+Module, +Name, ?Arity)</c>: before a
    /// listing, brings in the attached modules whose code it would read
    /// (ADR-075, decision 11): <paramref name="Module"/> when it is one, else
    /// (<c>[]</c>) the ones that define <c>Name</c>, of <c>Arity</c> when it
    /// is bound. Always succeeds.</summary>
    public static bool DynlibBringIn(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("$dynlib_bring_in/3: PrologEngine host required.");
        Term module = MaterializeRegister(engine, 0);
        if (module is AtomTerm { Name: not "[]" } m)
        {
            host.EnsureModuleCode(engine, m.Name);
            return true;
        }
        if (MaterializeRegister(engine, 1) is not AtomTerm name) return true;
        int arity = MaterializeRegister(engine, 2) is IntTerm a ? (int)a.Value : -1;
        host.BringInDefinersOf(engine, name.Name, arity);
        return true;
    }

    /// <summary><c>'$clause_ref_fetch'(+Ref, ?Head, ?Body)</c> — unifies
    /// Head/Body with the clause the reference designates; fails when the
    /// clause was erased/retracted. A bound non-reference is
    /// <c>type_error(db_reference, Culprit)</c>.</summary>
    public static bool ClauseRefFetch(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("clause/3: PrologEngine host required.");
        Term r = MaterializeRegister(engine, 0);
        if (r is VarTerm)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (r is not CompoundTerm { Functor: "$clause_ref", Args: [IntTerm idT] })
            throw new ShumwayPrologException(IsoError.TypeError("db_reference", r));
        if (!host.TryGetClauseByRef(idT.Value, out _, out Clause clause)) return false;
        Term head = clause.Term is CompoundTerm { Functor: ":-", Args.Length: 2 } rule
            ? rule.Args[0] : clause.Term;
        Term body = clause.Term is CompoundTerm { Functor: ":-", Args.Length: 2 } rule2
            ? rule2.Args[1] : new AtomTerm("true");
        // ADR-077: a clause of a predicate that is dynamic and tabled is
        // under its kept name, and is given under the predicate's own.
        if (host.Tables.KeptDynamics.Count > 0)
        {
            string stored = head is CompoundTerm hc ? hc.Functor : head is AtomTerm ha ? ha.Name : "";
            if (stored.StartsWith(Shumway.Core.GeneratedNames.TableBase, StringComparison.Ordinal))
                head = ConsultPipeline.WithHead(head, stored.Substring(Shumway.Core.GeneratedNames.TableBase.Length));
        }
        // One materialization of the whole (Head :- Body) pair so the
        // clause's variables stay shared between the two unifications.
        Cell pair = Materializer.MaterializeAsCell(engine,
            new CompoundTerm(":-", new[] { head, body }));
        int pairIdx = engine.AllocateHeap(1);
        engine.SetHeap(pairIdx, pair);
        int baseIdx = engine.Deref(pairIdx);
        Cell str = engine.GetHeap(baseIdx);
        if (str.Tag != Tag.Str) return false;
        int args = str.AsHeapIndex + 1;
        int hSlot = engine.AllocateHeap(2);
        engine.SetHeap(hSlot, engine.GetHeap(args));
        engine.SetHeap(hSlot + 1, engine.GetHeap(args + 1));
        return engine.UnifyRegisterWithHeapAt(1, hSlot)
            && engine.UnifyRegisterWithHeapAt(2, hSlot + 1);
    }

    /// <summary><c>'$clause_ref_erase'(+Ref)</c> — removes the referenced
    /// clause (idempotent on a stale reference).</summary>
    public static bool ClauseRefErase(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("erase/1: PrologEngine host required.");
        Term r = MaterializeRegister(engine, 0);
        if (r is not CompoundTerm { Functor: "$clause_ref", Args: [IntTerm idT] })
            return false;
        if (host.TryGetClauseByRef(idT.Value, out int fid, out Clause clause))
            host.RemoveDynamicByReference(engine, fid, clause);
        return true;
    }

    private static bool AssertImpl(Activation engine, bool prepend)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "assert: PrologEngine host required.");
        AssertCore(engine, host, prepend);
        return true;
    }

    private static (int Fid, Clause Clause) AssertCore(
        Activation engine, PrologEngine host, bool prepend)
    {
        Clause? clause = TryImageFact(engine, host, out int fid);
        if (clause is null)
        {
            Term clauseTerm = MaterializeClauseRegister(engine, 0);
            clauseTerm = SplitAssertQualifiers(clauseTerm, out string? context, out string? headModule);
            ValidateAssertClause(clauseTerm, engine);
            // ADR-077: a clause of a predicate that is dynamic and tabled is
            // one of its kept name.
            if (host.Tables.KeptDynamics.Count > 0)
            {
                int written = HeadFunctorIdOfTerm(clauseTerm);
                int named = host.DatabaseNameFor(headModule, written);
                if (named != written)
                    clauseTerm = ConsultPipeline.WithHead(clauseTerm,
                        AtomTable.GetById(FunctorTable.Lookup(named).AtomId)!.Name);
            }
            // ADR-038 (amendment): the clause is its head's module's, under
            // that module's key. Its body runs where it was asserted from:
            // the head's module, unless the head alone was qualified, when
            // the body keeps the asserting context (SICStus).
            fid = host.DatabaseFunctorFor(headModule, HeadFunctorIdOfTerm(clauseTerm));
            string bodyContext = context ?? PrologEngine.DefaultModuleName;
            if (bodyContext != (headModule ?? PrologEngine.DefaultModuleName)
                && clauseTerm is CompoundTerm { Functor: ":-", Args: [var h, var b] } rule)
                clauseTerm = new CompoundTerm(":-", new[] { h, host.QualifyBodyIn(b, bodyContext) })
                    { Position = rule.Position };
            // The store, the chain and a clause reference hold one object.
            clause = Shumway.Compiler.Ast.ClauseBodyConversion.Convert(
                Shumway.Compiler.Ast.Clause.From(clauseTerm));
        }
        // Before the database changes: a clause whose code cannot be placed
        // must leave nothing behind. A hole that size will do as well as room
        // at the end: the chunk is placed in the first hole it fits.
        // A predicate of single-sided rules takes no clause beside them.
        if (host.SingleSidedDynamics.Count > 0 && host.SingleSidedDynamics.Contains(fid))
            throw host.SingleSidedAssertError(fid);
        if (engine.CodeRoom < PrologEngine.AssertCodeHeadroom
            && !host.HasFreeCodeChunk(engine, PrologEngine.AssertCodeHeadroom))
            throw new Shumway.Core.PrologRuntimeException("resource_error", "code_space");
        host.InstallPendingClauses(engine, fid);
        if (prepend) host.Asserta(clause, fid);
        else host.Assertz(clause, fid);
        // ADR-015 incremental dispatch — the canonical path:
        //   assertz → append a chunk and patch the tail's <next>.
        //   asserta → append a chunk, patch the trampoline's execute,
        //             and demote the old head's try_me_else in place to
        //             retry_me_else + 4 nops (same 9-byte footprint).
        if (prepend)
            host.PrependDynamicClauseIncremental(engine, fid, clause);
        else
            host.AppendDynamicClauseIncremental(engine, fid, clause);
        return (fid, clause);
    }

    /// <summary><c>retract(Clause)</c> — finds the first asserted clause
    /// whose head (and body, if <c>Clause</c> is a rule) unifies with the
    /// pattern, removes it from the dynamic store, and keeps the resulting
    /// bindings. Fails when no clause matches.</summary>
    /// <summary><c>retract/1</c> — removes a clause unifying with the
    /// pattern. It is <em>re-satisfiable</em> per ISO: on backtracking it
    /// retracts the next matching clause, so <c>(retract(C), fail ; true)</c>
    /// removes every match. The candidate set is snapshotted at call time
    /// (ISO's logical-update view).</summary>
    public static bool Retract(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "retract: PrologEngine host required.");

        // read the pattern's head functor id straight from
        // the heap, without materialising the whole pattern as a
        // Term AST first. ExtractHeadFunctorIdFromClause walked the
        // freshly-built AST and re-interned the head's name —
        // measured ~7% of total Blint.pl time, all of which was
        // wasted: the heap representation already has the functor id
        // sitting one slot inside the STR.
        int patternHeap = engine.MaterializeRegisterForTrace(0);
        int patternFid = ReadPatternHeadFunctorId(engine, host, ref patternHeap, out bool kept);
        // A retry reads the pattern from the register again.
        if (kept) engine.SetRegister(0, Cell.Ref(patternHeap));

        // ISO §7.12.2.h — retracting from a static
        // predicate is permission_error(modify, static_procedure, _),
        // not a silent failure. The check fires after the head's type
        // check (above) so type errors win precedence.
        // Same triage as retractall: dynamic → run the retract loop;
        // static/builtin → permission_error (thrown by the check);
        // undefined → plain failure, not an error.
        if (!host.IsRetractAllModifiable(patternFid)) return false;

        // scan the physical clause list directly — no snapshot copy, and no
        // compaction either: retract is the one reader that skips a tombstone
        // itself instead of paying a pass to close it up. Sound for the first
        // step because the scan runs to completion before anything can mutate
        // the list; a choice point keeps the rest of the view as a window
        // into that same list, copied out only if a later mutation would
        // disturb it.
        IReadOnlyList<Clause> candidates = host.PhysicalClausesFor(patternFid);
        RetractTrace.Begin(null!, patternFid, candidates.Count);
        int returnPc = engine.BuiltinReturnPc;
        // patternHeap is the pattern's heap home (the result of
        // MaterializeRegister on register 0). Pre-fix this was re-read
        // from register 0 inside every RetractStep, but the CP save
        // for register 0 turned out to be unreliable — under heavy
        // dynamic-mutation load (Blint.pl's `retract(next_char_i(X))`
        // loop linting Blint.pl is the surfacing example) the saved
        // arg slot in the CP frame gets clobbered between push and
        // pop, so the resume reads a stale REF and binds the
        // pattern's var to the entire candidate STR instead of its
        // arg. The pattern itself, on the other hand, lives at a
        // heap address that's below the CP's saved heap top — so
        // it survives the backtrack truncation. Capturing it once
        // here side-steps the register-clobber.
        // §7.6.2 — the stored clause is the converted one, so the pattern has
        // to be converted the same way or `retract((p(X) :- X, call(X)))` would
        // stop matching what `assertz` of the same text just stored. A body
        // that is a bare variable stays as it is: it is the pattern's wildcard
        // (`retract((p(_) :- Body))`), not a goal to convert. GNU and SWI both
        // behave exactly this way.
        patternHeap = ConvertRetractPattern(engine, patternHeap);

        return RetractStep(engine, host, patternFid, candidates, returnPc,
            patternHeap);
    }

    /// <summary>Rebuilds the retract pattern with §7.6.2 applied to its body,
    /// sharing every leaf with the original so bindings still reach the
    /// caller. Returns <paramref name="patternHeap"/> unchanged when the body
    /// needs no conversion, which is the overwhelmingly common case.</summary>
    private static int ConvertRetractPattern(Activation engine, int patternHeap)
    {
        Cell pat = engine.GetHeap(engine.Deref(patternHeap));
        if (pat.Tag != Tag.Str) return patternHeap;
        int sa = pat.AsHeapIndex;
        Cell f = engine.GetHeap(sa);
        if (f.Tag != Tag.Functor) return patternHeap;
        var (atomId, arity) = FunctorTable.Lookup(f.AsFunctorId);
        if (arity != 2 || AtomTable.GetById(atomId)?.Name != ":-") return patternHeap;

        Cell body = ResolveLocal(engine, engine.GetHeap(sa + 1));
        Cell converted = ConvertBodyCell(engine, body, topLevel: true);
        if (converted.Equals(body)) return patternHeap;

        int rebuilt = engine.AllocateHeap(3);
        engine.SetHeap(rebuilt, f);
        engine.SetHeap(rebuilt + 1, engine.GetHeap(sa + 1));
        engine.SetHeap(rebuilt + 2, converted);
        int home = engine.AllocateHeap(1);
        engine.SetHeap(home, Cell.Str(rebuilt));
        return home;
    }

    /// <summary>§7.6.2 on a body already on the heap: a variable goal becomes
    /// <c>call(V)</c> (sharing V), and the control skeleton `,` / `;` / `-&gt;`
    /// is descended. Everything else — and a top-level variable when
    /// <paramref name="topLevel"/> — is returned as is.</summary>
    private static Cell ConvertBodyCell(Activation engine, Cell body, bool topLevel)
    {
        if (body.Tag is Tag.Ref or Tag.AttVar)
        {
            if (topLevel) return body;
            int callBase = engine.AllocateHeap(2);
            engine.SetHeap(callBase, Cell.Functor(CallOneFunctorId));
            engine.SetHeap(callBase + 1, body);
            return Cell.Str(callBase);
        }
        if (body.Tag != Tag.Str) return body;
        int sa = body.AsHeapIndex;
        Cell f = engine.GetHeap(sa);
        if (f.Tag != Tag.Functor) return body;
        var (atomId, arity) = FunctorTable.Lookup(f.AsFunctorId);
        if (arity != 2) return body;
        if (AtomTable.GetById(atomId)?.Name is not ("," or ";" or "->")) return body;

        Cell l = ResolveLocal(engine, engine.GetHeap(sa + 1));
        Cell r = ResolveLocal(engine, engine.GetHeap(sa + 2));
        Cell nl = ConvertBodyCell(engine, l, topLevel: false);
        Cell nr = ConvertBodyCell(engine, r, topLevel: false);
        if (nl.Equals(l) && nr.Equals(r)) return body;
        int b = engine.AllocateHeap(3);
        engine.SetHeap(b, f);
        engine.SetHeap(b + 1, nl);
        engine.SetHeap(b + 2, nr);
        return Cell.Str(b);
    }

    private static readonly int CallOneFunctorId =
        FunctorTable.Intern(AtomTable.Intern("call", permanent: true).Id, 1);

    /// <summary>Reads the pattern's head functor id straight from the
    /// heap. Mirrors the ISO callability check in
    /// <see cref="ExtractHeadFunctorIdFromClause"/> but avoids the
    /// Term AST allocation — for retract's hot path the heap shape
    /// is sufficient.</summary>
    /// <summary>Peels <c>Module:</c> qualifiers off an assert argument.
    /// Dynamics are flat-global (invariant), so the qualifier validates and
    /// drops — <c>assertz(m:f(1))</c>, <c>assertz(m:(H :- B))</c> and the
    /// head-qualified <c>assertz((m:H :- B))</c> all assert the bare clause.
    /// Nested qualifiers peel through (innermost wins, vacuously — they all
    /// drop). A variable module is an instantiation_error, a non-atom a
    /// type_error(atom) — checked before the drop.</summary>
    /// <summary>The clause without its qualifiers, with the module they name
    /// (innermost wins): <paramref name="context"/> from the chain around the
    /// whole clause, <paramref name="headModule"/> from the chain on the head
    /// of a rule when it has one, else the same. Null when unqualified.</summary>
    private static Term SplitAssertQualifiers(Term t, out string? context, out string? headModule)
    {
        t = StripColonChain(t, out context);
        headModule = context;
        if (t is CompoundTerm { Functor: ":-", Args.Length: 2 } rule
            && rule.Args[0] is CompoundTerm { Functor: ":", Args.Length: 2 })
        {
            Term head = StripColonChain(rule.Args[0], out string? hm);
            if (hm is not null) headModule = hm;
            t = new CompoundTerm(":-", new[] { head, rule.Args[1] })
                { Position = rule.Position };
        }
        return t;
    }

    private static Term StripColonChain(Term t, out string? module)
    {
        module = null;
        while (t is CompoundTerm { Functor: ":", Args.Length: 2 } q)
        {
            switch (q.Args[0])
            {
                case AtomTerm m: module = m.Name; break;
                case VarTerm:
                    throw new Shumway.Core.PrologRuntimeException("instantiation_error");
                default:
                    throw new Shumway.Core.PrologRuntimeException("type_error", "atom");
            }
            t = q.Args[1];
        }
        return t;
    }

    private static int HeadFunctorIdOfTerm(Term clauseTerm)
    {
        Term head = clauseTerm is CompoundTerm { Functor: ":-", Args.Length: 2 } rule
            ? rule.Args[0] : clauseTerm;
        return head switch
        {
            AtomTerm a => FunctorTable.Intern(AtomTable.Intern(a.Name, permanent: true).Id, 0),
            CompoundTerm c => FunctorTable.Intern(
                AtomTable.Intern(c.Functor, permanent: true).Id, c.Args.Length),
            _ => throw new ShumwayPrologException(IsoError.TypeError("callable", head)),
        };
    }

    private static readonly int _colonFunctorAtomId =
        AtomTable.Intern(":", permanent: true).Id;

    /// <summary>Reads the pattern's head functor id, peeling any top-level
    /// <c>Module:</c> qualifier chain in place first: dynamics are
    /// flat-global, so the qualifier validates and drops, and
    /// <paramref name="patternHeap"/> moves to the inner subterm itself —
    /// the caller's variables keep their identity (a re-materialized copy
    /// would silently stop binding them). Covers <c>retract(m:Head)</c> and
    /// <c>retract(m:(H :- B))</c>; the head-qualified rule spelling stays on
    /// the normal path (its ':'/2 head is not a dynamic predicate —
    /// permission_error, as for any non-dynamic). The unqualified fast path
    /// pays one extra int compare on the functor lookup it already did.</summary>
    /// <summary>The first-argument key the retract pattern selects, or null
    /// when the pattern rules nothing out and every clause stays a candidate:
    /// an unbound first argument, a shape no key describes (a float, a big
    /// integer), or a head with no arguments at all.
    ///
    /// <para>Module qualification has already been stripped from
    /// <paramref name="patternHeap"/> by <see cref="ReadPatternHeadFunctorId"/>;
    /// the rule form is descended into here, because a rule pattern keys on
    /// its head exactly as a stored clause does.</para></summary>
    private static DynFirstArgKey? PatternFirstArgKey(
        Activation engine, int patternHeap)
    {
        int idx = engine.Deref(patternHeap);
        Cell c = engine.GetHeap(idx);
        if (c.Tag != Tag.Str) return null;
        int sa = c.AsHeapIndex;
        Cell f = engine.GetHeap(sa);
        if (f.Tag != Tag.Functor) return null;
        var (atomId, arity) = FunctorTable.Lookup(f.AsFunctorId);
        if (arity == 2 && atomId == _ruleFunctorAtomId)
        {
            idx = engine.Deref(sa + 1);
            c = engine.GetHeap(idx);
            if (c.Tag != Tag.Str) return null;
            sa = c.AsHeapIndex;
            f = engine.GetHeap(sa);
            if (f.Tag != Tag.Functor) return null;
            (atomId, arity) = FunctorTable.Lookup(f.AsFunctorId);
        }
        if (arity == 0) return null;
        Cell first = engine.GetHeap(engine.Deref(sa + 1));
        return DynFirstArgKey.OfCall(engine, first);
    }

    /// <summary>The store key the pattern names, with any <c>Module:</c>
    /// qualifier chain peeled in place (ADR-038, amendment: the module names
    /// the predicate's store key, the global one in the legacy world).
    /// <paramref name="patternHeap"/> moves to the inner subterm itself, so
    /// the caller's variables keep their identity; a rule pattern whose head
    /// is qualified, <c>(M:H :- B)</c>, is rebuilt as <c>(H :- B)</c> over
    /// the same cells.</summary>
    private static int ReadPatternHeadFunctorId(Activation engine, PrologEngine host, ref int patternHeap)
        => ReadPatternHeadFunctorId(engine, host, ref patternHeap, out _);

    /// <param name="kept">The pattern was rebuilt under the kept name of a
    /// predicate that is dynamic and tabled (ADR-077).</param>
    private static int ReadPatternHeadFunctorId(Activation engine, PrologEngine host, ref int patternHeap,
        out bool kept)
    {
        Cell head = PeelPatternQualifiers(engine, ref patternHeap, out string? module);
        int bare = ReadFunctorIdFromCell(engine, head);
        // ADR-077: a predicate that is dynamic and tabled has its clauses
        // under its kept name, and the pattern is read as one of that name.
        int named = host.DatabaseNameFor(module, bare);
        kept = named != bare;
        if (kept) patternHeap = WithKeptHead(engine, patternHeap, head, named);
        int key = host.DatabaseFunctorFor(module, named);
        // ADR-075, decision 9: a predicate's clauses are all there before a
        // database builtin looks at it.
        host.InstallPendingClauses(engine, key);
        return key;
    }

    /// <summary>Peels the <c>Module:</c> chain off the pattern, and off the
    /// head of a rule pattern, which is rebuilt without it; moves
    /// <paramref name="patternHeap"/> to the inner term and returns the head
    /// cell, with the innermost module (null for none). A retract enumeration
    /// peels again on every resume: the pattern is re-read from the register,
    /// where it still carries its qualifiers, and unpeeled it unified with no
    /// clause, so a qualified retract gave its first solution only.</summary>
    private static Cell PeelPatternQualifiers(Activation engine, ref int patternHeap, out string? module)
    {
        module = null;
        int idx = engine.Deref(patternHeap);
        Cell c = engine.GetHeap(idx);
        while (c.Tag == Tag.Str)
        {
            int sa = c.AsHeapIndex;
            Cell f = engine.GetHeap(sa);
            if (f.Tag != Tag.Functor) break;
            var (atomId, arity) = FunctorTable.Lookup(f.AsFunctorId);
            if (arity == 2 && atomId == _colonFunctorAtomId)
            {
                module = ReadQualifierModule(engine, sa);
                patternHeap = idx = engine.Deref(sa + 2);
                c = engine.GetHeap(idx);
                continue;
            }
            if (arity == 2 && atomId == _ruleFunctorAtomId)
            {
                // retract((Head :- Body)) — descend into the Head slot.
                int headIdx = engine.Deref(sa + 1);
                Cell hc = engine.GetHeap(headIdx);
                string? headModule = null;
                while (hc.Tag == Tag.Str
                       && engine.GetHeap(hc.AsHeapIndex) is { Tag: Tag.Functor } hf
                       && FunctorTable.Lookup(hf.AsFunctorId) is (var ha, 2) && ha == _colonFunctorAtomId)
                {
                    headModule = ReadQualifierModule(engine, hc.AsHeapIndex);
                    headIdx = engine.Deref(hc.AsHeapIndex + 2);
                    hc = engine.GetHeap(headIdx);
                }
                if (headModule is not null)
                {
                    module = headModule;
                    // The pattern's home is a cell holding the structure, as
                    // the callers read it; the body slot is copied as it is,
                    // so an unbound body stays the caller's variable.
                    int s = engine.AllocateHeap(4);
                    engine.SetHeap(s, Cell.Str(s + 1));
                    engine.SetHeap(s + 1, Cell.Functor(_ruleFunctorId));
                    engine.SetHeap(s + 2, hc);
                    engine.SetHeap(s + 3, engine.GetHeap(sa + 2));
                    patternHeap = s;
                }
                return hc;
            }
            return c;
        }
        return c;
    }

    /// <summary>The module atom of a <c>:</c>/2 structure at
    /// <paramref name="structureAddr"/>, validated as the builtins do.</summary>
    private static string ReadQualifierModule(Activation engine, int structureAddr)
    {
        int mIdx = engine.Deref(structureAddr + 1);
        Cell mc = engine.GetHeap(mIdx);
        if (mc.Tag == Tag.Ref || mc.Tag == Tag.AttVar)
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        if (mc.Tag != Tag.Atom)
            throw new Shumway.Core.PrologRuntimeException("type_error", "atom", engine, mc);
        return AtomTable.GetById(mc.AsAtomId)?.Name ?? "";
    }

    private static int ReadFunctorIdFromCell(Activation engine, Cell c)
    {
        if (c.Tag == Tag.Atom)
            return FunctorTable.Intern(c.AsAtomId, 0);
        if (c.Tag == Tag.Str)
        {
            int sa = c.AsHeapIndex;
            Cell f = engine.GetHeap(sa);
            if (f.Tag == Tag.Functor) return f.AsFunctorId;
        }
        if (c.Tag == Tag.Ref || c.Tag == Tag.AttVar)
            throw new Shumway.Core.PrologRuntimeException("instantiation_error");
        // Non-callable pattern (a number, a string): the cell rides along so
        // the translated type_error(callable, Culprit) carries the value.
        throw new Shumway.Core.PrologRuntimeException("type_error", "callable", engine, c);
    }

    private static readonly int _ruleFunctorAtomId =
        AtomTable.Intern(":-", permanent: true).Id;
    private static readonly int _ruleFunctorId = FunctorTable.Intern(_ruleFunctorAtomId, 2);
    private static readonly int _colonAtomId = AtomTable.Intern(":", permanent: true).Id;

    /// <summary>ADR-063: the fact in register 0 as the image of its head, or
    /// null for a clause that takes the term path: a rule, a qualified clause,
    /// a head that is no structure or one the term path refuses (a control
    /// construct, too wide an arity), a term an image cannot carry, and an
    /// engine compiling for the debugger or with deterministic modes declared,
    /// whose clause compiler specialises the fact.</summary>
    private static Clause? TryImageFact(Activation engine, PrologEngine host, out int storeFid)
    {
        storeFid = -1;
        var flags = host.Flags;
        if (!flags.ImageFacts || flags.EmitDebugInfo || flags.DebugCodegen) return null;
        Cell c = engine.GetRegister(0);
        if (c.Tag == Tag.Ref) c = engine.GetHeap(engine.Deref(c.AsHeapIndex));
        if (c.Tag != Tag.Str) return null;
        Cell f = engine.GetHeap(c.AsHeapIndex);
        if (f.Tag != Tag.Functor) return null;
        int fid = f.AsFunctorId;
        var (atomId, arity) = FunctorTable.Lookup(fid);
        // Module:Fact names the store; the image is the fact's own (a
        // module that owns its dynamics keeps bare heads under its key).
        string? module = null;
        while (arity == 2 && atomId == _colonAtomId)
        {
            Cell m = engine.GetHeap(engine.Deref(c.AsHeapIndex + 1));
            if (m.Tag != Tag.Atom) return null;
            module = AtomTable.GetById(m.AsAtomId)?.Name;
            c = engine.GetHeap(engine.Deref(c.AsHeapIndex + 2));
            if (c.Tag != Tag.Str) return null;
            f = engine.GetHeap(c.AsHeapIndex);
            if (f.Tag != Tag.Functor) return null;
            fid = f.AsFunctorId;
            (atomId, arity) = FunctorTable.Lookup(fid);
        }
        if (arity > Shumway.Core.RuntimeCaps.MaxProcedureArity) return null;
        if (atomId == _ruleFunctorAtomId) return null;
        if (arity == 2 && AtomTable.GetById(atomId)?.Name is "," or ";" or "->" or "*->" or "-->")
            return null;
        if (host.Modes.AllModesDeterministic(fid)) return null;
        var image = Shumway.Core.TermImageCopier.FromHeap(engine, c);
        if (image is null) return null;
        host.ImageFactsAsserted++;
        if (host.DatabaseNameFor(module, fid) != fid) return null;   // ADR-077: its kept name
        storeFid = host.DatabaseFunctorFor(module, fid);
        return new Clause(image, storeFid);
    }

    /// <summary>The candidate's term on the heap for the trial unification:
    /// built from its image (ADR-063) or from its AST, as <c>(Head :- true)</c>
    /// when the pattern is a rule (ISO treats a fact as one).</summary>
    private static Cell CandidateCell(Activation engine, Clause candidate, bool ruleForm)
    {
        if (candidate.HeadImage is not { } image)
            return Materializer.MaterializeAsCell(engine, RuleFormCandidate(candidate.Term, ruleForm));
        Cell head = engine.BuildImage(image);
        if (!ruleForm) return head;
        int s = engine.AllocateHeap(3);
        engine.SetHeap(s, Cell.Functor(_ruleFunctorId));
        engine.SetHeap(s + 1, head);
        engine.SetHeap(s + 2, Cell.Atom(AtomTable.TrueId));
        return Cell.Str(s);
    }

    /// <summary>True only when the pattern at <paramref name="patternHeap"/>
    /// provably cannot unify with the candidate: its image against the
    /// pattern's cells (ADR-063), else its AST (the overload below).</summary>
    private static bool DefiniteMismatch(Activation engine, int patternHeap, Clause candidate, bool ruleForm)
    {
        if (candidate.HeadImage is not { } image)
            return DefiniteMismatch(engine, patternHeap, RuleFormCandidate(candidate.Term, ruleForm), depth: 4);
        if (!ruleForm) return image.DefinitelyDiffers(engine, patternHeap, 4);
        // (Head :- Body) against (Image :- true).
        Cell c = engine.GetHeap(engine.Deref(patternHeap));
        if (c.Tag != Tag.Str) return false;
        if (image.DefinitelyDiffers(engine, c.AsHeapIndex + 1, 4)) return true;
        Cell body = engine.GetHeap(engine.Deref(c.AsHeapIndex + 2));
        return body.Tag switch
        {
            Tag.Atom => body.AsAtomId != AtomTable.TrueId,
            Tag.Int or Tag.Str or Tag.Lis or Tag.Pstr => true,
            _ => false,
        };
    }

    /// <summary>Removes the first clause that unifies with the retract
    /// pattern — the entry step, scanning the live clause list
    /// (no snapshot copy; nothing can mutate the list before this scan
    /// completes). When later candidates remain it leaves a choice point
    /// whose resume retracts the following match — that is what makes
    /// <c>retract/1</c> enumerate every matching clause on backtracking.</summary>
    private static bool RetractStep(Activation engine, PrologEngine host,
        int patternFid, IReadOnlyList<Clause> candidates, int returnPc,
        int patternHeap)
    {
        RetractTrace.StepEntry(engine, isResume: false, startIndex: 0);
        // A bound first argument in the pattern selects the clauses worth
        // trying. Without it the scan was O(clauses) per call, which is
        // quadratic over the classic "retract each key in turn" loop and was
        // 74% of one.
        DynamicClauseIndex? index = null;
        DynFirstArgKey key = default;
        if (PatternFirstArgKey(engine, patternHeap) is { } k)
        {
            key = k;
            index = host.ClauseIndexFor(patternFid);
        }
        int matchIndex = FindRetractMatch(
            engine, host, candidates, 0, candidates.Count, patternHeap, out bool wakes, index, key);
        if (matchIndex < 0)
        {
            RetractTrace.NoMatch(candidates.Count);
            return false;
        }
        RetractTrace.MatchFound(matchIndex, candidates[matchIndex]);
        if (wakes)
        {
            // The clause goes after the goals its match wakes, and before the
            // code that follows: the retry has the control for that.
            var waking = new RetractCursor(host, patternFid,
                (ClauseList)candidates, matchIndex, candidates.Count, returnPc, engine.ImmediateView);
            engine.PushBuiltinChoicePoint(waking.Resume, arity: 1, waking.OnPrune);
            return false;
        }

        // Push the choice point before the real unification below, so a
        // backtrack's trail unwind peels off exactly this solution's
        // bindings before the resume retracts the next match.
        // More candidates, not merely more clauses. With a keyed pattern the
        // index can say that nothing after the match could ever unify, and
        // then retract is deterministic: no choice point, so no view to keep
        // and no copy to make. `retract(p(K))` over a predicate keyed on K is
        // the common shape where that is true of every call.
        // ADR-015: under arity_compat the retry goes on at the clause after
        // the match, whatever it is, so one is enough to leave a choice point.
        bool morePending = engine.ImmediateView
            ? HasClauseFrom(candidates, matchIndex + 1, candidates.Count)
            : index is not null
                ? index.FirstCandidateFrom(key, matchIndex + 1) >= 0
                : matchIndex + 1 < candidates.Count;
        if (morePending)
        {
            // The remaining candidates are the enumeration's logical update
            // view, and they are not copied: the cursor holds a window into
            // the live list and the store reports anything that would disturb
            // it. A mutation inside the window copies it out first; our own
            // removal of the clause just matched is below the window and only
            // shifts it, so a drain never copies for itself.
            //
            // The resume + onPrune delegates live on one cursor (allocated
            // here, re-pushed unchanged on every backtrack) rather than a
            // fresh pair per matching clause. patternHeap is re-read from
            // register 0 on resume, so the cursor need not close over it; the
            // CP is pushed with arity 1 so the WAM saves register 0 and the
            // GC relocates it.
            // A non-empty candidate list is always the store's live list;
            // Array.Empty is the only other shape DynamicClausesFor returns
            // and it cannot reach here (a match was found in it).
            var cursor = new RetractCursor(host, patternFid,
                (ClauseList)candidates, matchIndex + 1, candidates.Count,
                returnPc, engine.ImmediateView);
            RetractTrace.PrePush(engine);
            engine.PushBuiltinChoicePoint(cursor.Resume, arity: 1, cursor.OnPrune);
            RetractTrace.PostPush(engine);
        }

        Clause candidate = candidates[matchIndex];
        int savedHb = engine.Hb;
        engine.SetHb(engine.HeapTop);
        Cell candidateCell = CandidateCell(engine, candidate, IsRuleFormPattern(engine, patternHeap));
        int candSlot = engine.AllocateHeap(1);
        engine.SetHeap(candSlot, candidateCell);

        RetractTrace.HeapStateBeforeUnify(engine, patternHeap, candSlot, savedHb);
        bool unifyResult = engine.Unify(patternHeap, candSlot);
        RetractTrace.HeapStateAfterUnify(engine, patternHeap, candSlot, unifyResult);

        // the first step's candidates are the live list, so
        // matchIndex is the live index — pass it through to skip the
        // O(N) IndexOf.
        host.RemoveDynamicByReference(engine, patternFid, candidate,
            knownIndex: matchIndex);
        engine.SetHb(savedHb);
        return true;
    }

    // Whether a slot from `from` on holds a clause: a removed one is not one.
    private static bool HasClauseFrom(IReadOnlyList<Clause> clauses, int from, int end)
    {
        for (int i = from; i < end; i++)
            if (!ReferenceEquals(clauses[i], DynamicClauseStore.Tombstone)) return true;
        return false;
    }

    private static readonly int RetractClauseFunctorId =
        FunctorTable.Intern(AtomTable.Intern("$retract_clause", permanent: true).Id, 2);

    /// <summary>Leaves the removal of a clause a retract has matched to a goal
    /// behind the wakeups its match queued: the clause goes only if the goals
    /// it woke succeed (docs/design/builtin-continues-after-wakeups.md).</summary>
    private static void QueueRemoval(Activation engine, PrologEngine host, int fid, Clause clause,
        int knownIndex)
    {
        int f = engine.AllocateHeap(3);
        engine.SetHeap(f, Cell.Functor(RetractClauseFunctorId));
        engine.SetHeap(f + 1, Cell.Int(host.ClauseRefFor(fid, clause)));
        engine.SetHeap(f + 2, Cell.Int(knownIndex));
        int goal = engine.AllocateHeap(1);
        engine.SetHeap(goal, Cell.Str(f));
        engine.QueueWakeGoal(goal);
    }

    /// <summary><c>'$retract_clause'(Ref, Index)</c>: the removal a retract
    /// left behind the goals its match woke. True also when one of them has
    /// removed the clause.</summary>
    public static bool RetractClause(Activation engine)
    {
        var host = (PrologEngine)engine.Host!;
        long id = engine.GetHeap(engine.MaterializeRegisterForTrace(0)) is { Tag: Tag.Int } r ? r.AsInt : 0;
        int index = engine.GetHeap(engine.MaterializeRegisterForTrace(1)) is { Tag: Tag.Int } i ? (int)i.AsInt : -1;
        if (host.TryGetClauseByRef(id, out int fid, out Clause clause))
            host.RemoveDynamicByReference(engine, fid, clause, index);
        return true;
    }

    /// <summary><c>'$retractall'(Head)</c>: removes every clause whose head
    /// unifies with Head, in one pass. Fails, with nothing removed, when a
    /// match wakes a goal. An undefined predicate has nothing to remove; a
    /// static one is a permission_error.</summary>
    public static bool RetractAll(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("retractall/1: PrologEngine host required.");
        int pattern = engine.MaterializeRegisterForTrace(0);
        int fid = ReadPatternHeadFunctorId(engine, host, ref pattern);
        if (!host.IsRetractAllModifiable(fid)) return true;
        // The single-sided rules of a text are not in the store.
        if (host.SingleSidedDynamics.Contains(fid)) throw host.StaticProcedureError(fid);
        IReadOnlyList<Clause> clauses = host.PhysicalClausesFor(fid);
        if (clauses.Count == 0) return true;
        bool ruleForm = IsRuleFormPattern(engine, pattern);
        if (!ruleForm && IsMostGeneralHead(engine, pattern))
        {
            host.RemoveDynamicClauses(engine, fid, null);
            return true;
        }
        if (ruleForm) pattern = ConvertRetractPattern(engine, pattern);

        DynamicClauseIndex? index = null;
        DynFirstArgKey key = default;
        if (PatternFirstArgKey(engine, pattern) is { } k)
        {
            key = k;
            index = host.ClauseIndexFor(fid);
        }
        List<int>? matched = null;
        int heapTop = engine.HeapTop, bindings = engine.BindingTrailTop, extra = engine.ExtraTrailTop;
        int hb = engine.Hb, wakeups = engine.PendingWakeupCount;
        bool wakes = false;
        for (int i = 0; i < clauses.Count && !wakes; i++)
        {
            if (index is not null && ((i = index.FirstCandidateFrom(key, i)) < 0 || i >= clauses.Count)) break;
            if (ReferenceEquals(clauses[i], DynamicClauseStore.Tombstone)) continue;
            host.RetractCandidatesTried++;
            Clause clause = clauses[i];
            Term? head = ruleForm || clause.HeadImage is not null ? null : HeadOf(clause.Term);
            if (head is null ? DefiniteMismatch(engine, pattern, clause, ruleForm)
                             : DefiniteMismatch(engine, pattern, head, depth: 4))
                continue;
            engine.SetHb(heapTop);
            Cell cell = head is null ? CandidateCell(engine, clause, ruleForm)
                                     : Materializer.MaterializeAsCell(engine, head);
            int slot = engine.AllocateHeap(1);
            engine.SetHeap(slot, cell);
            bool matches = engine.Unify(pattern, slot);
            wakes = matches && engine.PendingWakeupCount > wakeups;
            engine.UnwindTrails(bindings, extra);
            engine.SetHeapTop(heapTop);
            engine.SetHb(hb);
            engine.TruncatePendingWakeups(wakeups);
            if (matches) (matched ??= new List<int>()).Add(i);
        }
        if (wakes) return false;
        if (matched is not null) host.RemoveDynamicClauses(engine, fid, matched);
        return true;
    }

    private static Term HeadOf(Term clause)
        => clause is CompoundTerm { Functor: ":-", Args: [var head, _] } ? head : clause;

    // Whether every argument is a plain variable of its own, so that any
    // clause matches and no binding wakes a goal.
    private static bool IsMostGeneralHead(Activation engine, int pattern)
    {
        Cell c = engine.GetHeap(engine.Deref(pattern));
        if (c.Tag == Tag.Atom) return true;
        if (c.Tag != Tag.Str) return false;
        int at = c.AsHeapIndex;
        var (_, arity) = FunctorTable.Lookup(engine.GetHeap(at).AsFunctorId);
        for (int i = 1; i <= arity; i++)
        {
            int v = engine.Deref(at + i);
            if (engine.GetHeap(v).Tag != Tag.Ref) return false;
            for (int j = 1; j < i; j++)
                if (engine.Deref(at + j) == v) return false;
        }
        return true;
    }

    /// <summary>Resume state for a backtrackable <c>retract/1</c>
    /// enumeration: the remaining candidates, the running start index, and
    /// cached <c>Resume</c> + <c>OnPrune</c> delegates (allocated once per
    /// enumeration, re-pushed unchanged on each backtrack).
    ///
    /// <para>The remaining candidates are held as a window [start, end) into
    /// the live clause list, not as a copy. The window is this enumeration's
    /// logical-update view, and the store reports every mutation of the
    /// predicate so it can stay one: a change below the window shifts it, a
    /// change inside it copies the window out first (the view must keep a
    /// clause someone else retracts), and a change above it is nothing. The
    /// enumeration's own removals are always below its window by
    /// construction, so the Edinburgh drain -- retract the head, over and
    /// over -- never copies. It used to copy the whole tail per call, which
    /// was 36% of a 16,000-clause drain.</para>
    ///
    /// <para>Once copied out, <c>_snapCount</c> bounds the used range of
    /// <c>_snap</c>, which may be a pooled buffer longer than the snapshot it
    /// holds.</para></summary>
    private sealed class RetractCursor : DynamicClauseStore.IClauseWindow, IAtomHolder, IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly PrologEngine _host;
        private readonly int _patternFid;
        private readonly int _returnPc;

        // Window mode (_snap is null): [_start, _end) of _live.
        private readonly ClauseList _live;
        private int _start;
        private int _end;
        private bool _windowOpen;

        // Copied-out mode: [_start, _snapCount) of _snap.
        private Clause[]? _snap;
        private int _snapCount;

        // ADR-015, amendment of 2026-12-07: under arity_compat the window ends
        // at the end of the live list, a removal inside it is a tombstone the
        // scan skips, and a change the window cannot follow ends it.
        private readonly bool _immediate;
        private bool _ended;

        /// <summary>ADR-003: the atoms of the images of the clauses copied out,
        /// which the store may no longer hold for this view.</summary>
        public void MarkAtoms(AtomMarkSet set)
        {
            if (_snap is null) return;
            for (int i = _start; i < _snapCount; i++) _snap[i].HeadImage?.MarkAtoms(set);
        }

        public readonly Func<Activation, int, bool> Resume;
        public readonly Action OnPrune;

        public RetractCursor(PrologEngine host, int patternFid,
            ClauseList live, int start, int end, int returnPc, bool immediate)
        {
            _host = host;
            _patternFid = patternFid;
            _live = live;
            _start = start;
            _end = end;
            _returnPc = returnPc;
            _immediate = immediate;
            Resume = (e, _) => Step(e);
            OnPrune = Close;
            _host.OpenClauseWindow(patternFid, this);
            _windowOpen = true;
        }

        // ----- IClauseWindow -----

        public void BeforeRemoveAt(int index)
        {
            // A removal is a tombstone now: no position moves, so a slot
            // below or above the window changes nothing it can see. One
            // inside it is a clause this view still owes -- copy out while
            // the clause is still in the slot.
            if (!_immediate && _start <= index && index < _end) Materialize();
        }

        public void BeforeInsertAt(int index)
        {
            if (index <= _start) { _start++; _end++; }
            else if (index < _end)
            {
                if (_immediate) _end++;
                else Materialize();
            }
        }

        public void BeforeCompact(DynamicClauseStore store, int fid)
        {
            // Compaction closes tombstoned slots below and inside... below
            // only: a tombstone inside the window would have materialized it
            // when it was made. Both bounds fall by the tombstones under
            // them, and the clauses the window holds do not move relative to
            // each other -- a rebase, where the eager design copied.
            if (_snap is not null) return;
            _end -= store.TombstonesBefore(fid, _end);
            _start -= store.TombstonesBefore(fid, _start);
        }

        public void BeforeDropEnds(int first, int last, int end)
        {
            // Only tombstones go, and the window holds none it owes.
            if (_snap is not null) return;
            _start = Math.Min(Math.Max(_start - first, 0), end);
            _end = Math.Min(Math.Max(_end - first, 0), end);
        }

        public void Materialize()
        {
            if (_snap is not null) return;
            if (_immediate)
            {
                // The list is cleared, replaced or reloaded: its clauses are
                // not the ones the walk was in.
                _ended = true;
                CloseWindowOnly();
                return;
            }
            int count = _end - _start;
            Clause[] buf = _host.RentRetractSnapshot(count);
            for (int i = 0; i < count; i++) buf[i] = _live[_start + i];
            _snap = buf;
            _snapCount = count;
            _start = 0;
            CloseWindowOnly();
        }

        private void CloseWindowOnly()
        {
            if (!_windowOpen) return;
            _windowOpen = false;
            _host.CloseClauseWindow(_patternFid, this);
        }

        /// <summary>End of the enumeration: stop tracking mutations and give
        /// the pooled buffer back if one was ever taken.</summary>
        private void Close()
        {
            CloseWindowOnly();
            if (_snap is not null)
            {
                _host.ReturnRetractSnapshot(_snap, _snapCount);
                _snap = null;
                _snapCount = 0;
            }
        }

        private bool Step(Activation engine)
        {
            // ADR-016: re-read the pattern from register 0. The choice point
            // was pushed with arity 1, so the WAM CP machinery saved
            // register 0 (the pattern's REF) and the heap GC relocates it
            // like any saved argument; the restore repopulates register 0
            // before this delegate runs. Closing a raw heap index over the
            // resume would dangle after a mid-enumeration collection moved
            // the pattern cell.
            int patternHeap = engine.MaterializeRegisterForTrace(0);
            PeelPatternQualifiers(engine, ref patternHeap, out _);
            patternHeap = ConvertRetractPattern(engine, patternHeap);
            RetractTrace.StepEntry(engine, isResume: true, _start);

            if (_ended)
            {
                Close();
                return false;
            }
            // Re-read each time: a mutation between resumes can have copied
            // the window out, which switches both the list and the bound.
            IReadOnlyList<Clause> src = _snap is not null ? _snap : _live;
            int endExclusive = _snap is not null ? _snapCount : _immediate ? _live.Count : _end;
            // The index is over the live list, so it serves a window but not a
            // copied-out snapshot, whose positions no longer mean anything.
            DynamicClauseIndex? index = null;
            DynFirstArgKey key = default;
            if (_snap is null && PatternFirstArgKey(engine, patternHeap) is { } k)
            {
                key = k;
                index = _host.ClauseIndexFor(_patternFid);
            }
            int matchIndex = FindRetractMatch(
                engine, _host, src, _start, endExclusive, patternHeap, out bool wakes, index, key);
            if (matchIndex < 0)
            {
                Close();
                RetractTrace.NoMatch(endExclusive);
                return false;
            }
            RetractTrace.MatchFound(matchIndex, src[matchIndex]);

            Clause candidate = src[matchIndex];
            bool morePending = _immediate && _snap is null
                ? HasClauseFrom(src, matchIndex + 1, endExclusive)
                : index is not null
                    ? index.FirstCandidateFrom(key, matchIndex + 1) is var nx
                      && nx >= 0 && nx < endExclusive
                    : matchIndex + 1 < endExclusive;
            // Advance past the match before removing it, so the tombstone
            // lands below the window and costs nothing -- including on the
            // last candidate, where the window goes empty.
            bool wasWindow = _snap is null;
            _start = matchIndex + 1;
            if (morePending)
            {
                // Re-arm with the same cursor and delegates.
                RetractTrace.PrePush(engine);
                engine.PushBuiltinChoicePoint(Resume, arity: 1, OnPrune);
                RetractTrace.PostPush(engine);
            }

            int savedHb = engine.Hb;
            engine.SetHb(engine.HeapTop);
            Cell candidateCell = CandidateCell(engine, candidate, IsRuleFormPattern(engine, patternHeap));
            int candSlot = engine.AllocateHeap(1);
            engine.SetHeap(candSlot, candidateCell);

            RetractTrace.HeapStateBeforeUnify(engine, patternHeap, candSlot, savedHb);
            bool unifyResult = engine.Unify(patternHeap, candSlot);
            RetractTrace.HeapStateAfterUnify(engine, patternHeap, candSlot, unifyResult);

            // In window mode the match index is the live index, so the O(N)
            // IndexOf is not needed; a copied-out snapshot's indices do not
            // map onto the live list, so that path still passes -1.
            int liveIndex = wasWindow ? matchIndex : -1;
            if (wakes) QueueRemoval(engine, _host, _patternFid, candidate, liveIndex);
            else _host.RemoveDynamicByReference(engine, _patternFid, candidate, liveIndex);
            engine.SetHb(savedHb);
            if (!morePending) Close();
            if (wakes) engine.ResumeAtReturnPcAfterWakeups(arity: 1, _returnPc);
            else engine.ResumeAtReturnPc(_returnPc);
            return true;
        }
    }

    /// <summary>Index of the first candidate (from <paramref name="startIndex"/>)
    /// whose clause unifies with the retract pattern in register 0, or −1
    /// when none does; <paramref name="wakes"/> says whether the match binds
    /// an attributed variable. The trial unification is fully rolled back; the
    /// caller re-does it for the chosen candidate after its choice point
    /// is in place.
    ///
    /// <para>each trial used to materialise the whole candidate
    /// clause onto the engine heap before unifying — for a keyed retract
    /// over a long predicate (Blint's <c>retract(saved_cur_line_i(Line,_))</c>
    /// over ~125 clauses) that is ~K clause materialisations per call, all
    /// but one rolled back. <see cref="DefiniteMismatch"/> now skips a
    /// candidate on a proven structural mismatch (distinct atoms / ints /
    /// functors at the same position) with zero allocation; only candidates
    /// it cannot refute pay the materialise-and-unify trial.</para></summary>
    /// <summary>True when the retract pattern on the heap is the rule form
    /// <c>(Head :- Body)</c>. A rule-form pattern must also match stored
    /// facts — ISO treats a fact as <c>(Head :- true)</c> — so candidates
    /// are normalized with <see cref="RuleFormCandidate"/> before the trial
    /// unification.</summary>
    private static bool IsRuleFormPattern(Activation engine, int patternHeap)
    {
        int idx = engine.Deref(patternHeap);
        Cell c = engine.GetHeap(idx);
        if (c.Tag != Tag.Str) return false;
        Cell f = engine.GetHeap(c.AsHeapIndex);
        if (f.Tag != Tag.Functor) return false;
        var (aid, ar) = FunctorTable.Lookup(f.AsFunctorId);
        return ar == 2 && aid == _ruleFunctorAtomId;
    }

    // The stored clause in the pattern's form: a fact is (Head :- true) to a
    // rule, and a clause stored as (Head :- true) is Head to a head alone.
    private static Term RuleFormCandidate(Term t, bool ruleForm)
        => t switch
        {
            CompoundTerm { Functor: ":-", Args: [var head, var body] }
                => !ruleForm && body is AtomTerm { Name: "true" } ? head : t,
            _ => ruleForm ? new CompoundTerm(":-", new[] { t, new AtomTerm("true") }) : t,
        };

    private static int FindRetractMatch(
        Activation engine, PrologEngine host, IReadOnlyList<Clause> candidates,
        int startIndex, int endExclusive, int patternHeap, out bool wakes,
        DynamicClauseIndex? index = null, DynFirstArgKey key = default)
    {
        // endExclusive bounds the scan explicitly — a resume's
        // candidates live in a pooled buffer that may be longer than the
        // snapshot it holds, so candidates.Count is not the right bound.
        wakes = false;
        int wakeups = engine.PendingWakeupCount;
        bool ruleForm = IsRuleFormPattern(engine, patternHeap);
        // With an index, the walk visits only the clauses whose first argument
        // does not rule them out, in clause order; without one it visits every
        // clause. Either way the trial unification below decides, so the index
        // can only ever skip a clause it has proven cannot match.
        for (int i = startIndex; i < endExclusive; i++)
        {
            if (index is not null)
            {
                i = index.FirstCandidateFrom(key, i);
                if (i < 0 || i >= endExclusive) return -1;
            }
            // A tombstone is a slot a retract already emptied; the clause
            // it held is gone from every view that can reach this scan.
            if (ReferenceEquals(candidates[i], DynamicClauseStore.Tombstone))
                continue;
            host.RetractCandidatesTried++;
            Clause candidate = candidates[i];
            if (DefiniteMismatch(engine, patternHeap, candidate, ruleForm))
                continue;
            int savedHeapTop = engine.HeapTop;
            int savedBindingTrail = engine.BindingTrailTop;
            int savedExtraTrail = engine.ExtraTrailTop;
            int savedHb = engine.Hb;
            engine.SetHb(engine.HeapTop);

            Cell candidateCell = CandidateCell(engine, candidate, ruleForm);
            int candSlot = engine.AllocateHeap(1);
            engine.SetHeap(candSlot, candidateCell);
            bool matches = engine.Unify(patternHeap, candSlot);
            wakes = matches && engine.PendingWakeupCount > wakeups;

            engine.UnwindTrails(savedBindingTrail, savedExtraTrail);
            engine.SetHeapTop(savedHeapTop);
            engine.SetHb(savedHb);
            engine.TruncatePendingWakeups(wakeups);
            if (matches) return i;
        }
        return -1;
    }

    /// <summary>true only when the pattern at
    /// <paramref name="heapIdx"/> provably cannot unify with the candidate
    /// AST <paramref name="ast"/>: distinct atoms, distinct inline ints,
    /// distinct principal functors, or an atomic vs a compound. Anything
    /// uncertain — variables on either side, big integers, floats vs the
    /// float table, partial strings, foreigns, depth exhausted — returns
    /// false and the caller falls back to the real materialise-and-unify
    /// trial, so this can only skip work, never change the outcome.</summary>
    private static bool DefiniteMismatch(Activation engine, int heapIdx, Term ast, int depth)
    {
        if (depth <= 0 || ast is VarTerm) return false;
        int idx = engine.Deref(heapIdx);
        Cell c = engine.GetHeap(idx);
        switch (c.Tag)
        {
            case Tag.Atom:
                return ast switch
                {
                    // cached id — this used to re-intern the
                    // candidate's atom by name on every retract trial.
                    AtomTerm a => a.ResolveAtomId() != c.AsAtomId,
                    IntTerm or FloatTerm or CompoundTerm or BigIntTerm => true,
                    _ => false,
                };
            case Tag.Int:
                return ast switch
                {
                    IntTerm n => n.Value != c.AsInt,
                    AtomTerm or FloatTerm or CompoundTerm => true,
                    _ => false,   // BigIntTerm etc.: uncertain
                };
            case Tag.Str:
            {
                Cell f = engine.GetHeap(c.AsHeapIndex);
                if (f.Tag != Tag.Functor) return false;
                switch (ast)
                {
                    case CompoundTerm ct:
                    {
                        // functor ids are canonical (one id per
                        // (atom, arity) pair — FunctorTable.Intern converges
                        // losers of its publish race onto the winner), so a
                        // single cached-id comparison replaces the per-trial
                        // FunctorTable.Lookup + by-name atom re-intern.
                        if (ct.ResolveFunctorId() != f.AsFunctorId)
                            return true;
                        int arity = ct.Args.Length;
                        for (int i = 0; i < arity; i++)
                            if (DefiniteMismatch(engine, c.AsHeapIndex + 1 + i,
                                    ct.Args[i], depth - 1))
                                return true;
                        return false;
                    }
                    case AtomTerm or IntTerm or FloatTerm or BigIntTerm:
                        return true;
                    default:
                        return false;   // StringTerm vs './2 shapes: uncertain
                }
            }
            case Tag.Lis:   // ADR-017 inline cons: [head, tail] at AsHeapIndex
                return ast switch
                {
                    CompoundTerm ct when ct.Functor == "." && ct.Args.Length == 2 =>
                        DefiniteMismatch(engine, c.AsHeapIndex, ct.Args[0], depth - 1)
                        || DefiniteMismatch(engine, c.AsHeapIndex + 1, ct.Args[1], depth - 1),
                    CompoundTerm => true,
                    AtomTerm or IntTerm or FloatTerm or BigIntTerm => true,
                    _ => false,   // StringTerm: a string can be a char list
                };
            default:
                // Ref/AttVar (could bind to anything), Float/BigInt/String/
                // Pstr/Foreign (cross-representation equivalences live in
                // the real unifier): uncertain.
                return false;
        }
    }

    private static int ExtractHeadFunctorIdFromClause(Clause clause)
    {
        Term head = clause.Kind == ClauseKind.Rule
            ? ((CompoundTerm)clause.Term).Args[0]
            : clause.Term;
        return head switch
        {
            // read-through the node's cached ids. The atom is
            // interned transient here, but every asserted clause is also
            // compiled by ClauseCompiler, whose InternAtom pins predicate
            // and literal names permanent — promotion keeps the id, so the
            // cache stays valid.
            AtomTerm a => FunctorTable.Intern(a.ResolveAtomId(), 0),
            CompoundTerm c => c.ResolveFunctorId(),
            // ISO §8.9.3 — an unbound head raises
            // instantiation_error; anything else non-callable raises
            // type_error(callable, Head) with the head as culprit.
            VarTerm => throw new ShumwayPrologException(IsoError.InstantiationError()),
            _ => throw new ShumwayPrologException(IsoError.TypeError("callable", head)),
        };
    }

    /// <summary><c>copy_term(Term, Copy)</c> — unifies <c>Copy</c> with a
    /// fresh-variable copy of <c>Term</c>. Bound subterms are preserved by
    /// value; unbound variables become brand-new unbound variables in the
    /// copy, with sharing preserved (multiple occurrences of the same input
    /// var map to one new var).
    ///
    /// <para>Implementation: <see cref="TermReader.Materialize"/> walks the
    /// input and turns truly-unbound REFs into <see cref="VarTerm"/>s with
    /// synthetic <c>_GN</c> names keyed by heap address; the immediately
    /// following <see cref="Materializer.MaterializeAsCell"/> call uses a
    /// fresh var-name → heap-index map, so each <c>_GN</c> resolves to a new
    /// unbound — and shared occurrences in the AST keep sharing.</para></summary>
    public static bool CopyTerm(Activation engine)
    {
        // heap-to-heap copy — no intermediate managed AST tree
        // (was MaterializeRegister + MaterializeAsCell, ~1.3 KB garbage/call).
        Cell copyCell = HeapTermCopy.CopyRegister(engine, 0);
        return engine.UnifyRegisterWithCell(1, copyCell);
    }

    /// <summary><c>'$copy_term_3_prep'(Term, Copy, AttrInfo)</c> — the C#
    /// half of <c>copy_term/3</c>. Copies <c>Term</c> into
    /// <c>Copy</c> with fresh plain variables and produces
    /// <c>AttrInfo</c>: a list of <c>ag(Module, AttrValue, Var)</c>
    /// triples, one per (attributed variable, module) pair found in
    /// <c>Term</c>. <c>Copy</c> and <c>AttrInfo</c> are materialised in a
    /// single pass so a variable shared between the term and an
    /// attribute value is the <em>same</em> fresh variable in both — the
    /// prelude's <c>copy_term/3</c> then runs <c>attribute_goals/4</c>
    /// over the triples, and the residual goals come out expressed over
    /// <c>Copy</c>'s variables.</summary>
    public static bool CopyTerm3Prep(Activation engine)
    {
        // Distinct attributed variables reachable from the term at X[0] —
        // transitively: an attribute value can reference further attributed
        // variables (a clpz propagator's partner variable, tuples_in's
        // relation variable carrying clpz_relation), and projecting a hook
        // over the copy needs their copied attributes too. The list is a
        // worklist: scanning a value may append more variables.
        var attvars = new System.Collections.Generic.List<int>();
        var seen = new System.Collections.Generic.HashSet<int>();
        var seenStructs = new System.Collections.Generic.HashSet<int>();
        CollectAttvars(engine, engine.GetRegister(0), attvars, seen, seenStructs);

        Term original = MaterializeRegister(engine, 0);

        var infos = new System.Collections.Generic.List<Term>();
        for (int i = 0; i < attvars.Count; i++)
        {
            int vAddr = attvars[i];
            // The same _G<addr> name TermReader.Materialize gives this
            // attributed variable, so the shared-var-map join lands it on
            // the copy's variable.
            var vVar = new VarTerm("_G" + vAddr);
            foreach (int moduleId in engine.AttrModules(vAddr))
            {
                int attrValueIdx = engine.GetAttr(vAddr, moduleId);
                CollectAttvars(engine, Cell.Ref(attrValueIdx), attvars, seen, seenStructs);
                Term attrValue = TermReader.Materialize(engine, attrValueIdx);
                string moduleName = AtomTable.GetById(moduleId)?.Name
                    ?? throw new InvalidOperationException(
                        $"copy_term/3: module atom id {moduleId} is not registered.");
                infos.Add(new CompoundTerm("ag", new Term[]
                    { new AtomTerm(moduleName), attrValue, vVar }));
            }
        }

        // One materialisation of Copy + AttrInfo, so a _G name occurring
        // in both maps to a single fresh variable.
        Term combined = new CompoundTerm("-", new[] { original, MakeListTerm(infos) });
        // MaterializeAsCell hands back Ref(strBase) for a compound; the STR
        // cell at strBase points at the functor, and the two args follow
        // the functor cell — so the args are at functorIdx+1 / functorIdx+2.
        Cell combinedCell = Materializer.MaterializeAsCell(engine, combined);
        int functorIdx = engine.GetHeap(combinedCell.AsHeapIndex).AsHeapIndex;
        return engine.UnifyRegisterWithHeapAt(1, functorIdx + 1)
            && engine.UnifyRegisterWithHeapAt(2, functorIdx + 2);
    }

    /// <summary>Collects the distinct heap addresses of attributed
    /// variables reachable from <paramref name="cell"/>.
    /// <paramref name="seenVars"/> deduplicates the variables;
    /// <paramref name="seenStructs"/> guards against a cyclic term looping.
    ///
    /// <para>The two sets must stay separate. An unbound variable inside a
    /// list or structure lives in the argument cell itself, so once it gains
    /// an attribute the attvar's address is the compound's — sharing one set
    /// makes the compound's own visited-mark swallow the variable. That is
    /// the whole of <c>Qs ins 1..N</c> projecting no domains at all.</para>
    ///
    /// <para>Internal: the debugger's attvar transplant walks a suspended
    /// activation with the same collector.</para></summary>
    internal static void CollectAttvars(Activation engine, Cell cell,
        System.Collections.Generic.List<int> addrs,
        System.Collections.Generic.HashSet<int> seenVars,
        System.Collections.Generic.HashSet<int> seenStructs)
    {
        // Iterative over the list spine. Recursing once per element cost one C#
        // frame per element: a thousand-element list overflowed the stack in a
        // browser (where it is small) and a hundred thousand did on the desktop.
        // A list continues the loop; only a nested compound goes on the work
        // list, so the memory used tracks the term's shape, not its length.
        System.Collections.Generic.Stack<Cell>? pending = null;
        while (true)
        {
            if (cell.Tag == Tag.Ref)
                cell = engine.GetHeap(engine.Deref(cell.AsHeapIndex));
            switch (cell.Tag)
            {
                case Tag.AttVar:
                    int va = cell.AsHeapIndex;
                    if (seenVars.Add(va)) addrs.Add(va);
                    break;
                case Tag.Str:
                    int fIdx = cell.AsHeapIndex;
                    if (!seenStructs.Add(fIdx)) break;
                    var (_, arity) = FunctorTable.Lookup(engine.GetHeap(fIdx).AsFunctorId);
                    // Pushed last-to-first so they come off in argument order:
                    // the collection order is what the answer displays.
                    for (int i = arity - 1; i >= 0; i--)
                        Visit(engine.GetHeap(fIdx + 1 + i));
                    break;
                case Tag.Lis:
                    int h = cell.AsHeapIndex;
                    if (!seenStructs.Add(h)) break;
                    Visit(engine.GetHeap(h + 1));        // the rest, for later
                    cell = engine.GetHeap(h);            // this element, now
                    continue;
            }
            if (pending is null || pending.Count == 0) return;
            cell = pending.Pop();
        }

        // Only what can hold an attributed variable is worth remembering.
        void Visit(Cell c)
        {
            if (c.Tag is Tag.Ref or Tag.AttVar or Tag.Str or Tag.Lis)
                (pending ??= new System.Collections.Generic.Stack<Cell>()).Push(c);
        }
    }

    /// <summary><c>'$dbg_fix_foreign'(+Term)</c> — ADR-035 attvar transplant support.
    /// A transplanted attribute value travels to the evaluation activation as compiled
    /// term-building code, where a foreign payload (clpfd's native domain object) can
    /// only arrive as its <c>'$foreign'(N)</c> round-trip form — and N indexes the
    /// suspended activation's per-activation foreign table. This walks the term in
    /// place on the evaluation activation, re-registers each such object here
    /// (<see cref="Activation.MakeForeign"/>) and overwrites the compound's referring
    /// cell with the real foreign cell. The source activation is read through
    /// <see cref="PrologEngine.DebugTransplantSource"/>; with none set the term is left
    /// alone (and a native consumer will say so loudly).</summary>
    public static bool DbgFixForeign(Activation engine)
    {
        if (engine.Host is not PrologEngine host
            || host.DebugTransplantSource is not { } source)
            return true;

        int foreignFid = FunctorTable.Intern(
            AtomTable.Intern("$foreign", permanent: true).Id, 1);
        var seen = new System.Collections.Generic.HashSet<int>();

        void FixAt(int addr)
        {
            if (!seen.Add(addr)) return;
            Cell c = engine.GetHeap(addr);
            if (c.Tag == Tag.Ref)
            {
                int d = engine.Deref(c.AsHeapIndex);
                if (d != addr) FixAt(d);
                return;
            }
            switch (c.Tag)
            {
                case Tag.Str:
                {
                    int fIdx = c.AsHeapIndex;
                    int fid = engine.GetHeap(fIdx).AsFunctorId;
                    if (fid == foreignFid)
                    {
                        Cell arg = engine.GetHeap(fIdx + 1);
                        if (arg.Tag == Tag.Ref)
                            arg = engine.GetHeap(engine.Deref(arg.AsHeapIndex));
                        if (arg.Tag == Tag.Int)
                        {
                            object? obj = source.ForeignById((int)arg.AsInt);
                            engine.SetHeap(addr, engine.MakeForeign(obj));
                        }
                        return;
                    }
                    var (_, arity) = FunctorTable.Lookup(fid);
                    for (int i = 0; i < arity; i++) FixAt(fIdx + 1 + i);
                    break;
                }
                case Tag.Lis:
                {
                    int h = c.AsHeapIndex;
                    FixAt(h);
                    FixAt(h + 1);
                    break;
                }
            }
        }

        Cell start = engine.GetRegister(0);
        if (start.Tag == Tag.Ref) FixAt(engine.Deref(start.AsHeapIndex));
        else if (start.Tag is Tag.Str or Tag.Lis)
        {
            // A register value has no address of its own; walk its children.
            if (start.Tag == Tag.Str)
            {
                int fIdx = start.AsHeapIndex;
                var (_, arity) = FunctorTable.Lookup(engine.GetHeap(fIdx).AsFunctorId);
                for (int i = 0; i < arity; i++) FixAt(fIdx + 1 + i);
            }
            else
            {
                FixAt(start.AsHeapIndex);
                FixAt(start.AsHeapIndex + 1);
            }
        }
        return true;
    }

    /// <summary><c>term_attvars(+Term, -Vars)</c> — unifies <c>Vars</c> with
    /// the list of the distinct attributed variables reachable from
    /// <c>Term</c>, first-occurrence order. The list holds the real
    /// variables (references to their heap cells), not copies — binding one
    /// of them fires its hooks.</summary>
    public static bool TermAttvars(Activation engine)
    {
        var attvars = new System.Collections.Generic.List<int>();
        var seen = new System.Collections.Generic.HashSet<int>();
        CollectAttvars(engine, engine.GetRegister(0), attvars, seen,
            new System.Collections.Generic.HashSet<int>());
        return engine.UnifyRegisterWithHeapAt(1, BuildRefList(engine, attvars));
    }

    /// <summary><c>'$wake_hook_goal'(+Module, +AttrVal, +Other, -HookGoal,
    /// -Goals, -Proxy, -GoalsModule)</c> — ADR-049 driver support. <c>Proxy</c> is the
    /// variable a /3 hook receives (<c>[]</c> for a /4 hook), which
    /// <c>'$wake_settle'/2</c> binds once the hook accepts. Resolves the module's
    /// <c>verify_attributes</c> hook (its own /3 first, then /4 with the
    /// bare fallback, per ADR-040) and builds the hook invocation the driver
    /// then runs through <c>call/1</c>; <c>Goals</c> is the fresh variable
    /// the hook binds to its returned goal list, and <c>GoalsModule</c> the
    /// module they run in (<see cref="Activation.HookGoalsModule"/>). Fails for
    /// a hookless module — the driver treats that as "nothing to run".
    ///
    /// <para>The /3 shape hands the hook a fresh attributed variable
    /// carrying the value the module had on the now-bound one (snapshotted
    /// before the bind); the /4 shape passes the snapshot directly.</para>
    /// </summary>
    public static bool WakeHookGoal(Activation engine)
    {
        Cell m = engine.GetRegister(0);
        if (m.Tag is Tag.Ref or Tag.AttVar)
            m = engine.GetHeap(engine.Deref(m.AsHeapIndex));
        if (m.Tag != Tag.Atom) return false;
        int moduleId = m.AsAtomId;
        engine.ResolveAttrHook(moduleId, out int v3, out int v4);
        if (v3 < 0 && v4 < 0) return false;

        // The attr-value argument arrives as the Ref the interrupt embedded
        // in the batch term; the hook goal wants that heap slot, not its
        // dereferenced value. A non-Ref (a value that reached a register
        // directly) gets its own slot.
        Cell attrVal = engine.GetRegister(1);
        int attrValIdx;
        if (attrVal.Tag is Tag.Ref or Tag.AttVar) attrValIdx = attrVal.AsHeapIndex;
        else
        {
            attrValIdx = engine.AllocateHeap(1);
            engine.SetHeap(attrValIdx, attrVal);
        }
        Cell other = engine.GetRegister(2);

        int goalsVar = engine.AllocateHeapUnbound();
        Cell hookGoal;
        Cell proxyCell = Cell.Atom(AtomTable.EmptyListId);
        if (v3 >= 0)
        {
            int proxy = engine.AllocateHeapUnbound();
            engine.PutAttr(proxy, moduleId, attrValIdx);
            proxyCell = Cell.Ref(proxy);
            int f = engine.AllocateHeap(4);
            engine.SetHeap(f,     Cell.Functor(v3));
            engine.SetHeap(f + 1, Cell.Ref(proxy));
            engine.SetHeap(f + 2, other);
            engine.SetHeap(f + 3, Cell.Ref(goalsVar));
            hookGoal = Cell.Str(f);
        }
        else
        {
            int f = engine.AllocateHeap(5);
            engine.SetHeap(f,     Cell.Functor(v4));
            engine.SetHeap(f + 1, Cell.Atom(moduleId));
            engine.SetHeap(f + 2, Cell.Ref(attrValIdx));
            engine.SetHeap(f + 3, other);
            engine.SetHeap(f + 4, Cell.Ref(goalsVar));
            hookGoal = Cell.Str(f);
        }
        return engine.UnifyRegisterWithCell(3, hookGoal)
            && engine.UnifyRegisterWithHeapAt(4, goalsVar)
            && engine.UnifyRegisterWithCell(5, proxyCell)
            && engine.UnifyRegisterWithCell(6,
                Cell.Atom(engine.HookGoalsModule(v3 >= 0 ? v3 : v4, moduleId)));
    }

    /// <summary><c>'$wake_settle'(+Proxy, +Other)</c> — binds a
    /// verify_attributes/3 hook's proxy to the term its variable was bound
    /// to (<see cref="Activation.SettleWakeProxy"/>); a no-op for
    /// <c>[]</c>.</summary>
    public static bool WakeSettle(Activation engine)
    {
        Cell p = engine.GetRegister(0);
        if (p.Tag is not (Tag.Ref or Tag.AttVar)) return true;
        // Nothing to settle (a /4 hook's [] behind a variable, a proxy already
        // bound): no cell either, as the wasm tier's answer allocates none.
        if (engine.GetHeap(engine.Deref(p.AsHeapIndex)).Tag != Tag.AttVar) return true;
        Cell o = engine.GetRegister(1);
        int otherIdx;
        if (o.Tag is Tag.Ref or Tag.AttVar) otherIdx = o.AsHeapIndex;
        else
        {
            otherIdx = engine.AllocateHeap(1);
            engine.SetHeap(otherIdx, o);
        }
        engine.SettleWakeProxy(p.AsHeapIndex, otherIdx);
        return true;
    }

    /// <summary><c>'$dif_check'(X, Y, Out)</c> — the C# core of
    /// <c>dif/2</c>. Trial-unifies X and Y (fully rolled back, queued
    /// hook wakeups included):
    /// not unifiable → <c>Out = none</c> (the disequality holds forever);
    /// unifiable with no bindings → the terms are identical, FAIL;
    /// unifiable via bindings → <c>Out</c> is the list of the real
    /// variables the trial bound — the suspension points the library
    /// watches to re-check the disequality.</summary>
    public static bool DifCheck(Activation engine)
    {
        if (!engine.TrialUnifyCollectingBoundVars(
                0, 1, out var boundVars, out int soleVar, out Cell soleValue))
            return engine.UnifyRegisterWithCell(2,
                Cell.Atom(AtomTable.Intern("none", permanent: true).Id))
                && engine.UnifyRegisterWithCell(3,
                    Cell.Atom(AtomTable.Intern("no", permanent: true).Id));
        if (boundVars.Count == 0) return false;
        if (!engine.UnifyRegisterWithHeapAt(2, BuildRefList(engine, boundVars)))
            return false;
        // The canonical pair when the unifier is one binding: `V-Value`, which
        // is the whole constraint. `no` when it is not, and the caller keeps
        // the terms as written. Built from the cells themselves — no copy, so
        // the pair names the very variables the caller passed in.
        if (soleVar < 0)
            return engine.UnifyRegisterWithCell(3,
                Cell.Atom(AtomTable.Intern("no", permanent: true).Id));
        int pair = engine.AllocateHeap(3);
        engine.SetHeap(pair, Cell.Functor(FunctorTable.Intern(
            AtomTable.Intern("-", permanent: true).Id, 2)));
        engine.SetHeap(pair + 1, Cell.Ref(soleVar));
        engine.SetHeap(pair + 2, soleValue);
        return engine.UnifyRegisterWithCell(3, Cell.Str(pair));
    }

    /// <summary><c>?=(X, Y)</c> — succeeds iff the (in)equality of X and Y is
    /// already decided: they are identical, or they cannot unify. Further
    /// instantiation cannot change the outcome. (SWI/SICStus §; the condition
    /// <c>when/2</c> waits on.) Implemented as a fully-rolled-back trial
    /// unification: cannot unify → decided; unifiable with no bindings → they
    /// are identical → decided; unifiable via bindings → undecided → fail.</summary>
    public static bool DecidedUnify(Activation engine)
    {
        if (!engine.BeginTrialUnify(0, 1, out var boundVars, out var scope))
            return true;   // cannot unify → the inequality is decided
        engine.EndTrialUnify(scope);
        return boundVars.Count == 0;   // no bindings → already identical
    }

    /// <summary><c>unifiable(X, Y, Unifier)</c> — if X and Y can unify,
    /// <c>Unifier</c> is the list of <c>V = Value</c> bindings that would make
    /// them equal (the original variables of X/Y preserved); fails when they
    /// cannot unify. No binding is left behind. (SWI builtin.)</summary>
    public static bool Unifiable(Activation engine)
    {
        if (!engine.BeginTrialUnify(0, 1, out var boundVars, out var scope))
            return false;   // cannot unify → the predicate fails

        // While the trial bindings are live, snapshot each `V = Value` pair as
        // a managed AST. TermReader.Materialize names every unbound variable
        // `_G<addr>` — so the value side and the `V` side (which is exactly the
        // bound variable, named the same way) refer to the same original
        // variables. Every such addr is a pre-existing variable (< the scope's
        // heap top): unification binds variables to existing cells, it never
        // introduces fresh unbound ones.
        var pairs = new System.Collections.Generic.List<Term>(boundVars.Count);
        foreach (int a in boundVars)
            pairs.Add(new CompoundTerm("=", new Term[]
            {
                new VarTerm("_G" + a),
                TermReader.Materialize(engine, a),
            }));

        engine.EndTrialUnify(scope);

        // Rebuild the unifier on the heap, mapping each `_G<addr>` name back to
        // the original variable at that address (still unbound post-rollback).
        Term listAst = MakeListTerm(pairs);
        var shared = new System.Collections.Generic.Dictionary<string, int>();
        CollectOriginalVarNames(listAst, shared);
        Cell listCell = Materializer.MaterializeAsCellSharing(engine, listAst, shared);
        return engine.UnifyRegisterWithCell(2, listCell);
    }

    /// <summary>Seeds <paramref name="shared"/> with every <c>_G&lt;addr&gt;</c>
    /// variable name in <paramref name="term"/> mapped to its heap address, so
    /// <see cref="Materializer.MaterializeAsCellSharing"/> reuses the original
    /// variable cells rather than allocating fresh ones.</summary>
    private static void CollectOriginalVarNames(Term term,
        System.Collections.Generic.Dictionary<string, int> shared)
    {
        switch (term)
        {
            case VarTerm v:
                if (v.Name.Length > 2 && v.Name[0] == '_' && v.Name[1] == 'G'
                    && int.TryParse(v.Name.AsSpan(2), out int addr))
                    shared[v.Name] = addr;
                break;
            case CompoundTerm c:
                foreach (Term arg in c.Args) CollectOriginalVarNames(arg, shared);
                break;
        }
    }

    /// <summary><c>'$attv_snapshot'(-S)</c> — S is an opaque snapshot of the
    /// set of attributed-variable homes known to the engine right now. The
    /// C# half of <c>call_residue_vars/2</c>, paired with
    /// <c>'$attv_new_since'/2</c>.
    ///
    /// <para>The set holds raw heap addresses and lives in the engine's
    /// object table, which the heap collector does not walk. It is therefore
    /// one of the holders a collector that runs with attributed variables live
    /// would have to relocate.</para></summary>
    public static bool AttvSnapshot(Activation engine)
    {
        // Only live attributed variables enter the snapshot. The table
        // keeps orphan rows for homes whose promotion was backtracked
        // (PutAttr overwrites them on re-promotion); snapshotting an
        // orphan made a variable RE-constrained inside the goal read as
        // "already constrained before it" — a second findall iteration
        // over goals sharing subterms reported its residue vars as [].
        var live = new System.Collections.Generic.HashSet<int>();
        foreach (int addr in engine.AttrTableKeysSnapshot())
            if (engine.IsAttVarAt(addr)) live.Add(addr);
        return engine.UnifyRegisterWithCell(0,
            engine.MakeForeign(new AttrSnapshot(live)));
    }

    /// <summary><c>'$attv_new_since'(+S, -Vars)</c> — Vars is the list of
    /// the variables that gained attributes after snapshot <c>S</c> was
    /// taken and are still unbound attributed variables now.</summary>
    public static bool AttvNewSince(Activation engine)
    {
        var snapshot = engine.AsForeign<AttrSnapshot>(
                engine.GetRegister(0) is { Tag: Tag.Ref } r
                    ? engine.GetHeap(engine.Deref(r.AsHeapIndex))
                    : engine.GetRegister(0))
            ?? throw new Shumway.Core.PrologRuntimeException("type_error", "attv_snapshot");
        var fresh = new System.Collections.Generic.List<int>();
        foreach (int addr in engine.AttrTableKeysSnapshot())
            if (!snapshot.Homes.Contains(addr) && engine.IsAttVarAt(addr))
                fresh.Add(addr);
        fresh.Sort();   // stable first-created-first order (heap addresses grow)
        return engine.UnifyRegisterWithHeapAt(1, BuildRefList(engine, fresh));
    }

    /// <summary><c>'$live_attvars'(-Vars)</c> — every attributed variable
    /// the engine holds right now, in creation order.
    ///
    /// <para>An answer's residual goals come from the query's own
    /// variables, so a constraint left on a variable the query does not reach
    /// was invisible: <c>?- freeze(_, false).</c> answered <c>true</c>, which
    /// says there is nothing pending. It is a mistake to leave one there and
    /// this is how the mistake becomes visible. No snapshot and no tracking
    /// during the goal, unlike call_residue_vars/2, which asks a different
    /// question: this one is asked once, at the answer, and only when the
    /// activation holds an attributed variable.</para></summary>
    public static bool LiveAttvars(Activation engine)
    {
        var live = new System.Collections.Generic.List<int>();
        foreach (int addr in engine.AttrTableKeysSnapshot())
            if (engine.IsAttVarAt(addr)) live.Add(addr);
        live.Sort();   // creation order: heap addresses grow
        NoteLiveAttvars(engine, live);
        return engine.UnifyRegisterWithHeapAt(0, BuildRefList(engine, live));
    }

    /// <summary>Records which variables were live, and under which
    /// attribute modules, the moment the engine decided.
    ///
    /// <para>Two tiers copying a different number of attributes says one
    /// of them holds a variable the other does not; it does not say
    /// which. Taken here rather than from outside because this is where
    /// the engine itself decides what is live, so the dump cannot
    /// disagree with the answer for a reason of its own.</para></summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void NoteLiveAttvars(
        Activation engine, System.Collections.Generic.List<int> live)
    {
        if (!Shumway.Core.Diagnostics.AttrTrace.Enabled) return;
        var sb = new System.Text.StringBuilder();
        sb.Append(live.Count).Append(" live:");
        foreach (int addr in live)
        {
            sb.Append(' ').Append(addr).Append('[');
            bool first = true;
            foreach (int m in engine.AttrModules(addr))
            {
                if (!first) sb.Append(',');
                first = false;
                try { sb.Append(AtomTable.GetById(m)?.Name ?? m.ToString()); }
                catch (System.Exception) { sb.Append(m); }
                // And what it carries. A variable a solver really
                // constrained holds that solver's attribute term; a
                // record nothing reaches holds something else, and the
                // two are indistinguishable by count or by address.
                sb.Append('=').Append(ValueShape(engine, addr, m));
            }
            sb.Append(']');
        }
        Shumway.Core.Diagnostics.AttrTrace.LiveSnapshot = sb.ToString();
    }

    /// <summary>The functor of an attribute's value, or its tag when it
    /// is not a compound. Diagnostic.</summary>
    private static string ValueShape(Activation engine, int addr, int moduleId)
    {
        try
        {
            int v = engine.GetAttr(addr, moduleId);
            if (v < 0) return "none";
            int d = engine.Deref(v);
            Cell c = engine.GetHeap(d);
            if (c.Tag != Tag.Str) return c.Tag.ToString();
            var (aid, ar) = FunctorTable.Lookup(
                engine.GetHeap(c.AsHeapIndex).AsFunctorId);
            return (AtomTable.GetById(aid)?.Name ?? "?") + "/" + ar;
        }
        catch (System.Exception) { return "?"; }
    }

    /// <summary>Builds a proper heap list whose elements are references to
    /// the given heap addresses (the real cells — unbound/attributed
    /// variables stay themselves) and returns the heap index of its
    /// head.</summary>
    private static int BuildRefList(Activation engine,
        System.Collections.Generic.List<int> addrs)
    {
        int n = addrs.Count;
        if (n == 0)
        {
            int e = engine.AllocateHeap(1);
            engine.SetHeap(e, Cell.Atom(AtomTable.EmptyListId));
            return e;
        }
        int start = engine.AllocateHeap(2 * n + 1);
        for (int i = 0; i < n; i++)
        {
            int lisIdx = start + 2 * i;
            engine.SetHeap(lisIdx, Cell.Lis(lisIdx + 1));
            engine.SetHeap(lisIdx + 1, Cell.Ref(addrs[i]));
        }
        engine.SetHeap(start + 2 * n, Cell.Atom(AtomTable.EmptyListId));
        return start;
    }

    /// <summary>Builds a proper-list AST term from the given items.</summary>
    private static Term MakeListTerm(System.Collections.Generic.List<Term> items)
    {
        Term list = new AtomTerm("[]");
        for (int i = items.Count - 1; i >= 0; i--)
            list = new CompoundTerm(".", new[] { items[i], list });
        return list;
    }


    /// <summary><c>'$findall_push'/0</c> — opens a solution buffer for the
    /// findall/bagof/setof call about to run its goal. The first goal of the
    /// collect loop MetaTransform emits, and of the prelude's runtime
    /// drivers.</summary>
    public static bool FindallPush(Activation engine)
    {
        engine.PushSolutions(engine.NewSolutions());
        return true;
    }


    /// <summary><c>'$te_after'(HookIndex)</c> — the in-file term_expansion order
    /// guard. An in-file hook's clause is committed as
    /// <c>Head :- '$te_after'(HookIndex), Body</c>. It succeeds when
    /// <see cref="PrologEngine._consultExpandPos"/> is -1 (any consult other than
    /// the one that defined the hook — the hook always applies then) or greater
    /// than HookIndex (during that consult's re-expansion pass — the hook applies
    /// only to clauses after its own definition, matching SWI/Scryer).</summary>
    public static bool TeAfter(Activation engine)
    {
        if (engine.Host is not PrologEngine host || host._consultExpandPos < 0)
            return true;
        return MaterializeRegister(engine, 0) is IntTerm n
            && host._consultExpandPos > (int)n.Value;
    }

    /// <summary><c>'$findall_record_s'(Template)</c> — copies the current value
    /// of <c>Template</c> into the open solution buffer, off the heap the
    /// trailing <c>fail</c> takes back, and succeeds so the fail drives the
    /// enumeration on to the goal's next solution.</summary>
    public static bool FindallRecordSnapshot(Activation engine)
    {
        OpenSolutions(engine).AddToList(engine, engine.GetRegister(0));
        return true;
    }

}
