using System.Collections.Generic;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>Whether a tabling fixpoint runs in an engine now. The driver, in the
/// prelude, keeps the tables and its modes in the dynamic store, where nothing
/// is undone when the fixpoint is left by an exception or with its query. What
/// is undone is the depth here, trailed as <c>b_setval/2</c> trails its value:
/// a depth below the one last entered is a fixpoint that was left.</summary>
internal sealed class TablingRun : IExternalTrailTarget
{
    private const int FixpointKey = 0;
    private const int BaseKey = 1;

    private Activation? _owner;
    private int _entered;
    private int _alive;
    private int _bases;
    private readonly List<string> _open = new();
    private readonly HashSet<string> _lost = new();
    private bool _abandoned;

    /// <summary>Not undone by backtracking; discarding the tables clears it.</summary>
    public bool Running { get; set; }

    public void Enter(Activation engine)
    {
        // A query inside the fixpoint's own is a consumer of its tables.
        if (_owner is not null && !ReferenceEquals(_owner, engine)) return;
        if (_owner is null) _entered = 0;
        _owner = engine;
        SetAlive(engine, ++_entered);
    }

    public void Leave(Activation engine)
    {
        if (!ReferenceEquals(_owner, engine)) return;
        SetAlive(engine, --_entered);
        if (_entered == 0) _owner = null;
    }

    private void SetAlive(Activation engine, int depth)
    {
        engine.TrailExternal(this, FixpointKey, Cell.Int(_alive), true);
        _alive = depth;
    }

    public bool IsAbandoned(Activation engine, out int depth)
    {
        depth = _owner is null ? 0 : _alive;
        return _abandoned || (ReferenceEquals(_owner, engine) && _alive < _entered);
    }

    public void Reset()
    {
        _abandoned = false;
        _entered = _owner is null ? 0 : _alive;
        if (_entered == 0) _owner = null;
    }

    /// <summary>The query that ran in <paramref name="engine"/> is over: a
    /// fixpoint it was in ends without backtracking.</summary>
    public void ActivationEnded(Activation engine)
    {
        if (!ReferenceEquals(_owner, engine)) return;
        _owner = null;
        _entered = _alive = _bases = 0;
        _abandoned = true;
    }

    public void EnterBase(Activation engine, string key)
    {
        AnyBaseLost();
        _open.Add(key);
        SetBases(engine, _open.Count);
    }

    public void LeaveBase(Activation engine)
    {
        AnyBaseLost(); // a run inside this one may have been left
        if (_open.Count > 0)
        {
            _lost.Remove(_open[_open.Count - 1]);
            _open.RemoveAt(_open.Count - 1);
        }
        SetBases(engine, _open.Count);
    }

    private void SetBases(Activation engine, int depth)
    {
        engine.TrailExternal(this, BaseKey, Cell.Int(_bases), true);
        _bases = depth;
    }

    /// <summary>Whether any run of base clauses was left: an open one above
    /// the depth backtracking went back to.</summary>
    public bool AnyBaseLost()
    {
        while (_open.Count > _bases)
        {
            _lost.Add(_open[_open.Count - 1]);
            _open.RemoveAt(_open.Count - 1);
        }
        return _lost.Count > 0;
    }

    public bool IsBaseLost(string key) => _lost.Contains(key);

    public void ClearLostBases()
    {
        AnyBaseLost();
        _lost.Clear();
    }

    public void RestoreExternal(int key, Cell oldValue, bool hadValue)
    {
        if (key == FixpointKey) _alive = (int)oldValue.AsInt;
        else _bases = (int)oldValue.AsInt;
    }
}
