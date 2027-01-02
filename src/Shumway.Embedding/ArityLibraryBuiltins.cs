using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    // library(arity_compat)'s counters: the engine's, as global variables are, and
    // not undone on backtracking. Grown on demand; one never set is 0.
    internal long[] _arityCounters = Array.Empty<long>();
}

// What library(arity_compat) is built on (ADR-040, Arity amendment). The
// predicates a program calls are the library's; these have no other caller.
public static partial class MetaBuiltins
{
    private const int ArityCounterLimit = 1 << 16;

    internal static void RegisterArityLibrary()
    {
        BuiltinsRegistry.Register("$arity_ctr", 3, ArityCounterStep);
        BuiltinsRegistry.Register("$arity_ctr_set", 2, ArityCounterSet);
        BuiltinsRegistry.Register("$arity_chmod", 2, ArityChmod);
        BuiltinsRegistry.Register("$arity_read_line", 2, StreamBuiltins.ArityReadLine);
        BuiltinsRegistry.Register("$assert_at", 2, AssertAt);
        BuiltinsRegistry.Register("$arity_errors", 3, ArityErrors);
        BuiltinsRegistry.Register("$arity_errcode", 2, ArityErrcode);
        BuiltinsRegistry.Register("$arity_statistics", 2, ArityStatistics);
        BuiltinsRegistry.Register("$arity_world_keep", 1, ArityWorldKeep);
        BuiltinsRegistry.Register("$arity_world_take", 1, ArityWorldTake);
        BuiltinsRegistry.Register("$arity_world_drop", 1, ArityWorldDrop);
        // The engine's recorded database, under a name the library's own
        // recorded/3 does not hide.
        BuiltinsRegistry.Register("$arity_recorded", 3, ArityRecorded);
        RegisterArityText();
        RegisterArityMore();
    }

    /// <summary><c>'$assert_at'(+Clause, +Position)</c>: adds Clause to its
    /// dynamic predicate as clause number Position, counted from 1 (ADR-015,
    /// amendment of 2026-12-07). Read as assertz/1 reads its clause.</summary>
    public static bool AssertAt(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        long position = RequireArityInteger(engine, 1);
        Term clauseTerm = MaterializeClauseRegister(engine, 0);
        clauseTerm = SplitAssertQualifiers(clauseTerm, out string? context, out string? headModule);
        ValidateAssertClause(clauseTerm, engine);
        int fid = host.DatabaseFunctorFor(headModule, HeadFunctorIdOfTerm(clauseTerm));
        string bodyContext = context ?? PrologEngine.DefaultModuleName;
        if (bodyContext != (headModule ?? PrologEngine.DefaultModuleName)
            && clauseTerm is CompoundTerm { Functor: ":-", Args: [var h, var b] } rule)
            clauseTerm = new CompoundTerm(":-", new[] { h, host.QualifyBodyIn(b, bodyContext) })
                { Position = rule.Position };
        // Before the database changes, as assertz: a clause whose code cannot
        // be placed must leave nothing behind.
        if (engine.CodeRoom < PrologEngine.AssertCodeHeadroom
            && !host.HasFreeCodeChunk(engine, PrologEngine.AssertCodeHeadroom))
            throw new PrologRuntimeException("resource_error", "code_space");
        host.AssertDynamicClauseAt(engine, fid, Clause.From(clauseTerm), position);
        return true;
    }

