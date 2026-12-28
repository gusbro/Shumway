namespace Shumway.Core;

/// <summary>What each module imports, for a goal resolved while a query runs
/// (ADR-038): (module, bare functor) to the functor of the provider's
/// predicate. A module that sees what <c>user</c> imports is asked its own
/// imports and then <c>user</c>'s. Those are not written out for it: a program
/// of plain files has as many such modules as files, and <c>user</c> an import
/// for each public predicate.</summary>
public sealed class RuntimeImports
{
    private readonly Dictionary<long, int> _own = new();
    private readonly HashSet<int> _seeUser = new();
    private readonly int _userModule;

    public RuntimeImports(int userModuleAtomId) => _userModule = userModuleAtomId;

    private static long Key(int moduleAtomId, int functorId) => ((long)moduleAtomId << 32) | (uint)functorId;

    /// <summary>How many imports the table holds.</summary>
    public int Count => _own.Count;

    public bool TryGet(int moduleAtomId, int functorId, out int importedFunctorId)
        => _own.TryGetValue(Key(moduleAtomId, functorId), out importedFunctorId)
           || (_seeUser.Contains(moduleAtomId)
               && _own.TryGetValue(Key(_userModule, functorId), out importedFunctorId));

    public void Set(int moduleAtomId, int functorId, int importedFunctorId)
        => _own[Key(moduleAtomId, functorId)] = importedFunctorId;

    public void Remove(int moduleAtomId, int functorId) => _own.Remove(Key(moduleAtomId, functorId));

    /// <summary>Whether the module is asked <c>user</c>'s imports after its own.</summary>
    public void SetSeesUser(int moduleAtomId, bool sees)
    {
        if (sees) _seeUser.Add(moduleAtomId);
        else _seeUser.Remove(moduleAtomId);
    }
}
