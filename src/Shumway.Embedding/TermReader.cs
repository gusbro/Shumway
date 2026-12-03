using System.Collections.Generic;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>
/// Walks a runtime heap cell and rebuilds a static <see cref="Term"/> tree from
/// it. Used by <see cref="Solution"/> to expose the final state of query
/// variables back to .NET code in the same shape the parser produced.
///
/// <para>The materializer follows REFs to their targets, expands STR and LIS
/// cells, and recognises PSTR headers. Truly unbound variables surface as
/// <see cref="VarTerm"/>s with synthetic names keyed off their heap index
/// (e.g. <c>_G42</c>), which both keeps the binding inspectable and
/// distinguishes different unbound variables from one another.</para>
///
/// <para>cyclic structures (built by plain <c>=/2</c>'s
/// occurs-check-off binding, e.g. <c>X = f(X)</c>) used to overflow the C#
/// stack here. Cycle detection substitutes a synthetic
/// <c>VarTerm("_C{addr}", IsCycleBack)</c> at the cycle-back point and stamps
/// the matching <c>CycleId</c> on the owning compound — the AST stays a tree
/// (value equality and every walker are unaffected), and
/// <c>Materializer</c> re-ties the knot on the heap, so a cyclic term
/// round-trips as the rational tree it is instead of losing its cycle to a
/// fresh variable (an error ball's culprit, a thrown cyclic term).</para>
///
/// <para>The whole walk is iterative — a per-compound-level C# recursion
/// would overflow the host uncatchably at materialise time on a
/// deeply-nested term (<c>s(s(…))</c>, a long left-associative
/// <c>a+b+c+…</c>, or a long list). The walk below is an explicit-stack
/// post-order tree traversal: children are expanded before their parent is
/// assembled, so C# stack depth is O(1) regardless of term shape or depth.
/// Cycle detection is unchanged in meaning — the active set holds exactly the
/// addresses on the current root→node path, added when a compound is expanded
/// and removed when it is assembled (matching the old recursive try/finally
/// scoping, so a shared-but-acyclic sub-term — a DAG — still materialises
/// twice rather than being mistaken for a cycle).</para>
/// </summary>
public static class TermReader
{
    // --- per-thread scratch pool -------------------------------------------
    //
    // The walk needs a work stack (pending frames), a result stack (built
    // child Terms awaiting their parent) and the cycle-detection path set.
    // These are transient per-walk scratch — not engine state — so pooling
    // them per-thread keeps the engine thread-agile (a walk is synchronous and
    // single-threaded; the buffers simply follow the executing thread) while
    // avoiding a fresh allocation per findall solution (the intent,
    // now covering the work/result stacks too). A re-entrant walk on the same
    // thread — should one ever occur — takes the busy flag and allocates fresh,
    // so the pooled buffers are never aliased.
    [ThreadStatic] private static List<Frame>? _tlWork;
    [ThreadStatic] private static List<Term>? _tlResults;
    [ThreadStatic] private static HashSet<int>? _tlActive;
    [ThreadStatic] private static bool _tlBusy;

    /// <summary>A pending unit of work in the iterative walk.</summary>
    private readonly struct Frame
    {
        // 0 = Expand a heap index into a Term.
        // 1 = Assemble a compound (STR/functor) from Arity results.
        // 2 = Assemble a cons cell from 2 results (head, tail).
        // 3 = Prepend a packed text run to 1 result (the PSTR's tail).
        // 4 = Push the marker for a part of the term the budget did not
        //     reach, without touching the heap for it.
        public readonly int Kind;
        // Expand: the heap index to materialize.
        // Assemble: the functor/cons address to drop from the active path set.
        public readonly int A;
        public readonly int Arity;       // Assemble-compound: argument count.
        public readonly string? Name;    // Assemble-compound: functor name;
                                         // prepend-text: the packed run.
        public readonly int FunctorId;   // Assemble: cached functor id.

        private Frame(int kind, int a, int arity, string? name, int functorId)
        {
            Kind = kind; A = a; Arity = arity; Name = name; FunctorId = functorId;
        }

        public static Frame Expand(int heapIdx) => new(0, heapIdx, 0, null, 0);
        public static Frame BuildStr(string name, int arity, int functorId, int exitAddr)
            => new(1, exitAddr, arity, name, functorId);
        public static Frame BuildCons(int consFid, int exitAddr)
            => new(2, exitAddr, 0, null, consFid);
        // Arity carries the TextKind: a packed run of chars prepends
        // one-character atoms, a run of codes prepends integers.
        public static Frame PrependText(string text, int consFid, int exitAddr, TextKind kind)
            => new(3, exitAddr, (int)kind, text, consFid);
        public static Frame Ellipsis() => new(4, 0, 0, null, 0);
    }