    /// <summary><c>'$arity_errors'(+Kind, ?Old, +New)</c>, for fileerrors/2
    /// (Kind <c>file</c>) and syntaxerrors/2 (Kind <c>syntax</c>): unifies Old
    /// with the setting, <c>on</c> or <c>off</c>, then sets it to New. New is
    /// read after Old is unified, so <c>fileerrors(X, X)</c> checks it.</summary>
    public static bool ArityErrors(Activation engine)
    {
        var streams = engine.Streams
            ?? throw new InvalidOperationException("Activation has no stream registry.");
        Cell kind = MaterializeRegisterAsCell(engine, 0);
        bool file = kind.Tag == Tag.Atom && AtomTable.GetById(kind.AsAtomId)?.Name == "file";
        bool off = file ? streams.FileErrorsOff : streams.SyntaxErrorsOff;
        if (!engine.UnifyRegisterWithCell(1, Cell.Atom(AtomTable.Intern(off ? "off" : "on", permanent: true).Id)))
            return false;
        Cell wanted = MaterializeRegisterAsCell(engine, 2);
        if (wanted.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (wanted.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "atom", engine, wanted);
        bool nextOff = AtomTable.GetById(wanted.AsAtomId)?.Name switch
        {
            "on" => false,
            "off" => true,
            _ => throw new PrologRuntimeException("domain_error", "flag_value", engine, wanted),
        };
        if (file) streams.FileErrorsOff = nextOff;
        else streams.SyntaxErrorsOff = nextOff;
        return true;
    }

    /// <summary><c>'$arity_statistics'(+Key, ?Value)</c>, for statistics/2: what
    /// Arity gives for Key, from the running query's areas, in bytes. Any other
    /// key is the engine's statistics/2.</summary>
    public static bool ArityStatistics(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        Cell key = MaterializeRegisterAsCell(engine, 0);
        if (key.Tag != Tag.Atom) return false;
        static Term Int(long value) => new IntTerm(value);
        static Term Struct(string name, params Term[] args) => new CompoundTerm(name, args);
        // The engine keeps no peak: the most an area has used is taken as all it has.
        static Term Size(long top, long capacity) => Struct("size", Int(top * 8), Int(capacity * 8));
        Term? value = AtomTable.GetById(key.AsAtomId)?.Name switch
        {
            "stacks" => Struct("stacks", Int((long)engine.StackCapacity * 8),
                Int((long)engine.HeapCapacity * 8), Int(0)),
            "local" => Size(engine.StackTop, engine.StackCapacity),
            "global" => Size(engine.HeapTop, engine.HeapCapacity),
            "trail" => Size(engine.BindingTrailTop, engine.BindingTrailCapacity),
            // The collector leaves the trail as it is.
            "garbage" => Struct("invoked", Int(host.GcRunsTotal + engine.HeapGcRuns),
                Int(engine.HeapGcRuns > 0 ? engine.HeapGcLastReclaimedCells : host.GcLastReclaimedCells),
                Int(0)),
            "version" => Struct("version", Int(PrologEngine.VersionMajor),
                Int(PrologEngine.VersionMinor), Int(PrologEngine.VersionPatch)),
            "atoms" => Struct("size", Int(AtomTable.TransientCount + AtomTable.PermanentCount)),
            // No database pages, workspaces or cache: each count is 0.
            "database" => Struct("database", Int(0), Int(0), Int(0), new AtomTerm("")),
            "edb" => Struct("s", Int(0), new AtomTerm(""), Int(0), Int(0), Int(0)),
            "cache" => Struct("s", Int(0), Int(0), Int(0), Int(0)),
            _ => null,
        };
        return value is null
            ? Statistics2(engine)
            : engine.UnifyRegisterWithCell(1, Materializer.MaterializeAsCell(engine, value));
    }

    /// <summary><c>'$arity_errcode'(?Old, +New)</c>, for errcode/2: unifies Old
    /// with the code of the most recent file or syntax error, then sets the
    /// code to New.</summary>
    public static bool ArityErrcode(Activation engine)
    {
        var streams = engine.Streams
            ?? throw new InvalidOperationException("Activation has no stream registry.");
        if (!engine.UnifyRegisterWithCell(0, Cell.Int(streams.ErrorCode))) return false;
        streams.ErrorCode = RequireArityInteger(engine, 1);
        return true;
    }

    /// <summary><c>'$arity_world_keep'(+World)</c>: keeps the program's
    /// dynamic database as World's.</summary>
    public static bool ArityWorldKeep(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        host.KeepWorld(ArityWorldName(engine));
        return true;
    }

    /// <summary><c>'$arity_world_take'(+World)</c>: makes the program's dynamic
    /// database the one kept for World, empty when none was.</summary>
    public static bool ArityWorldTake(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        host.TakeWorld(engine, ArityWorldName(engine));
        return true;
    }

    /// <summary><c>'$arity_world_drop'(+World)</c>: forgets what was kept for World.</summary>
    public static bool ArityWorldDrop(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        host.DropWorld(ArityWorldName(engine));
        return true;
    }

    private static string ArityWorldName(Activation engine)
    {
        Cell cell = MaterializeRegisterAsCell(engine, 0);
        if (cell.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "atom", engine, cell);
        return AtomTable.GetById(cell.AsAtomId)?.Name ?? "";
    }

    private static long RequireArityInteger(Activation engine, int register)
    {
        Cell cell = MaterializeRegisterAsCell(engine, register);
        if (cell.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (cell.Tag != Tag.Int)
            throw new PrologRuntimeException("type_error", "integer", engine, cell);
        return cell.AsInt;
    }

    private static int ArityCounterIndex(Activation engine, PrologEngine host)
    {
        long n = RequireArityInteger(engine, 0);
        if (n < 0 || n >= ArityCounterLimit)
            throw new PrologRuntimeException(
                "domain_error", "counter", engine, MaterializeRegisterAsCell(engine, 0));
        if (n >= host._arityCounters.Length)
            Array.Resize(ref host._arityCounters, Math.Max(32, (int)n + 1));
        return (int)n;
    }

    /// <summary><c>'$arity_ctr'(+Counter, +Step, ?Value)</c>: unifies Value
    /// with the counter, then adds Step to it. A Value that does not unify
    /// leaves the counter as it was.</summary>
    public static bool ArityCounterStep(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        int index = ArityCounterIndex(engine, host);
        long step = RequireArityInteger(engine, 1);
        long current = host._arityCounters[index];
        if (!engine.UnifyRegisterWithCell(2, Cell.Int(current))) return false;
        long next = current + step;
        if (next > Cell.MaxInt60 || next < -Cell.MaxInt60)
            throw new PrologRuntimeException("evaluation_error", "int_overflow");
        host._arityCounters[index] = next;
        return true;
    }

    /// <summary><c>'$arity_ctr_set'(+Counter, +Value)</c>.</summary>
    public static bool ArityCounterSet(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        int index = ArityCounterIndex(engine, host);
        host._arityCounters[index] = RequireArityInteger(engine, 1);
        return true;
    }

    /// <summary><c>'$arity_chmod'(+Path, ?Attributes)</c>: reads the
    /// attributes of a file or directory as directory/6 gives them
    /// (1 read-only, 2 hidden, 4 system, 16 directory, 32 archive), or sets
    /// the four a program may set. Fails when Path names nothing.</summary>
    public static bool ArityChmod(Activation engine)
    {
        string path = RequireAtomPath(engine, register: 0, builtin: "chmod/2");
        Cell wanted = MaterializeRegisterAsCell(engine, 1);
        bool asks = wanted.Tag is Tag.Ref or Tag.AttVar;
        string osPath = engine.OsPath(path, asks ? FileUse.Look : FileUse.Change);
        if (!System.IO.File.Exists(osPath) && !System.IO.Directory.Exists(osPath)) return false;

        // .NET's FileAttributes has the same numeric values.
        const int Readable = 1 | 2 | 4 | 16 | 32;
        const int Settable = 1 | 2 | 4 | 32;
        int current = (int)System.IO.File.GetAttributes(osPath);
        if (asks)
            return engine.UnifyRegisterWithCell(1, Cell.Int(current & Readable));

        long asked = RequireArityInteger(engine, 1);
        int next = (current & ~Settable & ~(int)System.IO.FileAttributes.Normal)
                   | ((int)asked & Settable);
        if (next == 0) next = (int)System.IO.FileAttributes.Normal;
        try { System.IO.File.SetAttributes(osPath, (System.IO.FileAttributes)next); }
        catch (UnauthorizedAccessException)
        {
            throw new ShumwayPrologException(IsoError.PermissionError(
                "modify", "file", new Shumway.Compiler.Ast.AtomTerm(path)));
        }
        catch (System.IO.IOException ex)
        {
            throw new ShumwayPrologException(IsoError.SystemError(ex.Message));
        }
        return true;
    }
}
