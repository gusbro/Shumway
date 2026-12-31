using System.Collections.Generic;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>ADR-077: the tables of an engine and the evaluation in progress.
///
/// <para>A subgoal is a tabled predicate and a variant of a call. Its answers
/// are a list that only grows. The generators that are running are a stack;
/// those that depend on each other are a component, whose oldest is its
/// leader and runs rounds until one adds nothing.</para>
///
/// <para>A generator runs in a pass. A tabled call under <c>d</c> marked
/// negations of a generator of pass <c>j</c> is of pass <c>j - d</c>: a
/// negation reads the table of the pass before, which is complete. A
/// component that read nothing of another pass is the same in every pass and
/// its tables are final. The generator at the bottom of an evaluation that
/// ends depending on the pass runs the passes 1, 2, ... until two of the same
/// parity agree: the odd ones are what is true, the even ones what is true or
/// undefined.</para></summary>
internal sealed class TableSpace : IExternalTrailTarget
{
    internal enum Role { Complete, Generate, Consume, None }

    /// <summary>What a round's end asks of the generator's clause.</summary>
    internal enum Next { Done, Again, Passes }

    internal sealed class Entry
    {
        public string Predicate = "";
        public string Name = "";
        public int Arity;
        public string Key = "";
        /// <summary>The table every pass reads: of a component that did not
        /// depend on the pass, or what the passes came to.</summary>
        public Subgoal? Final;
        /// <summary>The tables by pass, while an evaluation needs them.</summary>
        public Dictionary<int, Subgoal>? Passes;
        /// <summary>A table of some pass depends on the pass.</summary>
        public bool PassKnown;
        /// <summary>The tables of it that are not complete.</summary>
        public int Running;
        /// <summary>The call and the goal that runs its clauses, for the
        /// passes to evaluate it again.</summary>
        public SolutionBuffer? Call;
    }

    internal sealed class Subgoal
    {
        public int Id;
        public Entry Entry = null!;
        public int Pass;
        public readonly SolutionBuffer Answers = new();
        /// <summary>The variants answered, and in the order of the answers.</summary>
        public HashSet<string>? Seen = new();
        public List<string>? Order = new();
        /// <summary>Which of the answers hold constrained variables: those
        /// are stored as <c>Answer-Goals</c>, with the constraints as goals
        /// to call when the answer is read. In order.</summary>
        public List<int>? Constrained;
        /// <summary>Of a final table: the answers that are neither true nor
        /// false, and which of them are constrained.</summary>
        public SolutionBuffer? Undefined;
        public List<int>? UndefinedConstrained;
        /// <summary>Some answer of it is constrained.</summary>
        public bool HasConstrained => Constrained is not null || UndefinedConstrained is not null;
        public bool Complete;
        /// <summary>Its place among the running generators, or -1.</summary>
        public int StackIndex = -1;
        /// <summary>The lowest place a generator it depends on has: its own
        /// while it runs and depends on nothing below; its leader's once it
        /// left the stack incomplete.</summary>
        public int Link;
        /// <summary>It, or a subgoal it called, gained an answer this round.</summary>
        public bool Changed;
        /// <summary>A consumer read its table, or a member's, this round:
        /// only then can an answer of the round have been missed.</summary>
        public bool Read;
        /// <summary>When its clauses last started to run.</summary>
        public long RoundStart;
        /// <summary>The subgoals that left the stack incomplete under it.</summary>
        public HashSet<Subgoal>? Members;
        public Activation? Owner;
        /// <summary>It read a table of another pass, or one that did.</summary>
        public bool PassDependent;
        /// <summary>The marked negations open when its round began.</summary>
        public int DepthBase;
        /// <summary>The aggregates open when its round began.</summary>
        public int Aggregates;
        /// <summary>The predicate in whose evaluation an aggregate read it
        /// while it depended on the pass.</summary>
        public Entry? AggregatedBy;
        /// <summary>Of a pass before the first: it read a table that stands
        /// for every answer, so it stands for every answer too.</summary>
        public bool ForcedRead, Forced;
    }