    /// <summary>Materializes the term reachable from <paramref name="heapIdx"/>
    /// into an AST <see cref="Term"/>. Follows REF chains and expands compound /
    /// list structures iteratively; cycles are broken via a synthetic
    /// <c>VarTerm("_C{addr}")</c> placeholder.</summary>
    public static Term Materialize(Activation engine, int heapIdx)
        => Materialize(engine, heapIdx, limit: 0);

    /// <summary>Materializes for the clause store: a closed run of packed
    /// text stays a <see cref="StringTerm"/>, which the clause compiler
    /// keeps packed (<c>get_pstr</c> / <c>put_pstr</c>) as it keeps a
    /// source literal; expanded, an asserted clause's text would be built
    /// one cons cell per character at every call. The C# boundary still
    /// reads a packed list as the list it is (ADR-047 decision 6).</summary>
    public static Term MaterializeForClause(Activation engine, int heapIdx)
        => Materialize(engine, heapIdx, limit: 0, packedText: true);

    /// <summary>Materializes at most <paramref name="limit"/> nodes, standing
    /// in <c>'...'</c> for everything past that; <c>0</c> means all of it.
    ///
    /// <para>For a display, where the term is about to be elided anyway.
    /// Eliding afterwards bounds the output and not the work: an answer of a
    /// million and a half cells was built as a million and a half AST nodes so
    /// that twelve of them could be shown, which cost more than solving the
    /// query. Everything else that materializes -- findall/3, copy_term/2,
    /// reading an attribute -- wants the whole term and passes no limit.</para>
    ///
    /// <para>The cut lands where a node would be expanded, so every assemble
    /// frame still gets the arity it is waiting for, and a list whose spine
    /// runs out reads as <c>[a, b|...]</c>, which is what a top level shows
    /// anyway.</para></summary>
    public static Term Materialize(Activation engine, int heapIdx, int limit)
        => Materialize(engine, heapIdx, limit, packedText: false);

    /// <summary>As <see cref="Materialize(Activation, int, int)"/>, with the
    /// unbound variables named by <paramref name="names"/>: an answer's.</summary>
    internal static Term Materialize(Activation engine, int heapIdx, int limit,
        AnswerVarNames? names)
        => Materialize(engine, heapIdx, limit, packedText: false, names);

