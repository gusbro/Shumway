using System.Threading;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;

namespace Shumway.Tests.Embedding;

/// <summary><c>'$in_made_engine'(+GoalText)</c>, for tests: a builtin that
/// makes an engine and runs a query on it while its own query waits. The
/// goal is the text of an atom.</summary>
internal static class MadeEngineBuiltin
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;
        int id = BuiltinsRegistry.Register("$in_made_engine", 1, a =>
        {
            var host = (PrologEngine)a.Host!;
            string goal = AtomTable.GetById(RegisterMarshalling.DerefRegisterCell(a, 0).AsAtomId)!.Name;
            foreach (var _ in host.CreateSubEngine().QueryAll(goal + ".")) return true;
            return false;
        });
        BuiltinsRegistry.MarkMayChangeCode(id);
    }
}
