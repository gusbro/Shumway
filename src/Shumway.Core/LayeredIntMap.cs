using System.Collections;

namespace Shumway.Core;

/// <summary>
/// Two-layer int-keyed read-mostly map: a small mutable per-query
/// <em>overlay</em> over a shared frozen <em>base</em>. Query setup used to
/// copy the persistent base dictionaries (functor→address, address→predicate)
/// into fresh per-query dictionaries — an O(program) copy per query that
/// dominated warm setup on large programs. The overlay holds the per-query
/// entries (query-region links, bare-name aliases, mid-query trampolines) and
/// wins on lookup; the base is the persistent cache, shared by reference.
///
/// <para>Freeze contract: the base must never be mutated in place while a view
/// over it is alive. The persistent caches honor this — a persistent rebuild
/// swaps the cache fields to fresh dictionaries, so a suspended activation's
/// view keeps the old frozen base, exactly like the old copy did.</para>
///
/// <para>Writes go to the overlay via the indexer setter (the mid-query
/// trampoline / helper-link paths pattern-match this concrete type — they used
/// to cast <c>CurrentFunctorAddresses</c> back to <c>Dictionary</c>).</para>
///
/// <para>ADR-056: an <em>alias</em> is a second name of an entry, not a
/// definition. The aliases have their own two layers, read after the
/// definitions, so a definition of the same key hides one.
/// <see cref="TryGetDefined"/> does not read them.</para>
/// </summary>
public sealed class LayeredIntMap<TValue> : IReadOnlyDictionary<int, TValue>
{
    private readonly Dictionary<int, TValue> _overlay;
    private readonly IReadOnlyDictionary<int, TValue> _base;
    private int _shadowed;   // overlay keys that also exist in the base
    private Dictionary<int, TValue>? _aliases;   // this query's
    private readonly IReadOnlyDictionary<int, TValue>? _baseAliases;   // frozen, as the base

    public LayeredIntMap(Dictionary<int, TValue> overlay, IReadOnlyDictionary<int, TValue> baseMap,
        IReadOnlyDictionary<int, TValue>? baseAliases = null)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(baseMap);
        _overlay = overlay;
        _base = baseMap;
        _baseAliases = baseAliases is { Count: > 0 } ? baseAliases : null;
        foreach (var kv in overlay)
            if (baseMap.ContainsKey(kv.Key)) _shadowed++;
    }

    public TValue this[int key]
    {
        get => TryGetValue(key, out var v) ? v : _base[key];
        set
        {
            if (!_overlay.ContainsKey(key) && _base.ContainsKey(key)) _shadowed++;
            _overlay[key] = value;
        }
    }

    /// <summary>Removes <paramref name="key"/> from the overlay: false when the
    /// overlay has no such key (a key of the base cannot go).</summary>
    public bool Remove(int key)
    {
        if (!_overlay.Remove(key)) return false;
        if (_base.ContainsKey(key)) _shadowed--;
        return true;
    }

    /// <summary>Gives <paramref name="key"/> an alias in this query's layer.</summary>
    public void SetAlias(int key, TValue value) => (_aliases ??= new Dictionary<int, TValue>())[key] = value;

    /// <summary>The entry of <paramref name="key"/> when it is a definition:
    /// false for a key that has only an alias.</summary>
    public bool TryGetDefined(int key, out TValue value)
        => _overlay.TryGetValue(key, out value!) || _base.TryGetValue(key, out value!);

    /// <summary><see cref="TryGetDefined"/> for a map of any kind: one that
    /// is not layered holds no alias.</summary>
    public static bool TryGetDefined(IReadOnlyDictionary<int, TValue> map, int key, out TValue value)
        => map is LayeredIntMap<TValue> layered
            ? layered.TryGetDefined(key, out value) : map.TryGetValue(key, out value!);

    private bool IsDefined(int key) => _overlay.ContainsKey(key) || _base.ContainsKey(key);

    // The aliases no definition hides, an alias of this query's before the
    // base's of the same key.
    private IEnumerable<KeyValuePair<int, TValue>> VisibleAliases()
    {
        if (_aliases is not null)
            foreach (var kv in _aliases)
                if (!IsDefined(kv.Key)) yield return kv;
        if (_baseAliases is not null)
            foreach (var kv in _baseAliases)
                if (!IsDefined(kv.Key) && !(_aliases is not null && _aliases.ContainsKey(kv.Key)))
                    yield return kv;
    }

    public int Count
    {
        get
        {
            int count = _overlay.Count + _base.Count - _shadowed;
            if (_aliases is null && _baseAliases is null) return count;
            foreach (var _ in VisibleAliases()) count++;
            return count;
        }
    }

    public bool ContainsKey(int key)
        => _overlay.ContainsKey(key) || _base.ContainsKey(key)
           || (_aliases is not null && _aliases.ContainsKey(key))
           || (_baseAliases is not null && _baseAliases.ContainsKey(key));

    public bool TryGetValue(int key, out TValue value)
    {
        if (_overlay.TryGetValue(key, out value!) || _base.TryGetValue(key, out value!)) return true;
        if (_aliases is not null && _aliases.TryGetValue(key, out value!)) return true;
        return _baseAliases is not null && _baseAliases.TryGetValue(key, out value!);
    }

    public IEnumerable<int> Keys
    {
        get
        {
            foreach (var kv in _overlay) yield return kv.Key;
            foreach (var kv in _base)
                if (!_overlay.ContainsKey(kv.Key)) yield return kv.Key;
            foreach (var kv in VisibleAliases()) yield return kv.Key;
        }
    }

    public IEnumerable<TValue> Values
    {
        get
        {
            foreach (var kv in _overlay) yield return kv.Value;
            foreach (var kv in _base)
                if (!_overlay.ContainsKey(kv.Key)) yield return kv.Value;
            foreach (var kv in VisibleAliases()) yield return kv.Value;
        }
    }

    public IEnumerator<KeyValuePair<int, TValue>> GetEnumerator()
    {
        foreach (var kv in _overlay) yield return kv;
        foreach (var kv in _base)
            if (!_overlay.ContainsKey(kv.Key)) yield return kv;
        foreach (var kv in VisibleAliases()) yield return kv;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
