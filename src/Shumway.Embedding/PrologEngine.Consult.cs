using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    /// <summary>The consult pipeline (extracted component) — see
    /// <see cref="ConsultPipeline"/>. Lazy so construction needs no ctor
    /// edit; the engine forwards the surface below.</summary>
    private ConsultPipeline? _consult;
    private ConsultPipeline Consults => _consult ??= new ConsultPipeline(this);

    /// <summary>Consults a file by path — <c>.shum</c> loads a bundle,
    /// anything else consults source.</summary>
    public void ConsultFile(string path)
        => HostChange(() => LoadFromHost(() => Consults.ConsultFile(_directory.Resolve(path))));

    /// <summary>A loaded bundle's <c>:- initialization/1</c> goal, run in its
    /// module as a consult runs one.</summary>
    internal void RunInitializationGoal(Term goal, string moduleName)
        => Consults.RunInitializationGoal(goal, moduleName);

    /// <summary>Consults a file that has no module directive as the module
    /// <paramref name="moduleName"/> (the toolchain's consult compile).</summary>
    internal void ConsultFileAsModule(string path, string moduleName)
        => HostChange(() => Consults.ConsultFileAsModule(_directory.Resolve(path), moduleName));

    internal void ConsultFileLive(string path, Shumway.Core.Activation liveEngine, string? intoModule = null)
        => Consults.ConsultFileLive(_directory.Resolve(path), liveEngine, intoModule);

    /// <summary>Classical reconsult: abolishes the predicates the file
    /// defines, then consults it.</summary>
    public void ReconsultFile(string path)
        => HostChange(() => LoadFromHost(() => Consults.ReconsultFile(_directory.Resolve(path))));

    internal void ReconsultFileLive(string path, Shumway.Core.Activation liveEngine, string? intoModule = null)
        => Consults.ReconsultFileLive(_directory.Resolve(path), liveEngine, intoModule);

    /// <summary>Runs <paramref name="load"/> with the consult it starts going
    /// into the database (Arity's consult/1 and reconsult/1).</summary>
    internal void LoadIntoDatabase(Action load) => Consults.LoadIntoDatabase(load);

    /// <summary>Consults Prolog source text into this engine.</summary>
    public void ConsultString(string source)
        => HostChange(() => LoadFromHost(() => Consults.ConsultString(source)));

    /// <summary>Classical reconsult of source text: abolishes the predicates it
    /// defines, then consults it — so loading the same text twice defines it
    /// once. What an editor's "load this buffer" means.</summary>
    public void ReconsultString(string source)
        => HostChange(() => LoadFromHost(() => Consults.ReconsultString(source)));

    // ADR-015, clause selection amendment: a load the host asks for once the
    // program is linked runs as a goal on the host's buffer. It links what it
    // changes there, as consult/1 does, and the next setup adopts it.
    private Action? _hostLoad;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _hostLoadError;

    /// <summary>Loads the host asked for that ran as a goal. For tests.</summary>
    internal long HostLoadsAsGoals;

    /// <summary>Off, a load the host asks for marks the program stale and the
    /// next setup lays it out, as it does before the program is linked. For
    /// the tests of that layout.</summary>
    internal bool HostLoadsRunAsGoals = true;

    internal const string HostLoadGoal = "$host_load";

    // The engine never sees what the load threw: it would name the builtin in
    // the error's context, and the host gets the exception as the load made it.
    private sealed class HostLoadFailed : Exception, Shumway.Core.IRunExit { }

    private void LoadFromHost(Action load)
    {
        if (!HostLoadRunsAsGoal())
        {
            load();
            return;
        }
        _hostLoad = load;
        _hostLoadError = null;
        HostLoadsAsGoals++;
        try
        {
            foreach (var _ in QueryAll(new AtomTerm(HostLoadGoal))) break;
        }
        catch (HostLoadFailed) { }
        finally { _hostLoad = null; }
        if (_hostLoadError is not { } error) return;
        _hostLoadError = null;
        // A goal of the file that halts leaves its code, as a query does.
        if (error.SourceException is Shumway.Core.PrologHaltException halt) LastHaltExitCode = halt.ExitCode;
        error.Throw();
    }

    // No load in progress, no activation on the buffer, no debug session, and
    // a program linked and not stale: before the first query, and after a
    // change that lays the program out, the load only marks it. A load inside
    // a load is the outer one's: it has not been compared with a cold engine
    // as a goal of its own.
    private bool HostLoadRunsAsGoal()
        => HostLoadsRunAsGoals && _liveConsultEngine is null && _consultDepth == 0
           && _persistentProgram is not null && _staticLink is not null && _dynamicLink is not null
           && _programProduct is not null && _persistentAddressesCache is not null
           && _persistentAddressBaseCache is not null && _persistentPredsByAddressCache is not null
           && !DynamicSnapshotsBlocked && DynChains.Attached == 0;

    /// <summary><c>'$host_load'</c>: runs the load the host is waiting for, in
    /// <paramref name="engine"/>. Fails when there is none.</summary>
    internal bool RunHostLoad(Shumway.Core.Activation engine)
    {
        if (_hostLoad is not { } load) return false;
        _hostLoad = null;
        var prev = _liveConsultEngine;
        _liveConsultEngine = engine;
        try { load(); }
        catch (Exception ex)
        {
            _hostLoadError = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            throw new HostLoadFailed();
        }
        finally { _liveConsultEngine = prev; }
        return true;
    }

    internal void ConsultStringInner(string source, bool recordInHistory,
        string? moduleNameFallback = null, bool librarySource = false)
        => HostChange(() => Consults.ConsultStringInner(source, recordInHistory, moduleNameFallback,
            librarySource: librarySource));

    internal string ResolveSourcePath(string path, bool arity = false) => Consults.ResolveSourcePath(path, arity);

    internal void LoadAgain(SavedSource source) => HostChange(() => Consults.LoadAgain(source));

    internal void MarkModuleNonDebuggable(string moduleName)
        => Consults.MarkModuleNonDebuggable(moduleName);

    internal static List<Clause> TransformTabledPredicates(
        List<Clause> clauses, HashSet<int> tabled, HashSet<int> publics)
        => ConsultPipeline.TransformTabledPredicates(clauses, tabled, publics);

    internal static int HeadFunctorIdOf(Clause clause)
        => ConsultPipeline.HeadFunctorIdOf(clause);

    internal static bool TryReadClauseHead(Clause clause, out (string Name, int Arity) spec)
        => ConsultPipeline.TryReadClauseHead(clause, out spec);
}
