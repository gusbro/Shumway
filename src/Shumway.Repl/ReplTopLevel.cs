using System.Linq;
using System.Threading;
using Shumway.Compiler.Ast;
using Shumway.Core;
using Shumway.Embedding;
using Shumway.TopLevel;

namespace Shumway.Repl;

/// <summary>
/// A minimal interactive top-level (REPL) for Shumway. It
/// consults any files named on the command line, then reads queries from
/// standard input, runs each, and prints its solutions; pressing ';'
/// (or space / Tab) after a solution searches for the next. The session ends at
/// <c>halt.</c> or end of input.
///
/// <para>This is a thin client over the <see cref="PrologEngine"/>
/// embedding API — its purpose is interactive exercising of Shumway, not
/// to be a full-featured development environment.</para>
/// </summary>
internal static class ReplTopLevel
{
    private static int Main(string[] args) => Launch(args, null);

    /// <summary>The top level, plain or saved (<see cref="SavedTopLevel"/>).</summary>
    internal static int Launch(string[] args, SavedTopLevel? saved)
    {
        // On a stack deep enough for the programs people load: reading and
        // transforming a clause descend the term as written, and a default
        // 1 MB thread runs out of room a few hundred levels in.
        try { return Shumway.Embedding.DeepStackHost.Run(() => MainCore(args, saved)); }
        finally
        {
            // What the program wrote to streams it did not close.
            _engine?.CloseStreams();
            Shumway.Embedding.PrologEngine.PrintLoadProfile();
        }
    }

    private static PrologEngine? _engine;

    // -q / --quiet: no banner and no load messages; the verbose flag says so.
    private static bool _quiet;

