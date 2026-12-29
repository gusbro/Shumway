using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Shumway.Core;

public sealed partial class Activation
{
    // ----- A limit on the memory of the query -----

    private long _memoryLimit;

    /// <summary>The most bytes the heap, the stack, the trails, the rationals
    /// and the solutions findall/3 and its family hold may take together;
    /// growing past it raises <c>resource_error(memory)</c>. 0: no limit. Set
    /// before the activation runs.</summary>
    public long MemoryLimit
    {
        get => _memoryLimit;
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _memoryLimit = value;
            _rationalCollectAt = value / 32;
            CollectBeforeTheLimit();
        }
    }

    // What the open solution buffers hold, and those bagof/3 and setof/3 have
    // groups to give from.
    private long _solutionBytes;

    // What the table of rationals holds, kept only under a limit.
    private long _rationalBytes;

    /// <summary>The bytes counted against <see cref="MemoryLimit"/>. With no
    /// limit, neither the collected solutions nor the rationals are in it.</summary>
    public long MemoryInUse
        => (long)_heap.Length * Unsafe.SizeOf<Cell>() + (long)_stack.Length * Unsafe.SizeOf<Cell>()
           + (long)_bindingTrail.Length * sizeof(int)
           + (long)_extraTrail.Length * Unsafe.SizeOf<ExtraTrailEntry>() + _solutionBytes + _rationalBytes;

    /// <summary>The length the limit lets a buffer grow to, now
    /// <paramref name="length"/> entries of <paramref name="size"/> bytes.</summary>
    private long LengthAllowed(int length, int size)
        => (_memoryLimit - (MemoryInUse - (long)length * size)) / size;

    /// <summary>What a buffer grows to under the limit when it needs
    /// <paramref name="required"/> entries and would take
    /// <paramref name="wanted"/>: past the need it takes at most half of what
    /// is left, so that a heap that doubles leaves the stack room to grow.</summary>
    private static long SizeUnderLimit(long required, long wanted, long allowed)
    {
        long left = allowed - required;
        return Math.Min(wanted, left <= 1024 ? allowed : required + left / 2);
    }

    /// <summary>Charges <paramref name="bytes"/> an open solution buffer is
    /// about to take, or gives back when negative.</summary>
    internal void ChargeSolutions(long bytes)
    {
        if (_memoryLimit > 0 && bytes > 0 && MemoryInUse + bytes > _memoryLimit)
            throw MemoryExhausted("findall solutions");
        _solutionBytes += bytes;
        if (bytes > 0) CollectBeforeTheLimit();
    }

    /// <summary>Counts a buffer a call opens: it was allocated already.</summary>
    internal void ChargeSolutionsOpened(long bytes) => _solutionBytes += bytes;

    private void ChargeRational(long bytes)
    {
        if (MemoryInUse + bytes > _memoryLimit) throw MemoryExhausted("rationals");
        _rationalBytes += bytes;
        CollectBeforeTheLimit();
        // Only a collection finds the dead ones, and a loop over rationals puts
        // little on the heap, whose growth is what asks for one.
        if (_rationalBytes < _rationalCollectAt || _gcThreshold <= 0) return;
        _rationalCollectAt = long.MaxValue;
        _gcThreshold = Math.Clamp(_heapTop, 1, _gcThreshold);
        RearmSafePointLimit();
    }

    private long _rationalCollectAt;

    // After a collection: the next one when as much again is dead or alive, and
    // before the room that is left runs out.
    private void CountLiveRationals()
    {
        _rationalBytes = 0;
        foreach (var r in _rationalTable) _rationalBytes += RationalBytes(r);
        long room = Math.Max(0, _memoryLimit - MemoryInUse);
        _rationalCollectAt = _rationalBytes
            + Math.Max(_memoryLimit / 32, Math.Min(_rationalBytes, room / 2));
    }

    /// <summary>The bytes the digits of <paramref name="n"/> take outside the
    /// value itself.</summary>
    internal static long DigitBytes(BigInteger n)
        => n >= int.MinValue && n <= int.MaxValue ? 0 : (n.GetBitLength() >> 3) + 32;

    internal static long RationalBytes(in Rational r)
        => Unsafe.SizeOf<Rational>() + DigitBytes(r.Num) + DigitBytes(r.Den);

    // A heap that reaches the limit cannot collect: the need comes in the
    // middle of an instruction. The collection has to come before, at a safe
    // point, and sooner when something else takes the room.
    private void CollectBeforeTheLimit()
    {
        if (_memoryLimit == 0) return;
        ReleaseUnderPressure();
        if (_gcThreshold <= 0) return;
        long before = (long)(HeapGcPolicy.PressureFraction * HeapCeiling());
        if (_gcThreshold <= before) return;
        _gcThreshold = (int)Math.Max(before, 1);
        RearmSafePointLimit();
    }

    // One buffer that peaked would leave the others no room to grow for the
    // rest of the query. What it does not use goes back at the next safe point:
    // here an instruction may be holding the array.
    private void ReleaseUnderPressure()
    {
        if (_memoryLimit > 0 && MemoryInUse > _memoryLimit / 4 * 3) SetSafePointRequest(SafePointRelease);
    }

    private bool _releaseDue;

    /// <summary>At a safe point, after the collection when there is one: all that
    /// is live is below the tops.</summary>
    private void ReleaseUnused()
    {
        _releaseDue = false;
        Shorten(ref _heap, _heapTop, 65536);
        Shorten(ref _stack, _stackTop, 8192);
        Shorten(ref _bindingTrail, _bindingTrailTop, 1024);
        Shorten(ref _extraTrail, _extraTrailTop, 64);
    }

    // To twice what is used, and only when that gives back a good part: the
    // buffer may grow again, and pays the copy.
    private void Shorten<T>(ref T[] buffer, int top, int least)
    {
        long length = Math.Max(2L * top, least);
        if ((buffer.Length - length) * Unsafe.SizeOf<T>() > _memoryLimit / 16)
            Array.Resize(ref buffer, (int)length);
    }

    private long HeapCeiling()
    {
        if (_memoryLimit > 0)
        {
            long allowed = Math.Max(1, LengthAllowed(_heap.Length, Unsafe.SizeOf<Cell>()));
            if (_config.MaxHeapSize > 0) allowed = Math.Min(allowed, _config.MaxHeapSize);
            return Math.Min(allowed, int.MaxValue);
        }
        if (_gcCeiling == 0) _gcCeiling = HeapGcPolicy.Ceiling(_config.MaxHeapSize);
        return _gcCeiling;
    }

    private static PrologRuntimeException MemoryExhausted(string name)
    {
        LastExhausted = name;
        return new PrologRuntimeException("resource_error", "memory") { Origin = ErrorOrigin.Engine };
    }
}
