using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>
/// composite-type term converters: collections,
/// tuples, key-value pairs, nullables, dictionaries. The scalar
/// conversions live in <see cref="TermConverters"/>; this file
/// handles the structurally-recursive mappings that need to call
/// back into <see cref="PrologEngine.ToTerm{T}"/> /
/// <see cref="PrologEngine.FromTerm{T}"/> per element.
///
/// <para>The mappings:</para>
/// <list type="bullet">
/// <item><c>T[]</c>, <c>List&lt;T&gt;</c>, <c>IList&lt;T&gt;</c>,
///   <c>IEnumerable&lt;T&gt;</c> ↔ Prolog cons list
///   <c>.(H, .(H, ..., []))</c>;</item>
/// <item><c>Tuple&lt;T1,T2&gt;</c>, <c>ValueTuple&lt;T1,T2&gt;</c>,
///   <c>KeyValuePair&lt;K,V&gt;</c> ↔ pair compound <c>-(A, B)</c>
///   (the same <c>-</c>/2 operator <c>pairs_keys_values</c> /
///   <c>keysort</c> already use);</item>
/// <item><c>Nullable&lt;T&gt;</c> ↔ atom <c>none</c> when null,
///   compound <c>some(T)</c> when present;</item>
/// <item><c>Dictionary&lt;K,V&gt;</c> ↔ list of <c>-(K, V)</c>
///   pairs.</item>
/// </list>
///
/// <para>Dispatch is by <see cref="Type.GetGenericTypeDefinition"/>
/// equality. Each recursive call goes back through the engine's
/// <see cref="PrologEngine.ToTermDynamic"/> /
/// <see cref="PrologEngine.FromTermDynamic"/> so user-registered
/// per-element converters apply uniformly inside a composite.</para>
/// </summary>
internal static class CompositeConverters
{
    /// <summary>The one place trimming is genuinely lossy here, recorded rather
    /// than papered over. A composite's element types are discovered at runtime
    /// (<c>GetGenericArguments</c> / <c>GetElementType</c>), which the trimmer
    /// cannot follow, so the annotation chain that keeps a type's generated
    /// <c>ToPrologTerm</c> / <c>FromPrologTerm</c> alive stops at the composite.
    /// Consequence for a trimmed application: converting a <c>List&lt;MyType&gt;</c>
    /// of <c>[PrologTerm]</c> types may find those methods trimmed and decline the
    /// conversion. Rooting the element type (a direct <c>ToTerm&lt;MyType&gt;</c>
    /// call, or <c>[DynamicDependency]</c>) restores it. Top-level and scalar
    /// conversions are annotated and unaffected.</summary>
    private const string ElementTypeLimitation =
        "Composite element types are resolved at runtime and cannot be tracked; a "
        + "trimmed app must root the element types of [PrologTerm] collections "
        + "itself. See ElementTypeLimitation.";

    public static bool TryToTerm<T>(PrologEngine engine, T value, out Term result)
        => TryToTerm(engine, typeof(T), value, out result);

