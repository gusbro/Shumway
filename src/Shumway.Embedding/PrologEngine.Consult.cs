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
        => HostChange(() => Consults.ConsultFile(_directory.Resolve(path)));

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
        => HostChange(() => Consults.ReconsultFile(_directory.Resolve(path)));

    internal void ReconsultFileLive(string path, Shumway.Core.Activation liveEngine, string? intoModule = null)
        => Consults.ReconsultFileLive(_directory.Resolve(path), liveEngine, intoModule);

    /// <summary>Runs <paramref name="load"/> with the consult it starts going
    /// into the database (Arity's consult/1 and reconsult/1).</summary>
    internal void LoadIntoDatabase(Action load) => Consults.LoadIntoDatabase(load);

    /// <summary>Consults Prolog source text into this engine.</summary>
    public void ConsultString(string source) => HostChange(() => Consults.ConsultString(source));

    /// <summary>Classical reconsult of source text: abolishes the predicates it
    /// defines, then consults it — so loading the same text twice defines it
    /// once. What an editor's "load this buffer" means.</summary>
    public void ReconsultString(string source) => HostChange(() => Consults.ReconsultString(source));

    internal void ConsultStringInner(string source, bool recordInHistory,
        string? moduleNameFallback = null, bool librarySource = false)
        => HostChange(() => Consults.ConsultStringInner(source, recordInHistory, moduleNameFallback,
            librarySource: librarySource));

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
