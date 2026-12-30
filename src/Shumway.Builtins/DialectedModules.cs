using System.Collections.Concurrent;
using Shumway.Core;

namespace Shumway.Builtins;

/// <summary>The modules loaded as another system's dialect in this process, by
/// name. A builtin that asks for its caller's dialect
/// (<see cref="IDialectAwareHost"/>) finds the caller by the code that runs, so
/// code of such a module is not compiled into another module's
/// (ADR-040). A name another engine noted only keeps two predicates apart.</summary>
public static class DialectedModules
{
    private static readonly ConcurrentDictionary<string, bool> _names = new();
    private static volatile bool _any;

    /// <summary>Notes that <paramref name="module"/> was loaded as a dialect.</summary>
    public static void Note(string module)
    {
        _names[module] = true;
        _any = true;
    }

    /// <summary>Whether the predicate is of a module noted here;
    /// <paramref name="moduleAtomId"/> names it.</summary>
    public static bool Owns(int functorId, out int moduleAtomId)
    {
        moduleAtomId = -1;
        return _any && ModuleQualify.TryDemangle(functorId, out moduleAtomId, out _)
            && AtomTable.GetById(moduleAtomId)?.Name is { } name && _names.ContainsKey(name);
    }
}
