using System.Text;
using Shumway.Core;

namespace Shumway.Builtins;

/// <summary>
/// Atom and list manipulation builtins: <c>length/2</c>, <c>append/3</c>
/// (including the non-deterministic split modes), <c>atom_codes/2</c> and
/// <c>atom_concat/3</c> (including split enumeration).
/// </summary>
public static class AtomListBuiltins
{
    // ---------- length/2 ----------

    /// <summary><c>length(List, N)</c>. Supported modes:
    /// <list type="bullet">
    /// <item>(+, ?): List is a proper list — count it and unify N.</item>
    /// <item>(-, +): List is unbound, N is a non-negative integer — bind
    ///   List to a fresh list of N anonymous variables.</item>
    /// </list></summary>
    /// <summary>Builds a fresh list of <paramref name="count"/> unbound
    /// variables on the heap and returns its start index (ADR-017 layout).
    /// Used by append/3's enumeration cursor.</summary>
    private static int BuildFreshVarList(Activation engine, int count)
    {
        if (count == 0)
        {
            int nilSlot = engine.AllocateHeap(1);
            engine.SetHeap(nilSlot, Cell.Atom(AtomTable.EmptyListId));
            return nilSlot;
        }

        int start = engine.AllocateHeap(2 * count + 1);
        for (int i = 0; i < count; i++)
        {
            int lisIdx = start + 2 * i;
            int headIdx = lisIdx + 1;
            engine.SetHeap(lisIdx, Cell.Lis(headIdx));
            engine.SetHeap(headIdx, Cell.UnboundVar(headIdx));
        }
        engine.SetHeap(start + 2 * count, Cell.Atom(AtomTable.EmptyListId));
        return start;
    }

    // ---------- append/3 ----------

    /// <summary><c>append(L1, L2, L3)</c>. Supported modes:
    /// <list type="bullet">
    /// <item>(+, +, ?): L1 (and ideally L2) ground — result is L1 ++ L2
    ///   unified with L3.</item>
    /// <item>(?, ?, +): L1/L2 unbound, L3 ground — enumerate every
    ///   prefix/suffix split via a runtime CP. Each backtrack advances
    ///   the split point by one element.</item>
    /// </list></summary>
    public static bool Append(Activation engine)
    {
        // Two-pass det path: walk L1's spine once to count (and classify
        // the tail), reserve the result cells in one allocation, then walk
        // again filling — no intermediate buffer.
        int count = 0;
        Cell cursor = ListCursor.Resolve(engine, engine.GetRegister(0));
        var guard = new SpineGuard(cursor);
        while (ListCursor.TryUncons(engine, cursor, out _, out Cell countTail))
        {
            count++;
            cursor = ListCursor.Resolve(engine, countTail);
            // A cyclic L1 has no end to append L2 at: the two-clause append
            // builds forever, and the answer is the one length/2 gives.
            if (guard.Loops(cursor)) throw ListCursor.InfiniteList();
        }
        if (cursor.Tag is Tag.Ref or Tag.AttVar)
            return AppendSplit(engine, engine.BuiltinReturnPc);
        if (cursor.Tag != Tag.Atom || cursor.AsAtomId != AtomTable.EmptyListId)
            return false;   // improper L1

        Cell l2 = engine.GetRegister(1);

        if (count == 0)
            return engine.UnifyRegisters(2, 1);

        // Allocate 2N + 1 cells: N pairs of (LIS, head) + 1 tail slot.
        // (ADR-017 layout: pair i's LIS cell at start + 2i points at its
        // head cell, start + 2i + 1; the cell after the head — the next
        // pair's LIS slot, or the final extra slot — is the tail.)
        int start = engine.AllocateHeap(2 * count + 1);
        cursor = ListCursor.Resolve(engine, engine.GetRegister(0));
        for (int i = 0; i < count; i++)
        {
            ListCursor.TryUncons(engine, cursor, out Cell head, out Cell tail);
            int lisIdx = start + 2 * i;
            engine.SetHeap(lisIdx, Cell.Lis(lisIdx + 1));
            engine.SetHeap(lisIdx + 1, head);
            cursor = ListCursor.Resolve(engine, tail);
        }
        engine.SetHeap(start + 2 * count, l2);

        return engine.UnifyRegisterWithHeapAt(2, start);
    }

