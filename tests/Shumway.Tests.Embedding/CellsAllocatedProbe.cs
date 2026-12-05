using Shumway.Core;
using Shumway.Embedding;

namespace Shumway.Tests.Embedding;

/// <summary><c>cells_allocated/1</c>: the heap cells the activation has
/// allocated so far. One class for every test that measures it: a foreign
/// predicate's name is registered for the process, and another method under
/// the same name is refused.</summary>
public sealed partial class CellsAllocatedProbe
{
    [PrologPredicate("cells_allocated/1")]
    public static long CellsAllocated(Activation engine) => engine.CellsAllocated;
}
