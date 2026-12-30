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
    private static readonly int TblPassesAtom = AtomTable.Intern("passes", permanent: true).Id;
    private static readonly int TblTrueAtom = AtomTable.Intern("true", permanent: true).Id;
    private static readonly int TblFalseAtom = AtomTable.Intern("false", permanent: true).Id;

    private static void RegisterTabling()
    {
        BuiltinsRegistry.Register("$tbl_open", 4, TableOpen);
        BuiltinsRegistry.Register("$tbl_round_begin", 1, TableRoundBegin);
        BuiltinsRegistry.Register("$tbl_add", 2, TableAdd);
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
        var s = Tables(engine).Open(engine, predicate, name, arity,
            predicate + " " + VariantKey(engine, 1), out TableSpace.Role role);
        int roleAtom = role switch
        {
            TableSpace.Role.Complete => TblCompleteAtom,
            TableSpace.Role.Generate => TblGenerateAtom,
            TableSpace.Role.Consume => TblConsumeAtom,
            _ => TblNoneAtom,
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
    /// variant of one the table has. Always succeeds.</summary>
    public static bool TableAdd(Activation engine)
    {
        var s = SubgoalOf(engine, 0);
        Tables(engine).Add(engine, s, VariantKey(engine, 1), engine.GetRegister(1));
        return true;
    }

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

    /// <summary><c>'$tbl_answer'(+Id, ?Goal)</c>: the answers of the table,
    /// one at each retry, those added while it reads too.</summary>
    public static bool TableAnswer(Activation engine)
    {
        var tables = Tables(engine);
        var s = SubgoalOf(engine, 0);
        tables.Read(engine, s, out bool over, out bool guarded);
        return new AnswerCursor(tables, s, over, guarded, engine.BuiltinReturnPc).Start(engine);
    }

    private sealed class AnswerCursor : IAtomHolder, IReturnHolder
    {
        int IReturnHolder.ReturnPc => _returnPc;

        private readonly TableSpace.Subgoal _subgoal;
        private readonly bool _over;
        private readonly int _returnPc;
        private readonly System.Func<Activation, int, bool> _resume;
        // A cut over a read the evaluation still needs is an error (ADR-077).
        private readonly System.Action? _onPrune;
        private int _next;

        public AnswerCursor(TableSpace tables, TableSpace.Subgoal subgoal, bool over, bool guarded, int returnPc)
        {
            _subgoal = subgoal;
            _over = over;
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

        private int Total => _subgoal.Answers.Count + (_over ? _subgoal.Undefined?.Count ?? 0 : 0);

        private bool Attempt(Activation engine, bool isResume)
        {
            if (_next >= Total) return false;
            int at = _next++;
            // The list of an incomplete table can grow before the retry, and
            // a guarded read keeps its choice point for the cut to find.
            if (_onPrune is not null || !_subgoal.Complete || _next < Total)
                engine.PushBuiltinChoicePoint(_resume, arity: 2, _onPrune);
            int own = _subgoal.Answers.Count;
            Cell answer = at < own ? _subgoal.Answers.Emit(engine, at) : _subgoal.Undefined!.Emit(engine, at - own);
            if (!engine.UnifyRegisterWithCell(1, answer)) return false;
            if (isResume) engine.ResumeAtReturnPc(_returnPc);
            return true;
        }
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
