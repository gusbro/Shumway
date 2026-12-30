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
    /// <summary>ADR-035 — the debug session every query's activation is born
    /// with, or <c>null</c> (the normal case) for an undebugged engine. Set by
    /// <see cref="SetTracing"/> today; a Concord debug session will set it
    /// too.</summary>
    internal Shumway.Core.IDebugSession? DebugSession { get; private set; }

    /// <summary>True while a four-port tracer is attached (<c>trace/0</c>).</summary>
    public bool Tracing => DebugSession is Debugging.DebugTracer;

    /// <summary>ADR-035 — the goal the running query was set up from, as the user would
    /// read it back. The <c>__query__</c> wrapper is compiled, not written, so nothing
    /// downstream of compilation knows what it says; a call stack whose top frame is a bare
    /// <c>?-</c> tells the user nothing. Captured at query setup (debug sessions only —
    /// rendering a term is not free, and an undebugged engine has no one to tell).</summary>
    internal string? CurrentQueryText => _cur.QueryText;

    /// <summary>What to CALL the running query in a debugger, when the goal the engine was
    /// handed is not the goal the user typed. A top level wraps what you type (Shumway's own
    /// wraps it in a <c>copy_term/3</c> so it can show residual constraints), and rendering
    /// that back produced a frame named after machinery the user never wrote. Set it to what
    /// they typed; the engine falls back to rendering the goal when it is not set.</summary>
    public string? QueryLabel { get; set; }

    /// <summary>Turns the four-port tracer on or off (the engine side of
    /// <c>trace/0</c> / <c>notrace/0</c>). Port lines go to
    /// <paramref name="output"/>, defaulting to the engine's own output sink so
    /// a hosted engine's trace lands wherever its program's writes do.</summary>
    public void SetTracing(bool on, System.IO.TextWriter? output = null)
    {
        DebugSession = on ? new Debugging.DebugTracer(this, output ?? Out) : null;
        // The ports are the interpreter's to raise: while the tracer is on,
        // every call runs its bytecode (ADR-035).
        IlPromotion.KeepCallsInterpreted(on);
    }

    // ----- ADR-035: breakpoints -----
    //
    // The armed source sites are the truth. The byte patches in the program are
    // derived from them, and are re-derived whenever the code space changes (a
    // relink, a compaction, a consult) — which is why a breakpoint set once keeps
    // working across queries instead of pointing at whatever moved into its old
    // address.

    private readonly HashSet<int> _breakpointSites = new();

    /// <summary>ADR-035 — the source sites currently armed
    /// (<see cref="Shumway.Core.DebugSiteTable"/> ids).</summary>
    public IReadOnlyCollection<int> Breakpoints => _breakpointSites;

    /// <summary>ADR-035 — arms every stop site on this source line, and returns how
    /// many bound. Zero means the breakpoint cannot bind anywhere below the line: the
    /// file has no code left — or it belongs to a predicate compiled without debug
    /// (<c>:- disable_debug.</c>), or the program is not debug-compiled at all. A
    /// debugger renders that as a hollow breakpoint rather than pretending it took.
    ///
    /// <para>A line with no stop site of its own — blank, a comment, or a rule's head,
    /// whose "clause entered" point is its first goal's — snaps forward to the next
    /// line that has one, which is what every debugger does with a breakpoint set on a
    /// line that is not code. <see cref="BoundLine"/> reports where it landed.</para>
    ///
    /// <para>Binding is decided against this engine's compiled code, not against the
    /// global site table: the table is process-wide, so two engines that both
    /// consulted a string source share its site ids, and only the code that is
    /// actually loaded here can be stopped in. Forces the code space to link if it
    /// has not yet, since before that there is nothing to answer with.</para></summary>
    public int AddBreakpoint(string file, int line) => AddBreakpoint(file, line, null);

    /// <summary>ADR-035 D5 — a conditional breakpoint: <paramref name="condition"/> is a
    /// Prolog goal evaluated when the breakpoint is reached, in the frame it fired in
    /// (its variables substituted by name, like the Immediate window's). The breakpoint
    /// stops only when the goal succeeds; a goal that fails lets the program run on as if
    /// the breakpoint were not there. A condition that cannot run — a syntax error, an
    /// exception, a timeout — stops and says why (see
    /// <see cref="DebugStopEvent.ConditionError"/>): a broken condition that silently
    /// swallowed its breakpoint would be undiagnosable. Null (the 2-arg overload) means
    /// unconditional — and replaces any previous condition on this breakpoint, because
    /// the debugger writes its whole desired state each time.</summary>
    public int AddBreakpoint(string file, int line, string? condition)
    {
        // Serialized against query setup — the session's idle watcher calls this from
        // its own thread, and F9 landing exactly as a query starts raced the setup's
        // table rebuild. See SetupQueryFromTerm.
        lock (_debugArmGate)
        {
            // Remembered whether it binds or not. A breakpoint set on a file that has not
            // been consulted yet is the normal case under a launch — the user draws it,
            // then starts the program — and binding it against code that does not exist is
            // not possible, so for want of this line it was quietly dropped and the program
            // ran clean through every breakpoint in it. It binds in
            // RebindPendingBreakpoints, when the code arrives.
            _requestedBreakpoints.Add((file, line));
            // Keyed by file id, not by the string: the id is the file's canonical
            // identity (base-name interned), where the string is one spelling of it.
            // The page/IDE says "probe.pl", the consult said "/dir/probe.pl" — one
            // file, one id, two spellings, and a string-keyed condition stored under
            // one spelling was invisible to a hit reported under the other.
            int fileId = Shumway.Core.DebugSiteTable.InternFile(file);
            if (string.IsNullOrWhiteSpace(condition))
                _breakpointConditions.Remove((fileId, line));
            else
                _breakpointConditions[(fileId, line)] = condition!;

            EnsureCodeLinked();

            int target = SnapToCompiledLine(fileId, line);
            if (target < 0) return 0;

            int bound = 0;
            foreach (int id in Shumway.Core.DebugSiteTable.SitesOnLine(fileId, target))
            {
                if (!IsBindable(id)) continue;
                _breakpointSites.Add(id);
                _breakpointRequests[id] = (fileId, line);
                bound++;
            }
            if (bound > 0) RefreshBreakpoints();
            return bound;
        }
    }

    // Which breakpoint each armed site belongs to — the line the user asked for, which
    // is not always the line the code is on (a breakpoint on a rule's head binds at its
    // first goal). A debugger that has to match a hit back to the red dot it drew needs
    // the line it drew, not the line we bound.
    private readonly Dictionary<int, (int FileId, int Line)> _breakpointRequests = new();

    // Every breakpoint the debugger has asked for, bound or not. The armed sites above are
    // derived from these; these are the truth.
    private readonly HashSet<(string File, int Line)> _requestedBreakpoints = new();

    // ADR-035 D5 — the condition each requested breakpoint carries, keyed by file id +
    // line (see AddBreakpoint: an id is the file, a string is a spelling of it).
    // Absent = unconditional (the ordinary case pays one failed lookup per hit, nothing more).
    private readonly Dictionary<(int FileId, int Line), string> _breakpointConditions = new();

    /// <summary>ADR-035 D5 — the condition of the breakpoint armed at this address, or null
    /// when the breakpoint is unconditional (or the stop is not a breakpoint's). Looked up
    /// through the same site→request map a hit is reported through, so the condition follows
    /// the breakpoint wherever its line actually bound.</summary>
    internal string? BreakpointConditionAt(int pc)
    {
        int siteId = SiteAt(pc);
        if (siteId >= 0 && _breakpointRequests.TryGetValue(siteId, out var request)
            && _breakpointConditions.TryGetValue(
                (request.FileId, request.Line), out string? condition))
            return condition;
        return null;
    }

    /// <summary>ADR-035 D4 — binds the breakpoints that had nowhere to bind. Called when new
    /// code arrives (a consult), which is the moment a breakpoint set on a file that had not
    /// been loaded yet finally has something to attach to.
    ///
    /// <para>This is what makes a launch work at all: the user draws the red dot, presses the
    /// button, and the file is consulted afterwards. Without it the breakpoint is asked for
    /// against an empty program, binds nothing, and is forgotten — and the program runs to
    /// completion untouched, which is exactly what it did.</para></summary>
    internal void RebindPendingBreakpoints()
    {
        if (_requestedBreakpoints.Count == 0) return;

        // Relink first. The set of sites a breakpoint may bind to (BindablePrograms) is rebuilt
        // when a query is set up, not when a file is consulted — so right after a consult it
        // still describes the program as it was before, and the clauses that just arrived are
        // invisible. EnsureCodeLinked would not do it: it sees a linked code space and returns
        // happy. A trivial query is what actually rebuilds the map; inside a running query (a
        // consult goal) it is a nested one, and the running query stays current.
        foreach (var _ in QueryAll("true.")) break;

        // A copy: AddBreakpoint writes to the set (idempotently — it is a set), and
        // enumerating a collection one is adding to is not allowed even when nothing changes.
        // The rebind re-asks for the breakpoint as the user set it — condition included; the
        // 2-arg overload would silently strip it.
        foreach ((string file, int line) in _requestedBreakpoints.ToArray())
            AddBreakpoint(file, line,
                _breakpointConditions.TryGetValue(
                    (Shumway.Core.DebugSiteTable.InternFile(file), line), out string? c)
                    ? c : null);
    }

    /// <summary>ADR-035 — the breakpoint (as the user asked for it) armed at this
    /// address, or null if the stop is not one.</summary>
    internal (string File, int Line)? BreakpointRequestAt(int pc)
    {
        int siteId = SiteAt(pc);
        if (siteId >= 0 && _breakpointRequests.TryGetValue(siteId, out var request))
            return (Shumway.Core.DebugSiteTable.FileName(request.FileId), request.Line);
        return null;
    }

    /// <summary>ADR-035 — the line an <see cref="AddBreakpoint"/> for this line would
    /// actually bind at, or -1 if none. A debugger moves the red dot there.</summary>
    public int BoundLine(string file, int line)
    {
        EnsureCodeLinked();
        return SnapToCompiledLine(Shumway.Core.DebugSiteTable.InternFile(file), line);
    }

    /// <summary>ADR-035 — the line a breakpoint on <paramref name="line"/> binds at, or
    /// -1 for a hollow one.
    ///
    /// <para>A line with a stop site binds where it is. A line without one binds forward
    /// to the next site of the clause it is in — which is how a breakpoint on a rule's
    /// head (whose entry point is its first goal's) or on a blank line inside a body
    /// finds its code. It does not wander past the end of that clause: a breakpoint on a
    /// blank line between predicates, or inside a <c>:- disable_debug.</c> region, has
    /// nothing to bind to, and saying so is better than silently arming a line the user
    /// was not looking at.</para></summary>
    private int SnapToCompiledLine(int fileId, int line)
    {
        foreach (var p in BindablePrograms())
            foreach (int id in p.CompiledSites)
            {
                var site = Shumway.Core.DebugSiteTable.Get(id);
                if (site.FileId == fileId && site.Line == line) return line;
            }

        int best = -1;
        foreach (var p in BindablePrograms())
            foreach (var clause in p.ClauseLines)
            {
                if (clause.FileId != fileId) continue;
                if (line < clause.HeadLine || line > clause.LastLine) continue;
                int target = FirstSiteLineAtOrAfter(fileId, Math.Max(line, clause.FirstLine));
                if (target > 0 && (best < 0 || target < best)) best = target;
            }
        return best;
    }

    /// <summary>The programs a breakpoint binds against: the current one, and the one whose
    /// tables were built last. A consult inside a running query links the new code into a
    /// query nested in it (a directive, <see cref="RebindPendingBreakpoints"/>'s), and the
    /// running query stays current; the armed sites apply to every program that has them.</summary>
    private LinkedProgram[] BindablePrograms()
        => _debugTablesOwner is { } last && !ReferenceEquals(last, _cur)
            ? new[] { _cur, last }
            : new[] { _cur };

    private bool IsBindable(int siteId)
    {
        foreach (var p in BindablePrograms())
            if (p.CompiledSites.Contains(siteId)) return true;
        return false;
    }

    /// <summary>ADR-035 D5+ (Set Next Statement) — every stop site of the clause that
    /// contains <paramref name="pc"/>, as (site pc, source line): the positions the
    /// next-statement pointer can point at. Empty when the pc names no debuggable
    /// clause.</summary>
    internal IReadOnlyList<(int Pc, int Line)> ClauseSites(int pc)
    {
        if (_cur.ClauseStarts.Length == 0 || _cur.StopPcs.Length == 0 || pc < 0)
            return Array.Empty<(int, int)>();
        int i = Array.BinarySearch(_cur.ClauseStarts, pc);
        if (i < 0) i = ~i - 1;
        if (i < 0) return Array.Empty<(int, int)>();
        int start = _cur.ClauseStarts[i];
        int end = i + 1 < _cur.ClauseStarts.Length ? _cur.ClauseStarts[i + 1] : int.MaxValue;

        var result = new List<(int, int)>();
        int j = Array.BinarySearch(_cur.StopPcs, start);
        if (j < 0) j = ~j;
        for (; j < _cur.StopPcs.Length && _cur.StopPcs[j] < end; j++)
        {
            var site = Shumway.Core.DebugSiteTable.Get(_cur.StopSiteIds[j]);
            result.Add((_cur.StopPcs[j], site.Line));
        }
        return result;
    }

    /// <summary>ADR-035 D5+ — every clause of the predicate whose code contains
    /// <paramref name="pc"/>: its entry address (the head-matching code — where a
    /// re-enter jumps) and its head's source span. What a Set Next Statement aimed at a
    /// sibling clause's head resolves against.</summary>
    internal IReadOnlyList<(int ClauseStartPc, int FileId, int HeadLine, int FirstLine)>
        ClauseHeadTargets(int pc)
    {
        var result = new List<(int, int, int, int)>();
        int i = IndexOfPredicateAt(pc);
        if (i < 0 || _cur.ClauseStarts.Length == 0) return result;
        var entries = SortedPredicateEntries();
        int predStart = entries[i];
        var pred = _cur.Map![predStart];
        if (!WithinPredicate(pred, predStart, pc)) return result;
        int predEnd = predStart + pred.Bytecode.Length;

        int j = Array.BinarySearch(_cur.ClauseStarts, predStart);
        if (j < 0) j = ~j;
        for (; j < _cur.ClauseStarts.Length && _cur.ClauseStarts[j] < predEnd; j++)
        {
            int clauseStart = _cur.ClauseStarts[j];
            var sites = ClauseSites(clauseStart);
            if (sites.Count == 0) continue;
            int firstSite = SiteAt(sites[0].Pc);
            if (firstSite < 0) continue;
            var info = Shumway.Core.DebugSiteTable.Get(firstSite);
            if (ClauseLineSpan(info.FileId, info.Line) is not { } span) continue;
            result.Add((clauseStart, info.FileId, span.HeadLine, span.FirstLine));
        }
        return result;
    }

    /// <summary>ADR-035 D5+ — the entry address of the predicate whose code contains
    /// <paramref name="pc"/>, or -1. The re-enter dispatch intercept matches on it.</summary>
    internal int PredicateAddressOf(int pc)
    {
        int i = IndexOfPredicateAt(pc);
        if (i < 0) return -1;
        int predStart = SortedPredicateEntries()[i];
        return WithinPredicate(_cur.Map![predStart], predStart, pc)
            ? predStart : -1;
    }

    /// <summary>ADR-035 D5+ — the source span of the debuggable clause that contains
    /// <paramref name="line"/> in <paramref name="fileId"/>: where its head is written and
    /// the first/last stoppable lines. Used to recognise a Set Next Statement aimed at the
    /// head (a line in [HeadLine, FirstLine)) as the back-to-head rewind. Null when no
    /// clause spans the line.</summary>
    internal (int HeadLine, int FirstLine, int LastLine)? ClauseLineSpan(int fileId, int line)
    {
        foreach (var c in _cur.ClauseLines)
        {
            if (c.FileId != fileId) continue;
            if (line >= c.HeadLine && line <= c.LastLine)
                return (c.HeadLine, c.FirstLine, c.LastLine);
        }
        return null;
    }

    private int FirstSiteLineAtOrAfter(int fileId, int line)
    {
        int best = -1;
        foreach (var p in BindablePrograms())
            foreach (int id in p.CompiledSites)
            {
                var site = Shumway.Core.DebugSiteTable.Get(id);
                if (site.FileId != fileId || site.Line < line) continue;
                if (best < 0 || site.Line < best) best = site.Line;
            }
        return best;
    }

    /// <summary>ADR-035 — disarms the breakpoint the user set on this source line. The
    /// line is snapped exactly as <see cref="AddBreakpoint"/> snapped it, or a breakpoint
    /// set on a rule's head could never be removed from the head line it is drawn
    /// on.</summary>
    public void RemoveBreakpoint(string file, int line)
    {
        lock (_debugArmGate)   // vs query setup: see AddBreakpoint
        {
            _requestedBreakpoints.Remove((file, line));
            int fileId = Shumway.Core.DebugSiteTable.InternFile(file);
            _breakpointConditions.Remove((fileId, line));
            int target = SnapToCompiledLine(fileId, line);
            if (target < 0) target = line;

            foreach (int id in Shumway.Core.DebugSiteTable.SitesOnLine(fileId, target))
            {
                _breakpointSites.Remove(id);
                _breakpointRequests.Remove(id);
            }
            RefreshBreakpoints();
        }
    }

    /// <summary>ADR-035 — links the code space if no query has yet done so, which is
    /// what makes the engine's stop sites known. A trivial goal is the cheapest way
    /// to ask for exactly the work a query's setup does.</summary>
    private void EnsureCodeLinked()
    {
        if (_cur.Map is not null) return;
        foreach (var _ in QueryAll("true.")) break;
    }

    /// <summary>ADR-035 — turns last-call optimisation on or off for queries from here
    /// on. A debugger turns it off, because LCO reclaims a predicate's frame before its
    /// final goal runs and a frame the machine has reclaimed is a frame the debugger
    /// cannot show. To change it for the query already running — which is what a
    /// debugger stopped inside one actually wants — see
    /// <see cref="Debugging.DebugService.SetLastCallOptimisation"/>, or set the
    /// <c>debug_lco</c> prolog flag from a goal.</summary>
    public void SetDebugLastCall(bool on) => _flags.DebugLco = on;

    public void ClearBreakpoints()
    {
        lock (_debugArmGate)   // vs query setup: see AddBreakpoint
        {
            _requestedBreakpoints.Clear();
            _breakpointConditions.Clear();
            _breakpointSites.Clear();
            _breakpointRequests.Clear();
            RefreshBreakpoints();
        }
    }

    /// <summary>ADR-035 — re-applies the patches to the buffer the debugged activation is
    /// executing right now, so a breakpoint set or cleared while a query is stopped takes effect
    /// on that same query. A no-op before the first query, where the next
    /// <see cref="SetupQueryFromTerm"/> will do it anyway.
    ///
    /// <para>The buffer comes from the live activation, never from a cached reference: a
    /// mid-query <c>assertz</c> can reallocate the bytecode array (grow-and-copy), and the
    /// activation then runs the new array. Un-patching a stale cached array would restore a dead
    /// buffer and leave the live one with an orphaned <c>Break</c> byte — the crash this replaces.
    /// Whatever the activation runs now is the one and only buffer to touch; if it did not change,
    /// it is the same array, and if it did, it is the new one.</para></summary>
    private void RefreshBreakpoints()
    {
        // The current program's activation is the query in flight (or the one just stopped):
        // the one running, a query nested in it switching back when it stops, so this is the
        // buffer the code the user is looking at actually runs — following a mid-query realloc.
        _breakpointSitesVersion++;
        byte[]? live = _cur.Engine?.CurrentProgram ?? _cur.Breakpoints.Program;
        if (live is null) return;
        SyncBreakpoints(_cur, live);
    }

    /// <summary>ADR-035 — makes the Break bytes in <paramref name="program"/>, the array
    /// <paramref name="p"/>'s activation runs, agree with the armed sites. Removes the patches
    /// the array's record holds, then patches what is armed now in the code setup linked and in
    /// the code linked into the array while queries ran (the activations on the array share its
    /// bytes), recording each original byte for the interpreter to re-dispatch a
    /// <c>Break</c>.</summary>
    private void SyncBreakpoints(LinkedProgram p, byte[] program)
    {
        var record = p.Breakpoints;
        foreach (var (pc, original) in record.Patches)
        {
            if ((uint)pc < (uint)program.Length
                && program[pc] == (byte)Shumway.Core.Opcode.Break)
                program[pc] = original;
            else
            {
                // We recorded a Break at this pc but the buffer the activation runs has none.
                // The guard above keeps us from writing a stale original over live code, but
                // this should never happen — it means the breakpoint table drifted from the
                // executed buffer, exactly the class of bug this design exists to prevent, so
                // surface it loudly for investigation rather than papering over it.
                string msg = $"breakpoint table out of step: recorded a Break at pc={pc} but "
                    + $"the live buffer holds 0x{(pc < program.Length ? program[pc] : 0):X2}";
                Debugging.ShumwayDebugHelper.DiagLine("[Shumway diag] " + msg);
                System.Diagnostics.Debug.Fail(msg);
            }
        }
        record.Patches.Clear();
        record.SitesVersion = _breakpointSitesVersion;

        if (_breakpointSites.Count == 0) return;
        if (p.Map is not null) PatchArmedSites(record, program, p.Map);
        if (record.LiveCode is not null) PatchArmedSites(record, program, record.LiveCode);
    }

    private void PatchArmedSites(BreakpointRecord record, byte[] program,
        IEnumerable<KeyValuePair<int, Shumway.Compiler.Wam.CompiledPredicate>> preds)
    {
        foreach (var (predAddr, pred) in preds)
            foreach (var stop in pred.DebugStops)
            {
                if (!_breakpointSites.Contains(stop.SiteId)) continue;
                int pc = predAddr + stop.Offset;
                if ((uint)pc >= (uint)program.Length) continue;
                if (record.Patches.ContainsKey(pc)) continue;   // one site, many clauses
                record.Patches[pc] = program[pc];
                program[pc] = (byte)Shumway.Core.Opcode.Break;
            }
    }

    /// <summary>ADR-035 — the source site at this program address, or -1 if the
    /// address is not a stop site. What a session that receives <c>OnBreak(pc)</c>
    /// uses to say where it stopped.</summary>
    public int SiteAt(int pc)
    {
        int i = Array.BinarySearch(_cur.StopPcs, pc);
        return i >= 0 ? _cur.StopSiteIds[i] : -1;
    }

    /// <summary>ADR-035 — the source site this program address is inside: the last
    /// stop site at or before it. A pc in the middle of a goal's instructions —
    /// which is where the four ports find it — belongs to the goal whose site
    /// precedes it. Returns -1 before the first site in the program.</summary>
    public int SiteAtOrBefore(int pc)
    {
        if (_cur.StopPcs.Length == 0) return -1;
        int i = Array.BinarySearch(_cur.StopPcs, pc);
        if (i < 0) i = ~i - 1;
        return i >= 0 ? _cur.StopSiteIds[i] : -1;
    }

    /// <summary>As <see cref="SiteAtOrBefore"/>, but only within the predicate that
    /// contains <paramref name="pc"/> — the display question. A frame inside code
    /// compiled without sites (the prelude, a library, a <c>:- disable_debug.</c>
    /// region) must answer "no location": the backward scan otherwise inherits the
    /// last site of whatever debuggable predicate precedes it in the code space and
    /// blames an unrelated file, line and all, with complete confidence.</summary>
    public int SiteWithinPredicate(int pc)
    {
        if (_cur.StopPcs.Length == 0) return -1;
        int i = Array.BinarySearch(_cur.StopPcs, pc);
        if (i < 0) i = ~i - 1;
        if (i < 0) return -1;
        int predIdx = IndexOfPredicateAt(pc);
        if (predIdx >= 0 && _cur.StopPcs[i] < SortedPredicateEntries()[predIdx]) return -1;
        return _cur.StopSiteIds[i];
    }

    /// <summary>ADR-035 — the first clause at or after a predicate's entry address. A
    /// predicate does not begin with its clause: the dispatch prologue comes first, and the
    /// frame map is keyed by clause. Used for the top-level query, whose own address is the
    /// only thing we know about it.</summary>
    private int FirstClauseStartAtOrAfter(int predicateAddress)
    {
        if (_cur.ClauseStarts.Length == 0) return -1;
        int i = Array.BinarySearch(_cur.ClauseStarts, predicateAddress);
        if (i < 0) i = ~i;                       // the first clause that starts after it
        return i < _cur.ClauseStarts.Length ? _cur.ClauseStarts[i] : -1;
    }

    /// <summary>ADR-035 — the clause executing at this program address.</summary>
    private Shumway.Compiler.Wam.DebugClauseFrame? ClauseAt(int pc)
    {
        if (_cur.ClauseStarts.Length == 0 || pc < 0) return null;
        int i = Array.BinarySearch(_cur.ClauseStarts, pc);
        if (i < 0) i = ~i - 1;
        if (i < 0) return null;
        var clause = _cur.ClauseFrames[i];
        return pc < clause.End ? clause : null;
    }

    /// <summary>ADR-035 — one entry of the Prolog call stack, with the variables of the
    /// clause it is running, rendered as the user wrote them.</summary>
    public readonly record struct DebugFrame(
        string Name, int Arity, string File, int Line, int Pc,
        IReadOnlyList<(string Name, string Value)> Variables)
    {
        /// <summary>ADR-035 — the frame as the CALL it is: the head's arguments with their
        /// current values, parenthesised and ready to display — <c>(120, foo/2, _G5)</c> —
        /// instantiating as the clause runs. Empty when the clause was not compiled
        /// debuggable (there is no head skeleton to fill in), and for the query and the
        /// omitted-frames sentence, which are not calls.</summary>
        public string HeadArgs { get; init; } = "";

        /// <summary>ADR-035 — which clause of its predicate this frame is running, 1-based,
        /// in source order: the <c>!2</c> of <c>total(...)!2</c>. Zero when unknown.</summary>
        public int ClauseNumber { get; init; }

        /// <summary>ADR-035 D5+ — the source lines Set Next Statement accepts on this
        /// frame (cross-frame moves rewind the frames above it first). Filled by the
        /// debug service when a stop is published; empty otherwise.</summary>
        public IReadOnlyList<int> SetNextLines { get; init; } = Array.Empty<int>();

        /// <summary>Residual constraints of this frame's attributed variables, one entry
        /// per owner variable: (<c>X</c>, <c>X in 6..9, X #&lt; Y</c>). Filled by the
        /// debug service at a stop (the projection runs the attribute hooks in a nested
        /// evaluation); empty when no frame variable is attributed.</summary>
        public IReadOnlyList<(string Name, string Goals)> Residuals { get; init; }
            = Array.Empty<(string, string)>();

        /// <summary>The frame variables that are attributed, with the heap address of
        /// their cell on the captured activation — what the residual projection
        /// transplants. Capture-internal; never serialized.</summary>
        internal IReadOnlyList<(string Name, int Addr)> AttVarSlots { get; init; }
            = Array.Empty<(string, int)>();

        public override string ToString() => $"{Name}/{Arity} at {File}:{Line}";
    }

    /// <summary>ADR-035 — the Prolog call stack, innermost frame first, recomposed
    /// from the activation's environment chain. Never from the C# stack: the Tier-0
    /// interpreter runs the whole program inside one <c>Dispatch</c> frame, so the
    /// C# stack says nothing about where Prolog is.
    ///
    /// <para>What the machine reclaims, the debugger cannot show. A predicate whose
    /// frame last-call optimisation has already popped is not on this list — which
    /// is exactly why debug code compiles its last call as
    /// <c>debug_lastcall</c> and a debugger turns <c>debug_lco</c> off.</para></summary>
    public IReadOnlyList<DebugFrame> CaptureFrames(Activation engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return CaptureFrames(engine, engine.P, engine.E, engine.Cp, liveTop: true);
    }

    /// <summary>ADR-035 — the call stack of a computation the machine is not standing
    /// in. At the redo port the machine has not yet restored the choice point, so
    /// <c>P</c> and the environment chain still describe the computation that just
    /// failed; the stack the debugger must show is the one the retried clause will run
    /// in, which the choice point carries.</summary>
    public IReadOnlyList<DebugFrame> CaptureFrames(
        Activation engine, int pc, int e, int cp, bool liveTop = false)
    {
        ArgumentNullException.ThrowIfNull(engine);

        // Two passes, and the reason is the deep stack. A recursion 2 700 frames deep is a
        // real thing to be stopped in, and nobody reads 2 700 frames: what they read is the
        // few at the top (where they are) and the few at the bottom (how they got in). Between
        // them is the same clause 2 600 times.
        //
        // Building all of them means rendering every variable of every one — the expensive
        // part of a stop by far — and then not showing most of them, because the stack has to
        // cross a fixed-size buffer. So the first pass finds the frames and nothing else
        // (a binary search apiece), and the second builds only the ones that will be seen,
        // with one synthetic frame in the middle saying how many are not.
        var sites = new List<(int Pc, int Env)>();
        CollectFrameSites(engine, sites, pc, e, cp, liveTop);

        // One bag per capture: the frames of one stop share their bindings, and their
        // renderings — see DebugValueBag.
        var bag = new DebugValueBag(this, engine);

        var frames = new List<DebugFrame>();
        var plan = BuildFramePlan(sites);
        for (int k = 0; k < plan.Shown.Length; k++)
        {
            if (plan.OmittedCount > 0 && k == plan.OmitAfter)
                frames.Add(new DebugFrame(
                    plan.OmittedCount == 1
                        ? "... 1 frame omitted ..."
                        : $"... {plan.OmittedCount:N0} frames omitted ...",
                    OmittedFramesArity, "", 0, -1, Array.Empty<(string, string)>()));
            int idx = plan.Shown[k];
            AddFrame(engine, frames, sites[idx].Pc, sites[idx].Env, bag);
        }
        return frames;
    }

    /// <summary>ADR-035 — the (pc, environment) behind one frame of the current stop's
    /// display list, by the index the debugger's frames carry. Mirrors
    /// <see cref="CaptureFrames(Activation, int, int, int)"/>'s head/tail selection exactly,
    /// omitted-frames sentence included (that index answers false: it is not a frame).
    /// What the Immediate window's goal evaluation resolves a frame index against.</summary>
    internal bool TryGetDisplayFrameContext(
        Activation engine, int displayIndex, out int pc, out int env)
    {
        pc = -1;
        env = -1;
        if (displayIndex < 0) return false;
        // ADR-035 D5+ — a pending clause re-enter is presented as a synthetic top frame
        // (the chosen predicate at its chosen head, not yet entered — no machine context
        // exists for it). Display indices from the debugger include it; the real frames
        // shift down by one. Centralised here because every display-index consumer
        // (Set Next Statement, the Immediate window's goal evaluation, bind-into-frame)
        // resolves through this method.
        if (engine.DebugClauseEntryArmed)
        {
            if (displayIndex == 0) return false;
            displayIndex--;
        }
        var sites = new List<(int Pc, int Env)>();
        // liveTop, like CaptureFrames(engine): the display indices must align with the
        // stack the debugger shows.
        CollectFrameSites(engine, sites, engine.P, engine.E, engine.Cp, liveTop: true);

        var plan = BuildFramePlan(sites);
        if (plan.OmittedCount <= 0)
        {
            if (displayIndex >= plan.Shown.Length) return false;
            (pc, env) = sites[plan.Shown[displayIndex]];
            return true;
        }
        if (displayIndex < plan.OmitAfter)
        {
            (pc, env) = sites[plan.Shown[displayIndex]];
            return true;
        }
        if (displayIndex == plan.OmitAfter) return false;   // "... N frames omitted ..."
        int si = displayIndex - 1;                          // past the sentence
        if (si >= plan.Shown.Length) return false;
        (pc, env) = sites[plan.Shown[si]];
        return true;
    }

    /// <summary>ADR-035 D5+ — the frame's variables as terms and as heap addresses on the
    /// suspended activation, which is what the bind-into-frame commit needs: the address is
    /// the real cell a committed binding unifies against, where the term is only a copy.
    /// <c>Addr</c> is the dereferenced slot address for a heap-referencing slot, or -1 when
    /// the slot holds an inline value (bound immediate — nothing to bind into) or could not
    /// be read. <c>IsAttVar</c> flags an attributed variable (bind-into-frame refuses those:
    /// unifying one schedules hook wakeups the suspended machine is in no state to run).</summary>
    internal IReadOnlyList<(string Name, Term Value, int Addr, bool IsAttVar)>
        MaterializeFrameVariablesWithAddresses(Activation engine, int pc, int env)
    {
        var clause = ClauseAt(pc);
        if (env < 0 || clause is null || clause.Value.Variables.Count == 0)
            return Array.Empty<(string, Term, int, bool)>();

        var result = new List<(string, Term, int, bool)>();
        foreach (var v in clause.Value.Variables)
        {
            try
            {
                Cell cell = engine.GetY(env, v.Slot);
                if (cell.Tag is Tag.RawInt or Tag.PstrBuffer) continue;
                int at;
                int addr = -1;
                if (cell.Tag == Tag.Ref)
                {
                    at = engine.Deref(cell.AsHeapIndex);
                    addr = at;
                }
                else if (cell.Tag == Tag.AttVar)
                {
                    // The slot holds the AttVar cell directly (unification copies the
                    // value cell); its home address is the identity everything keys on.
                    at = cell.AsHeapIndex;
                    addr = at;
                }
                else
                {
                    at = engine.AllocateHeap(1);
                    engine.SetHeap(at, cell);
                }
                bool isAttVar = addr >= 0 && engine.GetHeap(addr).Tag == Tag.AttVar;
                result.Add((v.Name, TermReader.Materialize(engine, at), addr, isAttVar));
            }
            catch (Exception)
            {
                // Best-effort, like every frame read: a value that cannot be materialized
                // leaves its variable free rather than failing the whole evaluation.
            }
        }
        return result;
    }

    /// <summary>Builds the attvar transplant terms for a set of attributed variables of a
    /// suspended activation: the <c>ag(Module, AttrValue, Var)</c> triples the prelude's
    /// <c>'$dbg_residuals'/2</c> / <c>'$dbg_attach'/1</c> reattach onto an evaluation
    /// activation's fresh variables. The walk is transitive over attribute values (a
    /// hook may read a sibling variable's attribute — clpz's <c>rel_tuple</c>), exactly
    /// like <c>'$copy_term_3_prep'/3</c>'s; variable identity is preserved by naming
    /// every source variable <c>_G&lt;addr&gt;</c>, the same name
    /// <see cref="TermReader.Materialize"/> gives it, so one materialisation of a goal
    /// mentioning both lands them on the same fresh variable. The source activation is
    /// only read.</summary>
    /// <summary>The suspended activation whose attributed variables are being
    /// transplanted into a debug evaluation — what <c>'$dbg_fix_foreign'/1</c> reads
    /// per-activation foreign payloads from (clpfd's native domains). Set around each
    /// evaluation that carries a transplant; null otherwise.</summary>
    internal Activation? DebugTransplantSource;

    internal (Term AttrInfo, Term Roots, List<int> RootAddrs)? BuildResidualAttrInfo(
        Activation source, IEnumerable<int> rootAddrs)
    {
        var attvars = new List<int>();
        var seen = new HashSet<int>();
        var seenStructs = new HashSet<int>();
        foreach (int a in rootAddrs)
            if (seen.Add(a)) attvars.Add(a);
        if (attvars.Count == 0) return null;

        var infos = new List<Term>();
        for (int i = 0; i < attvars.Count; i++)
        {
            int vAddr = attvars[i];
            var vVar = new VarTerm("_G" + vAddr);
            foreach (int moduleId in source.AttrModules(vAddr))
            {
                int valueIdx = source.GetAttr(vAddr, moduleId);
                if (valueIdx < 0) continue;
                MetaBuiltins.CollectAttvars(source, Cell.Ref(valueIdx), attvars, seen, seenStructs);
                Term attrValue = TermReader.Materialize(source, valueIdx);
                string moduleName = AtomTable.GetById(moduleId)?.Name ?? "";
                if (moduleName.Length == 0) continue;
                infos.Add(new CompoundTerm("ag",
                    new Term[] { new AtomTerm(moduleName), attrValue, vVar }));
            }
        }
        if (infos.Count == 0) return null;

        static Term BuildList(IReadOnlyList<Term> items)
        {
            Term tail = new AtomTerm("[]");
            for (int i = items.Count - 1; i >= 0; i--)
                tail = new CompoundTerm(".", new[] { items[i], tail });
            return tail;
        }

        var roots = new List<Term>(attvars.Count);
        foreach (int a in attvars) roots.Add(new VarTerm("_G" + a));
        return (BuildList(infos), BuildList(roots), attvars);
    }

    /// <summary>ADR-035 — what a nested Immediate-window evaluation brackets itself with.
    ///
    /// <para>An evaluated goal runs as a real query — <c>SetupQueryFromTerm</c>, a fresh
    /// activation, the live database — which is exactly the semantics asked for
    /// (an <c>assertz</c> persists like any mid-query nested activation's). Its setup links
    /// a program of its own and makes it current; the suspended query — the one the user is
    /// stopped in, and will resume with F5 — keeps its own (<see cref="LinkedProgram"/>),
    /// and the scope names it, with the label the host gave the query, to put back.</para></summary>
    internal sealed class DebugEvalScope
    {
        public LinkedProgram Program = null!;
        public string? Label;
    }

    internal DebugEvalScope BeginDebugEvaluation()
    {
        var scope = new DebugEvalScope { Program = _cur, Label = QueryLabel };
        _debugEvalDepth++;
        return scope;
    }

    internal void EndDebugEvaluation(DebugEvalScope scope)
    {
        _debugEvalDepth--;
        _cur = scope.Program;
        QueryLabel = scope.Label;
        _lastQueryEngine = scope.Program.Engine;
    }

    /// <summary>ADR-035 D5 — how many debug evaluations (Immediate-window goals, breakpoint
    /// conditions) are running right now. While one is, the outer query is suspended
    /// mid-flight — its activation, its Break bytes, its in-flight choice points all live in
    /// the current code space — so a nested query's setup must not treat itself as the safe
    /// point it usually is: no auto-compaction ("no in-flight choice points hold
    /// addresses into it" premise is false here; the compaction is merely deferred to the
    /// next real query), and no breakpoint re-sync (the armed table describes the outer
    /// query's buffer and must keep doing so).</summary>
    private int _debugEvalDepth;

    /// <summary>How many frames a stop carries before it starts leaving some out, and how
    /// they are divided when it does: the innermost <see cref="HeadFrames"/> — where the
    /// machine is — and the outermost <see cref="TailFrames"/> — how it got there. What lies
    /// between is the middle of a recursion, and it is the same clause over and over.</summary>
    private const int MaxFrames = 120;
    private const int HeadFrames = 80;
    private const int TailFrames = 20;

    /// <summary>The longest cycle the recursion detector looks for — a period of predicates
    /// that repeats down the stack (1 = plain recursion, 2 = mutual, and so on).</summary>
    private const int MaxCyclePeriod = 8;

    /// <summary>The arity of the "... N frames omitted ..." frame — not a predicate, and not
    /// the query either (which is -1). A debugger renders a negative arity as no arity at
    /// all, so it shows as the sentence it is.</summary>
    private const int OmittedFramesArity = -2;

    /// <summary>ADR-035 — which site indices a stop displays, and where the
    /// "... N frames omitted ..." sentence falls among them. <see cref="Shown"/> lists the
    /// site indices to render, in display order (innermost first); <see cref="OmitAfter"/> is
    /// how many of them precede the sentence (-1 when nothing is elided); <see cref="OmittedCount"/>
    /// is how many sites the sentence stands for.</summary>
    private readonly record struct FramePlan(int[] Shown, int OmitAfter, int OmittedCount);

    /// <summary>ADR-035 — the display plan for a captured stack: the single place that decides
    /// which frames to show and which to elide, so <see cref="CaptureFrames(Activation, int, int, int)"/>
    /// and <see cref="TryGetDisplayFrameContext"/> can never disagree about it.
    ///
    /// <para>Under <see cref="MaxFrames"/> every frame shows. Over it the middle is left out —
    /// but a stack that deep is almost always a recursion, the same short cycle of predicates
    /// repeated hundreds of times, and a blind head/tail cut slices through the middle of a
    /// cycle at each edge. <see cref="TryBuildCyclePlan"/> keeps the same budget — the innermost
    /// <see cref="HeadFrames"/> and outermost <see cref="TailFrames"/>, so the display never
    /// shrinks below ~100 frames — but snaps each cut to a cycle boundary, so both ends show
    /// whole cycles: the innermost (where the machine is) and the outermost (where the recursion
    /// started, together with the non-recursive frames that led into it). A cut may keep a few
    /// frames more than the budget to reach the boundary; that is deliberate. Seeing the origin
    /// end whole is what lets a user read where the chain came from and Run-to-cursor onto the
    /// goal after it. Falls back to a blind head/tail cut when there is no cycle spanning the
    /// cut region.</para></summary>
    private static FramePlan BuildFramePlan(IReadOnlyList<(int Pc, int Env)> sites)
    {
        int n = sites.Count;
        if (n <= MaxFrames)
        {
            var all = new int[n];
            for (int i = 0; i < n; i++) all[i] = i;
            return new FramePlan(all, -1, 0);
        }

        if (TryBuildCyclePlan(sites, out var cyclePlan)) return cyclePlan;

        // Fallback: innermost HeadFrames + the sentence + outermost TailFrames.
        var shown = new int[HeadFrames + TailFrames];
        for (int i = 0; i < HeadFrames; i++) shown[i] = i;
        for (int i = 0; i < TailFrames; i++) shown[HeadFrames + i] = n - TailFrames + i;
        return new FramePlan(shown, HeadFrames, n - HeadFrames - TailFrames);
    }

    /// <summary>Detect the dominant repeating cycle in the stack and build a plan that cuts on
    /// its boundaries. The signature of a frame is its code position (<c>Pc</c>): the same pc
    /// is the same clause resumed at the same call site, so a recursion — however its clauses
    /// are selected — reads as a run of identical pcs (plain recursion, period 1) or a run that
    /// repeats every P frames (mutual recursion, period P). Returns false when no cycle is long
    /// enough to elide, or when the frames outside the cycle are themselves too many to show.</summary>
    private static bool TryBuildCyclePlan(
        IReadOnlyList<(int Pc, int Env)> sites, out FramePlan plan)
    {
        plan = default;
        int n = sites.Count;

        // The longest contiguous block that repeats with a period of at most MaxCyclePeriod.
        int bestStart = -1, bestPeriod = 0, bestLen = 0;
        for (int p = 1; p <= MaxCyclePeriod; p++)
        {
            int i = 0;
            while (i < n)
            {
                int runStart = i;
                while (i + p < n && sites[i].Pc == sites[i + p].Pc) i++;
                if (i > runStart)
                {
                    int len = (i - runStart) + p;   // periodic block [runStart, runStart+len)
                    if (len > bestLen) { bestLen = len; bestStart = runStart; bestPeriod = p; }
                }
                i++;
            }
        }

        if (bestStart < 0) return false;

        int fullCycles = bestLen / bestPeriod;
        if (fullCycles < 2) return false;           // not a recursion worth cutting on

        int bandStart = bestStart;
        int bandEnd = bestStart + fullCycles * bestPeriod;   // exclusive, whole cycles

        // Keep the head/tail budget, but move each cut onto a cycle boundary of the band so the
        // two ends show whole cycles. The inner cut rounds up (>= HeadFrames), the outer cut
        // rounds down (leaves >= TailFrames), so the display stays at least HeadFrames+TailFrames.
        int innerCut = SnapUpToCycle(HeadFrames, bandStart, bandEnd, bestPeriod);
        int outerCut = SnapDownToCycle(n - TailFrames, bandStart, bandEnd, bestPeriod);

        int omitted = outerCut - innerCut;
        if (omitted < bestPeriod) return false;     // the band does not span the cut — head/tail

        // Shown = [0, innerCut) ++ [outerCut, n): the innermost budget (ending on a boundary),
        // then everything from the outer boundary — the outermost whole cycles and the
        // non-recursive frames that started the chain.
        int shownCount = innerCut + (n - outerCut);
        var shown = new int[shownCount];
        int k = 0;
        for (int i = 0; i < innerCut; i++) shown[k++] = i;
        for (int i = outerCut; i < n; i++) shown[k++] = i;

        plan = new FramePlan(shown, innerCut, omitted);
        return true;
    }

    /// <summary>The smallest cycle boundary at or after <paramref name="x"/> within the band
    /// [<paramref name="bandStart"/>, <paramref name="bandEnd"/>); <paramref name="x"/> itself
    /// when it is before the band (nothing to snap), <paramref name="bandEnd"/> when past it.</summary>
    private static int SnapUpToCycle(int x, int bandStart, int bandEnd, int period)
    {
        if (x <= bandStart) return x;
        if (x >= bandEnd) return bandEnd;
        int m = (x - bandStart + period - 1) / period;   // ceil
        return Math.Min(bandStart + m * period, bandEnd);
    }

    /// <summary>The largest cycle boundary at or before <paramref name="x"/> within the band;
    /// clamped to the band's ends.</summary>
    private static int SnapDownToCycle(int x, int bandStart, int bandEnd, int period)
    {
        if (x <= bandStart) return bandStart;
        if (x >= bandEnd) return bandEnd;
        int m = (x - bandStart) / period;                // floor
        return bandStart + m * period;
    }

    /// <summary>Pass one: Where the frames are — a (pc, environment) pair each — without
    /// building any of them. Same walk, same rules, same stopping condition (the query is the
    /// bottom of every stack).</summary>
    private void CollectFrameSites(
        Activation engine, List<(int Pc, int Env)> sites, int pc, int e, int cp,
        bool liveTop = false)
    {
        // The environment chain holds exactly the clauses that have a frame, innermost
        // first. Only the clause we are standing in can be frameless (a frameless
        // clause makes no non-tail call, so it can never be a caller waiting to
        // resume) — and if it is, the first environment on the chain is already its
        // caller's. That one question decides the whole alignment.
        var envs = new List<int>();
        foreach (int env in engine.EnumerateEnvChain(e)) envs.Add(env);
        bool ownFrame = ClauseAt(pc)?.HasFrame ?? false;

        if (AddSite(sites, pc, ownFrame && envs.Count > 0 ? envs[0] : -1))
            return;

        // At a live port in a clause whose environment is allocated, the caller chain is
        // exactly the saved continuations on the environment chain, and the Cp register is
        // dead state: between two calls of the body it still holds the previous completed
        // call's return address. Yielding it fabricated a ghost frame — the same clause
        // shown twice, once at the current goal and once at the goal that already returned
        // (surfaced by prueba.pl's fuzzy/0 after member/2: a real predicate call sets Cp
        // where a builtin does not, so it took a prelude rule mid-body to expose it). The
        // redo path is different: there pc is the retried clause but its environment does
        // not exist yet (allocate has not re-run), e/cp are the CALLER's — for that shape
        // the register is the continuation, and the legacy walk below stands.
        if (liveTop && ownFrame && envs.Count > 0)
        {
            for (int i = 0; i < envs.Count; i++)
            {
                int returnPc = engine.EnvSavedCp(envs[i]);
                if (returnPc < 0) break;
                // Step back a byte to land inside the call itself (see below).
                if (AddSite(sites, returnPc - 1, i + 1 < envs.Count ? envs[i + 1] : -1))
                    return;
            }
            return;
        }

        int envIndex = ownFrame ? 1 : 0;
        foreach (int returnPc in engine.EnumerateCallReturnAddresses(e, cp))
        {
            // A return address points at the instruction after the call, which is
            // where the next goal's code begins — so looking its line up directly
            // would blame a caller for the goal it has not run yet. Step back a byte
            // to land inside the call itself, the goal the frame is really waiting on.
            //
            // The query is the bottom of the stack, and it is not recursive: once it is on
            // the list, the walk is done. What lies past it is the address the query returns
            // to — the top level's own code, which no Prolog frame describes — and it looked
            // enough like the wrapper to be named `?-` a second time. One query, one frame.
            if (AddSite(sites, returnPc - 1, envIndex < envs.Count ? envs[envIndex] : -1))
                break;
            envIndex++;
        }
    }

    /// <summary>Records one frame's site, if the address names a predicate at all. Returns
    /// true when it was the QUERY's — the bottom of the stack, and the end of the walk.
    /// </summary>
    private bool AddSite(List<(int Pc, int Env)> sites, int pc, int env)
    {
        int i = IndexOfPredicateAt(pc);
        if (i < 0) return false;
        int entry = SortedPredicateEntries()[i];
        var pred = _cur.Map![entry];
        // ADR-035 fully-transparent control: a ,/;/-> construct (or its lowered
        // $shum_disj_N / $call_* plumbing) is flow, not a goal — it takes no frame in
        // the call stack. Skip it but keep walking; the caller advances envIndex
        // regardless, so the next real frame still pairs with its own environment.
        // A dynamic clause past it is not its code.
        if (IsTransparentControlFunctor(pred.FunctorId) && !PastPredicate(pred, entry, pc))
            return false;
        sites.Add((pc, env));
        return IsQueryEntry(i);
    }

    /// <summary>The predicate whose code contains <paramref name="pc"/>, as an index into
    /// <see cref="SortedPredicateEntries"/>; -1 when the address names none.</summary>
    private int IndexOfPredicateAt(int pc)
    {
        if (_cur.Map is null || pc < 0) return -1;
        var entries = SortedPredicateEntries();
        int i = Array.BinarySearch(entries, pc);
        if (i < 0) i = ~i - 1;
        return i;
    }

    private bool IsQueryEntry(int entryIndex)
    {
        var pred = _cur.Map![SortedPredicateEntries()[entryIndex]];
        var (atomId, _) = FunctorTable.Lookup(pred.FunctorId);
        return DemangleLocalName(AtomTable.GetById(atomId)?.Name ?? "?") == "__query__";
    }

    /// <summary>Is this address really inside the predicate the binary search landed on, or
    /// did the search merely clamp to it? The search takes the last entry at or before the
    /// address, so an address past the end of every predicate — a return into the launcher,
    /// say — comes back named as the last one, which is a guess and not a fact.</summary>
    private static bool WithinPredicate(
        Shumway.Compiler.Wam.CompiledPredicate pred, int predicateAddress, int pc)
        => pc >= predicateAddress && pc < predicateAddress + pred.Bytecode.Length;

    /// <summary>The name of a frame in code added to an activation's array while queries
    /// ran that no chain names (<see cref="DynamicChunkOwner"/>): the chain code that holds
    /// the clauses. No predicate is linked there, so which one it is goes unsaid rather
    /// than wrong; arity -1 says the frame is not a Name/Arity.</summary>
    internal const string DynamicClauseFrame = "<dynamic clause>";

    /// <summary>Whether <paramref name="pc"/> lies past the code of
    /// <paramref name="pred"/>, the nearest predicate linked at or below it: a
    /// clause chunk appended while queries ran, which no map names.</summary>
    internal static bool PastPredicate(Shumway.Compiler.Wam.CompiledPredicate pred, int entry, int pc)
        => pc >= entry + pred.Bytecode.Length;

    /// <summary>A call stack is a column, not a page: a query long enough to wrap turns the
    /// whole stack unreadable, and the tail of a goal is not what identifies it.</summary>
    private static string Ellipsize(string text, int max)
        => text.Length <= max ? text : text.Substring(0, max - 3) + "...";

    /// <summary>How much of a variable's value a frame carries. A stack is a hundred frames
    /// of a few variables each, and it has to fit in one buffer; a single term big enough to
    /// fill it on its own would take the rest of the stack with it.</summary>
    private const int MaxVariableChars = 512;

    /// <summary>Adds the frame at <paramref name="pc"/>. Returns true when it was the
    /// QUERY's — the bottom of the stack, and the end of the walk.</summary>
    private bool AddFrame(
        Activation engine, List<DebugFrame> frames, int pc, int env, DebugValueBag bag)
    {
        if (_cur.Map is null || pc < 0) return false;
        var entries = SortedPredicateEntries();
        int i = Array.BinarySearch(entries, pc);
        if (i < 0) i = ~i - 1;
        if (i < 0) return false;
        var pred = _cur.Map[entries[i]];
        if (PastPredicate(pred, entries[i], pc))
        {
            frames.Add(new DebugFrame(DynamicClauseFrame, -1, "", 0, pc,
                Array.Empty<(string, string)>()));
            return false;
        }
        var (atomId, arity) = FunctorTable.Lookup(pred.FunctorId);
        string name = DemangleLocalName(AtomTable.GetById(atomId)?.Name ?? "?");

        // The wrapper the engine puts the goal in. An error's stack trace hides it, and
        // rightly — the user did not write it. A debugger may not: stopped inside a
        // top-level query the user is standing there, and a query of nothing but builtins
        // (`?- writeln(uno), debugger_break, writeln(dos).`) has no other frame at all. The
        // debugger showed an empty stack and looked broken. It shows the query now — as
        // `?-`, which is what the user typed, and not as a predicate: arity -1 says "this is
        // not a Name/Arity", and the debugger renders it without one.
        bool isQuery = name == "__query__";
        if (isQuery)
        {
            // `?-` on its own says only "a query is running", which the user could see from
            // the fact that they are stopped. It shows the goal — the text they typed —
            // because that is the frame's identity, the way `step/2` is a clause's.
            name = CurrentQueryText is null ? "?-" : "?- " + Ellipsize(CurrentQueryText, 120);
            arity = -1;

            // The environment of a query whose frame last-call optimisation has already
            // reclaimed belongs to somebody else by now, and reading the wrapper's variable
            // map out of a stranger's frame produced confident nonsense — the answer reported
            // as a loop counter. If this address is not really inside the wrapper's code (the
            // search only landed here by clamping), there are no variables to be had.
            if (!WithinPredicate(pred, entries[i], pc)) env = -1;

            int firstClause = FirstClauseStartAtOrAfter(entries[i]);
            if (firstClause >= 0) pc = firstClause;
        }

        // ADR-035 — a synthesised control-construct helper ('$shum_catchgoal_N', '$shum_neg_N', …) shows
        // as the construct the user wrote (catch/3, \+/1, …), not the lowered helper. Its head
        // args are the helper's free variables, which do not correspond to the construct's
        // surface arguments, so they are not rendered.
        bool isConstruct = false;
        if (!isQuery)
        {
            var mapped = DebugConstructName(name, arity);
            if (!ReferenceEquals(mapped.Name, name) && mapped.Name != name)
            {
                name = mapped.Name;
                arity = mapped.Arity;
                isConstruct = true;
            }
        }

        // Bounded to this predicate: an opaque frame answers no location rather
        // than inheriting its debuggable neighbour's last line.
        int siteId = SiteWithinPredicate(pc);
        var site = siteId >= 0
            ? Shumway.Core.DebugSiteTable.Get(siteId)
            : default;
        string file = siteId >= 0
            ? Shumway.Core.DebugSiteTable.FileName(site.FileId)
            : "";
        var clause = ClauseAt(pc);
        frames.Add(new DebugFrame(
            name, arity, file, siteId >= 0 ? site.Line : 0, pc,
            ReadVariables(engine, pc, env, bag, out var attVarSlots))
        {
            HeadArgs = isQuery || isConstruct ? "" : RenderHeadArgs(engine, clause, env, bag),
            ClauseNumber = isQuery || isConstruct ? 0 : clause?.ClauseNumber ?? 0,
            AttVarSlots = attVarSlots,
        });
        return isQuery;
    }

    /// <summary>ADR-035 — the variables of the clause running at <paramref name="pc"/>,
    /// read out of the environment frame at <paramref name="env"/> and rendered the way
    /// the user wrote them. An unbound variable renders as <c>_</c> plus its heap cell,
    /// which is how it will keep printing until something binds it.
    ///
    /// <para>Empty when the clause has no frame, or was not compiled debuggable: its
    /// variables live in X registers the next call overwrites, and there is no honest
    /// answer to give. Debug codegen exists precisely to stop that from happening —
    /// it makes every named variable permanent.</para></summary>
    /// <summary>ADR-035 — the frame's head arguments with their current values, rendered
    /// for the call-stack line: <c>total([item(_, 25)|T], Acc, Total)</c> shown as
    /// <c>([item(_, 25)], 10, _G5)</c>. The skeleton is the head as written; each named
    /// variable in it is substituted by its current value (through the capture's bag, so a
    /// term shared with the Locals list is rendered once), an anonymous or not-yet-written
    /// one by <c>_</c>. Each argument is cut to <see cref="MaxHeadArgChars"/> — a stack line
    /// is read at a glance; the full value is in Locals.</summary>
    private string RenderHeadArgs(
        Activation engine, Shumway.Compiler.Wam.DebugClauseFrame? clause, int env,
        DebugValueBag bag)
    {
        if (clause?.HeadArgs is not { Count: > 0 } args) return "";

        var slots = clause.Value.Variables;
        Term Substitute(Term t)
        {
            switch (t)
            {
                case VarTerm v:
                    if (v.Name.Length == 0 || v.Name[0] == '_') return new VarTerm("_");
                    if (env >= 0)
                    {
                        foreach (var s in slots)
                            if (s.Name == v.Name)
                                return new VarTerm(bag.Render(engine.GetY(env, s.Slot)));
                    }
                    return new VarTerm("_");
                case CompoundTerm c:
                    var parts = new Term[c.Args.Length];
                    for (int i = 0; i < parts.Length; i++) parts[i] = Substitute(c.Args[i]);
                    return new CompoundTerm(c.Functor, parts);
                default:
                    return t;
            }
        }

        try
        {
            var text = new System.Text.StringBuilder("(");
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) text.Append(", ");
                // The substituted values arrive as VarTerms named by their rendering — the
                // renderer prints a variable's name verbatim, which splices an already
                // rendered (and already capped) value into the skeleton without
                // materializing anything twice.
                text.Append(Ellipsize(
                    AstTermRenderer.Render(Substitute(args[i]), 999, Operators, quoted: true),
                    MaxHeadArgChars));
            }
            return text.Append(')').ToString();
        }
        catch (Exception)
        {
            return "";   // best-effort, like every frame read
        }
    }

    /// <summary>One argument of a call-stack line. The line has to be read at a glance —
    /// the whole call, clause number and all, in a window column; a variable's full value
    /// (itself capped at <see cref="MaxVariableChars"/>) belongs to the Locals window.</summary>
    private const int MaxHeadArgChars = 64;

    private IReadOnlyList<(string Name, string Value)> ReadVariables(
        Activation engine, int pc, int env, DebugValueBag bag,
        out IReadOnlyList<(string Name, int Addr)> attVarSlots)
    {
        attVarSlots = Array.Empty<(string, int)>();
        if (env < 0) return Array.Empty<(string, string)>();
        var clause = ClauseAt(pc);
        if (clause is null || clause.Value.Variables.Count == 0)
            return Array.Empty<(string, string)>();

        List<(string, int)>? attVars = null;
        var result = new List<(string, string)>(clause.Value.Variables.Count);
        foreach (var v in clause.Value.Variables)
        {
            Cell cell = engine.GetY(env, v.Slot);
            result.Add((v.Name, bag.Render(cell)));
            // An attributed variable renders as a bare _G name; note it here so the
            // stop's residual projection knows which cells to transplant. The slot may
            // hold the AttVar cell directly (unification copies the value cell) or a
            // Ref chain ending at one.
            try
            {
                int at = -1;
                if (cell.Tag == Tag.AttVar) at = cell.AsHeapIndex;
                else if (cell.Tag == Tag.Ref)
                {
                    int d = engine.Deref(cell.AsHeapIndex);
                    if (engine.GetHeap(d).Tag == Tag.AttVar) at = d;
                }
                if (at >= 0)
                    (attVars ??= new List<(string, int)>()).Add((v.Name, at));
            }
            catch (Exception) { /* best-effort, like every frame read */ }
        }
        if (attVars is not null) attVarSlots = attVars;
        return result;
    }

    /// <summary>
    /// ADR-035 — one rendering per value, however many frames hold it.
    ///
    /// <para>A call stack is mostly the same bindings seen from different clauses: the
    /// caller passed <c>Data</c> down, so every frame of the recursion holds the same term
    /// — the same heap cell. Rendering it per frame did the expensive part of a stop (walk
    /// the term, build the AST, print it) once per frame instead of once, and serialised
    /// the same characters once per frame too. This bag lives for one capture (bindings
    /// change between stops) and keys on the dereferenced cell: same cell, same string —
    /// the very instance, which is what lets the channel write it once and point at it.</para>
    /// </summary>
    private sealed class DebugValueBag
    {
        private readonly PrologEngine _host;
        private readonly Activation _engine;
        private readonly Dictionary<(Tag, long), string> _byCell = new();

        public DebugValueBag(PrologEngine host, Activation engine)
        {
            _host = host;
            _engine = engine;
        }

        /// <summary>The rendering of whatever this cell is bound to right now — shared with
        /// every other variable bound to the same thing.</summary>
        public string Render(Cell slot)
        {
            try
            {
                // A variable whose turn has not come. `allocate` leaves the Y slots
                // untouched — RawInt(0), a control word, not a term — because standard WAM
                // codegen writes a permanent at its first occurrence and never reads it
                // before. It is a plain unbound variable as far as the user is concerned —
                // it has no value yet. (Handing it to the materializer instead threw a
                // NotSupportedException — caught, but printed into Visual Studio's Output
                // window at every Break All.)
                if (slot.Tag == Tag.RawInt) return "_";

                // Not a term at all — the raw backing store of a partial string, which no
                // variable is ever bound to.
                if (slot.Tag == Tag.PstrBuffer) return "<internal>";

                // The key is the dereferenced cell. Two variables bound to the same term
                // dereference to the same cell — same tag, same payload — wherever their own
                // slots live. An unbound variable's identity is its final Ref cell, so the
                // same variable shows the same `_G` in every frame that shares it, by
                // construction. (Equal-but-distinct terms in different cells do not share —
                // the bag dedups sharing, not equality; the channel's string table catches
                // the equal-content case at serialisation.)
                Cell cell = slot;
                int at = -1;
                if (cell.Tag == Tag.Ref)
                {
                    at = _engine.Deref(cell.AsHeapIndex);
                    cell = _engine.GetHeap(at);
                    if (cell.Tag == Tag.Ref) at = cell.AsHeapIndex;   // unbound: its own address
                }
                var key = (cell.Tag, cell.Data);
                if (_byCell.TryGetValue(key, out string? cached)) return cached;

                // Materialization reads from the heap; a value that is not already there (a
                // Y slot holding a direct value cell) is staged into one fresh heap cell.
                // Copying the cell keeps sharing intact.
                if (at < 0)
                {
                    at = _engine.AllocateHeap(1);
                    _engine.SetHeap(at, cell);
                }
                Term term = TermReader.Materialize(_engine, at);

                // Ellipsized, and not as a nicety. A real program binds real data: a Blint
                // variable holds the parsed contents of the file it is linting, and rendering
                // it whole put a megabyte of text into a variable the Locals window shows on
                // one line — which nobody can read, and which overran the channel that had to
                // carry the whole stack. (Seeing inside a big term is what expanding it in the
                // Locals window is for; that is a func-eval, and it is on the D5 list.)
                // quoted (writeq-style): a Locals value feeds the Watch-window edit, and
                // an unquoted atom '1234' round-tripped as the integer 1234.
                string value = Ellipsize(
                    AstTermRenderer.Render(term, 999, _host.Operators, quoted: true),
                    MaxVariableChars);
                _byCell[key] = value;
                return value;
            }
            catch (Exception)
            {
                // Reading a frame is best-effort by nature: a debugger must never take
                // the program down because it could not render something.
                return "<unavailable>";
            }
        }
    }

    /// <summary>ADR-035 — the source site of the clause a choice point's retry address
    /// will actually run.
    ///
    /// <para>A retry address does not point at a clause. It points at the link of a
    /// dispatch chain — <c>trust 72</c>, say — and in an indexed predicate the whole
    /// chain sits ahead of every clause body, so the retry address precedes all the
    /// predicate's source sites and asking which site it is <i>inside</i> answers
    /// "none". Two hops get there: the link names its clause (an <c>address</c>
    /// operand) or the clause simply follows it; and the clause's site sits a few
    /// bytes past its first instruction, behind the <c>meta dbg_info</c>. Returns the
    /// address of the site, so a frame built on it lands on the right line.</para>
    /// </summary>
    internal int RetryClauseSite(int retryPc)
    {
        var program = _cur.Breakpoints.Program;
        if (program is null || retryPc < 0 || retryPc >= program.Length) return retryPc;

        byte opByte = OpcodeAt(program, retryPc);
        var op = (Shumway.Core.Opcode)opByte;
        int body = op switch
        {
            // try / retry / trust carry the clause address as their first operand.
            Shumway.Core.Opcode.Try or Shumway.Core.Opcode.Retry or Shumway.Core.Opcode.Trust
                => BitConverter.ToInt32(program, retryPc + 1),
            // try_me_else / retry_me_else / trust_me name the next clause; their own
            // clause is the code that follows them.
            _ => retryPc + Shumway.Core.OpcodeTable.Get(opByte).Size,
        };
        if (body < 0 || body >= program.Length) return retryPc;

        // The first site at or after the clause's first instruction — but not past the
        // end of the predicate, or a clause with no site of its own (one the compiler
        // built, or a predicate compiled without debug) would borrow the next
        // predicate's line.
        if (_cur.StopPcs.Length == 0) return body;
        int i = Array.BinarySearch(_cur.StopPcs, body);
        if (i < 0) i = ~i;
        if (i >= _cur.StopPcs.Length) return body;

        var entries = SortedPredicateEntries();
        int j = Array.BinarySearch(entries, body);
        if (j < 0) j = ~j - 1;
        int endOfPredicate = j >= 0 && j + 1 < entries.Length ? entries[j + 1] : int.MaxValue;

        return _cur.StopPcs[i] < endOfPredicate ? _cur.StopPcs[i] : body;
    }

    /// <summary>The opcode really at <paramref name="pc"/> — an armed breakpoint has
    /// overwritten the byte with <c>Break</c>, and the original is in the table.</summary>
    private byte OpcodeAt(byte[] program, int pc)
    {
        byte b = program[pc];
        return b == (byte)Shumway.Core.Opcode.Break
               && _cur.Breakpoints.Patches.TryGetValue(pc, out byte original)
            ? original
            : b;
    }

    /// <summary>ADR-035 — the predicate an address falls inside, as opposed to
    /// <see cref="LookupPredicateByAddress"/>, which only recognises an entry point.
    /// The redo port needs it: a choice point's retry address points into the middle
    /// of a clause chain, never at its head.</summary>
    internal (string Name, int Arity)? PredicateContaining(int address)
    {
        if (_cur.Map is null || address < 0) return null;
        var entries = SortedPredicateEntries();
        int i = Array.BinarySearch(entries, address);
        if (i < 0) i = ~i - 1;
        if (i < 0) return null;
        var pred = _cur.Map[entries[i]];
        var (atomId, arity) = FunctorTable.Lookup(pred.FunctorId);
        string name = DemangleLocalName(AtomTable.GetById(atomId)?.Name ?? "?");
        return name == "__query__" ? null : (name, arity);
    }

    /// <summary>ADR-035 — the module a compiled predicate belongs to: the prefix of its mangled
    /// name before the <c>$</c> (a module-local predicate is compiled as <c>module$name</c>).
    /// Null for a global/public predicate, a builtin, a synthesised helper, or the query wrapper
    /// — none carry a module prefix. Read straight off the code the frame is running, so it is
    /// the exact string the mangling used, whatever it is; the debugger's module resolution then
    /// does not depend on how that string was derived at compile time.</summary>
    internal string? ModulePrefixAt(int address)
    {
        if (_cur.Map is null || address < 0) return null;
        var entries = SortedPredicateEntries();
        int i = Array.BinarySearch(entries, address);
        if (i < 0) i = ~i - 1;
        if (i < 0) return null;
        var pred = _cur.Map[entries[i]];
        var (atomId, _) = FunctorTable.Lookup(pred.FunctorId);
        string mangled = AtomTable.GetById(atomId)?.Name ?? "";
        int sep = mangled.IndexOf('$');
        return sep > 0 ? mangled.Substring(0, sep) : null;
    }

    /// <summary>ADR-035 — the module the current frame is in, the way the CALL stack line names
    /// it: the same source-file base name the frame decoder prints (<c>Blint:main</c> comes from
    /// <c>Blint.pl</c>). Two ways, most precise first:
    /// <list type="number">
    /// <item>the frame's own mangled module prefix, when it is running a module-local predicate
    /// (<see cref="ModulePrefixAt"/>);</item>
    /// <item>otherwise the base name of the frame's source file — a public predicate is compiled
    /// global (no prefix) and a control-construct helper (<c>$shum_catchgoal_N</c>) is global too, but
    /// the call-stack line still shows the module of the <c>.pl</c> they came from, and so do we.
    /// This is returned as-is (not filtered against the known modules): whether it truly defines
    /// the goal is decided at resolution, which falls back to the unique defining module when the
    /// file's name — e.g. a filename that differs from a <c>:- module</c> name — does not.</item>
    /// </list>
    /// Null only when the frame has no source file (a synthetic <c>&lt;string&gt;</c> consult).</summary>
    internal string? ModuleForFrame(int pc)
    {
        string? own = ModulePrefixAt(pc);
        if (own is not null) return own;

        int siteId = SiteAtOrBefore(pc);
        if (siteId >= 0)
        {
            var site = Shumway.Core.DebugSiteTable.Get(siteId);
            return ModuleNameFromFile(Shumway.Core.DebugSiteTable.FileName(site.FileId));
        }
        return null;
    }

    /// <summary>The module name a file's base name gives — the same <c>GetFileNameWithoutExtension</c>
    /// the call-stack frame decoder uses, with any trailing <c>.pl</c> stripped (a materialised
    /// <c>Blint.pl.pl</c> reads as <c>Blint</c>). Null for a synthetic file (<c>&lt;string&gt;</c>).</summary>
    private static string? ModuleNameFromFile(string file)
    {
        if (string.IsNullOrEmpty(file) || file[0] == '<') return null;
        string baseName;
        try { baseName = System.IO.Path.GetFileNameWithoutExtension(file); }
        catch { return null; }
        while (baseName.EndsWith(".pl", StringComparison.OrdinalIgnoreCase))
            baseName = baseName.Substring(0, baseName.Length - 3);
        return baseName.Length == 0 ? null : baseName;
    }

    /// <summary>ADR-035 — is <paramref name="mangledName"/>/<paramref name="arity"/> a defined
    /// predicate in the current code space? Decides whether a module-qualified name resolves
    /// before falling back to the plain (global / builtin) name.</summary>
    internal bool HasDefinedPredicate(string mangledName, int arity)
    {
        if (_cur.Map is null) return false;
        foreach (var pred in _cur.Map.Values)
        {
            var (atomId, ar) = FunctorTable.Lookup(pred.FunctorId);
            if (ar != arity) continue;
            if ((AtomTable.GetById(atomId)?.Name ?? "") == mangledName) return true;
        }
        return false;
    }

    /// <summary>ADR-035 — every module prefix present in the current code space (the
    /// <c>$</c>-prefix of a mangled local). Lets a typed module name be matched to the real one,
    /// forgiving a trailing <c>.pl</c> and case.</summary>
    internal HashSet<string> DefinedModulePrefixes()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (_cur.Map is not null)
            foreach (var pred in _cur.Map.Values)
            {
                var (atomId, _) = FunctorTable.Lookup(pred.FunctorId);
                string mangled = AtomTable.GetById(atomId)?.Name ?? "";
                int sep = mangled.IndexOf('$');
                if (sep > 0) set.Add(mangled.Substring(0, sep));
            }
        return set;
    }

    /// <summary>ADR-035 — resolve module qualification in an Immediate-window goal.
    /// <list type="bullet">
    /// <item><c>Module:Goal</c> runs Goal in Module (predicates addressed as <c>Module$name</c>).
    /// A typed Module that differs from a real one only by a trailing <c>.pl</c> or case is
    /// matched to it; an unknown Module falls back to the stopped frame's.</item>
    /// <item>An unqualified goal is tried in <paramref name="frameModule"/> first — the module of
    /// the frame the user is stopped in — so a module-local predicate is callable by the name the
    /// source uses (<c>show_usage</c>, not <c>blint$show_usage</c>); if no such local exists it is
    /// left as written, a global / public predicate or a builtin.</item>
    /// </list>
    /// Control constructs (<c>,</c> <c>;</c> <c>-&gt;</c> <c>*-&gt;</c> <c>\+</c> <c>not</c>
    /// <c>once</c> <c>ignore</c> <c>call</c>) are transparent: their goal arguments are resolved,
    /// they themselves are not.</summary>
    internal Term ResolveGoalModule(Term goal, string? frameModule)
        => RewriteModuleGoal(goal, frameModule);

    private Term RewriteModuleGoal(Term g, string? mod)
    {
        if (g is CompoundTerm c)
        {
            if (c.Functor == ":" && c.Args.Length == 2 && c.Args[0] is AtomTerm mAtom)
                return RewriteModuleGoal(c.Args[1], ResolveTypedModule(mAtom.Name, mod));

            if (c.Args.Length == 2 && c.Functor is "," or ";" or "->" or "*->")
                return new CompoundTerm(c.Functor,
                    new[] { RewriteModuleGoal(c.Args[0], mod), RewriteModuleGoal(c.Args[1], mod) });

            if (c.Args.Length >= 1 && c.Functor is "\\+" or "not" or "once" or "ignore" or "call")
            {
                var args = (Term[])c.Args.Clone();
                args[0] = RewriteModuleGoal(args[0], mod);
                return new CompoundTerm(c.Functor, args);
            }
        }
        return MangleModuleLeaf(g, mod);
    }

    private Term MangleModuleLeaf(Term g, string? mod)
    {
        string name;
        int arity;
        switch (g)
        {
            case AtomTerm a: name = a.Name; arity = 0; break;
            case CompoundTerm c: name = c.Functor; arity = c.Args.Length; break;
            default: return g;
        }
        if (name.Length == 0 || name[0] == '$') return g;   // already mangled / a helper

        // The frame's module first — the module named on the current call-stack line. A local
        // there shadows a global of the same name, so it is the precise answer.
        if (mod is not null && HasDefinedPredicate(mod + "$" + name, arity))
            return Remangle(g, mod + "$" + name);

        // The frame's module did not define it (or could not be determined — a public predicate
        // or a lowered helper whose file named no module). Fall back to the module that uniquely
        // defines the name: the only module the unqualified call could mean. Ambiguous (two
        // modules) or absent → leave it global (a public predicate or a builtin).
        string? unique = UniqueModuleDefining(name, arity);
        return unique is not null ? Remangle(g, unique + "$" + name) : g;
    }

    private static Term Remangle(Term g, string mangled)
        => g is AtomTerm ? new AtomTerm(mangled) : new CompoundTerm(mangled, ((CompoundTerm)g).Args);

    /// <summary>The one module whose <c>module$name/arity</c> is defined, or null when none is or
    /// more than one is (ambiguous — not ours to guess).</summary>
    private string? UniqueModuleDefining(string name, int arity)
    {
        string? found = null;
        foreach (var m in DefinedModulePrefixes())
            if (HasDefinedPredicate(m + "$" + name, arity))
            {
                if (found is not null) return null;
                found = m;
            }
        return found;
    }

    private string ResolveTypedModule(string typed, string? frameModule)
    {
        var prefixes = DefinedModulePrefixes();
        if (prefixes.Contains(typed)) return typed;
        foreach (var p in prefixes)
            if (string.Equals(StripPl(p), StripPl(typed), StringComparison.OrdinalIgnoreCase))
                return p;
        return frameModule ?? typed;

        static string StripPl(string s)
            => s.EndsWith(".pl", StringComparison.OrdinalIgnoreCase) ? s.Substring(0, s.Length - 3) : s;
    }

    private int[] SortedPredicateEntries()
    {
        if (_cur.SortedEntries is not null) return _cur.SortedEntries;
        var keys = new int[_cur.Map!.Count];
        int n = 0;
        foreach (int addr in _cur.Map.Keys) keys[n++] = addr;
        Array.Sort(keys);
        return _cur.SortedEntries = keys;
    }

    /// <summary>ADR-035 — attaches a debug session (or <c>null</c> to detach).
    /// Every query's activation is born with it, and it receives the four Prolog
    /// ports plus the stop sites of any debug-compiled code. This is what a real
    /// debugger uses; <see cref="SetTracing"/> is the same seam with the tracer
    /// as the session.</summary>
    public void AttachDebugSession(Shumway.Core.IDebugSession? session)
        => DebugSession = session;

    /// <summary>ADR-035 D5+ — whether the runtime debug machinery is on: ports raised,
    /// every binding trailed, last-call optimisation off. True by default (a session
    /// attached the classic way debugs from its first goal); a lazily-opened session
    /// (<see cref="Debugging.DebugOptions.ActivateOnAttach"/>) starts with this false —
    /// queries run at near-release Tier-0 speed — and flips it when a debugger actually
    /// attaches. Compile-time debuggability (<c>compile_mode=debug</c>) is independent:
    /// code is compiled debuggable either way.</summary>
    // Volatile: written by a session's watcher/DAP thread (ActivateFullDebug),
    // read by the engine thread at query setup — one half of the Dekker pair
    // that closes the arm-publish race (see SetupQueryFromTermUnderGateCore's
    // post-publish re-check).
    private volatile bool _debugFullyArmed = true;
    internal bool DebugFullyArmed
    {
        get => _debugFullyArmed;
        set => _debugFullyArmed = value;
    }

    /// <summary>The LCO choice full debug applies when it arms (the pin / option
    /// resolution done once at <see cref="EnableDebugging"/>).</summary>
    internal bool DebugLcoWhenArmed { get; set; }

    /// <summary>The activation of the query in flight (or the one just stopped) — what a
    /// lazily-arming debug session must reach to turn the machinery on mid-run.</summary>
    internal Activation? LiveActivation => _lastQueryEngine;

    // ADR-035 — set once, when the first debug session's diagnostic logging is armed, so a
    // second EnableDebugging (after a dispose + re-enable) does not stack a second handler.
    private static bool _debugDiagLoggingArmed;

    private static readonly object FirstChanceLogGate = new();
    private static bool _firstChanceLogBusy;

    /// <summary>One entry of the SHUMWAY_DEBUG_DIAG exception log. The write's own
    /// failure is a first-chance exception too, raised before any catch runs: re-entry
    /// returns, or a file held by another process recursed until the stack overflowed.
    /// Shared for writing, because every test process of a run appends to it.</summary>
    internal static void LogFirstChance(string path, Exception ex)
    {
        lock (FirstChanceLogGate)
        {
            if (_firstChanceLogBusy) return;
            _firstChanceLogBusy = true;
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream);
                writer.Write(DateTime.Now.ToString("HH:mm:ss.fff") + "  "
                    + ex.GetType().Name + ": " + ex.Message + "\n"
                    + ex.StackTrace + "\n\n");
            }
            catch (Exception) { /* a diagnostic must never be the thing that fails */ }
            finally { _firstChanceLogBusy = false; }
        }
    }

    /// <summary>
    /// ADR-035 — turn on source-level debugging for this engine, so a debugger attached to
    /// this process can set breakpoints in the <c>.pl</c> files it consults, step, inspect
    /// the mixed Prolog+C# call stack, and run goals in the Immediate window. It is the
    /// embedding-API equivalent of the REPL's <c>--debug</c>: the point is to debug Shumway
    /// when it is one part of a larger .NET application, in that application's own process,
    /// rather than only in the standalone REPL.
    ///
    /// <para>CALL it before consulting the code you want to debug. Debuggability is a
    /// property of the code, decided when it is compiled: predicates compiled after this call
    /// keep their variable names, their frames and their source positions; predicates
    /// compiled before it already threw those away. (Loading a bundle counts as consulting —
    /// a bundle that still carries its module sources is re-compiled debuggable, and the
    /// debugger is pointed at that embedded source; a source-stripped bundle is resolved the
    /// ordinary way, by module name to a <c>.pl</c> on disk.)</para>
    ///
    /// <para>Returns the session; keep it alive for as long as you want to be debuggable, and
    /// dispose it to end debugging (it unpins the channel and detaches). There is one debug
    /// session per process — calling this twice without disposing the first throws.</para>
    /// </summary>
    public Debugging.ChannelDebugSession EnableDebugging(Debugging.DebugOptions? options = null)
    {
        if (Debugging.ShumwayDebugHelper.Session is not null)
            throw new InvalidOperationException(
                "a debug session is already active in this process; dispose it before "
                + "enabling debugging again (there is one debugger per process).");

        options ??= new Debugging.DebugOptions();

        // Debug metadata + debug codegen: named variables kept, frames forced, env trimming
        // and redundant-cut elision off, per-goal source positions recorded. This is the
        // switch the REPL's --debug throws; without it the compiler produces release code
        // with nothing for a debugger to stop at or show.
        _flags.EmitDebugInfo = true;
        _flags.DebugCodegen = true;

        // A reclaimed frame is a frame nobody can show, so a debug session wants LCO off — but
        // SHUMWAY_DEBUG_LCO is a pin, and a pin the code overrides is not one, so honour it
        // when set and take the caller's choice only otherwise. Under ActivateOnAttach the
        // resolved choice applies only when the session arms — until then LCO stays on,
        // which is most of what makes the lazy mode fast.
        DebugLcoWhenArmed = Environment.GetEnvironmentVariable("SHUMWAY_DEBUG_LCO") is null
            ? options.LastCallOptimisation
            : _flags.DebugLco;
        if (options.ActivateOnAttach)
        {
            DebugFullyArmed = false;
            _flags.DebugLco = true;
        }
        else
        {
            _flags.DebugLco = DebugLcoWhenArmed;
        }

        // SHUMWAY_DEBUG_DIAG=1 — log every exception the engine throws, caught or not, with
        // its stack. A handled house-keeping throw is invisible from outside and loud from
        // inside a debugger (Visual Studio prints "Exception thrown" into Output for each);
        // this tells the bug being hunted from the noise. Armed once for the process.
        if (!_debugDiagLoggingArmed
            && Environment.GetEnvironmentVariable("SHUMWAY_DEBUG_DIAG") == "1")
        {
            _debugDiagLoggingArmed = true;
            string trace = Path.Combine(
                Path.GetTempPath(), "shumway-debug", "engine-exceptions.log");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(trace)!);
                AppDomain.CurrentDomain.FirstChanceException += (_, e) => LogFirstChance(trace, e.Exception);
            }
            catch (Exception) { /* no temp dir — run without the log */ }
        }

        // The files we are about to consult, said before we consult them: a breakpoint drawn
        // before the process stops anywhere binds against a module, a module is a .pl file,
        // and a just-started process has no frames for the debugger to learn the names from.
        // Optional — every file is also announced as it is consulted.
        if (options.SourceFiles is { Count: > 0 } files)
        {
            var full = new string[files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                try { full[i] = Path.GetFullPath(files[i]); }
                catch (Exception) { full[i] = files[i]; }
            }
            Debugging.ShumwayDebugHelper.SourceFiles = full;
        }

        var session = new Debugging.ChannelDebugSession(this)
        {
            ActivateOnAttach = options.ActivateOnAttach,
        };

        // ADR-036 — the second endpoint. When a port is configured (option, or the
        // SHUMWAY_DAP_PORT environment default the option carries), the session also
        // listens for a VS Code / DAP client on the loopback interface. Both endpoints
        // coexist; whichever debugger connects first drives.
        if (options.DapPort is int dapPort)
            session.StartDapServer(dapPort);

        if (options.WaitForAttach)
            WaitForDebuggerReady(session, options.AttachTimeout);

        return session;
    }

    /// <summary>ADR-035 — block until a debugger has attached to this process and finished
    /// arming its breakpoints, or <paramref name="timeout"/> elapses. Split out of
    /// <see cref="EnableDebugging"/> so a bundle-loading path can defer the wait until after
    /// its modules have been consulted (that consult materialises + announces their source,
    /// which is what an attaching debugger must find before the goal runs).</summary>
    internal void WaitForDebuggerReady(
        Debugging.ChannelDebugSession session, TimeSpan timeout)
    {
        // --debug-wait means wait. The whole reason to launch a program this way is to debug
        // it from its first goal, so there is no deadline on the attach itself: a user who
        // takes a minute to open Visual Studio and attach still lands at the entry, rather
        // than finding the program already run to the end. (A program launched to be debugged
        // that runs on without a debugger is useless; hanging until Ctrl-C is the honest
        // behaviour. The old 10 s timeout is what made it "wait, then run past me".)
        Debugging.ShumwayDebugHelper.DiagLine("waiting for a debugger to attach...");
        while (!System.Diagnostics.Debugger.IsAttached)
            System.Threading.Thread.Sleep(50);

        // Attached is not ready: the debugger still has to find the channel and arm the
        // breakpoints the user drew before pressing the button. Consulting now would run the
        // program straight past them. This wait is bounded — it is the "has it gone quiet"
        // wait (milliseconds), not the "will anyone ever come" wait above.
        int quietMs = (int)timeout.TotalMilliseconds;
        session.WaitForDebuggerCommands(quietMs > 0 ? quietMs : 0);

        // --debug-wait's other promise: the program stops when the debugger is ready — at the
        // entry, not somewhere the user has to guess at. Arm a stop on the first goal.
        if (System.Diagnostics.Debugger.IsAttached)
        {
            session.ArmEntryBreak();
            Debugging.ShumwayDebugHelper.DiagLine(
                "debugger attached; armed stop-at-entry for the first goal");
        }
        else
        {
            Debugging.ShumwayDebugHelper.DiagLine(
                "attach was lost before the entry stop could be armed");
        }
    }

    /// <summary>ADR-035: names the predicate whose entry point is exactly
    /// <paramref name="address"/> — the shape a call/execute operand has, so a
    /// dictionary probe is enough and no containment search is needed. Returns
    /// <c>null</c> for an address that is not a predicate entry (the synthetic
    /// <c>__query__</c> wrapper included), which a debug session reads as "not
    /// a goal worth reporting".</summary>
    internal (string Name, int Arity)? LookupPredicateByAddress(int address)
    {
        var map = _cur.Map;
        if (map is null || !map.TryGetValue(address, out var pred)) return null;
        var (atomId, arity) = FunctorTable.Lookup(pred.FunctorId);
        string name = AtomTable.GetById(atomId)?.Name ?? "?";
        return name == "__query__" ? null : (name, arity);
    }

    /// <summary>ADR-035 — is this predicate one a debugger may stop in?
    ///
    /// <para>The prelude and the libraries are implicitly <c>:- disable_debug</c>, and they
    /// are compiled that way — but a port is raised by the interpreter at every call and
    /// every proceed, whatever the callee was compiled from. So a step landed in
    /// <c>copy_term/3</c>, in <c>$prelude$$attr_goals_of/2</c>, in the top level's own
    /// wrapper goals: code the user did not write, cannot see, and did not ask to step
    /// through. Stepping has to stay in their program, which means a port in code that is
    /// not theirs must not stop it.</para></summary>
    internal bool IsDebuggableAddress(int address)
        => FunctorAtAddress(address) is int fid && !_nonDebuggableFunctors.Contains(fid);

    bool Shumway.Core.IDebuggableCode.IsDebuggable(int address) => IsDebuggableAddress(address);

    /// <summary>ADR-035 — the functor whose compiled code contains <paramref name="address"/>,
    /// or null if the address names none. Shared by the container check
    /// (<see cref="IsDebuggableAddress"/> — "is the code I am standing in the user's?") and the
    /// callee check (<see cref="IsDebuggableCallee"/> — "should a call to here stop?").</summary>
    /// <summary>The (address → predicate) mapping the current debug tables were derived
    /// from — the scale guard's identity snapshot (see the query-setup rebuild).</summary>
    private Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? _debugTablesBuiltFor;

    /// <summary>ADR-035 — derives the per-program debug tables (armable stop sites, the
    /// pc→site arrays, clause frames, clause line spans) from the compiled predicates.
    /// One pass over each predicate's stops with a two-pointer walk into its frames —
    /// the old shape re-scanned every stop per frame, quadratic in clause count for
    /// clause-heavy predicates.</summary>
    private void RebuildDebugTables()
    {
        var sites = new HashSet<int>();
        var byPc = new SortedDictionary<int, int>();
        var frames = new SortedDictionary<int, Shumway.Compiler.Wam.DebugClauseFrame>();
        var lines = new List<(int FileId, int HeadLine, int FirstLine, int LastLine)>();
        CollectDebugTables(_cur.Map!, sites, byPc, frames, lines);
        _cur.ClauseLines = lines;
        _cur.CompiledSites = sites;
        _cur.StopPcs = new int[byPc.Count];
        _cur.StopSiteIds = new int[byPc.Count];
        byPc.Keys.CopyTo(_cur.StopPcs, 0);
        byPc.Values.CopyTo(_cur.StopSiteIds, 0);

        _cur.ClauseStarts = new int[frames.Count];
        _cur.ClauseFrames = new Shumway.Compiler.Wam.DebugClauseFrame[frames.Count];
        frames.Keys.CopyTo(_cur.ClauseStarts, 0);
        frames.Values.CopyTo(_cur.ClauseFrames, 0);
    }

    /// <summary>Code linked into a running activation (a consult or a library load in the
    /// query) joins its program: the address map and, for debuggable code, the debugger's
    /// tables (where it stops, what a breakpoint binds to) and the armed breakpoints.</summary>
    internal void NoteLiveLinked(
        Activation engine, IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> preds)
    {
        if (engine.HostProgram is not LinkedProgram p) return;
        p.AddLinked(preds);
        if (!_flags.DebugCodegen) return;
        var sites = new HashSet<int>();
        var byPc = new SortedDictionary<int, int>();
        var frames = new SortedDictionary<int, Shumway.Compiler.Wam.DebugClauseFrame>();
        var lines = new List<(int FileId, int HeadLine, int FirstLine, int LastLine)>();
        CollectDebugTables(preds, sites, byPc, frames, lines);
        if (byPc.Count == 0 && frames.Count == 0) return;

        var record = p.Breakpoints;
        var live = record.LiveCode ??= new();
        foreach (var entry in preds)
            if (entry.Value.DebugStops.Count > 0) live.Add(entry);
        if (_debugEvalDepth == 0 && _breakpointSites.Count > 0
            && engine.CurrentProgram is { } program && ReferenceEquals(program, record.Program))
            PatchArmedSites(record, program, preds);

        // The tables can be another program's too: new ones.
        sites.UnionWith(p.CompiledSites);
        p.CompiledSites = sites;
        lines.InsertRange(0, p.ClauseLines);
        p.ClauseLines = lines;
        for (int i = 0; i < p.StopPcs.Length; i++) byPc[p.StopPcs[i]] = p.StopSiteIds[i];
        for (int i = 0; i < p.ClauseStarts.Length; i++) frames[p.ClauseStarts[i]] = p.ClauseFrames[i];
        p.StopPcs = new int[byPc.Count];
        p.StopSiteIds = new int[byPc.Count];
        byPc.Keys.CopyTo(p.StopPcs, 0);
        byPc.Values.CopyTo(p.StopSiteIds, 0);
        p.ClauseStarts = new int[frames.Count];
        p.ClauseFrames = new Shumway.Compiler.Wam.DebugClauseFrame[frames.Count];
        frames.Keys.CopyTo(p.ClauseStarts, 0);
        frames.Values.CopyTo(p.ClauseFrames, 0);
        // The next setup starts from these tables when its layout is unchanged; they now
        // hold addresses past this program's setup.
        if (ReferenceEquals(p, _debugTablesOwner)) _debugTablesBuiltFor = null;
    }

    /// <summary>The stops, clause frames and clause spans of <paramref name="preds"/>, by
    /// program address.</summary>
    private static void CollectDebugTables(
        IEnumerable<KeyValuePair<int, Shumway.Compiler.Wam.CompiledPredicate>> preds,
        HashSet<int>? sites, SortedDictionary<int, int> byPc,
        SortedDictionary<int, Shumway.Compiler.Wam.DebugClauseFrame> frames,
        List<(int FileId, int HeadLine, int FirstLine, int LastLine)>? lines)
    {
        foreach (var (predAddr, pred) in preds)
        {
            foreach (var stop in pred.DebugStops)
            {
                sites?.Add(stop.SiteId);
                byPc[predAddr + stop.Offset] = stop.SiteId;
            }
            // The clause frame maps take the same second relocation as the stop
            // sites: clause-local, then predicate-local, then program-absolute.
            // Frames and stops are both emitted in ascending offset order; the stop
            // cursor only ever moves forward.
            int stopCursor = 0;
            var stops = pred.DebugStops;
            for (int i = 0; i < pred.DebugFrames.Count; i++)
            {
                var f = pred.DebugFrames[i];
                frames[predAddr + f.Start] = new Shumway.Compiler.Wam.DebugClauseFrame(
                    predAddr + f.Start, predAddr + f.End, f.HasFrame, f.Variables)
                {
                    HeadArgs = f.HeadArgs,
                    ClauseNumber = f.ClauseNumber,
                };

                // The clause's source span: from where its head is written down to
                // the last line it can be stopped at. What a breakpoint on a line
                // with no code of its own snaps within, and no further.
                while (stopCursor < stops.Count && stops[stopCursor].Offset < f.Start)
                    stopCursor++;
                int fileId = -1, first = int.MaxValue, last = -1;
                for (int s = stopCursor; s < stops.Count && stops[s].Offset < f.End; s++)
                {
                    var site = Shumway.Core.DebugSiteTable.Get(stops[s].SiteId);
                    fileId = site.FileId;
                    if (site.Line < first) first = site.Line;
                    if (site.Line > last) last = site.Line;
                }
                if (last < 0) continue;
                int headLine = i < pred.ClauseSourcePositions.Count
                    ? pred.ClauseSourcePositions[i].Line
                    : first;
                lines?.Add((fileId, Math.Min(headLine, first), first, last));
            }
        }
    }

    private int? FunctorAtAddress(int address)
    {
        if (address >= _cur.FidMemoLo && address < _cur.FidMemoHi) return _cur.FidMemoFid;
        if (_cur.Map is null || address < 0) return null;
        var entries = SortedPredicateEntries();
        int i = Array.BinarySearch(entries, address);
        if (i < 0) i = ~i - 1;
        if (i < 0) return null;
        var pred = _cur.Map[entries[i]];
        if (PastPredicate(pred, entries[i], address)) return null;
        // The memo range reproduces the search's clamp semantics exactly: everything
        // from this predicate's start to its end resolves here; past the end is a
        // clause appended while queries ran.
        int hi = i + 1 < entries.Length ? entries[i + 1] : int.MaxValue;
        hi = Math.Min(hi, entries[i] + pred.Bytecode.Length);
        _cur.FidMemoLo = entries[i];
        _cur.FidMemoHi = hi;
        _cur.FidMemoFid = pred.FunctorId;
        return _cur.FidMemoFid;
    }

    /// <summary>ADR-035 — should a CALL landing at <paramref name="address"/> stop? Unlike
    /// <see cref="IsDebuggableAddress"/> (the container question) this also refuses a
    /// transparent control construct: calling a <c>$shum_disj_N</c> / <c>$call_*</c> helper is
    /// flow, not a goal, so the step passes straight through it to the real callee. The
    /// distinction matters because a <c>$shum_disj_N</c> region contains user goals — it is a valid
    /// place to be standing (a user goal in a disjunction branch), just not a valid thing to
    /// stop on when it is the callee.</summary>
    internal bool IsDebuggableCallee(int address)
        => FunctorAtAddress(address) is int fid && IsDebuggableFunctor(fid);

    /// <summary>ADR-035 — is the code at <paramref name="address"/> a transparent control
    /// construct's (a <c>$shum_disj_N</c> / <c>$call_*</c> helper)? The one part of the callee
    /// question that holds regardless of where the CALL site is: flow is never a goal.</summary>
    internal bool IsTransparentCalleeAddress(int address)
        => FunctorAtAddress(address) is int fid && IsTransparentControlFunctor(fid);

    internal bool IsDebuggableFunctor(int functorId)
        => !_nonDebuggableFunctors.Contains(functorId)
           && !IsTransparentControlFunctor(functorId);

    /// <summary>ADR-035 — is this functor a pure control construct (or its lowered
    /// plumbing), which the debugger renders transparently: no stop port and no
    /// call-stack frame? A standard Prolog tracer (SWI, GProlog) never surfaces
    /// <c>,</c> / <c>;</c> / <c>-&gt;</c> / <c>*-&gt;</c> as goals — they are flow,
    /// not calls — so stepping goes straight from a clause to the real user goals.
    /// The <em>meta</em>-predicates the user invoked by name (<c>catch/3</c>,
    /// <c>once/1</c>, <c>ignore/1</c>, <c>\+</c>) are not control constructs: they
    /// stay visible (see <see cref="DebugConstructName"/>).
    ///
    /// <para>What is transparent: the bare operators (never normally reached as a
    /// predicate, but harmless to list); the synthesised disjunction / if-then-else
    /// helper (<c>$shum_disj_N</c>, covering both <c>(A;B)</c> and <c>(C-&gt;T;E)</c>);
    /// and the prelude runtime meta-dispatch helpers that re-enter call dispatch
    /// for a variable goal (<c>$call</c>, <c>$call_conj</c>, <c>$call_disj</c>,
    /// <c>$call_arrow</c>). <c>$call_neg</c> is deliberately left visible — it is
    /// the runtime form of <c>\+</c>, a meta-goal.</para></summary>
    // Transparency is a pure function of the functor's name, but computing it walks
    // functor table → atom table → demangle → string switch, and the call port asks at
    // every goal. Cached until the next atom collection: a dead atom's id goes to
    // another name (ADR-003).
    private readonly Dictionary<int, bool> _transparentByFid = new();
    private int _transparentByFidSweep;

    internal bool IsTransparentControlFunctor(int functorId)
    {
        if (_transparentByFidSweep != AtomTable.SweepCount)
        {
            _transparentByFid.Clear();
            _transparentByFidSweep = AtomTable.SweepCount;
        }
        if (_transparentByFid.TryGetValue(functorId, out bool cached)) return cached;
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        var name = AtomTable.GetById(atomId)?.Name;
        bool t = name is not null && IsTransparentControlName(DemangleLocalName(name), arity);
        _transparentByFid[functorId] = t;
        return t;
    }

    private static bool IsTransparentControlName(string demangled, int arity)
    {
        switch (demangled)
        {
            case "," or ";" or "->" or "*->" when arity == 2:
            case "$call" or "$call_conj" or "$call_disj" or "$call_arrow"
                or "$call_ifthen" or "$call_ifthenelse":
                return true;
        }
        return GeneratedNames.IsHelperOfKind(demangled, "disj");
    }

    /// <summary>ADR-035 — is <paramref name="pc"/> inside the synthetic <c>__query__</c>
    /// wrapper the engine puts a top-level goal in? The wrapper is compiled user query code,
    /// so it is a debuggable address — but it is not code the user wrote, and its call port to
    /// the entry goal maps to the end of the source (it has no line of its own). "Stop at the
    /// entry point" must skip it and land in the entry predicate itself.</summary>
    internal bool IsQueryWrapperAddress(int pc)
    {
        int i = IndexOfPredicateAt(pc);
        return i >= 0 && IsQueryEntry(i);
    }

    /// <summary>Captures the current call stack as a list of
    /// <c>Name/Arity</c> entries — the innermost active predicate is
    /// at index 0, its caller at index 1, and so on. Exposed for
    /// debugging and used internally to populate
    /// <see cref="LastErrorStackTrace"/> when a runtime error escapes
    ///.</summary>
    private (IReadOnlyList<(string, int)> Plain, IReadOnlyList<StackFrame> WithPositions)
        CaptureStackTrace(Activation engine, Exception? error = null)
    {
        // An error of a builtin compiled code called: the call says where it
        // was made, and what waits for it is the continuation chain.
        if (error is not null && BuiltinSiteOf(engine, error) is { } site)
            return ResolveAddressesWithPositions(engine.EnumerateCallReturnAddresses(),
                PredicatesByAddressOf(engine), addr => DynamicChunkOwner(engine, addr), site);

        // Innermost address: the predicate the engine's PC is sitting
        // inside. Walk the env chain via the engine helper for the
        // ancestors.
        var map = PredicatesByAddressOf(engine);
        int running = RunningAddress(engine, map);
        var addresses = new List<int> { running };
        bool innermost = true;
        foreach (int retAddr in engine.EnumerateCallReturnAddresses())
        {
            // A region's code runs its members with P at the region's entry,
            // and the return address names the member.
            if (innermost && Activation.IsResumeMarker(running) && Activation.IsResumeMarker(retAddr)
                && Activation.DecodeResumeMarker(retAddr) is var (region, cursor)
                && region == Activation.DecodeResumeMarker(running).FunctorId
                && IlPromotion.TryPlaceOf(region, cursor, out _, out _))
                addresses.Clear();
            innermost = false;
            addresses.Add(retAddr);
        }
        return ResolveAddressesWithPositions(addresses, map,
            addr => DynamicChunkOwner(engine, addr));
    }

    /// <summary>The predicates <paramref name="activation"/> is running,
    /// innermost first, as <see cref="LastErrorStackTraceWithPositions"/>
    /// reports them after an error. To be called from the thread that runs
    /// the activation, while it stands still: from a foreign predicate or a
    /// builtin it called, or from the handler of an exception it raised.</summary>
    public IReadOnlyList<StackFrame> StackTraceOf(Activation activation)
    {
        if (activation is null) throw new ArgumentNullException(nameof(activation));
        return CaptureStackTrace(activation).WithPositions;
    }

    /// <summary>The predicates the query this engine is running has entered,
    /// innermost first: of the innermost query when one runs inside another.
    /// Empty when no query is running. To be called from the thread that
    /// runs the query, as from a foreign predicate.</summary>
    public IReadOnlyList<StackFrame> RunningStackTrace()
        => RunningActivation() is { } running ? CaptureStackTrace(running).WithPositions : Array.Empty<StackFrame>();

    /// <summary>An exception that is not a Prolog error is leaving a query:
    /// the stack it leaves is published as an error's is. Called as the
    /// exception's filter, before anything unwinds, and never handles it.</summary>
    internal bool PublishStackOf(Activation engine, Exception leaving)
    {
        if (leaving is PrologHaltException) return false;
        try
        {
            var st = CaptureStackTrace(engine);
            LastErrorStackTrace = st.Plain;
            LastErrorStackTraceWithPositions = st.WithPositions;
        }
        catch (Exception)
        {
            // The activation is as the failure left it: no stack to report.
            LastErrorStackTrace = Array.Empty<(string, int)>();
            LastErrorStackTraceWithPositions = Array.Empty<StackFrame>();
        }
        return false;
    }

    // The place compiled code called the builtin from, when the error's
    // context is that builtin: the engine keeps the last call it made, and an
    // error raised elsewhere since names another.
    private static List<(int CodeFid, int Pc)>? BuiltinSiteOf(Activation engine, Exception error)
    {
        var frames = new List<(int, int)>(2);
        // The ball of an error keeps the error it was made from.
        if ((error as PrologRuntimeException ?? error.InnerException as PrologRuntimeException)
                is { BuiltinSite: >= 0 } placed)
            return Activation.TryDecodeBuiltinSite(placed.BuiltinSite, out _, frames) ? frames : null;
        if (!engine.TryGetBuiltinSite(out int builtinId, frames)) return null;
        var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
        bool same = error switch
        {
            PrologRuntimeException pre => pre.BuiltinName == entry.Name && pre.BuiltinArity == entry.Arity,
            ShumwayPrologException pex => (entry.Name == "throw" && entry.Arity == 1)
                || (pex.Term is CompoundTerm { Functor: "error", Args: [_, CompoundTerm { Functor: "/", Args: [AtomTerm name, IntTerm arity] }] }
                    && name.Name == entry.Name && arity.Value == entry.Arity),
            _ => false,
        };
        return same ? frames : null;
    }

    /// <summary>An address of the predicate that runs, or its marker. Compiled code leaves P
    /// where the interpreter entered it, at the call of it when that is
    /// bytecode: only code of the predicate that instruction calls runs with P
    /// there.</summary>
    private static int RunningAddress(Activation engine,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? map)
    {
        int p = engine.P;
        if (engine.CurrentProgram is not { } prog || p < 0 || p + 5 > engine.ProgramLength) return p;
        int operand = Shumway.Core.BytecodeIO.ReadInt32(prog, p + 1);
        return (Opcode)prog[p] switch
        {
            Opcode.CallIl or Opcode.ExecuteIl => Activation.EncodeResumeMarker(operand, 0),
            Opcode.Call or Opcode.Execute when map is not null && map.TryGetValue(operand, out var callee)
                => Activation.EncodeResumeMarker(callee.FunctorId, 0),
            _ => p,
        };
    }

    /// <summary>The dynamic predicate whose clause chunk in
    /// <paramref name="engine"/>'s buffer holds <paramref name="pc"/>: a
    /// clause asserted, or linked by a consult, while queries ran. -1 when no
    /// chain of its table has the address.</summary>
    internal int DynamicChunkOwner(Activation engine, int pc)
    {
        if (GetChainTable(engine) is not { } table) return -1;
        foreach (var (fid, chain) in table.Chains)
            foreach (var entry in chain.Entries)
                if (entry.ChunkAddr >= 0 && pc >= entry.ChunkAddr && pc < entry.ChunkAddr + entry.ChunkLength)
                    return fid;
        return -1;
    }

    /// <summary>Translates each address to the predicate that contains it (the
    /// largest predicate-entry address at or below it) in
    /// <paramref name="map"/>, the program the addresses belong to: the
    /// <c>(name, arity)</c> tuples of <see cref="LastErrorStackTrace"/> and
    /// the position-enriched <see cref="StackFrame"/> list.</summary>
    private (IReadOnlyList<(string Name, int Arity)> Plain,
             IReadOnlyList<StackFrame> WithPositions)
        ResolveAddressesWithPositions(IEnumerable<int> addresses,
            IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? map,
            Func<int, int>? chunkOwner = null, IReadOnlyList<(int CodeFid, int Pc)>? site = null)
    {
        if (map is null)
            return (Array.Empty<(string, int)>(), Array.Empty<StackFrame>());
        int[] sortedEntries = map.Keys.OrderBy(a => a).ToArray();
        var plain = new List<(string, int)>();
        var frames = new List<StackFrame>();
        var seen = new HashSet<int>();
        Dictionary<int, int>? entryByFunctor = null;

        // A frame of compiled code: the predicate fid, at pc of its bytecode
        // when that is known (-1 otherwise). An entry is the target of a call,
        // which may be of a predicate there is not: no frame of it.
        void Compiled(int fid, int pc, bool entry = false)
        {
            if (entryByFunctor is null)
            {
                entryByFunctor = new Dictionary<int, int>(map.Count);
                foreach (var (a, p) in map) entryByFunctor.TryAdd(p.FunctorId, a);
            }
            bool known = entryByFunctor.TryGetValue(fid, out int at);
            if (entry && !known && !IlPromotion.HasCodeOf(fid)) return;
            if (!seen.Add(known ? at : -(fid + 1))) return;
            var (atom, arity) = FunctorTable.Lookup(fid);
            var (name, isInternal) = FrameNameOf(atom, fid);
            if (name == "__query__") return;
            plain.Add((name, arity));
            // With no place in the bytecode, which clause it is in is not
            // known: only a predicate of one clause has a position.
            var compiled = known ? map[at] : null;
            frames.Add(new StackFrame(name, arity,
                compiled is null ? SourcePosition.Start
                : pc >= 0 && pc < compiled.Bytecode.Length ? FindClausePosition(compiled, pc)
                : compiled.ClauseCount == 1 ? compiled.SourcePosition : SourcePosition.Start,
                isInternal));
        }

        if (site is not null)
            foreach (var (fid, pc) in site) Compiled(fid, pc);
        foreach (int addr in addresses)
        {
            // A resume marker is a continuation into compiled code: a frame of
            // the predicate it names, with no bytecode address to search for.
            // The place it stands for is after a call: one byte back is in it.
            if (Activation.IsResumeMarker(addr))
            {
                var (fid, cursor) = Activation.DecodeResumeMarker(addr);
                bool placed = IlPromotion.TryPlaceOf(fid, cursor, out fid, out int placedAt);
                Compiled(fid, placed ? placedAt - 1 : -1, entry: cursor == 0);
                continue;
            }
            int idx = Array.BinarySearch(sortedEntries, addr);
            if (idx < 0) idx = ~idx - 1;
            if (idx < 0) continue;
            int entryAddr = sortedEntries[idx];
            var pred = map[entryAddr];
            if (PastPredicate(pred, entryAddr, addr))
            {
                // A clause chunk its predicate's chain holds is that predicate's.
                if (chunkOwner?.Invoke(addr) is int owner and >= 0)
                {
                    if (!seen.Add(-(owner + 1))) continue;
                    var (ownerAtom, ownerArity) = FunctorTable.Lookup(owner);
                    var (ownerName, ownerInternal) = FrameNameOf(ownerAtom, owner);
                    plain.Add((ownerName, ownerArity));
                    frames.Add(new StackFrame(ownerName, ownerArity, SourcePosition.Start, ownerInternal));
                    continue;
                }
                // One frame for a run of them: which clauses they are is not known.
                if (plain.Count == 0 || plain[^1].Item1 != DynamicClauseFrame)
                {
                    plain.Add((DynamicClauseFrame, -1));
                    frames.Add(new StackFrame(DynamicClauseFrame, -1, SourcePosition.Start));
                }
                continue;
            }
            if (!seen.Add(entryAddr)) continue;
            var (atomId, arity) = FunctorTable.Lookup(pred.FunctorId);
            var (name, isInternal) = FrameNameOf(atomId, pred.FunctorId);
            if (name == "__query__") continue;
            plain.Add((name, arity));
            // Locate the most recent Meta(DbgInfo) opcode at or before the
            // PC inside this predicate's bytecode. Its payload
            // is the clause index; we use it to pick the precise per-clause
            // source position from ClauseSourcePositions, falling back to
            // the predicate's first-clause position when no Meta opcode is
            // present (single-clause predicates or older bundle blobs).
            SourcePosition framePos = FindClausePosition(pred, addr - entryAddr);
            frames.Add(new StackFrame(name, arity, framePos, isInternal));
        }
        return (plain, frames);
    }

    /// <summary>The name a frame shows and whether the user wrote it. A
    /// predicate of one of the engine's libraries (an export-qualified module,
    /// ADR-038 second amendment) reads by its bare name and is internal: the
    /// module is the engine's, not a file of the program's.</summary>
    private (string Name, bool IsInternal) FrameNameOf(int atomId, int functorId)
    {
        string name = AtomTable.GetById(atomId)?.Name ?? "?";
        bool isInternal = _nonDebuggableFunctors.Contains(functorId);
        int cut = name.IndexOf('$');
        if (cut > 0 && cut < name.Length - 1 && LibraryBundles.IsEngineLibrary(name[..cut]))
            return (name[(cut + 1)..], true);
        return (name, isInternal);
    }

    /// <summary>Scans <paramref name="pred"/>'s bytecode from offset 0 up to
    /// (but not past) <paramref name="predLocalPc"/> for the most recent
    /// <see cref="Opcode.Meta"/> + <see cref="MetaSubOpcode.DbgInfo"/>
    /// opcode and returns the clause position its 4-byte payload indexes
    /// into. Returns the predicate's first-clause position when no Meta
    /// opcode is found (single-clause predicates, or bundle-rebuilt
    /// predicates whose <see cref="CompiledPredicate.ClauseSourcePositions"/>
    /// is empty).</summary>
    private static SourcePosition FindClausePosition(
        Shumway.Compiler.Wam.CompiledPredicate pred, int predLocalPc)
    {
        if (pred.ClauseSourcePositions.Count == 0) return pred.SourcePosition;
        byte[] code = pred.Bytecode;
        int pc = 0;
        int lastClauseIndex = -1;
        while (pc < code.Length && pc <= predLocalPc)
        {
            byte opByte = code[pc];
            if (opByte == (byte)Opcode.Meta
                && pc + 1 < code.Length
                && (MetaSubOpcode)code[pc + 1] == MetaSubOpcode.DbgInfo)
            {
                lastClauseIndex = BytecodeIO.ReadInt32(code, pc + 2);
                pc += 6;
                continue;
            }
            var info = OpcodeTable.Get(opByte);
            if (!info.IsDefined || info.Size == 0) break;
            pc += info.Size;
        }
        if (lastClauseIndex >= 0 && lastClauseIndex < pred.ClauseSourcePositions.Count)
            return pred.ClauseSourcePositions[lastClauseIndex];
        return pred.SourcePosition;
    }

    /// <summary>Cross-thread gate for the debug-table surface: query setup rebuilds the
    /// per-query tables on the engine's thread, and the session's idle watcher arms
    /// breakpoints from its own. See <see cref="SetupQueryFromTerm"/>.</summary>
    private readonly object _debugArmGate = new();

    /// <summary>ADR-036 — the arm gate, for the debug session's idle watcher: it must
    /// take this before the session's own stop gate (the order the engine thread uses —
    /// consult/setup under the arm gate, then a stop under the session gate), or the
    /// two-thread arm-vs-consult pair deadlocks by lock inversion.</summary>
    internal object DebugArmGate => _debugArmGate;

}
