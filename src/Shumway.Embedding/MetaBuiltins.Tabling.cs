using System.Collections.Generic;
using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

// ADR-077: what the prelude's driver of tabling asks of the table space.
public static partial class MetaBuiltins
{
    private static readonly int TblCompleteAtom = AtomTable.Intern("complete", permanent: true).Id;
    private static readonly int TblGenerateAtom = AtomTable.Intern("generate", permanent: true).Id;
    private static readonly int TblConsumeAtom = AtomTable.Intern("consume", permanent: true).Id;
    private static readonly int TblNoneAtom = AtomTable.Intern("none", permanent: true).Id;
    private static readonly int TblConstrainedAtom = AtomTable.Intern("constrained", permanent: true).Id;
    private static readonly int TblPlainAtom = AtomTable.Intern("plain", permanent: true).Id;
    private static readonly int TblPassesAtom = AtomTable.Intern("passes", permanent: true).Id;
    private static readonly int TblTrueAtom = AtomTable.Intern("true", permanent: true).Id;
    private static readonly int TblFalseAtom = AtomTable.Intern("false", permanent: true).Id;

    private static void RegisterTabling()
    {
        BuiltinsRegistry.Register("$tbl_open", 4, TableOpen);
        BuiltinsRegistry.Register("$tbl_round_begin", 1, TableRoundBegin);
        BuiltinsRegistry.Register("$tbl_add", 2, TableAdd);
        BuiltinsRegistry.Register("$tbl_add_goals", 2, TableAddGoals);
        BuiltinsRegistry.Register("$tbl_kind", 2, TableKind);
        BuiltinsRegistry.Register("$tbl_constrained", 3, TableConstrained);
        BuiltinsRegistry.Register("$tbl_round_end", 3, TableRoundEnd);
        BuiltinsRegistry.Register("$tbl_answer", 2, TableAnswer);
        BuiltinsRegistry.Register("$tbl_pass_step", 2, TablePassStep);
        BuiltinsRegistry.Register("$tbl_neg", 0, TableNegation);
        BuiltinsRegistry.Register("$tbl_neg_held", 0, TableNegationHeld);
        BuiltinsRegistry.Register("$tbl_neg_forced", 0, TableNegationForced);
        BuiltinsRegistry.Register("$tbl_over", 1, TableOver);
        BuiltinsRegistry.Register("$tbl_abolish_all", 0, TableAbolishAll);
        BuiltinsRegistry.Register("$tbl_abolish", 2, TableAbolish);
    }

    private static TableSpace Tables(Activation engine) => TablingHost(engine).Tables;

    private static string VariantKey(Activation engine, int register)
    {
        var sb = new System.Text.StringBuilder();
        Canonicalize(MaterializeRegister(engine, register), sb, new Dictionary<string, int>());
        return sb.ToString();
    }

    private static TableSpace.Subgoal SubgoalOf(Activation engine, int register)
    {
        Cell id = MaterializeRegisterAsCell(engine, register);
        if (id.Tag == Tag.Int && Tables(engine).Find((int)id.AsInt) is { } s) return s;
        throw new PrologRuntimeException("existence_error", "table", engine, id);
    }

    /// <summary><c>'$tbl_open'(+Module, +Goal, -Id, -Role)</c>: the table a
    /// call to a tabled predicate of Module reads or fills, and what the
    /// call is: <c>complete</c>, <c>generate</c>, <c>consume</c>, or
    /// <c>none</c> for a call that has no answer.</summary>
    public static bool TableOpen(Activation engine)
    {
        Cell module = MaterializeRegisterAsCell(engine, 0);
        Cell goal = MaterializeRegisterAsCell(engine, 1);
        string moduleName = module.Tag == Tag.Atom ? AtomTable.GetById(module.AsAtomId)?.Name ?? "" : "";
        string name;
        int arity;
        if (goal.Tag == Tag.Atom) (name, arity) = (AtomTable.GetById(goal.AsAtomId)?.Name ?? "", 0);
        else if (goal.Tag == Tag.Str)
        {
            var (atomId, n) = FunctorTable.Lookup(engine.GetHeap(goal.AsHeapIndex).AsFunctorId);
            (name, arity) = (AtomTable.GetById(atomId)?.Name ?? "", n);
        }
        else throw new PrologRuntimeException("type_error", "callable", engine, goal);
        string predicate = moduleName + ":" + name + "/" + arity;
        var tables = Tables(engine);
        var s = tables.Open(engine, predicate, name, arity,
            predicate + " " + VariantKey(engine, 1), out TableSpace.Role role);
        if (role == TableSpace.Role.Generate && tables.NeedsReach(predicate))
            TablingHost(engine).NoteTableReach(predicate, name, arity);
        int roleAtom = role switch
        {
            TableSpace.Role.Generate => TblGenerateAtom,
            TableSpace.Role.None => TblNoneAtom,
            _ when s!.HasConstrained => TblConstrainedAtom,
            TableSpace.Role.Complete => TblCompleteAtom,
            _ => TblConsumeAtom,
        };
        return engine.UnifyRegisterWithCell(2, Cell.Int(s?.Id ?? 0))
            && engine.UnifyRegisterWithCell(3, Cell.Atom(roleAtom));
    }

