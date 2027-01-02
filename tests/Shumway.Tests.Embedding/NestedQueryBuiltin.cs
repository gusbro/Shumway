using System.Threading;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;

namespace Shumway.Tests.Embedding;

/// <summary><c>'$in_nested_query'(+GoalText)</c>, for tests: a builtin that
/// runs a query on its own engine while the query that called it waits, as
/// a foreign predicate may. The goal is the text of an atom.</summary>
internal static class NestedQueryBuiltin
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;
        int id = BuiltinsRegistry.Register("$in_nested_query", 1, a =>
        {
            var host = (PrologEngine)a.Host!;
            string goal = AtomTable.GetById(RegisterMarshalling.DerefRegisterCell(a, 0).AsAtomId)!.Name;
            return host.Query(goal + ".").Success;
        });
        BuiltinsRegistry.MarkMayChangeCode(id);
    }
}
