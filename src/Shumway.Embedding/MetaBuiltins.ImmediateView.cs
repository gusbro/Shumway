using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public static partial class MetaBuiltins
{
    /// <summary><c>'$clause_ref_enum'(+Head, -Ref)</c>: the reference of each
    /// clause of Head's predicate, one per solution, for <c>clause/3</c>. The
    /// clauses the predicate has at the call; under <c>arity_compat</c>, each
    /// as the walk reaches it (ADR-015, amendment of 2026-12-07).</summary>
    public static bool ClauseRefEnum(Activation engine)
    {
        if (engine.Host is not PrologEngine host)
            throw new InvalidOperationException("clause/3: PrologEngine host required.");
        int headHeap = engine.MaterializeRegisterForTrace(0);
        int fid = ReadPatternHeadFunctorId(engine, host, ref headHeap);
        if (engine.ImmediateView && host.IsDynamic(fid))
        {
            Term head = MaterializeRegister(engine, 0);
            while (head is CompoundTerm { Functor: ":", Args: [_, var inner] }) head = inner;
            return LiveClauseWalk.Start(engine, host, fid, head, headRegister: 0, peel: true, arity: 2,
                (e, c) => UnifyClauseRef(e, host.ClauseRefFor(fid, c)));
        }
        IReadOnlyList<Clause> clauses = host.DynamicClausesFor(fid);
        var ids = new long[clauses.Count];
        for (int i = 0; i < ids.Length; i++) ids[i] = host.ClauseRefFor(fid, clauses[i]);
        return IndexEnumCursor.Start(engine, ids.Length, 2, engine.BuiltinReturnPc,
            (e, i) => UnifyClauseRef(e, ids[i]));
    }

    private static bool UnifyClauseRef(Activation engine, long id)
        => engine.UnifyRegisterWithCell(1, Materializer.MaterializeAsCell(engine,
            new CompoundTerm("$clause_ref", new Term[] { new IntTerm(id) })));

    /// <summary>ADR-015, amendment of 2026-12-07: a walk of the live clause
    /// list of a dynamic predicate under <c>arity_compat</c>. The clause it
    /// goes on at is fixed when it yields one: the next of the predicate,
    /// whatever its arguments, so a walk with a later clause leaves a choice
    /// point. A clause removed before the walk reaches it is not tried, and
    /// one added at the end before then is. A change the walk cannot follow
    /// (the list cleared, replaced or reloaded) ends it.</summary>
    private sealed class LiveClauseWalk : DynamicClauseStore.IClauseWindow, IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly PrologEngine _host;
        private readonly int _fid;
        private readonly Term _headPattern;
        private readonly int _headRegister;
        private readonly bool _peel;
        private readonly int _arity;
        private readonly int _returnPc;
        private readonly Func<Activation, Clause, bool> _yield;
        private readonly ClauseList _list;

        // The slot of the clause fixed as the next one, tracked while the
        // window is open.
        private int _next;
        private bool _open;
        private bool _ended;

        private readonly Func<Activation, int, bool> _resume;
        private readonly Action _onPrune;

        private LiveClauseWalk(PrologEngine host, int fid, Term headPattern, int headRegister,
            bool peel, int arity, int returnPc, Func<Activation, Clause, bool> yield)
        {
            _host = host;
            _fid = fid;
            _headPattern = headPattern;
            _headRegister = headRegister;
            _peel = peel;
            _arity = arity;
            _returnPc = returnPc;
            _yield = yield;
            _list = host.PhysicalClausesFor(fid);
            _resume = (e, _) => Step(e, resume: true);
            _onPrune = Close;
        }

        /// <summary>Yields the first clause the pattern may match, and leaves a
        /// choice point when another may follow it.</summary>
        public static bool Start(Activation engine, PrologEngine host, int fid, Term headPattern,
            int headRegister, bool peel, int arity, Func<Activation, Clause, bool> yield)
            => new LiveClauseWalk(host, fid, headPattern, headRegister, peel, arity,
                engine.BuiltinReturnPc, yield).Step(engine, resume: false);

        public void BeforeRemoveAt(int index) { }

        public void BeforeInsertAt(int index)
        {
            if (index <= _next) _next++;
        }

        public void BeforeCompact(DynamicClauseStore store, int fid)
            => _next -= store.TombstonesBefore(fid, _next);

        public void BeforeDropEnds(int first, int last, int end)
            => _next = Math.Min(Math.Max(_next - first, 0), end);

        public void Materialize()
        {
            _ended = true;
            Close();
        }

        private void Close()
        {
            if (!_open) return;
            _open = false;
            _host.CloseClauseWindow(_fid, this);
        }

        private bool Step(Activation engine, bool resume)
        {
            if (_ended) return false;
            int headHeap = engine.MaterializeRegisterForTrace(_headRegister);
            if (_peel) PeelPatternQualifiers(engine, ref headHeap, out _);
            int at = Find(engine, resume ? _next : 0, headHeap);
            if (at < 0)
            {
                Close();
                return false;
            }
            Clause clause = _list[at];
            int next = -1;
            for (int i = at + 1; i < _list.Count; i++)
                if (!ReferenceEquals(_list[i], DynamicClauseStore.Tombstone)) { next = i; break; }
            if (next >= 0)
            {
                _next = next;
                if (!_open)
                {
                    _host.OpenClauseWindow(_fid, this);
                    _open = true;
                }
                engine.PushBuiltinChoicePoint(_resume, _arity, _onPrune);
            }
            else Close();
            bool ok = _yield(engine, clause);
            if (ok && resume) engine.ResumeAtReturnPc(_returnPc);
            return ok;
        }

        // The first slot from `from` on that holds a clause the pattern may match.
        private int Find(Activation engine, int from, int headHeap)
        {
            DynamicClauseIndex? index = null;
            DynFirstArgKey key = default;
            if (PatternFirstArgKey(engine, headHeap) is { } k)
            {
                key = k;
                index = _host.ClauseIndexFor(_fid);
            }
            for (int i = from; i < _list.Count; i++)
            {
                if (index is not null)
                {
                    i = index.FirstCandidateFrom(key, i);
                    if (i < 0) return -1;
                }
                Clause c = _list[i];
                if (ReferenceEquals(c, DynamicClauseStore.Tombstone)) continue;
                _host.ClauseCandidatesScanned++;
                bool excluded = c.HeadImage is { } image
                    ? image.DefinitelyDiffers(engine, headHeap, 4)
                    : !HeadCanMatch(_headPattern, ClauseHead(c));
                if (!excluded) return i;
            }
            return -1;
        }
    }
}