    /// <summary>The composite mappings of a type known only at run time; the
    /// generic form is this for <c>typeof(T)</c>.</summary>
    // The reflection here never touches a user type's members: it reads Item1 /
    // Item2 / Key / Value off closed framework generics (Tuple<,>, ValueTuple<,>,
    // KeyValuePair<,>), reached only after matching the open type against a
    // typeof(...) literal, on a value the application built and passes in.
    // Annotating the type instead would preserve fields and properties on every
    // user type ever converted, to keep members that are not the user's.
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Reads the members of a closed framework generic matched by "
        + "typeof literal, on a value of it the caller built.")]
    [UnconditionalSuppressMessage("Trimming", "IL2062",
        Justification = ElementTypeLimitation)]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = ElementTypeLimitation)]
    public static bool TryToTerm(PrologEngine engine, Type type, object? value, out Term result)
    {

        // Nullable<T>: ToTerm sees T = Nullable<TInner> here; the
        // generic boxing happens in the (object)value cast. A null
        // value of a reference type with no built-in entry would
        // arrive here too — treat that as `none` for symmetry.
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
        {
            if (value is null)
            {
                result = new AtomTerm("none");
                return true;
            }
            var inner = type.GetGenericArguments()[0];
            var payload = engine.ToTermDynamic(inner, value);
            result = new CompoundTerm("some", new Term[] { payload });
            return true;
        }

        // Arrays — every element through the engine's dispatcher.
        if (type.IsArray)
        {
            if (value is null) { result = new AtomTerm("[]"); return true; }
            var elementType = type.GetElementType()!;
            result = BuildList(engine, elementType, (IEnumerable)value);
            return true;
        }

        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            var args = type.GetGenericArguments();

            if (def == typeof(List<>) || def == typeof(IList<>)
                || def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>)
                || def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>))
            {
                if (value is null) { result = new AtomTerm("[]"); return true; }
                result = BuildList(engine, args[0], (IEnumerable)value);
                return true;
            }

            if (def == typeof(Tuple<,>) || def == typeof(ValueTuple<,>))
            {
#if !NETFRAMEWORK
                // Native AOT keeps no metadata for a tuple's fields; both kinds
                // of tuple answer them through ITuple.
                if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
                    && value is System.Runtime.CompilerServices.ITuple tuple)
                {
                    result = new CompoundTerm("-", new Term[]
                    {
                        engine.ToTermDynamic(args[0], tuple[0]),
                        engine.ToTermDynamic(args[1], tuple[1]),
                    });
                    return true;
                }
#endif
                // Reflectively read .Item1 / .Item2 — works for both
                // System.Tuple (class) and System.ValueTuple (struct).
                var item1 = type.GetField("Item1")?.GetValue(value)
                    ?? type.GetProperty("Item1")!.GetValue(value);
                var item2 = type.GetField("Item2")?.GetValue(value)
                    ?? type.GetProperty("Item2")!.GetValue(value);
                result = new CompoundTerm("-", new Term[]
                {
                    engine.ToTermDynamic(args[0], item1),
                    engine.ToTermDynamic(args[1], item2),
                });
                return true;
            }

            if (def == typeof(KeyValuePair<,>))
            {
#if !NETFRAMEWORK
                if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                    throw new NotSupportedException(
                        $"ToTerm<{type}>: Native AOT keeps no metadata for a KeyValuePair's "
                        + "properties; convert the dictionary that holds it, or register a converter.");
#endif
                var key = type.GetProperty("Key")!.GetValue(value);
                var val = type.GetProperty("Value")!.GetValue(value);
                result = new CompoundTerm("-", new Term[]
                {
                    engine.ToTermDynamic(args[0], key),
                    engine.ToTermDynamic(args[1], val),
                });
                return true;
            }

            if (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>)
                || def == typeof(IReadOnlyDictionary<,>))
            {
                if (value is null) { result = new AtomTerm("[]"); return true; }
#if !NETFRAMEWORK
                // Native AOT keeps no metadata for a KeyValuePair's properties: the
                // entries come through the non-generic enumerator, unless a
                // converter for the pair takes each one whole.
                if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
                    && value is IDictionary entries && !engine.HasUserConverterFor(PairType(type)))
                {
                    var pairs = new List<Term>();
                    var walk = entries.GetEnumerator();
                    while (walk.MoveNext())
                        pairs.Add(new CompoundTerm("-", new Term[]
                        {
                            engine.ToTermDynamic(args[0], walk.Key),
                            engine.ToTermDynamic(args[1], walk.Value),
                        }));
                    Term tail = new AtomTerm("[]");
                    for (int i = pairs.Count - 1; i >= 0; i--)
                        tail = new CompoundTerm(".", new Term[] { pairs[i], tail });
                    result = tail;
                    return true;
                }