    /// <summary><c>'$tbl_round_begin'(+Id)</c>: the generator starts a round.</summary>
    public static bool TableRoundBegin(Activation engine)
    {
        Tables(engine).BeginRound(engine, SubgoalOf(engine, 0));
        return true;
    }

    /// <summary><c>'$tbl_add'(+Id, +Answer)</c>: adds an answer that is no
    /// variant of one the table has, and fails: the round goes on to the
    /// next solution. Succeeds, adding nothing, for an answer with
    /// constrained variables, which <c>'$tbl_add_goals'/2</c> adds.</summary>
    public static bool TableAdd(Activation engine)
    {
        if (engine.AttrRecordCount > 0)
        {
            var attributed = new List<int>();
            CollectAttvars(engine, engine.GetRegister(1), attributed, new HashSet<int>(), new HashSet<int>());
            if (attributed.Count > 0) return true;
        }
        var s = SubgoalOf(engine, 0);
        Tables(engine).Add(engine, s, VariantKey(engine, 1), engine.GetRegister(1));
        return false;
    }

    /// <summary><c>'$tbl_add_goals'(+Id, +Answer-Goals)</c>: adds an answer
    /// with its constraints as goals (<c>copy_term/3</c>). Always succeeds.</summary>
    public static bool TableAddGoals(Activation engine)
    {
        var s = SubgoalOf(engine, 0);
        Tables(engine).Add(engine, s, VariantKey(engine, 1), engine.GetRegister(1), constrained: true);
        return true;
    }

    /// <summary><c>'$tbl_kind'(+Id, -Kind)</c>: <c>constrained</c> for a
    /// table with a constrained answer, else <c>plain</c>.</summary>
    public static bool TableKind(Activation engine)
        => engine.UnifyRegisterWithCell(1,
            Cell.Atom(SubgoalOf(engine, 0).HasConstrained ? TblConstrainedAtom : TblPlainAtom));

    /// <summary><c>'$tbl_round_end'(+Id, +Call, -Next)</c>: the round is
    /// over; Call is the call and the goal that runs its clauses. Next is
    /// <c>true</c> when the generator leads a component that gained an
    /// answer, which runs another round; <c>passes</c> when it is the bottom
    /// of an evaluation that depends on the pass; else <c>false</c>.</summary>
    public static bool TableRoundEnd(Activation engine)
    {
        var next = Tables(engine).EndRound(engine, SubgoalOf(engine, 0), engine.GetRegister(1));
        int atom = next switch
        {
            TableSpace.Next.Again => TblTrueAtom,
            TableSpace.Next.Passes => TblPassesAtom,
            _ => TblFalseAtom,
        };
        return engine.UnifyRegisterWithCell(2, Cell.Atom(atom));
    }

    /// <summary><c>'$tbl_pass_step'(-Id, -Call)</c>: the next subgoal the
    /// passes evaluate, and its call. Fails when the passes agree.</summary>
    public static bool TablePassStep(Activation engine)
    {
        var s = Tables(engine).PassStep(engine, out SolutionBuffer? call);
        if (s is null || call is null) return false;
        return engine.UnifyRegisterWithCell(0, Cell.Int(s.Id))
            && engine.UnifyRegisterWithCell(1, call.Emit(engine, 0));
    }

    /// <summary><c>'$tbl_neg'</c>: a marked negation starts; undone on
    /// backtracking.</summary>
    public static bool TableNegation(Activation engine)
    {
        Tables(engine).EnterNegation(engine);
        return true;
    }

    /// <summary><c>'$tbl_neg_held'</c>: the goal of the negation succeeded.</summary>
    public static bool TableNegationHeld(Activation engine)
    {
        Tables(engine).NegationHeld();
        return true;
    }

    /// <summary><c>'$tbl_neg_forced'</c>: succeeds when the negation whose
    /// goal just failed is to fail all the same.</summary>
    public static bool TableNegationForced(Activation engine) => Tables(engine).NegationForced();

    /// <summary><c>'$tbl_over'(+Bool)</c>: whether a read outside any
    /// evaluation takes the undefined answers too.</summary>
    public static bool TableOver(Activation engine)
    {
        Cell flag = MaterializeRegisterAsCell(engine, 0);
        Tables(engine).ReadOver = flag.Tag == Tag.Atom && flag.AsAtomId == TblTrueAtom;
        return true;
    }