    private static Term Materialize(Activation engine, int heapIdx, int limit, bool packedText,
        AnswerVarNames? names = null)
    {
        int budget = limit > 0 ? limit : int.MaxValue;
        bool pooled = !_tlBusy;
        List<Frame> work;
        List<Term> results;
        HashSet<int> active;
        if (pooled)
        {
            _tlBusy = true;
            work = _tlWork ??= new List<Frame>(64); work.Clear();
            results = _tlResults ??= new List<Term>(64); results.Clear();
            active = _tlActive ??= new HashSet<int>(); active.Clear();
        }
        else
        {
            work = new List<Frame>(16);
            results = new List<Term>(16);
            active = new HashSet<int>();
        }

        try
        {
            int consFid = -1;   // cons functor id, interned lazily on first list
            // Addresses that received a cycle back-edge marker this walk; the
            // owner's assemble frame stamps the matching CycleId so
            // Materializer can re-tie the knot. Null on the (overwhelmingly
            // common) acyclic walk.
            HashSet<int>? knots = null;
            work.Add(Frame.Expand(heapIdx));
            while (work.Count > 0)
            {
                Frame f = work[work.Count - 1];
                work.RemoveAt(work.Count - 1);
                switch (f.Kind)
                {
                    case 0:   // Expand
                        Expand(engine, f.A, work, results, active, ref consFid,
                            ref budget, ref knots, names);
                        break;

                    case 1:   // Assemble compound from Arity results
                    {
                        var args = new Term[f.Arity];
                        // Args were expanded left-to-right, so arg 0 is deepest
                        // in the result stack and arg (Arity-1) is on top.
                        for (int i = f.Arity - 1; i >= 0; i--)
                        {
                            args[i] = results[results.Count - 1];
                            results.RemoveAt(results.Count - 1);
                        }
                        active.Remove(f.A);
                        results.Add(knots?.Contains(f.A) == true
                            ? new CompoundTerm(f.Name!, args, f.FunctorId, $"_C{f.A}")
                            : new CompoundTerm(f.Name!, args, f.FunctorId));
                        break;
                    }

                    case 2:  // Assemble cons (head, tail)
                    {
                        Term tail = results[results.Count - 1];
                        results.RemoveAt(results.Count - 1);
                        Term head = results[results.Count - 1];
                        results.RemoveAt(results.Count - 1);
                        active.Remove(f.A);
                        results.Add(knots?.Contains(f.A) == true
                            ? new CompoundTerm(".", new[] { head, tail }, f.FunctorId, $"_C{f.A}")
                            : new CompoundTerm(".", new[] { head, tail }, f.FunctorId));
                        break;
                    }

                    case 4:   // the part the budget did not reach
                        results.Add(new AtomTerm("..."));
                        break;

                    default:  // case 3: prepend a PSTR's packed run to its tail
                    {
                        Term tail = results[results.Count - 1];
                        results.RemoveAt(results.Count - 1);
                        string run = f.Name!;
                        var kind = (TextKind)f.Arity;
                        // For the clause store, a run closed by [] or by the
                        // next segment of its kind stays one packed string.
                        if (packedText)
                        {
                            if (tail is AtomTerm { Name: "[]" })
                            {
                                active.Remove(f.A);
                                results.Add(new StringTerm(run, kind));
                                break;
                            }
                            if (tail is StringTerm next && next.Kind == kind)
                            {
                                active.Remove(f.A);
                                results.Add(new StringTerm(run + next.Content, kind));
                                break;
                            }
                        }
                        bool chars = kind == TextKind.Chars;
                        for (int i = run.Length - 1; i >= 0; i--)
                        {
                            // A surrogate pair is one element of the list (ADR-048).
                            bool pair = i > 0 && char.IsLowSurrogate(run[i])
                                && char.IsHighSurrogate(run[i - 1]);
                            Term head;
                            if (pair)
                            {
                                i--;
                                head = chars
                                    ? new AtomTerm(run.Substring(i, 2))
                                    : new IntTerm(char.ConvertToUtf32(run[i], run[i + 1]));
                            }
                            else
                            {
                                head = chars
                                    ? new AtomTerm(run[i].ToString())
                                    : new IntTerm(run[i]);
                            }
                            tail = new CompoundTerm(".", new[] { head, tail }, f.FunctorId);
                        }
                        active.Remove(f.A);
                        results.Add(tail);
                        break;
                    }
                }
            }
            return results[0];
        }
        finally
        {
            if (pooled) _tlBusy = false;
        }
    }