    private static int MainCore(string[] args, SavedTopLevel? saved)
    {
        // UTF-8 stdout/stderr (no BOM): Windows consoles default to the OEM
        // codepage (CP850 writes é as 0x82), so any non-ASCII text a
        // program emits reaches pipes and files mojibake'd. Every peer engine
        // (SWI, GNU on modern terminals, Trealla, Scryer) emits UTF-8. Only
        // when attached to a real console or pipe — under redirection .NET
        // already writes UTF-8.
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch { /* headless host without a console — keep the default */ }
        // The same reasoning for input, and only where it applies. A terminal
        // is left alone: the encoding there must match what it actually
        // sends. Redirected input is not a terminal, it is bytes, and by
        // convention those are UTF-8 — what every peer emits and what a
        // consulted file already is. Read through the console's codepage
        // instead, a piped `X = "ä"` arrived as two characters.
        if (Console.IsInputRedirected)
            Console.SetIn(new System.IO.StreamReader(
                Console.OpenStandardInput(), new System.Text.UTF8Encoding(false)));
        // -h / --help — only among the REPL's own arguments: anything after the `--`
        // separator belongs to the consulted program (the argv Prolog flag), including
        // a --help of its own.
        int helpSep = Array.IndexOf(args, "--");
        string[] ownArgs = helpSep < 0 ? args : args.Take(helpSep).ToArray();   // not args[..n]: net48 lacks GetSubArray
        if (Array.IndexOf(ownArgs, "--help") >= 0 || Array.IndexOf(ownArgs, "-h") >= 0)
        {
            PrintUsage();
            return 0;
        }
        _quiet = (saved?.Quiet ?? false)
            || Array.IndexOf(ownArgs, "-q") >= 0 || Array.IndexOf(ownArgs, "--quiet") >= 0;
        bool saving = Array.IndexOf(ownArgs, "--save-toplevel") >= 0;
        // The banner opens an interactive session; a -t goal runs in its place.
        bool banner = !_quiet && !saving && saved?.TopLevelGoal is null
            && Array.IndexOf(ownArgs, "-t") < 0 && Array.IndexOf(ownArgs, "--toplevel") < 0;

        // Route all console output through a column tracker so the top-level can
        // start an answer on a fresh line when a goal left the cursor mid-line
        // (see EnsureLineStart). Must precede `new PrologEngine()` so the engine's
        // default Out (= Console.Out) is the tracked writer, and precede any write.
        _outputTracker = new ColumnTrackingWriter(Console.Out);
        Console.SetOut(_outputTracker);

        // SHUMWAY_TIMING=1 prints to stderr a per-phase breakdown of
        // wall time spent in (1) process startup + bundle/consult load
        // versus (2) the actual SHUMWAY_GOAL execution. Lets benchmarks
        // separate fixed startup cost (JIT, AssemblyLoad, bundle parse)
        // from the workload itself.
        bool timing =
            Environment.GetEnvironmentVariable("SHUMWAY_TIMING") == "1";
        var stopwatch = timing
            ? System.Diagnostics.Stopwatch.StartNew()
            : null;
        long setupMsAtConsultStart = 0;
        long setupMsAtGoalStart = 0;
        // EOF on the console is Ctrl+Z (then Enter) on Windows and
        // Ctrl+D on Unix/macOS — Console.ReadLine() returns null for
        // both, but the key combo differs, so name the right one.
        string eofKey = OperatingSystem.IsWindows() ? "Ctrl-Z" : "Ctrl-D";
        // Name and version first, as every Prolog top level does — the
        // version reported here is the same one `current_prolog_flag(
        // version_data, V)` gives, both from PrologEngine's constants.
        if (banner)
        {
            Console.WriteLine(PrologEngine.VersionBanner);
            Console.WriteLine(
                $"End a query with '.'  —  'halt.' or {eofKey} exits.");
        }
#if DEBUG
        // A Debug build of the engine itself (unoptimised C#) is markedly
        // slower and is not what Prolog-level debugging needs: that is a
        // release build run with --debug / --debug-wait, which compiles the
        // consulted program debuggable while the engine keeps release speed.
        if (banner)
            Console.WriteLine(
                "note: this is a Debug build of Shumway itself, markedly slower than Release."
                + "\n      To debug Prolog programs, build with -c Release and run with --debug"
                + "\n      (or --debug-wait) instead.");
#endif


        // Split args at "--": everything before is a file to consult,
        // everything after is exposed to the program as the argv
        // Prolog flag (current_prolog_flag(argv, Argv)), without the
        // program path.
        int sep = Array.IndexOf(args, "--");
        string[] consultFiles = sep < 0 ? args : args.Take(sep).ToArray();   // not args[..n]: net48 lacks GetSubArray
        string[] programArgs = sep < 0 ? Array.Empty<string>() : args.Skip(sep + 1).ToArray();

        // --foreign-dll <path> / --native-dll <path>, repeatable. The linker records these in
        // a bundle and LoadBundle honours them; consulting source had no way to say them at
        // all, which meant a program with interop could only be run compiled — and therefore
        // could not be debugged, since debugging is a property of source. Same flag names as
        // shumway-link, on purpose.
        var foreignDlls = new List<string>();
        var nativeDlls = new List<string>();
        var libraryDirs = new List<string>();   // -L / --library-dir (ADR-038)
        var quadFiles = new List<string>();      // --quads: test transcripts to run
        var startupGoals = new List<string>();   // --goal / -g: run after consulting, then stay
        string? topLevelArg = null;              // --toplevel / -t: in the interactive loop's place
        string? saveTopLevelArg = null;          // --save-toplevel <exe>
        int? dapPortArg = null;          // --dap <port>: ADR-036 VS Code endpoint
        bool dapWait = false;            // --dap-wait: hold the start until configured
        var flagArgs = new HashSet<int>();
        for (int i = 0; i < consultFiles.Length; i++)
        {
            string flag = consultFiles[i];
            if (flag is not ("--foreign-dll" or "--native-dll" or "--goal" or "-g"
                or "--dap" or "--dap-wait" or "--library-dir" or "-L" or "--quads"
                or "--toplevel" or "-t" or "--save-toplevel"))
                continue;
            flagArgs.Add(i);
            if (i + 1 >= consultFiles.Length)
            {
                Console.Error.WriteLine($"% {flag} needs a value");
                continue;
            }
            flagArgs.Add(i + 1);
            switch (flag)
            {
                case "--foreign-dll": foreignDlls.Add(consultFiles[i + 1]); break;
                case "--native-dll": nativeDlls.Add(consultFiles[i + 1]); break;
                case "--library-dir":
                case "-L": libraryDirs.Add(consultFiles[i + 1]); break;
                case "--quads": quadFiles.Add(consultFiles[i + 1]); break;
                case "--dap":
                case "--dap-wait":
                    if (int.TryParse(consultFiles[i + 1], out int dapPort) && dapPort >= 0)
                    {
                        dapPortArg = dapPort;
                        dapWait = flag == "--dap-wait";
                    }
                    else
                        Console.Error.WriteLine($"% {flag} needs a port number (0 = pick one)");
                    break;
                case "--toplevel":
                case "-t": topLevelArg = consultFiles[i + 1]; break;
                case "--save-toplevel": saveTopLevelArg = consultFiles[i + 1]; break;
                default: startupGoals.Add(consultFiles[i + 1]); break;
            }
            i++;
        }

        // The files to consult: everything that is not a flag, and not a flag's value.
        string[] sourceFiles = consultFiles
            .Where((a, i) => !flagArgs.Contains(i)
                && a is not ("--clpfd" or "--clpr" or "--debug" or "--debug-wait"
                    or "-q" or "--quiet" or "--self-contained"))
            .ToArray();

        if (saveTopLevelArg is not null)
            return SaveTopLevel(saveTopLevelArg, sourceFiles, startupGoals, topLevelArg,
                libraryDirs, Array.IndexOf(consultFiles, "--self-contained") >= 0, saved);

        PrologEngine engine = _engine = new PrologEngine();
        // user_input reads the REPL's shared type-ahead buffer: what the typed
        // line left unconsumed feeds the next query — or an in-query read/1
        // (`?- read(X). write(b).` binds X = write(b)). Must be set before the
        // first query: the stream registry snapshots it at query setup.
        _pendingInput = new ReplPendingReader(AcquireEngineInputLine, AcquireEngineKey);
        engine.In = _pendingInput;
        // ADR-038 — the shipped lib/ (beside the executable) is on the library
        // search path by default, so use_module(library(X)) finds a bundled
        // library with no configuration. SHUMWAY_LIBRARY_PATH and
        // file_search_path/library_directory facts add to it.
        engine.AddDefaultLibraryDirectories();
        // -L / --library-dir: extra directories searched by use_module(library(X)).
        foreach (string dir in libraryDirs)
            engine.AddLibraryDirectorySpec(dir);   // dir or dir:dialect (ADR-040)
        // Point the engine's Out directly at the column tracker (Console.Out is the
        // synchronized wrapper SetOut installed, which hides ILineStartAware), so
        // user_output writes and time/1's report share it and can query the column.
        engine.Out = _outputTracker!;
        // Stash the session so the line editor's Tab completer (constructed
        // lazily on first ReadLine) can query for predicate names, and so
        // RunQuery has the shared top-level logic to drive.
        _session = new TopLevelSession(engine);
        engine.Flags.Argv = programArgs;
        engine.Flags.Verbose = _quiet ? "silent" : "normal";
        // SHUMWAY_IL_PROMOTE=N[,callsPerByte] overrides the engine's promotion
        // threshold; N <= 0 keeps every dispatch on the Tier-0 interpreter.
        if (IlPromotionStore.ReadPromotionThreshold(Environment.GetEnvironmentVariable("SHUMWAY_IL_PROMOTE"))
                is int promoteN)
            engine.IlPromotion.Threshold = promoteN;
        if (stopwatch is not null)
            setupMsAtConsultStart = stopwatch.ElapsedMilliseconds;
        // --clpfd / --clpr: enable the constraint library before consulting, so
        // its operators (#=, in, .., {}/1, ...) are in the operator table when
        // the named files are parsed (a `:- use_module(library(clpfd))` directive
        // inside a file is too late — the file is parsed before directives run).
        foreach (string path in consultFiles)
        {
            if (path == "--clpfd") engine.UseClpfd();
            else if (path == "--clpr") engine.UseClpr();
        }

        // Interop, before the consult: a `:- native fn/N` directive resolves against a
        // library that must already be registered, and a foreign predicate must be a known
        // predicate by the time a clause that calls it is linked.
        foreach (string dll in nativeDlls)
        {
            try { engine.UseNativeLibrary(System.IO.Path.GetFullPath(dll)); }
            catch (Exception ex) { Console.Error.WriteLine($"% could not load native library {dll}: {ex.Message}"); }
        }
        LoadForeignAssemblies(engine, foreignDlls);

        // ADR-035 — --debug opens a debug session before anything is consulted, because
        // debuggability is a property of the code, decided when it is compiled: an engine
        // told to debug afterwards would already have thrown away the variable names, the
        // frames and the source positions the debugger exists to show. --debug-wait also
        // holds the process at the door until a debugger is actually attached, which is
        // what a launcher (D4's F5) needs and what an attach-by-hand does not.
        bool debug = Array.IndexOf(consultFiles, "--debug") >= 0
            || Array.IndexOf(consultFiles, "--debug-wait") >= 0
            || dapPortArg is not null;
        if (debug)
        {
            // The whole of --debug is now one embedding call: it sets the debug flags, turns
            // LCO off (honouring the SHUMWAY_DEBUG_LCO pin), arms the SHUMWAY_DEBUG_DIAG
            // exception log, announces the files we are about to consult, and opens the
            // channel session. It is the same entry point a .NET host uses to debug an
            // embedded engine — the REPL is just the first caller. We keep the wait here so
            // the console can narrate it (the API's own WaitForAttach is the silent variant
            // for a host that has no console).
            var options = new Shumway.Embedding.Debugging.DebugOptions
            {
                SourceFiles = sourceFiles,
            };
            if (dapPortArg is int p) options.DapPort = p;   // --dap wins over the env default
            var session = engine.EnableDebugging(options);
            Console.WriteLine($"% debug session open (pid {Environment.ProcessId}) — attach a debugger.");
            if (session.DapPort is int boundDap)
                Console.WriteLine($"% DAP endpoint listening on 127.0.0.1:{boundDap} (VS Code).");

            // --dap-wait: hold the door until the client's breakpoints are armed
            // (configurationDone), so the very first goal typed at the prompt cannot
            // run past them — the launch race the plain prompt otherwise loses. The
            // DAP twin of --debug-wait, with the same no-deadline honesty: a program
            // launched to be debugged that runs undebugged is useless (Ctrl+C exits).
            if (dapWait)
            {
                Console.WriteLine("% waiting for the debugger to finish configuring...");
                while (!session.WaitForDapConfigured(TimeSpan.FromMilliseconds(500)))
                { /* no deadline — the client is coming */ }
                Console.WriteLine("% debugger configured.");
            }
            if (Array.IndexOf(consultFiles, "--debug-wait") >= 0)
            {
                Console.WriteLine("% waiting for a debugger to attach...");
                while (!System.Diagnostics.Debugger.IsAttached)
                    System.Threading.Thread.Sleep(100);

                // Attached is not ready: the debugger still has to find the channel and arm
                // the breakpoints the user set before pressing the button. Consulting now
                // would run the program straight past them. Wait for it to say something.
                bool ready = session.WaitForDebuggerCommands(10_000);
                Console.WriteLine(ready
                    ? "% attached."
                    : "% attached (the debugger said nothing; running anyway).");
            }
        }

        // A saved top level's bundles and goals come before the command line's
        // files: they are what the executable is (--save-toplevel).
        if (saved is not null)
        {
            try
            {
                foreach (byte[] bundle in saved.Bundles)
                {
                    engine.LoadBundle(BundleReader.FromBytes(bundle));
                    engine.PromoteBareBundleModulesToUser();
                }
            }
            catch (Shumway.Core.PrologHaltException halted)
            {
                // An initialization goal of a bundle halted: the program ran.
                MaybeDumpIlStats(engine);
                MaybeDumpProfile(engine);
                return halted.ExitCode;
            }
            catch (Exception ex)
            {
                PrintError(engine, ex);
                return 2;
            }
            foreach (string goal in saved.Goals)
                if (RunOnce(engine, goal, failureMessage: true) is int status && status != 0)
                    return status;
        }

        foreach (string path in sourceFiles)
        {
            try
            {
                ConsultFile(engine, path);
            }
            catch (Shumway.Core.PrologHaltException halted)
            {
                // A file whose `:- initialization` goal halted has already done its work.
                // This is the whole shape of a program launched by the IDE (D4's F5): a .pl
                // that runs and ends, with no top-level in sight.
                MaybeDumpIlStats(engine);
                MaybeDumpProfile(engine);
                return halted.ExitCode;
            }
            catch (Shumway.Core.PrologAbortException aborted)
            {
                // abort/0 while loading abandons the load, the files after it
                // included, and hands over to the top level.
                PrintError(engine, aborted);
                break;
            }
        }
        // --quads <file>, repeatable: load the quad-transcript library (it
        // brings coroutining itself), consult each transcript, run every
        // loaded quad, and end there. A transcript is a test run, not a
        // session, and a run that leaves a prompt behind cannot be scripted:
        // the exit code carries the verdict, zero only when every quad
        // passed. An interactive session is still one `use_module`,
        // `consult` and `run_quads` away, which is where run_quads/1 replays
        // a single id.
        if (quadFiles.Count > 0)
        {
            int quadExit = 0;
            try
            {
                if (!engine.Query("use_module(library(quads)).").Success)
                {
                    Console.Error.WriteLine("% --quads: could not load library(quads)");
                    quadExit = 1;
                }
                foreach (string qf in quadFiles)
                    ConsultFile(engine, qf);
                if (!engine.Query("run_quads.").Success)
                {
                    Console.Error.WriteLine("% --quads: run_quads failed");
                    quadExit = 1;
                }
                else
                {
                    var counts = engine.Query("quads_result(Passed, Total).");
                    if (!counts.Success
                        || counts["Passed"] is not IntTerm passed
                        || counts["Total"] is not IntTerm total)
                        quadExit = 1;
                    else if (total.Value == 0)
                    {
                        // Nothing ran. A file that turned out to hold no
                        // transcript is a mistake, not a clean run, and
                        // reporting 0/0 as success is how it would be missed.
                        Console.Error.WriteLine("% --quads: no quad tests found");
                        quadExit = 1;
                    }
                    else if (passed.Value != total.Value) quadExit = 1;
                }
            }
            catch (Exception ex) { PrintError(engine, ex); quadExit = 1; }
            MaybeDumpIlStats(engine);
            MaybeDumpProfile(engine);
            return quadExit;
        }
        if (stopwatch is not null)
            setupMsAtGoalStart = stopwatch.ElapsedMilliseconds;

        // SHUMWAY_GOAL=<term>. — run one goal at startup, then exit.
        // Lets a CPU profiler (dotnet-trace) drive a fixed workload via
        // `-- shumway.exe bundle.shum` without needing to forward stdin
        // (which dotnet-trace's `--` launcher does not do). Also handy
        // for scripted benchmarking.
        string? startupGoal = Environment.GetEnvironmentVariable("SHUMWAY_GOAL");
        if (!string.IsNullOrWhiteSpace(startupGoal))
        {
            Shumway.Core.Profiler.Reset();
            long allocBefore = Shumway.Core.Profiler.Enabled ? GC.GetTotalAllocatedBytes() : 0;
            try { RunQuery(engine, startupGoal.Trim()); }
            catch (Exception ex) { PrintError(engine, ex); }
            if (Shumway.Core.Profiler.Enabled)
            {
                long allocAfter = GC.GetTotalAllocatedBytes();
                Console.Error.WriteLine($"[mem] total allocated during query: {(allocAfter - allocBefore) / (1024.0 * 1024):N1} MB");
            }
            Shumway.Core.Profiler.StopRun();
            if (stopwatch is not null)
            {
                long total = stopwatch.ElapsedMilliseconds;
                long preConsult = setupMsAtConsultStart;
                long consult = setupMsAtGoalStart - setupMsAtConsultStart;
                long exec = total - setupMsAtGoalStart;
                Console.Error.WriteLine(
                    $"[timing] startup={preConsult}ms consult+link={consult}ms exec={exec}ms total={total}ms");
            }
            MaybeDumpIlStats(engine);
            MaybeDumpProfile(engine);
            return engine.LastHaltExitCode ?? 0;
        }

        // --goal / -g: run one goal exactly as if it were the first query typed at the
        // prompt — solutions print, a non-deterministic answer offers ';' — and then stay
        // in the top level (end the goal with halt to exit instead; SHUMWAY_GOAL above is
        // the run-and-exit variant). Runs after every file is consulted, and under
        // --debug-wait after the debugger armed its breakpoints, so a program can be
        // launched and run under the debugger in one command line.
        foreach (string startupGoalArg in startupGoals)
        {
            if (string.IsNullOrWhiteSpace(startupGoalArg)) continue;
            string goalText = startupGoalArg.Trim();
            if (!goalText.EndsWith(".", StringComparison.Ordinal)) goalText += " .";
            Shumway.Core.Profiler.Reset();
            try { RunQuery(engine, goalText); }
            catch (Exception ex) { PrintError(engine, ex); }
            Shumway.Core.Profiler.StopRun();
            if (engine.LastHaltExitCode is int goalHalt)
            {
                MaybeDumpIlStats(engine);
                MaybeDumpProfile(engine);
                return goalHalt;
            }
        }

        if ((topLevelArg ?? saved?.TopLevelGoal) is string topLevelGoal)
        {
            int status = RunOnce(engine, topLevelGoal, failureMessage: false) ?? 0;
            MaybeDumpIlStats(engine);
            MaybeDumpProfile(engine);
            return status;
        }

        while (true)
        {
            string? query = ReadQuery();
            if (query is null) break;            // end of input
            if (query.Length == 0) continue;     // blank entry

            Shumway.Core.Profiler.Reset();
            try
            {
                RunQuery(engine, query);
            }
            catch (Exception ex)
            {
                PrintError(engine, ex);
            }
            Shumway.Core.Profiler.StopRun();

            // halt/0,1 is caught inside the engine's solution iterator; it
            // surfaces as LastHaltExitCode rather than a .NET exception.
            if (engine.LastHaltExitCode is int exitCode)
            {
                MaybeDumpIlStats(engine);
                MaybeDumpProfile(engine);
                return exitCode;
            }

            MaybeDumpProfile(engine);
        }

        Console.WriteLine();
        MaybeDumpIlStats(engine);
        return 0;
    }

