using Shumway.Core;

namespace Shumway.Builtins;

/// <summary>
/// The trivial control predicates: <c>fail/0</c> always reports failure
/// (triggering backtrack-or-fail), <c>true/0</c> always succeeds.
///
/// <para><c>true/0</c> is rarely emitted as a runtime call because the
/// compiler's <c>FlattenConjunction</c> drops <c>true</c> goals during AST
/// rewriting. It's registered anyway so a meta-level dispatch (if it ever
/// reaches a literal <c>true</c>) does the right thing.</para>
///
/// <para><c>fail/0</c> is essential for the compile-time expansion of
/// negation-as-failure: <c>\+ G</c> rewrites to a helper whose body ends in
/// <c>!, fail</c>.</para>
/// </summary>
public static class ControlBuiltins
{
    public static bool Fail(Activation engine) => false;
    public static bool True(Activation engine) => true;

    /// <summary><c>'$type_error_callable'(Culprit)</c> — the runtime
    /// thrower the clause compiler emits for a non-callable in goal
    /// position (<c>foo :- 4</c>, <c>{1^true}</c>): the error must be a
    /// catchable type_error(callable, Culprit) raised when the goal runs,
    /// never a compile-time crash.</summary>
    public static bool TypeErrorCallable(Activation engine)
        => throw new PrologRuntimeException("type_error", "callable",
            engine, engine.GetRegister(0));

    /// <summary><c>'$is_evaluable'(+Name, +Arity)</c> — membership test
    /// against the arithmetic function tables, backing the prelude's
    /// <c>evaluable_property/2</c>.</summary>
    public static bool IsEvaluable(Activation engine)
    {
        Cell n = engine.GetRegister(0);
        if (n.Tag == Tag.Ref) n = engine.GetHeap(engine.Deref(n.AsHeapIndex));
        Cell a = engine.GetRegister(1);
        if (a.Tag == Tag.Ref) a = engine.GetHeap(engine.Deref(a.AsHeapIndex));
        if (n.Tag != Tag.Atom || a.Tag != Tag.Int) return false;
        string name = AtomTable.GetById(n.AsAtomId)?.Name ?? "";
        return a.AsInt switch
        {
            0 => name is "pi" or "e" or "epsilon" or "random_float"
                || name == "random" && engine.ArityArithmetic,
            1 => ArithmeticEvaluator.TryUnOp(name, engine.ArityArithmetic, out _)
                 || name is "msb" or "lsb" or "popcount" or "random",
            2 => ArithmeticEvaluator.TryBinOp(name, engine.ArityArithmetic, out _),
            3 => engine.ArityArithmetic && name == "ifthenelse",
            _ => false,
        };
    }

    /// <summary><c>get_cpu_time(-Time)</c> — GNU-Prolog timing primitive:
    /// binds <c>Time</c> to a high-resolution monotonic process timer, in
    /// milliseconds (a float, so sub-millisecond deltas survive). Used by the
    /// classic benchmark harness (common.pl) the Aquarius/Van Roy programs
    /// share, and by the Logtalk <c>benchmarks</c> object and lgtunit via
    /// <c>os::cpu_time/1</c>.
    ///
    /// <para>It intentionally reads a <see cref="System.Diagnostics.Stopwatch"/>
    /// (QueryPerformanceCounter) rather than
    /// <c>Process.TotalProcessorTime</c>: the engine runs a query on a single
    /// thread, so elapsed monotonic time is an accurate measure of the
    /// computation's cost, and — crucially for timing harnesses that subtract
    /// an empty-loop baseline and divide by the iteration count — it has
    /// sub-microsecond resolution. <c>TotalProcessorTime</c> is only updated
    /// on the ~15.6 ms Windows scheduler tick, which made per-goal benchmark
    /// numbers swing several-fold with the iteration count (they were
    /// dominated by quantisation noise, not by the engine).</para></summary>
    public static bool GetCpuTime(Activation engine)
    {
        double ms = System.Diagnostics.Stopwatch.GetTimestamp()
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return engine.UnifyRegisterWithHeapAt(0, engine.MakeFloat(ms));
    }

    /// <summary><c>'$time_start'(-Mark)</c> — time/1 support: records the
    /// current wall clock (Stopwatch, sub-µs), heap-cells-allocated and
    /// inference (goal-dispatch) counters in an engine-side mark and binds
    /// <c>Mark</c> to its index. The mark is updated by each
    /// <c>'$time_report'</c>, so successive reports show per-answer
    /// deltas (SWI-style).</summary>
    public static bool TimeStart(Activation engine)
    {
        var marks = engine.TimeMarks ??= new List<(double, long, long)>();
        double ms = System.Diagnostics.Stopwatch.GetTimestamp()
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        marks.Add((ms, engine.CellsAllocated, engine.Inferences));
        return engine.UnifyRegisterWithCell(0, Cell.Int(marks.Count - 1));
    }