    private sealed class Driver
    {
        public Entry Root = null!;
        public Activation Owner = null!;
        public int Pass;
        public int Stable;
        public readonly Queue<(int Pass, Entry Entry)> Pending = new();
    }

    private const int AliveKey = 0, DriverKey = 1, DepthKey = 2;

    private readonly Dictionary<string, Entry> _byKey = new();
    private readonly Dictionary<string, HashSet<Entry>> _byPredicate = new();
    private readonly Dictionary<int, Subgoal> _byId = new();
    private readonly List<Subgoal> _stack = new();
    // The entries that have tables of a pass.
    private readonly HashSet<Entry> _passEntries = new();
    // The ids of tables of a pass that now name what the passes came to.
    private readonly List<int> _forwarded = new();
    private long _serial;
    private int _nextId = 1;
    // The depth backtracking has not undone: below the stack's, the generators
    // above it were left by an error or with their query.
    private int _alive;
    // The marked negations open. Only differences are read.
    private int _negDepth;
    // The depths whose negation is to fail whatever its goal does: it read,
    // in a pass before the first, a table that stands for every answer.
    private readonly HashSet<int> _forced = new();
    // The deepest negation a table of a pass was read under.
    private int _maxDepth;
    private Driver? _driver;

    /// <summary>The tabled predicates the texts loaded so far declare, by
    /// functor: a negation over one of them is compiled as a marked one.</summary>
    public readonly HashSet<int> Declared = new();

    /// <summary>The same, with the module of the text that declared each.</summary>
    public readonly HashSet<(string Module, int Functor)> DeclaredIn = new();

    /// <summary>The tabled predicates, by module, that have the clause that
    /// calls the evaluation.</summary>
    public readonly HashSet<(string Module, int Functor)> Driven = new();

