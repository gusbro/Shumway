using System;

namespace Shumway.Core;

/// <summary>Something outside the activation that keeps heap cells or heap
/// indices while a goal runs (<see cref="Activation.HoldHeap"/>).</summary>
public interface IHeapHolder
{
    /// <summary>Calls <paramref name="markIndex"/> with every heap index held and
    /// <paramref name="markCell"/> with every cell held.</summary>
    void MarkHeap(Action<int> markIndex, Action<Cell> markCell);

    /// <summary>The heap moved: replaces each index and each cell held by what
    /// the functions answer for it.</summary>
    void MoveHeap(Func<int, int> newIndex, Func<Cell, Cell> newCell);
}
