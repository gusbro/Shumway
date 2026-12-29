using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public static partial class MetaBuiltins
{
    /// <summary><c>'$check_partial_list'(L, Name, Arity)</c> — succeeds when
    /// L is a partial list (a variable, or a list ending in [] or a variable)
    /// and raises <c>type_error(list, L)</c> otherwise. The solutions argument
    /// of findall/bagof/setof is checked with it before the goal runs.
    /// Name/Arity is the public caller (<c>findall/3</c>, <c>bagof/3</c>, …):
    /// it is pre-stamped as the error's context indicator so the internal
    /// helper's own name never leaks into the ball.</summary>
    public static bool CheckPartialList(Activation engine)
    {
        Cell given = ResolveLocal(engine, engine.GetRegister(0));
        Cell cur = given;
        while (true)
        {
            if (cur.Tag is Tag.Ref or Tag.AttVar or Tag.Pstr) return true;
            if (cur.Tag == Tag.Atom && cur.AsAtomId == AtomTable.EmptyListId) return true;
            if (cur.Tag != Tag.Lis)
            {
                var ex = new Shumway.Core.PrologRuntimeException(
                    "type_error", "list", engine, given);
                Cell nameCell = ResolveLocal(engine, engine.GetRegister(1));
                Cell arityCell = ResolveLocal(engine, engine.GetRegister(2));
                if (nameCell.Tag == Tag.Atom && arityCell.Tag == Tag.Int)
                    ex.StampBuiltin(
                        AtomTable.GetById(nameCell.AsAtomId)?.Name ?? "?",
                        (int)arityCell.AsInt);
                throw ex;
            }
            cur = ResolveLocal(engine, engine.GetHeap(cur.AsHeapIndex + 1));
        }
    }

    /// <summary><c>'$findall_collect'(List)</c> — closes the open solution buffer
    /// and unifies <c>List</c> with the list of its solutions.</summary>
    public static bool FindallCollect(Activation engine)
    {
        var solutions = CloseSolutions(engine);
        Cell list = solutions.EmitList(engine, openTail: false, out _);
        engine.RecycleSolutions(solutions);
        return engine.UnifyRegisterWithCell(0, list);
    }

    /// <summary><c>'$findall_collect'(List, Tail)</c> — findall/4's collect:
    /// the solutions, then <c>Tail</c>.</summary>
    public static bool FindallCollectWithTail(Activation engine)
    {
        var solutions = CloseSolutions(engine);
        Cell list = solutions.EmitList(engine, openTail: true, out Cell tail);
        engine.RecycleSolutions(solutions);
        return engine.UnifyRegisterWithCell(0, list) && engine.UnifyRegisterWithCell(1, tail);
    }

    /// <summary>The solution buffer of the innermost findall/bagof/setof call in
    /// progress. A throw out of a call drops its buffer at the catch/3 that
    /// takes the ball, so the innermost one is always the caller's.</summary>
    private static SolutionBuffer OpenSolutions(Activation engine)
        => engine.TopSolutions
            ?? throw new InvalidOperationException("No findall/bagof/setof call is collecting.");

    private static SolutionBuffer CloseSolutions(Activation engine) => engine.PopSolutions();

    /// <summary><c>'$bagof_record'(Witness-Template)</c> — the bagof/setof
    /// record step. Walks the witness on the live heap to build its
    /// canonical grouping key (variable identity by deref address in
    /// first-occurrence order, so variant witnesses key identically), then
    /// copies the whole pair into the solution buffer as findall/3 copies a
    /// solution: witness/template variable sharing survives inside one
    /// solution.</summary>
    public static bool BagofRecord(Activation engine)
    {
        Cell pair = ResolveLocal(engine, engine.GetRegister(0));
        // The rewrite always passes '-'(Witness, Template).
        Cell witness = pair.Tag == Tag.Str
            ? engine.GetHeap(pair.AsHeapIndex + 1)
            : pair;
        var vars = engine.SolutionCopyVars ??= new AddressMap();
        var path = engine.SolutionKeyPath ??= new HashSet<int>();
        var sb = engine.SolutionKeyText ??= new System.Text.StringBuilder(64);
        vars.Clear();
        path.Clear();
        sb.Clear();
        AppendHeapWitnessKey(engine, witness, vars, path, sb);
        var solutions = OpenSolutions(engine);
        (solutions.Keys ??= new List<string>()).Add(sb.ToString());
        solutions.Add(engine, engine.GetRegister(0));
        return true;
    }

    /// <summary><c>'$bagof_free'(Candidates, Bound, Witness)</c> — the witness
    /// of a compiled bagof/setof whose variables may already be bound when it
    /// is called. Witness is <c>'$w'(V1..Vn)</c> over the unbound variables of
    /// Candidates that do not occur in Bound (the template and the
    /// ^-quantified terms), in first-occurrence order, or the atom
    /// <c>'$w'</c> when there are none: the free variables of the goal as
    /// instantiated at the call (ISO §7.1.1.4), not as written.</summary>
    public static bool BagofFree(Activation engine)
    {
        int roots = engine.AllocateHeap(2);
        engine.SetHeap(roots, engine.GetRegister(0));
        engine.SetHeap(roots + 1, engine.GetRegister(1));
        var boundVars = new List<int>();
        CollectVars(engine, roots + 1, new HashSet<int>(), boundVars);
        var candidateVars = new List<int>();
        CollectVars(engine, roots, new HashSet<int>(), candidateVars);
        var bound = new HashSet<int>(boundVars);
        var free = new List<int>(candidateVars.Count);
        foreach (int v in candidateVars)
        {
            if (!bound.Contains(v)) free.Add(v);
        }

        int witnessAtom = AtomTable.Intern("$w", permanent: true).Id;
        if (free.Count == 0)
            return engine.UnifyRegisterWithCell(2, Cell.Atom(witnessAtom));
        int b = engine.AllocateHeap(free.Count + 1);
        engine.SetHeap(b, Cell.Functor(FunctorTable.Intern(witnessAtom, free.Count)));
        for (int i = 0; i < free.Count; i++)
            engine.SetHeap(b + 1 + i, Cell.Ref(free[i]));
        return engine.UnifyRegisterWithCell(2, Cell.Str(b));
    }

    /// <summary>Canonical witness key, straight off the heap: unbound
    /// variables (and attvars) key by first-occurrence index of their deref
    /// address — so two witnesses that alias their variables in the same
    /// pattern produce the same key, and any other pattern a different one.
    /// Every token is delimited, so neighbouring tokens cannot collide. A
    /// revisited struct address keys as a back-reference (rational trees
    /// must not loop the walk).
    ///
    /// <para>Iterative, with an explicit work stack: a witness is user data
    /// of any depth, and a ten-thousand-element list — perfectly ordinary —
    /// overflows the C# stack in a recursive walk, which kills the process
    /// instead of raising anything catchable.</para></summary>
    private static void AppendHeapWitnessKey(
        Activation engine, Cell root, AddressMap varSlots,
        HashSet<int> onPath, System.Text.StringBuilder sb)
    {
        // A step either keys a cell (close == none) or closes the compound
        // it belongs to, lifting that address back off the cycle path.
        const char none = '\0';
        var work = engine.SolutionKeyWork ??= new List<(Cell, char, int)>(32);
        work.Clear();
        work.Add((root, none, -1));
        while (work.Count > 0)
        {
            var (cell, close, pathAddr) = work[^1];
            work.RemoveAt(work.Count - 1);
            if (close != none)
            {
                sb.Append(close);
                if (pathAddr >= 0) onPath.Remove(pathAddr);
                continue;
            }
            if (cell.Tag == Tag.Ref)
            {
                int addr = engine.Deref(cell.AsHeapIndex);
                Cell target = engine.GetHeap(addr);
                if (target.Tag is Tag.Ref or Tag.AttVar)
                {
                    if (!varSlots.TryGetValue(addr, out int refSlot))
                    {
                        refSlot = varSlots.Count;
                        varSlots.Add(addr, refSlot);
                    }
                    sb.Append('v').Append(refSlot).Append(';');
                    continue;
                }
                cell = target;
            }
            switch (cell.Tag)
            {
                case Tag.AttVar:
                {
                    int home = engine.Deref(cell.AsHeapIndex);
                    if (!varSlots.TryGetValue(home, out int slot))
                    {
                        slot = varSlots.Count;
                        varSlots.Add(home, slot);
                    }
                    sb.Append('v').Append(slot).Append(';');
                    break;
                }
                case Tag.Atom:
                    sb.Append('a').Append(cell.AsAtomId).Append(';');
                    break;
                case Tag.Int:
                    sb.Append('i').Append(cell.AsInt).Append(';');
                    break;
                case Tag.Float:
                    sb.Append('f').Append(System.BitConverter.DoubleToInt64Bits(
                        Cell.DecodeFloat(cell, engine.GetHeap(cell.FloatPairedIndex))))
                      .Append(';');
                    break;
                case Tag.BigInt:
                    sb.Append('B').Append(engine.AsBigInt(cell)).Append(';');
                    break;
                case Tag.Rational:
                    sb.Append('R').Append(engine.AsRational(cell)).Append(';');
                    break;
                case Tag.Str:
                {
                    int fIdx = cell.AsHeapIndex;
                    if (!onPath.Add(fIdx)) { sb.Append('L').Append(';'); break; }
                    var (atomId, arity) = FunctorTable.Lookup(
                        engine.GetHeap(fIdx).AsFunctorId);
                    sb.Append('c').Append(atomId).Append('/').Append(arity).Append('(');
                    work.Add((default, ')', fIdx));
                    for (int i = arity - 1; i >= 0; i--)
                        work.Add((engine.GetHeap(fIdx + 1 + i), none, -1));
                    break;
                }
                case Tag.Lis:
                case Tag.Pstr:
                {
                    // Uniform list walk — a packed list and its cons form are
                    // the same term, so they must key identically.
                    int addr = cell.Tag == Tag.Lis ? cell.AsHeapIndex : -1;
                    if (addr >= 0 && !onPath.Add(addr))
                    {
                        sb.Append('L').Append(';');
                        break;
                    }
                    if (engine.TryUnconsListLike(cell, out Cell head, out Cell tail))
                    {
                        sb.Append('[');
                        work.Add((default, ']', addr));
                        work.Add((tail, none, -1));
                        work.Add((head, none, -1));
                    }
                    else if (addr >= 0) onPath.Remove(addr);
                    break;
                }
                default:
                    sb.Append('t').Append((int)cell.Tag).Append('_')
                      .Append(cell.Payload).Append(';');
                    break;
            }
        }
    }

    /// <summary><c>'$bagof_next'(Kind, Witness-Bag)</c> — closes the open
    /// solution buffer, splits the recorded pairs into witness groups by the
    /// keys '$bagof_record' computed (linear — a hash probe per solution),
    /// and enumerates the groups on backtracking in standard order of the
    /// witness. Each group is materialised only when demanded: its pairs
    /// are copied onto the heap and every pair's witness is unified
    /// with the group representative's — which is exactly the
    /// bind-bagof-keys step, aliasing witness variables shared with the
    /// templates — so a caller that cuts after the first group never pays
    /// for the rest. The cursor holds the solution buffer, never heap
    /// addresses, so a heap collection between two groups moves nothing it
    /// relies on. Kind <c>setof</c> sorts and de-duplicates each bag;
    /// <c>bagof</c> keeps generation order. Fails when the goal produced no
    /// solutions.</summary>
    public static bool BagofNext(Activation engine)
    {
        Cell kindCell = ResolveLocal(engine, engine.GetRegister(0));
        bool sortBags = kindCell.Tag == Tag.Atom
            && AtomTable.GetById(kindCell.AsAtomId)?.Name == "setof";
        var solutions = CloseSolutions(engine);
        if (solutions.Count == 0) return false;

        var byKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var groups = new List<List<int>>();
        for (int s = 0; s < solutions.Count; s++)
        {
            string key = solutions.Keys![s];
            if (!byKey.TryGetValue(key, out List<int>? group))
            {
                group = new List<int>();
                byKey[key] = group;
                groups.Add(group);
            }
            group.Add(s);
        }

        // Standard order of the witness: emit each group's representative
        // pair once and compare witnesses with the engine comparator. The
        // emitted cells are used only within this call (builtins run
        // between safe points — no collection moves them) and then become
        // ordinary garbage.
        var reps = new Cell[groups.Count];
        for (int i = 0; i < groups.Count; i++)
            reps[i] = WitnessOf(engine, solutions.Emit(engine, groups[i][0]));
        var order = new int[groups.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        System.Array.Sort(order, (x, y) =>
            StandardOrderComparator.Compare(engine, reps[x], reps[y]));
        var ordered = new List<int>[groups.Count];
        for (int i = 0; i < order.Length; i++) ordered[i] = groups[order[i]];

        int returnPc = engine.BuiltinReturnPc;
        return IndexEnumCursor.Start(engine, ordered.Length, arity: 2, returnPc,
            (e, i) => UnifyGroup(e, solutions, ordered[i], sortBags));
    }

    private static Cell WitnessOf(Activation engine, Cell pair)
    {
        Cell d = ResolveLocal(engine, pair);
        return d.Tag == Tag.Str ? engine.GetHeap(d.AsHeapIndex + 1) : d;
    }

    private static Cell TemplateOf(Activation engine, Cell pair)
    {
        Cell d = ResolveLocal(engine, pair);
        return d.Tag == Tag.Str ? engine.GetHeap(d.AsHeapIndex + 2) : d;
    }

    /// <summary>Materialises one witness group and unifies register 1 with
    /// its <c>Witness-Bag</c> pair.</summary>
    private static bool UnifyGroup(
        Activation engine, SolutionBuffer solutions, List<int> group, bool sortBags)
    {
        Cell repPair = solutions.Emit(engine, group[0]);
        Cell witness = WitnessOf(engine, repPair);
        int witnessSlot = engine.AllocateHeap(1);
        engine.SetHeap(witnessSlot, witness);

        var bag = new List<Cell>(group.Count) { TemplateOf(engine, repPair) };
        for (int i = 1; i < group.Count; i++)
        {
            Cell p = solutions.Emit(engine, group[i]);
            // bind_bagof_keys: aliasing this pair's witness into the shared
            // one also aliases the witness variables its template shares.
            // Variant witnesses always unify.
            int slot = engine.AllocateHeap(1);
            engine.SetHeap(slot, WitnessOf(engine, p));
            if (!engine.Unify(witnessSlot, slot)) return false;
            bag.Add(TemplateOf(engine, p));
        }

        if (sortBags)
        {
            bag.Sort((x, y) => StandardOrderComparator.Compare(engine, x, y));
            int write = 1;
            for (int read = 1; read < bag.Count; read++)
                if (StandardOrderComparator.Compare(engine, bag[read], bag[write - 1]) != 0)
                    bag[write++] = bag[read];
            if (write < bag.Count) bag.RemoveRange(write, bag.Count - write);
        }

        Cell list = Cell.Atom(AtomTable.EmptyListId);
        for (int i = bag.Count - 1; i >= 0; i--)
        {
            int cons = engine.AllocateHeap(2);
            engine.SetHeap(cons, bag[i]);
            engine.SetHeap(cons + 1, list);
            list = Cell.Lis(cons);
        }

        int fid = FunctorTable.Intern(AtomTable.Intern("-", permanent: true).Id, 2);
        int str = engine.AllocateHeap(3);
        engine.SetHeap(str, Cell.Functor(fid));
        engine.SetHeap(str + 1, engine.GetHeap(witnessSlot));
        engine.SetHeap(str + 2, list);
        return engine.UnifyRegisterWithCell(1, Cell.Str(str));
    }

    /// <summary>Reads the term currently bound in <c>X[<paramref name="regIdx"/>]</c>
    /// as an AST <see cref="Term"/>. Wraps the register's cell on the heap
    /// briefly so the existing <see cref="TermReader.Materialize"/> can do its
    /// REF-chasing work uniformly — for atomic registers this costs one
    /// throwaway heap cell.</summary>
    private static Term MaterializeRegister(Activation engine, int regIdx)
    {
        int slot = engine.AllocateHeap(1);
        engine.SetHeap(slot, engine.GetRegister(regIdx));
        return TermReader.Materialize(engine, slot);
    }

    /// <summary>The register's term for the clause store: packed text stays
    /// packed (<see cref="TermReader.MaterializeForClause"/>).</summary>
    private static Term MaterializeClauseRegister(Activation engine, int regIdx)
    {
        int slot = engine.AllocateHeap(1);
        engine.SetHeap(slot, engine.GetRegister(regIdx));
        return TermReader.MaterializeForClause(engine, slot);
    }

    /// <summary><c>'$tbl_seen'/1</c> — succeeds, recording the
    /// argument, the first time it is called with a given (structurally
    /// canonicalised) ground term; fails on every later call with an
    /// equal term. The tabling driver uses it as an O(1) duplicate-answer
    /// test, which is what makes the semi-naive fixpoint sub-quadratic —
    /// the alternative, scanning the asserted answers, is O(n) per check.</summary>
    public static bool TableSeen(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "'$tbl_seen'/1 requires a PrologEngine host.");
        return host.RegisterTablingKey(TablingKey(engine));
    }

    /// <summary><c>'$tbl_seen_clear'/0</c> — empties the
    /// engine's tabling key set, so a later re-derivation of a subgoal is
    /// not deduplicated against answers from before a table invalidation.</summary>
    public static bool TableSeenClear(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "'$tbl_seen_clear'/0 requires a PrologEngine host.");
        host.ClearTablingKeys();
        return true;
    }

    /// <summary><c>'$tbl_enter'/0</c>, <c>'$tbl_leave'/0</c> — around the run
    /// of a fixpoint; they nest.</summary>
    public static bool TableEnter(Activation engine)
    {
        TablingHost(engine).Tabling.Enter(engine);
        return true;
    }

    public static bool TableLeave(Activation engine)
    {
        TablingHost(engine).Tabling.Leave(engine);
        return true;
    }

    /// <summary><c>'$tbl_start'/0</c>, <c>'$tbl_stop'/0</c>,
    /// <c>'$tbl_is_running'/0</c> — whether the tables are being filled: a
    /// tabled call then registers its subgoal and reads what there is.</summary>
    public static bool TableStart(Activation engine) => TablingHost(engine).Tabling.Running = true;

    public static bool TableStop(Activation engine)
    {
        TablingHost(engine).Tabling.Running = false;
        return true;
    }

    public static bool TableIsRunning(Activation engine) => TablingHost(engine).Tabling.Running;

    /// <summary><c>'$tbl_abandoned'(-Depth)</c> — succeeds when a fixpoint was
    /// left before its end, with the number of those still running.</summary>
    public static bool TableAbandoned(Activation engine)
        => TablingHost(engine).Tabling.IsAbandoned(engine, out int depth)
            && engine.UnifyRegisterWithCell(0, Cell.Int(depth));

    /// <summary><c>'$tbl_reset'/0</c> — its tables were discarded.</summary>
    public static bool TableReset(Activation engine)
    {
        TablingHost(engine).Tabling.Reset();
        return true;
    }

    /// <summary><c>'$tbl_base_enter'(+Key)</c>, <c>'$tbl_base_leave'/0</c> —
    /// around the run of a subgoal's base clauses; they nest.</summary>
    public static bool TableBaseEnter(Activation engine)
    {
        TablingHost(engine).Tabling.EnterBase(engine, TablingKey(engine));
        return true;
    }

    public static bool TableBaseLeave(Activation engine)
    {
        TablingHost(engine).Tabling.LeaveBase(engine);
        return true;
    }

    /// <summary><c>'$tbl_base_lost'(+Key)</c> — succeeds when the run of the
    /// subgoal's base clauses was left before its end.</summary>
    public static bool TableBaseLost(Activation engine)
    {
        TablingRun tabling = TablingHost(engine).Tabling;
        return tabling.AnyBaseLost() && tabling.IsBaseLost(TablingKey(engine));
    }

    /// <summary><c>'$tbl_base_clear'/0</c> — every table was discarded.</summary>
    public static bool TableBaseClear(Activation engine)
    {
        TablingHost(engine).Tabling.ClearLostBases();
        return true;
    }

    private static string TablingKey(Activation engine)
    {
        var sb = new System.Text.StringBuilder();
        Canonicalize(MaterializeRegister(engine, 0), sb, new Dictionary<string, int>());
        return sb.ToString();
    }

    private static PrologEngine TablingHost(Activation engine)
        => engine.Host as PrologEngine
            ?? throw new InvalidOperationException("tabling requires a PrologEngine host.");

    /// <summary><c>'$tbl_solve_complete'(+Goal)</c> — succeeds
    /// iff <paramref name="Goal"/> has at least one solution when run to a
    /// <em>complete</em> tabled evaluation. It runs in a sub-engine whose
    /// table is first abolished, so the negated subgoal's fixpoint is
    /// computed in full and in isolation — which is what makes <c>\+</c>
    /// over a tabled goal sound for a stratified program.</summary>
    public static bool TableSolveComplete(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException(
                "'$tbl_solve_complete'/1 requires a PrologEngine host.");
        Term goal = MaterializeRegister(engine, 0);
        Term wrapped = new CompoundTerm(",",
            new[] { (Term)new AtomTerm("abolish_all_tables"), goal });
        var sub = host.CreateSubEngine();
        foreach (var _ in sub.QueryAll(wrapped))
            return true;
        return false;
    }

    /// <summary>Appends a structurally faithful, injective encoding of a
    /// term to <paramref name="sb"/> — length-prefixed names so no two
    /// distinct terms can collide. Variables are encoded by first-occurrence
    /// index (tracked in <paramref name="vars"/>), so the encoding is
    /// invariant under variable renaming: two variant non-ground answers
    /// (e.g. <c>p(X)</c> and <c>p(Y)</c>) canonicalise to the same string
    /// and the tabling driver deduplicates them as one answer.
    ///
    /// <para>Iterative: a tabled answer is user data of any depth, and a
    /// recursive encoding overflowed the C# stack — which kills the process,
    /// not the query — on an answer holding a list of some ten thousand
    /// elements. A null entry closes the compound above it.</para></summary>
    private static void Canonicalize(
        Term root, System.Text.StringBuilder sb, Dictionary<string, int> vars)
    {
        var work = new List<Term?>(32) { root };
        while (work.Count > 0)
        {
            Term? t = work[^1];
            work.RemoveAt(work.Count - 1);
            switch (t)
            {
                case null:
                    sb.Append(')');
                    break;
                case VarTerm v:
                    if (!vars.TryGetValue(v.Name, out int vid))
                    {
                        vid = vars.Count;
                        vars[v.Name] = vid;
                    }
                    sb.Append('v').Append(vid).Append('.');
                    break;
                case AtomTerm a:
                    sb.Append('a').Append(a.Name.Length).Append('_').Append(a.Name);
                    break;
                case IntTerm i:
                    sb.Append('i').Append(i.Value).Append('.');
                    break;
                case CompoundTerm c:
                    sb.Append('c').Append(c.Functor.Length).Append('_').Append(c.Functor)
                      .Append('/').Append(c.Args.Length).Append('(');
                    work.Add(null);
                    for (int k = c.Args.Length - 1; k >= 0; k--) work.Add(c.Args[k]);
                    break;
                default:
                    string s = t.ToString() ?? "";
                    sb.Append('o').Append(s.Length).Append('_').Append(s);
                    break;
            }
        }
    }

}
