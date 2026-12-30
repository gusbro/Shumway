using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public static partial class MetaBuiltins
{
    // ============================================================================
    // Arity-Prolog file-system operations.
    // Thin wrappers over System.IO. ISO error shapes for instantiation /
    // existence / permission failures so catch/3 can match them.
    // ============================================================================

    // What the platform raises when a file cannot be used, as an ISO error of
    // the path the program gave.
    private static bool IsFileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private static ShumwayPrologException FileError(Exception ex, string action, string type, string path)
        => new(ex switch
        {
            FileNotFoundException or DirectoryNotFoundException =>
                IsoError.ExistenceError(type, new AtomTerm(path)),
            UnauthorizedAccessException => IsoError.PermissionError(action, type, new AtomTerm(path)),
            _ => IsoError.SystemError(ex.Message),
        });

    public static bool Mkdir1(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "mkdir/1");
        try { System.IO.Directory.CreateDirectory(engine.OsPath(path, FileUse.Change)); }
        catch (UnauthorizedAccessException)
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.AccessDeniedCode, "mkdir/1", path) == true) return false;
            throw new ShumwayPrologException(
                IsoError.PermissionError("create", "directory", new AtomTerm(path)));
        }
        catch (IOException ex)
        {
            // A file of that name: what the system answers is access denied.
            if (engine.Streams?.FileErrorFails(StreamRegistry.AccessDeniedCode, "mkdir/1", path) == true) return false;
            throw new ShumwayPrologException(
                IsoError.SystemError(ex.Message));
        }
        return true;
    }

    public static bool Rmdir1(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "rmdir/1");
        if (!System.IO.Directory.Exists(engine.OsPath(path, FileUse.Change)))
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.PathNotFoundCode, "rmdir/1", path) == true) return false;
            throw new ShumwayPrologException(
                IsoError.ExistenceError("directory", new AtomTerm(path)));
        }
        try { System.IO.Directory.Delete(engine.OsPath(path, FileUse.Change), recursive: false); }
        catch (IOException)
        {
            // Non-empty directory or in use.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.AccessDeniedCode, "rmdir/1", path) == true) return false;
            throw new ShumwayPrologException(
                IsoError.PermissionError("delete", "directory", new AtomTerm(path)));
        }
        return true;
    }

    public static bool Delete1(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "delete/1");
        if (!System.IO.File.Exists(engine.OsPath(path, FileUse.Change)))
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.MissingFileCode(engine.OsPath(path, FileUse.Change)), "delete/1", path) == true)
                return false;
            throw new ShumwayPrologException(
                IsoError.ExistenceError("source_sink", new AtomTerm(path)));
        }
        try { System.IO.File.Delete(engine.OsPath(path, FileUse.Change)); }
        catch (UnauthorizedAccessException)
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.AccessDeniedCode, "delete/1", path) == true) return false;
            throw new ShumwayPrologException(
                IsoError.PermissionError("delete", "source_sink", new AtomTerm(path)));
        }
        catch (IOException ex)
        {
            throw new ShumwayPrologException(
                IsoError.SystemError(ex.Message));
        }
        return true;
    }

    public static bool Rename2(Activation engine)
    {
        string from = RequireAtomPath(engine, register: 0, builtin: "rename/2");
        string to = RequireAtomPath(engine, register: 1, builtin: "rename/2");
        if (!System.IO.File.Exists(engine.OsPath(from, FileUse.Change)))
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.MissingFileCode(engine.OsPath(from, FileUse.Change)), "rename/2", from) == true)
                return false;
            throw new ShumwayPrologException(
                IsoError.ExistenceError("source_sink", new AtomTerm(from)));
        }
        if (System.IO.File.Exists(engine.OsPath(to, FileUse.Change)))
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.AccessDeniedCode, "rename/2", to) == true) return false;
            throw new ShumwayPrologException(
                IsoError.PermissionError("create", "source_sink", new AtomTerm(to)));
        }
        try { System.IO.File.Move(engine.OsPath(from, FileUse.Change), engine.OsPath(to, FileUse.Change)); }
        catch (UnauthorizedAccessException)
        {
            if (engine.Streams?.FileErrorFails(StreamRegistry.AccessDeniedCode, "rename/2", from) == true) return false;
            throw new ShumwayPrologException(
                IsoError.PermissionError("modify", "source_sink", new AtomTerm(from)));
        }
        catch (IOException ex)
        {
            throw new ShumwayPrologException(
                IsoError.SystemError(ex.Message));
        }
        return true;
    }

    public static bool ExistsFile1(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "exists_file/1");
        return PrologPath.IsUsable(path) && System.IO.File.Exists(engine.OsPath(path, FileUse.Look));
    }

    /// <summary>GProlog-compatible <c>file_permission(+File, +Permission)</c>:
    /// succeeds iff File (a file or directory) grants Permission: one of
    /// <c>read</c> / <c>write</c> / <c>execute</c> / <c>search</c>. Windows
    /// has no execute bit, so <c>execute</c> follows the platform convention
    /// (executable extension); <c>search</c> means a traversable directory.
    /// A nonexistent path fails (GProlog behaviour) — the errors are for
    /// uninstantiated / mistyped arguments only.</summary>
    public static bool FilePermission2(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "file_permission/2");
        string perm = RequireAtomPath(engine, register: 1, builtin: "file_permission/2");
        bool usable = PrologPath.IsUsable(path);
        bool isFile = usable && System.IO.File.Exists(engine.OsPath(path, FileUse.Look));
        bool isDir = usable && System.IO.Directory.Exists(engine.OsPath(path, FileUse.Look));
        switch (perm)
        {
            case "read":
                return isFile || isDir;
            case "write":
                if (isDir) return true;
                if (!isFile) return false;
                return (System.IO.File.GetAttributes(engine.OsPath(path, FileUse.Look))
                        & System.IO.FileAttributes.ReadOnly) == 0;
            case "execute":
                if (!isFile) return false;
                if (OperatingSystem.IsWindows())
                {
                    string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
                    return ext is ".exe" or ".bat" or ".cmd" or ".com";
                }
#if NETFRAMEWORK
                // Unreachable: IsWindows() above is constant true on a runtime
                // that only exists on Windows. Kept as a real return so the
                // compiler sees every path produce a value.
                return false;
#else
                return (System.IO.File.GetUnixFileMode(engine.OsPath(path, FileUse.Look))
                        & (System.IO.UnixFileMode.UserExecute
                           | System.IO.UnixFileMode.GroupExecute
                           | System.IO.UnixFileMode.OtherExecute)) != 0;
#endif
            case "search":
                return isDir;
            default:
                throw new ShumwayPrologException(IsoError.DomainError(
                    "os_file_permission", new AtomTerm(perm), engine));
        }
    }

    /// <summary><c>copy_file(+From, +To)</c> — byte copy, overwriting To.
    /// existence_error(source_sink, From) when From is missing.</summary>
    public static bool CopyFile2(Activation engine)
    {
        string from = RequireAtomPath(engine, register: 0, builtin: "copy_file/2");
        string to = RequireAtomPath(engine, register: 1, builtin: "copy_file/2");
        if (!System.IO.File.Exists(engine.OsPath(from, FileUse.Read)))
            throw new ShumwayPrologException(IsoError.ExistenceError(
                "source_sink", new AtomTerm(from), engine));
        try
        {
            System.IO.File.Copy(engine.OsPath(from, FileUse.Read), engine.OsPath(to, FileUse.Write), overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ShumwayPrologException(
                IsoError.PermissionError("modify", "source_sink", new AtomTerm(to)));
        }
        catch (IOException ex)
        {
            throw new ShumwayPrologException(IsoError.SystemError(ex.Message));
        }
        return true;
    }

    // SWI-compatible getenv/2: unify Value with
    // the environment variable's contents, or FAIL (not error) when unset —
    // callers rely on the failure branch for defaults:
    // `(getenv('X', V) ; V = default)`.
    public static bool GetEnv2(Activation engine)
    {
        string name = RequireAtomPath(engine, register: 0, builtin: "getenv/2");
        engine.CheckAccess(static access => access.Environment, "environment");
        string? value = Environment.GetEnvironmentVariable(name);
        if (value is null) return false;
        Cell c = Materializer.MaterializeAsCell(engine, new AtomTerm(value));
        return engine.UnifyRegisterWithCell(1, c);
    }

    public static bool ExistsDirectory1(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "exists_directory/1");
        return PrologPath.IsUsable(path) && System.IO.Directory.Exists(engine.OsPath(path, FileUse.Look));
    }

    // ============================================================================
    // process / file-metadata primitives (Logtalk os backend).
    // ============================================================================

    /// <summary>Runs <paramref name="command"/> through the platform shell
    /// and returns its exit code. Blocking; stdout/stderr inherit the
    /// process streams (matching SWI / GNU shell/1-2 behaviour).</summary>
    internal static System.Diagnostics.ProcessStartInfo ShellStartInfo(string command, bool windows)
    {
#if !NETFRAMEWORK
        if (!windows)
        {
            // Its own argument: an Arguments string goes through .NET's Windows-style parsing,
            // where a backslash before a quote escapes it, and the command falls apart.
            var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            return psi;
        }
#endif
        return new System.Diagnostics.ProcessStartInfo("cmd.exe", "/C " + command);
    }

    private static int RunShell(Activation engine, string command)
    {
        // As library(process) says it: Process.Start throws a .NET exception
        // there, which no catch/3 takes.
        if (!Shumway.Core.RuntimeCaps.SupportsNetworkAndProcesses)
            throw new Shumway.Core.PrologRuntimeException(
                "system_error", NoNetworkOrProcesses);
        engine.CheckAccess(static access => access.Processes, "process");
        // Diagnostic dry-run: record every command instead of executing it.
        // A destructive command with a mis-resolved path (an `rmdir /S /Q`
        // aimed at the wrong directory) can only be examined safely this way.
        if (Environment.GetEnvironmentVariable("SHUMWAY_SHELL_TRACE")
            is { Length: > 0 } tracePath)
        {
            System.IO.File.AppendAllText(tracePath, command + "\n");
            return 0;
        }
        // Code written for SWI's shell/1 — which does not wrap in cmd —
        // prepends its own "cmd.exe /C " (Logtalk's library(os) does). Adding
        // our wrapper on top hands the operators (&&, &) to the outer cmd, so
        // in `cd X && <destructive-op>` the cd runs in a throwaway inner cmd
        // and the destructive op runs in the process cwd — observed deleting a
        // whole test tree. Strip the caller's wrapper so exactly one cmd
        // parses the command, which is every caller's intent.
        if (OperatingSystem.IsWindows())
        {
            string trimmed = command.TrimStart();
            if (trimmed.StartsWith("cmd.exe /c ", StringComparison.OrdinalIgnoreCase))
                command = trimmed.Substring("cmd.exe /c ".Length);
            else if (trimmed.StartsWith("cmd /c ", StringComparison.OrdinalIgnoreCase))
                command = trimmed.Substring("cmd /c ".Length);
        }
        System.Diagnostics.ProcessStartInfo psi = ShellStartInfo(command, OperatingSystem.IsWindows());
        psi.UseShellExecute = false;
        // ADR-071: the child starts in the engine's directory. It is an
        // argument of the call that creates the child, so the process
        // directory is not touched.
        if (engine.EngineDirectory is { IsPerEngine: true } own)
            psi.WorkingDirectory = own.Current;
        try
        {
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
                throw new ShumwayPrologException(IsoError.SystemError(
                    "shell: failed to start the platform shell."));
            proc.WaitForExit();
            return proc.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ShumwayPrologException(IsoError.SystemError(
                $"shell: {ex.Message}"));
        }
    }

    public static bool Shell1(Activation engine)
    {
        string command = RequireAtomPath(engine, register: 0, builtin: "shell/1");
        return RunShell(engine, command) == 0;
    }

    public static bool Shell2(Activation engine)
    {
        string command = RequireAtomPath(engine, register: 0, builtin: "shell/2");
        int status = RunShell(engine, command);
        return engine.UnifyRegisterWithCell(1, Cell.Int(status));
    }

    public static bool Pid1(Activation engine)
        => engine.UnifyRegisterWithCell(
            0, Cell.Int(Environment.ProcessId));

    /// <summary><c>'$choice_level'(-Level)</c> — unifies Level with the
    /// engine's current choice-point pointer B (a stack offset; larger =
    /// more recent). Sampling it before and after a goal detects whether
    /// the goal left a choice point (the determinism test backing the
    /// prelude's <c>call_det/2</c>, used by lgtunit's <c>deterministic/1,2</c>).
    /// Internal — not an ISO/public builtin.</summary>
    public static bool ChoiceLevel1(Activation engine)
        => engine.UnifyRegisterWithCell(0, Cell.Int(engine.B));

    public static bool Sleep1(Activation engine)
    {
        Cell c = MaterializeRegisterAsCell(engine, 0);
        double seconds = c.Tag switch
        {
            Tag.Int => c.AsInt,
            Tag.Float => Cell.DecodeFloat(c, engine.GetHeap(c.FloatPairedIndex)),
            Tag.Ref or Tag.AttVar => throw new ShumwayPrologException(IsoError.InstantiationError()),
            Tag.BigInt or Tag.Rational => Shumway.Builtins.ArithmeticEvaluator.Evaluate(engine, c).AsDouble(),
            _ => throw new Shumway.Core.PrologRuntimeException("type_error", "number", engine, c),
        };
        if (seconds <= 0) return true;
        // Sleeping is not work: a host's clock of the engine's CPU time stops.
        bool working = engine.Host is PrologEngine { WorkClock: { } clock } && clock.Stop();
        try
        {
            // The platform's sleep takes 24 days at most.
            const double longest = 86_400;
            for (; seconds > longest; seconds -= longest)
                System.Threading.Thread.Sleep(TimeSpan.FromSeconds(longest));
            System.Threading.Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }
        finally { if (working) ((PrologEngine)engine.Host!).WorkClock!.Start(); }
        return true;
    }

    public static bool FileSize2(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "file_size/2");
        // The Windows null device is not a file to .NET (FileInfo says it
        // doesn't exist) but portable code sizes it — always 0.
        if (Shumway.Core.PrologPath.IsNullDevice(path))
            return engine.UnifyRegisterWithCell(1, Cell.Int(0));
        var info = new System.IO.FileInfo(engine.OsPath(path, FileUse.Look));
        if (!info.Exists)
            throw new ShumwayPrologException(
                IsoError.ExistenceError("source_sink", new AtomTerm(path)));
        return engine.UnifyRegisterWithCell(1, Cell.Int(info.Length));
    }

    public static bool FileModificationTime2(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "file_modification_time/2");
        var info = new System.IO.FileInfo(engine.OsPath(path, FileUse.Look));
        if (!info.Exists)
            throw new ShumwayPrologException(
                IsoError.ExistenceError("source_sink", new AtomTerm(path)));
        long epoch = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
        return engine.UnifyRegisterWithCell(1, Cell.Int(epoch));
    }

    public static bool DirectoryFiles2(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "directory_files/2");
        if (!System.IO.Directory.Exists(engine.OsPath(path, FileUse.Look)))
            throw new ShumwayPrologException(
                IsoError.ExistenceError("directory", new AtomTerm(path)));
        Term list = new AtomTerm("[]");
        string[] entries;
        try { entries = System.IO.Directory.GetFileSystemEntries(engine.OsPath(path, FileUse.Look)); }
        catch (Exception ex) when (IsFileFailure(ex)) { throw FileError(ex, "access", "directory", path); }
        // Reverse source order so the cons chain lists them in order;
        // prepend '..' and '.' last so they head the list (SWI shape).
        for (int i = entries.Length - 1; i >= 0; i--)
            list = new CompoundTerm(".", new[]
                { (Term)new AtomTerm(System.IO.Path.GetFileName(entries[i])), list });
        list = new CompoundTerm(".", new[] { (Term)new AtomTerm(".."), list });
        list = new CompoundTerm(".", new[] { (Term)new AtomTerm("."), list });
        Cell cell = Materializer.MaterializeAsCell(engine, list);
        return engine.UnifyRegisterWithCell(1, cell);
    }

    // ============================================================================
    // pseudo-random generation.
    // ============================================================================

    public static bool Randomize1(Activation engine)
    {
        PrologEngine host = RequireHost(engine, "randomize/1");
        Cell c = MaterializeRegisterAsCell(engine, 0);
        if (c.Tag == Tag.Ref || c.Tag == Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (c.Tag != Tag.Int)
            throw new ShumwayPrologException(
                IsoError.TypeError("integer", new IntTerm(0)));
        host.Randomize((int)c.AsInt);
        return true;
    }

    /// <summary><c>get_seed(-Seed)</c>.
    /// The engine's <see cref="System.Random"/> doesn't expose its internal
    /// state, so we use the standard reseed trick: draw a fresh seed value,
    /// reseed the generator with it, and return it — a later
    /// <c>set_seed(Seed)</c> then reproduces exactly the sequence that
    /// follows this call.</summary>
    public static bool GetSeed1(Activation engine)
    {
        PrologEngine host = RequireHost(engine, "get_seed/1");
        int seed = host.Random.Next();
        host.Randomize(seed);
        return engine.UnifyRegisterWithCell(0, Cell.Int(seed));
    }

    /// <summary><c>set_seed(+Seed)</c> — reseeds the engine's random
    /// generator; alias of <c>randomize/1</c> under the name Logtalk's
    /// backend_random object expects.</summary>
    public static bool SetSeed1(Activation engine)
    {
        PrologEngine host = RequireHost(engine, "set_seed/1");
        Cell c = MaterializeRegisterAsCell(engine, 0);
        if (c.Tag == Tag.Ref || c.Tag == Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (c.Tag != Tag.Int)
            throw new ShumwayPrologException(
                IsoError.TypeError("integer", new IntTerm(0)));
        host.Randomize((int)c.AsInt);
        return true;
    }

    public static bool Random1(Activation engine)
    {
        PrologEngine host = RequireHost(engine, "random/1");
        double v = host.Random.NextDouble();
        Cell c = Materializer.MaterializeAsCell(engine, new FloatTerm(v));
        return engine.UnifyRegisterWithCell(0, c);
    }

    public static bool RandomBetween3(Activation engine)
    {
        PrologEngine host = RequireHost(engine, "random_between/3");
        Cell loCell = MaterializeRegisterAsCell(engine, 0);
        Cell hiCell = MaterializeRegisterAsCell(engine, 1);
        if (loCell.Tag == Tag.Ref || loCell.Tag == Tag.AttVar
            || hiCell.Tag == Tag.Ref || hiCell.Tag == Tag.AttVar)
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (loCell.Tag != Tag.Int || hiCell.Tag != Tag.Int)
            throw new ShumwayPrologException(
                IsoError.TypeError("integer", new IntTerm(0)));
        long lo = loCell.AsInt;
        long hi = hiCell.AsInt;
        if (lo > hi) return false;
        // System.Random.Next(int, int) is [min, max) — extend by one
        // to get SWI's [lo, hi] inclusive semantics. Long range guarded
        // against int overflow via NextInt64 when available.
        long v = lo + (long)(host.Random.NextDouble() * (hi - lo + 1));
        if (v > hi) v = hi;  // floating-point edge case
        return engine.UnifyRegisterWithCell(2, Cell.Int(v));
    }


    /// <summary><c>prolog_to_os_filename(?PrologPath, ?OsPath)</c> — ADR-044.
    /// Converts between the canonical <c>/</c>-separated form Shumway hands
    /// out and the host's native form, for handing a path to something that
    /// insists on the latter (a .bat file, a native library). SWI's name and
    /// semantics; the identity on Unix. Either argument may be the bound
    /// one.</summary>
    public static bool PrologToOsFilename2(Activation engine)
    {
        Cell a = MaterializeRegisterAsCell(engine, 0);
        if (a.Tag != Tag.Ref && a.Tag != Tag.AttVar)
        {
            string prologPath = RequireAtomPath(
                engine, register: 0, builtin: "prolog_to_os_filename/2");
            int id = AtomTable.Intern(
                Shumway.Core.PrologPath.ToOs(prologPath), permanent: false).Id;
            return engine.UnifyRegisterWithCell(1, Cell.Atom(id));
        }
        string osPath = RequireAtomPath(
            engine, register: 1, builtin: "prolog_to_os_filename/2");
        int cid = AtomTable.Intern(
            Shumway.Core.PrologPath.ToCanonical(osPath), permanent: false).Id;
        return engine.UnifyRegisterWithCell(0, Cell.Atom(cid));
    }
}
