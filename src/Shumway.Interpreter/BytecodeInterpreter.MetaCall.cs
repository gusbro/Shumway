using Shumway.Core;

namespace Shumway.Interpreter;

public sealed partial class BytecodeInterpreter
{
    /// <summary>Runs any <c>verify_attributes</c> wakeups queued by a
    /// just-completed unification. Checked at every goal
    /// boundary — Call / Execute / CallBuiltin / Proceed. The
    /// <c>'$wakeup_attributes'/1</c> driver runs in the *live* engine
    /// (via <see cref="RunGoalInEngine"/>) so the hooks observe the real
    /// attributed variables. Returns false when a hook — or a goal it
    /// returned — failed, which the caller turns into a backtrack so the
    /// triggering unification fails. A no-op (returns true) when nothing
    /// is queued, the overwhelmingly common case.
    ///
    /// <para>split into an aggressively-inlined guard over a
    /// NoInlining slow body (the <see cref="Activation.FlushWakeupsForIlCut"/>
    /// precedent), so the 12 goal-boundary call sites pay only the inline
    /// queue-count check when nothing is queued instead of a call into a
    /// method too large to inline.</para></summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool FlushPendingWakeups(ProgramView code)
        => !_engine.HasPendingWakeups || FlushPendingWakeupsSlow(code);

    private int _drainCleanupsFid = -1;

    /// <summary>Runs the setup_call_cleanup drain (<c>'$drain_cleanups'/0</c>)
    /// when the engine has enqueued cleanups from a teardown path (an external
    /// cut, an exception unwinding from below, query end). Modelled on
    /// <see cref="FlushPendingWakeups"/>: a nested once-driver over a fixed goal,
    /// registers + B snapshotted and restored. A Cleanup exception propagates out
    /// as a normal exception (SWI semantics). Cheap no-op when nothing pends.</summary>
    private void FlushPendingCleanups(ProgramView code)
    {
        if (!_engine.HasPendingCleanups) return;
        FlushPendingCleanupsSlow(code);
    }

    /// <summary>Goes on at the recovery goal of the catch/3 the machine was
    /// unwound to, after the cleanups of the scopes the exception left: the
    /// recovery goal finds closed what they close.</summary>
    public InterpreterResult RunRecovery(ProgramView code, int address)
    {
        _engine.SetPc(address);
        FlushPendingCleanups(code);
        return Run(code, address);
    }

    /// <summary>ADR-035 D5+: the debugger moved P. A move back may have left
    /// scopes of setup_call_cleanup/3, whose cleanups run before the goal it
    /// moved to.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void RunRewoundCleanups()
    {
        if (!_engine.HasPendingCleanups) return;
        _engine.DebugClauseEntryHeld = true;
        try { FlushPendingCleanupsSlow(_engine.GetProgramView()); }
        finally { _engine.DebugClauseEntryHeld = false; }
    }

    /// <summary>setup_call_cleanup/3 teardown: enqueue every still-live handler
    /// (the query is over, or the caller stopped asking with choice points still
    /// live) and run their cleanups. Called from the query driver's finally. A
    /// Cleanup exception propagates out as a normal exception (SWI).</summary>
    public void RunTeardownCleanups(ProgramView code)
    {
        if (!_engine.HasCleanupHandlers && !_engine.HasPendingCleanups) return;
        _engine.BeginTeardown();
        _engine.FireAllRemainingCleanups();
        FlushPendingCleanups(code);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void FlushPendingCleanupsSlow(ProgramView code)
    {
        if (_drainCleanupsFid < 0)
            _drainCleanupsFid = Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern("$drain_cleanups", permanent: true).Id, 0);
        var addrs = _engine.CurrentFunctorAddresses;
        if (addrs is null || !addrs.TryGetValue(_drainCleanupsFid, out int drainAddr))
            return;   // prelude not linked into this query — leave pending

        int regCount = _engine.RegisterCount;
        Cell[] savedRegs = new Cell[regCount];
        for (int i = 0; i < regCount; i++) savedRegs[i] = _engine.GetRegister(i);
        int savedB = _engine.B;

        // Each drain runs the entries queued when it began; a scope its
        // cleanups discard is queued anew and run by the next round, or at
        // once by a cut inside the cleanup.
        _engine.HoldCells(savedRegs, regCount);
        try
        {
            while (_engine.BeginCleanupDrain())
            {
                bool ok;
                try { ok = RunGoalInEngine(code, drainAddr); }
                finally { _engine.EndCleanupDrain(); }
                if (ok && _engine.B > savedB) _engine.Cut(savedB);   // once-semantics
            }
        }
        finally { _engine.ReleaseCells(); }
        for (int i = 0; i < regCount; i++) _engine.SetRegister(i, savedRegs[i]);
    }

    // ---------- ADR-049: the wake interrupt ----------
    // The core (frame, batch, driver entry, WakeReturn) lives on the
    // Activation so Tier-1 region boundaries can fire the same interrupt;
    // this side keeps the interpreter's own concerns: the arity-by-address
    // map for Call/Execute operands, and the drain fallback for a query
    // with no linked driver.

    /// <summary>Alias of <see cref="Activation.WakeReturnCp"/> for the
    /// dispatch loop's CP-jump sites.</summary>
    public const int WakeReturnCp = Shumway.Core.Activation.WakeReturnCp;

    private const int WakeClear = 0, WakeEntered = 1, WakeFailed = -1;

    // arity-by-entry-address, derived lazily from CurrentFunctorAddresses —
    // the Call/Execute operand is an address, and the interrupt needs the
    // callee's arity to know which registers are live. An address two
    // functors share maps to -1 (ambiguous → the drain fallback).
    private System.Collections.Generic.Dictionary<int, int>? _arityByAddress;
    private object? _arityMapSource;

    private int ArityOfTarget(int target)
    {
        var addrs = _engine.CurrentFunctorAddresses;
        if (addrs is null) return -1;
        if (_arityByAddress is null || !ReferenceEquals(_arityMapSource, addrs))
        {
            var map = new System.Collections.Generic.Dictionary<int, int>(addrs.Count);
            foreach (var kv in addrs)
            {
                (_, int ar) = FunctorTable.Lookup(kv.Key);
                map[kv.Value] = map.TryGetValue(kv.Value, out int seen) && seen != ar
                    ? -1 : ar;
            }
            _arityByAddress = map;
            _arityMapSource = addrs;
        }
        return _arityByAddress.TryGetValue(target, out int a) ? a : -1;
    }

    /// <summary>The interrupt. Returns <see cref="WakeClear"/> when there is
    /// nothing to run (cleared, or the fallback drain succeeded) — the caller
    /// proceeds; <see cref="WakeEntered"/> when P now points at the driver —
    /// the caller breaks into the dispatch loop; <see cref="WakeFailed"/>
    /// when the fallback drain failed — the caller backtracks. The fallback
    /// (a query with no linked driver, or an unknowable arity) is the
    /// pre-ADR-049 nested drain with its once-semantics.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    /// <summary>ADR-049 point 11: a return ends the stretch of unifications
    /// when it leaves a scope (the answer, a sub-run, the wake driver) or
    /// enters compiled code that wakes at its own returns rather than at
    /// every goal. Otherwise the stretch continues in the caller, whose next
    /// goal wakes.</summary>
    private bool ReturnWakes(int returnPc)
        => returnPc < 0
           || (Activation.IsResumeMarker(returnPc) && !CompiledCodeWakesAt(returnPc));

    private bool CompiledCodeWakesAt(int marker)
        => Tier1Dispatcher is { } t && t.CompiledCodeWakesAt(Activation.DecodeResumeMarker(marker).FunctorId);