    /// <summary><c>'$time_report'(+Mark)</c> — time/1 support: prints the
    /// SWI-style resource line for the deltas since <c>Mark</c> (or since
    /// its previous report) to the engine's output, then re-arms the mark:
    /// <c>% N inferences, S seconds, C heap cells (L Lips)</c>.</summary>
    public static bool TimeReport(Activation engine)
    {
        Cell c = engine.GetRegister(0);
        if (c.Tag == Tag.Ref)
            c = engine.GetHeap(engine.Deref(c.AsHeapIndex));
        if (c.Tag != Tag.Int)
            throw new PrologRuntimeException("type_error", "integer");
        int idx = (int)c.AsInt;
        var marks = engine.TimeMarks;
        if (marks is null || idx < 0 || idx >= marks.Count)
            throw new PrologRuntimeException("domain_error", "time_mark");

        var (t0, cells0, inf0) = marks[idx];
        double now = System.Diagnostics.Stopwatch.GetTimestamp()
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        long cells = engine.CellsAllocated;
        long inf = engine.Inferences;
        double secs = (now - t0) / 1000.0;
        long dInf = inf - inf0;
        long dCells = cells - cells0;
        double lips = dInf / (secs > 1e-9 ? secs : 1e-9);
        var w = IOBuiltins.CurrentWriter(engine);
        // Start the report on a fresh line if the goal left the cursor mid-line
        // (e.g. time((write(x), true))) — same rule the top-level uses. AtLineStart
        // is tracked on the bytes written, so this is correct under redirection.
        if (w is ILineStartAware { AtLineStart: false })
            w.Write('\n');
        // Compiled code counts no inferences: with Tier-1 on, a count would
        // be the interpreter's share only.
        if (engine.CompiledCodeActive?.Invoke() == true)
            w.WriteLine(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "% {0:0.000} seconds, {1:N0} heap cells", secs, dCells));
        else
            w.WriteLine(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "% {0:N0} inferences, {1:0.000} seconds, {2:N0} heap cells ({3:N0} Lips)",
                dInf, secs, dCells, lips));
        marks[idx] = (now, cells, inf);
        return true;
    }

    /// <summary><c>halt/0</c> — terminates execution with exit code 0.
    /// Implemented by throwing <see cref="PrologHaltException"/>, which
    /// the outer <c>Query</c> path intercepts and converts into a
    /// clean termination of the iteration.</summary>
    public static bool Halt0(Activation engine) =>
        throw new PrologHaltException(0);

    /// <summary><c>abort/0</c> — abandons the running query; see
    /// <see cref="PrologAbortException"/>.</summary>
    public static bool Abort0(Activation engine) =>
        throw new PrologAbortException();

    /// <summary><c>halt(Code)</c> — terminates execution with the given
    /// integer exit code.</summary>
    public static bool Halt1(Activation engine)
    {
        Cell c = engine.GetRegister(0);
        if (c.Tag == Tag.Ref)
        {
            int addr = engine.Deref(c.AsHeapIndex);
            c = engine.GetHeap(addr);
        }
        if (c.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (c.Tag != Tag.Int)
            throw new PrologRuntimeException("type_error", "integer", engine, c);
        long code = c.AsInt;
        if (code < int.MinValue || code > int.MaxValue)
            throw new PrologRuntimeException("domain_error", "int32");
        throw new PrologHaltException((int)code);
    }

    /// <summary><c>jit_compile(Mode)</c> — sets how Tier-1 promotion behaves
    /// from here on. <c>off</c> (or <c>none</c>) stops promoting and returns
    /// what already promoted to Tier-0, <c>all</c> promotes each predicate on
    /// its first call, <c>on</c> is a moderate threshold, and a positive
    /// integer is the call threshold to wait for. <c>cps</c> and
    /// <c>nocps</c> set the form instead (ADR-061): continuation code, or the
    /// default.
    ///
    /// <para>Which compiler Tier-1 is depends on the product and there is
    /// only one per build, so the same goal means the same thing in both:
    /// "run the following goals with this much of the JIT".</para>
    ///
    /// <para>Fails, rather than raising, when the mode cannot be established
    /// because the build has no Tier-1 -- a failure is an answer a program can
    /// test, and there is nothing exceptional about an engine that only
    /// interprets. <c>off</c> always succeeds there: it already holds.</para>
    /// </summary>
    public static bool JitCompile(Activation engine)
    {
        Cell c = engine.GetRegister(0);
        if (c.Tag == Tag.Ref)
        {
            int addr = engine.Deref(c.AsHeapIndex);
            c = engine.GetHeap(addr);
        }
        if (c.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");

        int threshold;
        if (c.Tag == Tag.Int)
        {
            long n = c.AsInt;
            if (n < 0 || n > int.MaxValue)
                throw new PrologRuntimeException(
                    "domain_error", "jit_compile_mode", engine, c);
            threshold = (int)n;
        }
        else if (c.Tag == Tag.Atom)
        {
            // none and on are the top level's spellings and mean the same
            // here: one vocabulary, or a goal that works when typed and
            // raises when run.
            string? name = AtomTable.GetById(c.AsAtomId)?.Name;
            if (name is "cps" or "nocps")
            {
                bool cps = name == "cps";
                if (engine.JitFormControl is { } form) return form(cps);
                return !cps;
            }
            threshold = name switch
            {
                "off" or "none" => 0,
                "all" => 1,
                "on" => 16,
                _ => -1,
            };
            if (threshold < 0)
                throw new PrologRuntimeException(
                    "domain_error", "jit_compile_mode", engine, c);
        }
        else
        {
            throw new PrologRuntimeException(
                "domain_error", "jit_compile_mode", engine, c);
        }

        if (engine.JitControl is { } control) return control(threshold);
        // No Tier-1 in this build: "off" is already the state of the world.
        return threshold == 0;
    }
}