    /// <summary>REPL-side error renderer. Distinguishes
    /// the exception families a query can surface:
    ///
    /// <list type="bullet">
    /// <item><see cref="ShumwayPrologException"/> — an uncaught ball. A
    ///   builtin's error (its <see cref="Shumway.Core.PrologRuntimeException"/>
    ///   is the inner exception) prints in the standard error/2 shape
    ///   naming the builtin; a <c>throw/1</c> ball renders with the
    ///   operator-aware printer the bindings use.</item>
    /// <item>Any other .NET exception — parse failure, embedding
    ///   misuse, internal bug. Type name + message.</item>
    /// </list>
    ///
    /// <para>Both Prolog families surface the engine's captured
    /// stack trace with source positions when the bytecode carried
    /// debug info. <c>SHUMWAY_DEBUG_TRACE=1</c>
    /// adds the .NET stack on top — useful when an engine bug
    /// surfaces as an InvalidOperationException somewhere in the
    /// interpreter.</para></summary>
    private static void PrintError(PrologEngine engine, Exception ex)
    {
        // The diagnostic itself is shared with the web front-end (ErrorRendering);
        // the console only adds its own `%` prefix.
        foreach (string line in ErrorRendering.Describe(engine, ex))
            Console.WriteLine("% " + line);

        if (Environment.GetEnvironmentVariable("SHUMWAY_DEBUG_TRACE") == "1")
        {
            Console.WriteLine("% .NET stack:");
            Console.WriteLine(ex.StackTrace);
        }
    }