    /// <summary>ADR-049: whether the arithmetic goal that starts at
    /// <paramref name="pc"/> (its a_eval_push run up to the a_eval_is or
    /// a_eval_cmp) reads an unbound operand. <paramref name="liveRegs"/> covers
    /// the argument registers live across it: its X operands and an is/2
    /// target in an X register.</summary>
    private bool ArithGoalWaits(in ProgramView code, byte[] codeArr, int pc, out int liveRegs)
    {
        liveRegs = 0;
        bool waits = false;
        for (int p = pc; ;)
        {
            var op = (Opcode)codeArr[p];
            if (op == Opcode.AEvalPush)
            {
                int kind = ReadI32(code, codeArr, p + 1), val = ReadI32(code, codeArr, p + 5);
                if (kind == 3) liveRegs = Math.Max(liveRegs, val + 1);
                waits |= Shumway.Builtins.ArithEvalStack.OperandUnbound(_engine, kind, val);
                p += 9;
            }
            else if (op is Opcode.AEvalBin or Opcode.AEvalUn) p += 5;
            else
            {
                if (op == Opcode.AEvalIs && ReadI32(code, codeArr, p + 1) == 3)
                    liveRegs = Math.Max(liveRegs, ReadI32(code, codeArr, p + 5) + 1);
                return waits;
            }
        }
    }

    /// <summary>The argument registers live across a fused arithmetic op
    /// (a_int_bin, a_int_cmp): its X operands, and its target when it unifies
    /// with an X register. <paramref name="packed"/> = aKind | bKind &lt;&lt; 8 |
    /// tKind &lt;&lt; 16.</summary>
    private static int FusedLiveRegs(int packed, int aVal, int bVal, int tVal)
    {
        int live = 0;
        if ((packed & 0xFF) == 3) live = Math.Max(live, aVal + 1);
        if (((packed >> 8) & 0xFF) == 3) live = Math.Max(live, bVal + 1);
        if (((packed >> 16) & 0xFF) == 3) live = Math.Max(live, tVal + 1);
        return live;
    }

    private int WakeBoundary(ProgramView code, int arity, int resumePc)
    {
        Shumway.Core.Profiler.Note("wakeup_flush");
        if (_engine.TryWakeInterrupt(arity, resumePc)) return WakeEntered;
        if (!_engine.HasPendingWakeups) return WakeClear;   // hookless: cleared
        return FlushPendingWakeupsSlow(code) ? WakeClear : WakeFailed;
    }

    private void WakeReturn() => _engine.WakeReturn();

    /// <summary>Cold body of <see cref="FlushPendingWakeups"/> — only reached
    /// when wakeups are actually queued.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool FlushPendingWakeupsSlow(ProgramView code)
    {
        Shumway.Core.Profiler.Note("wakeup_flush");
        if (!_engine.HasAnyAttributeHook && !_engine.PendingWakeupsHaveLazy)
        {
            // No attribute-unification hook of any shape is linked — neither a
            // per-module verify_attributes/3 or /4 nor a bare one — so attributed
            // variables stay hookless (the foundation). Native '$lazy' entries
            // are exempt: their goal runs without any Prolog hook.
            _engine.ClearPendingWakeups();
            return true;
        }

        // The wakeup processing clobbers X registers and may push choice
        // points; snapshot the registers and the CP level so the goal
        // boundary we resume into is left exactly as it was.
        int regCount = _engine.RegisterCount;
        Cell[] savedRegs = new Cell[regCount];
        for (int i = 0; i < regCount; i++) savedRegs[i] = _engine.GetRegister(i);
        int savedB = _engine.B;

        bool ok = _engine.TryGetWakeDriverAddress(out int driverAddr)
            ? RunWakeDriver(code, driverAddr)
            : RunWakeups(code);

        if (ok && _engine.B > savedB) _engine.Cut(savedB);   // once-semantics
        for (int i = 0; i < regCount; i++) _engine.SetRegister(i, savedRegs[i]);
        return ok;
    }

    /// <summary>The whole batch as one goal of the wake driver, so that a
    /// hook that fails backtracks into the choice points an earlier item of
    /// the batch left before the drain gives up: a goal queued behind the
    /// hooks leaves one, as <c>append/3</c> does to go on with its split
    /// (docs/design/builtin-continues-after-wakeups.md). Run item by item,
    /// the drain failed with those choice points still standing, and the
    /// caller's backtrack resumed them with the drain gone.</summary>
    private bool RunWakeDriver(ProgramView code, int driverAddr)
    {
        // The caller holds the registers it saved, heap cells, across the run.
        _engine.EnterGcInhibit();
        try
        {
            _engine.SetRegister(0, _engine.TakeWakeBatchList());
            return RunGoalInEngine(code, driverAddr);
        }
        finally
        {
            _engine.ExitGcInhibit();
        }
    }

    /// <summary>Drains the wakeup queue: for each batch, runs
    /// every module's <c>verify_attributes/4</c> hook, then every goal
    /// the hooks returned — all in the live engine. A hook's goal can
    /// unify further attributed variables and queue more wakeups, so the
    /// queue is drained in a loop.</summary>
    private bool RunWakeups(ProgramView code)
    {
        // The drain holds heap indices (the goals-variable slot, the built
        // verify_attributes goal) in C# locals across meta-calls, which reach
        // safe points. Collection has to stand down for the region, not for the
        // rest of the query the way the old attvar bail did.
        _engine.EnterGcInhibit();
        try
        {
            return RunWakeupsInhibited(code);
        }
        finally
        {
            _engine.ExitGcInhibit();
        }
    }

    private bool RunWakeupsInhibited(ProgramView code)
    {
        while (_engine.HasPendingWakeups)
        {
            var batch = _engine.TakePendingWakeups();
            for (int n = 0; n < batch.Count; n++)
                Shumway.Core.Profiler.Note("wakeup_hook_run");
            // All modules' hooks run first, then every returned goal —
            // the SICStus/Scryer ordering, so each hook sees the
            // pre-goal state.
            var goalLists = new Cell[batch.Count];
            for (int i = 0; i < batch.Count; i++)
            {
                var (moduleId, attrValueIdx, otherIdx) = batch[i];
                if (moduleId == Shumway.Core.Activation.LazyAttrModuleId)
                {
                    // Native '$lazy' — the attribute value is the goal. No
                    // verify_attributes hook exists or is wanted; hand the
                    // goal straight to the run-goals pass, which fires it
                    // after the binding, like a frozen goal.
                    int c = _engine.AllocateHeap(2);
                    _engine.SetHeap(c, Shumway.Core.Cell.Ref(attrValueIdx));
                    _engine.SetHeap(c + 1,
                        Shumway.Core.Cell.Atom(Shumway.Core.AtomTable.EmptyListId));
                    goalLists[i] = Shumway.Core.Cell.Lis(c);
                    continue;
                }
                // ADR-040 — resolve this module's hook per module: its own
                // verify_attributes/3 (Scryer style) or /4 (module-local first,
                // bare fallback). Two dialects' libraries each own their hook.
                int v3 = _engine.Verify3FunctorId(moduleId);
                int v4 = v3 >= 0 ? -1 : _engine.Verify4FunctorId(moduleId);
                int goalsVarIdx = _engine.AllocateHeapUnbound();
                Cell verifyGoal;
                int proxy = -1;
                if (v3 >= 0)
                    verifyGoal = BuildVerify3Goal(v3, moduleId, attrValueIdx, otherIdx, goalsVarIdx,
                        out proxy);
                else if (v4 >= 0)
                    verifyGoal = BuildVerifyGoal(v4, moduleId, attrValueIdx, otherIdx, goalsVarIdx);
                else
                {
                    // This module is hookless — nothing to run; the bind already
                    // happened. Leave Goals unbound (RunGoalList treats it as empty).
                    goalLists[i] = Cell.Ref(goalsVarIdx);
                    continue;
                }
                if (!MetaCallInEngine(code, verifyGoal)) return false;
                if (proxy >= 0) _engine.SettleWakeProxy(proxy, otherIdx);
                goalLists[i] = Cell.Ref(goalsVarIdx);
            }
            for (int i = 0; i < batch.Count; i++)
            {
                // A hook's goals run in its attribute's module (ADR-056); a
                // lazy goal already carries the module it was written in.
                int moduleId = batch[i].Item1;
                if (!RunGoalList(code, goalLists[i],
                        moduleId == Shumway.Core.Activation.LazyAttrModuleId ? -1 : moduleId))
                    return false;
            }
        }
        return true;
    }