    /// <summary>Non-deterministic <c>append/3</c> path: L1 is open, so the
    /// split is driven off L3.</summary>
    private static bool AppendSplit(Activation engine, int returnPc)
    {
        int n = 0;
        Cell cursor = ListCursor.Resolve(engine, engine.GetRegister(2));
        var guard = new SpineGuard(cursor);
        while (ListCursor.TryUncons(engine, cursor, out _, out Cell elTail))
        {
            n++;
            cursor = ListCursor.Resolve(engine, elTail);
            // A cyclic L3 has a split at every one of its infinitely many
            // cells: the enumeration goes through them without end.
            if (guard.Loops(cursor)) return new AppendStepCursor(returnPc).Start(engine);
        }
        if (cursor.Tag is Tag.Ref or Tag.AttVar)
            // L3 is a partial list while L1 is open too — nothing closed to
            // drive the split off. Do not raise instantiation_error: the pure
            // append/3 enumerates solutions by unification, and the classic
            // difference-list idiom `append(Open, [], Open)` (closing an open
            // list's tail hole) must succeed at the first solution. Enumerate
            // k = 0, 1, 2, …: L1 unifies with a k-element fresh-var list and
            // L3 with those same vars prefixed onto L2 — unification against
            // the callers' partial lists prunes each attempt. Unbounded on
            // backtracking, exactly like SWI's append(X, Y, Z).
            return new AppendOpenCursor(returnPc).Start(engine);

        // `cursor` is L3's final tail: [] for a proper list, or some other
        // term (atom / compound) for an improper list. ISO append/3 splits an
        // improper list too — every suffix L2 simply carries that tail
        // (append([3], fac, [3|fac]) etc.): L2 is a suffix of L3's own spine,
        // so it carries it with no special case.

        // Mode-directed: a proper-list L2 pins the split point (the
        // append(-, +, +) suffix idiom), so the single candidate is checked
        // without a choice point — the cursor would leave a dead CP after the
        // match while the remaining splits can only fail.
        int m = 0;
        Cell c2 = ListCursor.Resolve(engine, engine.GetRegister(1));
        var l2Guard = new SpineGuard(c2);
        while (ListCursor.TryUncons(engine, c2, out _, out Cell c2Tail))
        {
            m++;
            c2 = ListCursor.Resolve(engine, c2Tail);
            // A cyclic L2 has no length to pin the split with: try the
            // splits in turn, as the two-clause append does (each fails).
            if (l2Guard.Loops(c2)) break;
        }
        if (c2.Tag == Tag.Atom && c2.AsAtomId == AtomTable.EmptyListId)
        {
            if (m > n) return false;
            int split = n - m;
            // L1 is L3's first n - m elements, in one allocation (ADR-017
            // layout, as the det path builds it); L2 is L3's suffix there.
            int l1Heap = engine.AllocateHeap(2 * split + 1);
            Cell suffix = ListCursor.Resolve(engine, engine.GetRegister(2));
            for (int i = 0; i < split; i++)
            {
                ListCursor.TryUncons(engine, suffix, out Cell head, out Cell tail);
                int lisIdx = l1Heap + 2 * i;
                engine.SetHeap(lisIdx, Cell.Lis(lisIdx + 1));
                engine.SetHeap(lisIdx + 1, head);
                suffix = ListCursor.Resolve(engine, tail);
            }
            engine.SetHeap(l1Heap + 2 * split, Cell.Atom(AtomTable.EmptyListId));
            return engine.UnifyRegisterWithHeapAt(0, l1Heap)
                && engine.UnifyRegisterWithCell(1, suffix);
        }

        return new AppendStepCursor(returnPc).Start(engine);
    }

    /// <summary>Resume state for the enumerating <c>append/3</c> split: the
    /// two-clause definition, run by hand.
    /// <code>append([], L, L).
    /// append([H|T], L, [H|R]) :- append(T, L, R).</code>
    /// A step at (T, R), the rest of L1 and of L3, tries the first clause and
    /// leaves a choice point for the second, which binds T to [H|T'] with one
    /// new cons and steps to (T', R'). L1 grows a cell per solution instead of
    /// being rebuilt for each, and nothing is collected up front.
    ///
    /// <para>T and R ride in the choice point as saved registers 3 and 4,
    /// which the heap GC relocates; a heap cell kept in this object would go
    /// stale at the first collection. Restoring them clobbers X3 and X4,
    /// which are dead after the call: a variable used past a body goal lives
    /// in a Y slot.</para></summary>
    private sealed class AppendStepCursor : IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly int _returnPc;
        public readonly Func<Activation, int, bool> Resume;

