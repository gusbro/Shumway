using System.Collections.Generic;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>
/// Names the unbound variables of one answer: a variable of the query by the
/// name the query gives it, any other by its cell, <c>_G</c> and the address.
/// A query can spell one of its own variables that way, and then the engine's
/// name takes zeros after the <c>_G</c> until it is a different one.
/// </summary>
internal sealed class AnswerVarNames
{
    private readonly Dictionary<int, string> _byCell = new();
    private HashSet<string>? _spelledLikeEngine;

    /// <summary>The names of an answer whose query variables
    /// <paramref name="names"/> live at <paramref name="cells"/>. Several
    /// names for one variable (<c>X = Y</c>) give it the first, with the names
    /// that start with <c>_</c> last, since the answer does not show their
    /// bindings. Null when no variable of the query is unbound and none is
    /// spelled like an engine name.</summary>
    internal static AnswerVarNames? Of(Activation engine, List<string> names, int[] cells)
    {
        AnswerVarNames? result = null;
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                if ((name[0] == '_') != (pass == 1)) continue;
                if (pass == 1 && IsEngineName(name))
                    ((result ??= new())._spelledLikeEngine ??= new()).Add(name);
                int addr = engine.Deref(cells[i]);
                if (engine.GetHeap(addr).Tag is Tag.Ref or Tag.AttVar)
                    (result ??= new())._byCell.TryAdd(addr, name);
            }
        return result;
    }

    /// <summary>Names <paramref name="cell"/> after another variable: a copy
    /// of it reads as the variable it was copied from.</summary>
    internal void Alias(int cell, string name) => _byCell[cell] = name;

    internal string NameOf(int cell)
    {
        if (_byCell.TryGetValue(cell, out string? name)) return name;
        string engineName = "_G" + cell;
        if (_spelledLikeEngine is null) return engineName;
        while (_spelledLikeEngine.Contains(engineName))
            engineName = "_G0" + engineName.Substring(2);
        return engineName;
    }

    private static bool IsEngineName(string name)
    {
        if (name.Length <= 2 || name[1] != 'G') return false;
        for (int i = 2; i < name.Length; i++)
            if (name[i] < '0' || name[i] > '9') return false;
        return true;
    }
}