    /// <summary>Builds <c>verify_attributes(Module, AttrValue, Value,
    /// Goals)</c> on the heap and returns the goal cell. <c>Goals</c> is
    /// the fresh variable at <paramref name="goalsVarIdx"/> the hook
    /// binds to its returned goal list.</summary>
    private Cell BuildVerifyGoal(int v4Functor, int moduleId, int attrValueIdx, int otherIdx, int goalsVarIdx)
    {
        int f = _engine.AllocateHeap(5);
        _engine.SetHeap(f,     Cell.Functor(v4Functor));
        _engine.SetHeap(f + 1, Cell.Atom(moduleId));
        _engine.SetHeap(f + 2, Cell.Ref(attrValueIdx));
        _engine.SetHeap(f + 3, Cell.Ref(otherIdx));
        _engine.SetHeap(f + 4, Cell.Ref(goalsVarIdx));
        return Cell.Str(f);
    }

    /// <summary>Builds the Scryer-style hook
    /// <c>Module:verify_attributes(ProxyVar, Value, Goals)</c> for a module whose
    /// hook is <c>verify_attributes/3</c> (functor id <paramref name="v3Functor"/>).
    /// The hook reads the variable's attributes itself (via <c>get_atts</c>), so we
    /// hand it a fresh attributed variable carrying the same value the module had on
    /// the now-bound variable (snapshotted at <paramref name="attrValueIdx"/> before
    /// the bind). <c>Value</c> is the term the variable was bound to.
    ///
    /// <para>Limitation: attribute writes the hook makes to ProxyVar do not stick
    /// (the real variable is already bound) — the deferred-wakeup design cannot run
    /// the hook before the bind. Hooks that only read attributes and return Goals
    /// (the common case) work; ones that narrow the bound variable's own attributes
    /// in-place do not.</para></summary>
    private Cell BuildVerify3Goal(
        int v3Functor, int moduleId, int attrValueIdx, int otherIdx, int goalsVarIdx,
        out int proxy)
    {
        proxy = _engine.AllocateHeapUnbound();
        _engine.PutAttr(proxy, moduleId, attrValueIdx);
        int f = _engine.AllocateHeap(4);
        _engine.SetHeap(f,     Cell.Functor(v3Functor));
        _engine.SetHeap(f + 1, Cell.Ref(proxy));
        _engine.SetHeap(f + 2, Cell.Ref(otherIdx));
        _engine.SetHeap(f + 3, Cell.Ref(goalsVarIdx));
        return Cell.Str(f);
    }

    /// <summary>Meta-calls every goal in a hook's returned list, in
    /// order. An unbound or empty list runs nothing; a non-list term is
    /// a malformed hook result and fails.</summary>
    private bool RunGoalList(ProgramView code, Cell listCell, int moduleId)
    {
        Cell cursor = DerefCell(listCell);
        while (cursor.Tag == Tag.Lis)
        {
            int headIdx = cursor.AsHeapIndex;
            Cell goal = _engine.GetHeap(headIdx);
            if (moduleId >= 0)
            {
                int q = _engine.AllocateHeap(3);
                _engine.SetHeap(q, Cell.Functor(ColonFunctorId));
                _engine.SetHeap(q + 1, Cell.Atom(moduleId));
                _engine.SetHeap(q + 2, goal.Tag == Tag.AttVar ? Cell.Ref(headIdx) : goal);
                goal = Cell.Str(q);
            }
            if (!MetaCallInEngine(code, goal)) return false;
            cursor = DerefCell(_engine.GetHeap(headIdx + 1));
        }
        // [] or an unbound tail → no (more) goals; anything else is malformed.
        return cursor.Tag == Tag.Ref
            || cursor.Tag == Tag.AttVar
            || (cursor.Tag == Tag.Atom && cursor.AsAtomId == AtomTable.EmptyListId);
    }

    /// <summary>Runs one goal term in the live engine. Handles the
    /// <c>true</c> / <c>fail</c> constants; a control construct, a
    /// conjunction included, runs through <c>'$wake_call'/1</c>; any other
    /// goal is dispatched as a plain call — a builtin runs directly, a
    /// user/prelude predicate runs via <see cref="RunGoalInEngine"/>. An
    /// undefined predicate raises an existence error.</summary>
    private bool MetaCallInEngine(ProgramView code, Cell goal)
    {
        goal = DerefCell(goal);
        int functorId;
        int argBase;
        int arity;
        switch (goal.Tag)
        {
            case Tag.Atom:
                functorId = FunctorTable.Intern(goal.AsAtomId, 0);
                arity = 0;
                argBase = -1;
                break;
            case Tag.Str:
                int fIdx = goal.AsHeapIndex;
                functorId = _engine.GetHeap(fIdx).AsFunctorId;
                (_, arity) = FunctorTable.Lookup(functorId);
                argBase = fIdx + 1;
                break;
            case Tag.Lis or Tag.Pstr when Shumway.Core.MetaBodyConvert.ListGoalArguments(
                _engine, goal, out argBase):
                functorId = FunctorTable.Intern(Shumway.Core.MetaBodyConvert.ListGoalAtomId, 2);
                arity = 2;
                break;
            case Tag.Ref:
            case Tag.AttVar:
                // Named, like every other meta-call error: the ball carried
                // an unbound context, which tells a catcher nothing.
                { var ie = new PrologRuntimeException("instantiation_error");
                  ie.StampBuiltin("call", 1); throw ie; }
            default:
                // The culprit rides along so the ISO ball reads
                // type_error(callable, 1), not an anonymous slot.
                { var ce = new PrologRuntimeException(
                      "type_error", "callable", _engine, goal);
                  ce.StampBuiltin("call", 1); throw ce; }
        }

        if (functorId == TrueFunctorId) return true;
        if (functorId == FailFunctorId) return false;

        // A control construct has no predicate of its own — dispatching it
        // below reported existence_error((;)/2) for a frozen disjunction.
        // Route it through the prelude's '$wake_call'/1, whose body is
        // call(G): the full meta-call machinery, which also gives the goal
        // its own cut barrier — `!` inside a woken goal commits no further
        // than the goal, exactly as inside call/1. A conjunction too: run
        // here goal by goal, each once, (member(X, [1,2]), X > 1) failed,
        // and its §7.8.3 check is call/1's, made once at that boundary.
        if (functorId == ConjFunctorId
            || functorId == DisjFunctorId || functorId == ArrowFunctorId
            || functorId == SoftArrowFunctorId || functorId == NegFunctorId
            || functorId == NotFunctorId || functorId == CutFunctorId)
        {
            int w = _engine.AllocateHeap(2);
            _engine.SetHeap(w, Cell.Functor(WakeCallFunctorId));
            _engine.SetHeap(w + 1, goal);
            return MetaCallInEngine(code, Cell.Str(w));
        }

        // Plain goal: load X0..X[arity-1] from the goal's arguments.
        for (int i = 0; i < arity; i++)
            _engine.SetRegister(i, _engine.GetHeap(argBase + i));

        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(functorId, out int builtinId))
        {
            var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
            _engine.CurrentBuiltinId = builtinId;
            Shumway.Core.Diagnostics.BuiltinTally.Note(builtinId, _engine.CellsAllocated);
            try { return entry.Impl(_engine); }
            catch (PrologRuntimeException re)
            { re.StampBuiltin(entry.Name, entry.Arity); throw; }
        }