    /// <summary>Dereferences <paramref name="heapIdx"/> and either pushes its
    /// finished leaf <see cref="Term"/> onto <paramref name="results"/>, or —
    /// for a compound / list — records an assemble frame plus an expand frame
    /// per child (in reverse, so the leftmost child is expanded first and its
    /// result lands deepest). All C# stack growth is thereby replaced by growth
    /// of the explicit <paramref name="work"/> stack.</summary>
    private static void Expand(Activation engine, int heapIdx,
        List<Frame> work, List<Term> results, HashSet<int> active, ref int consFid,
        ref int budget, ref HashSet<int>? knots, AnswerVarNames? names)
    {
        if (budget <= 0)
        {
            results.Add(new AtomTerm("..."));
            return;
        }
        budget--;
        int derefAddr = engine.Deref(heapIdx);
        Cell cell = engine.GetHeap(derefAddr);

        switch (cell.Tag)
        {
            // An attributed variable materializes as a plain unbound variable —
            // its attributes are engine-side metadata, not part of the AST
            // shape.
            case Tag.Ref:
            case Tag.AttVar:
                results.Add(new VarTerm(names?.NameOf(derefAddr) ?? $"_G{derefAddr}"));
                break;

            // seed the node's lazily-cached atom id — we have it in
            // hand here, so downstream consumers (Materializer, retract's
            // DefiniteMismatch, assert's head-functor extraction) skip the
            // by-name re-intern entirely.
            case Tag.Atom:
                results.Add(new AtomTerm(NameOfAtom(cell.AsAtomId), cell.AsAtomId));
                break;

            case Tag.Int:
                results.Add(new IntTerm(cell.AsInt));
                break;

            case Tag.BigInt:
                results.Add(new BigIntTerm(engine.AsBigInt(cell)));
                break;

            case Tag.Rational:
            {
                var r = engine.AsRational(cell);
                results.Add(new RationalTerm(r.Num, r.Den));
                break;
            }

            case Tag.Float:
                results.Add(new FloatTerm(
                    Cell.DecodeFloat(cell, engine.GetHeap(cell.FloatPairedIndex))));
                break;

            case Tag.Pstr:
            {
                // A packed list crosses to C# as the list it is (ADR-047
                // decision 6): the representation is not observable at the
                // boundary, so a C# method called with a packed list and with
                // the equivalent cons list must receive the same thing. Handing
                // over a StringTerm instead meant every caller matching
                // `Functor == "."` — 52 sites — silently missed it.
                //
                // Expand this segment only and let the machine expand the tail,
                // which may be the next segment of a lazy concat and lands back
                // here. Term.TryAsText is the way to read the text without
                // paying for the nodes.
                int runLength = cell.AsPstrLength;
                var run = new char[runLength];
                for (int i = 0; i < runLength; i++)
                    run[i] = (char)engine.GetPstrCodeUnitAt(derefAddr, i);
                if (consFid < 0)
                    consFid = FunctorTable.Intern(AtomTable.ConsFunctorId, 2);
                work.Add(Frame.PrependText(new string(run), consFid, -1, cell.AsPstrKind));
                work.Add(Frame.Expand(engine.GetPstrTailIndex(derefAddr)));
                break;
            }

            // Foreign cells round-trip as `'$foreign'(N)` compounds — the
            // payload's identity (the engine's foreign table entry) is exposed
            // as the integer id. Mostly visible when a stream handle ends up in
            // a query's bindings.
            case Tag.Foreign:
                results.Add(new CompoundTerm("$foreign",
                    new Term[] { new IntTerm(cell.AsForeignId) }));
                break;

            // A STR ref points at the functor cell; a bare functor cell reached
            // as a value (ADR-017 inline builds whose ref was elided) is the
            // head of the compound rooted right here.
            case Tag.Str:
            case Tag.Functor:
            {
                int functorIdx = cell.Tag == Tag.Str ? cell.AsHeapIndex : derefAddr;
                // if this exact compound address is already on the
                // active path, we've cycled — emit the marker instead of
                // recursing forever.
                if (!active.Add(functorIdx))
                {
                    (knots ??= new HashSet<int>()).Add(functorIdx);
                    results.Add(new VarTerm($"_C{functorIdx}", isCycleBack: true));
                    break;
                }
                Cell functorCell = engine.GetHeap(functorIdx);
                var (atomId, arity) = FunctorTable.Lookup(functorCell.AsFunctorId);
                string name = NameOfAtom(atomId);
                // A display of a wide term does not need the width. One frame
                // per argument meant a million arguments cost a million
                // ellipses and printed every one of them: the budget bounded
                // what the answer said and not what it cost to say. Take what
                // the budget can still reach and let one marker stand for the
                // rest, which is what a list's tail has always done.
                int shown = arity;
                if (budget < arity)
                {
                    shown = budget > 0 ? budget : 0;
                    work.Add(Frame.BuildStr(name, shown + 1, functorCell.AsFunctorId,
                                            functorIdx));
                    work.Add(Frame.Ellipsis());
                }
                else
                {
                    work.Add(Frame.BuildStr(name, arity, functorCell.AsFunctorId, functorIdx));
                }
                // Push args in reverse so arg 0 is popped/expanded first.
                for (int i = shown - 1; i >= 0; i--)
                    work.Add(Frame.Expand(functorIdx + 1 + i));
                break;
            }

            // A cons cell is compound with implicit functor "./2". Each cons
            // address joins the active set as it is expanded and is removed when
            // its BuildCons frame runs — so a cyclic list (X = [a | X]) yields
            // the cycle marker for its tail rather than looping. A long list no
            // longer needs the bespoke spine loop: the tail is just
            // another Expand frame on the (heap-allocated) work stack.
            case Tag.Lis:
            {
                int h = cell.AsHeapIndex;
                if (!active.Add(h))
                {
                    (knots ??= new HashSet<int>()).Add(h);
                    results.Add(new VarTerm($"_C{h}", isCycleBack: true));
                    break;
                }
                if (consFid < 0)
                    consFid = FunctorTable.Intern(AtomTable.ConsFunctorId, 2);
                work.Add(Frame.BuildCons(consFid, h));
                work.Add(Frame.Expand(h + 1));   // tail
                work.Add(Frame.Expand(h));       // head
                break;
            }

            default:
                throw new NotSupportedException(
                    $"TermReader.Materialize does not yet handle the {cell.Tag} tag.");
        }
    }

    private static string NameOfAtom(int id)
    {
        var atom = AtomTable.GetById(id);
        if (atom is null)
            throw new InvalidOperationException(
                $"Atom id {id} is not registered in the table.");
        return atom.Name;
    }
}