#endif
                // Build list-of-pairs by routing each KVP through ToTermDynamic
                // with KeyValuePair<K,V> as the element type — that hits the
                // pair handler above and naturally honours any user converter
                // registered on KeyValuePair.
                result = BuildList(engine, PairType(type), (IEnumerable)value);
                return true;
            }
        }

        result = null!;
        return false;
    }

    public static bool TryFromTerm<T>(PrologEngine engine, Term term, out T result)
    {
        if (!TryFromTerm(engine, typeof(T), term, out object? value)) { result = default!; return false; }
        result = (T)value!;
        return true;
    }

    /// <summary>The composite mappings of a type known only at run time; the
    /// generic form is this for <c>typeof(T)</c>.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Builds a framework collection, tuple or pair by its constructor, "
        + "which trimming keeps only if the program uses it: a trimmed application that "
        + "reads one must use it itself. Native AOT refuses before here.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "See TryToTerm: framework generics only.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = ElementTypeLimitation)]
    [UnconditionalSuppressMessage("Trimming", "IL2062",
        Justification = ElementTypeLimitation)]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Key and Value of a KeyValuePair<,>, a framework generic.")]
    public static bool TryFromTerm(PrologEngine engine, Type type, Term term, out object? result)
    {

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
        {
            if (term is AtomTerm { Name: "none" })
            {
                result = null;        // Nullable<TInner> default is null
                return true;
            }
            if (term is CompoundTerm { Functor: "some", Args.Length: 1 } sc)
            {
                var inner = type.GetGenericArguments()[0];
                result = engine.FromTermDynamic(inner, sc.Args[0]);
                return true;
            }
            throw new TermTypeException("optional", term,
                $"FromTerm<{type.Name}> expects 'none' or 'some(_)', got {term}.");
        }

        if (type.IsArray)
        {
            var elementType = type.GetElementType()!;
            var items = ReadList(engine, elementType, term);
#if NETFRAMEWORK
            var arr = Array.CreateInstance(elementType, items.Count);
#else
            // The array type itself, which the caller has: none is made here.
            var arr = Array.CreateInstanceFromArrayType(type, items.Count);
#endif
            for (int i = 0; i < items.Count; i++) arr.SetValue(items[i], i);
            result = arr;
            return true;
        }

        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            var args = type.GetGenericArguments();
#if !NETFRAMEWORK
            // What follows builds its value by reflection over a constructor, which
            // Native AOT does not keep for a type the program does not build itself.
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported && IsBuiltByReflection(def))
                throw new NotSupportedException(
                    $"FromTerm<{type}>: Native AOT builds no {def.Name.Split('`')[0]} from a term; "
                    + "ask for an array, or register a converter for the type (RegisterConverter).");