        var addrs = _engine.CurrentFunctorAddresses;
        if (addrs is not null && addrs.TryGetValue(functorId, out int addr))
        {
            if (JumpDiag) CheckJumpTarget(code, addr, functorId, "meta_call");
            return RunGoalInEngine(code, addr);
        }

        // Last chance: materialize a cross-activation runtime-assert helper.
        int lateAddr = _engine.ResolveLateHelper?.Invoke(functorId) ?? -1;
        if (lateAddr >= 0)
        {
            if (JumpDiag) CheckJumpTarget(code, lateAddr, functorId, "late_helper");
            return RunGoalInEngine(code, lateAddr);
        }

        // honour the `unknown` flag (throws on error).
        return !Shumway.Core.UnknownProcedure.Fails(_engine, functorId);
    }

    /// <summary>Backtrackable runtime dispatch for <c>call/1..7</c>.
    /// The goal in <c>X0</c> — with <c>call/N</c>'s extra arguments
    /// <c>X1..X[callArity-1]</c> appended — is decoded and run as a real
    /// goal in the live engine: a user or prelude predicate is entered with
    /// a tail jump so it keeps its choice points and the call's
    /// continuation flows on success; a builtin runs inline. Control
    /// constructs in a runtime goal reach the prelude <c>$call_conj</c>,
    /// <c>$call_disj</c>, <c>$call_arrow</c>, <c>$call_neg</c> helpers.
    ///
    /// <para><paramref name="barrier"/> is the choice-point level a
    /// <c>!</c> reached as the goal cuts back to. For a
    /// top-level <c>call/N</c> it is B at entry, so a bare <c>call(!)</c>
    /// is a no-op; the conj/disj/arrow helpers thread it on through
    /// <c>'$call'/2</c> so a <c>!</c> inside a runtime compound goal
    /// commits exactly as far as the enclosing call — no further.</para>
    ///
    /// <para>Returns false only on an unrecoverable failure (no choice
    /// point remains).</para></summary>
    private bool DispatchCall(
        ProgramView code, int callArity, int barrier, bool convertBody = true)
    {
        // Sizing diagnostic (profile builds only): how many goals are dispatched by
        // runtime term inspection — the cost class the link-time
        // MetaWrapperUnfold removes (ranked as a next-arc candidate in
        // ADR-021's closing profile).
        Shumway.Core.Profiler.Note("meta_dispatch (DispatchCall)");
        int pc = _engine.P;
        Cell rawGoal = _engine.GetRegister(0);
        Cell goal = DerefCell(rawGoal);

        // §7.6.2 — a variable in goal position converts to `call(V)`, which
        // gives it its own cut barrier. The argument slot still holds the REF
        // even after the variable was bound, so a goal reached through one is
        // recognisable here: `call((Z = (!), a(X), Z))` must keep a(X)'s
        // choice point, because the `!` Z was bound to cuts only within its
        // own metacall. A goal written literally keeps the inherited barrier.
        if (rawGoal.Tag is Tag.Ref or Tag.AttVar) barrier = _engine.B;

        // '$mqual'(Module, Goal): a runtime-variable meta-goal tagged with the
        // module of the clause that meta-called it. Unwrap it, updating X0 to the
        // real goal; the module (or -1) steers the user-address resolution below
        // so a bare goal functor resolves against that module's locals first.
        int resolutionModule = PrepareMqualGoal(ref goal, controlConstructs: callArity == 1);

        // SS7.6.2 converts the whole body up front, at the call/N boundary:
        // in call(G) with G = (C=(!), (X=1,C;X=2)), C is a variable at
        // conversion time, so it converts to call(C) and the ! it is later
        // bound to cuts only within that call. Dispatching lazily loses
        // this: by the time '$call' reaches C, its home cell holds a plain
        // `!`, indistinguishable from one written literally. So variable
        // sub-goals wrap here — and only here: '$call'/2 dispatches a body
        // this conversion already produced (convertBody: false), and
        // re-converting there would re-lose sub-goals bound mid-body.
        // Allocation-free when the skeleton has no variable positions.
        if (convertBody && goal.Tag == Tag.Str)
        {
            bool wrapped = false;
            goal = Shumway.Core.MetaBodyConvert.WrapVariableSubgoals(
                _engine, goal, ref wrapped);
            if (_engine.ArityArithmetic)
                goal = Shumway.Core.MetaBodyConvert.CutsToTheCall(_engine, goal, barrier);
        }

        // Save call/N's extra arguments before the registers are reloaded.
        // The per-engine scratch is safe here: the extras are consumed into
        // registers below, before any recursion or builtin can re-enter.
        int extraCount = callArity - 1;
        Cell[] extra = extraCount <= 0
            ? System.Array.Empty<Cell>()
            : extraCount <= _engine.MetaExtraScratch.Length
                ? _engine.MetaExtraScratch
                : new Cell[extraCount];
        for (int i = 0; i < extraCount; i++)
            extra[i] = _engine.GetRegister(i + 1);

        int atomId;
        int goalArity;
        int argBase;
        switch (goal.Tag)
        {
            case Tag.Atom:
                atomId = goal.AsAtomId;
                goalArity = 0;
                argBase = -1;
                break;
            case Tag.Str:
                int functorIdx = goal.AsHeapIndex;
                (atomId, goalArity) =
                    FunctorTable.Lookup(_engine.GetHeap(functorIdx).AsFunctorId);
                argBase = functorIdx + 1;
                break;
            case Tag.Lis or Tag.Pstr when Shumway.Core.MetaBodyConvert.ListGoalArguments(
                _engine, goal, out argBase):
                atomId = Shumway.Core.MetaBodyConvert.ListGoalAtomId;
                goalArity = 2;
                break;
            case Tag.Ref:
            case Tag.AttVar:
                // Named, like every other meta-call error: the ball carried
                // an unbound context, which tells a catcher nothing.
                { var ie = new PrologRuntimeException("instantiation_error");
                  ie.StampBuiltin("call", 1); throw ie; }
            default:
                { var ce2 = new PrologRuntimeException(
                      "type_error", "callable", _engine, goal);
                  ce2.StampBuiltin("call", 1); throw ce2; }
        }

        int totalArity = goalArity + extraCount;
        // The key the module can form. It reads the goal off the heap, so
        // for a compound it knows the functor id and, statically, how many
        // arguments this call/N appends; it cannot derive the resolved
        // functor, whose arity is wider.
        //
        // An atom goal has no functor to read -- interning (name, 0) is a
        // search and a module can only index -- so it keys by the atom id
        // instead, flagged, because atom ids and functor ids overlap.
        bool observedAtomGoal = goalArity == 0;
        int observedGoalKey = observedAtomGoal
            ? atomId
            : FunctorTable.Intern(atomId, goalArity);
        for (int i = 0; i < goalArity; i++)
            _engine.SetRegister(i, _engine.GetHeap(argBase + i));
        for (int i = 0; i < extraCount; i++)
            _engine.SetRegister(goalArity + i, extra[i]);
        // §7.8.3: a control construct's arguments must convert to a body
        // before any of it runs — call((fail, 3)) and call(',', fail, 3)
        // are both type_error(callable, (fail,3)), and `fail` must not
        // execute first. Checked before the arguments take a module (the
        // culprit is what the program wrote) and before the route cache, so
        // the cached path is covered too. Only at the boundary: a '$call'/2
        // sub-dispatch runs a piece of a body the boundary already checked
        // and converted whole, and re-walking the rest of it at every piece
        // made call/1 of an n-goal conjunction quadratic.
        bool controlConstruct = IsControlConstruct(atomId, totalArity);
        if (convertBody && controlConstruct)
            Shumway.Core.MetaBodyConvert.CheckControlGoalFromRegisters(
                _engine, atomId);
        if (convertBody && extraCount > 0 && _engine.ArityArithmetic)
            Shumway.Core.MetaBodyConvert.CutsToTheCallFromRegisters(
                _engine, atomId, totalArity, barrier);
        // A construct's two goals take the module each (call(;, P, Q) in m
        // runs m's P and Q), as the compound form's do in PrepareMqualGoal;
        // a predicate's meta-arguments take it by its declaration.
        _engine.NoGoalMetaArgs();
        if (resolutionModule >= 0 && controlConstruct)
        {
            if (resolutionModule != PreludeModuleAtomId)
                Shumway.Core.MetaBodyConvert.DistributeModuleIntoRegisters(
                    _engine, resolutionModule);
        }
        else if (resolutionModule >= 0)
            _engine.QualifyMetaArgRegisters(resolutionModule, atomId, totalArity);

        // route cache. A repeat goal functor skips the intern,
        // the control-construct compares and the registry/address probes.
        // See MetaRoute.cs for the lifetime/soundness argument.
        var addresses = _engine.CurrentFunctorAddresses;
        var cache = _engine.MetaRouteCache;
        if (cache is null || !ReferenceEquals(_engine.MetaRouteCacheStamp, addresses))
        {
            cache = _engine.MetaRouteCache =
                new System.Collections.Generic.Dictionary<long, Shumway.Core.MetaRoute>();
            _engine.MetaRouteCacheStamp = addresses;
        }
        // A module-tagged goal bypasses the route cache: its resolution depends
        // on the module too, and the tagged path is the (uncommon) variable
        // meta-call, not the hot direct-call path.
        bool routeCacheable = resolutionModule < 0 && (uint)totalArity <= 0xFFFF;   // key packs arity in 16 bits
        long routeKey = ((long)atomId << 16) | (uint)totalArity;
        if (routeCacheable && cache.TryGetValue(routeKey, out var route))
        {
            switch (route.Kind)
            {
                case Shumway.Core.MetaRouteKind.Cut:
                    _engine.Cut(barrier);
                    FlushPendingCleanups(code);   // setup_call_cleanup on meta-cut
                    _engine.AdvancePc(9);
                    return true;
                case Shumway.Core.MetaRouteKind.True:
                    _engine.AdvancePc(9);
                    return true;
                case Shumway.Core.MetaRouteKind.Fail:
                    return TryBacktrack();
                case Shumway.Core.MetaRouteKind.CallRecurse:
                    return DispatchCall(code,
                        Shumway.Builtins.BuiltinsRegistry.GetById(route.Arg).Arity,
                        _engine.B);
                // '$call'(Goal, Barrier) reached as a goal: its Goal runs
                // with that barrier, as where a clause calls it.
                case Shumway.Core.MetaRouteKind.DollarCall:
                    return DispatchCall(code, 1, (int)DerefCell(_engine.GetRegister(1)).AsInt,
                        convertBody: false);
                case Shumway.Core.MetaRouteKind.Builtin:
                    return InvokeBuiltinGoal(route.Arg);
                case Shumway.Core.MetaRouteKind.BarrierHelperJump:
                    // The barrier goes past the construct's arguments.
                    _engine.SetRegister(totalArity, Cell.Int(barrier));
                    goto case Shumway.Core.MetaRouteKind.Jump;
                case Shumway.Core.MetaRouteKind.Jump:
                    return JumpToUserGoal(code, pc, route.Arg);
            }
        }

        int functorId = FunctorTable.Intern(atomId, totalArity);

        // A control construct in a runtime goal routes to its prelude
        // helper. conj/disj/arrow are cut-transparent, so they take the
        // barrier as a third argument (X2): a `!` threaded down through
        // them commits to the enclosing call. \+ is opaque to
        // cut, so $call_neg needs no barrier.
        var userKind = Shumway.Core.MetaRouteKind.Jump;
        if (functorId == ConjFunctorId)
        {
            Shumway.Core.Profiler.Note("meta_dispatch: control construct");
            _engine.SetRegister(2, Cell.Int(barrier));
            functorId = CallConjFunctorId;
            userKind = Shumway.Core.MetaRouteKind.BarrierHelperJump;
        }
        else if (functorId == DisjFunctorId)
        {
            Shumway.Core.Profiler.Note("meta_dispatch: control construct");
            _engine.SetRegister(2, Cell.Int(barrier));
            functorId = CallDisjFunctorId;
            userKind = Shumway.Core.MetaRouteKind.BarrierHelperJump;
        }
        else if (functorId == ArrowFunctorId)
        {
            Shumway.Core.Profiler.Note("meta_dispatch: control construct");
            _engine.SetRegister(2, Cell.Int(barrier));
            functorId = CallArrowFunctorId;
            userKind = Shumway.Core.MetaRouteKind.BarrierHelperJump;
        }
        else if (functorId == SoftArrowFunctorId)   // ADR-037 — bare ( C *-> T )
        {
            Shumway.Core.Profiler.Note("meta_dispatch: control construct");
            _engine.SetRegister(2, Cell.Int(barrier));
            functorId = CallSoftArrowFunctorId;
            userKind = Shumway.Core.MetaRouteKind.BarrierHelperJump;
        }
        else if (functorId == NegFunctorId || functorId == NotFunctorId)
        {
            Shumway.Core.Profiler.Note("meta_dispatch: control construct");
            functorId = CallNegFunctorId;
        }
        else if (functorId == IfThenFunctorId || functorId == IfThenElseFunctorId)
        {
            Shumway.Core.Profiler.Note("meta_dispatch: control construct");
            _engine.SetRegister(totalArity, Cell.Int(barrier));
            functorId = functorId == IfThenFunctorId ? CallIfThenFunctorId : CallIfThenElseFunctorId;
            userKind = Shumway.Core.MetaRouteKind.BarrierHelperJump;
        }

        // ! as the whole goal: commit to the barrier the enclosing call
        // established. For a top-level call(!) the barrier is B
        // at call entry, so Cut() removes nothing; for a `!` threaded in
        // from a $call_* helper it cuts the runtime goal's choice points,
        // and no further — the parent's CPs sit at or below the barrier.
        if (functorId == CutFunctorId)
        {
            if (routeCacheable)
                cache[routeKey] = new Shumway.Core.MetaRoute(Shumway.Core.MetaRouteKind.Cut, 0);
            _engine.Cut(barrier);
            FlushPendingCleanups(code);   // setup_call_cleanup on meta-cut
            _engine.AdvancePc(9);
            return true;
        }
        if (functorId == TrueFunctorId)
        {
            if (routeCacheable)
                cache[routeKey] = new Shumway.Core.MetaRoute(Shumway.Core.MetaRouteKind.True, 0);
            PublishBuiltinResolution(functorId, resolutionModule, observedGoalKey,
                                     extraCount, observedAtomGoal);
            _engine.AdvancePc(9);
            return true;
        }
        if (functorId == FailFunctorId)
        {
            if (routeCacheable)
                cache[routeKey] = new Shumway.Core.MetaRoute(Shumway.Core.MetaRouteKind.Fail, 0);
            PublishBuiltinResolution(functorId, resolutionModule, observedGoalKey,
                                     extraCount, observedAtomGoal);
            return TryBacktrack();
        }

        // Module-relative resolution first — before the builtin check: a tagged
        // goal resolves against the meta-caller's module locals (module$name),
        // so a runtime-variable meta-call reaches a module-local predicate the
        // same way a compile-time one is mangled. Order matters: an
        // export-qualified module may define its own version of a builtin-named
        // predicate (Scryer's iso_ext defines copy_term/3, forall/2, succ/2) —
        // `iso_ext:copy_term(...)` must run iso_ext$copy_term, not the engine
        // builtin, exactly as its compile-time internal calls do. A module that
        // defines no such local (nor imports one) falls through to the builtin.
        if (resolutionModule >= 0 && addresses is not null)
        {
            // A module's own name is a definition: no alias to read on a miss.
            int mangledFid = ModuleQualify.Mangle(resolutionModule, atomId, totalArity);
            if (Shumway.Core.LayeredIntMap<int>.TryGetDefined(addresses, mangledFid, out int mangledAddr))
            {
                _engine.PublishMetaResolution(
                    addresses, resolutionModule, observedGoalKey, extraCount,
                    mangledFid, observedAtomGoal, -1);
                return JumpToUserGoal(code, pc, mangledAddr);
            }
            // ADR-038 — the module's import table: a bare goal it doesn't define
            // locally resolves to Source$name before the bare-global namespace.
            var importMap = _engine.CurrentImportMap;
            if (importMap is not null
                && importMap.TryGet(resolutionModule, functorId, out int importedFid)
                && addresses.TryGetValue(importedFid, out int importedAddr))
            {
                _engine.PublishMetaResolution(
                    addresses, resolutionModule, observedGoalKey, extraCount,
                    importedFid, observedAtomGoal, -1);
                return JumpToUserGoal(code, pc, importedAddr);
            }
        }
        // An untagged goal is user's (a goal built as data, a closure's
        // argument): what its bare name means there is a top-level import
        // first (an engine library's export, ADR-038 second amendment), then
        // the bare-global namespace, as user's own text resolves. A goal the
        // prelude meta-calls and does not define is the program's as well
        // (the goals a blackboard entry re-runs are copy_term/3's).
        if ((resolutionModule < 0 || resolutionModule == PreludeModuleAtomId)
            && addresses is not null
            && _engine.CurrentImportMap is { } userImports
            && userImports.TryGet(UserModuleAtomId, functorId, out int userImportedFid)
            && addresses.TryGetValue(userImportedFid, out int userImportedAddr))
        {
            if (routeCacheable)
                cache[routeKey] = new Shumway.Core.MetaRoute(Shumway.Core.MetaRouteKind.Jump, userImportedAddr);
            else
                _engine.PublishMetaResolution(
                    addresses, resolutionModule, observedGoalKey, extraCount,
                    userImportedFid, observedAtomGoal, -1);
            return JumpToUserGoal(code, pc, userImportedAddr);
        }

        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(functorId, out int builtinId))
        {
            var builtin = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
            // call(call(...)): recurse rather than invoking the call
            // builtin. The inner call is itself a fresh cut barrier, so
            // capture B again rather than passing the outer `barrier`.
            if (builtin.IsCall)
            {
                if (routeCacheable)
                    cache[routeKey] = new Shumway.Core.MetaRoute(
                        Shumway.Core.MetaRouteKind.CallRecurse, builtinId);
                return DispatchCall(code, builtin.Arity, _engine.B);
            }
            if (builtin.IsDollarCall)
            {
                if (builtin.CarriesWhole)
                {
                    Shumway.Core.MetaBodyConvert.PrepareCallIn(_engine, builtin.Arity);
                    return DispatchCall(code, 1, _engine.B);
                }
                if (routeCacheable)
                    cache[routeKey] = new Shumway.Core.MetaRoute(
                        Shumway.Core.MetaRouteKind.DollarCall, builtinId);
                return DispatchCall(code, 1, (int)DerefCell(_engine.GetRegister(1)).AsInt,
                    convertBody: false);
            }
            if (routeCacheable)
                cache[routeKey] = new Shumway.Core.MetaRoute(
                    Shumway.Core.MetaRouteKind.Builtin, builtinId);
            // A direct builtin is one a compiled module can request itself.
            _engine.PublishMetaResolution(
                addresses, resolutionModule, observedGoalKey, extraCount,
                functorId, observedAtomGoal, builtinId);
            return InvokeBuiltinGoal(builtinId);
        }

        if (addresses is not null && addresses.TryGetValue(functorId, out int address))
        {
            // A module-tagged goal whose functor is already qualified lands
            // here, not in the mangled branch above: mangling it again would
            // ask for clpfd$clpfd$pneq/2. Measured, this is where every one
            // of clpfd's meta-calls resolves -- 2,728 of them against 0 in
            // the two branches that look like they should have it.
            //
            // It resolves to itself, and that is worth caching all the same:
            // what the reader of the cache needs is permission to jump, and
            // the pair (module, functor) is what it has to ask under.
            // Only a plain jump. By here functorId may have been rewritten:
            // a control construct (`,`, `;`, `->`, `*->`) is dispatched to a
            // helper with the cut barrier in X2, which is dispatcher
            // knowledge a compiled module does not have -- it copies the
            // goal's own arguments and jumps. Publishing one of those would
            // send the module into the helper without a barrier and with the
            // wrong register layout, and $call_conj re-dispatches the
            // conjunction forever. That hang is how this was found.
            // Only with a module to tell: naming the definition costs lookups.
            // Nor a construct whose goals may hold a cut this dispatcher sets.
            if (resolutionModule >= 0 && userKind == Shumway.Core.MetaRouteKind.Jump
                && _engine.MetaResolutionObserver is not null
                && !(_engine.ArityArithmetic && Shumway.Core.MetaBodyConvert.HoldsGoalsWithCuts(functorId))
                && DefinedFunctor(addresses, functorId, address) is >= 0 and int defined)
                _engine.PublishMetaResolution(
                    addresses, resolutionModule, observedGoalKey, extraCount,
                    defined, observedAtomGoal, -1);
            if (routeCacheable)
                cache[routeKey] = new Shumway.Core.MetaRoute(userKind, address);
            return JumpToUserGoal(code, pc, address);
        }

        // Last chance: materialize a cross-activation runtime-assert helper.
        int lateHelper = _engine.ResolveLateHelper?.Invoke(functorId) ?? -1;
        if (lateHelper >= 0) return JumpToUserGoal(code, pc, lateHelper);

        // No negative caching: an unresolved functor can become resolvable
        // later in the same query (auto-promotion).
        // honour the `unknown` flag (throws on error).
        if (Shumway.Core.UnknownProcedure.Fails(_engine, functorId, resolutionModule))
            return TryBacktrack();
        throw PrologRuntimeException.UndefinedProcedure(_engine, functorId);   // unreachable
    }

    /// <summary>ADR-056 (amendment of 2026-12-05): the functor a compiled
    /// module is told a goal resolved to. The module calls it by functor id,
    /// which finds a definition and no alias: for the bare name of a
    /// predicate of user's, the predicate's own name. -1 when the entry is an
    /// alias of something else, and the goal keeps going to the host.</summary>
    private static int DefinedFunctor(
        System.Collections.Generic.IReadOnlyDictionary<int, int> addresses, int functorId, int address)
    {
        if (Shumway.Core.LayeredIntMap<int>.TryGetDefined(addresses, functorId, out _)) return functorId;
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        int own = ModuleQualify.Mangle(UserModuleAtomId, atomId, arity);
        return addresses.TryGetValue(own, out int at) && at == address ? own : -1;
    }

    /// <summary>Invokes a builtin reached as a runtime meta-call goal
    /// (shared by DispatchCall's slow path and its cached
    /// Builtin/DollarCall routes).</summary>
    /// <summary>true/0 and fail/0 are decided here before the registry is
    /// asked, but a compiled module can only act on what the cache says:
    /// published as the registry builtins they also are.</summary>
    private void PublishBuiltinResolution(int functorId, int resolutionModule,
                                          int goalKey, int appended, bool atomGoal)
    {
        if (resolutionModule < 0 || _engine.MetaResolutionObserver is null) return;
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(functorId, out int id))
            _engine.PublishMetaResolution(_engine.CurrentFunctorAddresses,
                resolutionModule, goalKey, appended, functorId, atomGoal, id);
    }

    private bool InvokeBuiltinGoal(int builtinId)
    {
        var builtin = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
        _engine.CurrentBuiltinId = builtinId;
        bool ok;
        Shumway.Core.Diagnostics.BuiltinTally.Note(builtinId, _engine.CellsAllocated);
        // ADR-035 call port: a builtin that is a goal built at run time is a
        // goal of the program, as it is at a call_builtin site.
        _engine.Debug?.OnCallBuiltin(_engine, builtinId, false);
        if (_engine.TakeDebugPcRedirect()) { RunRewoundCleanups(); return true; }   // SNS during the stop: skip the builtin
        try { ok = builtin.Impl(_engine); }
        catch (PrologRuntimeException re)
        { re.StampBuiltin(builtin.Name, builtin.Arity); throw; }
        _engine.Debug?.OnBuiltinResult(_engine, builtinId, ok);
        if (!ok)
            return TryBacktrack();
        _engine.AdvancePc(9);
        return true;
    }

    /// <summary>Transfers control to a user predicate reached as a runtime
    /// meta-call goal (shared by DispatchCall's slow path and
    /// its cached Jump/BarrierHelperJump routes).</summary>
    private bool JumpToUserGoal(ProgramView code, int pc, int address)
    {
        // Last-call optimisation: when this call is the clause's final
        // goal, tail-jump so the goal returns to the clause's caller.
        // Setting Cp to the Proceed sitting right after this
        // CallBuiltin would spin — Proceed does not advance Cp.
        // A Deallocate alone does not make it the final goal: it stands
        // before the Execute of a last goal with no arguments to load.
        // The frame goes before the goal runs, and what only it held with it.
        Opcode following = (Opcode)code[pc + 9];
        bool tail = following == Opcode.Proceed;
        if ((following == Opcode.DeallocateProceed
                || following == Opcode.Deallocate && (Opcode)code[pc + 10] == Opcode.Proceed)
            // A debugger reads the clause's variables from the frame.
            && (_engine.LastCallOptimisation
                || _engine.Host is Shumway.Core.IDebuggableCode shown && !shown.IsDebuggable(pc)))
        {
            _engine.Deallocate();              // last goal, frame: pop it
            tail = true;
        }
        if (!tail) _engine.SetCp(pc + 9);      // non-last: resume after the call
        _engine.SetB0(_engine.B);
        // tail: Cp untouched => the goal returns straight to our caller, a
        // tail call for the debug ports too (ADR-035).
        if (Activation.CpPushRing is { } jr)
            jr[Activation.CpPushRingPos++ & (Activation.CpPushRingSize - 1)]
                = ((long)-4 << 32) | (uint)address;
        DispatchToTier1OrBytecode(address, tail, sitePc: pc);
        return true;
    }

    /// <summary>Unwraps a <c>'$mqual'(Module, Goal)</c> tag on the goal in X0,
    /// updating <paramref name="goal"/> and X0 to the real goal and returning the
    /// module atom id (innermost wins on nesting) or -1 when untagged. When the
    /// real goal is a control construct, the module is distributed into its goal
    /// sub-args (so they keep resolving in that module once the <c>$call_*</c>
    /// helper runs them) and -1 is returned.</summary>
    private static readonly int UserModuleAtomId =
        AtomTable.Intern("user", permanent: true).Id;
    private static readonly int PreludeModuleAtomId =
        AtomTable.Intern("$prelude", permanent: true).Id;

    private int PrepareMqualGoal(ref Cell goal, bool controlConstructs)
    {
        int module = -1;
        while (goal.Tag == Tag.Str)
        {
            int fidx = goal.AsHeapIndex;
            int fid = _engine.GetHeap(fidx).AsFunctorId;
            // Both the engine's $mqual(Module, Goal) tag and the ISO Module:Goal
            // qualifier share the same (Module, Goal) layout. A `M:G` with a
            // bad module slot is the ISO error here — falling through used to
            // dispatch ':'/2 as a predicate, whose prelude clause is
            // call(M:G): an infinite loop, not an error.
            if (fid == MqualFunctorId) { }
            else if (fid == ColonFunctorId)
            {
                Cell qc = DerefCell(_engine.GetHeap(fidx + 1));
                if (qc.Tag == Tag.Ref || qc.Tag == Tag.AttVar)
                {
                    var qe = new Shumway.Core.PrologRuntimeException("instantiation_error");
                    qe.StampBuiltin("call", 1);
                    throw qe;
                }
                if (qc.Tag != Tag.Atom)
                    throw new Shumway.Core.PrologRuntimeException(
                        "type_error", "atom", _engine, qc) { Origin = Shumway.Core.ErrorOrigin.Outside };
            }
            else break;
            Cell mCell = DerefCell(_engine.GetHeap(fidx + 1));
            if (mCell.Tag == Tag.Atom) module = mCell.AsAtomId;
            goal = DerefCell(_engine.GetHeap(fidx + 2));
        }
        if (module < 0) return -1;

        // A control construct's sub-goals take the module each; the construct
        // itself is nobody's predicate. Only for call/1: with arguments
        // appended, `;`/2 is the goal `;`/3, a predicate the module may define
        // or import (reif's), and it keeps the module.
        if (controlConstructs && goal.Tag == Tag.Str)
        {
            int fid = _engine.GetHeap(goal.AsHeapIndex).AsFunctorId;
            if (fid == ConjFunctorId || fid == DisjFunctorId
                || fid == ArrowFunctorId || fid == SoftArrowFunctorId)
            {
                goal = Shumway.Core.MetaBodyConvert.DistributeModule(
                    _engine, goal, module, arg0Goal: true, arg1Goal: true);
                _engine.SetRegister(0, goal);
                return -1;
            }
            if (fid == NegFunctorId || fid == NotFunctorId)
            {
                goal = Shumway.Core.MetaBodyConvert.DistributeModule(
                    _engine, goal, module, arg0Goal: true, arg1Goal: false);
                _engine.SetRegister(0, goal);
                return -1;
            }
        }
        if (_engine.PendingModules is { Count: > 0 } pending && pending.Contains(module))
            _engine.BringInModule!(module);
        _engine.SetRegister(0, goal);
        return module;
    }

    /// <summary>Builds the mangled <c>module$name/arity</c> functor id used to
    /// resolve a bare meta-goal against its meta-caller's module locals.</summary>

    /// <summary>Dereferences a cell, following REF chains to the term it
    /// names (or to an unbound REF / ATTVAR).</summary>
    private Cell DerefCell(Cell c) =>
        c.Tag == Tag.Ref ? _engine.GetHeap(_engine.Deref(c.AsHeapIndex)) : c;

    /// <summary>When a Call/Execute target is an
    /// unresolved-procedure sentinel baked into the bytecode at link
    /// time, check whether the predicate has been auto-promoted
    /// mid-query (the <c>implicit_dynamic</c> flag's runtime path
    /// materialised a trampoline after the call site was already
    /// linked). If the current address map now holds a real address
    /// for the functor, use it. Otherwise raise the standard
    /// <c>existence_error(procedure, Name/Arity)</c>.</summary>
    private int ResolveTargetMaybeAutoPromoted(int target)
    {
        if (!CallTarget.IsUnresolved(target)) return target;
        int fid = CallTarget.FunctorIdOf(target);
        var map = _engine.CurrentFunctorAddresses;
        if (map is not null
            && map.TryGetValue(fid, out int latest)
            && !CallTarget.IsUnresolved(latest))
        {
            // Restrict resolution to predicates whose layout starts
            // with `enter_dynamic` — i.e. a dynamic trampoline emitted
            // by the auto-promotion path. A non-dynamic predicate
            // present in CurrentFunctorAddresses under the same fid
            // (e.g. a module-local predicate that the link layer
            // deliberately did not expose to this call site) must
            // still raise the standard existence_error rather than
            // breaking module visibility.
            var prog = _engine.CurrentProgram;
            if (prog is not null
                && latest >= 0
                && latest < prog.Length
                && (Opcode)prog[latest] == Opcode.EnterDynamic)
            {
                Activation.CountUnresolvedSiteDispatch();
                return latest;
            }
            // a mid-query consult (consult/1 from a live query)
            // live-links static predicates into the running query's code
            // space; a call site compiled at this query's setup (before the
            // consult) baked the undefined sentinel for them. The consult
            // made these fids globally visible exactly as a top-level
            // consult would, so resolving the sentinel to the live-linked
            // static address is sound — the fid is on the explicit
            // visibility set the live-link populated, not an accidental
            // module-local collision.
            if (_engine.LiveConsultVisibleFids is { } visible
                && visible.Contains(fid))
            {
                Activation.CountUnresolvedSiteDispatch();
                return latest;
            }
            // a --strip-wam predicate has no WAM address; its map entry is
            // a resume marker (a standalone delegate's (fid, 0), or a region member's
            // (rootFid, memberEntryCursor) alias). Accept it — the Call/Execute handler
            // SetPc's it and the dispatch loop's marker route invokes the IL. Module
            // visibility is not widened: the sentinel's fid was chosen by the link
            // layer (mangled for a local), so resolving that exact fid's own alias
            // grants nothing the link didn't already grant. Cold path — sentinels only.
            if (Activation.IsResumeMarker(latest))
            {
                Activation.CountUnresolvedSiteDispatch();
                return latest;
            }
        }
        // ADR-038 (amendment): a module's own name the compile could not
        // place, resolved in the module's context now.
        int inModule = _engine.ResolveModuleFallback?.Invoke(fid) ?? -1;
        if (inModule >= 0) return inModule;
        // Last chance: a runtime-assert MetaTransform helper linked by a
        // different activation — materialize it into this one on demand.
        int late = _engine.ResolveLateHelper?.Invoke(fid) ?? -1;
        if (late >= 0) return late;
        // honour the `unknown` flag — error throws here,
        // fail/warning hand the caller the fail sentinel.
        if (Shumway.Core.UnknownProcedure.Fails(_engine, fid))
            return UnknownFailTarget;
        throw PrologRuntimeException.UndefinedProcedure(_engine, fid);   // unreachable
    }

    /// <summary>sentinel returned by
    /// <see cref="ResolveTargetMaybeAutoPromoted"/> when the target is an
    /// undefined procedure and the <c>unknown</c> flag says fail: the
    /// Call/Execute handlers backtrack instead of dispatching.</summary>
    private const int UnknownFailTarget = int.MinValue;

    /// <summary>Runs the predicate at <paramref name="target"/> as a goal
    /// in the <em>current</em> engine — same heap, trail, stack and
    /// attribute table — then resumes the caller. Unlike
    /// <see cref="RunSubroutine"/> this is safe for a goal that pushes
    /// choice points or fails: a backtrack floor pins inner backtracking
    /// at the entry choice-point level, and on success any choice points
    /// the goal left are cut away (once semantics). Returns true iff the
    /// goal succeeded. The caller saves/restores X registers.</summary>
    private bool RunGoalInEngine(ProgramView code, int target)
    {
        _engine.EnterNestedRun();
        int savedB0    = _engine.B0;
        int savedB     = _engine.B;
        int savedE     = _engine.E;
        int savedFloor = _engine.BacktrackFloor;
        int entryCatchFrames = _engine.CatchFrameCount;
        int savedHeld = _engine.CatchFramesHeld;
        _engine.CatchFramesHeld = entryCatchFrames;

        // Inner backtracking may not unwind past the entry CP level.
        _engine.BacktrackFloor = savedB;
        _engine.SetB0(savedB);               // a cut inside the goal stops here
        _engine.SetCp(SubroutineSentinelCp); // the goal's final proceed → Halted
        if (Activation.CpPushRing is { } gr)
            gr[Activation.CpPushRingPos++ & (Activation.CpPushRingSize - 1)]
                = ((long)-5 << 32) | (uint)target;
        _engine.SetPc(target);

        InterpreterResult result;
        bool recovering = false, byBall = true;
        try
        {
            while (true)
            {
                try
                {
                    if (recovering) FlushPendingCleanups(code);   // as RunRecovery
                    result = Dispatch(code);
                    break;
                }
                catch (TopLevelFailure) { result = InterpreterResult.Failed; break; }
                catch (Exception ex) when (ResolveNestedCatch(ex, entryCatchFrames, out int recovery))
                {
                    // A catch/3 frame opened inside this nested goal caught the
                    // ball. The C# unwinding already destroyed the inner Dispatch
                    // frames, but this driver frame — which owns the interrupted
                    // caller's continuation (EnterNestedRun, B0) — must survive:
                    // resume the recovery in our own loop. A ball whose matching
                    // frame is outside the nested goal (or matches nothing)
                    // rethrows via the filter and unwinds this driver too, which
                    // is then correct — the outer rollback discards us wholesale.
                    if (recovery != Activation.NestedCallFails)
                    {
                        _engine.SetPc(recovery);
                        recovering = true;
                    }
                    else if (!TryBacktrack())
                    {
                        // The error is the failure of the call that raised it.
                        result = InterpreterResult.Failed;
                        break;
                    }
                }
            }
            byBall = false;
        }
        finally
        {
            // Also when a ball leaves: the floor is this driver's, and a
            // driver further down that catches it backtracks to its own
            // choice points, which the floor would hide.
            _engine.CatchFramesHeld = savedHeld;
            _engine.BacktrackFloor = savedFloor;
            _engine.LeaveNestedRun(byBall);
        }

        _engine.SetB0(savedB0);

        if (result == InterpreterResult.Halted)
        {
            // Once-semantics: discard any choice points the goal left so
            // the outer computation never backtracks into it.
            if (_engine.B > savedB) _engine.Cut(savedB);
            return true;
        }
        // Failure: the last clause tried left its environment current — the
        // final backtrack found no choice point to restore E from — so the
        // caller would resume against a foreign frame. Nothing above savedE is
        // live any more; put the caller's environment back.
        _engine.SetE(savedE);
        // A catch/3 the goal opened never ran its '$catch_end' (that only
        // fires on success): deactivate the frames it left — trailed, never
        // removed, or the outer unwind's replay of their still-live trail
        // records underflows the frame stack.
        _engine.DeactivateCatchFramesAbove(entryCatchFrames);
        return false;
    }

    internal static readonly bool JumpDiag =
        System.Environment.GetEnvironmentVariable("SHUMWAY_JUMP_DIAG") == "1";

    /// <summary>SHUMWAY_JUMP_DIAG=1 tripwire: a resolved goal address about
    /// to be jumped to must hold a real opcode, not padding/mid-instruction
    /// bytes. Names the functor and resolution path when it doesn't.</summary>
    private void CheckJumpTarget(ProgramView code, int addr, int functorId, string via)
    {
        if (Activation.IsResumeMarker(addr)) return;
        if (addr >= 0 && addr < code.Length && code[addr] != 0) return;
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        System.Console.Error.WriteLine(
            $"[JUMP-DIAG] {via}: {AtomTable.GetById(atomId)?.Name}/{arity}"
            + $" -> 0x{addr:X} byte={(addr >= 0 && addr < code.Length ? code[addr] : -1)}"
            + $" ({_engine.ResolveAddressToLabel?.Invoke(addr) ?? "?"}) len=0x{code.Length:X}");
    }

    /// <summary>Exception-filter helper for <see cref="RunGoalInEngine"/>:
    /// true (with the recovery address) iff the host's
    /// <see cref="Activation.NestedCatchResolver"/> matched the ball against a
    /// catch frame at or above <paramref name="minFrameIndex"/> — the resolver
    /// rolls the machine back to the frame as a side effect of matching.</summary>
    private bool ResolveNestedCatch(Exception ex, int minFrameIndex, out int recovery)
    {
        recovery = -1;
        var resolver = _engine.NestedCatchResolver;
        if (resolver is null) return false;
        recovery = resolver(ex, minFrameIndex);
        return recovery >= 0 || recovery == Activation.NestedCallFails;
    }
}