    /// <summary>Prints the execution profile to stderr after a
    /// query, in a profiling build. A normal build's
    /// <see cref="Shumway.Core.Profiler.Enabled"/> is a compile-time
    /// <c>false</c>, so this is a no-op (and the report is never built).</summary>
    private static void MaybeDumpProfile(PrologEngine engine)
    {
        if (!Shumway.Core.Profiler.Enabled) return;
        Console.Error.WriteLine(engine.ProfileReport());
    }

    private static void MaybeDumpIlStats(PrologEngine engine)
    {
        // ADR-032 sizing — SHUMWAY_CPFREE_STATS=1 prints the CP-free guard
        // recogniser's accept/reject counters accumulated over this process's
        // Tier-1 promotions: the per-program impact estimate for each
        // static-widening candidate (caps / callee cuts / true-G3 nesting).
        if (Environment.GetEnvironmentVariable("SHUMWAY_CPFREE_STATS") == "1")
            Console.Error.WriteLine(
                Shumway.Compiler.Il.IlPredicateCompiler.CpFreeGuardStats.Summary());
        if (Environment.GetEnvironmentVariable("SHUMWAY_IL_STATS") != "1") return;
        Console.Error.WriteLine(
            $"[il-stats] promoted={engine.IlPromotion.PromotedCount} "
            + $"unpromotable={engine.IlPromotion.UnpromotableCount} "
            + $"tracked={engine.IlPromotion.TrackedCount} "
            + $"threshold={engine.IlPromotion.Threshold}");

        static string NameOf(int fid)
        {
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
            string n = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? $"#{atomId}";
            return $"{n}/{arity}";
        }

        // Unpromotable predicates grouped by reason, so the Tier-1
        // coverage analysis can see what's architectural (dynamic) vs
        // fixable (size / compiler-subset gaps).
        var byReason = new Dictionary<string, List<string>>();
        foreach (var (fid, reason) in engine.IlPromotion.UnpromotableEntries())
            (byReason.TryGetValue(reason, out var l) ? l : (byReason[reason] = new List<string>()))
                .Add(NameOf(fid));
        foreach (var (reason, names) in byReason)
        {
            names.Sort(StringComparer.Ordinal);
            Console.Error.WriteLine($"[il-unpromotable:{reason}] count={names.Count}");
            foreach (var n in names) Console.Error.WriteLine($"    {n}");
        }

        var promoted = new List<string>();
        foreach (int fid in engine.IlPromotion.PromotedFunctorIds()) promoted.Add(NameOf(fid));
        promoted.Sort(StringComparer.Ordinal);
        Console.Error.WriteLine($"[il-promoted] count={promoted.Count}");
        foreach (var n in promoted) Console.Error.WriteLine($"    {n}");
    }

