namespace Shumway.Core;

/// <summary>
/// One <c>catch/3</c> scope on the engine's catch-frame stack. While
/// <see cref="Active"/> the frame can intercept a thrown ball whose term
/// unifies with <see cref="Catcher"/>; the snapshot fields capture the
/// machine state to roll back to, so a caught throw undoes everything the
/// guarded goal did before the recovery goal runs.
///
/// <para>The frame is pushed by <c>'$catch_begin'</c> and deactivated by
/// <c>'$catch_end'</c>. Both operations are recorded on the extra trail
/// (<see cref="TrailType.CatchFrame"/>), so backtracking past a catch/3 —
/// or back into its guarded goal — restores the frame stack exactly.</para>
/// </summary>
public struct CatchFrame
{
    /// <summary>Heap index of the catcher term. The slot is allocated
    /// before the snapshot is taken, so it survives the heap truncation a
    /// caught throw performs.</summary>
    public int CatcherHeapIdx;

    /// <summary>Heap index of the recovery goal — a
    /// <c>'$shum_catchrec_N'(Vars...)</c> helper call — executed in place of the
    /// rest of the catch on a catcher match.</summary>
    public int RecoveryHeapIdx;

    /// <summary>False once <c>'$catch_end'</c> has run: control has left
    /// the guarded goal, so a later throw must not be caught here.
    /// Backtracking into the guarded goal re-activates the frame.</summary>
    public bool Active;

    // ----- Machine snapshot taken at '$catch_begin' -----
    public int SnapB;
    public int SnapE;
    public int SnapHeapTop;
    public int SnapHb;
    public int SnapBindingTrailTop;
    public int SnapExtraTrailTop;
    /// <summary>ADR-033 — the guard-continuation stack top: a throw unwinding
    /// out of a fail-direct shared-copy call leaves stale continuation
    /// entries; the catch restore truncates them.</summary>
    public int SnapGuardContTop;

    /// <summary>The pending attribute-wakeup queue depth at frame creation: a
    /// throw mid-propagation leaves queued wakeups whose heap indices point
    /// into the region the catch restore truncates — flushing them later read
    /// garbage cells (clpz's with_local_attributes crashed on a phantom
    /// functor id). The restore truncates the queue back to this depth.</summary>
    public int SnapPendingWakeups;

    /// <summary>How many findall/bagof/setof calls were collecting at frame creation:
    /// a call the throw leaves never collects, and its solutions are dropped with
    /// it.</summary>
    public int SnapAllSolutions;

    // ----- Recovery continuation: where the enclosing clause resumes -----
    public int RecoveryE;
    public int RecoveryCp;

    /// <summary>Where on the extra trail this frame's push record is, and its
    /// deactivate record (-1 while active). A frame nothing can come back to
    /// is given back by neutering exactly these two; the cut's compaction
    /// keeps them current when it moves the records.</summary>
    public int PushRecord;
    public int DeactivateRecord;

    /// <summary>The highest active frame below this one when it was pushed,
    /// -1 for none: the highest active frame again once this one closes or
    /// goes. A frame is only ever closed while it is the highest active one,
    /// and the frames below it do not change while it is active.</summary>
    public int ActiveBelow;
}