        public AppendStepCursor(int returnPc)
        {
            _returnPc = returnPc;
            Resume = (e, _) => SecondClause(e);
        }

        public bool Start(Activation engine)
            => FirstClause(engine, engine.GetRegister(0),
                ListCursor.Resolve(engine, engine.GetRegister(2)), isResume: false);

        private bool FirstClause(Activation engine, Cell t, Cell r, bool isResume)
        {
            // Past L3's last cell the second clause has nothing to match: the
            // last split leaves no choice point.
            if (ListCursor.TryUncons(engine, r, out _, out _))
            {
                engine.PushBuiltinChoicePoint(Resume, arity: 5);
                engine.SetTopCpArgRegister(3, t);
                engine.SetTopCpArgRegister(4, r);
            }
            if (!engine.UnifyValues(t, Cell.Atom(AtomTable.EmptyListId))) return false;
            if (!engine.UnifyRegisterWithCell(1, r)) return false;
            if (isResume) engine.ResumeAtReturnPc(_returnPc);
            return true;
        }

        private bool SecondClause(Activation engine)
        {
            Cell t = ListCursor.Resolve(engine, engine.GetRegister(3));
            Cell r = ListCursor.Resolve(engine, engine.GetRegister(4));
            ListCursor.TryUncons(engine, r, out Cell head, out Cell rTail);
            int pair = engine.AllocateHeap(2);
            engine.SetHeap(pair, head);
            engine.SetHeap(pair + 1, Cell.UnboundVar(pair + 1));
            if (!engine.UnifyValues(t, Cell.Lis(pair))) return false;
            // An attributed T wakes its hooks, which run at the next goal
            // boundary, above the frame the next split would push here: the
            // split goes on from the batch instead, once they have run
            // (docs/design/builtin-continues-after-wakeups.md).
            if (engine.HasPendingWakeups)
            {
                QueueAppendGen(engine, Cell.Ref(pair + 1), engine.GetRegister(1), rTail,
                    t.Tag is Tag.Ref or Tag.AttVar ? t.AsHeapIndex : pair);
                engine.ResumeAtReturnPc(_returnPc);
                return true;
            }
            return FirstClause(engine, Cell.Ref(pair + 1),
                ListCursor.Resolve(engine, rTail), isResume: true);
        }
    }

    // ---------- '$append_gen'/3 ----------
    // The split of append/3 from the rest of L1 and the rest of L3, as a
    // builtin the wake driver enters once the hooks of the tail's binding
    // have run (docs/design/builtin-continues-after-wakeups.md). Its
    // registers are append/3's own: X0 = the tail, X1 = L2, X2 = the rest.

    private static readonly int AppendGenFunctorId =
        FunctorTable.Intern(AtomTable.Intern("$append_gen", permanent: true).Id, 3);

    /// <summary>Queues <c>'$append_gen'(Tail, L2, Rest)</c> behind the
    /// wakeups the binding of the tail queued. The item belongs to that
    /// binding, at <paramref name="home"/>.</summary>
    private static void QueueAppendGen(Activation engine, Cell tail, Cell l2, Cell rest, int home)
    {
        int f = engine.AllocateHeap(4);
        engine.SetHeap(f, Cell.Functor(AppendGenFunctorId));
        engine.SetHeap(f + 1, tail);
        engine.SetHeap(f + 2, l2);
        engine.SetHeap(f + 3, rest);
        int g = engine.AllocateHeap(1);
        engine.SetHeap(g, Cell.Str(f));
        engine.QueueWakeGoal(g, home);
    }

    public static bool AppendGen(Activation engine)
        => new AppendStepCursor(engine.BuiltinReturnPc).Start(engine);

    /// <summary>Resume state for the fully-open <c>append/3</c> mode (both L1
    /// and L3 have unbound tails — see the call site in
    /// <see cref="AppendSplit"/>). Attempt k unifies L1 with a k-element
    /// fresh-var list and L3 with those same k vars prefixed onto L2; the
    /// engine's builtin-CP trail unwind resets the bindings between attempts.
    /// The enumeration is unbounded (pure-append semantics — SWI behaves the
    /// same on <c>append(X, Y, Z)</c>); callers commit with a cut.</summary>
    private sealed class AppendOpenCursor : IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly int _returnPc;
        private int _k;
        public readonly Func<Activation, int, bool> Resume;

        public AppendOpenCursor(int returnPc)
        {
            _returnPc = returnPc;
            _k = 0;
            Resume = (e, _) => Attempt(e, isResume: true);
        }

        public bool Start(Activation engine) => Attempt(engine, isResume: false);

        private bool Attempt(Activation engine, bool isResume)
        {
            int k = _k;
            // The solution set is unbounded: there is always a k + 1.
            _k = k + 1;
            engine.ArmBuiltinChoicePoint(Resume, arity: 3, more: true, isResume);

            // L1 = [V1..Vk] (fresh vars, closed). Unify first so the shared
            // var cells pick up L1's actual elements before L3 sees them.
            int l1Heap = BuildFreshVarList(engine, k);
            if (!engine.UnifyRegisterWithHeapAt(0, l1Heap)) return false;

            // L3 = [V1..Vk | L2] — the same var cells (now possibly bound),
            // tail = L2's current cell.
            Cell l2 = engine.GetRegister(1);
            int l3Heap;
            if (k == 0)
            {
                l3Heap = engine.AllocateHeap(1);
                engine.SetHeap(l3Heap, l2);
            }
            else
            {
                // Mirror BuildFreshVarList's layout: pair i's LIS at base+2i
                // points at its head (a Ref to L1's var cell); the slot after
                // the last pair carries the tail.
                l3Heap = engine.AllocateHeap(2 * k + 1);
                for (int i = 0; i < k; i++)
                {
                    int lisIdx = l3Heap + 2 * i;
                    int headIdx = lisIdx + 1;
                    engine.SetHeap(lisIdx, Cell.Lis(headIdx));
                    // L1's list layout: element i's head cell at l1Heap + 2i + 1.
                    engine.SetHeap(headIdx, Cell.Ref(l1Heap + 2 * i + 1));
                }
                engine.SetHeap(l3Heap + 2 * k, l2);
            }
            if (!engine.UnifyRegisterWithHeapAt(2, l3Heap)) return false;
            if (isResume) engine.ResumeAtReturnPc(_returnPc);
            return true;
        }
    }

    // ---------- atom_codes/2 ----------

    /// <summary><c>atom_codes(Atom, Codes)</c>. Modes:
    /// <list type="bullet">
    /// <item>(+, ?): build the codes list from the atom's name.</item>
    /// <item>(-, +): build the atom by interning the string from
    ///   a list of integer character codes.</item>
    /// </list></summary>
    public static bool AtomCodes(Activation engine)
    {
        Cell atomCell = Resolve(engine, engine.GetRegister(0));
        Cell codesCell = Resolve(engine, engine.GetRegister(1));

        if (atomCell.Tag == Tag.Atom)
        {
            string name = AtomTable.GetById(atomCell.AsAtomId)?.Name ?? "";
            // With both arguments bound the list is still type-checked
            // (Cor.2 8.16.5.3): atom_codes(abc, [a,b,c]) is
            // type_error(integer, a), not a silent failure, as
            // number_codes/2 is with its Number bound.
            // Only a proper list is validated-and-compared: a partial
            // one (atom_codes(abc, [0'a|T])) must still unify, after the
            // bound elements of its prefix pass the same check (Cor.2
            // 8.16.5.3 e, f): atom_codes(abc, [a|_]) is an error, not a failure.
            if (ListCursor.IsProperListCell(engine, codesCell))
                return ReadCodesString(engine, codesCell) == name;
            if (codesCell.Tag is not (Tag.Ref or Tag.AttVar))
                AtomCharBuiltins.CheckTextListPrefix(engine, codesCell, asCodes: true);
            int listIdx = BuildIntCodesList(engine, name);
            return engine.UnifyRegisterWithHeapAt(1, listIdx);
        }

        if (atomCell.Tag is Tag.Ref or Tag.AttVar)
        {
            string name = ReadCodesString(engine, codesCell);
            int atomId = AtomTable.Intern(name, permanent: false).Id;
            return engine.UnifyRegisterWithCell(0, Cell.Atom(atomId));
        }

        // First arg bound to something other than an atom. SWI coerces a
        // number/string to its text and yields its codes.
        if (SwiLenient.TryCoerce(engine, atomCell, out string coerced))
            return engine.UnifyRegisterWithHeapAt(1, BuildIntCodesList(engine, coerced));
        throw new PrologRuntimeException("type_error", "atom", engine, atomCell);
    }

    private static int BuildIntCodesList(Activation engine, string s)
        => engine.MakeTextList(s, TextKind.Codes);

    private static string ReadCodesString(Activation engine, Cell codesCell)
    {
        var sb = new StringBuilder();
        Cell listStart = Resolve(engine, codesCell);
        Cell cursor = listStart;
        if (cursor.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        // A bound non-list is type_error(list, L) before any element.
        if (cursor.Tag is not (Tag.Lis or Tag.Pstr)
            && !(cursor.Tag == Tag.Atom && cursor.AsAtomId == AtomTable.EmptyListId))
            throw new PrologRuntimeException("type_error", "list", engine, listStart);
        var guard = new SpineGuard(cursor);
        while (true)
        {
            // A packed run of codes is consumed in bulk; a chars run falls
            // through to the element loop and raises the ISO element error
            // from its own head's tag (ADR-047).
            if (cursor.Tag == Tag.Pstr && cursor.AsPstrKind == TextKind.Codes
                && cursor.AsPstrLength > 0)
            {
                sb.Append(engine.ReadPstrChain(cursor, out cursor));
                if (guard.Loops(cursor)) throw ListCursor.CyclicList(engine, listStart);
                continue;
            }
            if (!ListCursor.TryUncons(engine, cursor, out Cell rawHead, out Cell rTail)) break;
            Cell head = Resolve(engine, rawHead);
            if (head.Tag is Tag.Ref or Tag.AttVar)
                throw new PrologRuntimeException("instantiation_error");
            // An astral code appends its surrogate pair.
            Utf16Text.AppendCodePoint(sb, AtomCharBuiltins.CodeOfElement(engine, head));
            cursor = ListCursor.Resolve(engine, rTail);
            if (guard.Loops(cursor)) throw ListCursor.CyclicList(engine, listStart);
        }
        if (cursor.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (cursor.Tag != Tag.Atom || cursor.AsAtomId != AtomTable.EmptyListId)
            throw new PrologRuntimeException("type_error", "list", engine, listStart);
        return sb.ToString();
    }

    // ---------- atom_concat/3 ----------

    /// <summary><c>atom_concat(A, B, C)</c>. Supported modes:
    /// <list type="bullet">
    /// <item>(+, +, ?): A and B are atoms; C is their concatenation.</item>
    /// <item>(?, ?, +): A and/or B unbound, C is a ground atom —
    ///   enumerate every <c>(prefix, suffix)</c> split of C's name via a
    ///   runtime CP. Each backtrack moves the split one character to the
    ///   right.</item>
    /// </list></summary>
    public static bool AtomConcat(Activation engine)
    {
        Cell aCell = Resolve(engine, engine.GetRegister(0));
        Cell bCell = Resolve(engine, engine.GetRegister(1));

        if (aCell.Tag == Tag.Atom && bCell.Tag == Tag.Atom)
        {
            // §8.16.2.3.c: a bound non-atom result argument is
            // type_error(atom, A3), not a silent unification failure. An SWI
            // caller keeps SWI's compare-as-text (silent fail) for atomics.
            Cell resCell = Resolve(engine, engine.GetRegister(2));
            if (resCell.Tag is not (Tag.Ref or Tag.AttVar) && resCell.Tag != Tag.Atom
                && !(SwiLenient.IsBoundAtomic(resCell) && SwiLenient.CallerIsSwi(engine)))
                throw new PrologRuntimeException("type_error", "atom", engine, resCell);
            string aName = AtomTable.GetById(aCell.AsAtomId)?.Name ?? "";
            string bName = AtomTable.GetById(bCell.AsAtomId)?.Name ?? "";
            int newAtomId = AtomTable.Intern(aName + bName, permanent: false).Id;
            return engine.UnifyRegisterWithCell(2, Cell.Atom(newAtomId));
        }

        // Both arguments instantiated but not both atoms (a number/string in
        // concat mode): ISO §8.16.2 raises type_error(atom). SWI instead coerces
        // any atomic to text. Honour that only when the caller lives in an SWI
        // module — and only here, on the path that was going to raise anyway, so
        // the strict case pays nothing.
        if (SwiLenient.IsBoundAtomic(aCell) && SwiLenient.IsBoundAtomic(bCell)
            && SwiLenient.CallerIsSwi(engine)
            && SwiLenient.TryAtomicText(engine, aCell, out string at)
            && SwiLenient.TryAtomicText(engine, bCell, out string bt))
        {
            int id = AtomTable.Intern(at + bt, permanent: false).Id;
            return engine.UnifyRegisterWithCell(2, Cell.Atom(id));
        }

        Cell cCell = Resolve(engine, engine.GetRegister(2));
        // §8.16.2.3: a bound non-atom in A or B is type_error(atom, X)
        // with that argument as culprit, before the C-driven split.
        foreach (Cell abc in stackalloc Cell[] { aCell, bCell })
            if (abc.Tag is not (Tag.Ref or Tag.AttVar) && abc.Tag != Tag.Atom
                && !SwiLenient.IsBoundAtomic(abc))
                throw new PrologRuntimeException("type_error", "atom", engine, abc);
        if (cCell.Tag != Tag.Atom)
        {
            // ISO §8.16.2: if C is var, neither direction can drive
            // synthesis unless both A and B are atoms. If C is var and
            // either A or B is var, raise instantiation_error. If C
            // is bound to a non-atom, raise type_error(atom, C).
            if (cCell.Tag is Tag.Ref or Tag.AttVar
                && (aCell.Tag is Tag.Ref or Tag.AttVar || bCell.Tag is Tag.Ref or Tag.AttVar))
            {
                Shumway.Core.Diagnostics.ChoicePointTrace.DumpAtSite(
                    engine, "atom_concat/3 instantiation_error");
                throw new PrologRuntimeException("instantiation_error");
            }
            Shumway.Core.Diagnostics.ChoicePointTrace.DumpAtSite(
                engine, "atom_concat/3 type_error(atom)");
            // The culprit is the first argument that is bound but not an
            // atom — A, then B, then C.
            Cell culprit =
                aCell.Tag is not (Tag.Ref or Tag.AttVar) && aCell.Tag != Tag.Atom ? aCell
                : bCell.Tag is not (Tag.Ref or Tag.AttVar) && bCell.Tag != Tag.Atom ? bCell
                : cCell;
            throw new PrologRuntimeException("type_error", "atom", engine, culprit);
        }

        string cName = AtomTable.GetById(cCell.AsAtomId)?.Name ?? "";

        // Mode-directed split: a bound A or B pins the split point, so the
        // single candidate is checked directly — no choice point. Without
        // this the cursor walked every split unifying against the bound
        // argument and left a dead CP after the match — phantom
        // nondeterminism in callers that never cut (Logtalk mime_types/os).
        if (aCell.Tag is not (Tag.Ref or Tag.AttVar))
        {
            if (aCell.Tag != Tag.Atom) return false;
            string aName = AtomTable.GetById(aCell.AsAtomId)?.Name ?? "";
            if (!cName.StartsWith(aName, StringComparison.Ordinal)) return false;
            int bId = AtomTable.Intern(cName.Substring(aName.Length), permanent: false).Id;
            return engine.UnifyRegisterWithCell(1, Cell.Atom(bId));
        }
        if (bCell.Tag is not (Tag.Ref or Tag.AttVar))
        {
            if (bCell.Tag != Tag.Atom) return false;
            string bName = AtomTable.GetById(bCell.AsAtomId)?.Name ?? "";
            if (!cName.EndsWith(bName, StringComparison.Ordinal)) return false;
            int aId = AtomTable.Intern(
                cName.Substring(0, cName.Length - bName.Length), permanent: false).Id;
            return engine.UnifyRegisterWithCell(0, Cell.Atom(aId));
        }

        // Same mode analysis one step further: A and B aliased (the same
        // unbound variable, `atom_concat(X, X, aaaa)`) pins the split just as
        // firmly as a bound argument does — only the even split can match, and
        // only when the two halves are equal. One candidate, checked directly,
        // no choice point.
        if (aCell.Tag is Tag.Ref or Tag.AttVar && bCell.Tag is Tag.Ref or Tag.AttVar
            && aCell.AsHeapIndex == bCell.AsHeapIndex)
        {
            if ((cName.Length & 1) != 0) return false;
            int half = cName.Length / 2;
            if (string.CompareOrdinal(cName, 0, cName, half, half) != 0) return false;
            int halfId = AtomTable.Intern(cName[..half], permanent: false).Id;
            return engine.UnifyRegisterWithCell(0, Cell.Atom(halfId));
        }

        int returnPc = engine.BuiltinReturnPc;
        return new AtomConcatSplitCursor(cName, returnPc).Start(engine);
    }

    /// <summary>Resume state for the non-deterministic <c>atom_concat/3</c>
    /// split: the atom being split and the running split index, plus a cached
    /// resume delegate — allocated once per call, re-pushed unchanged on each
    /// backtrack (no per-split closure).</summary>
    private sealed class AtomConcatSplitCursor : IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly string _cName;
        private readonly int _returnPc;
        private int _splitIdx;
        public readonly Func<Activation, int, bool> Resume;

        public AtomConcatSplitCursor(string cName, int returnPc)
        {
            _cName = cName;
            _returnPc = returnPc;
            _splitIdx = 0;
            Resume = (e, _) => Attempt(e, isResume: true);
        }

        public bool Start(Activation engine) => Attempt(engine, isResume: false);

        private bool Attempt(Activation engine, bool isResume)
        {
            int splitIdx = _splitIdx;
            // A split point inside a surrogate pair is not a character
            // boundary: cutting there manufactured two lone-surrogate atoms
            // ('😀x' used to enumerate 4 splits instead of 3).
            while (splitIdx > 0 && splitIdx < _cName.Length
                   && char.IsLowSurrogate(_cName[splitIdx])
                   && char.IsHighSurrogate(_cName[splitIdx - 1]))
                splitIdx++;
            bool more = splitIdx < _cName.Length;
            if (more) _splitIdx = splitIdx + 1;
            // arity 3: the retry restores atom_concat/3's args.
            engine.ArmBuiltinChoicePoint(Resume, arity: 3, more, isResume);
            if (splitIdx > _cName.Length) return false;

            string a = _cName.Substring(0, splitIdx);
            string b = _cName.Substring(splitIdx);
            int aAtomId = AtomTable.Intern(a, permanent: false).Id;
            int bAtomId = AtomTable.Intern(b, permanent: false).Id;
            if (!engine.UnifyRegisterWithCell(0, Cell.Atom(aAtomId))) return false;
            if (!engine.UnifyRegisterWithCell(1, Cell.Atom(bAtomId))) return false;
            if (isResume) engine.ResumeAtReturnPc(_returnPc);
            return true;
        }
    }

    // ---------- atomic_list_concat/2,3 ----------

    /// <summary><c>'$alc_join'(+List, +Separator, ?Atom)</c> — the join
    /// direction of <c>atomic_list_concat/2,3</c> in one pass: every
    /// element's text (an atom's name, a number's canonical text) and the
    /// separator's go into one buffer, and one atom is interned. The prelude
    /// has already refused a partial list, a non-atomic element and a
    /// non-atomic separator, so those shapes cannot reach here.</summary>
    public static bool AlcJoin(Activation engine)
    {
        Cell sepCell = Resolve(engine, engine.GetRegister(1));
        if (!SwiLenient.TryAtomicText(engine, sepCell, out string sep))
            throw new PrologRuntimeException("type_error", "atomic", engine, sepCell);
        var sb = new StringBuilder();
        Cell cur = ListCursor.Resolve(engine, engine.GetRegister(0));
        var guard = new SpineGuard(cur);
        bool first = true;
        while (ListCursor.TryUncons(engine, cur, out Cell head, out Cell tail))
        {
            if (!first && sep.Length > 0) sb.Append(sep);
            first = false;
            Cell element = Resolve(engine, head);
            if (!SwiLenient.TryAtomicText(engine, element, out string text))
                throw new PrologRuntimeException("type_error", "atomic", engine, element);
            sb.Append(text);
            cur = ListCursor.Resolve(engine, tail);
            if (guard.Loops(cur)) throw ListCursor.CyclicList(engine, engine.GetRegister(0));
        }
        if (!ListCursor.IsNil(cur))
            throw new PrologRuntimeException("type_error", "list", engine, engine.GetRegister(0));
        int id = AtomTable.Intern(sb.ToString(), permanent: false).Id;
        return engine.UnifyRegisterWithCell(2, Cell.Atom(id));
    }

    /// <summary><c>'$alc_split'(+Atom, +Separator, -Parts)</c> — the split
    /// direction of <c>atomic_list_concat/3</c>: Parts are the pieces of
    /// Atom between the occurrences of Separator, left to right, each an
    /// atom, found in one scan. Both arguments must be atoms (the checks of
    /// the <c>sub_atom/5</c> scan this replaces: a number is
    /// type_error(atom, N), in any dialect); an empty separator never gets
    /// here. Without an occurrence Parts is <c>[Atom]</c>.</summary>
    public static bool AlcSplit(Activation engine)
    {
        try { return AlcSplitCore(engine); }
        catch (PrologRuntimeException e) { e.StampBuiltin("atomic_list_concat", 3); throw; }
    }

    private static bool AlcSplitCore(Activation engine)
    {
        Cell atomCell = Resolve(engine, engine.GetRegister(0));
        if (atomCell.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (atomCell.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "atom", engine, atomCell);
        Cell sepCell = Resolve(engine, engine.GetRegister(1));
        if (sepCell.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "atom", engine, sepCell);
        string text = AtomTable.GetById(atomCell.AsAtomId)?.Name ?? "";
        string sep = AtomTable.GetById(sepCell.AsAtomId)?.Name ?? "";

        var parts = new List<Cell>();
        int pos = 0;
        if (sep.Length > 0)
        {
            int at = NextOccurrence(text, sep, 0);
            while (at >= 0)
            {
                parts.Add(Cell.Atom(AtomTable.Intern(text.Substring(pos, at - pos), permanent: false).Id));
                pos = at + sep.Length;
                at = NextOccurrence(text, sep, pos);
            }
        }
        parts.Add(parts.Count == 0
            ? atomCell
            : Cell.Atom(AtomTable.Intern(text.Substring(pos), permanent: false).Id));
        return engine.UnifyRegisterWithHeapAt(2, BuildList(engine, parts));
    }

    /// <summary>The next occurrence of <paramref name="sep"/> at or after
    /// <paramref name="from"/> that starts and ends on a code-point boundary
    /// (ADR-048: a match inside a surrogate pair is not one), or -1.</summary>
    private static int NextOccurrence(string text, string sep, int from)
    {
        int at = text.IndexOf(sep, from, StringComparison.Ordinal);
        while (at >= 0 && (SplitsPair(text, at) || SplitsPair(text, at + sep.Length)))
            at = text.IndexOf(sep, at + 1, StringComparison.Ordinal);
        return at;
    }

    private static bool SplitsPair(string text, int i)
        => i > 0 && i < text.Length
           && char.IsLowSurrogate(text[i]) && char.IsHighSurrogate(text[i - 1]);

    private static int BuildList(Activation engine, List<Cell> elements)
    {
        if (elements.Count == 0)
        {
            int nilSlot = engine.AllocateHeap(1);
            engine.SetHeap(nilSlot, Cell.Atom(AtomTable.EmptyListId));
            return nilSlot;
        }
        int start = engine.AllocateHeap(2 * elements.Count + 1);
        for (int i = 0; i < elements.Count; i++)
        {
            int lisIdx = start + 2 * i;
            engine.SetHeap(lisIdx, Cell.Lis(lisIdx + 1));
            engine.SetHeap(lisIdx + 1, elements[i]);
        }
        engine.SetHeap(start + 2 * elements.Count, Cell.Atom(AtomTable.EmptyListId));
        return start;
    }

    // ---------- Helpers ----------

    private static Cell Resolve(Activation engine, Cell c)
    {
        if (c.Tag is not (Tag.Ref or Tag.AttVar)) return c;
        int addr = engine.Deref(c.AsHeapIndex);
        return engine.GetHeap(addr);
    }
}
