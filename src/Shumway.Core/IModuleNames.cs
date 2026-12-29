namespace Shumway.Core;

/// <summary>What an engine's host knows of the modules it has loaded, for an
/// error to say whose predicate it is about.</summary>
public interface IModuleNames
{
    /// <summary>The module <paramref name="functorId"/> is a predicate of:
    /// <c>user</c> for a global one and for one private to a file without
    /// <c>:- module/2</c>, null for one of the system's.
    /// <paramref name="bareFunctorId"/> is its functor without the module;
    /// <paramref name="loaded"/> is false when there is no such module.</summary>
    string? ModuleOfPredicate(int functorId, out int bareFunctorId, out bool loaded);
}