    /// <summary>The functor a tabled predicate's clauses are kept under.</summary>
    public static int KeptFunctor(int functor)
    {
        if (KeptOf.TryGetValue(functor, out int known)) return known;
        var (atomId, arity) = FunctorTable.Lookup(functor);
        int kept = FunctorTable.Intern(
            AtomTable.Intern(GeneratedNames.TableBase + AtomTable.GetById(atomId)!.Name, permanent: true).Id, arity);
        KeptOf[functor] = kept;
        return kept;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> KeptOf = new();

    /// <summary>True for the functor a tabled predicate's clauses are kept under.</summary>
    public static bool IsKeptFunctor(int functor)
        => AtomTable.GetById(FunctorTable.Lookup(functor).AtomId)?.Name
            .StartsWith(GeneratedNames.TableBase, System.StringComparison.Ordinal) == true;

    /// <summary>The functor of the tabled predicate whose clauses
    /// <paramref name="kept"/> holds, or -1 for any other functor.</summary>
    public static int TabledOfKept(int kept)
    {
        var (atomId, arity) = FunctorTable.Lookup(kept);
        string? name = AtomTable.GetById(atomId)?.Name;
        if (name is null || !name.StartsWith(GeneratedNames.TableBase, System.StringComparison.Ordinal)) return -1;
        return FunctorTable.Intern(
            AtomTable.Intern(name.Substring(GeneratedNames.TableBase.Length), permanent: true).Id, arity);
    }

    /// <summary>The keys of the dynamic predicates that hold the clauses of
    /// a tabled predicate: one that is dynamic and tabled is the clause that
    /// calls the evaluation under its own name, and a dynamic predicate
    /// under its kept name, which the database builtins work on.</summary>
    public readonly HashSet<int> KeptDynamics = new();

    /// <summary>A read outside any evaluation takes the undefined answers of
    /// a table with the true ones (<c>well_founded/2</c>).</summary>
    public bool ReadOver;

    public int Count => _byKey.Count;

    public Subgoal? Find(int id) => _byId.TryGetValue(id, out var s) ? s : null;

    private Subgoal? Top(Activation engine)
        => _stack.Count > 0 && ReferenceEquals(_stack[^1].Owner, engine) ? _stack[^1] : null;

    // ----- a call -----

    /// <summary>The table a call reads or fills, and what the call is. Null
    /// with <see cref="Role.None"/>: the call has no answer.</summary>
    public Subgoal? Open(Activation engine, string predicate, string name, int arity, string key,
        out Role role)
    {
        Recover(engine);
        Subgoal? top = Top(engine);
        if (_stack.Count == 0)
        {
            // Nothing runs: what an evaluation that was left kept is no table.
            if (_driver is not null || _passEntries.Count > 0 || _forwarded.Count > 0)
            {
                _driver = null;
                DropPassTables(forward: false);
            }
            if (_stale.Count > 0) DropStale();
        }
        while (true)
        {
            if (!_byKey.TryGetValue(key, out var entry))
            {
                entry = new Entry { Predicate = predicate, Name = name, Arity = arity, Key = key };
                _byKey[key] = entry;
                if (!_byPredicate.TryGetValue(predicate, out var own))
                    _byPredicate[predicate] = own = new HashSet<Entry>();
                own.Add(entry);
            }
            if (entry.Final is { } final)
            {
                role = Role.Complete;
                return final;
            }
            // A query started inside the evaluation of another one.
            if (top is null && _stack.Count > 0 && entry.Passes is not null)
                throw InAnotherQuery(entry);
            int depth = top is null ? 0 : _negDepth - top.DepthBase;
            int pass = top is null ? 0 : top.Pass - depth;
            if (depth > _maxDepth && (entry.PassKnown || entry.Running > 0)) _maxDepth = depth;
            if (entry.Passes is not null && entry.Passes.TryGetValue(pass, out var s))
            {
                if (s.Complete)
                {
                    role = Role.Complete;
                    return s;
                }
                Subgoal? gen = s.StackIndex >= 0 ? s : s.Link < _stack.Count ? _stack[s.Link] : null;
                if (gen is null)
                {
                    // Its leader is gone: what it has is no table.
                    Remove(s);
                    continue;
                }
                if (top is null || !ReferenceEquals(gen.Owner, engine)) throw InAnotherQuery(entry);
                if (engine.SolutionsInProgress > gen.Aggregates)
                    throw AggregateInALoop(gen.Entry, top.Entry);
                if (gen.StackIndex < top.Link) top.Link = gen.StackIndex;
                gen.Read = true;
                role = s.StackIndex >= 0 || s.RoundStart > gen.RoundStart ? Role.Consume : Role.Generate;
                return s;
            }
            // An aggregate between a table that is being evaluated and a call
            // of its subgoal in another pass: a loop through both.
            if (entry.Running > 0 && entry.Passes is not null)
                foreach (Subgoal other in entry.Passes.Values)
                    if (other.StackIndex >= 0 && engine.SolutionsInProgress > other.Aggregates)
                        throw AggregateInALoop(other.Entry, top?.Entry ?? entry);
            // A subgoal of the recursion through negation, in a pass before
            // the first: nothing is true yet (odd), or everything may be (even).
            if (pass < 0 && (entry.PassKnown || entry.Running > 0))
            {
                top!.PassDependent = true;
                if ((pass & 1) == 0) Force(top, depth);
                role = Role.None;
                return null;
            }
            role = Role.Generate;
            return Create(entry, pass);
        }
    }

    private Subgoal Create(Entry entry, int pass)
    {
        var s = new Subgoal { Id = _nextId++, Entry = entry, Pass = pass };
        if (entry.Passes is null)
        {
            entry.Passes = new Dictionary<int, Subgoal>();
            _passEntries.Add(entry);
        }
        entry.Passes[pass] = s;
        entry.Running++;
        _byId[s.Id] = s;
        return s;
    }

    private void Force(Subgoal top, int depth)
    {
        _forced.Add(_negDepth);
        if (depth == 0) top.ForcedRead = true;
    }

    // ----- a read -----

    /// <summary>What the cursor of <paramref name="s"/> reads: whether it
    /// takes the undefined answers too, and whether a cut may not remove the
    /// read.</summary>
    public void Read(Activation engine, Subgoal s, out bool over, out bool guarded)
    {
        over = false;
        guarded = false;
        Subgoal? top = Top(engine);
        int depth = top is null ? 0 : _negDepth - top.DepthBase;
        if (ReferenceEquals(s.Entry.Final, s))
        {
            if (s.Undefined is null) return;
            if (top is null)
            {
                over = ReadOver;
                return;
            }
            if (engine.SolutionsInProgress > top.Aggregates)
                throw AggregateOverUndefined(top.Entry, s.Entry);
            if (depth > _maxDepth) _maxDepth = depth;
            top.PassDependent = true;
            over = ((top.Pass - depth) & 1) == 0;
            guarded = depth == 0;
            return;
        }
        if (top is null) return;
        guarded = depth == 0;
        if (s.Complete)
        {
            top.PassDependent = true;
            if (engine.SolutionsInProgress > top.Aggregates) s.AggregatedBy ??= top.Entry;
        }
        if (s.Forced) Force(top, depth);
    }

    /// <summary>Whether a cut that removes a read of <paramref name="s"/>
    /// started before it was final still removes answers the evaluation has
    /// to read.</summary>
    public bool StillOpen(Subgoal s) => !ReferenceEquals(s.Entry.Final, s) || s.Undefined is not null;

    public static PrologRuntimeException CutOver(Subgoal s)
        => new("permission_error", "cut,incomplete_table", (object)Indicator(s.Entry));

    private static Term Indicator(Entry e)
        => new CompoundTerm("/", new Term[] { new AtomTerm(e.Name), new IntTerm(e.Arity) });

    private static PrologRuntimeException Pair(string detail, Entry evaluated, Entry read)
        => new("permission_error", detail,
            (object)new CompoundTerm("-", new[] { Indicator(evaluated), Indicator(read) }));

    private static PrologRuntimeException AggregateInALoop(Entry evaluated, Entry read)
        => Pair("aggregate,incomplete_table", evaluated, read);

    private static PrologRuntimeException AggregateOverUndefined(Entry evaluated, Entry read)
        => Pair("aggregate,undefined_table", evaluated, read);

    private static PrologRuntimeException InAnotherQuery(Entry entry)
        => new("permission_error", "access,incomplete_table", (object)Indicator(entry));

    // ----- a round -----

    /// <summary>The generator of <paramref name="s"/> starts a round.</summary>
    public void BeginRound(Activation engine, Subgoal s)
    {
        if (s.StackIndex < 0)
        {
            s.StackIndex = _stack.Count;
            s.Owner = engine;
            _stack.Add(s);
            SetAlive(engine, _stack.Count);
        }
        s.Link = s.StackIndex;
        s.Changed = false;
        s.Read = false;
        s.RoundStart = ++_serial;
        s.DepthBase = _negDepth;
        s.Aggregates = engine.SolutionsInProgress;
    }

    /// <summary>Adds an answer; false for a variant of one already there.
    /// A constrained one is <c>Answer-Goals</c>.</summary>
    public bool Add(Activation engine, Subgoal s, string variant, Cell answer, bool constrained = false)
    {
        if (s.Complete || s.Seen is null || !s.Seen.Add(variant)) return false;
        if (constrained) (s.Constrained ??= new List<int>()).Add(s.Answers.Count);
        s.Order!.Add(variant);
        s.Answers.Add(engine, answer);
        s.Changed = true;
        return true;
    }

    /// <summary>The generator of <paramref name="s"/> ended a round.
    /// <paramref name="call"/> is the call and the goal of its clauses.</summary>
    public Next EndRound(Activation engine, Subgoal s, Cell call)
    {
        if (s.StackIndex < 0 || s.StackIndex != _stack.Count - 1) return Next.Done;
        if (s.Link == s.StackIndex)
        {
            // A round that read no table of the component missed nothing.
            if (s.Changed && s.Read) return Next.Again;
            bool dependent = s.PassDependent, forced = s.ForcedRead;
            if (s.Members is not null)
                foreach (Subgoal m in s.Members)
                {
                    dependent |= m.PassDependent;
                    forced |= m.ForcedRead;
                }
            if (dependent) Keep(engine, s.Entry, call);
            Pop(engine, s);
            Finish(s, dependent, forced);
            if (s.Members is not null)
                foreach (Subgoal m in s.Members) Finish(m, dependent, forced);
            s.Members = null;
            if (!dependent) return Next.Done;
            if (Top(engine) is { } below)
            {
                below.PassDependent = true;
                return Next.Done;
            }
            // The bottom of the evaluation: of the first pass, it runs the
            // others; of another, the passes are running it.
            if (s.Pass != 0) return Next.Done;
            if (_driver is not null || _stack.Count > 0) throw InAnotherQuery(s.Entry);
            engine.TrailExternal(this, DriverKey, Cell.Int(0), true);
            _driver = new Driver { Root = s.Entry, Owner = engine };
            return Next.Passes;
        }
        // It depends on a generator below: it leaves incomplete, and what it
        // found goes up to the one that called it. The passes may have to
        // evaluate it again.
        Keep(engine, s.Entry, call);
        Pop(engine, s);
        Subgoal parent = _stack[^1];
        if (s.Link < parent.Link) parent.Link = s.Link;
        parent.Changed |= s.Changed;
        parent.PassDependent |= s.PassDependent;
        parent.ForcedRead |= s.ForcedRead;
        parent.Members ??= new HashSet<Subgoal>();
        parent.Members.Add(s);
        if (s.Members is not null)
        {
            foreach (Subgoal m in s.Members)
            {
                m.Link = s.Link;
                parent.Members.Add(m);
            }
            s.Members = null;
        }
        return Next.Done;
    }

    private static void Keep(Activation engine, Entry entry, Cell call)
    {
        if (entry.Call is not null) return;
        entry.Call = new SolutionBuffer();
        entry.Call.Add(engine, call);
    }

    private void Finish(Subgoal s, bool dependent, bool forced)
    {
        if (s.Complete) return;
        s.Complete = true;
        s.StackIndex = -1;
        s.Owner = null;
        s.Entry.Running--;
        if (dependent)
        {
            s.Entry.PassKnown = true;
            s.Forced = forced && s.Pass < 0 && (s.Pass & 1) == 0;
            return;
        }
        // The same in every pass.
        s.Seen = null;
        s.Order = null;
        Entry entry = s.Entry;
        entry.Final = s;
        if (entry.Passes is not { } passes || !passes.TryGetValue(s.Pass, out var now) || !ReferenceEquals(now, s))
            return;
        passes.Remove(s.Pass);
        if (passes.Count > 0) return;
        entry.Passes = null;
        entry.PassKnown = false;
        entry.Call = null;
        _passEntries.Remove(entry);
    }

    private void Pop(Activation engine, Subgoal s)
    {
        _stack.RemoveAt(_stack.Count - 1);
        s.StackIndex = -1;
        s.Owner = null;
        SetAlive(engine, _stack.Count);
    }

    // ----- the passes -----

    /// <summary>What the generator at the bottom evaluates next: a subgoal
    /// of a pass, with its call. Null when the passes agree: the tables are
    /// then final.</summary>
    public Subgoal? PassStep(Activation engine, out SolutionBuffer? call)
    {
        call = null;
        if (_driver is not { } d || !ReferenceEquals(d.Owner, engine)) return null;
        while (true)
        {
            while (d.Pending.Count > 0)
            {
                var (pass, entry) = d.Pending.Dequeue();
                if (entry.Final is not null || entry.Call is null
                    || entry.Passes is null || entry.Passes.ContainsKey(pass)) continue;
                call = entry.Call;
                return Create(entry, pass);
            }
            if (d.Pass >= 2)
            {
                // Every table of two passes back has its table of this one,
                // and they hold the same answers.
                bool same = true;
                foreach (Entry entry in _passEntries)
                {
                    if (entry.Final is not null || entry.Passes is null
                        || !entry.Passes.TryGetValue(d.Pass - 2, out var before) || !before.Complete) continue;
                    if (!entry.Passes.TryGetValue(d.Pass, out var now))
                    {
                        if (entry.Call is not null) d.Pending.Enqueue((d.Pass, entry));
                    }
                    else if (!now.Complete || !now.Seen!.SetEquals(before.Seen!)) same = false;
                }
                if (d.Pending.Count > 0) continue;
                d.Stable = same ? d.Stable + 1 : 0;
                if (d.Stable >= (_maxDepth > 1 ? _maxDepth : 1))
                {
                    Settle(engine, d);
                    return null;
                }
            }
            d.Pass++;
            d.Pending.Enqueue((d.Pass, d.Root));
        }
    }

    // The passes agree: the odd one of the last two is what is true, the even
    // one what is true or undefined.
    private void Settle(Activation engine, Driver d)
    {
        int truePass = (d.Pass & 1) == 1 ? d.Pass : d.Pass - 1;
        int overPass = (d.Pass & 1) == 1 ? d.Pass - 1 : d.Pass;
        PrologRuntimeException? error = null;
        var settled = new List<Entry>();
        foreach (Entry entry in _passEntries)
        {
            if (entry.Final is not null || entry.Passes is null) continue;
            if (!entry.Passes.TryGetValue(truePass, out var t) || !t.Complete
                || !entry.Passes.TryGetValue(overPass, out var u) || !u.Complete) continue;
            SolutionBuffer? undefined = null;
            int nextConstrained = 0;
            for (int i = 0; i < u.Order!.Count; i++)
            {
                bool constrained = u.Constrained is { } cs && nextConstrained < cs.Count && cs[nextConstrained] == i;
                if (constrained) nextConstrained++;
                if (t.Seen!.Contains(u.Order[i])) continue;
                undefined ??= new SolutionBuffer();
                if (constrained) (t.UndefinedConstrained ??= new List<int>()).Add(undefined.Count);
                undefined.Add(engine, u.Answers.Emit(engine, i));
            }
            if (undefined is not null && error is null)
                foreach (Subgoal pass in entry.Passes.Values)
                    if (pass.AggregatedBy is { } by) error = AggregateOverUndefined(by, entry);
            t.Undefined = undefined;
            t.Seen = null;
            t.Order = null;
            t.Forced = false;
            entry.Final = t;
            settled.Add(entry);
        }
        // An aggregate read answers that turned out undefined: nothing of
        // this evaluation is a table.
        if (error is not null)
            foreach (Entry entry in settled) entry.Final = null;
        DropPassTables(forward: true);
        _driver = null;
        if (error is not null) throw error;
    }

    // Removes the tables of every pass. The id of one names, from now on,
    // what the passes came to, for the call that holds it.
    private void DropPassTables(bool forward)
    {
        foreach (int id in _forwarded) _byId.Remove(id);
        _forwarded.Clear();
        foreach (Entry entry in _passEntries)
        {
            if (entry.Passes is not null)
                foreach (Subgoal s in entry.Passes.Values)
                {
                    if (ReferenceEquals(entry.Final, s)) continue;
                    if (forward && entry.Final is { } final)
                    {
                        _byId[s.Id] = final;
                        _forwarded.Add(s.Id);
                    }
                    else _byId.Remove(s.Id);
                }
            entry.Passes = null;
            entry.PassKnown = false;
            entry.Running = 0;
            entry.Call = null;
            if (entry.Final is null) Forget(entry);
        }
        _passEntries.Clear();
        _forced.Clear();
        _maxDepth = 0;
    }

    // ----- marked negation -----

    /// <summary>A marked negation starts.</summary>
    public void EnterNegation(Activation engine)
    {
        engine.TrailExternal(this, DepthKey, Cell.Int(_negDepth), true);
        _negDepth++;
        _forced.Remove(_negDepth);
    }

    /// <summary>The goal of the negation that is open succeeded.</summary>
    public void NegationHeld() => _forced.Remove(_negDepth);

    /// <summary>The goal of the negation that was just left failed: whether
    /// the negation is to fail all the same.</summary>
    public bool NegationForced() => _forced.Remove(_negDepth + 1);

    // ----- what is left behind -----

    private void SetAlive(Activation engine, int depth)
    {
        engine.TrailExternal(this, AliveKey, Cell.Int(_alive), true);
        _alive = depth;
    }

    public void RestoreExternal(int key, Cell oldValue, bool hadValue)
    {
        if (key == AliveKey) _alive = (int)oldValue.AsInt;
        else if (key == DepthKey) _negDepth = (int)oldValue.AsInt;
        else _driver = null;
    }

    // Generators above the depth that is alive were left before their round
    // ended. They and the subgoals that are incomplete under them are no tables.
    private void Recover(Activation engine)
    {
        if (_stack.Count == 0 || _alive >= _stack.Count) return;
        if (!ReferenceEquals(_stack[^1].Owner, engine)) return;
        Abandon(_alive < 0 ? 0 : _alive);
        _alive = _stack.Count;
    }

    /// <summary>The query of <paramref name="engine"/> is over: the generators
    /// it left running are abandoned, and the passes it was running.</summary>
    public void ActivationEnded(Activation engine)
    {
        if (_driver is { } d && ReferenceEquals(d.Owner, engine)) _driver = null;
        int keep = _stack.Count;
        while (keep > 0 && ReferenceEquals(_stack[keep - 1].Owner, engine)) keep--;
        if (keep == _stack.Count) return;
        Abandon(keep);
        _alive = _stack.Count;
    }

    private void Abandon(int depth)
    {
        var gone = new List<Subgoal>();
        foreach (Entry entry in _passEntries)
            if (entry.Passes is not null)
                foreach (Subgoal s in entry.Passes.Values)
                    if (!s.Complete && (s.StackIndex >= depth || (s.StackIndex < 0 && s.Link >= depth)))
                        gone.Add(s);
        foreach (Subgoal s in gone) Remove(s);
        _stack.RemoveRange(depth, _stack.Count - depth);
    }

    private void Remove(Subgoal s)
    {
        _byId.Remove(s.Id);
        s.StackIndex = -1;
        Entry entry = s.Entry;
        if (entry.Passes is not { } passes || !passes.TryGetValue(s.Pass, out var now) || !ReferenceEquals(now, s))
            return;
        passes.Remove(s.Pass);
        if (!s.Complete) entry.Running--;
        if (passes.Count > 0) return;
        entry.Passes = null;
        entry.PassKnown = false;
        _passEntries.Remove(entry);
        if (entry.Final is null) Forget(entry);
    }

    private void Forget(Entry entry)
    {
        _byKey.Remove(entry.Key);
        if (_byPredicate.TryGetValue(entry.Predicate, out var own) && own.Remove(entry) && own.Count == 0)
            _byPredicate.Remove(entry.Predicate);
    }

    // ----- clauses that change (ADR-077, section 8) -----

    // The tabled predicates whose tables a change of a dynamic predicate
    // empties, by the dynamic's key; those that reach code whose text the
    // engine does not have, which any change empties; and, by predicate, the
    // tabled ones that call it.
    private readonly Dictionary<int, HashSet<string>> _watch = new();
    private readonly HashSet<string> _opaque = new();
    private readonly Dictionary<string, HashSet<string>> _dependents = new();
    private readonly HashSet<string> _reachKnown = new();
    private readonly HashSet<int> _knownDynamics = new();
    // Marked: its tables are emptied when no evaluation runs.
    private readonly HashSet<string> _stale = new();

    /// <summary>Some table depends on a dynamic predicate: the one field a
    /// change of the database reads.</summary>
    public bool Watching;

    /// <summary>Whether what <paramref name="predicate"/> reaches is to be
    /// found: its generator is about to run its clauses.</summary>
    public bool NeedsReach(string predicate) => !_reachKnown.Contains(predicate);

    /// <summary>What the clauses of <paramref name="predicate"/> reach
    /// through the text: the dynamic predicates, by key; the tabled ones;
    /// and whether some code it calls has no text.</summary>
    public void SetReach(string predicate, List<int> dynamics, List<string> tabled, bool opaque,
        IEnumerable<int> everyDynamic)
    {
        _reachKnown.Add(predicate);
        foreach (int key in everyDynamic) _knownDynamics.Add(key);
        foreach (int key in dynamics)
        {
            if (!_watch.TryGetValue(key, out var watchers)) _watch[key] = watchers = new HashSet<string>();
            watchers.Add(predicate);
        }
        foreach (string callee in tabled)
        {
            if (!_dependents.TryGetValue(callee, out var callers)) _dependents[callee] = callers = new HashSet<string>();
            callers.Add(predicate);
        }
        if (opaque) _opaque.Add(predicate);
        Watching = true;
    }

    /// <summary>A clause of the dynamic predicate of <paramref name="key"/>
    /// was added or removed.</summary>
    public void DynamicChanged(int key)
    {
        // A predicate that was none when the reach was found may be one a
        // clause names.
        if (_knownDynamics.Add(key))
        {
            ProgramChanged();
            return;
        }
        if (_watch.TryGetValue(key, out var watchers))
            foreach (string predicate in watchers) Mark(predicate);
        foreach (string predicate in _opaque) Mark(predicate);
    }

    /// <summary>The text of the program changed: every table may depend on
    /// what did.</summary>
    public void ProgramChanged()
    {
        if (_byPredicate.Count == 0 && _reachKnown.Count == 0) return;
        foreach (string predicate in _byPredicate.Keys) _stale.Add(predicate);
        _reachKnown.Clear();
        _watch.Clear();
        _opaque.Clear();
        _dependents.Clear();
        _knownDynamics.Clear();
        Watching = false;
    }

    private void Mark(string predicate)
    {
        if (!_stale.Add(predicate)) return;
        var work = new List<string> { predicate };
        while (work.Count > 0)
        {
            string p = work[^1];
            work.RemoveAt(work.Count - 1);
            _reachKnown.Remove(p);
            if (!_dependents.TryGetValue(p, out var callers)) continue;
            foreach (string caller in callers)
                if (_stale.Add(caller)) work.Add(caller);
        }
    }

    // No evaluation runs: the tables of the marked predicates go.
    private void DropStale()
    {
        foreach (string predicate in _stale) Clear(predicate);
        _stale.Clear();
    }

    // ----- abolish -----

    /// <summary>Whether a table of <paramref name="predicate"/>, or any table
    /// when it is null, is being evaluated.</summary>
    public bool IsEvaluating(Activation engine, string? predicate)
    {
        Recover(engine);
        if (predicate is null) return _stack.Count > 0 || _driver is not null;
        foreach (Entry entry in _passEntries)
            if (entry.Predicate == predicate) return true;
        return false;
    }

    /// <summary>The predicates that have a table.</summary>
    public List<string> Predicates()
    {
        return new List<string>(_byPredicate.Keys);
    }

    public void Clear()
    {
        _byKey.Clear();
        _byPredicate.Clear();
        _stale.Clear();
        _byId.Clear();
        _stack.Clear();
        _passEntries.Clear();
        _forwarded.Clear();
        _forced.Clear();
        _driver = null;
        _alive = 0;
        _maxDepth = 0;
    }

    /// <summary>The program was dropped: no table is left, and no
    /// declaration of one.</summary>
    public void Reset()
    {
        Clear();
        Declared.Clear();
        DeclaredIn.Clear();
        Driven.Clear();
        KeptDynamics.Clear();
        _reachKnown.Clear();
        _watch.Clear();
        _opaque.Clear();
        _dependents.Clear();
        _knownDynamics.Clear();
        Watching = false;
    }

    /// <summary>Removes the tables of one predicate.</summary>
    public void Clear(string predicate)
    {
        if (!_byPredicate.TryGetValue(predicate, out var own)) return;
        foreach (Entry e in own)
        {
            if (e.Final is { } f) _byId.Remove(f.Id);
            _byKey.Remove(e.Key);
        }
        _byPredicate.Remove(predicate);
    }

    public void MarkAtoms(AtomMarkSet set)
    {
        foreach (Entry e in _byKey.Values)
        {
            e.Final?.Answers.MarkAtoms(set);
            e.Final?.Undefined?.MarkAtoms(set);
            e.Call?.MarkAtoms(set);
            if (e.Passes is not null)
                foreach (Subgoal s in e.Passes.Values) s.Answers.MarkAtoms(set);
        }
    }
}
