namespace Shumway.Embedding;

/// <summary>ADR-038: a file while it loads. One that declares its module with
/// <c>module/2</c> can be imported by the files it loads before its clauses
/// are in, as two modules that import each other do.</summary>
internal sealed class LoadingFile
{
    public LoadingFile(string path) => Path = path;

    public string Path { get; }

    /// <summary>The module it declared, and what that exports; null before the
    /// directive, and for a file without one.</summary>
    public string? Module { get; private set; }
    public IReadOnlyCollection<int>? Exports { get; private set; }

    /// <summary>All its clauses are in.</summary>
    public bool Settled { get; set; }

    /// <summary>What other modules imported from it so far.</summary>
    public List<AwaitedImport> Awaited { get; } = new();

    // The set the load goes on adding to, a `:- public` of the module included.
    public void Declare(string module, IReadOnlyCollection<int> exports)
    {
        Module = module;
        Exports = exports;
    }
}

/// <summary>An import of <paramref name="Functor"/> from
/// <paramref name="Source"/>, whose clauses, or those of the module it takes it
/// from, were not all in; <paramref name="Given"/> is the provider it was
/// taken to have.</summary>
internal sealed record AwaitedImport(string Importer, string Source, int Functor, string? Given);
