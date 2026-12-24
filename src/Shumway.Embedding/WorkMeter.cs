using System.Diagnostics;

namespace Shumway.Embedding;

/// <summary>The time an engine spends working, which a host that keeps it
/// gives the engine as its CPU time (<see cref="PrologEngine.WorkClock"/>).
/// The web host keeps one per session (ADR-068): the browser keeps no CPU
/// time, its getrusage answers 1 s user and 2 s system, always. The host
/// starts it when its thread takes up a piece of work and stops it when the
/// piece ends; a wait inside one stops it too: for input, for the page to
/// paint output, sleep/1.</summary>
internal sealed class WorkMeter
{
    private readonly object _lock = new();
    private readonly Func<long> _now;
    private readonly long _frequency;
    private long _finished;
    private long _since;
    private bool _working;

    public WorkMeter() : this(Stopwatch.GetTimestamp, Stopwatch.Frequency) { }

    /// <summary>A meter on a clock of its own: <paramref name="now"/> in
    /// ticks, <paramref name="frequency"/> of them a second.</summary>
    internal WorkMeter(Func<long> now, long frequency)
    {
        _now = now;
        _frequency = frequency;
    }

    /// <summary>Begins a stretch of work. False when one is going.</summary>
    public bool Start()
    {
        lock (_lock)
        {
            if (_working) return false;
            _working = true;
            _since = _now();
            return true;
        }
    }

    /// <summary>Ends the stretch going. False when there was none.</summary>
    public bool Stop()
    {
        lock (_lock)
        {
            if (!_working) return false;
            _working = false;
            _finished += _now() - _since;
            return true;
        }
    }

    /// <summary>Milliseconds worked, the stretch going included.</summary>
    public long TotalMs()
    {
        lock (_lock)
        {
            long ticks = _finished;
            if (_working) ticks += _now() - _since;
            return ticks * 1000 / _frequency;
        }
    }
}
