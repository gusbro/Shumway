using System.Collections.Immutable;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Interpreter;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    /// <summary>Runs an AST goal through the same machinery as the string
    /// form, yielding each solution in turn. The free variables of
    /// <paramref name="goal"/> show up in <see cref="Solution.Bindings"/>
    /// under the names they carry in the AST (synthetic <c>_GN</c> names if
    /// the term came from <see cref="TermReader.Materialize"/>).</summary>
    public IEnumerable<Solution> QueryAll(Term goal)
    {
        ArgumentNullException.ThrowIfNull(goal);
        LastHaltExitCode = null;
        var setup = SetupQueryFromTerm(goal);
        return RunIteration(this, setup.Program, setup.VarNames, setup.VarHeapIndices,
            setup.Activation, setup.Interp);
    }

    /// <summary>As <see cref="QueryAll(Term)"/> but the supplied
    /// <paramref name="cancellationToken"/> aborts a long-running search at the
    /// next safe point — the engine throws <see cref="OperationCanceledException"/>
    /// (it bubbles past any surrounding <c>catch/3</c>). Runs on the calling
    /// thread; fire the token from another thread (e.g. a key watcher).</summary>
    public IEnumerable<Solution> QueryAll(Term goal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(goal);
        LastHaltExitCode = null;
        var setup = SetupQueryFromTerm(goal);
        return RunIterationCancellable(setup, cancellationToken);
    }

    /// <summary>As <see cref="QueryAll(Term)"/>, with <paramref name="residues"/>,
    /// the <see cref="Solution.Residues"/> of an earlier answer, called ahead of
    /// <paramref name="goal"/>: the constraints they put back hold for it. The
    /// variables the earlier answer named are variables of this query too, and
    /// its answers report them.</summary>
    public IEnumerable<Solution> QueryAll(Term goal, Residues residues)
        => QueryAll(goal, residues, CancellationToken.None);

    /// <summary>As <see cref="QueryAll(Term, Residues)"/>, cancellable as
    /// <see cref="QueryAll(Term, CancellationToken)"/> is.</summary>
    public IEnumerable<Solution> QueryAll(Term goal, Residues residues,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(residues);
        LastHaltExitCode = null;
        var setup = SetupQueryFromTerm(goal, residues);
        return RunIterationCancellable(setup, cancellationToken);
    }

    /// <summary>Drives the interpreter's run / backtrack loop and yields a
    /// <see cref="Solution"/> at each <see cref="InterpreterResult.Halted"/>
    /// outcome. A <see cref="PrologHaltException"/> ends the iteration
    /// gracefully (the user invoked <c>halt/0</c> or <c>halt/1</c>) — the
    /// embedding caller stops seeing further solutions rather than a .NET
    /// exception propagating out of their <c>foreach</c>.</summary>
    private static IEnumerable<Solution> RunIteration(
        PrologEngine host,
        Shumway.Core.ProgramView program,
        List<string> varNames,
        int[] varHeapIndices,
        Activation engine,
        BytecodeInterpreter interp)
    {
        // Heap-buffer pool: the finally runs exactly when the activation
        // dies — enumeration completed, disposed early (foreach break /
        // Query taking one solution), or unwound by an exception — and not
        // on suspension between yields. Solutions hold materialized AST
        // terms, never references into the surrendered buffer.
        try
        {
            InterpreterResult result;
            bool halted = false;
            // Choice-point level before the query runs. After a solution, if
            // the engine's B has fallen back to (or below) this, no
            // query-local choice point remains — the solution is the last
            // one. Lets the top-level skip the `;` prompt + trailing
            // `false` for a deterministic goal, matching other Prologs.
            int baseB = engine.B;
            // A ball raised outside any builtin must not be named after the
            // last builtin a previous query ran: the name lives only while
            // this query runs.
            engine.CurrentBuiltinId = -1;
            try { result = host.RunCatching(interp, program, engine, () => StartQuery(interp, program, engine)); }
            catch (PrologHaltException hex) { halted = true; host.LastHaltExitCode = hex.ExitCode; result = InterpreterResult.Failed; }
            catch (ShumwayPrologException pex) { pex.CloseContext(engine); if (pex.EngineStackIsStale) { host.LastErrorStackTrace = Array.Empty<(string, int)>(); host.LastErrorStackTraceWithPositions = Array.Empty<PrologEngine.StackFrame>(); } else { var st = host.CaptureStackTrace(engine, pex); host.LastErrorStackTrace = st.Plain; host.LastErrorStackTraceWithPositions = st.WithPositions; } throw; }
            catch (PrologRuntimeException pre) { MetaBuiltins.StampContext(pre, engine); { var st = host.CaptureStackTrace(engine, pre); host.LastErrorStackTrace = st.Plain; host.LastErrorStackTraceWithPositions = st.WithPositions; throw; } }
            // Any other exception leaves with its stack published too: a failure
            // inside the engine or a foreign predicate is as hard to place.
            catch (Exception other) when (host.PublishStackOf(engine, other)) { throw; }

            while (!halted && result == InterpreterResult.Halted)
            {
                bool isLast = engine.B <= baseB;
                int residuesCell;
                try { residuesCell = host.ProjectResidues(interp, program, engine, varHeapIndices); }
                catch (ShumwayPrologException pex) { pex.CloseContext(engine); var st = host.CaptureStackTrace(engine); host.LastErrorStackTrace = st.Plain; host.LastErrorStackTraceWithPositions = st.WithPositions; throw; }
                // ADR-035 — the machine is about to hand the answer back and stand still.
                // A step still in flight can never be satisfied from here (no port is
                // coming until somebody asks for another solution), and a debugger left
                // waiting for it thinks the program is running.
                host.DebugSession?.OnLeaveProlog(engine);
                // Built inside a run: it reads the activation, and may write to it.
                Solution solution;
                engine.EnterAtomRun();
                bool built = false;
                try
                {
                    solution = BuildSolution(varNames, varHeapIndices, engine, isLast, host,
                        residuesCell);
                    built = true;
                }
                catch (OutOfMemoryException oom) { throw new ShumwayPrologException(OutOfMemoryBall, oom); }
                finally { engine.LeaveAtomRun(built); }
                yield return solution;
                // A known-last solution: don't backtrack — there's nothing
                // to find and re-running would just confirm failure.
                if (isLast) break;
                try { result = host.RunCatching(interp, program, engine, () => interp.Backtrack(program)); }
                catch (PrologHaltException hex) { halted = true; host.LastHaltExitCode = hex.ExitCode; break; }
                catch (ShumwayPrologException pex) { pex.CloseContext(engine); if (pex.EngineStackIsStale) { host.LastErrorStackTrace = Array.Empty<(string, int)>(); host.LastErrorStackTraceWithPositions = Array.Empty<PrologEngine.StackFrame>(); } else { var st = host.CaptureStackTrace(engine, pex); host.LastErrorStackTrace = st.Plain; host.LastErrorStackTraceWithPositions = st.WithPositions; } throw; }
                catch (PrologRuntimeException pre) { MetaBuiltins.StampContext(pre, engine); { var st = host.CaptureStackTrace(engine, pre); host.LastErrorStackTrace = st.Plain; host.LastErrorStackTraceWithPositions = st.WithPositions; throw; } }
                catch (Exception other) when (host.PublishStackOf(engine, other)) { throw; }
            }
        }
        finally
        {
            // The activation is dead — the query failed, ran out of solutions, or the
            // caller stopped asking. Same as a yield, and more final.
            engine.DropChoicePointsAtTeardown();
            host.Tables.ActivationEnded(engine);
            // setup_call_cleanup/3: fire any cleanup whose scope is abandoned by
            // the teardown (a caller that stopped with choice points still live —
            // the SWI toplevel-cancel case). Runs before the heap buffer is
            // surrendered so the cleanup goal still has its heap.
            if (engine.HasCleanupHandlers || engine.HasPendingCleanups)
            {
                engine.EnterAtomRun();
                try { interp.RunTeardownCleanups(program); }
                finally { engine.LeaveAtomRun(completed: false); }
            }
            host.DebugSession?.OnLeaveProlog(engine);
            host.AccountGarbageCollection(engine);
            // Out of the dynamic-mutation broadcast: this activation cannot
            // resume, so a later mutation has nothing to tell it.
            host.UnregisterLiveEngine(engine);
            engine.LeaveAtomDomain();
            host._heapPool.Return(engine);
        }
    }

    private static bool HoldsCompiledCode(Func<Activation, int, bool>?[]? table)
    {
        if (table is null) return false;
        foreach (var d in table) if (d is not null) return true;
        return false;
    }

    /// <summary>Runs an interpreter step, intercepting <c>throw/1</c> for
    /// in-engine <c>catch/3</c>. When the thrown ball unifies
    /// with the catcher of an active catch frame, the engine rolls back to
    /// that frame and resumes at its recovery goal; the loop repeats if
    /// recovery (or the continuation) throws again. A ball that no frame
    /// catches propagates unchanged. A Core <see cref="PrologRuntimeException"/>
    /// is funnelled through the same path as its ISO <c>error/2</c> term.</summary>
    private InterpreterResult RunCatching(
        BytecodeInterpreter interp, Shumway.Core.ProgramView program, Activation engine,
        Func<InterpreterResult> action)
    {
        Func<InterpreterResult> step = action;
        EnterRun(engine);
        bool completed = false;
        try
        {
            var result = RunSteps(interp, program, engine, step);
            completed = true;
            return result;
        }
        finally { LeaveRun(completed); }
    }

    private InterpreterResult RunSteps(
        BytecodeInterpreter interp, Shumway.Core.ProgramView program, Activation engine,
        Func<InterpreterResult> step)
    {
        Shumway.Core.StreamRegistry? streams = engine.Streams;
        if (streams is null) return RunStepsCatching(interp, program, engine, step);
        Activation? outer = streams.Running;
        streams.Running = engine;
        try { return RunStepsCatching(interp, program, engine, step); }
        finally { streams.Running = outer; }
    }

    private InterpreterResult RunStepsCatching(
        BytecodeInterpreter interp, Shumway.Core.ProgramView program, Activation engine,
        Func<InterpreterResult> step)
    {
        // The recovery a caught ball goes on at. Not a closure in step: C#
        // allocates one on entry to the catch block, before the block can give
        // back the memory whose lack brought it there. GoBack: the call failed.
        const int GoBack = -2;
        int recovery = -1;
        while (true)
        {
            try
            {
                return recovery switch
                {
                    -1 => step(),
                    GoBack => interp.Backtrack(program),
                    _ => interp.RunRecovery(program, recovery),
                };
            }
            catch (ShumwayPrologException ex)
            {
                // The builtin that raised it is named here, before any
                // catcher sees the ball: the ball was built where the
                // engine was not in hand, and the engine still says which
                // builtin was running.
                ex.CloseContext(engine);
                if (FailsUnderArity(ex.Term)) { recovery = GoBack; continue; }
                recovery = TryCatch(engine, Ball.Of(ex), out _, IsResourceBall(ex.Term));
                if (recovery < 0) throw;
                if (CatchDiag)
                    Console.Error.WriteLine(
                        $"[CATCH-RESUME] ball={ex.Term} addr=0x{recovery:X}");
            }
            catch (Exception ex) when (IsError(ex))
            {
                Term ball = BallOf(ex, engine, out bool lowMemory);
                if (FailsUnderArity(ball)) { recovery = GoBack; continue; }
                recovery = TryCatch(engine, new Ball(ball), out _, lowMemory);
                if (recovery >= 0) continue;
                // Nothing goes on, and the exception itself takes memory.
                engine.AbandonSolutions(0);
                // The host gets the ball catch/3 would have unified with,
                // whether or not a catch/3 was on the way.
                throw new ShumwayPrologException(ball, ex);
            }
        }
    }

    /// <summary>Arity has no exceptions (ADR-040): under <c>arity_compat</c> an
    /// error one of its predicates raises for an argument it cannot take is
    /// the failure of the call, before any catcher sees it. The machine is as
    /// the predicate left it, so the call fails as any other does: by going
    /// back to the last choice point.</summary>
    private bool FailsUnderArity(Term ball)
        => _flags.ArityCompat && ArityPredicates.FailsInstead(ball);

    /// <summary>Whether what a builtin raised is the failure of its call
    /// (<see cref="FailsUnderArity"/>), asked where the call stands: by
    /// compiled code, whose failure is a branch inside its method and not a
    /// choice point this engine could go back to once the error has left the
    /// method.</summary>
    internal bool BuiltinErrorFails(Activation engine, Exception raised)
    {
        if (!_flags.ArityCompat) return false;
        switch (raised)
        {
            case ShumwayPrologException ex:
                ex.CloseContext(engine);
                return ArityPredicates.FailsInstead(ex.Term);
            case PrologRuntimeException ex:
                MetaBuiltins.StampContext(ex, engine);
                return ArityPredicates.FailsInstead(MetaBuiltins.TranslateRuntimeError(ex));
            default:
                return false;
        }
    }

    // error(resource_error(memory), _), made while there is memory to make it.
    private static readonly Term OutOfMemoryBall = new CompoundTerm("error", new Term[]
    {
        new CompoundTerm("resource_error", new Term[] { new AtomTerm("memory") }),
        new VarTerm("_"),
    });

    // Whether an exception is an error of the program, which catch/3 takes:
    // one raised as such, and any that got out of the engine's code. Not the
    // ways out of a run, nor what the host's own C# threw, nor what carries
    // its ball already.
    private static bool IsError(Exception ex)
        => ex is PrologRuntimeException or OutOfMemoryException or ITermConversionError
            || (ex is not (ShumwayPrologException or IRunExit or OperationCanceledException)
                && !ExceptionOrigin.IsHost(ex));

    /// <summary>The ISO error term of an exception <see cref="IsError"/>
    /// takes; <c>system_error(Message)</c> for one of the platform's. When
    /// there is no memory nothing can be built until something is given back:
    /// <paramref name="lowMemory"/> says so to <see cref="TryCatchFrom"/>.</summary>
    private static Term BallOf(Exception ex, Activation engine, out bool lowMemory)
    {
        lowMemory = true;
        if (ex is OutOfMemoryException) return OutOfMemoryBall;
        try
        {
            var re = ex as PrologRuntimeException ?? (ex as ITermConversionError)?.AsPrologError()
                ?? new PrologRuntimeException("system_error", ex.Message);
            MetaBuiltins.StampContext(re, engine);
            Term ball = MetaBuiltins.TranslateRuntimeError(re);
            lowMemory = re.Kind == "resource_error";
            return ball;
        }
        catch (OutOfMemoryException) { return OutOfMemoryBall; }
    }

    /// <summary>Walks the catch-frame stack from the innermost frame out,
    /// trial-unifying the ball with each active frame's
    /// catcher. On the first match it rolls the machine back to that frame,
    /// binds the catcher to the ball for real, loads the recovery goal's
    /// arguments into the registers, and returns the recovery predicate's
    /// code address. Returns -1 when no frame catches the ball;
    /// <paramref name="hadActiveFrame"/> then reports whether any active
    /// catch frame was seen at all (it was just a catcher mismatch) — used
    /// to decide whether an uncaught runtime error keeps its raw form.</summary>
    internal static readonly bool CatchDiag =
        System.Environment.GetEnvironmentVariable("SHUMWAY_CATCH_DIAG") == "1";

    private static int TryCatch(Activation engine, Ball ball,
        out bool hadActiveFrame, bool lowMemory = false)
        => TryCatchFrom(engine, ball, 0, out hadActiveFrame, lowMemory);

    /// <summary>A ball as catch resolution plants it on the heap: from the
    /// ADR-063 image throw/1 took of it, or from its term when it has none
    /// (a runtime error, an atom, a ball an image cannot carry). Planting an
    /// image is a copy of its cells; a term is materialized node by node,
    /// which on a ball of any size was most of what a caught throw cost.</summary>
    private readonly struct Ball
    {
        private readonly TermImage? _image;
        private readonly Term? _term;

        public Ball(Term term) { _term = term; _image = null; }
        public Ball(TermImage image) { _image = image; _term = null; }

        public static Ball Of(ShumwayPrologException ex)
            => ex.Image is { } image ? new Ball(image) : new Ball(ex.Term);

        public Cell Plant(Activation engine)
            => _image is { } image ? engine.BuildImage(image)
                : Materializer.MaterializeAsCell(engine, _term!);
    }

    private static readonly int ErrorFunctorId =
        FunctorTable.Intern(AtomTable.Intern("error", permanent: true).Id, 2);
    private static readonly int ResourceErrorAtomId =
        AtomTable.Intern("resource_error", permanent: true).Id;

    /// <summary><see cref="IsResourceBall(Term)"/> on an image's cells.</summary>
    private static bool IsResourceBall(TermImage image)
    {
        var cells = image.Cells;
        if (image.Root != Tag.Str || cells[0].Data != Cell.Functor(ErrorFunctorId).Data)
            return false;
        Cell kind = cells[1];
        return kind.Tag == Tag.Str
            && FunctorTable.Lookup(cells[kind.AsHeapIndex].AsFunctorId).AtomId == ResourceErrorAtomId;
    }

    /// <summary>True for an <c>error(resource_error(...), _)</c> ball — the
    /// one shape whose catch resolution must not allocate on the exhausted
    /// heap that raised it.</summary>
    private static bool IsResourceBall(Term ball) =>
        ball is CompoundTerm { Functor: "error", Args.Length: 2 } e
        && e.Args[0] is CompoundTerm { Functor: "resource_error" };

    /// <summary>The <see cref="TryCatch"/> walk restricted to frames at or
    /// above <paramref name="minFrameIndex"/> — the nested in-engine goal
    /// driver (a wakeup, a findall body) may only resolve balls against
    /// frames opened inside itself; anything older belongs to an outer
    /// driver's scope.</summary>
    private static int TryCatchFrom(
        Activation engine, Ball ball, int minFrameIndex, out bool hadActiveFrame,
        bool lowMemory = false)
    {
        hadActiveFrame = false;
        // The catcher is matched as it was when its catch began (ISO 7.8.9):
        // the guarded goal may have bound its variables since, and such a
        // binding is undone before the ball meets the catcher. The trial
        // below runs on the machine as the throw left it, which no mismatch
        // may disturb, so when it fails those bindings are viewed undone
        // (ViewCellsAsOf) for a second trial: cheaply, since the view goes
        // on from frame to frame and is put back once.
        int viewBinding = engine.BindingTrailTop, viewExtra = engine.ExtraTrailTop;
        List<(int Index, Cell Held)>? viewed = null;
        try
        {
            for (int i = engine.CatchFrameCount - 1; i >= minFrameIndex; i--)
            {
                CatchFrame frame = engine.GetCatchFrame(i);
                if (!frame.Active) continue;
                hadActiveFrame = true;

                if (lowMemory)
                {
                    // A resource_error left the heap full: the speculative trial
                    // below would materialize the ball at the exhausted top, raise
                    // resource_error again from inside catch resolution, and the
                    // original error would escape every catch/3. The machine can
                    // only continue through a rollback anyway, so roll back to
                    // this frame first (exactly what a match commits to) and
                    // materialize in the reclaimed space — the ball is ground and
                    // the catcher slot predates the snapshot. A mismatch keeps
                    // walking outward: outer frames' snapshots are older, so each
                    // further rollback stays monotonic; if nothing matches the
                    // machine was dead regardless.
                    engine.UnwindToCatchFrame(i);
                    Cell lmBall = ball.Plant(engine);
                    if (!engine.UnifyHeapWithCell(frame.CatcherHeapIdx, lmBall))
                        continue;
                    return SetupRecoveryCall(engine, frame.RecoveryHeapIdx);
                }

                // A match on the catcher as the goal left it is a match on the
                // catcher as it was: the goal only instantiated it further.
                // The binding after the rollback is the last word either way.
                bool matched = CatcherAdmits(engine, frame, ball);
                if (!matched
                    && (frame.SnapBindingTrailTop < viewBinding || frame.SnapExtraTrailTop < viewExtra))
                {
                    viewed ??= new List<(int, Cell)>();
                    int viewedBefore = viewed.Count;
                    engine.ViewCellsAsOf(frame.SnapBindingTrailTop, frame.SnapExtraTrailTop,
                        ref viewBinding, ref viewExtra, viewed);
                    // The same trial again only if the view changed a cell.
                    if (viewed.Count > viewedBefore) matched = CatcherAdmits(engine, frame, ball);
                }
                if (!matched) continue;

                // Commit: roll back everything the guarded goal did, then bind
                // the catcher to the ball for keeps and prime the recovery call.
                // The rollback rewrites every viewed cell, so the view is over.
                viewed = null;
                engine.UnwindToCatchFrame(i);
                Cell planted = ball.Plant(engine);
                if (!engine.UnifyHeapWithCell(frame.CatcherHeapIdx, planted))
                {
                    // Only a cell the goal overwrote in place can get here. The
                    // machine is at this frame's snapshot now, older than any
                    // frame left to try.
                    viewBinding = engine.BindingTrailTop;
                    viewExtra = engine.ExtraTrailTop;
                    continue;
                }
                return SetupRecoveryCall(engine, frame.RecoveryHeapIdx);
            }
            return -1;
        }
        finally
        {
            if (viewed is not null) engine.RestoreViewedCells(viewed);
        }
    }

    // Speculatively unifies the ball with the catcher, then undoes it:
    // testing the match must not disturb the machine. That includes the
    // wakeup queue: a catcher containing attributed variables queues
    // verify_attributes wakeups during the trial, and their recorded heap
    // indices point into the trial region truncated right below; flushing
    // them later read garbage cells (clpz's all_distinct crashed on a
    // phantom functor id).
    private static bool CatcherAdmits(Activation engine, in CatchFrame frame, Ball ball)
    {
        int savedHeapTop = engine.HeapTop;
        int savedBindingTrail = engine.BindingTrailTop;
        int savedExtraTrail = engine.ExtraTrailTop;
        int savedHb = engine.Hb;
        int savedWakeups = engine.PendingWakeupCount;
        engine.SetHb(engine.HeapTop);
        Cell trialBall = ball.Plant(engine);
        bool matched = engine.UnifyHeapWithCell(frame.CatcherHeapIdx, trialBall);
        engine.UnwindTrails(savedBindingTrail, savedExtraTrail);
        engine.SetHeapTop(savedHeapTop);
        engine.SetHb(savedHb);
        engine.TruncatePendingWakeups(savedWakeups);
        return matched;
    }

    /// <summary>Decodes the recovery goal cell — a <c>'$shum_catchrec_N'(Vars)</c>
    /// helper call — into argument registers and returns its code address,
    /// so the interpreter can be re-entered to run the recovery.</summary>
    private static int SetupRecoveryCall(Activation engine, int recoveryHeapIdx)
    {
        Cell goal = engine.GetHeap(recoveryHeapIdx);
        if (goal.Tag == Tag.Ref)
            goal = engine.GetHeap(engine.Deref(goal.AsHeapIndex));

        int functorId;
        int argBase;
        int arity;
        if (goal.Tag == Tag.Atom)
        {
            functorId = FunctorTable.Intern(goal.AsAtomId, 0);
            arity = 0;
            argBase = -1;
        }
        else if (goal.Tag == Tag.Str)
        {
            int functorIdx = goal.AsHeapIndex;
            functorId = engine.GetHeap(functorIdx).AsFunctorId;
            (_, arity) = FunctorTable.Lookup(functorId);
            argBase = functorIdx + 1;
        }
        else
        {
            // ISO §8.15.3.3 — a non-callable Recovery goal
            // is type_error(callable, Recovery); an unbound one is
            // instantiation_error.
            if (goal.Tag == Tag.Ref)
                throw new Shumway.Core.PrologRuntimeException("instantiation_error")
                { Origin = Shumway.Core.ErrorOrigin.Outside };
            throw new Shumway.Core.PrologRuntimeException("type_error", "callable")
            { Origin = Shumway.Core.ErrorOrigin.Outside };
        }

        for (int i = 0; i < arity; i++)
            engine.SetRegister(i, engine.GetHeap(argBase + i));

        var addresses = engine.CurrentFunctorAddresses;
        if (addresses is not null && addresses.TryGetValue(functorId, out int address))
            return address;
        // Last chance: a '$shum_catchrec_N' compiled by a different activation's
        // assert/setup (the Logtalk suspended-outer-query shape) — materialize
        // it into this one. See TryMaterializeAssertHelper.
        int late = engine.ResolveLateHelper?.Invoke(functorId) ?? -1;
        if (late >= 0) return late;
        {
            var (helperAtomId, helperArity) = FunctorTable.Lookup(functorId);
            string helperName = AtomTable.GetById(helperAtomId)?.Name ?? "?";
            throw new InvalidOperationException(
                "catch/3 recovery helper predicate has no compiled address: "
                + $"{helperName}/{helperArity}");
        }
    }

    /// <summary>Parses and runs a query, returning the first solution if one
    /// exists or a failed <see cref="Solution"/> otherwise. Equivalent to
    /// <c>QueryAll(queryText).FirstOrDefault(failed)</c>.</summary>
    public Solution Query(string queryText)
    {
        foreach (var sol in QueryAll(queryText))
            return sol;
        return new Solution(success: false, bindings: ImmutableDictionary<string, Term>.Empty,
            engine: this);
    }

    /// <summary>As <see cref="Query(string)"/>, with <paramref name="residues"/>
    /// called ahead of the query (see <see cref="QueryAll(Term, Residues)"/>).
    /// <c>engine.Query("X #&gt; 6.", earlier.Residues)</c> goes on constraining
    /// the X an earlier answer left in 4..9.</summary>
    public Solution Query(string queryText, Residues residues)
    {
        foreach (var sol in QueryAll(queryText, residues))
            return sol;
        return new Solution(success: false, bindings: ImmutableDictionary<string, Term>.Empty,
            engine: this);
    }

    /// <summary>typed-result query: runs the query and
    /// projects the binding of <paramref name="variableName"/>
    /// through <see cref="FromTerm{T}"/> for every solution. The
    /// natural shape for a query that asks for one specific value
    /// out of each answer (the typical embedding-side
    /// "give me all the X such that p(X)" use case).
    /// <c>foreach (var x in engine.Query&lt;int&gt;("p(X).", "X")) ...</c></summary>
    public IEnumerable<T> Query<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(ConventionConverters.ConventionMembers)] T>(string queryText, string variableName)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        ArgumentNullException.ThrowIfNull(variableName);
        foreach (var sol in QueryAll(queryText))
        {
            if (!sol.Bindings.TryGetValue(variableName, out var t))
                throw new InvalidOperationException(
                    $"Query<T> asked for variable '{variableName}' but the query "
                    + $"does not bind it. Bound variables: "
                    + (sol.Bindings.Count == 0
                        ? "(none)"
                        : string.Join(", ", sol.Bindings.Keys)));
            yield return FromTerm<T>(t);
        }
    }

    /// <summary>single-variable overload: when the
    /// query has exactly one non-anonymous variable, infer the
    /// name. Useful for the common
    /// <c>engine.Query&lt;int&gt;("between(1, 5, X).")</c> idiom
    /// where naming the variable in C# is just noise.
    ///
    /// <para>Throws when the query has zero variables (a yes/no
    /// query — use <see cref="QueryAll(string)"/>) or more than
    /// one variable (the explicit-name overload disambiguates).</para></summary>
    public IEnumerable<T> Query<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(ConventionConverters.ConventionMembers)] T>(string queryText)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        // Parse once to discover the query's variable set, then defer
        // to the explicit-name overload. The Term parse here costs an
        // extra walk, but it's a one-shot setup pass — the iteration
        // dwarfs it for any non-trivial query.
        var queryParser = new Parser(
            new Lexer(queryText, _flags.CharConversionEnabled ? _flags.CharConversion : null),
            _operators, _flags);
        Term queryTerm = queryParser.ReadClauseTerm();
        var vars = new List<string>();
        var seen = new HashSet<string>();
        CollectVariables(queryTerm, vars, seen);
        if (vars.Count == 0)
            throw new InvalidOperationException(
                $"engine.Query<{typeof(T).Name}>(\"{queryText}\") has no variables — "
                + "use QueryAll(string) for boolean queries, or add the variable to "
                + "extract.");
        if (vars.Count > 1)
            throw new InvalidOperationException(
                $"engine.Query<{typeof(T).Name}>(\"{queryText}\") has multiple variables "
                + $"({string.Join(", ", vars)}); use the (queryText, variableName) "
                + "overload to disambiguate.");
        return Query<T>(queryText, vars[0]);
    }

    /// <summary>runs the query and returns the first
    /// solution's binding of <paramref name="variableName"/>
    /// projected through <see cref="FromTerm{T}"/>; <c>default</c>
    /// (a null reference / zero value) when the query fails. Drops
    /// the remaining solutions; the engine state is unaffected (the
    /// underlying iterator handles disposal).</summary>
    public T? QueryFirst<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(ConventionConverters.ConventionMembers)] T>(string queryText, string variableName)
    {
        foreach (var v in Query<T>(queryText, variableName))
            return v;
        return default;
    }

    /// <summary>single-variable overload of
    /// <see cref="QueryFirst{T}(string,string)"/>.</summary>
    public T? QueryFirst<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(ConventionConverters.ConventionMembers)] T>(string queryText)
    {
        foreach (var v in Query<T>(queryText))
            return v;
        return default;
    }

    /// <summary>Parses and runs a query, lazily yielding every solution. The
    /// engine state is preserved between yields so the iterator can drive the
    /// interpreter through backtracking on demand.</summary>
    public IEnumerable<Solution> QueryAll(string queryText)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        LastHaltExitCode = null;
        var setup = SetupQuery(queryText);
        return RunIteration(this, setup.Program, setup.VarNames, setup.VarHeapIndices,
            setup.Activation, setup.Interp);
    }

    /// <summary>Theme 2 — a cancellable lazy solution stream. Identical to
    /// <see cref="QueryAll(string)"/> but the supplied
    /// <paramref name="cancellationToken"/> aborts a long-running search: the
    /// interpreter observes the request the next time the heap GC watermark is
    /// crossed (so the common per-goal path pays nothing — a heap-bounded loop
    /// such as <c>repeat, fail</c> is not cancellable) and throws
    /// <see cref="OperationCanceledException"/> (not a Prolog ball — a
    /// surrounding <c>catch/3</c> never intercepts it). Still synchronous: it
    /// runs on the calling thread. Use <see cref="QueryAsync"/> to run off-thread.</summary>
    public IEnumerable<Solution> QueryAll(string queryText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        LastHaltExitCode = null;
        var setup = SetupQuery(queryText);
        return RunIterationCancellable(setup, cancellationToken);
    }

    /// <summary>As <see cref="QueryAll(string)"/>, with <paramref name="residues"/>
    /// called ahead of the query (see <see cref="QueryAll(Term, Residues)"/>).</summary>
    public IEnumerable<Solution> QueryAll(string queryText, Residues residues)
        => QueryAll(queryText, residues, CancellationToken.None);

    /// <summary>As <see cref="QueryAll(string, Residues)"/>, cancellable as
    /// <see cref="QueryAll(string, CancellationToken)"/> is.</summary>
    public IEnumerable<Solution> QueryAll(string queryText, Residues residues,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        ArgumentNullException.ThrowIfNull(residues);
        LastHaltExitCode = null;
        var setup = SetupQuery(queryText, residues);
        return RunIterationCancellable(setup, cancellationToken);
    }

    private IEnumerable<Solution> RunIterationCancellable(
        (Shumway.Core.ProgramView Program, List<string> VarNames, int[] VarHeapIndices,
         Activation Activation, BytecodeInterpreter Interp) setup,
        CancellationToken cancellationToken)
    {
        using var reg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static e => ((Activation)e!).RequestCancellation(), setup.Activation)
            : default;
        foreach (var sol in RunIteration(this, setup.Program, setup.VarNames,
                     setup.VarHeapIndices, setup.Activation, setup.Interp))
            yield return sol;
    }

    /// <summary>Theme 2 — an asynchronous, cancellable solution stream. Drives
    /// the (synchronous, CPU-bound) search on a thread-pool thread so the
    /// caller's thread is free between solutions, and surfaces results via
    /// <c>await foreach</c>. Cancellation works as in
    /// <see cref="QueryAll(string, CancellationToken)"/> — the engine aborts at
    /// the next heap GC watermark crossing. One query at a time per engine; pair
    /// with <see cref="EnginePool"/> for concurrency.</summary>
    public IAsyncEnumerable<Solution> QueryAsync(
        string queryText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        return QueryAsyncCore(queryText, null, cancellationToken);
    }

    /// <summary>As <see cref="QueryAsync(string, CancellationToken)"/>, with
    /// <paramref name="residues"/> called ahead of the query (see
    /// <see cref="QueryAll(Term, Residues)"/>).</summary>
    public IAsyncEnumerable<Solution> QueryAsync(
        string queryText, Residues residues, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        ArgumentNullException.ThrowIfNull(residues);
        return QueryAsyncCore(queryText, residues, cancellationToken);
    }

    private async IAsyncEnumerable<Solution> QueryAsyncCore(
        string queryText, Residues? residues,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        LastHaltExitCode = null;
        var setup = SetupQuery(queryText, residues);
        using var reg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static e => ((Activation)e!).RequestCancellation(), setup.Activation)
            : default;
        using var iter = RunIteration(this, setup.Program, setup.VarNames,
            setup.VarHeapIndices, setup.Activation, setup.Interp).GetEnumerator();
        while (true)
        {
            // Each MoveNext runs one Run/Backtrack step off the calling thread.
            // The engine is thread-agile and the steps are awaited (never
            // overlapping), so a different pool thread per step is sound.
            bool has = await Task.Run(() => iter.MoveNext(), cancellationToken).ConfigureAwait(false);
            if (!has) break;
            yield return iter.Current;
        }
    }

    private (Shumway.Core.ProgramView Program,
             List<string> VarNames,
             int[] VarHeapIndices,
             Activation Activation,
             BytecodeInterpreter Interp) SetupQuery(string queryText, Residues? posted = null)
    {
        var queryParser = new Parser(
            new Lexer(queryText, _flags.CharConversionEnabled ? _flags.CharConversion : null),
            _operators, _flags);
        Term queryTerm = queryParser.ReadClauseTerm();
        return SetupQueryFromTerm(queryTerm, posted);
    }

    /// <summary>Parses <paramref name="queryText"/> as a goal and returns
    /// the parsed AST plus the list of distinct named variables in order
    /// of first occurrence. Lets a top-level synthesise a wrapped goal
    /// (e.g. appending <c>copy_term/3</c> to extract residual
    /// constraints) over the same variables before calling
    /// <see cref="QueryAll(Term)"/>.</summary>
    public (Term Goal, IReadOnlyList<string> VarNames) ParseGoal(string queryText)
    {
        ArgumentNullException.ThrowIfNull(queryText);
        var queryParser = new Parser(
            new Lexer(queryText, _flags.CharConversionEnabled ? _flags.CharConversion : null),
            _operators, _flags);
        Term queryTerm = queryParser.ReadClauseTerm();
        var names = new List<string>();
        CollectVariables(queryTerm, names, new HashSet<string>());
        return (queryTerm, names);
    }

    /// <summary>Shared workhorse used by both the string-parsing
    /// <see cref="SetupQuery(string)"/> and the Term-level
    /// <see cref="QueryAll(Term)"/>: gathers every module's clauses through
    /// DCG / meta / module-mangle transforms, wraps the goal in a synthetic
    /// clause in the user module, compiles + links, primes X[0..n-1] with
    /// fresh heap unbounds, and hands the lot back to the caller's
    /// run/backtrack iterator.</summary>
    private (Shumway.Core.ProgramView Program,
             List<string> VarNames,
             int[] VarHeapIndices,
             Activation Activation,
             BytecodeInterpreter Interp) SetupQueryFromTerm(Term queryTerm, Residues? posted = null)
    {
        // ADR-035 — serialized against the debug session's own thread. A breakpoint can
        // arrive while the engine is idle (F9 at the prompt), and the session's idle
        // watcher applies it from its own thread — which raced this method's table
        // rebuild the moment a query started at the same instant, and a Dictionary read
        // concurrent with a write throws ConcurrentOperationsNotSupported (seen live: F9
        // followed immediately by a query). Uncontended cost is a fenced check; the
        // watcher takes the same gate in AddBreakpoint/RemoveBreakpoint/ClearBreakpoints.
        lock (_debugArmGate)
            return HostChange(() => SetupQueryFromTermUnderGate(queryTerm, posted));
    }

    private (Shumway.Core.ProgramView Program,
             List<string> VarNames,
             int[] VarHeapIndices,
             Activation Activation,
             BytecodeInterpreter Interp) SetupQueryFromTermUnderGate(Term queryTerm,
                 Residues? posted)
    {
        long profT0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try
        {
            return SetupQueryFromTermUnderGateCore(queryTerm, posted);
        }
        finally
        {
            if (LoadProfEnabled)
            {
                ProfSetupTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profT0;
                ProfSetupCalls++;
            }
        }
    }

    /// <summary>Config for query-setup activations: Tiny initial heap/stack —
    /// <see cref="HeapBufferPool.Adopt"/> (called right after construction)
    /// supplies the real buffers, recycled across activations or allocated at
    /// default size when the pool is empty. The constructor's default-size
    /// buffers were zeroed per query and immediately discarded on adoption
    /// (~600 KB of pure allocation churn per QueryAll).</summary>
    private static readonly Shumway.Core.ActivationConfig PooledActivationConfig = new()
    {
        InitialHeapSize = 16,
        InitialStackSize = 16,
    };

    /// <summary>The transformed and module-rewritten clauses of one dynamic
    /// predicate, cached per functor (<see cref="_dynamicRewriteCache"/>).
    /// Head fids include any MetaTransform helper clauses' heads.</summary>
    private (List<Clause> Clauses, List<int> HeadFids, object LocalsRef, int ModesVersion)
        RewriteDynamicPredicate(int fid, ClauseList clauses, ModuleRewrite.Context fidCtx,
            Shumway.Compiler.Modes.ModeTable modeTable)
    {
        var transformed = TransformClauses(clauses, fidCtx.ModuleName, EnableInlineIte);
        var rewritten = new List<Clause>(transformed.Count);
        foreach (var clause in transformed)
            rewritten.Add(ModuleRewrite.Rewrite(clause, fidCtx));
        var headFids = new List<int>(rewritten.Count);
        foreach (var c in rewritten)
            headFids.Add(HeadFunctorIdOf(c));
        var entry = (rewritten, headFids, (object)fidCtx.LocalFunctors, modeTable.Version);
        _dynamicRewriteCache[fid] = entry;
        _dynamicHelperContext[fid] = (headFids, (object)fidCtx.LocalFunctors, modeTable.Version);
        return entry;
    }

    /// <summary>A new derivation drops the compile of every dynamic predicate
    /// but one whose clauses are all facts of the store. Do not relax this to
    /// the rewrite entries' per-entry fingerprint: reusing a dynamic rule's
    /// compiled bytecode across a derivation bump broke clpz's propagators at
    /// runtime (constraints silently stopped firing) even though every unit
    /// gate stayed green. A fact has no body, so its code names no helper and
    /// no predicate of the derivation that ends here, and a table of facts is
    /// where the clauses are. A predicate a module gives source clauses to,
    /// before or now, is compiled from them too, and one that is no longer
    /// dynamic has a static compile to give way to.</summary>
    private void PruneDynamicCompiles(HashSet<int>? staticHeadsBefore, HashSet<int> staticHeadsNow)
    {
        List<int>? drop = null;
        foreach (int fid in _dynamicPredicateCache.Keys)
            if (!_dynStore.IsDynamic(fid) || !_dynStore.HoldsOnlyFacts(fid)
                || staticHeadsNow.Contains(fid) || staticHeadsBefore?.Contains(fid) == true)
                (drop ??= new()).Add(fid);
        if (drop is not null)
            foreach (int fid in drop) UncacheDynamicCompile(fid);
    }

    /// <summary>Leaves the product's compile of each predicate a dynamic
    /// mutation left stale (<see cref="_productStaleDynamicFids"/>) as it is.
    /// Nothing reads it before the next full build: the persistent buffer
    /// holds the mutation (ADR-015), a relink of that buffer comes with a
    /// full build (<see cref="InvalidatePersistent"/> advances the derivation
    /// generation), and a snapshot has the predicate rewritten when it asks
    /// (<see cref="BuildDynamicSnapshot"/>). Compiling it here cost the
    /// predicate's size per query after a mutation, and built the term of
    /// every fact kept as an image (ADR-063). Only for a predicate the
    /// product already holds, with no source clauses in a module, or one a
    /// goal made or declared in the buffer this setup keeps
    /// (<see cref="_liveDeclaredDynamics"/>). A rule asserted with helpers
    /// took a new product then (LinkRuntimeAssertHelpers), and a snapshot
    /// whose rewrite needs helpers waits for the next build
    /// (<see cref="RewriteDeferredDynamicPredicate"/>). False leaves the
    /// setup to a full build.</summary>
    private bool DeferStaleDynamicPredicates(CompiledProgramProduct product)
    {
        foreach (int fid in _productStaleDynamicFids)
        {
            // Declared by an attach and kept in the buffer: not in the product
            // yet, whatever its clauses are.
            if (_liveDeclaredDynamics.Contains(fid)) continue;
            string? why =
                _staticRewriteHeadFids?.Contains(fid) == true ? "source clauses in a module"
                : !_dynStore.IsDynamic(fid) ? "not dynamic"
                : !product.DynamicFunctors.Contains(fid) ? "not in the product"
                : null;
            if (why is null) continue;
            if (LoadProfEnabled) ProfProductDrop(why + ": " + FunctorDisplayName(fid));
            return false;
        }
        _productStaleDynamicFids.Clear();
        product.DynamicPredsDeferred = true;
        return true;
    }

    /// <summary>The rewrite of a predicate the setup left as it was
    /// (<see cref="DeferStaleDynamicPredicates"/>), for the snapshot that asks
    /// for it: under the user context, as the full build does it. False for
    /// an empty predicate, which has no snapshot, and for one whose snapshot
    /// waits for the next build.</summary>
    private bool RewriteDeferredDynamicPredicate(int fid)
    {
        if (!_dynStore.TryGetClauses(fid, out var clauses) || clauses.Count == 0) return false;
        if (_snapshotWaitsForBuild.Contains(fid)) return false;
        // A rule of a legacy module's seed is rewritten under that module's
        // locals, which only a full build has.
        if (_dynamicSeedModule.ContainsKey(fid) && OwnedDynamicContextFor(fid) is null
            && !_dynStore.HoldsOnlyFacts(fid))
        {
            _snapshotWaitsForBuild.Add(fid);
            return false;
        }
        var ctx = OwnedDynamicContextFor(fid) ?? new ModuleRewrite.Context(
            DefaultModuleName, CurrentLocalsOf(DefaultModuleName),
            _dynStore.Functors, ImportsOf(DefaultModuleName))
            { BareCalls = _userBareCalls, ImplicitDynamics = _dynStore.ImplicitOnly };
        var entry = RewriteDynamicPredicate(fid, clauses, ctx, Modes);
        // The helpers its rewrite made are linked by a full build, and the
        // snapshot would call them.
        foreach (int head in entry.HeadFids)
            if (head != fid)
            {
                _snapshotWaitsForBuild.Add(fid);
                return false;
            }
        _snapshotStaleFids.Remove(fid);
        DeferredDynamicRewrites++;
        return true;
    }

    /// <summary>Predicates left for the next build whose snapshot waits for it
    /// (<see cref="RewriteDeferredDynamicPredicate"/>): asked again after a
    /// change of their clauses or that build.</summary>
    internal readonly HashSet<int> _snapshotWaitsForBuild = new();

    /// <summary>Rewrites done for a snapshot of a predicate the setup left as
    /// it was (<see cref="RewriteDeferredDynamicPredicate"/>).</summary>
    internal long DeferredDynamicRewrites;

    private (Shumway.Core.ProgramView Program, List<string> VarNames, int[] VarHeapIndices,
             Shumway.Core.Activation Engine,
             BytecodeInterpreter Interp) SetupQueryFromTermUnderGateCore(Term queryTerm,
                 Residues? posted)
    {
        long profPl0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        SettleDeferredLoads();
        // auto-compaction, at query setup (the safe point: no in-flight
        // choice point holds an address into the buffer). Every CompactWatermark
        // mutations the buffer's growth is checked: it is laid out again once it
        // has grown to twice its length at the last link, so each link pays for
        // the growth that caused it, and a churn the layouts recycle never pays
        // one. Compacting every so many mutations instead laid the whole
        // program out again at every query of a program that mutates a lot.
        //
        // ADR-035 D5 — except during a debug evaluation (an Immediate-window goal, a
        // breakpoint condition): that nested query's setup is not a safe point — the outer
        // query is suspended mid-flight and everything it holds points into the current
        // buffers. Compaction is paused, not skipped: the counter keeps accumulating and
        // the next real query's setup does the deferred work.
        if (LoadProfEnabled)
        {
            long free = DynChains.FreeChunks.FreeBytes;
            ProfProductDrop("setup " + ProfSetupCalls + " buffer: length " + _persistentLength
                + " link " + _persistentLengthAtLink + " free " + free + " mutations " + _persistentMutationsSinceCompact);
        }
        if (_debugEvalDepth == 0 && _persistentMutationsSinceCompact >= CompactWatermark)
        {
            _persistentMutationsSinceCompact = 0;
            if (_persistentLengthAtLink > 0 && _persistentLength >= 2 * _persistentLengthAtLink)
                CompactDynamicCodeBuffer();
        }
        // A queued jit_compile(off) returns the promoted predicates to their
        // bytecode. Here for the same reason as the compaction above: nothing
        // in flight holds a position inside the code being dropped. A debug
        // evaluation is not such a point -- the outer query is suspended
        // mid-flight -- so it waits for the next real query, exactly as the
        // compaction does.
        if (_debugEvalDepth == 0) IlPromotion.ApplyPendingJitChange();
        // A change of tier asked for the static region to be linked again
        // (InvalidateLayout). Here and not when it asked: until this setup the
        // tiers read the link they are installed against.
        if (_staticRelinkPending)
        {
            _staticRelinkPending = false;
            _staticLink = null;
            _skipCompileMergedCache = null;
        }
        // Retract leaves tombstones so no clause position moves mid-query;
        // readers compact the slot they touch and the proportional trigger
        // bounds the rest. Here nothing holds a position, and the slots with
        // a fair share of tombstones are closed up; not every slot that has
        // one, which is a pass over a large predicate for each query.
        if (_debugEvalDepth == 0) CompactClauseSlots();
        // The dynamic predicates a goal made in this buffer join the layout;
        // those that cannot take a new product.
        if (_debugEvalDepth == 0) AdoptGoalTrampolines();

        // live-linked-consult forward-reference sites now live on
        // the per-buffer chain table, so they follow their buffer's lifetime
        // automatically (a rebuilt buffer starts a fresh table).

        var varNames = new List<string>();
        var seen = new HashSet<string>();
        CollectVariables(queryTerm, varNames, seen);
        Term goalTerm = posted is { IsEmpty: false }
            ? PrependResidues(posted, queryTerm, varNames, seen)
            : queryTerm;

        // The goal is the clause's last call. The answer's residual goals are
        // not a goal of the clause (ProjectResidues): one after the user's
        // keeps the query's frame from last-call optimisation.
        const string queryFunctor = "__query__";
        Term head;
        if (varNames.Count == 0)
            head = new AtomTerm(queryFunctor);
        else
        {
            var headArgs = new Term[varNames.Count];
            for (int i = 0; i < varNames.Count; i++) headArgs[i] = new VarTerm(varNames[i]);
            head = new CompoundTerm(queryFunctor, headArgs);
        }
        Term clauseTerm = new CompoundTerm(":-", new[] { head, goalTerm });
        var syntheticClause = new Clause(ClauseKind.Rule, clauseTerm, queryTerm.Position);

        // What the user typed, kept for the call stack's query frame (see AddFrame). Only
        // under a debug session: this renders a term, and nobody else is looking. A host that
        // wrapped the goal says so with QueryLabel — rendering its wrapper back would name
        // the frame after machinery the user never wrote.
        string? queryText = DebugSession is null
            ? null
            : QueryLabel ?? AstTermRenderer.Render(queryTerm, 999, _operators);

        // the Phase-19+ implicit_dynamic pre-scan is no
        // longer applied to the query body. Pre-declaring an
        // assertz-target made it observable as an empty dynamic
        // predicate from the query's start, so a goal sequenced before
        // the assertz in the same query (`catch(call(zzz(1)), _, true),
        // assertz(zzz(1))`) saw it fail instead of raising
        // existence_error — diverging from ISO/SWI and from the same
        // goal without the later assertz. The REPL pattern the pre-scan
        // existed for (`?- assertz(pepe), call(pepe).`) is covered by
        // the runtime path: assertz auto-promotes and
        // materialises a trampoline mid-query; a direct call site's
        // unresolved sentinel re-resolves through
        // ResolveTargetMaybeAutoPromoted and a meta-call probes the
        // live CurrentFunctorAddresses.

        // Validate public uniqueness across modules. The check raises before
        // any compilation so the error message points squarely at the user's
        // module declarations rather than at the bytecode that wouldn't link.
        long profUq0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (LoadProfEnabled) ProfPrologTicks += profUq0 - profPl0;
        ValidatePublicUniqueness();
        if (LoadProfEnabled) ProfUniqTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profUq0;

        long profPc0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        // Pre-compute the fail-stub address — it sits at the end of the
        // launcher prefix, at offset Call(9) + Halt(1) = 10. Both compiles
        // below (program product and query overlay) need it so dynamic
        // predicates emit their last-clause chain instruction with the
        // absolute target.
        int failStubAddr =
            OpcodeTable.Get(Opcode.Call).Size + OpcodeTable.Get(Opcode.Halt).Size;

        // ---- compiled program product ----
        // Everything below up to (and including) the region partition is a
        // pure function of the program (static + dynamic clauses), not of the
        // query: compile it once and reuse it until the program changes. The
        // per-query work is then only the synthetic __query__ clause — the
        // "small bootstrap" — instead of an O(program) re-walk per query.
        var product = _programProduct;
        if (product is not null
            && (product.DerivationGen != _derivationGen
                || product.ProgramStamp != _programStamp
                || !ReferenceEquals(product.StaticLinkRef, _staticLink)
                || product.EmitDebugInfo != _flags.EmitDebugInfo
                || product.DebugCodegen != _flags.DebugCodegen))
        {
            if (LoadProfEnabled)
                ProfProductDrop(product.DerivationGen != _derivationGen ? "derivation"
                    : product.ProgramStamp != _programStamp ? "stamp"
                    : !ReferenceEquals(product.StaticLinkRef, _staticLink) ? "static link" : "debug flags");
            product = null;
        }
        // Dynamic mutations alone: their predicates' compiles wait in the
        // product for the next full build, or the product is built again.
        if (product is not null && _productStaleDynamicFids.Count > 0
            && !DeferStaleDynamicPredicates(product))
            product = null;
        if (product is null)
        {
        _productStaleDynamicFids.Clear();
        if (LoadProfEnabled) ProfProductBuilds++;
        long profPb0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        // Apply DCG → clause and meta-call (\+ / not) transforms per module,
        // then mangle local functors so each module ends up with its own
        // private namespace. The synthetic query clause is transformed and
        // rewritten under the user module's context but kept out of that
        // module's local set — its head functor stays bare so the launcher
        // can call it by name.
        List<Clause> allRewritten;
        HashSet<int>? userLocalsCache;
        // every module's locals set, for the per-fid dynamic-
        // clause rewrite below (a dynamic clause attributed to module M
        // rewrites under M's context, not user's).
        Dictionary<string, HashSet<int>>? moduleLocalsCache;
        // head functor ids of every clause in allRewritten
        // (static + dynamic program). Maintained alongside the clause
        // list so the stub emission and the cacheableFunctors snapshot
        // below stop re-interning every clause head per query.
        HashSet<int> rewrittenHeadFids;

        // mode specialization. Built once per query setup; the
        // transform appends an implicit cut to every clause of a
        // predicate whose declared modes are all deterministic. Applied
        // after DCG / meta / phrase expansion so it conjoins onto the
        // final plain-rule body.
        var modeTable = Modes;

        // Whether any module's transform actually re-ran this build (vs every
        // module reusing its cached rewrite). Keys the elision-replay cache:
        // unchanged static content + unchanged fid sets ⇒ unchanged decisions.
        bool staticContentChanged = false;
        if (_staticRewriteGen == _derivationGen && _staticRewriteClauses is not null)
        {
            // the static program hasn't changed since the
            // last setup: reuse the transformed + rewritten clause list.
            // Copy it, because stubs and the synthetic query clause are
            // appended below; the Clause objects themselves are immutable
            // ASTs and safe to share across queries.
            allRewritten = new List<Clause>(_staticRewriteClauses);
            userLocalsCache = _staticRewriteUserLocals;
            moduleLocalsCache = _staticRewriteModuleLocals;
            rewrittenHeadFids = new HashSet<int>(_staticRewriteHeadFids!);
        }
        else
        {
            // the derivation is being regenerated: a clause whose transform
            // TransformClauses does not hand back from its memo (changed,
            // under new modes, under debug codegen) takes fresh MetaTransform
            // helper names ('$shum_disj_N', '$shum_catchgoal_N', ...) from the engine's
            // NextMetaHelperId counter. Any compiled artifact from the previous
            // derivation still calls the old helper ids — helpers that no
            // longer exist in the new clause set, so the link bakes an
            // undefined sentinel and the call raises existence_error
            // ('$shum_disj_N'/K — the long-standing Logtalk '$shum_disj_95' gap; hit
            // reliably by lgtunit's runtime send-cache asserta, which bumps
            // the derivation between queries). Nothing compiled may outlive
            // the derivation that produced its call sites — but that is a
            // per-module property, not a whole-program one: a module whose
            // transform is reused verbatim below keeps its helper clauses in
            // allRewritten, so its compiled predicates stay linkable. Only a
            // module that actually regenerates mints fresh helper ids, and
            // only its compiled predicates are dropped (DropStaticCompiledFids
            // in the loop below — the targeted version of the old blanket
            // _staticPredicateCache.Clear()).
            //  * the linked static region (_staticLink) is still dropped — a
            //    dynamic clause recompiled under the new derivation calls new
            //    '$shum_disj_N' helpers, and those helper predicates are static:
            //    they only reach the code space through a fresh static link.
            // The dynamic compiled cache is pruned below, once the modules'
            // head functors are known (PruneDynamicCompiles).
            var staticHeadsBefore = _staticRewriteHeadFids;
            _skipCompileMergedCache = null;
            _staticLink = null;
            // The buffer goes with the static link: a load the host adopted
            // left the dynamic link in place (ADR-015, clause selection amendment).
            _dynamicLink = null;
            // The IL tier's promoted delegates are deliberately not evicted
            // here: a delegate compiled under the previous derivation calls
            // that derivation's '$shum_disj_N' helper ids, and those stay
            // resolvable forever through the late-helper registry
            // (RegisterLateHelpers + TryMaterializeAssertHelper) — while a
            // blanket eviction would unwire delegates whose resume markers
            // are live in suspended frames ("no IL delegate is bound").
            allRewritten = new List<Clause>();
            userLocalsCache = null;
            moduleLocalsCache = new Dictionary<string, HashSet<int>>();
            foreach (var (name, manifest) in _modules)
            {
                // ADR-035 — the meta-wrapper unfold (below) erases the call to a
                // user control wrapper (ifthenelse/3, ifthen/2), inlining its body as
                // raw ->/;/\+ at the CALLER's position. Under a debug session that is
                // doubly wrong: the wrapper's own clauses take no stop site (nothing
                // ever calls them), so a breakpoint in ifthenelse/3 never binds; and
                // the caller sprouts anonymous control-construct frames (";/2", ",")
                // at its own line instead of a clean step-into. So for a debuggable
                // module we keep the wrapper as a real predicate. Opaque modules
                // (prelude, :- disable_debug) run without stop sites anyway, so they
                // still get the optimization.
                bool opaqueModule = _nonDebuggableModules.Contains(name);
                int bundleLocalsCount =
                    _precompiledModuleLocals.TryGetValue(name, out var bundleLocals)
                        ? bundleLocals.Count : 0;
                // Per-module reuse: an unchanged manifest keeps its previous
                // transform verbatim (see ModuleTransformEntry).
                if (_moduleTransformCache.TryGetValue(name, out var mte)
                    && ReferenceEquals(mte.ClausesRef, manifest.Clauses)
                    && ClauseSnapshotMatches(mte.ClauseSnapshot, manifest.Clauses)
                    && mte.PublicCount == manifest.PublicFunctors.Count
                    && mte.ImportCount == manifest.Imports.Count
                    && mte.ExportCount == manifest.ExportFunctors.Count
                    && mte.ModesVersion == modeTable.Version
                    && mte.Opaque == opaqueModule
                    && mte.DebugCodegen == _flags.DebugCodegen
                    && mte.InlineIte == EnableInlineIte
                    && mte.BundleLocalsCount == bundleLocalsCount
                    && QualifiedResolutionsStillValid(mte.QualifiedResolutions)
                    && MetaArgLookupsStillValid(mte.MetaArgLookups)
                    && GlobalLookupsStillValid(mte.GlobalLookups)
                    && UserImportLookupsStillValid(mte.UserImportLookups))
                {
                    allRewritten.AddRange(mte.Rewritten);
                    if (name == DefaultModuleName) userLocalsCache = mte.Locals;
                    moduleLocalsCache[name] = mte.Locals;
                    NoteSetupLocals(name, manifest, mte.Locals);
                    continue;
                }
                // This module regenerates: its previous compiled predicates
                // reference helper ids that are about to be re-minted.
                staticContentChanged = true;
                if (LoadProfEnabled)
                    Console.Error.WriteLine(
                        $"[PROF-REGEN] build={ProfProductBuilds} module={name} clauses={manifest.Clauses.Count}"
                        + (mte is null ? " (first)" : $" (was {mte.ClauseSnapshot.Length})"));
                if (mte is not null) DropStaticCompiledFids(mte.HeadFids);
                // module-local meta-wrapper unfold (ifthen/2-style user
                // control wrappers called with statically-known goals become inline
                // if-then-else, eliminating the goal-term build + wrapper frame +
                // runtime meta-dispatch). Runs before the pipeline so MetaTransform
                // lowers the inserted control constructs. manifest.Clauses is the
                // static clause set (dynamic-head clauses were routed to
                // _dynamicClauses). A load that changes a wrapper relinks the
                // callers this records as having copied it in.
                var unfolded = (_flags.DebugCodegen && !opaqueModule)
                    ? manifest.Clauses
                    : UnfoldWrappers(name, manifest.Clauses);
                var usedTransforms = new HashSet<string>();
                var transformed = TransformClauses(unfolded, name, EnableInlineIte, usedTransforms);
                PruneRuleTransforms(name, usedTransforms);

                var locals = ComputeLocalFunctors(transformed, manifest.PublicFunctors);
                // fold in the bare local fids contributed by a
                // bundled (precompiled) version of this module — those
                // predicates aren't in manifest.Clauses, so the line above
                // can't see them.
                if (bundleLocals is not null)
                    locals.UnionWith(bundleLocals);
                if (name == DefaultModuleName) userLocalsCache = locals;
                moduleLocalsCache[name] = locals;
                NoteSetupLocals(name, manifest, locals);

                var ctx = NewRewriteContext(name, locals, manifest.Imports,
                    manifest.OwnsDynamics, qualifiedResolver: true,
                    scopesOperators: manifest.IsExportQualified);
                // ADR-035 — a library's helpers are library code too. MetaTransform
                // lowers control constructs into generated predicates ('$call_conj' and
                // friends), which are not in manifest.Clauses and so cannot be marked at
                // consult time — but they are right here, in `transformed`, and they
                // carry the library's source positions. Left debuggable they would take
                // stop sites at the library's line numbers and attribute them to the
                // user's file. Compiling a module is what makes its predicates; if the
                // module is not debuggable, neither is anything it made.
                var moduleRewritten = new List<Clause>(transformed.Count);
                var moduleHeadFids = new HashSet<int>();
                foreach (var clause in transformed)
                {
                    var rewritten = ModuleRewrite.Rewrite(clause, ctx);
                    allRewritten.Add(rewritten);
                    moduleRewritten.Add(rewritten);
                    moduleHeadFids.Add(HeadFunctorIdOf(rewritten));
                    if (opaqueModule && TryReadClauseHead(rewritten, out var spec))
                        _nonDebuggableFunctors.Add(FunctorTable.Intern(
                            AtomTable.Intern(spec.Name, permanent: true).Id, spec.Arity));
                }
                // The freshly-minted head fids may also carry stale compiled
                // entries (a previous shape of this module under an old name
                // split, or a fid migrating between modules).
                DropStaticCompiledFids(moduleHeadFids);
                _moduleTransformCache[name] = new ModuleTransformEntry
                {
                    ClausesRef = manifest.Clauses,
                    ClauseSnapshot = manifest.Clauses.ToArray(),
                    PublicCount = manifest.PublicFunctors.Count,
                    ImportCount = manifest.Imports.Count,
                    ExportCount = manifest.ExportFunctors.Count,
                    ModesVersion = modeTable.Version,
                    Opaque = opaqueModule,
                    DebugCodegen = _flags.DebugCodegen,
                    InlineIte = EnableInlineIte,
                    BundleLocalsCount = bundleLocalsCount,
                    QualifiedResolutions = ctx.QualifiedResolutions,
                    MetaArgLookups = ctx.MetaArgLookups,
                    GlobalLookups = ctx.GlobalLookups,
                    UserImportLookups = ctx.UserImportLookups,
                    Rewritten = moduleRewritten,
                    Locals = locals,
                    HeadFids = moduleHeadFids,
                };
            }
            // Modules that vanished (reconsult trim, abolish of a whole file)
            // leave stale compiled entries behind — drop them with their cache
            // rows.
            if (_moduleTransformCache.Count > _modules.Count)
            {
                List<string>? dead = null;
                foreach (var key in _moduleTransformCache.Keys)
                    if (!_modules.ContainsKey(key)) (dead ??= new()).Add(key);
                if (dead is not null)
                    foreach (var key in dead)
                    {
                        staticContentChanged = true;
                        DropStaticCompiledFids(_moduleTransformCache[key].HeadFids);
                        _moduleTransformCache.Remove(key);
                    }
            }
            rewrittenHeadFids = new HashSet<int>();
            foreach (var c in allRewritten)
                rewrittenHeadFids.Add(HeadFunctorIdOf(c));
            // snapshot for the next setup (the transform chain
            // is a pure function of the consulted program; every input
            // mutation bumps _derivationGen).
            _staticRewriteClauses = new List<Clause>(allRewritten);
            _staticRewriteUserLocals = userLocalsCache;
            _staticRewriteModuleLocals = moduleLocalsCache;
            _staticRewriteHeadFids = new HashSet<int>(rewrittenHeadFids);
#if DEBUG
            // A predicate has its clauses in a module or in the store, not in
            // both: the chain of one that had both would pair its entries
            // with the wrong clauses (the consult moves them, and an assert
            // to a predicate of single-sided rules is refused).
            foreach (var (key, stored) in _dynStore.Slots)
                if (stored.Count > 0 && rewrittenHeadFids.Contains(key))
                    throw new InvalidOperationException("a predicate with clauses in a module and in the store: "
                        + AtomTable.GetById(FunctorTable.Lookup(key).AtomId)?.Name + "/" + FunctorTable.Lookup(key).Arity);
#endif
            _staticRewriteGen = _derivationGen;
            PruneDynamicCompiles(staticHeadsBefore, rewrittenHeadFids);
        }

        // Dynamic clauses asserted at runtime (or declared
        // `:- dynamic foo/N.` in source, then routed into
        // _dynamicClauses at consult). The dynamic predicate itself
        // sits in the flat global namespace (no module prefix on its
        // head), but a CALL inside the dynamic clause's body to a
        // user-module-local predicate (e.g. `helper/0` from
        // `main :- helper.` when `main` is dynamic and `helper` is a
        // plain user-module clause) needs the same mangling the rest
        // of the user module is getting — otherwise the call site
        // stays bare while the target was mangled to `user$helper/0`
        // and dispatch fails with existence_error.
        //
        // Pass the user-module locals into the rewrite so body calls
        // resolve through them. The user module is the right default:
        // source-declared dynamic clauses from modules without a
        // `:- module/1` directive land in user, and runtime-asserted
        // clauses have no inherent module so user is the conventional
        // home. Multi-module hosts with per-module dynamic-clause
        // namespacing are a more invasive change parked for later.
        // From here the rewrite caches describe the database as it is, so a
        // snapshot may be taken from them again (ADR-023, ADR-054).
        _snapshotStaleFids.Clear();
        if (_dynStore.ClauseFunctorCount > 0)
        {
            // per-functor transform cache. A functor's entry
            // is dropped by InvalidateDynamicCache when its clause list
            // mutates; validity against the rewrite-context inputs is
            // per entry (the locals-set instance it was built under +
            // the mode-table version) — the per-module transform cache
            // hands back the same locals HashSet while a module is
            // unchanged, so reference equality is exact. So a query after
            // N asserts re-transforms only the asserted functors, and a
            // derivation bump re-transforms only entries whose module's
            // locals actually changed.
            // A module's import table changes only with its manifest, which
            // re-transforms the module and hands out a new locals set, so the
            // LocalsRef check below covers the imports too.
            var userLocals = userLocalsCache ?? EmptyLocalsSentinel;
            var dynCtx = new ModuleRewrite.Context(
                DefaultModuleName, userLocals, _dynStore.Functors, ImportsOf(DefaultModuleName))
                { BareCalls = _userBareCalls, ImplicitDynamics = _dynStore.ImplicitOnly };
            // per-module contexts for dynamic predicates whose
            // clauses came from a named module (bundle seeds / source-
            // carrying entries). Built lazily; everything unattributed
            // keeps the user context above.
            Dictionary<string, ModuleRewrite.Context>? namedDynCtx = null;
            foreach (var (fid, clauses) in _dynStore.Slots)
            {
                if (clauses.Count == 0) continue;
                var fidCtx = dynCtx;
                // A modern module's predicate compiles in the module's own
                // context (ADR-038, amendment); a legacy module's source
                // clauses in their seed module's; the rest in user's.
                if (OwnedDynamicContextFor(fid) is { } owned)
                    fidCtx = owned;
                else if (_dynamicSeedModule.TryGetValue(fid, out var seedModule))
                {
                    namedDynCtx ??= new Dictionary<string, ModuleRewrite.Context>();
                    if (!namedDynCtx.TryGetValue(seedModule, out fidCtx))
                    {
                        HashSet<int>? seedLocals = null;
                        moduleLocalsCache?.TryGetValue(seedModule, out seedLocals);
                        fidCtx = new ModuleRewrite.Context(
                            seedModule,
                            seedLocals ?? EmptyLocalsSentinel,
                            _dynStore.Functors,
                            ImportsOf(seedModule))
                        {
                            UserImports = SeesUserImports(seedModule) ? UserImportTable() : null,
                            ImplicitDynamics = _dynStore.ImplicitOnly,
                            MetaArgSpec = MetaArgSpec,
                            ScopesOperators = IsExportQualifiedModule(seedModule),
                        };
                        namedDynCtx[seedModule] = fidCtx;
                    }
                }
                bool cached = _dynamicRewriteCache.TryGetValue(fid, out var entry);
                // A predicate of facts under another locals set: its rewrite
                // is the same when its head's name is, which one clause tells.
                if (cached && entry.ModesVersion == modeTable.Version
                    && !ReferenceEquals(entry.LocalsRef, fidCtx.LocalFunctors)
                    && entry.HeadFids.Count == clauses.Count
                    && _dynStore.HoldsOnlyFacts(fid)
                    && HeadFunctorIdOf(ModuleRewrite.Rewrite(clauses[0], fidCtx)) == entry.HeadFids[0])
                {
                    entry = (entry.Clauses, entry.HeadFids, fidCtx.LocalFunctors, entry.ModesVersion);
                    _dynamicRewriteCache[fid] = entry;
                    _dynamicHelperContext[fid] = (entry.HeadFids, fidCtx.LocalFunctors, entry.ModesVersion);
                }
                if (!cached
                    || !ReferenceEquals(entry.LocalsRef, fidCtx.LocalFunctors)
                    || entry.ModesVersion != modeTable.Version)
                {
                    if (entry.Clauses is not null)
                    {
                        // Stale context: the compiled entry goes with it.
                        DropDynamicPredicateCacheEntry(fid);
                    }
                    // And the compiles of the rules' helpers, when the
                    // context changed since they were compiled. A helper keeps
                    // its name across derivations (TransformClauses memo), but
                    // its body is rewritten against each derivation's context:
                    // a callee undefined at the last one is a module's own
                    // predicate now, and the old compile still called the
                    // bare name. Recorded apart from the entry, which a
                    // mutation drops before this comparison can be made.
                    if (_dynamicHelperContext.TryGetValue(fid, out var helpersUnder)
                        && (!ReferenceEquals(helpersUnder.LocalsRef, fidCtx.LocalFunctors)
                            || helpersUnder.ModesVersion != modeTable.Version))
                        DropStaleDynamicHelpers(helpersUnder.HeadFids, fid);
                    entry = RewriteDynamicPredicate(fid, clauses, fidCtx, modeTable);
                }
                allRewritten.AddRange(entry.Clauses);
                foreach (int f in entry.HeadFids)
                    rewrittenHeadFids.Add(f);
            }
        }

        // Stub clauses for declared-but-empty dynamic functors. Without
        // these, calls to a dynamic predicate that's been declared but
        // never assertz'd would fail at link time with an unresolved-call
        // error. The stub always fails — its purpose is just to give the
        // predicate a valid bytecode home. the precomputed
        // head-fid set replaces the per-query re-intern of every clause
        // head; stub fids are added to it as they're emitted.
        EmitEmptyDynamicStubs(allRewritten, queryTerm.Position, rewrittenHeadFids);

        // Snapshot the functor ids of every clause that exists *before*
        // the synthetic query clause is added — the static + dynamic
        // program. Only these are eligible for the static cache:
        // the __query__ clause, and any auxiliary predicate a transform
        // or the compiler derives from a query's control constructs, are
        // query-specific — caching them would let one query's goal leak
        // into the next. (rewrittenHeadFids is exactly the
        // head fids of allRewritten at this point, stubs included.)
        var cacheableFunctors = rewrittenHeadFids;

        // Skip-compile cache. Two contributors live here:
        //   - Bundle skip-compile: populated by LoadBundle from
        //     a bundle's compiled bytecode blob.
        //   - Dynamic predicate cache: populated lazily by the
        //     query-setup path itself; invalidated on every assertz /
        //     asserta / retract / abolish that touches the functor.
        // ModuleCompiler reuses any cached predicate whose bytecode doesn't
        // reference per-module literal pools.
        // the three-way merge is maintained incrementally
        // across queries instead of being re-copied per query: built here
        // on demand, nulled wherever _staticPredicateCache is cleared,
        // kept in step with every dynamic-cache add / remove
        // (DropDynamicPredicateCacheEntry) and with the two populate
        // loops below. Merge precedence unchanged: bundle precompiled
        //, static, then dynamic —
        // dynamic last so a predicate that turned dynamic wins over a
        // stale static entry (a consult clears the static cache anyway).
        long profPb1 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (LoadProfEnabled) ProfPbRewriteTicks += profPb1 - profPb0;
        var mergedSkip = _skipCompileMergedCache;
        if (mergedSkip is null)
        {
            mergedSkip = new Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>(
                _precompiledClauseCache);
            foreach (var (fid, pred) in _staticPredicateCache)
                mergedSkip[fid] = pred;
            foreach (var (fid, pred) in _dynamicPredicateCache)
                mergedSkip[fid] = pred;
            _skipCompileMergedCache = mergedSkip;
        }
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? skipCompileCache =
            mergedSkip.Count == 0 ? null : mergedSkip;
        // Pre-compute the fail-stub address — it sits at the end of the
        // launcher prefix, at offset Call(9) + Halt(1) = 10. We need it
        // available to the compiler so dynamic predicates emit their
        // last-clause chain instruction with the absolute target.
        // ADR-030 cut elision, hoisted out of ModuleCompiler for this call site
        // (ElideRedundantCuts: false below). Elision is a WHOLE-program
        // analysis, so a module reused verbatim by the per-module transform
        // cache can still change its elision outcome when a different module's
        // regeneration flips a callee's det-ness — and its skip-cached compiled
        // predicate would silently keep the old decision (an un-elided cut is
        // harmless; a stale elided cut re-exposes choice points). Running the
        // elision here lets us diff the elided-fid set against the previous
        // build's and drop exactly the flipped predicates from the skip cache.
        long profPe0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (_flags.ElideRedundantCuts)
        {
            // Replay fast path: the elision decisions are a pure function of
            // the eligible (static) clause content, the defined-indicator set
            // and the per-indicator eligibility — a dynamic clause's body is
            // never analyzed (ineligible predicates never enter the det set).
            // When no module re-transformed and both fid sets match the
            // previous build's, replay the cached substitution map (original
            // clause → its elided form; same objects each build) instead of
            // re-running the whole-program fixpoint.
            var dynFidsNow = new HashSet<int>();
            foreach (int f in rewrittenHeadFids)
                if (_dynStore.Functors.Contains(f)) dynFidsNow.Add(f);
            if (!staticContentChanged
                && _elideSubstitutions is { } subst
                && _elideKeyHeadFids!.SetEquals(rewrittenHeadFids)
                && _elideKeyDynFids!.SetEquals(dynFidsNow))
            {
                if (subst.Count > 0)
                {
                    var replayed = new List<Clause>(allRewritten.Count);
                    foreach (var c in allRewritten)
                        replayed.Add(subst.TryGetValue(c, out var e) ? e : c);
                    allRewritten = replayed;
                }
                // decisions unchanged ⇒ elided set unchanged ⇒ no flip drops.
            }
            else
            {
                var preElide = allRewritten;
                allRewritten = Shumway.Compiler.Wam.DeterminismAnalysis
                    .EliminateRedundantTrailingCuts(
                        preElide, c => !_dynStore.Functors.Contains(HeadFunctorIdOf(c)));
                var elidedNow = new HashSet<int>();
                var substNew = new Dictionary<Clause, Clause>();
                for (int i = 0; i < allRewritten.Count; i++)
                    if (!ReferenceEquals(allRewritten[i], preElide[i]))
                    {
                        elidedNow.Add(HeadFunctorIdOf(allRewritten[i]));
                        substNew[preElide[i]] = allRewritten[i];
                    }
                if (_lastElidedStaticFids is { } prevElided)
                {
                    List<int>? flipped = null;
                    foreach (int fid in elidedNow)
                        if (!prevElided.Contains(fid)) (flipped ??= new()).Add(fid);
                    foreach (int fid in prevElided)
                        if (!elidedNow.Contains(fid)) (flipped ??= new()).Add(fid);
                    if (flipped is not null)
                    {
                        if (LoadProfEnabled)
                            Console.Error.WriteLine(
                                $"[PROF-DROP] elide-flip: {flipped.Count} fids"
                                + $" (e.g. {DescribeFid(flipped[0])})");
                        DropStaticCompiledFids(flipped);
                    }
                }
                _lastElidedStaticFids = elidedNow;
                _elideSubstitutions = substNew;
                _elideKeyHeadFids = new HashSet<int>(rewrittenHeadFids);
                _elideKeyDynFids = dynFidsNow;
            }
        }
        long profPe1 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (LoadProfEnabled) ProfPbElideTicks += profPe1 - profPe0;
        long profPbC0 = Shumway.Compiler.Wam.ModuleCompiler.ProfCompiledPreds;
        var module = new ModuleCompiler
        {
            EmitDebugInfo = _flags.EmitDebugInfo,
            DebugCodegen = _flags.DebugCodegen,               // ADR-035
            DebugFileId = _debugFileId,                      // ADR-035
            NonDebuggableFunctors = _nonDebuggableFunctors,  // ADR-035
            ElideRedundantCuts = false,   // ADR-030 — pre-elided above
            ArityArithmeticOf = ArityArithmeticOf,
        }.Compile(
            allRewritten, skipCompileCache, _literalPools,
            dynamicFunctors: _dynStore.Functors, failStubAddr: failStubAddr);

        // Cross-activation helper visibility (the Logtalk-under-promotion fix):
        // every helper compiled by this setup stays materializable on demand
        // into any other live activation (see TryMaterializeAssertHelper).
        long profPe2 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (LoadProfEnabled)
        {
            ProfPbModCompileTicks += profPe2 - profPe1;
            long pbCompiled =
                Shumway.Compiler.Wam.ModuleCompiler.ProfCompiledPreds - profPbC0;
            ProfPbCompiledPreds += pbCompiled;
            Console.Error.WriteLine(
                $"[PROF-BUILD] compiled={pbCompiled} staticCache={_staticPredicateCache.Count}"
                + $" dynCache={_dynamicPredicateCache.Count}"
                + $" missNoEntry={Shumway.Compiler.Wam.ModuleCompiler.ProfMissNoEntry}"
                + $" missRejected={Shumway.Compiler.Wam.ModuleCompiler.ProfMissRejected}");
        }
        RegisterLateHelpers(module.Predicates);
        if (LoadProfEnabled) ProfPbLateHelpersTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profPe2;

        // Populate the dynamic cache with any newly-compiled dynamic
        // predicate whose bytecode is safe to reuse next query (no
        // pool-specific literal ids). A predicate is "dynamic" iff its
        // functor is in _dynStore.Functors — whether its clauses live in
        // _modules (source-declared `:- dynamic foo/N.` plus inline
        // facts) or _dynamicClauses (runtime assertz / asserta), both
        // contribute to the same predicate. Cached entries are kept
        // until the next assertz / retract / abolish invalidates them.
        if (_dynStore.FunctorCount > 0)
        {
            foreach (var pred in module.Predicates)
            {
                if (!_dynStore.IsDynamic(pred.FunctorId)) continue;
                if (_dynamicPredicateCache.ContainsKey(pred.FunctorId)) continue;
                DynamicPredicateCompiles++;
                if (ReferenceEquals(pred.PoolsRef, _literalPools)
                    || Shumway.Compiler.Wam.ModuleCompiler.IsCachedPredicateReusable(pred))
                {
                    CacheDynamicCompile(pred.FunctorId, pred);
                    // mirror into the merged skip-compile
                    // cache (dynamic has top precedence in the merge).
                    if (_skipCompileMergedCache is not null)
                        _skipCompileMergedCache[pred.FunctorId] = pred;
                }
            }
        }

        long profPb2 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (LoadProfEnabled) ProfPbCompileTicks += profPb2 - profPb1;
        // --- ADR-015 chunk B + persistent code space -------
        // Partition the compiled program predicates into two regions:
        //   * static  — cacheable + non-dynamic, linked once.
        //   * dynamic — cacheable + dynamic, linked once into the
        //     persistent buffer; mutated in place by
        //     assertz / retract / abolish across queries.
        // (The query overlay — the synthetic __query__ clause plus its $q
        // helpers — is compiled per query, after this product block.)
        var pStatic = new List<Shumway.Compiler.Wam.CompiledPredicate>();
        var pDynamic = new List<Shumway.Compiler.Wam.CompiledPredicate>();
        var pExtraQuery = new List<Shumway.Compiler.Wam.CompiledPredicate>();
        var addedFids = new HashSet<int>();
        foreach (var pred in module.Predicates)
        {
            bool isCacheable = cacheableFunctors.Contains(pred.FunctorId);
            bool isDynamic = _dynStore.IsDynamic(pred.FunctorId);
            if (isCacheable && !isDynamic) pStatic.Add(pred);
            else if (isCacheable && isDynamic) pDynamic.Add(pred);
            else pExtraQuery.Add(pred);
            addedFids.Add(pred.FunctorId);
        }
        // source-less bundle predicates are already
        // compiled (LoadEntryFromBytecode populated
        // _precompiledStaticPredicates). Append them to the static
        // region — they bypassed the AST → ModuleCompiler pipeline
        // entirely, and their bytecode is byte-identical to what
        // we'd have produced from source. Any predicate id that
        // also appeared in module.Predicates above (e.g. a later
        // source-carrying consult of the same functor) wins by
        // staying in module.Predicates and we skip the precompiled
        // copy so we don't add the same id twice to the linker.
        foreach (var (fid, pred) in _precompiledStaticPredicates)
        {
            if (!addedFids.Add(fid)) continue;
            bool isDynamic = _dynStore.IsDynamic(fid);
            if (!isDynamic) pStatic.Add(pred);
            else pDynamic.Add(pred);
        }

        // A compiled predicate must never be silently dropped: when the static
        // link is reused, any static-classified predicate absent from it (a
        // MetaTransform helper freshly minted by a dynamic recompile — the
        // '$shum_disj_N' of a mutated predicate's new derivation, whose ids did not
        // exist when the cached region was linked) is re-routed to the query
        // region so it still links and lands in the address map. Without this,
        // the recompiled dynamic clause (linked on a persistent rebuild) calls
        // — or meta-calls, via a findall collect-loop goal term — a helper
        // nothing ever linked: existence_error('$shum_disj_N'/K), hit by Logtalk
        // under IL promotion.
        if (_staticLink is { } cachedStatic)
        {
            for (int i = pStatic.Count - 1; i >= 0; i--)
            {
                // Adopted code is linked too, after the region (ADR-015, amendment).
                if (cachedStatic.Addresses.ContainsKey(pStatic[i].FunctorId)
                    || _adoptedAddresses.ContainsKey(pStatic[i].FunctorId))
                    continue;
                pExtraQuery.Add(pStatic[i]);
                pStatic.RemoveAt(i);
            }
        }

        // Cache freshly-compiled static predicates. A predicate
        // is cacheable only if its functor headed a clause in the static +
        // dynamic program (cacheableFunctors) — that excludes every
        // query-derived auxiliary — and it is not dynamic. The literal-pool
        // reusability guard is the same one the dynamic cache uses.
        foreach (var pred in module.Predicates)
        {
            int fid = pred.FunctorId;
            if (!cacheableFunctors.Contains(fid) || _dynStore.IsDynamic(fid)) continue;
            if (_staticPredicateCache.ContainsKey(fid)) continue;
            if (ReferenceEquals(pred.PoolsRef, _literalPools)
                    || Shumway.Compiler.Wam.ModuleCompiler.IsCachedPredicateReusable(pred))
            {
                _staticPredicateCache[fid] = pred;
                // mirror into the merged skip-compile cache.
                // Dynamic entries take precedence in the merge; a fid here
                // is never in the dynamic cache (it isn't in
                // _dynStore.Functors, and abolish drops cache entries when
                // a functor leaves the dynamic set), but keep the guard
                // so the precedence is structural rather than assumed.
                if (_skipCompileMergedCache is not null
                    && !_dynamicPredicateCache.ContainsKey(fid))
                    _skipCompileMergedCache[fid] = pred;
            }
        }

        // Lay the static region out append-only, so a consult does not move
        // predicates it did not change (see OrderStaticRegion).
        OrderStaticRegion(pStatic);

        ProgramProductBuilds++;
        _liveDeclaredDynamics.Clear();
        _snapshotWaitsForBuild.Clear();
        var dynamicFunctors = new HashSet<int>();
        foreach (var p in pDynamic) dynamicFunctors.Add(p.FunctorId);
        product = _programProduct = new CompiledProgramProduct
        {
            DerivationGen = _derivationGen,
            ProgramStamp = _programStamp,
            EmitDebugInfo = _flags.EmitDebugInfo,
            DebugCodegen = _flags.DebugCodegen,
            StaticLinkRef = _staticLink,
            StaticPreds = pStatic,
            DynamicPreds = pDynamic,
            DynamicFunctors = dynamicFunctors,
            ExtraQueryPreds = pExtraQuery,
            CacheableFunctors = cacheableFunctors,
        };
        if (LoadProfEnabled) ProfPbPartitionTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profPb2;
        }   // ---- end compiled-program-product build ----

        // ---- per-query small bootstrap ----
        long profQc0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (LoadProfEnabled) ProfProductCheckTicks += profQc0 - profPc0;
        // Synthetic query clause — rewrite in the user module's context, but
        // with the user locals (which don't include __query__) so the
        // head functor remains bare. the stub's synthesized helpers
        // use the reserved `$shum_q_` namespace: they are rewritten under the same
        // user-module mangling as the consulted clauses' helpers, so without
        // the prefix a stub `$shum_disj_1` collides with a consulted `$shum_disj_1`
        // (the helper-name-collision latent bug). `$shum_q_` names are reused
        // query-to-query, keeping the atom space bounded.
        List<Clause> queryClauses;
        List<Clause> queryTransformedKept;
        {
            var prevPrefix = Shumway.Compiler.Parsing.MetaTransform.HelperPrefix;
            bool prevCuts = Shumway.Compiler.Parsing.MetaTransform.CutsReachTheClause;
            Shumway.Compiler.Parsing.MetaTransform.HelperPrefix = GeneratedNames.QueryPrefix;
            Shumway.Compiler.Parsing.MetaTransform.CutsReachTheClause = _flags.ArityCompat;
            List<Clause> queryTransformed;
            try
            {
                queryTransformed = PhraseTransform.Apply(
                    MetaTransform.Apply(
                        DcgTransform.Apply(new[] { syntheticClause })));
            }
            finally
            {
                Shumway.Compiler.Parsing.MetaTransform.HelperPrefix = prevPrefix;
                Shumway.Compiler.Parsing.MetaTransform.CutsReachTheClause = prevCuts;
            }
            queryTransformedKept = queryTransformed;
            // ADR-038 — resolve the query goal through the user module's import
            // table too, so a REPL `?- use_module(library(X))` then a bare call
            // to an imported predicate resolves to Source$name.
            var userLocals = _staticRewriteUserLocals ?? new HashSet<int>();
            var ctx = _modules.TryGetValue(DefaultModuleName, out var userManifest)
                ? new ModuleRewrite.Context(
                    DefaultModuleName, userLocals,
                    _dynStore.Functors, userManifest.Imports)
                {
                    QualifiedStaticResolver = ResolveQualifiedStatic, MetaArgSpec = MetaArgSpec,
                    BareCalls = _userBareCalls, ImplicitDynamics = _dynStore.ImplicitOnly,
                }
                : new ModuleRewrite.Context(
                    DefaultModuleName, userLocals,
                    _dynStore.Functors)
                {
                    QualifiedStaticResolver = ResolveQualifiedStatic, MetaArgSpec = MetaArgSpec,
                    BareCalls = _userBareCalls,
                };
            queryClauses = new List<Clause>(queryTransformed.Count);
            foreach (var clause in queryTransformed)
                queryClauses.Add(ModuleRewrite.Rewrite(clause, ctx));
        }

        // Compile only the query clauses (against the shared literal pools and
        // the same fail-stub address); everything else comes from the product.
        var queryModule = new ModuleCompiler
        {
            EmitDebugInfo = _flags.EmitDebugInfo,
            DebugCodegen = _flags.DebugCodegen,               // ADR-035
            DebugFileId = _debugFileId,                      // ADR-035
            NonDebuggableFunctors = _nonDebuggableFunctors,  // ADR-035
            ElideRedundantCuts = _flags.ElideRedundantCuts,   // ADR-030
            ArityArithmeticOf = ArityArithmeticOf,
        }.Compile(
            queryClauses, cache: null, _literalPools,
            dynamicFunctors: _dynStore.Functors, failStubAddr: failStubAddr);
        // The versions the query module's copies of the pools were taken at.
        var poolVersions = new int[3];
        RecordPoolVersions(poolVersions);
        RegisterLateHelpers(queryModule.Predicates);

        var staticPreds = product.StaticPreds;
        var dynamicPreds = product.DynamicPreds;
        var queryPreds = new List<Shumway.Compiler.Wam.CompiledPredicate>(
            product.ExtraQueryPreds.Count + queryModule.Predicates.Count);
        queryPreds.AddRange(product.ExtraQueryPreds);
        queryPreds.AddRange(queryModule.Predicates);

        var launcher = new BytecodeEmitter();
        int callPos = launcher.Position;
        launcher.EmitCall(targetAddress: 0, numLivePermanents: 0);
        launcher.EmitHalt();
        // ADR-015 chunk C step 4: a fail-stub at a known offset in the
        // prefix. Dynamic predicates' last-clause chain instructions point
        // here via `retry_me_else <fail-stub>` (instead of trust_me) so a
        // future assertz can patch the operand in place. retry_me_else
        // does not remove the CP, so the stub itself runs trust_me first
        // to pop the dynamic predicate's chain CP — otherwise backtracking
        // would loop right back to this fail-stub forever. Then
        // call_builtin fail/0 returns false and the interpreter resumes
        // backtracking at whatever caller-side CP survives.
        // The compilers were already told this address (failStubAddr above);
        // assert the launcher's position agrees.
        if (launcher.Position != failStubAddr)
            throw new InvalidOperationException(
                $"launcher position {launcher.Position} != pre-computed fail-stub addr {failStubAddr}");
        launcher.EmitTrustMe();
        int failFunctorId = FunctorTable.Intern(
            AtomTable.Intern("fail", permanent: true).Id, 0);
        if (!Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(
            failFunctorId, out int failBuiltinId))
            throw new InvalidOperationException(
                "fail/0 builtin must be registered for ADR-015 dynamic dispatch.");
        launcher.EmitCallBuiltin(failBuiltinId, numLivePermanents: 0);
        byte[] prefix = launcher.ToBytes();

        var staticLink = _staticLink;
        if (staticLink is null)
        {
            staticLink = _staticLink = GetOrLinkStatic(staticPreds, prefix.Length);
            StaticProgramVersion++;
            // Static code: its literals stay for the engine's life.
            _literalPools.Pin(staticLink.Bytecode);
            // A bundle's wasm modules bind to linked addresses: install them
            // against this fresh link, before any site below is rewritten.
            if (IlPromotion.PendingWasmModules.Count > 0)
                IlPromotion.Wasm?.InstallPendingBundles(this);
            // A relink may have moved promoted code. The tier learns the live
            // addresses here, before this query can deopt into them: a host
            // tick after the query is too late, and a lazy-mode host never
            // ticks at all (a consult, then clpfd deopting into dead code).
            IlPromotion.Wasm?.ReconcileWithLink(this);
        }
        // Modules released onto an existing link (the tier back on, or
        // jit_compile(bundles_on)) install here too: in lazy mode no host
        // tick would, until the next consult.
        else if (IlPromotion.PendingWasmModules.Count > 0)
            IlPromotion.Wasm?.InstallPendingBundles(this);
        // The product built before any static link existed patches its
        // reference to the one just built — they are consistent by
        // construction (the link was made from the product's StaticPreds).
        product.StaticLinkRef ??= _staticLink;

        // Dynamic region: linked once into the persistent buffer.
        // Mid-query assertz extends in place; only a change to the
        // dynamic-functor set (abolish, consult) invalidates this.
        bool builtPersistentNow = _persistentProgram is null || _dynamicLink is null;
        if (builtPersistentNow)
        {
            // The product this links from is the one this setup built: the
            // compile of a mutated predicate waits in a product only until a
            // full build (DeferStaleDynamicPredicates), and InvalidatePersistent
            // forces one.
            if (product.DynamicPredsDeferred)
                throw new InvalidOperationException(
                    "the persistent buffer is linked from a product that holds the compile of a mutated dynamic predicate as it was");
            // A buffer a loading goal kept has its chain table still: the
            // holes it lists are that buffer's, not places for this query's code.
            if (_persistentProgram is not null) ResetDynChains();
            // The code appended after the dynamic region goes with the old
            // buffer, dynamic snapshots' shadow regions included (ADR-054).
            IlPromotion.Wasm?.OnPersistentRebuilt();
            // And the adopted code, which this build linked with the static region.
            _adoptedStatics.Clear();
            _adoptedEntries.Clear();
            _adoptedAddresses.Clear();
            _adoptedTables.Clear();
            _freeSnapshotTables.Clear();
            _staticCodeGone = null;
            int dynamicLoadOffset = prefix.Length + staticLink.Bytecode.Length;
            _dynamicLink = new Linker { Aliases = BareLibraryAliases() }.Link(
                dynamicPreds,
                loadOffset: dynamicLoadOffset,
                externalSymbols: staticLink.Addresses,
                switchTableIdBase: staticLink.SwitchTables.Count);
            _persistentEnd = new CodeEnd
            {
                Length = prefix.Length + staticLink.Bytecode.Length + _dynamicLink.Bytecode.Length,
            };
            _persistentLengthAtLink = _persistentLength;
            _persistentPrefixLength = prefix.Length;
            // Over-allocate so capacity-doubling AppendCode appends
            // cheaply mid-query without forcing immediate realloc.
            int initialCapacity = Math.Max(_persistentLength * 2, 1024);
            _persistentProgram = new byte[initialCapacity];
            Array.Copy(prefix, _persistentProgram, prefix.Length);
            Array.Copy(staticLink.Bytecode, 0, _persistentProgram,
                prefix.Length, staticLink.Bytecode.Length);
            Array.Copy(_dynamicLink.Bytecode, 0, _persistentProgram,
                dynamicLoadOffset, _dynamicLink.Bytecode.Length);
            // The static→dynamic unresolved sites get patched in
            // _persistentProgram with the dynamic region's freshly
            // assigned addresses.
            foreach (var (offset, fid) in staticLink.UnresolvedSites)
                if (_dynamicLink.Addresses.TryGetValue(fid, out int dynAddr))
                    BytecodeIO.WriteInt32(_persistentProgram!, prefix.Length + offset + 1, dynAddr);
        }
        // The query's code goes right after the persistent program, or into a
        // hole an earlier query left; what the query appends (asserted clauses,
        // consulted files) follows the program. The link lays the predicates
        // end to end, so their sizes say where it fits.
        int querySize = 0;
        foreach (var p in queryPreds) querySize += p.Bytecode.Length;
        int queryStart = ReservePersistent(querySize);

        // Build the merged external-symbols table for the query
        // linker — it resolves calls into both the static and
        // dynamic regions of the persistent buffer. cached
        // alongside the persistent link itself (the LinkResult address
        // maps are immutable), together with the bare-alias overlay and
        // the merged predicates-by-address map — rebuilding the three
        // per query re-copied two large dictionaries and re-ran the
        // alias loop's per-functor string work for no observable change
        // while the persistent regions are reused.
        if (builtPersistentNow || _persistentAddressesCache is null)
        {
            var pa = CollectionsCompat.Copy(staticLink.Addresses);
            foreach (var (fid, a) in _dynamicLink!.Addresses) pa[fid] = a;
            foreach (var (fid, a) in _adoptedAddresses) pa[fid] = a;
            _persistentAddressesCache = pa;

            // Runtime call/1 dispatches a goal by its bare
            // functor, but a module-local predicate is linked under its
            // mangled "module$name" functor. Pre-compute the persistent
            // regions' bare-functor aliases once per rebuild; the
            // per-query loop below only has to alias the (tiny) query
            // region. Module set changes always invalidate the
            // persistent regions, so the _modules guard inside stays
            // consistent with this cache's lifetime.
            var baseMap = new Dictionary<int, int>(pa);
            var aliasBase = new Dictionary<int, int>();
            AddBareLocalAliases(baseMap, aliasBase, pa);
            _persistentAddressBaseCache = baseMap;
            _persistentAliasBaseCache = aliasBase;

            var pba = CollectionsCompat.Copy(staticLink.PredicatesByAddress);
            foreach (var (a, p) in _dynamicLink.PredicatesByAddress) pba[a] = p;
            foreach (var (a, p) in _adoptedStatics) pba[a] = p;
            foreach (var (a, p) in _adoptedEntries) pba[a] = p;
            _persistentPredsByAddressCache = pba;
        }
        var persistentAddresses = _persistentAddressesCache;

        var queryLink = new Linker { Aliases = BareLibraryAliases() }.Link(
            queryPreds,
            loadOffset: queryStart,
            externalSymbols: persistentAddresses,
            switchTableIdBase:
                // _dynamicLink is non-null here (built in the
                // builtPersistentNow block above); ! matches the sibling
                // sites at _dynamicLink!.Addresses / .SwitchTables.
                QueryTableBase(staticLink.SwitchTables.Count + _dynamicLink!.SwitchTables.Count));

        byte[] queryBytes = queryLink.Bytecode;
        PlacePersistent(queryBytes, queryStart);
        if (LoadProfEnabled)
            ProfQueryCompileTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profQc0;
        long profMg0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        // Merge the three regions' link metadata; downstream code is
        // region-agnostic and reads this combined view. The persistent base
        // (which already carries the persistent regions' bare-name aliases)
        // is shared by reference under a small per-query overlay
        // (LayeredIntMap) instead of being copied — the three O(program)
        // dictionary copies here were the largest warm-setup cost on a
        // clpz-sized program. The overlay holds the query region's links,
        // its bare aliases, the IL/region markers, and any mid-query
        // trampoline installs; overlay wins on lookup, preserving the old
        // construction order (a query-region real address shadows a
        // colliding persistent alias).
        var queryAddrOverlay = CollectionsCompat.Copy(queryLink.Addresses);
        var mergedAddresses = new Shumway.Core.LayeredIntMap<int>(
            queryAddrOverlay, _persistentAddressBaseCache!, _persistentAliasBaseCache);
        // keep the functor→address map of the most recent
        // query so the profiler can resolve a recorded callee address
        // back to a Name/Arity. Only assembled when profiling is
        // compiled in — otherwise it's a cheap reference assignment we
        // skip entirely.
        if (Shumway.Core.Profiler.Enabled)
            _profileFunctorAddresses = mergedAddresses;
        // The merged switch-table list is still rebuilt per query (cheap
        // reference copies): the new-key assertz path replaces
        // entries of _dynamicLink.SwitchTables in place for cross-query
        // persistence, so a cached merged snapshot would go stale.
        var mergedSwitchTables =
            new List<Shumway.Core.SwitchTable>(staticLink.SwitchTables);
        mergedSwitchTables.AddRange(_dynamicLink!.SwitchTables);
        // Adopted code names its tables by the slots they had when it was
        // linked (ADR-015, amendment): they keep them, and the query's own
        // go after.
        if (_adoptedTables.Count > 0)
        {
            int queryTables = QueryTableBase(mergedSwitchTables.Count);
            while (mergedSwitchTables.Count < queryTables) mergedSwitchTables.Add(null!);
            foreach (var (index, table) in _adoptedTables) mergedSwitchTables[index] = table;
        }
        mergedSwitchTables.AddRange(queryLink.SwitchTables);
        // persistent part pre-merged at rebuild time; the query's predicates
        // layered on top (their addresses are disjoint from the program's,
        // but the layered lookup doesn't rely on that).
        var mergedPredicatesByAddress =
            new Shumway.Core.LayeredIntMap<Shumway.Compiler.Wam.CompiledPredicate>(
                CollectionsCompat.Copy(queryLink.PredicatesByAddress),
                _persistentPredsByAddressCache!);
        // The "program" in the LinkResult is now a logical concept —
        // the live bytes live across two physical buffers. Downstream
        // consumers that don't access linkResult.Bytecode (most of
        // them) work unchanged; the few that do get the persistent
        // half — the static and dynamic regions they care about.
        var linkResult = new Linker.LinkResult(
            _persistentProgram!, mergedAddresses, mergedSwitchTables,
            mergedPredicatesByAddress, Array.Empty<(int, int)>());

        // The synthetic query stays under its bare functor (it's local to
        // user but ModuleRewrite never mangles __query__ because it's not
        // present in user's local set: it was added after locals were
        // computed and isn't part of the user-defined predicates).
        int queryFunctorId = FunctorTable.Intern(
            AtomTable.Intern(queryFunctor, permanent: true).Id,
            varNames.Count);
        // `program` is the persistent byte[] (used by all mutation
        // paths: assertz/retract/abolish chain patching, AppendCode), the
        // query's code now in it; `programView` is the view the interpreter
        // and IL helpers read.
        byte[] program = _persistentProgram!;
        var programView = new Shumway.Core.ProgramView(program);

        // (Static-predicate caching runs at product build, inside the
        // compiled-program-product block above.)

        // Runtime call/1 dispatches a goal by its bare functor,
        // but a module-local predicate is linked under its mangled
        // "module$name" functor. Add a bare-functor alias for each so a
        // runtime call/N can resolve a local predicate by its plain name.
        // the persistent regions' aliases are already in the layered base
        // (pre-computed at persistent rebuild — see
        // _persistentAddressBaseCache); only the query region's handful
        // of entries still need the per-query string walk. addressMap is
        // mergedAddresses — the aliases and markers land in the same
        // per-query overlay (they were the only delta between the two maps,
        // and the merged map's remaining consumers — the launcher patch and
        // the profiler's diagnostic view — tolerate them).
        var addressMap = mergedAddresses;
        AddBareLocalAliases(addressMap, queryLink.Addresses);

        // --strip-wam: a predicate whose WAM body was dropped from the bundle
        // (its IL delegate carries the body) has no entry in linkResult.Addresses,
        // so it is invisible to every dispatch path that resolves a goal by
        // functor id through CurrentFunctorAddresses — the runtime meta-call
        // sites (MetaCallInEngine, DispatchCall, and the IL meta-call helper
        // IlMetaCallHelper.Dispatch). Map each such IL-only functor to its
        // resume marker (EncodeResumeMarker(fid, 0)): the marker flows through
        // SetPc and the main Dispatch loop's IsResumeMarker check routes it to
        // the IL delegate via IlByFunctorId — exactly the path a
        // compiled CallIl already uses. Only inject where there is no WAM
        // address (a non-stripped IL predicate keeps its WAM and meta-calls
        // through it unchanged). A module-local predicate is registered under
        // its mangled "module$name" functor, so it also needs a bare-name alias
        // (mirroring the WAM bare-alias loop above) pointing at the same marker
        // — a runtime meta-call (an if-then-else condition, call/N) names the
        // predicate by its plain name.
        // The same in every query while the compiled code and the program
        // stand: what the walk wrote is kept and written again.
        ApplyCompiledCodeMarkers(addressMap, product);

        if (LoadProfEnabled)
            ProfMergeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profMg0;
        long profAc0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var engine = new Activation(PooledActivationConfig)
        {
            Out = Out,
            Host = this,
            Operators = new OperatorTableAdapter(_operators),
            // Per-engine stream registry — wired through
            // so StreamBuiltins reaches handles, the alias map, and
            // the current-input / current-output cursors.
            Streams = Streams,
            EngineDirectory = _directory,
            // The current-query address map lets IL-emitted Execute
            // opcodes resolve their tail-call target via a
            // stable functor-id lookup instead of an embedded address
            // that would only be valid for one query's linked layout.
            CurrentFunctorAddresses = addressMap,
            // ADR-038 — the module import map for runtime variable meta-calls.
            CurrentImportMap = BuildRuntimeImportMap(),
            // the ISO `unknown` flag, wired through dispatch.
            OnUnknown = _flags.Unknown switch
            {
                "fail" => Shumway.Core.UnknownAction.Fail,
                "warning" => Shumway.Core.UnknownAction.Warning,
                _ => Shumway.Core.UnknownAction.Error,
            },
            // ADR-063: the pool itself, not a copy: a fact asserted at run
            // time adds its image, and a copy per assert was O(pool) each.
            CurrentImages = _literalPools.Images.Items,
            CurrentProgram = program,
            // ADR-015 — bytecode-level dynamic dispatch reads the
            // host's generation at every enter_dynamic opcode
            // through the shared GenerationBox (a field read) instead of
            // a Func<long> invoke per dynamic call.
            DbGenerationBox = _dbGeneration,
            // ADR-015, amendment of 2026-12-07.
            ImmediateView = _flags.ArityCompat,
            // ADR-015 chunk C step 4: where the fail-stub lives in the
            // prefix. Used by the upcoming incremental-assertz path and
            // by dynamic predicates' last-clause chain instructions.
            DynamicFailStubAddr = failStubAddr,
            // ADR-034 — the host-lifetime mutated-dynamics set, shared by
            // reference so baked staleness tests see mutations live.
            MutatedDynamicFids = _mutatedDynamicFids,
            // ADR-023: the walk that tells whether an evicted snapshot is
            // still in use.
            StaleSnapshotRecheck = _ => IlPromotion.ReleaseRetiredUnreached(),
            // ADR-035 — the debug seam. Null unless a session is attached
            // (trace/0, or a debugger), in which case the Tier-0 interpreter
            // raises the four Prolog ports on it. A lazy session
            // (ActivateOnAttach, not yet armed) deliberately leaves it null:
            // the interpreter's existing Debug?-null-checks then cost what
            // release costs, which is the whole point of the mode.
            Debug = DebugFullyArmed ? DebugSession : null,
            // ADR-035 D5+ — with a session watching, trail every binding (the HB
            // optimisation's untrailed young-var bindings are unrecoverable, and Set
            // Next Statement rewinds by unwinding the trail to a recorded mark).
            TrailEverything = DebugFullyArmed && DebugSession is not null,
            // ADR-035 — inert unless the program was compiled under
            // compile_mode=debug (only then does any debug_lastcall exist).
            LastCallOptimisation = _flags.DebugLco,
            // ADR-039 — snapshot the prefer_rationals flag for '/' semantics.
            PreferRationals = _flags.PreferRationals,
            ArithmeticAnswersErr = _flags.ArithmeticAnswersErr,
            ArityArithmetic = _flags.ArityCompat,
            // occurs_check: 0 = false (default), 1 = true (sound unification
            // fails an occurs violation), 2 = error (raises
            // representation_error(term)). Snapshotted per query, like the
            // flags above.
            OccursMode = _flags.OccursCheck switch
            {
                "true" => (byte)1,
                "error" => (byte)2,
                _ => (byte)0,
            },
        };
        if (LoadProfEnabled)
            ProfActCtorTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profAc0;
        engine.MemoryLimit = QueryMemoryLimit;
        // Heap-buffer pool: seed the fresh activation with the recycled
        // buffer (if any) before anything materializes onto the heap.
        _heapPool.Adopt(engine);
        // the persistent buffer is over-allocated, so the
        // engine's ProgramLength must reflect the live region (not the
        // raw byte[] capacity) for AppendCode's offset accounting.
        engine.ProgramEnd = _persistentEnd;
        engine.CodeLimit = CodeSpaceLimit;
        // the dispatch loop caches its ProgramView and
        // refreshes only when this generation flips, so the per-
        // query rewire above has to advertise itself.
        engine.BumpProgramGeneration();
        // expose the linked switch tables on the engine
        // as a mutable list. The same list reference is handed to the
        // interpreter; the new-key assertz path swaps entries in place
        // and the interpreter sees the update on the next dispatch
        // because it reads through the list reference each time.
        // mergedSwitchTables is already a fresh per-query list (built in the
        // merge step above and aliased into linkResult) — reuse it instead of
        // copying it a second time.
        var mutableSwitchTables = mergedSwitchTables;
        engine.SwitchTables = mutableSwitchTables;
        engine.ArtifactCodeResolver = (codeId, fid) => ArtifactCodeStart(engine, codeId, fid);
        engine.RetiredCallResolver = _retiredCallResolver ??= RetiredCallResume;
        engine.RetiredCodeLeft = _retiredCodeLeft ??= a => RetargetRetiredChoicePoints(a);
        engine.RetiredBuildResolver = _retiredBuildResolver ??= RetiredBuildAddress;
        engine.ResolveLateHelper = fid =>
        {
            int address = LinkLateHelper(engine, fid);
            return address != -1 ? address : ResolveFromAttachedLibraries(engine, fid);
        };
        engine.ResolveModuleFallback = fid => ResolveModuleFallback(engine, fid);
        engine.PendingModules = _pendingModuleAtoms;
        engine.BringInModule = atom => EnsureModuleCode(engine, AtomTable.GetById(atom)?.Name ?? "");
        engine.MetaArgSpecOf = MetaArgSpec;
        engine.JitControl = IlPromotion.SetJitThreshold;
        engine.JitFormControl = IlPromotion.SetJitForm;
        // ADR-041 — clause selection for dynamic chains at enter_dynamic. Reads
        // this setup's address map, set later in it, not the host's current
        // one: a query nested in this one (a directive of a file it consults)
        // links a program of its own and replaces that, while this query goes
        // on in its own program, where the same address can be another
        // predicate's trampoline.
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? selectMap = null;
        engine.DynChainSelect = (e, pc) =>
            ChainPatcher.SelectDynChainCandidate(e, pc, selectMap);
        engine.DynChainNext = ChainPatcher.NextDynChainCandidate;
        // A call of a dynamic predicate answered from its table of facts.
        engine.DynFactCall = ChainPatcher.FactCallByFid;
        engine.WasmFactAnswersNoted = ChainPatcher.NoteWasmFactAnswers;
        // ISO number_chars/number_codes fall back to the full term reader for the
        // operator/quoting cases the token parser can't cover (`'-'1` → -1).
        MetaBuiltins.WireNumberFromChars(engine);
        MetaBuiltins.WirePortrayHook(engine, this);
        engine.DeclaredEmptyFids = DeclaredEmptyFunctors();

        var interp = new BytecodeInterpreter(
            engine, queryModule.StringLiterals, queryModule.FloatLiterals,
            mutableSwitchTables, queryModule.BigIntLiterals);
        // Compiled code may run: the tier promotes, or this query's table
        // already holds compiled code (a promoted predicate, a bundle's IL).
        engine.CompiledCodeActive = () => IlPromotion.IlTierActive
            || (IlPromotion.Wasm?.Threshold ?? 0) > 0
            || HoldsCompiledCode(interp.IlByFunctorId);

        // --strip-wam: a stripped indexed predicate resolves its entry clause
        // from its persisted graph (its WAM body is gone). A reference, not a
        // copy: registering every graph at each setup made each query pay for
        // all of them, the prelude's included.
        if (_persistedIndexGraphs.Count > 0)
            engine.PersistedIndexGraphs = _persistedIndexGraphs;

        // wire the direct IL-delegate table (the
        // CallIl opcode reads this) and rewrite every Call site whose
        // callee already has IL into a CallIl. The opcode's slow path
        // (Call → DispatchToTier1OrBytecode → Tier1Dispatcher?.OnDispatch)
        // is the hottest non-Dispatch frame in the dotnet-trace profile
        // for a bundle-IL workload; CallIl bypasses it with a direct
        // delegate invoke. Same byte width and operand layout as Call,
        // so the patch is one opcode-byte swap + one 4-byte operand
        // overwrite (target address → callee functor id).
        long profIn0 = LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        InstallCallIlRewrites(
            interp, mergedPredicatesByAddress, queryLink.PredicatesByAddress,
            queryStart, queryStart + queryBytes.Length);
        if (LoadProfEnabled)
            ProfInstallTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profIn0;

        // ADR-015 chunk C step 4: refresh the interpreter's literal pools
        // after an incremental assertz/asserta interns a new literal.
        engine.RefreshLiteralPoolsCallback = (s, f, b) => interp.RefreshLiteralPools(s, f, b);
        // The versions the interpreter's copies were taken at, so the
        // per-assert refresh (three Snapshot() copies) runs only when a pool
        // changed since. Per activation: under the mutation broadcast a
        // refresh of one activation must not make another's look current.
        engine.LiteralPoolVersions = poolVersions;

        // lets a PrologRuntimeException thrown from a
        // builtin Impl carry the offending term in its error/2 value
        // slot, instead of the Phase-9 fresh anonymous variable.
        // Eager materialisation here means the term survives sub-engine
        // teardown — the per-query Activation is gone by the time the
        // parent's catch/3 handler translates the runtime exception.
        // Nested catch/3 resolution for in-engine sub-goal drivers (wakeups,
        // findall): resolves the ball against frames opened inside the nested
        // goal only, so the driver's own C# frame — which owns the interrupted
        // caller's continuation — survives a caught throw. See
        // Activation.NestedCatchResolver.
        engine.NestedCatchResolver = (ex, minFrameIndex) =>
        {
            if (ex is ShumwayPrologException thrown)
            {
                thrown.CloseContext(engine);
                if (FailsUnderArity(thrown.Term)) return Activation.NestedCallFails;
                return TryCatchFrom(engine, Ball.Of(thrown), minFrameIndex, out _,
                    IsResourceBall(thrown.Term));
            }
            if (!IsError(ex)) return -1;
            Term nestedBall = BallOf(ex, engine, out bool nestedLowMem);
            if (FailsUnderArity(nestedBall)) return Activation.NestedCallFails;
            return TryCatchFrom(engine, new Ball(nestedBall), minFrameIndex, out _, nestedLowMem);
        };
        // Cheap throw: a throw/1 whose catcher was opened in the same dispatch
        // invocation resolves to a PC jump — no .NET exception construction or
        // EH unwinding (clpz's with_local_attributes throws per propagation).
        // No term either when an image can carry the ball (ADR-063).
        engine.InlineThrowResolver = (ballIdx, minFrameIndex) =>
        {
            if (TermImageCopier.FromHeap(engine, Cell.Ref(ballIdx)) is { } image)
                return TryCatchFrom(engine, new Ball(image), minFrameIndex, out _, IsResourceBall(image));
            Term ball = TermReader.Materialize(engine, ballIdx);
            if (ball is Shumway.Compiler.Ast.VarTerm) return -1;   // ISO error path
            return TryCatchFrom(engine, new Ball(ball), minFrameIndex, out _, IsResourceBall(ball));
        };
        engine.MaterializeCellToTerm = cell =>
        {
            // Snapshot to a heap slot so the standard "read by heap
            // index" TermReader path applies (avoids a cell-direct
            // reader variant).
            int slot = engine.AllocateHeap(1);
            engine.SetHeap(slot, cell);
            return TermReader.Materialize(engine, slot);
        };

        // opt-in SHUMWAY_CP_TRACE dump. The diagnostic prints
        // "name/arity@offset" for each live CP's saved BP using the
        // same address->predicate map the stack-trace resolver uses,
        // so we can spot a CP that should have been cut but is still
        // alive at the moment a builtin is re-entered with an
        // unbound arg.
        {
            var resolverMap = mergedPredicatesByAddress;
            // Diagnostic / error-path only: sort lazily on first resolve. Eagerly
            // sorting every merged predicate address cost O(N log N) at every
            // query setup, dominating warm setups on large programs.
            int[]? sortedAddrs = null;
            engine.ResolveAddressToLabel = addr =>
            {
                // The map grows when code is linked into the running query.
                if (sortedAddrs is null || sortedAddrs.Length != resolverMap.Count)
                    sortedAddrs = resolverMap.Keys.OrderBy(a => a).ToArray();
                if (sortedAddrs.Length == 0) return null;
                int idx = Array.BinarySearch(sortedAddrs, addr);
                if (idx < 0) idx = ~idx - 1;
                if (idx < 0) return null;
                int entryAddr = sortedAddrs[idx];
                if (!resolverMap.TryGetValue(entryAddr, out var pred))
                    return null;
                if (PastPredicate(pred, entryAddr, addr))
                    return DynamicClauseFrame;
                var (atomId, arity) = FunctorTable.Lookup(pred.FunctorId);
                string name = AtomTable.GetById(atomId)?.Name ?? "?";
                return $"{name}/{arity}@+{addr - entryAddr}";
            };
        }

        // ADR-015 chunk C step 4: per-functor chain state — record where
        // each clause's check_visible died slot lives in the running
        // program. retract patches the slot in place; next call's
        // check_visible filters the clause out (the bytecode-level
        // logical-update view path that supersedes chunk C's redirect).
        // only rebuild chain state from scratch when the
        // persistent buffer is fresh. While it's being reused across
        // queries, the incremental assertz / asserta / retract paths
        // maintain _dynChains directly — a contiguous walk from
        // predAddr can't see chunks appended elsewhere by AppendCode.
        if (builtPersistentNow)
        {
            // a fresh buffer gets a fresh chain table. Older
            // tables stay alive on their activations for any outer
            // (nested-query) engines still running on their buffers.
            ResetDynChains();
            PopulateDynChains(program, addressMap, mergedPredicatesByAddress);
            // The dynamic region claims its literals and atoms clause by clause;
            // the static region's predicates claim their atoms version by version,
            // its literals being pinned.
            ChainPatcher.NoteLaidOutRegion(DynChains, _dynamicLink!.Bytecode,
                _persistentPrefixLength + _staticLink!.Bytecode.Length);
            NoteDynamicRegionAtoms(program, _dynamicLink!);
            ChainPatcher.NoteLinkedVersions(DynChains, _staticLink!, sourceOf: StaticRegionSources());
        }
        // associate this engine with the table describing the
        // buffer it runs on: every in-place dynamic mutation this engine
        // performs resolves chain state through this association, so a
        // nested query's rebuild can never make it patch wrong offsets.
        AssociateEngineWithCurrentChains(engine);
        // ... and track it for the dynamic-mutation broadcast (a mutation
        // from a nested query must also reach the buffers of suspended
        // outer engines — see _liveEngines).
        RegisterLiveEngine(engine);
        // The query's region: a unit of the query. Every unit of this setup
        // holds its references now, so what nothing names can go.
        ChainPatcher.NoteQueryUnit(engine, queryBytes, LinkAtomIds(queryLink));
        _literalPools.SweepIfDue();
        // The precise GC register bound assumes the interpreter's caller-saved
        // discipline; promoted IL regions break it (see GcPreciseRegisterBounds).
        // Promotion can also install MID-query, so the flag is decided by
        // whether it is possible, not by what is installed right now.
        engine.GcPreciseRegisterBounds =
            IlPromotion.Threshold <= 0 && IlPromotion.PromotedCount == 0 && !IlPromotion.HasOffers;

        if (StackDiagEnabled)
        {
            int probeFid = FunctorTable.Intern(
                AtomTable.Intern("$lgt_file_loading_stack_", permanent: true).Id, 2);
            int chainEntries = DynChains.Chains.TryGetValue(probeFid, out var pch)
                ? pch.Entries.Count : -1;
            int storeCount = _dynStore.TryGetClauses(probeFid, out var pcs) ? pcs.Count : -1;
            Console.Error.WriteLine(
                $"[STK-SETUP] eng={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(engine):X8}"
                + $" builtNow={builtPersistentNow}"
                + $" buf={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(program):X8}"
                + $" tbl={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(DynChains):X8}"
                + $" chainEntries={chainEntries} store={storeCount}");
        }

        // Tier-1 promotion: hook the interpreter up to this engine's
        // IlPromotionStore via an address-keyed adapter. The store itself
        // is functor-keyed and persists across queries; the adapter holds
        // the per-query PredicatesByAddress map so it can translate the
        // bytecode-PC the interpreter has into the functor the store
        // wants.
        if (_codeBroughtIn)
        {
            _codeBroughtIn = false;
            IlPromotion.ForgetUnresolvedCallRefusals();
        }
        interp.Tier1Dispatcher = new Tier1DispatcherAdapter(
            IlPromotion, linkResult.PredicatesByAddress, engine)
        {
            WasmSuspended = _debugEvalDepth > 0,
            BareAliases = BareLibraryAliases(),
            FactDispatch = ChainPatcher.FactDispatch,
        };

        // PGO phase-2 pass. Once per query setup, off the
        // hot path: any promoted, instrumented predicate that has
        // accumulated enough profile samples is recompiled to its
        // optimised (dispatch-reordered) form. The functor-keyed view of
        // this query's program is O(all predicates) — build it only when
        // there is actually PGO work pending (there almost never is).
        if (IlPromotion.HasPgoWork)
        {
            var functorToPredicate = new Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>();
            foreach (var (_, pred) in linkResult.PredicatesByAddress)
                functorToPredicate[pred.FunctorId] = pred;
            IlPromotion.ConsiderPgoRecompiles(functorToPredicate, functorToPredicate);
        }
        // IlSubroutineRunner / BacktrackRunner /
        // SetBacktrackFloor wirings deleted. The IL Call /
        // meta-CP backtrack-driver / floor pin
        // were all replaced by threaded resume-marker dispatch
        //.
        // The program this activation runs: its address map (error reporting
        // translates the engine's PC and return addresses into Name/Arity frames
        // with it) and the debugger's tables. Current from here; a setup inside a
        // running query hands that query's back at its end (EnterRun / LeaveRun).
        selectMap = linkResult.PredicatesByAddress;
        var tablesFrom = _debugTablesOwner;
        _cur = new LinkedProgram(RecordFor(program))
        {
            Map = linkResult.PredicatesByAddress,
            Engine = engine,
            QueryText = queryText,
            QueryStart = queryStart,
            QueryEnd = queryStart + queryBytes.Length,
            QueryEntry = linkResult.Addresses[queryFunctorId],
            LauncherOperand = callPos + 1,
            QueryClauses = queryTransformedKept,
        };
        engine.HostProgram = _cur;
        engine.ProgramMoved = _onProgramMoved ??= OnProgramMoved;
        if (tablesFrom is not null)
        {
            // The tables stand until a layout change rebuilds them.
            _cur.CompiledSites = tablesFrom.CompiledSites;
            _cur.StopPcs = tablesFrom.StopPcs;
            _cur.StopSiteIds = tablesFrom.StopSiteIds;
            _cur.ClauseStarts = tablesFrom.ClauseStarts;
            _cur.ClauseFrames = tablesFrom.ClauseFrames;
            _cur.ClauseLines = tablesFrom.ClauseLines;
        }

        // ADR-035 — which source sites this engine's code actually contains (what a
        // breakpoint can bind to), then (re)apply the armed ones to the program this
        // query will run. Addresses are derived, not stored: the source site is the
        // truth, and the code space it maps into can be relinked or compacted
        // between queries. Both loops are skipped entirely unless something was
        // compiled debuggable, so release queries pay nothing.
        if (_flags.DebugCodegen || _cur.CompiledSites.Count > 0)
        {
            // Scale guard: this rebuild costs O(every stop site + clause frame in the
            // program) — for a codebase of hundreds of modules, paying it at every query
            // setup dwarfed the query. The derived tables depend only on the
            // (address → compiled predicate) mapping, so when that mapping is unchanged
            // — same addresses, same predicate instances, the common case for every
            // query between consults/asserts — the previous tables stand. The check is
            // an O(predicates) reference walk, exact by construction.
            bool layoutUnchanged = _debugTablesBuiltFor is { } prev
                && prev.Count == _cur.Map.Count;
            if (layoutUnchanged)
                foreach (var (predAddr, pred) in _cur.Map)
                {
                    if (_debugTablesBuiltFor!.TryGetValue(predAddr, out var old)
                        && ReferenceEquals(old, pred)) continue;
                    layoutUnchanged = false;
                    break;
                }
            if (!layoutUnchanged)
            {
                RebuildDebugTables();
                _debugTablesBuiltFor =
                    CollectionsCompat.Copy(_cur.Map);
                _debugTablesOwner = _cur;
            }
        }
        // The record belongs to the array: a reused buffer still carries the patches in it, a
        // rebuilt one is a new array with an empty record, and the old record stays with the
        // old array, which a query this one is nested in still runs.
        //
        // ADR-035 D5 — a debug EVALUATION's nested query does not touch the sync at all: the
        // armed table describes the outer query's buffer, which is where the machine returns
        // when the evaluation is done. The usual case reuses the outer's buffer anyway (patches
        // in place, record already right); in the rare rebuilt-under-eval case the fresh buffer
        // simply runs without Break bytes (an eval's stops are suppressed regardless) and its
        // record is empty, so the next real setup has nothing to un-patch in it.
        if (_debugEvalDepth == 0)
            SyncBreakpoints(_cur, program);
        // Shared by reference, and shared even when it is empty: a breakpoint can be armed
        // on a query that is already running (F9 during a long goal), and the Break byte it
        // patches into the program is reached by an activation that was set up before the
        // table had anything in it. Handing over null when the table happened to be empty
        // would leave that activation with a Break it cannot decode.
        engine.BreakpointOriginals = _cur.Breakpoints.Patches;

        int[] varHeapIndices = new int[varNames.Count];
        for (int i = 0; i < varNames.Count; i++)
        {
            int h = engine.AllocateHeapUnbound();
            varHeapIndices[i] = h;
            engine.SetRegister(i, Cell.Ref(h));
        }

        // ADR-016: register the heap roots the engine cannot see. The
        // query-variable cells are read out of the heap by BuildSolution
        // after the query, so a collection during the query must keep
        // them alive (mark) and rewrite their recorded indices
        // (relocate) — otherwise the extracted bindings are scrambled.
        // The global-variable store's compound values are roots for the
        // same reason within a query.
        var globals = GlobalVars;
        engine.OnGcMark = (markCell, markReferents) =>
        {
            for (int i = 0; i < varHeapIndices.Length; i++) markCell(varHeapIndices[i]);
            foreach (var (_, cell) in globals.All()) markReferents(cell);
            // ADR-035: an attached debug session holds heap indices too (the
            // open goals' argument cells).
            engine.Debug?.MarkHeapRoots(markCell);
        };
        engine.OnGcRelocate = (relocIndex, relocCell, relocBoundary) =>
        {
            for (int i = 0; i < varHeapIndices.Length; i++)
                varHeapIndices[i] = relocIndex(varHeapIndices[i]);
            globals.RelocateCells(relocCell);
            engine.Debug?.RelocateHeapRoots(engine, relocIndex, relocBoundary);
        };

        // Test seam: fires inside the arm-publish race window — after the
        // activation's DebugFullyArmed read at construction, before its
        // publication as LiveActivation. The regression pin runs the whole
        // watcher-thread arm dance here, which is the exact interleaving no
        // amount of blind thread-stressing lands on (a microseconds-wide
        // window; 60 stress rounds never hit it once).
        TestHookBeforeActivationPublish?.Invoke();
        // Tier-0 deterministic benchmark metric: keep a reference to the
        // per-query engine so the harness can read its monotonic
        // CellsAllocated after the query completes (the engine is
        // otherwise local and discarded). Read-only diagnostic — and also
        // the LiveActivation a lazily-arming debug session reaches for.
        _lastQueryEngine = engine;
        // ADR-035 D5+ — close the arm-publish race. ActivateFullDebug (a
        // watcher/DAP thread) sets DebugFullyArmed and then requests an arm
        // on LiveActivation; if it read the previous (dead) activation
        // because this one was not yet published, the request was silently
        // lost and the query ran unarmed forever (a debugger that could
        // never stop an infinite loop — the CI hang that ran a billion
        // iterations to completion). Dekker-shaped symmetric check: both
        // sides write then read across a full fence, so at least one side
        // observes the other — the armer finds this activation, or this
        // re-check finds the flag; both finding each other is fine, arming
        // is idempotent.
        System.Threading.Interlocked.MemoryBarrier();
        if (DebugFullyArmed && DebugSession is not null && engine.Debug is null)
        {
            engine.Debug = DebugSession;
            engine.TrailEverything = true;
            engine.LastCallOptimisation = DebugLcoWhenArmed;
        }
        // A setup inside a running query (a directive of a file it consults): that query
        // runs on until this one starts.
        if (_running.Count > 0 && _running[^1].HostProgram is LinkedProgram outer
            && !ReferenceEquals(outer, _cur))
            SwitchTo(outer);
        if (LoadProfEnabled)
            ProfActivationTicks += System.Diagnostics.Stopwatch.GetTimestamp() - profAc0;
        return (programView, varNames, varHeapIndices, engine, interp);
    }

    // Volatile: published by the engine thread at query setup, read by a
    // debug session's watcher/DAP thread as LiveActivation (the arm-publish
    // Dekker pair).
    private volatile Activation? _lastQueryEngine;

    /// <summary>Test-only seam for the arm-publish race window — see its
    /// call site in query setup. Null in production; a single null check
    /// per query setup.</summary>
    internal System.Action? TestHookBeforeActivationPublish;

    /// <summary>Monotonic count of WAM heap cells reserved by the most
    /// recent query's engine (0 before any query). A deterministic,
    /// wall-clock-independent metric for allocation-affecting changes —
    /// see <see cref="Activation.CellsAllocated"/> and the benchmark
    /// harness <c>--alloc</c> mode.</summary>
    public long LastQueryCellsAllocated => _lastQueryEngine?.CellsAllocated ?? 0;

    /// <summary>Adds a fail-only stub clause for every dynamic functor that
    /// has neither static nor asserted clauses yet, so that calls to it
    /// resolve at link time (and fail at runtime — which is what an
    /// "empty dynamic predicate" should do).</summary>
    private void EmitEmptyDynamicStubs(
        List<Clause> allRewritten, Shumway.Compiler.Lexer.SourcePosition pos,
        HashSet<int> seen)
    {
        // `seen` arrives as the precomputed head-fid set of
        // allRewritten (maintained by the caller's cached transform
        // bookkeeping), replacing the per-query walk that re-interned
        // every clause head. Stub fids are added to the set so the
        // caller's cacheableFunctors snapshot includes them, exactly as
        // the old post-stub HeadFunctorIdOf walk did.
        if (_dynStore.FunctorCount == 0) return;

        foreach (int fid in _dynStore.Functors)
        {
            if (!seen.Add(fid)) continue;
            allRewritten.Add(EmptyDynamicStub(fid, pos));
        }
    }

    /// <summary><c>Head :- fail.</c>, the clause an empty dynamic predicate
    /// is compiled from.</summary>
    private static Clause EmptyDynamicStub(int fid, Shumway.Compiler.Lexer.SourcePosition pos)
    {
        var (atomId, arity) = FunctorTable.Lookup(fid);
        string name = AtomTable.GetById(atomId)?.Name ?? "?";
        Term head = arity == 0
            ? (Term)new AtomTerm(name)
            : new CompoundTerm(
                name,
                Enumerable.Range(0, arity).Select(_ => (Term)new VarTerm("_")).ToArray());
        Term stubTerm = new CompoundTerm(":-", new[] { head, (Term)new AtomTerm("fail") });
        return new Clause(ClauseKind.Rule, stubTerm, pos);
    }

    /// <summary>the bare-functor alias computation,
    /// factored out so it can run once per persistent rebuild over the
    /// persistent regions' addresses (cached in
    /// <see cref="_persistentAddressBaseCache"/>) and per query over just
    /// the query region's addresses. For every <c>module$name</c> entry in
    /// <paramref name="entries"/> whose module is loaded, adds
    /// <c>name/arity → address</c> to <paramref name="map"/> unless the
    /// bare functor already resolves (a real definition or an earlier
    /// alias wins, preserving the original first-wins semantics).</summary>
    private static string DescribeFid(int fid)
    {
        var (atomId, arity) = FunctorTable.Lookup(fid);
        return $"{AtomTable.GetById(atomId)?.Name}/{arity}";
    }

    private void AddBareLocalAliases(
        Dictionary<int, int> map, Dictionary<int, int> userAliases, IReadOnlyDictionary<int, int> entries)
        => AddBareLocalAliasesCore(k => map.ContainsKey(k) || userAliases.ContainsKey(k),
            (k, v) => map[k] = v, (k, v) => userAliases[k] = v, entries, null);

    private void AddBareLocalAliases(
        Shumway.Core.LayeredIntMap<int> map, IReadOnlyDictionary<int, int> entries,
        HashSet<int>? recordAdded = null)
        => AddBareLocalAliasesCore(map.ContainsKey, (k, v) => map[k] = v, map.SetAlias, entries, recordAdded);

    /// <summary>ADR-056 (amendment of 2026-12-05): whether a mangled name is a
    /// predicate of <c>user</c>'s that the program wrote. Its bare name is an
    /// alias a meta-call resolves and a call compiled into a clause does not:
    /// the link leaves such a call unresolved, whatever module makes it. A
    /// helper's bare name, and that of a library whose predicates are
    /// <c>user</c>'s, are names the link resolves.</summary>
    private static bool IsUserLocalName(string mangledName, int dollar)
        => dollar == DefaultModuleName.Length
           && string.CompareOrdinal(mangledName, 0, DefaultModuleName, 0, dollar) == 0
           && !(dollar + 1 < mangledName.Length && mangledName[dollar + 1] == '$');

    /// <summary>The index of the module/name separator '$' in a mangled
    /// functor name, or -1. Normally the first '$'; for a module whose own
    /// name starts with '$' ("$prelude") the first '$' is the module's, and
    /// only helper-shaped locals ('$'-leading bare name — the '$$' seam) are
    /// recognised (see <see cref="KeepsBareAlias"/>), while other '$'-module
    /// locals stay unaliased.</summary>
    private static int ModuleSeparatorIndex(string mangledName)
    {
        int dollar = mangledName.IndexOf('$');
        if (dollar == 0)
            dollar = mangledName.IndexOf("$$", 1, StringComparison.Ordinal);
        return dollar;
    }

    /// <summary>ADR-056: which module-local predicates keep a bare alias.
    /// <c>user</c>'s do, since user is the global module and its predicates
    /// are reachable from everywhere; so do those of a library without a module
    /// directive loaded from its bundle, which are user's as its source's are
    /// (amendment); so does a compiler-generated helper (<c>m$'$shum_neg_3'</c>),
    /// for the bundles linked when the recovery goal of a catch/3 named its
    /// helper bare: a clause compiled now names every helper with its module,
    /// since two modules may have a helper of one number. Any other module's
    /// local is private:
    /// an alias would let a runtime call/1 anywhere reach it.</summary>
    private bool KeepsBareAlias(string mangledName, int dollar)
        => (dollar + 1 < mangledName.Length && mangledName[dollar + 1] == '$')
           || (dollar == DefaultModuleName.Length
               && string.CompareOrdinal(mangledName, 0, DefaultModuleName, 0, dollar) == 0)
           || (_bareLibraryModules.Count > 0
               && _bareLibraryModules.Contains(mangledName.Substring(0, dollar)));

    /// <summary>True when every meta-argument spec a cached transform used
    /// is still what the engine would answer.</summary>
    /// <summary>True when every global-view lookup a cached transform made
    /// still answers the same: a later load that makes a name public
    /// re-transforms the modules that resolved it as their own.</summary>
    private bool GlobalLookupsStillValid(Dictionary<int, bool>? lookups)
    {
        if (lookups is null) return true;
        foreach (var (fid, seen) in lookups)
            if (IsVisibleGlobalFunctor(fid) != seen) return false;
        return true;
    }

    /// <summary>Whether code of <paramref name="module"/> may call one of the
    /// meta-predicates <paramref name="fids"/>: its last rewrite asked for one's
    /// template. A module that rewrite did not see has code only from a load
    /// in the running goal.</summary>
    internal bool MayCallMetaPredicate(string module, HashSet<int> fids)
    {
        if (!_moduleTransformCache.TryGetValue(module, out var mte)) return _liveConsultEngine is not null;
        if (mte.MetaArgLookups is not { } lookups) return false;
        foreach (var (key, _) in lookups)
            if (fids.Contains(key.Fid)) return true;
        return false;
    }

    private bool MetaArgLookupsStillValid(Dictionary<(int Fid, string? Local), int[]?>? lookups)
    {
        if (lookups is null) return true;
        foreach (var ((fid, local), seen) in lookups)
        {
            int[]? now = MetaArgSpec(fid, local);
            if (seen is null ? now is not null
                : now is null || !System.MemoryExtensions.SequenceEqual<int>(seen, now))
                return false;
        }
        return true;
    }

    private void AddBareLocalAliasesCore(
        Func<int, bool> containsKey, Action<int, int> add, Action<int, int> addUserAlias,
        IReadOnlyDictionary<int, int> entries, HashSet<int>? recordAdded)
    {
        foreach (var (mangledFunctorId, address) in entries)
        {
            var (atomId, arity) = FunctorTable.Lookup(mangledFunctorId);
            string mangledName = AtomTable.GetById(atomId)?.Name ?? "";
            int dollar = ModuleSeparatorIndex(mangledName);
            if (dollar <= 0) continue;
            if (!_modules.ContainsKey(mangledName.Substring(0, dollar))) continue;
            if (!KeepsBareAlias(mangledName, dollar)) continue;
            int bareFunctorId = FunctorTable.Intern(
                AtomTable.Intern(mangledName.Substring(dollar + 1), permanent: true).Id,
                arity);
            if (!containsKey(bareFunctorId))
            {
                if (IsUserLocalName(mangledName, dollar)) addUserAlias(bareFunctorId, address);
                else add(bareFunctorId, address);
                recordAdded?.Add(bareFunctorId);
            }
        }
    }

    /// <summary>Returns the functor ids that are <em>local</em> to a module
    /// (defined as a head functor but not exported via <c>:- public</c>).
    /// Used by <see cref="ModuleRewrite"/> to decide which call targets need
    /// the synthetic <c>module$name</c> prefix.</summary>
    // What the walks of the compiled predicates wrote into a query's address
    // map, and the state they read: the compiled code, the region members,
    // the program's maps and modules, and the product, whose extra
    // predicates lie in every query's own layer.
    private sealed class MarkerWrites
    {
        public int Delegates, Gen, Imports, Members, BareLibraries;
        public object? Base, Alias, Product;
        public readonly List<(int Fid, int Marker, bool Alias)> Writes = new();
    }

    private MarkerWrites? _markerWrites;

    /// <summary>Setups that walked every compiled predicate for the markers
    /// a query's address map needs. For tests.</summary>
    internal long CompiledCodeMarkerWalks;

    /// <summary>Gives <paramref name="addressMap"/> an entry for each compiled
    /// predicate a goal built at run time cannot reach by an address: one
    /// with no bytecode, and a module's local under its bare name. Read from
    /// every compiled predicate's name only when what the answer depends on
    /// changed; a query after that writes again what the walk wrote.</summary>
    private void ApplyCompiledCodeMarkers(Shumway.Core.LayeredIntMap<int> addressMap, object product)
    {
        if (_markerWrites is { } kept
            && kept.Delegates == IlPromotion.DelegatesStamp && kept.Gen == _derivationGen
            && kept.Imports == _importsStamp && kept.Members == _regionMemberAliases.Count
            && kept.BareLibraries == _bareLibraryModules.Count
            && ReferenceEquals(kept.Base, _persistentAddressBaseCache)
            && ReferenceEquals(kept.Alias, _persistentAliasBaseCache)
            && ReferenceEquals(kept.Product, product))
        {
            foreach (var (fid, marker, alias) in kept.Writes)
            {
                if (addressMap.ContainsKey(fid)) continue;
                if (alias) addressMap.SetAlias(fid, marker);
                else addressMap[fid] = marker;
            }
            return;
        }
        CompiledCodeMarkerWalks++;
        var writes = new MarkerWrites
        {
            Delegates = IlPromotion.DelegatesStamp, Gen = _derivationGen, Imports = _importsStamp,
            Members = _regionMemberAliases.Count, BareLibraries = _bareLibraryModules.Count,
            Base = _persistentAddressBaseCache, Alias = _persistentAliasBaseCache, Product = product,
        };
        void Put(int fid, int marker, bool alias)
        {
            if (alias) addressMap.SetAlias(fid, marker);
            else addressMap[fid] = marker;
            writes.Writes.Add((fid, marker, alias));
        }

        foreach (int ilFid in IlPromotion.PromotedFunctorIds())
        {
            int marker = Activation.EncodeResumeMarker(ilFid, 0);
            if (!addressMap.ContainsKey(ilFid))
                Put(ilFid, marker, false);
            var (atomId, arity) = FunctorTable.Lookup(ilFid);
            string name = AtomTable.GetById(atomId)?.Name ?? "";
            int dollar = ModuleSeparatorIndex(name);
            if (dollar <= 0) continue;
            if (!_modules.ContainsKey(name.Substring(0, dollar))) continue;
            if (!KeepsBareAlias(name, dollar)) continue;
            int bareFid = FunctorTable.Intern(
                AtomTable.Intern(name.Substring(dollar + 1), permanent: true).Id, arity);
            if (addressMap.ContainsKey(bareFid)) continue;
            Put(bareFid, marker, IsUserLocalName(name, dollar));
        }

        // region member-entry aliases, lowest priority: an absorbed-only
        // member with no WAM address (stripped) and no standalone IL delegate (pruned)
        // still resolves by fid, into its region method at the member's entry cursor.
        // The ContainsKey guards keep every better resolution (a real WAM address, or
        // a standalone delegate's (fid, 0) marker from the loop above) ahead of it.
        // Same bare-name aliasing as above: meta-calls name predicates unmangled.
        foreach (var (memberFid, marker) in _regionMemberAliases)
        {
            if (!addressMap.ContainsKey(memberFid))
                Put(memberFid, marker, false);
            var (atomId, arity) = FunctorTable.Lookup(memberFid);
            string name = AtomTable.GetById(atomId)?.Name ?? "";
            int dollar = ModuleSeparatorIndex(name);
            if (dollar <= 0) continue;
            if (!_modules.ContainsKey(name.Substring(0, dollar))) continue;
            if (!KeepsBareAlias(name, dollar)) continue;
            int bareFid = FunctorTable.Intern(
                AtomTable.Intern(name.Substring(dollar + 1), permanent: true).Id, arity);
            if (addressMap.ContainsKey(bareFid)) continue;
            Put(bareFid, marker, IsUserLocalName(name, dollar));
        }
        _markerWrites = writes;
    }

    // Kept while the import tables are as they were: the map is a function
    // of each module's imports, of the set of modules, and of which of them
    // see user's imports, and whatever changes one of those says so
    // (NoteImportsChanged). Built per query, or per load, it interned
    // module + "$" + name for every import of every module each time.
    private RuntimeImports? _runtimeImportMapCache;
    private int _runtimeImportMapStamp = -1;
    private int _importsStamp;

    /// <summary>A module's import table changed, a module came, went or was
    /// replaced under its name: the runtime import map is built again the
    /// next time it is asked for.</summary>
    internal void NoteImportsChanged() => _importsStamp++;

    /// <summary>Times the runtime import map was built from every module's
    /// imports. For tests.</summary>
    internal long RuntimeImportMapBuilds;

    /// <summary>How many imports the runtime import map holds. For tests.</summary>
    internal int RuntimeImportMapSize => BuildRuntimeImportMap()?.Count ?? 0;

    private static readonly int UserModuleAtom = AtomTable.Intern(DefaultModuleName, permanent: true).Id;

    /// <summary>The imports a goal built at run time resolves through
    /// (ADR-038). Null when no loaded module imports anything.</summary>
    private RuntimeImports? BuildRuntimeImportMap()
    {
        if (_runtimeImportMapStamp == _importsStamp) return CurrentRuntimeImports();
        RuntimeImportMapBuilds++;
        var map = new RuntimeImports(UserModuleAtom);
        foreach (var (name, manifest) in _modules)
        {
            // ADR-038 (fifth amendment): text without module/2 given a module
            // calls what user imports after its own imports.
            bool sees = SeesUserImports(name);
            if (manifest.Imports.Count == 0 && !sees) continue;
            int moduleAtomId = AtomTable.Intern(name, permanent: true).Id;
            if (sees) map.SetSeesUser(moduleAtomId, true);
            foreach (var (bareFid, srcModule) in manifest.Imports)
                map.Set(moduleAtomId, bareFid, ImportedFid(srcModule, bareFid));
        }
        _runtimeImportMapCache = map;
        _runtimeImportMapStamp = _importsStamp;
        return CurrentRuntimeImports();
    }

    private RuntimeImports? CurrentRuntimeImports()
        => _runtimeImportMapCache is { Count: > 0 } map ? map : null;

    /// <summary>A module took an import, or another provider for one. The
    /// map built for the tables as they were takes the entry: a load that
    /// imports costs what it imports. With no such map, or for a module other
    /// than user, the map is built again when asked for.</summary>
    internal void NoteImportSet(ModuleManifest module, int fid, string provider)
    {
        if (_runtimeImportMapStamp != _importsStamp || _runtimeImportMapCache is not { } map
            || module.Name != DefaultModuleName)
        {
            NoteImportsChanged();
            return;
        }
        map.Set(UserModuleAtom, fid, ImportedFid(provider, fid));
    }

    /// <summary>A load made <paramref name="manifest"/> the module of its
    /// name, in place of <paramref name="replaced"/> when there was one. The
    /// map built for the tables as they were drops the imports of the one
    /// and takes those of the other. A module that sees user's imports, or
    /// took the place of one that did, has the map built again.</summary>
    internal void NoteModuleCommitted(ModuleManifest manifest, ModuleManifest? replaced)
    {
        if (_runtimeImportMapStamp != _importsStamp || _runtimeImportMapCache is not { } map
            || !manifest.IsExportQualified || replaced is { IsExportQualified: false })
        {
            NoteImportsChanged();
            return;
        }
        if (replaced is null && manifest.Imports.Count == 0) return;
        int atom = AtomTable.Intern(manifest.Name, permanent: true).Id;
        if (replaced is not null)
            foreach (int fid in replaced.Imports.Keys) map.Remove(atom, fid);
        foreach (var (fid, provider) in manifest.Imports)
            map.Set(atom, fid, ImportedFid(provider, fid));
    }

    /// <summary>ADR-015: a load in a goal may have changed what the program
    /// imports. The running query's import map, which resolves a goal built
    /// at run time, is the current one, built again only when an import
    /// table changed, and the meta-call routes the query cached go.</summary>
    internal void RefreshImportMapLive(Activation engine)
    {
        engine.CurrentImportMap = BuildRuntimeImportMap();
        engine.MetaRouteCache = null;
    }

    private static int ImportedFid(string srcModule, int bareFid)
    {
        var (nameAtomId, arity) = FunctorTable.Lookup(bareFid);
        string predName = AtomTable.GetById(nameAtomId)?.Name ?? "";
        return FunctorTable.Intern(AtomTable.Intern(srcModule + "$" + predName, permanent: true).Id, arity);
    }

    private static HashSet<int> ComputeLocalFunctors(
        IEnumerable<Clause> clauses, HashSet<int> publicFunctors)
    {
        var locals = new HashSet<int>();
        foreach (var c in clauses)
        {
            if (!TryExtractHead(c, out string name, out int arity)) continue;
            int fid = FunctorTable.Intern(
                AtomTable.Intern(name, permanent: true).Id, arity);
            if (!publicFunctors.Contains(fid) && !IsGlobalHookFunctor(fid)) locals.Add(fid);
        }
        return locals;
    }

    internal static bool TryExtractHead(Clause clause, out string name, out int arity)
    {
        Term headTerm = clause.Kind == ClauseKind.Rule
            ? ((CompoundTerm)clause.Term).Args[0]
            : clause.Term;
        switch (headTerm)
        {
            case AtomTerm a: name = a.Name; arity = 0; return true;
            case CompoundTerm c: name = c.Functor; arity = c.Args.Length; return true;
            default: name = ""; arity = 0; return false;
        }
    }

    /// <summary>The functor of the predicate <paramref name="clause"/>
    /// defines, as <see cref="TryExtractDefinedHead"/> reads it. A fact or a
    /// rule keeps it in its memo, which the scans over every module's clauses
    /// read: interning each head's name was most of their cost.</summary>
    internal static bool TryDefinedHeadFid(Clause clause, out int fid)
    {
        bool memoized = clause.Kind is ClauseKind.Fact or ClauseKind.Rule;
        if (memoized && clause.HeadFidMemo != 0)
        {
            fid = clause.HeadFidMemo - 1;
            return true;
        }
        if (!TryExtractDefinedHead(clause, out string name, out int arity))
        {
            fid = 0;
            return false;
        }
        fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
        if (memoized) clause.HeadFidMemo = fid + 1;
        return true;
    }

    /// <summary>The indicator of the predicate a clause defines, which for a
    /// grammar rule is not the indicator of its term: <c>greeting --&gt;
    /// [hello]</c> is a <c>--&gt;</c>/2 term that defines <c>greeting/2</c>,
    /// and a pushback rule <c>H, PB --&gt; B</c> defines H's. The static path
    /// keeps the rule untranslated (the compiler applies the flag-aware
    /// transform later), so every registry that answers "which predicates
    /// exist" has to look through it — otherwise a non-terminal runs but is
    /// invisible to current_predicate/1, listing/1 and
    /// predicate_property/2.</summary>
    internal static bool TryExtractDefinedHead(Clause clause, out string name, out int arity)
    {
        if (clause.Kind == ClauseKind.DcgRule
            && clause.Term is CompoundTerm { Args.Length: 2 } rule)
        {
            Term head = rule.Args[0];
            if (head is CompoundTerm { Functor: ",", Args.Length: 2 } pushback)
                head = pushback.Args[0];
            switch (head)
            {
                case AtomTerm a: name = a.Name; arity = 2; return true;
                case CompoundTerm c: name = c.Functor; arity = c.Args.Length + 2; return true;
                default: name = ""; arity = 0; return false;
            }
        }
        return TryExtractHead(clause, out name, out arity);
    }

    // A module that declares each public functor: one of them when several
    // declare it multifile. Null until a load asks. An entry whose module no
    // longer declares the functor is looked for again.
    private Dictionary<int, string>? _publicOwners;

    /// <summary>Refuses the load that would give <paramref name="module"/> a
    /// public predicate another module has: the public namespace is flat across
    /// the loaded modules, and with two owners no goal could run.
    /// <paramref name="multifile"/> answers whether the text being loaded
    /// declares the predicate multifile, and <paramref name="replaces"/>
    /// whether it is the program's where the prelude has it (ADR-059, Arity
    /// amendment).</summary>
    internal void RefuseSecondPublicOwner(string module, IEnumerable<int> publics, Func<int, bool>? multifile,
        Func<int, bool>? replaces = null)
    {
        foreach (int fid in publics)
        {
            if (OtherPublicOwner(module, fid) is not { } other) continue;
            if (other == Prelude.ModuleName && replaces is not null && replaces(fid)) continue;
            if (multifile is not null && multifile(fid)
                && DeclaresMultifile(_modules[other], other, fid)) continue;
            throw new InvalidOperationException(SecondPublicOwner(module, other, fid));
        }
    }

    internal static string SecondPublicOwner(string module, string other, int fid)
    {
        var (atomId, arity) = FunctorTable.Lookup(fid);
        string pi = (AtomTable.GetById(atomId)?.Name ?? "?") + "/" + arity;
        string refused = module == DefaultModuleName ? "this text" : $"module '{module}'";
        return $"{pi} is declared public in module '{other}' already, so {refused} was not loaded. "
            + "Make it public in one of them, or declare it multifile in both";
    }

    /// <summary>The module that declares <paramref name="fid"/> public, or null.</summary>
    internal string? PublicOwner(int fid) => OtherPublicOwner("", fid);

    /// <summary>What a text without a module directive declares public and a linked
    /// file without <c>module/2</c> has public already is the text's own (ADR-056,
    /// amendment): the linked code goes on calling the linked one. Those a text
    /// declares <paramref name="multifile"/> are added to instead.</summary>
    internal void KeepOwnOverLinked(HashSet<int> publics, Func<int, bool> multifile)
        => publics.RemoveWhere(fid => OtherPublicOwner(DefaultModuleName, fid) is { } other
            && _modules[other] is { Linked: true, IsExportQualified: false }
            && !multifile(fid));

    private string? OtherPublicOwner(string module, int fid)
    {
        if (_publicOwners is null)
        {
            _publicOwners = new Dictionary<int, string>();
            foreach (var (name, manifest) in _modules)
                foreach (int f in manifest.PublicFunctors) _publicOwners[f] = name;
        }
        if (!_publicOwners.TryGetValue(fid, out string? owner)) return null;
        if (owner != module && _modules.TryGetValue(owner, out ModuleManifest? m)
            && m.PublicFunctors.Contains(fid)) return owner;
        string? prelude = null;
        foreach (var (name, manifest) in _modules)
            if (name != module && manifest.PublicFunctors.Contains(fid))
            {
                if (name != Prelude.ModuleName) return name;
                prelude = name;
            }
        return prelude;
    }

    internal void NotePublicOwner(string module, int fid)
    {
        if (_publicOwners is not null) _publicOwners[fid] = module;
    }

    /// <summary>Throws if more than one module declares the same functor
    /// public. A load that would bring that about was refused
    /// (<see cref="RefuseSecondPublicOwner"/>).</summary>
    private void ValidatePublicUniqueness()
    {
        // The answer is a function of the modules' declarations, and every
        // change of one advances the derivation generation before the next
        // setup (InvalidatePersistent, AdoptLoads): a query that follows no
        // such change has nothing to check.
        if (_publicsUniqueAtGen == _derivationGen) return;
        PublicUniquenessChecks++;
        var owner = new Dictionary<int, string>();
        foreach (var (name, manifest) in _modules)
        {
            foreach (int fid in manifest.PublicFunctors)
            {
                if (owner.TryGetValue(fid, out var other))
                {
                    // ADR-059: a prelude predicate the program redefined is
                    // the program's, and the prelude's declaration of it is
                    // not a second one.
                    if (_redefinedFunctors.Contains(fid)
                        && (other == Prelude.ModuleName || name == Prelude.ModuleName))
                    {
                        if (other == Prelude.ModuleName) owner[fid] = name;
                        continue;
                    }
                    // Multifile escape hatch: if both the
                    // already-owning module and the current one declare
                    // the functor :- multifile, the duplicate is
                    // intentional. Each module's clauses live
                    // independently; the linker concatenates them as if
                    // they came from one source.
                    bool bothMultifile =
                        DeclaresMultifile(_modules[other], other, fid)
                        && DeclaresMultifile(manifest, name, fid);
                    if (bothMultifile) continue;

                    var (atomId, arity) = FunctorTable.Lookup(fid);
                    string functorName = AtomTable.GetById(atomId)?.Name ?? "?";
                    throw new InvalidOperationException(
                        $"Functor {functorName}/{arity} is declared :- public in both "
                        + $"module '{other}' and module '{name}'. Public predicates must "
                        + "be unique across the engine (unless both modules also "
                        + "declare it :- multifile).");
                }
                owner[fid] = name;
            }
        }
        _publicsUniqueAtGen = _derivationGen;
    }

    private int _publicsUniqueAtGen = -1;

    /// <summary>Setups that checked the publics of every module. For tests.</summary>
    internal long PublicUniquenessChecks;

    // A modern module records the declaration under its own predicate.
    internal static bool DeclaresMultifile(ModuleManifest m, string module, int fid)
        => m.MultifileFunctors.Contains(fid)
           || (m.OwnsDynamics && m.MultifileFunctors.Contains(MangleFunctor(module, fid)));

    /// <summary>The answer the activation holds: the values of the query's
    /// variables <paramref name="varNames"/>, read from
    /// <paramref name="varHeapIndices"/>, and its residual goals, from
    /// <paramref name="residuesCell"/> when <see cref="ProjectResidues"/> gave
    /// one. A variable left unbound reads as the variable of the query it
    /// is.</summary>
    private static Solution BuildSolution(
        List<string> varNames, int[] varHeapIndices, Activation engine,
        bool isLast = false,
        PrologEngine? host = null,
        int residuesCell = -1)
    {
        int limit = host?.AnswerMaterializeLimit ?? 0;
        var names = AnswerVarNames.Of(engine, varNames, varHeapIndices);
        var bindings = new Dictionary<string, Term>(varNames.Count);
        var rootAddrs = new Dictionary<string, int>(varNames.Count);
        for (int i = 0; i < varNames.Count; i++)
        {
            bindings[varNames[i]] = TermReader.Materialize(
                engine, varHeapIndices[i], limit, names);
            // Record the value's root-node address — the address a cyclic
            // term's _C{addr} marker carries when it cycles back to the root,
            // so the REPL can display the cycle as the variable itself.
            int addr = engine.Deref(varHeapIndices[i]);
            Cell c = engine.GetHeap(addr);
            int root = c.Tag switch
            {
                Tag.Lis or Tag.Str => c.AsHeapIndex,
                Tag.Functor => addr,
                _ => -1,
            };
            if (root >= 0) rootAddrs[varNames[i]] = root;
        }
        Residues residues = residuesCell >= 0
            ? ReadResidues(engine, varNames, varHeapIndices, residuesCell, names, host)
            : Residues.Empty;
        return new Solution(success: true, bindings: bindings, isLast: isLast, engine: host,
            valueRootAddresses: rootAddrs, residues: residues);
    }

    private static readonly int AnswerResiduesFunctorId =
        FunctorTable.Intern(AtomTable.Intern("$answer_residues", permanent: true).Id, 2);

    /// <summary>An answer's residual goals (<see cref="Solution.Residues"/>):
    /// '$answer_residues'/2 run once over the query's variables, between the
    /// answer and the host reading it. Returns the cell they are in, or -1:
    /// with no attributed variable in the activation there are none, in O(1).
    /// Not a goal of the query's clause, where it would keep the query's
    /// frame from the last call of the user's goal. Its choice points go; its
    /// bindings stay on the trail, and the next answer's backtracking undoes
    /// them. A ball from a projection hook is the query's, past any catch/3
    /// of the goal.</summary>
    private int ProjectResidues(BytecodeInterpreter interp,
        Shumway.Core.ProgramView program, Activation engine, int[] varHeapIndices)
    {
        if (engine.AttrRecordCount == 0) return -1;
        int n = varHeapIndices.Length;
        int r = engine.AllocateHeapUnbound();
        Cell vars = Cell.Atom(AtomTable.EmptyListId);
        if (n > 0)
        {
            int start = engine.AllocateHeap(2 * n);
            for (int i = 0; i < n; i++)
            {
                engine.SetHeap(start + 2 * i, Cell.Ref(varHeapIndices[i]));
                engine.SetHeap(start + 2 * i + 1, i + 1 < n
                    ? Cell.Lis(start + 2 * i + 2)
                    : Cell.Atom(AtomTable.EmptyListId));
            }
            vars = Cell.Lis(start);
        }
        int goal = engine.AllocateHeap(3);
        engine.SetHeap(goal, Cell.Functor(AnswerResiduesFunctorId));
        engine.SetHeap(goal + 1, vars);
        engine.SetHeap(goal + 2, Cell.Ref(r));

        EnterRun(engine);
        Shumway.Core.StreamRegistry? streams = engine.Streams;
        Activation? outer = streams?.Running;
        if (streams is not null) streams.Running = engine;
        // r is held here across the run: the collector stands down for it, as
        // for the wakeup drain's goal.
        engine.EnterGcInhibit();
        bool completed = false;
        try
        {
            interp.SolveOnceBetweenAnswers(program, Cell.Str(goal));
            completed = true;
            return r;
        }
        catch (Exception ex) when (IsError(ex))
        {
            throw new ShumwayPrologException(BallOf(ex, engine, out _), ex);
        }
        finally
        {
            engine.ExitGcInhibit();
            if (streams is not null) streams.Running = outer;
            LeaveRun(completed);
        }
    }

    /// <summary>The residual goals '$answer_residues'/2 left in
    /// <paramref name="residuesCell"/>: <c>[]</c> when there are none, else
    /// <c>r(Os, Cs, Gs)</c>, the goals Gs over the copies Cs of the answer's
    /// variables Os. A copy reads as the variable it was copied from. With
    /// them go the bindings that hold their variables
    /// (<see cref="Residues.Bindings"/>). Read whole, past the display's
    /// limit: a later query calls them.</summary>
    private static Residues ReadResidues(Activation engine, List<string> varNames,
        int[] varHeapIndices, int residuesCell, AnswerVarNames? names, PrologEngine? host)
    {
        int addr = engine.Deref(residuesCell);
        Cell c = engine.GetHeap(addr);
        if (c.Tag is not (Tag.Str or Tag.Functor)) return Residues.Empty;
        int f = c.Tag == Tag.Str ? c.AsHeapIndex : addr;
        names ??= new AnswerVarNames();
        var original = new Dictionary<int, int>();
        int os = engine.Deref(f + 1), cs = engine.Deref(f + 2);
        while (engine.GetHeap(os) is { Tag: Tag.Lis } oc && engine.GetHeap(cs) is { Tag: Tag.Lis } cc)
        {
            int o = engine.Deref(oc.AsHeapIndex), k = engine.Deref(cc.AsHeapIndex);
            if (engine.GetHeap(k).Tag is Tag.Ref or Tag.AttVar)
            {
                names.Alias(k, names.NameOf(o));
                original[k] = o;
            }
            os = engine.Deref(oc.AsHeapIndex + 1);
            cs = engine.Deref(cc.AsHeapIndex + 1);
        }
        var goals = new List<Term>();
        for (int gs = engine.Deref(f + 3); engine.GetHeap(gs) is { Tag: Tag.Lis } gc;
             gs = engine.Deref(gc.AsHeapIndex + 1))
            goals.Add(TermReader.Materialize(engine, gc.AsHeapIndex, 0, names));
        if (goals.Count == 0) return Residues.Empty;

        // The answer's variables the goals hold. A binding whose value holds
        // one goes along, and then the variables of its value count as well,
        // until no other binding joins: K = g(W) goes with L = [A, W] when A
        // is constrained, or in the next query K would no longer be g of the
        // W in L.
        var held = new HashSet<int>();
        var inGoals = new HashSet<int>();
        UnboundCellsOf(engine, f + 3, inGoals);
        foreach (int v in inGoals) held.Add(original.TryGetValue(v, out int o) ? o : v);
        var cellsOf = new HashSet<int>?[varNames.Count];
        for (int i = 0; i < varNames.Count; i++)
        {
            int at = engine.Deref(varHeapIndices[i]);
            // A variable left as it was goes by name, in the goals.
            if (engine.GetHeap(at).Tag is Tag.Ref or Tag.AttVar && names.NameOf(at) == varNames[i])
                continue;
            var cells = new HashSet<int>();
            UnboundCellsOf(engine, varHeapIndices[i], cells);
            if (cells.Count > 0) cellsOf[i] = cells;
        }
        var carried = new bool[varNames.Count];
        for (bool grew = true; grew;)
        {
            grew = false;
            for (int i = 0; i < varNames.Count; i++)
            {
                if (carried[i] || cellsOf[i] is not { } cells || !cells.Overlaps(held)) continue;
                carried[i] = true;
                held.UnionWith(cells);
                grew = true;
            }
        }
        var bindings = new Dictionary<string, Term>();
        for (int i = 0; i < varNames.Count; i++)
            if (carried[i])
                bindings[varNames[i]] = TermReader.Materialize(engine, varHeapIndices[i], 0, names);
        return new Residues(goals, bindings, new HashSet<string>(varNames), host?.Operators);
    }

    /// <summary>Adds the unbound cells of the term at <paramref name="heapIdx"/>
    /// to <paramref name="into"/>. Explicit stack, and each compound once, so
    /// a deep or a cyclic term ends.</summary>
    private static void UnboundCellsOf(Activation engine, int heapIdx, HashSet<int> into)
    {
        var seen = new HashSet<int>();
        var work = new List<int> { heapIdx };
        while (work.Count > 0)
        {
            int addr = engine.Deref(work[^1]);
            work.RemoveAt(work.Count - 1);
            Cell cell = engine.GetHeap(addr);
            switch (cell.Tag)
            {
                case Tag.Ref:
                case Tag.AttVar:
                    into.Add(addr);
                    break;
                case Tag.Str:
                case Tag.Functor:
                {
                    int f = cell.Tag == Tag.Str ? cell.AsHeapIndex : addr;
                    if (!seen.Add(f)) break;
                    var (_, arity) = FunctorTable.Lookup(engine.GetHeap(f).AsFunctorId);
                    for (int i = 0; i < arity; i++) work.Add(f + 1 + i);
                    break;
                }
                case Tag.Lis:
                    if (!seen.Add(cell.AsHeapIndex)) break;
                    work.Add(cell.AsHeapIndex);
                    work.Add(cell.AsHeapIndex + 1);
                    break;
                case Tag.Pstr:
                    if (seen.Add(addr)) work.Add(engine.GetPstrTailIndex(addr));
                    break;
            }
        }
    }

    /// <summary><paramref name="goal"/> with the bindings and the goals of
    /// <paramref name="posted"/> ahead of it. A variable of theirs that the
    /// answer they come from named joins <paramref name="varNames"/>; one it
    /// did not name is the engine's, local to this query, and takes another
    /// name if the goal uses its own.</summary>
    private static Term PrependResidues(Residues posted, Term goal, List<string> varNames,
        HashSet<string> seen)
    {
        List<Term> calls = posted.ToCall();
        var inGoals = new List<string>();
        var inGoalsSeen = new HashSet<string>();
        foreach (Term g in calls) CollectVariables(g, inGoals, inGoalsSeen);
        Dictionary<string, string>? rename = null;
        foreach (string name in inGoals)
        {
            if (posted.IsQueryVariable(name))
            {
                if (seen.Add(name)) varNames.Add(name);
                continue;
            }
            if (!seen.Contains(name)) continue;
            string fresh = name;
            do fresh += "_"; while (seen.Contains(fresh) || inGoalsSeen.Contains(fresh));
            (rename ??= new())[name] = fresh;
        }
        // Taken, so the residual goals' own cell is named apart from them.
        foreach (string name in inGoals)
            seen.Add(rename is not null && rename.TryGetValue(name, out string? to) ? to : name);
        Term conj = goal;
        for (int i = calls.Count - 1; i >= 0; i--)
        {
            Term g = calls[i];
            if (rename is not null) g = ResidualProjection.SubstituteVarNames(g, rename);
            conj = new CompoundTerm(",", new[] { g, conj });
        }
        return conj;
    }

    // Explicit stack: a query, or a residual goal, nests as deep as its data.
    private static void CollectVariables(Term term, List<string> order, HashSet<string> seen)
    {
        if (term is VarTerm only)
        {
            if (only.Name != "_" && seen.Add(only.Name)) order.Add(only.Name);
            return;
        }
        if (term is not CompoundTerm) return;
        var pending = new Stack<Term>();
        pending.Push(term);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case VarTerm v when v.Name != "_":
                    if (seen.Add(v.Name)) order.Add(v.Name);
                    break;
                case CompoundTerm c:
                    for (int i = c.Args.Length - 1; i >= 0; i--) pending.Push(c.Args[i]);
                    break;
            }
        }
    }
}