    /// <summary><c>'$tbl_answer'(+Id, ?Goal)</c>: the answers of the table
    /// that hold no constrained variable, one at each retry, those added
    /// while it reads too.</summary>
    public static bool TableAnswer(Activation engine) => ReadTable(engine, constrained: false);

    /// <summary><c>'$tbl_constrained'(+Id, ?Goal, -Goals)</c>: the answers
    /// of the table that hold constrained variables, each with the goals
    /// that put its constraints back.</summary>
    public static bool TableConstrained(Activation engine) => ReadTable(engine, constrained: true);

    private static bool ReadTable(Activation engine, bool constrained)
    {
        var tables = Tables(engine);
        var s = SubgoalOf(engine, 0);
        tables.Read(engine, s, out bool over, out bool guarded);
        return new AnswerCursor(tables, s, over, guarded, constrained, engine.BuiltinReturnPc).Start(engine);
    }

    private sealed class AnswerCursor : IAtomHolder, IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly TableSpace.Subgoal _subgoal;
        private readonly bool _over, _constrained;
        private readonly int _returnPc;
        private readonly System.Func<Activation, int, bool> _resume;
        // A cut over a read the evaluation still needs is an error (ADR-077).
        private readonly System.Action? _onPrune;
        // Where the read is: in the answers or in the undefined ones, the next
        // answer there, and the next constrained one.
        private bool _inUndefined;
        private int _next, _nextConstrained;

        public AnswerCursor(TableSpace tables, TableSpace.Subgoal subgoal, bool over, bool guarded,
            bool constrained, int returnPc)
        {
            _subgoal = subgoal;
            _over = over;
            _constrained = constrained;
            _returnPc = returnPc;
            _resume = (e, _) => Attempt(e, isResume: true);
            if (guarded)
                _onPrune = () =>
                {
                    if (tables.StillOpen(subgoal)) throw TableSpace.CutOver(subgoal);
                };
        }

        public bool Start(Activation engine) => Attempt(engine, isResume: false);

        public void MarkAtoms(AtomMarkSet set)
        {
            _subgoal.Answers.MarkAtoms(set);
            _subgoal.Undefined?.MarkAtoms(set);
        }

        // The next answer of the kind this cursor reads, or false.
        private bool Advance(out SolutionBuffer from, out int index)
        {
            while (true)
            {
                from = _inUndefined ? _subgoal.Undefined! : _subgoal.Answers;
                List<int>? marked = _inUndefined ? _subgoal.UndefinedConstrained : _subgoal.Constrained;
                if (_constrained)
                {
                    if (marked is not null && _nextConstrained < marked.Count)
                    {
                        index = marked[_nextConstrained++];
                        return true;
                    }
                }
                else
                {
                    while (_next < from.Count)
                    {
                        index = _next++;
                        if (marked is not null && _nextConstrained < marked.Count && marked[_nextConstrained] == index)
                        {
                            _nextConstrained++;
                            continue;
                        }
                        return true;
                    }
                }
                if (_inUndefined || !_over || _subgoal.Undefined is null)
                {
                    index = -1;
                    return false;
                }
                _inUndefined = true;
                _next = 0;
                _nextConstrained = 0;
            }
        }

        private bool More()
        {
            (bool inUndefined, int next, int nextConstrained) = (_inUndefined, _next, _nextConstrained);
            bool more = Advance(out _, out _);
            (_inUndefined, _next, _nextConstrained) = (inUndefined, next, nextConstrained);
            return more;
        }