#endif

            if (def == typeof(List<>) || def == typeof(IList<>)
                || def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>)
                || def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>))
            {
                var listType = def == typeof(List<>) ? type : Concrete(typeof(List<>), args, type);
                var list = (IList)Activator.CreateInstance(listType)!;
                foreach (var item in ReadList(engine, args[0], term))
                    list.Add(item);
                result = list;
                return true;
            }

            if (def == typeof(Tuple<,>))
            {
                if (term is not CompoundTerm { Functor: "-", Args.Length: 2 } pc)
                    throw new TermTypeException("pair", term,
                        $"FromTerm<Tuple<,>> expects '-(A,B)', got {term}.");
                var a = engine.FromTermDynamic(args[0], pc.Args[0]);
                var b = engine.FromTermDynamic(args[1], pc.Args[1]);
                result = Activator.CreateInstance(type, a, b)!;
                return true;
            }

            if (def == typeof(ValueTuple<,>))
            {
                if (term is not CompoundTerm { Functor: "-", Args.Length: 2 } pc)
                    throw new TermTypeException("pair", term,
                        $"FromTerm<(,)> expects '-(A,B)', got {term}.");
                var a = engine.FromTermDynamic(args[0], pc.Args[0]);
                var b = engine.FromTermDynamic(args[1], pc.Args[1]);
                result = Activator.CreateInstance(type, a, b)!;
                return true;
            }

            if (def == typeof(KeyValuePair<,>))
            {
                if (term is not CompoundTerm { Functor: "-", Args.Length: 2 } pc)
                    throw new TermTypeException("pair", term,
                        $"FromTerm<KeyValuePair<,>> expects '-(K,V)', got {term}.");
                var k = engine.FromTermDynamic(args[0], pc.Args[0]);
                var v = engine.FromTermDynamic(args[1], pc.Args[1]);
                result = Activator.CreateInstance(type, k, v)!;
                return true;
            }

            if (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>)
                || def == typeof(IReadOnlyDictionary<,>))
            {
                var dictType = def == typeof(Dictionary<,>) ? type : Concrete(typeof(Dictionary<,>), args, type);
                var dict = (IDictionary)Activator.CreateInstance(dictType)!;
                var kvpType = PairType(type);
                foreach (var kvp in ReadList(engine, kvpType, term))
                {
                    var key = kvpType.GetProperty("Key")!.GetValue(kvp);
                    var val = kvpType.GetProperty("Value")!.GetValue(kvp);
                    dict[key!] = val;
                }
                result = dict;
                return true;
            }
        }

        result = null;
        return false;
    }

    private static bool IsBuiltByReflection(Type definition)
        => definition == typeof(List<>) || definition == typeof(IList<>)
            || definition == typeof(IEnumerable<>) || definition == typeof(IReadOnlyList<>)
            || definition == typeof(ICollection<>) || definition == typeof(IReadOnlyCollection<>)
            || definition == typeof(Tuple<,>) || definition == typeof(ValueTuple<,>)
            || definition == typeof(KeyValuePair<,>)
            || definition == typeof(Dictionary<,>) || definition == typeof(IDictionary<,>)
            || definition == typeof(IReadOnlyDictionary<,>);

    /// <summary>The <c>KeyValuePair&lt;K, V&gt;</c> a dictionary type holds,
    /// found among the interfaces it has: none is made here.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "The interfaces of a framework dictionary type matched by typeof literal.")]
    private static Type PairType(Type dictionaryType)
    {
        foreach (var i in dictionaryType.GetInterfaces())
            if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                && i.GetGenericArguments()[0] is { IsGenericType: true } pair
                && pair.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                return pair;
        throw new InvalidOperationException($"{dictionaryType} enumerates no KeyValuePair<,>.");
    }

    /// <summary>The concrete collection an interface target is built as. It is
    /// made at run time, which Native AOT cannot do: there the caller is told to
    /// ask for the concrete type.</summary>
    private static Type Concrete(Type definition, Type[] args, Type target)
    {
#if !NETFRAMEWORK
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            throw new NotSupportedException(
                $"FromTerm<{target}>: Native AOT cannot make the {definition.Name.Split('`')[0]} "
                + "this would build; ask for that concrete type, or an array.");
#endif
        return MakeConcrete(definition, args);
    }

    [RequiresDynamicCode("Makes a generic collection type at run time.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055",
        Justification = "List<> and Dictionary<,> put no annotation on their type parameters.")]
    private static Type MakeConcrete(Type definition, Type[] args) => definition.MakeGenericType(args);

    /// <summary>Builds a Prolog cons list (right-associated under
    /// <c>./2</c>, terminated by the atom <c>[]</c>) from any
    /// .NET enumerable. Each element is routed through the engine's
    /// dynamic dispatcher so user converters apply at every depth.</summary>
    private static Term BuildList(PrologEngine engine,
        [DynamicallyAccessedMembers(ConventionConverters.ConventionMembers)] Type elementType,
        IEnumerable items)
    {
        var elements = new List<Term>();
        foreach (var item in items)
            elements.Add(engine.ToTermDynamic(elementType, item));
        Term tail = new AtomTerm("[]");
        for (int i = elements.Count - 1; i >= 0; i--)
            tail = new CompoundTerm(".", new Term[] { elements[i], tail });
        return tail;
    }

    /// <summary>Walks a Prolog cons list, decoding each element via
    /// the engine's dynamic dispatcher. Throws on an improper list
    /// (the tail must be <c>[]</c>, not a partial list or non-list
    /// term).</summary>
    private static List<object?> ReadList(PrologEngine engine,
        [DynamicallyAccessedMembers(ConventionConverters.ConventionMembers)] Type elementType,
        Term term)
    {
        var result = new List<object?>();
        Term cursor = term;
        while (cursor is CompoundTerm { Functor: ".", Args.Length: 2 } c)
        {
            result.Add(engine.FromTermDynamic(elementType, c.Args[0]));
            cursor = c.Args[1];
        }
        if (cursor is not AtomTerm { Name: "[]" })
            throw new TermTypeException("list", cursor is VarTerm ? cursor : term,
                $"Expected a proper Prolog list, got tail {cursor}.");
        return result;
    }
}