    // A goal run once and silently: a saved top level's goal, or the -t goal.
    // Null when it succeeded; otherwise the exit status: 1 when it failed, 2
    // when it raised, halt's own when it halted. A -t goal that succeeds ends
    // the process with 0, which the caller supplies.
    private static int? RunOnce(PrologEngine engine, string goal, bool failureMessage)
    {
        string text = goal.Trim();
        if (!text.EndsWith(".", StringComparison.Ordinal)) text += " .";
        try
        {
            bool succeeded = engine.Query(text).Success;
            if (engine.LastHaltExitCode is int halted) return halted;
            if (succeeded) return null;
            if (failureMessage) Console.Error.WriteLine($"% goal failed: {goal}");
            return 1;
        }
        catch (Shumway.Core.PrologHaltException halted) { return halted.ExitCode; }
        catch (Exception ex)
        {
            PrintError(engine, ex);
            return engine.LastHaltExitCode ?? 2;
        }
    }

    // --save-toplevel <exe>: an executable that is this top level with the given
    // bundles and objects loaded and the -g goals run at every start, the -t goal
    // in the interactive loop's place and -q for good. At run time it reads its
    // command line as shumway does. Built as shumway-link --exe builds, with
    // dotnet publish.
    private static int SaveTopLevel(string output, string[] files, List<string> goals,
        string? topLevelGoal, List<string> libraryDirs, bool selfContained,
        SavedTopLevel? saved)
    {
        if (saved is not null)
        {
            Console.Error.WriteLine("% --save-toplevel: a saved top level cannot save another; use shumway.");
            return 1;
        }
        var bundles = new List<byte[]>();
        var objects = new List<ShmoObject>();
        int objectsAt = -1;
        foreach (string file in files)
        {
            bool isBundle = file.EndsWith(".shum", StringComparison.OrdinalIgnoreCase);
            if (!isBundle && !file.EndsWith(".shmo", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"% --save-toplevel embeds .shum bundles and .shmo objects, "
                    + $"and {file} is neither: compile it first (shumway-compile).");
                return 1;
            }
            try
            {
                if (isBundle)
                {
                    byte[] bytes = System.IO.File.ReadAllBytes(file);
                    BundleReader.FromBytes(bytes);
                    bundles.Add(bytes);
                }
                else
                {
                    if (objectsAt < 0) objectsAt = bundles.Count;
                    objects.Add(ShmoReader.ReadFromFile(file));
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"% --save-toplevel: cannot read {file}: {ex.Message}");
                return 1;
            }
        }
        if (objects.Count > 0)
        {
            // The objects link together, as shumway-link --library links them, into
            // one bundle loaded where the first of them stands. What they leave
            // undefined is a warning: a bundle beside them, or a file consulted at
            // run time, may define it.
            LinkResult linked;
            try
            {
                linked = ShmoLinker.Link(new LinkConfig
                {
                    Objects = objects,
                    Library = true,
                    AllowUndefined = true,
                    LibraryDirs = LinkLibraryDirs(libraryDirs),
                });
            }
            catch (InvalidOperationException ex)
            {
                Console.Error.WriteLine($"% --save-toplevel: {ex.Message}");
                return 1;
            }
            foreach (var d in linked.Diagnostics)
                if (d.Severity != LinkSeverity.Info)
                    Console.Error.WriteLine($"% {d.Severity.ToString().ToLowerInvariant()}: {d.Message}");
            if (!linked.Success || linked.Bytes is null) return 1;
            bundles.Insert(objectsAt, linked.Bytes);
        }
        var toValidate = new List<string>(goals);
        if (topLevelGoal is not null) toValidate.Add(topLevelGoal);
        foreach (string goal in toValidate)
            if (!ExecutableEmitter.TryValidateGoal(goal, out _, out _, out string? error))
            {
                Console.Error.WriteLine($"% --save-toplevel: {goal}: {error}");
                return 1;
            }
        // The executable references this assembly: it runs this very top level.
        string self = AssemblyFile();
        if (string.IsNullOrEmpty(self))
        {
            Console.Error.WriteLine("% --save-toplevel needs shumway's own assembly on disk "
                + "(a framework-dependent build, not a single-file or native one).");
            return 1;
        }
        var resources = new List<(string Name, byte[] Bytes)>(bundles.Count);
        for (int i = 0; i < bundles.Count; i++)
            resources.Add((SavedTopLevel.ResourceName(i), bundles[i]));
        var result = ExecutableEmitter.EmitWrapper(
            SavedTopLevel.GenerateProgram(bundles.Count, goals, topLevelGoal, _quiet),
            resources, new[] { self }, output,
            selfContained ? ExecutableDeploymentMode.SelfContained : ExecutableDeploymentMode.FrameworkDependent);
        foreach (var d in result.Diagnostics)
            Console.Error.WriteLine($"% {d.Severity.ToString().ToLowerInvariant()}: {d.Message}");
        if (!result.Success) return 1;
        if (!_quiet) Console.WriteLine($"% saved {result.OutputPath}");
        return 0;
    }

    // Empty where the assembly has no file of its own: a single-file or native
    // shumway, which the caller refuses.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "The caller refuses an empty location.")]
    private static string AssemblyFile() => typeof(ReplTopLevel).Assembly.Location;