        private bool Attempt(Activation engine, bool isResume)
        {
            if (!Advance(out SolutionBuffer from, out int at)) return false;
            // The list of an incomplete table can grow before the retry, and
            // a guarded read keeps its choice point for the cut to find.
            if (_onPrune is not null || !_subgoal.Complete || More())
                engine.PushBuiltinChoicePoint(_resume, arity: _constrained ? 3 : 2, _onPrune);
            Cell answer = from.Emit(engine, at);
            if (_constrained)
            {
                // Answer-Goals.
                int pair = answer.AsHeapIndex;
                if (!engine.UnifyRegisterWithCell(1, engine.GetHeap(pair + 1))
                    || !engine.UnifyRegisterWithCell(2, engine.GetHeap(pair + 2))) return false;
            }
            else if (!engine.UnifyRegisterWithCell(1, answer)) return false;
            if (isResume) engine.ResumeAtReturnPc(_returnPc);
            return true;
        }
    }

    // ----- a predicate that is dynamic and tabled (ADR-077) -----
    // Its name is the clause that calls the evaluation; its clauses are a
    // dynamic predicate under its kept name. A database builtin given the
    // name works on the kept one: the head is rebuilt over the same
    // argument cells, so what the builtin binds, the caller's term has.

    private static Cell KeptHead(Activation engine, Cell head, int keptFid)
    {
        var (atomId, arity) = FunctorTable.Lookup(keptFid);
        if (head.Tag == Tag.Atom) return Cell.Atom(atomId);
        int from = head.AsHeapIndex;
        int at = engine.AllocateHeap(arity + 1);
        engine.SetHeap(at, Cell.Functor(keptFid));
        for (int i = 1; i <= arity; i++) engine.SetHeap(at + i, engine.GetHeap(from + i));
        return Cell.Str(at);
    }

    // The pattern at patternHeap, a head or (Head :- Body), with its head
    // under the kept name; returns the cell that holds it.
    private static int WithKeptHead(Activation engine, int patternHeap, Cell head, int keptFid)
    {
        Cell kept = KeptHead(engine, head, keptFid);
        Cell pattern = engine.GetHeap(engine.Deref(patternHeap));
        if (pattern.Tag == Tag.Str
            && engine.GetHeap(pattern.AsHeapIndex) is { Tag: Tag.Functor } f && f.AsFunctorId == _ruleFunctorId)
        {
            int rule = engine.AllocateHeap(4);
            engine.SetHeap(rule, Cell.Str(rule + 1));
            engine.SetHeap(rule + 1, Cell.Functor(_ruleFunctorId));
            engine.SetHeap(rule + 2, kept);
            engine.SetHeap(rule + 3, engine.GetHeap(pattern.AsHeapIndex + 2));
            return rule;
        }
        int home = engine.AllocateHeap(1);
        engine.SetHeap(home, kept);
        return home;
    }

    // clause/2: the head in headRegister and the Head-Body pair in
    // pairRegister, under the kept name when the head names such a predicate.
    private static void UseKeptHead(Activation engine, PrologEngine host, string? module,
        int headRegister, int pairRegister)
    {
        if (host.Tables.KeptDynamics.Count == 0) return;
        Cell head = engine.GetRegister(headRegister);
        if (head.Tag is Tag.Ref or Tag.AttVar) head = engine.GetHeap(engine.Deref(head.AsHeapIndex));
        int bare;
        if (head.Tag == Tag.Atom) bare = FunctorTable.Intern(head.AsAtomId, 0);
        else if (head.Tag == Tag.Str && engine.GetHeap(head.AsHeapIndex) is { Tag: Tag.Functor } f) bare = f.AsFunctorId;
        else return;
        int named = host.DatabaseNameFor(module, bare);
        if (named == bare) return;
        Cell kept = KeptHead(engine, head, named);
        engine.SetRegister(headRegister, kept);
        Cell pair = engine.GetRegister(pairRegister);
        if (pair.Tag is Tag.Ref or Tag.AttVar) pair = engine.GetHeap(engine.Deref(pair.AsHeapIndex));
        if (pair.Tag != Tag.Str) return;
        int from = pair.AsHeapIndex;
        int at = engine.AllocateHeap(3);
        engine.SetHeap(at, engine.GetHeap(from));
        engine.SetHeap(at + 1, kept);
        engine.SetHeap(at + 2, engine.GetHeap(from + 2));
        engine.SetRegister(pairRegister, Cell.Str(at));
    }

    public static bool TableAbolishAll(Activation engine)
    {
        var tables = Tables(engine);
        if (tables.IsEvaluating(engine, null))
            throw new PrologRuntimeException("permission_error", "modify,table",
                (object)new AtomTerm("abolish_all_tables"));
        tables.Clear();
        return true;
    }

    /// <summary><c>'$tbl_abolish'(+Name, +Arity)</c>: removes the tables of
    /// the predicate, of every module that has one of that name.</summary>
    public static bool TableAbolish(Activation engine)
    {
        Cell name = MaterializeRegisterAsCell(engine, 0);
        Cell arity = MaterializeRegisterAsCell(engine, 1);
        if (name.Tag != Tag.Atom || arity.Tag != Tag.Int) return false;
        string bare = AtomTable.GetById(name.AsAtomId)?.Name ?? "";
        string suffix = ":" + bare + "/" + arity.AsInt;
        var tables = Tables(engine);
        foreach (string predicate in tables.Predicates())
        {
            if (!predicate.EndsWith(suffix, System.StringComparison.Ordinal)) continue;
            if (tables.IsEvaluating(engine, predicate))
                throw new PrologRuntimeException("permission_error", "modify,table",
                    (object)new CompoundTerm("/", new Term[] { new AtomTerm(bare), new IntTerm(arity.AsInt) }));
            tables.Clear(predicate);
        }
        return true;
    }
}