    // --foreign-dll: an assembly loaded from disk, which a native (AOT) shumway
    // cannot do. The REPL is published either for a JIT, untrimmed, or native.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Refused where assemblies cannot be loaded; a JIT build of shumway is not trimmed.")]
    private static void LoadForeignAssemblies(PrologEngine engine, List<string> foreignDlls)
    {
        if (foreignDlls.Count == 0) return;
        if (!Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
        {
            Console.Error.WriteLine("% --foreign-dll: a native (AOT) shumway cannot load an assembly; "
                + "run the framework-dependent shumway.");
            return;
        }
        foreach (string dll in foreignDlls)
        {
            try { engine.RegisterForeignAssembly(System.IO.Path.GetFullPath(dll)); }
            catch (Exception ex) { Console.Error.WriteLine($"% could not load foreign assembly {dll}: {ex.Message}"); }
        }
    }

    // Where the link of --save-toplevel's objects finds a library they use, as
    // shumway-link does: -L's directories, SHUMWAY_LIBRARY_PATH's, then the
    // shipped lib/ beside the executable and a lib/ under the current directory.
    private static List<string> LinkLibraryDirs(List<string> flagged)
    {
        var dirs = new List<string>(flagged);
        string? env = Environment.GetEnvironmentVariable("SHUMWAY_LIBRARY_PATH");
        if (!string.IsNullOrEmpty(env))
            // Trimmed by hand: net48 has no StringSplitOptions.TrimEntries.
            foreach (string entry in env.Split(System.IO.Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = entry.Trim();
                if (dir.Length > 0) dirs.Add(dir);
            }
        foreach (string lib in new[]
                 {
                     System.IO.Path.Combine(AppContext.BaseDirectory, "lib"),
                     System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "lib"),
                 })
            if (System.IO.Directory.Exists(lib) && !dirs.Contains(lib)) dirs.Add(lib);
        return dirs;
    }

    private static void ConsultFile(PrologEngine engine, string path)
    {
        try
        {
            // .shum bundle (binary) → LoadBundle; everything else →
            // ConsultString on the file's text. Useful for measuring
            // persisted-IL load + run times without emitting IL at
            // runtime.
            if (path.EndsWith(".shum", StringComparison.OrdinalIgnoreCase))
            {
                engine.LoadBundle(path);
                if (!_quiet) Console.WriteLine($"% loaded bundle {path}");
                // REPL usability: standing in `user`, the bundle's module-local
                // predicates would be invisible — unlike consulting the source.
                // Alias each bare (non-library) module's locals into `user` so
                // `?- pred(...)` works, and say which modules were promoted.
                var outcome = engine.PromoteBareBundleModulesToUser();
                static string Indicators(
                    System.Collections.Generic.List<(string Name, int Arity)> ps)
                {
                    const int cap = 8;
                    string s = string.Join(", ",
                        ps.Take(cap).Select(p => $"{p.Name}/{p.Arity}"));
                    return ps.Count > cap ? $"{s} (+{ps.Count - cap} more)" : s;
                }
                foreach (var pm in outcome.Promoted)
                {
                    // Hide `$`-names, internals that are noise at the prompt;
                    // report only the module's user-facing predicates.
                    var preds = pm.Predicates.Where(p => !p.Name.StartsWith('$')).ToList();
                    if (preds.Count > 0 && !_quiet)
                        Console.WriteLine(
                            $"%   promoted '{pm.Module}' to user: {Indicators(preds)}");
                }
                foreach (var sk in outcome.SkippedForCollision)
                {
                    var names = sk.Predicates.Where(p => !p.Name.StartsWith('$')).ToList();
                    Console.WriteLine(
                        $"%   NOT promoted '{sk.Module}' — name clash on "
                        + $"{Indicators(names.Count > 0 ? names : sk.Predicates)}; "
                        + $"call as {sk.Module}:Pred");
                }
            }
            else
            {
                // ConsultFile (not ConsultString-of-text) so the engine
                // records the file's directory (for `:- include`) and its
                // path (so a later `:- use_module` of the same file is a
                // no-op instead of a clause-doubling re-consult).
                engine.ConsultFile(path);
                if (!_quiet) Console.WriteLine($"% consulted {path}");
            }
        }
        catch (Shumway.Core.PrologHaltException)
        {
            // `:- initialization(main)` where main halts: the program has run, and it asked
            // to end. Falling through to the top-level prompt here would leave a program
            // that said halt sitting at a `?- ` nobody typed at — which is what happened
            // until the engine learned to re-raise a halt out of a load.
            throw;
        }
        catch (Shumway.Core.PrologAbortException) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"% could not consult {path}: {ex.Message}");
        }
    }

    /// <summary>Shared line editor, lazily created on
    /// first use so the SHUMWAY_GOAL / scripted entry paths that
    /// never read interactive lines don't even touch disk to load
    /// history. The engine reference is captured so the
    /// editor's Tab handler can query for completion candidates.</summary>
    private static LineEditor? _lineEditor;
    private static TopLevelSession? _session;
    private static ColumnTrackingWriter? _outputTracker;
    private static LineEditor LineEd => _lineEditor ??=
        new LineEditor(
            new HistoryStore(HistoryStore.DefaultPath()),
            completer: BuildCompleter());

    private static Func<string, IReadOnlyList<string>> BuildCompleter() =>
        prefix => PredicateCompletion.Matching(_session?.Engine, prefix);

    /// <summary>The shared type-ahead buffer <c>user_input</c> also reads —
    /// see <see cref="ReplPendingReader"/>.</summary>
    private static ReplPendingReader? _pendingInput;

    /// <summary>Set while a goal is blocked reading a fresh console line for
    /// <c>user_input</c>; parks the ESC watcher, which otherwise intercepts
    /// (and drops) the keys the user types for <c>read/1</c>.</summary>
    private static readonly QueryKeyboard _keyboard = new(
        () => Console.KeyAvailable, () => Console.ReadKey(intercept: true));

    /// <summary>More input for a goal reading <c>user_input</c> once the
    /// type-ahead is dry: prompt SWI-style <c>|: </c> and read a fresh
    /// console line.</summary>
    private static string? AcquireEngineInputLine()
    {
        if (Console.IsInputRedirected) return Console.In.ReadLine();
        bool complete = _keyboard.BeginLineRead(out string typed);
        try
        {
            Console.Write("|: " + typed);
            if (complete)
            {
                Console.WriteLine();
                return typed;
            }
            string? rest = Console.ReadLine();
            return rest is null && typed.Length == 0 ? null : typed + rest;
        }
        finally { _keyboard.EndRead(); }
    }

    /// <summary>A key for a goal that asks for one: one pressed while it was
    /// working, or else the next of the console.</summary>
    private static bool AcquireEngineKey(out int codePoint) =>
        Shumway.Core.TerminalKeys.TryRead(_keyboard.NextKey, out codePoint);

    /// <summary>Reads one query — one sentence — from the type-ahead buffer,
    /// prompting for (and joining) more lines until the buffer holds a
    /// complete sentence. Text beyond the sentence stays buffered: it is the
    /// next query, or an in-query <c>read/1</c>'s input. Returns the empty
    /// string for a blank entry and <c>null</c> at end of input.</summary>
    private static string? ReadQuery()
    {
        var pending = _pendingInput!;
        while (true)
        {
            string buffered = pending.Buffered;
            if (buffered.AsSpan().Trim().Length == 0)
            {
                pending.Clear();
            }
            else
            {
                string? s = Shumway.Embedding.SentenceScanner.ReadSentenceText(
                    new System.IO.StringReader(buffered), out var end,
                    allowRawControls: _session?.Engine.Flags.ArityCompat ?? false);
                if (s is not null && end == Shumway.Embedding.SentenceEnd.Complete)
                {
                    pending.Consume(s.Length);
                    return s.Trim();
                }
                if (s is not null && end == Shumway.Embedding.SentenceEnd.Poisoned)
                {
                    // No continuation can complete this sentence (a raw
                    // control char sits inside a quoted token): hand it to
                    // the parser now so the user sees the syntax error
                    // instead of a continuation prompt that cannot help.
                    // Untrimmed — the poisoning character is the diagnosis.
                    pending.Consume(s.Length);
                    return s;
                }
                // Incomplete sentence buffered: prompt for its continuation.
            }

            string prompt = pending.Buffered.Length == 0 ? "?- " : "   ";
            string? line = LineEd.ReadLine(prompt);
            if (line is null)
            {
                string rest = pending.Buffered.Trim();
                pending.Clear();
                return rest.Length == 0 ? null : rest;
            }
            pending.Push(line + "\n");
            if (pending.Buffered.AsSpan().Trim().Length == 0)
            {
                pending.Clear();
                return "";   // blank entry
            }
        }
    }

    /// <summary>Runs a query and prints its solutions one at a time. The search
    /// itself, the <c>copy_term/3</c> wrapping that surfaces residual constraints,
    /// and the answer formatting all live in <see cref="TopLevelSession"/>; what
    /// stays here is the console's half — when to ask for another solution, and
    /// how to print.</summary>
    private static void RunQuery(PrologEngine engine, string query)
    {
        _keyboard.Clear();
        using QueryRun run = _session!.StartQuery(query);
        if (!run.Parsed)
        {
            // Parser error — let the engine produce its usual diagnostic.
            if (!run.MoveNext() && engine.LastHaltExitCode is null)
                Console.WriteLine("false.");
            return;
        }

        // The search runs on this thread; an ESC keypress (watched on a
        // background thread) aborts a long-running query at the next engine
        // safe point. Not instantaneous, but responsive.
        if (!MoveNextWatched(run, out bool aborted))
        {
            if (aborted) Console.WriteLine("% Execution aborted.");
            else if (engine.LastHaltExitCode is null) { EnsureLineStart(); Console.WriteLine("false."); }
            return;
        }
        // `a` runs to the end, `f` fills out the current five: the pacer counts.
        var pacer = new AnswerPrompt.Pacer();
        while (true)
        {
            int width;
            try { width = Console.WindowWidth; }
            catch { width = 80; }
            if (width < 20) width = 80;
            // SWI-style: if the goal left the cursor mid-line (e.g. a bare
            // writeq/1 with no trailing nl), start the answer on its own line
            // so the `true`/bindings don't run into the goal's output.
            EnsureLineStart();
            Console.Write(run.Format(width));
            if (run.IsLast)
            {
                Console.WriteLine(".");
                return;
            }
            // Under `a` or `f` the pacer says to take the next one without
            // asking; otherwise the reader decides.
            if (pacer.AskAfterShowing() && !pacer.Accept(WantsAnotherSolution()))
            {
                Console.WriteLine(".");
                return;
            }
            Console.WriteLine(" ;");
            if (!MoveNextWatched(run, out aborted))
            {
                if (aborted) Console.WriteLine("% Execution aborted.");
                else if (engine.LastHaltExitCode is null) { EnsureLineStart(); Console.WriteLine("false."); }
                return;
            }
        }
    }

    /// <summary>SWI-style: when the just-run goal left the cursor somewhere other
    /// than column 0 (a bare <c>writeq/1</c>, <c>write/1</c>, etc. with no trailing
    /// newline), emit a newline so the top-level's <c>true</c> / <c>false</c> /
    /// bindings begin on a fresh line instead of running into the goal's output.
    /// The column is tracked on the output we write (see
    /// <see cref="ColumnTrackingWriter"/>), so this is correct whether stdout is a
    /// terminal or is redirected / captured — matching SWI, which tracks the stream
    /// column rather than querying a (possibly absent) hardware cursor.</summary>
    private static void EnsureLineStart()
    {
        if (_outputTracker is { AtLineStart: false })
            Console.WriteLine();
    }

    /// <summary>Advances <paramref name="solutions"/> by one solution while a
    /// background thread watches for <c>ESC</c>; pressing it fires
    /// <paramref name="cts"/>, which the engine observes at its next safe point
    /// and throws <see cref="OperationCanceledException"/>. Returns the
    /// <c>MoveNext</c> result; sets <paramref name="aborted"/> when ESC stopped
    /// the search. With redirected input there is no key to watch, so it just
    /// advances.</summary>
    private static bool MoveNextWatched(QueryRun run, out bool aborted)
    {
        aborted = false;
        if (Console.IsInputRedirected)
            return run.MoveNext();

        // Keep Ctrl+C on the signal route while a query runs (a debugger attach/detach
        // can leave the console delivering it as a keystroke — see LineEditor.ReadLine).
        try { Console.TreatControlCAsInput = false; }
        catch { /* no interactive console */ }

        using var stop = new ManualResetEventSlim(false);
        var watcher = new Thread(() => WatchForEsc(run, stop))
        {
            IsBackground = true,
            Name = "repl-esc-watch",
        };
        watcher.Start();
        try
        {
            return run.MoveNext();
        }
        catch (OperationCanceledException)
        {
            aborted = true;
            return false;
        }
        finally
        {
            // Stop the watcher and let it release the console before the main
            // thread reads keys again (e.g. the ';' prompt).
            stop.Set();
            watcher.Join(500);
        }
    }

    /// <summary>Polls the console for keystrokes while a query runs. ESC fires
    /// the cancellation source; any other key waits for the goal's next read
    /// (see <see cref="QueryKeyboard"/>). Exits when <paramref name="stop"/> is
    /// signalled or the console becomes unavailable.</summary>
    private static void WatchForEsc(QueryRun run, ManualResetEventSlim stop)
    {
        while (!stop.IsSet)
        {
            try
            {
                if (_keyboard.Watch() is { } k)
                {
                    if (k.Key == ConsoleKey.Escape)
                    {
                        run.Cancel();
                        return;
                    }
                    // Ctrl+C arriving as a keystroke (post-debugger console-mode skew —
                    // see LineEditor.ReadLine): behave as the signal — terminate.
                    Console.WriteLine();
                    Environment.Exit(0);
                }
                // Sleep until the next poll or until told to stop — no busy-spin.
                stop.Wait(25);
            }
            catch
            {
                return; // console not interactive / disposed
            }
        }
    }

    /// <summary>The <c>-h / --help</c> text — same conventions as the rest of the tool
    /// family (shumway-compile, shumway-link, shumway-lib): usage line, a paragraph of
    /// orientation, then the options. The environment variables are part of the
    /// interface (benchmark harnesses and the debugger depend on them), so they are
    /// documented here too.</summary>
    private static void PrintUsage()
    {
        string eof = OperatingSystem.IsWindows() ? "Ctrl-Z" : "Ctrl-D";
        Console.WriteLine(
            "Usage: shumway [options] [file.pl | bundle.shum ...] [-- arg ...]\n"
            + "       shumway --save-toplevel <exe> [-g goal ...] [-t goal] [-q]\n"
            + "               [bundle.shum | object.shmo ...]\n"
            + "\n"
            + "Interactive Shumway Prolog top-level. Consults each file named on the\n"
            + "command line (a .pl consults source; a .shum loads a linked bundle), then\n"
            + "reads queries from the console. End a query with '.'; at an answer, ';' or\n"
            + "space gives the next solution, 'a' every one of them, 'f' the next five and\n"
            + $"'h' the list; ESC cancels a running query; 'halt.' or {eof} exits.\n"
            + "\n"
            + "Arguments after `--` are not consulted: they reach the program as the argv\n"
            + "Prolog flag (current_prolog_flag(argv, Argv)).\n"
            + "\n"
            + "Options:\n"
            + "  --clpfd               Enable the CLP(FD) library before consulting, so its\n"
            + "                        operators (#=, in, ..) exist when the files parse.\n"
            + "  --clpr                Enable the CLP(R) library before consulting.\n"
            + "                        (clpfd and clpr cannot share one engine.)\n"
            + "  --foreign-dll <path>  Register a .NET assembly whose [PrologPredicate]\n"
            + "                        methods become foreign predicates. Repeatable.\n"
            + "  --native-dll <path>   Load a native C library for `:- native` functions.\n"
            + "                        Repeatable. Same flag names as shumway-link.\n"
            + "  -L, --library-dir <[dialect:]dir>\n"
            + "                        Add a directory searched by use_module(library(X)).\n"
            + "                        An optional leading dialect: prefix (scryer: / swi:)\n"
            + "                        loads that dir's libraries in that dialect — name\n"
            + "                        resolution + double_quotes (ADR-040), e.g.\n"
            + "                        -L scryer:C:/Scryer/lib. Repeatable; also read from\n"
            + "                        SHUMWAY_LIBRARY_PATH (per entry).\n"
            + "  --quads <file>        Load library(quads), consult the quad test\n"
            + "                        transcript, run_quads, and exit. Repeatable.\n"
            + "                        The exit code is 0 only if every quad passed.\n"
            + "                        See docs/guide/quads.md for the format.\n"
            + "  --debug               Compile debuggable and open a debug session; prints\n"
            + "                        the pid so a debugger (VS + the Shumway extension)\n"
            + "                        can attach.\n"
            + "  --debug-wait          --debug, plus hold at startup until a debugger has\n"
            + "                        attached and armed its breakpoints (what an IDE\n"
            + "                        launcher uses).\n"
            + "  --dap <port>          --debug, plus a DAP endpoint on 127.0.0.1:<port>\n"
            + "                        for VS Code (0 picks a free port and prints it).\n"
            + "  --dap-wait <port>     --dap, plus hold at startup until the client has\n"
            + "                        finished configuring its breakpoints (what the\n"
            + "                        VS Code launch uses — no goal can outrun them).\n"
            + "  -g, --goal <goal>     Run a goal after consulting, as if typed at the\n"
            + "                        prompt, then stay in the top level (end the goal\n"
            + "                        with halt to exit instead). Can be repeated; the\n"
            + "                        goals run in the order given. With --debug-wait\n"
            + "                        they run after the debugger has armed its\n"
            + "                        breakpoints.\n"
            + "  -t, --toplevel <goal> Run <goal> instead of the interactive prompt, then\n"
            + "                        exit with status 0 if it succeeded, 1 if it failed\n"
            + "                        or 2 if it raised an exception. -t halt exits right\n"
            + "                        after the -g goals.\n"
            + "  -q, --quiet           Start without the banner and the load messages.\n"
            + "                        Also sets the verbose flag to silent, so\n"
            + "                        print_message/2 skips informational messages.\n"
            + "  --save-toplevel <exe> Build an executable with this top level and the\n"
            + "                        .shum bundles and .shmo objects named on the\n"
            + "                        command line. The objects are linked into one\n"
            + "                        bundle, loaded at the position of the first object.\n"
            + "                        Each time <exe> starts, it loads them and runs the\n"
            + "                        -g goals given when building, once each and without\n"
            + "                        output. If one fails, <exe> exits with status 1; if\n"
            + "                        one raises an exception, with 2. A -t goal and -q\n"
            + "                        given when building are saved too.\n"
            + "                        <exe> takes the same options as shumway. Its own\n"
            + "                        files and -g goals come after the saved ones, and\n"
            + "                        its -t replaces the saved one. Building needs the\n"
            + "                        .NET SDK.\n"
            + "  --self-contained      With --save-toplevel: include the .NET runtime in\n"
            + "                        the executable.\n"
            + "  -h, --help            Show this message.\n"
            + "\n"
            + "Environment:\n"
            + "  SHUMWAY_GOAL=<goal>.     Run one goal at startup, then exit (scripted runs,\n"
            + "                           profilers that cannot forward stdin).\n"
            + "  SHUMWAY_IL_PROMOTE=<N>[,<C>]\n"
            + "                           Compile a predicate to Tier-1 IL after N calls\n"
            + "                           (default 32; 0: interpreter only), once it has\n"
            + "                           C calls per byte of its code (default 4).\n"
            + "  SHUMWAY_TIMING=1         Print a startup-vs-goal wall-clock breakdown to\n"
            + "                           stderr.\n"
            + "  SHUMWAY_DEBUG_LCO=on|off Pin last-call optimisation under --debug.\n"
            + "  SHUMWAY_DEBUG_ACTIVATION=attach\n"
            + "                           Lazy full debug: under --debug the runtime\n"
            + "                           machinery (ports, trail-everything, LCO off)\n"
            + "                           stays OFF — near-release speed — until a\n"
            + "                           debugger actually attaches.\n"
            + "  SHUMWAY_DAP_PORT=<N>     Open the --dap endpoint whenever a debug session\n"
            + "                           opens (any deployment shape, incl. linked exes).\n"
            + "  SHUMWAY_DEBUG_DIAG=1     Verbose debug-session diagnostics on stderr.");
    }

    /// <summary>After a solution, asks what to do next. One keypress, no
    /// return — <c>;</c>, space, Tab or <c>n</c> for the next one, <c>a</c> for
    /// all of them, <c>f</c> for the next chunk of five, <c>h</c> for the list;
    /// anything else stops.
    ///
    /// <para>With redirected/piped input the top-level takes only the first
    /// solution and does not consume any input — every <c>.</c>-terminated
    /// line in the script is an independent query (SWI/GProlog <c>-g</c>
    /// batch behaviour). Reading a line here to check for <c>;</c> used to
    /// eat the query that followed a non-deterministic one (e.g. the line
    /// after <c>member(X,[a,b,c]).</c>), silently dropping it. A script that
    /// wants every solution uses <c>findall/3</c> / <c>forall/2</c>.</para>
    /// </summary>
    private static MoreAnswers WantsAnotherSolution()
    {
        if (Console.IsInputRedirected)
            return MoreAnswers.Stop;
        while (true)
        {
            ConsoleKeyInfo k = Console.ReadKey(intercept: true);
            MoreAnswers asked = AnswerPrompt.KeyMeans(k.KeyChar, k.Key == ConsoleKey.Tab);
            if (asked != MoreAnswers.Help) return asked;
            Console.WriteLine();
            Console.WriteLine(AnswerPrompt.Help);
            Console.Write("   ");   // re-open the line the answer sat on
        }
    }
}
